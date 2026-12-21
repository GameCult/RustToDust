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
    bool flipU = (rndSeed > 0.5);
    vec4 albA = vec4(1.0);
    vec2 normRg = vec2(0.5);
    vec4 ormt = vec4(1.0, 0.72, 1.0, 0.75);

    if (!isRock) {
        // Early alpha test BEFORE normal/ORMT texture fetches & lighting math (cuts ~65% transparent-pixel bandwidth)
        float frac10 = fract(biomeKind * 10.0);
        bool altVariant = (frac10 > 0.25 && frac10 < 0.75);
        float atlasLayer = 0.0;
        if (biomeKind < 0.15) {
            atlasLayer = altVariant ? 1.0 : 0.0;       // Layers 0/1: Valais Meadow Tussock Fans
        } else if (biomeKind < 0.50) {
            atlasLayer = altVariant ? 3.0 : 2.0;       // Layers 2/3: Valais Rocky Steppe Bunchgrass
        } else if (biomeKind < 1.50) {
            atlasLayer = altVariant ? 5.0 : 4.0;       // Layers 4/5: Woody Cliff Scrub
        } else if (biomeKind < 2.50) {
            atlasLayer = 6.0;                          // Layer 6: Woodland Fern / Hazel Branchlet
        } else if (biomeKind < 3.50) {
            atlasLayer = 7.0;                          // Layer 7: Clavau Terraced Grapevine
        } else if (biomeKind < 4.50) {
            atlasLayer = altVariant ? 5.0 : 4.0;       // Layers 4/5: Embankment Woody Scrub
        } else {
            atlasLayer = altVariant ? 3.0 : 2.0;       // Layers 2/3: Desert Dry Bunchgrass
        }

        vec2 sampleUv = vec2(flipU ? (1.0 - v_uv.x) : v_uv.x, v_uv.y);
        albA = texture(u_foliageAlbedoArr, vec3(sampleUv, atlasLayer));
        // Castano mip-preserving alpha scissor keeps grass blades & shrub twigs full at 25..150m
        // Smooth overhead-angle dissolve for grass tussocks so looking straight down blends cleanly into terrain turf
        float mipBoost = 1.0 + smoothstep(10.0, 85.0, camDist) * 0.65;
        float overheadFade = 1.0;
        if (biomeKind < 0.50) {
            vec3 toCam = -camVec / max(camDist, 1e-4);
            overheadFade = 1.0 - smoothstep(0.76, 0.96, toCam.y) * 0.72;
        }
        if (albA.a * mipBoost * overheadFade < 0.44) {
            discard;
        }
        if (camDist < 42.0) {
            normRg = texture(u_foliageNormalArr, vec3(sampleUv, atlasLayer)).xy;
        }
        if (camDist < 85.0) {
            ormt = texture(u_foliageOrmtArr, vec3(sampleUv, atlasLayer));
        } else {
            ormt = vec4(0.82, 0.72, 0.90, 0.48);
        }
    }

    float tip = v_meta.x;
    float terrainSunTerm = v_meta.w;
    vec3 viewDir = camDist > 1e-4 ? (camVec / camDist) : vec3(0.0, 0.0, -1.0);
    bool isShrub = (biomeKind >= 0.5 && biomeKind < 4.5);
    bool isCliffScrub = (biomeKind >= 0.5 && biomeKind < 1.5);
    bool isWildScrub = isCliffScrub || (biomeKind >= 1.5 && biomeKind < 2.5) || (biomeKind >= 3.5 && biomeKind < 4.5);

    // Valais Alpine Steppe, Cultivated Chlorophyll & Limestone/Ironstone Scree Palette (linear HDR)
    vec3 baseAlbedo;
    vec3 tipAlbedo;
    vec3 strawAlbedo = vec3(0.20, 0.16, 0.06);
    if (biomeKind < 0.15) {
        // Biome 0.0: Valley meadow & verge arched tussocks (warm Valais late-summer olive matching terrain turf)
        baseAlbedo = vec3(0.055, 0.098, 0.024);
        tipAlbedo = mix(vec3(0.115, 0.165, 0.038), vec3(0.165, 0.160, 0.052), rndSeed);
        strawAlbedo = vec3(0.210, 0.175, 0.068);
    } else if (biomeKind < 0.5) {
        // Biome 0.3: Valais rocky-slope alpine steppe bunchgrass (muted olive-sage to warm dry straw)
        baseAlbedo = vec3(0.048, 0.068, 0.022);
        tipAlbedo = mix(vec3(0.095, 0.128, 0.038), vec3(0.185, 0.168, 0.062), rndSeed);
        strawAlbedo = vec3(0.225, 0.185, 0.078);
    } else if (biomeKind < 1.5) {
        // Biome 1: Valere / Tourbillon compact twiggy cliff scrub (lifted sunlit Valais olive-sage & russet tips)
        baseAlbedo = vec3(0.072, 0.098, 0.038);
        tipAlbedo = mix(vec3(0.118, 0.162, 0.058), vec3(0.192, 0.166, 0.068), rndSeed);
        strawAlbedo = vec3(0.215, 0.174, 0.078);
    } else if (biomeKind < 2.5) {
        // Biome 2: Valais woodland understory (calibrated olive-sage fern/hazel; resists crushing to charcoal in canopy shade)
        baseAlbedo = vec3(0.056, 0.094, 0.034);
        tipAlbedo = mix(vec3(0.094, 0.148, 0.048), vec3(0.142, 0.176, 0.058), rndSeed);
        strawAlbedo = vec3(0.162, 0.138, 0.058);
    } else if (biomeKind < 3.5) {
        // Biome 3: Clavau terraced vineyard canopy (lifted sunlit Valais olive-emerald & subtle late-summer russet)
        baseAlbedo = vec3(0.068, 0.118, 0.030);
        tipAlbedo = mix(vec3(0.115, 0.178, 0.044), vec3(0.185, 0.168, 0.052), rndSeed);
        strawAlbedo = vec3(0.220, 0.162, 0.056);
    } else if (biomeKind < 4.5) {
        // Biome 4: Valais highway / riverbank embankment scrub (natural olive-sage & woody twigs)
        baseAlbedo = vec3(0.052, 0.090, 0.032);
        tipAlbedo = mix(vec3(0.084, 0.142, 0.044), vec3(0.128, 0.168, 0.054), rndSeed);
        strawAlbedo = vec3(0.162, 0.138, 0.060);
    } else if (biomeKind < 5.5) {
        // Biome 5: Desert dry bunchgrass (warm golden-ochre, zero green)
        baseAlbedo = vec3(0.22, 0.15, 0.07);
        tipAlbedo = mix(vec3(0.30, 0.22, 0.10), vec3(0.38, 0.28, 0.13), rndSeed);
        strawAlbedo = vec3(0.36, 0.27, 0.12);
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

    float leafMask = isRock ? 0.0 : smoothstep(0.25, 0.55, ormt.b);
    float atlasAo = isRock ? 1.0 : clamp(ormt.r, 0.25, 1.0);
    float atlasSss = isRock ? 0.0 : (clamp(ormt.a, 0.0, 1.0) * leafMask);

    vec3 albedo = mix(baseAlbedo, tipAlbedo, clamp(tip, 0.0, 1.0));
    if (!isRock) {
        // Differentiate woody bark/twigs (ormt.b < 0.4 -> natural matte bark) vs chlorophyll leaves/blades (ormt.b >= 0.4)
        float atlasLum = dot(albA.rgb, vec3(0.299, 0.587, 0.114));
        float strawW = clamp((albA.r - albA.g * 0.88) * 4.2, 0.0, 1.0);
        float lumMax = isShrub ? 1.32 : 1.55;
        vec3 leafCol = mix(albedo, strawAlbedo, strawW * (isShrub ? 0.30 : 0.85)) * clamp(atlasLum / 0.24, 0.48, lumMax);
        vec3 barkCol = (biomeKind >= 4.5 && biomeKind < 5.5)
            ? (vec3(0.20, 0.14, 0.08) * clamp(atlasLum / 0.08, 0.65, 1.35))
            : max(albA.rgb * 0.85, vec3(0.055, 0.048, 0.038));
        albedo = mix(barkCol, leafCol, leafMask);
    }

    // Root-mat terrain ground-contact tinting on Sion (blends basal meadow blades seamlessly into terrain turf,
    // while normalizing dark baked ortho canopy-shadow pixels so understory shrubs never crush to charcoal-black)
    if (u_frame.modeParams.x != 0u) {
        float mapSize = max(1.0, u_frame.demParams.w);
        float halfArena = mapSize * 0.5;
        vec2 worldUv = clamp((v_worldPos.xz + halfArena) / mapSize, vec2(0.0), vec2(1.0));
        vec3 surfSrgb = textureLod(u_surfaceTex, worldUv, 1.0).rgb;
        vec3 surfLin = pow(max(surfSrgb, vec3(0.0)), vec3(2.2));
        bool isTurf = (!isRock && biomeKind < 0.50);
        float surfLum = dot(surfLin, vec3(0.2126, 0.7152, 0.0722));
        float minSurfLum = isTurf ? 0.042 : 0.068;
        vec3 safeSurfLin = (surfLum < minSurfLum)
            ? ((surfLum > 1e-4) ? (surfLin * (minSurfLum / surfLum)) : vec3(0.055, 0.078, 0.036))
            : surfLin;
        if (isTurf) {
            float rootBlend = mix(0.88, 0.18, smoothstep(0.0, 0.65, tip)) * mix(0.45, 1.0, leafMask);
            albedo = mix(albedo, safeSurfLin * 0.96, rootBlend);
        } else {
            float rootBlend = isRock
                ? ((1.0 - tip) * 0.28)
                : (pow(clamp(1.0 - tip, 0.0, 1.0), 1.5) * 0.34 * mix(0.35, 1.0, leafMask));
            albedo = mix(albedo, safeSurfLin * 0.92, rootBlend);
        }
    }

    vec3 n = normalize(v_worldNormal);
    if (!isRock) {
        vec3 tanW = normalize(v_worldTangent);
        if (!gl_FrontFacing) {
            // Flip only horizontal XZ normal on back-facing tussock/shrub cards; NEVER negate upward n.y
            n = vec3(-n.x, n.y, -n.z);
            tanW = -tanW;
        }
        if (camDist < 42.0) {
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

    // Ground & botanical self-AO darkening near roots/interior: deep grounded grass roots (0.24 -> 1.0)
    // prevent flat pastel-sticker look while lifted shrub floor resists charcoal blotches in understory shade.
    float aoFloor = isRock ? 0.68 : (isShrub ? 0.54 : 0.24);
    float aoRamp = isShrub ? smoothstep(0.0, 0.72, tip) : smoothstep(0.0, 0.65, tip);
    float atlasAoFloor = isShrub ? 0.68 : 0.55;
    float ao = mix(aoFloor, 1.0, aoRamp) * mix(atlasAoFloor, 1.0, atlasAo);

    // SkyView LUT hemisphere IBL scaled by live skyExposure + matching nocturnal ambient floor from AtmosphereSystem
    float skyExposure = max(0.05, u_frame.liveAtmoParams.x);
    float nightFactor = clamp(u_frame.liveAtmoParams.z, 0.0, 1.0);

    // Mid-range screen-space building/wall/tree/ridge shadows against pre-grass opaque depth buffer
    float ssShadow = evalScreenSpaceGrassShadow(v_worldPos, sunDir, camDist, nightFactor);
    float directVis = max(0.18, terrainSunTerm) * ssShadow;

    // Diffuse sun + terrain/screen-space shadow: tightened wrap (0.22 on grass) for crisp sunlit-vs-shaded 3D blade contrast
    float wrapFloor = isShrub ? 0.30 : 0.22;
    float wrapNdotL = clamp(dot(n, sunDir) * (1.0 - wrapFloor) + wrapFloor, 0.0, 1.0);
    float lambert = max(dot(n, sunDir), 0.0);
    float diffTerm = isRock
        ? (lambert * 0.65 + 0.35 * wrapNdotL)
        : mix(lambert * 0.55 + 0.45 * wrapNdotL, wrapNdotL, leafMask);
    // Grounded basal self-shadowing: roots receive reduced direct sun so blades emerge from dark turf shadow
    float rootSunOcc = isRock ? 1.0 : mix(isShrub ? 0.62 : 0.38, 1.0, smoothstep(0.0, 0.55, tip));
    vec3 directSun = sunColor * sunEnergy * (diffTerm * directVis * rootSunOcc);

    // Chlorophyll subsurface translucency when backlit by the sun (modulated by ormt.a & ssShadow; ZERO on wood & scree rocks)
    vec3 subsurface = vec3(0.0);
    if (!isRock && atlasSss > 0.01) {
        float backDot = pow(clamp(dot(viewDir, sunDir), 0.0, 1.0), 3.0);
        bool isVineyard = (biomeKind >= 2.5 && biomeKind < 3.5);
        vec3 sssTint = isWildScrub
            ? vec3(0.19, 0.25, 0.07)
            : (isVineyard ? vec3(0.26, 0.36, 0.06) : ((biomeKind < 4.5) ? vec3(0.18, 0.34, 0.05) : vec3(0.32, 0.24, 0.10)));
        subsurface = sssTint * sunColor * sunEnergy * (backDot * 0.60 + 0.14 * wrapNdotL) * (0.35 + 0.65 * tip) * atlasSss * directVis;
    }

    // Sun-grazing waxy tip specular glint on upper chlorophyll blade cuticles (suppressed in shadow & beyond 82m)
    vec3 waxyGlint = vec3(0.0);
    if (!isRock && leafMask > 0.01 && camDist < 84.0 && nightFactor < 0.85) {
        vec3 toCamV = -viewDir;
        vec3 halfV = normalize(sunDir + toCamV);
        float ndoth = max(dot(n, halfV), 0.0);
        float ndotv = max(dot(n, toCamV), 0.0);
        float tipGlintMask = smoothstep(0.32, 0.96, tip) * leafMask;
        float specSharp = pow(ndoth, isShrub ? 28.0 : 42.0);
        float fresnel = pow(max(1.0 - ndotv, 0.0), 3.0);
        float sunGrazing = smoothstep(-0.15, 0.65, sunDir.y + 0.25) * max(0.0, dot(n, sunDir) * 0.5 + 0.5);
        float glintDistFade = 1.0 - smoothstep(38.0, 82.0, camDist);
        vec3 glintTint = mix(sunColor, vec3(1.0, 0.96, 0.78), 0.35);
        float glintStrength = isShrub ? 0.32 : 0.78;
        waxyGlint = glintTint * sunEnergy * (specSharp * 1.05 + fresnel * sunGrazing * 0.40)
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
