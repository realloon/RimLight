#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D _SrcTex;

// x = jumpStep (0 = seed init from 4x larger _SceneTex, >0 = JFA jump step on JFA grid)
// y = isFinalPass (1.0 on step == 1 to write safe Euclidean distance in scene-texel units into .r)
// z = fallbackSafeTexels (proven Chebyshev clearance (2*maxJump - 1)*4 - 8 when no seed is within reach)
layout(push_constant) uniform Push {
    vec4 params;
} pc;

void main() {
    ivec2 p = ivec2(gl_FragCoord.xy);
    int stepSize = int(pc.params.x + 0.5);

    if (stepSize == 0) {
        ivec2 base = p * 4;
        for (int dy = 0; dy < 4; dy++) {
            for (int dx = 0; dx < 4; dx++) {
                vec4 s = texelFetch(_SrcTex, base + ivec2(dx, dy), 0);
                if (s.a > 0.5 || dot(s.rgb, s.rgb) > 1e-8) {
                    outColor = vec4(float(p.x), float(p.y), 0.0, 0.0);
                    return;
                }
            }
        }
        outColor = vec4(-1.0, -1.0, 0.0, 0.0);
        return;
    }

    ivec2 jfaSize = textureSize(_SrcTex, 0);
    vec2 pf = vec2(p);
    vec2 bestSeed = vec2(-1.0);
    float bestDistSq = 1e20;

    for (int dy = -1; dy <= 1; dy++) {
        for (int dx = -1; dx <= 1; dx++) {
            ivec2 q = p + ivec2(dx, dy) * stepSize;
            if (q.x < 0 || q.y < 0 || q.x >= jfaSize.x || q.y >= jfaSize.y) {
                continue;
            }
            vec2 seed = texelFetch(_SrcTex, q, 0).rg;
            if (seed.x >= 0.0) {
                vec2 d = seed - pf;
                float dSq = dot(d, d);
                if (dSq < bestDistSq) {
                    bestDistSq = dSq;
                    bestSeed = seed;
                }
            }
        }
    }

    if (pc.params.y > 0.5) {
        // Conservative Euclidean lower bound in scene-texel units:
        // - center distance * 4 - 8.0 covers sub-block worst-case (4*sqrt(2) ~= 5.66) plus JFA Voronoi margin.
        // - if no seed was found within jump reach, fall back to the proven clearance pc.params.z.
        float safeTexels = bestSeed.x >= 0.0 ? max(sqrt(bestDistSq) * 4.0 - 8.0, 0.0) : pc.params.z;
        outColor = vec4(safeTexels, 0.0, 0.0, 0.0);
        return;
    }

    outColor = vec4(bestSeed, 0.0, 0.0);
}
