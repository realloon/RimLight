#version 450

layout(location = 0) in vec4 vColor;
layout(location = 2) in vec3 vWorldPos;

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms {
    vec4 _Color;            // @color @default = vec4(1.0, 1.0, 1.0, 1.0) - vanilla sky color from SkyManager
    vec4 _RimLightLighting; // global: x = takeoverEnabled, y = skyEnabled, z = skyIntensity, w = nightDarkness
    vec4 _RimLightEnv;      // global: x = indoorAmbient, y = curSkyGlow, z = skyDoorFadeT (1.0 at rest), w = unused
    vec4 _RimLightPoint;    // global: x = pointEnabled, y = pointIntensity, z = radiusScale, w = hasActiveEmitters
    vec4 _RimLightSun;      // global: xy = castVec (world XZ), z = sunShadowsEnabled, w = effectiveShadowStrength
    vec4 _RimLightSunStyle; // global: x = shadowContrast, y = shadowSoftness, z = dawnDuskTint, w = celestialSunGlow
} u;

// R = skyOpen (or exterior wall top), G = blockLight (0 = open, 0.7 = closed door, 1.0 = solid wall/rock),
// B = wall-aware soft sky spill, A = sunShadowHeight (0..1: roof = 1.0, walls/barricades = staticSunShadowHeight)
layout(set = 2, binding = 1) uniform sampler2D _RimLightWorldGrid;

// R = safe distance (/ 63.75) to nearest sun shadow caster
layout(set = 2, binding = 2) uniform sampler2D _RimLightDistGrid;

// HDR world-space 2D GI irradiance resolved from unified Radiance Cascades (aspect-matched: 256x128 / 256x256 / 128x256)
layout(set = 2, binding = 3) uniform sampler2D _RimLightGI;

// Previous world grid snapshot swapped in on exterior door close for smooth sky-spill fade-out (skipped when fadeT >= 1.0)
layout(set = 2, binding = 4) uniform sampler2D _RimLightPrevWorldGrid;

#include "RimLightCommon.glsl"

vec4 fetchCell(ivec2 cell, ivec2 mapSize) {
    if (cell.x < 0 || cell.y < 0 || cell.x >= mapSize.x || cell.y >= mapSize.y) {
        return vec4(1.0, 0.0, 1.0, 0.0);
    }
    return texelFetch(_RimLightWorldGrid, cell, 0);
}

vec4 applySkyDoorFade(vec4 d, ivec2 cell, ivec2 mapSize) {
    float fadeT = u._RimLightEnv.z;
    if (fadeT < 0.999 && cell.x >= 0 && cell.y >= 0 && cell.x < mapSize.x && cell.y < mapSize.y) {
        vec4 prev = texelFetch(_RimLightPrevWorldGrid, cell, 0);
        // Only fade downward when an exterior door closes; opening doors brighten immediately.
        d.b = max(d.b, mix(prev.b, d.b, fadeT));
        if (d.g > 0.5 && d.g < 0.85 && prev.g < 0.5) {
            d.r = max(d.r, mix(prev.b, d.r, fadeT));
        }
    }
    return d;
}

vec4 fetchSkyCell(ivec2 cell, ivec2 mapSize) {
    return applySkyDoorFade(fetchCell(cell, mapSize), cell, mapSize);
}

float fetchCasterSafeDist(ivec2 cell, ivec2 mapSize) {
    if (cell.x < 0 || cell.y < 0 || cell.x >= mapSize.x || cell.y >= mapSize.y) {
        return 63.75;
    }
    return texelFetch(_RimLightDistGrid, cell, 0).r * 63.75;
}

