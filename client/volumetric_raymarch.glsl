#version 450

layout(local_size_x = 16, local_size_y = 16, local_size_z = 1) in;

#define MAX_TILE_EMITTERS 24u
#define MAX_TILE_VORTICES 16u

struct VolumetricEmitter {
    vec4 posRadius;
    vec4 endRadiusTemp;
    vec4 params;
    vec4 tintSoftness;
};

struct VortexBrush {
    vec4 posRadius;
    vec4 endAxis;
    vec4 flowParams;
    vec4 typeMeta;
};

struct TileData {
    uint count;
    float minDepth;
    float maxDepth;
    uint _pad;
    uint packedKeys[MAX_TILE_EMITTERS];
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
    vec4 weatherWindParams;
    vec4 weatherFogParams;
    vec4 cloudParams0;
    vec4 cloudParams1;
    uvec4 cloudGridParams;
    mat4 prevViewProj;
    vec4 weatherTintParams;
} u_frame;

layout(set = 0, binding = 1, std430) readonly buffer EmitterBuffer {
    VolumetricEmitter emitters[];
} u_emitters;

layout(set = 0, binding = 2, std430) readonly buffer TileBuffer {
    TileData tiles[];
} u_tiles;

layout(set = 0, binding = 3) uniform sampler2D u_depthTex;
layout(set = 0, binding = 4) uniform sampler3D u_flowField;
layout(set = 0, binding = 5, rgba16f) uniform writeonly image2D u_halfVol;
layout(set = 0, binding = 6, std430) readonly buffer VortexBrushBuffer {
    VortexBrush vortices[];
} u_vortices;
layout(set = 0, binding = 7) uniform sampler2D u_smokeShadowB0;
layout(set = 0, binding = 8) uniform sampler2D u_smokeShadowMoments;
layout(set = 0, binding = 9, r16f) uniform writeonly image2D u_halfVolDepth;
layout(set = 0, binding = 10, std140) uniform FlashLightBlock {
    vec4 lights[8]; // 4 slots: [i*2] = (pos.xyz, range), [i*2+1] = (color.rgb, energy)
} u_flash;

shared uint sTileCount;
shared uint sTileVortexCount;
shared uvec2 sVortexMask;
shared VolumetricEmitter sEmitters[MAX_TILE_EMITTERS];
shared VortexBrush sVortices[MAX_TILE_VORTICES];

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

// --- Aetheria Volumetric.cginc math (ported cleanly with NaN-safe normalize) ---
float tri(float x) {
    return abs(fract(x) - 0.5);
}

vec3 tri3(vec3 p) {
    return vec3(
        tri(p.z + tri(p.y)),
        tri(p.z + tri(p.x)),
        tri(p.y + tri(p.x))
    );
}

float triSmooth(float x) {
    return 0.25 * cos(6.28318530718 * x);
}

vec3 tri3Centered(vec3 p) {
    return vec3(
        triSmooth(p.z + triSmooth(p.y)),
        triSmooth(p.z + triSmooth(p.x)),
        triSmooth(p.y + triSmooth(p.x))
    );
}

vec3 safeNorm(vec3 v) {
    float l2 = dot(v, v);
    return l2 > 1e-8 ? v * inversesqrt(l2) : vec3(0.0, 1.0, 0.0);
}

vec3 safeNormSmooth(vec3 v) {
    return v * inversesqrt(dot(v, v) + 0.04);
}

vec3 Tri3D(vec3 P, vec3 PGolden) {
    vec3 t1 = safeNormSmooth(tri3Centered(P));
    vec3 t2 = safeNormSmooth(tri3Centered(PGolden));
    return cross(t1, t2);
}

float triNoise3dLod(vec3 p, float flowTime, float worldFreqPerMeter, float coneWidth) {
    float z = 1.4;
    float rz = 0.001;
    vec3 bp = p;
    for (int i = 0; i < 2; i++) {
        z *= 1.5;
        float f_i = worldFreqPerMeter * (i == 0 ? 1.4 : 2.52);
        float wF = coneWidth * f_i;
        float g_i = exp(-4.934802 * wF * wF);
        float octMean = 0.25 / z;
        if (g_i < 0.04) {
            rz += octMean;
            if (i == 0) {
                rz += 0.25 / (z * 1.5);
                break;
            }
            continue;
        }
        vec3 dg = tri3(bp * 2.0);
        p += dg + flowTime;
        bp *= 1.8;
        p *= 1.2;
        float octVal = tri(p.z + tri(p.x + tri(p.y))) / z;
        bp += 0.14;
        rz += mix(octMean, octVal, g_i);
    }
    return rz;
}

