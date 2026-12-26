#version 450

layout(location = 0) in vec4 vColor;
layout(location = 2) in vec3 vWorldPos;

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms {
    vec4 _Color;            // @color @default = vec4(1.0, 1.0, 1.0, 1.0) - vanilla sky color from SkyManager
    vec4 _RimLightLighting; // global: x = takeoverEnabled, y = skyEnabled, z = skyIntensity, w = nightDarkness
    vec4 _RimLightEnv;      // global: x = indoorAmbient, y = curSkyGlow, z = unused, w = unused
    vec4 _RimLightPoint;    // global: x = pointEnabled, y = pointIntensity, z = radiusScale, w = unused
    vec4 _RimLightSun;      // global: xy = castVec (world XZ), z = sunShadowsEnabled, w = effectiveShadowStrength
    vec4 _RimLightSunStyle; // global: x = shadowContrast, y = shadowSoftness, z = dawnDuskTint, w = celestialSunGlow
    vec4 _RimLightGIBounds; // global: xy = giOriginXZ, z = invGiSpanTiles, w = giActive (0 or 1)
} u;

// R = skyOpen (or exterior wall top), G = blockLight (0 = open, 0.7 = closed door, 1.0 = solid wall/rock),
// B = wall-aware soft sky spill, A = sunShadowHeight (0..1: roof = 1.0, walls/barricades = staticSunShadowHeight)
layout(set = 2, binding = 1) uniform sampler2D _RimLightWorldGrid;

// R = safe distance (/ 63.75) to nearest sun caster, G = safe distance (/ 63.75) to nearest RC wall/emitter
layout(set = 2, binding = 2) uniform sampler2D _RimLightDistGrid;

// 256 x 256 HDR world-space 2D GI irradiance resolved from Radiance Cascades
layout(set = 2, binding = 3) uniform sampler2D _RimLightGI;

vec4 fetchCell(ivec2 cell, ivec2 mapSize) {
    if (cell.x < 0 || cell.y < 0 || cell.x >= mapSize.x || cell.y >= mapSize.y) {
        return vec4(1.0, 0.0, 1.0, 0.0);
    }
    return texelFetch(_RimLightWorldGrid, cell, 0);
}

float fetchCasterSafeDist(ivec2 cell, ivec2 mapSize) {
    if (cell.x < 0 || cell.y < 0 || cell.x >= mapSize.x || cell.y >= mapSize.y) {
        return 63.75;
    }
    return texelFetch(_RimLightDistGrid, cell, 0).r * 63.75;
}

