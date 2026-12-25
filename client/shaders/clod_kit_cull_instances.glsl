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
    uint u_mode; // 0 = reset counters & dispatch cmd, 1 = cull bays & emit far/shadow + queue near, 2 = finalize Stage B & clamp far/shadow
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

layout(set = 0, binding = 5, std430) readonly buffer KitBayStateBuf {
    uint words[];
} b_bayState;

layout(set = 0, binding = 6, std430) buffer MainCmdBuf {
    uint mainCmd[];
} b_mainCmd;

layout(set = 0, binding = 7, std430) buffer FarCmdBuf {
    uint farCmd[];
} b_farCmd;

layout(set = 0, binding = 8, std430) writeonly buffer FarInstBuf {
    vec4 farInst[];
} b_farInst;

layout(set = 0, binding = 9, std430) buffer ShadowCmdBuf {
    uint shadowCmd[];
} b_shadowCmd;

layout(set = 0, binding = 10, std430) writeonly buffer ShadowInstBuf {
    vec4 shadowInst[];
} b_shadowInst;

layout(set = 0, binding = 11, std430) buffer NearWorklistBuf {
    uint nearCount;
    uint _pad0;
    uint items[]; // bayIdx
} b_near;

layout(set = 0, binding = 12, std430) buffer StageBDispatchBuf {
    uint dispatchCmd[]; // [0]=x, [1]=y, [2]=z
} b_stageB;

layout(set = 0, binding = 13) uniform sampler2D u_city_damage_tex;
layout(set = 0, binding = 14) uniform sampler2D u_prevHiZ;

bool sphereInFrustum(vec3 center, float radius) {
    for (int i = 0; i < 6; ++i) {
        vec4 p = u_cull.frustumPlanes[i];
        if (dot(p.xyz, center) + p.w < -radius) {
            return false;
        }
    }
    return true;
}

