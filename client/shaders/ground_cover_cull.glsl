#version 450

layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

#define CMD0_FIRST_INSTANCE 0u
#define CMD0_MAX_INSTANCES 49152u
#define CMD1_FIRST_INSTANCE 49152u
#define CMD1_MAX_INSTANCES 81920u
#define CMD2_FIRST_INSTANCE 131072u
#define CMD2_MAX_INSTANCES 8192u

struct IndirectIndexedCommand {
    uint indexCount;
    uint instanceCount;
    uint firstIndex;
    int vertexOffset;
    uint firstInstance;
};

struct GroundCoverInstance {
    vec4 posScale;     // xyz = worldPos, w = scale
    vec4 rotKindColor; // x = yawRad, y = biomeKind, z = rndSeed, w = terrainSunTerm
};

layout(set = 0, binding = 0, std140) uniform GroundCoverFrame {
    mat4 viewProj;
    vec4 frustumPlanes[6];
    vec4 camPosTime;
    vec4 sunDirEnergy;
    vec4 sunColorHorizon;
    vec4 hazeColorAerial;
    vec4 fogParams;
    vec4 demParams;         // demMinY, demScaleSpan, demGridRes, mapSize
    vec4 outerDemParams;    // outerDemMinY, outerDemScaleSpan, outerDemGridRes, outerSize
    vec4 deltaTiles[4];     // [i]: tileOriginX, tileOriginZ, tileSize, hasDeltaTex
    vec4 deltaTexParams;    // innerSpan, texSize, gutterCenter, volFogDensity
    vec4 flowOriginVoxel;
    vec4 flowInvExtentFlags;
    uvec4 modeParams;       // x=isSion, y=hasOuterDem, z=frameIndex, w=unused
    vec4 mapHeightBounds;   // innerMinY, innerMaxY, outerMinY, outerMaxY
} u_frame;

layout(set = 0, binding = 1, std430) buffer IndirectCmdBuffer {
    IndirectIndexedCommand cmds[3];
} u_indirect;

layout(set = 0, binding = 2, std430) writeonly buffer InstanceBuffer {
    GroundCoverInstance instances[];
} u_instances;

layout(set = 0, binding = 3) uniform sampler2D u_baseDemTex;
layout(set = 0, binding = 4) uniform sampler2D u_outerDemTex;
layout(set = 0, binding = 5) uniform sampler2D u_baseMaskTex;
layout(set = 0, binding = 6) uniform sampler2D u_outerMaskTex;
layout(set = 0, binding = 7) uniform sampler2D u_bldgExclTex;
layout(set = 0, binding = 8) uniform sampler2D u_deltaHeightTex0;
layout(set = 0, binding = 9) uniform sampler2D u_surfaceTex;
layout(set = 0, binding = 10) uniform sampler2D u_deltaHeightTex1;
layout(set = 0, binding = 11) uniform sampler2D u_deltaHeightTex2;
layout(set = 0, binding = 12) uniform sampler2D u_deltaHeightTex3;

layout(push_constant, std430) uniform CullPush {
    vec4 ringBounds;      // x=snapOriginX, y=snapOriginZ, z=spacingM, w=minRadiusM
    vec4 ringExtents;     // x=maxRadiusM, y=bladeScale, z=densityKeep, w=cullRadiusM
    uvec4 dispatchParams; // x=stage (0=reset, 1=cull, 2=clamp), y=ringId (0,1,2), z=gridSide, w=pad
} u_push;

vec2 hash22(vec2 p) {
    vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.xx + p3.yz) * p3.zy);
}

float hash21(vec2 p) {
    vec3 p3 = fract(vec3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.x + p3.y) * p3.z);
}

bool sampleDeltaSlot(vec2 worldXz, vec4 tileInfo, sampler2D tex, out vec4 deltaRgba) {
    if (tileInfo.w < 0.5) {
        deltaRgba = vec4(0.0);
        return false;
    }
    vec2 tileUv = (worldXz - tileInfo.xy) / max(1.0, tileInfo.z);
    if (tileUv.x < 0.0 || tileUv.x > 1.0 || tileUv.y < 0.0 || tileUv.y > 1.0) {
        deltaRgba = vec4(0.0);
        return false;
    }
    vec2 bakedUv = (tileUv * u_frame.deltaTexParams.x + u_frame.deltaTexParams.z) / max(1.0, u_frame.deltaTexParams.y);
    deltaRgba = textureLod(tex, bakedUv, 0.0);
    return true;
}

