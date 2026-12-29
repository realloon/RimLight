using System.Runtime.InteropServices;
using Brutal;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;
using RimWorld.Planet;
using Verse;
using Waylith.Graphics;
using Waylith.Rendering;
using Waylith.Rendering.PostFx;

namespace RimLight.Rendering;

internal sealed class RimLightRadianceFeature : IRenderFeature, IDisposable {
    private const int MaxJfaPasses = 7; // 1 seed init + up to 6 jump steps (32..1 at 1024 Ultra)
    private const int MaxCascades = 6; // 4 (Performance 256), 5 (Standard 512), 6 (Ultra 1024)

    private static readonly int GiTexPropId = ShaderPropertyId.GetOrCreate("_RimLightGI");

    private sealed record RcSnapshot(
        GpuTextureAllocation WorldGrid,
        GpuTextureAllocation EmissiveGrid,
        ProjectileLightGpu[] DynEmitters,
        int DynEmitterCount,
        int CascadeW,
        int CascadeH,
        int NumCascades,
        int JfaMaxJump,
        float OriginX,
        float OriginZ,
        float SpanX,
        float SpanZ,
        float BounceStrength,
        float SigmaDecay,
        float MapWidth,
        float MapHeight);

    private sealed record FrameWork(
        RcSnapshot? Rc,
        bool CaptureFadeSource,
        float FadeT);

