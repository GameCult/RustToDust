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

layout(set = 0, binding = 1) uniform sampler2D u_halfVolRaw;
layout(set = 0, binding = 2) uniform sampler2D u_halfVolDepth;
layout(set = 0, binding = 3) uniform sampler2D u_volHistRead;
layout(set = 0, binding = 4) uniform sampler2D u_volHistDepthRead;
layout(set = 0, binding = 5, rgba16f) uniform writeonly image2D u_volHistWrite;
layout(set = 0, binding = 6, r16f) uniform writeonly image2D u_volHistDepthWrite;
layout(set = 0, binding = 7) uniform sampler2D u_depthTex;

float linearizeReverseZ(float rawDepth) {
    if (rawDepth <= 0.0) {
        return u_frame.viewportInfo.z;
    }
    float zN = u_frame.ambientColorFog.w;
    float zF = u_frame.viewportInfo.z;
    return (zN * zF) / max(1e-5, zN + rawDepth * (zF - zN));
}

vec3 computeRayDirWorld(vec2 fullUv, bool useInvProj, out float invCosView) {
    vec2 ndcXY = fullUv * 2.0 - 1.0;
    vec3 viewVec;
    if (useInvProj) {
        vec4 vp = u_frame.invProj * vec4(ndcXY, 0.5, 1.0);
        vec3 v = vp.xyz / max(1e-6, abs(vp.w));
        viewVec = v / max(1e-5, -v.z);
    } else {
        float tanY = u_frame.camUpTanHalfFov.w;
        float aspect = u_frame.camRightAspect.w;
        viewVec = vec3(ndcXY.x * aspect * tanY, (1.0 - 2.0 * fullUv.y) * tanY, -1.0);
    }
    invCosView = length(viewVec);
    return normalize(u_frame.camRightAspect.xyz * viewVec.x
                   + u_frame.camUpTanHalfFov.xyz * viewVec.y
                   + u_frame.camFwdNearFar.xyz);
}

