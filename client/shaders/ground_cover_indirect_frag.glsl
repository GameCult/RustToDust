#version 450

layout(location = 0) in vec3 v_worldPos;
layout(location = 1) in vec3 v_worldNormal;
layout(location = 2) in vec2 v_uv;
layout(location = 3) in vec4 v_meta; // x=tip, y=biomeKind+atlasVariant, z=rndSeed, w=terrainSunTerm
layout(location = 4) in vec3 v_worldTangent;

layout(location = 0) out vec4 out_color;

layout(set = 0, binding = 0, std140) uniform GroundCoverFrame {
    mat4 viewProj;
    vec4 frustumPlanes[6];
    vec4 camPosTime;
    vec4 sunDirEnergy;
    vec4 sunColorHorizon;
    vec4 hazeColorAerial;
    vec4 fogParams;         // x=fullW, y=fullH, z=zNear, w=zFar (screen-space depth raymarch params)
    vec4 demParams;
    vec4 outerDemParams;
    vec4 deltaTiles[4];
    vec4 deltaTexParams;
    vec4 flowOriginVoxel;
    vec4 flowInvExtentFlags;
    uvec4 modeParams;
    vec4 mapHeightBounds;
    vec4 valleyFogParams;   // x=valleyDensity, y=bottomY, z=topY, w=heightFalloff
    vec4 liveAtmoParams;    // x=skyExposure, y=volFogLength, z=nightFactor, w=pad
    vec4 weatherWindParams; // xyz=rtd_weather_wind vel, w=windSpeedMps
} u_frame;

layout(set = 0, binding = 3) uniform sampler2D u_skyviewLut;
layout(set = 0, binding = 4) uniform sampler2D u_surfaceTex;
layout(set = 0, binding = 5) uniform sampler2DArray u_foliageAlbedoArr;
layout(set = 0, binding = 6) uniform sampler2DArray u_foliageNormalArr;
layout(set = 0, binding = 7) uniform sampler2DArray u_foliageOrmtArr;
layout(set = 0, binding = 8) uniform sampler2D u_opaqueDepth;

float linearizeReverseZ(float rawDepth, float zN, float zF) {
    if (rawDepth <= 0.0) {
        return zF;
    }
    return (zN * zF) / max(1e-5, zN + rawDepth * (zF - zN));
}

float interleavedGradientNoise(vec2 px) {
    return fract(52.9829189 * fract(dot(px, vec2(0.06711056, 0.00583715))));
}

