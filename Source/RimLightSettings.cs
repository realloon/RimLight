using Verse;

namespace RimLight;

public enum RimLightGiQuality {
    Performance = 0,
    Standard = 1,
    Ultra = 2
}

public sealed class RimLightSettings : ModSettings {
    private const bool DefaultEnabled = true;
    private const bool DefaultAdvancedMode = false;
    private const bool DefaultShowMainButton = false;

    private const bool DefaultLightingEnabled = true;
    private const bool DefaultSkyLightEnabled = true;
    private const float DefaultSkyLightIntensity = 1.00f;
    private const float DefaultNightDarkness = 0.25f;
    private const float DefaultIndoorAmbient = 0.70f;

    private const bool DefaultSunShadowsEnabled = true;
    private const float DefaultSunShadowStrength = 0.70f;
    private const float DefaultSunShadowSoftness = 0.55f;
    private const float DefaultDawnDuskTint = 0.80f;
    private const bool DefaultRainWetnessEnabled = true;
    private const float DefaultRainWetnessStrength = 1.00f;

    private const bool DefaultPointLightsEnabled = true;
    private const RimLightGiQuality DefaultGiQuality = RimLightGiQuality.Standard;
    private const float DefaultPointLightIntensity = 1.25f;
    private const float DefaultPointLightRadiusScale = 1.00f;
    private const float DefaultIndirectBounce = 0.35f;
    private const bool DefaultProjectileLightsEnabled = true;

    private const bool DefaultBloomEnabled = true;
    private const float DefaultBloomIntensity = 0.65f;
    private const float DefaultBloomThreshold = 0.85f;
    private const float DefaultBloomRadius = 1.00f;

    private const bool DefaultTonemapEnabled = true;
    private const float DefaultExposure = 1.10f;
    private const float DefaultWarmth = 0.05f;
    private const float DefaultVignette = 0.25f;
    private const bool DefaultDayNightGradingEnabled = true;
    private const float DefaultDayNightGradingStrength = 1.00f;

    public bool Enabled = DefaultEnabled;
    public bool AdvancedMode = DefaultAdvancedMode;
    public bool ShowMainButton = DefaultShowMainButton;

    public bool LightingEnabled = DefaultLightingEnabled;
    public bool SkyLightEnabled = DefaultSkyLightEnabled;
    public float SkyLightIntensity = DefaultSkyLightIntensity;
    public float NightDarkness = DefaultNightDarkness;
    public float IndoorAmbient = DefaultIndoorAmbient;

    public bool SunShadowsEnabled = DefaultSunShadowsEnabled;
    public float SunShadowStrength = DefaultSunShadowStrength;
    public float SunShadowSoftness = DefaultSunShadowSoftness;
    public float DawnDuskTint = DefaultDawnDuskTint;
    public bool RainWetnessEnabled = DefaultRainWetnessEnabled;
    public float RainWetnessStrength = DefaultRainWetnessStrength;

    public bool PointLightsEnabled = DefaultPointLightsEnabled;
    public RimLightGiQuality GiQuality = DefaultGiQuality;
    public float PointLightIntensity = DefaultPointLightIntensity;
    public float PointLightRadiusScale = DefaultPointLightRadiusScale;
    public float IndirectBounce = DefaultIndirectBounce;
    public bool ProjectileLightsEnabled = DefaultProjectileLightsEnabled;

    public bool BloomEnabled = DefaultBloomEnabled;
    public float BloomIntensity = DefaultBloomIntensity;
    public float BloomThreshold = DefaultBloomThreshold;
    public float BloomRadius = DefaultBloomRadius;

    public bool TonemapEnabled = DefaultTonemapEnabled;
    public float Exposure = DefaultExposure;
    public float Warmth = DefaultWarmth;
    public float Vignette = DefaultVignette;
    public bool DayNightGradingEnabled = DefaultDayNightGradingEnabled;
    public float DayNightGradingStrength = DefaultDayNightGradingStrength;

    public bool IsDefault() =>
        Enabled == DefaultEnabled
        && LightingEnabled == DefaultLightingEnabled
        && SkyLightEnabled == DefaultSkyLightEnabled
        && NearlyEqual(SkyLightIntensity, DefaultSkyLightIntensity)
        && NearlyEqual(NightDarkness, DefaultNightDarkness)
        && NearlyEqual(IndoorAmbient, DefaultIndoorAmbient)
        && SunShadowsEnabled == DefaultSunShadowsEnabled
        && NearlyEqual(SunShadowStrength, DefaultSunShadowStrength)
        && NearlyEqual(SunShadowSoftness, DefaultSunShadowSoftness)
        && NearlyEqual(DawnDuskTint, DefaultDawnDuskTint)
        && RainWetnessEnabled == DefaultRainWetnessEnabled
        && NearlyEqual(RainWetnessStrength, DefaultRainWetnessStrength)
        && PointLightsEnabled == DefaultPointLightsEnabled
        && GiQuality == DefaultGiQuality
        && NearlyEqual(PointLightIntensity, DefaultPointLightIntensity)
        && NearlyEqual(PointLightRadiusScale, DefaultPointLightRadiusScale)
        && NearlyEqual(IndirectBounce, DefaultIndirectBounce)
        && ProjectileLightsEnabled == DefaultProjectileLightsEnabled
        && BloomEnabled == DefaultBloomEnabled
        && NearlyEqual(BloomIntensity, DefaultBloomIntensity)
        && NearlyEqual(BloomThreshold, DefaultBloomThreshold)
        && NearlyEqual(BloomRadius, DefaultBloomRadius)
        && TonemapEnabled == DefaultTonemapEnabled
        && NearlyEqual(Exposure, DefaultExposure)
        && NearlyEqual(Warmth, DefaultWarmth)
        && NearlyEqual(Vignette, DefaultVignette)
        && DayNightGradingEnabled == DefaultDayNightGradingEnabled
        && NearlyEqual(DayNightGradingStrength, DefaultDayNightGradingStrength);