// Returns x = wall-aware interpolated sky visibility, yz = wall-aware gradient pointing toward open sky
vec3 sampleSkyField(vec2 worldXZ, ivec2 mapSize) {
    ivec2 selfCell = ivec2(floor(worldXZ));
    vec4 selfData = fetchCell(selfCell, mapSize);

    vec2 p = worldXZ - 0.5;
    ivec2 c0 = ivec2(floor(p));
    vec2 f = fract(p);

    vec4 d00 = fetchCell(c0 + ivec2(0, 0), mapSize);
    vec4 d10 = fetchCell(c0 + ivec2(1, 0), mapSize);
    vec4 d01 = fetchCell(c0 + ivec2(0, 1), mapSize);
    vec4 d11 = fetchCell(c0 + ivec2(1, 1), mapSize);

    // For solid walls/rocks, interpolate from the cell center toward each edge/corner using the
    // minimum of adjacent sky values (matching vanilla SectionLayer_LightingOverlay vertex rules).
    // This seamlessly meets dark indoor floors at the exact wall edge (eliminating bright 1-2px
    // slivers on tall furniture tucked against walls) while keeping mountain cliffs smooth.
    if (selfData.g > 0.5) {
        vec2 u = fract(worldXZ);
        vec2 t = abs(u - 0.5) * 2.0;

        float v00 = d00.g > 0.5 ? d00.r : d00.b;
        float v10 = d10.g > 0.5 ? d10.r : d10.b;
        float v01 = d01.g > 0.5 ? d01.r : d01.b;
        float v11 = d11.g > 0.5 ? d11.r : d11.b;

        bool rightHalf = u.x >= 0.5;
        bool topHalf = u.y >= 0.5;
        float vSelf  = rightHalf ? (topHalf ? v00 : v01) : (topHalf ? v10 : v11);
        float vHoriz = rightHalf ? (topHalf ? v10 : v11) : (topHalf ? v00 : v01);
        float vVert  = rightHalf ? (topHalf ? v01 : v00) : (topHalf ? v11 : v10);
        float vDiag  = rightHalf ? (topHalf ? v11 : v10) : (topHalf ? v01 : v00);

        float cHoriz  = min(vSelf, vHoriz);
        float cVert   = min(vSelf, vVert);
        float cCorner = min(min(cHoriz, cVert), vDiag);
        float wallVis = mix(mix(vSelf, cHoriz, t.x), mix(cVert, cCorner, t.x), t.y);
        return vec3(wallVis, 0.0, 0.0);
    }

    // Wall-aware 2x2 bilinear interpolation of soft sky spill (never bleeds through solid walls)
    float m00 = 1.0 - step(0.5, d00.g);
    float m10 = 1.0 - step(0.5, d10.g);
    float m01 = 1.0 - step(0.5, d01.g);
    float m11 = 1.0 - step(0.5, d11.g);

    float w00 = (1.0 - f.x) * (1.0 - f.y) * m00;
    float w10 = f.x * (1.0 - f.y) * m10;
    float w01 = (1.0 - f.x) * f.y * m01;
    float w11 = f.x * f.y * m11;

    float totalW = w00 + w10 + w01 + w11;
    float skyVis = totalW <= 0.0001
        ? selfData.b
        : (d00.b * w00 + d10.b * w10 + d01.b * w01 + d11.b * w11) / totalW;

    // Wall-aware gradient along valid non-wall edges (points cleanly toward doorways/openings)
    float wx0 = m00 * m10 * (1.0 - f.y);
    float wx1 = m01 * m11 * f.y;
    float gx = (wx0 + wx1) > 0.001
        ? ((d10.b - d00.b) * wx0 + (d11.b - d01.b) * wx1) / (wx0 + wx1)
        : 0.0;

    float wy0 = m00 * m01 * (1.0 - f.x);
    float wy1 = m10 * m11 * f.x;
    float gy = (wy0 + wy1) > 0.001
        ? ((d01.b - d00.b) * wy0 + (d11.b - d10.b) * wy1) / (wy0 + wy1)
        : 0.0;

    return vec3(skyVis, gx, gy);
}

// 2D DDA height-field march from worldXZ towards the sun/moon along -castVec.
// Returns 1.0 if sunlit, 0.0 if occluded by a wall/roof/building taller than the rising ray.
float traceSunShadowRay(vec2 worldXZ, vec2 castVec, float selfHeight, ivec2 mapSize) {
    if (selfHeight >= 0.99) {
        return 1.0;
    }

    vec2 dir = -castVec;
    if (dot(dir, dir) < 1e-5) {
        return 1.0;
    }

    ivec2 cell = ivec2(floor(worldXZ));
    ivec2 stepDir = ivec2(dir.x >= 0.0 ? 1 : -1, dir.y >= 0.0 ? 1 : -1);

    vec2 tDelta = vec2(
        abs(dir.x) > 1e-5 ? abs(1.0 / dir.x) : 1e30,
        abs(dir.y) > 1e-5 ? abs(1.0 / dir.y) : 1e30
    );

    vec2 nextBoundary = vec2(
        stepDir.x > 0 ? float(cell.x + 1) : float(cell.x),
        stepDir.y > 0 ? float(cell.y + 1) : float(cell.y)
    );

    vec2 tMax = vec2(
        abs(dir.x) > 1e-5 ? (nextBoundary.x - worldXZ.x) / dir.x : 1e30,
        abs(dir.y) > 1e-5 ? (nextBoundary.y - worldXZ.y) / dir.y : 1e30
    );

    // Ray reaches height 1.0 at t = 1.0 - selfHeight
    float maxT = 1.0 - selfHeight;
    for (int i = 0; i < 48; i++) {
        float tEnter = min(tMax.x, tMax.y);
        if (tEnter >= maxT) {
            return 1.0;
        }

        if (tMax.x < tMax.y) {
            tMax.x += tDelta.x;
            cell.x += stepDir.x;
        } else {
            tMax.y += tDelta.y;
            cell.y += stepDir.y;
        }

        float rayHeight = selfHeight + tEnter;
        float casterHeight = fetchCell(cell, mapSize).a;
        if (casterHeight > rayHeight) {
            return 0.0;
        }
    }

    return 1.0;
}

