#version 450

layout(location = 0) out vec3 v_worldPos;
layout(location = 1) out vec3 v_worldNormal;
layout(location = 2) flat out int v_palId;
layout(location = 3) out float v_edgeAo;
layout(location = 4) flat out vec3 v_roofOrthoLin;
layout(location = 5) flat out int v_hasRoofOrtho;
layout(location = 6) flat out float v_dmg;

layout(set = 0, binding = 0, std140) uniform RcgaDisoccFrameUbo {
    mat4 viewProj;
    vec4 camPosKitFade;    // xyz = camPos, w = kitFadeStartM
    vec4 boundsMinHasTb;   // xyz = boundsMin, w = hasTileBounds (0/1)
    vec4 boundsSizeHasBb;  // xyz = boundsSize, w = hasBldgBounds (0/1)
    vec4 sunDirEnergy;     // xyz = sunDir, w = sunEnergy
    vec4 sunColorHorizon;  // rgb = sunColor, w = horizonElevRad
    vec4 liveAtmoParams;   // x = skyExposure, y = nightFactor, z = hasDamageTex (0/1), w = unused
} u_frame;

layout(set = 0, binding = 1, std430) readonly buffer Phase2InstBuf {
    uvec4 phase2Meta[];
} b_p2Inst;

layout(set = 0, binding = 2) uniform usampler2D u_pageAtlas;
layout(set = 0, binding = 3) uniform sampler2D u_tileBoundsTex;
layout(set = 0, binding = 4) uniform sampler2D u_bldgBoundsTex;
layout(set = 0, binding = 5) uniform sampler2D u_cityDamageTex;

int resolveAwningPalette(int choice) {
    if (choice == 0) return 13;
    if (choice == 1) return 12;
    if (choice == 2) return 16;
    if (choice == 3) return 14;
    if (choice == 4) return 24;
    if (choice == 5) return 2;
    if (choice == 6) return 18;
    return 27;
}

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

