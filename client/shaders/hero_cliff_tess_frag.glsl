#version 450

layout(location = 0) in vec3 te_worldPos;
layout(location = 1) in vec3 te_worldNormal;
layout(location = 2) in vec2 te_uv;
layout(location = 3) in vec4 te_mask; // r=moss, g=cavityAO, b=borderFade, a=skyOpenness
layout(location = 4) in vec3 te_tangent;
layout(location = 5) in vec3 te_bitangent;
layout(location = 6) in float te_dispH;

layout(location = 0) out vec4 out_color;

layout(set = 0, binding = 0, std140) uniform HeroCliffFrame {
    mat4 viewProj;
    vec4 frustumPlanes[6];
    vec4 camPosTime;
    vec4 sunDirEnergy;
    vec4 sunColorHorizon;
    vec4 screenDepthParams;   // x=fullW, y=fullH, z=zNear, w=zFar
    vec4 tessDispParams;      // x=maxTess, y=dispAmpM, z=uvWorldScaleM, w=focalPxAt1080DivTargetPx
    vec4 liveAtmoParams;      // x=skyExposure, y=nightFactor, z=mapSizeM, w=qualityTier
    vec4 weatherSurfaceParams;// x=wetness, y=snowCover, z=snowLineY, w=weatherTime
    vec4 skyBounceColor;      // rgb=sunBounceColor, w=dayBounce
    vec4 layerMeans0;         // 00_valais_cliff linear RGB
    vec4 layerMeans1;         // 01_alpine_turf linear RGB
    vec4 layerMeans2;         // 02_scree_rubble linear RGB
    vec4 layerMeans6;         // 06_alpine_snow linear RGB
    vec4 layerWorldScales;    // x=scale0, y=scale1, z=scale2, w=scale6
} u_frame;

layout(set = 0, binding = 1) uniform sampler2D u_skyviewLut;
layout(set = 0, binding = 2) uniform sampler2DArray u_pbrAlbedoArr;
layout(set = 0, binding = 3) uniform sampler2DArray u_pbrNormalArr;
layout(set = 0, binding = 4) uniform sampler2DArray u_pbrOrmhArr;
layout(set = 0, binding = 5) uniform sampler2D u_opaqueDepth;
layout(set = 0, binding = 6) uniform sampler2D u_surfaceTex;
layout(set = 0, binding = 7) uniform sampler2D u_baseMaskTex;

float linearizeReverseZ(float rawDepth, float zN, float zF) {
    if (rawDepth <= 0.0) {
        return zF;
    }
    return (zN * zF) / max(1e-5, zN + rawDepth * (zF - zN));
}

