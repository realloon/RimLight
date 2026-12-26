#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D _SceneTex;
layout(set = 0, binding = 1) uniform sampler2D _DistGrid;
layout(set = 0, binding = 2) uniform sampler2D _ParentCascade;
layout(set = 0, binding = 3) uniform sampler2D _PrevGI;

layout(push_constant) uniform Push {
    vec4 current;  // xy = originXZ, z = spanTiles, w = cascadeIndex
    vec4 prevWin;  // xy = prevOriginXZ, z = invPrevSpan, w = bounceStrength
    vec4 params;   // x = sigmaDecay, y = mapWidth, z = mapHeight, w = isTopCascade
} pc;

const int CASCADE_SIZE = 512;
const float PI = 3.14159265359;
const float TWO_PI = 6.28318530718;

float fetchStopSafeDist(ivec2 cell, ivec2 mapSize) {
    if (cell.x < 0 || cell.y < 0 || cell.x >= mapSize.x || cell.y >= mapSize.y) {
        return 63.75;
    }
    return texelFetch(_DistGrid, cell, 0).g * 63.75;
}

vec4 fetchSceneWorld(vec2 worldXZ, vec2 originXZ, float invSpan) {
    vec2 uv = (worldXZ - originXZ) * invSpan;
    if (uv.x < 0.0 || uv.y < 0.0 || uv.x >= 1.0 || uv.y >= 1.0) {
        return vec4(0.0);
    }
    ivec2 coord = clamp(ivec2(uv * float(CASCADE_SIZE)), ivec2(0), ivec2(CASCADE_SIZE - 1));
    return texelFetch(_SceneTex, coord, 0);
}

// Marches an exact segment [startWorld -> endWorld] using distance-field skipping over empty dark space
// and fine texel steps near walls/lights. Returns RGB = accumulated radiance, A = remaining transmittance.
vec4 traceInterval(
    vec2 startWorld,
    vec2 endWorld,
    vec2 originXZ,
    float invSpan,
    float fineStep,
    int maxSteps,
    float sigmaDecay,
    float bounceStrength,
    ivec2 mapSize) {
    vec2 delta = endWorld - startWorld;
    float segLen = length(delta);
    if (segLen <= 1e-5) {
        return vec4(0.0, 0.0, 0.0, 1.0);
    }

    vec2 rayDir = delta / segLen;
    vec3 radiance = vec3(0.0);
    float transmittance = 1.0;
    float t = 0.0;
    float lastAirT = 0.0;

    for (int i = 0; i < maxSteps; i++) {
        if (t >= segLen) {
            break;
        }
        if (transmittance < 0.001) {
            transmittance = 0.0;
            t = segLen;
            break;
        }

        vec2 pos = startWorld + rayDir * t;
        vec2 uv = (pos - originXZ) * invSpan;
        if (uv.x < 0.0 || uv.y < 0.0 || uv.x >= 1.0 || uv.y >= 1.0) {
            transmittance *= exp(-sigmaDecay * (segLen - t));
            break;
        }

        // Fast empty-space leap when strictly clear of both walls AND light emitters
        float safe = fetchStopSafeDist(ivec2(floor(pos)), mapSize);
        if (safe > fineStep * 1.5) {
            float leap = min(safe, segLen - t);
            lastAirT = t + max(leap - fineStep * 0.5, 0.0);
            transmittance *= exp(-sigmaDecay * leap);
            t += leap;
            continue;
        }

        float stepLen = min(fineStep, segLen - t);
        vec2 samplePos = startWorld + rayDir * (t + stepLen * 0.5);
        vec4 sc = fetchSceneWorld(samplePos, originXZ, invSpan);

        if (sc.a > 0.5) {
            // Single-sided wall bounce: sample previous frame's GI on the facing open-air side of the wall
            // so indirect color bleeding never leaks across closed 1-tile walls.
            if (bounceStrength > 0.001) {
                vec2 airPos = startWorld + rayDir * max(lastAirT, 0.0);
                vec2 prevUv = (airPos - pc.prevWin.xy) * pc.prevWin.z;
                if (prevUv.x > 0.004 && prevUv.y > 0.004 && prevUv.x < 0.996 && prevUv.y < 0.996) {
                    vec3 bounced = textureLod(_PrevGI, prevUv, 0.0).rgb * bounceStrength;
                    radiance += transmittance * bounced;
                }
            }
            transmittance = 0.0;
            break;
        }

        if (dot(sc.rgb, sc.rgb) > 1e-8) {
            radiance += transmittance * sc.rgb * stepLen;
        }

        lastAirT = t + stepLen * 0.5;
        transmittance *= exp(-sigmaDecay * stepLen);
        t += stepLen;
    }

    if (t < segLen && transmittance > 0.0) {
        transmittance *= exp(-sigmaDecay * (segLen - t));
    }

    return vec4(radiance, transmittance);
}

