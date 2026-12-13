#version 450

layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(set = 0, binding = 0, r16f) uniform writeonly image2D u_dst_h_occ;
layout(set = 0, binding = 1, r16f) uniform readonly image2D u_src_h_occ_mip;
layout(set = 0, binding = 2, rgba8) uniform writeonly image2D u_dst_sky_vis;
layout(set = 0, binding = 3) uniform sampler2D u_h_occ_sampler;
layout(set = 0, binding = 4) uniform sampler2D u_base_dem_sampler;
layout(set = 0, binding = 5, std430) readonly buffer TilePatch {
    uint packed_halves[];
} u_patch;

layout(push_constant, std430) uniform BakeParams {
    vec4 mapInfo;   // x = originX (-halfMap), y = originZ (-halfMap), z = invMapSize, w = texelSizeM
    ivec4 rect;     // x = rectMinX, y = rectMinZ, z = rectW, w = rectH
    uvec4 dims;     // x = stage (0=ScatterTile, 1=MaxMipDownsample, 2=HorizonBake), y = fullW, z = srcW, w = srcH
} u_params;

float march_ray(vec2 wp_xz, float h_ref, vec2 dir) {
    const float RADII[7] = float[](3.0, 6.0, 12.0, 22.0, 36.0, 56.0, 80.0);
    const float MIPS[7]  = float[](0.0, 0.5,  1.5,  2.5,  3.0,  3.5,  4.0);
    float max_sin = 0.0;
    for (int i = 0; i < 7; i++) {
        float r = RADII[i];
        vec2 uv = (wp_xz + dir * r - u_params.mapInfo.xy) * u_params.mapInfo.z;
        float h_s = textureLod(u_h_occ_sampler, clamp(uv, vec2(0.0), vec2(1.0)), MIPS[i]).r;
        float dh = max(0.0, h_s - h_ref);
        max_sin = max(max_sin, dh * inversesqrt(dh * dh + r * r));
    }
    return max_sin;
}

void main() {
    ivec2 local = ivec2(gl_GlobalInvocationID.xy);
    if (local.x >= u_params.rect.z || local.y >= u_params.rect.w) {
        return;
    }

    uint stage = u_params.dims.x;
    ivec2 gid = u_params.rect.xy + local;

    if (stage == 0u) {
        // Stage 0: Scatter 96x96 R16F tile patch from 18 KiB SSBO into H_occ mip 0
        int idx = local.y * u_params.rect.z + local.x;
        vec2 pair = unpackHalf2x16(u_patch.packed_halves[idx >> 1]);
        float h = ((idx & 1) == 0) ? pair.x : pair.y;
        imageStore(u_dst_h_occ, gid, vec4(h, 0.0, 0.0, 0.0));
        return;
    }

    if (stage == 1u) {
        // Stage 1: 2x2 max-pooled mip downsample (mip m-1 -> mip m)
        ivec2 srcMax = ivec2(int(u_params.dims.z) - 1, int(u_params.dims.w) - 1);
        ivec2 b = gid * 2;
        float h00 = imageLoad(u_src_h_occ_mip, clamp(b, ivec2(0), srcMax)).r;
        float h10 = imageLoad(u_src_h_occ_mip, clamp(b + ivec2(1, 0), ivec2(0), srcMax)).r;
        float h01 = imageLoad(u_src_h_occ_mip, clamp(b + ivec2(0, 1), ivec2(0), srcMax)).r;
        float h11 = imageLoad(u_src_h_occ_mip, clamp(b + ivec2(1, 1), ivec2(0), srcMax)).r;
        float hmax = max(max(h00, h10), max(h01, h11));
        imageStore(u_dst_h_occ, gid, vec4(hmax, 0.0, 0.0, 0.0));
        return;
    }

    // Stage 2: 4-quadrant 8-ray horizon-angle cone marching over H_occ mip pyramid
    vec2 wp_xz = u_params.mapInfo.xy + (vec2(gid) + 0.5) * u_params.mapInfo.w;
    vec2 self_uv = (vec2(gid) + 0.5) / float(u_params.dims.y);
    float h_ref = textureLod(u_base_dem_sampler, self_uv, 0.0).r + 1.5;

    const float C225 = 0.92387953; // cos(22.5 deg)
    const float S225 = 0.38268343; // sin(22.5 deg)

    float e0 = march_ray(wp_xz, h_ref, vec2( C225, -S225));
    float e1 = march_ray(wp_xz, h_ref, vec2( C225,  S225));
    float w0 = march_ray(wp_xz, h_ref, vec2(-C225, -S225));
    float w1 = march_ray(wp_xz, h_ref, vec2(-C225,  S225));
    float s0 = march_ray(wp_xz, h_ref, vec2(-S225,  C225));
    float s1 = march_ray(wp_xz, h_ref, vec2( S225,  C225));
    float n0 = march_ray(wp_xz, h_ref, vec2(-S225, -C225));
    float n1 = march_ray(wp_xz, h_ref, vec2( S225, -C225));

    float sin_E = sqrt(0.5 * (e0 * e0 + e1 * e1));
    float sin_W = sqrt(0.5 * (w0 * w0 + w1 * w1));
    float sin_S = sqrt(0.5 * (s0 * s0 + s1 * s1));
    float sin_N = sqrt(0.5 * (n0 * n0 + n1 * n1));

    imageStore(u_dst_sky_vis, gid, vec4(sin_E, sin_W, sin_S, sin_N));
}
