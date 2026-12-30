using RimLight.UI;
using UnityEngine;
using Verse;

namespace RimLight;

public sealed class RimLightMod : Mod {
    private static RimLightMod _instance = null!;

    public static RimLightSettings Settings { get; private set; } = null!;

    private readonly RimLightSettingsView _settingsView = new();

    public RimLightMod(ModContentPack content) : base(content) {
        _instance = this;
        Settings = GetSettings<RimLightSettings>();
    }

    public static void SaveSettings() => _instance.WriteSettings();

    public override string SettingsCategory() => "RimLight";

    public override void DoSettingsWindowContents(Rect inRect) =>
        _settingsView.Draw(inRect, Settings, showMainButtonToggle: true);
}