#version 450

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms {
    vec4 _Color;       // @color @default = vec4(1.0, 1.0, 1.0, 1.0) - vanilla sun shadow colour
    vec4 _RimLightSun; // global: xy = castVec, z = sunShadowsActive (0 or 1), w = shadowStrength
} uMaterial;

void main() {
    // When RimLight directional sun shadows are active, neutralize vanilla post-multiply shadow slabs
    // (returning white preserves the stencil mask written by SunShadow so SunShadowFade won't double-darken).
    if (uMaterial._RimLightSun.z > 0.5) {
        outColor = vec4(1.0);
        return;
    }

    outColor = uMaterial._Color;
}
