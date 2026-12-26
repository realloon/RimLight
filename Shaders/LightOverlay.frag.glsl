#version 450

layout(location = 0) in vec4 vColor;
layout(location = 2) in vec3 vWorldPos;

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms {
    vec4 _Color;            // @color @default = vec4(1.0, 1.0, 1.0, 1.0) - vanilla sky color from SkyManager
    vec4 _RimLightLighting; // global: x = takeoverEnabled, y = skyEnabled, z = skyIntensity, w = nightDarkness
    vec4 _RimLightEnv;      // global: x = indoorAmbient, y = curSkyGlow, z = unused, w = unused
    vec4 _RimLightPoint;    // global: x = lightCount, y = pointIntensity, z = radiusScale, w = shadowSoftness (<0 = off)
    vec4 _RimLightSun;      // global: xy = castVec (world XZ), z = sunShadowsEnabled, w = effectiveShadowStrength
    vec4 _RimLightSunStyle; // global: x = shadowContrast, y = shadowSoftness, z = dawnDuskTint, w = celestialSunGlow
} u;

// R = skyOpen (or exterior wall top), G = blockLight (wall/closed door),
// B = wall-aware soft sky spill, A = sunShadowHeight (0..1: roof = 1.0, walls/barricades = staticSunShadowHeight)
layout(set = 2, binding = 1) uniform sampler2D _RimLightWorldGrid;

// 2 x MaxLights RGBA32F:
//   (0, i) = (posX, posZ, radius, lightSafeWallDist)
//   (1, i) = (colorR, colorG, colorB, unused)
layout(set = 2, binding = 2) uniform sampler2D _RimLightLights;

// R = safe distance (/ 63.75) to nearest light-blocking wall, G = safe distance (/ 63.75) to nearest sun caster
layout(set = 2, binding = 3) uniform sampler2D _RimLightDistGrid;

vec4 fetchCell(ivec2 cell, ivec2 mapSize) {
    if (cell.x < 0 || cell.y < 0 || cell.x >= mapSize.x || cell.y >= mapSize.y) {
        return vec4(1.0, 0.0, 1.0, 0.0);
    }
    return texelFetch(_RimLightWorldGrid, cell, 0);
}

