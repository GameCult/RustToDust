#version 450

layout(local_size_x = 8, local_size_y = 8, local_size_z = 8) in;

layout(set = 0, binding = 0, rgba8) uniform writeonly image3D u_outImg;

layout(push_constant, std430) uniform BakePush {
    uvec4 modeDim; // x = mode (0: 128^3 shape, 1: 32^3 detail), y = dim
} u_push;

uint hashU32(uint x) {
    x ^= x >> 16u;
    x *= 0x7FEB352Du;
    x ^= x >> 15u;
    x *= 0x846CA68Bu;
    x ^= x >> 16u;
    return x;
}

vec3 hash33(ivec3 p) {
    uint h0 = hashU32(uint(p.x) * 374761393u + uint(p.y) * 668265263u + uint(p.z) * 2147483647u + 0x9E3779B9u);
    uint h1 = hashU32(h0 ^ 0x85EBCA6Bu);
    uint h2 = hashU32(h1 ^ 0xC2B2AE35u);
    return vec3(
        float(h0 & 0x00FFFFFFu) / 16777216.0,
        float(h1 & 0x00FFFFFFu) / 16777216.0,
        float(h2 & 0x00FFFFFFu) / 16777216.0
    );
}

vec3 grad3(ivec3 p, int period) {
    ivec3 wrapped = ((p % period) + period) % period;
    vec3 r = hash33(wrapped) * 2.0 - 1.0;
    float l2 = dot(r, r);
    return l2 > 1e-5 ? r * inversesqrt(l2) : vec3(1.0, 0.0, 0.0);
}

float perlin3d(vec3 uv, int period) {
    vec3 p = uv * float(period);
    ivec3 i = ivec3(floor(p));
    vec3 f = fract(p);
    vec3 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);

    float n000 = dot(grad3(i + ivec3(0, 0, 0), period), f - vec3(0.0, 0.0, 0.0));
    float n100 = dot(grad3(i + ivec3(1, 0, 0), period), f - vec3(1.0, 0.0, 0.0));
    float n010 = dot(grad3(i + ivec3(0, 1, 0), period), f - vec3(0.0, 1.0, 0.0));
    float n110 = dot(grad3(i + ivec3(1, 1, 0), period), f - vec3(1.0, 1.0, 0.0));
    float n001 = dot(grad3(i + ivec3(0, 0, 1), period), f - vec3(0.0, 0.0, 1.0));
    float n101 = dot(grad3(i + ivec3(1, 0, 1), period), f - vec3(1.0, 0.0, 1.0));
    float n011 = dot(grad3(i + ivec3(0, 1, 1), period), f - vec3(0.0, 1.0, 1.0));
    float n111 = dot(grad3(i + ivec3(1, 1, 1), period), f - vec3(1.0, 1.0, 1.0));

    float nx00 = mix(n000, n100, u.x);
    float nx10 = mix(n010, n110, u.x);
    float nx01 = mix(n001, n101, u.x);
    float nx11 = mix(n011, n111, u.x);
    float nxy0 = mix(nx00, nx10, u.y);
    float nxy1 = mix(nx01, nx11, u.y);
    return clamp(0.5 + 0.5 * mix(nxy0, nxy1, u.z) * 1.25, 0.0, 1.0);
}

float worley3d(vec3 uv, int period) {
    vec3 p = uv * float(period);
    ivec3 cell = ivec3(floor(p));
    vec3 frac = fract(p);
    float minD2 = 10.0;

    for (int dz = -1; dz <= 1; dz++) {
        for (int dy = -1; dy <= 1; dy++) {
            for (int dx = -1; dx <= 1; dx++) {
                ivec3 nb = cell + ivec3(dx, dy, dz);
                ivec3 wrapped = ((nb % period) + period) % period;
                vec3 jitter = hash33(wrapped + ivec3(period * 17));
                vec3 diff = vec3(float(dx), float(dy), float(dz)) + jitter - frac;
                minD2 = min(minD2, dot(diff, diff));
            }
        }
    }
    return clamp(1.0 - sqrt(minD2) * 1.12, 0.0, 1.0);
}

float remap01(float val, float oldMin, float oldMax) {
    return clamp((val - oldMin) / max(1e-4, oldMax - oldMin), 0.0, 1.0);
}

void main() {
    ivec3 g = ivec3(gl_GlobalInvocationID.xyz);
    int dim = int(u_push.modeDim.y);
    if (any(greaterThanEqual(g, ivec3(dim)))) {
        return;
    }

    vec3 uv = (vec3(g) + 0.5) / float(dim);

    if (u_push.modeDim.x == 0u) {
        float pfbm = perlin3d(uv, 4) * 0.52 + perlin3d(uv, 8) * 0.30 + perlin3d(uv, 16) * 0.18;
        pfbm = smoothstep(0.18, 0.82, pfbm);
        float w4 = worley3d(uv, 4);
        float w8 = worley3d(uv, 8);
        float w16 = worley3d(uv, 16);
        float perlinWorley = remap01(pfbm, (1.0 - w4) * 0.62, 1.0);
        imageStore(u_outImg, g, vec4(perlinWorley, w4, w8, w16));
    } else {
        float w4 = worley3d(uv, 4);
        float w8 = worley3d(uv, 8);
        float w16 = worley3d(uv, 16);
        imageStore(u_outImg, g, vec4(w4, w8, w16, 1.0));
    }
}
