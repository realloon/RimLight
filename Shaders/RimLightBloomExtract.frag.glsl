#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D _SceneTex;
layout(set = 0, binding = 1) uniform sampler2D _EmissiveGrid;

// p0: x = threshold, y = softKnee, z = useEmissive (0 or 1), w = unused
// p1: x = camMinX, y = camMaxZ, z = camSizeX, w = camSizeZ
// p2: x = mapWidth, y = mapHeight, z = pointIntensity, w = unused
layout(push_constant) uniform Push {
    vec4 p0;
    vec4 p1;
    vec4 p2;
} pc;

#include "RimLightCommon.glsl"

vec3 sampleEmissiveSeed(vec2 worldXZ, ivec2 mapSize, vec3 tapSrgb, float intensity) {
    float visible = smoothstep(0.004, 0.04, max(tapSrgb.r, max(tapSrgb.g, tapSrgb.b)));
    if (visible <= 0.001) {
        return vec3(0.0);
    }

    ivec2 cell = ivec2(floor(worldXZ));
    if (cell.x < 0 || cell.y < 0 || cell.x >= mapSize.x || cell.y >= mapSize.y) {
        return vec3(0.0);
    }

    vec4 emEnc = texelFetch(_EmissiveGrid, cell, 0);
    if (emEnc.a <= 0.001) {
        return vec3(0.0);
    }

    vec3 emLin = (emEnc.rgb * emEnc.rgb) * MAX_EMISSIVE_HDR;
    float localDist = length(fract(worldXZ) - 0.5);
    float seed = max(0.0, 1.0 - localDist * 2.0);
    vec3 emScaled = emLin * (seed * seed * visible * intensity * 2.6);
    float peak = max(emScaled.r, max(emScaled.g, emScaled.b));
    return emScaled / (1.0 + 0.25 * peak);
}

void main() {
    // 4-tap bilinear box covers the exact 4x4 full-res footprint into quarter-res mip 0 without shimmer.
    vec2 texel = 1.0 / vec2(textureSize(_SceneTex, 0));
    vec3 s00 = max(textureLod(_SceneTex, vUv + vec2(-texel.x, -texel.y), 0.0).rgb, vec3(0.0));
    vec3 s10 = max(textureLod(_SceneTex, vUv + vec2( texel.x, -texel.y), 0.0).rgb, vec3(0.0));
    vec3 s01 = max(textureLod(_SceneTex, vUv + vec2(-texel.x,  texel.y), 0.0).rgb, vec3(0.0));
    vec3 s11 = max(textureLod(_SceneTex, vUv + vec2( texel.x,  texel.y), 0.0).rgb, vec3(0.0));
    vec3 srgb = (s00 + s10 + s01 + s11) * 0.25;
    vec3 lin = pow(srgb, vec3(2.2));

    // Screen highlight extraction (threshold keeps daytime snow/stone clean).
    float brightness = max(lin.r, max(lin.g, lin.b));
    float threshold = max(pc.p0.x, 0.0001);
    float knee = clamp(pc.p0.y, 0.0001, threshold);

    float soft = clamp(brightness - threshold + knee, 0.0, 2.0 * knee);
    soft = (soft * soft) / (4.0 * knee + 0.00001);
    float contribution = max(soft, brightness - threshold) / max(brightness, 0.00001);
    vec3 bloomSeed = lin * max(contribution, 0.0);

    // Light-driven HDR seed sampled at the exact 4 half-res sub-pixel centers to prevent zoomed-out pan flicker.
    if (pc.p0.z > 0.5 && pc.p2.z > 0.001) {
        vec3 srgbMax = max(max(s00, s10), max(s01, s11));
        if (max(srgbMax.r, max(srgbMax.g, srgbMax.b)) > 0.004) {
            vec2 worldXZ = vec2(pc.p1.x + vUv.x * pc.p1.z, pc.p1.y - vUv.y * pc.p1.w);
            vec2 subWorld = texel * vec2(pc.p1.z, pc.p1.w);
            ivec2 mapSize = ivec2(pc.p2.xy + 0.5);
            float intensity = clamp(pc.p2.z, 0.0, 2.5);

            vec3 emSum = sampleEmissiveSeed(worldXZ + vec2(-subWorld.x,  subWorld.y), mapSize, s00, intensity)
                       + sampleEmissiveSeed(worldXZ + vec2( subWorld.x,  subWorld.y), mapSize, s10, intensity)
                       + sampleEmissiveSeed(worldXZ + vec2(-subWorld.x, -subWorld.y), mapSize, s01, intensity)
                       + sampleEmissiveSeed(worldXZ + vec2( subWorld.x, -subWorld.y), mapSize, s11, intensity);
            bloomSeed += emSum * 0.25;
        }
    }

    outColor = vec4(bloomSeed, 1.0);
}