void main() {
    uvec4 meta = b_p2Inst.phase2Meta[gl_InstanceIndex];
    uint pageSlot = meta.x;
    uint baseTexel = meta.y;
    uint triCount = meta.z;
    uint packedW = meta.w;
    uint tileIdx = packedW & 0xFFu;
    uint vertCount = max(1u, (packedW >> 8u) & 0xFFu);
    uint clodFlags = (packedW >> 16u) & 0xFFu;
    bool ccwWinding = (clodFlags & 4u) != 0u;
    const uint texelsPerVert = 3u;

    uint vid = uint(gl_VertexIndex);
    uint triIdx = vid / 3u;
    uint corner = vid - triIdx * 3u;

    v_worldPos = vec3(0.0);
    v_worldNormal = vec3(0.0, 1.0, 0.0);
    v_palId = 0;
    v_edgeAo = 1.0;
    v_roofOrthoLin = vec3(0.0);
    v_hasRoofOrtho = 0;
    v_dmg = 0.0;

    if (triIdx >= triCount) {
        gl_Position = vec4(0.0, 0.0, 0.0, 1.0);
        return;
    }

    if (ccwWinding && corner != 0u) {
        corner = 3u - corner;
    }

    vec3 bMin = u_frame.boundsMinHasTb.xyz;
    vec3 bSize = u_frame.boundsSizeHasBb.xyz;
    if (u_frame.boundsMinHasTb.w > 0.5) {
        int tbX = int(tileIdx) * 2;
        bMin = texelFetch(u_tileBoundsTex, ivec2(tbX, 0), 0).rgb;
        bSize = texelFetch(u_tileBoundsTex, ivec2(tbX + 1, 0), 0).rgb;
    }

    uint idxBaseTexel = baseTexel + vertCount * texelsPerVert;
    uint localVert = fetchLocalIndex(pageSlot, idxBaseTexel, triIdx * 3u + corner, vertCount);
    int tx = int(baseTexel + localVert * texelsPerVert);
    uvec4 raw0 = texelFetch(u_pageAtlas, ivec2(tx, int(pageSlot)), 0);
    uvec4 raw1 = texelFetch(u_pageAtlas, ivec2(tx + 1, int(pageSlot)), 0);
    uvec4 raw2 = texelFetch(u_pageAtlas, ivec2(tx + 2, int(pageSlot)), 0);

    int zoneIdx = clamp(int(raw1.z & 0xFFu), 0, 63);
    int bldgId = int(raw2.x | (raw2.y << 16u));

    vec2 dmgRg = vec2(0.0);
    if (u_frame.liveAtmoParams.z > 0.5) {
        ivec2 dmgSize = textureSize(u_cityDamageTex, 0);
        if (zoneIdx < dmgSize.x && bldgId < dmgSize.y) {
            dmgRg = texelFetch(u_cityDamageTex, ivec2(zoneIdx, bldgId), 0).rg;
        }
    }
    uint gByte = uint(round(dmgRg.g * 255.0));
    if ((gByte & 128u) != 0u) {
        gl_Position = vec4(0.0, 0.0, 0.0, 1.0);
        return;
    }

    vec3 pos = bMin + vec3(float(raw0.x), float(raw0.y), float(raw0.z)) * (1.0 / 65535.0) * bSize;

    int isKit = int((raw2.w >> 15u) & 1u);
    if (isKit != 0) {
        float bldgDist = 1e9;
        if (u_frame.boundsSizeHasBb.w > 0.5 && bldgId >= 0) {
            ivec2 bbSize = textureSize(u_bldgBoundsTex, 0);
            int bx = bldgId & 255;
            int by = bldgId >> 8;
            if (by < bbSize.y && bx < bbSize.x) {
                vec4 bb = texelFetch(u_bldgBoundsTex, ivec2(bx, by), 0);
                bldgDist = (bb.w > 0.0)
                    ? max(0.0, distance(u_frame.camPosKitFade.xyz, bb.xyz) - bb.w)
                    : distance(u_frame.camPosKitFade.xyz, pos);
            }
        } else {
            bldgDist = distance(u_frame.camPosKitFade.xyz, pos);
        }
        if (bldgDist < u_frame.camPosKitFade.w) {
            gl_Position = vec4(0.0, 0.0, 0.0, 1.0);
            return;
        }
    }

    int palRaw = int((raw1.z >> 8u) & 0xFFu);
    int palId = 0;
    vec3 roofOrthoLin = vec3(0.0);
    int hasRoofOrtho = 0;
    if (isKit != 0) {
        int kitSlot = palRaw & 31;
        int wallPal = int(raw2.w & 31u);
        int shutterPal = int((raw2.w >> 5u) & 31u);
        int awningChoice = int((raw2.w >> 10u) & 7u);
        if (kitSlot == 31) palId = clamp(wallPal, 0, 28);
        else if (kitSlot == 30) palId = clamp(shutterPal, 0, 28);
        else if (kitSlot == 29) palId = resolveAwningPalette(awningChoice);
        else palId = clamp(kitSlot, 0, 28);
    } else {
        palId = clamp(palRaw & 31, 0, 28);
        uint roof555 = raw2.z;
        hasRoofOrtho = ((roof555 & 0x8000u) != 0u) ? 1 : 0;
        vec3 roofSrgb = vec3(
            float((roof555 >> 10u) & 31u),
            float((roof555 >> 5u) & 31u),
            float(roof555 & 31u)
        ) * (1.0 / 31.0);
        roofOrthoLin = roofSrgb * (roofSrgb * (roofSrgb * 0.305306011 + 0.682171111) + 0.012522878);
    }

    int octX = int(raw0.w & 0xFFu);
    if (octX >= 128) octX -= 256;
    int octY = int((raw0.w >> 8u) & 0xFFu);
    if (octY >= 128) octY -= 256;

    v_worldPos = pos;
    v_worldNormal = decodeOctNormal(octX, octY);
    v_palId = palId;
    v_edgeAo = float(raw1.w & 0xFFu) * (1.0 / 255.0);
    v_roofOrthoLin = roofOrthoLin;
    v_hasRoofOrtho = hasRoofOrtho;
    v_dmg = dmgRg.r;
    gl_Position = u_frame.viewProj * vec4(pos, 1.0);
}
