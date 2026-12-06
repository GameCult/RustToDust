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

float marchQuadMaxDepth(ivec2 mpx, ivec2 marchRes, ivec2 fullRes) {
    vec2 ratio = vec2(fullRes) / vec2(marchRes);
    ivec2 px0 = clamp(ivec2(floor(vec2(mpx) * ratio)), ivec2(0), fullRes - ivec2(1));
    ivec2 px1 = clamp(ivec2(ceil(vec2(mpx + ivec2(1)) * ratio)) - ivec2(1), px0, fullRes - ivec2(1));
    float dMax = 0.0;
    for (int sy = px0.y; sy <= px1.y; sy++) {
        for (int sx = px0.x; sx <= px1.x; sx++) {
            dMax = max(dMax, linearizeReverseZ(texelFetch(u_depthTex, ivec2(sx, sy), 0).r));
        }
    }
    return dMax;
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
        vec2 hCoord = (vec2(px) + vec2(0.5)) * scaleToMarch - vec2(0.5);
        ivec2 h0 = clamp(ivec2(floor(hCoord)), ivec2(0), marchRes - ivec2(1));
        ivec2 h1 = min(h0 + ivec2(1), marchRes - ivec2(1));

        ivec2 t0 = h0 / 16;
        ivec2 t1 = h1 / 16;
        if (all(equal(t0, t1))) {
            uint tileIdx = uint(t0.y) * tilesX + uint(t0.x);
            if (u_tiles.tiles[tileIdx].count == 0u) {
                return;
            }
        } else {
            uint anyCount =
                u_tiles.tiles[uint(t0.y) * tilesX + uint(t0.x)].count +
                u_tiles.tiles[uint(t0.y) * tilesX + uint(t1.x)].count +
                u_tiles.tiles[uint(t1.y) * tilesX + uint(t0.x)].count +
                u_tiles.tiles[uint(t1.y) * tilesX + uint(t1.x)].count;
            if (anyCount == 0u) {
                return;
            }
        }

        float dFull = linearizeReverseZ(texelFetch(u_depthTex, px, 0).r);
        vec2 f = clamp(hCoord - vec2(h0), vec2(0.0), vec2(1.0));

        float depthScale = max(0.45, 0.055 * dFull);
        vec4 volSum = vec4(0.0);
        float wSum = 0.0;
        float wRawSum = 0.0;
        float minMarchDepth = 1e9;

        ivec2 offsets[4] = ivec2[4](ivec2(0, 0), ivec2(1, 0), ivec2(0, 1), ivec2(1, 1));
        float spatialW[4] = float[4](
            (1.0 - f.x) * (1.0 - f.y),
            f.x * (1.0 - f.y),
            (1.0 - f.x) * f.y,
            f.x * f.y
        );

        for (int i = 0; i < 4; i++) {
            ivec2 hp = min(h0 + offsets[i], marchRes - ivec2(1));
            vec4 vSample = texelFetch(u_halfVolTex, hp, 0);
            float dMarch = marchQuadMaxDepth(hp, marchRes, fullRes);
            minMarchDepth = min(minMarchDepth, dMarch);
            float wDepth = exp(-abs(dFull - dMarch) / depthScale);
            float wRaw = spatialW[i] * wDepth;
            wRawSum += wRaw;
            float w = max(1e-5, wRaw);
            volSum += vSample * w;
            wSum += w;
        }

        // Thin foreground occluder (spark/edge strictly in front of ALL 4 march-res background depth taps):
        // do not smear background smoke over it
        if (wRawSum < 1e-3 && dFull < minMarchDepth * 0.92) {
            return;
        }

        vol = volSum / max(1e-5, wSum);
    }

    // Skip write when completely transparent
    if (vol.a > 0.999 && dot(vol.rgb, vol.rgb) < 1e-7) {
        return;
    }

    vec4 scene = imageLoad(u_colorImg, px);
    scene.rgb = scene.rgb * clamp(vol.a, 0.0, 1.0) + max(vol.rgb, vec3(0.0));
    imageStore(u_colorImg, px, scene);
}
