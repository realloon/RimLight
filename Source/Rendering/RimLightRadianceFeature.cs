using System.Runtime.InteropServices;
using Brutal;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;
using Verse;
using Waylith.Graphics;
using Waylith.Rendering;
using Waylith.Rendering.PostFx;

namespace RimLight.Rendering;

internal sealed class RimLightRadianceFeature : IRenderFeature, IDisposable {
    private const int MaxJfaPasses = 7; // 1 seed init + up to 6 jump steps (32..1 at 1024 Ultra)
    private const int MaxCascades = 6; // 4 (Performance 256), 5 (Standard 512), 6 (Ultra 1024)
    private const float MaxOpticalDepth = 5.2f; // matches MAX_OPTICAL_DEPTH in RimLightRcCascade.frag.glsl
    private const int BounceRefineCount = 2;
    private const int BounceCooldownFrames = 2;

    private static readonly int GiTexPropId = ShaderPropertyId.GetOrCreate("_RimLightGI");

    private sealed record RcSnapshot(
        GpuTextureAllocation WorldGrid,
        GpuTextureAllocation EmissiveGrid,
        ProjectileLightGpu[] DynEmitters,
        int DynEmitterCount,
        int CascadeW,
        int CascadeH,
        int NumCascades,
        int CascadeStart,
        int CascadeEnd,
        int JfaMaxJump,
        float OriginX,
        float OriginZ,
        float SpanX,
        float SpanZ,
        float BounceStrength,
        float SigmaDecay,
        float MapWidth,
        float MapHeight,
        bool IsNewSolve,
        bool ReuseSceneAndJfa,
        bool RunResolve);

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
    private RenderTexture?[] _jfaFinal = [];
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
    private bool _needsPrimarySolve;
    private bool _hasCachedScene;
    private int _bounceRefinesLeft;
    private int _bounceCooldown;
    private RcSnapshot? _inFlightStage2;
    private RcSnapshot? _inFlightStage3;
    private bool _inFlightCaptureFadeSource;
    private bool _pendingCaptureFadeSource;
    private int _lastSceneSlot = -1;
    private int _lastRcSlot = -1;
    private int _lastGiSlot = -1;
    private int _lastDisplayFrame = -1;
    private bool _reusedSceneThisFrame;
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
        if (!IsActive || !RimLightPipeline.TryGetActiveMap(out var map)) {
            ResetState();
            return null;
        }

        var comp = map.GetComponent<RimLightMapComponent>();
        if (comp == null) {
            ResetState();
            return null;
        }

