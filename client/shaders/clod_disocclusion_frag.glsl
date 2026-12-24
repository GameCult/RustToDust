#version 450

layout(location = 0) in vec3 v_worldPos;
layout(location = 1) in vec3 v_worldNormal;
layout(location = 2) in vec2 v_uv;
layout(location = 3) in vec4 v_mask; // r=moss, g=cavityAO, b=borderFade, a=skyOpenness
layout(location = 4) in vec3 v_tangent;
layout(location = 5) in vec3 v_bitangent;

layout(location = 0) out vec4 out_color;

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

layout(set = 0, binding = 3) uniform sampler2D u_skyviewLut;
layout(set = 0, binding = 4) uniform sampler2DArray u_pbrAlbedoArr;
layout(set = 0, binding = 5) uniform sampler2DArray u_pbrNormalArr;
layout(set = 0, binding = 6) uniform sampler2DArray u_pbrOrmhArr;
layout(set = 0, binding = 7) uniform sampler2D u_surfaceTex;
layout(set = 0, binding = 8) uniform sampler2D u_baseMaskTex;

float hash21(vec2 p) {
    vec3 p3 = fract(vec3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.x + p3.y) * p3.z);
}

vec2 hash22(vec2 p) {
    vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.xx + p3.yz) * p3.zy);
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
        if (dphi < 0.0) dphi += 6.2831853;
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

vec3 applyArcTangentNormal(vec3 N, vec3 T, vec3 B, vec2 nRg, float strength) {
    vec2 xy = (nRg * 2.0 - 1.0) * strength;
    float z = sqrt(max(0.08, 1.0 - clamp(dot(xy, xy), 0.0, 0.92)));
    vec3 perturbed = T * xy.x + B * xy.y + N * z;
    float len2 = dot(perturbed, perturbed);
    return (len2 > 1e-12) ? (perturbed * inversesqrt(len2)) : N;
}