float computeSunVisibility(vec2 worldXZ, float selfHeight, ivec2 mapSize, vec2 castVec, float softness) {
    if (selfHeight >= 0.99) {
        return 1.0;
    }

    float castLen = length(castVec);
    float targetCasterSafeDist = fetchCasterSafeDist(ivec2(floor(worldXZ)), mapSize);
    if (targetCasterSafeDist > castLen * (1.0 - selfHeight) + 0.25) {
        return 1.0;
    }

    if (softness <= 0.001) {
        return traceSunShadowRay(worldXZ, castVec, selfHeight, mapSize);
    }

    // Angular penumbra sampling: trace outer bounds first and skip intermediate rays outside penumbra edges
    float maxAngle = softness * 0.075;
    float cMax = cos(maxAngle);
    float sMax = sin(maxAngle);
    vec2 castNeg = vec2(castVec.x * cMax + castVec.y * sMax, -castVec.x * sMax + castVec.y * cMax);
    vec2 castPos = vec2(castVec.x * cMax - castVec.y * sMax,  castVec.x * sMax + castVec.y * cMax);

    float vNeg = traceSunShadowRay(worldXZ, castNeg, selfHeight, mapSize);
    float vPos = traceSunShadowRay(worldXZ, castPos, selfHeight, mapSize);
    if (vNeg == vPos && castLen <= 5.0) {
        return vNeg;
    }

    float vMid = traceSunShadowRay(worldXZ, castVec, selfHeight, mapSize);
    if (vNeg == vPos && vMid == vNeg) {
        return vNeg;
    }

    float cHalf = cos(maxAngle * 0.5);
    float sHalf = sin(maxAngle * 0.5);
    vec2 castNegHalf = vec2(castVec.x * cHalf + castVec.y * sHalf, -castVec.x * sHalf + castVec.y * cHalf);
    vec2 castPosHalf = vec2(castVec.x * cHalf - castVec.y * sHalf,  castVec.x * sHalf + castVec.y * cHalf);

    return vNeg * 0.15
         + traceSunShadowRay(worldXZ, castNegHalf, selfHeight, mapSize) * 0.22
         + vMid * 0.26
         + traceSunShadowRay(worldXZ, castPosHalf, selfHeight, mapSize) * 0.22
         + vPos * 0.15;
}

