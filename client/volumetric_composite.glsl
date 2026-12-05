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

float halfQuadMaxDepth(ivec2 hpx, ivec2 fullRes) {
    ivec2 basePx = hpx * 2;
    float dMax = 0.0;
    for (int dy = 0; dy < 2; dy++) {
        for (int dx = 0; dx < 2; dx++) {
            ivec2 sp = min(basePx + ivec2(dx, dy), fullRes - ivec2(1));
            dMax = max(dMax, linearizeReverseZ(texelFetch(u_depthTex, sp, 0).r));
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

    // Empty-tile fast exit: coherent across the 16x16 workgroup (32x32 full-res tile)
    ivec2 tileCoord = px / 32;
    uint tileIdx = uint(tileCoord.y) * u_frame.tileGridParams.z + uint(tileCoord.x);
    if (u_tiles.tiles[tileIdx].count == 0u) {
        return;
    }

    ivec2 halfRes = ivec2(u_frame.tileGridParams.xy);
    float dFull = linearizeReverseZ(texelFetch(u_depthTex, px, 0).r);

    // 2x2 depth-aware bilateral upsample from half-res volumetric buffer
    vec2 hCoord = (vec2(px) + vec2(0.5)) * 0.5 - vec2(0.5);
    ivec2 h0 = clamp(ivec2(floor(hCoord)), ivec2(0), halfRes - ivec2(1));
    vec2 f = clamp(hCoord - vec2(h0), vec2(0.0), vec2(1.0));

    float depthScale = max(0.45, 0.055 * dFull);
    vec4 volSum = vec4(0.0);
    float wSum = 0.0;
    float wRawSum = 0.0;
    float minHalfDepth = 1e9;

    ivec2 offsets[4] = ivec2[4](ivec2(0, 0), ivec2(1, 0), ivec2(0, 1), ivec2(1, 1));
    float spatialW[4] = float[4](
        (1.0 - f.x) * (1.0 - f.y),
        f.x * (1.0 - f.y),
        (1.0 - f.x) * f.y,
        f.x * f.y
    );

    for (int i = 0; i < 4; i++) {
        ivec2 hp = min(h0 + offsets[i], halfRes - ivec2(1));
        vec4 vSample = texelFetch(u_halfVolTex, hp, 0);
        float dHalf = halfQuadMaxDepth(hp, fullRes);
        minHalfDepth = min(minHalfDepth, dHalf);
        float wDepth = exp(-abs(dFull - dHalf) / depthScale);
        float wRaw = spatialW[i] * wDepth;
        wRawSum += wRaw;
        float w = max(1e-5, wRaw);
        volSum += vSample * w;
        wSum += w;
    }

    // Thin foreground occluder (spark/edge strictly in front of ALL 4 half-res background depth taps):
    // do not smear background smoke over it
    if (wRawSum < 1e-3 && dFull < minHalfDepth * 0.92) {
        return;
    }

    vec4 vol = volSum / max(1e-5, wSum);
    // Skip write when completely transparent
    if (vol.a > 0.999 && dot(vol.rgb, vol.rgb) < 1e-7) {
        return;
    }

    vec4 scene = imageLoad(u_colorImg, px);
    scene.rgb = scene.rgb * clamp(vol.a, 0.0, 1.0) + max(vol.rgb, vec3(0.0));
    imageStore(u_colorImg, px, scene);
}