bool sampleDeltaNeighborhood(vec2 worldXz, out vec4 deltaRgba) {
    if (sampleDeltaSlot(worldXz, u_frame.deltaTiles[0], u_deltaHeightTex0, deltaRgba)) return true;
    if (sampleDeltaSlot(worldXz, u_frame.deltaTiles[1], u_deltaHeightTex1, deltaRgba)) return true;
    if (sampleDeltaSlot(worldXz, u_frame.deltaTiles[2], u_deltaHeightTex2, deltaRgba)) return true;
    if (sampleDeltaSlot(worldXz, u_frame.deltaTiles[3], u_deltaHeightTex3, deltaRgba)) return true;
    deltaRgba = vec4(0.0);
    return false;
}

float sampleSionInnerDem(vec2 worldXz) {
    float mapSize = u_frame.demParams.w;
    float halfArena = mapSize * 0.5;
    float gridRes = max(2.0, u_frame.demParams.z);
    float maxIdx = gridRes - 1.0;
    vec2 clamped = clamp(worldXz, vec2(-halfArena), vec2(halfArena));
    vec2 uv = ((clamped + halfArena) / mapSize * maxIdx + 0.5) / gridRes;
    return u_frame.demParams.x + textureLod(u_baseDemTex, uv, 0.0).r * u_frame.demParams.y;
}

float sampleSionOuterDem(vec2 worldXz) {
    float outerSize = max(1.0, u_frame.outerDemParams.w);
    float halfOuter = outerSize * 0.5;
    float gridRes = max(2.0, u_frame.outerDemParams.z);
    float maxIdx = gridRes - 1.0;
    vec2 clamped = clamp(worldXz, vec2(-halfOuter), vec2(halfOuter));
    vec2 uv = ((clamped + halfOuter) / outerSize * maxIdx + 0.5) / gridRes;
    return u_frame.outerDemParams.x + textureLod(u_outerDemTex, uv, 0.0).r * u_frame.outerDemParams.y;
}

float sampleDesertDem(vec2 worldXz) {
    if (u_frame.modeParams.y == 0u) {
        return 0.0;
    }
    float mapSize = u_frame.demParams.w;
    float halfArena = mapSize * 0.5;
    float gridRes = max(2.0, u_frame.outerDemParams.z);
    float maxIdx = gridRes - 1.0;
    vec2 clamped = clamp(worldXz, vec2(-halfArena), vec2(halfArena));
    vec2 uv = ((clamped + halfArena) / mapSize * maxIdx + 0.5) / gridRes;
    return textureLod(u_outerDemTex, uv, 0.0).r;
}

float sampleBaseHeightAt(vec2 worldXz, float borderDist) {
    if (u_frame.modeParams.x != 0u) {
        if (borderDist <= 0.0) {
            return sampleSionInnerDem(worldXz);
        }
        float baseH = sampleSionInnerDem(worldXz);
        if (u_frame.modeParams.y != 0u) {
            float outerH = sampleSionOuterDem(worldXz);
            float w = smoothstep(0.0, 32.0, borderDist);
            return mix(baseH, outerH, w);
        }
        return baseH;
    }
    return sampleDesertDem(worldXz);
}

float resolveSurfaceHeight(vec2 worldXz, float halfArena, bool isSion, out bool hasDelta, out vec4 deltaRgba, out float craterDelta) {
    float borderDist = length(max(abs(worldXz) - vec2(halfArena), vec2(0.0)));
    float baseH = sampleBaseHeightAt(worldXz, borderDist);

    if (borderDist > 0.0) {
        hasDelta = false;
        deltaRgba = vec4(0.0);
        craterDelta = 0.0;
        return baseH;
    }

    hasDelta = sampleDeltaNeighborhood(worldXz, deltaRgba);
    if (!hasDelta) {
        craterDelta = 0.0;
        return baseH;
    }

    float edgeDist = halfArena - max(abs(worldXz.x), abs(worldXz.y));
    float taper = smoothstep(0.0, 8.0, edgeDist);
    if (isSion) {
        float dh = deltaRgba.r * taper;
        craterDelta = dh;
        return baseH + dh;
    } else {
        // Desert delta_height_tex.r stores full absolute height (h_base + craters/tracks)
        float resolved = mix(baseH, deltaRgba.r, taper);
        craterDelta = resolved - baseH;
        return resolved;
    }
}

