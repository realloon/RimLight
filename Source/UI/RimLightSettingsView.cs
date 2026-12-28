using System.Globalization;
#if DEBUG
using RimLight.Rendering;
#endif
using UnityEngine;
using Verse;

namespace RimLight.UI;

internal sealed class RimLightSettingsView {
    private Vector2 _scrollPosition;
    private float _scrollContentHeight = 400f;

    public void Draw(Rect inRect, RimLightSettings settings) {
        var topRect = new Rect(inRect.x, inRect.y, inRect.width, 28f);
        var halfW = (topRect.width - 16f) * 0.5f;
        Widgets.CheckboxLabeled(
            new Rect(topRect.x, topRect.y, halfW, topRect.height),
            "RimLight_Enable".Translate(),
            ref settings.Enabled);

        if (!settings.Enabled) {
            return;
        }

        Widgets.CheckboxLabeled(
            new Rect(topRect.x + halfW + 16f, topRect.y, halfW, topRect.height),
            "RimLight_AdvancedMode".Translate(),
            ref settings.AdvancedMode);

        const float bottomHeight = 42f;
        var scrollY = inRect.y + 44f;
        var scrollOutRect = new Rect(
            inRect.x,
            scrollY,
            inRect.width,
            Math.Max(40f, inRect.height - (scrollY - inRect.y) - bottomHeight));
        var needsScroll = _scrollContentHeight > scrollOutRect.height;
        var viewRect = new Rect(
            0f,
            0f,
            scrollOutRect.width - (needsScroll ? 20f : 4f),
            Math.Max(_scrollContentHeight, scrollOutRect.height));

        Widgets.BeginScrollView(scrollOutRect, ref _scrollPosition, viewRect);
        var list = new Listing_Standard { maxOneColumn = true };
        list.Begin(new Rect(0f, 0f, viewRect.width, Math.Max(_scrollContentHeight, 4000f)));

        DrawLightingSection(list, settings);
        list.Gap(18f);
        DrawPostProcessingSection(list, settings);

        _scrollContentHeight = list.CurHeight + 8f;
        list.End();
        Widgets.EndScrollView();

        DrawFooter(inRect, settings);
    }

    private static void DrawLightingSection(Listing_Standard list, RimLightSettings settings) {
        list.CheckboxLabeled("RimLight_LightingEnabled".Translate(), ref settings.LightingEnabled);
        if (!settings.LightingEnabled) {
            return;
        }

        BeginIndent(list);
        list.CheckboxLabeled("RimLight_SkyLightEnabled".Translate(), ref settings.SkyLightEnabled);
        if (settings.SkyLightEnabled) {
            BeginIndent(list);
            if (settings.AdvancedMode) {
                DrawPercentSlider(list, "RimLight_SkyLightIntensity", ref settings.SkyLightIntensity, 0f, 1.5f);
                DrawPercentSlider(list, "RimLight_NightDarkness", ref settings.NightDarkness, 0f, 1.0f);
                DrawPercentSlider(list, "RimLight_IndoorAmbient", ref settings.IndoorAmbient, 0f, 1.0f);
            }

            list.CheckboxLabeled("RimLight_SunShadowsEnabled".Translate(), ref settings.SunShadowsEnabled);
            if (settings.SunShadowsEnabled && settings.AdvancedMode) {
                BeginIndent(list);
                DrawPercentSlider(list, "RimLight_SunShadowStrength", ref settings.SunShadowStrength, 0f, 1.0f);
                DrawPercentSlider(list, "RimLight_SunShadowSoftness", ref settings.SunShadowSoftness, 0f, 1.0f);
                DrawPercentSlider(list, "RimLight_DawnDuskTint", ref settings.DawnDuskTint, 0f, 1.0f);
                EndIndent(list);
            }

            EndIndent(list);
        }

        list.Gap(6f);
        list.CheckboxLabeled("RimLight_PointLightsEnabled".Translate(), ref settings.PointLightsEnabled);
        if (settings.PointLightsEnabled) {
            BeginIndent(list);
            DrawQualitySlider(list, ref settings.GiQuality);
            if (settings.AdvancedMode) {
                DrawPercentSlider(list, "RimLight_PointLightIntensity", ref settings.PointLightIntensity, 0f, 2.5f);
                DrawMultiplierSlider(list, "RimLight_PointLightRadiusScale", ref settings.PointLightRadiusScale,
                    0.5f, 2.0f);
                DrawPercentSlider(list, "RimLight_IndirectBounce", ref settings.IndirectBounce, 0f, 0.75f);
            }

            list.CheckboxLabeled("RimLight_ProjectileLightsEnabled".Translate(), ref settings.ProjectileLightsEnabled);
            EndIndent(list);
        }

        EndIndent(list);
    }

