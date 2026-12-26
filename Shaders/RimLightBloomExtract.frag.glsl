#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D _SceneTex;
layout(set = 0, binding = 1) uniform sampler2D _EmissiveGrid;

// p0: x = threshold, y = softKnee, z = bloomEnabled (0 or 1), w = useEmissive (0 or 1)
// p1: x = camMinX, y = camMaxZ, z = camSizeX, w = camSizeZ
// p2: x = mapWidth, y = mapHeight, z = pointIntensity, w = unused
layout(push_constant) uniform Push {
    vec4 p0;
    vec4 p1;
    vec4 p2;
} pc;

const float MAX_EMISSIVE_HDR = 16.0;

void main() {
    if (pc.p0.z < 0.5) {
        outColor = vec4(0.0, 0.0, 0.0, 1.0);
        return;
    }

    vec3 srgb = max(textureLod(_SceneTex, vUv, 0.0).rgb, vec3(0.0));
    vec3 lin = pow(srgb, vec3(2.2));

    // High-threshold screen highlight extraction catches bright sparks/explosions/flame tips
    // while keeping daytime snow and pale stone floors crisp and haze-free.
    float brightness = max(lin.r, max(lin.g, lin.b));
    float threshold = max(pc.p0.x, 0.0001);
    float knee = clamp(pc.p0.y, 0.0001, threshold);

    float soft = clamp(brightness - threshold + knee, 0.0, 2.0 * knee);
    soft = (soft * soft) / (4.0 * knee + 0.00001);
    float contribution = max(soft, brightness - threshold) / max(brightness, 0.00001);
    vec3 bloomSeed = lin * max(contribution, 0.0);

    // Light-driven HDR point seed at each glower's cell center; the 7-level pyramid turns this
    // into a broad, translucent optical veiling glare that wraps naturally around the lamp and nearby air.
    if (pc.p0.w > 0.5 && pc.p2.z > 0.001) {
        float visible = smoothstep(0.004, 0.04, max(srgb.r, max(srgb.g, srgb.b)));
        if (visible > 0.001) {
            vec2 worldXZ = vec2(pc.p1.x + vUv.x * pc.p1.z, pc.p1.y - vUv.y * pc.p1.w);
            ivec2 mapSize = ivec2(pc.p2.xy + 0.5);
            ivec2 cell = ivec2(floor(worldXZ));

            if (cell.x >= 0 && cell.y >= 0 && cell.x < mapSize.x && cell.y < mapSize.y) {
                vec4 emEnc = texelFetch(_EmissiveGrid, cell, 0);
                if (emEnc.a > 0.001) {
                    vec3 emLin = (emEnc.rgb * emEnc.rgb) * MAX_EMISSIVE_HDR;
                    float localDist = length(fract(worldXZ) - 0.5);
                    float seed = max(0.0, 1.0 - localDist * 2.0);
                    float intensity = clamp(pc.p2.z, 0.0, 2.5);
                    vec3 emScaled = emLin * (seed * seed * visible * intensity * 2.6);
                    float peak = max(emScaled.r, max(emScaled.g, emScaled.b));
                    bloomSeed += emScaled / (1.0 + 0.25 * peak);
                }
            }
        }
    }

    outColor = vec4(bloomSeed, 1.0);
}
