#version 450

// Bend-style IGN-dithered screen-space contact shadows (Cut 48b).
// Runs at PostOpaque after ground cover (before volumetrics) so grass writes depth and both
// casts & receives crisp screen-space contact shadows alongside mech feet, curbs, bollards,
// benches, poles, parasols, vineyard trellises, and building plinths.

layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(set = 0, binding = 0, std140) uniform ContactShadowFrame {
    mat4 proj;
    mat4 invProj;
    vec4 sunDirViewEnergy; // xyz = sun direction in view space (normalized), w = sun energy
    vec4 params0;          // x = rayLenM, y = baseMaxThickM, z = strength, w = maxDistM
    vec4 params1;          // x = fullW, y = fullH, z = zNear, w = zFar
} u_frame;

layout(set = 0, binding = 1) uniform sampler2D u_depthTex;
layout(set = 0, binding = 2, rgba16f) uniform image2D u_colorImg;

float linearizeReverseZ(float rawDepth) {
    if (rawDepth <= 0.0) {
        return u_frame.params1.w;
    }
    float zN = u_frame.params1.z;
    float zF = u_frame.params1.w;
    return (zN * zF) / max(1e-5, zN + rawDepth * (zF - zN));
}

float interleavedGradientNoise(vec2 px) {
    return fract(52.9829189 * fract(dot(px, vec2(0.06711056, 0.00583715))));
}

void main() {
    ivec2 fullRes = ivec2(u_frame.params1.xy);
    ivec2 px = ivec2(gl_GlobalInvocationID.xy);
    if (any(greaterThanEqual(px, fullRes))) {
        return;
    }

    float sunEnergy = u_frame.sunDirViewEnergy.w;
    if (sunEnergy < 0.04) {
        return;
    }

    float centerDepth = texelFetch(u_depthTex, px, 0).r;
    if (centerDepth <= 0.0) {
        return;
    }

    float maxDistM = max(1.0, u_frame.params0.w);
    vec2 invFullRes = 1.0 / max(vec2(1.0), vec2(fullRes));
    vec2 fullUv = (vec2(px) + 0.5) * invFullRes;
    vec2 ndcXY = fullUv * 2.0 - 1.0;

    vec4 vp = u_frame.invProj * vec4(ndcXY, centerDepth, 1.0);
    float invW = 1.0 / (abs(vp.w) > 1e-6 ? vp.w : 1e-6);
    vec3 viewPos = vp.xyz * invW;
    float linearZ = -viewPos.z;
    if (linearZ <= 0.05 || linearZ > maxDistM) {
        return;
    }

    float distFade = 1.0 - smoothstep(maxDistM * 0.70, maxDistM, linearZ);
    if (distFade <= 0.005) {
        return;
    }

    float farT = smoothstep(220.0, 340.0, linearZ);

    vec3 sunRaw = u_frame.sunDirViewEnergy.xyz;
    float sunLen2 = dot(sunRaw, sunRaw);
    if (sunLen2 < 1e-6) {
        return;
    }
    vec3 sunDirView = sunRaw * inversesqrt(sunLen2);

    // Calibrate view-space ray length from ~36 px (near) to ~56 px (far past CSM) at 720p
    // so near-field grass/trellis wires and distant Sion boulevards both receive crisp street-width cast shadows.
    float eps = max(0.02, linearZ * 0.01);
    vec4 clipTest = u_frame.proj * vec4(viewPos + sunDirView * eps, 1.0);
    vec2 uvTest = (clipTest.xy / max(1e-5, clipTest.w)) * 0.5 + 0.5;
    float pxPerMeter = length((uvTest - fullUv) * vec2(fullRes)) / eps;
    float targetPx = mix(36.0, 56.0, farT) * (float(fullRes.y) / 720.0);
    float minRayM = max(0.16, u_frame.params0.x * 0.32);
    float maxRayM = clamp(linearZ * 0.09, 0.35, 65.0);
    float rayLen = clamp(targetPx / max(pxPerMeter, 1e-3), minRayM, maxRayM);

    float strength = clamp(u_frame.params0.z, 0.0, 1.0);

    float ign = clamp(interleavedGradientNoise(vec2(px)), 0.01, 0.99);
    float bias = max(0.012, linearZ * 0.0022);
    float maxThick = clamp(linearZ * 0.045, 0.18, 28.0);

    float occlusion = 0.0;
    const int STEPS = 24;
    const float INV_STEPS = 1.0 / float(STEPS);

    for (int i = 0; i < STEPS; ++i) {
        float fracT = (float(i) + ign) * INV_STEPS;
        vec3 sampleViewPos = viewPos + sunDirView * (fracT * rayLen);
        vec4 clip = u_frame.proj * vec4(sampleViewPos, 1.0);
        if (clip.w <= 1e-5) {
            break;
        }
        vec2 sUv = (clip.xy / clip.w) * 0.5 + 0.5;
        if (sUv.x <= 0.0 || sUv.x >= 1.0 || sUv.y <= 0.0 || sUv.y >= 1.0) {
            break;
        }
        float edgeFade = smoothstep(0.0, 0.04, sUv.x) * smoothstep(1.0, 0.96, sUv.x)
                       * smoothstep(0.0, 0.04, sUv.y) * smoothstep(1.0, 0.96, sUv.y);
        ivec2 sPx = clamp(ivec2(sUv * vec2(fullRes)), ivec2(0), fullRes - ivec2(1));
        if (all(equal(sPx, px))) {
            continue;
        }
        float sDepth = texelFetch(u_depthTex, sPx, 0).r;
        if (sDepth <= 0.0) {
            continue;
        }
        float sampleLinearZ = linearizeReverseZ(sDepth);
        float rayLinearZ = -sampleViewPos.z;
        float delta = rayLinearZ - sampleLinearZ;
        if (delta > bias && delta < maxThick) {
            float hitNear = smoothstep(bias, bias * 2.6, delta);
            float hitFar = 1.0 - smoothstep(maxThick * 0.60, maxThick, delta);
            float rayFade = 1.0 - smoothstep(0.75, 1.0, fracT) * 0.40;
            occlusion = max(occlusion, hitNear * hitFar * rayFade * edgeFade);
            if (occlusion > 0.90) {
                break;
            }
        }
    }

    if (occlusion <= 0.01) {
        return;
    }

    vec4 scene = imageLoad(u_colorImg, px);
    float lum = dot(scene.rgb, vec3(0.2126, 0.7152, 0.0722));
    // Protect actual HDR emissives (lum > 6) while allowing sunlit white plaster facades (lum 2..4) to receive full cast shadows.
    float hdrProtect = 1.0 - smoothstep(6.0, 12.0, lum);
    float darkProtect = smoothstep(0.01, 0.07, lum);
    float effStrength = mix(strength, clamp(strength * 1.32, 0.0, 0.78), farT);
    float shadowAmount = occlusion * effStrength * distFade * hdrProtect * (0.45 + 0.55 * darkProtect);
    vec3 shadowTint = mix(vec3(1.0), vec3(0.84, 0.91, 1.05), farT);
    vec3 atten = max(vec3(0.0), (1.0 - shadowAmount) * mix(vec3(1.0), shadowTint, shadowAmount));
    scene.rgb *= atten;
    imageStore(u_colorImg, px, scene);
}