vec3 evalMixwellVortices(vec3 p, uint tileVortexCount) {
    if (tileVortexCount == 0u) {
        return vec3(0.0);
    }

    uint bestIdx[4];
    float bestD2[4];
    uint bestCount = 0u;

    for (uint c = 0u; c < tileVortexCount; c++) {
        VortexBrush b = sVortices[c];
        uint bType = floatBitsToUint(b.typeMeta.x);
        vec3 center = (bType == 0u) ? b.posRadius.xyz : 0.5 * (b.posRadius.xyz + b.endAxis.xyz);
        vec3 dc = p - center;
        float d2 = dot(dc, dc);
        float br = max(0.1, b.posRadius.w);
        if (d2 >= br * br) {
            continue;
        }

        if (bestCount < 4u) {
            uint ins = bestCount;
            while (ins > 0u && bestD2[ins - 1u] > d2) {
                bestD2[ins] = bestD2[ins - 1u];
                bestIdx[ins] = bestIdx[ins - 1u];
                ins--;
            }
            bestD2[ins] = d2;
            bestIdx[ins] = c;
            bestCount++;
        } else if (d2 < bestD2[3u]) {
            uint ins = 3u;
            while (ins > 0u && bestD2[ins - 1u] > d2) {
                bestD2[ins] = bestD2[ins - 1u];
                bestIdx[ins] = bestIdx[ins - 1u];
                ins--;
            }
            bestD2[ins] = d2;
            bestIdx[ins] = c;
        }
    }

    vec3 totalDelta = vec3(0.0);
    for (uint j = 0u; j < bestCount; j++) {
        VortexBrush b = sVortices[bestIdx[j]];
        uint bType = floatBitsToUint(b.typeMeta.x);
        float br = max(0.1, b.posRadius.w);
        float wEnv = 1.0 - smoothstep(0.65 * br, br, sqrt(bestD2[j]));
        float wScale = wEnv * b.typeMeta.w;
        if (wScale <= 1e-4) {
            continue;
        }

        if (bType == 0u) {
            // Regularized Vortex Ring: meridional toroidal RDF + Biot-Savart axial mushroom jet
            vec3 a = safeNorm(b.endAxis.xyz);
            vec3 d = p - b.posRadius.xyz;
            float z = dot(d, a);
            vec3 dPerp = d - z * a;
            float rho = sqrt(dot(dPerp, dPerp));
            vec3 eRho = rho > 1e-5 ? dPerp / rho : vec3(0.0);

            float R = max(0.1, b.endAxis.w);
            float eps = max(0.15, b.flowParams.y);
            float gamma = b.flowParams.x;
            float tauInt = b.flowParams.z;

            float dRho = rho - R;
            float dTorus2 = dRho * dRho + z * z;
            float omega = gamma / (6.283185307 * (dTorus2 + eps * eps));
            float theta = clamp(-omega * tauInt, -12.566370614, 12.566370614);
            float cs = cos(theta);
            float sn = sin(theta);
            float dRho0 = dRho * cs + z * sn;
            float z0 = -dRho * sn + z * cs;

            vec3 dpTorus = (max(0.05, R + dRho0) - rho) * eRho + (z0 - z) * a;
            float wHole = smoothstep(0.0, 0.35 * R, rho);
            float jetDenom = R * R + z * z + eps * eps;
            float jetV = (gamma * R * R) / (2.0 * jetDenom * sqrt(jetDenom));
            vec3 dpJet = (-tauInt * jetV * (1.0 - wHole)) * a;

            totalDelta += (wHole * dpTorus + dpJet) * wScale;
        } else {
            // Helical Line / Wake Vortex: singularity-free Rodrigues backward rotation
            vec3 A = b.posRadius.xyz;
            vec3 B = b.endAxis.xyz;
            vec3 ab = B - A;
            float ab2 = dot(ab, ab);
            if (ab2 > 1e-5) {
                vec3 a = ab * inversesqrt(ab2);
                float s = clamp(dot(p - A, ab) / ab2, 0.0, 1.0);
                vec3 rPerp = p - (A + s * ab);
                float r2 = dot(rPerp, rPerp);

                float eps = max(0.15, b.flowParams.y);
                float gamma = b.flowParams.x;
                float tauInt = b.flowParams.z;
                float vAxial = b.flowParams.w;

                float endFade = smoothstep(0.0, 0.08, s) * smoothstep(1.0, 0.90, s);
                float omega = (gamma / (6.283185307 * (r2 + eps * eps))) * endFade;
                float theta = clamp(-omega * tauInt, -12.566370614, 12.566370614);
                float cs = cos(theta);
                float sn = sin(theta);

                vec3 rotDelta = (rPerp * cs + cross(a, rPerp) * sn - rPerp);
                vec3 axialDelta = (vAxial * tauInt * exp(-r2 / (2.0 * eps * eps)) * endFade) * a;
                totalDelta += (rotDelta + axialDelta) * wScale;
            }
        }
    }
    return totalDelta;
}

vec3 aetheriaFlow(vec3 pos, float flowScale, float scrollSpeed, float time) {
    vec3 field = pos / max(0.5, flowScale);
    float s1 = time * scrollSpeed;
    float s2 = time * scrollSpeed * 1.61803398875;
    vec3 fl = Tri3D(field - vec3(0.0, s1, 0.0), field * 1.61803398875 - vec3(0.0, s2, 0.0));
    fl.y *= 0.5;
    return fl;
}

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

vec3 blackbodyRamp(float temp) {
    // Tuned for AgX (TonemapAgxWhite=6.0) + GlowHdrThreshold=1.0: deep cherry soot seams -> fiery orange -> gold-white core
    vec3 c0 = vec3(0.42, 0.025, 0.002);
    vec3 c1 = vec3(1.55, 0.20, 0.010);
    vec3 c2 = vec3(3.15, 0.74, 0.048);
    vec3 c3 = vec3(4.65, 1.78, 0.20);
    vec3 c4 = vec3(5.90, 3.30, 0.92);
    if (temp < 0.35) return mix(c0, c1, smoothstep(0.08, 0.35, temp));
    if (temp < 0.72) return mix(c1, c2, (temp - 0.35) / 0.37);
    if (temp < 1.15) return mix(c2, c3, (temp - 0.72) / 0.43);
    return mix(c3, c4, clamp((temp - 1.15) / 0.55, 0.0, 1.0));
}

float hgPhase(float cosTheta, float g) {
    float g2 = g * g;
    float denom = max(0.05, 1.0 + g2 - 2.0 * g * cosTheta);
    return (1.0 - g2) / (12.5663706 * pow(denom, 1.5));
}

