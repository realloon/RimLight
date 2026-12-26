using UnityEngine;
using Verse;

namespace RimLight.UI;

internal sealed class RimLightWindow : Window {
    private static Rect? _savedRect;

    private readonly RimLightSettingsView _settingsView = new();

    public override Vector2 InitialSize => new(440f, 580f);

    public RimLightWindow() {
        layer = WindowLayer.GameUI;
        optionalTitle = "RimLight";
        doCloseX = true;
        draggable = true;
        resizeable = true;
        forcePause = false;
        preventCameraMotion = false;
        closeOnClickedOutside = false;
        absorbInputAroundWindow = false;
        closeOnCancel = true;
        focusWhenOpened = false;
    }

    public static void Toggle() {
        if (Find.WindowStack.WindowOfType<RimLightWindow>() is { } existing) {
            existing.Close();
        } else {
            Find.WindowStack.Add(new RimLightWindow());
        }
    }

    protected override void SetInitialSizeAndPosition() {
        var target = _savedRect ?? new Rect(
            Verse.UI.screenWidth - InitialSize.x - 24f,
            (Verse.UI.screenHeight - InitialSize.y) * 0.5f,
            InitialSize.x,
            InitialSize.y);

        var maxWidth = MathF.Max(100f, Verse.UI.screenWidth - 20f);
        var maxHeight = MathF.Max(100f, Verse.UI.screenHeight - 20f);
        var width = Mathf.Clamp(target.width, MathF.Min(320f, maxWidth), maxWidth);
        var height = Mathf.Clamp(target.height, MathF.Min(260f, maxHeight), maxHeight);
        var x = Mathf.Clamp(target.x, 0f, MathF.Max(0f, Verse.UI.screenWidth - width));
        var y = Mathf.Clamp(target.y, 0f, MathF.Max(0f, Verse.UI.screenHeight - height));
        windowRect = new Rect(x, y, width, height).Rounded();
    }

    public override void DoWindowContents(Rect inRect) => _settingsView.Draw(inRect, RimLightMod.Settings);

    public override void PostClose() {
        base.PostClose();
        _savedRect = windowRect;
        RimLightMod.SaveSettings();
    }
}