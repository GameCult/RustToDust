#version 450

layout(local_size_x = 16, local_size_y = 16, local_size_z = 1) in;

#define MBOIT_RES 512
#define MAX_LIGHT_TILE_EMITTERS 48u

struct VolumetricEmitter {
    vec4 posRadius;
    vec4 endRadiusTemp;
    vec4 params;
    vec4 tintSoftness;
};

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
} u_frame;

layout(set = 0, binding = 1, std430) readonly buffer EmitterBuffer {
    VolumetricEmitter emitters[];
} u_emitters;

layout(set = 0, binding = 2, r16f) uniform writeonly image2D u_smokeShadowB0;
layout(set = 0, binding = 3, rgba16f) uniform writeonly image2D u_smokeShadowMoments;

shared uint sTileCount;
shared uint sTileMask[4];
shared uint sTileEmitters[MAX_LIGHT_TILE_EMITTERS];

bool intersectSphere(vec3 oc, vec3 rd, float r2, out float t0, out float t1) {
    float b = dot(oc, rd);
    float c = dot(oc, oc) - r2;
    float disc = b * b - c;
    if (disc <= 0.0) {
        return false;
    }
    float sq = sqrt(disc);
    t0 = -b - sq;
    t1 = -b + sq;
    return true;
}

bool intersectCapsule(vec3 ro, vec3 rd, vec3 A, vec3 B, float R, out float outNear, out float outFar) {
    float r2 = R * R;
    vec3 ba = B - A;
    float baba = dot(ba, ba);
    if (baba < 0.0025) {
        return intersectSphere(ro - A, rd, r2, outNear, outFar);
    }

    outNear = 1e9;
    outFar = -1e9;
    bool hit = false;

    float s0, s1;
    if (intersectSphere(ro - A, rd, r2, s0, s1)) {
        outNear = min(outNear, s0);
        outFar = max(outFar, s1);
        hit = true;
    }
    if (intersectSphere(ro - B, rd, r2, s0, s1)) {
        outNear = min(outNear, s0);
        outFar = max(outFar, s1);
        hit = true;
    }

    vec3 oa = ro - A;
    float bard = dot(ba, rd);
    float baoa = dot(ba, oa);
    float rdoa = dot(rd, oa);
    float oaoa = dot(oa, oa);
    float a = baba - bard * bard;
    float b = baba * rdoa - baoa * bard;
    float c = baba * oaoa - baoa * baoa - r2 * baba;
    float h = b * b - a * c;
    if (h >= 0.0 && a > 1e-6) {
        float sq = sqrt(h);
        float ct0 = (-b - sq) / a;
        float ct1 = (-b + sq) / a;
        if (abs(bard) > 1e-6) {
            float tEnd0 = -baoa / bard;
            float tEnd1 = (baba - baoa) / bard;
            float tCapMin = min(tEnd0, tEnd1);
            float tCapMax = max(tEnd0, tEnd1);
            ct0 = max(ct0, tCapMin);
            ct1 = min(ct1, tCapMax);
            if (ct1 > ct0) {
                outNear = min(outNear, ct0);
                outFar = max(outFar, ct1);
                hit = true;
            }
        } else if (baoa >= 0.0 && baoa <= baba) {
            outNear = min(outNear, ct0);
            outFar = max(outFar, ct1);
            hit = true;
        }
    }
    return hit && (outFar > outNear);
}

