using Verse;

namespace RimLight;

[StaticConstructorOnStartup]
public class RimLight {
    static RimLight() {
        Log.Message("hello, world!");
    }
}