void main() {
    uint stage = u_push.dispatchParams.x;
    if (stage == 0u) {
        if (gl_GlobalInvocationID.x == 0u) {
            u_indirect.cmds[0].instanceCount = 0u;
            u_indirect.cmds[1].instanceCount = 0u;
            u_indirect.cmds[2].instanceCount = 0u;
        }
        return;
    }
    if (stage == 2u) {
        if (gl_GlobalInvocationID.x == 0u) {
            u_indirect.cmds[0].instanceCount = min(u_indirect.cmds[0].instanceCount, CMD0_MAX_INSTANCES);
            u_indirect.cmds[1].instanceCount = min(u_indirect.cmds[1].instanceCount, CMD1_MAX_INSTANCES);
            u_indirect.cmds[2].instanceCount = min(u_indirect.cmds[2].instanceCount, CMD2_MAX_INSTANCES);
        }
        return;
    }

    uint side = u_push.dispatchParams.z;
    uint idx = gl_GlobalInvocationID.x;
    if (idx >= side * side) {
        return;
    }

    int halfN = int(side / 2u);
    int ix = int(idx % side) - halfN;
    int iz = int(idx / side) - halfN;
    float spacing = u_push.ringBounds.z;
    vec2 rawXz = u_push.ringBounds.xy + vec2(float(ix), float(iz)) * spacing;

    uint ringId = u_push.dispatchParams.y;
    vec2 cellId = floor(rawXz / spacing + 0.5);
    vec2 rnd2 = hash22(cellId + vec2(float(ringId) * 37.0, 11.3));
    vec2 worldXz = rawXz + (rnd2 - 0.5) * (spacing * 0.90);

    vec2 toCell = worldXz - u_frame.camPosTime.xz;
    float dist2 = dot(toCell, toCell);
    float minR = u_push.ringBounds.w;
    float maxR = u_push.ringExtents.x;
    if (dist2 < minR * minR || dist2 > maxR * maxR) {
        return;
    }

    bool isSion = u_frame.modeParams.x != 0u;
    bool hasOuter = u_frame.modeParams.y != 0u;
    float mapSize = max(1.0, u_frame.demParams.w);
    float halfArena = mapSize * 0.5;
    vec2 over = max(abs(worldXz) - vec2(halfArena), vec2(0.0));
    float borderDist = length(over);

    if (!isSion && borderDist > 0.0) {
        return;
    }
    if (isSion && borderDist > 0.0 && (!hasOuter || max(abs(worldXz.x), abs(worldXz.y)) > u_frame.outerDemParams.w * 0.495)) {
        return;
    }

    // 1. 6-plane frustum early reject BEFORE DEM/Mask texture reads (conservative vertical column test)
    float colMinY = (borderDist <= 0.0) ? (u_frame.mapHeightBounds.x - 6.0) : (u_frame.mapHeightBounds.z - 12.0);
    float colMaxY = (borderDist <= 0.0) ? (u_frame.mapHeightBounds.y + 6.0) : (u_frame.mapHeightBounds.w + 12.0);
    float cullR = u_push.ringExtents.w;

    for (int p = 0; p < 6; p++) {
        vec4 pl = u_frame.frustumPlanes[p];
        float maxYTerm = (pl.y >= 0.0) ? (pl.y * colMaxY) : (pl.y * colMinY);
        if (pl.x * worldXz.x + maxYTerm + pl.z * worldXz.y + pl.w < -cullR) {
            return;
        }
    }

    // 1b. Early Sion mask/building exclusion BEFORE expensive DEM + 4-tile delta neighborhood reads
    vec4 sionMask = vec4(0.0);
    vec2 innerUv = vec2(0.0);
    if (isSion) {
        innerUv = clamp((worldXz + halfArena) / mapSize, vec2(0.0), vec2(1.0));
        if (borderDist <= 0.0) {
            if (textureLod(u_bldgExclTex, innerUv, 0.0).r >= 0.50) {
                return;
            }
            sionMask = textureLod(u_baseMaskTex, innerUv, 0.0);
        } else {
            sionMask = textureLod(u_baseMaskTex, innerUv, 0.0);
            if (hasOuter) {
                float outerSize = max(1.0, u_frame.outerDemParams.w);
                vec2 outerUv = clamp((worldXz + outerSize * 0.5) / outerSize, vec2(0.0), vec2(1.0));
                vec4 om = textureLod(u_outerMaskTex, outerUv, 0.0);
                if (om.a < 0.45 || om.a > 0.54) {
                    return;
                }
                float ow = smoothstep(0.0, 32.0, borderDist);
                sionMask = mix(sionMask, vec4(om.r, om.g, om.b, 0.0), ow);
            }
        }
        if (sionMask.b >= 0.30 || sionMask.a >= 0.08) {
            return;
        }
    }

    // 2. Sample DEM height & delta craters/tracks
    bool hasDelta;
    vec4 deltaRgba;
    float craterDelta;
    float groundY = resolveSurfaceHeight(worldXz, halfArena, isSion, hasDelta, deltaRgba, craterDelta);

    // Reject shell craters globally; scorch & delta-mask (tracks/rubble) block foliage,
    // while positive rubble talus mounds (craterDelta > 0.15) still allow Cmd 2 scree rocks.
    if (craterDelta < -0.15) {
        return;
    }
    bool blockedForFoliage = hasDelta && (deltaRgba.b > 0.15 || (isSion && deltaRgba.a > 0.20));
    bool blockedForScree = hasDelta && (deltaRgba.b > 0.35 || (isSion && deltaRgba.a > 0.20 && craterDelta < 0.15));
    if (blockedForFoliage && (ringId != 0u || blockedForScree)) {
        return;
    }

    // 3. Exact 3D sphere frustum test at sampled ground elevation BEFORE finite-difference normal taps
    vec3 spherePos = vec3(worldXz.x, groundY + cullR * 0.45, worldXz.y);
    for (int p = 0; p < 6; p++) {
        vec4 pl = u_frame.frustumPlanes[p];
        if (dot(pl.xyz, spherePos) + pl.w < -cullR) {
            return;
        }
    }

    float nStep = (borderDist <= 0.0) ? (isSion ? 0.75 : 2.0) : 6.0;
    float hR;
    float hU;
    if (hasDelta && abs(craterDelta) > 0.01) {
        bool unusedHd;
        vec4 unusedDr;
        float unusedCd;
        hR = resolveSurfaceHeight(worldXz + vec2(nStep, 0.0), halfArena, isSion, unusedHd, unusedDr, unusedCd);
        hU = resolveSurfaceHeight(worldXz + vec2(0.0, nStep), halfArena, isSion, unusedHd, unusedDr, unusedCd);
    } else {
        vec2 pR = worldXz + vec2(nStep, 0.0);
        vec2 pU = worldXz + vec2(0.0, nStep);
        float bdR = length(max(abs(pR) - vec2(halfArena), vec2(0.0)));
        float bdU = length(max(abs(pU) - vec2(halfArena), vec2(0.0)));
        hR = sampleBaseHeightAt(pR, bdR);
        hU = sampleBaseHeightAt(pU, bdU);
    }
    vec3 normal = normalize(vec3(groundY - hR, nStep, groundY - hU));
    float slopeNy = normal.y;

    float camDist = sqrt(dist2);
    float rndKeep = hash21(cellId + vec2(71.3, 19.7 + float(ringId) * 5.0));
    float rndRot = hash21(cellId + vec2(19.3, 7.1));
    float rndScale = hash21(cellId + vec2(43.7, 13.9));

    float biomeKind = 0.0;
    float finalScale = 1.0;
    float yawRad = rndRot * 6.2831853;

    if (!isSion) {
        // Desert mode: close 3D ironstone scree on slopes + sparse dry scrub tufts (zero green meadow)
        if (ringId != 0u) {
            return;
        }
        if (!blockedForScree && camDist <= 75.0 && slopeNy >= 0.32 && slopeNy < 0.88) {
            float rndRockKeep = hash21(cellId + vec2(113.7, 59.1));
            if (rndRockKeep < 0.24) {
                uint rockLocal = atomicAdd(u_indirect.cmds[2].instanceCount, 1u);
                if (rockLocal < CMD2_MAX_INSTANCES) {
                    float rockFade = 1.0 - smoothstep(55.0, 75.0, camDist);
                    float rockScale = mix(0.32, 0.92, rndScale) * mix(0.65, 1.0, rockFade);
                    float rockY = groundY - (0.06 + (1.0 - slopeNy) * 0.42) * rockScale;
                    float rockSun = smoothstep(-0.18, 0.45, dot(normal, u_frame.sunDirEnergy.xyz));
                    GroundCoverInstance rockInst;
                    rockInst.posScale = vec4(worldXz.x, rockY, worldXz.y, rockScale);
                    rockInst.rotKindColor = vec4(yawRad, 7.0, rndRot, rockSun);
                    u_instances.instances[CMD2_FIRST_INSTANCE + rockLocal] = rockInst;
                }
                return;
            }
        }
        if (blockedForFoliage || slopeNy < 0.80 || rndKeep > 0.16) {
            return;
        }
        float distFade = 1.0 - smoothstep(125.0, 185.0, camDist);
        if (distFade <= 0.05) {
            return;
        }
        biomeKind = 5.0;
        finalScale = mix(0.65, 1.15, rndScale) * distFade;
    } else {
        vec4 mask = sionMask;

        if (ringId == 0u) {
            // Ring 1 (Cmd 2): Close-in 3D angular Valais limestone scree chunks on rocky/sloped terrain
            if (!blockedForScree && camDist <= 75.0 && slopeNy >= 0.32 && (mask.r > 0.22 || slopeNy < 0.80 || craterDelta > 0.15)) {
                float rndRockKeep = hash21(cellId + vec2(113.7, 59.1));
                if (rndRockKeep < 0.24) {
                    uint rockLocal = atomicAdd(u_indirect.cmds[2].instanceCount, 1u);
                    if (rockLocal < CMD2_MAX_INSTANCES) {
                        float rockFade = 1.0 - smoothstep(55.0, 75.0, camDist);
                        float rockScale = mix(0.30, 0.92, rndScale) * mix(0.65, 1.0, rockFade);
                        float rockY = groundY - (0.06 + (1.0 - slopeNy) * 0.42) * rockScale;
                        float rockSun = smoothstep(-0.18, 0.45, dot(normal, u_frame.sunDirEnergy.xyz));
                        GroundCoverInstance rockInst;
                        rockInst.posScale = vec4(worldXz.x, rockY, worldXz.y, rockScale);
                        rockInst.rotKindColor = vec4(yawRad, 6.0, rndRot, rockSun);
                        u_instances.instances[CMD2_FIRST_INSTANCE + rockLocal] = rockInst;
                    }
                    return;
                }
            }

            // Ring 1 (Cmd 0): Meadow Verge & Dense Valais Alpine Steppe Grass Tufts (R <= 185m)
            bool isRockySteppe = (mask.r > 0.20 || slopeNy < 0.80);
            if (blockedForFoliage || slopeNy < 0.42 || (mask.g < 0.14 && !(mask.r > 0.20 && slopeNy >= 0.48))) {
                return;
            }
            float slopeKeep = mix(0.50, 1.0, smoothstep(0.42, 0.68, slopeNy));
            float keepProb = mix(1.0, 0.42, smoothstep(95.0, 185.0, camDist)) * slopeKeep * u_push.ringExtents.z;
            if (rndKeep > keepProb) {
                return;
            }
            float edgeTaper = mix(1.0, 0.58, smoothstep(155.0, 185.0, camDist));
            float slopeScale = isRockySteppe
                ? mix(0.60, 1.18, rndScale)
                : mix(0.84, 1.44, rndScale);
            biomeKind = isRockySteppe ? 0.30 : 0.0;
            finalScale = u_push.ringExtents.y * slopeScale * mix(1.0, 1.28, smoothstep(75.0, 165.0, camDist)) * edgeTaper;
            // Extra slope sink (vertex shader adds base 0.03m) so cliff-shelf tufts hug steep rock without floating
            groundY -= (1.0 - slopeNy) * 0.14;
        } else {
            // Ring 2 (<= 600m) and Ring 3 (540..1350m) -> Cmd 1
            if (slopeNy < 0.34) {
                return;
            }
            float ringBlend = (ringId == 1u)
                ? (1.0 - smoothstep(540.0, 600.0, camDist))
                : (smoothstep(540.0, 600.0, camDist) * mix(1.0, 0.50, smoothstep(1240.0, 1350.0, camDist)));
            if (ringBlend <= 0.02) {
                return;
            }

            // 4 Sion Biome Rules:
            // (3) Terraced Vineyards (south-facing Clavau & north-bank slopes)
            bool isVineyardZone = (mask.g > 0.48 && mask.r < 0.30 && normal.z > 0.07 && groundY >= 12.0 && groundY <= 270.0 && slopeNy >= 0.70 && slopeNy <= 0.985);
            // (1) Rocky Cliff Scrub (Valere / Tourbillon / Mont d'Orge ledges)
            bool isCliffScrub = (mask.r > 0.22 && slopeNy >= 0.34 && slopeNy <= 0.90);
            // (4) Highway & Riverbank Shrub Embankments
            bool isEmbankment = (slopeNy >= 0.55 && slopeNy <= 0.85 && mask.g > 0.45);
            // (2) Woodland Understory
            bool isWoodland = (mask.g > 0.50);

            if (isVineyardZone) {
                float rowBand = fract(groundY * 0.46);
                if (rowBand > 0.68) {
                    return;
                }
                float keepProb = (ringId == 1u ? 0.72 : 0.64) * ringBlend * u_push.ringExtents.z;
                if (rndKeep > keepProb) {
                    return;
                }
                vec2 tangent = normalize(vec2(-normal.z, normal.x));
                yawRad = atan(tangent.y, tangent.x) + (rndRot - 0.5) * 0.40;
                biomeKind = 3.0;
                float vineNear = mix(0.48, 1.0, smoothstep(12.0, 55.0, camDist));
                finalScale = u_push.ringExtents.y * mix(0.82, 1.18, rndScale) * vineNear;
            } else if (isCliffScrub) {
                float keepProb = (ringId == 1u ? 0.78 : 0.62) * ringBlend * u_push.ringExtents.z;
                if (rndKeep > keepProb) {
                    return;
                }
                biomeKind = 1.0;
                // Compact low woody/twiggy Valais cliff scrub cushions (0.55..1.05m instead of oversized billboards)
                finalScale = u_push.ringExtents.y * mix(0.32, 0.58, rndScale);
            } else if (isEmbankment) {
                float keepProb = (ringId == 1u ? 0.62 : 0.52) * ringBlend * u_push.ringExtents.z;
                if (rndKeep > keepProb) {
                    return;
                }
                biomeKind = 4.0;
                float nearShrink = mix(0.42, 0.72, smoothstep(35.0, 180.0, camDist));
                finalScale = u_push.ringExtents.y * mix(0.75, 1.15, rndScale) * nearShrink;
            } else if (isWoodland) {
                vec3 surfRgb = (borderDist <= 0.0) ? textureLod(u_surfaceTex, innerUv, 0.0).rgb : vec3(0.10, 0.18, 0.10);
                bool forestFloor = (borderDist <= 0.0) ? (surfRgb.g < 0.28 && surfRgb.r < 0.23) : (mask.g > 0.62);
                float keepProb = (forestFloor ? (ringId == 1u ? 0.78 : 0.65) : (ringId == 1u ? 0.08 : 0.06)) * ringBlend * u_push.ringExtents.z;
                if (rndKeep > keepProb) {
                    return;
                }
                biomeKind = 2.0;
                float nearShrink = mix(0.45, 0.78, smoothstep(35.0, 180.0, camDist));
                finalScale = u_push.ringExtents.y * mix(0.78, 1.20, rndScale) * nearShrink;
            } else {
                return;
            }
        }
    }

    float terrainSunTerm = max(0.14, smoothstep(-0.18, 0.45, dot(normal, u_frame.sunDirEnergy.xyz)));

    uint outIdx;
    if (ringId == 0u) {
        uint localIdx = atomicAdd(u_indirect.cmds[0].instanceCount, 1u);
        if (localIdx >= CMD0_MAX_INSTANCES) {
            return;
        }
        outIdx = CMD0_FIRST_INSTANCE + localIdx;
    } else {
        uint localIdx = atomicAdd(u_indirect.cmds[1].instanceCount, 1u);
        if (localIdx >= CMD1_MAX_INSTANCES) {
            return;
        }
        outIdx = CMD1_FIRST_INSTANCE + localIdx;
    }

    GroundCoverInstance inst;
    inst.posScale = vec4(worldXz.x, groundY, worldXz.y, finalScale);
    inst.rotKindColor = vec4(yawRad, biomeKind, rndScale, terrainSunTerm);
    u_instances.instances[outIdx] = inst;
}
