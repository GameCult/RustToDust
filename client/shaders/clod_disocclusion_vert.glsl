#version 450

layout(location = 0) out vec3 v_worldPos;
layout(location = 1) out vec3 v_worldNormal;
layout(location = 2) out vec2 v_uv;
layout(location = 3) out vec4 v_mask;
layout(location = 4) out vec3 v_tangent;
layout(location = 5) out vec3 v_bitangent;

layout(set = 0, binding = 0, std140) uniform DisoccFrameUbo {
    mat4 viewProj;
    vec4 camPosTime;
    vec4 boundsMin;
    vec4 boundsSize;
    vec4 sunDirEnergy;
    vec4 sunColorHorizon;
    vec4 liveAtmoParams;       // x=skyExposure, y=nightFactor, z=mapSizeM, w=unused
    vec4 weatherSurfaceParams; // x=wetness, y=snowCover, z=snowLineY, w=weatherTime
    vec4 layerMeans0;
    vec4 layerMeans1;
    vec4 layerMeans2;
    vec4 layerMeans6;
    vec4 layerWorldScales;
} u_frame;

layout(set = 0, binding = 1, std430) readonly buffer Phase2InstBuf {
    uvec4 phase2Meta[];
} b_p2Inst;

layout(set = 0, binding = 2) uniform usampler2D u_pageAtlas;

vec3 decodeOctNormal(int qx, int qy) {
    float ox = clamp(float(qx) / 127.0, -1.0, 1.0);
    float oy = clamp(float(qy) / 127.0, -1.0, 1.0);
    float nz = 1.0 - abs(ox) - abs(oy);
    if (nz < 0.0) {
        float oldOx = ox;
        ox = (1.0 - abs(oy)) * (oldOx >= 0.0 ? 1.0 : -1.0);
        oy = (1.0 - abs(oldOx)) * (oy >= 0.0 ? 1.0 : -1.0);
    }
    vec3 n = vec3(ox, oy, nz);
    float len2 = dot(n, n);
    return (len2 > 1e-12) ? (n * inversesqrt(len2)) : vec3(0.0, 1.0, 0.0);
}

uint fetchLocalIndex(uint pageSlot, uint idxBaseTexel, uint byteIdx, uint vertCount) {
    uint tOff = byteIdx >> 3u;
    uint wOff = (byteIdx >> 1u) & 3u;
    uint bOff = byteIdx & 1u;
    uvec4 t = texelFetch(u_pageAtlas, ivec2(int(idxBaseTexel + tOff), int(pageSlot)), 0);
    uint u16 = (wOff == 0u) ? t.x : ((wOff == 1u) ? t.y : ((wOff == 2u) ? t.z : t.w));
    uint idx = (u16 >> (bOff * 8u)) & 0xFFu;
    return min(idx, vertCount - 1u);
}

void fetchVertex(
    uint pageSlot,
    uint baseTexel,
    uint localVert,
    out vec3 outPos,
    out vec3 outNrm,
    out vec2 outUv,
    out vec4 outMask
) {
    int tx = int(baseTexel + localVert * 2u);
    uvec4 raw0 = texelFetch(u_pageAtlas, ivec2(tx, int(pageSlot)), 0);
    uvec4 raw1 = texelFetch(u_pageAtlas, ivec2(tx + 1, int(pageSlot)), 0);

    float qx = float(raw0.x) * (1.0 / 65535.0);
    float qy = float(raw0.y) * (1.0 / 65535.0);
    float qz = float(raw0.z) * (1.0 / 65535.0);
    outPos = u_frame.boundsMin.xyz + vec3(qx, qy, qz) * u_frame.boundsSize.xyz;

    int octX = int(raw0.w & 0xFFu);
    if (octX >= 128) octX -= 256;
    int octY = int((raw0.w >> 8u) & 0xFFu);
    if (octY >= 128) octY -= 256;
    outNrm = decodeOctNormal(octX, octY);

    outUv = unpackHalf2x16(raw1.x | (raw1.y << 16u));

    outMask = vec4(
        float(raw1.z & 0xFFu),
        float((raw1.z >> 8u) & 0xFFu),
        float(raw1.w & 0xFFu),
        float((raw1.w >> 8u) & 0xFFu)
    ) * (1.0 / 255.0);
}

