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
    uint u_mode; // 0 = reset counters & dispatch cmd, 1 = cull trees & direct-emit distant roots / queue near trees, 2 = finalize Stage B dispatch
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

layout(set = 0, binding = 5, std430) readonly buffer TreeStateBuf {
    uint words[];
} b_treeState;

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

layout(set = 0, binding = 10, std430) buffer NearWorklistBuf {
    uint nearCount;
    uint _pad0;
    uvec2 items[]; // x = treeIdx, y = queueMask (bit 0 = main, bit 1 = shadow)
} b_near;

layout(set = 0, binding = 11, std430) buffer StageBDispatchBuf {
    uint dispatchCmd[]; // [0]=x, [1]=y, [2]=z
} b_stageB;

bool sphereInFrustum(vec3 center, float radius) {
    for (int i = 0; i < 6; ++i) {
        vec4 p = u_cull.frustumPlanes[i];
        if (dot(p.xyz, center) + p.w < -radius) {
            return false;
        }
    }
    return true;
}

void writeMainInst(uint slot, vec3 pos, float scale, float yaw, vec4 col, uvec4 meta) {
    float cy = cos(yaw) * scale;
    float sy = sin(yaw) * scale;
    uint base = slot * 5u;
    b_mainInst.mainInst[base + 0u] = vec4( cy, 0.0,  sy, pos.x);
    b_mainInst.mainInst[base + 1u] = vec4(0.0, scale, 0.0, pos.y);
    b_mainInst.mainInst[base + 2u] = vec4(-sy, 0.0,  cy, pos.z);
    b_mainInst.mainInst[base + 3u] = col;
    b_mainInst.mainInst[base + 4u] = vec4(float(meta.x), float(meta.y), float(meta.z), float(meta.w));
}

void writeShadowInst(uint slot, vec3 pos, float scale, float yaw, vec4 col, uvec4 meta) {
    float cy = cos(yaw) * scale;
    float sy = sin(yaw) * scale;
    uint base = slot * 5u;
    b_shadowInst.shadowInst[base + 0u] = vec4( cy, 0.0,  sy, pos.x);
    b_shadowInst.shadowInst[base + 1u] = vec4(0.0, scale, 0.0, pos.y);
    b_shadowInst.shadowInst[base + 2u] = vec4(-sy, 0.0,  cy, pos.z);
    b_shadowInst.shadowInst[base + 3u] = col;
    b_shadowInst.shadowInst[base + 4u] = vec4(float(meta.x), float(meta.y), float(meta.z), float(meta.w));
}

