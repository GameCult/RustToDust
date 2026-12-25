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
    uint u_mode; // 0 = reset counters & dispatch cmd, 1 = cull rigid sections & direct-emit distant roots / queue near, 2 = finalize Stage B dispatch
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

layout(set = 0, binding = 5, std430) buffer MainCmdBuf {
    uint mainCmd[];
} b_mainCmd;

layout(set = 0, binding = 6, std430) writeonly buffer MainInstBuf {
    vec4 mainInst[];
} b_mainInst;

layout(set = 0, binding = 7, std430) buffer ShadowCmdBuf {
    uint shadowCmd[];
} b_shadowCmd;

layout(set = 0, binding = 8, std430) writeonly buffer ShadowInstBuf {
    vec4 shadowInst[];
} b_shadowInst;

layout(set = 0, binding = 9, std430) buffer NearWorklistBuf {
    uint nearCount;
    uint _pad0;
    uvec2 items[]; // x = sectionIdx, y = queueMask (bit 0 = main, bit 1 = shadow)
} b_near;

layout(set = 0, binding = 10, std430) buffer StageBDispatchBuf {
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

void emitRoots(GpuRigidArchetype arch, GpuRigidSectionInstance inst, vec4 col, bool emitMain, bool emitShadow) {
    bool hasSeparateHorizon = (arch.horizonMeta.x != 0xFFFFFFFFu) && (arch.slices.y > 1u);
    for (uint r = 0u; r < arch.slices.y; ++r) {
        uint clusterIdx = arch.slices.x + r;
        if (hasSeparateHorizon && clusterIdx == arch.horizonMeta.x) {
            continue;
        }
        GpuClodCluster c = b_clusters.clusters[clusterIdx];
        uint pageId = c.meta.x;
        uint atlasSlot = (pageId < u_cull.stageBParams.y) ? b_pageResident.slots[pageId] : 0xFFFFFFFFu;
        if (atlasSlot == 0xFFFFFFFFu) {
            continue;
        }
        uvec4 outMeta = uvec4(atlasSlot, c.meta.y, c.meta.z, c.meta.w);
        if (emitMain) {
            uint mSlot = atomicAdd(b_mainCmd.mainCmd[1], 1u);
            if (mSlot < u_cull.counts.y) {
                writeMainInstPaired(mSlot, inst, col, outMeta);
            }
        }
        if (emitShadow) {
            uint sSlot = atomicAdd(b_shadowCmd.shadowCmd[1], 1u);
            if (sSlot < u_cull.counts.z) {
                writeShadowInst(sSlot, inst, col, outMeta);
            }
        }
    }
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

    GpuRigidSectionInstance inst = b_sections.sections[idx];
    uint archIdx = min(inst.meta.x, u_cull.stageBParams.w - 1u);
    GpuRigidArchetype arch = b_archetypes.archetypes[archIdx];

    float maxScale = computeMaxAxisScale(inst.currRow0, inst.currRow1, inst.currRow2);
    vec3 worldCenter = transformRigidPoint(arch.centerRadius.xyz, inst.currRow0, inst.currRow1, inst.currRow2);
    float worldRadius = arch.centerRadius.w * maxScale;

    vec4 col = inst.customData;
    vec3 camPos = u_cull.camPosAndNear.xyz;
    float nearM = max(0.01, u_cull.camPosAndNear.w);
    float dist = max(distance(camPos, worldCenter) - worldRadius, nearM);
    float maxRootErr = uintBitsToFloat(arch.horizonMeta.w);
    float rootErrPx = (maxRootErr * maxScale / dist) * u_cull.lodParams.x;

    bool inFrustum = sphereInFrustum(worldCenter, worldRadius);
    uint queueMask = 0u;

    // 1. Main view: frustum cull + distant root paired direct-emit vs near Stage B queue
    float stageBMaxDistM = 400.0 * clamp(u_cull.lodParams.x / 677.0, 1.0, 4.5);
    if (inFrustum) {
        if (rootErrPx <= u_cull.lodParams.y || dist > stageBMaxDistM || arch.slices.w == 0u) {
            emitRoots(arch, inst, col, true, false);
        } else {
            queueMask |= 1u;
        }
    }

    // 2. Shadow pass: NO frustum reject so off-camera rigid sections still cast shadows (curr only)
    float shadowDist = distance(camPos, worldCenter) - worldRadius;
    if (shadowDist <= u_cull.lodParams.w) {
        if (rootErrPx <= u_cull.lodParams.z || !inFrustum || shadowDist > 120.0 || arch.slices.w == 0u) {
            emitRoots(arch, inst, col, false, true);
        } else {
            queueMask |= 2u;
        }
    }

    if (queueMask != 0u) {
        uint wSlot = atomicAdd(b_near.nearCount, 1u);
        if (wSlot < u_cull.counts.w) {
            b_near.items[wSlot] = uvec2(idx, queueMask);
        } else {
            // Overflow fallback: emit paired roots so no near rigid section vanishes
            emitRoots(arch, inst, col, (queueMask & 1u) != 0u, (queueMask & 2u) != 0u);
        }
    }
}
