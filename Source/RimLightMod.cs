using System.Globalization;
using RimLight.Rendering;
using UnityEngine;
using Verse;

namespace RimLight;

public sealed class RimLightMod : Mod {
    public static RimLightSettings Settings { get; private set; } = null!;

    private Vector2 _scrollPosition;
    private float _scrollContentHeight = 600f;

    public RimLightMod(ModContentPack content) : base(content) => Settings = GetSettings<RimLightSettings>();

    public override string SettingsCategory() => "RimLight";

    public override void DoSettingsWindowContents(Rect inRect) {
        var top = new Listing_Standard();
        top.Begin(new Rect(inRect.x, inRect.y, inRect.width, 32f));
        top.CheckboxLabeled("RimLight_Enable".Translate(), ref Settings.Enabled);
        top.End();

        if (!Settings.Enabled) {
            return;
        }

        var dividerY = inRect.y + 32f;
        Widgets.DrawLineHorizontal(inRect.x, dividerY, inRect.width);

        const float bottomHeight = 38f;
        var scrollOutRect = new Rect(
            inRect.x,
            dividerY + 8f,
            inRect.width,
            inRect.height - (dividerY + 8f - inRect.y) - bottomHeight);
        var viewRect = new Rect(0f, 0f, scrollOutRect.width - 20f, _scrollContentHeight);

        Widgets.BeginScrollView(scrollOutRect, ref _scrollPosition, viewRect);
        var list = new Listing_Standard { maxOneColumn = true };
        list.Begin(new Rect(0f, 0f, viewRect.width, Math.Max(_scrollContentHeight, 10000f)));

        DrawLightingSection(list);
        list.GapLine();
        DrawBloomSection(list);
        list.GapLine();
        DrawTonemapSection(list);

        _scrollContentHeight = list.CurHeight + 12f;
        list.End();
        Widgets.EndScrollView();

        var buttonY = inRect.yMax - 30f;
        var reloadRect = new Rect(inRect.x, buttonY, 160f, 30f);
        var resetRect = new Rect(inRect.x + 172f, buttonY, 160f, 30f);

        if (Widgets.ButtonText(reloadRect, "RimLight_ReloadShaders".Translate())) {
            RimLightPipeline.RequestShaderReload();
        }

        if (Widgets.ButtonText(resetRect, "RimLight_ResetDefaults".Translate())) {
            Settings.ResetDefaults();
        }
    }

    private static void DrawLightingSection(Listing_Standard list) {
        Text.Font = GameFont.Medium;
        list.Label("RimLight_Section_Lighting".Translate());
        Text.Font = GameFont.Small;
        list.Gap(4f);

        list.CheckboxLabeled("RimLight_LightingEnabled".Translate(), ref Settings.LightingEnabled);
        if (!Settings.LightingEnabled) {
            return;
        }

        BeginIndent(list);
        list.CheckboxLabeled("RimLight_SkyLightEnabled".Translate(), ref Settings.SkyLightEnabled);
        if (Settings.SkyLightEnabled) {
            BeginIndent(list);
            list.Label("RimLight_SkyLightIntensity".Translate(Settings.SkyLightIntensity
                .ToString("F2", CultureInfo.InvariantCulture).Named("VALUE")));
            Settings.SkyLightIntensity = list.Slider(Settings.SkyLightIntensity, 0f, 1.5f);

            list.Label("RimLight_NightDarkness".Translate(Settings.NightDarkness
                .ToString("F2", CultureInfo.InvariantCulture).Named("VALUE")));
            Settings.NightDarkness = list.Slider(Settings.NightDarkness, 0f, 1.0f);

            list.Label("RimLight_IndoorAmbient".Translate(Settings.IndoorAmbient
                .ToString("F2", CultureInfo.InvariantCulture).Named("VALUE")));
            Settings.IndoorAmbient = list.Slider(Settings.IndoorAmbient, 0f, 0.30f);
            EndIndent(list);
        }

        list.Gap(4f);
        list.CheckboxLabeled("RimLight_PointLightsEnabled".Translate(), ref Settings.PointLightsEnabled);
        if (Settings.PointLightsEnabled) {
            BeginIndent(list);
            list.Label("RimLight_PointLightIntensity".Translate(Settings.PointLightIntensity
                .ToString("F2", CultureInfo.InvariantCulture).Named("VALUE")));
            Settings.PointLightIntensity = list.Slider(Settings.PointLightIntensity, 0f, 2.5f);

            list.Label("RimLight_PointLightRadiusScale".Translate(Settings.PointLightRadiusScale
                .ToString("F2", CultureInfo.InvariantCulture).Named("VALUE")));
            Settings.PointLightRadiusScale = list.Slider(Settings.PointLightRadiusScale, 0.5f, 2.0f);

            list.CheckboxLabeled("RimLight_PointLightShadowsEnabled".Translate(),
                ref Settings.PointLightShadowsEnabled);
            if (Settings.PointLightShadowsEnabled) {
                BeginIndent(list);
                list.Label("RimLight_PointLightShadowSoftness".Translate(Settings.PointLightShadowSoftness
                    .ToString("F2", CultureInfo.InvariantCulture).Named("VALUE")));
                Settings.PointLightShadowSoftness = list.Slider(Settings.PointLightShadowSoftness, 0f, 1.0f);
                EndIndent(list);
            }

            EndIndent(list);
        }

        EndIndent(list);
    }

