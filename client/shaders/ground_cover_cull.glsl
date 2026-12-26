#version 450

layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

#define CMD0_FIRST_INSTANCE 0u
#define CMD0_MAX_INSTANCES 131072u
#define CMD1_FIRST_INSTANCE 131072u
#define CMD1_MAX_INSTANCES 81920u
#define CMD2_FIRST_INSTANCE 212992u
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
    uvec4 modeParams;       // x=isSion, y=hasOuterDem, z=frameIndex, w=(qualityTier & 3u) | (hasVegDensity ? 4u : 0u)
    vec4 mapHeightBounds;   // innerMinY, innerMaxY, outerMinY, outerMaxY
    vec4 valleyFogParams;   // x=valleyDensity, y=bottomY, z=topY, w=heightFalloff
    vec4 liveAtmoParams;    // x=skyExposure, y=volFogLength, z=nightFactor, w=pad
    vec4 weatherWindParams; // xyz=rtd_weather_wind vel, w=windSpeedMps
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
layout(set = 0, binding = 13) uniform sampler2D u_vegDensityTex;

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

float valueNoise(vec2 p) {
    vec2 i = floor(p);
    vec2 f = fract(p);
    vec2 u = f * f * (3.0 - 2.0 * f);
    return mix(
        mix(hash21(i), hash21(i + vec2(1.0, 0.0)), u.x),
        mix(hash21(i + vec2(0.0, 1.0)), hash21(i + vec2(1.0, 1.0)), u.x),
        u.y
    );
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

bool isInTourbillonPathCorridor(vec2 worldXz) {
    // Hard exclusion for Bram's Tourbillon cobbled steps, left kerb wall & right limestone parapet/handrail
    // (mirrors _emit_tourbillon_cobbled_path in bake_sion_streets_planar.py: cam=(241.351, -512.0), yaw=257.544 deg)
    vec2 rel = worldXz - vec2(241.351, -512.0);
    const vec2 fwd = vec2(-0.9764625, 0.2156873);
    const vec2 right = vec2(-0.2156873, -0.9764625);
    float s = dot(rel, fwd);
    if (s < -3.5 || s > 47.0) {
        return false;
    }
    float lat = dot(rel, right);
    float latCurve = (s > 12.0) ? (-0.018 * pow(s - 12.0, 1.35)) : 0.0;
    float dLat = lat - latCurve;
    if (dLat >= -1.35 && dLat <= 1.80) {
        return true;
    }
    // Exclude hero_cliff_mask inward-tucked right cliff overhang (x~216..224, z~-511..-506) so shrubs/tufts never float in empty air past the handrail
    return (s >= 12.0 && s <= 45.0 && dLat > 1.80 && dLat <= 6.50);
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
    vec2 worldXz = rawXz + (rnd2 - 0.5) * (spacing * 0.98);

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
        if (borderDist <= 0.0 && isInTourbillonPathCorridor(worldXz)) {
            return;
        }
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
        if (sionMask.b >= 0.24 || sionMask.a >= 0.08) {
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
    float atlasVar = (hash21(cellId + vec2(191.3, 47.9)) > 0.5) ? 0.05 : 0.0;

    // 3-octave domain-warped organic meadow drift clustering (~18m swathes, ~4.5m drifts, ~1.4m tuft clusters)
    float driftMacro = valueNoise(worldXz * 0.055);
    float driftMeso  = valueNoise(worldXz * 0.22 + vec2(driftMacro * 1.4, -driftMacro * 1.1));
    float driftMicro = valueNoise(worldXz * 0.72 + vec2(9.1, -4.3));
    float ecoPatch   = driftMacro * 0.50 + driftMeso * 0.34 + driftMicro * 0.16;

    float biomeKind = 0.0;
    float finalScale = 1.0;
    float yawRad = rndRot * 6.2831853;

    if (!isSion) {
        // Desert mode: close 3D ironstone scree on slopes + ecologically clustered dry bunchgrass tufts (zero green meadow)
        if (ringId != 0u) {
            return;
        }
        if (!blockedForScree && camDist <= 75.0 && slopeNy >= 0.32 && slopeNy < 0.88) {
            float rndRockKeep = hash21(cellId + vec2(113.7, 59.1));
            if (rndRockKeep < 0.34) {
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
        float desertKeep = 0.28 * smoothstep(0.54, 0.86, ecoPatch) * u_push.ringExtents.z;
        if (blockedForFoliage || slopeNy < 0.90 || rndKeep > desertKeep) {
            return;
        }
        float distFade = 1.0 - smoothstep(maxR * 0.68, maxR, camDist);
        if (distFade <= 0.05) {
            return;
        }
        biomeKind = 5.0 + atlasVar;
        finalScale = mix(0.68, 1.22, rndScale) * mix(0.85, 1.15, ecoPatch) * distFade;
    } else {
        vec4 mask = sionMask;
        bool hasVegDensityBit = (u_frame.modeParams.w & 4u) != 0u;
        vec4 vegDens = (hasVegDensityBit && borderDist <= 0.0) ? textureLod(u_vegDensityTex, innerUv, 0.0) : vec4(0.0);
        bool hasLidarVeg = hasVegDensityBit && vegDens.a > 0.5 && borderDist <= 0.0;

        if (ringId == 0u) {
            // Ring 1 (Cmd 2): Close-in embedded Valais limestone scree cobbles (strictly on walkable/talus slopes >= 0.70 slopeNy, NEVER on steep cliff walls)
            if (!blockedForScree && camDist <= 68.0 && slopeNy >= 0.70 && (mask.r > 0.22 || slopeNy < 0.85 || craterDelta > 0.15)) {
                float screePatch = valueNoise(worldXz * 0.42 + vec2(17.3, -9.1));
                float rndRockKeep = hash21(cellId + vec2(113.7, 59.1));
                float rockKeepProb = mix(0.28, 0.58, smoothstep(0.30, 0.76, screePatch));
                if (rndRockKeep < rockKeepProb) {
                    uint rockLocal = atomicAdd(u_indirect.cmds[2].instanceCount, 1u);
                    if (rockLocal < CMD2_MAX_INSTANCES) {
                        float rockNearCompact = mix(0.64, 1.0, smoothstep(2.0, 12.0, camDist));
                        float rockFade = 1.0 - smoothstep(48.0, 68.0, camDist);
                        float rockScale = mix(0.10, 0.22, rndScale) * rockNearCompact * mix(0.65, 1.0, rockFade);
                        float rockY = groundY - (0.09 + (1.0 - slopeNy) * 0.34) * rockScale;
                        float rockSun = smoothstep(-0.18, 0.45, dot(normal, u_frame.sunDirEnergy.xyz));
                        GroundCoverInstance rockInst;
                        rockInst.posScale = vec4(worldXz.x, rockY, worldXz.y, rockScale);
                        rockInst.rotKindColor = vec4(yawRad, 6.0, rndRot, rockSun);
                        u_instances.instances[CMD2_FIRST_INSTANCE + rockLocal] = rockInst;
                    }
                    return;
                }
            }

            // Ring 1 (Cmd 0): 100% Opaque Valais Dry Steppe Grass, Shaggy Weeds & Sparse Patchy Floral Specks
            // Dense fine tufted alpine grass cushions on grassy/talus slopes (strictly zero stray blades on steep rock wall < 0.68 slopeNy)
            bool isRockySteppe = (mask.r > 0.14 || slopeNy < 0.86 || groundY > 35.0);
            bool isRoadVerge = (mask.b > 0.05 && mask.b < 0.22);
            float vegFeather = smoothstep(0.08, 0.32, mask.g + (ecoPatch - 0.5) * 0.16);
            float rockFeather = smoothstep(0.16, 0.42, mask.r + (ecoPatch - 0.5) * 0.12) * smoothstep(0.62, 0.76, slopeNy);
            float surfaceFeather = max(vegFeather, rockFeather);
            float roadVergeFeather = (groundY > 100.0) ? smoothstep(0.28, 0.10, mask.b) : smoothstep(0.22, 0.07, mask.b);
            float forestFeather = hasLidarVeg ? mix(1.0, 0.34, smoothstep(0.45, 0.88, vegDens.r)) : 1.0;
            if (blockedForFoliage || slopeNy < 0.66 || surfaceFeather <= 0.02 || roadVergeFeather <= 0.02) {
                return;
            }

            // Multi-scale cushion clumping: pack dense tufts into organic cushions on grassy banks & rock-toe crevices (zero scattered loners on bare scree)
            float cushionNoise = valueNoise(worldXz * 0.65 + vec2(groundY * 0.38, -3.1));
            float rockyClump = ecoPatch * 0.52 + cushionNoise * 0.48;
            float nearBoost = isRockySteppe
                ? mix(2.25, 1.00, smoothstep(22.0, 56.0, camDist))
                : mix(1.00, 0.62, smoothstep(20.0, 56.0, camDist));
            float driftWeight = isRockySteppe
                ? smoothstep(0.30, 0.62, rockyClump)
                : smoothstep(0.22, 0.70, ecoPatch);
            float patchFactor = isRockySteppe
                ? mix(0.14, 1.00, driftWeight)
                : mix(0.22, 1.00, driftWeight);
            float slopeKeep = mix(0.68, 1.0, smoothstep(0.66, 0.80, slopeNy));
            float distKeep = mix(1.0, 0.18, smoothstep(38.0, maxR, camDist));
            float keepProb = min(1.0, nearBoost * patchFactor * surfaceFeather * roadVergeFeather * forestFeather * slopeKeep * distKeep * u_push.ringExtents.z);
            if (rndKeep > keepProb) {
                return;
            }

            // Deterministic Valais Steppe Species Prevalence (mirrors GroundCoverLayout.ClassifyValaisSteppeSpecies):
            // 80-85% coarse dry steppe fescue/brome grass, 12-16% shaggy weeds & dry seed stalks, <= 1-2% localized faint floral specks.
            // On rocky Tourbillon/Valere slopes, cluster full low-hugging alpine fescue cushions.
            float speciesRnd = hash21(cellId + vec2(157.3, 83.1));
            float floraPatch = valueNoise(worldXz * 0.032 + vec2(4.7, -8.3)) * 0.65
                             + valueNoise(worldXz * 0.110 + vec2(-3.1, 6.2)) * 0.35;
            bool isRoadOrRockyVerge = isRockySteppe || isRoadVerge;
            float weedThresh = isRockySteppe ? 0.080 : (0.145 + (isRoadVerge ? 0.030 : 0.0));

            float speciesScale = 1.0;
            if (floraPatch > 0.68 && speciesRnd < 0.10) {
                // <= 1-2% localized faint floral specks: 0.36 = dusty off-white yarrow, 0.42 = dull faded hawkweed
                biomeKind = (hash21(cellId + vec2(211.7, 97.3)) < 0.60) ? 0.36 : 0.42;
                speciesScale = isRockySteppe ? mix(0.68, 0.96, rndScale) : mix(0.78, 1.08, rndScale);
            } else if (speciesRnd < weedThresh) {
                // Shaggy weeds & dry seed stalks (mugwort/thistle/dock/plantain)
                biomeKind = isRoadOrRockyVerge ? 0.26 : 0.22;
                speciesScale = isRockySteppe
                    ? mix(0.62, 0.90, rndScale)
                    : mix(0.92, 1.24, rndScale);
            } else {
                // 80-93% dry steppe fescue/brome tussocks — dense fuller alpine cushions on limestone scree
                biomeKind = isRockySteppe ? 0.12 : 0.02;
                speciesScale = isRockySteppe
                    ? mix(0.78, 1.22, rndScale)
                    : mix(0.74, 1.16, rndScale);
            }

            float edgeTaper = mix(1.0, 0.58, smoothstep(maxR * 0.80, maxR, camDist));
            float patchScale = isRockySteppe
                ? (mix(0.84, 1.26, driftWeight) * mix(0.86, 1.0, surfaceFeather))
                : (mix(0.68, 1.34, driftWeight) * mix(0.72, 1.0, surfaceFeather));
            finalScale = u_push.ringExtents.y * speciesScale * patchScale * mix(1.0, 1.28, smoothstep(50.0, maxR * 0.90, camDist)) * edgeTaper;
            // Gentle slope sink (vertex shader adds base 0.03m) so alpine tussocks hug slopes without sinking underground
            groundY -= (1.0 - slopeNy) * 0.04;
        } else {
            // Ring 2 (<= ring2MaxM) and Ring 3 (ring3MinM..ring3MaxM) -> Cmd 1 Woody Shrubs & Vineyard Canes
            if (slopeNy < 0.34) {
                return;
            }
            float ringBlend = (ringId == 1u)
                ? (1.0 - smoothstep(max(60.0, maxR - 60.0), maxR, camDist))
                : (smoothstep(minR, minR + 60.0, camDist) * mix(1.0, 0.50, smoothstep(max(minR + 120.0, maxR - 110.0), maxR, camDist)));
            if (ringBlend <= 0.02) {
                return;
            }

            // Ecological margin clustering OR Track C swissSURFACE3D Class 3-4 LiDAR density/height override
            float shrubCluster = hasLidarVeg
                ? mix(0.08, 1.35, vegDens.r)
                : mix(0.38, 1.15, smoothstep(0.24, 0.78, ecoPatch));
            float lidarHeightM = hasLidarVeg
                ? clamp(vegDens.g * 4.0, 0.6, 2.5)
                : mix(0.65, 2.15, clamp(ecoPatch * 0.65 + rndScale * 0.45, 0.0, 1.0));

            // 4 Sion Biome Rules + Track C LiDAR pasture scrub authority:
            // (3) Terraced Vineyards restricted strictly to real north-bank Clavau slopes (worldPos.z < -420m, excluding Valere/Tourbillon hills)
            bool isVineyardZone = (worldXz.y < -420.0 && mask.g > 0.48 && mask.r < 0.30 && normal.z > 0.07 && groundY >= 12.0 && groundY <= 270.0 && slopeNy >= 0.70 && slopeNy <= 0.985);
            // (1) Rocky Cliff Scrub (Valere / Tourbillon / Mont d'Orge grassy/rocky banks, never on sheer cliff faces)
            bool isCliffScrub = (mask.r > 0.22 && slopeNy >= 0.66 && slopeNy <= 0.92);
            // (4) Highway & Riverbank Shrub Embankments
            bool isEmbankment = (slopeNy >= 0.55 && slopeNy <= 0.85 && mask.g > 0.45);
            // (2) Woodland Understory
            bool isWoodland = (mask.g > 0.50);

            if (isVineyardZone) {
                float rowBand = fract(groundY * 0.52);
                if (rowBand > 0.72) {
                    return;
                }
                float vineCluster = hasLidarVeg ? mix(0.16, 1.42, vegDens.r) : 1.0;
                float keepProb = (ringId == 1u ? 0.88 : 0.78) * vineCluster * ringBlend * u_push.ringExtents.z;
                if (rndKeep > keepProb) {
                    return;
                }
                vec2 tangent = normalize(vec2(-normal.z, normal.x));
                yawRad = atan(tangent.y, tangent.x) + (rndRot - 0.5) * 0.22;
                biomeKind = 3.0 + atlasVar;
                float vineNear = mix(0.58, 1.12, smoothstep(14.0, 95.0, camDist));
                float vineFarBoost = mix(1.0, 1.24, smoothstep(180.0, 560.0, camDist));
                float vineScale = hasLidarVeg
                    ? clamp(lidarHeightM / 1.18, 0.58, 1.75) * vineFarBoost
                    : (mix(1.00, 1.42, rndScale) * vineNear * vineFarBoost);
                finalScale = u_push.ringExtents.y * vineScale;
            } else if (isCliffScrub) {
                // Clustered dry Valais alpine scrub cushions hugging limestone ledges & grassy banks
                float cliffPatch = smoothstep(0.24, 0.72, ecoPatch);
                float keepProb = (ringId == 1u ? 0.92 : 0.72) * mix(0.40, 1.36, cliffPatch) * shrubCluster * ringBlend * u_push.ringExtents.z;
                if (rndKeep > keepProb) {
                    return;
                }
                biomeKind = 1.0 + atlasVar;
                // Compact gnarled woody Valais cliff scrub (0.65..1.45m, or LiDAR height when present)
                float baseCliffScale = hasLidarVeg
                    ? clamp(lidarHeightM / 1.35, 0.44, 1.50)
                    : mix(0.48, 0.88, clamp(rndScale * 0.55 + cliffPatch * 0.45, 0.0, 1.0));
                finalScale = u_push.ringExtents.y * baseCliffScale;
            } else if (isEmbankment) {
                float keepProb = (ringId == 1u ? 0.62 : 0.52) * shrubCluster * ringBlend * u_push.ringExtents.z;
                if (rndKeep > keepProb) {
                    return;
                }
                biomeKind = 4.0 + atlasVar;
                float nearShrink = mix(0.46, 0.78, smoothstep(35.0, 180.0, camDist));
                float embScale = hasLidarVeg
                    ? clamp(lidarHeightM / 1.35, 0.45, 1.85)
                    : mix(0.70, 1.25, clamp(rndScale * 0.6 + ecoPatch * 0.4, 0.0, 1.0)) * nearShrink;
                finalScale = u_push.ringExtents.y * embScale;
            } else if (isWoodland) {
                // Use genuine LiDAR vegetation density or high woodland mask (NEVER dark ortho tree-shadow pixels, which caused 10x black shrub spikes)
                float baseWoodKeep;
                if (hasLidarVeg) {
                    baseWoodKeep = mix(0.06, (ringId == 1u ? 0.42 : 0.34), smoothstep(0.28, 0.78, vegDens.r));
                } else {
                    bool denseWood = (mask.g > 0.68);
                    baseWoodKeep = denseWood ? (ringId == 1u ? 0.34 : 0.26) : (ringId == 1u ? 0.08 : 0.06);
                }
                float keepProb = baseWoodKeep * shrubCluster * ringBlend * u_push.ringExtents.z;
                if (rndKeep > keepProb) {
                    return;
                }
                biomeKind = 2.0 + atlasVar;
                float nearShrink = mix(0.48, 0.82, smoothstep(35.0, 180.0, camDist));
                float woodScale = hasLidarVeg
                    ? clamp(lidarHeightM / 1.30, 0.45, 1.90)
                    : mix(0.75, 1.25, clamp(rndScale * 0.6 + ecoPatch * 0.4, 0.0, 1.0)) * nearShrink;
                finalScale = u_push.ringExtents.y * woodScale;
            } else if (hasLidarVeg && vegDens.r > 0.25 && mask.b < 0.30 && (mask.g >= 0.15 || mask.r >= 0.10)) {
                // Track C swissSURFACE3D Class 3-4 LiDAR shrub authority on dry Valais pasture & rocky slopes
                float keepProb = (ringId == 1u ? 0.70 : 0.56) * shrubCluster * ringBlend * u_push.ringExtents.z;
                if (rndKeep > keepProb) {
                    return;
                }
                biomeKind = (mask.r > 0.14 || slopeNy < 0.80) ? (1.0 + atlasVar) : (4.0 + atlasVar);
                finalScale = u_push.ringExtents.y * clamp(lidarHeightM / 1.35, 0.40, 1.85);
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
