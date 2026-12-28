#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

// Scene texture (512x256 / 512x512 / 256x512): rgb = unified static + dynamic HDR emission, a = solid wall opacity (0 or 1)
layout(set = 0, binding = 0) uniform sampler2D _SceneTex;
// 1/4-res GPU JFA Euclidean SDF: r = safe distance (in scene texels) to nearest wall or emitter
layout(set = 0, binding = 1) uniform sampler2D _SceneSdf;
// Upper cascade (c + 1) radiance + transmittance
layout(set = 0, binding = 2) uniform sampler2D _ParentCascade;
// Previous frame's self-describing resolved GI texture (giW x (giH + 1), row giH stores vec4(originXZ, spanXZ))
layout(set = 0, binding = 3) uniform sampler2D _PrevGI;
// Exact 1-tile map grid (.g > 0.5 = solid wall/closed door) for zero-bias wall occlusion across all zoom/quality tiers
layout(set = 0, binding = 4) uniform sampler2D _WorldGrid;

layout(push_constant) uniform Push {
    vec4 current; // xy = originXZ, zw = spanTilesXZ
    vec4 params;  // x = sigmaDecay, y = isTopCascade (0 or 1), z = bounceStrength, w = cascadeIndex
} pc;

const float TWO_PI = 6.28318530718;

bool isWallWorld(vec2 worldPos, ivec2 mapSize) {
    ivec2 cell = ivec2(floor(worldPos));
    if (cell.x < 0 || cell.y < 0 || cell.x >= mapSize.x || cell.y >= mapSize.y) {
        return false;
    }
    return texelFetch(_WorldGrid, cell, 0).g > 0.5;
}

vec4 fetchSceneWorld(vec2 worldPos, vec2 originXZ, vec2 invSpan, ivec2 cascadeSize) {
    vec2 uv = (worldPos - originXZ) * invSpan;
    if (uv.x < 0.0 || uv.y < 0.0 || uv.x >= 1.0 || uv.y >= 1.0) {
        return vec4(0.0);
    }
    ivec2 p = clamp(ivec2(uv * vec2(cascadeSize)), ivec2(0), cascadeSize - 1);
    return texelFetch(_SceneTex, p, 0);
}

// March ray segment [startWorld -> endWorld] through _SceneTex accelerated by the GPU Euclidean SDF.
// Returns rgb = integrated radiance along segment (already attenuated from startWorld), a = transmittance across segment.
vec4 traceInterval(
    vec2 startWorld,
    vec2 endWorld,
    vec2 originXZ,
    vec2 invSpan,
    ivec2 cascadeSize,
    ivec2 jfaSize,
    ivec2 mapSize,
    float texelWorld,
    float fineStep,
    int maxSteps,
    float sigmaDecay,
    float bounceStrength,
    vec4 prevMeta,
    int prevGiH
) {
    vec2 delta = endWorld - startWorld;
    float segLen = length(delta);
    if (segLen < 1e-4) {
        return vec4(0.0, 0.0, 0.0, 1.0);
    }

    vec2 rayDir = delta / segLen;
    vec3 radiance = vec3(0.0);
    float t = 0.0;
    float lastAirT = 0.0;
    float maxDist = 6.907755 / max(sigmaDecay, 1e-4); // exp(-6.907755) == 0.001

    for (int i = 0; i < maxSteps; i++) {
        if (t >= segLen) {
            break;
        }
        if (t >= maxDist) {
            return vec4(radiance, 0.0);
        }

        vec2 pos = startWorld + rayDir * t;
        vec2 uv = (pos - originXZ) * invSpan;
        if (uv.x < 0.0 || uv.y < 0.0 || uv.x >= 1.0 || uv.y >= 1.0) {
            break;
        }

        // Single Euclidean SDF leap over empty air
        ivec2 jfaCoord = clamp(ivec2(uv * vec2(jfaSize)), ivec2(0), jfaSize - 1);
        float safe = texelFetch(_SceneSdf, jfaCoord, 0).r * texelWorld;
        if (safe > fineStep * 1.5) {
            float leap = min(safe, segLen - t);
            lastAirT = t + max(leap - fineStep * 0.5, 0.0);
            t += leap;
            continue;
        }

        float stepLen = min(fineStep, segLen - t);
        vec2 samplePos = startWorld + rayDir * (t + stepLen * 0.5);

        if (isWallWorld(samplePos, mapSize)) {
            // Single-sided wall bounce: sample previous frame's self-describing GI on the facing open-air side
            // so indirect color bleeding never leaks across closed 1-tile walls.
            if (bounceStrength > 0.001 && prevMeta.z >= 4.0 && prevMeta.w >= 4.0) {
                vec2 airPos = startWorld + rayDir * max(lastAirT, 0.0);
                vec2 prevUv = (airPos - prevMeta.xy) / prevMeta.zw;
                if (prevUv.x > 0.004 && prevUv.y > 0.004 && prevUv.x < 0.996 && prevUv.y < 0.996) {
                    float pv = clamp(prevUv.y * float(prevGiH), 0.5, float(prevGiH) - 0.5) / float(prevGiH + 1);
                    vec3 bounced = textureLod(_PrevGI, vec2(prevUv.x, pv), 0.0).rgb * bounceStrength;
                    radiance += exp(-sigmaDecay * t) * bounced;
                }
            }
            return vec4(radiance, 0.0);
        }

        vec4 sc = fetchSceneWorld(samplePos, originXZ, invSpan, cascadeSize);
        if (dot(sc.rgb, sc.rgb) > 1e-8) {
            radiance += exp(-sigmaDecay * t) * sc.rgb * stepLen;
        }

        lastAirT = t + stepLen * 0.5;
        t += stepLen;
    }

    // Fail closed if maxSteps is ever exhausted before reaching segLen so unexplored regions never leak upper-cascade light.
    return vec4(radiance, t >= segLen - 1e-3 ? exp(-sigmaDecay * segLen) : 0.0);
}