void main() {
    uint idx = gl_GlobalInvocationID.x;

    if (pc.u_mode == 0u) {
        if (idx == 0u) {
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

            b_near.nearCount = 0u;

            b_stageB.dispatchCmd[0] = 0u;
            b_stageB.dispatchCmd[1] = u_cull.stageBParams.x;
            b_stageB.dispatchCmd[2] = 1u;
        }
        return;
    }

    if (pc.u_mode == 2u) {
        if (idx == 0u) {
            // Soul Fix 2B: clamp NearWorkCount before populating StageBDispatchCmd.x
            uint clamped = min(b_near.nearCount, u_cull.counts.w);
            b_near.nearCount = clamped;
            b_stageB.dispatchCmd[0] = clamped;
            b_stageB.dispatchCmd[1] = u_cull.stageBParams.x;
            b_stageB.dispatchCmd[2] = 1u;
        }
        return;
    }

    if (idx >= u_cull.counts.x) {
        return;
    }

    // Soul Fix 6C: skip snapped trees (2-bit state == 2u)
    uint stateWord = b_treeState.words[idx >> 4u];
    uint treeState = (stateWord >> ((idx & 15u) << 1u)) & 3u;
    if (treeState == 2u) {
        return;
    }

    GpuFoliageTree t = b_trees.trees[idx];
    uint archIdx = min(uint(t.yawMeta.w + 0.5), u_cull.stageBParams.w - 1u);
    GpuFoliageArchetype arch = b_archetypes.archetypes[archIdx];

    vec3 pos = t.posScale.xyz;
    float scale = t.posScale.w;
    float yaw = t.yawMeta.x;
    float charred = (treeState == 1u) ? 1.0 : 0.0;
    vec4 col = vec4(t.yawMeta.y, t.yawMeta.z, charred, scale);

    vec3 worldCenter = vec3(pos.x, pos.y + arch.boundsErr.x * scale, pos.z);
    float worldRadius = arch.boundsErr.y * scale;

    vec3 camPos = u_cull.camPosAndNear.xyz;
    float nearM = max(0.01, u_cull.camPosAndNear.w);
    float dist = max(distance(camPos, worldCenter) - worldRadius, nearM);
    float rootErrPx = (arch.boundsErr.z * scale / dist) * u_cull.lodParams.x;

    bool inFrustum = sphereInFrustum(worldCenter, worldRadius);
    uint queueMask = 0u;

    // 1. Main view test: scale Stage B distance cutoff linearly with angular magnification
    // (pxPerMeterAtUnitDist / 677.0, where 677 = 56deg @ 720p) so normal 56deg gameplay stays fast
    // up to 520m while telephoto overlooks (20.5deg..15.9deg -> 1520m..1970m) never hit a hard
    // distance wall that collapses midground/hillside trees into 2-cluster origami root pyramids.
    float stageBMaxDistM = 520.0 * clamp(u_cull.lodParams.x / 677.0, 1.0, 4.5);
    if (inFrustum) {
        if (rootErrPx <= u_cull.lodParams.y || dist > stageBMaxDistM) {
            for (uint r = 0u; r < arch.slices.y; ++r) {
                GpuClodCluster c = b_clusters.clusters[arch.slices.x + r];
                uint pageId = c.meta.x;
                uint atlasSlot = (pageId < u_cull.stageBParams.y) ? b_pageResident.slots[pageId] : 0xFFFFFFFFu;
                if (atlasSlot != 0xFFFFFFFFu) {
                    uint mSlot = atomicAdd(b_mainCmd.mainCmd[1], 1u);
                    if (mSlot < u_cull.counts.y) {
                        writeMainInst(mSlot, pos, scale, yaw, col, uvec4(atlasSlot, c.meta.y, c.meta.z, c.meta.w));
                    }
                }
            }
        } else {
            queueMask |= 1u;
        }
    }

    // 2. Shadow distance test (Soul Fix 2C: NO camera frustum reject so behind-camera trees still cast shadows!)
    float shadowDist = distance(camPos, worldCenter) - worldRadius;
    if (shadowDist <= u_cull.lodParams.w) {
        if (rootErrPx <= u_cull.lodParams.z || !inFrustum || shadowDist > 110.0) {
            for (uint r = 0u; r < arch.slices.y; ++r) {
                GpuClodCluster c = b_clusters.clusters[arch.slices.x + r];
                uint pageId = c.meta.x;
                uint atlasSlot = (pageId < u_cull.stageBParams.y) ? b_pageResident.slots[pageId] : 0xFFFFFFFFu;
                if (atlasSlot != 0xFFFFFFFFu) {
                    uint sSlot = atomicAdd(b_shadowCmd.shadowCmd[1], 1u);
                    if (sSlot < u_cull.counts.z) {
                        writeShadowInst(sSlot, pos, scale, yaw, col, uvec4(atlasSlot, c.meta.y, c.meta.z, c.meta.w));
                    }
                }
            }
        } else {
            queueMask |= 2u;
        }
    }

    if (queueMask != 0u) {
        uint wSlot = atomicAdd(b_near.nearCount, 1u);
        if (wSlot < u_cull.counts.w) {
            b_near.items[wSlot] = uvec2(idx, queueMask);
        } else {
            // Overflow fallback: still emit root clusters so no near tree ever vanishes
            for (uint r = 0u; r < arch.slices.y; ++r) {
                GpuClodCluster c = b_clusters.clusters[arch.slices.x + r];
                uint pageId = c.meta.x;
                uint atlasSlot = (pageId < u_cull.stageBParams.y) ? b_pageResident.slots[pageId] : 0xFFFFFFFFu;
                if (atlasSlot != 0xFFFFFFFFu) {
                    if ((queueMask & 1u) != 0u) {
                        uint mSlot = atomicAdd(b_mainCmd.mainCmd[1], 1u);
                        if (mSlot < u_cull.counts.y) {
                            writeMainInst(mSlot, pos, scale, yaw, col, uvec4(atlasSlot, c.meta.y, c.meta.z, c.meta.w));
                        }
                    }
                    if ((queueMask & 2u) != 0u) {
                        uint sSlot = atomicAdd(b_shadowCmd.shadowCmd[1], 1u);
                        if (sSlot < u_cull.counts.z) {
                            writeShadowInst(sSlot, pos, scale, yaw, col, uvec4(atlasSlot, c.meta.y, c.meta.z, c.meta.w));
                        }
                    }
                }
            }
        }
    }
}
