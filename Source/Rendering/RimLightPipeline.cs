using RimWorldWaylith.Imgui;
using RimWorldWaylith.Rendering;
using Verse;
using Waylith;
using Waylith.Rendering;
using Waylith.Rendering.PostFx;

namespace RimLight.Rendering;

internal static class RimLightPipeline {
    public static void Initialize() {
        var renderer = EngineApplication.Instance.FrameRenderer;
        var features = renderer.Features;

        var vanillaPostFx = features.OfType<PostFxFeature>().Single();
        var vanillaComposite = vanillaPostFx.Passes.OfType<CompositePass>().Single();

        renderer.InsertFeature(0, new RimLightRadianceFeature());

        var updatedFeatures = renderer.Features;
        var imguiIndex = Enumerable.Range(0, updatedFeatures.Count)
            .First(i => updatedFeatures[i] is ImGuiRenderFeature);
        renderer.InsertFeature(imguiIndex, new RimLightRenderFeature(vanillaPostFx, vanillaComposite));
        Log.Message("[RimLight] Native Waylith render pipeline initialized.");
    }

    public static void RequestShaderReload() => ShaderHotReloader.Current?.RequestReload();
}