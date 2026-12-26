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
    uint u_mode; // 0 = reset counters & dispatch cmd, 1 = cull bays & queue near, 2 = finalize Stage B dispatch
    uint _pad0;
    uint _pad1;
    uint _pad2;
} pc;

layout(set = 0, binding = 0, std140) uniform KitCullUbo {
    mat4 prevViewProj;
    vec4 frustumPlanes[6];
    vec4 camPosAndNear;      // xyz = camPos, w = nearPlaneM
    vec4 lodParams;          // x = pxPerMeterAtUnitDist, y = mainErrorBudgetPx, z = kitFadeEndM (105.0), w = shadowMaxDistM
    uvec4 counts;            // x = bayCount, y = maxNearMainInstances (131_072), z = unused (0), w = maxNearBays (16_384)
    uvec4 stageBParams;      // x = maxArchetypeChunks, y = pageCount, z = groupCount, w = archetypeCount
    uvec4 shadowAndDmg;      // x = maxShadowInstances (0), y = hasDamageTex (0/1), z = dmgTexWidth, w = dmgTexHeight
    uvec4 hiZParams;         // x = hasPrevHiZ (0/1), y = hiZWidth, z = hiZHeight, w = hiZMipCount
    vec4 prevCamPos;         // xyz = prevCamPos, w = unused
    uvec4 bldgBoundsParams;  // x = hasBldgBounds (0/1), y = texW, z = texH, w = bldgCount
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
layout(set = 0, binding = 15) uniform sampler2D u_bldg_bounds_tex;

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

void main() {
    uint idx = gl_GlobalInvocationID.x;

    if (pc.u_mode == 0u) {
        if (idx == 0u) {
            b_mainCmd.mainCmd[0] = 372u;
            b_mainCmd.mainCmd[1] = 0u;
            b_mainCmd.mainCmd[2] = 0u;
            b_mainCmd.mainCmd[3] = 0u;
            b_mainCmd.mainCmd[4] = 0u;

            b_near.nearCount = 0u;

            b_stageB.dispatchCmd[0] = 0u;
            b_stageB.dispatchCmd[1] = 1u;
            b_stageB.dispatchCmd[2] = 1u;
        }
        return;
    }

    if (pc.u_mode == 2u) {
        if (idx == 0u) {
            uint clampedNear = min(b_near.nearCount, u_cull.counts.w);
            b_near.nearCount = clampedNear;
            b_stageB.dispatchCmd[0] = clampedNear;
            b_stageB.dispatchCmd[1] = 1u;
            b_stageB.dispatchCmd[2] = 1u;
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

    // Check u_city_damage_tex bit 6 (0x40 = collapsedOnly) so decomposed zones keep intact siblings visible,
    // and bit 7 (0x80 = hidden/decomposed) so decomposed zones stay alive beyond 102m where CityRcga hides 0x80.
    bool zoneDecomposed = false;
    if (u_cull.shadowAndDmg.y != 0u && zoneIdx < u_cull.shadowAndDmg.z && bldgId < u_cull.shadowAndDmg.w) {
        vec2 dmgRg = texelFetch(u_city_damage_tex, ivec2(int(zoneIdx), int(bldgId)), 0).rg;
        uint gByte = uint(round(dmgRg.g * 255.0));
        if ((gByte & 64u) != 0u) {
            return;
        }
        zoneDecomposed = (gByte & 128u) != 0u;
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

    vec3 camPos = u_cull.camPosAndNear.xyz;
    float nearM = max(0.01, u_cull.camPosAndNear.w);
    float dist = max(distance(camPos, worldCenter) - worldRadius, nearM);

    // 1. Whole-building crossfade-end cull (matches clod_cluster_kit.gdshader u_kit_fade_end_m)
    // Decomposed zones keep intact sibling bays active at all distances because CityRcga hides 0x80.
    float bldgDist = dist;
    if (u_cull.bldgBoundsParams.x != 0u && bldgId < u_cull.bldgBoundsParams.w) {
        vec4 bb = texelFetch(u_bldg_bounds_tex, ivec2(int(bldgId & 255u), int(bldgId >> 8u)), 0);
        if (bb.w > 0.0) {
            bldgDist = max(0.0, distance(camPos, bb.xyz) - bb.w);
        }
    }
    if (!zoneDecomposed && bldgDist >= u_cull.lodParams.z) {
        return;
    }

    // 2. Main view frustum cull
    if (!sphereInFrustum(worldCenter, worldRadius)) {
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

    // 5. Queue surviving near-range bay for Stage B DAG evaluation
    uint wSlot = atomicAdd(b_near.nearCount, 1u);
    if (wSlot < u_cull.counts.w) {
        b_near.items[wSlot] = idx;
    }
}
