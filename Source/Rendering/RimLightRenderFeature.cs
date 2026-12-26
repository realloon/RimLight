using System.Runtime.InteropServices;
using Brutal.VulkanApi;
using RimWorldWaylith.Rendering;
using Waylith.Graphics;
using Waylith.Rendering;
using Waylith.Rendering.PostFx;

namespace RimLight.Rendering;

internal sealed class RimLightRenderFeature : IRenderFeature, IDisposable {
    private sealed record FrameSnapshot(
        float BloomIntensity,
        float BloomThreshold,
        float BloomRadius,
        float Exposure,
        float TonemapEnabled,
        float Warmth,
        float Vignette,
        float VanillaSaturation);

    [StructLayout(LayoutKind.Sequential)]
    private struct Vec4Push {
        public float X;
        public float Y;
        public float Z;
        public float W;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompositePush {
        public float BloomIntensity;
        public float Exposure;
        public float TonemapEnabled;
        public float Vignette;
        public float Warmth;
        public float VanillaSaturation;
        public float Pad0;
        public float Pad1;
    }

    private readonly PostFxFeature _vanillaPostFx;
    private readonly CompositePass _vanillaComposite;
    private readonly IRenderPass[] _passes;

    private RenderTexture[] _bloomA = [];
    private RenderTexture[] _bloomB = [];
    private bool[] _bloomLayoutReady = [];
    private int _bloomWidth;
    private int _bloomHeight;
    private bool _bloomExtractedThisFrame;
    private bool _disposed;

    public bool IsActive {
        get {
            var s = RimLightMod.Settings;
            return !_disposed && s.Enabled && (s.BloomEnabled || s.TonemapEnabled) && _vanillaPostFx.IsActive;
        }
    }

    public IReadOnlyList<IRenderPass> Passes => _passes;

    public RimLightRenderFeature(PostFxFeature vanillaPostFx, CompositePass vanillaComposite) {
        _vanillaPostFx = vanillaPostFx;
        _vanillaComposite = vanillaComposite;

        _passes = [
            new BloomExtractPass(this),
            new BloomBlurPass(this, "RimLightBloomBlurH", horizontal: true),
            new BloomBlurPass(this, "RimLightBloomBlurV", horizontal: false),
            new CompositeGradePass(this)
        ];
    }

    public object? CaptureFrame(in FrameTiming timing) {
        if (!IsActive) {
            return null;
        }

        var s = RimLightMod.Settings;
        return new FrameSnapshot(
            BloomIntensity: s.BloomEnabled ? s.BloomIntensity : 0f,
            BloomThreshold: s.BloomThreshold,
            BloomRadius: s.BloomRadius,
            Exposure: s.TonemapEnabled ? s.Exposure : 1f,
            TonemapEnabled: s.TonemapEnabled ? 1f : 0f,
            Warmth: s.TonemapEnabled ? s.Warmth : 0f,
            Vignette: s.TonemapEnabled ? s.Vignette : 0f,
            VanillaSaturation: _vanillaComposite.Saturation);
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

    private RenderTexture? GetSceneColor(int frameIndex) => _vanillaComposite.Source?.Invoke(frameIndex);

    private void EnsureBloomTargets(in FrameContext ctx) {
        var framesInFlight = Math.Max(1, ctx.RenderContext.FramesInFlight);
        var targetW = Math.Max(1, ctx.Extent.Width / 2);
        var targetH = Math.Max(1, ctx.Extent.Height / 2);

        if (_bloomA.Length == framesInFlight && _bloomWidth == targetW && _bloomHeight == targetH) {
            return;
        }

        DisposeBloomTargets();
        _bloomWidth = targetW;
        _bloomHeight = targetH;
        _bloomA = new RenderTexture[framesInFlight];
        _bloomB = new RenderTexture[framesInFlight];
        _bloomLayoutReady = new bool[framesInFlight];

        for (var i = 0; i < framesInFlight; i++) {
            _bloomA[i] = new RenderTexture(
                targetW,
                targetH,
                VkFormat.R16G16B16A16SFloat,
                name: $"RimLightBloomA_{i}");

            _bloomB[i] = new RenderTexture(
                targetW,
                targetH,
                VkFormat.R16G16B16A16SFloat,
                name: $"RimLightBloomB_{i}");
        }
    }