float interleavedGradientNoise(vec2 px) {
    return fract(52.9829189 * fract(dot(px, vec2(0.06711056, 0.00583715))));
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

// 12-step screen-space shadow raymarch against pre-cliff opaqueDepth (catches Basilica/Tourbillon ruins,
// retaining walls, cliffside trees, and upper ridges without extra shadow cascades).
float evalScreenSpaceCliffShadow(vec3 worldPos, vec3 geomN, vec3 sunDir, float camDist, float nightFactor) {
    float zNear = max(0.01, u_frame.screenDepthParams.z);
    float zFar = max(zNear + 1.0, u_frame.screenDepthParams.w);
    if (camDist > 340.0 || sunDir.y < 0.03 || nightFactor > 0.85) {
        return 1.0;
    }
    float distFade = 1.0 - smoothstep(230.0, 340.0, camDist);
    if (distFade <= 0.005) {
        return 1.0;
    }

    float rayLen = clamp(4.5 + camDist * 0.08, 4.5, 14.0);
    float ign = interleavedGradientNoise(gl_FragCoord.xy);
    vec3 rayOrigin = worldPos + geomN * 0.14 + vec3(0.0, 0.08, 0.0);

    float occ = 0.0;
    const int STEPS = 12;
    const float INV_STEPS = 1.0 / float(STEPS);

    for (int i = 0; i < STEPS; ++i) {
        float s = (float(i) + 0.35 + ign * 0.32) * INV_STEPS;
        float stepDist = 0.45 + rayLen * (0.28 * s + 0.72 * s * s);
        vec3 sampleWorld = rayOrigin + sunDir * stepDist;
        vec4 clip = u_frame.viewProj * vec4(sampleWorld, 1.0);
        if (clip.w <= zNear) {
            break;
        }
        vec2 sUv = (clip.xy / clip.w) * 0.5 + 0.5;
        if (sUv.x <= 0.0 || sUv.x >= 1.0 || sUv.y <= 0.0 || sUv.y >= 1.0) {
            break;
        }
        float edgeFade = smoothstep(0.0, 0.05, sUv.x) * smoothstep(1.0, 0.95, sUv.x)
                       * smoothstep(0.0, 0.05, sUv.y) * smoothstep(1.0, 0.95, sUv.y);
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
        float bias = max(0.14, rayLinearZ * 0.005 + stepDist * 0.018);
        float maxThick = clamp(1.0 + stepDist * 0.45 + rayLinearZ * 0.028, 1.0, 10.0);
        if (delta > bias && delta < maxThick) {
            float hitNear = smoothstep(bias, bias * 3.0, delta);
            float hitFar = 1.0 - smoothstep(maxThick * 0.65, maxThick, delta);
            float rayFade = 1.0 - s * 0.30;
            occ = max(occ, hitNear * hitFar * rayFade * edgeFade);
            if (occ > 0.92) {
                break;
            }
        }
    }

    return 1.0 - occ * 0.55 * distFade;
}

vec3 applyArcTangentNormal(vec3 N, vec3 T, vec3 B, vec2 nRg, float strength) {
    vec2 xy = (nRg * 2.0 - 1.0) * strength;
    float z = sqrt(max(0.08, 1.0 - clamp(dot(xy, xy), 0.0, 0.92)));
    vec3 perturbed = T * xy.x + B * xy.y + N * z;
    float len2 = dot(perturbed, perturbed);
    return (len2 > 1e-12) ? (perturbed * inversesqrt(len2)) : N;
}

void main() {
    // Unconditional derivatives before any control-flow branch for clean mipmap filtering
    vec2 duvDx = dFdx(te_uv);
    vec2 duvDy = dFdy(te_uv);

    vec3 camVec = te_worldPos - u_frame.camPosTime.xyz;
    float camDist = max(1e-4, length(camVec));
    vec3 viewDir = -camVec / camDist;

    float nLen2 = dot(te_worldNormal, te_worldNormal);
    vec3 N = (nLen2 > 1e-12) ? (te_worldNormal * inversesqrt(nLen2)) : vec3(0.0, 1.0, 0.0);
    float tLen2 = dot(te_tangent, te_tangent);
    vec3 T = (tLen2 > 1e-12) ? (te_tangent * inversesqrt(tLen2)) : vec3(1.0, 0.0, 0.0);
    float bLen2 = dot(te_bitangent, te_bitangent);
    vec3 B = (bLen2 > 1e-12) ? (te_bitangent * inversesqrt(bLen2)) : vec3(0.0, 1.0, 0.0);

    float mapSize = max(1.0, u_frame.liveAtmoParams.z);
    float halfArena = mapSize * 0.5;
    vec2 worldUv = clamp((te_worldPos.xz + halfArena) / mapSize, vec2(0.0), vec2(1.0));
    vec3 surfLin = textureLod(u_surfaceTex, worldUv, 0.0).rgb;
    vec4 cls = textureLod(u_baseMaskTex, worldUv, 0.0);

    float scale0 = max(0.5, u_frame.layerWorldScales.x);
    float scale1 = max(0.5, u_frame.layerWorldScales.y);
    float scale2 = max(0.5, u_frame.layerWorldScales.z);
    float scale6 = max(0.5, u_frame.layerWorldScales.w);

    // Seam-free 3D world-space geological block, fracture & weathering breakup across 6..45m rock masses
    float geoMacro = valueNoise(te_worldPos.xz * 0.038 + vec2(te_worldPos.y * 0.032, 4.7));
    float geoBlock = valueNoise(vec2(te_worldPos.x * 0.085 - te_worldPos.z * 0.075, te_worldPos.y * 0.065) + vec2(17.1, 6.3));
    float geoCrack = valueNoise(vec2(te_worldPos.x + te_worldPos.z, te_worldPos.y * 1.15) * 0.19 + vec2(11.3, 2.9));
    float geoVar = geoMacro * 0.45 + geoBlock * 0.35 + geoCrack * 0.20;

    // Close-up (< 40m): crisp 1x arc-length UV (4.2m) with subtle bedding-dip warp.
    // Mid/Far (40..180m): blend a 0.24x V-scale + domain-warped macro sample of 00_valais_cliff
    // (preserving exact integer-periodic u across the +X seam via worldPos-only offset) to eliminate V-axis zebra stripes.
    vec2 uv0 = vec2(te_uv.x / scale0, (te_uv.y + (geoMacro - 0.5) * 3.8) / scale0);
    vec3 alb0 = textureGrad(u_pbrAlbedoArr, vec3(uv0, 0.0), duvDx / scale0, duvDy / scale0).rgb;
    vec2 nrg0 = textureGrad(u_pbrNormalArr, vec3(uv0, 0.0), duvDx / scale0, duvDy / scale0).xy;
    vec4 ormh0 = textureGrad(u_pbrOrmhArr, vec3(uv0, 0.0), duvDx / scale0, duvDy / scale0);

    float macDistW = smoothstep(38.0, 175.0, camDist);
    if (macDistW > 0.005) {
        vec2 uvMac = vec2(
            (te_uv.x / scale0) + (geoBlock - 0.5) * 0.90 + 0.37,
            (te_uv.y + (geoMacro - 0.5) * 9.5 + (geoBlock - 0.5) * 5.0) * (0.24 / scale0) + 0.71
        );
        vec2 ddxMac = vec2(duvDx.x / scale0, duvDx.y * (0.24 / scale0));
        vec2 ddyMac = vec2(duvDy.x / scale0, duvDy.y * (0.24 / scale0));
        vec3 albMac = textureGrad(u_pbrAlbedoArr, vec3(uvMac, 0.0), ddxMac, ddyMac).rgb;
        vec2 nrgMac = textureGrad(u_pbrNormalArr, vec3(uvMac, 0.0), ddxMac, ddyMac).xy;
        vec4 ormhMac = textureGrad(u_pbrOrmhArr, vec3(uvMac, 0.0), ddxMac, ddyMac);
        alb0 = mix(alb0, albMac, macDistW * 0.78);
        nrg0 = mix(nrg0, nrgMac, macDistW * 0.65);
        ormh0 = mix(ormh0, ormhMac, macDistW * 0.72);
    }
    alb0 *= mix(0.76, 1.22, geoVar);

    float nyClamped = clamp(N.y, 0.0, 1.0);
    float wTurfRaw = clamp(te_mask.r * smoothstep(0.28, 0.72, nyClamped) * 1.15 + cls.g * smoothstep(0.45, 0.80, nyClamped) * 0.45, 0.0, 1.0);
    // Lower talus & gentler scree pockets along rock apron transitions
    float wScreeRaw = clamp(smoothstep(0.26, 0.66, nyClamped) * (1.0 - wTurfRaw * 0.70) * (1.0 - smoothstep(0.28, 0.72, te_dispH)) * 0.62, 0.0, 1.0);
    float wRockRaw = clamp(1.0 - max(wTurfRaw, wScreeRaw) * 0.55, 0.25, 1.0);

    vec3 alb1 = u_frame.layerMeans1.rgb;
    vec2 nrg1 = vec2(0.5);
    vec4 ormh1 = vec4(1.0, 0.84, 0.34, 0.5);
    if (wTurfRaw > 0.03) {
        vec2 uv1 = te_uv / scale1;
        alb1 = textureGrad(u_pbrAlbedoArr, vec3(uv1, 1.0), duvDx / scale1, duvDy / scale1).rgb;
        nrg1 = textureGrad(u_pbrNormalArr, vec3(uv1, 1.0), duvDx / scale1, duvDy / scale1).xy;
        ormh1 = textureGrad(u_pbrOrmhArr, vec3(uv1, 1.0), duvDx / scale1, duvDy / scale1);
    }

    vec3 alb2 = u_frame.layerMeans2.rgb;
    vec2 nrg2 = vec2(0.5);
    vec4 ormh2 = vec4(1.0, 0.85, 0.40, 0.5);
    if (wScreeRaw > 0.03) {
        vec2 uv2 = te_uv / scale2;
        alb2 = textureGrad(u_pbrAlbedoArr, vec3(uv2, 2.0), duvDx / scale2, duvDy / scale2).rgb;
        nrg2 = textureGrad(u_pbrNormalArr, vec3(uv2, 2.0), duvDx / scale2, duvDy / scale2).xy;
        ormh2 = textureGrad(u_pbrOrmhArr, vec3(uv2, 2.0), duvDx / scale2, duvDy / scale2);
    }

    // MaskyMix height-contrast blend across Valais cliff (0), alpine turf (1), and scree rubble (2)
    vec3 w3 = vec3(wRockRaw, wTurfRaw, wScreeRaw);
    w3 /= max(1e-5, w3.x + w3.y + w3.z);

    float strataH = clamp(te_dispH, 0.0, 1.0);
    float steepBias = smoothstep(0.68, 0.36, nyClamped) * 0.28;
    float ledgeBias = smoothstep(0.45, 0.78, nyClamped) * 0.24 * te_mask.r;
    vec3 h3 = vec3(
        clamp(ormh0.a * 0.72 + strataH * 0.28 + steepBias, 0.0, 1.25),
        clamp(ormh1.a + ledgeBias, 0.0, 1.20),
        clamp(ormh2.a * 0.78 + (1.0 - strataH) * 0.22, 0.0, 1.0)
    );
    const float HB_DEPTH = 0.14;
    vec3 act3 = step(vec3(0.03), w3);
    vec3 hScore = w3 + h3 * act3 * 0.65;
    float hMax = max(max(hScore.x, hScore.y), hScore.z) - HB_DEPTH;
    vec3 hb = max(hScore - vec3(hMax), vec3(0.0)) * w3 * act3;
    hb /= max(1e-5, hb.x + hb.y + hb.z);

    vec3 pbrAlb = alb0 * hb.x + alb1 * hb.y + alb2 * hb.z;
    vec3 pbrMean = u_frame.layerMeans0.rgb * hb.x + u_frame.layerMeans1.rgb * hb.y + u_frame.layerMeans2.rgb * hb.z;
    vec4 pbrOrmh = ormh0 * hb.x + ormh1 * hb.y + ormh2 * hb.z;

    float sideW = smoothstep(0.84, 0.42, nyClamped);
    vec3 wn0 = applyArcTangentNormal(N, T, B, nrg0, mix(0.95, 1.22, sideW));
    vec3 wn1 = applyArcTangentNormal(N, T, B, nrg1, 0.85);
    vec3 wn2 = applyArcTangentNormal(N, T, B, nrg2, 0.95);
    vec3 pbrN = normalize(wn0 * hb.x + wn1 * hb.y + wn2 * hb.z);
    float nDetailFade = 1.0 - smoothstep(450.0, 1400.0, camDist);
    vec3 finalN = normalize(mix(N, pbrN, clamp(nDetailFade, 0.25, 1.0)));

    // Macro ortho detail-ratio preservation + border-stitch continuity with TerrainRenderer
    float pbrLum = dot(pbrAlb, vec3(0.2126, 0.7152, 0.0722));
    float meanLum = max(0.035, dot(pbrMean, vec3(0.2126, 0.7152, 0.0722)));
    float lumRatio = clamp(pbrLum / meanLum, 0.42, 1.82);
    vec3 rgbRatio = clamp(pbrAlb / max(pbrMean, vec3(0.055)), vec3(0.68), vec3(1.42));
    vec3 detailRatio = mix(vec3(lumRatio), rgbRatio, 0.28);

    float borderKeep = mix(0.62, 1.0, clamp(te_mask.b, 0.0, 1.0));
    float farOrthoBlend = mix(1.0, 0.74, smoothstep(110.0, 380.0, camDist));
    float directPbrW = clamp(mix(0.68, 0.94, sideW) * hb.x + 0.50 * hb.y + 0.75 * hb.z, 0.0, 0.95) * borderKeep * farOrthoBlend;
    vec3 albedo = mix(clamp(surfLin * detailRatio, 0.0, 1.0), pbrAlb, directPbrW);

    // Geological Valais limestone block weathering: warm limestone outcrops vs cool slate fractures + mossy ledges
    if (hb.x > 0.12) {
        vec3 warmLimestone = vec3(1.08, 1.03, 0.94);
        vec3 coolSlate = vec3(0.74, 0.80, 0.88);
        float blockTone = clamp(geoBlock * 0.65 + strataH * 0.35, 0.0, 1.0);
        vec3 rockTint = mix(coolSlate, warmLimestone, smoothstep(0.24, 0.78, blockTone));
        // Subtle dark vertical rainwater stain streaks along cliff chimneys
        float stain = smoothstep(0.62, 0.90, valueNoise(vec2(te_worldPos.x * 0.25 + te_worldPos.z * 0.22, te_worldPos.y * 0.03)));
        albedo *= mix(vec3(1.0), rockTint, hb.x * (0.38 + 0.32 * sideW)) * (1.0 - stain * 0.18 * sideW);

        float ledgeUp = smoothstep(0.45, 0.78, finalN.y) * smoothstep(0.35, 0.78, geoVar);
        float mossPatch = smoothstep(0.35, 0.75, valueNoise(te_worldPos.xz * 0.24 + vec2(9.1, 4.3)));
        float mossW = ledgeUp * mossPatch * hb.x * clamp(te_mask.r * 1.4, 0.0, 1.0) * 0.48;
        vec3 alpineMoss = mix(vec3(0.068, 0.095, 0.042), vec3(0.118, 0.125, 0.052), mossPatch);
        albedo = mix(albedo, alpineMoss, mossW);
    }

    float rough = clamp(pbrOrmh.g + (geoVar - 0.5) * 0.22, 0.14, 0.98);
    float spec = clamp(pbrOrmh.b, 0.05, 0.95);
    float pbrAo = clamp(pbrOrmh.r, 0.24, 1.0);
    float pbrH = pbrOrmh.a;

    // Weather wetness & alpine snow driven by AtmosphereSystem rtd_weather_surface
    float wetIn = clamp(u_frame.weatherSurfaceParams.x, 0.0, 1.0);
    float snowIn = clamp(u_frame.weatherSurfaceParams.y, 0.0, 1.0);
    if (wetIn + snowIn > 0.002) {
        float snowLineY = u_frame.weatherSurfaceParams.z;
        float altSnow = smoothstep(snowLineY - 90.0, snowLineY + 140.0, te_worldPos.y);
        float slopeSnow = smoothstep(0.45, 0.82, finalN.y);
        float creviceFill = mix(0.65, 1.25, 1.0 - pbrH);
        float snowAmt = clamp(snowIn * altSnow * slopeSnow * creviceFill, 0.0, 1.0);

        float wetDistFade = 1.0 - smoothstep(450.0, 1600.0, camDist);
        float wet = wetIn * (1.0 - snowAmt) * wetDistFade;
        if (wet > 0.002) {
            albedo *= mix(1.0, 0.74, wet * 0.85);
            rough = mix(rough, 0.44, wet);
        }
        if (snowAmt > 0.002) {
            vec2 uv6 = te_uv / scale6;
            vec3 snAlb = textureGrad(u_pbrAlbedoArr, vec3(uv6, 6.0), duvDx / scale6, duvDy / scale6).rgb;
            vec4 snOrmh = textureGrad(u_pbrOrmhArr, vec3(uv6, 6.0), duvDx / scale6, duvDy / scale6);
            albedo = mix(albedo, snAlb, snowAmt * 0.92);
            rough = mix(rough, snOrmh.g, snowAmt);
            spec = mix(spec, snOrmh.b, snowAmt * 0.65);
        }
    }

    // Lighting parity with Forward+ / GroundCoverCompositorEffect
    vec3 sunDir = normalize(u_frame.sunDirEnergy.xyz);
    float sunEnergy = max(0.0, u_frame.sunDirEnergy.w);
    vec3 sunColor = max(u_frame.sunColorHorizon.rgb, vec3(0.0));
    float horizonElev = u_frame.sunColorHorizon.w;
    float skyExposure = max(0.05, u_frame.liveAtmoParams.x);
    float nightFactor = clamp(u_frame.liveAtmoParams.y, 0.0, 1.0);

    float ssShadow = evalScreenSpaceCliffShadow(te_worldPos, N, sunDir, camDist, nightFactor);
    float ndotl = max(dot(finalN, sunDir), 0.0);
    // Subtle sun-facing micro-crevice grazing relief
    float microSelfOcc = mix(0.62, 1.0, smoothstep(0.15, 0.65, te_mask.g));
    float sunVis = ssShadow * microSelfOcc;
    vec3 directSun = sunColor * sunEnergy * (ndotl * sunVis);

    // Specular highlight (safe max(base, 0.0) pow() everywhere)
    vec3 specTerm = vec3(0.0);
    if (ndotl > 0.001 && sunVis > 0.01 && nightFactor < 0.90) {
        vec3 hv = sunDir + viewDir;
        vec3 halfV = dot(hv, hv) > 1e-8 ? normalize(hv) : finalN;
        float ndoth = max(dot(finalN, halfV), 0.0);
        float hdotv = max(dot(halfV, viewDir), 0.0);
        float smoothTerm = clamp(1.0 - rough, 0.0, 1.0);
        float specPow = mix(8.0, 96.0, smoothTerm * smoothTerm);
        float f0 = mix(0.02, 0.055, spec);
        float fresnel = f0 + (1.0 - f0) * pow(max(1.0 - hdotv, 0.0), 5.0);
        float normSpec = (specPow + 8.0) * (1.0 / 25.132741);
        specTerm = sunColor * sunEnergy * (pow(ndoth, specPow) * normSpec * fresnel * ndotl * sunVis);
    }

    // Hemisphere IBL from u_skyviewLut + baked cavity AO (mask.g) + baked sky openness (mask.a)
    vec3 skyZenith = textureLod(u_skyviewLut, vec2(0.0, 127.5 / 128.0), 0.0).rgb * skyExposure;
    vec3 iblDir = normalize(mix(finalN, vec3(0.0, 1.0, 0.0), 0.45));
    vec3 skyDir = sampleSkyViewIbl(iblDir, sunDir, horizonElev) * skyExposure;
    vec3 skyIbl = mix(skyZenith, skyDir, 0.60) * 0.58;

    // Cool mineral ground-bounce fill matching AtmosphereSystem UpdateAmbientLight
    float groundBounceW = clamp(0.55 - 0.45 * finalN.y, 0.0, 0.75);
    vec3 groundBounce = vec3(0.11, 0.125, 0.145) * skyExposure * (1.0 - 0.80 * nightFactor) * groundBounceW;
    skyIbl += groundBounce + vec3(0.075, 0.115, 0.165) * nightFactor;

    float cavAo = clamp(te_mask.g, 0.15, 1.0);
    float skyOpen = clamp(te_mask.a, 0.15, 1.0);
    float totalAo = clamp(pbrAo * mix(0.38, 1.0, cavAo) * mix(0.42, 1.0, skyOpen), 0.12, 1.0);

    // Zero fog/aerial perspective here: VolumetricCompositorEffect owns unified fog downstream!
    vec3 radiance = albedo * (directSun + skyIbl * totalAo) + specTerm * totalAo;
    out_color = vec4(max(radiance, vec3(0.0)), 1.0);
}
