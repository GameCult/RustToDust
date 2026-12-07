#version 450

layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

// Zero-repack Track C RDLD v1 GPU layout:
//   M1 (rg16f):   (E[dy/dx], E[dy/dz])
//   M2 (rgba16f): (E[(dy/dx)^2], E[(dy/dz)^2], E[(dy/dx)*(dy/dz)], valid_ground)
layout(set = 0, binding = 0, rg16f) uniform writeonly image2D u_dst_m1;
layout(set = 0, binding = 1, rgba16f) uniform writeonly image2D u_dst_m2;
layout(set = 0, binding = 2) uniform sampler2D u_src_dem;
layout(set = 0, binding = 3) uniform sampler2D u_src_mask;
layout(set = 0, binding = 4, rg16f) uniform readonly image2D u_src_m1;
layout(set = 0, binding = 5, rgba16f) uniform readonly image2D u_src_m2;

layout(push_constant, std430) uniform LeadrBakeParams {
    vec4 demInfo;    // x=demMinY, y=demScaleSpan (0 => raw float DEM), z=domainSizeM, w=demGridRes
    uvec4 dims;      // x=dstW, y=dstH, z=srcW, w=srcH
    uvec4 mode;      // x=stage (0=BakeBaseFromDem, 1=DownsampleMip), y=subSamples, z=isOuterAlps, w=reserved
} u_params;

float sampleDemHeight(vec2 domainUv) {
    float gridRes = max(2.0, u_params.demInfo.w);
    vec2 clamped = clamp(domainUv, vec2(0.0), vec2(1.0));
    vec2 texUv = (clamped * (gridRes - 1.0) + 0.5) / gridRes;
    float raw = textureLod(u_src_dem, texUv, 0.0).r;
    return (u_params.demInfo.y > 0.0) ? (u_params.demInfo.x + raw * u_params.demInfo.y) : raw;
}

