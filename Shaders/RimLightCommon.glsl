// Shared RimLight constants and sampling helpers (expanded via Waylith ShaderSourceLoader).

const float MAX_EMISSIVE_HDR = 16.0;
const float EMISSION_GAIN = 44.0;

float emitterDiskProfile(float dist, float rOuter) {
    float disk = 1.0 - smoothstep(rOuter * 0.45, rOuter, dist);
    float areaNorm = (0.34 * 0.34) / (rOuter * rOuter);
    return EMISSION_GAIN * areaNorm * disk;
}

bool isWallWorld(sampler2D worldGrid, vec2 worldPos, ivec2 mapSize) {
    ivec2 cell = ivec2(floor(worldPos));
    if (cell.x < 0 || cell.y < 0 || cell.x >= mapSize.x || cell.y >= mapSize.y) {
        return false;
    }
    return texelFetch(worldGrid, cell, 0).g > 0.5;
}

// Clamp inside [0..giH-1] so bilinear never taps metadata row y = giH; rgb / a isolates air probes from walls.
vec3 sampleAirGiUv(sampler2D giTex, vec2 uv, int giH, vec3 fallback) {
    float v = clamp(uv.y * float(giH), 0.5, float(giH) - 0.5) / float(giH + 1);
    vec4 gi = textureLod(giTex, vec2(uv.x, v), 0.0);
    return gi.a > 0.001 ? gi.rgb / gi.a : fallback;
}

vec3 sampleAirGiWorld(sampler2D giTex, vec2 worldPos, vec2 giOrigin, vec2 invSpan, int giH) {
    vec2 uv = (worldPos - giOrigin) * invSpan;
    if (uv.x < 0.0 || uv.y < 0.0 || uv.x > 1.0 || uv.y > 1.0) {
        return vec3(0.0);
    }
    return sampleAirGiUv(giTex, uv, giH, vec3(0.0));
}