    private static void DrawPostProcessingSection(Listing_Standard list, RimLightSettings settings) {
        list.CheckboxLabeled("RimLight_BloomEnabled".Translate(), ref settings.BloomEnabled);
        if (settings.BloomEnabled && settings.AdvancedMode) {
            BeginIndent(list);
            DrawPercentSlider(list, "RimLight_BloomIntensity", ref settings.BloomIntensity, 0f, 2.0f);
            DrawPercentSlider(list, "RimLight_BloomThreshold", ref settings.BloomThreshold, 0.05f, 1.20f);
            DrawMultiplierSlider(list, "RimLight_BloomRadius", ref settings.BloomRadius, 0.3f, 2.5f);
            EndIndent(list);
        }

        list.Gap();
        list.CheckboxLabeled("RimLight_RainWetnessEnabled".Translate(), ref settings.RainWetnessEnabled);
        if (settings.RainWetnessEnabled && settings.AdvancedMode) {
            BeginIndent(list);
            DrawPercentSlider(list, "RimLight_RainWetnessStrength", ref settings.RainWetnessStrength, 0f, 1.5f);
            EndIndent(list);
        }

        list.Gap();
        list.CheckboxLabeled("RimLight_DayNightGradingEnabled".Translate(), ref settings.DayNightGradingEnabled);
        if (settings.DayNightGradingEnabled && settings.AdvancedMode) {
            BeginIndent(list);
            DrawPercentSlider(list, "RimLight_DayNightGradingStrength", ref settings.DayNightGradingStrength,
                0f, 1.5f);
            EndIndent(list);
        }

        list.Gap();
        list.CheckboxLabeled("RimLight_TonemapEnabled".Translate(), ref settings.TonemapEnabled);
        if (settings.TonemapEnabled && settings.AdvancedMode) {
            BeginIndent(list);
            DrawMultiplierSlider(list, "RimLight_Exposure", ref settings.Exposure, 0.5f, 2.0f);
            DrawPercentSlider(list, "RimLight_Warmth", ref settings.Warmth, -0.5f, 0.5f, signed: true);
            DrawPercentSlider(list, "RimLight_Vignette", ref settings.Vignette, 0f, 0.8f);
            EndIndent(list);
        }
    }

    private static void DrawFooter(Rect inRect, RimLightSettings settings) {
        var buttonY = inRect.yMax - 30f;
        var buttonWidth = Math.Min(150f, (inRect.width - 12f) * 0.5f);

        if (Widgets.ButtonText(new Rect(inRect.x, buttonY, buttonWidth, 30f), "RimLight_ResetDefaults".Translate())) {
            settings.ResetDefaults();
        }

#if DEBUG
        var reloadRect = new Rect(inRect.xMax - buttonWidth, buttonY, buttonWidth, 30f);
        if (Widgets.ButtonText(reloadRect, "RimLight_ReloadShaders".Translate())) {
            RimLightPipeline.RequestShaderReload();
        }
#endif
    }

    private static void DrawQualitySlider(Listing_Standard list, ref RimLightGiQuality quality) {
        var qualityLabel = quality switch {
            RimLightGiQuality.Performance => "RimLight_GiQuality_Performance".Translate(),
            RimLightGiQuality.Ultra => "RimLight_GiQuality_Ultra".Translate(),
            _ => "RimLight_GiQuality_Standard".Translate()
        };
        list.Label("RimLight_GiQuality".Translate(qualityLabel.Named("VALUE")));
        var raw = Widgets.HorizontalSlider(
            list.GetRect(22f),
            (float)quality,
            0f,
            2f,
            middleAlignment: false,
            roundTo: 1f);
        quality = (RimLightGiQuality)Math.Clamp((int)MathF.Round(raw), 0, 2);
        list.Gap(2f);
    }

    private static void DrawPercentSlider(
        Listing_Standard list,
        string translationKey,
        ref float value,
        float min,
        float max,
        bool signed = false) {
        var pct = (int)MathF.Round(value * 100f);
        var formatted = signed && pct > 0 ? $"+{pct}%" : $"{pct}%";
        list.Label(translationKey.Translate(formatted.Named("VALUE")));
        value = Widgets.HorizontalSlider(
            list.GetRect(22f),
            value,
            min,
            max,
            middleAlignment: false,
            roundTo: 0.05f);
        list.Gap(2f);
    }

    private static void DrawMultiplierSlider(
        Listing_Standard list,
        string translationKey,
        ref float value,
        float min,
        float max) {
        var formatted = value.ToString("0.0", CultureInfo.InvariantCulture) + "x";
        list.Label(translationKey.Translate(formatted.Named("VALUE")));
        value = Widgets.HorizontalSlider(
            list.GetRect(22f),
            value,
            min,
            max,
            middleAlignment: false,
            roundTo: 0.1f);
        list.Gap(2f);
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