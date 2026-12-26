#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D _LowMip;
layout(set = 0, binding = 1) uniform sampler2D _HighMip;

// params: x = tentRadius (in low-mip texels), y = scatterWeight (1.0 = pure upsample without re-injecting high mip)
layout(push_constant) uniform Push {
    vec4 params;
} pc;

void main() {
    vec2 tLow = (1.0 / vec2(textureSize(_LowMip, 0))) * pc.params.x;

    // 9-tap tent filter for smooth, artifact-free multi-scale optical bloom upsampling
    vec3 low = textureLod(_LowMip, vUv, 0.0).rgb * 4.0;
    low += (
        textureLod(_LowMip, vUv + vec2(-tLow.x,    0.0), 0.0).rgb +
        textureLod(_LowMip, vUv + vec2( tLow.x,    0.0), 0.0).rgb +
        textureLod(_LowMip, vUv + vec2(    0.0, -tLow.y), 0.0).rgb +
        textureLod(_LowMip, vUv + vec2(    0.0,  tLow.y), 0.0).rgb
    ) * 2.0;
    low += (
        textureLod(_LowMip, vUv + vec2(-tLow.x, -tLow.y), 0.0).rgb +
        textureLod(_LowMip, vUv + vec2( tLow.x, -tLow.y), 0.0).rgb +
        textureLod(_LowMip, vUv + vec2(-tLow.x,  tLow.y), 0.0).rgb +
        textureLod(_LowMip, vUv + vec2( tLow.x,  tLow.y), 0.0).rgb
    );
    low *= (1.0 / 16.0);

    float scatter = clamp(pc.params.y, 0.0, 1.0);
    if (scatter >= 0.999) {
        outColor = vec4(low, 1.0);
        return;
    }

    vec3 high = textureLod(_HighMip, vUv, 0.0).rgb;
    outColor = vec4(mix(high, low, scatter), 1.0);
}