void sampleCliffStochasticIso(
    vec2 teUv,
    vec2 duvDx,
    vec2 duvDy,
    float isoScale,
    float surfScale,
    vec2 worldWarp,
    float seedOffset,
    out vec3 outAlb,
    out vec2 outNrg,
    out vec4 outOrmh
) {
    float s = isoScale / surfScale;
    vec2 uv = teUv * s + worldWarp;
    vec2 ddx = duvDx * s;
    vec2 ddy = duvDy * s;

    vec2 iUv = floor(uv);
    vec2 fUv = fract(uv);

    vec2 bestCell0 = iUv;
    vec2 bestCell1 = iUv;
    float d0 = 8.0;
    float d1 = 8.0;

    for (int dy = -1; dy <= 1; ++dy) {
        for (int dx = -1; dx <= 1; ++dx) {
            vec2 g = vec2(float(dx), float(dy));
            vec2 cell = iUv + g;
            vec2 h = hash22(cell + vec2(seedOffset));
            vec2 diff = g + (0.20 + 0.60 * h) - fUv;
            float d = dot(diff, diff);
            if (d < d0) {
                d1 = d0;
                bestCell1 = bestCell0;
                d0 = d;
                bestCell0 = cell;
            } else if (d < d1) {
                d1 = d;
                bestCell1 = cell;
            }
        }
    }

    float wDiff = sqrt(max(0.0, d1)) - sqrt(max(0.0, d0));
    float b = smoothstep(0.0, 0.28, wDiff);

    vec2 rnd0 = hash22(bestCell0 + vec2(seedOffset * 1.7 + 3.1));
    vec2 rnd1 = hash22(bestCell1 + vec2(seedOffset * 1.7 + 3.1));
    float ang0 = (rnd0.x - 0.5) * 0.70;
    float ang1 = (rnd1.x - 0.5) * 0.70;
    float c0 = cos(ang0), s0 = sin(ang0);
    float c1 = cos(ang1), s1 = sin(ang1);

    vec2 uv0 = vec2(c0 * uv.x - s0 * uv.y, s0 * uv.x + c0 * uv.y) + rnd0 * 3.7;
    vec2 uv1 = vec2(c1 * uv.x - s1 * uv.y, s1 * uv.x + c1 * uv.y) + rnd1 * 3.7;
    vec2 ddx0 = vec2(c0 * ddx.x - s0 * ddx.y, s0 * ddx.x + c0 * ddx.y);
    vec2 ddy0 = vec2(c0 * ddy.x - s0 * ddy.y, s0 * ddy.x + c0 * ddy.y);
    vec2 ddx1 = vec2(c1 * ddx.x - s1 * ddx.y, s1 * ddx.x + c1 * ddx.y);
    vec2 ddy1 = vec2(c1 * ddy.x - s1 * ddy.y, s1 * ddy.x + c1 * ddy.y);

    vec3 alb0 = textureGrad(u_pbrAlbedoArr, vec3(uv0, 0.0), ddx0, ddy0).rgb;
    vec3 alb1 = textureGrad(u_pbrAlbedoArr, vec3(uv1, 0.0), ddx1, ddy1).rgb;
    vec2 nrg0 = textureGrad(u_pbrNormalArr, vec3(uv0, 0.0), ddx0, ddy0).xy * 2.0 - 1.0;
    vec2 nrg1 = textureGrad(u_pbrNormalArr, vec3(uv1, 0.0), ddx1, ddy1).xy * 2.0 - 1.0;
    nrg0 = vec2(c0 * nrg0.x + s0 * nrg0.y, -s0 * nrg0.x + c0 * nrg0.y);
    nrg1 = vec2(c1 * nrg1.x + s1 * nrg1.y, -s1 * nrg1.x + c1 * nrg1.y);
    vec4 ormh0 = textureGrad(u_pbrOrmhArr, vec3(uv0, 0.0), ddx0, ddy0);
    vec4 ormh1 = textureGrad(u_pbrOrmhArr, vec3(uv1, 0.0), ddx1, ddy1);

    float blendW = 0.5 + 0.5 * b;
    outAlb = mix(alb1, alb0, blendW);
    outNrg = mix(nrg1, nrg0, blendW) * 0.5 + 0.5;
    outOrmh = mix(ormh1, ormh0, blendW);
}

