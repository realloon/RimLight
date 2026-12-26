using System.Globalization;
using RimLight.Rendering;
using UnityEngine;
using Verse;

namespace RimLight.UI;

internal sealed class RimLightSettingsView {
    private Vector2 _scrollPosition;
    private float _scrollContentHeight = 600f;

    public void Draw(Rect inRect, RimLightSettings settings) {
        var top = new Listing_Standard();
        top.Begin(new Rect(inRect.x, inRect.y, inRect.width, 32f));
        top.CheckboxLabeled("RimLight_Enable".Translate(), ref settings.Enabled);
        top.End();

        if (!settings.Enabled) {
            return;
        }

        var dividerY = inRect.y + 32f;
        Widgets.DrawLineHorizontal(inRect.x, dividerY, inRect.width);

        const float bottomHeight = 38f;
        var scrollOutRect = new Rect(
            inRect.x,
            dividerY + 8f,
            inRect.width,
            Math.Max(40f, inRect.height - (dividerY + 8f - inRect.y) - bottomHeight));
        var viewRect = new Rect(0f, 0f, scrollOutRect.width - 20f, _scrollContentHeight);

        Widgets.BeginScrollView(scrollOutRect, ref _scrollPosition, viewRect);
        var list = new Listing_Standard { maxOneColumn = true };
        list.Begin(new Rect(0f, 0f, viewRect.width, Math.Max(_scrollContentHeight, 10000f)));

        DrawLightingSection(list, settings);
        list.GapLine();
        DrawBloomSection(list, settings);
        list.GapLine();
        DrawTonemapSection(list, settings);

        _scrollContentHeight = list.CurHeight + 12f;
        list.End();
        Widgets.EndScrollView();

        var buttonY = inRect.yMax - 30f;
        var buttonWidth = Math.Min(160f, (inRect.width - 12f) * 0.5f);
        var reloadRect = new Rect(inRect.x, buttonY, buttonWidth, 30f);
        var resetRect = new Rect(inRect.x + buttonWidth + 12f, buttonY, buttonWidth, 30f);

        if (Widgets.ButtonText(reloadRect, "RimLight_ReloadShaders".Translate())) {
            RimLightPipeline.RequestShaderReload();
        }

        if (Widgets.ButtonText(resetRect, "RimLight_ResetDefaults".Translate())) {
            settings.ResetDefaults();
        }
    }

    private static void DrawLightingSection(Listing_Standard list, RimLightSettings settings) {
        DrawSectionHeader(list, "RimLight_Section_Lighting");

        list.CheckboxLabeled("RimLight_LightingEnabled".Translate(), ref settings.LightingEnabled);
        if (!settings.LightingEnabled) {
            return;
        }

        BeginIndent(list);
        list.CheckboxLabeled("RimLight_SkyLightEnabled".Translate(), ref settings.SkyLightEnabled);
        if (settings.SkyLightEnabled) {
            BeginIndent(list);
            DrawSlider(list, "RimLight_SkyLightIntensity", ref settings.SkyLightIntensity, 0f, 1.5f);
            DrawSlider(list, "RimLight_NightDarkness", ref settings.NightDarkness, 0f, 1.0f);
            DrawSlider(list, "RimLight_IndoorAmbient", ref settings.IndoorAmbient, 0f, 1.0f);

            list.CheckboxLabeled("RimLight_SunShadowsEnabled".Translate(), ref settings.SunShadowsEnabled);
            if (settings.SunShadowsEnabled) {
                BeginIndent(list);
                DrawSlider(list, "RimLight_SunShadowStrength", ref settings.SunShadowStrength, 0f, 1.0f);
                DrawSlider(list, "RimLight_SunShadowSoftness", ref settings.SunShadowSoftness, 0f, 1.0f);
                DrawSlider(list, "RimLight_DawnDuskTint", ref settings.DawnDuskTint, 0f, 1.0f);
                EndIndent(list);
            }

            EndIndent(list);
        }

        list.Gap(4f);
        list.CheckboxLabeled("RimLight_PointLightsEnabled".Translate(), ref settings.PointLightsEnabled);
        if (settings.PointLightsEnabled) {
            BeginIndent(list);
            DrawSlider(list, "RimLight_PointLightIntensity", ref settings.PointLightIntensity, 0f, 2.5f);
            DrawSlider(list, "RimLight_PointLightRadiusScale", ref settings.PointLightRadiusScale, 0.5f, 2.0f);

            list.CheckboxLabeled("RimLight_PointLightShadowsEnabled".Translate(),
                ref settings.PointLightShadowsEnabled);
            if (settings.PointLightShadowsEnabled) {
                BeginIndent(list);
                DrawSlider(list, "RimLight_PointLightShadowSoftness", ref settings.PointLightShadowSoftness, 0f, 1.0f);
                EndIndent(list);
            }

            EndIndent(list);
        }

        EndIndent(list);
    }

    private static void DrawBloomSection(Listing_Standard list, RimLightSettings settings) {
        DrawSectionHeader(list, "RimLight_Section_Bloom");

        list.CheckboxLabeled("RimLight_BloomEnabled".Translate(), ref settings.BloomEnabled);
        if (!settings.BloomEnabled) {
            return;
        }

        BeginIndent(list);
        DrawSlider(list, "RimLight_BloomIntensity", ref settings.BloomIntensity, 0f, 2.0f);
        DrawSlider(list, "RimLight_BloomThreshold", ref settings.BloomThreshold, 0.05f, 1.20f);
        DrawSlider(list, "RimLight_BloomRadius", ref settings.BloomRadius, 0.5f, 4.0f);
        EndIndent(list);
    }

    private static void DrawTonemapSection(Listing_Standard list, RimLightSettings settings) {
        DrawSectionHeader(list, "RimLight_Section_Tonemap");

        list.CheckboxLabeled("RimLight_TonemapEnabled".Translate(), ref settings.TonemapEnabled);
        if (!settings.TonemapEnabled) {
            return;
        }

        BeginIndent(list);
        DrawSlider(list, "RimLight_Exposure", ref settings.Exposure, 0.5f, 2.0f);
        DrawSlider(list, "RimLight_Warmth", ref settings.Warmth, -0.5f, 0.5f, "+0.00;-0.00;0.00");
        DrawSlider(list, "RimLight_Vignette", ref settings.Vignette, 0f, 0.8f);
        EndIndent(list);
    }

    private static void DrawSectionHeader(Listing_Standard list, string translationKey) {
        Text.Font = GameFont.Medium;
        list.Label(translationKey.Translate());
        Text.Font = GameFont.Small;
        list.Gap(4f);
    }

    private static void DrawSlider(
        Listing_Standard list,
        string translationKey,
        ref float value,
        float min,
        float max,
        string format = "F2") {
        list.Label(translationKey.Translate(value.ToString(format, CultureInfo.InvariantCulture).Named("VALUE")));
        value = list.Slider(value, min, max);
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