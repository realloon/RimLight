#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D _SceneTex;
layout(set = 0, binding = 1) uniform sampler2D _BloomTex;

// p0: x = bloomIntensity, y = exposure, z = tonemapEnabled, w = vignette
// p1: x = warmth, y = vanillaSaturation, z = unused, w = unused
layout(push_constant) uniform Push {
    vec4 p0;
    vec4 p1;
} pc;

vec3 AcesFilm(vec3 x) {
    const float a = 2.51;
    const float b = 0.03;
    const float c = 2.43;
    const float d = 0.59;
    const float e = 0.14;
    return clamp((x * (a * x + b)) / (x * (c * x + d) + e), 0.0, 1.0);
}

void main() {
    vec3 srgb = max(textureLod(_SceneTex, vUv, 0.0).rgb, vec3(0.0));
    vec3 lin = pow(srgb, vec3(2.2));

    vec3 bloom = max(textureLod(_BloomTex, vUv, 0.0).rgb, vec3(0.0));
    lin += bloom * pc.p0.x;

    // Subtle white-balance warmth shift in linear space
    float warmth = pc.p1.x;
    vec3 balance = vec3(1.0 + warmth * 0.25, 1.0 + warmth * 0.05, 1.0 - warmth * 0.25);
    lin *= max(balance, vec3(0.1));

    // Exposure
    lin *= pc.p0.y;

    // Optional ACES filmic tonemap (pre-scaled slightly so midtones match vanilla luminance)
    if (pc.p0.z > 0.5) {
        lin = AcesFilm(lin * 0.85);
    } else {
        lin = clamp(lin, 0.0, 1.0);
    }

    vec3 outRgb = pow(max(lin, vec3(0.0)), vec3(1.0 / 2.2));

    // Subtle edge vignette
    float vigStrength = pc.p0.w;
    if (vigStrength > 0.001) {
        vec2 centered = vUv * 2.0 - 1.0;
        float dist2 = dot(centered, centered);
        float vig = clamp(1.0 - dist2 * vigStrength * 0.45, 0.0, 1.0);
        outRgb *= vig;
    }

    // Preserve RimWorld's vanilla ColorCorrectionCurves saturation
    float lum = dot(outRgb, vec3(0.22, 0.707, 0.071));
    outRgb = clamp(mix(vec3(lum), outRgb, pc.p1.y), 0.0, 1.0);

    outColor = vec4(outRgb, 1.0);
}