void main() {
    uint tid = gl_LocalInvocationIndex;
    ivec2 tileCoord = ivec2(gl_WorkGroupID.xy);

    if (tid == 0u) {
        sTileCount = 0u;
        sTileMask[0] = 0u;
        sTileMask[1] = 0u;
        sTileMask[2] = 0u;
        sTileMask[3] = 0u;
    }
    memoryBarrierShared();
    barrier();

    float worldExtent = max(16.0, u_frame.smokeShadowParams.x);
    float depthSpan = max(16.0, u_frame.smokeShadowParams.y);
    float invExtent = 1.0 / worldExtent;

    vec2 tileUvMin = vec2(tileCoord * 16) / float(MBOIT_RES);
    vec2 tileUvMax = vec2((tileCoord + ivec2(1)) * 16) / float(MBOIT_RES);

    uint emitterCount = min(uint(max(0.0, u_frame.viewportInfo.w + 0.5)), 128u);
    bool tileAccepted = false;
    if (tid < emitterCount) {
        VolumetricEmitter em = u_emitters.emitters[tid];
        uint ribbonId = (floatBitsToUint(em.params.w) >> 20u) & 0x3Fu;
        float maxDens = ribbonId != 0u ? max(em.params.x, unpackHalf2x16(floatBitsToUint(em.params.z)).x) : em.params.x;
        if (maxDens > 1e-4) {
            float rMax = max(0.25, max(em.posRadius.w, em.params.y));
            vec3 lpA = (u_frame.lightViewProj * vec4(em.posRadius.xyz, 1.0)).xyz;
            vec3 lpB = (u_frame.lightViewProj * vec4(em.endRadiusTemp.xyz, 1.0)).xyz;

            float minZ = min(lpA.z, lpB.z) * depthSpan - rMax;
            float maxZ = max(lpA.z, lpB.z) * depthSpan + rMax;
            if (maxZ >= 0.0 && minZ <= depthSpan) {
                float rUv = rMax * invExtent;
                vec2 emMin = min(lpA.xy, lpB.xy) - vec2(rUv);
                vec2 emMax = max(lpA.xy, lpB.xy) + vec2(rUv);
                if (emMax.x >= tileUvMin.x && emMin.x <= tileUvMax.x &&
                    emMax.y >= tileUvMin.y && emMin.y <= tileUvMax.y) {
                    tileAccepted = true;
                    atomicOr(sTileMask[tid >> 5u], 1u << (tid & 31u));
                }
            }
        }
    }
    memoryBarrierShared();
    barrier();

    if (tileAccepted) {
        uint wIdx = tid >> 5u;
        uint bitIdx = tid & 31u;
        uint slot = uint(bitCount(sTileMask[wIdx] & ((1u << bitIdx) - 1u)));
        for (uint w = 0u; w < wIdx; w++) {
            slot += uint(bitCount(sTileMask[w]));
        }
        if (slot < MAX_LIGHT_TILE_EMITTERS) {
            sTileEmitters[slot] = tid;
        }
    }
    if (tid == 0u) {
        uint total = uint(bitCount(sTileMask[0]) + bitCount(sTileMask[1])
                        + bitCount(sTileMask[2]) + bitCount(sTileMask[3]));
        sTileCount = min(total, MAX_LIGHT_TILE_EMITTERS);
    }
    memoryBarrierShared();
    barrier();

    ivec2 px = ivec2(gl_GlobalInvocationID.xy);
    if (any(greaterThanEqual(px, ivec2(MBOIT_RES)))) {
        return;
    }

    uint tileCount = sTileCount;
    if (tileCount == 0u) {
        imageStore(u_smokeShadowB0, px, vec4(0.0));
        imageStore(u_smokeShadowMoments, px, vec4(0.0));
        return;
    }

    vec2 uv = (vec2(px) + 0.5) / float(MBOIT_RES);
    vec3 lightRight = normalize(vec3(u_frame.lightViewProj[0].x, u_frame.lightViewProj[1].x, u_frame.lightViewProj[2].x));
    vec3 lightUp = normalize(vec3(u_frame.lightViewProj[0].y, u_frame.lightViewProj[1].y, u_frame.lightViewProj[2].y));
    vec3 lightRayDir = normalize(vec3(u_frame.lightViewProj[0].z, u_frame.lightViewProj[1].z, u_frame.lightViewProj[2].z));
    vec3 t = u_frame.lightViewProj[3].xyz;

    vec3 ro = lightRight * ((uv.x - t.x) * worldExtent)
            + lightUp * ((uv.y - t.y) * worldExtent)
            + lightRayDir * (-t.z * depthSpan);
    vec3 rd = lightRayDir;

    float extScale = u_frame.sunColorExt.w;
    float sum0 = 0.0;
    vec4 sum14 = vec4(0.0);

    for (uint i = 0u; i < tileCount; i++) {
        VolumetricEmitter em = u_emitters.emitters[sTileEmitters[i]];
        float rA = em.posRadius.w;
        float rB = em.params.y;
        float rMax = max(0.25, max(rA, rB));

        float t0, t1;
        if (!intersectCapsule(ro, rd, em.posRadius.xyz, em.endRadiusTemp.xyz, rMax, t0, t1)) {
            continue;
        }

        float ta = max(0.0, t0);
        float tb = min(depthSpan, t1);
        float chordLen = tb - ta;
        if (chordLen <= 1e-3) {
            continue;
        }

        vec3 A = em.posRadius.xyz;
        vec3 B = em.endRadiusTemp.xyz;
        vec3 ab = B - A;
        float ab2 = dot(ab, ab);
        vec3 pMid = ro + rd * (0.5 * (ta + tb));
        float segT = ab2 > 1e-5 ? clamp(dot(pMid - A, ab) / ab2, 0.0, 1.0) : 0.0;
        vec3 dPerp = pMid - (A + ab * segT);
        float radLocal = max(0.25, mix(rA, rB, segT));
        float rNorm2 = dot(dPerp, dPerp) / (radLocal * radLocal);
        if (rNorm2 >= 1.0) {
            continue;
        }

        uint ribbonId = (floatBitsToUint(em.params.w) >> 20u) & 0x3Fu;
        float emDens = ribbonId != 0u
            ? mix(em.params.x, unpackHalf2x16(floatBitsToUint(em.params.z)).x, segT)
            : em.params.x;
        float tau = (2.0 / 3.0) * emDens * chordLen * extScale * (1.0 - rNorm2);
        if (tau <= 1e-5) {
            continue;
        }

        float za = clamp(2.0 * (ta / depthSpan) - 1.0, -1.0, 1.0);
        float zb = clamp(2.0 * (tb / depthSpan) - 1.0, -1.0, 1.0);
        float zm = 0.5 * (za + zb);
        float h = 0.5 * (zb - za);
        float zm2 = zm * zm;
        float h2 = h * h;

        vec4 mu = vec4(
            zm,
            zm2 + 0.2 * h2,
            zm * (zm2 + 0.6 * h2),
            zm2 * zm2 + 1.2 * zm2 * h2 + (3.0 / 35.0) * h2 * h2);

        sum0 += tau;
        sum14 += tau * mu;
    }

    if (sum0 <= 1e-4) {
        imageStore(u_smokeShadowB0, px, vec4(0.0));
        imageStore(u_smokeShadowMoments, px, vec4(0.0));
    } else {
        if (sum0 > 60000.0) {
            sum14 *= 60000.0 / sum0;
            sum0 = 60000.0;
        }
        imageStore(u_smokeShadowB0, px, vec4(sum0, 0.0, 0.0, 0.0));
        imageStore(u_smokeShadowMoments, px, sum14);
    }
}
