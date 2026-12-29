using System.Runtime.InteropServices;
using Brutal.VulkanApi;
using RimWorld;
using RimWorld.Planet;
using RimWorldWaylith.Rendering;
using Verse;
using Waylith.Graphics;
using Waylith.Rendering;
using Waylith.Rendering.PostFx;

namespace RimLight.Rendering;

internal sealed class RimLightRenderFeature : IRenderFeature, IDisposable {
    private const int MipCount = 7;
    private static readonly int WaterOutputTexPropId = ShaderPropertyId.GetOrCreate("_WaterOutputTex");
    private static readonly int GiTexPropId = ShaderPropertyId.GetOrCreate("_RimLightGI");

    private sealed record FrameSnapshot(
        float BloomIntensity,
        float BloomThreshold,
        float BloomRadius,
        float Exposure,
        float TonemapEnabled,
        float Warmth,
        float Vignette,
        float VanillaSaturation,
        GpuTextureAllocation? EmissiveGrid,
        bool WaterSheenActive,
        bool WetnessActive,
        float Wetness,
        GpuTextureAllocation? WaterGrid,
        GpuTextureAllocation? WorldGrid,
        Texture? WaterOutputTexture,
        Texture? GiTexture,
        float CamCenterX,
        float CamCenterZ,
        float CamHalfHeight,
        float MapWidth,
        float MapHeight,
        float PointIntensity,
        float GradeShadowR,
        float GradeShadowG,
        float GradeShadowB,
        float GradeActive,
        float GradeHighR,
        float GradeHighG,
        float GradeHighB,
        float GradeSat);

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtractPush {
        public float Threshold;
        public float SoftKnee;
        public float BloomEnabled;
        public float UseEmissive;
        public float CamMinX;
        public float CamMaxZ;
        public float CamSizeX;
        public float CamSizeZ;
        public float MapWidth;
        public float MapHeight;
        public float PointIntensity;
        public float Pad0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UpsamplePush {
        public float TentRadius;
        public float Scatter;
        public float Pad0;
        public float Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompositePush {
        public float BloomIntensity;
        public float Exposure;
        public float TonemapEnabled;
        public float Vignette;
        public float Warmth;
        public float VanillaSaturation;
        public float WaterSheenActive;
        public float PointIntensity;
        public float CamMinX;
        public float CamMaxZ;
        public float CamSizeX;
        public float CamSizeZ;
        public float MapWidth;
        public float MapHeight;
        public float HasWaterOutput;
        public float Wetness;
        public float GradeShadowR;
        public float GradeShadowG;
        public float GradeShadowB;
        public float GradeActive;
        public float GradeHighR;
        public float GradeHighG;
        public float GradeHighB;
        public float GradeSat;
    }

    private readonly PostFxFeature _vanillaPostFx;
    private readonly CompositePass _vanillaComposite;
    private readonly IRenderPass[] _passes;

    private RenderTexture[,] _downMips = new RenderTexture[0, 0];
    private RenderTexture[,] _upMips = new RenderTexture[0, 0];
    private bool[] _bloomLayoutReady = [];
    private int _bloomBaseWidth;
    private int _bloomBaseHeight;
    private bool _bloomExtractedThisFrame;
    private bool _depthSampleableThisFrame;
    private bool _disposed;

    public bool IsActive {
        get {
            var s = RimLightMod.Settings;
            if (_disposed || !s.Enabled || !_vanillaPostFx.IsActive) {
                return false;
            }

            if (s.BloomEnabled || s.TonemapEnabled) {
                return true;
            }

            if (Current.ProgramState != ProgramState.Playing || !WorldRendererUtility.DrawingMap) {
                return false;
            }

            var map = Find.CurrentMap;
            var comp = map?.GetComponent<RimLightMapComponent>();
            if (map == null || comp == null) {
                return false;
            }

            return (s.LightingEnabled
                    && s.PointLightsEnabled
                    && s.PointLightIntensity > 0.001f
                    && comp.HasWater
                    && comp.GiWindowReady)
                   || (s.RainWetnessEnabled && s.RainWetnessStrength > 0.001f && comp.GroundWetness > 0.001f)
                   || (s.DayNightGradingEnabled && s.DayNightGradingStrength > 0.001f && IsDayNightGradingActive(map));
        }
    }

    public IReadOnlyList<IRenderPass> Passes => _passes;

    public RimLightRenderFeature(PostFxFeature vanillaPostFx, CompositePass vanillaComposite) {
        _vanillaPostFx = vanillaPostFx;
        _vanillaComposite = vanillaComposite;

        _passes = [
            new BloomExtractPass(this),
            new BloomDownsamplePass(this),
            new BloomUpsamplePass(this),
            new CompositeGradePass(this)
        ];
    }

    public object? CaptureFrame(in FrameTiming timing) {
        if (!IsActive) {
            return null;
        }

        var s = RimLightMod.Settings;
        GpuTextureAllocation? emissiveGrid = null;
        GpuTextureAllocation? waterGrid = null;
        GpuTextureAllocation? worldGrid = null;
        Texture? waterOutputTexture = null;
        Texture? giTexture = null;
        var waterSheenActive = false;
        var wetnessActive = false;
        var wetness = 0f;
        var camCenterX = 0f;
        var camCenterZ = 0f;
        var camHalfHeight = 0f;
        var mapWidth = 0f;
        var mapHeight = 0f;
        var gradeShadowR = 1f;
        var gradeShadowG = 1f;
        var gradeShadowB = 1f;
        var gradeActive = 0f;
        var gradeHighR = 1f;
        var gradeHighG = 1f;
        var gradeHighB = 1f;
        var gradeSat = 1f;

        if (Current.ProgramState == ProgramState.Playing && WorldRendererUtility.DrawingMap) {
            var map = Find.CurrentMap;
            var cam = Find.Camera;
            var comp = map?.GetComponent<RimLightMapComponent>();
            if (map != null && cam != null && comp != null) {
                var pos = cam.transform.position;
                camCenterX = pos.x;
                camCenterZ = pos.z;
                camHalfHeight = cam.orthographicSize;
                mapWidth = map.Size.x;
                mapHeight = map.Size.z;

                var usePointLights = s.LightingEnabled && s.PointLightsEnabled;
                if (s.BloomEnabled && usePointLights) {
                    emissiveGrid = comp.EmissiveGridTexture?.GpuResource;
                }

                // Defer reading _RimLightGI / _WaterOutputTex GpuResource to CompositeGradePass.Record on the
                // render thread so water GI sheen always binds the current frame's target (after Feature 0's
                // RcResolvePass/RcFadePass and any quality/aspect reallocation) with zero 1-frame lag.
                if (usePointLights &&
                    s.PointLightIntensity > 0.001f &&
                    comp.HasWater &&
                    comp.GiWindowReady &&
                    comp.WaterGridTexture?.GpuResource is { } wgGpu &&
                    GlobalShaderState.TryGetTexture(GiTexPropId, out var gt) &&
                    gt != null) {
                    waterSheenActive = true;
                    waterGrid = wgGpu;
                    giTexture = gt;
                    if (GlobalShaderState.TryGetTexture(WaterOutputTexPropId, out var wt) && wt != null) {
                        waterOutputTexture = wt;
                    }
                }

                var rawWetness = s.RainWetnessEnabled
                    ? comp.GroundWetness * s.RainWetnessStrength
                    : 0f;
                if (rawWetness > 0.001f &&
                    comp.WaterGridTexture?.GpuResource is { } wetWgGpu &&
                    comp.WorldGridTexture?.GpuResource is { } worldGpu) {
                    wetnessActive = true;
                    wetness = Math.Clamp(rawWetness, 0f, 1.5f);
                    waterGrid = wetWgGpu;
                    worldGrid = worldGpu;
                }

                if (s.DayNightGradingEnabled) {
                    (gradeShadowR, gradeShadowG, gradeShadowB, gradeHighR, gradeHighG, gradeHighB, gradeSat,
                        gradeActive) = ComputeDayNightGrading(map, s.DayNightGradingStrength);
                }
            }
        }

        return new FrameSnapshot(
            BloomIntensity: s.BloomEnabled ? s.BloomIntensity : 0f,
            BloomThreshold: s.BloomThreshold,
            BloomRadius: s.BloomRadius,
            Exposure: s.TonemapEnabled ? s.Exposure : 1f,
            TonemapEnabled: s.TonemapEnabled ? 1f : 0f,
            Warmth: s.TonemapEnabled ? s.Warmth : 0f,
            Vignette: s.TonemapEnabled ? s.Vignette : 0f,
            VanillaSaturation: _vanillaComposite.Saturation,
            EmissiveGrid: emissiveGrid,
            WaterSheenActive: waterSheenActive,
            WetnessActive: wetnessActive,
            Wetness: wetness,
            WaterGrid: waterGrid,
            WorldGrid: worldGrid,
            WaterOutputTexture: waterOutputTexture,
            GiTexture: giTexture,
            CamCenterX: camCenterX,
            CamCenterZ: camCenterZ,
            CamHalfHeight: camHalfHeight,
            MapWidth: mapWidth,
            MapHeight: mapHeight,
            PointIntensity: s.PointLightIntensity,
            GradeShadowR: gradeShadowR,
            GradeShadowG: gradeShadowG,
            GradeShadowB: gradeShadowB,
            GradeActive: gradeActive,
            GradeHighR: gradeHighR,
            GradeHighG: gradeHighG,
            GradeHighB: gradeHighB,
            GradeSat: gradeSat);
    }

    public void OnRenderTargetRebuilt(IRenderTarget renderTarget) {
        DisposeBloomTargets();
        foreach (var pass in _passes) {
            pass.OnRenderTargetRebuilt(renderTarget);
        }
    }

    public void Dispose() {
        if (_disposed) {
            return;
        }

        _disposed = true;
        DisposeBloomTargets();
        foreach (var pass in _passes) {
            pass.Dispose();
        }
    }

    private static bool IsDayNightGradingActive(Map map) =>
        map.Biome?.disableSkyLighting != true
        && (map.skyManager.CurSkyGlow < 0.34f || GenCelestial.CurCelestialSunGlow(map) < 0.94f);

    private static (float sr, float sg, float sb, float hr, float hg, float hb, float sat, float active)
        ComputeDayNightGrading(Map map, float strength) {
        if (strength <= 0.001f || map.Biome?.disableSkyLighting == true) {
            return (1f, 1f, 1f, 1f, 1f, 1f, 1f, 0f);
        }

        var celestialGlow = Math.Clamp(GenCelestial.CurCelestialSunGlow(map), 0f, 1f);
        var curSkyGlow = Math.Clamp(map.skyManager.CurSkyGlow, 0f, 1f);
        var dayPercent = GenLocalDate.DayPercent(map);

        // Smooth periodic morning (0) <-> evening (1) blend with zero discontinuity across noon or midnight.
        var duskBlend = 0.5f - 0.5f * MathF.Sin(dayPercent * MathF.Tau);

        // Twilight bell peaks across RimWorld's horizon transition (celestialGlow ~0.35..0.62) where vanilla
        // shadow strength dips to 0, then hands off smoothly to LightOverlay's directional sunlit/shadow tint.
        var twilightRaw = SmoothStep(0.04f, 0.35f, celestialGlow) * (1f - SmoothStep(0.62f, 0.94f, celestialGlow));

        // Attenuate golden-hour warmth during precipitation or eclipses. Do NOT use CurSky.colors.shadow here:
        // even vanilla Clear weather sets skyColorsDusk.shadow to (0.955, 0.886, 0.914), which would falsely
        // crush clear sunset atmosphere.
        var precip = Math.Clamp(MathF.Max(map.weatherManager.RainRate, map.weatherManager.SnowRate), 0f, 1f);
        var eclipseClarity = Math.Clamp(curSkyGlow / MathF.Max(celestialGlow, 0.05f), 0f, 1f);
        var sunClarity = eclipseClarity * (1f - 0.65f * precip);

        var twilight = twilightRaw * sunClarity;
        var night = (1f - SmoothStep(0.05f, 0.34f, curSkyGlow)) * (1f - twilight * 0.65f);

        var total = twilight + night;
        if (total <= 0.001f) {
            return (1f, 1f, 1f, 1f, 1f, 1f, 1f, 0f);
        }

        // Dawn: fresh rosy-peach sunrise + crisp misty blue-lavender shadows (distinct from vanilla's orange dusk)
        // Dusk: rich golden-amber sunset + deep twilight indigo-violet shadows
        var twShadowR = Lerp(0.76f, 0.78f, duskBlend);
        var twShadowG = Lerp(0.88f, 0.80f, duskBlend);
        var twShadowB = Lerp(1.32f, 1.30f, duskBlend);
        var twHighR = Lerp(1.18f, 1.32f, duskBlend);
        var twHighG = Lerp(1.00f, 0.98f, duskBlend);
        var twHighB = Lerp(0.96f, 0.64f, duskBlend);
        var twSat = Lerp(1.05f, 1.10f, duskBlend);

        // Night: cool moonlit indigo shadows while keeping bright indoor firelight/lamps cozy and warm
        const float nShadowR = 0.76f;
        const float nShadowG = 0.88f;
        const float nShadowB = 1.28f;
        const float nHighR = 1.06f;
        const float nHighG = 1.01f;
        const float nHighB = 0.92f;
        const float nSat = 0.94f;

        var invTotal = 1f / MathF.Max(total, 1f);
        var wTw = twilight * invTotal;
        var wNi = night * invTotal;
        var wNeutral = MathF.Max(0f, 1f - wTw - wNi);

        var sr = wNeutral + twShadowR * wTw + nShadowR * wNi;
        var sg = wNeutral + twShadowG * wTw + nShadowG * wNi;
        var sb = wNeutral + twShadowB * wTw + nShadowB * wNi;
        var hr = wNeutral + twHighR * wTw + nHighR * wNi;
        var hg = wNeutral + twHighG * wTw + nHighG * wNi;
        var hb = wNeutral + twHighB * wTw + nHighB * wNi;
        var sat = wNeutral + twSat * wTw + nSat * wNi;

        var s = Math.Clamp(strength, 0f, 1.5f);
        sr = MathF.Max(0.4f, 1f + (sr - 1f) * s);
        sg = MathF.Max(0.4f, 1f + (sg - 1f) * s);
        sb = MathF.Max(0.4f, 1f + (sb - 1f) * s);
        hr = MathF.Max(0.4f, 1f + (hr - 1f) * s);
        hg = MathF.Max(0.4f, 1f + (hg - 1f) * s);
        hb = MathF.Max(0.4f, 1f + (hb - 1f) * s);
        sat = Math.Clamp(1f + (sat - 1f) * s, 0.7f, 1.3f);

        return (sr, sg, sb, hr, hg, hb, sat, 1f);
    }

    private static float SmoothStep(float edge0, float edge1, float x) {
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private RenderTexture? GetSceneColor(int frameIndex) => _vanillaComposite.Source?.Invoke(frameIndex);

    private void EnsureBloomTargets(in FrameContext ctx) {
        var framesInFlight = Math.Max(1, ctx.RenderContext.FramesInFlight);
        var baseW = Math.Max(1, ctx.Extent.Width / 2);
        var baseH = Math.Max(1, ctx.Extent.Height / 2);

        if (_downMips.GetLength(0) == framesInFlight && _bloomBaseWidth == baseW && _bloomBaseHeight == baseH) {
            return;
        }

        DisposeBloomTargets();
        _bloomBaseWidth = baseW;
        _bloomBaseHeight = baseH;
        _downMips = new RenderTexture[framesInFlight, MipCount];
        _upMips = new RenderTexture[framesInFlight, MipCount - 1];
        _bloomLayoutReady = new bool[framesInFlight];

        for (var f = 0; f < framesInFlight; f++) {
            var w = baseW;
            var h = baseH;
            for (var m = 0; m < MipCount; m++) {
                _downMips[f, m] = new RenderTexture(
                    w,
                    h,
                    VkFormat.R16G16B16A16SFloat,
                    name: $"RimLightBloomDown_{f}_{m}");

                if (m < MipCount - 1) {
                    _upMips[f, m] = new RenderTexture(
                        w,
                        h,
                        VkFormat.R16G16B16A16SFloat,
                        name: $"RimLightBloomUp_{f}_{m}");
                }

                w = Math.Max(1, w / 2);
                h = Math.Max(1, h / 2);
            }
        }
    }

    private void DisposeBloomTargets() {
        foreach (var rt in _downMips) {
            rt.Dispose();
        }

        foreach (var rt in _upMips) {
            rt.Dispose();
        }

        _downMips = new RenderTexture[0, 0];
        _upMips = new RenderTexture[0, 0];
        _bloomLayoutReady = [];
        _bloomBaseWidth = 0;
        _bloomBaseHeight = 0;
        _bloomExtractedThisFrame = false;
        _depthSampleableThisFrame = false;
    }

    private sealed class BloomExtractPass(RimLightRenderFeature owner)
        : PostEffectPass(
            "RimLightBloomExtract",
            "RimLightBloomExtract.frag.glsl",
            [0, 1],
            BlendState.Opaque,
            pushConstantSize: Marshal.SizeOf<ExtractPush>()) {
        public override void Record(in FrameContext ctx, object? featurePayload) {
            owner._bloomExtractedThisFrame = false;
            owner._depthSampleableThisFrame = false;
            if (featurePayload is not FrameSnapshot snapshot) {
                return;
            }

            var frame = ctx.SubmissionFrameIndex;
            var scene = owner.GetSceneColor(frame);
            if (scene == null) {
                return;
            }

            // Transition MapMainPass reverse-Z depth outside the swapchain render pass so CompositeGradePass
            // can mask upright 3D cutouts (pawns, trees, walls, furniture) for water GI sheen and rain wetness.
            if ((snapshot.WaterSheenActive || snapshot.WetnessActive) && scene.HasDepth && scene.Depth != null) {
                var depthAspect = scene.DepthFormat is VkFormat.D24UNormS8UInt
                    or VkFormat.D32SFloatS8UInt
                    or VkFormat.D16UNormS8UInt
                    ? VkImageAspectFlags.DepthBit | VkImageAspectFlags.StencilBit
                    : VkImageAspectFlags.DepthBit;
                var depthBarrier = new VkImageMemoryBarrier {
                    SrcAccessMask = VkAccessFlags.DepthStencilAttachmentWriteBit,
                    DstAccessMask = VkAccessFlags.ShaderReadBit,
                    OldLayout = VkImageLayout.DepthStencilAttachmentOptimal,
                    NewLayout = VkImageLayout.ShaderReadOnlyOptimal,
                    SrcQueueFamilyIndex = -1,
                    DstQueueFamilyIndex = -1,
                    Image = scene.Depth.Image,
                    SubresourceRange = new VkImageSubresourceRange {
                        AspectMask = depthAspect,
                        BaseMipLevel = 0,
                        LevelCount = 1,
                        BaseArrayLayer = 0,
                        LayerCount = 1
                    }
                };
                ctx.CommandBuffer.PipelineBarrier(
                    VkPipelineStageFlags.EarlyFragmentTestsBit | VkPipelineStageFlags.LateFragmentTestsBit,
                    VkPipelineStageFlags.FragmentShaderBit,
                    VkDependencyFlags.None,
                    default,
                    default,
                    new ReadOnlySpan<VkImageMemoryBarrier>(in depthBarrier));
                owner._depthSampleableThisFrame = true;
            }

            owner.EnsureBloomTargets(in ctx);

            var bloomEnabled = snapshot.BloomIntensity > 0.001f;
            if (!bloomEnabled && owner._bloomLayoutReady[frame]) {
                return;
            }

            var useEmissive = bloomEnabled && snapshot.EmissiveGrid != null && snapshot.CamHalfHeight > 0.01f;
            var aspect = (float)ctx.Extent.Width / Math.Max(1, ctx.Extent.Height);
            var halfW = snapshot.CamHalfHeight * aspect;

            SetInput(0, scene.Color, owner._vanillaComposite.Sampler);
            SetInput(1, useEmissive ? snapshot.EmissiveGrid! : scene.Color, owner._vanillaComposite.Sampler);

            var push = new ExtractPush {
                Threshold = snapshot.BloomThreshold,
                SoftKnee = Math.Min(snapshot.BloomThreshold * 0.5f, 0.25f),
                BloomEnabled = bloomEnabled ? 1f : 0f,
                UseEmissive = useEmissive ? 1f : 0f,
                CamMinX = snapshot.CamCenterX - halfW,
                CamMaxZ = snapshot.CamCenterZ + snapshot.CamHalfHeight,
                CamSizeX = halfW * 2f,
                CamSizeZ = snapshot.CamHalfHeight * 2f,
                MapWidth = snapshot.MapWidth,
                MapHeight = snapshot.MapHeight,
                PointIntensity = snapshot.PointIntensity
            };
            SetPushConstants(in push);

            // When Bloom is off on the initial frame, clear _upMips[frame, 0] directly so CompositeGradePass reads valid black.
            Output = bloomEnabled ? owner._downMips[frame, 0] : owner._upMips[frame, 0];
            base.Record(in ctx, featurePayload);

            if (!bloomEnabled) {
                owner._bloomLayoutReady[frame] = true;
            }

            owner._bloomExtractedThisFrame = bloomEnabled;
        }
    }

    private sealed class BloomDownsamplePass(RimLightRenderFeature owner)
        : PostEffectPass(
            "RimLightBloomDown",
            "RimLightBloomDown.frag.glsl",
            [0],
            BlendState.Opaque,
            maxPassesPerFrame: MipCount - 1) {
        public override void Record(in FrameContext ctx, object? featurePayload) {
            if (!owner._bloomExtractedThisFrame) {
                return;
            }

            var frame = ctx.SubmissionFrameIndex;
            EnsureInitialized(in ctx, owner._downMips[frame, 0].ColorFormat);
            BeginFrame(frame);

            for (var m = 1; m < MipCount; m++) {
                SetInput(0, owner._downMips[frame, m - 1]);
                RecordPass(ctx.CommandBuffer, frame, owner._downMips[frame, m]);
            }
        }
    }

    private sealed class BloomUpsamplePass(RimLightRenderFeature owner)
        : PostEffectPass(
            "RimLightBloomUp",
            "RimLightBloomUp.frag.glsl",
            [0, 1],
            BlendState.Opaque,
            pushConstantSize: Marshal.SizeOf<UpsamplePush>(),
            maxPassesPerFrame: MipCount - 1) {
        public override void Record(in FrameContext ctx, object? featurePayload) {
            if (!owner._bloomExtractedThisFrame || featurePayload is not FrameSnapshot snapshot) {
                return;
            }

            var frame = ctx.SubmissionFrameIndex;
            EnsureInitialized(in ctx, owner._upMips[frame, 0].ColorFormat);
            BeginFrame(frame);

            var tentRadius = Math.Clamp(0.85f + snapshot.BloomRadius * 0.65f, 0.50f, 3.00f);
            var broadScatter = Math.Clamp(0.58f + snapshot.BloomRadius * 0.16f, 0.45f, 0.90f);

            for (var m = MipCount - 2; m >= 0; m--) {
                var lowSrc = m == MipCount - 2 ? owner._downMips[frame, MipCount - 1] : owner._upMips[frame, m + 1];
                // Keep m = 0, 1 as pure tent upsamples (scatter = 1.0) so bloom is composed strictly of broad
                // optical veiling glare (mips 2..6) rather than a dense unblurred dot stamped on the tile center.
                var push = new UpsamplePush {
                    TentRadius = tentRadius,
                    Scatter = m <= 1 ? 1.0f : broadScatter
                };
                SetPushConstants(in push);
                SetInput(0, lowSrc);
                SetInput(1, owner._downMips[frame, m]);
                RecordPass(ctx.CommandBuffer, frame, owner._upMips[frame, m]);
            }

            owner._bloomLayoutReady[frame] = true;
        }
    }

    private sealed class CompositeGradePass(RimLightRenderFeature owner)
        : PostEffectPass(
            "RimLightComposite",
            "RimLightComposite.frag.glsl",
            [0, 1, 2, 3, 4, 5, 6],
            BlendState.Opaque,
            pushConstantSize: Marshal.SizeOf<CompositePush>()) {
        public override bool PreBackbuffer => false;

        public override void OnRenderTargetRebuilt(IRenderTarget target) => Invalidate();

        public override void Record(in FrameContext ctx, object? featurePayload) {
            if (featurePayload is not FrameSnapshot snapshot) {
                return;
            }

            var frame = ctx.SubmissionFrameIndex;
            var scene = owner.GetSceneColor(frame);
            if (scene == null || !owner._bloomLayoutReady[frame]) {
                return;
            }

            var sampler = owner._vanillaComposite.Sampler;
            var canSampleSurface = owner._depthSampleableThisFrame && snapshot.CamHalfHeight > 0.01f;
            var giGpu = snapshot.GiTexture?.GpuResource;
            var waterOutputGpu = snapshot.WaterOutputTexture?.GpuResource;
            var waterSheen = canSampleSurface
                             && snapshot.WaterSheenActive
                             && snapshot.WaterGrid != null
                             && giGpu != null;
            var wetnessActive = canSampleSurface
                                && snapshot.WetnessActive
                                && snapshot.WaterGrid != null
                                && snapshot.WorldGrid != null;
            var needsDepth = waterSheen || wetnessActive;
            var aspect = (float)ctx.Extent.Width / Math.Max(1, ctx.Extent.Height);
            var halfW = snapshot.CamHalfHeight * aspect;

            SetInput(0, scene.Color, sampler);
            SetInput(1, owner._upMips[frame, 0]);
            SetInput(2, needsDepth ? scene.DepthSampleView : scene.Color.ImageView, sampler);
            SetInput(3, waterSheen && waterOutputGpu != null ? waterOutputGpu : scene.Color, sampler);
            SetInput(4, needsDepth && snapshot.WaterGrid != null ? snapshot.WaterGrid : scene.Color, sampler);
            SetInput(5, waterSheen && giGpu != null ? giGpu : scene.Color, sampler);
            SetInput(6, wetnessActive && snapshot.WorldGrid != null ? snapshot.WorldGrid : scene.Color, sampler);

            var push = new CompositePush {
                BloomIntensity = snapshot.BloomIntensity,
                Exposure = snapshot.Exposure,
                TonemapEnabled = snapshot.TonemapEnabled,
                Vignette = snapshot.Vignette,
                Warmth = snapshot.Warmth,
                VanillaSaturation = snapshot.VanillaSaturation,
                WaterSheenActive = waterSheen ? 1f : 0f,
                PointIntensity = snapshot.PointIntensity,
                CamMinX = snapshot.CamCenterX - halfW,
                CamMaxZ = snapshot.CamCenterZ + snapshot.CamHalfHeight,
                CamSizeX = halfW * 2f,
                CamSizeZ = snapshot.CamHalfHeight * 2f,
                MapWidth = snapshot.MapWidth,
                MapHeight = snapshot.MapHeight,
                HasWaterOutput = waterSheen && waterOutputGpu != null ? 1f : 0f,
                Wetness = wetnessActive ? snapshot.Wetness : 0f,
                GradeShadowR = snapshot.GradeShadowR,
                GradeShadowG = snapshot.GradeShadowG,
                GradeShadowB = snapshot.GradeShadowB,
                GradeActive = snapshot.GradeActive,
                GradeHighR = snapshot.GradeHighR,
                GradeHighG = snapshot.GradeHighG,
                GradeHighB = snapshot.GradeHighB,
                GradeSat = snapshot.GradeSat
            };
            SetPushConstants(in push);
            RecordInline(in ctx, ctx.RenderPass, ctx.SampleCount);
        }
    }
}