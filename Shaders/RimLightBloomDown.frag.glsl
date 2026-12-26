#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D _InputTex;

// Jimenez 13-tap energy-conserving downsample filter (eliminates firefly shimmering during camera pans)
void main() {
    vec2 t = 1.0 / vec2(textureSize(_InputTex, 0));

    vec3 a = textureLod(_InputTex, vUv + vec2(-2.0, -2.0) * t, 0.0).rgb;
    vec3 b = textureLod(_InputTex, vUv + vec2( 0.0, -2.0) * t, 0.0).rgb;
    vec3 c = textureLod(_InputTex, vUv + vec2( 2.0, -2.0) * t, 0.0).rgb;

    vec3 d = textureLod(_InputTex, vUv + vec2(-1.0, -1.0) * t, 0.0).rgb;
    vec3 e = textureLod(_InputTex, vUv + vec2( 1.0, -1.0) * t, 0.0).rgb;

    vec3 f = textureLod(_InputTex, vUv + vec2(-2.0,  0.0) * t, 0.0).rgb;
    vec3 g = textureLod(_InputTex, vUv,                        0.0).rgb;
    vec3 h = textureLod(_InputTex, vUv + vec2( 2.0,  0.0) * t, 0.0).rgb;

    vec3 i = textureLod(_InputTex, vUv + vec2(-1.0,  1.0) * t, 0.0).rgb;
    vec3 j = textureLod(_InputTex, vUv + vec2( 1.0,  1.0) * t, 0.0).rgb;

    vec3 k = textureLod(_InputTex, vUv + vec2(-2.0,  2.0) * t, 0.0).rgb;
    vec3 l = textureLod(_InputTex, vUv + vec2( 0.0,  2.0) * t, 0.0).rgb;
    vec3 m = textureLod(_InputTex, vUv + vec2( 2.0,  2.0) * t, 0.0).rgb;

    vec3 result = g * 0.125;
    result += (a + c + k + m) * 0.03125;
    result += (b + f + h + l) * 0.0625;
    result += (d + e + i + j) * 0.125;

    outColor = vec4(max(result, vec3(0.0)), 1.0);
}