    private static void DrawBloomSection(Listing_Standard list) {
        Text.Font = GameFont.Medium;
        list.Label("RimLight_Section_Bloom".Translate());
        Text.Font = GameFont.Small;
        list.Gap(4f);

        list.CheckboxLabeled("RimLight_BloomEnabled".Translate(), ref Settings.BloomEnabled);
        if (!Settings.BloomEnabled) {
            return;
        }

        BeginIndent(list);
        list.Label("RimLight_BloomIntensity".Translate(Settings.BloomIntensity
            .ToString("F2", CultureInfo.InvariantCulture).Named("VALUE")));
        Settings.BloomIntensity = list.Slider(Settings.BloomIntensity, 0f, 2.0f);

        list.Label("RimLight_BloomThreshold".Translate(Settings.BloomThreshold
            .ToString("F2", CultureInfo.InvariantCulture).Named("VALUE")));
        Settings.BloomThreshold = list.Slider(Settings.BloomThreshold, 0.05f, 1.20f);

        list.Label("RimLight_BloomRadius".Translate(Settings.BloomRadius
            .ToString("F2", CultureInfo.InvariantCulture).Named("VALUE")));
        Settings.BloomRadius = list.Slider(Settings.BloomRadius, 0.5f, 4.0f);
        EndIndent(list);
    }

    private static void DrawTonemapSection(Listing_Standard list) {
        Text.Font = GameFont.Medium;
        list.Label("RimLight_Section_Tonemap".Translate());
        Text.Font = GameFont.Small;
        list.Gap(4f);

        list.CheckboxLabeled("RimLight_TonemapEnabled".Translate(), ref Settings.TonemapEnabled);
        if (!Settings.TonemapEnabled) {
            return;
        }

        BeginIndent(list);
        list.Label("RimLight_Exposure".Translate(Settings.Exposure
            .ToString("F2", CultureInfo.InvariantCulture).Named("VALUE")));
        Settings.Exposure = list.Slider(Settings.Exposure, 0.5f, 2.0f);

        list.Label("RimLight_Warmth".Translate(Settings.Warmth
            .ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture).Named("VALUE")));
        Settings.Warmth = list.Slider(Settings.Warmth, -0.5f, 0.5f);

        list.Label("RimLight_Vignette".Translate(Settings.Vignette
            .ToString("F2", CultureInfo.InvariantCulture).Named("VALUE")));
        Settings.Vignette = list.Slider(Settings.Vignette, 0f, 0.8f);
        EndIndent(list);
    }

    private static void BeginIndent(Listing_Standard list) {
        list.Indent(16f);
        list.ColumnWidth -= 16f;
    }

    private static void EndIndent(Listing_Standard list) {
        list.ColumnWidth += 16f;
        list.Outdent(16f);
    }
}