#version 450

layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(push_constant) uniform PushConstants {
    int u_srcWidth;
    int u_srcHeight;
    int u_dstWidth;
    int u_dstHeight;
    int u_isCopyMip0; // 1 = copy depth layer -> mip 0, 0 = conservative Reverse-Z min downsample
    int _pad0;
    int _pad1;
    int _pad2;
} pc;

layout(set = 0, binding = 0) uniform sampler2D u_srcDepth;
layout(set = 0, binding = 1, r32f) uniform writeonly image2D u_dstDepth;

void main() {
    ivec2 dstPx = ivec2(gl_GlobalInvocationID.xy);
    if (dstPx.x >= pc.u_dstWidth || dstPx.y >= pc.u_dstHeight) {
        return;
    }

    if (pc.u_isCopyMip0 != 0) {
        ivec2 srcPx = clamp(dstPx, ivec2(0), ivec2(pc.u_srcWidth - 1, pc.u_srcHeight - 1));
        float d = texelFetch(u_srcDepth, srcPx, 0).r;
        imageStore(u_dstDepth, dstPx, vec4(d, 0.0, 0.0, 0.0));
        return;
    }

    ivec2 maxSrc = ivec2(pc.u_srcWidth - 1, pc.u_srcHeight - 1);
    ivec2 base = dstPx * 2;

    float d00 = texelFetch(u_srcDepth, clamp(base + ivec2(0, 0), ivec2(0), maxSrc), 0).r;
    float d10 = texelFetch(u_srcDepth, clamp(base + ivec2(1, 0), ivec2(0), maxSrc), 0).r;
    float d01 = texelFetch(u_srcDepth, clamp(base + ivec2(0, 1), ivec2(0), maxSrc), 0).r;
    float d11 = texelFetch(u_srcDepth, clamp(base + ivec2(1, 1), ivec2(0), maxSrc), 0).r;
    float minD = min(min(d00, d10), min(d01, d11));

    // Conservative odd-edge extra taps for non-PoT viewports (e.g. 1280x720, 1920x1080)
    bool extraX = ((pc.u_srcWidth & 1) != 0) && (dstPx.x == pc.u_dstWidth - 1);
    bool extraY = ((pc.u_srcHeight & 1) != 0) && (dstPx.y == pc.u_dstHeight - 1);

    if (extraX) {
        float d20 = texelFetch(u_srcDepth, clamp(base + ivec2(2, 0), ivec2(0), maxSrc), 0).r;
        float d21 = texelFetch(u_srcDepth, clamp(base + ivec2(2, 1), ivec2(0), maxSrc), 0).r;
        minD = min(minD, min(d20, d21));
    }
    if (extraY) {
        float d02 = texelFetch(u_srcDepth, clamp(base + ivec2(0, 2), ivec2(0), maxSrc), 0).r;
        float d12 = texelFetch(u_srcDepth, clamp(base + ivec2(1, 2), ivec2(0), maxSrc), 0).r;
        minD = min(minD, min(d02, d12));
    }
    if (extraX && extraY) {
        float d22 = texelFetch(u_srcDepth, clamp(base + ivec2(2, 2), ivec2(0), maxSrc), 0).r;
        minD = min(minD, d22);
    }

    imageStore(u_dstDepth, dstPx, vec4(minD, 0.0, 0.0, 0.0));
}
