using System.Numerics;
using System.Runtime.InteropServices;
using Brutal.VulkanApi;
using Verse;
using Waylith.Graphics;
using Waylith.Rendering;
using Waylith.Rendering.PostFx;

namespace RimLight.Rendering;

internal sealed class RimLightRadianceFeature : IRenderFeature, IDisposable {
    private const int CascadeTexSize = 512;
    private const int GiTexSize = 256;
    private const int NumCascades = 5;

    private static readonly int GiTexPropId = ShaderPropertyId.GetOrCreate("_RimLightGI");
    private static readonly int GiBoundsPropId = ShaderPropertyId.GetOrCreate("_RimLightGIBounds");

    private sealed record RcFrameSnapshot(
        GpuTextureAllocation WorldGrid,
        GpuTextureAllocation DistGrid,
        GpuTextureAllocation EmissiveGrid,
        float OriginX,
        float OriginZ,
        float SpanTiles,
        float PrevOriginX,
        float PrevOriginZ,
        float PrevSpanTiles,
        float BounceStrength,
        float SigmaDecay,
        float MapWidth,
        float MapHeight);

    [StructLayout(LayoutKind.Sequential)]
    private struct SeedPush {
        public float OriginX;
        public float OriginZ;
        public float SpanTiles;
        public float Pad0;
        public float MapWidth;
        public float MapHeight;
        public float Pad1;
        public float Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CascadePush {
        public float OriginX;
        public float OriginZ;
        public float SpanTiles;
        public float CascadeIndex;
        public float PrevOriginX;
        public float PrevOriginZ;
        public float InvPrevSpan;
        public float BounceStrength;
        public float SigmaDecay;
        public float MapWidth;
        public float MapHeight;
        public float IsTopCascade;
    }

    private readonly IRenderPass[] _passes;

    private readonly Texture2D _giWrapper = new(GiTexSize, GiTexSize) {
        Name = "RimLightGI",
        filterMode = FilterMode.Bilinear,
        wrapMode = TextureWrapMode.Clamp
    };

    private RenderTexture? _sceneTex;
    private RenderTexture? _rcA;
    private RenderTexture? _rcB;
    private RenderTexture? _giCurrent;

    private Map? _lastMap;
    private float _prevOriginX;
    private float _prevOriginZ;
    private float _prevSpanTiles;
    private bool _hasPrevGi;
    private bool _giWrittenOnGpu;
    private bool _disposed;

    public bool IsActive {
        get {
            var s = RimLightMod.Settings;
            return !_disposed && s.Enabled && s.LightingEnabled && s.PointLightsEnabled;
        }
    }

    public IReadOnlyList<IRenderPass> Passes => _passes;

    public RimLightRadianceFeature() {
        _passes = [
            new RcSeedPass(this),
            new RcCascadePass(this),
            new RcResolvePass(this)
        ];
        EnsureTargets();
    }

    public object? CaptureFrame(in FrameTiming timing) {
        if (!IsActive) {
            ResetState();
            return null;
        }

        var map = Find.CurrentMap;
        var comp = map?.GetComponent<RimLightMapComponent>();
        if (map == null || comp == null || !comp.GiWindowReady) {
            ResetState();
            return null;
        }

        var worldGpu = comp.WorldGridTexture?.GpuResource;
        var distGpu = comp.DistGridTexture?.GpuResource;
        var emissiveGpu = comp.EmissiveGridTexture?.GpuResource;
        if (worldGpu == null || distGpu == null || emissiveGpu == null) {
            GlobalShaderState.SetVector(GiBoundsPropId, Vector4.Zero);
            return null;
        }

        EnsureTargets();

        var originX = comp.GiOriginX;
        var originZ = comp.GiOriginZ;
        var spanTiles = comp.GiSpanTiles;

        if (_lastMap != map) {
            _lastMap = map;
            _hasPrevGi = false;
        }

        var s = RimLightMod.Settings;
        var bounce = _hasPrevGi ? s.IndirectBounce : 0f;
        var prevOriginX = _hasPrevGi ? _prevOriginX : originX;
        var prevOriginZ = _hasPrevGi ? _prevOriginZ : originZ;
        var prevSpanTiles = _hasPrevGi ? _prevSpanTiles : spanTiles;

        _prevOriginX = originX;
        _prevOriginZ = originZ;
        _prevSpanTiles = spanTiles;
        _hasPrevGi = true;

        var sigmaDecay = 0.065f / MathF.Max(s.PointLightRadiusScale, 0.35f);

        return new RcFrameSnapshot(
            worldGpu,
            distGpu,
            emissiveGpu,
            originX,
            originZ,
            spanTiles,
            prevOriginX,
            prevOriginZ,
            prevSpanTiles,
            bounce,
            sigmaDecay,
            map.Size.x,
            map.Size.z);
    }

    public void OnRenderTargetRebuilt(IRenderTarget renderTarget) {
        // RC targets are fixed world-space resolutions independent of swapchain extent.
    }

    public void Dispose() {
        if (_disposed) {
            return;
        }

        _disposed = true;
        GlobalShaderState.SetVector(GiBoundsPropId, Vector4.Zero);
        GlobalShaderState.SetTexture(GiTexPropId, Texture2D.whiteTexture);
        _giWrapper.GpuResource = null;

        _sceneTex?.Dispose();
        _rcA?.Dispose();
        _rcB?.Dispose();
        _giCurrent?.Dispose();
        _sceneTex = null;
        _rcA = null;
        _rcB = null;
        _giCurrent = null;

        foreach (var pass in _passes) {
            pass.Dispose();
        }
    }

