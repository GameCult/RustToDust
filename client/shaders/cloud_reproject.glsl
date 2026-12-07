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
layout(set = 0, binding = 2) uniform sampler2D u_cloudQuarterTex;
layout(set = 0, binding = 3) uniform sampler2D u_cloudQuarterDepthTex;
layout(set = 0, binding = 4) uniform sampler2D u_cloudHistReadTex;
layout(set = 0, binding = 5) uniform sampler2D u_cloudHistReadDepthTex;
layout(set = 0, binding = 6, rgba16f) uniform writeonly image2D u_cloudHistWriteImg;
layout(set = 0, binding = 7, r16f) uniform writeonly image2D u_cloudHistWriteDepthImg;

const ivec2 BAYER_OFFSETS[16] = ivec2[16](
    ivec2(0, 0), ivec2(2, 2), ivec2(2, 0), ivec2(0, 2),
    ivec2(1, 1), ivec2(3, 3), ivec2(3, 1), ivec2(1, 3),
    ivec2(1, 0), ivec2(3, 2), ivec2(3, 0), ivec2(1, 2),
    ivec2(0, 1), ivec2(2, 3), ivec2(2, 1), ivec2(0, 3)
);

float linearizeReverseZ(float rawDepth) {
    if (rawDepth <= 0.0) {
        return 1e9;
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

void main() {
    ivec2 px = ivec2(gl_GlobalInvocationID.xy);
    ivec2 cloudSize = ivec2(u_frame.cloudGridParams.xy);
    if (any(greaterThanEqual(px, cloudSize))) {
        return;
    }

    ivec2 quarterSize = (cloudSize + ivec2(3)) / 4;
    ivec2 qPx = clamp(px / 4, ivec2(0), quarterSize - ivec2(1));
    uint bayerIdx = u_frame.cloudGridParams.z & 15u;
    ivec2 bayerOff = BAYER_OFFSETS[bayerIdx];

    bool isFresh = ((px.x & 3) == bayerOff.x && (px.y & 3) == bayerOff.y);
    bool resetHistory = (u_frame.cloudGridParams.w & 2u) != 0u;

    vec4 qCenter = texelFetch(u_cloudQuarterTex, qPx, 0);
    float qDepth = texelFetch(u_cloudQuarterDepthTex, qPx, 0).r;

    if (isFresh) {
        imageStore(u_cloudHistWriteImg, px, qCenter);
        imageStore(u_cloudHistWriteDepthImg, px, vec4(qDepth, 0.0, 0.0, 0.0));
        return;
    }

    vec2 cloudUv = (vec2(px) + 0.5) / vec2(cloudSize);
    ivec2 fullRes = ivec2(u_frame.viewportInfo.xy);
    ivec2 fullPx = clamp(ivec2(floor(cloudUv * vec2(fullRes))), ivec2(0), fullRes - ivec2(1));
    float rawDepth = texelFetch(u_depthTex, fullPx, 0).r;
    float invCosView;
    vec3 rd = computeRayDirWorld(cloudUv, invCosView);
    float tSceneMax = linearizeReverseZ(rawDepth) * invCosView;
    bool isSky = rawDepth <= 0.0;

    // Smooth bilinear quarter sample eliminates 4x4 blocking on Frame 0 and disocclusions
    vec4 bilerpCol = vec4(0.0);
    float bilerpDepth = 0.0;
    float bilerpW = 0.0;
    vec2 qCenterCoord = cloudUv * vec2(quarterSize) - 0.5;
    ivec2 qBase = clamp(ivec2(floor(qCenterCoord)), ivec2(0), quarterSize - ivec2(1));
    vec2 qFrac = clamp(qCenterCoord - vec2(qBase), vec2(0.0), vec2(1.0));
    for (int dy = 0; dy <= 1; dy++) {
        for (int dx = 0; dx <= 1; dx++) {
            ivec2 sp = min(qBase + ivec2(dx, dy), quarterSize - ivec2(1));
            float nd = texelFetch(u_cloudQuarterDepthTex, sp, 0).r;
            float bw = (dx == 0 ? (1.0 - qFrac.x) : qFrac.x) * (dy == 0 ? (1.0 - qFrac.y) : qFrac.y);
            if (!isSky && nd >= tSceneMax * 1.02) {
                bw *= 0.05;
            }
            bilerpCol += texelFetch(u_cloudQuarterTex, sp, 0) * bw;
            bilerpDepth += nd * bw;
            bilerpW += bw;
        }
    }
    vec4 spatialCol = bilerpW > 1e-5 ? (bilerpCol / bilerpW) : qCenter;
    float spatialDepth = bilerpW > 1e-5 ? (bilerpDepth / bilerpW) : qDepth;

    // Gather 3x3 quarter neighborhood for variance clamping
    vec4 nMin = vec4(1e6);
    vec4 nMax = vec4(-1e6);
    for (int oy = -1; oy <= 1; oy++) {
        for (int ox = -1; ox <= 1; ox++) {
            ivec2 np = clamp(qPx + ivec2(ox, oy), ivec2(0), quarterSize - ivec2(1));
            vec4 nc = texelFetch(u_cloudQuarterTex, np, 0);
            nMin = min(nMin, nc);
            nMax = max(nMax, nc);
        }
    }

    if (resetHistory) {
        imageStore(u_cloudHistWriteImg, px, spatialCol);
        imageStore(u_cloudHistWriteDepthImg, px, vec4(spatialDepth, 0.0, 0.0, 0.0));
        return;
    }

    float estDist = clamp(spatialDepth, 250.0, 50000.0);
    vec3 wp = u_frame.camPosTime.xyz + rd * estDist;
    vec4 prevClip = u_frame.prevViewProj * vec4(wp, 1.0);
    vec2 prevUv = (prevClip.xy / max(1e-4, prevClip.w)) * 0.5 + 0.5;

    bool inBounds = prevClip.w > 1e-4 && all(greaterThanEqual(prevUv, vec2(0.0))) && all(lessThanEqual(prevUv, vec2(1.0)));
    if (!inBounds) {
        imageStore(u_cloudHistWriteImg, px, spatialCol);
        imageStore(u_cloudHistWriteDepthImg, px, vec4(spatialDepth, 0.0, 0.0, 0.0));
        return;
    }

    vec4 prevCol = textureLod(u_cloudHistReadTex, prevUv, 0.0);
    float prevDepth = textureLod(u_cloudHistReadDepthTex, prevUv, 0.0).r;

    bool disoccluded = abs(prevDepth - spatialDepth) > max(450.0, spatialDepth * 0.45);
    if (disoccluded) {
        imageStore(u_cloudHistWriteImg, px, mix(prevCol, spatialCol, 0.72));
        imageStore(u_cloudHistWriteDepthImg, px, vec4(spatialDepth, 0.0, 0.0, 0.0));
        return;
    }

    // Soft neighborhood variance clamp prevents trailing ghosting while smoothing across 16 Bayer frames
    vec4 pad = (nMax - nMin) * 0.14 + vec4(0.015);
    vec4 clampedPrev = clamp(prevCol, nMin - pad, nMax + pad);
    vec4 result = mix(clampedPrev, spatialCol, 0.08);
    float outDepth = mix(prevDepth, spatialDepth, 0.15);

    imageStore(u_cloudHistWriteImg, px, result);
    imageStore(u_cloudHistWriteDepthImg, px, vec4(outDepth, 0.0, 0.0, 0.0));
}
