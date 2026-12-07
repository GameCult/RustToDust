#version 450

layout(local_size_x = 16, local_size_y = 16, local_size_z = 1) in;

layout(set = 0, binding = 0, std140) uniform VolumetricFrame {
    mat4 invProj;
    vec4 camPosTime;
    vec4 camRightAspect;
    vec4 camUpTanHalfFov;
    vec4 camFwdNearFar;
    vec4 sunDirIntensity;
    vec4 sunColorExt;
    vec4 ambientColorFog;
    vec4 viewportInfo;
    uvec4 tileGridParams;
    vec4 flowOriginVoxel;
    vec4 flowInvExtentDt;
    ivec4 flowDeltaImpulse;
    uvec4 qualityParams;
    mat4 lightViewProj;
    vec4 smokeShadowParams;
    vec4 weatherWindParams;
    vec4 weatherFogParams;
    vec4 cloudParams0;
    vec4 cloudParams1;
    uvec4 cloudGridParams;
    mat4 prevViewProj;
    vec4 weatherTintParams;
} u_frame;

layout(set = 0, binding = 1) uniform sampler2D u_depthTex;
layout(set = 0, binding = 2) uniform sampler2D u_cloudWeatherTex;
layout(set = 0, binding = 3, rgba16f) uniform writeonly image2D u_godrayImg;

const float PI = 3.14159265359;

float linearizeReverseZ(float rawDepth) {
    if (rawDepth <= 0.0) {
        return 18000.0;
    }
    float zN = u_frame.ambientColorFog.w;
    float zF = u_frame.viewportInfo.z;
    return (zN * zF) / max(1e-5, zN + rawDepth * (zF - zN));
}

vec3 computeRayDirWorld(vec2 fullUv, out float invCosView) {
    vec2 ndcXY = fullUv * 2.0 - 1.0;
    float tanY = u_frame.camUpTanHalfFov.w;
    float aspect = u_frame.camRightAspect.w;
    vec3 viewVec = vec3(ndcXY.x * aspect * tanY, (1.0 - 2.0 * fullUv.y) * tanY, -1.0);
    invCosView = length(viewVec);
    return normalize(u_frame.camRightAspect.xyz * viewVec.x
                   + u_frame.camUpTanHalfFov.xyz * viewVec.y
                   + u_frame.camFwdNearFar.xyz);
}

float hgPhase(float cosTheta, float g) {
    float g2 = g * g;
    float d = max(1e-3, 1.0 + g2 - 2.0 * g * cosTheta);
    return (1.0 - g2) / (4.0 * PI * d * sqrt(d));
}

void main() {
    ivec2 px = ivec2(gl_GlobalInvocationID.xy);
    ivec2 fullRes = ivec2(u_frame.viewportInfo.xy);
    ivec2 raySize = (fullRes + ivec2(3)) / 4;
    if (any(greaterThanEqual(px, raySize))) {
        return;
    }

    float cloudCover = u_frame.cloudParams0.x;
    if (cloudCover < 0.05) {
        imageStore(u_godrayImg, px, vec4(0.0));
        return;
    }

    vec2 uv = (vec2(px) + 0.5) / vec2(raySize);
    ivec2 fullPx = clamp(ivec2(floor(uv * vec2(fullRes))), ivec2(0), fullRes - ivec2(1));
    float rawDepth = texelFetch(u_depthTex, fullPx, 0).r;

    float invCosView;
    vec3 rd = computeRayDirWorld(uv, invCosView);
    vec3 ro = u_frame.camPosTime.xyz;
    float tMax = min(linearizeReverseZ(rawDepth) * invCosView, 18000.0);
    float tMin = 2.0;

    if (tMax <= tMin + 2.0) {
        imageStore(u_godrayImg, px, vec4(0.0));
        return;
    }

    uint frameIdx = u_frame.tileGridParams.w;
    uvec2 hp = uvec2(px) ^ (uvec2(frameIdx) * uvec2(1664525u, 1013904223u));
    uint h = hp.x * 374761393u + hp.y * 668265263u;
    h = (h ^ (h >> 13u)) * 1274126177u;
    float jitter = fract(float(h ^ (h >> 16u)) * (1.0 / 4294967296.0) + 0.7548776662 * float(frameIdx & 63u));

    const int STEPS = 11;
    float ds = (tMax - tMin) / float(STEPS);

    vec3 sunDir = normalize(u_frame.sunDirIntensity.xyz);
    float cloudBaseY = u_frame.cloudParams1.x;
    float fogFalloff = max(1e-4, u_frame.weatherFogParams.x);
    float fogBaseY = u_frame.weatherFogParams.y;
    float hazeScale = max(u_frame.weatherWindParams.w * 0.75, 0.00024);

    float L_shaft = 0.0;
    float T_air = 1.0;

    for (int i = 0; i < STEPS; i++) {
        float t = tMin + (float(i) + jitter) * ds;
        vec3 samplePos = ro + rd * t;

        vec2 shadowXz = samplePos.xz + sunDir.xz * max(0.0, cloudBaseY - samplePos.y) / max(0.18, sunDir.y);
        vec2 cw = textureLod(u_cloudWeatherTex, shadowXz * (1.0 / 32768.0), 0.0).rg;
        float sunShaft = pow(clamp(1.0 - smoothstep(0.18, 0.56, cw.r) * (0.76 + 0.24 * cw.g), 0.0, 1.0), 1.75);

        float valleyRho = hazeScale * exp(-max(0.0, samplePos.y - fogBaseY) * fogFalloff);
        float basinMie = 0.000095 * exp(-max(0.0, samplePos.y - 240.0) * 0.00045);
        float rho = valleyRho + basinMie;

        T_air *= exp(-rho * ds * 0.45);
        L_shaft += T_air * sunShaft * rho * ds;
    }

    float cosTheta = dot(rd, sunDir);
    float forwardMie = hgPhase(cosTheta, 0.68) * 0.78 + 0.22;
    float nightFactor = clamp(u_frame.camFwdNearFar.w, 0.0, 1.0);
    float coverGate = smoothstep(0.05, 0.25, cloudCover);
    vec3 warmSun = mix(u_frame.sunColorExt.rgb, vec3(1.0, 0.92, 0.76), 0.30);
    vec3 shaftColor = warmSun * u_frame.sunDirIntensity.w * (forwardMie * coverGate * mix(1.0, 0.12, nightFactor) * 1.65);

    imageStore(u_godrayImg, px, vec4(shaftColor * L_shaft, 1.0));
}
