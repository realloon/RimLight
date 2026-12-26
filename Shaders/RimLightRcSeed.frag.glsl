#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D _WorldGrid;
layout(set = 0, binding = 1) uniform sampler2D _EmissiveGrid;

layout(push_constant) uniform Push {
    vec4 window;  // xy = originXZ, z = spanTiles, w = unused
    vec4 mapInfo; // xy = mapSize, zw = unused
} pc;

const float MAX_EMISSIVE_HDR = 16.0;
const float EMISSION_GAIN = 52.0;

void main() {
    vec2 worldXZ = pc.window.xy + vUv * pc.window.z;
    ivec2 mapSize = ivec2(pc.mapInfo.xy + 0.5);
    ivec2 cell = ivec2(floor(worldXZ));

    if (cell.x < 0 || cell.y < 0 || cell.x >= mapSize.x || cell.y >= mapSize.y) {
        outColor = vec4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    vec4 worldData = texelFetch(_WorldGrid, cell, 0);
    float opacity = worldData.g > 0.5 ? 1.0 : 0.0;
    if (opacity > 0.5) {
        outColor = vec4(0.0, 0.0, 0.0, 1.0);
        return;
    }

    vec4 emEnc = texelFetch(_EmissiveGrid, cell, 0);
    if (emEnc.a <= 0.001) {
        outColor = vec4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    // Compact emitter disk gives dramatic, well-defined doorway light fans while adapting to zoom texel size
    // so distant cascades never miss emitters; area normalization keeps integrated brightness zoom-invariant.
    float texelWorld = pc.window.z / 512.0;
    float rOuter = clamp(max(0.28, texelWorld * 1.15), 0.28, 0.48);
    float rInner = rOuter * 0.32;
    float localDist = length(fract(worldXZ) - 0.5);
    float disk = 1.0 - smoothstep(rInner, rOuter, localDist);
    float areaNorm = (0.34 * 0.34) / (rOuter * rOuter);

    vec3 linearEm = (emEnc.rgb * emEnc.rgb) * (MAX_EMISSIVE_HDR * EMISSION_GAIN * areaNorm * disk);
    outColor = vec4(linearEm, 0.0);
}
