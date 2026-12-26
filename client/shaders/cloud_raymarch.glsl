#version 450

layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(set = 0, binding = 0, std140) uniform VolumetricFrame {
    mat4 invProj;
    vec4 camPosTime;
    vec4 camRightAspect;
    vec4 camUpTanHalfFov;
    vec4 camFwdNearFar;
    vec4 sunDirIntensity;
    vec4 sunColorExt;
    vec4 ambientColorFog;
    vec4 viewportInfo;
    uvec4 tileGridParams;
    vec4 flowOriginVoxel;
    vec4 flowInvExtentDt;
    ivec4 flowDeltaImpulse;
    uvec4 qualityParams;
    mat4 lightViewProj;
    vec4 smokeShadowParams;
    vec4 weatherWindParams;
    vec4 weatherFogParams;
    vec4 cloudParams0;
    vec4 cloudParams1;
    uvec4 cloudGridParams;
    mat4 prevViewProj;
    vec4 weatherTintParams;
} u_frame;

layout(set = 0, binding = 1) uniform sampler2D u_depthTex;
layout(set = 0, binding = 2) uniform sampler3D u_cloudShapeTex;
layout(set = 0, binding = 3) uniform sampler3D u_cloudDetailTex;
layout(set = 0, binding = 4) uniform sampler2D u_cloudWeatherTex;
layout(set = 0, binding = 5) uniform sampler2D u_skyViewTex;
layout(set = 0, binding = 6, rgba16f) uniform writeonly image2D u_cloudQuarterImg;
layout(set = 0, binding = 7, r16f) uniform writeonly image2D u_cloudQuarterDepthImg;

const float PLANET_RADIUS_M = 6360000.0;
const float SION_ORIGIN_Y_M = 490.0;
const float EARTH_BASE_R = PLANET_RADIUS_M + SION_ORIGIN_Y_M;
const float PI = 3.14159265359;

const ivec2 BAYER_OFFSETS[16] = ivec2[16](
    ivec2(0, 0), ivec2(2, 2), ivec2(2, 0), ivec2(0, 2),
    ivec2(1, 1), ivec2(3, 3), ivec2(3, 1), ivec2(1, 3),
    ivec2(1, 0), ivec2(3, 2), ivec2(3, 0), ivec2(1, 2),
    ivec2(0, 1), ivec2(2, 3), ivec2(2, 1), ivec2(0, 3)
);

float remap(float v, float lo, float hi, float nLo, float nHi) {
    return nLo + (clamp((v - lo) / max(1e-4, hi - lo), 0.0, 1.0)) * (nHi - nLo);
}

float linearizeReverseZ(float rawDepth) {
    if (rawDepth <= 0.0) {
        return 1e9;
    }
    float zN = u_frame.ambientColorFog.w;
    float zF = u_frame.viewportInfo.z;
    return (zN * zF) / max(1e-5, zN + rawDepth * (zF - zN));
}

vec3 computeRayDirWorld(vec2 fullUv, out float invCosView) {
    vec2 ndcXY = fullUv * 2.0 - 1.0;
    float tanY = u_frame.camUpTanHalfFov.w;
    float aspect = u_frame.camRightAspect.w;
    vec3 viewVec = vec3(ndcXY.x * aspect * tanY, (1.0 - 2.0 * fullUv.y) * tanY, -1.0);
    invCosView = length(viewVec);
    return normalize(u_frame.camRightAspect.xyz * viewVec.x
                   + u_frame.camUpTanHalfFov.xyz * viewVec.y
                   + u_frame.camFwdNearFar.xyz);
}

float hgPhase(float cosTheta, float g) {
    float g2 = g * g;
    float d = max(1e-3, 1.0 + g2 - 2.0 * g * cosTheta);
    return (1.0 - g2) / (4.0 * PI * d * sqrt(d));
}