void main() {
    ivec2 gid = ivec2(gl_GlobalInvocationID.xy);
    int dstW = int(u_params.dims.x);
    int dstH = int(u_params.dims.y);
    if (gid.x >= dstW || gid.y >= dstH) {
        return;
    }

    if (u_params.mode.x == 0u) {
        // Stage 0: Bake mip 0 LEADR moments from DEM (+ calibrated outer Alps sub-grid variance prior)
        float domainSizeM = max(1.0, u_params.demInfo.z);
        float demGridRes = max(2.0, u_params.demInfo.w);
        float cellM = domainSizeM / float(dstW);
        float demStepM = domainSizeM / (demGridRes - 1.0);
        float diffStepM = max(0.5, demStepM);
        float diffStepUv = diffStepM / domainSizeM;

        int subN = max(1, int(u_params.mode.y));
        float invSub = 1.0 / float(subN);

        float sumSx = 0.0;
        float sumSy = 0.0;
        float sumSx2 = 0.0;
        float sumSy2 = 0.0;
        float sumSxsy = 0.0;

        for (int sy_i = 0; sy_i < subN; sy_i++) {
            float fy = (float(gid.y) + (float(sy_i) + 0.5) * invSub) / float(dstH);
            for (int sx_i = 0; sx_i < subN; sx_i++) {
                float fx = (float(gid.x) + (float(sx_i) + 0.5) * invSub) / float(dstW);
                vec2 uv = vec2(fx, fy);

                float hL = sampleDemHeight(uv - vec2(diffStepUv, 0.0));
                float hR = sampleDemHeight(uv + vec2(diffStepUv, 0.0));
                float hD = sampleDemHeight(uv - vec2(0.0, diffStepUv));
                float hU = sampleDemHeight(uv + vec2(0.0, diffStepUv));

                // Match RDLD v1 sign convention: sx = +dy/dx, sy = +dy/dz
                float sx = clamp((hR - hL) / (2.0 * diffStepM), -8.0, 8.0);
                float sy = clamp((hU - hD) / (2.0 * diffStepM), -8.0, 8.0);

                sumSx += sx;
                sumSy += sy;
                sumSx2 += sx * sx;
                sumSy2 += sy * sy;
                sumSxsy += sx * sy;
            }
        }

        float invCount = 1.0 / float(subN * subN);
        float eSx = sumSx * invCount;
        float eSy = sumSy * invCount;
        float eSx2 = sumSx2 * invCount;
        float eSy2 = sumSy2 * invCount;
        float eSxsy = sumSxsy * invCount;

        // Coarse outer Alps DEM (32m/px): inject calibrated sub-grid crag slope-variance prior
        if (u_params.mode.z != 0u || cellM >= 16.0) {
            vec2 centerUv = (vec2(gid) + 0.5) / vec2(float(dstW), float(dstH));
            vec4 om = textureLod(u_src_mask, centerUv, 0.0);
            float oWater = 1.0 - smoothstep(0.14, 0.46, om.a);
            float slopeMag = sqrt(eSx * eSx + eSy * eSy);
            float steepRock = clamp(max(om.r, smoothstep(0.28, 0.85, slopeMag)), 0.0, 1.0);
            float varPrior = mix(0.010, 0.145, steepRock) * (1.0 - oWater);
            eSx2 += varPrior;
            eSy2 += varPrior;
        }

        // Strict PSD guard
        eSx2 = max(eSx2, eSx * eSx);
        eSy2 = max(eSy2, eSy * eSy);
        float vx = max(0.0, eSx2 - eSx * eSx);
        float vy = max(0.0, eSy2 - eSy * eSy);
        float cxy = clamp(eSxsy - eSx * eSy, -sqrt(vx * vy), sqrt(vx * vy));
        eSxsy = eSx * eSy + cxy;

        imageStore(u_dst_m1, gid, vec4(eSx, eSy, 0.0, 0.0));
        imageStore(u_dst_m2, gid, vec4(eSx2, eSy2, eSxsy, 1.0));
        return;
    }

    // Stage 1: Exact linear 2x2 moment downsample (mip m-1 -> mip m)
    ivec2 srcMax = ivec2(int(u_params.dims.z) - 1, int(u_params.dims.w) - 1);
    ivec2 b = gid * 2;
    ivec2 p00 = clamp(b, ivec2(0), srcMax);
    ivec2 p10 = clamp(b + ivec2(1, 0), ivec2(0), srcMax);
    ivec2 p01 = clamp(b + ivec2(0, 1), ivec2(0), srcMax);
    ivec2 p11 = clamp(b + ivec2(1, 1), ivec2(0), srcMax);

    vec2 m1 = 0.25 * (
        imageLoad(u_src_m1, p00).xy +
        imageLoad(u_src_m1, p10).xy +
        imageLoad(u_src_m1, p01).xy +
        imageLoad(u_src_m1, p11).xy
    );
    vec4 m2 = 0.25 * (
        imageLoad(u_src_m2, p00) +
        imageLoad(u_src_m2, p10) +
        imageLoad(u_src_m2, p01) +
        imageLoad(u_src_m2, p11)
    );

    // Preserve positive-semidefinite covariance across float16 rounding
    m2.x = max(m2.x, m1.x * m1.x);
    m2.y = max(m2.y, m1.y * m1.y);
    float vx = max(0.0, m2.x - m1.x * m1.x);
    float vy = max(0.0, m2.y - m1.y * m1.y);
    float maxCxy = sqrt(vx * vy);
    float cxy = clamp(m2.z - m1.x * m1.y, -maxCxy, maxCxy);
    m2.z = m1.x * m1.y + cxy;
    m2.w = clamp(m2.w, 0.0, 1.0);

    imageStore(u_dst_m1, gid, vec4(m1, 0.0, 0.0));
    imageStore(u_dst_m2, gid, m2);
}
