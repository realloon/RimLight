#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D _SceneTex;
layout(set = 0, binding = 1) uniform sampler2D _BloomTex;
layout(set = 0, binding = 2) uniform sampler2D _SceneDepth;
layout(set = 0, binding = 3) uniform sampler2D _WaterOutputTex;
layout(set = 0, binding = 4) uniform sampler2D _WaterGrid;
layout(set = 0, binding = 5) uniform sampler2D _RimLightGI;
layout(set = 0, binding = 6) uniform sampler2D _WorldGrid;

// p0: x = bloomIntensity, y = exposure, z = tonemapEnabled, w = vignette
// p1: x = warmth, y = vanillaSaturation, z = waterSheenActive (0 or 1), w = pointIntensity
// p2: x = camMinX, y = camMaxZ, z = camSizeX, w = camSizeZ
// p3: x = mapWidth, y = mapHeight, z = hasWaterOutput, w = wetness (0..1.5)
// p4: rgb = day/night shadow tint (linear), w = dayNightGradingActive (0 or 1)
// p5: rgb = day/night highlight tint (linear), w = dayNightSaturation
layout(push_constant) uniform Push {
    vec4 p0;
    vec4 p1;
    vec4 p2;
    vec4 p3;
    vec4 p4;
    vec4 p5;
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

float hash21(vec2 p) {
    vec3 p3 = fract(vec3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.x + p3.y) * p3.z);
}

float valueNoise2D(vec2 p) {
    vec2 i = floor(p);
    vec2 f = fract(p);
    vec2 u = f * f * (3.0 - 2.0 * f);
    float a = hash21(i + vec2(0.0, 0.0));
    float b = hash21(i + vec2(1.0, 0.0));
    float c = hash21(i + vec2(0.0, 1.0));
    float d = hash21(i + vec2(1.0, 1.0));
    return mix(mix(a, b, u.x), mix(c, d, u.x), u.y);
}

vec3 sampleAirGI(vec2 pos, vec2 giOrigin, vec2 invSpan, int giH) {
    vec2 uv = (pos - giOrigin) * invSpan;
    if (uv.x < 0.0 || uv.y < 0.0 || uv.x > 1.0 || uv.y > 1.0) {
        return vec3(0.0);
    }
    float v = clamp(uv.y * float(giH), 0.5, float(giH) - 0.5) / float(giH + 1);
    vec4 gi = textureLod(_RimLightGI, vec2(uv.x, v), 0.0);
    return gi.a > 0.001 ? gi.rgb / gi.a : vec3(0.0);
}