vec3 sampleSkyView(vec3 dir, vec3 sunDir) {
    vec2 dirXZ = dir.xz;
    vec2 sunXZ = sunDir.xz;
    float dl = length(dirXZ);
    float sl = length(sunXZ);
    float u = 0.0;
    if (dl > 1e-5 && sl > 1e-5) {
        vec2 d2 = dirXZ / dl;
        vec2 s2 = sunXZ / sl;
        float c = clamp(dot(d2, s2), -1.0, 1.0);
        float s = d2.x * s2.y - d2.y * s2.x;
        float dphi = atan(s, c);
        if (dphi < 0.0) {
            dphi += 2.0 * PI;
        }
        u = dphi / (2.0 * PI);
    }

    float horizonElev = -0.0124;
    float alpha = asin(clamp(dir.y, -1.0, 1.0));
    float v;
    if (alpha >= horizonElev) {
        float l = sqrt(clamp((alpha - horizonElev) / max(1e-4, PI * 0.5 - horizonElev), 0.0, 1.0));
        v = 0.5 + 0.5 * l;
    } else {
        float l = sqrt(clamp((horizonElev - alpha) / max(1e-4, PI * 0.5 + horizonElev), 0.0, 1.0));
        v = 0.5 - 0.5 * l;
    }
    v = clamp(v, 0.5 / 128.0, 127.5 / 128.0);
    return textureLod(u_skyViewTex, vec2(u, v), 0.0).rgb;
}

bool intersectSphere(vec3 roRel, vec3 rd, float r, out float t0, out float t1) {
    float b = dot(roRel, rd);
    float c = dot(roRel, roRel) - r * r;
    float disc = b * b - c;
    if (disc < 0.0) {
        t0 = 0.0;
        t1 = 0.0;
        return false;
    }
    float s = sqrt(disc);
    t0 = -b - s;
    t1 = -b + s;
    return true;
}

float tri(float x) {
    return abs(fract(x) - 0.5);
}

vec3 tri3(vec3 p) {
    return vec3(
        tri(p.z + tri(p.y)),
        tri(p.z + tri(p.x)),
        tri(p.y + tri(p.x))
    );
}

vec3 safeNorm(vec3 v) {
    float l2 = dot(v, v);
    return l2 > 1e-8 ? v * inversesqrt(l2) : vec3(0.0, 1.0, 0.0);
}

vec3 evalCloudCurl(vec3 p, float t) {
    vec3 f = p * 0.00085;
    vec3 t1 = safeNorm(tri3(f + vec3(0.0, t * 0.015, 0.0)));
    vec3 t2 = safeNorm(tri3(f * 1.618034 - vec3(t * 0.011, 0.0, t * 0.008)));
    return cross(t1, t2);
}

float evalHeightGradient(float h, float cType) {
    float stratusGrad = smoothstep(0.02, 0.10, h) * smoothstep(0.34, 0.14, h);
    float cumulusGrad = smoothstep(0.04, 0.16, h) * smoothstep(0.66, 0.36, h);
    float cbTowerGrad = smoothstep(0.03, 0.12, h) * smoothstep(1.00, 0.80, h);
    return (cType < 0.5)
        ? mix(stratusGrad, cumulusGrad, cType * 2.0)
        : mix(cumulusGrad, cbTowerGrad, (cType - 0.5) * 2.0);
}

float evalCloudDensity(
    vec3 p,
    float alt,
    float cloudBaseY,
    float slabHeight,
    vec2 windDirXZ,
    float windSpeed,
    float elapsed,
    float densityScale,
    bool sampleDetail,
    out vec4 weather,
    out float hNorm,
    out float precipDens)
{
    hNorm = clamp((alt - cloudBaseY) / max(1.0, slabHeight), 0.0, 1.0);
    weather = textureLod(u_cloudWeatherTex, p.xz * (1.0 / 32768.0), 0.0);

    float cType = weather.b;
    float heightGrad = evalHeightGradient(hNorm, cType);
    if (heightGrad <= 1e-3) {
        precipDens = 1.0;
        return 0.0;
    }

    float anvilBoost = smoothstep(0.65, 1.0, cType) * smoothstep(0.68, 0.88, hNorm) * smoothstep(1.0, 0.90, hNorm) * 0.38;
    float effCover = clamp(weather.r + anvilBoost, 0.0, 1.0);
    if (effCover <= 0.01) {
        precipDens = 1.0;
        return 0.0;
    }

    vec3 windDriftMeters = vec3(windDirXZ.x, 0.0, windDirXZ.y) * (windSpeed * elapsed * 0.45);
    vec3 shearShift = vec3(windDirXZ.x, 0.0, windDirXZ.y) * (hNorm * windSpeed * 28.0 + hNorm * hNorm * 520.0);
    vec3 curlTurb = evalCloudCurl(p + windDriftMeters * 0.35, elapsed) * mix(75.0, 210.0, hNorm);
    vec3 pAdv = p - shearShift - windDriftMeters + curlTurb;

    vec4 lowN = textureLod(u_cloudShapeTex, pAdv * 0.00017, 0.0);
    float lowFbm = dot(lowN.gba, vec3(0.625, 0.25, 0.125));
    float baseC = remap(lowN.r, (1.0 - lowFbm) * 0.65, 1.0, 0.0, 1.0) * heightGrad;
    float covC = remap(baseC, 1.0 - effCover * 0.94, 1.0, 0.0, 1.0) * smoothstep(0.0, 0.15, effCover);
    precipDens = mix(1.0, 2.35, weather.g);

    if (!sampleDetail || covC <= 0.002) {
        return covC * densityScale;
    }

    vec3 detN = textureLod(u_cloudDetailTex, (pAdv + curlTurb * 0.30) * 0.0016, 0.0).rgb;
    float detFbm = dot(detN, vec3(0.625, 0.25, 0.125));
    float hfMod = mix(detFbm, 1.0 - detFbm, clamp(hNorm * 10.0, 0.0, 1.0));
    float erosionAmt = mix(0.38, 0.24, weather.g);
    float eroded = remap(covC, hfMod * erosionAmt, 1.0, 0.0, 1.0);
    float fairDensityScale = mix(0.76, 1.0, weather.g);
    return eroded * densityScale * precipDens * fairDensityScale;
}

