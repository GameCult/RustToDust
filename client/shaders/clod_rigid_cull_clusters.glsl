#version 450

layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

struct GpuClodCluster {
    vec4 sphere;        // xyz = local center, w = local radius
    vec4 parentSphere;  // xyz = local parentCenter, w = local parentRadius
    vec4 errors;        // x = error, y = parentError (1e35 for root), z = isRoot, w = lodLevel
    uvec4 meta;         // x = pageId, y = pageDataOffsetTexels, z = triCount, w = matId | (vertCount << 8) | (clodFlags << 16)
    uvec4 dagGroups;    // x = parentGroupIdx, y = ownGroupIdx, z = pad0, w = pad1
};

struct GpuRigidSectionInstance {
    vec4 currRow0;      // (m00, m01, m02, tx)
    vec4 currRow1;      // (m10, m11, m12, ty)
    vec4 currRow2;      // (m20, m21, m22, tz)
    vec4 prevRow0;      // (pm00, pm01, pm02, ptx)
    vec4 prevRow1;      // (pm10, pm11, pm12, pty)
    vec4 prevRow2;      // (pm20, pm21, pm22, ptz)
    vec4 customData;    // linear color tint / custom payload
    uvec4 meta;         // x = archIdx, y = sectionId, z = flags, w = reserved
};

struct GpuRigidArchetype {
    uvec4 slices;       // x = rootOffset, y = rootCount, z = clusterOffset, w = clusterCount
    vec4 centerRadius;  // xyz = canonCenter, w = canonRadius
    uvec4 horizonMeta;  // x = horizonClusterIdx (0xFFFFFFFF if none), y = horizonTriCount, z = lod0Tris, w = floatBitsToUint(maxRootError)
};

layout(push_constant) uniform PushConstants {
    uint u_mode; // 1 = evaluate near rigid section DAG cut, 2 = clamp mainCmd[1] & shadowCmd[1]
    uint _pad0;
    uint _pad1;
    uint _pad2;
} pc;

layout(set = 0, binding = 0, std140) uniform RigidCullUbo {
    vec4 frustumPlanes[6];
    vec4 camPosAndNear;    // xyz = camPos, w = nearPlaneM
    vec4 lodParams;        // x = pxPerMeterAtUnitDist, y = mainErrorBudgetPx, z = shadowErrorBudgetPx, w = shadowMaxDistM
    uvec4 counts;          // x = sectionCount, y = maxMainInstances (65_536), z = maxShadowInstances (32_768), w = maxNearSections (2_048)
    uvec4 stageBParams;    // x = maxArchetypeChunks, y = pageCount, z = groupCount, w = archetypeCount
    uvec4 motionParams;    // x = enableIndirectMotionVectors (0/1), y = pad, z = pad, w = pad
} u_cull;

layout(set = 0, binding = 1, std430) readonly buffer SectionBuf {
    GpuRigidSectionInstance sections[];
} b_sections;