        var worldGpu = comp.WorldGridTexture?.GpuResource;
        var emissiveGpu = comp.EmissiveGridTexture?.GpuResource;
        if (!comp.GiWindowReady || worldGpu == null || emissiveGpu == null) {
            ResetSolveState();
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
        var reloadChanged = _lastReloadVersion != reloadVersion;
        var sceneInputsChanged = mapChanged
                                 || _lastWorldVersion != comp.WorldGridVersion
                                 || _lastEmissiveVersion != comp.EmissiveGridVersion
                                 || windowChanged
                                 || MathF.Abs(s.PointLightRadiusScale - _lastRadiusScale) > 0.0001f
                                 || reloadChanged;
        var bounceChanged = MathF.Abs(s.IndirectBounce - _lastBounce) > 0.0001f;
        var hasBounce = s.IndirectBounce > 0.001f;

        if (mapChanged || aspectChanged) {
            _giFadeProgress = 1f;
            _fadeDisplayActive = false;
            _pendingCaptureFadeSource = false;
            _inFlightCaptureFadeSource = false;
            _inFlightStage2 = null;
            _inFlightStage3 = null;
            _lastDoorClosedVersion = comp.DoorClosedVersion;
        } else if (_lastDoorClosedVersion != comp.DoorClosedVersion) {
            _lastDoorClosedVersion = comp.DoorClosedVersion;
            if (_hasPrevGi) {
                _pendingCaptureFadeSource = true;
            }
        }

        var paused = Find.TickManager.Paused;
        var dynCount = comp.DynamicLightCount;
        var activeProjectiles = dynCount > 0 && (!paused || dynCount != _lastDynCount);

        // Abort an in-flight static slice if shaders reloaded or live projectiles require 0-latency single-frame output.
        if ((_inFlightStage2 != null || _inFlightStage3 != null) && (reloadChanged || activeProjectiles)) {
            _inFlightStage2 = null;
            _inFlightStage3 = null;
            _pendingCaptureFadeSource |= _inFlightCaptureFadeSource;
            _inFlightCaptureFadeSource = false;
        }

        // Static updates split across 3 frames (when a valid previous GI exists) and pace bounce refinements
        // while reusing cached Scene + JFA. Dynamic projectiles and target reallocations solve in 1 frame.
        if (sceneInputsChanged) {
            _needsPrimarySolve = true;
            _bounceRefinesLeft = hasBounce ? BounceRefineCount : 0;
            _bounceCooldown = _hasPrevGi && !mapChanged && !aspectChanged ? BounceCooldownFrames : 0;
            _hasCachedScene = false;
        } else if (bounceChanged) {
            _bounceRefinesLeft = hasBounce ? Math.Max(_bounceRefinesLeft, BounceRefineCount) : 1;
            _bounceCooldown = 0;
        }

        if (dynCount > 0) {
            if (activeProjectiles) {
                _needsPrimarySolve = true;
                _bounceRefinesLeft = 0;
                _bounceCooldown = 0;
                _hasCachedScene = false;
            }

            _hadDynamicLights = true;
        } else if (_hadDynamicLights) {
            _hadDynamicLights = false;
            _needsPrimarySolve = true;
            _bounceRefinesLeft = hasBounce ? 1 : 0;
            _bounceCooldown = BounceCooldownFrames;
            _hasCachedScene = false;
        }

        _lastDynCount = dynCount;

        // Finish remaining stages of an in-flight 3-frame solve before starting newer static changes (prevents starvation).
        // Refresh WorldGrid/EmissiveGrid from the current frame so deferred Texture2D.Apply() disposal can never cause UAF.
        if (_inFlightStage2 is { } stage2Snap) {
            _inFlightStage2 = null;
            var stage2FadeT = StepDoorFade(startNewFade: false, paused);
            var liveStage2 = stage2Snap with { WorldGrid = worldGpu, EmissiveGrid = emissiveGpu };
            return new FrameWork(liveStage2, CaptureFadeSource: false, stage2FadeT);
        }

        if (_inFlightStage3 is { } stage3Snap) {
            _inFlightStage3 = null;
            var stage3CaptureFade = _inFlightCaptureFadeSource;
            _inFlightCaptureFadeSource = false;
            var stage3FadeT = StepDoorFade(stage3CaptureFade, paused);
            var liveStage3 = stage3Snap with { WorldGrid = worldGpu, EmissiveGrid = emissiveGpu };
            return new FrameWork(liveStage3, stage3CaptureFade, stage3FadeT);
        }

        var runSolve = false;
        var reuseSceneAndJfa = false;
        if (_needsPrimarySolve) {
            runSolve = true;
            _needsPrimarySolve = false;
        } else if (_bounceRefinesLeft > 0) {
            if (_bounceCooldown > 0) {
                _bounceCooldown--;
            } else {
                runSolve = true;
                reuseSceneAndJfa = _hasCachedScene;
                _bounceRefinesLeft--;
                if (_bounceRefinesLeft > 0) {
                    _bounceCooldown = BounceCooldownFrames;
                }
            }
        }

        // Reuse cached GI when steady or idling between bounce refinements.
        if (!runSolve) {
            var wasFadeActive = _fadeDisplayActive;
            var idleFadeT = StepDoorFade(startNewFade: false, paused);
            if (!wasFadeActive) {
                return null;
            }

            if (idleFadeT >= 1f) {
                return new FrameWork(null, CaptureFadeSource: false, FadeT: 1f);
            }

            return paused
                ? null
                : new FrameWork(null, CaptureFadeSource: false, FadeT: idleFadeT);
        }

        if (mapChanged || aspectChanged) {
            _lastMap = map;
            _hasPrevGi = false;
        }

        var hadValidPrevGi = _hasPrevGi;
        var bounce = hadValidPrevGi ? s.IndirectBounce : 0f;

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
        _hasCachedScene = dynCount == 0;

        var staging = _dynEmitterStagingRing[_frameRingCursor++ & 3];
        if (dynCount > 0) {
            comp.ActiveDynamicLights.CopyTo(staging);
        }

        var sigmaDecay = 0.065f / MathF.Max(s.PointLightRadiusScale, 0.35f);
        var majorTex = Math.Max(cascadeW, cascadeH);
        var maxCascades = majorTex <= 256 ? 4 : majorTex >= 1024 ? 6 : 5;
        var numCascades = ComputeActiveCascades(maxCascades, spanX / cascadeW, sigmaDecay);
        var jfaMaxJump = majorTex <= 256 ? 8 : majorTex >= 1024 ? 32 : 16;

        // Never slice when targets are created/reallocated (DisposeTargets clears _giWrapper until Resolve runs).
        var sliceAcross3Frames = hadValidPrevGi && dynCount == 0 && numCascades >= 3;
        var solveCapturesFade = _pendingCaptureFadeSource;
        _pendingCaptureFadeSource = false;

        if (sliceAcross3Frames) {
            // Balanced 3-frame split:
            //   Frame 1: Seed + JFA + top cascade (c = N-1)
            //   Frame 2: heaviest sub-top cascade (c = N-2, 4-ray Bilinear Fix)
            //   Frame 3: remaining lower cascades (c = N-3..0) + Resolve
            var top = numCascades - 1;
            var subTop = numCascades - 2;
            var stage1Snap = new RcSnapshot(
                worldGpu,
                emissiveGpu,
                staging,
                dynCount,
                cascadeW,
                cascadeH,
                numCascades,
                CascadeStart: top,
                CascadeEnd: top,
                jfaMaxJump,
                originX,
                originZ,
                spanX,
                spanZ,
                bounce,
                sigmaDecay,
                map.Size.x,
                map.Size.z,
                IsNewSolve: true,
                ReuseSceneAndJfa: reuseSceneAndJfa,
                RunResolve: false);

            _inFlightStage2 = stage1Snap with {
                CascadeStart = subTop,
                CascadeEnd = subTop,
                IsNewSolve = false,
                ReuseSceneAndJfa = true,
                RunResolve = false
            };
            _inFlightStage3 = stage1Snap with {
                CascadeStart = subTop - 1,
                CascadeEnd = 0,
                IsNewSolve = false,
                ReuseSceneAndJfa = true,
                RunResolve = true
            };
            _inFlightCaptureFadeSource = solveCapturesFade;
            var stage1FadeT = StepDoorFade(startNewFade: false, paused);
            return new FrameWork(stage1Snap, CaptureFadeSource: false, stage1FadeT);
        }

        var fadeT = StepDoorFade(solveCapturesFade, paused);
        var rcSnap = new RcSnapshot(
            worldGpu,
            emissiveGpu,
            staging,
            dynCount,
            cascadeW,
            cascadeH,
            numCascades,
            CascadeStart: numCascades - 1,
            CascadeEnd: 0,
            jfaMaxJump,
            originX,
            originZ,
            spanX,
            spanZ,
            bounce,
            sigmaDecay,
            map.Size.x,
            map.Size.z,
            IsNewSolve: true,
            ReuseSceneAndJfa: reuseSceneAndJfa,
            RunResolve: true);

        return new FrameWork(rcSnap, solveCapturesFade, fadeT);
    }

