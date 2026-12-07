#version 450

layout(location = 0) in vec3 v_worldPos;
layout(location = 1) in vec3 v_worldNormal;
layout(location = 2) in vec2 v_uv;
layout(location = 3) in vec4 v_meta; // x=tip, y=biomeKind, z=rndSeed, w=terrainSunTerm

layout(location = 0) out vec4 out_color;

layout(set = 0, binding = 0, std140) uniform GroundCoverFrame {
    mat4 viewProj;
    vec4 frustumPlanes[6];
    vec4 camPosTime;
    vec4 sunDirEnergy;
    vec4 sunColorHorizon;
    vec4 hazeColorAerial;
    vec4 fogParams;
    vec4 demParams;
    vec4 outerDemParams;
    vec4 deltaTiles[4];
    vec4 deltaTexParams;
    vec4 flowOriginVoxel;
    vec4 flowInvExtentFlags;
    uvec4 modeParams;
    vec4 mapHeightBounds;
} u_frame;

layout(set = 0, binding = 3) uniform sampler2D u_skyviewLut;
layout(set = 0, binding = 4) uniform sampler2D u_surfaceTex;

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

// Organic multi-lobed leaf cluster alpha silhouette for crossed shrub/vineyard cards;
// Biome 1 (Valais rocky cliff scrub) uses finer ragged twiggy micro-breakup instead of smooth rounded paddles.
float evalShrubAlpha(vec2 uv, float rndSeed, float camDist, bool isCliffScrub) {
    vec2 centered = uv - vec2(0.5, isCliffScrub ? 0.38 : 0.45);
    float domeDist = length(vec2(centered.x * (isCliffScrub ? 1.05 : 1.15), centered.y * (isCliffScrub ? 1.42 : 1.18)));
    float leafNoise = valueNoise(uv * vec2(isCliffScrub ? 11.5 : 7.5, isCliffScrub ? 12.5 : 8.5) + vec2(rndSeed * 19.3, rndSeed * 7.1));
    float microLobe = valueNoise(uv * vec2(isCliffScrub ? 23.0 : 14.0, isCliffScrub ? 24.0 : 14.0) + vec2(rndSeed * 31.7, 5.2));
    // Soften cutout detail gently with distance so Ring 3 stays solid without subpixel breakup
    float detailW = mix(isCliffScrub ? 0.52 : 0.38, 0.14, smoothstep(180.0, 800.0, camDist));
    float shape = 1.0 - domeDist * 1.85 + (leafNoise - 0.45) * detailW + (microLobe - 0.5) * (detailW * (isCliffScrub ? 0.72 : 0.45));
    // Taper out near bottom corners while anchoring central stem base
    float baseAnchor = smoothstep(0.0, 0.18, uv.y) + (1.0 - smoothstep(0.05, 0.25, abs(uv.x - 0.5))) * 0.35;
    return clamp(shape * min(1.0, baseAnchor), 0.0, 1.0);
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
    float tip = v_meta.x;
    float biomeKind = v_meta.y;
    float rndSeed = v_meta.z;
    float terrainSunTerm = v_meta.w;

    vec3 camVec = v_worldPos - u_frame.camPosTime.xyz;
    float camDist = length(camVec);
    vec3 viewDir = camDist > 1e-4 ? (camVec / camDist) : vec3(0.0, 0.0, -1.0);

    bool isRock = (biomeKind >= 5.5);
    bool isShrub = (biomeKind >= 0.5 && biomeKind < 4.5);
    bool isCliffScrub = (biomeKind >= 0.5 && biomeKind < 1.5);
    bool isWildScrub = isCliffScrub || (biomeKind >= 1.5 && biomeKind < 2.5) || (biomeKind >= 3.5 && biomeKind < 4.5);
    float leafFoliageShade = 1.0;
    if (isShrub) {
        bool raggedMask = isWildScrub || (camDist < 45.0);
        float alpha = evalShrubAlpha(v_uv, rndSeed, camDist, raggedMask);
        if (alpha < (raggedMask ? 0.46 : 0.42)) {
            discard;
        }
        leafFoliageShade = mix(0.76, 1.12, smoothstep(0.42, 0.88, alpha));
    }

    // Valais Alpine Steppe, Cultivated Chlorophyll & Limestone/Ironstone Scree Palette (linear HDR)
    vec3 baseAlbedo;
    vec3 tipAlbedo;
    if (biomeKind < 0.15) {
        // Biome 0.0: Valley meadow & verge grass blades
        baseAlbedo = vec3(0.032, 0.088, 0.016);
        tipAlbedo = mix(vec3(0.068, 0.155, 0.026), vec3(0.125, 0.195, 0.036), rndSeed);
    } else if (biomeKind < 0.5) {
        // Biome 0.3: Valais rocky-slope alpine steppe grass tufts (muted olive-sage to warm dry straw)
        baseAlbedo = vec3(0.048, 0.068, 0.022);
        tipAlbedo = mix(vec3(0.095, 0.128, 0.038), vec3(0.185, 0.168, 0.062), rndSeed);
    } else if (biomeKind < 1.5) {
        // Biome 1: Valere / Tourbillon compact twiggy cliff scrub (muted dark olive-sage & warm woody tips)
        baseAlbedo = vec3(0.038, 0.056, 0.022);
        tipAlbedo = mix(vec3(0.065, 0.095, 0.032), vec3(0.118, 0.115, 0.046), rndSeed);
    } else if (biomeKind < 2.5) {
        // Biome 2: Valais woodland understory (muted olive-emerald fern/bramble, lifted out of near-black)
        baseAlbedo = vec3(0.028, 0.068, 0.018);
        tipAlbedo = mix(vec3(0.058, 0.122, 0.032), vec3(0.104, 0.152, 0.044), rndSeed);
    } else if (biomeKind < 3.5) {
        // Biome 3: Clavau terraced vineyard canopy (bright lime-emerald)
        baseAlbedo = vec3(0.032, 0.115, 0.012);
        tipAlbedo = mix(vec3(0.065, 0.195, 0.018), vec3(0.110, 0.255, 0.024), rndSeed);
    } else if (biomeKind < 4.5) {
        // Biome 4: Valais highway / riverbank embankment scrub (natural olive-sage & woody tips)
        baseAlbedo = vec3(0.034, 0.076, 0.022);
        tipAlbedo = mix(vec3(0.068, 0.132, 0.034), vec3(0.114, 0.160, 0.046), rndSeed);
    } else if (biomeKind < 5.5) {
        // Biome 5: Desert dry scrub (warm golden-ochre, zero green)
        baseAlbedo = vec3(0.22, 0.15, 0.07);
        tipAlbedo = mix(vec3(0.30, 0.22, 0.10), vec3(0.38, 0.28, 0.13), rndSeed);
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

    vec3 albedo = mix(baseAlbedo, tipAlbedo, clamp(tip, 0.0, 1.0)) * leafFoliageShade;

    // Ground contact tint blending subtly at roots on Sion
    if (u_frame.modeParams.x != 0u) {
        float mapSize = max(1.0, u_frame.demParams.w);
        float halfArena = mapSize * 0.5;
        vec2 worldUv = clamp((v_worldPos.xz + halfArena) / mapSize, vec2(0.0), vec2(1.0));
        vec3 surfSrgb = textureLod(u_surfaceTex, worldUv, 1.0).rgb;
        vec3 surfLin = pow(max(surfSrgb, vec3(0.0)), vec3(2.2));
        float rootBlend = (1.0 - tip) * (isRock ? 0.28 : 0.22);
        albedo = mix(albedo, surfLin * 0.92, rootBlend);
    }

    vec3 n = normalize(v_worldNormal);
    if (!isRock && !gl_FrontFacing) {
        // Flip only horizontal XZ normal on back-facing grass/shrub cards; NEVER negate upward n.y
        n = vec3(-n.x, n.y, -n.z);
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

    // Ground AO darkening near roots/interior (lifted floor across all foliage & rocks so shaded slopes never crush to black)
    float aoFloor = isRock ? 0.68 : (isShrub ? 0.58 : 0.56);
    float ao = mix(aoFloor, 1.0, smoothstep(0.0, 0.78, tip));

    // Diffuse sun + terrain self-shadow (faceted stone response on rocks, soft wrap on foliage)
    float wrapNdotL = clamp(dot(n, sunDir) * 0.55 + 0.45, 0.0, 1.0);
    float diffTerm = isRock ? (max(dot(n, sunDir), 0.0) * 0.65 + 0.35 * wrapNdotL) : wrapNdotL;
    vec3 directSun = sunColor * sunEnergy * (diffTerm * max(0.14, terrainSunTerm));

    // Chlorophyll subsurface translucency when backlit by the sun (zero on opaque scree rocks)
    vec3 subsurface = vec3(0.0);
    if (!isRock) {
        float backDot = pow(clamp(dot(viewDir, sunDir), 0.0, 1.0), 3.0);
        vec3 sssTint = isWildScrub
            ? vec3(0.16, 0.22, 0.06)
            : ((biomeKind < 4.5) ? vec3(0.18, 0.34, 0.05) : vec3(0.32, 0.24, 0.10));
        subsurface = sssTint * sunColor * sunEnergy * (backDot * 0.55 + 0.12 * wrapNdotL) * (0.35 + 0.65 * tip) * max(0.14, terrainSunTerm);
    }

    // SkyView LUT hemisphere IBL (+ limestone ground-bounce lift on shaded shrubs & rock facets)
    vec3 skyZenith = sampleSkyViewIbl(vec3(0.0, 1.0, 0.0), sunDir, horizonElev);
    vec3 skyDir = sampleSkyViewIbl(normalize(mix(n, vec3(0.0, 1.0, 0.0), 0.65)), sunDir, horizonElev);
    vec3 skyIbl = mix(skyZenith, skyDir, 0.55) * ((isRock || isShrub) ? 0.62 : 0.54);

    vec3 radiance = albedo * (directSun + skyIbl * ao) + subsurface * ao;

    // Match AtmosphereSystem DepthFog + near-field VolumetricFog extinction
    float fogBegin = u_frame.fogParams.x;
    float fogEnd = max(fogBegin + 1.0, u_frame.fogParams.y);
    float fogCurve = max(0.1, u_frame.fogParams.z);
    float fogDensity = u_frame.fogParams.w;
    float volFogDensity = u_frame.deltaTexParams.w;

    float depthFogT = clamp((camDist - fogBegin) / (fogEnd - fogBegin), 0.0, 1.0);
    float depthFogAlpha = clamp(pow(depthFogT, fogCurve) * fogDensity, 0.0, 0.85);
    float nearVolAlpha = 1.0 - exp(-volFogDensity * min(camDist, 420.0) * 0.45);
    float totalFog = clamp(max(depthFogAlpha, nearVolAlpha), 0.0, 0.88);

    vec3 hazeCol = u_frame.hazeColorAerial.rgb * (0.45 + 0.55 * clamp(sunEnergy * 0.35, 0.2, 1.0));
    radiance = mix(radiance, hazeCol, totalFog);

    out_color = vec4(max(radiance, vec3(0.0)), 1.0);
}
