#version 450

layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

struct GpuClodCluster {
    vec4 sphere;        // xyz = center, w = radius
    vec4 parentSphere;  // xyz = parentCenter, w = parentRadius
    vec4 errors;        // x = error, y = parentError (1e35 for root), z = isRoot (1.0/0.0), w = lodLevel
    uvec4 meta;         // x = pageId, y = pageDataOffsetTexels, z = triCount, w = matId | (vertCount << 8) | (clodFlags << 16)
    uvec4 dagGroups;    // x = parentGroupIdx (0xFFFFFFFF if root), y = ownGroupIdx (0xFFFFFFFF if leaf), z = pad0, w = pad1
};

layout(push_constant) uniform PushConstants {
    uint u_mode; // 0 = reset indirect commands & candidate counter, 1 = cull clusters, 2 = clamp indirect counters
    uint _pad0;
    uint _pad1;
    uint _pad2;
} pc;

layout(set = 0, binding = 0, std140) uniform CullPhase1Ubo {
    mat4 prevViewProj;
    vec4 frustumPlanes[6];
    vec4 camPosAndNear;  // xyz = camPos, w = nearPlaneM
    vec4 lodParams;      // x = pxPerMeterAtUnitDist, y = mainErrorBudgetPx, z = shadowErrorBudgetPx, w = shadowMaxDistM
    uvec4 counts;        // x = clusterCount, y = maxMainInstances, z = maxShadowInstances, w = maxCandidateOccluded
    uvec4 hiZParams;     // x = hasPrevHiZ (0/1), y = hiZWidth, z = hiZHeight, w = hiZMipCount
    vec4 prevCamPos;     // xyz = prevCamPos, w = unused
    uvec4 cacheParams;   // x = pageCount, y = groupCount, z = feedbackGroupOffsetWords, w = feedbackEnabled (0/1)
    vec4 sunDirAndReach; // xyz = normalized sunDir (toward sun), w = shadowCastReachM (0 = disabled)
    vec4 distErrRamp;    // x = startDistM, y = endDistM, z = farBudgetMult, w = enabled (0/1)
} u_cull;

layout(set = 0, binding = 1, std430) readonly buffer ClusterDescBuf {
    GpuClodCluster clusters[];
} b_clusters;

layout(set = 0, binding = 2, std430) buffer MainCmdBuf {
    uint mainCmd[];
} b_mainCmd;

layout(set = 0, binding = 3, std430) writeonly buffer MainInstBuf {
    vec4 mainInst[];
} b_mainInst;

layout(set = 0, binding = 4, std430) buffer ShadowCmdBuf {
    uint shadowCmd[];
} b_shadowCmd;

layout(set = 0, binding = 5, std430) writeonly buffer ShadowInstBuf {
    vec4 shadowInst[];
} b_shadowInst;

layout(set = 0, binding = 6, std430) buffer CandidateBuf {
    uint candCount;
    uint candIndices[];
} b_cand;

layout(set = 0, binding = 7) uniform sampler2D u_prevHiZ;

layout(set = 0, binding = 8, std430) readonly buffer PageResidentBuf {
    uint slots[];
} b_pageResident;

layout(set = 0, binding = 9, std430) readonly buffer GroupResidentBuf {
    uint bits[];
} b_groupResident;

layout(set = 0, binding = 10, std430) buffer FeedbackBuf {
    uint words[];
} b_feedback;

float projectErrorPx(vec3 center, float radius, float err, vec3 camPos, float pxPerM, float nearM) {
    if (err <= 0.0) {
        return 0.0;
    }
    if (err >= 1e30) {
        return 1e35;
    }
    float dist = max(distance(camPos, center) - radius, nearM);
    return (err / dist) * pxPerM;
}

bool groupCanRefine(uint gIdx) {
    if (gIdx == 0xFFFFFFFFu || gIdx >= u_cull.cacheParams.y) {
        return false;
    }
    return ((b_groupResident.bits[gIdx >> 5u] >> (gIdx & 31u)) & 1u) != 0u;
}