    public void OnRenderTargetRebuilt(IRenderTarget renderTarget) {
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

    private static int ComputeActiveCascades(int maxCascades, float texelWorld, float sigmaDecay) {
        var maxReach = MaxOpticalDepth / sigmaDecay;
        var baseTiles = MathF.Min(texelWorld, 0.32f);
        var count = maxCascades;
        while (count > 1) {
            var top = count - 1;
            var topTMin = baseTiles * ((1 << (2 * top)) - 1) / 3f;
            if (topTMin < maxReach) {
                break;
            }

            count--;
        }

        return count;
    }

    private float StepDoorFade(bool startNewFade, bool paused) {
        if (startNewFade) {
            _giFadeProgress = 0f;
            _fadeDisplayActive = true;
        } else if (_giFadeProgress < 1f && !paused) {
            _giFadeProgress = RimLightMapComponent.AdvanceDoorFade(_giFadeProgress);
        }

        var fadeT = RimLightMapComponent.SmoothDoorFade(_giFadeProgress);
        if (fadeT >= 1f) {
            _fadeDisplayActive = false;
        }

        return fadeT;
    }

    private void ResetSolveState() {
        _lastDynCount = 0;
        _hasPrevGi = false;
        _hadDynamicLights = false;
        _needsPrimarySolve = false;
        _hasCachedScene = false;
        _bounceRefinesLeft = 0;
        _bounceCooldown = 0;
        _inFlightStage2 = null;
        _inFlightStage3 = null;
        _inFlightCaptureFadeSource = false;
        _pendingCaptureFadeSource = false;
        _giFadeProgress = 1f;
        _fadeDisplayActive = false;
    }

    private void ResetState() {
        _lastMap = null;
        _lastWorldVersion = -1;
        _lastDoorClosedVersion = -1;
        _lastEmissiveVersion = -1;
        _lastReloadVersion = -1;
        ResetSolveState();
    }

    private void EnsureTargets(in FrameContext ctx, int cascadeW, int cascadeH) {
        var framesInFlight = Math.Max(1, ctx.RenderContext.FramesInFlight);
        if (_giDisplayTargets.Length == framesInFlight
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
        // Cross-frame cached & 3-frame sliced targets use framesInFlight + 1 slots so writes never race with reads.
        var cacheSlots = framesInFlight + 1;

        _sceneTex = new RenderTexture[cacheSlots];
        _jfaA = new RenderTexture[cacheSlots];
        _jfaB = new RenderTexture[cacheSlots];
        _jfaFinal = new RenderTexture?[cacheSlots];
        _rcA = new RenderTexture[cacheSlots];
        _rcB = new RenderTexture[cacheSlots];
        _giTargets = new RenderTexture[cacheSlots];
        _giDisplayTargets = new RenderTexture[framesInFlight];
        _giFadeSource = new RenderTexture(
            giW,
            giH + 1,
            VkFormat.R16G16B16A16SFloat,
            filter: RenderTextureFilter.Bilinear,
            wrap: RenderTextureWrap.Clamp,
            name: "RimLightGIFadeSource");

        for (var s = 0; s < cacheSlots; s++) {
            _sceneTex[s] = new RenderTexture(
                cascadeW,
                cascadeH,
                VkFormat.R16G16B16A16SFloat,
                filter: RenderTextureFilter.Point,
                wrap: RenderTextureWrap.Clamp,
                name: $"RimLightRcScene_{s}");

            _jfaA[s] = new RenderTexture(
                jfaW,
                jfaH,
                VkFormat.R16G16SFloat,
                filter: RenderTextureFilter.Point,
                wrap: RenderTextureWrap.Clamp,
                name: $"RimLightRcJfaA_{s}");

            _jfaB[s] = new RenderTexture(
                jfaW,
                jfaH,
                VkFormat.R16G16SFloat,
                filter: RenderTextureFilter.Point,
                wrap: RenderTextureWrap.Clamp,
                name: $"RimLightRcJfaB_{s}");

            _rcA[s] = new RenderTexture(
                cascadeW,
                cascadeH,
                VkFormat.R16G16B16A16SFloat,
                filter: RenderTextureFilter.Point,
                wrap: RenderTextureWrap.Clamp,
                name: $"RimLightRcA_{s}");

            _rcB[s] = new RenderTexture(
                cascadeW,
                cascadeH,
                VkFormat.R16G16B16A16SFloat,
                filter: RenderTextureFilter.Point,
                wrap: RenderTextureWrap.Clamp,
                name: $"RimLightRcB_{s}");

            // Row y == giH embeds integer vec4(originX, originZ, spanX, spanZ) directly in the VkImage
            // (exact in float16 up to +/-2048), avoiding 1-frame pan/zoom drift from MainThread uniform updates.
            _giTargets[s] = new RenderTexture(
                giW,
                giH + 1,
                VkFormat.R16G16B16A16SFloat,
                filter: RenderTextureFilter.Bilinear,
                wrap: RenderTextureWrap.Clamp,
                name: $"RimLightGI_{s}");
        }

        for (var f = 0; f < framesInFlight; f++) {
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
        _lastSceneSlot = -1;
        _lastRcSlot = -1;
        _lastGiSlot = -1;
        _lastDisplayFrame = -1;
        _reusedSceneThisFrame = false;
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
            if (!snap.IsNewSolve) {
                owner._reusedSceneThisFrame = true;
                return;
            }

            owner._lastRcSlot = (owner._lastRcSlot + 1) % owner._rcA.Length;
            if (snap.ReuseSceneAndJfa
                && (uint)owner._lastSceneSlot < (uint)owner._sceneTex.Length
                && owner._jfaFinal[owner._lastSceneSlot] != null) {
                owner._reusedSceneThisFrame = true;
                return;
            }

            owner._reusedSceneThisFrame = false;
            var slot = (owner._lastSceneSlot + 1) % owner._sceneTex.Length;
            owner._lastSceneSlot = slot;
            var sceneTex = owner._sceneTex[slot];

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

    // Additive instanced emitter stamp into _sceneTex via persistently mapped per-frame SSBO
    // (avoids Texture2D.Apply() VkImage recreation stalls and keeps _sceneTex.a wall opacity intact).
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
            if (_disposed
                || owner._reusedSceneThisFrame
                || featurePayload is not FrameWork { Rc: { } snap }
                || snap.DynEmitterCount <= 0) {
                return;
            }

            var frame = ctx.SubmissionFrameIndex;
            var slot = owner._lastSceneSlot;
            if ((uint)slot >= (uint)owner._sceneTex.Length) {
                return;
            }

            var sceneTex = owner._sceneTex[slot];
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
            var slot = owner._lastSceneSlot;
            if (owner._reusedSceneThisFrame
                || featurePayload is not FrameWork { Rc: { } snap }
                || (uint)slot >= (uint)owner._jfaA.Length) {
                return;
            }

            var jfaA = owner._jfaA[slot];
            var jfaB = owner._jfaB[slot];

            EnsureInitialized(in ctx, jfaA.ColorFormat);
            BeginFrame(frame);

            var initPush = new JfaPush { JumpStep = 0f, IsFinalPass = 0f, FallbackSafeTexels = 0f };
            SetPushConstants(in initPush);
            SetInput(0, owner._sceneTex[slot]);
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

            owner._jfaFinal[slot] = src;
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
            var sceneSlot = owner._lastSceneSlot;
            var rcSlot = owner._lastRcSlot;
            if (featurePayload is not FrameWork { Rc: { } snap }
                || (uint)rcSlot >= (uint)owner._rcA.Length
                || (uint)sceneSlot >= (uint)owner._sceneTex.Length
                || owner._jfaFinal[sceneSlot] is not { } jfaTex) {
                return;
            }

            var sceneTex = owner._sceneTex[sceneSlot];
            var rcA = owner._rcA[rcSlot];
            var rcB = owner._rcB[rcSlot];

            EnsureInitialized(in ctx, rcA.ColorFormat);
            BeginFrame(frame);

            var prevGiSlot = owner._lastGiSlot;
            var usePrevGi = (uint)prevGiSlot < (uint)owner._giTargets.Length && snap.BounceStrength > 0.001f;
            var prevGiTex = usePrevGi ? owner._giTargets[prevGiSlot] : sceneTex;

            SetInput(0, sceneTex);
            SetInput(1, jfaTex);
            SetInput(3, prevGiTex);
            SetInput(4, snap.WorldGrid, sceneTex.Sampler);

            for (var c = snap.CascadeStart; c >= snap.CascadeEnd; c--) {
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
            if (featurePayload is not FrameWork work || (uint)owner._lastRcSlot >= (uint)owner._rcA.Length) {
                return;
            }

            // Pointer-swap the currently displayed GI into _giFadeSource (zero GPU copy) before overwriting.
            if (work.CaptureFadeSource && owner._giFadeSource != null) {
                if ((uint)owner._lastDisplayFrame < (uint)owner._giDisplayTargets.Length) {
                    (owner._giFadeSource, owner._giDisplayTargets[owner._lastDisplayFrame]) =
                        (owner._giDisplayTargets[owner._lastDisplayFrame], owner._giFadeSource);
                } else if ((uint)owner._lastGiSlot < (uint)owner._giTargets.Length) {
                    (owner._giFadeSource, owner._giTargets[owner._lastGiSlot]) =
                        (owner._giTargets[owner._lastGiSlot], owner._giFadeSource);
                }
            }

            if (work.Rc is not { RunResolve: true } snap ||
                (uint)owner._lastSceneSlot >= (uint)owner._sceneTex.Length) {
                return;
            }

            var giSlot = (owner._lastGiSlot + 1) % owner._giTargets.Length;
            var giTarget = owner._giTargets[giSlot];
            SetInput(0, owner._rcA[owner._lastRcSlot]);
            SetInput(1, snap.WorldGrid, owner._sceneTex[owner._lastSceneSlot].Sampler);
            var push = new ResolvePush {
                OriginX = snap.OriginX,
                OriginZ = snap.OriginZ,
                SpanX = snap.SpanX,
                SpanZ = snap.SpanZ
            };
            SetPushConstants(in push);
            Output = giTarget;
            base.Record(in ctx, featurePayload);

            owner._lastGiSlot = giSlot;
            if (work.FadeT >= 1f) {
                owner._giWrapper.GpuResource = giTarget.Color;
                owner._lastDisplayFrame = -1;
            }
        }
    }

    // Blends downward from frozen pre-close GI into converged closed-door GI without re-running RC.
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
                if ((uint)owner._lastGiSlot < (uint)owner._giTargets.Length) {
                    owner._giWrapper.GpuResource = owner._giTargets[owner._lastGiSlot].Color;
                }

                owner._lastDisplayFrame = -1;
                return;
            }

            if ((uint)owner._lastGiSlot >= (uint)owner._giTargets.Length || owner._giFadeSource == null) {
                return;
            }

            var displayTarget = owner._giDisplayTargets[frame];
            SetInput(0, owner._giTargets[owner._lastGiSlot]);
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