    [StructLayout(LayoutKind.Sequential)]
    private struct SeedPush {
        public float OriginX;
        public float OriginZ;
        public float SpanX;
        public float SpanZ;
        public float MapWidth;
        public float MapHeight;
        public float TexelWorld;
        public float Pad0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StampPush {
        public float OriginX;
        public float OriginZ;
        public float InvSpanX;
        public float InvSpanZ;
        public float MapWidth;
        public float MapHeight;
        public float Pad0;
        public float Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JfaPush {
        public float JumpStep;
        public float IsFinalPass;
        public float FallbackSafeTexels;
        public float Pad0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CascadePush {
        public float OriginX;
        public float OriginZ;
        public float SpanX;
        public float SpanZ;
        public float SigmaDecay;
        public float IsTopCascade;
        public float BounceStrength;
        public float CascadeIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ResolvePush {
        public float OriginX;
        public float OriginZ;
        public float SpanX;
        public float SpanZ;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FadePush {
        public float FadeT;
        public float Pad0;
        public float Pad1;
        public float Pad2;
    }

    private readonly IRenderPass[] _passes;
    private readonly RcStampPass _stampPass;

    private readonly Texture2D _giWrapper = new(256, 257) {
        Name = "RimLightGI",
        filterMode = FilterMode.Bilinear,
        wrapMode = TextureWrapMode.Clamp
    };

    private readonly ProjectileLightGpu[][] _dynEmitterStagingRing = [
        new ProjectileLightGpu[RimLightMapComponent.MaxDynamicLights],
        new ProjectileLightGpu[RimLightMapComponent.MaxDynamicLights],
        new ProjectileLightGpu[RimLightMapComponent.MaxDynamicLights],
        new ProjectileLightGpu[RimLightMapComponent.MaxDynamicLights]
    ];

    private int _frameRingCursor;

    private RenderTexture[] _sceneTex = [];
    private RenderTexture[] _jfaA = [];
    private RenderTexture[] _jfaB = [];
    private RenderTexture[] _jfaFinal = [];
    private RenderTexture[] _rcA = [];
    private RenderTexture[] _rcB = [];
    private RenderTexture[] _giTargets = [];
    private RenderTexture[] _giDisplayTargets = [];
    private RenderTexture? _giFadeSource;
    private int _allocatedCascadeW;
    private int _allocatedCascadeH;

    private Map? _lastMap;
    private int _lastWorldVersion = -1;
    private int _lastDoorClosedVersion = -1;
    private int _lastEmissiveVersion = -1;
    private int _lastReloadVersion = -1;
    private int _shaderReloadCount;
    private int _lastDynCount;
    private float _lastBounce = -1f;
    private float _lastRadiusScale = -1f;
    private float _prevOriginX;
    private float _prevOriginZ;
    private float _prevSpanX;
    private float _prevSpanZ;
    private int _prevCascadeW;
    private int _prevCascadeH;
    private bool _hasPrevGi;
    private bool _hadDynamicLights;
    private int _convergeFrames;
    private int _lastGiFrame = -1;
    private int _lastDisplayFrame = -1;
    private float _giFadeProgress = 1f;
    private bool _fadeDisplayActive;
    private bool _disposed;

    public bool IsActive {
        get {
            var s = RimLightMod.Settings;
            return !_disposed && s.Enabled && s.LightingEnabled && s.PointLightsEnabled;
        }
    }

    public IReadOnlyList<IRenderPass> Passes => _passes;

    public RimLightRadianceFeature() {
        _stampPass = new RcStampPass(this);
        _passes = [
            new RcSeedPass(this),
            _stampPass,
            new RcJfaPass(this),
            new RcCascadePass(this),
            new RcResolvePass(this),
            new RcFadePass(this)
        ];
        ShaderHotReloader.ShadersReloaded += OnShadersReloaded;
        GlobalShaderState.SetTexture(GiTexPropId, _giWrapper);
    }

    public object? CaptureFrame(in FrameTiming timing) {
        if (!IsActive || Current.ProgramState != ProgramState.Playing || !WorldRendererUtility.DrawingMap) {
            ResetState();
            return null;
        }

        var map = Find.CurrentMap;
        var comp = map?.GetComponent<RimLightMapComponent>();
        if (map == null || comp == null) {
            ResetState();
            return null;
        }

        var worldGpu = comp.WorldGridTexture?.GpuResource;
        var emissiveGpu = comp.EmissiveGridTexture?.GpuResource;
        if (!comp.GiWindowReady || worldGpu == null || emissiveGpu == null) {
            _hasPrevGi = false;
            _hadDynamicLights = false;
            _convergeFrames = 0;
            _lastDynCount = 0;
            _giFadeProgress = 1f;
            _fadeDisplayActive = false;
            return null;
        }

        var originX = comp.GiOriginX;
        var originZ = comp.GiOriginZ;
        var spanX = comp.GiSpanX;
        var spanZ = comp.GiSpanZ;
        var cascadeW = comp.GiCascadeW;
        var cascadeH = comp.GiCascadeH;
        var s = RimLightMod.Settings;

        var mapChanged = _lastMap != map;
        var aspectChanged = cascadeW != _prevCascadeW || cascadeH != _prevCascadeH;
        var windowChanged = !_hasPrevGi
                            || aspectChanged
                            || MathF.Abs(originX - _prevOriginX) > 0.5f
                            || MathF.Abs(originZ - _prevOriginZ) > 0.5f
                            || MathF.Abs(spanX - _prevSpanX) > 0.5f
                            || MathF.Abs(spanZ - _prevSpanZ) > 0.5f;
        var reloadVersion = Volatile.Read(ref _shaderReloadCount);
        var sceneChanged = mapChanged
                           || _lastWorldVersion != comp.WorldGridVersion
                           || _lastEmissiveVersion != comp.EmissiveGridVersion
                           || windowChanged
                           || MathF.Abs(s.IndirectBounce - _lastBounce) > 0.0001f
                           || MathF.Abs(s.PointLightRadiusScale - _lastRadiusScale) > 0.0001f
                           || _lastReloadVersion != reloadVersion;

        var captureFadeSource = false;
        if (mapChanged || aspectChanged) {
            _giFadeProgress = 1f;
            _fadeDisplayActive = false;
            _lastDoorClosedVersion = comp.DoorClosedVersion;
        } else if (_lastDoorClosedVersion != comp.DoorClosedVersion) {
            _lastDoorClosedVersion = comp.DoorClosedVersion;
            if (_hasPrevGi) {
                _giFadeProgress = 0f;
                _fadeDisplayActive = true;
                captureFadeSource = true;
            }
        }

        var paused = Find.TickManager.Paused;
        var dynCount = comp.DynamicLightCount;
        // Converge 4 frames on static changes so 1-bounce indirect wall reflection settles before sleeping at 0 ms;
        // re-evaluate every render frame while projectiles move (RimWorld interpolates ExactPosition per frame, so
        // tick throttling causes visible lag) and 3 trailing frames to clear residual projectile bounce.
        if (sceneChanged) {
            _convergeFrames = s.IndirectBounce > 0.001f ? 4 : 1;
        }

        if (dynCount > 0) {
            if (!paused || dynCount != _lastDynCount) {
                _convergeFrames = Math.Max(_convergeFrames, 1);
            }

            _hadDynamicLights = true;
        } else if (_hadDynamicLights) {
            _hadDynamicLights = false;
            _convergeFrames = Math.Max(_convergeFrames, s.IndirectBounce > 0.001f ? 3 : 1);
        }

        _lastDynCount = dynCount;

        if (!captureFadeSource && _giFadeProgress < 1f && !paused) {
            var rate = Math.Clamp(Find.TickManager.TickRateMultiplier, 0.5f, 2.5f);
            var dt = MathF.Min(UnityEngine.Time.unscaledDeltaTime, 0.05f);
            _giFadeProgress = MathF.Min(1f, _giFadeProgress + dt * rate / RimLightMapComponent.DoorFadeDurationSec);
        }

        var fadeT = _giFadeProgress >= 1f
            ? 1f
            : _giFadeProgress * _giFadeProgress * (3f - 2f * _giFadeProgress);

        // Reuse the cached GPU GI target when steady (or paused mid-fade with nothing changing: 0.00 ms GPU, 0 alloc).
        // DoorClosedVersion always increments alongside WorldGridVersion (sceneChanged => _convergeFrames >= 1),
        // so captureFadeSource is guaranteed false here.
        if (_convergeFrames <= 0) {
            if (!_fadeDisplayActive) {
                return null;
            }

            if (fadeT >= 1f) {
                _fadeDisplayActive = false;
                return new FrameWork(null, CaptureFadeSource: false, FadeT: 1f);
            }

            return paused
                ? null
                : new FrameWork(null, CaptureFadeSource: false, FadeT: fadeT);
        }

        _convergeFrames--;

        if (mapChanged || aspectChanged) {
            _lastMap = map;
            _hasPrevGi = false;
        }

        var bounce = _hasPrevGi ? s.IndirectBounce : 0f;

        _lastWorldVersion = comp.WorldGridVersion;
        _lastEmissiveVersion = comp.EmissiveGridVersion;
        _lastBounce = s.IndirectBounce;
        _lastRadiusScale = s.PointLightRadiusScale;
        _lastReloadVersion = reloadVersion;
        _prevOriginX = originX;
        _prevOriginZ = originZ;
        _prevSpanX = spanX;
        _prevSpanZ = spanZ;
        _prevCascadeW = cascadeW;
        _prevCascadeH = cascadeH;
        _hasPrevGi = true;

        var staging = _dynEmitterStagingRing[_frameRingCursor++ & 3];
        if (dynCount > 0) {
            comp.ActiveDynamicLights.CopyTo(staging);
        }

        var sigmaDecay = 0.065f / MathF.Max(s.PointLightRadiusScale, 0.35f);
        var majorTex = Math.Max(cascadeW, cascadeH);
        var numCascades = majorTex <= 256 ? 4 : majorTex >= 1024 ? 6 : 5;
        var jfaMaxJump = majorTex <= 256 ? 8 : majorTex >= 1024 ? 32 : 16;
        var rcSnap = new RcSnapshot(
            worldGpu,
            emissiveGpu,
            staging,
            dynCount,
            cascadeW,
            cascadeH,
            numCascades,
            jfaMaxJump,
            originX,
            originZ,
            spanX,
            spanZ,
            bounce,
            sigmaDecay,
            map.Size.x,
            map.Size.z);

        if (fadeT >= 1f) {
            _fadeDisplayActive = false;
        }

        return new FrameWork(rcSnap, captureFadeSource, fadeT);
    }

    public void OnRenderTargetRebuilt(IRenderTarget renderTarget) {
        // RC targets are aspect-matched world-space surfaces resized lazily when cascadeW/H changes.
    }

    public void Dispose() {
        if (_disposed) {
            return;
        }

        _disposed = true;
        ShaderHotReloader.ShadersReloaded -= OnShadersReloaded;
        GlobalShaderState.SetTexture(GiTexPropId, Texture2D.whiteTexture);
        DisposeTargets();

        foreach (var pass in _passes) {
            pass.Dispose();
        }
    }

    private void OnShadersReloaded() {
        Interlocked.Increment(ref _shaderReloadCount);
        _stampPass.Invalidate();
    }

    private void ResetState() {
        _lastMap = null;
        _lastWorldVersion = -1;
        _lastDoorClosedVersion = -1;
        _lastEmissiveVersion = -1;
        _lastReloadVersion = -1;
        _lastDynCount = 0;
        _hasPrevGi = false;
        _hadDynamicLights = false;
        _convergeFrames = 0;
        _giFadeProgress = 1f;
        _fadeDisplayActive = false;
    }

    private void EnsureTargets(in FrameContext ctx, int cascadeW, int cascadeH) {
        var framesInFlight = Math.Max(1, ctx.RenderContext.FramesInFlight);
        if (_giTargets.Length == framesInFlight
            && _allocatedCascadeW == cascadeW
            && _allocatedCascadeH == cascadeH) {
            return;
        }

        // Aspect changes only occur on rare window drags across 1.35:1; drain GPU before freeing in-flight RTs.
        if (_giTargets.Length > 0) {
            ctx.Device.WaitIdle();
        }

        DisposeTargets();
        _allocatedCascadeW = cascadeW;
        _allocatedCascadeH = cascadeH;

        var jfaW = cascadeW >> 2;
        var jfaH = cascadeH >> 2;
        var giW = cascadeW >> 1;
        var giH = cascadeH >> 1;

        _sceneTex = new RenderTexture[framesInFlight];
        _jfaA = new RenderTexture[framesInFlight];
        _jfaB = new RenderTexture[framesInFlight];
        _jfaFinal = new RenderTexture[framesInFlight];
        _rcA = new RenderTexture[framesInFlight];
        _rcB = new RenderTexture[framesInFlight];
        _giTargets = new RenderTexture[framesInFlight];
        _giDisplayTargets = new RenderTexture[framesInFlight];
        _giFadeSource = new RenderTexture(
            giW,
            giH + 1,
            VkFormat.R16G16B16A16SFloat,
            filter: RenderTextureFilter.Bilinear,
            wrap: RenderTextureWrap.Clamp,
            name: "RimLightGIFadeSource");

        for (var f = 0; f < framesInFlight; f++) {
            _sceneTex[f] = new RenderTexture(
                cascadeW,
                cascadeH,
                VkFormat.R16G16B16A16SFloat,
                filter: RenderTextureFilter.Point,
                wrap: RenderTextureWrap.Clamp,
                name: $"RimLightRcScene_{f}");

            _jfaA[f] = new RenderTexture(
                jfaW,
                jfaH,
                VkFormat.R16G16SFloat,
                filter: RenderTextureFilter.Point,
                wrap: RenderTextureWrap.Clamp,
                name: $"RimLightRcJfaA_{f}");

            _jfaB[f] = new RenderTexture(
                jfaW,
                jfaH,
                VkFormat.R16G16SFloat,
                filter: RenderTextureFilter.Point,
                wrap: RenderTextureWrap.Clamp,
                name: $"RimLightRcJfaB_{f}");

            _rcA[f] = new RenderTexture(
                cascadeW,
                cascadeH,
                VkFormat.R16G16B16A16SFloat,
                filter: RenderTextureFilter.Point,
                wrap: RenderTextureWrap.Clamp,
                name: $"RimLightRcA_{f}");

            _rcB[f] = new RenderTexture(
                cascadeW,
                cascadeH,
                VkFormat.R16G16B16A16SFloat,
                filter: RenderTextureFilter.Point,
                wrap: RenderTextureWrap.Clamp,
                name: $"RimLightRcB_{f}");

            // Extra top row (y == giH) welds exact integer vec4(originX, originZ, spanX, spanZ) into the
            // VkImage itself (bit-exact in float16 up to +/-2048). Waylith's MaterialBinding mutates uniforms
            // in-place on MainThread while GpuResource swaps on RenderThread across FramesInFlight = 2, so
            // passing bounds via GlobalShaderState caused 1-frame lighting drift on WASD pan and zoom.
            _giTargets[f] = new RenderTexture(
                giW,
                giH + 1,
                VkFormat.R16G16B16A16SFloat,
                filter: RenderTextureFilter.Bilinear,
                wrap: RenderTextureWrap.Clamp,
                name: $"RimLightGI_{f}");

            _giDisplayTargets[f] = new RenderTexture(
                giW,
                giH + 1,
                VkFormat.R16G16B16A16SFloat,
                filter: RenderTextureFilter.Bilinear,
                wrap: RenderTextureWrap.Clamp,
                name: $"RimLightGIDisplay_{f}");
        }
    }

    private void DisposeTargets() {
        _giWrapper.GpuResource = null;

        foreach (var rt in _sceneTex) {
            rt.Dispose();
        }

        foreach (var rt in _jfaA) {
            rt.Dispose();
        }

        foreach (var rt in _jfaB) {
            rt.Dispose();
        }

        foreach (var rt in _rcA) {
            rt.Dispose();
        }

        foreach (var rt in _rcB) {
            rt.Dispose();
        }

        foreach (var rt in _giTargets) {
            rt.Dispose();
        }

        foreach (var rt in _giDisplayTargets) {
            rt.Dispose();
        }

        _giFadeSource?.Dispose();
        _giFadeSource = null;

        _sceneTex = [];
        _jfaA = [];
        _jfaB = [];
        _jfaFinal = [];
        _rcA = [];
        _rcB = [];
        _giTargets = [];
        _giDisplayTargets = [];
        _allocatedCascadeW = 0;
        _allocatedCascadeH = 0;
        _lastGiFrame = -1;
        _lastDisplayFrame = -1;
    }

    private sealed class RcSeedPass(RimLightRadianceFeature owner)
        : PostEffectPass(
            "RimLightRcSeed",
            "RimLightRcSeed.frag.glsl",
            [0, 1],
            BlendState.Opaque,
            pushConstantSize: Marshal.SizeOf<SeedPush>()) {
        public override void Record(in FrameContext ctx, object? featurePayload) {
            if (featurePayload is not FrameWork { Rc: { } snap }) {
                return;
            }

            owner.EnsureTargets(in ctx, snap.CascadeW, snap.CascadeH);
            var frame = ctx.SubmissionFrameIndex;
            var sceneTex = owner._sceneTex[frame];

            SetInput(0, snap.WorldGrid, sceneTex.Sampler);
            SetInput(1, snap.EmissiveGrid, sceneTex.Sampler);
            var push = new SeedPush {
                OriginX = snap.OriginX,
                OriginZ = snap.OriginZ,
                SpanX = snap.SpanX,
                SpanZ = snap.SpanZ,
                MapWidth = snap.MapWidth,
                MapHeight = snap.MapHeight,
                TexelWorld = snap.SpanX / snap.CascadeW
            };
            SetPushConstants(in push);
            Output = sceneTex;
            base.Record(in ctx, featurePayload);
        }
    }

    // Instanced additive emitter stamp pass (up to 256 dynamic emitters per frame) directly into _sceneTex.
    // Uses a persistently mapped per-frame SSBO instead of Texture2D.Apply() (which recreates VkImage and stalls
    // MainThread on TextureBatchGpuWait), preserves _sceneTex.a wall opacity via Zero/One alpha blend, and keeps
    // projectiles unified in RC (soft doorway penumbras, indirect bounce, extensible to future dynamic lights).
    private sealed unsafe class RcStampPass(RimLightRadianceFeature owner) : IRenderPass {
        private static readonly int EmitterStride = Marshal.SizeOf<ProjectileLightGpu>();
        private static readonly int FrameBufferBytes = RimLightMapComponent.MaxDynamicLights * EmitterStride;

        private static readonly BlendState AdditiveRgbPreserveAlpha = new(
            Enabled: true,
            BlendFactor.One,
            BlendFactor.One,
            BlendOp.Add,
            BlendFactor.Zero,
            BlendFactor.One,
            BlendOp.Add);

        private DeviceEx? _device;
        private VmaAllocator? _allocator;
        private VkShaderModule _vertexModule;
        private VkShaderModule _fragmentModule;
        private VkDescriptorSetLayout _descriptorSetLayout;
        private VkPipelineLayout _pipelineLayout;
        private VkRenderPass _renderPass;
        private VkPipeline _pipeline;
        private VkDescriptorPool[] _descriptorPools = [];
        private BufferAllocationInfo _ssbo;
        private AllocationMapInfo _ssboMap;
        private byte* _ssboMapped;
        private int _ssboFrameStride;
        private bool _initialized;
        private bool _disposed;

        public byte PassId { get; } = RenderPassRegistry.Register("RimLightRcStamp");

        public PassAttachment? Attachment => null;

        // Must run off-screen before the swapchain render pass opens (nested vkCmdBeginRenderPass crashes MoltenVK).
        public bool PreBackbuffer => true;

        public void Record(in FrameContext ctx, object? featurePayload) {
            if (_disposed || featurePayload is not FrameWork { Rc: { } snap } || snap.DynEmitterCount <= 0) {
                return;
            }

            var frame = ctx.SubmissionFrameIndex;
            if ((uint)frame >= (uint)owner._sceneTex.Length) {
                return;
            }

            var sceneTex = owner._sceneTex[frame];
            EnsureInitialized(in ctx, sceneTex.ColorFormat);

            var device = _device!;
            device.ResetDescriptorPool(_descriptorPools[frame], 0);
            var descriptorSet =
                DescriptorSetWriter.AllocateDescriptorSet(device, _descriptorPools[frame], _descriptorSetLayout);

            var frameOffset = frame * _ssboFrameStride;
            var copyBytes = snap.DynEmitterCount * EmitterStride;
            MemoryMarshal.AsBytes(snap.DynEmitters.AsSpan(0, snap.DynEmitterCount))
                .CopyTo(new Span<byte>(_ssboMapped + frameOffset, copyBytes));

            var imageInfo = new VkDescriptorImageInfo {
                Sampler = sceneTex.Sampler,
                ImageView = snap.WorldGrid.ImageView,
                ImageLayout = VkImageLayout.ShaderReadOnlyOptimal
            };
            var bufferInfo = new VkDescriptorBufferInfo {
                Buffer = _ssbo.VkBuffer,
                Offset = ByteSize.Of(frameOffset),
                Range = ByteSize.Of(FrameBufferBytes)
            };

            var writes = stackalloc VkWriteDescriptorSet[2];
            writes[0] = new VkWriteDescriptorSet {
                DstSet = descriptorSet,
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = &imageInfo
            };
            writes[1] = new VkWriteDescriptorSet {
                DstSet = descriptorSet,
                DstBinding = 1,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.StorageBuffer,
                BufferInfo = &bufferInfo
            };
            device.UpdateDescriptorSets(new ReadOnlySpan<VkWriteDescriptorSet>(writes, 2), default);

            var cmd = ctx.CommandBuffer;
            var extent = sceneTex.Extent;
            var beginInfo = new VkRenderPassBeginInfo {
                RenderPass = _renderPass,
                Framebuffer = sceneTex.GetFramebuffer(_renderPass),
                RenderArea = new VkRect2D(extent),
                ClearValueCount = 0,
                ClearValues = null
            };

            cmd.BeginRenderPass(in beginInfo, VkSubpassContents.Inline);
            cmd.BindPipeline(VkPipelineBindPoint.Graphics, _pipeline);

            var viewport = new VkViewport {
                X = 0f,
                Y = 0f,
                Width = extent.Width,
                Height = extent.Height,
                MinDepth = 0f,
                MaxDepth = 1f
            };
            cmd.SetViewport(0, new ReadOnlySpan<VkViewport>(in viewport));

            var scissor = new VkRect2D(extent);
            cmd.SetScissor(0, new ReadOnlySpan<VkRect2D>(in scissor));
            cmd.BindDescriptorSet(VkPipelineBindPoint.Graphics, _pipelineLayout, 0, descriptorSet, default);

            var push = new StampPush {
                OriginX = snap.OriginX,
                OriginZ = snap.OriginZ,
                InvSpanX = 1f / snap.SpanX,
                InvSpanZ = 1f / snap.SpanZ,
                MapWidth = snap.MapWidth,
                MapHeight = snap.MapHeight
            };
            var pushBytes = MemoryMarshal.AsBytes(new ReadOnlySpan<StampPush>(in push));
            cmd.PushConstants(
                _pipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                ByteSize.Zero,
                pushBytes);

            cmd.Draw(6, snap.DynEmitterCount, 0, 0);
            cmd.EndRenderPass();

            sceneTex.Color.SetMipLayout(0, VkImageLayout.ShaderReadOnlyOptimal);
            if (OperatingSystem.IsMacOS()) {
                var barrier = new VkImageMemoryBarrier {
                    SrcAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
                    DstAccessMask = VkAccessFlags.ShaderReadBit,
                    OldLayout = VkImageLayout.ShaderReadOnlyOptimal,
                    NewLayout = VkImageLayout.ShaderReadOnlyOptimal,
                    SrcQueueFamilyIndex = -1,
                    DstQueueFamilyIndex = -1,
                    Image = sceneTex.Color.Image,
                    SubresourceRange = new VkImageSubresourceRange {
                        AspectMask = VkImageAspectFlags.ColorBit,
                        BaseMipLevel = 0,
                        LevelCount = 1,
                        BaseArrayLayer = 0,
                        LayerCount = 1
                    }
                };
                cmd.PipelineBarrier(
                    VkPipelineStageFlags.ColorAttachmentOutputBit,
                    VkPipelineStageFlags.FragmentShaderBit,
                    VkDependencyFlags.None,
                    default,
                    default,
                    new ReadOnlySpan<VkImageMemoryBarrier>(in barrier));
            }
        }

        public void OnRenderTargetRebuilt(IRenderTarget target) {
        }

        public void Invalidate() {
            if (!_initialized || _device == null) {
                return;
            }

            var device = _device;
            foreach (var pool in _descriptorPools) {
                device.DestroyDescriptorPool(pool, device.VkAllocator);
            }

            _descriptorPools = [];

            if (_ssboMapped != null && _allocator != null) {
                _allocator.UnmapMemory(in _ssboMap);
                _allocator.FreeAllocation(in _ssbo);
                _ssboMapped = null;
                _ssbo = default;
            }

            device.DestroyPipeline(_pipeline, device.VkAllocator);
            device.DestroyRenderPass(_renderPass, device.VkAllocator);
            device.DestroyPipelineLayout(_pipelineLayout, device.VkAllocator);
            device.DestroyDescriptorSetLayout(_descriptorSetLayout, device.VkAllocator);
            device.DestroyShaderModule(_fragmentModule, device.VkAllocator);
            device.DestroyShaderModule(_vertexModule, device.VkAllocator);
            _initialized = false;
        }

        public void Dispose() {
            if (_disposed) {
                return;
            }

            _disposed = true;
            Invalidate();
        }

        private void EnsureInitialized(in FrameContext ctx, VkFormat colorFormat) {
            if (_initialized) {
                return;
            }

            var device = ctx.GraphicsDevice.Device;
            _device = device;
            _allocator = ctx.GraphicsDevice.Allocator;

            _renderPass = PostFxPassHelpers.CreateColorRenderPass(
                device,
                colorFormat,
                VkFormat.Undefined,
                VkAttachmentLoadOp.Load);

            var vertSource = ShaderSourceLoader.ReadShaderSource("RimLightRcStamp.vert.glsl");
            _vertexModule = PostFxPassHelpers.Compile(
                device,
                vertSource,
                RuntimeShaderStage.Vertex,
                "RimLightRcStamp.vert.glsl");
            _fragmentModule = PostFxPassHelpers.CompileFragment(device, "RimLightRcStamp.frag.glsl");

            var layoutBindings = stackalloc VkDescriptorSetLayoutBinding[2];
            layoutBindings[0] = new VkDescriptorSetLayoutBinding {
                Binding = 0,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.FragmentBit
            };
            layoutBindings[1] = new VkDescriptorSetLayoutBinding {
                Binding = 1,
                DescriptorType = VkDescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.VertexBit
            };
            _descriptorSetLayout = device.CreateDescriptorSetLayout(
                new DescriptorSetLayoutEx.CreateInfo {
                    Bindings = new Span<VkDescriptorSetLayoutBinding>(layoutBindings, 2)
                },
                device.VkAllocator);

            var pushRange = new VkPushConstantRange {
                StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                Offset = ByteSize.Zero,
                Size = ByteSize.Of(Marshal.SizeOf<StampPush>())
            };
            _pipelineLayout = device.CreatePipelineLayout(
                new ReadOnlySpan<VkDescriptorSetLayout>(in _descriptorSetLayout),
                new ReadOnlySpan<VkPushConstantRange>(in pushRange),
                device.VkAllocator);

            _pipeline = PostFxPassHelpers.CreateFullscreenPipeline(
                device,
                _renderPass,
                VkSampleCountFlags._1Bit,
                _vertexModule,
                _fragmentModule,
                _pipelineLayout,
                AdditiveRgbPreserveAlpha,
                "RimLight.RcStamp");

            var framesInFlight = Math.Max(1, ctx.RenderContext.FramesInFlight);
            _descriptorPools = new VkDescriptorPool[framesInFlight];
            var poolSizes = stackalloc VkDescriptorPoolSize[2];
            poolSizes[0] = new VkDescriptorPoolSize {
                Type = VkDescriptorType.CombinedImageSampler,
                DescriptorCount = 1
            };
            poolSizes[1] = new VkDescriptorPoolSize {
                Type = VkDescriptorType.StorageBuffer,
                DescriptorCount = 1
            };
            for (var i = 0; i < framesInFlight; i++) {
                _descriptorPools[i] = device.CreateDescriptorPool(
                    new VkDescriptorPoolCreateInfo {
                        MaxSets = 1,
                        PoolSizeCount = 2,
                        PoolSizes = poolSizes
                    },
                    device.VkAllocator);
            }

            var minAlign = (int)ctx.GraphicsDevice.PhysicalDevice.GetProperties().Limits
                .MinStorageBufferOffsetAlignment;
            var align = Math.Max(minAlign, 256);
            _ssboFrameStride = (FrameBufferBytes + align - 1) / align * align;

            var bufferCreateInfo = new VkBufferCreateInfo {
                Size = ByteSize.Of(_ssboFrameStride * framesInFlight),
                Usage = VkBufferUsageFlags.StorageBufferBit,
                SharingMode = VkSharingMode.Exclusive
            };
            var allocInfo = new AllocationInfo.CreateInfo {
                Preference = MemoryPreference.PreferCpu,
                RequiredProperties = VkMemoryPropertyFlags.HostVisibleBit | VkMemoryPropertyFlags.HostCoherentBit,
                PreferredProperties = VkMemoryPropertyFlags.HostVisibleBit | VkMemoryPropertyFlags.HostCoherentBit,
                Priority = 1f
            };
            _ssbo = _allocator.AllocateBufferChecked("RimLight.RcStamp.Ssbo", in bufferCreateInfo, in allocInfo);
            _ssboMap = new AllocationMapInfo(_ssbo.AllocationInfo) {
                Region = new MapRegion {
                    Offset = ByteSize.Zero,
                    Size = _ssbo.BufferSize
                }
            };
            _ssboMapped = (byte*)(void*)_allocator.MapMemory(in _ssboMap);
            _initialized = true;
        }
    }

    private sealed class RcJfaPass(RimLightRadianceFeature owner)
        : PostEffectPass(
            "RimLightRcJfa",
            "RimLightRcJfa.frag.glsl",
            [0],
            BlendState.Opaque,
            pushConstantSize: Marshal.SizeOf<JfaPush>(),
            maxPassesPerFrame: MaxJfaPasses) {
        public override void Record(in FrameContext ctx, object? featurePayload) {
            var frame = ctx.SubmissionFrameIndex;
            if (featurePayload is not FrameWork { Rc: { } snap } || (uint)frame >= (uint)owner._jfaA.Length) {
                return;
            }

            var jfaA = owner._jfaA[frame];
            var jfaB = owner._jfaB[frame];

            EnsureInitialized(in ctx, jfaA.ColorFormat);
            BeginFrame(frame);

            // Pass 0: seed 1/4-res JFA grid from _sceneTex -> jfaA
            var initPush = new JfaPush { JumpStep = 0f, IsFinalPass = 0f, FallbackSafeTexels = 0f };
            SetPushConstants(in initPush);
            SetInput(0, owner._sceneTex[frame]);
            RecordPass(ctx.CommandBuffer, frame, jfaA);

            var fallbackSafe = (snap.JfaMaxJump * 2 - 1) * 4f - 8f;
            var src = jfaA;
            var dst = jfaB;
            for (var step = snap.JfaMaxJump; step >= 1; step >>= 1) {
                var push = new JfaPush {
                    JumpStep = step,
                    IsFinalPass = step == 1 ? 1f : 0f,
                    FallbackSafeTexels = fallbackSafe
                };
                SetPushConstants(in push);
                SetInput(0, src);
                RecordPass(ctx.CommandBuffer, frame, dst);
                (src, dst) = (dst, src);
            }

            owner._jfaFinal[frame] = src;
        }
    }

    private sealed class RcCascadePass(RimLightRadianceFeature owner)
        : PostEffectPass(
            "RimLightRcCascade",
            "RimLightRcCascade.frag.glsl",
            [0, 1, 2, 3, 4],
            BlendState.Opaque,
            pushConstantSize: Marshal.SizeOf<CascadePush>(),
            maxPassesPerFrame: MaxCascades) {
        public override void Record(in FrameContext ctx, object? featurePayload) {
            var frame = ctx.SubmissionFrameIndex;
            if (featurePayload is not FrameWork { Rc: { } snap } || (uint)frame >= (uint)owner._sceneTex.Length) {
                return;
            }

            var sceneTex = owner._sceneTex[frame];
            var rcA = owner._rcA[frame];
            var rcB = owner._rcB[frame];

            EnsureInitialized(in ctx, rcA.ColorFormat);
            BeginFrame(frame);

            var prevGiFrame = owner._lastGiFrame;
            var usePrevGi = (uint)prevGiFrame < (uint)owner._giTargets.Length && snap.BounceStrength > 0.001f;
            var prevGiTex = usePrevGi ? owner._giTargets[prevGiFrame] : sceneTex;

            SetInput(0, sceneTex);
            SetInput(1, owner._jfaFinal[frame]);
            SetInput(3, prevGiTex);
            SetInput(4, snap.WorldGrid, sceneTex.Sampler);

            for (var c = snap.NumCascades - 1; c >= 0; c--) {
                var isTop = c == snap.NumCascades - 1;
                // Even cascades write rcA, odd write rcB -> final Cascade 0 always lands in rcA.
                var dst = (c & 1) == 0 ? rcA : rcB;
                var parent = (c & 1) == 0 ? rcB : rcA;
                SetInput(2, isTop ? sceneTex : parent);

                var push = new CascadePush {
                    OriginX = snap.OriginX,
                    OriginZ = snap.OriginZ,
                    SpanX = snap.SpanX,
                    SpanZ = snap.SpanZ,
                    SigmaDecay = snap.SigmaDecay,
                    IsTopCascade = isTop ? 1f : 0f,
                    BounceStrength = usePrevGi ? snap.BounceStrength : 0f,
                    CascadeIndex = c
                };
                SetPushConstants(in push);
                RecordPass(ctx.CommandBuffer, frame, dst);
            }
        }
    }

    private sealed class RcResolvePass(RimLightRadianceFeature owner)
        : PostEffectPass(
            "RimLightRcResolve",
            "RimLightRcResolve.frag.glsl",
            [0, 1],
            BlendState.Opaque,
            pushConstantSize: Marshal.SizeOf<ResolvePush>()) {
        public override void Record(in FrameContext ctx, object? featurePayload) {
            var frame = ctx.SubmissionFrameIndex;
            if (featurePayload is not FrameWork work || (uint)frame >= (uint)owner._giTargets.Length) {
                return;
            }

            // Capture the previously displayed GI into _giFadeSource via pointer swap (zero GPU copy)
            // before overwriting _giTargets[frame]; preserves partial fade if a second door closes mid-fade.
            if (work.CaptureFadeSource && owner._giFadeSource != null) {
                if ((uint)owner._lastDisplayFrame < (uint)owner._giDisplayTargets.Length) {
                    (owner._giFadeSource, owner._giDisplayTargets[owner._lastDisplayFrame]) =
                        (owner._giDisplayTargets[owner._lastDisplayFrame], owner._giFadeSource);
                } else if ((uint)owner._lastGiFrame < (uint)owner._giTargets.Length) {
                    (owner._giFadeSource, owner._giTargets[owner._lastGiFrame]) =
                        (owner._giTargets[owner._lastGiFrame], owner._giFadeSource);
                }
            }

            if (work.Rc is not { } snap) {
                return;
            }

            var giTarget = owner._giTargets[frame];
            SetInput(0, owner._rcA[frame]);
            SetInput(1, snap.WorldGrid, owner._sceneTex[frame].Sampler);
            var push = new ResolvePush {
                OriginX = snap.OriginX,
                OriginZ = snap.OriginZ,
                SpanX = snap.SpanX,
                SpanZ = snap.SpanZ
            };
            SetPushConstants(in push);
            Output = giTarget;
            base.Record(in ctx, featurePayload);

            owner._lastGiFrame = frame;
            if (work.FadeT >= 1f) {
                owner._giWrapper.GpuResource = giTarget.Color;
                owner._lastDisplayFrame = -1;
            }
        }
    }

    // Lightweight GI-only fade pass run briefly (~0.24s) after a door closes inside the GI window.
    // Blends downward from the frozen pre-close GI into the converged closed-door GI without re-running RC.
    private sealed class RcFadePass(RimLightRadianceFeature owner)
        : PostEffectPass(
            "RimLightRcFade",
            "RimLightRcFade.frag.glsl",
            [0, 1],
            BlendState.Opaque,
            pushConstantSize: Marshal.SizeOf<FadePush>()) {
        public override void Record(in FrameContext ctx, object? featurePayload) {
            var frame = ctx.SubmissionFrameIndex;
            if (featurePayload is not FrameWork work || (uint)frame >= (uint)owner._giDisplayTargets.Length) {
                return;
            }

            if (work.FadeT >= 1f) {
                if ((uint)owner._lastGiFrame < (uint)owner._giTargets.Length) {
                    owner._giWrapper.GpuResource = owner._giTargets[owner._lastGiFrame].Color;
                }

                owner._lastDisplayFrame = -1;
                return;
            }

            if ((uint)owner._lastGiFrame >= (uint)owner._giTargets.Length || owner._giFadeSource == null) {
                return;
            }

            var displayTarget = owner._giDisplayTargets[frame];
            SetInput(0, owner._giTargets[owner._lastGiFrame]);
            SetInput(1, owner._giFadeSource);
            var push = new FadePush { FadeT = work.FadeT };
            SetPushConstants(in push);
            Output = displayTarget;
            base.Record(in ctx, featurePayload);

            owner._giWrapper.GpuResource = displayTarget.Color;
            owner._lastDisplayFrame = frame;
        }
    }
}