using Verse;

namespace RimLight;

public enum RimLightGiQuality {
    Performance = 0,
    Standard = 1,
    Ultra = 2
}

public sealed class RimLightSettings : ModSettings {
    private enum SyncMode {
        Expose,
        Reset,
        CheckDefault
    }

    public bool Enabled;
    public bool AdvancedMode;
    public bool ShowMainButton;

    public bool LightingEnabled;
    public bool SkyLightEnabled;
    public float SkyLightIntensity;
    public float NightDarkness;
    public float IndoorAmbient;

    public bool SunShadowsEnabled;
    public float SunShadowStrength;
    public float SunShadowSoftness;
    public float DawnDuskTint;
    public bool RainWetnessEnabled;
    public float RainWetnessStrength;

    public bool PointLightsEnabled;
    public RimLightGiQuality GiQuality;
    public float PointLightIntensity;
    public float PointLightRadiusScale;
    public float IndirectBounce;
    public bool ProjectileLightsEnabled;

    public bool BloomEnabled;
    public float BloomIntensity;
    public float BloomThreshold;
    public float BloomRadius;

    public bool TonemapEnabled;
    public float Exposure;
    public float Warmth;
    public float Vignette;
    public bool DayNightGradingEnabled;
    public float DayNightGradingStrength;

    public RimLightSettings() => ResetDefaults();

    public bool IsDefault() {
        var allDefault = true;
        SyncVisual(SyncMode.CheckDefault, ref allDefault);
        return allDefault;
    }

    public void ResetDefaults() {
        var unused = true;
        SyncVisual(SyncMode.Reset, ref unused);
    }

    public override void ExposeData() {
        Scribe_Values.Look(ref AdvancedMode, nameof(AdvancedMode));
        Scribe_Values.Look(ref ShowMainButton, nameof(ShowMainButton));
        var unused = true;
        SyncVisual(SyncMode.Expose, ref unused);
    }

    private void SyncVisual(SyncMode mode, ref bool allDefault) {
        Sync(mode, ref Enabled, nameof(Enabled), true, ref allDefault);

        Sync(mode, ref LightingEnabled, nameof(LightingEnabled), true, ref allDefault);
        Sync(mode, ref SkyLightEnabled, nameof(SkyLightEnabled), true, ref allDefault);
        Sync(mode, ref SkyLightIntensity, nameof(SkyLightIntensity), 1.00f, ref allDefault);
        Sync(mode, ref NightDarkness, nameof(NightDarkness), 0.25f, ref allDefault);
        Sync(mode, ref IndoorAmbient, nameof(IndoorAmbient), 0.70f, ref allDefault);

        Sync(mode, ref SunShadowsEnabled, nameof(SunShadowsEnabled), true, ref allDefault);
        Sync(mode, ref SunShadowStrength, nameof(SunShadowStrength), 0.70f, ref allDefault);
        Sync(mode, ref SunShadowSoftness, nameof(SunShadowSoftness), 0.55f, ref allDefault);
        Sync(mode, ref DawnDuskTint, nameof(DawnDuskTint), 0.80f, ref allDefault);
        Sync(mode, ref RainWetnessEnabled, nameof(RainWetnessEnabled), true, ref allDefault);
        Sync(mode, ref RainWetnessStrength, nameof(RainWetnessStrength), 1.00f, ref allDefault);

        Sync(mode, ref PointLightsEnabled, nameof(PointLightsEnabled), true, ref allDefault);
        Sync(mode, ref GiQuality, nameof(GiQuality), RimLightGiQuality.Standard, ref allDefault);
        Sync(mode, ref PointLightIntensity, nameof(PointLightIntensity), 1.25f, ref allDefault);
        Sync(mode, ref PointLightRadiusScale, nameof(PointLightRadiusScale), 1.00f, ref allDefault);
        Sync(mode, ref IndirectBounce, nameof(IndirectBounce), 0.35f, ref allDefault);
        Sync(mode, ref ProjectileLightsEnabled, nameof(ProjectileLightsEnabled), true, ref allDefault);

        Sync(mode, ref BloomEnabled, nameof(BloomEnabled), true, ref allDefault);
        Sync(mode, ref BloomIntensity, nameof(BloomIntensity), 0.65f, ref allDefault);
        Sync(mode, ref BloomThreshold, nameof(BloomThreshold), 0.85f, ref allDefault);
        Sync(mode, ref BloomRadius, nameof(BloomRadius), 1.00f, ref allDefault);

        Sync(mode, ref TonemapEnabled, nameof(TonemapEnabled), true, ref allDefault);
        Sync(mode, ref Exposure, nameof(Exposure), 1.10f, ref allDefault);
        Sync(mode, ref Warmth, nameof(Warmth), 0.05f, ref allDefault);
        Sync(mode, ref Vignette, nameof(Vignette), 0.25f, ref allDefault);
        Sync(mode, ref DayNightGradingEnabled, nameof(DayNightGradingEnabled), true, ref allDefault);
        Sync(mode, ref DayNightGradingStrength, nameof(DayNightGradingStrength), 1.00f, ref allDefault);
    }

    private static void Sync(SyncMode mode, ref bool field, string name, bool defaultValue, ref bool allDefault) {
        switch (mode) {
            case SyncMode.Expose:
                Scribe_Values.Look(ref field, name, defaultValue);
                break;
            case SyncMode.Reset:
                field = defaultValue;
                break;
            case SyncMode.CheckDefault:
                allDefault &= field == defaultValue;
                break;
        }
    }

    private static void Sync(SyncMode mode, ref float field, string name, float defaultValue, ref bool allDefault) {
        switch (mode) {
            case SyncMode.Expose:
                Scribe_Values.Look(ref field, name, defaultValue);
                break;
            case SyncMode.Reset:
                field = defaultValue;
                break;
            case SyncMode.CheckDefault:
                allDefault &= MathF.Abs(field - defaultValue) <= 0.0001f;
                break;
        }
    }

    private static void Sync<T>(SyncMode mode, ref T field, string name, T defaultValue, ref bool allDefault)
        where T : struct, Enum {
        switch (mode) {
            case SyncMode.Expose:
                Scribe_Values.Look(ref field, name, defaultValue);
                break;
            case SyncMode.Reset:
                field = defaultValue;
                break;
            case SyncMode.CheckDefault:
                allDefault &= EqualityComparer<T>.Default.Equals(field, defaultValue);
                break;
        }
    }
}