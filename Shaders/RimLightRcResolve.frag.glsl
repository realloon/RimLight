#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

// Cascade 0 in Direction-Major 512x512 layout: 2x2 angle blocks of 256x256 probes
layout(set = 0, binding = 0) uniform sampler2D _Cascade0;

const int PROBE_SIDE = 256;

vec4 sampleProbeIrradiance(ivec2 p) {
    p = clamp(p, ivec2(0), ivec2(PROBE_SIDE - 1));
    vec4 r0 = texelFetch(_Cascade0, p + ivec2(0, 0), 0);
    vec4 r1 = texelFetch(_Cascade0, p + ivec2(PROBE_SIDE, 0), 0);
    vec4 r2 = texelFetch(_Cascade0, p + ivec2(0, PROBE_SIDE), 0);
    vec4 r3 = texelFetch(_Cascade0, p + ivec2(PROBE_SIDE, PROBE_SIDE), 0);

    // Wall probes return vec4(0) in Cascade0 (alpha == 0 across all 4 rays and rgb == 0)
    vec3 avg = (r0.rgb + r1.rgb + r2.rgb + r3.rgb) * 0.25;
    float isAir = step(1e-5, r0.a + r1.a + r2.a + r3.a + dot(avg, vec3(1.0)));
    return vec4(avg, isAir);
}

void main() {
    ivec2 p = clamp(ivec2(gl_FragCoord.xy), ivec2(0), ivec2(PROBE_SIDE - 1));
    vec4 center = sampleProbeIrradiance(p);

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
        vec4 n = sampleProbeIrradiance(p + card[i]);
        if (n.a > 0.5) {
            sum += n.rgb * 2.0;
            wSum += 2.0;
        }
    }

    ivec2 diag[4] = ivec2[4](ivec2(-1, -1), ivec2(1, -1), ivec2(-1, 1), ivec2(1, 1));
    for (int i = 0; i < 4; i++) {
        vec4 n = sampleProbeIrradiance(p + diag[i]);
        if (n.a > 0.5) {
            sum += n.rgb;
            wSum += 1.0;
        }
    }

    outColor = vec4(sum / wSum, 1.0);
}
