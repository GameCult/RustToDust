#version 450

layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

struct GpuClodCluster {
    vec4 sphere;        // xyz = local center, w = local radius
    vec4 parentSphere;  // xyz = local parentCenter, w = local parentRadius
    vec4 errors;        // x = error, y = parentError (1e35 for root), z = isRoot, w = lodLevel
    uvec4 meta;         // x = pageId, y = pageDataOffsetTexels, z = triCount, w = matId | (vertCount << 8) | (clodFlags << 16)
    uvec4 dagGroups;    // x = parentGroupIdx, y = ownGroupIdx, z = pad0, w = pad1
};

struct GpuFoliageTree {
    vec4 posScale;      // xyz = worldPos, w = uniformScale
    vec4 yawMeta;       // x = yawRad, y = tint01, z = windPhase, w = float(archetypeIdx)
};

struct GpuFoliageArchetype {
    uvec4 slices;       // x = rootOffset, y = rootCount, z = clusterOffset, w = clusterCount
    vec4 boundsErr;     // x = canonCenterY, y = canonRadius, z = maxRootError, w = lod0Tris
};

layout(push_constant) uniform PushConstants {
    uint u_mode; // 1 = evaluate near-tree DAG cut, 2 = clamp mainCmd[1] & shadowCmd[1]
    uint _pad0;
    uint _pad1;
    uint _pad2;
} pc;

layout(set = 0, binding = 0, std140) uniform FoliageCullUbo {
    vec4 frustumPlanes[6];
    vec4 camPosAndNear;    // xyz = camPos, w = nearPlaneM
    vec4 lodParams;        // x = pxPerMeterAtUnitDist, y = mainErrorBudgetPx, z = shadowErrorBudgetPx, w = shadowMaxDistM
    uvec4 counts;          // x = treeCount, y = maxMainInstances (196_608), z = maxShadowInstances (65_536), w = maxNearTrees (8_192)
    uvec4 stageBParams;    // x = maxArchetypeChunks, y = pageCount, z = groupCount, w = archetypeCount
} u_cull;

layout(set = 0, binding = 1, std430) readonly buffer TreeBuf {
    GpuFoliageTree trees[];
} b_trees;

layout(set = 0, binding = 2, std430) readonly buffer ArchetypeBuf {
    GpuFoliageArchetype archetypes[];
} b_archetypes;

layout(set = 0, binding = 3, std430) readonly buffer ClusterDescBuf {
    GpuClodCluster clusters[];
} b_clusters;

layout(set = 0, binding = 4, std430) readonly buffer PageResidentBuf {
    uint slots[];
} b_pageResident;

layout(set = 0, binding = 5, std430) readonly buffer GroupResidentBuf {
    uint bits[];
} b_groupResident;

layout(set = 0, binding = 6, std430) readonly buffer TreeStateBuf {
    uint words[];
} b_treeState;

layout(set = 0, binding = 7, std430) buffer MainCmdBuf {
    uint mainCmd[];
} b_mainCmd;

layout(set = 0, binding = 8, std430) writeonly buffer MainInstBuf {
    vec4 mainInst[];
} b_mainInst;

layout(set = 0, binding = 9, std430) buffer ShadowCmdBuf {
    uint shadowCmd[];
} b_shadowCmd;

layout(set = 0, binding = 10, std430) writeonly buffer ShadowInstBuf {
    vec4 shadowInst[];
} b_shadowInst;

layout(set = 0, binding = 11, std430) readonly buffer NearWorklistBuf {
    uint nearCount;
    uint _pad0;
    uvec2 items[];
} b_near;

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
    if (gIdx == 0xFFFFFFFFu || gIdx >= u_cull.stageBParams.z) {
        return false;
    }
    return ((b_groupResident.bits[gIdx >> 5u] >> (gIdx & 31u)) & 1u) != 0u;
}

