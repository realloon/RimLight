#version 450

layout(location = 0) in vec2 vWorldXZ;
layout(location = 1) flat in vec3 vLightPosRad;
layout(location = 2) flat in vec3 vLightColor;

layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D _WorldGrid;

layout(push_constant) uniform Push {
    vec4 windowBounds; // xy = originXZ, zw = invSpanXZ
    vec4 mapInfo;      // xy = mapWidth, mapHeight, zw = unused
} pc;

const float EMISSION_GAIN = 44.0;

void main() {
    float rOuter = vLightPosRad.z;
    float dist = length(vWorldXZ - vLightPosRad.xy);
    if (dist >= rOuter) {
        discard;
    }

    ivec2 mapSize = ivec2(pc.mapInfo.xy + 0.5);
    ivec2 cell = ivec2(floor(vWorldXZ));
    if (cell.x < 0 || cell.y < 0 || cell.x >= mapSize.x || cell.y >= mapSize.y ||
        texelFetch(_WorldGrid, cell, 0).g > 0.5) {
        discard;
    }

    // Identical smooth emitter disk profile & area normalization as static lamps in RimLightRcSeed
    float disk = 1.0 - smoothstep(rOuter * 0.45, rOuter, dist);
    float areaNorm = (0.34 * 0.34) / (rOuter * rOuter);
    outColor = vec4(vLightColor * (EMISSION_GAIN * areaNorm * disk), 0.0);
}
