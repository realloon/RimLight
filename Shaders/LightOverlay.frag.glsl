#version 450

layout(location = 0) in vec4 vColor;
layout(location = 2) in vec3 vWorldPos;

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms {
    vec4 _Color;            // @color @default = vec4(1.0, 1.0, 1.0, 1.0) - vanilla sky color from SkyManager
    vec4 _RimLightLighting; // global: x = takeoverEnabled, y = skyEnabled, z = skyIntensity, w = nightDarkness
    vec4 _RimLightEnv;      // global: x = indoorAmbient, y = curSkyGlow, z = unused, w = unused
    vec4 _RimLightPoint;    // global: x = lightCount, y = pointIntensity, z = radiusScale, w = shadowSoftness (<0 = off)
} u;

// R = skyOpen (or exterior wall top), G = blockLight (wall/closed door), B = wall-aware soft sky spill, A = thickRoof
layout(set = 2, binding = 1) uniform sampler2D _RimLightWorldGrid;

// 2 x MaxLights RGBA32F:
//   (0, i) = (posX, posZ, radius, overlightRadius)
//   (1, i) = (colorR, colorG, colorB, unused)
layout(set = 2, binding = 2) uniform sampler2D _RimLightLights;

vec4 fetchCell(ivec2 cell, ivec2 mapSize) {
    if (cell.x < 0 || cell.y < 0 || cell.x >= mapSize.x || cell.y >= mapSize.y) {
        return vec4(1.0, 0.0, 1.0, 0.0);
    }
    return texelFetch(_RimLightWorldGrid, cell, 0);
}

float sampleSkyVisibility(vec2 worldXZ, ivec2 mapSize) {
    ivec2 selfCell = ivec2(floor(worldXZ));
    vec4 selfData = fetchCell(selfCell, mapSize);

    // Solid light-blocking walls use crisp per-cell exterior/interior sky state
    if (selfData.g > 0.5) {
        return selfData.r;
    }

    // Wall-aware 2x2 bilinear interpolation of soft sky spill (never bleeds through solid walls)
    vec2 p = worldXZ - 0.5;
    ivec2 c0 = ivec2(floor(p));
    vec2 f = fract(p);

    vec4 d00 = fetchCell(c0 + ivec2(0, 0), mapSize);
    vec4 d10 = fetchCell(c0 + ivec2(1, 0), mapSize);
    vec4 d01 = fetchCell(c0 + ivec2(0, 1), mapSize);
    vec4 d11 = fetchCell(c0 + ivec2(1, 1), mapSize);

    float w00 = (1.0 - f.x) * (1.0 - f.y) * (1.0 - step(0.5, d00.g));
    float w10 = f.x * (1.0 - f.y) * (1.0 - step(0.5, d10.g));
    float w01 = (1.0 - f.x) * f.y * (1.0 - step(0.5, d01.g));
    float w11 = f.x * f.y * (1.0 - step(0.5, d11.g));

    float totalW = w00 + w10 + w01 + w11;
    if (totalW <= 0.0001) {
        return selfData.b;
    }

    return (d00.b * w00 + d10.b * w10 + d01.b * w01 + d11.b * w11) / totalW;
}

// Exact 2D grid DDA raycast from origin to target.
// Skips testing both origin cell and target cell so walls facing a light stay illuminated while blocking behind them.
float traceShadowRay(vec2 origin, vec2 target, ivec2 targetCell, ivec2 mapSize) {
    ivec2 cell = ivec2(floor(origin));
    if (cell == targetCell) {
        return 1.0;
    }

    vec2 delta = target - origin;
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

float traceSoftShadow(vec2 lightPos, vec2 targetPos, ivec2 targetCell, ivec2 mapSize, float softness) {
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

    const float offsets[5] = float[5](-1.0, -0.5, 0.0, 0.5, 1.0);
    const float weights[5] = float[5](0.15, 0.22, 0.26, 0.22, 0.15);

    float vis = 0.0;
    for (int s = 0; s < 5; s++) {
        vec2 sampleOrigin = lightPos + perp * (offsets[s] * bulbRadius);
        if (fetchCell(ivec2(floor(sampleOrigin)), mapSize).g > 0.5) {
            sampleOrigin = lightPos;
        }
        vis += traceShadowRay(sampleOrigin, targetPos, targetCell, mapSize) * weights[s];
    }

    return vis;
}

float computeLightShadow(vec2 lightPos, vec2 targetPos, ivec2 targetCell, bool targetIsWall, ivec2 mapSize, float softness) {
    if (!targetIsWall) {
        return traceSoftShadow(lightPos, targetPos, targetCell, mapSize, softness);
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
        vis = max(vis, traceSoftShadow(lightPos, facePos, ivec2(floor(facePos)), mapSize, softness));
    }

    if (openZ) {
        vec2 facePos = vec2(
            clamp(targetPos.x, float(targetCell.x) + 0.02, float(targetCell.x) + 0.98),
            sz > 0 ? float(targetCell.y) + 1.01 : float(targetCell.y) - 0.01
        );
        vis = max(vis, traceSoftShadow(lightPos, facePos, ivec2(floor(facePos)), mapSize, softness));
    }

    if (!openX && !openZ && fetchCell(targetCell + ivec2(sx, sz), mapSize).g < 0.5) {
        vec2 cornerPos = vec2(
            sx > 0 ? float(targetCell.x) + 1.01 : float(targetCell.x) - 0.01,
            sz > 0 ? float(targetCell.y) + 1.01 : float(targetCell.y) - 0.01
        );
        vis = traceSoftShadow(lightPos, cornerPos, ivec2(floor(cornerPos)), mapSize, softness);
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
        float phys = 1.0 / (1.0 + distSq * 0.14);
        float atten = mix(1.0 - t, phys, 0.45) * (1.0 - smoothstep(0.75, 1.0, t));
        if (atten <= 0.0005) {
            continue;
        }

        float shadow = castShadows
            ? computeLightShadow(posRad.xy, worldXZ, targetCell, targetIsWall, mapSize, shadowSoftness)
            : 1.0;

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

    // Start from complete darkness (Step 1)
    vec3 totalLight = vec3(0.0);

    // Add Sky Light + Roof Occlusion (Step 2)
    if (u._RimLightLighting.y > 0.5) {
        float skyVis = sampleSkyVisibility(vWorldPos.xz, mapSize);

        float curSkyGlow = clamp(u._RimLightEnv.y, 0.0, 1.0);
        float nightFactor = 1.0 - curSkyGlow;
        float nightScale = mix(1.0, mix(1.0, 0.05, u._RimLightLighting.w), nightFactor);

        vec3 skyColor = u._Color.rgb * u._RimLightLighting.z * nightScale;
        float indoorAmbient = u._RimLightEnv.x;

        totalLight += max(skyColor * skyVis, vec3(indoorAmbient));
    }

    // Add Map Point Lights + Real-Time 2D Wall & Door Shadows (Step 3 + Step 4)
    totalLight += computePointLights(vWorldPos.xz, mapSize);

    // LightOverlay blend is 2 * dst * src, so 0.5 = 1.0x albedo and 1.0 = 2.0x overbright
    outColor = vec4(clamp(totalLight * 0.5, 0.0, 1.0), 1.0);
}
