#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

// Cascade 0 in Direction-Major layout (e.g. 512x256 -> 2x2 angle blocks of 256x128 probes)
layout(set = 0, binding = 0) uniform sampler2D _Cascade0;
// Exact 1-tile map grid (.g > 0.5 = solid wall/closed door) for zero-bias symmetric wall classification
layout(set = 0, binding = 1) uniform sampler2D _WorldGrid;

// World bounds welded into the extra top metadata row (y == probeSide.y) of _RimLightGI
// so LightOverlay and _PrevGI always read the exact bounds matching the bound VkImage.
layout(push_constant) uniform Push {
    vec4 bounds; // xy = originXZ, zw = spanXZ (exact integers, bit-exact in float16)
} pc;

bool isWallWorld(vec2 worldPos, ivec2 mapSize) {
    ivec2 cell = ivec2(floor(worldPos));
    if (cell.x < 0 || cell.y < 0 || cell.x >= mapSize.x || cell.y >= mapSize.y) {
        return false;
    }
    return texelFetch(_WorldGrid, cell, 0).g > 0.5;
}

vec4 sampleProbeIrradiance(ivec2 p, ivec2 probeSide, ivec2 mapSize) {
    p = clamp(p, ivec2(0), probeSide - 1);
    vec2 probeWorld = pc.bounds.xy + ((vec2(p) + 0.5) / vec2(probeSide)) * pc.bounds.zw;
    if (isWallWorld(probeWorld, mapSize)) {
        return vec4(0.0, 0.0, 0.0, 0.0);
    }

    vec4 r0 = texelFetch(_Cascade0, p + ivec2(0, 0), 0);
    vec4 r1 = texelFetch(_Cascade0, p + ivec2(probeSide.x, 0), 0);
    vec4 r2 = texelFetch(_Cascade0, p + ivec2(0, probeSide.y), 0);
    vec4 r3 = texelFetch(_Cascade0, p + ivec2(probeSide.x, probeSide.y), 0);

    vec3 avg = (r0.rgb + r1.rgb + r2.rgb + r3.rgb) * 0.25;
    return vec4(avg, 1.0);
}

void main() {
    ivec2 probeSide = textureSize(_Cascade0, 0) >> 1;
    ivec2 rawP = ivec2(gl_FragCoord.xy);
    if (rawP.y >= probeSide.y) {
        outColor = pc.bounds;
        return;
    }

    ivec2 mapSize = textureSize(_WorldGrid, 0);
    ivec2 p = clamp(rawP, ivec2(0), probeSide - 1);
    vec4 center = sampleProbeIrradiance(p, probeSide, mapSize);

    // Keep solid wall probes zeroed so room light never bleeds across 1-tile walls
    if (center.a < 0.5) {
        outColor = vec4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    // Gentle wall-aware 3x3 tent filter smooths Cascade 0's 4-ray near-field pattern right beside torches.
    // Diagonal taps are gated on BOTH adjacent cardinal probes being open air to prevent diagonal corner bleed.
    vec3 sum = center.rgb * 4.0;
    float wSum = 4.0;

    vec4 nW = sampleProbeIrradiance(p + ivec2(-1, 0), probeSide, mapSize);
    vec4 nE = sampleProbeIrradiance(p + ivec2( 1, 0), probeSide, mapSize);
    vec4 nS = sampleProbeIrradiance(p + ivec2( 0,-1), probeSide, mapSize);
    vec4 nN = sampleProbeIrradiance(p + ivec2( 0, 1), probeSide, mapSize);

    bool openW = nW.a > 0.5;
    bool openE = nE.a > 0.5;
    bool openS = nS.a > 0.5;
    bool openN = nN.a > 0.5;

    if (openW) { sum += nW.rgb * 2.0; wSum += 2.0; }
    if (openE) { sum += nE.rgb * 2.0; wSum += 2.0; }
    if (openS) { sum += nS.rgb * 2.0; wSum += 2.0; }
    if (openN) { sum += nN.rgb * 2.0; wSum += 2.0; }

    if (openW && openS) {
        vec4 n = sampleProbeIrradiance(p + ivec2(-1, -1), probeSide, mapSize);
        if (n.a > 0.5) { sum += n.rgb; wSum += 1.0; }
    }
    if (openE && openS) {
        vec4 n = sampleProbeIrradiance(p + ivec2(1, -1), probeSide, mapSize);
        if (n.a > 0.5) { sum += n.rgb; wSum += 1.0; }
    }
    if (openW && openN) {
        vec4 n = sampleProbeIrradiance(p + ivec2(-1, 1), probeSide, mapSize);
        if (n.a > 0.5) { sum += n.rgb; wSum += 1.0; }
    }
    if (openE && openN) {
        vec4 n = sampleProbeIrradiance(p + ivec2(1, 1), probeSide, mapSize);
        if (n.a > 0.5) { sum += n.rgb; wSum += 1.0; }
    }

    outColor = vec4(sum / wSum, 1.0);
}