vec3 computeSkyLighting(vec2 worldXZ, ivec2 mapSize) {
    vec3 skyField = sampleSkyField(worldXZ, mapSize);
    float skyVis = skyField.x;

    float curSkyGlow = clamp(u._RimLightEnv.y, 0.0, 1.0);
    float nightFactor = 1.0 - curSkyGlow;
    float nightScale = mix(1.0, mix(1.0, 0.05, u._RimLightLighting.w), nightFactor);

    vec3 skyColor = u._Color.rgb * u._RimLightLighting.z * nightScale;
    // Matches vanilla SectionLayer_LightingOverlay.RoofedAreaMinSkyCover = 100 (1 - 100/255 = 155/255) at IndoorAmbient = 1.0
    vec3 indoorBase = skyColor * ((155.0 / 255.0) * u._RimLightEnv.x);
    float spill = clamp((skyVis - 0.08) / 0.92, 0.0, 1.0);
    vec4 selfData = fetchCell(ivec2(floor(worldXZ)), mapSize);

    // Without directional sun shadows, smoothly blend indoor ambient to full outdoor sky
    if (u._RimLightSun.z < 0.5 || u._RimLightSun.w <= 0.001) {
        return mix(indoorBase, skyColor, selfData.g > 0.5 ? skyVis : spill);
    }

    float effectiveStrength = clamp(u._RimLightSun.w, 0.0, 1.0);
    float shadowContrast = u._RimLightSunStyle.x;
    float shadowSoftness = u._RimLightSunStyle.y;
    float tintAmount = u._RimLightSunStyle.z;
    float celestialGlow = clamp(u._RimLightSunStyle.w, 0.0, 1.0);

    // Smooth day/moon transition and strength-scaled tinting avoid dawn/dusk and weather flashes
    float dayBlend = smoothstep(0.55, 0.65, celestialGlow);
    float lowSun = smoothstep(2.5, 7.0, length(u._RimLightSun.xy));
    vec3 daySunlit = mix(vec3(1.03, 1.01, 0.96), vec3(1.13, 0.98, 0.80), lowSun);
    vec3 dayShadow = mix(vec3(0.92, 0.96, 1.07), vec3(0.86, 0.92, 1.10), lowSun);
    vec3 moonSunlit = vec3(0.96, 0.99, 1.05);
    vec3 moonShadow = vec3(0.88, 0.93, 1.08);

    float tintWeight = tintAmount * effectiveStrength;
    vec3 sunlitTint = mix(vec3(1.0), mix(moonSunlit, daySunlit, dayBlend), tintWeight);
    vec3 shadowTint = mix(vec3(1.0), mix(moonShadow, dayShadow, dayBlend), tintWeight);
    float directShare = clamp(
        effectiveStrength * shadowContrast * mix(0.48, 0.72, dayBlend),
        0.0,
        mix(0.55, 0.78, dayBlend));

    vec3 shadowColor = skyColor * ((1.0 - directShare) * shadowTint);
    vec3 sunlitColor = skyColor * sunlitTint;

    // Solid walls and mountain cliffs: smoothly blend deep interior rock to sunlit exterior wall tops
    // without per-cell shadow jumps across adjacent rock/wall/door boundaries
    if (selfData.g > 0.5) {
        return mix(indoorBase, sunlitColor, skyVis);
    }

    // Unroofed outdoor ground: keep full sun/shadow contrast untouched by indoor ambient
    if (selfData.r > 0.5) {
        float sunVis = computeSunVisibility(worldXZ, selfData.a, mapSize, u._RimLightSun.xy, shadowSoftness);
        return mix(shadowColor, sunlitColor, sunVis);
    }

    // Roofed indoor floors: bounce light through open doorways (stronger when the doorway faces the sun)
    float sunFacing = 0.5;
    if (dot(u._RimLightSun.xy, u._RimLightSun.xy) > 1e-5) {
        float gradLen = length(skyField.yz);
        if (gradLen > 1e-4) {
            vec2 toSun = normalize(-u._RimLightSun.xy);
            float facing = clamp(dot(skyField.yz / gradLen, toSun) * 0.5 + 0.5, 0.0, 1.0);
            sunFacing = mix(0.5, facing, smoothstep(0.0, 0.04, gradLen));
        }
    }

    vec3 entranceLight = max(mix(shadowColor, sunlitColor, sunFacing * 0.90), indoorBase);
    return mix(indoorBase, entranceLight, spill);
}