    private void DisposeBloomTargets() {
        foreach (var rt in _bloomA) {
            rt.Dispose();
        }

        foreach (var rt in _bloomB) {
            rt.Dispose();
        }

        _bloomA = [];
        _bloomB = [];
        _bloomLayoutReady = [];
        _bloomWidth = 0;
        _bloomHeight = 0;
        _bloomExtractedThisFrame = false;
    }

    private sealed class BloomExtractPass(RimLightRenderFeature owner)
        : PostEffectPass(
            "RimLightBloomExtract",
            "RimLightBloomExtract.frag.glsl",
            [0],
            BlendState.Opaque,
            pushConstantSize: Marshal.SizeOf<Vec4Push>()) {
        public override void Record(in FrameContext ctx, object? featurePayload) {
            owner._bloomExtractedThisFrame = false;
            if (featurePayload is not FrameSnapshot snapshot) {
                return;
            }

            var frame = ctx.SubmissionFrameIndex;
            var scene = owner.GetSceneColor(frame);
            if (scene == null) {
                return;
            }

            owner.EnsureBloomTargets(in ctx);

            var bloomEnabled = snapshot.BloomIntensity > 0.001f;
            if (!bloomEnabled && owner._bloomLayoutReady[frame]) {
                return;
            }

            SetInput(0, scene.Color, owner._vanillaComposite.Sampler);
            var push = new Vec4Push {
                X = snapshot.BloomThreshold,
                Y = Math.Min(snapshot.BloomThreshold * 0.5f, 0.25f),
                Z = bloomEnabled ? 1f : 0f,
                W = 0f
            };
            SetPushConstants(in push);
            Output = owner._bloomA[frame];
            base.Record(in ctx, featurePayload);
            owner._bloomLayoutReady[frame] = true;
            owner._bloomExtractedThisFrame = bloomEnabled;
        }
    }

    private sealed class BloomBlurPass(RimLightRenderFeature owner, string name, bool horizontal)
        : PostEffectPass(
            name,
            "RimLightBloomBlur.frag.glsl",
            [0],
            BlendState.Opaque,
            pushConstantSize: Marshal.SizeOf<Vec4Push>()) {
        public override void Record(in FrameContext ctx, object? featurePayload) {
            if (!owner._bloomExtractedThisFrame || featurePayload is not FrameSnapshot snapshot) {
                return;
            }

            var frame = ctx.SubmissionFrameIndex;
            var src = horizontal ? owner._bloomA[frame] : owner._bloomB[frame];
            var dst = horizontal ? owner._bloomB[frame] : owner._bloomA[frame];

            SetInput(0, src);
            var push = new Vec4Push {
                X = horizontal ? 1f : 0f,
                Y = horizontal ? 0f : 1f,
                Z = snapshot.BloomRadius,
                W = 0f
            };
            SetPushConstants(in push);
            Output = dst;
            base.Record(in ctx, featurePayload);
        }
    }

    private sealed class CompositeGradePass(RimLightRenderFeature owner)
        : PostEffectPass(
            "RimLightComposite",
            "RimLightComposite.frag.glsl",
            [0, 1],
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

            SetInput(0, scene.Color, owner._vanillaComposite.Sampler);
            SetInput(1, owner._bloomA[frame]);

            var push = new CompositePush {
                BloomIntensity = snapshot.BloomIntensity,
                Exposure = snapshot.Exposure,
                TonemapEnabled = snapshot.TonemapEnabled,
                Vignette = snapshot.Vignette,
                Warmth = snapshot.Warmth,
                VanillaSaturation = snapshot.VanillaSaturation
            };
            SetPushConstants(in push);
            RecordInline(in ctx, ctx.RenderPass, ctx.SampleCount);
        }
    }
}