void main() {
    ivec2 cascadeSize = textureSize(_SceneTex, 0);
    ivec2 jfaSize = textureSize(_SceneSdf, 0);
    ivec2 mapSize = textureSize(_WorldGrid, 0);

    int c = int(pc.params.w + 0.5);
    int dirSide = 1 << (c + 1);
    int numDirs = dirSide * dirSide;
    ivec2 probeSide = cascadeSize >> (c + 1);

    ivec2 pix = ivec2(gl_FragCoord.xy);
    ivec2 dirBlock = pix / probeSide;
    ivec2 probeCoord = pix - dirBlock * probeSide;
    int dirIdx = dirBlock.y * dirSide + dirBlock.x;

    vec2 originXZ = pc.current.xy;
    vec2 spanTiles = pc.current.zw;
    vec2 invSpan = 1.0 / spanTiles;
    // Isotropic world texel size (spanTiles.x / cascadeSize.x == spanTiles.y / cascadeSize.y)
    float texelWorld = spanTiles.x / float(cascadeSize.x);

    vec2 probeWorld = originXZ + ((vec2(probeCoord) + 0.5) / vec2(probeSide)) * spanTiles;

    float angle = (float(dirIdx) + 0.5) * (TWO_PI / float(numDirs));
    vec2 dir = vec2(cos(angle), sin(angle));

    // Geometric 4^c interval scaling across 5 cascades (c = 0..4) satisfies the RC Penumbra / Nyquist
    // condition (ray spacing 2.09 * baseTiles < emitter FWHM) at every zoom tier, eliminating dark
    // angular gaps inside light fans while reaching 42.6 / 63.9 / 85.2 / 109.1 tiles at major span 64..256.
    float baseTiles = min(texelWorld, 0.32);
    float pow4c = exp2(2.0 * float(c));
    float tMin = (c == 0) ? 0.0 : baseTiles * (pow4c - 1.0) / 3.0;
    float tMax = baseTiles * (pow4c * 4.0 - 1.0) / 3.0;

    // Never exceed 0.45 tiles per step at any zoom level so rays can never jump over a 1-tile solid wall.
    float fineStep = (c >= 3) ? clamp(texelWorld * 1.5, 0.25, 0.45) : min(texelWorld, 0.45);
    float sigma = pc.params.x;
    float bounce = pc.params.z;

    ivec2 prevTexSize = textureSize(_PrevGI, 0);
    int prevGiH = prevTexSize.y - 1;
    vec4 prevMeta = (bounce > 0.001 && prevGiH >= 16)
        ? texelFetch(_PrevGI, ivec2(0, prevGiH), 0)
        : vec4(0.0);

    vec2 startPos = probeWorld + dir * tMin;
    // Test wall occlusion at the ray interval's actual startPos (probeWorld + dir * tMin) rather than probeWorld:
    // - For c == 0 (tMin == 0), startPos == probeWorld, so solid wall probes are zeroed identically.
    // - For c >= 1, a coarse probe sitting inside a wall or on an integer N/E wall boundary still serves as a
    //   valid Bilinear Fix anchor for rays whose interval starts in open air inside the room, eliminating the
    //   asymmetric wall/corner darkening caused by killing upper-cascade wall probes.
    // - Deep inside mountains or for rays starting inside rock, this still early-outs immediately at zero cost.
    if (isWallWorld(startPos, mapSize)) {
        outColor = vec4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    vec2 startUv = (startPos - originXZ) * invSpan;
    float safe0 = (startUv.x >= 0.0 && startUv.y >= 0.0 && startUv.x < 1.0 && startUv.y < 1.0)
        ? texelFetch(_SceneSdf, clamp(ivec2(startUv * vec2(jfaSize)), ivec2(0), jfaSize - 1), 0).r * texelWorld
        : 0.0;

    // Top cascade: single interval march, no upper cascade to merge
    if (pc.params.y > 0.5) {
        float topLen = tMax - tMin;
        if (topLen < safe0) {
            outColor = vec4(0.0, 0.0, 0.0, exp(-sigma * topLen));
            return;
        }
        vec2 endPos = probeWorld + dir * tMax;
        outColor = traceInterval(
            startPos, endPos, originXZ, invSpan, cascadeSize, jfaSize, mapSize, texelWorld, fineStep, 256,
            sigma, bounce, prevMeta, prevGiH);
        return;
    }

    // Bilinear Fix merge from Cascade (c + 1):
    // Trace from probeWorld + dir * tMin directly to each of the 4 surrounding parent probes' upper interval start
    // (parentWorld_k + dir * tMax) so rays can never bridge across thin 1-tile walls.
    int parentDirSide = dirSide * 2;
    ivec2 parentProbeSide = probeSide / 2;

    vec2 parentPos = (vec2(probeCoord) + 0.5) * 0.5 - 0.5;
    ivec2 pBase = ivec2(floor(parentPos));
    vec2 pf = parentPos - vec2(pBase);

    float weights[4] = float[4](
        (1.0 - pf.x) * (1.0 - pf.y),
        pf.x * (1.0 - pf.y),
        (1.0 - pf.x) * pf.y,
        pf.x * pf.y
    );
    ivec2 offsets[4] = ivec2[4](ivec2(0, 0), ivec2(1, 0), ivec2(0, 1), ivec2(1, 1));

    // Precompute the 4 child direction block origins in parent cascade
    ivec2 childBlocks[4];
    for (int j = 0; j < 4; j++) {
        int childIdx = dirIdx * 4 + j;
        childBlocks[j] = ivec2(childIdx % parentDirSide, childIdx / parentDirSide) * parentProbeSide;
    }

    vec4 accum = vec4(0.0);

    for (int k = 0; k < 4; k++) {
        ivec2 pCoord = clamp(pBase + offsets[k], ivec2(0), parentProbeSide - 1);
        vec2 parentWorld = originXZ + ((vec2(pCoord) + 0.5) / vec2(parentProbeSide)) * spanTiles;
        vec2 endPos = parentWorld + dir * tMax;

        // If the Euclidean empty sphere at startPos covers the entire segment, skip ray marching analytically.
        // 256 steps covers Ultra's 6-cascade c = 4 worst-case corridor (~75.3 tiles / 0.375 fineStep = 201 steps).
        float segLen = length(endPos - startPos);
        vec4 local = segLen < safe0
            ? vec4(0.0, 0.0, 0.0, exp(-sigma * segLen))
            : traceInterval(
                startPos, endPos, originXZ, invSpan, cascadeSize, jfaSize, mapSize, texelWorld, fineStep, 256,
                sigma, bounce, prevMeta, prevGiH);

        if (local.a > 0.001) {
            vec4 parentAvg = (
                texelFetch(_ParentCascade, childBlocks[0] + pCoord, 0) +
                texelFetch(_ParentCascade, childBlocks[1] + pCoord, 0) +
                texelFetch(_ParentCascade, childBlocks[2] + pCoord, 0) +
                texelFetch(_ParentCascade, childBlocks[3] + pCoord, 0)
            ) * 0.25;

            local.rgb += local.a * parentAvg.rgb;
            local.a *= parentAvg.a;
        }

        accum += local * weights[k];
    }

    outColor = accum;
}