// Conservative previous-frame Reverse-Z min Hi-Z occlusion test
bool isOccludedByPrevHiZ(vec3 center, float radius) {
    if (u_cull.hiZParams.x == 0u) {
        return false;
    }
    float nearM = max(0.01, u_cull.camPosAndNear.w);
    if (distance(u_cull.prevCamPos.xyz, center) <= radius + nearM * 2.0 + 4.0) {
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

    return maxZ < minDepth;
}

vec3 transformKitPoint(vec3 lp, vec3 pos, vec3 sc, float cy, float sy) {
    float lx = lp.x * sc.x;
    float ly = lp.y * sc.y;
    float lz = lp.z * sc.z;
    return pos + vec3(cy * lx + sy * lz, ly, -sy * lx + cy * lz);
}

void writeFarInst(uint slot, vec3 pos, vec3 sc, float cy, float sy, vec4 col, uvec4 meta) {
    uint base = slot * 5u;
    b_farInst.farInst[base + 0u] = vec4( cy * sc.x,   0.0,  sy * sc.z, pos.x);
    b_farInst.farInst[base + 1u] = vec4(       0.0,  sc.y,        0.0, pos.y);
    b_farInst.farInst[base + 2u] = vec4(-sy * sc.x,   0.0,  cy * sc.z, pos.z);
    b_farInst.farInst[base + 3u] = col;
    b_farInst.farInst[base + 4u] = vec4(float(meta.x), float(meta.y), float(meta.z), float(meta.w));
}

void writeShadowInst(uint slot, vec3 pos, vec3 sc, float cy, float sy, vec4 col, uvec4 meta) {
    uint base = slot * 5u;
    b_shadowInst.shadowInst[base + 0u] = vec4( cy * sc.x,   0.0,  sy * sc.z, pos.x);
    b_shadowInst.shadowInst[base + 1u] = vec4(       0.0,  sc.y,        0.0, pos.y);
    b_shadowInst.shadowInst[base + 2u] = vec4(-sy * sc.x,   0.0,  cy * sc.z, pos.z);
    b_shadowInst.shadowInst[base + 3u] = col;
    b_shadowInst.shadowInst[base + 4u] = vec4(float(meta.x), float(meta.y), float(meta.z), float(meta.w));
}

void emitHorizonFar(GpuKitArchetype arch, vec3 pos, vec3 sc, float cy, float sy, vec4 col) {
    GpuClodCluster c = b_clusters.clusters[arch.horizonMeta.x];
    uint pageId = c.meta.x;
    uint atlasSlot = (pageId < u_cull.stageBParams.y) ? b_pageResident.slots[pageId] : 0xFFFFFFFFu;
    if (atlasSlot != 0xFFFFFFFFu) {
        uint fSlot = atomicAdd(b_farCmd.farCmd[1], 1u);
        if (fSlot < u_cull.counts.z) {
            writeFarInst(fSlot, pos, sc, cy, sy, col, uvec4(atlasSlot, c.meta.y, c.meta.z, c.meta.w));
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

            b_farCmd.farCmd[0] = 96u;
            b_farCmd.farCmd[1] = 0u;
            b_farCmd.farCmd[2] = 0u;
            b_farCmd.farCmd[3] = 0u;
            b_farCmd.farCmd[4] = 0u;

            b_shadowCmd.shadowCmd[0] = 96u;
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
            uint clampedNear = min(b_near.nearCount, u_cull.counts.w);
            b_near.nearCount = clampedNear;
            b_stageB.dispatchCmd[0] = clampedNear;
            b_stageB.dispatchCmd[1] = u_cull.stageBParams.x;
            b_stageB.dispatchCmd[2] = 1u;

            // FarCmd[1] is clamped in Stage B Mode 2 after Stage B overflow fallback writes
            b_shadowCmd.shadowCmd[1] = min(b_shadowCmd.shadowCmd[1], u_cull.shadowAndDmg.x);
        }
        return;
    }

    if (idx >= u_cull.counts.x) {
        return;
    }

    // 1-bit-per-bay decomposed hidden state (0=alive, 1=hidden decomposed)
    uint stateWord = b_bayState.words[idx >> 5u];
    if (((stateWord >> (idx & 31u)) & 1u) != 0u) {
        return;
    }

    GpuKitInstance inst = b_bays.bays[idx];
    uint zoneIdx = inst.meta.z & 63u;
    uint bldgId = inst.meta.y;

    // Check u_city_damage_tex bit 6 (0x40 = collapsedOnly) so decomposed zones keep intact siblings visible
    if (u_cull.shadowAndDmg.y != 0u && zoneIdx < u_cull.shadowAndDmg.z && bldgId < u_cull.shadowAndDmg.w) {
        vec2 dmgRg = texelFetch(u_city_damage_tex, ivec2(int(zoneIdx), int(bldgId)), 0).rg;
        uint gByte = uint(round(dmgRg.g * 255.0));
        if ((gByte & 64u) != 0u) {
            return;
        }
    }

    uint archIdx = min(inst.meta.x, u_cull.stageBParams.w - 1u);
    GpuKitArchetype arch = b_archetypes.archetypes[archIdx];

    vec3 pos = inst.posYaw.xyz;
    float yaw = inst.posYaw.w;
    vec3 sc = inst.scaleBldg.xyz;
    float maxScale = max(sc.x, max(sc.y, sc.z));
    float cy = cos(yaw);
    float sy = sin(yaw);

    vec3 worldCenter = transformKitPoint(arch.centerRadius.xyz, pos, sc, cy, sy);
    float worldRadius = arch.centerRadius.w * maxScale;

    vec4 col = vec4(float(inst.meta.z), inst.customData.y, inst.customData.z, inst.scaleBldg.w);

    vec3 camPos = u_cull.camPosAndNear.xyz;
    float nearM = max(0.01, u_cull.camPosAndNear.w);
    float dist = max(distance(camPos, worldCenter) - worldRadius, nearM);

    // 1. Shadow pass: conservative padded frustum cull (30m margin preserves behind-camera shadow casters)
    //    and distance cap so shadow cascades aren't flooded by out-of-view bays (CityRcga casts full building silhouettes)
    float shadowDist = distance(camPos, worldCenter) - worldRadius;
    if (shadowDist <= u_cull.lodParams.w && sphereInFrustum(worldCenter, worldRadius + 30.0)) {
        GpuClodCluster hc = b_clusters.clusters[arch.horizonMeta.x];
        uint pageId = hc.meta.x;
        uint atlasSlot = (pageId < u_cull.stageBParams.y) ? b_pageResident.slots[pageId] : 0xFFFFFFFFu;
        if (atlasSlot != 0xFFFFFFFFu) {
            uint sSlot = atomicAdd(b_shadowCmd.shadowCmd[1], 1u);
            if (sSlot < u_cull.shadowAndDmg.x) {
                writeShadowInst(sSlot, pos, sc, cy, sy, col, uvec4(atlasSlot, hc.meta.y, hc.meta.z, hc.meta.w));
            }
        }
    }

    // 2. Main view frustum cull
    if (!sphereInFrustum(worldCenter, worldRadius)) {
        return;
    }

    // 2b. Sub-pixel screen-size cull: beyond <7px projected bay diameter, CityRcga underneath renders clean facades
    //     without 32-tri horizon proxy 2x2 quad overdraw on Pascal GPUs.
    float projPx = (worldRadius * 2.0 / dist) * u_cull.lodParams.x;
    if (projPx < 7.0) {
        return;
    }

    // 3. Conservative backface cull for flat wall roles (meta.w & 1)
    if ((inst.meta.w & 1u) != 0u) {
        vec3 nOut = vec3(sy, 0.0, cy);
        if (dot(nOut, camPos - worldCenter) < -(worldRadius + 1.5)) {
            return;
        }
    }

    // 4. Previous-frame Reverse-Z Hi-Z occlusion cull (culls back-street facades behind front buildings)
    if (isOccludedByPrevHiZ(worldCenter, worldRadius)) {
        return;
    }

    // 5. Far/horizon vs Near DAG split (with overflow fallback to FarMmRid so zero bays vanish)
    float maxRootErr = uintBitsToFloat(arch.horizonMeta.w);
    float rootErrPx = (maxRootErr * maxScale / dist) * u_cull.lodParams.x;
    float stageBMaxDistM = u_cull.lodParams.z * clamp(u_cull.lodParams.x / 677.0, 1.0, 1.7);

    if (dist > stageBMaxDistM || (maxRootErr > 0.0 && rootErrPx <= u_cull.lodParams.y * 1.5)) {
        emitHorizonFar(arch, pos, sc, cy, sy, col);
    } else {
        uint wSlot = atomicAdd(b_near.nearCount, 1u);
        if (wSlot < u_cull.counts.w) {
            b_near.items[wSlot] = idx;
        } else {
            // Near worklist overflow: gracefully fall back to 1 horizon proxy cluster in FarMmRid
            emitHorizonFar(arch, pos, sc, cy, sy, col);
        }
    }
}
