#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D _WorldGrid;
layout(set = 0, binding = 1) uniform sampler2D _EmissiveGrid;

layout(push_constant) uniform Push {
    vec4 window;  // xy = originXZ, zw = spanXZ
    vec4 mapInfo; // xy = mapSize, z = texelWorld, w = unused
} pc;

const float MAX_EMISSIVE_HDR = 16.0;
const float EMISSION_GAIN = 44.0;

void main() {
    vec2 worldXZ = pc.window.xy + vUv * pc.window.zw;
    ivec2 mapSize = ivec2(pc.mapInfo.xy + 0.5);
    ivec2 cell = ivec2(floor(worldXZ));

    if (cell.x < 0 || cell.y < 0 || cell.x >= mapSize.x || cell.y >= mapSize.y) {
        outColor = vec4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    vec4 worldData = texelFetch(_WorldGrid, cell, 0);
    if (worldData.g > 0.5) {
        outColor = vec4(0.0, 0.0, 0.0, 1.0);
        return;
    }

    vec3 linearEm = vec3(0.0);
    vec4 emEnc = texelFetch(_EmissiveGrid, cell, 0);
    if (emEnc.a > 0.001) {
        float texelWorld = pc.mapInfo.z;
        // Match emitter FWHM (1.45 * rOuter) above max cascade ray arc spacing (2.09 * min(texelWorld, 0.32))
        // so light fans never develop angular dark gaps between adjacent rays at any zoom level.
        float rOuter = clamp(max(0.36, texelWorld * 1.9), 0.36, 0.48);
        float dist = length(fract(worldXZ) - 0.5);
        if (dist < rOuter) {
            float disk = 1.0 - smoothstep(rOuter * 0.45, rOuter, dist);
            float areaNorm = (0.34 * 0.34) / (rOuter * rOuter);
            vec3 staticLin = (emEnc.rgb * emEnc.rgb) * MAX_EMISSIVE_HDR;
            linearEm = staticLin * (EMISSION_GAIN * areaNorm * disk);
        }
    }

    outColor = vec4(linearEm, 0.0);
}