// Returns x = wall-aware interpolated sky visibility, yz = wall-aware gradient pointing toward open sky
vec3 sampleSkyField(
    vec2 worldXZ,
    ivec2 selfCell,
    vec4 selfCellRaw,
    ivec2 mapSize,
    inout bvec4 openCardinals,
    inout bool hasOpenCardinals
) {
    vec4 selfData = applySkyDoorFade(selfCellRaw, selfCell, mapSize);

    // Interpolate sky across closed doors from exterior to interior (mirrors sampleRadianceGI).
    if (selfData.g > 0.5 && selfData.g < 0.85) {
        vec2 uLocal = fract(worldXZ);
        vec4 dS = fetchSkyCell(selfCell + ivec2(0, -1), mapSize);
        vec4 dN = fetchSkyCell(selfCell + ivec2(0,  1), mapSize);
        vec4 dW = fetchSkyCell(selfCell + ivec2(-1, 0), mapSize);
        vec4 dE = fetchSkyCell(selfCell + ivec2( 1, 0), mapSize);

        bool openS = dS.g < 0.5;
        bool openN = dN.g < 0.5;
        bool openW = dW.g < 0.5;
        bool openE = dE.g < 0.5;
        openCardinals = bvec4(openS, openN, openW, openE);
        hasOpenCardinals = true;

        float skyS = openS ? dS.b : 0.0;
        float skyN = openN ? dN.b : 0.0;
        float skyW = openW ? dW.b : 0.0;
        float skyE = openE ? dE.b : 0.0;

        float doorVis = selfData.r;
        if (openN || openS) {
            float s = smoothstep(0.0, 1.0, uLocal.y);
            float t = s * s * (3.0 - 2.0 * s);
            doorVis = max(doorVis, mix(skyS, skyN, t));
        }
        if (openE || openW) {
            float s = smoothstep(0.0, 1.0, uLocal.x);
            float t = s * s * (3.0 - 2.0 * s);
            doorVis = max(doorVis, mix(skyW, skyE, t));
        }
        return vec3(doorVis, 0.0, 0.0);
    }

    vec2 p = worldXZ - 0.5;
    ivec2 c0 = ivec2(floor(p));
    vec2 f = fract(p);

    vec4 d00 = fetchSkyCell(c0 + ivec2(0, 0), mapSize);
    vec4 d10 = fetchSkyCell(c0 + ivec2(1, 0), mapSize);
    vec4 d01 = fetchSkyCell(c0 + ivec2(0, 1), mapSize);
    vec4 d11 = fetchSkyCell(c0 + ivec2(1, 1), mapSize);

    // Solid walls/rocks: 4-triangle barycentric min-of-neighbors (matches vanilla SectionLayer_LightingOverlay
    // mesh split along t.x == t.y, preventing corner bevel bulges and bright slivers on indoor wall edges).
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
        float wallVis = t.x >= t.y
            ? vSelf + (cHoriz - vSelf) * t.x + (cCorner - cHoriz) * t.y
            : vSelf + (cVert - vSelf) * t.y + (cCorner - cVert) * t.x;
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
// skipDist is a proven caster-free radius around worldXZ (from _RimLightDistGrid) skipped in O(1).
// Returns 1.0 if sunlit, 0.0 if occluded by a wall/roof/building taller than the rising ray.
float traceSunShadowRay(vec2 worldXZ, vec2 castVec, float selfHeight, float skipDist, ivec2 mapSize) {
    if (selfHeight >= 0.99) {
        return 1.0;
    }

    vec2 dir = -castVec;
    float dirLenSq = dot(dir, dir);
    if (dirLenSq < 1e-5) {
        return 1.0;
    }

    float maxT = 1.0 - selfHeight;
    float tBase = 0.0;
    vec2 startPos = worldXZ;
    if (skipDist > 0.01) {
        float tSkip = skipDist * inversesqrt(dirLenSq);
        if (tSkip >= maxT) {
            return 1.0;
        }
        tBase = tSkip;
        startPos = worldXZ + dir * tSkip;
    }

    ivec2 cell = ivec2(floor(startPos));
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
        abs(dir.x) > 1e-5 ? (nextBoundary.x - startPos.x) / dir.x : 1e30,
        abs(dir.y) > 1e-5 ? (nextBoundary.y - startPos.y) / dir.y : 1e30
    );

    float remMaxT = maxT - tBase;
    for (int i = 0; i < 48; i++) {
        float tEnter = min(tMax.x, tMax.y);
        if (tEnter >= remMaxT) {
            return 1.0;
        }

        if (tMax.x < tMax.y) {
            tMax.x += tDelta.x;
            cell.x += stepDir.x;
        } else {
            tMax.y += tDelta.y;
            cell.y += stepDir.y;
        }

        float rayHeight = selfHeight + tBase + tEnter;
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
    // Keep diskRadius < 0.5 so the [-r, +r]^2 box stays narrower than a 1x1 caster (exact 4-corner early-out).
    float diskRadius = min(castLen * softness * 0.065, 0.45);
    float targetCasterSafeDist = fetchCasterSafeDist(ivec2(floor(worldXZ)), mapSize);
    if (targetCasterSafeDist > (castLen + diskRadius * 1.42) * (1.0 - selfHeight) + 0.25) {
        return 1.0;
    }

    float skipDist = max(targetCasterSafeDist - 0.02, 0.0);
    if (diskRadius <= 0.001) {
        return traceSunShadowRay(worldXZ, castVec, selfHeight, skipDist, mapSize);
    }

    // 2D sun-disk penumbra: exact 4-corner bounding-box early-out, then pure 10-tap circular Vogel disk on edges.
    float vSW = traceSunShadowRay(worldXZ, castVec + vec2(-diskRadius, -diskRadius), selfHeight, skipDist, mapSize);
    float vSE = traceSunShadowRay(worldXZ, castVec + vec2( diskRadius, -diskRadius), selfHeight, skipDist, mapSize);
    float vNW = traceSunShadowRay(worldXZ, castVec + vec2(-diskRadius,  diskRadius), selfHeight, skipDist, mapSize);
    float vNE = traceSunShadowRay(worldXZ, castVec + vec2( diskRadius,  diskRadius), selfHeight, skipDist, mapSize);
    if (vSW == vSE && vSW == vNW && vSW == vNE) {
        return vSW;
    }

    const int sampleCount = 10;
    const float goldenAngle = 2.39996323;
    float sum = 0.0;
    for (int i = 0; i < sampleCount; i++) {
        float r = diskRadius * sqrt((float(i) + 0.5) / float(sampleCount));
        float a = float(i) * goldenAngle;
        sum += traceSunShadowRay(worldXZ, castVec + vec2(cos(a), sin(a)) * r, selfHeight, skipDist, mapSize);
    }
    return sum / float(sampleCount);
}

vec3 computeSkyLighting(
    vec2 worldXZ,
    ivec2 selfCell,
    vec4 selfData,
    ivec2 mapSize,
    inout bvec4 openCardinals,
    inout bool hasOpenCardinals
) {
    vec3 skyField = sampleSkyField(worldXZ, selfCell, selfData, mapSize, openCardinals, hasOpenCardinals);
    float skyVis = skyField.x;

    float curSkyGlow = clamp(u._RimLightEnv.y, 0.0, 1.0);
    float nightFactor = 1.0 - curSkyGlow;
    // Floor at 0.28 so 0..100% stays readable under AgX without a pitch-black dead zone.
    float nightScale = mix(1.0, mix(1.0, 0.28, u._RimLightLighting.w), nightFactor);

    vec3 skyColor = u._Color.rgb * u._RimLightLighting.z * nightScale;
    // Closed roofed rooms stay decoupled from the day/night cycle and weather tint,
    // capped only by exterior sky luminance so extreme darkness events never invert indoor/outdoor brightness.
    float skyLum = dot(skyColor, vec3(0.2126, 0.7152, 0.0722));
    float indoorLevel = min((155.0 / 255.0) * u._RimLightEnv.x, skyLum);
    vec3 indoorBase = vec3(0.94, 0.97, 1.04) * indoorLevel;
    float spill = clamp((skyVis - 0.08) / 0.92, 0.0, 1.0);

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

    if (selfData.g > 0.5) {
        return mix(indoorBase, sunlitColor, skyVis);
    }

    if (selfData.r > 0.5) {
        float sunVis = computeSunVisibility(worldXZ, selfData.a, mapSize, u._RimLightSun.xy, shadowSoftness);
        return mix(shadowColor, sunlitColor, sunVis);
    }

    // Roofed doorway spill scales slightly with sun-facing direction.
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

vec3 sampleRadianceGI(
    vec2 worldXZ,
    ivec2 cell,
    vec4 selfData,
    ivec2 mapSize,
    bvec4 openCardinals,
    bool hasOpenCardinals
) {
    if (u._RimLightPoint.y <= 0.001) {
        return vec3(0.0);
    }

    ivec2 texSize = textureSize(_RimLightGI, 0);
    int giW = texSize.x;
    int giH = texSize.y - 1;
    if (giW < 16 || giH < 16) {
        return vec3(0.0);
    }

    vec4 meta = texelFetch(_RimLightGI, ivec2(0, giH), 0);
    if (meta.z < 4.0 || meta.w < 4.0) {
        return vec3(0.0);
    }

    vec2 giOrigin = meta.xy;
    vec2 invSpan = 1.0 / meta.zw;
    const float margin = 0.02;

    float blockG = selfData.g;
    bool isWall = blockG > 0.5;
    bool isClosedDoor = isWall && blockG < 0.85;
    vec3 gi = vec3(0.0);

    if (!isWall) {
        gi = sampleAirGiWorld(_RimLightGI, worldXZ, giOrigin, invSpan, giH);
    } else if (isClosedDoor) {
        // Double smoothstep compensates for linear-to-sRGB lift across closed doors.
        vec2 uLocal = fract(worldXZ);
        bool openS = hasOpenCardinals ? openCardinals.x : fetchCell(cell + ivec2(0, -1), mapSize).g < 0.5;
        bool openN = hasOpenCardinals ? openCardinals.y : fetchCell(cell + ivec2(0,  1), mapSize).g < 0.5;
        bool openW = hasOpenCardinals ? openCardinals.z : fetchCell(cell + ivec2(-1, 0), mapSize).g < 0.5;
        bool openE = hasOpenCardinals ? openCardinals.w : fetchCell(cell + ivec2( 1, 0), mapSize).g < 0.5;

        vec3 giS = openS ? sampleAirGiWorld(_RimLightGI, vec2(worldXZ.x, float(cell.y) - margin), giOrigin, invSpan, giH) : vec3(0.0);
        vec3 giN = openN ? sampleAirGiWorld(_RimLightGI, vec2(worldXZ.x, float(cell.y + 1) + margin), giOrigin, invSpan, giH) : vec3(0.0);
        vec3 giW = openW ? sampleAirGiWorld(_RimLightGI, vec2(float(cell.x) - margin, worldXZ.y), giOrigin, invSpan, giH) : vec3(0.0);
        vec3 giE = openE ? sampleAirGiWorld(_RimLightGI, vec2(float(cell.x + 1) + margin, worldXZ.y), giOrigin, invSpan, giH) : vec3(0.0);

        if (openN || openS) {
            float s = smoothstep(0.0, 1.0, uLocal.y);
            float t = s * s * (3.0 - 2.0 * s);
            gi = max(gi, mix(giS, giN, t));
        }
        if (openE || openW) {
            float s = smoothstep(0.0, 1.0, uLocal.x);
            float t = s * s * (3.0 - 2.0 * s);
            gi = max(gi, mix(giW, giE, t));
        }
    } else {
        // Light only wall faces/inner corners facing open air to keep wall caps dark and leak-free.
        vec2 uLocal = fract(worldXZ);
        vec3 sum = vec3(0.0);
        float wSum = 0.0;

        float wS = smoothstep(0.55, 0.0, uLocal.y);
        float wN = smoothstep(0.45, 1.0, uLocal.y);
        float wW = smoothstep(0.55, 0.0, uLocal.x);
        float wE = smoothstep(0.45, 1.0, uLocal.x);

        bool openS = fetchCell(cell + ivec2(0, -1), mapSize).g < 0.5;
        bool openN = fetchCell(cell + ivec2(0,  1), mapSize).g < 0.5;
        bool openW = fetchCell(cell + ivec2(-1, 0), mapSize).g < 0.5;
        bool openE = fetchCell(cell + ivec2( 1, 0), mapSize).g < 0.5;

        if (wS > 0.001 && openS) {
            sum += sampleAirGiWorld(_RimLightGI, vec2(worldXZ.x, float(cell.y) - margin), giOrigin, invSpan, giH) * wS;
            wSum += wS;
        }
        if (wN > 0.001 && openN) {
            sum += sampleAirGiWorld(_RimLightGI, vec2(worldXZ.x, float(cell.y + 1) + margin), giOrigin, invSpan, giH) * wN;
            wSum += wN;
        }
        if (wW > 0.001 && openW) {
            sum += sampleAirGiWorld(_RimLightGI, vec2(float(cell.x) - margin, worldXZ.y), giOrigin, invSpan, giH) * wW;
            wSum += wW;
        }
        if (wE > 0.001 && openE) {
            sum += sampleAirGiWorld(_RimLightGI, vec2(float(cell.x + 1) + margin, worldXZ.y), giOrigin, invSpan, giH) * wE;
            wSum += wE;
        }

        // Diagonal inner corner only when both adjacent cardinals are walls (avoids double-counting straight walls).
        int dx = uLocal.x < 0.5 ? -1 : 1;
        int dy = uLocal.y < 0.5 ? -1 : 1;
        bool openH = dx < 0 ? openW : openE;
        bool openV = dy < 0 ? openS : openN;
        float wDiag = (dx < 0 ? wW : wE) * (dy < 0 ? wS : wN);
        ivec2 cDiag = cell + ivec2(dx, dy);
        if (!openH && !openV && wDiag > 0.001 && fetchCell(cDiag, mapSize).g < 0.5) {
            vec2 cornerPos = vec2(
                dx > 0 ? float(cell.x + 1) + margin : float(cell.x) - margin,
                dy > 0 ? float(cell.y + 1) + margin : float(cell.y) - margin
            );
            sum += sampleAirGiWorld(_RimLightGI, cornerPos, giOrigin, invSpan, giH) * wDiag;
            wSum += wDiag;
        }

        gi = sum / max(wSum, 1.0);
    }

    vec3 scaled = max(gi, vec3(0.0)) * u._RimLightPoint.y;
    // Hue-preserving soft shoulder: keeps torch cores warm/saturated while lifting mid-range doorway beams
    float peak = max(scaled.r, max(scaled.g, scaled.b));
    return scaled * (1.25 / (1.0 + 0.48 * peak));
}

void main() {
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
    ivec2 selfCell = ivec2(floor(vWorldPos.xz));
    vec4 selfData = fetchCell(selfCell, mapSize);
    bvec4 openCardinals = bvec4(false);
    bool hasOpenCardinals = false;
    vec3 totalLinear = vec3(0.0);

    if (u._RimLightLighting.y > 0.5) {
        vec3 skySrgb = max(
            computeSkyLighting(vWorldPos.xz, selfCell, selfData, mapSize, openCardinals, hasOpenCardinals),
            vec3(0.0));
        totalLinear += pow(skySrgb, vec3(2.2));
    }

    if (u._RimLightPoint.x > 0.5 && u._RimLightPoint.w > 0.5) {
        totalLinear += sampleRadianceGI(vWorldPos.xz, selfCell, selfData, mapSize, openCardinals, hasOpenCardinals);
    }

    // LightOverlay blend is 2 * dst * src.
    vec3 totalLight = pow(max(totalLinear, vec3(0.0)), vec3(1.0 / 2.2));
    outColor = vec4(clamp(totalLight * 0.5, 0.0, 1.0), 1.0);
}
