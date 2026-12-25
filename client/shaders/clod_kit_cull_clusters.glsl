#version 450

layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

struct GpuClodCluster {
    vec4 sphere;        // xyz = local center, w = local radius
    vec4 parentSphere;  // xyz = local parentCenter, w = local parentRadius
    vec4 errors;        // x = error, y = parentError (1e35 for root), z = isRoot, w = lodLevel
    uvec4 meta;         // x = pageId, y = pageDataOffsetTexels, z = triCount, w = matId | (vertCount << 8) | (clodFlags << 16)
    uvec4 dagGroups;    // x = parentGroupIdx, y = ownGroupIdx, z = pad0, w = pad1
};

struct GpuKitInstance {
    vec4 posYaw;        // xyz = worldPos, w = yawRad
    vec4 scaleBldg;     // x = scaleX, y = scaleY, z = scaleZ (1.0), w = float(bldgId)
    vec4 customData;    // x = zoneR, y = wallPalG, z = shutterAwningB, w = localSlotA
    uvec4 meta;         // x = archIdx, y = bldgId, z = zoneIdx | (localSlot << 6), w = flags (bit 0 = flatWallRole)
};

struct GpuKitArchetype {
    uvec4 slices;       // x = rootOffset, y = rootCount, z = clusterOffset, w = clusterCount
    vec4 centerRadius;  // xyz = canonCenter, w = canonRadius
    uvec4 horizonMeta;  // x = horizonClusterIdx, y = horizonTriCount, z = lod0Tris, w = floatBitsToUint(maxRootError)
};

layout(push_constant) uniform PushConstants {
    uint u_mode; // 1 = evaluate near-bay DAG cut, 2 = clamp mainCmd[1]
    uint _pad0;
    uint _pad1;
    uint _pad2;
} pc;

layout(set = 0, binding = 0, std140) uniform KitCullUbo {
    mat4 prevViewProj;
    vec4 frustumPlanes[6];
    vec4 camPosAndNear;    // xyz = camPos, w = nearPlaneM
    vec4 lodParams;        // x = pxPerMeterAtUnitDist, y = mainErrorBudgetPx, z = nearMaxDistM, w = shadowMaxDistM
    uvec4 counts;          // x = bayCount, y = maxNearMainInstances (65_536), z = maxFarMainInstances (196_608), w = maxNearBays (16_384)
    uvec4 stageBParams;    // x = maxArchetypeChunks, y = pageCount, z = groupCount, w = archetypeCount
    uvec4 shadowAndDmg;    // x = maxShadowInstances (65_536), y = hasDamageTex (0/1), z = dmgTexWidth, w = dmgTexHeight
    uvec4 hiZParams;       // x = hasPrevHiZ (0/1), y = hiZWidth, z = hiZHeight, w = hiZMipCount
    vec4 prevCamPos;       // xyz = prevCamPos, w = unused
} u_cull;

layout(set = 0, binding = 1, std430) readonly buffer BayBuf {
    GpuKitInstance bays[];
} b_bays;