vec3 sampleRadianceGI(vec2 worldXZ, ivec2 mapSize) {
    if (u._RimLightPoint.y <= 0.001) {
        return vec3(0.0);
    }

    vec2 giOrigin = u._RimLightGIBounds.xy;
    float invSpan = u._RimLightGIBounds.z;
    float probeWorld = 1.0 / (256.0 * invSpan);
    float margin = min(probeWorld * 0.75, 0.45);

    ivec2 cell = ivec2(floor(worldXZ));
    float blockG = fetchCell(cell, mapSize).g;
    bool isWall = blockG > 0.5;
    bool isClosedDoor = isWall && blockG < 0.85;
    vec3 gi = vec3(0.0);

    if (!isWall) {
        // Keep floor samples clear of adjacent zeroed wall probes so wall edges never develop a dark rim
        vec2 sampleXZ = worldXZ;
        if (fetchCell(cell + ivec2(-1, 0), mapSize).g > 0.5) sampleXZ.x = max(sampleXZ.x, float(cell.x) + margin);
        if (fetchCell(cell + ivec2(1, 0), mapSize).g > 0.5)  sampleXZ.x = min(sampleXZ.x, float(cell.x + 1) - margin);
        if (fetchCell(cell + ivec2(0, -1), mapSize).g > 0.5) sampleXZ.y = max(sampleXZ.y, float(cell.y) + margin);
        if (fetchCell(cell + ivec2(0, 1), mapSize).g > 0.5)  sampleXZ.y = min(sampleXZ.y, float(cell.y + 1) - margin);

        vec2 uv = (sampleXZ - giOrigin) * invSpan;
        if (uv.x >= 0.0 && uv.y >= 0.0 && uv.x <= 1.0 && uv.y <= 1.0) {
            gi = textureLod(_RimLightGI, uv, 0.0).rgb;
        }
    } else if (isClosedDoor) {
        // Closed doors are thin panels rather than thick roofed wall caps: keep the entire door softly readable
        // across both sides with a natural gradient toward the lit room, while still blocking 100% of light behind it.
        vec2 uLocal = fract(worldXZ);
        bool openS = fetchCell(cell + ivec2(0, -1), mapSize).g < 0.5;
        bool openN = fetchCell(cell + ivec2(0, 1), mapSize).g < 0.5;
        bool openW = fetchCell(cell + ivec2(-1, 0), mapSize).g < 0.5;
        bool openE = fetchCell(cell + ivec2(1, 0), mapSize).g < 0.5;

        vec3 giS = vec3(0.0);
        vec3 giN = vec3(0.0);
        vec3 giW = vec3(0.0);
        vec3 giE = vec3(0.0);

        if (openS) {
            vec2 uv = (vec2(worldXZ.x, float(cell.y) - margin) - giOrigin) * invSpan;
            if (uv.x >= 0.0 && uv.y >= 0.0 && uv.x <= 1.0 && uv.y <= 1.0) giS = textureLod(_RimLightGI, uv, 0.0).rgb;
        }
        if (openN) {
            vec2 uv = (vec2(worldXZ.x, float(cell.y + 1) + margin) - giOrigin) * invSpan;
            if (uv.x >= 0.0 && uv.y >= 0.0 && uv.x <= 1.0 && uv.y <= 1.0) giN = textureLod(_RimLightGI, uv, 0.0).rgb;
        }
        if (openW) {
            vec2 uv = (vec2(float(cell.x) - margin, worldXZ.y) - giOrigin) * invSpan;
            if (uv.x >= 0.0 && uv.y >= 0.0 && uv.x <= 1.0 && uv.y <= 1.0) giW = textureLod(_RimLightGI, uv, 0.0).rgb;
        }
        if (openE) {
            vec2 uv = (vec2(float(cell.x + 1) + margin, worldXZ.y) - giOrigin) * invSpan;
            if (uv.x >= 0.0 && uv.y >= 0.0 && uv.x <= 1.0 && uv.y <= 1.0) giE = textureLod(_RimLightGI, uv, 0.0).rgb;
        }

        if (openN || openS) {
            vec3 vert = mix(giS, giN, uLocal.y) * 0.55 + max(giN, giS) * 0.45;
            gi = max(gi, vert);
        }
        if (openE || openW) {
            vec3 horiz = mix(giW, giE, uLocal.x) * 0.55 + max(giE, giW) * 0.45;
            gi = max(gi, horiz);
        }
    } else {
        // Illuminate only the wall faces/inner corners actually facing lit open air,
        // keeping the wall top cap and opposite unlit face dark for crisp 3D thickness and zero bleed.
        vec2 uLocal = fract(worldXZ);
        vec3 sum = vec3(0.0);
        float wSum = 0.0;

        float wS = smoothstep(0.55, 0.0, uLocal.y);
        float wN = smoothstep(0.45, 1.0, uLocal.y);
        float wW = smoothstep(0.55, 0.0, uLocal.x);
        float wE = smoothstep(0.45, 1.0, uLocal.x);

        bool openS = fetchCell(cell + ivec2(0, -1), mapSize).g < 0.5;
        bool openN = fetchCell(cell + ivec2(0, 1), mapSize).g < 0.5;
        bool openW = fetchCell(cell + ivec2(-1, 0), mapSize).g < 0.5;
        bool openE = fetchCell(cell + ivec2(1, 0), mapSize).g < 0.5;

        if (wS > 0.001 && openS) {
            vec2 uv = (vec2(worldXZ.x, float(cell.y) - margin) - giOrigin) * invSpan;
            if (uv.x >= 0.0 && uv.y >= 0.0 && uv.x <= 1.0 && uv.y <= 1.0) {
                sum += textureLod(_RimLightGI, uv, 0.0).rgb * wS;
                wSum += wS;
            }
        }
        if (wN > 0.001 && openN) {
            vec2 uv = (vec2(worldXZ.x, float(cell.y + 1) + margin) - giOrigin) * invSpan;
            if (uv.x >= 0.0 && uv.y >= 0.0 && uv.x <= 1.0 && uv.y <= 1.0) {
                sum += textureLod(_RimLightGI, uv, 0.0).rgb * wN;
                wSum += wN;
            }
        }
        if (wW > 0.001 && openW) {
            vec2 uv = (vec2(float(cell.x) - margin, worldXZ.y) - giOrigin) * invSpan;
            if (uv.x >= 0.0 && uv.y >= 0.0 && uv.x <= 1.0 && uv.y <= 1.0) {
                sum += textureLod(_RimLightGI, uv, 0.0).rgb * wW;
                wSum += wW;
            }
        }
        if (wE > 0.001 && openE) {
            vec2 uv = (vec2(float(cell.x + 1) + margin, worldXZ.y) - giOrigin) * invSpan;
            if (uv.x >= 0.0 && uv.y >= 0.0 && uv.x <= 1.0 && uv.y <= 1.0) {
                sum += textureLod(_RimLightGI, uv, 0.0).rgb * wE;
                wSum += wE;
            }
        }

        // Diagonal inner room corners ONLY when both adjacent cardinal neighbors are solid walls
        // (prevents double-counting the same open room along straight wall tile seams).
        int dx = uLocal.x < 0.5 ? -1 : 1;
        int dy = uLocal.y < 0.5 ? -1 : 1;
        bool openH = dx < 0 ? openW : openE;
        bool openV = dy < 0 ? openS : openN;
        float wDiag = (dx < 0 ? wW : wE) * (dy < 0 ? wS : wN);
        if (!openH && !openV && wDiag > 0.001 && fetchCell(cell + ivec2(dx, dy), mapSize).g < 0.5) {
            vec2 cornerPos = vec2(
                dx > 0 ? float(cell.x + 1) + margin : float(cell.x) - margin,
                dy > 0 ? float(cell.y + 1) + margin : float(cell.y) - margin
            );
            vec2 uv = (cornerPos - giOrigin) * invSpan;
            if (uv.x >= 0.0 && uv.y >= 0.0 && uv.x <= 1.0 && uv.y <= 1.0) {
                sum += textureLod(_RimLightGI, uv, 0.0).rgb * wDiag;
                wSum += wDiag;
            }
        }

        gi = sum / max(wSum, 1.0);
    }

    vec3 scaled = max(gi, vec3(0.0)) * u._RimLightPoint.y;
    // Hue-preserving soft shoulder: keeps torch cores warm/saturated while lifting mid-range doorway beams
    float peak = max(scaled.r, max(scaled.g, scaled.b));
    return scaled * (1.25 / (1.0 + 0.48 * peak));
}