void main() {
    int c = int(pc.current.w + 0.5);
    int dirSide = 1 << (c + 1);
    int numDirs = dirSide * dirSide;
    int probeSide = CASCADE_SIZE >> (c + 1);

    ivec2 pix = ivec2(gl_FragCoord.xy);
    ivec2 dirBlock = pix / probeSide;
    ivec2 probeCoord = pix - dirBlock * probeSide;
    int dirIdx = dirBlock.y * dirSide + dirBlock.x;

    vec2 originXZ = pc.current.xy;
    float spanTiles = pc.current.z;
    float invSpan = 1.0 / spanTiles;
    float texelWorld = spanTiles / float(CASCADE_SIZE);
    ivec2 mapSize = ivec2(pc.params.yz + 0.5);

    vec2 probeWorld = originXZ + ((vec2(probeCoord) + 0.5) / float(probeSide)) * spanTiles;

    // Probes strictly inside solid walls carry no open-air radiance
    if (fetchSceneWorld(probeWorld, originXZ, invSpan).a > 0.5) {
        outColor = vec4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    float angle = (float(dirIdx) + 0.5) * (TWO_PI / float(numDirs));
    vec2 dir = vec2(cos(angle), sin(angle));

    // Geometric 4^c interval scaling keeps solid-angle arc length constant across all cascades
    float baseTiles = 2.0 * texelWorld;
    float pow4c = exp2(2.0 * float(c));
    float tMin = (c == 0) ? 0.0 : baseTiles * (pow4c - 1.0) / 3.0;
    float tMax = baseTiles * (pow4c * 4.0 - 1.0) / 3.0;

    // Distant cascades (c >= 3) floor fineStep at 0.25 tiles (well below both 1-tile walls and >= 0.56-tile
    // emitter disks) and use unreachable per-cascade step bounds so corridor rays never truncate or bleed through walls.
    float fineStep = (c >= 3) ? max(texelWorld * 1.5, 0.25) : texelWorld;
    float sigma = pc.params.x;
    float bounce = pc.prevWin.w;

    // Top cascade: single interval march, no upper cascade to merge
    if (pc.params.w > 0.5) {
        vec2 startPos = probeWorld + dir * tMin;
        vec2 endPos = probeWorld + dir * tMax;
        outColor = traceInterval(startPos, endPos, originXZ, invSpan, fineStep, 384, sigma, bounce, mapSize);
        return;
    }

    // Bilinear Fix merge from Cascade (c + 1):
    // Trace from probeWorld + dir * tMin directly to each of the 4 surrounding parent probes' upper interval start
    // (parentWorld_k + dir * tMax) so rays can never bridge across thin 1-tile walls.
    int parentDirSide = dirSide * 2;
    int parentProbeSide = probeSide / 2;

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

    vec2 startPos = probeWorld + dir * tMin;
    vec4 accum = vec4(0.0);

    for (int k = 0; k < 4; k++) {
        ivec2 pCoord = clamp(pBase + offsets[k], ivec2(0), ivec2(parentProbeSide - 1));
        vec2 parentWorld = originXZ + ((vec2(pCoord) + 0.5) / float(parentProbeSide)) * spanTiles;
        vec2 endPos = parentWorld + dir * tMax;

        vec4 local = traceInterval(startPos, endPos, originXZ, invSpan, fineStep, 128, sigma, bounce, mapSize);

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
