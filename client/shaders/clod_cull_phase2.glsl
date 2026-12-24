#version 450

layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

struct GpuClodCluster {
    vec4 sphere;
    vec4 parentSphere;
    vec4 errors;
    uvec4 meta;
    uvec4 dagGroups;
};

layout(push_constant) uniform PushConstants {
    uint u_mode; // 0 = reset phase2Cmd, 1 = re-test candidate occluded clusters against Frame N Hi-Z, 2 = clamp phase2Cmd[1]
    uint _pad0;
    uint _pad1;
    uint _pad2;
} pc;

layout(set = 0, binding = 0, std140) uniform CullPhase2Ubo {
    mat4 currViewProj;
    vec4 camPosAndNear; // xyz = camPos, w = nearPlaneM
    uvec4 hiZParams;    // x = maxCandidateOccluded, y = hiZWidth, z = hiZHeight, w = hiZMipCount
    uvec4 limits;       // x = maxPhase2Instances, y = clusterCount, z = pageCount, w = 0
} u_p2;

layout(set = 0, binding = 1, std430) readonly buffer ClusterDescBuf {
    GpuClodCluster clusters[];
} b_clusters;

layout(set = 0, binding = 2, std430) readonly buffer CandidateBuf {
    uint candCount;
    uint candIndices[];
} b_cand;

layout(set = 0, binding = 3, std430) buffer Phase2CmdBuf {
    uint phase2Cmd[];
} b_p2Cmd;

layout(set = 0, binding = 4, std430) writeonly buffer Phase2InstBuf {
    uvec4 phase2Meta[];
} b_p2Inst;

layout(set = 0, binding = 5) uniform sampler2D u_currHiZ;

layout(set = 0, binding = 6, std430) readonly buffer PageResidentBuf {
    uint slots[];
} b_pageResident;

bool isOccludedByCurrHiZ(vec3 center, float radius) {
    float nearM = max(0.01, u_p2.camPosAndNear.w);
    if (distance(u_p2.camPosAndNear.xyz, center) <= radius + nearM * 2.0) {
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
        vec4 clip = u_p2.currViewProj * vec4(corner, 1.0);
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
        return true;
    }

    uvMin = clamp(uvMin, vec2(0.0), vec2(1.0));
    uvMax = clamp(uvMax, vec2(0.0), vec2(1.0));

    vec2 hiZSize = vec2(float(u_p2.hiZParams.y), float(u_p2.hiZParams.z));
    vec2 rectPx = (uvMax - uvMin) * hiZSize;
    float maxDim = max(rectPx.x, rectPx.y);
    float mipF = (maxDim > 1.0) ? ceil(log2(maxDim)) : 0.0;
    int maxMip = max(0, int(u_p2.hiZParams.w) - 1);
    float mip = clamp(mipF, 0.0, float(maxMip));

    float d00 = textureLod(u_currHiZ, vec2(uvMin.x, uvMin.y), mip).r;
    float d10 = textureLod(u_currHiZ, vec2(uvMax.x, uvMin.y), mip).r;
    float d01 = textureLod(u_currHiZ, vec2(uvMin.x, uvMax.y), mip).r;
    float d11 = textureLod(u_currHiZ, vec2(uvMax.x, uvMax.y), mip).r;
    float minDepth = min(min(d00, d10), min(d01, d11));

    return maxZ < minDepth;
}

void main() {
    uint idx = gl_GlobalInvocationID.x;
    if (pc.u_mode == 0u) {
        if (idx == 0u) {
            b_p2Cmd.phase2Cmd[0] = 372u;
            b_p2Cmd.phase2Cmd[1] = 0u;
            b_p2Cmd.phase2Cmd[2] = 0u;
            b_p2Cmd.phase2Cmd[3] = 0u;
            b_p2Cmd.phase2Cmd[4] = 0u;
        }
        return;
    }

    if (pc.u_mode == 2u) {
        if (idx == 0u) {
            b_p2Cmd.phase2Cmd[1] = min(b_p2Cmd.phase2Cmd[1], u_p2.limits.x);
        }
        return;
    }

    uint totalCand = min(b_cand.candCount, u_p2.hiZParams.x);
    if (idx >= totalCand) {
        return;
    }

    uint clusterIdx = b_cand.candIndices[idx];
    if (clusterIdx >= u_p2.limits.y) {
        return;
    }

    GpuClodCluster c = b_clusters.clusters[clusterIdx];
    uint pageId = c.meta.x;
    uint atlasSlot = (pageId < u_p2.limits.z) ? b_pageResident.slots[pageId] : 0xFFFFFFFFu;
    if (atlasSlot == 0xFFFFFFFFu) {
        return;
    }

    if (!isOccludedByCurrHiZ(c.sphere.xyz, c.sphere.w)) {
        uint slot = atomicAdd(b_p2Cmd.phase2Cmd[1], 1u);
        if (slot < u_p2.limits.x) {
            b_p2Inst.phase2Meta[slot] = uvec4(atlasSlot, c.meta.y, c.meta.z, c.meta.w);
        }
    }
}
