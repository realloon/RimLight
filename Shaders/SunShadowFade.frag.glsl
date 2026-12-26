#version 450

layout(location = 0) in vec4 vColor;
layout(location = 1) in vec3 vWorldPos;

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms {
    vec4 _Color;            // @color @default = vec4(1.0, 1.0, 1.0, 1.0)
    vec4 _CastVect;         // global, map sun light direction (SkyManager)
    vec4 _RimLightLighting; // global: x = takeoverEnabled, y = skyEnabled, z = skyIntensity, w = nightDarkness
    vec4 _RimLightSun;      // global: xy = castVec, z = sunShadowsActive, w = effectiveStrength
    vec4 _RimLightSunStyle; // global: x = sunShadowContrast, y = softness, z = dawnDuskTint, w = sunGlow
} u;

layout(set = 2, binding = 1) uniform sampler2D _RimLightWorldGrid;

void main() {
    // Vanilla path when RimLight lighting takeover is disabled
    if (u._RimLightLighting.x < 0.5) {
        outColor = vColor;
        return;
    }

    // No sun shadows when sky lighting is disabled (Step 1 pitch-black mode)
    if (u._RimLightLighting.y < 0.5) {
        outColor = vec4(1.0);
        return;
    }

    // Suppress tree/furniture sun shadows inside roofed interiors
    ivec2 mapSize = textureSize(_RimLightWorldGrid, 0);
    ivec2 cell = ivec2(floor(vWorldPos.xz));
    if (cell.x >= 0 && cell.y >= 0 && cell.x < mapSize.x && cell.y < mapSize.y) {
        vec4 data = texelFetch(_RimLightWorldGrid, cell, 0);
        if (data.r < 0.5) {
            outColor = vec4(1.0);
            return;
        }
    }

    if (u._RimLightSun.z < 0.5) {
        outColor = vColor;
        return;
    }

    // Blend tree/pawn/furniture drop shadows seamlessly with RimLight's cool sky-tinted sun shadows
    float vanillaDark = clamp(1.0 - dot(vColor.rgb, vec3(0.299, 0.587, 0.114)), 0.0, 1.0);
    float contrast = u._RimLightSunStyle.x;
    float tintStrength = u._RimLightSunStyle.z * clamp(u._RimLightSun.w, 0.0, 1.0);
    float shadowAmt = clamp(vanillaDark * (contrast * 1.50), 0.0, 0.75);

    vec3 coolTint = mix(vec3(1.0), vec3(0.90, 0.95, 1.07), tintStrength);
    float tintFade = smoothstep(0.0, 0.35, shadowAmt);
    vec3 shadowCol = (1.0 - shadowAmt) * mix(vec3(1.0), coolTint, tintFade);
    outColor = vec4(clamp(shadowCol, 0.22, 1.0), 1.0);
}
