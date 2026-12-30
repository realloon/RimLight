using RimWorld;

namespace RimLight.UI;

public sealed class RimLightMainButtonWorker : MainButtonWorker {
    public override bool Visible => base.Visible && RimLightMod.Settings.ShowMainButton;

    public override void Activate() => RimLightWindow.Toggle();
}