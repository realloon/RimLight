using RimWorld;

namespace RimLight.UI;

public sealed class RimLightMainButtonWorker : MainButtonWorker {
    public override void Activate() => RimLightWindow.Toggle();
}