float computeHamburgerCDF(vec4 bRaw, float z0) {
    vec4 b = mix(bRaw, vec4(0.0, 0.3333333, 0.0, 0.20), 0.0015);
    float L10 = b.x;
    float L20 = b.y;
    float L11 = sqrt(max(1e-6, b.y - L10 * L10));
    float L21 = (b.z - L10 * L20) / L11;
    float L22 = sqrt(max(1e-6, b.w - L20 * L20 - L21 * L21));

    float y1 = (z0 - L10) / L11;
    float y2 = (z0 * z0 - L20 - L21 * y1) / L22;

    float c2 = y2 / L22;
    float c1 = (y1 - L21 * c2) / L11;
    float c0 = 1.0 - L10 * c1 - L20 * c2;

    if (abs(c2) < 1e-6) {
        float root = abs(c1) > 1e-6 ? -c0 / c1 : z0 + 10.0;
        if (root >= z0) {
            return 0.0;
        }
        return clamp((z0 - b.x) / max(1e-5, z0 - root), 0.0, 1.0);
    }

    float disc = sqrt(max(0.0, c1 * c1 - 4.0 * c0 * c2));
    float inv2a = 0.5 / c2;
    float rA = (-c1 - disc) * inv2a;
    float rB = (-c1 + disc) * inv2a;
    float z1 = min(rA, rB);
    float z2 = max(rA, rB);

    if (z0 <= z1) {
        return 0.0;
    }
    if (z0 <= z2) {
        float denom = max(1e-5, (z0 - z1) * (z2 - z1));
        return clamp((z0 * z2 - b.x * (z0 + z2) + b.y) / denom, 0.0, 1.0);
    }
    float denom = max(1e-5, (z0 - z1) * (z0 - z2));
    return clamp(1.0 - (z1 * z2 - b.x * (z1 + z2) + b.y) / denom, 0.0, 1.0);
}

float evalMboitTransmittance(vec3 worldPos) {
    vec4 lp = u_frame.lightViewProj * vec4(worldPos, 1.0);
    if (any(lessThan(lp.xyz, vec3(0.0))) || any(greaterThan(lp.xyz, vec3(1.0)))) {
        return 1.0;
    }
    float b0 = textureLod(u_smokeShadowB0, lp.xy, 0.0).r;
    if (b0 <= 1e-3) {
        return 1.0;
    }
    float fadeX = smoothstep(0.0, 0.05, lp.x) * smoothstep(1.0, 0.95, lp.x);
    float fadeY = smoothstep(0.0, 0.05, lp.y) * smoothstep(1.0, 0.95, lp.y);
    float fadeZ = smoothstep(0.0, 0.05, lp.z) * smoothstep(1.0, 0.95, lp.z);
    float edgeFade = min(fadeX, min(fadeY, fadeZ));
    if (edgeFade <= 1e-4) {
        return 1.0;
    }
    vec4 b = textureLod(u_smokeShadowMoments, lp.xy, 0.0) / b0;
    float z0 = clamp(2.0 * lp.z - 1.0, -1.0, 1.0);
    float cdf = computeHamburgerCDF(b, z0);
    float t = clamp(exp(-max(0.0, b0) * cdf), 0.0, 1.0);
    return mix(1.0, t, edgeFade);
}

