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

vec3 AgxDefaultContrastApprox(vec3 x) {
    vec3 x2 = x * x;
    vec3 x4 = x2 * x2;
    return + 15.5   * x4 * x2
           - 40.14  * x4 * x
           + 31.96  * x4
           - 6.868  * x2 * x
           + 0.4298 * x2
           + 0.1191 * x
           - 0.00232;
}

// Minimal AgX (Troy Sobotka / Benjamin Wrensch) with Blender-style Punchy look, outputting display sRGB.
// Inset/outset rotations prevent per-channel hue skew when intense colored GI lights mix.
vec3 AgxFilmSrgb(vec3 val) {
    const mat3 agxMat = mat3(
        vec3(0.842479062253094,  0.0423282422610123, 0.0423756549057051),
        vec3(0.0784335999999992, 0.878468636469772,  0.0784336),
        vec3(0.0792237451477643, 0.0791661274605434, 0.879142973793104)
    );
    const mat3 agxMatInv = mat3(
        vec3( 1.19687900512017,   -0.0528968517574562, -0.0529716355144438),
        vec3(-0.0980208811401368,  1.15190312990417,   -0.0980434501171241),
        vec3(-0.0990297440797205, -0.0989611768448433,  1.15107367264116)
    );
    // Calibrated to RimWorld's SDR [0..1] + Bloom (~0..4) working range rather than cinema 16-stop HDR
    // so shadows stay crisp and bright daylight stays vivid without a shadow-lifting pre-boost.
    const float minEv = -11.2;
    const float maxEv = 2.0;

    val = agxMat * max(val, vec3(0.0));
    val = clamp(log2(max(val, vec3(1e-10))), minEv, maxEv);
    val = (val - minEv) / (maxEv - minEv);
    val = clamp(AgxDefaultContrastApprox(val), 0.0, 1.0);

    // Punchy look in AgX log-encoded display space (crisp shadow contrast with clean AgX hue roll-off)
    val = pow(max(val, vec3(1e-7)), vec3(1.35));
    float luma = dot(val, vec3(0.2126, 0.7152, 0.0722));
    val = luma + 1.15 * (val - luma);

    return clamp(agxMatInv * val, 0.0, 1.0);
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

    // Optional AgX filmic tonemap
    vec3 outRgb = pc.p0.z > 0.5
        ? AgxFilmSrgb(lin)
        : pow(clamp(lin, 0.0, 1.0), vec3(1.0 / 2.2));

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