float evalDistErrMult(vec3 center, float radius, vec3 camPos) {
    if (u_cull.distErrRamp.w <= 0.5) {
        return 1.0;
    }
    float d = max(0.0, distance(camPos, center) - radius);
    float t = smoothstep(u_cull.distErrRamp.x, u_cull.distErrRamp.y, d);
    return mix(1.0, u_cull.distErrRamp.z, t);
}

// Returns: 0 = skip, 1 = draw (cut satisfied or leaf), 2 = draw (resident-parent fallback; request ownGroupIdx)
uint evalResidentDagCut(GpuClodCluster c, vec3 camPos, float pxPerM, float nearM, float budgetPx, bool applyDistRamp) {
    if (c.errors.z <= 0.5) {
        if (!groupCanRefine(c.dagGroups.x)) {
            return 0u;
        }
        float parentBudget = applyDistRamp ? (budgetPx * evalDistErrMult(c.parentSphere.xyz, c.parentSphere.w, camPos)) : budgetPx;
        float parentErr = projectErrorPx(c.parentSphere.xyz, c.parentSphere.w, c.errors.y, camPos, pxPerM, nearM);
        if (parentErr <= parentBudget) {
            return 0u;
        }
    }

    float ownBudget = applyDistRamp ? (budgetPx * evalDistErrMult(c.sphere.xyz, c.sphere.w, camPos)) : budgetPx;
    float ownErr = projectErrorPx(c.sphere.xyz, c.sphere.w, c.errors.x, camPos, pxPerM, nearM);
    bool wantsRefine = (ownErr > ownBudget) && (c.dagGroups.y != 0xFFFFFFFFu);
    if (!wantsRefine) {
        return 1u;
    }
    if (groupCanRefine(c.dagGroups.y)) {
        return 0u;
    }
    return 2u;
}

bool sphereInFrustum(vec3 center, float radius) {
    for (int i = 0; i < 6; ++i) {
        vec4 p = u_cull.frustumPlanes[i];
        if (dot(p.xyz, center) + p.w < -radius) {
            return false;
        }
    }
    return true;
}

// Sun-extruded capsule frustum test: keeps behind-camera up-sun casters whose shadow falls into the view frustum.
bool shadowVolumeInFrustum(vec3 center, float radius, vec3 sunDir, float castReachM) {
    if (castReachM <= 0.0) {
        return true;
    }
    vec3 p1 = center - sunDir * castReachM;
    for (int i = 0; i < 6; ++i) {
        vec4 p = u_cull.frustumPlanes[i];
        float d0 = dot(p.xyz, center) + p.w;
        float d1 = dot(p.xyz, p1) + p.w;
        if (max(d0, d1) < -radius) {
            return false;
        }
    }
    return true;
}