// Fast bounded 12-step screen-space shadow raymarch along sunDir against the pre-grass opaque scene depth buffer.
// Gives grass crisp pixel-accurate contact & building/wall/tree/ridge shadows with ZERO extra shadow cascades.
float evalScreenSpaceGrassShadow(vec3 worldPos, vec3 sunDir, float camDist, float nightFactor) {
    float zNear = max(0.01, u_frame.fogParams.z);
    float zFar = max(zNear + 1.0, u_frame.fogParams.w);
    if (camDist > 110.0 || sunDir.y < 0.04 || nightFactor > 0.85) {
        return 1.0;
    }
    float distFade = 1.0 - smoothstep(68.0, 110.0, camDist);
    if (distFade <= 0.005) {
        return 1.0;
    }

    float rayLen = clamp(8.0 + camDist * 0.14, 8.0, 20.0);
    float ign = interleavedGradientNoise(gl_FragCoord.xy);
    vec3 rayOrigin = worldPos + vec3(0.0, 0.08, 0.0);

    float occ = 0.0;
    const int STEPS = 12;
    const float INV_STEPS = 1.0 / float(STEPS);

    // Start beyond ContactShadowsCompositorEffect's 0..0.65m near contact range so mid-range building/wall/tree
    // shadows blend smoothly without double-darkening or coarse near-field IGN stipple.
    for (int i = 0; i < STEPS; ++i) {
        float s = (float(i) + 0.42 + ign * 0.36) * INV_STEPS;
        float stepDist = 0.70 + rayLen * (0.22 * s + 0.78 * s * s);
        vec3 sampleWorld = rayOrigin + sunDir * stepDist;
        vec4 clip = u_frame.viewProj * vec4(sampleWorld, 1.0);
        if (clip.w <= zNear) {
            break;
        }
        vec2 sUv = (clip.xy / clip.w) * 0.5 + 0.5;
        if (sUv.x <= 0.0 || sUv.x >= 1.0 || sUv.y <= 0.0 || sUv.y >= 1.0) {
            break;
        }
        float edgeFade = smoothstep(0.0, 0.06, sUv.x) * smoothstep(1.0, 0.94, sUv.x)
                       * smoothstep(0.0, 0.06, sUv.y) * smoothstep(1.0, 0.94, sUv.y);
        if (edgeFade <= 0.005) {
            break;
        }
        float sDepth = textureLod(u_opaqueDepth, sUv, 0.0).r;
        if (sDepth <= 0.0) {
            continue;
        }
        float sampleLinearZ = linearizeReverseZ(sDepth, zNear, zFar);
        float rayLinearZ = clip.w;
        float delta = rayLinearZ - sampleLinearZ;
        float bias = max(0.09, rayLinearZ * 0.005 + stepDist * 0.015);
        float maxThick = clamp(0.65 + stepDist * 0.45 + rayLinearZ * 0.025, 0.65, 6.5);
        if (delta > bias && delta < maxThick) {
            float hitNear = smoothstep(bias, bias * 3.2, delta);
            float hitFar = 1.0 - smoothstep(maxThick * 0.62, maxThick, delta);
            float rayFade = 1.0 - s * 0.28;
            occ = max(occ, hitNear * hitFar * rayFade * edgeFade);
            if (occ > 0.90) {
                break;
            }
        }
    }

    return 1.0 - occ * 0.80 * distFade;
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

vec3 sampleSkyViewIbl(vec3 dir, vec3 sunDir, float horizonElev) {
    vec2 dirXz = dir.xz;
    vec2 sunXz = sunDir.xz;
    float dLen = length(dirXz);
    float sLen = length(sunXz);
    float u = 0.0;
    if (dLen > 1e-5 && sLen > 1e-5) {
        vec2 d2 = dirXz / dLen;
        vec2 s2 = sunXz / sLen;
        float c = clamp(dot(d2, s2), -1.0, 1.0);
        float s = d2.x * s2.y - d2.y * s2.x;
        float dphi = atan(s, c);
        if (dphi < 0.0) {
            dphi += 6.2831853;
        }
        u = dphi / 6.2831853;
    }
    float alpha = asin(clamp(dir.y, -1.0, 1.0));
    float v;
    if (alpha >= horizonElev) {
        float l = sqrt(clamp((alpha - horizonElev) / max(1e-4, 1.5707963 - horizonElev), 0.0, 1.0));
        v = 0.5 + 0.5 * l;
    } else {
        float l = sqrt(clamp((horizonElev - alpha) / max(1e-4, 1.5707963 + horizonElev), 0.0, 1.0));
        v = 0.5 - 0.5 * l;
    }
    v = clamp(v, 0.5 / 128.0, 127.5 / 128.0);
    return textureLod(u_skyviewLut, vec2(u, v), 0.0).rgb;
}

void main() {
    float biomeKind = v_meta.y;
    float rndSeed = v_meta.z;
    vec3 camVec = v_worldPos - u_frame.camPosTime.xyz;
    float camDist = length(camVec);

    bool isRock = (biomeKind >= 5.5);
    bool isShrub = (biomeKind >= 0.5 && biomeKind < 4.5);
    bool isOpaqueBlade = (!isRock && !isShrub);
    bool flipU = (rndSeed > 0.5);
    vec4 albA = vec4(1.0);
    vec2 normRg = vec2(0.5);
    vec4 ormt = vec4(1.0, 0.92, 1.0, 0.22);

    // 100% Opaque Cmd 0 grass/weed blades & Cmd 2 scree rocks NEVER invoke discard or sample alpha-tested card atlases.
    // Only Cmd 1 woody shrubs/vineyards use the 8-layer botanical alpha-cutout Texture2DArray.
    if (isShrub) {
        // Early alpha test BEFORE normal/ORMT texture fetches & lighting math
        float frac10 = fract(biomeKind * 10.0);
        bool altVariant = (frac10 > 0.25 && frac10 < 0.75);
        float atlasLayer = 4.0;
        if (biomeKind < 1.50) {
            atlasLayer = altVariant ? 5.0 : 4.0;       // Layers 4/5: Woody Cliff Scrub
        } else if (biomeKind < 2.50) {
            atlasLayer = 6.0;                          // Layer 6: Woodland Fern / Hazel Branchlet
        } else if (biomeKind < 3.50) {
            atlasLayer = 7.0;                          // Layer 7: Clavau Terraced Grapevine
        } else {
            atlasLayer = altVariant ? 5.0 : 4.0;       // Layers 4/5: Embankment Woody Scrub
        }

        vec2 sampleUv = vec2(flipU ? (1.0 - v_uv.x) : v_uv.x, v_uv.y);
        albA = texture(u_foliageAlbedoArr, vec3(sampleUv, atlasLayer));
        // Castano mip-preserving alpha scissor keeps shrub twigs full at 25..150m
        float mipBoost = 1.0 + smoothstep(10.0, 85.0, camDist) * 0.65;
        if (albA.a * mipBoost < 0.44) {
            discard;
        }
        if (camDist < 42.0) {
            normRg = texture(u_foliageNormalArr, vec3(sampleUv, atlasLayer)).xy;
        }
        if (camDist < 85.0) {
            ormt = texture(u_foliageOrmtArr, vec3(sampleUv, atlasLayer));
        } else {
            ormt = vec4(0.82, 0.90, 0.90, 0.25);
        }
    }

    float tip = v_meta.x;
    float terrainSunTerm = v_meta.w;
    vec3 viewDir = camDist > 1e-4 ? (camVec / camDist) : vec3(0.0, 0.0, -1.0);
    bool isCliffScrub = (biomeKind >= 0.5 && biomeKind < 1.5);
    bool isWildScrub = isCliffScrub || (biomeKind >= 1.5 && biomeKind < 2.5) || (biomeKind >= 3.5 && biomeKind < 4.5);

    // Dark, Desaturated, Zero-Glow Valais Dry Steppe & Limestone/Ironstone Scree Palette (linear HDR: 0.014..0.055 foliage)
    vec3 baseAlbedo;
    vec3 tipAlbedo;
    vec3 strawAlbedo = vec3(0.054, 0.045, 0.022);
    float bladePhase = v_uv.y;
    float bladeHash = fract(rndSeed * 17.13 + bladePhase * 7.31);
    bool isFlowerTip = false;
    vec3 flowerTipCol = vec3(0.0);

    if (biomeKind < 0.10) {
        // Valais Meadow Dry Steppe Grass (fescue/brome): dark olive-sage base -> bent dry-ochre tips
        baseAlbedo = vec3(0.018, 0.024, 0.012);
        tipAlbedo = mix(vec3(0.032, 0.040, 0.019), vec3(0.052, 0.045, 0.022), bladeHash);
        strawAlbedo = vec3(0.055, 0.046, 0.023);
    } else if (biomeKind < 0.19) {
        // Valais Rocky Steppe Bunchgrass: parched sage-brown to dry straw tips
        baseAlbedo = vec3(0.017, 0.021, 0.011);
        tipAlbedo = mix(vec3(0.034, 0.036, 0.018), vec3(0.054, 0.046, 0.023), bladeHash);
        strawAlbedo = vec3(0.056, 0.047, 0.024);
    } else if (biomeKind < 0.32) {
        // Shaggy Weeds & Dry Seed Stalks (12-16%): dusty grey-green mugwort/thistle/dock -> dry tan seed plumes
        bool isTallStalk = (bladePhase < 0.10 || (bladePhase > 0.30 && bladePhase < 0.50) || bladePhase > 0.70);
        baseAlbedo = vec3(0.019, 0.023, 0.015);
        tipAlbedo = isTallStalk
            ? mix(vec3(0.046, 0.040, 0.025), vec3(0.055, 0.046, 0.026), bladeHash)
            : mix(vec3(0.026, 0.033, 0.021), vec3(0.038, 0.041, 0.026), bladeHash);
        strawAlbedo = vec3(0.054, 0.045, 0.026);
    } else if (biomeKind < 0.50) {
        // Sparse Localized Faint Floral Specks (<= 1-2%): dark olive-sage stem + tiny muted yarrow/hawkweed tip on 2 blades
        baseAlbedo = vec3(0.018, 0.024, 0.013);
        tipAlbedo = vec3(0.031, 0.038, 0.019);
        strawAlbedo = vec3(0.048, 0.042, 0.022);
        bool isFlowerStem = ((bladePhase > 0.12 && bladePhase < 0.28) || (bladePhase > 0.52 && bladePhase < 0.68));
        if (isFlowerStem && tip > 0.76) {
            isFlowerTip = true;
            // 0.36 = faint dusty off-white yarrow, 0.42 = dull faded ochre hawkweed (strictly muted, never neon)
            flowerTipCol = (biomeKind < 0.39)
                ? vec3(0.092, 0.088, 0.074)
                : vec3(0.082, 0.068, 0.028);
        }
    } else if (biomeKind < 1.5) {
        // Biome 1: Valere / Tourbillon compact twiggy cliff scrub (dark parched olive-sage & dry russet)
        baseAlbedo = vec3(0.022, 0.028, 0.014);
        tipAlbedo = mix(vec3(0.034, 0.042, 0.020), vec3(0.052, 0.046, 0.024), rndSeed);
        strawAlbedo = vec3(0.055, 0.046, 0.024);
    } else if (biomeKind < 2.5) {
        // Biome 2: Valais woodland understory (dark desaturated olive-pine fern/hazel matching .clod trees)
        baseAlbedo = vec3(0.018, 0.027, 0.013);
        tipAlbedo = mix(vec3(0.028, 0.039, 0.017), vec3(0.038, 0.047, 0.021), rndSeed);
        strawAlbedo = vec3(0.048, 0.041, 0.021);
    } else if (biomeKind < 3.5) {
        // Biome 3: Clavau terraced vineyard canopy (dark muted Valais vine olive-green, zero neon)
        baseAlbedo = vec3(0.022, 0.034, 0.014);
        tipAlbedo = mix(vec3(0.034, 0.048, 0.019), vec3(0.050, 0.046, 0.022), rndSeed);
        strawAlbedo = vec3(0.055, 0.044, 0.021);
    } else if (biomeKind < 4.5) {
        // Biome 4: Valais highway / riverbank embankment scrub (dark matte olive-sage & woody twigs)
        baseAlbedo = vec3(0.018, 0.028, 0.013);
        tipAlbedo = mix(vec3(0.028, 0.040, 0.018), vec3(0.040, 0.046, 0.021), rndSeed);
        strawAlbedo = vec3(0.050, 0.042, 0.022);
    } else if (biomeKind < 5.5) {
        // Biome 5: Desert dry bunchgrass (warm dusty ochre, zero green)
        baseAlbedo = vec3(0.085, 0.058, 0.026);
        tipAlbedo = mix(vec3(0.125, 0.092, 0.042), vec3(0.165, 0.122, 0.056), rndSeed);
        strawAlbedo = vec3(0.155, 0.115, 0.052);
    } else if (biomeKind < 6.5) {
        // Biome 6: Valais angular limestone/schist scree (linear HDR matched to Valere cliff & limestone talus)
        vec3 coolSchist = vec3(0.145, 0.148, 0.152);
        vec3 neutralLime = vec3(0.205, 0.192, 0.170);
        vec3 warmBuff = vec3(0.255, 0.232, 0.196);
        vec3 stoneCol = (rndSeed < 0.5)
            ? mix(coolSchist, neutralLime, rndSeed * 2.0)
            : mix(neutralLime, warmBuff, (rndSeed - 0.5) * 2.0);
        float grain = valueNoise(v_worldPos.xz * 7.5 + vec2(v_worldPos.y * 4.0, rndSeed * 19.0));
        stoneCol *= mix(0.86, 1.14, grain);
        baseAlbedo = stoneCol * 0.82;
        tipAlbedo = stoneCol * 1.08;
    } else {
        // Biome 7: Desert ironstone / sandstone scree
        vec3 rockCol = mix(vec3(0.22, 0.105, 0.050), vec3(0.35, 0.185, 0.082), rndSeed);
        float grain = valueNoise(v_worldPos.xz * 7.0 + vec2(v_worldPos.y * 3.5, rndSeed * 13.0));
        rockCol *= mix(0.85, 1.15, grain);
        baseAlbedo = rockCol * 0.82;
        tipAlbedo = rockCol * 1.06;
    }

    float leafMask = isRock ? 0.0 : (isOpaqueBlade ? 1.0 : smoothstep(0.25, 0.55, ormt.b));
    float atlasAo = isShrub ? clamp(ormt.r, 0.25, 1.0) : 1.0;
    float atlasSss = isRock ? 0.0 : (isOpaqueBlade ? (0.18 * smoothstep(0.25, 0.95, tip)) : (clamp(ormt.a, 0.0, 1.0) * leafMask * 0.35));

    vec3 albedo = mix(baseAlbedo, tipAlbedo, clamp(tip, 0.0, 1.0));
    if (isOpaqueBlade) {
        // Procedural blade-vein & dry-tip variation for opaque steppe blades (zero texture fetch)
        float midrib = 1.0 - abs(v_uv.x - 0.5) * 2.0;
        float dryTip = smoothstep(0.54, 0.96, tip) * mix(0.28, 0.82, bladeHash);
        albedo = mix(albedo, strawAlbedo, dryTip);
        albedo *= mix(0.88, 1.08, midrib);
        if (isFlowerTip) {
            albedo = mix(albedo, flowerTipCol, smoothstep(0.76, 0.90, tip));
        }
    } else if (isShrub) {
        // Differentiate woody bark/twigs (ormt.b < 0.4 -> natural matte bark) vs chlorophyll leaves (ormt.b >= 0.4)
        float atlasLum = dot(albA.rgb, vec3(0.299, 0.587, 0.114));
        float strawW = clamp((albA.r - albA.g * 0.88) * 4.2, 0.0, 1.0);
        vec3 leafCol = mix(albedo, strawAlbedo, strawW * 0.35) * clamp(atlasLum / 0.24, 0.52, 1.18);
        vec3 barkCol = max(albA.rgb * 0.32, vec3(0.022, 0.019, 0.016));
        albedo = mix(barkCol, leafCol, leafMask);
    }

    // Root-mat terrain ground-contact tinting on Sion (blends basal steppe roots into terrain turf while keeping dark matte Valais range)
    if (u_frame.modeParams.x != 0u) {
        float mapSize = max(1.0, u_frame.demParams.w);
        float halfArena = mapSize * 0.5;
        vec2 worldUv = clamp((v_worldPos.xz + halfArena) / mapSize, vec2(0.0), vec2(1.0));
        vec3 surfSrgb = textureLod(u_surfaceTex, worldUv, 1.0).rgb;
        vec3 surfLin = pow(max(surfSrgb, vec3(0.0)), vec3(2.2));
        bool isTurf = (!isRock && biomeKind < 0.50);
        // Clamp ortho surface sample to dark matte Valais range so bright ortho patches never make grass glow
        float surfLum = dot(surfLin, vec3(0.2126, 0.7152, 0.0722));
        vec3 clampedSurf = (surfLum > 0.065) ? (surfLin * (0.065 / surfLum)) : surfLin;
        if (isTurf) {
            float rootBlend = mix(0.55, 0.08, smoothstep(0.0, 0.55, tip));
            albedo = mix(albedo, clampedSurf * 0.88, rootBlend);
        } else {
            float rootBlend = isRock
                ? ((1.0 - tip) * 0.28)
                : (pow(clamp(1.0 - tip, 0.0, 1.0), 1.5) * 0.28 * mix(0.35, 1.0, leafMask));
            albedo = mix(albedo, clampedSurf * 0.86, rootBlend);
        }
    }

    vec3 n = normalize(v_worldNormal);
    if (!isRock) {
        vec3 tanW = normalize(v_worldTangent);
        if (!gl_FrontFacing) {
            // Flip only horizontal XZ normal on back-facing blades/cards; NEVER negate upward n.y
            n = vec3(-n.x, n.y, -n.z);
            tanW = -tanW;
        }
        if (isShrub && camDist < 42.0) {
            vec3 bitanW = cross(n, tanW);
            float bLen = length(bitanW);
            bitanW = (bLen > 1e-4) ? (bitanW / bLen) : vec3(0.0, 1.0, 0.0);
            if (bitanW.y < 0.0) {
                bitanW = -bitanW;
            }
            vec2 nxy = normRg * 2.0 - 1.0;
            if (flipU) {
                nxy.x = -nxy.x;
            }
            float nz = sqrt(max(0.10, 1.0 - clamp(dot(nxy, nxy), 0.0, 0.90)));
            vec3 tsN = normalize(vec3(nxy, nz));
            n = normalize(tanW * (tsN.x * 0.68) + bitanW * (tsN.y * 0.68) + n * tsN.z);
            n.y = max(n.y, 0.14);
            n = normalize(n);
        }
    }
    if (isRock) {
        vec3 faceCross = cross(dFdx(v_worldPos), dFdy(v_worldPos));
        float fcLen = length(faceCross);
        if (fcLen > 1e-6) {
            vec3 faceN = faceCross / fcLen;
            if (dot(faceN, n) < 0.0) {
                faceN = -faceN;
            }
            n = normalize(mix(n, faceN, 0.62));
        }
        // Solid opaque rock faces never face away from camera on visible outer shell
        if (dot(n, -viewDir) < 0.0) {
            n = -n;
        }
    }

    vec3 sunDir = normalize(u_frame.sunDirEnergy.xyz);
    float sunEnergy = u_frame.sunDirEnergy.w;
    vec3 sunColor = u_frame.sunColorHorizon.rgb;
    float horizonElev = u_frame.sunColorHorizon.w;

    // Deep root AO (0.15 -> 1.0 on steppe grass/weeds) prevents flat pastel-sticker look.
    float aoFloor = isRock ? 0.68 : (isShrub ? 0.42 : 0.15);
    float aoRamp = isShrub ? smoothstep(0.0, 0.72, tip) : smoothstep(0.0, 0.72, tip);
    float atlasAoFloor = isShrub ? 0.62 : 1.0;
    float ao = mix(aoFloor, 1.0, aoRamp) * mix(atlasAoFloor, 1.0, atlasAo);

    // SkyView LUT hemisphere IBL scaled by live skyExposure + matching nocturnal ambient floor from AtmosphereSystem
    float skyExposure = max(0.05, u_frame.liveAtmoParams.x);
    float nightFactor = clamp(u_frame.liveAtmoParams.z, 0.0, 1.0);

    // Mid-range screen-space building/wall/tree/ridge shadows against pre-grass opaque depth buffer
    float ssShadow = evalScreenSpaceGrassShadow(v_worldPos, sunDir, camDist, nightFactor);
    float directVis = max(0.18, terrainSunTerm) * ssShadow;

    // Diffuse sun + terrain/screen-space shadow: tightened wrap (0.20 on grass) for crisp sunlit-vs-shaded 3D blade contrast
    float wrapFloor = isShrub ? 0.26 : 0.20;
    float wrapNdotL = clamp(dot(n, sunDir) * (1.0 - wrapFloor) + wrapFloor, 0.0, 1.0);
    float lambert = max(dot(n, sunDir), 0.0);
    float diffTerm = isRock
        ? (lambert * 0.65 + 0.35 * wrapNdotL)
        : mix(lambert * 0.55 + 0.45 * wrapNdotL, wrapNdotL, leafMask);
    // Grounded basal self-shadowing: roots receive reduced direct sun so blades emerge from dark turf shadow
    float rootSunOcc = isRock ? 1.0 : mix(isShrub ? 0.52 : 0.26, 1.0, smoothstep(0.0, 0.60, tip));
    vec3 directSun = sunColor * sunEnergy * (diffTerm * directVis * rootSunOcc);

    // Subtle dry-steppe backlit translucency (strictly muted warm olive-straw, zero glowing neon green)
    vec3 subsurface = vec3(0.0);
    if (!isRock && atlasSss > 0.01) {
        float backDot = pow(clamp(dot(viewDir, sunDir), 0.0, 1.0), 3.0);
        vec3 sssTint = (biomeKind >= 4.5 && biomeKind < 5.5)
            ? vec3(0.14, 0.10, 0.04)
            : vec3(0.065, 0.072, 0.028);
        subsurface = sssTint * sunColor * sunEnergy * (backDot * 0.42 + 0.08 * wrapNdotL) * (0.25 + 0.75 * tip) * atlasSss * directVis;
    }

    // Matte Valais cuticle sheen (roughness 0.88..0.96, low specular 0.03..0.05 — zero plastic/wet gloss)
    vec3 waxyGlint = vec3(0.0);
    if (!isRock && leafMask > 0.01 && camDist < 65.0 && nightFactor < 0.85) {
        vec3 toCamV = -viewDir;
        vec3 halfV = normalize(sunDir + toCamV);
        float ndoth = max(dot(n, halfV), 0.0);
        float ndotv = max(dot(n, toCamV), 0.0);
        float tipGlintMask = smoothstep(0.40, 0.96, tip) * leafMask;
        float specSharp = pow(ndoth, 18.0);
        float fresnel = pow(max(1.0 - ndotv, 0.0), 3.0);
        float sunGrazing = smoothstep(-0.15, 0.65, sunDir.y + 0.25) * max(0.0, dot(n, sunDir) * 0.5 + 0.5);
        float glintDistFade = 1.0 - smoothstep(28.0, 65.0, camDist);
        vec3 glintTint = mix(sunColor, vec3(0.92, 0.88, 0.74), 0.35);
        float glintStrength = isShrub ? 0.04 : 0.045;
        waxyGlint = glintTint * sunEnergy * (specSharp * 0.65 + fresnel * sunGrazing * 0.25)
            * tipGlintMask * glintStrength * (0.72 + 0.56 * rndSeed) * glintDistFade * directVis * (1.0 - nightFactor);
    }

    vec3 skyZenith = textureLod(u_skyviewLut, vec2(0.0, 127.5 / 128.0), 0.0).rgb * skyExposure;
    vec3 skyIbl;
    if (camDist < 45.0) {
        vec3 skyDir = sampleSkyViewIbl(normalize(mix(n, vec3(0.0, 1.0, 0.0), 0.65)), sunDir, horizonElev) * skyExposure;
        skyIbl = mix(skyZenith, skyDir, 0.55) * (isShrub ? 0.74 : (isRock ? 0.62 : 0.56));
    } else {
        skyIbl = skyZenith * (isShrub ? 0.72 : (isRock ? 0.60 : 0.54));
    }
    // Match AtmosphereSystem's night AmbientLightColor=(0.14,0.20,0.34) + moon sky bounce so night grass matches terrain (~21-31 sRGB, never pitch-black or glowing)
    skyIbl += vec3(0.075, 0.115, 0.165) * nightFactor;

    // Unified 0..far aerial perspective & cloud ground shadows are applied downstream by volumetric_composite.glsl (single owner, zero double-fogging).
    vec3 radiance = albedo * (directSun + skyIbl * ao) + (subsurface + waxyGlint) * ao;

    out_color = vec4(max(radiance, vec3(0.0)), 1.0);
}