void main() {
    uint tid = gl_LocalInvocationIndex;
    ivec2 tileCoord = ivec2(gl_WorkGroupID.xy);
    uint tilesX = u_frame.tileGridParams.z;
    uint tileIdx = uint(tileCoord.y) * tilesX + uint(tileCoord.x);

    if (tid == 0u) {
        sTileCount = min(u_tiles.tiles[tileIdx].count, MAX_TILE_EMITTERS);
        sTileVortexCount = 0u;
        sVortexMask = uvec2(0u);
    }
    memoryBarrierShared();
    barrier();

    ivec2 marchRes = ivec2(u_frame.tileGridParams.xy);
    ivec2 px = ivec2(gl_GlobalInvocationID.xy);

    // Empty-tile fast exit (uniform across workgroup)
    if (sTileCount == 0u) {
        if (all(lessThan(px, marchRes))) {
            imageStore(u_halfVol, px, vec4(0.0, 0.0, 0.0, 1.0));
            imageStore(u_halfVolDepth, px, vec4(0.0));
        }
        return;
    }

    if (tid < sTileCount) {
        uint eIdx = u_tiles.tiles[tileIdx].packedKeys[tid] & 0x7Fu;
        sEmitters[tid] = u_emitters.emitters[eIdx];
    }

    uint vortexCount = min(u_frame.qualityParams.w, 48u);
    bool vortexVis = false;
    VortexBrush vb;
    if (tid < vortexCount) {
        vb = u_vortices.vortices[tid];
        uint bType = floatBitsToUint(vb.typeMeta.x);
        vec3 center = (bType == 0u) ? vb.posRadius.xyz : 0.5 * (vb.posRadius.xyz + vb.endAxis.xyz);
        float brReach = max(0.1, vb.posRadius.w) + 6.5;

        vec2 uv0 = vec2(tileCoord * 16) / vec2(marchRes);
        vec2 uv1 = min(vec2((tileCoord + ivec2(1)) * 16) / vec2(marchRes), vec2(1.0));
        float tanY = u_frame.camUpTanHalfFov.w;
        float aspect = u_frame.camRightAspect.w;
        float x0 = (uv0.x * 2.0 - 1.0) * aspect * tanY;
        float x1 = (uv1.x * 2.0 - 1.0) * aspect * tanY;
        float yTop = (1.0 - 2.0 * uv0.y) * tanY;
        float yBot = (1.0 - 2.0 * uv1.y) * tanY;

        vec3 nLeft = normalize(vec3(-1.0, 0.0, -x0));
        vec3 nRight = normalize(vec3(1.0, 0.0, x1));
        vec3 nTop = normalize(vec3(0.0, 1.0, yTop));
        vec3 nBot = normalize(vec3(0.0, -1.0, -yBot));

        vec3 wC = center - u_frame.camPosTime.xyz;
        vec3 vC = vec3(
            dot(wC, u_frame.camRightAspect.xyz),
            dot(wC, u_frame.camUpTanHalfFov.xyz),
            -dot(wC, u_frame.camFwdNearFar.xyz));

        float tileMaxD = u_tiles.tiles[tileIdx].maxDepth;
        if (tileMaxD <= 0.0) {
            tileMaxD = u_frame.viewportInfo.z;
        }
        bool vis = (-vC.z + brReach > 0.0) && (-vC.z - brReach < tileMaxD);
        if (vis) {
            if (dot(vC, nLeft) > brReach || dot(vC, nRight) > brReach ||
                dot(vC, nTop) > brReach || dot(vC, nBot) > brReach) {
                vis = false;
            }
        }
        if (vis) {
            vortexVis = true;
            atomicOr(sVortexMask[tid >> 5u], 1u << (tid & 31u));
        }
    }
    memoryBarrierShared();
    barrier();

    if (vortexVis) {
        uint vLo = sVortexMask.x;
        uint vSlot = (tid < 32u)
            ? uint(bitCount(vLo & ((1u << tid) - 1u)))
            : (uint(bitCount(vLo)) + uint(bitCount(sVortexMask.y & ((1u << (tid - 32u)) - 1u))));
        if (vSlot < MAX_TILE_VORTICES) {
            sVortices[vSlot] = vb;
        }
    }
    if (tid == 0u) {
        sTileVortexCount = min(uint(bitCount(sVortexMask.x) + bitCount(sVortexMask.y)), MAX_TILE_VORTICES);
    }
    memoryBarrierShared();
    barrier();

    uint tileVortexCount = sTileVortexCount;

    if (any(greaterThanEqual(px, marchRes))) {
        return;
    }

    ivec2 fullRes = ivec2(u_frame.viewportInfo.xy);
    bool isFullRes = u_frame.qualityParams.z != 0u;
    float dMax = 0.0;
    if (isFullRes) {
        ivec2 sp = min(px, fullRes - ivec2(1));
        dMax = linearizeReverseZ(texelFetch(u_depthTex, sp, 0).r);
    } else {
        vec2 ratio = vec2(fullRes) / vec2(marchRes);
        ivec2 px0 = clamp(ivec2(floor(vec2(px) * ratio)), ivec2(0), fullRes - ivec2(1));
        ivec2 px1 = clamp(ivec2(ceil(vec2(px + ivec2(1)) * ratio)) - ivec2(1), px0, fullRes - ivec2(1));
        for (int sy = px0.y; sy <= px1.y; sy++) {
            for (int sx = px0.x; sx <= px1.x; sx++) {
                float linD = linearizeReverseZ(texelFetch(u_depthTex, ivec2(sx, sy), 0).r);
                dMax = max(dMax, linD);
            }
        }
    }

    vec2 fullUv = (vec2(px) + vec2(0.5)) / vec2(marchRes);
    float invCosView;
    vec3 rd = computeRayDirWorld(fullUv, isFullRes, invCosView);
    vec3 ro = u_frame.camPosTime.xyz;
    float tSceneMax = dMax * invCosView;

    // Exact per-pixel capsule intersections sorted ascending by t0 for monotonic sweep-line
    uint hitPack[MAX_TILE_EMITTERS];
    float hitT0[MAX_TILE_EMITTERS];
    float hitT1[MAX_TILE_EMITTERS];
    uint hitCount = 0u;
    float tEndMax = 0.0;

    for (uint k = 0u; k < sTileCount; k++) {
        VolumetricEmitter em = sEmitters[k];
        float rBound = max(em.posRadius.w, em.params.y) * 1.22;
        float t0, t1;
        if (intersectCapsule(ro, rd, em.posRadius.xyz, em.endRadiusTemp.xyz, rBound, t0, t1)) {
            t0 = max(0.55, t0);
            t1 = min(tSceneMax, t1);
            if (t1 > t0 + 1e-3) {
                uint key = (floatBitsToUint(t0) & 0xFFFFFFE0u) | (k & 0x1Fu);
                uint ins = hitCount;
                while (ins > 0u && hitPack[ins - 1u] > key) {
                    hitPack[ins] = hitPack[ins - 1u];
                    hitT0[ins] = hitT0[ins - 1u];
                    hitT1[ins] = hitT1[ins - 1u];
                    ins--;
                }
                hitPack[ins] = key;
                hitT0[ins] = t0;
                hitT1[ins] = t1;
                hitCount++;
                tEndMax = max(tEndMax, t1);
            }
        }
    }

    if (hitCount == 0u) {
        imageStore(u_halfVol, px, vec4(0.0, 0.0, 0.0, 1.0));
        imageStore(u_halfVolDepth, px, vec4(0.0));
        return;
    }

    // Spatio-temporal R2 + golden-ratio offset across 16 phases (blue-noise spectrum, paired with volumetric_reproject)
    float r2 = fract(0.5 + float(px.x) * 0.7548776662466927 + float(px.y) * 0.5698402909980532);
    uint framePhase = u_frame.tileGridParams.w & 15u;
    float jitter = fract(r2 + float(framePhase) * 0.38196601125);

    float elapsed = u_frame.camPosTime.w;
    float pixelAngle = 2.0 * u_frame.camUpTanHalfFov.w / float(max(1u, u_frame.tileGridParams.y));
    vec3 sunDir = u_frame.sunDirIntensity.xyz;
    float cosTheta = dot(rd, sunDir);
    float phase = mix(hgPhase(cosTheta, 0.68), hgPhase(cosTheta, -0.25), 0.22);
    vec3 sunRad = u_frame.sunColorExt.rgb * u_frame.sunDirIntensity.w;
    vec3 ambRad = u_frame.ambientColorFog.rgb;
    float extScale = u_frame.sunColorExt.w;

    vec3 L = vec3(0.0);
    float T = 1.0;
    float opacitySum = 0.0;
    float depthNumSum = 0.0;
    uint nextIdx = 0u;
    uint activeMask = 0u;
    int steps = 0;
    int iter = 0;
    int maxSteps = clamp(int(u_frame.qualityParams.x), 1, 64);
    int maxIter = clamp(max(int(u_frame.qualityParams.y), maxSteps * 2), 1, 96);
    float stepScale = 10.0 / max(float(maxSteps), 1.0);
    int stepCap = min(64, maxSteps + 4);
    int iterCap = min(96, maxIter + 6);
    float lastSmokeSelfT = 1.0;
    bool hasSmokeSelfT = false;

    // Camera-space logarithmic ray lattice: finer mid/far resolution while scaling cleanly by preset.
    float aLat = 0.0075 * stepScale;
    float bLat = 0.30 * stepScale;
    float rateLat = aLat / bLat;
    float invRate = bLat / aLat;
    float expA = exp(aLat);
    float ds0 = invRate * (expA - 1.0);
    int kCell = max(0, int(floor(log(1.0 + rateLat * hitT0[0]) / aLat)));
    float cellLo = invRate * (exp(aLat * float(kCell)) - 1.0);

    while ((nextIdx < hitCount || activeMask != 0u) && cellLo < tEndMax && T >= 0.04 && steps < stepCap && iter < iterCap) {
        if (activeMask == 0u) {
            float minNext = hitT0[nextIdx];
            if (minNext >= tEndMax) {
                break;
            }
            int kJump = max(kCell, int(floor(log(1.0 + rateLat * minNext) / aLat)));
            if (kJump > kCell) {
                kCell = kJump;
                cellLo = invRate * (exp(aLat * float(kCell)) - 1.0);
            }
        }

        float cellHi = cellLo * expA + ds0;
        if (cellLo >= tEndMax) {
            break;
        }
        float dsCell = cellHi - cellLo;

        // Monotonic sweep-line admission against [cellLo, cellHi]
        while (nextIdx < hitCount) {
            float b0 = hitT0[nextIdx];
            if (b0 > cellHi) {
                break;
            }
            if (hitT1[nextIdx] >= cellLo) {
                activeMask |= (1u << nextIdx);
            }
            nextIdx++;
        }

        // Retire emitters exited before cellLo
        uint amCheck = activeMask;
        while (amCheck != 0u) {
            int bit = findLSB(amCheck);
            amCheck &= amCheck - 1u;
            if (hitT1[bit] < cellLo) {
                activeMask &= ~(1u << uint(bit));
            }
        }

        if (activeMask == 0u) {
            kCell++;
            cellLo = cellHi;
            continue;
        }

        float loEff = max(cellLo, 0.55);
        float hiEff = min(cellHi, tEndMax);
        float dsStep = hiEff - loEff;
        if (dsStep <= 1e-4) {
            kCell++;
            cellLo = cellHi;
            iter++;
            continue;
        }

        float tEval = min(mix(loEff, hiEff, 0.5 + (jitter - 0.5) * 0.50), tEndMax - 1e-4);

        // Near-camera fade (0.55..2.2m) so close-up weapon plumes and backblasts stay crisp instead of vanishing inside 2..8.5m
        if (tEval >= 0.55) {
            float nearFade = smoothstep(0.55, 2.2, tEval);
            float emitNearFade = smoothstep(0.65, 2.6, tEval);
            if (nearFade > 0.001) {
                vec3 worldPos = ro + rd * tEval;
                bool hasFlow = false;
                vec4 flowSample = vec4(0.0);
                float shock = 0.0;
                vec3 stepCurl = vec3(0.0);
                vec3 stepMixwell = vec3(0.0);
                float coneWidth = max(tEval * pixelAngle, dsCell * 0.16);

                float rhoSum = 0.0;
                float maxSingleRho = 0.0;
                vec3 albedoSum = vec3(0.0);
                vec3 radialSum = vec3(0.0);
                float tempSum = 0.0;
                float noiseSum = 0.0;
                float plasmaSum = 0.0;

                uint rIds[4] = uint[4](0u, 0u, 0u, 0u);
                float rMaxRho[4] = float[4](0.0, 0.0, 0.0, 0.0);
                vec3 rAlb[4];
                vec3 rRad[4];
                float rTemp[4];
                float rNoise[4];
                float rPlasma[4];
                uint rCount = 0u;

                uint am = activeMask;
                while (am != 0u) {
                    int hitSlot = findLSB(am);
                    am &= am - 1u;
                    uint k = hitPack[hitSlot] & 0x1Fu;
                    VolumetricEmitter em = sEmitters[k];

                    uint flags = floatBitsToUint(em.params.w);
                    uint emType = flags & 0xFu;
                    float ageNorm = float((flags >> 4u) & 0xFFu) / 255.0;
                    float seed = float((flags >> 12u) & 0xFFu) * 0.371;
                    uint ribbonId = (flags >> 20u) & 0x3Fu;

                    float rA = em.posRadius.w;
                    float rB = em.params.y;
                    float radAvg = max(0.35, 0.5 * (rA + rB));

                    vec3 A = em.posRadius.xyz;
                    vec3 B = em.endRadiusTemp.xyz;
                    vec3 ab = B - A;
                    float ab2 = dot(ab, ab);

                    // Conservative squared-distance guard BEFORE sampling 3D flow texture or Tri3D curl
                    float preSegT = ab2 > 1e-5 ? clamp(dot(worldPos - A, ab) / ab2, 0.0, 1.0) : 0.0;
                    float preRad = mix(rA, rB, preSegT);
                    vec3 preDelta = worldPos - (A + ab * preSegT);
                    float rGuard = 1.02 * preRad + 0.18 * radAvg;
                    float preLen2 = dot(preDelta, preDelta);
                    if (preLen2 > rGuard * rGuard) {
                        continue;
                    }

                    if (!hasFlow) {
                        vec3 flowUv = (worldPos - u_frame.flowOriginVoxel.xyz) * u_frame.flowInvExtentDt.xyz;
                        flowSample = (all(greaterThanEqual(flowUv, vec3(0.0))) && all(lessThanEqual(flowUv, vec3(1.0))))
                            ? textureLod(u_flowField, flowUv, 0.0)
                            : vec4(0.0);
                        shock = clamp(flowSample.a, 0.0, 1.5);
                        float curlScale = clamp(radAvg * 2.4, 2.5, 11.0);
                        float curlW = coneWidth * (1.7 / curlScale);
                        float curlLod = exp(-4.934802 * curlW * curlW);
                        stepCurl = (curlLod < 0.06)
                            ? vec3(0.0)
                            : aetheriaFlow(worldPos - flowSample.rgb * 0.20, curlScale, 0.09, elapsed) * curlLod;
                        stepMixwell = tileVortexCount > 0u
                            ? evalMixwellVortices(worldPos - flowSample.rgb * 0.35, tileVortexCount)
                            : vec3(0.0);
                        hasFlow = true;
                    }

                    // Uncuffed 3D flow advection + wind/buoyancy shear + Mixwell analytical RDF + Gabor-attenuated Tri3D curl.
                    // For pinned ribbons, anchor the live head segment (ageNorm == 0) squarely on the pod/rocket axis:
                    // ambient wind drift and 11m macro-curl only ramp in downstream as frozen tail segments age (ageNorm > 0.08),
                    // preserving C0 continuity across the head->tail joint while keeping zero lateral shift over the hull.
                    float advectRamp = (ribbonId != 0u) ? smoothstep(0.08, 0.68, ageNorm) : 1.0;
                    vec3 flowOffset = flowSample.rgb * ((ribbonId != 0u) ? (0.68 * advectRamp) : (0.28 + 0.45 * ageNorm));
                    float advSegT = ab2 > 1e-5 ? clamp(dot((worldPos - flowOffset) - A, ab) / ab2, 0.0, 1.0) : 0.0;
                    if (ribbonId != 0u) {
                        flowOffset += vec3(flowSample.r, 0.0, flowSample.b) * (0.32 * advectRamp * advSegT);
                    } else {
                        flowOffset += vec3(flowSample.r, 0.0, flowSample.b) * (0.32 * advSegT * (0.35 + ageNorm));
                    }
                    float fOffLen = length(flowOffset);
                    if (fOffLen > 0.45 * radAvg) {
                        flowOffset *= (0.45 * radAvg) / fOffLen;
                    }
                    vec3 advectedPos = worldPos - flowOffset;

                    float curlAmt = (ribbonId != 0u)
                        ? mix(0.015, 0.24, smoothstep(0.06, 0.70, ageNorm))
                        : mix(0.18, 0.34, clamp(ageNorm * 1.1 + advSegT * 0.45, 0.0, 1.0));
                    float mixAmt = (ribbonId != 0u)
                        ? smoothstep(0.05, 0.45, ageNorm)
                        : 1.0;
                    vec3 evalPos = advectedPos + stepMixwell * mixAmt + stepCurl * (curlAmt * radAvg);

                    float segT = ab2 > 1e-5 ? clamp(dot(evalPos - A, ab) / ab2, 0.0, 1.0) : 0.0;
                    vec3 closest = A + ab * segT;
                    float rad = mix(rA, rB, segT);
                    vec3 radialVec = evalPos - closest;
                    float distNorm = length(radialVec) / max(0.15, rad);

                    // Treat emitter radius strictly as a conservative bounding volume (falloff hits 0 inside r < 1.0)
                    if (distNorm < 0.94) {
                        float env = 1.0 - smoothstep(0.02, 0.93, distNorm);
                        env = env * (1.15 - 0.15 * env);

                        // Continuous fixed world-space frequency for pinned ribbons prevents stretch/seams across joints;
                        // smaller discrete puffs use higher relative frequency so spherical radii break up into organic wisps.
                        float invNoiseScale = (ribbonId != 0u)
                            ? 0.40
                            : clamp(0.48 / max(1.0, rad * 0.78), 0.12, 0.52);
                        vec3 nCoord = evalPos * invNoiseScale + vec3(seed);
                        float n1 = triNoise3dLod(nCoord, elapsed * 0.32, invNoiseScale, coneWidth);
                        float s2 = invNoiseScale * 3.4;
                        float wFN2 = coneWidth * (s2 * 1.4);
                        float gN2 = exp(-4.934802 * wFN2 * wFN2);
                        float n2 = (gN2 < 0.04) ? 0.1984 : triNoise3dLod(nCoord * 3.4, elapsed * 0.50, s2, coneWidth);

                        // Strictly INWARD 3D turbulent curl erosion (never pushes density out to a bounding capsule wall)
                        float turbRaw = clamp((n1 + 0.36 * n2 - 0.07) * 1.75, 0.0, 1.0);
                        float softness = clamp(em.tintSoftness.a, 0.18, 0.75);
                        float edgeErodeAmp = (ribbonId != 0u)
                            ? mix(0.30, 0.58, softness) * (1.0 - 0.65 * env)
                            : mix(0.38, 0.72, softness) * (1.0 - 0.62 * env);
                        float eroded = clamp((env - turbRaw * edgeErodeAmp) / max(0.34, 1.0 - edgeErodeAmp * 0.65), 0.0, 1.0);

                        if (eroded > 1e-4) {
                            float guardFade = 1.0 - smoothstep(0.80 * rGuard, 0.98 * rGuard, sqrt(preLen2));
                            float profile = eroded * guardFade;

                            vec2 endDensTemp = (ribbonId != 0u)
                                ? unpackHalf2x16(floatBitsToUint(em.params.z))
                                : vec2(em.params.x, em.endRadiusTemp.w);
                            float emDens = mix(em.params.x, endDensTemp.x, segT);
                            float emTemp = mix(em.endRadiusTemp.w, endDensTemp.y, segT);

                            float rho_k = profile * emDens * nearFade;

                            // Gentle shock-front compression without punching a hollow donut hole at the base
                            rho_k *= clamp(1.0 - shock * 0.20, 0.62, 1.0) * (1.0 + 0.28 * smoothstep(0.25, 0.9, shock));

                            if (rho_k > 1e-4) {
                                vec3 radN = safeNorm(radialVec + vec3(0.0, 0.28 * rad, 0.0));
                                float coreRadial = (emType == 2u)
                                    ? pow(clamp(eroded, 0.0, 1.0), 0.85)
                                    : pow(clamp(eroded, 0.0, 1.0), 1.35) * clamp(1.0 - distNorm, 0.0, 1.0);
                                float localTemp = max(emTemp * coreRadial, shock * 0.22);
                                float localNoise = clamp((n1 - 0.45 * n2) * 2.5 + 0.25, 0.0, 1.0);
                                float localPlasma = (emType == 3u || emType == 4u) ? 1.0 : 0.0;

                                bool mergedIntoRibbon = false;
                                if (ribbonId != 0u) {
                                    for (uint rb = 0u; rb < rCount; rb++) {
                                        if (rIds[rb] == ribbonId) {
                                            // Same-ribbon smooth-max: zero 2x joint bulge where seg[i].End == seg[i+1].Start
                                            float prevR = rMaxRho[rb];
                                            float kSm = 0.05;
                                            float hSm = max(kSm - abs(prevR - rho_k), 0.0) / kSm;
                                            float wNew = rho_k / max(prevR + rho_k, 1e-5);
                                            rMaxRho[rb] = max(prevR, rho_k) + 0.25 * hSm * hSm * kSm;
                                            rAlb[rb] = mix(rAlb[rb], em.tintSoftness.rgb, wNew);
                                            rRad[rb] = mix(rRad[rb], radN, wNew);
                                            rTemp[rb] = mix(rTemp[rb], localTemp, wNew);
                                            rNoise[rb] = mix(rNoise[rb], localNoise, wNew);
                                            rPlasma[rb] = mix(rPlasma[rb], localPlasma, wNew);
                                            mergedIntoRibbon = true;
                                            break;
                                        }
                                    }
                                    if (!mergedIntoRibbon && rCount < 4u) {
                                        rIds[rCount] = ribbonId;
                                        rMaxRho[rCount] = rho_k;
                                        rAlb[rCount] = em.tintSoftness.rgb;
                                        rRad[rCount] = radN;
                                        rTemp[rCount] = localTemp;
                                        rNoise[rCount] = localNoise;
                                        rPlasma[rCount] = localPlasma;
                                        rCount++;
                                        mergedIntoRibbon = true;
                                    }
                                }

                                if (!mergedIntoRibbon) {
                                    rhoSum += rho_k;
                                    maxSingleRho = max(maxSingleRho, rho_k);
                                    albedoSum += em.tintSoftness.rgb * rho_k;
                                    radialSum += radN * rho_k;
                                    tempSum += localTemp * rho_k;
                                    noiseSum += localNoise * rho_k;
                                    plasmaSum += localPlasma * rho_k;
                                }
                            }
                        }
                    }
                }

                for (uint rb = 0u; rb < rCount; rb++) {
                    float rr = rMaxRho[rb];
                    rhoSum += rr;
                    maxSingleRho = max(maxSingleRho, rr);
                    albedoSum += rAlb[rb] * rr;
                    radialSum += rRad[rb] * rr;
                    tempSum += rTemp[rb] * rr;
                    noiseSum += rNoise[rb] * rr;
                    plasmaSum += rPlasma[rb] * rr;
                }

                if (rhoSum > 0.002) {
                    // Smooth-union overlapping distinct puffs/ribbons before scattering & extinction
                    float overlapExcess = max(0.0, rhoSum - maxSingleRho);
                    float rawDens = maxSingleRho + overlapExcess / (1.0 + 0.35 * overlapExcess);
                    float coreTemp = tempSum / rhoSum;
                    float stepNoise = noiseSum / rhoSum;
                    vec3 albedo = albedoSum / rhoSum;
                    vec3 localUpOrRadial = safeNorm(radialSum);

                    // Layer 1 & 2: Aetheria inverse-density charcoal soot contour + Beer-Powder sunlit wisps
                    float sootContour = 1.0 / (1.0 + 3.8 * rawDens);
                    float sunAlignment = clamp(dot(localUpOrRadial, sunDir), -1.0, 1.0);
                    float rimBias = max(0.0, sunAlignment);
                    float wrapLit = clamp(sunAlignment * 0.5 + 0.5, 0.0, 1.0);
                    float rimFactor = 1.0 + 0.68 * smoothstep(0.25, 0.72, sootContour);
                    vec3 sunlitEdgeTint = mix(albedo, albedo * 1.38 + vec3(0.050, 0.044, 0.038), sootContour * smoothstep(0.08, 0.76, rimBias + phase));
                    float vaporEdgeFade = smoothstep(0.0, 0.07, rawDens);
                    vec3 skyBounce = (0.35 + 0.65 * max(0.0, localUpOrRadial.y)) * 0.14 * ambRad;
                    float smokeSelfT = 1.0;
                    if (rawDens > 0.015) {
                        lastSmokeSelfT = evalMboitTransmittance(worldPos);
                        hasSmokeSelfT = true;
                        smokeSelfT = lastSmokeSelfT;
                    }
                    float selfShadow = mix(0.30, 1.0, smokeSelfT);
                    // Active combat flash lights internally illuminate surrounding smoke and dust puffs
                    vec3 flashIrrad = vec3(0.0);
                    for (int fi = 0; fi < 4; fi++) {
                        vec4 pr = u_flash.lights[fi * 2];
                        vec4 ce = u_flash.lights[fi * 2 + 1];
                        if (pr.w > 0.1 && ce.w > 0.01) {
                            vec3 toL = pr.xyz - worldPos;
                            float d2 = dot(toL, toL);
                            float r2 = pr.w * pr.w;
                            if (d2 < r2) {
                                float d = sqrt(max(d2, 0.04));
                                vec3 lDir = toL / d;
                                float att = max(0.0, 1.0 - d / pr.w);
                                att = att * att;
                                float invDist = 1.0 / (1.0 + d2 * 0.16);
                                float nDotL = clamp(dot(localUpOrRadial, lDir) * 0.5 + 0.5, 0.0, 1.0);
                                float fPhase = mix(hgPhase(dot(rd, lDir), 0.52), 0.25, 0.35);
                                flashIrrad += ce.rgb * (ce.w * att * invDist * (0.48 + 0.52 * nDotL + fPhase * 1.35));
                            }
                        }
                    }
                    float sigmaT = rawDens * extScale;
                    float stepTrans = exp(-sigmaT * dsStep);
                    float beerPowder = 1.0 - 0.55 * exp(-sigmaT * max(dsStep, 0.25) * 3.2);
                    float powderLift = mix(1.0, beerPowder * 1.38, 0.48);
                    vec3 scatterLum = sunlitEdgeTint * (sootContour * vaporEdgeFade * rimFactor)
                                    * (sunRad * selfShadow * ((rimBias * 0.82 + wrapLit * 0.18) + phase * 2.55) * powderLift
                                       + skyBounce
                                       + flashIrrad * mix(0.55, 1.0, smokeSelfT) * 1.15);

                    // Layer 3: Sharp turbulent core-only combustion peeking through dark cracked soot fissures
                    vec3 plasmaEmit = vec3(0.0);
                    float crackMask = smoothstep(0.28, 0.72, stepNoise);
                    float crackBlend = mix(crackMask, 1.0, smoothstep(1.35, 1.95, coreTemp));
                    float coreSignal = coreTemp * (0.58 + 0.58 * stepNoise) * crackBlend;
                    float coreGate = smoothstep(0.56, 1.18, coreSignal);
                    if (coreGate > 0.001) {
                        float coreGlow = pow(clamp(rawDens, 0.0, 1.35), 1.85) * coreGate;
                        vec3 bb = blackbodyRamp(coreTemp * (0.78 + 0.30 * crackMask));
                        float plasmaMix = plasmaSum / rhoSum;
                        if (plasmaMix > 0.01) {
                            bb = mix(bb, albedo * (1.35 + 1.85 * coreTemp), 0.78 * plasmaMix);
                        }
                        plasmaEmit = bb * (coreGlow * 2.95) * emitNearFade;
                    }

                    // CloudShader.shader:96-97: do NOT multiply scatterLum by sigmaT before dividing by sigmaT
                    float integDivExt = sigmaT > 1e-4 ? (1.0 - stepTrans) / sigmaT : dsStep;
                    vec3 stepLight = (scatterLum + plasmaEmit) * integDivExt;
                    float stepAlpha = T * (1.0 - stepTrans);
                    opacitySum += stepAlpha;
                    depthNumSum += stepAlpha * tEval;
                    L += T * stepLight;
                    T *= stepTrans;
                    if (rawDens > 0.012) {
                        steps++;
                    }
                    if (T < 0.03) {
                        T = 0.0;
                        break;
                    }
                }
            }
        }

        kCell++;
        cellLo = cellHi;
        iter++;
    }

    float volDepth = opacitySum > 1e-4 ? (depthNumSum / opacitySum) : 0.0;
    imageStore(u_halfVol, px, vec4(min(L, vec3(24.0)), clamp(T, 0.0, 1.0)));
    imageStore(u_halfVolDepth, px, vec4(volDepth, 0.0, 0.0, 0.0));
}