void main() {
    ivec2 pxQuarter = ivec2(gl_GlobalInvocationID.xy);
    ivec2 cloudSize = ivec2(u_frame.cloudGridParams.xy);
    ivec2 quarterSize = (cloudSize + ivec2(3)) / 4;
    if (any(greaterThanEqual(pxQuarter, quarterSize))) {
        return;
    }

    uint bayerIdx = u_frame.cloudGridParams.z & 15u;
    ivec2 subPx = min(pxQuarter * 4 + BAYER_OFFSETS[bayerIdx], cloudSize - ivec2(1));
    vec2 cloudUv = (vec2(subPx) + 0.5) / vec2(cloudSize);

    ivec2 fullRes = ivec2(u_frame.viewportInfo.xy);
    ivec2 fullPxBase = clamp(ivec2(floor(cloudUv * vec2(fullRes))), ivec2(0), fullRes - ivec2(1));
    ivec2 fullPxR = min(fullPxBase + ivec2(1, 0), fullRes - ivec2(1));
    ivec2 fullPxD = min(fullPxBase + ivec2(0, 1), fullRes - ivec2(1));
    ivec2 fullPxRD = min(fullPxBase + ivec2(1, 1), fullRes - ivec2(1));

    // Minimum raw reverse-Z across 2x2 full pixels = farthest depth so mountain ridges never prematurely crop cloud backs
    float rawDepth = min(
        min(texelFetch(u_depthTex, fullPxBase, 0).r, texelFetch(u_depthTex, fullPxR, 0).r),
        min(texelFetch(u_depthTex, fullPxD, 0).r, texelFetch(u_depthTex, fullPxRD, 0).r));

    float invCosView;
    vec3 rd = computeRayDirWorld(cloudUv, invCosView);
    vec3 ro = u_frame.camPosTime.xyz;
    float tSceneMax = linearizeReverseZ(rawDepth) * invCosView;

    float cloudCover = u_frame.cloudParams0.x;
    float highCover = u_frame.cloudParams0.z;
    if (cloudCover < 0.01 && highCover < 0.01) {
        imageStore(u_cloudQuarterImg, pxQuarter, vec4(0.0, 0.0, 0.0, 1.0));
        imageStore(u_cloudQuarterDepthImg, pxQuarter, vec4(50000.0, 0.0, 0.0, 0.0));
        return;
    }

    float cloudBaseY = u_frame.cloudParams1.x;
    float cloudTopY = max(cloudBaseY + 200.0, u_frame.cloudParams1.y);
    float slabHeight = cloudTopY - cloudBaseY;
    float densityScale = max(0.01, u_frame.cloudParams1.w);

    vec3 planetCenter = vec3(ro.x, -EARTH_BASE_R, ro.z);
    vec3 roRel = ro - planetCenter;
    float camR = length(roRel);
    float camAlt = camR - EARTH_BASE_R;

    float rInner = EARTH_BASE_R + cloudBaseY;
    float rOuter = EARTH_BASE_R + cloudTopY;

    float tIn0, tIn1, tOut0, tOut1, tP0, tP1;
    bool hitInner = intersectSphere(roRel, rd, rInner, tIn0, tIn1);
    bool hitOuter = intersectSphere(roRel, rd, rOuter, tOut0, tOut1);
    bool hitPlanet = intersectSphere(roRel, rd, EARTH_BASE_R - 500.0, tP0, tP1);

    float tStart = 0.0;
    float tEnd = 0.0;
    if (camAlt < cloudBaseY) {
        if (!hitInner || !hitOuter || tIn1 <= 0.0) {
            tStart = 1.0;
            tEnd = 0.0;
        } else if (hitPlanet && tP0 > 0.0 && tP0 < tIn1) {
            tStart = 1.0;
            tEnd = 0.0;
        } else {
            tStart = max(10.0, tIn1);
            tEnd = tOut1;
        }
    } else if (camAlt <= cloudTopY) {
        tStart = 10.0;
        tEnd = (hitInner && tIn0 > 0.0) ? min(tIn0, tOut1) : tOut1;
    } else {
        if (!hitOuter || tOut1 <= 0.0) {
            tStart = 1.0;
            tEnd = 0.0;
        } else {
            tStart = max(10.0, tOut0);
            tEnd = (hitInner && tIn0 > tStart) ? tIn0 : tOut1;
        }
    }

    tEnd = min(tEnd, min(tSceneMax, 48000.0));
    if (tSceneMax < tStart + 50.0) {
        tEnd = tStart;
    }

    float nightFactor = clamp(u_frame.camFwdNearFar.w, 0.0, 1.0);
    vec3 sunDir = normalize(u_frame.sunDirIntensity.xyz);
    vec3 sunRad = u_frame.sunColorExt.rgb * u_frame.sunDirIntensity.w;
    float cosTheta = dot(rd, sunDir);
    float phase = mix(hgPhase(cosTheta, 0.78), hgPhase(cosTheta, -0.25), 0.25);

    vec3 horizonSky = sampleSkyView(vec3(rd.x, 0.06, rd.z), sunDir);
    vec3 crestSky = sampleSkyView(normalize(vec3(rd.x * 0.4, 0.88, rd.z * 0.4)), sunDir);
    vec3 horizonHaze = sampleSkyView(vec3(rd.x, max(0.015, rd.y), rd.z), sunDir);
    float daySkyScale = mix(1.0, 0.07, nightFactor);
    horizonSky *= daySkyScale;
    crestSky *= daySkyScale;
    horizonHaze *= daySkyScale;

    vec2 windVelXZ = u_frame.weatherWindParams.xz;
    float windSpeed = length(windVelXZ);
    vec2 windDirXZ = windSpeed > 1e-4 ? (windVelXZ / windSpeed) : vec2(1.0, 0.0);
    float elapsed = u_frame.camPosTime.w;

    vec3 L = vec3(0.0);
    float T = 1.0;
    float depthAccum = 0.0;
    float depthW = 0.0;

    if (tEnd > tStart + 10.0 && cloudCover >= 0.01) {
        uint frameIdx = u_frame.tileGridParams.w;
        uvec2 hp = uvec2(subPx) ^ (uvec2(frameIdx) * uvec2(1664525u, 1013904223u));
        uint h = hp.x * 374761393u + hp.y * 668265263u;
        h = (h ^ (h >> 13u)) * 1274126177u;
        float jitter = fract(float(h ^ (h >> 16u)) * (1.0 / 4294967296.0) + 0.7548776662 * float(frameIdx & 63u));

        int maxSteps = clamp(int(u_frame.weatherTintParams.w + 0.5), 20, 64);
        float marchSpan = tEnd - tStart;
        float minDs = max(45.0, marchSpan / float(maxSteps));

        float t = tStart + jitter * minDs;
        int emptyStreak = 0;

        for (int i = 0; i < 64 && t < tEnd && T > 0.015; i++) {
            float adaptiveDs = max(minDs, clamp(48.0 + t * 0.016, 64.0, 480.0));
            float ds = emptyStreak >= 2 ? min(adaptiveDs * 1.8, tEnd - t) : min(adaptiveDs, tEnd - t);
            ds = max(ds, 16.0);
            vec3 p = ro + rd * t;
            float alt = length(p - planetCenter) - EARTH_BASE_R;

            vec4 wSample;
            float hNorm;
            float precipDens;
            float coarse = evalCloudDensity(
                p, alt, cloudBaseY, slabHeight, windDirXZ, windSpeed, elapsed,
                densityScale, false, wSample, hNorm, precipDens);

            if (coarse > 0.002) {
                if (emptyStreak >= 2) {
                    // Step back half a coarse step on hit to avoid edge slicing
                    t = max(tStart, t - adaptiveDs * 0.45);
                    p = ro + rd * t;
                    alt = length(p - planetCenter) - EARTH_BASE_R;
                    ds = min(adaptiveDs, tEnd - t);
                }
                emptyStreak = 0;

                float dens = evalCloudDensity(
                    p, alt, cloudBaseY, slabHeight, windDirXZ, windSpeed, elapsed,
                    densityScale, true, wSample, hNorm, precipDens);

                if (dens > 0.001) {
                    // Sun light marching: 2+1 on fair clear sky (cloudCover < 0.15), 3+1 on Low/Medium storm, 5+1 on High/Ultra
                    int sunShortSteps = (u_frame.qualityParams.x <= 10u) ? (cloudCover < 0.15 ? 2 : 3) : 5;
                    float tauSun = 0.0;
                    float sunStep = max(35.0, slabHeight * 0.025);
                    for (int s = 1; s <= sunShortSteps; s++) {
                        vec3 sp = p + sunDir * (float(s) * sunStep);
                        float sAlt = length(sp - planetCenter) - EARTH_BASE_R;
                        if (sAlt <= cloudTopY) {
                            vec4 sw;
                            float sh, spDens;
                            tauSun += evalCloudDensity(
                                sp, sAlt, cloudBaseY, slabHeight, windDirXZ, windSpeed, elapsed,
                                densityScale, false, sw, sh, spDens) * sunStep * spDens;
                        }
                    }
                    float farMult = (sunShortSteps <= 3) ? 6.5 : 9.0;
                    float farWeight = (sunShortSteps <= 3) ? 3.5 : 4.0;
                    vec3 spFar = p + sunDir * (farMult * sunStep);
                    float sAltFar = length(spFar - planetCenter) - EARTH_BASE_R;
                    if (sAltFar <= cloudTopY) {
                        vec4 sw;
                        float sh, spDens;
                        tauSun += evalCloudDensity(
                            spFar, sAltFar, cloudBaseY, slabHeight, windDirXZ, windSpeed, elapsed,
                            densityScale, false, sw, sh, spDens) * (farWeight * sunStep) * spDens;
                    }

                    // Dual-octave Beer-Powder + isotropic multiple-scattering floor so sunlit Alpine cumulus crests stay white
                    float optSun = tauSun * 0.052;
                    float beer1 = exp(-optSun * 1.15);
                    float beer2 = exp(-optSun * 0.22) * 0.52;
                    float powder = 1.0 - exp(-optSun * 2.2);
                    float powderTerm = mix(0.72, powder, clamp(cosTheta * 0.5 + 0.5, 0.16, 0.86));
                    float msPhase = mix(0.18, phase, 0.30);
                    float scatterTerm = (beer1 * phase + beer2 * msPhase) * 2.15 * powderTerm;

                    // Cool slate-indigo storm underside vs sunlit cauliflower crest
                    vec3 ambCrest = mix(max(crestSky * 0.85, vec3(0.24, 0.34, 0.50) * daySkyScale), vec3(0.018, 0.026, 0.045), nightFactor);
                    vec3 stormBaseCol = mix(vec3(0.055, 0.075, 0.125), vec3(0.004, 0.006, 0.012), nightFactor);
                    vec3 ambBase = mix(horizonSky * 0.32, stormBaseCol, clamp(wSample.g * 0.95 + 0.15, 0.0, 1.0));
                    vec3 ambScatter = mix(ambBase, ambCrest, smoothstep(0.10, 0.72, hNorm));
                    ambScatter *= (1.0 - 0.55 * wSample.g * smoothstep(0.45, 0.0, hNorm));

                    vec3 directScatter = sunRad * (scatterTerm * 2.05);
                    float ext = dens * 0.075;
                    vec3 sampleRad = (directScatter + ambScatter * 0.90) * ext;
                    float stepT = exp(-ext * ds);
                    vec3 integ = (sampleRad - sampleRad * stepT) / max(1e-5, ext);

                    // Light aerial perspective blend on high-altitude clouds so distant sunlit cumulus stays crisp white
                    float aerialT = exp(-t * 0.0000025);
                    integ = mix(horizonHaze * (1.0 - stepT), integ, aerialT);

                    L += T * integ;
                    float contrib = T * (1.0 - stepT);
                    depthAccum += t * contrib;
                    depthW += contrib;
                    T *= stepT;
                }
            } else {
                emptyStreak++;
            }

            t += ds;
        }
    }

    // High-altitude wispy fibrous Alpine cirrus overlay (7,800 m world Y)
    if (T > 0.05 && highCover > 0.02) {
        float rCirrus = EARTH_BASE_R + 7800.0;
        float tC0, tC1;
        if (intersectSphere(roRel, rd, rCirrus, tC0, tC1)) {
            float tCirrus = (camAlt < 7800.0) ? tC1 : tC0;
            if (tCirrus > 20.0 && tCirrus < min(tSceneMax, 75000.0)) {
                vec3 pCirrus = ro + rd * tCirrus;
                float cCov = textureLod(u_cloudWeatherTex, pCirrus.xz * (1.0 / 32768.0), 0.0).a;
                float macroBand = smoothstep(0.04, 0.42, cCov);
                float horizonCirrusFade = smoothstep(0.015, 0.10, rd.y);
                if (macroBand * horizonCirrusFade > 0.005) {
                    // Translation-invariant curved upper-tropospheric wind frame (zero 6:1 straight streaks or zenith pole-pinch)
                    vec2 cAxis = safeNorm(vec3(windDirXZ.x * 0.76 - windDirXZ.y * 0.65, windDirXZ.x * 0.65 + windDirXZ.y * 0.76, 0.0)).xy;
                    vec2 cOrtho = vec2(-cAxis.y, cAxis.x);
                    vec2 advP = pCirrus.xz + windDirXZ * (elapsed * 18.0);
                    vec2 cPos = vec2(dot(advP, cAxis), dot(advP, cOrtho));

                    vec3 macroWarp = textureLod(u_cloudShapeTex, vec3(advP * 0.000024, 0.27), 0.0).rgb;
                    vec2 flowWarp = (macroWarp.rg - 0.5) * vec2(1750.0, 2600.0);

                    vec2 wPos1 = cPos + flowWarp;
                    vec2 wPos2 = vec2(cPos.x * 0.84 - cPos.y * 0.54, cPos.x * 0.54 + cPos.y * 0.84) + flowWarp.yx * 0.85;

                    vec3 sMacro    = textureLod(u_cloudShapeTex,  vec3(wPos1.x * 0.000080, wPos1.y * 0.00018, 0.21 + macroWarp.b * 0.18), 0.0).rgb;
                    float nFeather = textureLod(u_cloudShapeTex,  vec3(wPos2.x * 0.00014,  wPos2.y * 0.00031, 0.67 + sMacro.b * 0.14), 0.0).r;
                    float nFine    = textureLod(u_cloudDetailTex, vec3(wPos1.x * 0.00026,  wPos1.y * 0.00056, 0.44), 0.0).r;

                    float spineA = 1.0 - abs(sMacro.r * 2.0 - 1.0);
                    float spineB = 1.0 - abs(nFeather * 2.0 - 1.0);
                    float wispySignal = spineA * 0.50 + spineB * 0.32 + nFine * 0.18;
                    float tuftPatch = smoothstep(0.20, 0.72, macroWarp.r * 0.60 + sMacro.r * 0.40);
                    float silk = smoothstep(0.34, 0.82, wispySignal);
                    float veil = smoothstep(0.34, 0.78, sMacro.r) * 0.32;
                    float wispMask = clamp(max(silk, veil) * tuftPatch, 0.0, 1.0);

                    float cAlpha = clamp(macroBand * wispMask * 0.56 * horizonCirrusFade, 0.0, 0.56);
                    if (cAlpha > 0.003) {
                        vec3 cCol = mix(
                            max(crestSky * 1.65, vec3(0.64, 0.72, 0.84) * daySkyScale),
                            sunRad * (0.72 + 0.24 * hgPhase(cosTheta, 0.55)),
                            0.78);
                        float aerialC = exp(-tCirrus * 0.0000025);
                        cCol = mix(horizonHaze, cCol, aerialC);
                        L += T * cCol * cAlpha;
                        float wC = T * cAlpha;
                        depthAccum += tCirrus * wC;
                        depthW += wC;
                        T *= (1.0 - cAlpha);
                    }
                }
            }
        }
    }

    float tCloud = depthW > 1e-4 ? (depthAccum / depthW) : 50000.0;
    imageStore(u_cloudQuarterImg, pxQuarter, vec4(L, T));
    imageStore(u_cloudQuarterDepthImg, pxQuarter, vec4(tCloud, 0.0, 0.0, 0.0));
}
