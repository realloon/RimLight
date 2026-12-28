#version 450

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

// Self-describing resolved GI targets: giW x (giH + 1), row giH stores vec4(originXZ, spanXZ)
layout(set = 0, binding = 0) uniform sampler2D _NewGI;
layout(set = 0, binding = 1) uniform sampler2D _OldGI;

layout(push_constant) uniform Push {
    vec4 params; // x = fadeT (0..1), yzw = unused
} pc;

void main() {
    ivec2 newTexSize = textureSize(_NewGI, 0);
    int newGiW = newTexSize.x;
    int newGiH = newTexSize.y - 1;
    vec4 newMeta = texelFetch(_NewGI, ivec2(0, newGiH), 0);

    ivec2 rawP = ivec2(gl_FragCoord.xy);
    if (rawP.y >= newGiH) {
        outColor = newMeta;
        return;
    }

    vec4 newVal = texelFetch(_NewGI, rawP, 0);
    if (newVal.a < 0.5) {
        outColor = vec4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    vec3 oldRgb = newVal.rgb;
    ivec2 oldTexSize = textureSize(_OldGI, 0);
    int oldGiH = oldTexSize.y - 1;
    if (oldGiH >= 16) {
        vec4 oldMeta = texelFetch(_OldGI, ivec2(0, oldGiH), 0);
        if (oldMeta.z >= 4.0 && oldMeta.w >= 4.0) {
            vec2 worldXZ = newMeta.xy + ((vec2(rawP) + 0.5) / vec2(newGiW, newGiH)) * newMeta.zw;
            vec2 oldUv = (worldXZ - oldMeta.xy) / oldMeta.zw;
            if (oldUv.x >= 0.0 && oldUv.y >= 0.0 && oldUv.x <= 1.0 && oldUv.y <= 1.0) {
                float ov = clamp(oldUv.y * float(oldGiH), 0.5, float(oldGiH) - 0.5) / float(oldGiH + 1);
                vec4 oldSample = textureLod(_OldGI, vec2(oldUv.x, ov), 0.0);
                if (oldSample.a > 0.001) {
                    oldRgb = oldSample.rgb / oldSample.a;
                }
            }
        }
    }

    // Only fade downward when a door closes; opening doors and moving lights brighten immediately.
    vec3 faded = max(newVal.rgb, mix(oldRgb, newVal.rgb, pc.params.x));
    outColor = vec4(faded, 1.0);
}