vec2 fetchSafeDist(ivec2 cell, ivec2 mapSize) {
    if (cell.x < 0 || cell.y < 0 || cell.x >= mapSize.x || cell.y >= mapSize.y) {
        return vec2(63.75);
    }
    return texelFetch(_RimLightDistGrid, cell, 0).rg * 63.75;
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
    float targetCasterSafeDist = fetchSafeDist(ivec2(floor(worldXZ)), mapSize).g;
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

// Exact 2D grid DDA raycast from origin to target with distance-field empty-space pre-skip.
// Skips testing both origin cell and target cell so walls facing a light stay illuminated while blocking behind them.
float traceShadowRay(vec2 origin, vec2 target, ivec2 targetCell, ivec2 mapSize) {
    vec2 delta = target - origin;
    float totalDist = length(delta);
    if (totalDist > 1.5) {
        vec2 dir = delta / totalDist;
        float leap = 0.0;
        for (int k = 0; k < 6; k++) {
            float safe = fetchSafeDist(ivec2(floor(origin + dir * leap)), mapSize).r;
            if (safe <= 0.75) {
                break;
            }
            leap += safe;
            if (leap >= totalDist) {
                return 1.0;
            }
        }
        origin += dir * leap;
        delta = target - origin;
    }

    ivec2 cell = ivec2(floor(origin));
    if (cell == targetCell) {
        return 1.0;
    }

    ivec2 stepDir = ivec2(delta.x >= 0.0 ? 1 : -1, delta.y >= 0.0 ? 1 : -1);

    vec2 tDelta = vec2(
        abs(delta.x) > 1e-5 ? abs(1.0 / delta.x) : 1e30,
        abs(delta.y) > 1e-5 ? abs(1.0 / delta.y) : 1e30
    );

    vec2 nextBoundary = vec2(
        stepDir.x > 0 ? float(cell.x + 1) : float(cell.x),
        stepDir.y > 0 ? float(cell.y + 1) : float(cell.y)
    );

    vec2 tMax = vec2(
        abs(delta.x) > 1e-5 ? (nextBoundary.x - origin.x) / delta.x : 1e30,
        abs(delta.y) > 1e-5 ? (nextBoundary.y - origin.y) / delta.y : 1e30
    );

    for (int i = 0; i < 96; i++) {
        if (min(tMax.x, tMax.y) >= 1.0) {
            return 1.0;
        }

        if (tMax.x < tMax.y) {
            tMax.x += tDelta.x;
            cell.x += stepDir.x;
        } else {
            tMax.y += tDelta.y;
            cell.y += stepDir.y;
        }

        if (cell == targetCell) {
            return 1.0;
        }

        if (fetchCell(cell, mapSize).g > 0.5) {
            return 0.0;
        }
    }

    return 1.0;
}

float traceSoftShadow(vec2 lightPos, vec2 targetPos, ivec2 targetCell, ivec2 mapSize, float softness, float lightSafeDist) {
    ivec2 lightCell = ivec2(floor(lightPos));
    if (lightCell == targetCell) {
        return 1.0;
    }

    if (softness <= 0.001) {
        return traceShadowRay(lightPos, targetPos, targetCell, mapSize);
    }

    vec2 toTarget = targetPos - lightPos;
    float len = length(toTarget);
    if (len <= 0.001) {
        return 1.0;
    }

    vec2 perp = vec2(-toTarget.y, toTarget.x) / len;
    float bulbRadius = softness * 0.42;

    vec2 oNeg = lightPos - perp * bulbRadius;
    if (fetchCell(ivec2(floor(oNeg)), mapSize).g > 0.5) oNeg = lightPos;
    float vNeg = traceShadowRay(oNeg, targetPos, targetCell, mapSize);

    vec2 oPos = lightPos + perp * bulbRadius;
    if (fetchCell(ivec2(floor(oPos)), mapSize).g > 0.5) oPos = lightPos;
    float vPos = traceShadowRay(oPos, targetPos, targetCell, mapSize);

    // Fast path: skip intermediate rays when outer penumbra bounds agree
    float vMid;
    if (vNeg == vPos) {
        if (lightSafeDist > 0.5) {
            return vNeg;
        }

        vMid = traceShadowRay(lightPos, targetPos, targetCell, mapSize);
        if (vMid == vNeg) {
            return vNeg;
        }
    } else {
        vMid = traceShadowRay(lightPos, targetPos, targetCell, mapSize);
    }

    vec2 oNegHalf = lightPos - perp * (0.5 * bulbRadius);
    if (fetchCell(ivec2(floor(oNegHalf)), mapSize).g > 0.5) oNegHalf = lightPos;
    vec2 oPosHalf = lightPos + perp * (0.5 * bulbRadius);
    if (fetchCell(ivec2(floor(oPosHalf)), mapSize).g > 0.5) oPosHalf = lightPos;

    return vNeg * 0.15
         + traceShadowRay(oNegHalf, targetPos, targetCell, mapSize) * 0.22
         + vMid * 0.26
         + traceShadowRay(oPosHalf, targetPos, targetCell, mapSize) * 0.22
         + vPos * 0.15;
}

float computeLightShadow(vec2 lightPos, vec2 targetPos, ivec2 targetCell, bool targetIsWall, ivec2 mapSize, float softness, float lightSafeDist) {
    if (!targetIsWall) {
        return traceSoftShadow(lightPos, targetPos, targetCell, mapSize, softness, lightSafeDist);
    }

    // For light-blocking wall/door tiles, test visibility at the exposed face(s) facing the light
    // so neighboring wall tiles along a straight wall never self-shadow each other.
    int sx = lightPos.x < float(targetCell.x) + 0.5 ? -1 : 1;
    int sz = lightPos.y < float(targetCell.y) + 0.5 ? -1 : 1;

    bool openX = fetchCell(targetCell + ivec2(sx, 0), mapSize).g < 0.5;
    bool openZ = fetchCell(targetCell + ivec2(0, sz), mapSize).g < 0.5;

    float vis = 0.0;
    if (openX) {
        vec2 facePos = vec2(
            sx > 0 ? float(targetCell.x) + 1.01 : float(targetCell.x) - 0.01,
            clamp(targetPos.y, float(targetCell.y) + 0.02, float(targetCell.y) + 0.98)
        );
        vis = max(vis, traceSoftShadow(lightPos, facePos, ivec2(floor(facePos)), mapSize, softness, lightSafeDist));
    }

    if (openZ) {
        vec2 facePos = vec2(
            clamp(targetPos.x, float(targetCell.x) + 0.02, float(targetCell.x) + 0.98),
            sz > 0 ? float(targetCell.y) + 1.01 : float(targetCell.y) - 0.01
        );
        vis = max(vis, traceSoftShadow(lightPos, facePos, ivec2(floor(facePos)), mapSize, softness, lightSafeDist));
    }

    if (!openX && !openZ && fetchCell(targetCell + ivec2(sx, sz), mapSize).g < 0.5) {
        vec2 cornerPos = vec2(
            sx > 0 ? float(targetCell.x) + 1.01 : float(targetCell.x) - 0.01,
            sz > 0 ? float(targetCell.y) + 1.01 : float(targetCell.y) - 0.01
        );
        vis = traceSoftShadow(lightPos, cornerPos, ivec2(floor(cornerPos)), mapSize, softness, lightSafeDist);
    }

    return vis;
}

vec3 computePointLights(vec2 worldXZ, ivec2 mapSize) {
    int count = int(u._RimLightPoint.x + 0.5);
    if (count <= 0 || u._RimLightPoint.y <= 0.001) {
        return vec3(0.0);
    }

    float intensity = u._RimLightPoint.y;
    float radiusScale = u._RimLightPoint.z;
    float shadowSoftness = u._RimLightPoint.w;
    bool castShadows = shadowSoftness >= 0.0;
    ivec2 targetCell = ivec2(floor(worldXZ));
    bool targetIsWall = fetchCell(targetCell, mapSize).g > 0.5;
    float targetSafeDist = (castShadows && !targetIsWall) ? fetchSafeDist(targetCell, mapSize).r : 0.0;
    float bulbRadius = castShadows ? shadowSoftness * 0.42 : 0.0;

    vec3 sum = vec3(0.0);
    for (int i = 0; i < count; i++) {
        vec4 posRad = texelFetch(_RimLightLights, ivec2(0, i), 0);
        float radius = posRad.z * radiusScale;
        vec2 diff = worldXZ - posRad.xy;
        float distSq = dot(diff, diff);
        if (distSq >= radius * radius) {
            continue;
        }

        float dist = sqrt(distSq);
        float t = dist / radius;
        float phys = 1.0 / (1.0 + distSq * 0.08);
        float atten = mix(1.0 - t, phys, 0.35) * (1.0 - smoothstep(0.70, 1.0, t));
        if (atten <= 0.0005) {
            continue;
        }

        float shadow = 1.0;
        if (castShadows && (targetIsWall || posRad.w + targetSafeDist <= dist + bulbRadius)) {
            shadow = computeLightShadow(posRad.xy, worldXZ, targetCell, targetIsWall, mapSize, shadowSoftness, posRad.w);
        }

        if (shadow <= 0.0005) {
            continue;
        }

        vec3 color = texelFetch(_RimLightLights, ivec2(1, i), 0).rgb;
        sum += color * (atten * shadow * intensity);
    }

    return sum;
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

    // Add Map Point Lights + Real-Time 2D Wall & Door Shadows (Step 3 + Step 4)
    totalLinear += computePointLights(vWorldPos.xz, mapSize);

    // Convert linear radiance back to sRGB multiplier for LightOverlay (blend is 2 * dst * src)
    vec3 totalLight = pow(max(totalLinear, vec3(0.0)), vec3(1.0 / 2.2));
    outColor = vec4(clamp(totalLight * 0.5, 0.0, 1.0), 1.0);
}