vec3 transformTreePoint(vec3 lp, vec3 pos, float scale, float cy, float sy) {
    return pos + vec3(lp.x * cy + lp.z * sy, lp.y, -lp.x * sy + lp.z * cy) * scale;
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

bool evalResidentDagCutScaled(
    GpuClodCluster c,
    vec3 worldCenter,
    float worldRadius,
    vec3 worldParentCenter,
    float worldParentRadius,
    float scale,
    vec3 camPos,
    float pxPerM,
    float nearM,
    float budgetPx
) {
    if (c.errors.z <= 0.5) {
        if (!groupCanRefine(c.dagGroups.x)) {
            return false;
        }
        float parentErr = projectErrorPx(worldParentCenter, worldParentRadius, c.errors.y * scale, camPos, pxPerM, nearM);
        if (parentErr <= budgetPx) {
            return false;
        }
    }

    float ownErr = projectErrorPx(worldCenter, worldRadius, c.errors.x * scale, camPos, pxPerM, nearM);
    bool wantsRefine = (ownErr > budgetPx) && (c.dagGroups.y != 0xFFFFFFFFu);
    if (!wantsRefine) {
        return true;
    }
    if (groupCanRefine(c.dagGroups.y)) {
        return false;
    }
    return true;
}

void writeMainInst(uint slot, vec3 pos, float scale, float cyS, float syS, vec4 col, uvec4 meta) {
    uint base = slot * 5u;
    b_mainInst.mainInst[base + 0u] = vec4( cyS, 0.0,  syS, pos.x);
    b_mainInst.mainInst[base + 1u] = vec4( 0.0, scale, 0.0, pos.y);
    b_mainInst.mainInst[base + 2u] = vec4(-syS, 0.0,  cyS, pos.z);
    b_mainInst.mainInst[base + 3u] = col;
    b_mainInst.mainInst[base + 4u] = vec4(float(meta.x), float(meta.y), float(meta.z), float(meta.w));
}

void writeShadowInst(uint slot, vec3 pos, float scale, float cyS, float syS, vec4 col, uvec4 meta) {
    uint base = slot * 5u;
    b_shadowInst.shadowInst[base + 0u] = vec4( cyS, 0.0,  syS, pos.x);
    b_shadowInst.shadowInst[base + 1u] = vec4( 0.0, scale, 0.0, pos.y);
    b_shadowInst.shadowInst[base + 2u] = vec4(-syS, 0.0,  cyS, pos.z);
    b_shadowInst.shadowInst[base + 3u] = col;
    b_shadowInst.shadowInst[base + 4u] = vec4(float(meta.x), float(meta.y), float(meta.z), float(meta.w));
}

void main() {
    if (pc.u_mode == 2u) {
        if (gl_GlobalInvocationID.x == 0u && gl_GlobalInvocationID.y == 0u) {
            b_mainCmd.mainCmd[1] = min(b_mainCmd.mainCmd[1], u_cull.counts.y);
            b_shadowCmd.shadowCmd[1] = min(b_shadowCmd.shadowCmd[1], u_cull.counts.z);
        }
        return;
    }

    uint workIdx = gl_WorkGroupID.x;
    if (workIdx >= u_cull.counts.w || workIdx >= b_near.nearCount) {
        return;
    }

    uvec2 work = b_near.items[workIdx];
    uint treeIdx = work.x;
    uint queueMask = work.y;
    if (treeIdx >= u_cull.counts.x) {
        return;
    }

    GpuFoliageTree t = b_trees.trees[treeIdx];
    uint archIdx = min(uint(t.yawMeta.w + 0.5), u_cull.stageBParams.w - 1u);
    GpuFoliageArchetype arch = b_archetypes.archetypes[archIdx];

    uint localClusterIdx = gl_WorkGroupID.y * 64u + gl_LocalInvocationID.x;
    uint totalArchClusters = arch.slices.y + arch.slices.w;
    if (localClusterIdx >= totalArchClusters) {
        return;
    }

    uint clusterIdx = (localClusterIdx < arch.slices.y)
        ? (arch.slices.x + localClusterIdx)
        : (arch.slices.z + (localClusterIdx - arch.slices.y));

    GpuClodCluster c = b_clusters.clusters[clusterIdx];
    uint pageId = c.meta.x;
    uint atlasSlot = (pageId < u_cull.stageBParams.y) ? b_pageResident.slots[pageId] : 0xFFFFFFFFu;
    if (atlasSlot == 0xFFFFFFFFu) {
        return;
    }

    vec3 pos = t.posScale.xyz;
    float scale = t.posScale.w;
    float yaw = t.yawMeta.x;
    float cy = cos(yaw);
    float sy = sin(yaw);
    float cyS = cy * scale;
    float syS = sy * scale;

    vec3 worldCenter = transformTreePoint(c.sphere.xyz, pos, scale, cy, sy);
    float worldRadius = c.sphere.w * scale;
    vec3 worldParentCenter = transformTreePoint(c.parentSphere.xyz, pos, scale, cy, sy);
    float worldParentRadius = c.parentSphere.w * scale;

    uint stateWord = b_treeState.words[treeIdx >> 4u];
    uint treeState = (stateWord >> ((treeIdx & 15u) << 1u)) & 3u;
    float charred = (treeState == 1u) ? 1.0 : 0.0;
    vec4 col = vec4(t.yawMeta.y, t.yawMeta.z, charred, scale);

    vec3 camPos = u_cull.camPosAndNear.xyz;
    float nearM = max(0.01, u_cull.camPosAndNear.w);
    float pxPerM = u_cull.lodParams.x;

    if ((queueMask & 1u) != 0u) {
        if (evalResidentDagCutScaled(c, worldCenter, worldRadius, worldParentCenter, worldParentRadius,
                                     scale, camPos, pxPerM, nearM, u_cull.lodParams.y)) {
            if (sphereInFrustum(worldCenter, worldRadius)) {
                uint mSlot = atomicAdd(b_mainCmd.mainCmd[1], 1u);
                if (mSlot < u_cull.counts.y) {
                    writeMainInst(mSlot, pos, scale, cyS, syS, col, uvec4(atlasSlot, c.meta.y, c.meta.z, c.meta.w));
                }
            }
        }
    }

    if ((queueMask & 2u) != 0u) {
        if (evalResidentDagCutScaled(c, worldCenter, worldRadius, worldParentCenter, worldParentRadius,
                                     scale, camPos, pxPerM, nearM, u_cull.lodParams.z)) {
            uint sSlot = atomicAdd(b_shadowCmd.shadowCmd[1], 1u);
            if (sSlot < u_cull.counts.z) {
                writeShadowInst(sSlot, pos, scale, cyS, syS, col, uvec4(atlasSlot, c.meta.y, c.meta.z, c.meta.w));
            }
        }
    }
}
