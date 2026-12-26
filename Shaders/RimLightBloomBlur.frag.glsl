#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D _InputTex;

// params: xy = blur axis (1,0) or (0,1), z = radius multiplier, w = unused
layout(push_constant) uniform Push {
    vec4 params;
} pc;

void main() {
    vec2 texel = 1.0 / vec2(textureSize(_InputTex, 0));
    vec2 stepUv = pc.params.xy * texel * pc.params.z;

    // 9-tap separable Gaussian (using bilinear tap pairs for wide, smooth halo)
    vec3 sum = textureLod(_InputTex, vUv, 0.0).rgb * 0.22702703;
    sum += textureLod(_InputTex, vUv + stepUv * 1.38461538, 0.0).rgb * 0.31621622;
    sum += textureLod(_InputTex, vUv - stepUv * 1.38461538, 0.0).rgb * 0.31621622;
    sum += textureLod(_InputTex, vUv + stepUv * 3.23076923, 0.0).rgb * 0.07027027;
    sum += textureLod(_InputTex, vUv - stepUv * 3.23076923, 0.0).rgb * 0.07027027;

    outColor = vec4(sum, 1.0);
}
