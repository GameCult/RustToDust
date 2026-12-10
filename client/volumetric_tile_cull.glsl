#version 450

layout(local_size_x = 16, local_size_y = 16, local_size_z = 1) in;

#define MAX_TILE_EMITTERS 24u

struct VolumetricEmitter {
    vec4 posRadius;
    vec4 endRadiusTemp;
    vec4 params;
    vec4 tintSoftness;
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
} u_frame;

layout(set = 0, binding = 1, std430) readonly buffer EmitterBuffer {
    VolumetricEmitter emitters[];
} u_emitters;

layout(set = 0, binding = 2, std430) writeonly buffer TileBuffer {
    TileData tiles[];
} u_tiles;

layout(set = 0, binding = 3) uniform sampler2D u_depthTex;

shared uint sMinDepthBits;
shared uint sMaxDepthBits;
shared uint sTileCount;
shared uint sKeys[128];

float linearizeReverseZ(float rawDepth) {
    if (rawDepth <= 0.0) {
        return u_frame.viewportInfo.z;
    }
    float zN = u_frame.ambientColorFog.w;
    float zF = u_frame.viewportInfo.z;
    return (zN * zF) / max(1e-5, zN + rawDepth * (zF - zN));
}

void main() {
    uint tid = gl_LocalInvocationIndex;
    ivec2 tileCoord = ivec2(gl_WorkGroupID.xy);
    uint tilesX = u_frame.tileGridParams.z;
    uint tileIdx = uint(tileCoord.y) * tilesX + uint(tileCoord.x);

    if (tid == 0u) {
        sMinDepthBits = 0x7F7FFFFFu;
        sMaxDepthBits = 0u;
        sTileCount = 0u;
    }
    if (tid < 128u) {
        sKeys[tid] = 0xFFFFFFFFu;
    }
    memoryBarrierShared();
    barrier();

    ivec2 marchRes = ivec2(u_frame.tileGridParams.xy);
    ivec2 fullRes = ivec2(u_frame.viewportInfo.xy);
    ivec2 mx = ivec2(gl_GlobalInvocationID.xy);
    bool isFullRes = u_frame.qualityParams.z != 0u;

    float dMin = u_frame.viewportInfo.z;
    float dMax = 0.0;
    if (all(lessThan(mx, marchRes))) {
        if (isFullRes) {
            ivec2 sp = min(mx, fullRes - ivec2(1));
            float linD = linearizeReverseZ(texelFetch(u_depthTex, sp, 0).r);
            dMin = linD;
            dMax = linD;
        } else {
            vec2 ratio = vec2(fullRes) / vec2(marchRes);
            ivec2 px0 = clamp(ivec2(floor(vec2(mx) * ratio)), ivec2(0), fullRes - ivec2(1));
            ivec2 px1 = clamp(ivec2(ceil(vec2(mx + ivec2(1)) * ratio)) - ivec2(1), px0, fullRes - ivec2(1));
            for (int sy = px0.y; sy <= px1.y; sy++) {
                for (int sx = px0.x; sx <= px1.x; sx++) {
                    float rawD = texelFetch(u_depthTex, ivec2(sx, sy), 0).r;
                    float linD = linearizeReverseZ(rawD);
                    dMin = min(dMin, linD);
                    dMax = max(dMax, linD);
                }
            }
        }
        atomicMin(sMinDepthBits, floatBitsToUint(max(0.0, dMin)));
        atomicMax(sMaxDepthBits, floatBitsToUint(max(0.0, dMax)));
    }
    memoryBarrierShared();
    barrier();

    float tileMinDepth = uintBitsToFloat(sMinDepthBits);
    float tileMaxDepth = uintBitsToFloat(sMaxDepthBits);
    if (tileMaxDepth <= 0.0) {
        tileMaxDepth = u_frame.viewportInfo.z;
    }

    // Tile frustum bounds padded by 1 march texel for 3x3 bilateral reach & subpixel TAA jitter
    vec2 uv0 = max(vec2(0.0), vec2(tileCoord * 16 - ivec2(1)) / vec2(marchRes));
    vec2 uv1 = min(vec2(1.0), vec2((tileCoord + ivec2(1)) * 16 + ivec2(1)) / vec2(marchRes));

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

    uint emitterCount = min(uint(max(0.0, u_frame.viewportInfo.w + 0.5)), 128u);
    if (tid < emitterCount) {
        VolumetricEmitter em = u_emitters.emitters[tid];
        float rA = em.posRadius.w;
        float rB = em.params.y;
        float rBound = max(rA, rB) * 1.95;

        vec3 wA = em.posRadius.xyz - u_frame.camPosTime.xyz;
        vec3 wB = em.endRadiusTemp.xyz - u_frame.camPosTime.xyz;

        vec3 camR = u_frame.camRightAspect.xyz;
        vec3 camU = u_frame.camUpTanHalfFov.xyz;
        vec3 camF = u_frame.camFwdNearFar.xyz;

        // View-space coordinates: +X right, +Y up, -Z forward
        vec3 vA = vec3(dot(wA, camR), dot(wA, camU), -dot(wA, camF));
        vec3 vB = vec3(dot(wB, camR), dot(wB, camU), -dot(wB, camF));

        float dMinEm = min(-vA.z - rBound, -vB.z - rBound);
        float dMaxEm = max(-vA.z + rBound, -vB.z + rBound);

        // Reject only behind camera or completely behind tileMaxDepth (NEVER clip against tileMinDepth!)
        bool visible = (dMaxEm > 0.0) && (dMinEm < tileMaxDepth);
        if (visible) {
            if (dot(vA, nLeft) > rBound && dot(vB, nLeft) > rBound) visible = false;
            else if (dot(vA, nRight) > rBound && dot(vB, nRight) > rBound) visible = false;
            else if (dot(vA, nTop) > rBound && dot(vB, nTop) > rBound) visible = false;
            else if (dot(vA, nBot) > rBound && dot(vB, nBot) > rBound) visible = false;
        }

        if (visible) {
            vec3 ab = vB - vA;
            float ab2 = dot(ab, ab);
            float segT = ab2 > 1e-5 ? clamp(dot(-vA, ab) / ab2, 0.0, 1.0) : 0.0;
            vec3 closest = vA + ab * segT;
            float tMinConservative = max(0.0, length(closest) - rBound);
            uint packedKey = (floatBitsToUint(tMinConservative) & 0xFFFFFF80u) | (tid & 0x7Fu);
            uint slot = atomicAdd(sTileCount, 1u);
            if (slot < 128u) {
                sKeys[slot] = packedKey;
            }
        }
    }
    memoryBarrierShared();
    barrier();

    // Adaptive Bitonic sort (skip when <= 1; sort smallest power-of-2 >= count up to 128)
    uint count = sTileCount;
    if (count > 1u) {
        uint sortN = count <= 16u ? 16u : (count <= 32u ? 32u : (count <= 64u ? 64u : 128u));
        for (uint k = 2u; k <= sortN; k <<= 1u) {
            for (uint j = k >> 1u; j > 0u; j >>= 1u) {
                if (tid < sortN) {
                    uint ixj = tid ^ j;
                    if (ixj > tid) {
                        bool ascending = ((tid & k) == 0u);
                        uint a = sKeys[tid];
                        uint b = sKeys[ixj];
                        if ((a > b) == ascending) {
                            sKeys[tid] = b;
                            sKeys[ixj] = a;
                        }
                    }
                }
                memoryBarrierShared();
                barrier();
            }
        }
    }

    if (tid == 0u) {
        uint outCount = min(sTileCount, MAX_TILE_EMITTERS);
        u_tiles.tiles[tileIdx].count = outCount;
        u_tiles.tiles[tileIdx].minDepth = tileMinDepth;
        u_tiles.tiles[tileIdx].maxDepth = tileMaxDepth;
        u_tiles.tiles[tileIdx]._pad = 0u;
    }
    if (tid < MAX_TILE_EMITTERS) {
        u_tiles.tiles[tileIdx].packedKeys[tid] = sKeys[tid];
    }
}