layout(set = 0, binding = 2, std430) readonly buffer ArchetypeBuf {
    GpuKitArchetype archetypes[];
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

layout(set = 0, binding = 8, std430) readonly buffer NearWorklistBuf {
    uint nearCount;
    uint _pad0;
    uint items[];
} b_near;

layout(set = 0, binding = 9, std430) buffer FarCmdBuf {
    uint farCmd[];
} b_farCmd;

layout(set = 0, binding = 10, std430) writeonly buffer FarInstBuf {
    vec4 farInst[];
} b_farInst;

shared uint s_bayEmitCount;
shared uint s_bayBaseSlot;
shared uvec4 s_bayMeta[128];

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

vec3 transformKitPoint(vec3 lp, vec3 pos, vec3 sc, float cy, float sy) {
    float lx = lp.x * sc.x;
    float ly = lp.y * sc.y;
    float lz = lp.z * sc.z;
    return pos + vec3(cy * lx + sy * lz, ly, -sy * lx + cy * lz);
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

void writeMainInst(uint slot, vec3 pos, vec3 sc, float cy, float sy, vec4 col, uvec4 meta) {
    uint base = slot * 5u;
    b_mainInst.mainInst[base + 0u] = vec4( cy * sc.x,   0.0,  sy * sc.z, pos.x);
    b_mainInst.mainInst[base + 1u] = vec4(       0.0,  sc.y,        0.0, pos.y);
    b_mainInst.mainInst[base + 2u] = vec4(-sy * sc.x,   0.0,  cy * sc.z, pos.z);
    b_mainInst.mainInst[base + 3u] = col;
    b_mainInst.mainInst[base + 4u] = vec4(float(meta.x), float(meta.y), float(meta.z), float(meta.w));
}

void writeFarInst(uint slot, vec3 pos, vec3 sc, float cy, float sy, vec4 col, uvec4 meta) {
    uint base = slot * 5u;
    b_farInst.farInst[base + 0u] = vec4( cy * sc.x,   0.0,  sy * sc.z, pos.x);
    b_farInst.farInst[base + 1u] = vec4(       0.0,  sc.y,        0.0, pos.y);
    b_farInst.farInst[base + 2u] = vec4(-sy * sc.x,   0.0,  cy * sc.z, pos.z);
    b_farInst.farInst[base + 3u] = col;
    b_farInst.farInst[base + 4u] = vec4(float(meta.x), float(meta.y), float(meta.z), float(meta.w));
}

void emitHorizonFarFallback(GpuKitArchetype arch, vec3 pos, vec3 sc, float cy, float sy, vec4 col) {
    GpuClodCluster hc = b_clusters.clusters[arch.horizonMeta.x];
    uint pageId = hc.meta.x;
    uint atlasSlot = (pageId < u_cull.stageBParams.y) ? b_pageResident.slots[pageId] : 0xFFFFFFFFu;
    if (atlasSlot != 0xFFFFFFFFu) {
        uint fSlot = atomicAdd(b_farCmd.farCmd[1], 1u);
        if (fSlot < u_cull.counts.z) {
            writeFarInst(fSlot, pos, sc, cy, sy, col, uvec4(atlasSlot, hc.meta.y, hc.meta.z, hc.meta.w));
        }
    }
}

void main() {
    if (pc.u_mode == 2u) {
        if (gl_GlobalInvocationID.x == 0u && gl_GlobalInvocationID.y == 0u) {
            b_mainCmd.mainCmd[1] = min(b_mainCmd.mainCmd[1], u_cull.counts.y);
            b_farCmd.farCmd[1] = min(b_farCmd.farCmd[1], u_cull.counts.z);
        }
        return;
    }

    if (gl_LocalInvocationID.x == 0u) {
        s_bayEmitCount = 0u;
        s_bayBaseSlot = 0xFFFFFFFFu;
    }
    barrier();

    uint workIdx = gl_WorkGroupID.x;
    if (workIdx >= u_cull.counts.w || workIdx >= b_near.nearCount) {
        return;
    }

    uint bayIdx = b_near.items[workIdx];
    if (bayIdx >= u_cull.counts.x) {
        return;
    }

    GpuKitInstance inst = b_bays.bays[bayIdx];
    uint archIdx = min(inst.meta.x, u_cull.stageBParams.w - 1u);
    GpuKitArchetype arch = b_archetypes.archetypes[archIdx];

    uint totalArchClusters = arch.slices.y + arch.slices.w;
    uint chunkCount = (totalArchClusters + 63u) >> 6u;

    vec3 pos = inst.posYaw.xyz;
    float yaw = inst.posYaw.w;
    vec3 sc = inst.scaleBldg.xyz;
    float maxScale = max(sc.x, max(sc.y, sc.z));
    float cy = cos(yaw);
    float sy = sin(yaw);

    vec3 camPos = u_cull.camPosAndNear.xyz;
    float nearM = max(0.01, u_cull.camPosAndNear.w);
    float pxPerM = u_cull.lodParams.x;

    // Single workgroup per bay loops over all archetype cluster chunks so overflow fallback is 100% per-bay atomic
    for (uint chunk = 0u; chunk < chunkCount; ++chunk) {
        uint localClusterIdx = chunk * 64u + gl_LocalInvocationID.x;
        if (localClusterIdx < totalArchClusters) {
            uint clusterIdx = (localClusterIdx < arch.slices.y)
                ? (arch.slices.x + localClusterIdx)
                : (arch.slices.z + (localClusterIdx - arch.slices.y));

            // Skip the merged horizon proxy cluster (emitted only by Stage A or atomic per-bay overflow fallback)
            if (clusterIdx != arch.horizonMeta.x) {
                GpuClodCluster c = b_clusters.clusters[clusterIdx];
                uint pageId = c.meta.x;
                uint atlasSlot = (pageId < u_cull.stageBParams.y) ? b_pageResident.slots[pageId] : 0xFFFFFFFFu;
                if (atlasSlot != 0xFFFFFFFFu) {
                    vec3 worldCenter = transformKitPoint(c.sphere.xyz, pos, sc, cy, sy);
                    float worldRadius = c.sphere.w * maxScale;
                    vec3 worldParentCenter = transformKitPoint(c.parentSphere.xyz, pos, sc, cy, sy);
                    float worldParentRadius = c.parentSphere.w * maxScale;

                    if (evalResidentDagCutScaled(c, worldCenter, worldRadius, worldParentCenter, worldParentRadius,
                                                 maxScale, camPos, pxPerM, nearM, u_cull.lodParams.y)) {
                        if (sphereInFrustum(worldCenter, worldRadius)) {
                            uint localSlot = atomicAdd(s_bayEmitCount, 1u);
                            if (localSlot < 128u) {
                                s_bayMeta[localSlot] = uvec4(atlasSlot, c.meta.y, c.meta.z, c.meta.w);
                            }
                        }
                    }
                }
            }
        }
    }

    barrier();

    uint emitCount = s_bayEmitCount;
    if (emitCount == 0u) {
        return;
    }

    vec4 col = vec4(float(inst.meta.z), inst.customData.y, inst.customData.z, inst.scaleBldg.w);

    if (gl_LocalInvocationID.x == 0u) {
        if (emitCount <= 128u) {
            uint baseSlot = 0xFFFFFFFFu;
            uint cur = atomicAdd(b_mainCmd.mainCmd[1], 0u);
            for (uint attempt = 0u; attempt < 8192u; ++attempt) {
                if (cur + emitCount > u_cull.counts.y) {
                    break;
                }
                uint prev = atomicCompSwap(b_mainCmd.mainCmd[1], cur, cur + emitCount);
                if (prev == cur) {
                    baseSlot = cur;
                    break;
                }
                cur = prev;
            }
            if (baseSlot != 0xFFFFFFFFu) {
                s_bayBaseSlot = baseSlot;
            } else {
                // Atomic per-bay near-cluster overflow: zero partial near clusters, exactly 1 horizon proxy
                emitHorizonFarFallback(arch, pos, sc, cy, sy, col);
            }
        } else {
            emitHorizonFarFallback(arch, pos, sc, cy, sy, col);
        }
    }

    barrier();

    uint baseSlot = s_bayBaseSlot;
    if (baseSlot != 0xFFFFFFFFu) {
        for (uint i = gl_LocalInvocationID.x; i < emitCount; i += 64u) {
            writeMainInst(baseSlot + i, pos, sc, cy, sy, col, s_bayMeta[i]);
        }
    }
}