void main() {
    ivec2 marchRes = ivec2(u_frame.tileGridParams.xy);
    ivec2 px = ivec2(gl_GlobalInvocationID.xy);
    if (any(greaterThanEqual(px, marchRes))) {
        return;
    }

    vec4 cur = texelFetch(u_halfVolRaw, px, 0);
    float rawVolRayT = texelFetch(u_halfVolDepth, px, 0).r;

    vec2 uv = (vec2(px) + 0.5) / vec2(marchRes);
    bool isFullRes = u_frame.qualityParams.z != 0u;
    float invCosView;
    vec3 rd = computeRayDirWorld(uv, isFullRes, invCosView);

    ivec2 fullRes = ivec2(u_frame.viewportInfo.xy);
    ivec2 fullTap = clamp(ivec2(floor(uv * vec2(fullRes))), ivec2(0), fullRes - ivec2(1));
    float sceneLinZ = linearizeReverseZ(texelFetch(u_depthTex, fullTap, 0).r);

    // Optical centroid depth along ray for smoke pixels; background scene ray depth otherwise.
    float traceT = rawVolRayT > 0.0 ? rawVolRayT : (sceneLinZ * invCosView);
    float curViewZ = traceT / max(1e-4, invCosView);

    // 3x3 spatial moments + bounding box over current noisy half-res frame
    vec4 m1 = vec4(0.0);
    vec4 m2 = vec4(0.0);
    vec4 nMin = cur;
    vec4 nMax = cur;
    ivec2 mMax = marchRes - ivec2(1);
    for (int oy = -1; oy <= 1; ++oy) {
        for (int ox = -1; ox <= 1; ++ox) {
            ivec2 sp = clamp(px + ivec2(ox, oy), ivec2(0), mMax);
            vec4 s = texelFetch(u_halfVolRaw, sp, 0);
            m1 += s;
            m2 += s * s;
            nMin = min(nMin, s);
            nMax = max(nMax, s);
        }
    }
    m1 /= 9.0;
    m2 /= 9.0;
    vec4 sigma = sqrt(max(vec4(0.0), m2 - m1 * m1));

    // Fast exit for clear sky/terrain well outside any smoke plume
    if (cur.a > 0.999 && m1.a > 0.999 && dot(m1.rgb, m1.rgb) < 1e-7) {
        imageStore(u_volHistWrite, px, vec4(0.0, 0.0, 0.0, 1.0));
        imageStore(u_volHistDepthWrite, px, vec4(curViewZ, 0.0, 0.0, 0.0));
        return;
    }

    bool resetHist = (u_frame.cloudGridParams.w & 8u) != 0u;
    if (resetHist) {
        imageStore(u_volHistWrite, px, cur);
        imageStore(u_volHistDepthWrite, px, vec4(curViewZ, 0.0, 0.0, 0.0));
        return;
    }

    // Parallax-accurate world-space reprojection using plume optical centroid
    vec3 worldPos = u_frame.camPosTime.xyz + rd * traceT;
    vec4 prevClip = u_frame.prevViewProj * vec4(worldPos, 1.0);
    if (prevClip.w <= 1e-4) {
        imageStore(u_volHistWrite, px, cur);
        imageStore(u_volHistDepthWrite, px, vec4(curViewZ, 0.0, 0.0, 0.0));
        return;
    }

    vec2 prevUv = (prevClip.xy / prevClip.w) * 0.5 + 0.5;
    if (any(lessThan(prevUv, vec2(0.001))) || any(greaterThan(prevUv, vec2(0.999)))) {
        imageStore(u_volHistWrite, px, cur);
        imageStore(u_volHistDepthWrite, px, vec4(curViewZ, 0.0, 0.0, 0.0));
        return;
    }

    float prevViewZ = prevClip.w;
    ivec2 prevPx = clamp(ivec2(floor(prevUv * vec2(marchRes))), ivec2(0), mMax);
    float histViewZ = texelFetch(u_volHistDepthRead, prevPx, 0).r;
    float dRel = abs(prevViewZ - histViewZ) / max(3.5, prevViewZ * 0.14);
    float depthAccept = exp(-max(0.0, dRel - 0.35) * 4.0);

    vec4 hist = textureLod(u_volHistRead, prevUv, 0.0);

    // Fast shock/temperature spike rejection so expanding fireballs and cracked soot seams never freeze or smear
    const vec3 lumaW = vec3(0.2126, 0.7152, 0.0722);
    float curLum = dot(cur.rgb, lumaW);
    float histLum = dot(hist.rgb, lumaW);
    float m1Lum = dot(m1.rgb, lumaW);
    float lumDelta = abs(curLum - histLum) / max(0.18, max(curLum, histLum));
    float alphaDelta = abs(cur.a - hist.a);
    float spikeReject = clamp(smoothstep(0.22, 0.70, lumDelta) * 0.72 + smoothstep(0.08, 0.32, alphaDelta) * 0.58, 0.0, 0.76);

    // Variance clamp tightened dynamically during sharp radiance/opacity spikes
    float sigmaScale = mix(1.90, 1.05, spikeReject);
    vec4 softSlack = max(sigma * sigmaScale, vec4(0.035, 0.035, 0.035, 0.04));
    vec4 boxMin = clamp(max(nMin - vec4(0.025), m1 - softSlack), vec4(0.0), vec4(24.0, 24.0, 24.0, 1.0));
    vec4 boxMax = clamp(min(nMax + vec4(0.025), m1 + softSlack), vec4(0.0), vec4(24.0, 24.0, 24.0, 1.0));
    vec4 clampedHist = clamp(hist, boxMin, boxMax);

    // Gate history drop on both neighborhood excess and direct shock/temp spike
    vec4 excess = max(vec4(0.0), abs(hist - m1) - softSlack);
    float lumExcess = dot(excess.rgb, lumaW) / max(0.20, m1Lum + 0.15);
    float motionFade = clamp(lumExcess * 0.75 + excess.a * 2.4, 0.0, 0.55);
    float baseWeight = max(0.12, 0.86 - max(motionFade, spikeReject));
    float finalW = clamp(baseWeight * depthAccept, 0.0, 0.86);

    vec4 resolved = mix(cur, clampedHist, finalW);
    resolved.rgb = clamp(resolved.rgb, vec3(0.0), vec3(24.0));
    resolved.a = clamp(resolved.a, 0.0, 1.0);

    imageStore(u_volHistWrite, px, resolved);
    imageStore(u_volHistDepthWrite, px, vec4(curViewZ, 0.0, 0.0, 0.0));
}