// Returns true if conservatively occluded by previous-frame Reverse-Z min Hi-Z.
bool isOccludedByPrevHiZ(vec3 center, float radius) {
    if (u_cull.hiZParams.x == 0u) {
        return false;
    }
    float nearM = max(0.01, u_cull.camPosAndNear.w);
    if (distance(u_cull.prevCamPos.xyz, center) <= radius + nearM * 2.0) {
        return false;
    }

    vec3 bMin = center - vec3(radius);
    vec3 bMax = center + vec3(radius);

    vec2 uvMin = vec2(1.0);
    vec2 uvMax = vec2(0.0);
    float maxZ = 0.0;

    for (int i = 0; i < 8; ++i) {
        vec3 corner = vec3(
            ((i & 1) != 0) ? bMax.x : bMin.x,
            ((i & 2) != 0) ? bMax.y : bMin.y,
            ((i & 4) != 0) ? bMax.z : bMin.z
        );
        vec4 clip = u_cull.prevViewProj * vec4(corner, 1.0);
        if (clip.w <= 1e-4) {
            return false;
        }
        vec3 ndc = clip.xyz / clip.w;
        vec2 uv = ndc.xy * 0.5 + 0.5;
        uvMin = min(uvMin, uv);
        uvMax = max(uvMax, uv);
        maxZ = max(maxZ, ndc.z);
    }

    // If completely outside previous viewport, do NOT mark occluded (treat as disoccluded/visible).
    if (uvMax.x < 0.0 || uvMax.y < 0.0 || uvMin.x > 1.0 || uvMin.y > 1.0) {
        return false;
    }

    uvMin = clamp(uvMin, vec2(0.0), vec2(1.0));
    uvMax = clamp(uvMax, vec2(0.0), vec2(1.0));

    vec2 hiZSize = vec2(float(u_cull.hiZParams.y), float(u_cull.hiZParams.z));
    vec2 rectPx = (uvMax - uvMin) * hiZSize;
    float maxDim = max(rectPx.x, rectPx.y);
    float mipF = (maxDim > 1.0) ? ceil(log2(maxDim)) : 0.0;
    int maxMip = max(0, int(u_cull.hiZParams.w) - 1);
    float mip = clamp(mipF, 0.0, float(maxMip));

    float d00 = textureLod(u_prevHiZ, vec2(uvMin.x, uvMin.y), mip).r;
    float d10 = textureLod(u_prevHiZ, vec2(uvMax.x, uvMin.y), mip).r;
    float d01 = textureLod(u_prevHiZ, vec2(uvMin.x, uvMax.y), mip).r;
    float d11 = textureLod(u_prevHiZ, vec2(uvMax.x, uvMax.y), mip).r;
    float minDepth = min(min(d00, d10), min(d01, d11));

    // Reverse-Z: larger Z is closer. Occluded if closest AABB corner is strictly farther than farthest Hi-Z depth.
    return maxZ < minDepth;
}

void writeMainInstance(uint slot, uvec4 meta) {
    uint base = slot * 4u;
    b_mainInst.mainInst[base + 0u] = vec4(1.0, 0.0, 0.0, 0.0);
    b_mainInst.mainInst[base + 1u] = vec4(0.0, 1.0, 0.0, 0.0);
    b_mainInst.mainInst[base + 2u] = vec4(0.0, 0.0, 1.0, 0.0);
    b_mainInst.mainInst[base + 3u] = vec4(float(meta.x), float(meta.y), float(meta.z), float(meta.w));
}

void writeShadowInstance(uint slot, uvec4 meta) {
    uint base = slot * 4u;
    b_shadowInst.shadowInst[base + 0u] = vec4(1.0, 0.0, 0.0, 0.0);
    b_shadowInst.shadowInst[base + 1u] = vec4(0.0, 1.0, 0.0, 0.0);
    b_shadowInst.shadowInst[base + 2u] = vec4(0.0, 0.0, 1.0, 0.0);
    b_shadowInst.shadowInst[base + 3u] = vec4(float(meta.x), float(meta.y), float(meta.z), float(meta.w));
}