    private static bool NearlyEqual(float a, float b) => MathF.Abs(a - b) <= 0.0001f;

    public void ResetDefaults() {
        Enabled = DefaultEnabled;

        LightingEnabled = DefaultLightingEnabled;
        SkyLightEnabled = DefaultSkyLightEnabled;
        SkyLightIntensity = DefaultSkyLightIntensity;
        NightDarkness = DefaultNightDarkness;
        IndoorAmbient = DefaultIndoorAmbient;

        SunShadowsEnabled = DefaultSunShadowsEnabled;
        SunShadowStrength = DefaultSunShadowStrength;
        SunShadowSoftness = DefaultSunShadowSoftness;
        DawnDuskTint = DefaultDawnDuskTint;
        RainWetnessEnabled = DefaultRainWetnessEnabled;
        RainWetnessStrength = DefaultRainWetnessStrength;

        PointLightsEnabled = DefaultPointLightsEnabled;
        GiQuality = DefaultGiQuality;
        PointLightIntensity = DefaultPointLightIntensity;
        PointLightRadiusScale = DefaultPointLightRadiusScale;
        IndirectBounce = DefaultIndirectBounce;
        ProjectileLightsEnabled = DefaultProjectileLightsEnabled;

        BloomEnabled = DefaultBloomEnabled;
        BloomIntensity = DefaultBloomIntensity;
        BloomThreshold = DefaultBloomThreshold;
        BloomRadius = DefaultBloomRadius;

        TonemapEnabled = DefaultTonemapEnabled;
        Exposure = DefaultExposure;
        Warmth = DefaultWarmth;
        Vignette = DefaultVignette;
        DayNightGradingEnabled = DefaultDayNightGradingEnabled;
        DayNightGradingStrength = DefaultDayNightGradingStrength;
    }

    public override void ExposeData() {
        Scribe_Values.Look(ref Enabled, nameof(Enabled), DefaultEnabled);
        Scribe_Values.Look(ref AdvancedMode, nameof(AdvancedMode));
        Scribe_Values.Look(ref ShowMainButton, nameof(ShowMainButton));

        Scribe_Values.Look(ref LightingEnabled, nameof(LightingEnabled), DefaultLightingEnabled);
        Scribe_Values.Look(ref SkyLightEnabled, nameof(SkyLightEnabled), DefaultSkyLightEnabled);
        Scribe_Values.Look(ref SkyLightIntensity, nameof(SkyLightIntensity), DefaultSkyLightIntensity);
        Scribe_Values.Look(ref NightDarkness, nameof(NightDarkness), DefaultNightDarkness);
        Scribe_Values.Look(ref IndoorAmbient, nameof(IndoorAmbient), DefaultIndoorAmbient);

        Scribe_Values.Look(ref SunShadowsEnabled, nameof(SunShadowsEnabled), DefaultSunShadowsEnabled);
        Scribe_Values.Look(ref SunShadowStrength, nameof(SunShadowStrength), DefaultSunShadowStrength);
        Scribe_Values.Look(ref SunShadowSoftness, nameof(SunShadowSoftness), DefaultSunShadowSoftness);
        Scribe_Values.Look(ref DawnDuskTint, nameof(DawnDuskTint), DefaultDawnDuskTint);
        Scribe_Values.Look(ref RainWetnessEnabled, nameof(RainWetnessEnabled), DefaultRainWetnessEnabled);
        Scribe_Values.Look(ref RainWetnessStrength, nameof(RainWetnessStrength), DefaultRainWetnessStrength);

        Scribe_Values.Look(ref PointLightsEnabled, nameof(PointLightsEnabled), DefaultPointLightsEnabled);
        Scribe_Values.Look(ref GiQuality, nameof(GiQuality), DefaultGiQuality);
        Scribe_Values.Look(ref PointLightIntensity, nameof(PointLightIntensity), DefaultPointLightIntensity);
        Scribe_Values.Look(ref PointLightRadiusScale, nameof(PointLightRadiusScale), DefaultPointLightRadiusScale);
        Scribe_Values.Look(ref IndirectBounce, nameof(IndirectBounce), DefaultIndirectBounce);
        Scribe_Values.Look(ref ProjectileLightsEnabled, nameof(ProjectileLightsEnabled),
            DefaultProjectileLightsEnabled);

        Scribe_Values.Look(ref BloomEnabled, nameof(BloomEnabled), DefaultBloomEnabled);
        Scribe_Values.Look(ref BloomIntensity, nameof(BloomIntensity), DefaultBloomIntensity);
        Scribe_Values.Look(ref BloomThreshold, nameof(BloomThreshold), DefaultBloomThreshold);
        Scribe_Values.Look(ref BloomRadius, nameof(BloomRadius), DefaultBloomRadius);

        Scribe_Values.Look(ref TonemapEnabled, nameof(TonemapEnabled), DefaultTonemapEnabled);
        Scribe_Values.Look(ref Exposure, nameof(Exposure), DefaultExposure);
        Scribe_Values.Look(ref Warmth, nameof(Warmth), DefaultWarmth);
        Scribe_Values.Look(ref Vignette, nameof(Vignette), DefaultVignette);
        Scribe_Values.Look(ref DayNightGradingEnabled, nameof(DayNightGradingEnabled), DefaultDayNightGradingEnabled);
        Scribe_Values.Look(ref DayNightGradingStrength, nameof(DayNightGradingStrength),
            DefaultDayNightGradingStrength);
    }
}