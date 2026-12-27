#version 450

struct DynEmitter {
    vec4 posRadius; // xy = exact worldXZ, z = rOuter (tiles), w = unused
    vec4 colorData; // rgb = linear HDR color * power, w = unused
};

layout(std430, set = 0, binding = 1) readonly buffer DynEmitterBuf {
    DynEmitter emitters[];
};

layout(push_constant) uniform Push {
    vec4 windowBounds; // xy = originXZ, zw = invSpanXZ
    vec4 mapInfo;      // xy = mapWidth, mapHeight, zw = unused
} pc;

layout(location = 0) out vec2 vWorldXZ;
layout(location = 1) flat out vec3 vLightPosRad;
layout(location = 2) flat out vec3 vLightColor;

void main() {
    const vec2 corners[6] = vec2[6](
        vec2(-1.0, -1.0),
        vec2( 1.0, -1.0),
        vec2( 1.0,  1.0),
        vec2(-1.0, -1.0),
        vec2( 1.0,  1.0),
        vec2(-1.0,  1.0)
    );

    DynEmitter E = emitters[gl_InstanceIndex];
    vec2 worldXZ = E.posRadius.xy + corners[gl_VertexIndex] * E.posRadius.z;
    vec2 uv = (worldXZ - pc.windowBounds.xy) * pc.windowBounds.zw;

    gl_Position = vec4(uv * 2.0 - 1.0, 0.0, 1.0);
    vWorldXZ = worldXZ;
    vLightPosRad = E.posRadius.xyz;
    vLightColor = E.colorData.rgb;
}