layout(set = 0, binding = 2, std430) readonly buffer ArchetypeBuf {
    GpuRigidArchetype archetypes[];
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

layout(set = 0, binding = 6, std430) buffer MainCmdBuf {
    uint mainCmd[];
} b_mainCmd;

layout(set = 0, binding = 7, std430) writeonly buffer MainInstBuf {
    vec4 mainInst[];
} b_mainInst;

layout(set = 0, binding = 8, std430) buffer ShadowCmdBuf {
    uint shadowCmd[];
} b_shadowCmd;

layout(set = 0, binding = 9, std430) writeonly buffer ShadowInstBuf {
    vec4 shadowInst[];
} b_shadowInst;

layout(set = 0, binding = 10, std430) readonly buffer NearWorklistBuf {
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

float computeMaxAxisScale(vec4 r0, vec4 r1, vec4 r2) {
    float sx = length(vec3(r0.x, r1.x, r2.x));
    float sy = length(vec3(r0.y, r1.y, r2.y));
    float sz = length(vec3(r0.z, r1.z, r2.z));
    return max(1e-4, max(sx, max(sy, sz)));
}

vec3 transformRigidPoint(vec3 lp, vec4 r0, vec4 r1, vec4 r2) {
    return vec3(
        dot(r0.xyz, lp) + r0.w,
        dot(r1.xyz, lp) + r1.w,
        dot(r2.xyz, lp) + r2.w
    );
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

void writeMainInstPaired(uint slot, GpuRigidSectionInstance inst, vec4 col, uvec4 meta) {
    vec4 metaF = vec4(float(meta.x), float(meta.y), float(meta.z), float(meta.w));
    uint base = slot * 5u;
    b_mainInst.mainInst[base + 0u] = inst.currRow0;
    b_mainInst.mainInst[base + 1u] = inst.currRow1;
    b_mainInst.mainInst[base + 2u] = inst.currRow2;
    b_mainInst.mainInst[base + 3u] = col;
    b_mainInst.mainInst[base + 4u] = metaF;

    if (u_cull.motionParams.x != 0u) {
        uint prevBase = (u_cull.counts.y + slot) * 5u;
        b_mainInst.mainInst[prevBase + 0u] = inst.prevRow0;
        b_mainInst.mainInst[prevBase + 1u] = inst.prevRow1;
        b_mainInst.mainInst[prevBase + 2u] = inst.prevRow2;
        b_mainInst.mainInst[prevBase + 3u] = col;
        b_mainInst.mainInst[prevBase + 4u] = metaF;
    }
}

void writeShadowInst(uint slot, GpuRigidSectionInstance inst, vec4 col, uvec4 meta) {
    vec4 metaF = vec4(float(meta.x), float(meta.y), float(meta.z), float(meta.w));
    uint base = slot * 5u;
    b_shadowInst.shadowInst[base + 0u] = inst.currRow0;
    b_shadowInst.shadowInst[base + 1u] = inst.currRow1;
    b_shadowInst.shadowInst[base + 2u] = inst.currRow2;
    b_shadowInst.shadowInst[base + 3u] = col;
    b_shadowInst.shadowInst[base + 4u] = metaF;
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
    uint sectionIdx = work.x;
    uint queueMask = work.y;
    if (sectionIdx >= u_cull.counts.x) {
        return;
    }

    GpuRigidSectionInstance inst = b_sections.sections[sectionIdx];
    uint archIdx = min(inst.meta.x, u_cull.stageBParams.w - 1u);
    GpuRigidArchetype arch = b_archetypes.archetypes[archIdx];

    uint localClusterIdx = gl_WorkGroupID.y * 64u + gl_LocalInvocationID.x;
    uint totalArchClusters = arch.slices.y + arch.slices.w;
    if (localClusterIdx >= totalArchClusters) {
        return;
    }

    uint clusterIdx = (localClusterIdx < arch.slices.y)
        ? (arch.slices.x + localClusterIdx)
        : (arch.slices.z + (localClusterIdx - arch.slices.y));

    // Skip merged horizon proxy cluster when archetype has dedicated DAG roots
    if (arch.horizonMeta.x != 0xFFFFFFFFu && arch.slices.y > 1u && clusterIdx == arch.horizonMeta.x) {
        return;
    }

    GpuClodCluster c = b_clusters.clusters[clusterIdx];
    uint pageId = c.meta.x;
    uint atlasSlot = (pageId < u_cull.stageBParams.y) ? b_pageResident.slots[pageId] : 0xFFFFFFFFu;
    if (atlasSlot == 0xFFFFFFFFu) {
        return;
    }

    float maxScale = computeMaxAxisScale(inst.currRow0, inst.currRow1, inst.currRow2);
    vec3 worldCenter = transformRigidPoint(c.sphere.xyz, inst.currRow0, inst.currRow1, inst.currRow2);
    float worldRadius = c.sphere.w * maxScale;
    vec3 worldParentCenter = transformRigidPoint(c.parentSphere.xyz, inst.currRow0, inst.currRow1, inst.currRow2);
    float worldParentRadius = c.parentSphere.w * maxScale;

    vec4 col = inst.customData;
    uvec4 outMeta = uvec4(atlasSlot, c.meta.y, c.meta.z, c.meta.w);

    vec3 camPos = u_cull.camPosAndNear.xyz;
    float nearM = max(0.01, u_cull.camPosAndNear.w);
    float pxPerM = u_cull.lodParams.x;

    if ((queueMask & 1u) != 0u) {
        if (evalResidentDagCutScaled(c, worldCenter, worldRadius, worldParentCenter, worldParentRadius,
                                     maxScale, camPos, pxPerM, nearM, u_cull.lodParams.y)) {
            if (sphereInFrustum(worldCenter, worldRadius)) {
                uint mSlot = atomicAdd(b_mainCmd.mainCmd[1], 1u);
                if (mSlot < u_cull.counts.y) {
                    writeMainInstPaired(mSlot, inst, col, outMeta);
                }
            }
        }
    }

    if ((queueMask & 2u) != 0u) {
        if (evalResidentDagCutScaled(c, worldCenter, worldRadius, worldParentCenter, worldParentRadius,
                                     maxScale, camPos, pxPerM, nearM, u_cull.lodParams.z)) {
            uint sSlot = atomicAdd(b_shadowCmd.shadowCmd[1], 1u);
            if (sSlot < u_cull.counts.z) {
                writeShadowInst(sSlot, inst, col, outMeta);
            }
        }
    }
}