    private void ResetState() {
        _lastMap = null;
        _hasPrevGi = false;
        GlobalShaderState.SetVector(GiBoundsPropId, Vector4.Zero);
    }

    private void EnsureTargets() {
        if (_giCurrent != null) {
            return;
        }

        _sceneTex = new RenderTexture(
            CascadeTexSize,
            CascadeTexSize,
            VkFormat.R16G16B16A16SFloat,
            filter: RenderTextureFilter.Point,
            wrap: RenderTextureWrap.Clamp,
            name: "RimLightRcScene");

        _rcA = new RenderTexture(
            CascadeTexSize,
            CascadeTexSize,
            VkFormat.R16G16B16A16SFloat,
            filter: RenderTextureFilter.Point,
            wrap: RenderTextureWrap.Clamp,
            name: "RimLightRcA");

        _rcB = new RenderTexture(
            CascadeTexSize,
            CascadeTexSize,
            VkFormat.R16G16B16A16SFloat,
            filter: RenderTextureFilter.Point,
            wrap: RenderTextureWrap.Clamp,
            name: "RimLightRcB");

        _giCurrent = new RenderTexture(
            GiTexSize,
            GiTexSize,
            VkFormat.R16G16B16A16SFloat,
            filter: RenderTextureFilter.Bilinear,
            wrap: RenderTextureWrap.Clamp,
            name: "RimLightGI");

        _giWrapper.width = _giCurrent.Width;
        _giWrapper.height = _giCurrent.Height;
        _giWrapper.GpuResource = _giCurrent.Color;
        GlobalShaderState.SetTexture(GiTexPropId, _giWrapper);
    }

    private sealed class RcSeedPass(RimLightRadianceFeature owner)
        : PostEffectPass(
            "RimLightRcSeed",
            "RimLightRcSeed.frag.glsl",
            [0, 1],
            BlendState.Opaque,
            pushConstantSize: Marshal.SizeOf<SeedPush>()) {
        public override void Record(in FrameContext ctx, object? featurePayload) {
            if (featurePayload is not RcFrameSnapshot snap || owner._sceneTex == null) {
                return;
            }

            var pointSampler = owner._sceneTex.Sampler;
            SetInput(0, snap.WorldGrid, pointSampler);
            SetInput(1, snap.EmissiveGrid, pointSampler);

            var push = new SeedPush {
                OriginX = snap.OriginX,
                OriginZ = snap.OriginZ,
                SpanTiles = snap.SpanTiles,
                MapWidth = snap.MapWidth,
                MapHeight = snap.MapHeight
            };
            SetPushConstants(in push);
            Output = owner._sceneTex;
            base.Record(in ctx, featurePayload);
        }
    }

    private sealed class RcCascadePass(RimLightRadianceFeature owner)
        : PostEffectPass(
            "RimLightRcCascade",
            "RimLightRcCascade.frag.glsl",
            [0, 1, 2, 3],
            BlendState.Opaque,
            pushConstantSize: Marshal.SizeOf<CascadePush>(),
            maxPassesPerFrame: NumCascades) {
        public override void Record(in FrameContext ctx, object? featurePayload) {
            if (featurePayload is not RcFrameSnapshot snap ||
                owner._sceneTex == null ||
                owner._rcA == null ||
                owner._rcB == null ||
                owner._giCurrent == null) {
                return;
            }

            EnsureInitialized(in ctx, owner._rcA.ColorFormat);
            BeginFrame(ctx.SubmissionFrameIndex);

            var pointSampler = owner._sceneTex.Sampler;
            var usePrevGi = owner._giWrittenOnGpu && snap.BounceStrength > 0.001f;
            var prevGiTex = usePrevGi ? owner._giCurrent : owner._sceneTex;

            SetInput(0, owner._sceneTex);
            SetInput(1, snap.DistGrid, pointSampler);
            SetInput(3, prevGiTex);

            for (var c = NumCascades - 1; c >= 0; c--) {
                var isTop = c == NumCascades - 1;
                var dst = (c & 1) == 0 ? owner._rcA : owner._rcB;
                var srcParent = (c & 1) == 0 ? owner._rcB : owner._rcA;

                // Top cascade never reads parent; bind _sceneTex so descriptor layout stays ShaderReadOnlyOptimal.
                SetInput(2, isTop ? owner._sceneTex : srcParent);

                var push = new CascadePush {
                    OriginX = snap.OriginX,
                    OriginZ = snap.OriginZ,
                    SpanTiles = snap.SpanTiles,
                    CascadeIndex = c,
                    PrevOriginX = snap.PrevOriginX,
                    PrevOriginZ = snap.PrevOriginZ,
                    InvPrevSpan = 1f / snap.PrevSpanTiles,
                    BounceStrength = usePrevGi ? snap.BounceStrength : 0f,
                    SigmaDecay = snap.SigmaDecay,
                    MapWidth = snap.MapWidth,
                    MapHeight = snap.MapHeight,
                    IsTopCascade = isTop ? 1f : 0f
                };
                SetPushConstants(in push);
                RecordPass(ctx.CommandBuffer, ctx.SubmissionFrameIndex, dst);
            }
        }
    }

    private sealed class RcResolvePass(RimLightRadianceFeature owner)
        : PostEffectPass(
            "RimLightRcResolve",
            "RimLightRcResolve.frag.glsl",
            [0],
            BlendState.Opaque) {
        public override void Record(in FrameContext ctx, object? featurePayload) {
            if (featurePayload is not RcFrameSnapshot || owner._rcA == null || owner._giCurrent == null) {
                return;
            }

            SetInput(0, owner._rcA);
            Output = owner._giCurrent;
            base.Record(in ctx, featurePayload);
            owner._giWrittenOnGpu = true;
        }
    }
}