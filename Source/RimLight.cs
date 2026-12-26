using RimLight.Rendering;
using Verse;

namespace RimLight;

[StaticConstructorOnStartup]
public static class RimLightStartup {
    static RimLightStartup() => RimLightPipeline.Initialize();
}