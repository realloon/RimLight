#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D _SceneTex;      // rgb = HDR emission, a = wall opacity
layout(set = 0, binding = 1) uniform sampler2D _SceneSdf;      // 1/4-res JFA SDF (safe scene-texels in .r)
layout(set = 0, binding = 2) uniform sampler2D _ParentCascade;
layout(set = 0, binding = 3) uniform sampler2D _PrevGI;        // row giH stores vec4(originXZ, spanXZ)
layout(set = 0, binding = 4) uniform sampler2D _WorldGrid;     // exact 1-tile grid (.g > 0.5 = wall/closed door)

layout(push_constant) uniform Push {
    vec4 current; // xy = originXZ, zw = spanTilesXZ
    vec4 params;  // x = sigmaDecay, y = isTopCascade (0 or 1), z = bounceStrength, w = cascadeIndex
} pc;

#include "RimLightCommon.glsl"

const float TWO_PI = 6.28318530718;
const float MAX_OPTICAL_DEPTH = 5.2; // exp(-5.2) ~= 0.0055; beyond this, 2D point-light radiance is sub-visible

vec4 fetchSceneWorld(vec2 worldPos, vec2 originXZ, vec2 invSpan, ivec2 cascadeSize) {
    vec2 uv = (worldPos - originXZ) * invSpan;
    if (uv.x < 0.0 || uv.y < 0.0 || uv.x >= 1.0 || uv.y >= 1.0) {
        return vec4(0.0);
    }
    ivec2 p = clamp(ivec2(uv * vec2(cascadeSize)), ivec2(0), cascadeSize - 1);
    return texelFetch(_SceneTex, p, 0);
}

// SDF-accelerated segment march; returns rgb = radiance attenuated to startWorld, a = transmittance.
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
    float initialSafe,
    int maxSteps,
    float sigmaDecay,
    float remainingReach,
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

    if (initialSafe > fineStep * 1.5) {
        float leap = min(initialSafe, segLen);
        lastAirT = max(leap - fineStep * 0.5, 0.0);
        t = leap;
    }

    for (int i = 0; i < maxSteps; i++) {
        if (t >= segLen) {
            break;
        }
        if (t >= remainingReach) {
            return vec4(radiance, 0.0);
        }

        vec2 pos = startWorld + rayDir * t;
        vec2 uv = (pos - originXZ) * invSpan;
        if (uv.x < 0.0 || uv.y < 0.0 || uv.x >= 1.0 || uv.y >= 1.0) {
            break;
        }

        if (t > 0.0) {
            ivec2 jfaCoord = clamp(ivec2(uv * vec2(jfaSize)), ivec2(0), jfaSize - 1);
            float safe = texelFetch(_SceneSdf, jfaCoord, 0).r * texelWorld;
            if (safe > fineStep * 1.5) {
                float leap = min(safe, segLen - t);
                lastAirT = t + max(leap - fineStep * 0.5, 0.0);
                t += leap;
                continue;
            }
        }

        float stepLen = min(fineStep, segLen - t);
        vec2 samplePos = startWorld + rayDir * (t + stepLen * 0.5);

        if (isWallWorld(_WorldGrid, samplePos, mapSize)) {
            // Single-sided wall bounce: sample previous GI on the facing air side to avoid cross-wall bleed.
            if (bounceStrength > 0.001 && prevMeta.z >= 4.0 && prevMeta.w >= 4.0) {
                vec2 airPos = startWorld + rayDir * max(lastAirT, 0.0);
                vec2 prevUv = (airPos - prevMeta.xy) / prevMeta.zw;
                if (prevUv.x > 0.004 && prevUv.y > 0.004 && prevUv.x < 0.996 && prevUv.y < 0.996) {
                    vec3 bounced = sampleAirGiUv(_PrevGI, prevUv, prevGiH, vec3(0.0)) * bounceStrength;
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

    // Fail closed if maxSteps is exhausted so unexplored regions never merge upper-cascade light through walls.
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
    float texelWorld = spanTiles.x / float(cascadeSize.x);

    vec2 probeWorld = originXZ + ((vec2(probeCoord) + 0.5) / vec2(probeSide)) * spanTiles;

    float angle = (float(dirIdx) + 0.5) * (TWO_PI / float(numDirs));
    vec2 dir = vec2(cos(angle), sin(angle));

    // Geometric 4^c intervals satisfy the RC penumbra Nyquist bound at every zoom tier.
    float baseTiles = min(texelWorld, 0.32);
    float pow4c = exp2(2.0 * float(c));
    float tMin = (c == 0) ? 0.0 : baseTiles * (pow4c - 1.0) / 3.0;
    float tMax = baseTiles * (pow4c * 4.0 - 1.0) / 3.0;

    // Cap step <= 0.45 tiles so rays never skip 1-tile walls or 0.72+ tile emitter disks.
    float fineStep = (c >= 3)
        ? 0.45
        : (c == 0 ? clamp(texelWorld * 2.0, 0.16, 0.35) : clamp(texelWorld * 3.0, 0.28, 0.45));
    float sigma = pc.params.x;
    float bounce = pc.params.z;
    float remainingReach = max(MAX_OPTICAL_DEPTH / max(sigma, 1e-4) - tMin, 0.0);
    if (remainingReach <= 1e-4) {
        outColor = vec4(0.0);
        return;
    }

    ivec2 prevTexSize = textureSize(_PrevGI, 0);
    int prevGiH = prevTexSize.y - 1;
    vec4 prevMeta = (bounce > 0.001 && prevGiH >= 16)
        ? texelFetch(_PrevGI, ivec2(0, prevGiH), 0)
        : vec4(0.0);

    vec2 startPos = probeWorld + dir * tMin;
    vec2 startUv = (startPos - originXZ) * invSpan;
    if (startUv.x < 0.0 || startUv.y < 0.0 || startUv.x >= 1.0 || startUv.y >= 1.0) {
        outColor = vec4(0.0);
        return;
    }

    // Test wall occlusion at startPos rather than probeWorld so coarse c >= 1 probes on walls/boundaries
    // still act as symmetric Bilinear Fix anchors for intervals that start in open air.
    if (isWallWorld(_WorldGrid, startPos, mapSize)) {
        outColor = vec4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    float safe0 = texelFetch(_SceneSdf, clamp(ivec2(startUv * vec2(jfaSize)), ivec2(0), jfaSize - 1), 0).r * texelWorld;

    if (pc.params.y > 0.5) {
        float topLen = min(tMax - tMin, remainingReach);
        if (topLen < safe0) {
            outColor = vec4(0.0, 0.0, 0.0, exp(-sigma * topLen));
            return;
        }
        vec2 endPos = startPos + dir * topLen;
        outColor = traceInterval(
            startPos, endPos, originXZ, invSpan, cascadeSize, jfaSize, mapSize, texelWorld, fineStep, safe0, 256,
            sigma, remainingReach, bounce, prevMeta, prevGiH);
        return;
    }

    // Bilinear Fix: trace directly to each parent probe's interval start so rays cannot bridge 1-tile walls.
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

        // 256 steps covers Ultra's 6-cascade c = 4 worst-case corridor (~201 steps at 256-tile span).
        float segLen = length(endPos - startPos);
        vec4 local = segLen < safe0
            ? vec4(0.0, 0.0, 0.0, segLen <= remainingReach ? exp(-sigma * segLen) : 0.0)
            : traceInterval(
                startPos, endPos, originXZ, invSpan, cascadeSize, jfaSize, mapSize, texelWorld, fineStep, safe0, 256,
                sigma, remainingReach, bounce, prevMeta, prevGiH);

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