void main() {
    // Vanilla LightOverlay path when RimLight lighting takeover is disabled
    if (u._RimLightLighting.x < 0.5) {
        float skyCover = vColor.a;
        vec4 skyContribution = u._Color * (1.0 - skyCover);
        vec4 color = skyContribution + vColor;

        const float clampExtraFactor = 0.5;
        float clampBase = 1.0 + clampExtraFactor - clampExtraFactor * min(skyContribution.r, skyContribution.b);
        if (color.r > clampBase) color *= clampBase / color.r;
        if (color.g > clampBase) color *= clampBase / color.g;
        if (color.b > clampBase) color *= clampBase / color.b;

        outColor = color * 0.5;
        return;
    }

    ivec2 mapSize = textureSize(_RimLightWorldGrid, 0);

    // Start from complete darkness (Step 1) — accumulate radiance in linear space so point lights
    // illuminate dark rooms warmly without overpowering bright outdoor sunlight.
    vec3 totalLinear = vec3(0.0);

    // Add Sky Light + Roof Occlusion + Directional Sun/Moon Shadows (Step 2 + Step 5)
    if (u._RimLightLighting.y > 0.5) {
        vec3 skySrgb = max(computeSkyLighting(vWorldPos.xz, mapSize), vec3(0.0));
        totalLinear += pow(skySrgb, vec3(2.2));
    }

    // Add Map Point Lights via Radiance Cascades 2D GI
    if (u._RimLightGIBounds.w > 0.5) {
        totalLinear += sampleRadianceGI(vWorldPos.xz, mapSize);
    }

    // Convert linear radiance back to sRGB multiplier for LightOverlay (blend is 2 * dst * src)
    vec3 totalLight = pow(max(totalLinear, vec3(0.0)), vec3(1.0 / 2.2));
    outColor = vec4(clamp(totalLight * 0.5, 0.0, 1.0), 1.0);
}
