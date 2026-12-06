#version 450

layout(local_size_x = 16, local_size_y = 16, local_size_z = 1) in;

#define MAX_TILE_EMITTERS 24u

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
} u_frame;

layout(set = 0, binding = 1) uniform sampler2D u_depthTex;
layout(set = 0, binding = 2) uniform sampler2D u_halfVolTex;
layout(set = 0, binding = 3, rgba16f) uniform image2D u_colorImg;
layout(set = 0, binding = 4, std430) readonly buffer TileBuffer {
    TileData tiles[];
} u_tiles;

float linearizeReverseZ(float rawDepth) {
    if (rawDepth <= 0.0) {
        return u_frame.viewportInfo.z;
    }
    float zN = u_frame.ambientColorFog.w;
    float zF = u_frame.viewportInfo.z;
    return (zN * zF) / max(1e-5, zN + rawDepth * (zF - zN));
}

void main() {
    ivec2 fullRes = ivec2(u_frame.viewportInfo.xy);
    ivec2 px = ivec2(gl_GlobalInvocationID.xy);
    if (any(greaterThanEqual(px, fullRes))) {
        return;
    }

    ivec2 marchRes = ivec2(u_frame.tileGridParams.xy);
    uint tilesX = u_frame.tileGridParams.z;
    bool isFullRes = u_frame.qualityParams.z != 0u;

    vec4 vol;
    if (isFullRes) {
        ivec2 tileCoord = px / 16;
        uint tileIdx = uint(tileCoord.y) * tilesX + uint(tileCoord.x);
        if (u_tiles.tiles[tileIdx].count == 0u) {
            return;
        }
        // Direct 1:1 full-res sample bypassing 2x2 bilateral upsample
        vol = texelFetch(u_halfVolTex, min(px, marchRes - ivec2(1)), 0);
    } else {
        vec2 scaleToMarch = vec2(marchRes) / vec2(fullRes);
        vec2 halfCoord = (vec2(px) + 0.5) * scaleToMarch - 0.5;
        ivec2 baseHalf = clamp(ivec2(round(halfCoord)), ivec2(0), marchRes - ivec2(1));

        ivec2 tMin = clamp(baseHalf - ivec2(1), ivec2(0), marchRes - ivec2(1)) / 16;
        ivec2 tMax = clamp(baseHalf + ivec2(1), ivec2(0), marchRes - ivec2(1)) / 16;
        if (all(equal(tMin, tMax))) {
            uint tileIdx = uint(tMin.y) * tilesX + uint(tMin.x);
            if (u_tiles.tiles[tileIdx].count == 0u) {
                return;
            }
        } else {
            uint anyCount =
                u_tiles.tiles[uint(tMin.y) * tilesX + uint(tMin.x)].count +
                u_tiles.tiles[uint(tMin.y) * tilesX + uint(tMax.x)].count +
                u_tiles.tiles[uint(tMax.y) * tilesX + uint(tMin.x)].count +
                u_tiles.tiles[uint(tMax.y) * tilesX + uint(tMax.x)].count;
            if (anyCount == 0u) {
                return;
            }
        }

        float centerDepth = texelFetch(u_depthTex, px, 0).r;
        float dFull = linearizeReverseZ(centerDepth);
        vec4 accum = vec4(0.0);
        float wSum = 0.0;
        float minMarchDepth = 1e9;

        for (int oy = -1; oy <= 1; ++oy) {
            for (int ox = -1; ox <= 1; ++ox) {
                ivec2 sp = clamp(baseHalf + ivec2(ox, oy), ivec2(0), marchRes - ivec2(1));
                ivec2 fullTap = clamp(ivec2(round((vec2(sp) + 0.5) / scaleToMarch - 0.5)), ivec2(0), fullRes - ivec2(1));
                float halfD = texelFetch(u_depthTex, fullTap, 0).r;
                minMarchDepth = min(minMarchDepth, linearizeReverseZ(halfD));
                float dDiff = abs(halfD - centerDepth) / max(centerDepth, 1e-4);
                float depthW = exp(-dDiff * 48.0);
                float gaussW = (ox == 0 && oy == 0) ? 0.25 : ((abs(ox) + abs(oy) == 1) ? 0.125 : 0.0625);
                float w = depthW * gaussW;
                accum += texelFetch(u_halfVolTex, sp, 0) * w;
                wSum += w;
            }
        }

        // Thin foreground occluder strictly in front of all 3x3 taps: preserve crisp edge
        if (wSum < 1e-3 && dFull < minMarchDepth * 0.92) {
            return;
        }

        vol = (wSum > 1e-5) ? (accum / wSum) : texelFetch(u_halfVolTex, baseHalf, 0);
    }

    // Skip write when completely transparent
    if (vol.a > 0.999 && dot(vol.rgb, vol.rgb) < 1e-7) {
        return;
    }

    vec4 scene = imageLoad(u_colorImg, px);
    scene.rgb = scene.rgb * clamp(vol.a, 0.0, 1.0) + max(vol.rgb, vec3(0.0));
    imageStore(u_colorImg, px, scene);
}
