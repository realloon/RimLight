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

#include "RimLightCommon.glsl"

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

    outColor = vec4(vLightColor * emitterDiskProfile(dist, rOuter), 0.0);
}
