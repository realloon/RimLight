#version 450

layout(location = 0) in vec4 vColor;

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms {
    vec4 _Color;            // @color @default = vec4(1.0, 1.0, 1.0, 1.0)
    vec4 _RimLightLighting; // global: x = takeoverEnabled, y = skyEnabled, z = skyIntensity, w = nightDarkness
} uMaterial;

void main() {
    if (uMaterial._RimLightLighting.x < 0.5) {
        outColor = vColor * uMaterial._Color;
        return;
    }

    // Vanilla SectionLayer_EdgeShadows ramps vertex brightness linearly from 195/255 (wall edge) to 1.0
    // across 0.45 tiles. Under RimLight's GI and AgX contrast curve, tighten it into a subtle ~0.20-tile
    // contact crease so sunlit walls stay grounded without smudging indoor floors.
    float edgeAmt = clamp((1.0 - vColor.r) / (60.0 / 255.0), 0.0, 1.0);
    float tight = smoothstep(0.55, 1.0, edgeAmt);
    float shade = mix(1.0, 0.90, tight);
    outColor = vec4(vec3(shade), vColor.a) * uMaterial._Color;
}