void main() {
    uvec4 meta = b_p2Inst.phase2Meta[gl_InstanceIndex];
    uint pageSlot = meta.x;
    uint baseTexel = meta.y;
    uint triCount = meta.z;
    uint packedW = meta.w;
    uint vertCount = max(1u, (packedW >> 8u) & 0xFFu);
    uint clodFlags = (packedW >> 16u) & 0xFFu;
    bool ccwWinding = (clodFlags & 4u) != 0u;

    uint vid = uint(gl_VertexIndex);
    uint triIdx = vid / 3u;
    uint corner = vid - triIdx * 3u;

    // Finite degenerate collapse for padded triangles beyond triCount (never NaN)
    if (triIdx >= triCount) {
        vec3 p0, n0;
        vec2 uv0;
        vec4 m0;
        fetchVertex(pageSlot, baseTexel, 0u, p0, n0, uv0, m0);
        v_worldPos = p0;
        v_worldNormal = vec3(0.0, 1.0, 0.0);
        v_uv = vec2(0.0);
        v_mask = vec4(0.0, 1.0, 1.0, 1.0);
        v_tangent = vec3(1.0, 0.0, 0.0);
        v_bitangent = vec3(0.0, 0.0, 1.0);
        gl_Position = u_frame.viewProj * vec4(p0, 1.0);
        return;
    }

    // Soul Fix #3: swap corners 1 <-> 2 when source winding is CCW
    if (ccwWinding && corner != 0u) {
        corner = 3u - corner;
    }

    uint idxBaseTexel = baseTexel + vertCount * 2u;
    uint i0 = fetchLocalIndex(pageSlot, idxBaseTexel, triIdx * 3u + 0u, vertCount);
    uint i1 = fetchLocalIndex(pageSlot, idxBaseTexel, triIdx * 3u + 1u, vertCount);
    uint i2 = fetchLocalIndex(pageSlot, idxBaseTexel, triIdx * 3u + 2u, vertCount);

    vec3 p0, n0, p1, n1, p2, n2;
    vec2 uv0, uv1, uv2;
    vec4 m0, m1, m2;
    fetchVertex(pageSlot, baseTexel, i0, p0, n0, uv0, m0);
    fetchVertex(pageSlot, baseTexel, i1, p1, n1, uv1, m1);
    fetchVertex(pageSlot, baseTexel, i2, p2, n2, uv2, m2);

    vec3 pos = (corner == 0u) ? p0 : ((corner == 1u) ? p1 : p2);
    vec3 N = (corner == 0u) ? n0 : ((corner == 1u) ? n1 : n2);
    vec2 uv = (corner == 0u) ? uv0 : ((corner == 1u) ? uv1 : uv2);
    vec4 mask = (corner == 0u) ? m0 : ((corner == 1u) ? m1 : m2);

    // Exact (T, B) Jacobian matching hero_cliff_tess_tes.glsl:57-95
    vec3 dp1 = p1 - p0;
    vec3 dp2 = p2 - p0;
    vec2 duv1 = uv1 - uv0;
    vec2 duv2 = uv2 - uv0;
    float det = duv1.x * duv2.y - duv1.y * duv2.x;

    vec3 T;
    vec3 B;
    if (abs(det) >= 1e-6) {
        float invDet = 1.0 / det;
        vec3 tRaw = (dp1 * duv2.y - dp2 * duv1.y) * invDet;
        vec3 bRaw = (dp2 * duv1.x - dp1 * duv2.x) * invDet;

        vec3 tOrtho = tRaw - N * dot(tRaw, N);
        float tLen2 = dot(tOrtho, tOrtho);
        if (tLen2 > 1e-8) {
            T = tOrtho * inversesqrt(tLen2);
            vec3 bOrtho = bRaw - N * dot(bRaw, N) - T * dot(bRaw, T);
            float bLen2 = dot(bOrtho, bOrtho);
            if (bLen2 > 1e-8) {
                B = bOrtho * inversesqrt(bLen2);
            } else {
                vec3 bCross = cross(N, T);
                float bcLen2 = dot(bCross, bCross);
                B = (bcLen2 > 1e-8) ? (bCross * inversesqrt(bcLen2)) : vec3(0.0, 1.0, 0.0);
                if (dot(B, bRaw) < 0.0) {
                    B = -B;
                }
            }
        } else {
            vec3 ref = (abs(N.y) < 0.9) ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
            T = normalize(cross(ref, N));
            B = normalize(cross(N, T));
        }
    } else {
        vec3 ref = (abs(N.y) < 0.9) ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
        T = normalize(cross(ref, N));
        B = normalize(cross(N, T));
    }

    v_worldPos = pos;
    v_worldNormal = N;
    v_uv = uv;
    v_mask = mask;
    v_tangent = T;
    v_bitangent = B;
    gl_Position = u_frame.viewProj * vec4(pos, 1.0);
}