// Shared surface pass for exposed ground & water (zero extra render passes / RTs):
// - On open water: ~3-5% physical Fresnel GI sheen modulated by vanilla flow-mapped ripples
// - On unroofed wet land/floors: color-only porous darkening and chroma enrichment
vec3 applySurfaceEffects(vec3 baseLin) {
    bool doWater = pc.p1.z > 0.5 && pc.p1.w > 0.001;
    bool doWet = pc.p3.w > 0.001;
    if (!doWater && !doWet) {
        return baseLin;
    }

    ivec2 depthSize = textureSize(_SceneDepth, 0);
    ivec2 depthCoord = clamp(ivec2(vUv * vec2(depthSize)), ivec2(0), depthSize - ivec2(1));
    if (texelFetch(_SceneDepth, depthCoord, 0).r > 1e-5) {
        return baseLin;
    }

    vec2 worldXZ = vec2(pc.p2.x + vUv.x * pc.p2.z, pc.p2.y - vUv.y * pc.p2.w);
    vec2 mapSizeF = pc.p3.xy;
    if (worldXZ.x < 0.0 || worldXZ.y < 0.0 || worldXZ.x >= mapSizeF.x || worldXZ.y >= mapSizeF.y) {
        return baseLin;
    }

    ivec2 cell = ivec2(floor(worldXZ));
    vec4 cellWater = texelFetch(_WaterGrid, cell, 0);

    // 1. Open water GI Fresnel sheen
    if (cellWater.r >= 0.05) {
        if (!doWater) {
            return baseLin;
        }

        ivec2 giTexSize = textureSize(_RimLightGI, 0);
        int giH = giTexSize.y - 1;
        if (giTexSize.x < 16 || giH < 16) {
            return baseLin;
        }

        vec4 meta = texelFetch(_RimLightGI, ivec2(0, giH), 0);
        if (meta.z < 4.0 || meta.w < 4.0) {
            return baseLin;
        }

        vec2 giOrigin = meta.xy;
        vec2 invSpan = 1.0 / meta.zw;

        vec2 waveGrad = vec2(0.0);
        if (pc.p3.z > 0.5) {
            vec2 wTexel = 1.0 / vec2(textureSize(_WaterOutputTex, 0));
            float hL = textureLod(_WaterOutputTex, vUv + vec2(-1.5, 0.0) * wTexel, 0.0).r;
            float hR = textureLod(_WaterOutputTex, vUv + vec2( 1.5, 0.0) * wTexel, 0.0).r;
            float hU = textureLod(_WaterOutputTex, vUv + vec2(0.0, -1.5) * wTexel, 0.0).r;
            float hD = textureLod(_WaterOutputTex, vUv + vec2(0.0,  1.5) * wTexel, 0.0).r;
            waveGrad = vec2(hR - hL, hU - hD) * 14.0;
        }

        vec3 giC = sampleAirGI(worldXZ, giOrigin, invSpan, giH);
        vec3 giPert = sampleAirGI(worldXZ + waveGrad * 0.45, giOrigin, invSpan, giH);
        vec3 gi = max(giC, giPert) * pc.p1.w;
        float peak = max(gi.r, max(gi.g, gi.b));
        if (peak <= 1e-4) {
            return baseLin;
        }
        gi *= 1.0 / (1.0 + 0.35 * peak);

        float shoreFade = smoothstep(0.18, 0.72, textureLod(_WaterGrid, worldXZ / mapSizeF, 0.0).g);
        float fresnel = mix(0.030, 0.048, clamp(cellWater.r, 0.0, 1.0));
        float waveMod = clamp(0.78 + length(waveGrad) * 2.2, 0.78, 1.45);
        return baseLin + gi * (fresnel * waveMod * shoreFade);
    }

    // 2. Unroofed outdoor rain dampness: pure porous albedo darkening and chroma enrichment only
    // (no additive sky/GI sheen, no fake standing puddles; indoor roofed floors stay 100% dry).
    if (!doWet) {
        return baseLin;
    }

    vec4 worldData = texelFetch(_WorldGrid, cell, 0);
    if (worldData.r < 0.5 || worldData.g > 0.5) {
        return baseLin;
    }

    vec4 smoothSurf = textureLod(_WaterGrid, worldXZ / mapSizeF, 0.0);
    float shoreClear = 1.0 - smoothstep(0.01, 0.18, smoothSurf.r);
    float wetEligible = smoothstep(0.20, 0.65, smoothSurf.b) * shoreClear;
    if (wetEligible <= 0.001) {
        return baseLin;
    }

    float wetnessRaw = pc.p3.w;
    float wetClamped = clamp(wetnessRaw, 0.0, 1.0);
    float wetGain = clamp(wetnessRaw, 0.0, 1.5);
    float isFloor = smoothstep(0.74, 0.96, smoothSurf.b);
    float roofEdge = smoothstep(0.30, 0.80, textureLod(_WorldGrid, worldXZ / mapSizeF, 0.0).r);

    // Gentle world-locked dampness variation keeps large terrain patches organic rather than flat-tinted
    float dampVar = valueNoise2D(worldXZ * 0.26 + vec2(11.3, 4.7)) * 0.70
                  + valueNoise2D(worldXZ * 0.65 - vec2(5.1, 19.4)) * 0.30;
    float dampMask = wetClamped * roofEdge * wetEligible * mix(0.84, 1.0, dampVar);

    // Porous wet darkening + rich chroma shift (internal total reflection in a thin moisture film)
    float targetAlbedo = mix(0.74, 0.78, isFloor);
    float darkFactor = mix(1.0, targetAlbedo, clamp(dampMask * min(wetGain, 1.3), 0.0, 1.0));
    vec3 res = baseLin * darkFactor;
    float resLuma = dot(res, vec3(0.2126, 0.7152, 0.0722));
    return max(mix(vec3(resLuma), res, 1.0 + 0.15 * dampMask), vec3(0.0));
}

void main() {
    vec3 srgb = max(textureLod(_SceneTex, vUv, 0.0).rgb, vec3(0.0));
    vec3 lin = pow(srgb, vec3(2.2));

    lin = applySurfaceEffects(lin);

    vec3 bloom = max(textureLod(_BloomTex, vUv, 0.0).rgb, vec3(0.0));
    lin += bloom * pc.p0.x;

    // Subtle white-balance warmth shift in linear space
    float warmth = pc.p1.x;
    vec3 balance = vec3(1.0 + warmth * 0.25, 1.0 + warmth * 0.05, 1.0 - warmth * 0.25);
    lin *= max(balance, vec3(0.1));

    // Dynamic day/night split-toning (time-aware shadow/highlight grading)
    if (pc.p4.w > 0.5) {
        float gradeLuma = dot(lin, vec3(0.2126, 0.7152, 0.0722));
        float lightW = smoothstep(0.06, 0.28, sqrt(max(gradeLuma, 0.0)));
        lin *= mix(pc.p4.rgb, pc.p5.rgb, lightW);
        if (abs(pc.p5.w - 1.0) > 0.001) {
            float l = dot(lin, vec3(0.2126, 0.7152, 0.0722));
            lin = max(mix(vec3(l), lin, pc.p5.w), vec3(0.0));
        }
    }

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