void main() {
    uint idx = gl_GlobalInvocationID.x;
    if (pc.u_mode == 0u) {
        if (idx == 0u) {
            // Preserve vertexCount = 372u (124 tris * 3), reset instanceCount to 0.
            b_mainCmd.mainCmd[0] = 372u;
            b_mainCmd.mainCmd[1] = 0u;
            b_mainCmd.mainCmd[2] = 0u;
            b_mainCmd.mainCmd[3] = 0u;
            b_mainCmd.mainCmd[4] = 0u;

            b_shadowCmd.shadowCmd[0] = 372u;
            b_shadowCmd.shadowCmd[1] = 0u;
            b_shadowCmd.shadowCmd[2] = 0u;
            b_shadowCmd.shadowCmd[3] = 0u;
            b_shadowCmd.shadowCmd[4] = 0u;

            b_cand.candCount = 0u;
        }
        return;
    }

    if (pc.u_mode == 2u) {
        if (idx == 0u) {
            b_mainCmd.mainCmd[1] = min(b_mainCmd.mainCmd[1], u_cull.counts.y);
            b_shadowCmd.shadowCmd[1] = min(b_shadowCmd.shadowCmd[1], u_cull.counts.z);
            b_cand.candCount = min(b_cand.candCount, u_cull.counts.w);
        }
        return;
    }

    if (idx >= u_cull.counts.x) {
        return;
    }

    GpuClodCluster c = b_clusters.clusters[idx];
    vec3 camPos = u_cull.camPosAndNear.xyz;
    float nearM = max(0.01, u_cull.camPosAndNear.w);
    float pxPerM = u_cull.lodParams.x;

    // 1. Main view Phase 1 (resident DAG cut + frustum + previous-frame Hi-Z)
    uint mainRes = evalResidentDagCut(c, camPos, pxPerM, nearM, u_cull.lodParams.y, true);
    if (mainRes != 0u) {
        if (sphereInFrustum(c.sphere.xyz, c.sphere.w)) {
            uint pageId = c.meta.x;
            uint atlasSlot = (pageId < u_cull.cacheParams.x) ? b_pageResident.slots[pageId] : 0xFFFFFFFFu;
            if (atlasSlot != 0xFFFFFFFFu) {
                if (u_cull.cacheParams.w != 0u) {
                    atomicOr(b_feedback.words[pageId >> 5u], 1u << (pageId & 31u));
                    if (mainRes == 2u && c.dagGroups.y < u_cull.cacheParams.y) {
                        atomicOr(b_feedback.words[u_cull.cacheParams.z + (c.dagGroups.y >> 5u)], 1u << (c.dagGroups.y & 31u));
                    }
                }
                if (isOccludedByPrevHiZ(c.sphere.xyz, c.sphere.w)) {
                    uint cSlot = atomicAdd(b_cand.candCount, 1u);
                    if (cSlot < u_cull.counts.w) {
                        b_cand.candIndices[cSlot] = idx;
                    }
                } else {
                    uint mSlot = atomicAdd(b_mainCmd.mainCmd[1], 1u);
                    if (mSlot < u_cull.counts.y) {
                        writeMainInstance(mSlot, uvec4(atlasSlot, c.meta.y, c.meta.z, c.meta.w));
                    }
                }
            }
        }
    }

    // 2. Directional shadow cascade pass (coarser resident DAG cut + shadow max distance + sun-extruded frustum)
    float shadowDist = distance(camPos, c.sphere.xyz) - c.sphere.w;
    if (shadowDist <= u_cull.lodParams.w &&
        shadowVolumeInFrustum(c.sphere.xyz, c.sphere.w, u_cull.sunDirAndReach.xyz, u_cull.sunDirAndReach.w)) {
        uint shadowRes = evalResidentDagCut(c, camPos, pxPerM, nearM, u_cull.lodParams.z, false);
        if (shadowRes != 0u) {
            uint pageId = c.meta.x;
            uint atlasSlot = (pageId < u_cull.cacheParams.x) ? b_pageResident.slots[pageId] : 0xFFFFFFFFu;
            if (atlasSlot != 0xFFFFFFFFu) {
                if (u_cull.cacheParams.w != 0u) {
                    atomicOr(b_feedback.words[pageId >> 5u], 1u << (pageId & 31u));
                    if (shadowRes == 2u && c.dagGroups.y < u_cull.cacheParams.y) {
                        atomicOr(b_feedback.words[u_cull.cacheParams.z + (c.dagGroups.y >> 5u)], 1u << (c.dagGroups.y & 31u));
                    }
                }
                uint sSlot = atomicAdd(b_shadowCmd.shadowCmd[1], 1u);
                if (sSlot < u_cull.counts.z) {
                    writeShadowInstance(sSlot, uvec4(atlasSlot, c.meta.y, c.meta.z, c.meta.w));
                }
            }
        }
    }
}
