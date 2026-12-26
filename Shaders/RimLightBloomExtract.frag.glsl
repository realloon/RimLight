#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D _SceneTex;

// params: x = threshold, y = soft knee (clamped to <= threshold), z = enabled (0 or 1), w = unused
layout(push_constant) uniform Push {
    vec4 params;
} pc;

void main() {
    if (pc.params.z < 0.5) {
        outColor = vec4(0.0, 0.0, 0.0, 1.0);
        return;
    }

    vec3 srgb = max(textureLod(_SceneTex, vUv, 0.0).rgb, vec3(0.0));
    vec3 lin = pow(srgb, vec3(2.2));

    float brightness = max(lin.r, max(lin.g, lin.b));
    float threshold = max(pc.params.x, 0.0001);
    float knee = clamp(pc.params.y, 0.0001, threshold);

    float soft = clamp(brightness - threshold + knee, 0.0, 2.0 * knee);
    soft = (soft * soft) / (4.0 * knee + 0.00001);
    float contribution = max(soft, brightness - threshold) / max(brightness, 0.00001);

    outColor = vec4(lin * max(contribution, 0.0), 1.0);
}
