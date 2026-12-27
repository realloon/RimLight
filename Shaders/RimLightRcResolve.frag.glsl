#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

// Cascade 0 in Direction-Major layout (e.g. 512x256 -> 2x2 angle blocks of 256x128 probes)
layout(set = 0, binding = 0) uniform sampler2D _Cascade0;
// Unified scene texture (2x probe resolution): .a > 0.5 marks solid wall occupancy
layout(set = 0, binding = 1) uniform sampler2D _SceneTex;

// World bounds welded into the extra top metadata row (y == probeSide.y) of _RimLightGI
// so LightOverlay and _PrevGI always read the exact bounds matching the bound VkImage.
layout(push_constant) uniform Push {
    vec4 bounds; // xy = originXZ, zw = spanXZ (exact integers, bit-exact in float16)
} pc;

vec4 sampleProbeIrradiance(ivec2 p, ivec2 probeSide) {
    p = clamp(p, ivec2(0), probeSide - 1);
    // Match RimLightRcCascade's exact probe-center scene lookup (ivec2((p + 0.5) * 2.0) == p * 2 + 1)
    // so shadowed indoor air probes keep alpha = 1.0 instead of being misclassified as solid walls.
    if (texelFetch(_SceneTex, p * 2 + ivec2(1, 1), 0).a > 0.5) {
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

    ivec2 p = clamp(rawP, ivec2(0), probeSide - 1);
    vec4 center = sampleProbeIrradiance(p, probeSide);

    // Keep solid wall probes zeroed so room light never bleeds across 1-tile walls
    if (center.a < 0.5) {
        outColor = vec4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    // Gentle wall-aware 3x3 tent filter smooths Cascade 0's 4-ray near-field pattern right beside torches
    vec3 sum = center.rgb * 4.0;
    float wSum = 4.0;

    ivec2 card[4] = ivec2[4](ivec2(-1, 0), ivec2(1, 0), ivec2(0, -1), ivec2(0, 1));
    for (int i = 0; i < 4; i++) {
        vec4 n = sampleProbeIrradiance(p + card[i], probeSide);
        if (n.a > 0.5) {
            sum += n.rgb * 2.0;
            wSum += 2.0;
        }
    }

    ivec2 diag[4] = ivec2[4](ivec2(-1, -1), ivec2(1, -1), ivec2(-1, 1), ivec2(1, 1));
    for (int i = 0; i < 4; i++) {
        vec4 n = sampleProbeIrradiance(p + diag[i], probeSide);
        if (n.a > 0.5) {
            sum += n.rgb;
            wSum += 1.0;
        }
    }

    outColor = vec4(sum / wSum, 1.0);
}