void main() {
    vec2 duvDx = dFdx(v_uv);
    vec2 duvDy = dFdy(v_uv);

    vec3 camVec = v_worldPos - u_frame.camPosTime.xyz;
    float camDist = max(1e-4, length(camVec));
    vec3 viewDir = -camVec / camDist;

    float nLen2 = dot(v_worldNormal, v_worldNormal);
    vec3 N = (nLen2 > 1e-12) ? (v_worldNormal * inversesqrt(nLen2)) : vec3(0.0, 1.0, 0.0);
    float tLen2 = dot(v_tangent, v_tangent);
    vec3 T = (tLen2 > 1e-12) ? (v_tangent * inversesqrt(tLen2)) : vec3(1.0, 0.0, 0.0);
    float bLen2 = dot(v_bitangent, v_bitangent);
    vec3 B = (bLen2 > 1e-12) ? (v_bitangent * inversesqrt(bLen2)) : vec3(0.0, 1.0, 0.0);

    float mapSize = max(1.0, u_frame.liveAtmoParams.z);
    float halfArena = mapSize * 0.5;
    vec2 worldUv = clamp((v_worldPos.xz + halfArena) / mapSize, vec2(0.0), vec2(1.0));
    vec3 surfLin = textureLod(u_surfaceTex, worldUv, 0.0).rgb;
    vec4 cls = textureLod(u_baseMaskTex, worldUv, 0.0);

    float scale0 = max(0.5, u_frame.layerWorldScales.x);
    float scale1 = max(0.5, u_frame.layerWorldScales.y);
    float scale2 = max(0.5, u_frame.layerWorldScales.z);
    float scale6 = max(0.5, u_frame.layerWorldScales.w);

    float geoMacro = valueNoise(v_worldPos.xz * 0.032 + vec2(v_worldPos.y * 0.032, 4.7));
    float geoBlock = valueNoise(vec2(v_worldPos.x * 0.075 - v_worldPos.z * 0.075, v_worldPos.y * 0.075) + vec2(17.1, 6.3));
    float geoCrack = valueNoise(vec2(v_worldPos.x + v_worldPos.z, v_worldPos.y) * 0.16 + vec2(11.3, 2.9));
    float geoVar = geoMacro * 0.45 + geoBlock * 0.35 + geoCrack * 0.20;
    vec2 worldWarp = vec2(geoMacro - 0.5, geoBlock - 0.5) * 0.36;

    float tMid = smoothstep(30.0, 110.0, camDist);
    float tMac = smoothstep(100.0, 280.0, camDist);
    float wClose = 1.0 - tMid;
    float wMid = tMid * (1.0 - tMac);
    float wMac = tMac;

    vec3 alb0 = vec3(0.0);
    vec2 nrg0 = vec2(0.0);
    vec4 ormh0 = vec4(0.0);

    if (wClose > 0.005) {
        vec2 uvC = (v_uv / scale0) + worldWarp * 0.45;
        alb0 += textureGrad(u_pbrAlbedoArr, vec3(uvC, 0.0), duvDx / scale0, duvDy / scale0).rgb * wClose;
        nrg0 += textureGrad(u_pbrNormalArr, vec3(uvC, 0.0), duvDx / scale0, duvDy / scale0).xy * wClose;
        ormh0 += textureGrad(u_pbrOrmhArr, vec3(uvC, 0.0), duvDx / scale0, duvDy / scale0) * wClose;
    }
    if (wMid > 0.005) {
        vec3 mAlb; vec2 mNrg; vec4 mOrmh;
        sampleCliffStochasticIso(v_uv, duvDx, duvDy, 0.3333, scale0, worldWarp, 13.7, mAlb, mNrg, mOrmh);
        alb0 += mAlb * wMid;
        nrg0 += mNrg * wMid;
        ormh0 += mOrmh * wMid;
    }
    if (wMac > 0.005) {
        vec3 kAlb; vec2 kNrg; vec4 kOrmh;
        sampleCliffStochasticIso(v_uv, duvDx, duvDy, 0.125, scale0, worldWarp, 41.3, kAlb, kNrg, kOrmh);
        alb0 += kAlb * wMac;
        nrg0 += kNrg * wMac;
        ormh0 += kOrmh * wMac;
    }
    alb0 *= mix(0.84, 1.16, geoVar);

    float nyClamped = clamp(N.y, 0.0, 1.0);
    float wTurfRaw = clamp(v_mask.r * smoothstep(0.28, 0.72, nyClamped) * 1.15 + cls.g * smoothstep(0.45, 0.80, nyClamped) * 0.45, 0.0, 1.0);
    float wScreeRaw = clamp(smoothstep(0.26, 0.66, nyClamped) * (1.0 - wTurfRaw * 0.70) * 0.42, 0.0, 1.0);
    float wRockRaw = clamp(1.0 - max(wTurfRaw, wScreeRaw) * 0.55, 0.25, 1.0);

    vec3 alb1 = u_frame.layerMeans1.rgb;
    vec2 nrg1 = vec2(0.5);
    vec4 ormh1 = vec4(1.0, 0.84, 0.34, 0.5);
    if (wTurfRaw > 0.03) {
        vec2 uv1 = v_uv / scale1;
        alb1 = textureGrad(u_pbrAlbedoArr, vec3(uv1, 1.0), duvDx / scale1, duvDy / scale1).rgb;
        nrg1 = textureGrad(u_pbrNormalArr, vec3(uv1, 1.0), duvDx / scale1, duvDy / scale1).xy;
        ormh1 = textureGrad(u_pbrOrmhArr, vec3(uv1, 1.0), duvDx / scale1, duvDy / scale1);
    }

    vec3 alb2 = u_frame.layerMeans2.rgb;
    vec2 nrg2 = vec2(0.5);
    vec4 ormh2 = vec4(1.0, 0.85, 0.40, 0.5);
    if (wScreeRaw > 0.03) {
        vec2 uv2 = v_uv / scale2;
        alb2 = textureGrad(u_pbrAlbedoArr, vec3(uv2, 2.0), duvDx / scale2, duvDy / scale2).rgb;
        nrg2 = textureGrad(u_pbrNormalArr, vec3(uv2, 2.0), duvDx / scale2, duvDy / scale2).xy;
        ormh2 = textureGrad(u_pbrOrmhArr, vec3(uv2, 2.0), duvDx / scale2, duvDy / scale2);
    }

    vec3 w3 = vec3(wRockRaw, wTurfRaw, wScreeRaw);
    w3 /= max(1e-5, w3.x + w3.y + w3.z);

    float steepBias = smoothstep(0.68, 0.36, nyClamped) * 0.28;
    float ledgeBias = smoothstep(0.45, 0.78, nyClamped) * 0.24 * v_mask.r;
    vec3 h3 = vec3(
        clamp(ormh0.a * 0.85 + steepBias, 0.0, 1.25),
        clamp(ormh1.a + ledgeBias, 0.0, 1.20),
        clamp(ormh2.a * 0.88, 0.0, 1.0)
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

    float pbrLum = dot(pbrAlb, vec3(0.2126, 0.7152, 0.0722));
    float meanLum = max(0.035, dot(pbrMean, vec3(0.2126, 0.7152, 0.0722)));
    float lumRatio = clamp(pbrLum / meanLum, 0.42, 1.82);
    vec3 rgbRatio = clamp(pbrAlb / max(pbrMean, vec3(0.055)), vec3(0.68), vec3(1.42));
    vec3 detailRatio = mix(vec3(lumRatio), rgbRatio, 0.28);

    float borderKeep = mix(0.62, 1.0, clamp(v_mask.b, 0.0, 1.0));
    float farOrthoBlend = mix(1.0, 0.74, smoothstep(110.0, 380.0, camDist));
    float directPbrW = clamp(mix(0.68, 0.94, sideW) * hb.x + 0.50 * hb.y + 0.75 * hb.z, 0.0, 0.95) * borderKeep * farOrthoBlend;
    vec3 albedo = mix(clamp(surfLin * detailRatio, 0.0, 1.0), pbrAlb, directPbrW);

    if (hb.x > 0.12) {
        vec3 warmLimestone = vec3(1.06, 1.02, 0.95);
        vec3 coolSlate = vec3(0.80, 0.84, 0.90);
        float blockTone = clamp(geoBlock * 0.65 + geoMacro * 0.35, 0.0, 1.0);
        vec3 rockTint = mix(coolSlate, warmLimestone, smoothstep(0.24, 0.78, blockTone));
        albedo *= mix(vec3(1.0), rockTint, hb.x * (0.34 + 0.28 * sideW));

        float ledgeUp = smoothstep(0.45, 0.78, finalN.y) * smoothstep(0.35, 0.78, geoVar);
        float mossPatch = smoothstep(0.35, 0.75, valueNoise(v_worldPos.xz * 0.24 + vec2(9.1, 4.3)));
        float mossW = ledgeUp * mossPatch * hb.x * clamp(v_mask.r * 1.4, 0.0, 1.0) * 0.48;
        vec3 alpineMoss = mix(vec3(0.068, 0.095, 0.042), vec3(0.118, 0.125, 0.052), mossPatch);
        albedo = mix(albedo, alpineMoss, mossW);
    }

    float rough = clamp(pbrOrmh.g + (geoVar - 0.5) * 0.16, 0.14, 0.98);
    float spec = clamp(pbrOrmh.b, 0.05, 0.95);
    float pbrAo = clamp(pbrOrmh.r, 0.24, 1.0);
    float pbrH = pbrOrmh.a;

    float wetIn = clamp(u_frame.weatherSurfaceParams.x, 0.0, 1.0);
    float snowIn = clamp(u_frame.weatherSurfaceParams.y, 0.0, 1.0);
    if (wetIn + snowIn > 0.002) {
        float snowLineY = u_frame.weatherSurfaceParams.z;
        float altSnow = smoothstep(snowLineY - 90.0, snowLineY + 140.0, v_worldPos.y);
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
            vec2 uv6 = v_uv / scale6;
            vec3 snAlb = textureGrad(u_pbrAlbedoArr, vec3(uv6, 6.0), duvDx / scale6, duvDy / scale6).rgb;
            vec4 snOrmh = textureGrad(u_pbrOrmhArr, vec3(uv6, 6.0), duvDx / scale6, duvDy / scale6);
            albedo = mix(albedo, snAlb, snowAmt * 0.92);
            rough = mix(rough, snOrmh.g, snowAmt);
            spec = mix(spec, snOrmh.b, snowAmt * 0.65);
        }
    }

    vec3 sunDir = normalize(u_frame.sunDirEnergy.xyz);
    float sunEnergy = max(0.0, u_frame.sunDirEnergy.w);
    vec3 sunColor = max(u_frame.sunColorHorizon.rgb, vec3(0.0));
    float horizonElev = u_frame.sunColorHorizon.w;
    float skyExposure = max(0.05, u_frame.liveAtmoParams.x);
    float nightFactor = clamp(u_frame.liveAtmoParams.y, 0.0, 1.0);

    float ndotl = max(dot(finalN, sunDir), 0.0);
    float microSelfOcc = mix(0.62, 1.0, smoothstep(0.15, 0.65, v_mask.g));
    vec3 directSun = sunColor * sunEnergy * (ndotl * microSelfOcc);

    vec3 specTerm = vec3(0.0);
    if (ndotl > 0.001 && nightFactor < 0.90) {
        vec3 hv = sunDir + viewDir;
        vec3 halfV = dot(hv, hv) > 1e-8 ? normalize(hv) : finalN;
        float ndoth = max(dot(finalN, halfV), 0.0);
        float hdotv = max(dot(halfV, viewDir), 0.0);
        float smoothTerm = clamp(1.0 - rough, 0.0, 1.0);
        float specPow = mix(8.0, 96.0, smoothTerm * smoothTerm);
        float f0 = mix(0.02, 0.055, spec);
        float fresnel = f0 + (1.0 - f0) * pow(max(1.0 - hdotv, 0.0), 5.0);
        float normSpec = (specPow + 8.0) * (1.0 / 25.132741);
        specTerm = sunColor * sunEnergy * (pow(ndoth, specPow) * normSpec * fresnel * ndotl * microSelfOcc);
    }

    vec3 skyZenith = textureLod(u_skyviewLut, vec2(0.0, 127.5 / 128.0), 0.0).rgb * skyExposure;
    vec3 iblDir = normalize(mix(finalN, vec3(0.0, 1.0, 0.0), 0.45));
    vec3 skyDir = sampleSkyViewIbl(iblDir, sunDir, horizonElev) * skyExposure;
    vec3 skyIbl = mix(skyZenith, skyDir, 0.60) * 0.58;

    float groundBounceW = clamp(0.55 - 0.45 * finalN.y, 0.0, 0.75);
    vec3 groundBounce = vec3(0.11, 0.125, 0.145) * skyExposure * (1.0 - 0.80 * nightFactor) * groundBounceW;
    skyIbl += groundBounce + vec3(0.075, 0.115, 0.165) * nightFactor;

    float cavAo = clamp(v_mask.g, 0.15, 1.0);
    float skyOpen = clamp(v_mask.a, 0.15, 1.0);
    float totalAo = clamp(pbrAo * mix(0.38, 1.0, cavAo) * mix(0.42, 1.0, skyOpen), 0.12, 1.0);

    vec3 radiance = albedo * (directSun + skyIbl * totalAo) + specTerm * totalAo;
    out_color = vec4(max(radiance, vec3(0.0)), 1.0);
}
