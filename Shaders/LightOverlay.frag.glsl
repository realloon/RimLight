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

vec4 fetchCell(ivec2 cell, ivec2 mapSize) {
    if (cell.x < 0 || cell.y < 0 || cell.x >= mapSize.x || cell.y >= mapSize.y) {
        return vec4(1.0, 0.0, 1.0, 0.0);
    }
    return texelFetch(_RimLightWorldGrid, cell, 0);
}

vec4 fetchSkyCell(ivec2 cell, ivec2 mapSize) {
    vec4 d = fetchCell(cell, mapSize);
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

float fetchCasterSafeDist(ivec2 cell, ivec2 mapSize) {
    if (cell.x < 0 || cell.y < 0 || cell.x >= mapSize.x || cell.y >= mapSize.y) {
        return 63.75;
    }
    return texelFetch(_RimLightDistGrid, cell, 0).r * 63.75;
}

// Returns x = wall-aware interpolated sky visibility, yz = wall-aware gradient pointing toward open sky
vec3 sampleSkyField(vec2 worldXZ, ivec2 mapSize) {
    ivec2 selfCell = ivec2(floor(worldXZ));
    vec4 selfData = fetchSkyCell(selfCell, mapSize);

    // Closed doors sit between a wall frame and open air: interpolate sky visibility across the door
    // from its exterior/lit side to its interior/dark side (mirroring sampleRadianceGI) so exterior doors
    // receive daylight on their outward-facing half without leaking sky light indoors.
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
        // Exact 4-triangle barycentric interpolation (matches vanilla SectionLayer_LightingOverlay mesh split
        // along t.x == t.y and eliminates bilinear's quadratic bright bulge on 45-degree NW/NE corner bevels).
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
    // Cap diskRadius below 0.5 tiles so the axis-aligned [-r, +r]^2 bounding box (<= 0.90 tiles) is strictly
    // narrower than a 1x1 grid caster, keeping the 4-corner early-out exact on every wall corner and 1-tile pillar.
    float diskRadius = min(castLen * softness * 0.065, 0.45);
    float targetCasterSafeDist = fetchCasterSafeDist(ivec2(floor(worldXZ)), mapSize);
    if (targetCasterSafeDist > (castLen + diskRadius * 1.42) * (1.0 - selfHeight) + 0.25) {
        return 1.0;
    }

    if (diskRadius <= 0.001) {
        return traceSunShadowRay(worldXZ, castVec, selfHeight, mapSize);
    }

    // 2D sun-disk penumbra: a 1D angular fan only smears perpendicular to castVec and splits 90-degree
    // shadow corners into offset notches. Test the 4 axis-aligned bounding-box corners first so umbra and
    // fully sunlit pixels early-out in 4 rays, then integrate a 16-tap Vogel disk on true penumbra edges.
    float vSW = traceSunShadowRay(worldXZ, castVec + vec2(-diskRadius, -diskRadius), selfHeight, mapSize);
    float vSE = traceSunShadowRay(worldXZ, castVec + vec2( diskRadius, -diskRadius), selfHeight, mapSize);
    float vNW = traceSunShadowRay(worldXZ, castVec + vec2(-diskRadius,  diskRadius), selfHeight, mapSize);
    float vNE = traceSunShadowRay(worldXZ, castVec + vec2( diskRadius,  diskRadius), selfHeight, mapSize);
    if (vSW == vSE && vSW == vNW && vSW == vNE) {
        return vSW;
    }

    const int sampleCount = 16;
    const float goldenAngle = 2.39996323;
    float sum = 0.0;
    for (int i = 0; i < sampleCount; i++) {
        float r = diskRadius * sqrt((float(i) + 0.5) / float(sampleCount));
        float a = float(i) * goldenAngle;
        sum += traceSunShadowRay(worldXZ, castVec + vec2(cos(a), sin(a)) * r, selfHeight, mapSize);
    }
    return sum / float(sampleCount);
}

vec3 computeSkyLighting(vec2 worldXZ, ivec2 mapSize) {
    vec3 skyField = sampleSkyField(worldXZ, mapSize);
    float skyVis = skyField.x;

    float curSkyGlow = clamp(u._RimLightEnv.y, 0.0, 1.0);
    float nightFactor = 1.0 - curSkyGlow;
    // Floor at 0.28 so 0..100% spans the full readable darkness range under AgX without a pitch-black dead zone.
    float nightScale = mix(1.0, mix(1.0, 0.28, u._RimLightLighting.w), nightFactor);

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

vec3 sampleAirGI(vec2 pos, vec2 giOrigin, vec2 invSpan, int giH) {
    vec2 uv = (pos - giOrigin) * invSpan;
    if (uv.x < 0.0 || uv.y < 0.0 || uv.x > 1.0 || uv.y > 1.0) {
        return vec3(0.0);
    }
    // Map [0, 1] into image rows [0 .. giH - 1] and clamp half a texel inside so hardware bilinear
    // filtering NEVER taps the self-describing metadata row stored at y = giH.
    float v = clamp(uv.y * float(giH), 0.5, float(giH) - 0.5) / float(giH + 1);
    // _RimLightGI stores alpha = 1.0 on air probes and 0.0 (with rgb = 0) on solid wall probes.
    // Hardware bilinear filtering yields rgb = sum(w_i * air_i * L_i) and a = sum(w_i * air_i),
    // so rgb / a gives exact, continuous wall-aware interpolation across cardinal AND diagonal
    // wall corners and doorway thresholds with zero brightness discontinuities.
    vec4 gi = textureLod(_RimLightGI, vec2(uv.x, v), 0.0);
    return gi.a > 0.001 ? gi.rgb / gi.a : vec3(0.0);
}

vec3 sampleRadianceGI(vec2 worldXZ, ivec2 mapSize) {
    if (u._RimLightPoint.y <= 0.001) {
        return vec3(0.0);
    }

    // Read world bounds welded directly into row y = giH of the bound _RimLightGI texture so bounds
    // and GI pixels are atomically inseparable across MainThread/RenderThread frame pipelining.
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
    // Constant tiny step into open air: sampleAirGI's rgb / a normalization already isolates air probes
    // right up to the wall seam, avoiding both wall-base seams and zoom-dependent brightness shifts.
    const float margin = 0.02;

    ivec2 cell = ivec2(floor(worldXZ));
    float blockG = fetchCell(cell, mapSize).g;
    bool isWall = blockG > 0.5;
    bool isClosedDoor = isWall && blockG < 0.85;
    vec3 gi = vec3(0.0);

    if (!isWall) {
        gi = sampleAirGI(worldXZ, giOrigin, invSpan, giH);
    } else if (isClosedDoor) {
        // Closed doors sit between a thick wall cap and open air: keep the lit half full-strength and
        // smoothly fade the opposite half down to the dark side's GI (double smoothstep compensates for
        // linear-to-sRGB gamma lift) so the door stays readable without glowing through its outer edge.
        vec2 uLocal = fract(worldXZ);
        ivec2 cS = cell + ivec2(0, -1);
        ivec2 cN = cell + ivec2(0, 1);
        ivec2 cW = cell + ivec2(-1, 0);
        ivec2 cE = cell + ivec2(1, 0);

        bool openS = fetchCell(cS, mapSize).g < 0.5;
        bool openN = fetchCell(cN, mapSize).g < 0.5;
        bool openW = fetchCell(cW, mapSize).g < 0.5;
        bool openE = fetchCell(cE, mapSize).g < 0.5;

        vec3 giS = openS ? sampleAirGI(vec2(worldXZ.x, float(cell.y) - margin), giOrigin, invSpan, giH) : vec3(0.0);
        vec3 giN = openN ? sampleAirGI(vec2(worldXZ.x, float(cell.y + 1) + margin), giOrigin, invSpan, giH) : vec3(0.0);
        vec3 giW = openW ? sampleAirGI(vec2(float(cell.x) - margin, worldXZ.y), giOrigin, invSpan, giH) : vec3(0.0);
        vec3 giE = openE ? sampleAirGI(vec2(float(cell.x + 1) + margin, worldXZ.y), giOrigin, invSpan, giH) : vec3(0.0);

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
        // Illuminate only the wall faces/inner corners actually facing lit open air,
        // keeping the wall top cap and opposite unlit face dark for crisp 3D thickness and zero bleed.
        vec2 uLocal = fract(worldXZ);
        vec3 sum = vec3(0.0);
        float wSum = 0.0;

        float wS = smoothstep(0.55, 0.0, uLocal.y);
        float wN = smoothstep(0.45, 1.0, uLocal.y);
        float wW = smoothstep(0.55, 0.0, uLocal.x);
        float wE = smoothstep(0.45, 1.0, uLocal.x);

        ivec2 cS = cell + ivec2(0, -1);
        ivec2 cN = cell + ivec2(0, 1);
        ivec2 cW = cell + ivec2(-1, 0);
        ivec2 cE = cell + ivec2(1, 0);

        bool openS = fetchCell(cS, mapSize).g < 0.5;
        bool openN = fetchCell(cN, mapSize).g < 0.5;
        bool openW = fetchCell(cW, mapSize).g < 0.5;
        bool openE = fetchCell(cE, mapSize).g < 0.5;

        if (wS > 0.001 && openS) {
            sum += sampleAirGI(vec2(worldXZ.x, float(cell.y) - margin), giOrigin, invSpan, giH) * wS;
            wSum += wS;
        }
        if (wN > 0.001 && openN) {
            sum += sampleAirGI(vec2(worldXZ.x, float(cell.y + 1) + margin), giOrigin, invSpan, giH) * wN;
            wSum += wN;
        }
        if (wW > 0.001 && openW) {
            sum += sampleAirGI(vec2(float(cell.x) - margin, worldXZ.y), giOrigin, invSpan, giH) * wW;
            wSum += wW;
        }
        if (wE > 0.001 && openE) {
            sum += sampleAirGI(vec2(float(cell.x + 1) + margin, worldXZ.y), giOrigin, invSpan, giH) * wE;
            wSum += wE;
        }

        // Diagonal inner room corners ONLY when both adjacent cardinal neighbors are solid walls
        // (prevents double-counting the same open room along straight wall tile seams).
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
            sum += sampleAirGI(cornerPos, giOrigin, invSpan, giH) * wDiag;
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

    // Accumulate radiance in linear space so point lights illuminate dark rooms warmly without
    // overpowering bright outdoor sunlight.
    vec3 totalLinear = vec3(0.0);

    if (u._RimLightLighting.y > 0.5) {
        vec3 skySrgb = max(computeSkyLighting(vWorldPos.xz, mapSize), vec3(0.0));
        totalLinear += pow(skySrgb, vec3(2.2));
    }

    if (u._RimLightPoint.x > 0.5 && u._RimLightPoint.w > 0.5) {
        totalLinear += sampleRadianceGI(vWorldPos.xz, mapSize);
    }

    // Convert linear radiance back to sRGB multiplier for LightOverlay (blend is 2 * dst * src)
    vec3 totalLight = pow(max(totalLinear, vec3(0.0)), vec3(1.0 / 2.2));
    outColor = vec4(clamp(totalLight * 0.5, 0.0, 1.0), 1.0);
}
