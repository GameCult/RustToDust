#version 450

layout(local_size_x = 16, local_size_y = 16, local_size_z = 1) in;

#define MAX_TILE_EMITTERS 24u

struct TileData {
    uint count;
    float minDepth;
    float maxDepth;
    uint _pad;
    uint packedKeys[MAX_TILE_EMITTERS];
};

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
layout(set = 0, binding = 2) uniform sampler2D u_halfVolTex;
layout(set = 0, binding = 3, rgba16f) uniform image2D u_colorImg;
layout(set = 0, binding = 4, std430) readonly buffer TileBuffer {
    TileData tiles[];
} u_tiles;
layout(set = 0, binding = 5) uniform sampler2D u_smokeShadowB0;
layout(set = 0, binding = 6) uniform sampler2D u_smokeShadowMoments;
layout(set = 0, binding = 7) uniform sampler2D u_cloudHistTex;
layout(set = 0, binding = 8) uniform sampler2D u_cloudHistDepthTex;
layout(set = 0, binding = 9) uniform sampler2D u_cloudWeatherTex;
layout(set = 0, binding = 10) uniform sampler2D u_godrayTex;
layout(set = 0, binding = 11) uniform sampler2D u_skyViewTex;

const float AP_PI = 3.14159265359;

vec3 sampleAerialSkyView(vec3 dir, vec3 sunDir) {
    vec3 rd = normalize(vec3(dir.x, max(dir.y, 0.03), dir.z));
    vec2 dirXZ = rd.xz;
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
            dphi += 2.0 * AP_PI;
        }
        u = dphi / (2.0 * AP_PI);
    }

    float horizonElev = -0.0124;
    float alpha = asin(clamp(rd.y, -1.0, 1.0));
    float l = sqrt(clamp((alpha - horizonElev) / max(1e-4, AP_PI * 0.5 - horizonElev), 0.0, 1.0));
    float v = clamp(0.5 + 0.5 * l, 0.5 / 128.0, 127.5 / 128.0);
    return textureLod(u_skyViewTex, vec2(u, v), 0.0).rgb;
}

float linearizeReverseZ(float rawDepth) {
    if (rawDepth <= 0.0) {
        return u_frame.viewportInfo.z;
    }
    float zN = u_frame.ambientColorFog.w;
    float zF = u_frame.viewportInfo.z;
    return (zN * zF) / max(1e-5, zN + rawDepth * (zF - zN));
}

vec3 computeRayDirWorld(vec2 fullUv, out float invCosView) {
    vec2 ndcXY = fullUv * 2.0 - 1.0;
    vec4 vp = u_frame.invProj * vec4(ndcXY, 0.5, 1.0);
    vec3 v = vp.xyz / max(1e-6, abs(vp.w));
    vec3 viewVec = v / max(1e-5, -v.z);
    invCosView = length(viewVec);
    return normalize(
        u_frame.camRightAspect.xyz * viewVec.x
      + u_frame.camUpTanHalfFov.xyz * viewVec.y
      + u_frame.camFwdNearFar.xyz);
}

vec3 reconstructWorldPos(vec2 fullUv, float rawDepth) {
    vec2 ndcXY = fullUv * 2.0 - 1.0;
    vec4 vp = u_frame.invProj * vec4(ndcXY, rawDepth, 1.0);
    if (abs(vp.w) > 1e-6 && vp.z < 0.0) {
        vec3 v = vp.xyz / vp.w;
        return u_frame.camPosTime.xyz
            + u_frame.camRightAspect.xyz * v.x
            + u_frame.camUpTanHalfFov.xyz * v.y
            + u_frame.camFwdNearFar.xyz * (-v.z);
    }
    float invCos;
    return u_frame.camPosTime.xyz + computeRayDirWorld(fullUv, invCos) * (linearizeReverseZ(rawDepth) * invCos);
}

// Hillaire 2020 closed-form analytical exponential height fog over ray segment [0, tScene]
// Extended smoothly down to t0 = 0 m with a subtle low-elevation valley-inversion mist layer so
// foreground buildings stay crystal clear while 0..181 m has zero seam and midground hills get Swiss alpine depth.
float evalAnalyticalHeightFog(vec3 ro, vec3 rd, float tScene, float rho0, float falloff, float baseY) {
    if (tScene <= 0.5 || rho0 <= 1e-5) {
        return 1.0;
    }
    float yStart = ro.y - baseY;
    float len = tScene;
    float k = max(1e-4, falloff);
    float dy = rd.y * len * k;
    float integMain = abs(dy) > 1e-4
        ? rho0 * exp(-clamp(yStart * k, -16.0, 24.0)) * (1.0 - exp(-clamp(dy, -16.0, 24.0))) / (rd.y * k)
        : rho0 * exp(-clamp(yStart * k, -16.0, 24.0)) * len;

    // Subtle pooled Rhône valley-inversion mist hugging low valley floor (y ~ baseY..baseY+40m)
    float invRho = rho0 * 0.45;
    float kInv = max(k * 4.5, 0.032);
    float dyInv = rd.y * len * kInv;
    float integInv = abs(dyInv) > 1e-4
        ? invRho * exp(-clamp(yStart * kInv, -16.0, 24.0)) * (1.0 - exp(-clamp(dyInv, -16.0, 24.0))) / (rd.y * kInv)
        : invRho * exp(-clamp(yStart * kInv, -16.0, 24.0)) * len;

    return clamp(exp(-max(0.0, integMain + integInv)), 0.0, 1.0);
}

float computeHamburgerCDF(vec4 bRaw, float z0) {
    vec4 b = mix(bRaw, vec4(0.0, 0.3333333, 0.0, 0.20), 0.0015);
    float L10 = b.x;
    float L20 = b.y;
    float L11 = sqrt(max(1e-6, b.y - L10 * L10));
    float L21 = (b.z - L10 * L20) / L11;
    float L22 = sqrt(max(1e-6, b.w - L20 * L20 - L21 * L21));

    float y1 = (z0 - L10) / L11;
    float y2 = (z0 * z0 - L20 - L21 * y1) / L22;

    float c2 = y2 / L22;
    float c1 = (y1 - L21 * c2) / L11;
    float c0 = 1.0 - L10 * c1 - L20 * c2;

    if (abs(c2) < 1e-6) {
        float root = abs(c1) > 1e-6 ? -c0 / c1 : z0 + 10.0;
        if (root >= z0) {
            return 0.0;
        }
        return clamp((z0 - b.x) / max(1e-5, z0 - root), 0.0, 1.0);
    }

    float disc = sqrt(max(0.0, c1 * c1 - 4.0 * c0 * c2));
    float inv2a = 0.5 / c2;
    float rA = (-c1 - disc) * inv2a;
    float rB = (-c1 + disc) * inv2a;
    float z1 = min(rA, rB);
    float z2 = max(rA, rB);

    if (z0 <= z1) {
        return 0.0;
    }
    if (z0 <= z2) {
        float denom = max(1e-5, (z0 - z1) * (z2 - z1));
        return clamp((z0 * z2 - b.x * (z0 + z2) + b.y) / denom, 0.0, 1.0);
    }
    float denom = max(1e-5, (z0 - z1) * (z0 - z2));
    return clamp(1.0 - (z1 * z2 - b.x * (z1 + z2) + b.y) / denom, 0.0, 1.0);
}

float evalMboitTransmittance(vec3 worldPos) {
    vec4 lp = u_frame.lightViewProj * vec4(worldPos, 1.0);
    if (any(lessThan(lp.xyz, vec3(0.0))) || any(greaterThan(lp.xyz, vec3(1.0)))) {
        return 1.0;
    }
    float b0 = textureLod(u_smokeShadowB0, lp.xy, 0.0).r;
    if (b0 <= 1e-3) {
        return 1.0;
    }
    float fadeX = smoothstep(0.0, 0.05, lp.x) * smoothstep(1.0, 0.95, lp.x);
    float fadeY = smoothstep(0.0, 0.05, lp.y) * smoothstep(1.0, 0.95, lp.y);
    float fadeZ = smoothstep(0.0, 0.05, lp.z) * smoothstep(1.0, 0.95, lp.z);
    float edgeFade = min(fadeX, min(fadeY, fadeZ));
    if (edgeFade <= 1e-4) {
        return 1.0;
    }
    vec4 b = textureLod(u_smokeShadowMoments, lp.xy, 0.0) / b0;
    float z0 = clamp(2.0 * lp.z - 1.0, -1.0, 1.0);
    float cdf = computeHamburgerCDF(b, z0);
    float t = clamp(exp(-max(0.0, b0) * cdf), 0.0, 1.0);
    return mix(1.0, t, edgeFade);
}

void main() {
    ivec2 fullRes = ivec2(u_frame.viewportInfo.xy);
    ivec2 px = ivec2(gl_GlobalInvocationID.xy);
    if (any(greaterThanEqual(px, fullRes))) {
        return;
    }

    float centerDepth = texelFetch(u_depthTex, px, 0).r;
    uint emitterCount = uint(max(0.0, u_frame.viewportInfo.w + 0.5));
    vec2 fullUv = (vec2(px) + 0.5) / vec2(fullRes);
    bool cloudsEnabled = (u_frame.cloudGridParams.w & 1u) != 0u;
    bool godraysEnabled = (u_frame.cloudGridParams.w & 4u) != 0u;
    float cloudShadowStrength = clamp(u_frame.weatherFogParams.w, 0.0, 1.0);

    float invCosView;
    computeRayDirWorld(fullUv, invCosView);
    float dFull = (centerDepth > 0.0) ? (linearizeReverseZ(centerDepth) * invCosView) : 1e9;

    // (a) Unified chromatic aerial perspective (skyview_lut + analytical height fog, seamless 0..far)
    // Shared identically by terrain, buildings, trees, water, and ground cover — single owner, zero 180m seam.
    float farFogT = 1.0;
    float farFogStrength = clamp(u_frame.weatherFogParams.z, 0.0, 1.0);
    float farFogDensity = max(0.0, u_frame.weatherWindParams.w);
    vec3 worldPos = vec3(0.0);
    vec3 viewRayDir = vec3(0.0, 0.0, -1.0);
    bool hasWorldPos = false;

    if (centerDepth > 0.0 && dFull > 1.0 && farFogDensity > 1e-5 && farFogStrength > 0.002) {
        vec3 ro = u_frame.camPosTime.xyz;
        worldPos = reconstructWorldPos(fullUv, centerDepth);
        hasWorldPos = true;
        vec3 delta = worldPos - ro;
        float deltaLen = max(1e-4, length(delta));
        float tScene = min(deltaLen, 24576.0);
        vec3 rd = delta / deltaLen;
        viewRayDir = rd;
        float rawT = evalAnalyticalHeightFog(
            ro,
            rd,
            tScene,
            farFogDensity,
            u_frame.weatherFogParams.x,
            u_frame.weatherFogParams.y);
        farFogT = mix(1.0, rawT, farFogStrength);
    }

    // (b) SINGLE AUTHORITY for world-space drifting cloud shadows + combat MBOIT smoke shadows.
    // Zero duplication in terrain, .clod cliff/city/foliage, curated prop, or ground-cover shaders (zero double-darkening).
    // Strictly respects sky-depth cutoff (centerDepth > 1e-6 && dFull < zFar * 0.985) so sky/clouds are never shadowed.
    float smokeT = 1.0;
    float cloudOcc = 0.0;
    float sunFacing = 1.0;
    bool isSurfacePixel = (centerDepth > 1e-6 && dFull < u_frame.viewportInfo.z * 0.985);
    bool checkCloudShadow = isSurfacePixel && cloudsEnabled && cloudShadowStrength > 0.002 && u_frame.cloudParams0.x >= 0.05;

    if (isSurfacePixel && (emitterCount > 0u || checkCloudShadow)) {
        if (!hasWorldPos) {
            worldPos = reconstructWorldPos(fullUv, centerDepth);
            hasWorldPos = true;
        }
        if (emitterCount > 0u) {
            smokeT = evalMboitTransmittance(worldPos);
        }
        if (checkCloudShadow) {
            vec3 sunDir = normalize(u_frame.sunDirIntensity.xyz);
            vec2 cloudShadowXz = worldPos.xz + sunDir.xz * max(0.0, u_frame.cloudParams1.x - worldPos.y) / max(0.18, sunDir.y);
            vec2 cwUv = cloudShadowXz * (1.0 / 32768.0);
            // Soft 5-tap atmospheric penumbra filter (±1.5 weather texels = ±192m) prevents blocky 256x256 shadow edges
            const float kPenumbra = 1.5 / 256.0;
            vec2 cw = textureLod(u_cloudWeatherTex, cwUv, 0.0).rg * 0.40
                    + textureLod(u_cloudWeatherTex, cwUv + vec2( kPenumbra,  kPenumbra), 0.0).rg * 0.15
                    + textureLod(u_cloudWeatherTex, cwUv + vec2(-kPenumbra,  kPenumbra), 0.0).rg * 0.15
                    + textureLod(u_cloudWeatherTex, cwUv + vec2( kPenumbra, -kPenumbra), 0.0).rg * 0.15
                    + textureLod(u_cloudWeatherTex, cwUv + vec2(-kPenumbra, -kPenumbra), 0.0).rg * 0.15;
            cloudOcc = smoothstep(0.14, 0.76, cw.r) * (0.78 + 0.22 * cw.g) * cloudShadowStrength;
        }

        float maxShadowCheck = max(1.0 - smokeT, cloudOcc);
        if (maxShadowCheck > 0.015) {
            if (dFull <= 2400.0) {
                ivec2 pxR = min(px + ivec2(1, 0), fullRes - ivec2(1));
                ivec2 pxL = max(px - ivec2(1, 0), ivec2(0));
                ivec2 pxD = min(px + ivec2(0, 1), fullRes - ivec2(1));
                ivec2 pxU = max(px - ivec2(0, 1), ivec2(0));

                float dR = texelFetch(u_depthTex, pxR, 0).r;
                float dL = texelFetch(u_depthTex, pxL, 0).r;
                float dD = texelFetch(u_depthTex, pxD, 0).r;
                float dU = texelFetch(u_depthTex, pxU, 0).r;

                bool hasX = (dR > 0.0) || (dL > 0.0);
                bool hasY = (dD > 0.0) || (dU > 0.0);
                if (hasX && hasY) {
                    bool pickR = (dR > 0.0) && ((dL <= 0.0) || abs(dR - centerDepth) <= abs(centerDepth - dL));
                    bool pickD = (dD > 0.0) && ((dU <= 0.0) || abs(dD - centerDepth) <= abs(centerDepth - dU));
                    float dX = pickR ? dR : dL;
                    float dY = pickD ? dD : dU;
                    if (abs(dX - centerDepth) / max(centerDepth, 1e-4) < 0.25 &&
                        abs(dY - centerDepth) / max(centerDepth, 1e-4) < 0.25) {
                        vec3 pX = pickR
                            ? (reconstructWorldPos((vec2(pxR) + 0.5) / vec2(fullRes), dR) - worldPos)
                            : (worldPos - reconstructWorldPos((vec2(pxL) + 0.5) / vec2(fullRes), dL));
                        vec3 pY = pickD
                            ? (reconstructWorldPos((vec2(pxD) + 0.5) / vec2(fullRes), dD) - worldPos)
                            : (worldPos - reconstructWorldPos((vec2(pxU) + 0.5) / vec2(fullRes), dU));
                        vec3 nRaw = cross(pY, pX);
                        float nLen2 = dot(nRaw, nRaw);
                        vec3 worldNormal = nLen2 > 1e-12 ? nRaw * inversesqrt(nLen2) : vec3(0.0, 1.0, 0.0);
                        if (dot(worldNormal, worldPos - u_frame.camPosTime.xyz) > 0.0) {
                            worldNormal = -worldNormal;
                        }
                        sunFacing = smoothstep(-0.18, 0.42, dot(worldNormal, u_frame.sunDirIntensity.xyz));
                    }
                }
            } else {
                sunFacing = 0.75;
            }
        }
    }

    // (c) Depth-aware 3D Nubis clouds
    vec4 cloud = vec4(0.0, 0.0, 0.0, 1.0);
    bool hasCloud = false;
    if (cloudsEnabled) {
        ivec2 cloudSize = ivec2(u_frame.cloudGridParams.xy);
        cloud = textureLod(u_cloudHistTex, fullUv, 0.0);
        if (cloud.a < 0.995 || dot(cloud.rgb, cloud.rgb) > 1e-5) {
            if (centerDepth <= 0.0) {
                hasCloud = true;
            } else {
                vec2 cPx = fullUv * vec2(cloudSize) - 0.5;
                ivec2 c00 = clamp(ivec2(floor(cPx)), ivec2(0), cloudSize - ivec2(1));
                ivec2 c10 = min(c00 + ivec2(1, 0), cloudSize - ivec2(1));
                ivec2 c01 = min(c00 + ivec2(0, 1), cloudSize - ivec2(1));
                ivec2 c11 = min(c00 + ivec2(1, 1), cloudSize - ivec2(1));
                float tMaxCloud = max(
                    max(texelFetch(u_cloudHistDepthTex, c00, 0).r, texelFetch(u_cloudHistDepthTex, c10, 0).r),
                    max(texelFetch(u_cloudHistDepthTex, c01, 0).r, texelFetch(u_cloudHistDepthTex, c11, 0).r));
                float gateScale = (dFull < 1000.0) ? 0.96 : 0.99;
                hasCloud = tMaxCloud < dFull * gateScale;
            }
        }
    }

    // (d) Crepuscular Godrays (fast bilinear on smooth sky/terrain, 3x3 bilateral on depth edges)
    vec3 godray = vec3(0.0);
    bool hasGodray = false;
    if (godraysEnabled) {
        float dR = texelFetch(u_depthTex, min(px + ivec2(3, 0), fullRes - ivec2(1)), 0).r;
        float dL = texelFetch(u_depthTex, max(px - ivec2(3, 0), ivec2(0)), 0).r;
        float dD = texelFetch(u_depthTex, min(px + ivec2(0, 3), fullRes - ivec2(1)), 0).r;
        float dU = texelFetch(u_depthTex, max(px - ivec2(0, 3), ivec2(0)), 0).r;
        bool skySmooth = (centerDepth <= 0.0 && dR <= 0.0 && dL <= 0.0 && dD <= 0.0 && dU <= 0.0);
        float maxEdge = max(max(abs(dR - centerDepth), abs(dL - centerDepth)), max(abs(dD - centerDepth), abs(dU - centerDepth))) / max(centerDepth, 0.0025);
        if (skySmooth || (centerDepth > 0.0 && maxEdge < 0.015)) {
            godray = textureLod(u_godrayTex, fullUv, 0.0).rgb;
        } else {
            ivec2 raySize = (fullRes + ivec2(3)) / 4;
            vec2 scaleToRay = vec2(raySize) / vec2(fullRes);
            vec2 rayCoord = (vec2(px) + 0.5) * scaleToRay - 0.5;
            ivec2 baseRay = clamp(ivec2(round(rayCoord)), ivec2(0), raySize - ivec2(1));

            vec3 accumRay = vec3(0.0);
            float wRaySum = 0.0;
            for (int oy = -1; oy <= 1; ++oy) {
                for (int ox = -1; ox <= 1; ++ox) {
                    ivec2 sp = clamp(baseRay + ivec2(ox, oy), ivec2(0), raySize - ivec2(1));
                    ivec2 fullTap = clamp(ivec2(round((vec2(sp) + 0.5) / scaleToRay - 0.5)), ivec2(0), fullRes - ivec2(1));
                    float tapD = texelFetch(u_depthTex, fullTap, 0).r;
                    float dDiff = abs(tapD - centerDepth) / max(centerDepth, 1e-4);
                    float depthW = (centerDepth <= 0.0 && tapD <= 0.0) ? 1.0 : exp(-dDiff * 36.0);
                    float gaussW = (ox == 0 && oy == 0) ? 0.25 : ((abs(ox) + abs(oy) == 1) ? 0.125 : 0.0625);
                    float w = depthW * gaussW;
                    accumRay += texelFetch(u_godrayTex, sp, 0).rgb * w;
                    wRaySum += w;
                }
            }
            godray = wRaySum > 1e-5 ? (accumRay / wRaySum) : texelFetch(u_godrayTex, baseRay, 0).rgb;
        }
        hasGodray = dot(godray, godray) > 1e-7;
    }

    // (e) Combat Volumetrics
    ivec2 marchRes = ivec2(u_frame.tileGridParams.xy);
    uint tilesX = u_frame.tileGridParams.z;
    bool isFullRes = u_frame.qualityParams.z != 0u;

    vec4 vol = vec4(0.0, 0.0, 0.0, 1.0);
    if (emitterCount > 0u) {
        if (isFullRes) {
            ivec2 tileCoord = px / 16;
            uint tileIdx = uint(tileCoord.y) * tilesX + uint(tileCoord.x);
            if (u_tiles.tiles[tileIdx].count != 0u) {
                vol = texelFetch(u_halfVolTex, min(px, marchRes - ivec2(1)), 0);
            }
        } else {
            vec2 scaleToMarch = vec2(marchRes) / vec2(fullRes);
            vec2 fullUv = (vec2(px) + 0.5) / vec2(fullRes);
            vec2 halfCoord = (vec2(px) + 0.5) * scaleToMarch - 0.5;
            ivec2 mMax = marchRes - ivec2(1);
            ivec2 baseHalf = clamp(ivec2(round(halfCoord)), ivec2(0), mMax);

            ivec2 tMin = clamp(baseHalf - ivec2(1), ivec2(0), mMax) / 16;
            ivec2 tMax = clamp(baseHalf + ivec2(1), ivec2(0), mMax) / 16;
            uint anyCount;
            if (all(equal(tMin, tMax))) {
                anyCount = u_tiles.tiles[uint(tMin.y) * tilesX + uint(tMin.x)].count;
            } else {
                anyCount =
                    u_tiles.tiles[uint(tMin.y) * tilesX + uint(tMin.x)].count +
                    u_tiles.tiles[uint(tMin.y) * tilesX + uint(tMax.x)].count +
                    u_tiles.tiles[uint(tMax.y) * tilesX + uint(tMin.x)].count +
                    u_tiles.tiles[uint(tMax.y) * tilesX + uint(tMax.x)].count;
            }

            if (anyCount != 0u) {
                float vDR = texelFetch(u_depthTex, min(px + ivec2(2, 0), fullRes - ivec2(1)), 0).r;
                float vDL = texelFetch(u_depthTex, max(px - ivec2(2, 0), ivec2(0)), 0).r;
                float vDD = texelFetch(u_depthTex, min(px + ivec2(0, 2), fullRes - ivec2(1)), 0).r;
                float vDU = texelFetch(u_depthTex, max(px - ivec2(0, 2), ivec2(0)), 0).r;
                float nDR = texelFetch(u_depthTex, min(px + ivec2(1, 0), fullRes - ivec2(1)), 0).r;
                float nDL = texelFetch(u_depthTex, max(px - ivec2(1, 0), ivec2(0)), 0).r;
                float nDD = texelFetch(u_depthTex, min(px + ivec2(0, 1), fullRes - ivec2(1)), 0).r;
                float nDU = texelFetch(u_depthTex, max(px - ivec2(0, 1), ivec2(0)), 0).r;
                bool volSkySmooth = (centerDepth <= 0.0
                    && vDR <= 0.0 && vDL <= 0.0 && vDD <= 0.0 && vDU <= 0.0
                    && nDR <= 0.0 && nDL <= 0.0 && nDD <= 0.0 && nDU <= 0.0);
                float dFullLin = linearizeReverseZ(centerDepth);
                float dR = linearizeReverseZ(vDR);
                float dL = linearizeReverseZ(vDL);
                float dD = linearizeReverseZ(vDD);
                float dU = linearizeReverseZ(vDU);
                float ndR = linearizeReverseZ(nDR);
                float ndL = linearizeReverseZ(nDL);
                float ndD = linearizeReverseZ(nDD);
                float ndU = linearizeReverseZ(nDU);
                float dMaxDelta = max(
                    max(max(abs(dR - dFullLin), abs(dL - dFullLin)), max(abs(dD - dFullLin), abs(dU - dFullLin))),
                    max(max(abs(ndR - dFullLin), abs(ndL - dFullLin)), max(abs(ndD - dFullLin), abs(ndU - dFullLin))));
                float lapMax = max(
                    max(abs(0.5 * (dR + dL) - dFullLin), abs(0.5 * (dD + dU) - dFullLin)),
                    max(abs(0.5 * (ndR + ndL) - dFullLin), abs(0.5 * (ndD + ndU) - dFullLin)));
                float linEdge = dMaxDelta / max(dFullLin, 0.75);
                float lapEdge = lapMax / max(dFullLin, 0.75);

                if (volSkySmooth || (centerDepth > 0.0 && (linEdge < 0.08 || lapEdge < 0.020))) {
                    vol = textureLod(u_halfVolTex, fullUv, 0.0);
                } else {
                    vec4 accum = vec4(0.0);
                    float wSum = 0.0;
                    float minMarchDepth = 1e9;
                    float bestDiff = 1e9;
                    vec4 bestVol = vec4(0.0, 0.0, 0.0, 1.0);

                    for (int oy = -1; oy <= 1; ++oy) {
                        for (int ox = -1; ox <= 1; ++ox) {
                            ivec2 sp = clamp(baseHalf + ivec2(ox, oy), ivec2(0), mMax);
                            // Match volumetric_raymarch.glsl dMax over the full-res block mapped to half-res texel sp
                            ivec2 b0 = clamp(ivec2(floor(vec2(sp) / scaleToMarch)), ivec2(0), fullRes - ivec2(1));
                            ivec2 b1 = clamp(ivec2(ceil(vec2(sp + ivec2(1)) / scaleToMarch)) - ivec2(1), b0, fullRes - ivec2(1));
                            float spMaxLin = 0.0;
                            for (int sy = b0.y; sy <= b1.y; ++sy) {
                                for (int sx = b0.x; sx <= b1.x; ++sx) {
                                    spMaxLin = max(spMaxLin, linearizeReverseZ(texelFetch(u_depthTex, ivec2(sx, sy), 0).r));
                                }
                            }
                            minMarchDepth = min(minMarchDepth, spMaxLin);
                            float absDiff = abs(spMaxLin - dFullLin);
                            float dRel = absDiff / max(0.35, dFullLin * 0.045);
                            float depthW = exp(-dRel * dRel * 5.0);
                            vec2 subOff = vec2(sp) - halfCoord;
                            float spatialW = exp(-1.6 * dot(subOff, subOff));
                            float w = depthW * spatialW;
                            vec4 tapVol = texelFetch(u_halfVolTex, sp, 0);
                            if (absDiff < bestDiff) {
                                bestDiff = absDiff;
                                bestVol = tapVol;
                            }
                            accum += tapVol * w;
                            wSum += w;
                        }
                    }

                    // Thin foreground occluder strictly in front of all 3x3 behind-object taps: preserve clean edge
                    if (!(wSum < 1e-3 && dFullLin < minMarchDepth * 0.92)) {
                        vol = (wSum > 1e-5) ? (accum / wSum) : bestVol;
                    }
                }
            }
        }
    }

    float smokeDelta = 1.0 - smokeT;
    bool hasShadow = (smokeDelta > 0.002 || cloudOcc > 0.002);
    bool hasFog = farFogT < 0.9995;
    bool hasVol = !(vol.a > 0.999 && dot(vol.rgb, vol.rgb) < 1e-7);
    if (!hasFog && !hasShadow && !hasCloud && !hasGodray && !hasVol) {
        return;
    }

    vec4 scene = imageLoad(u_colorImg, px);
    if (hasShadow) {
        float lum = dot(scene.rgb, vec3(0.2126, 0.7152, 0.0722));
        float hdrProtect = 1.0 - smoothstep(2.8, 6.0, lum);
        float shadowStrength = clamp(u_frame.smokeShadowParams.z, 0.0, 1.0);
        float ambientFloor = clamp(u_frame.smokeShadowParams.w, 0.05, 1.0);
        // Cool sky-tinted cloud shadow attenuation: removes warm direct sun while preserving cool sky ambient
        // (avoids muddy flat-black darkening); combined with MBOIT smoke via min() so they never double-darken.
        float cloudLoss = clamp(cloudOcc * sunFacing * hdrProtect, 0.0, 1.0);
        vec3 cloudMul = mix(vec3(1.0), vec3(0.42, 0.48, 0.58), cloudLoss);
        vec3 smokeMul = vec3(1.0 - smokeDelta * shadowStrength * sunFacing * hdrProtect * (1.0 - ambientFloor));
        scene.rgb *= min(cloudMul, smokeMul);
    }
    if (hasFog) {
        float nightFactor = clamp(u_frame.camFwdNearFar.w, 0.0, 1.0);
        float lowCover = clamp(u_frame.cloudParams0.y, 0.0, 1.0);
        float precipAbs = clamp(u_frame.cloudParams1.z, 0.0, 1.0);
        float skyExposure = mix(1.0, 0.62, lowCover * (0.40 + 0.60 * precipAbs)) * mix(1.0, 0.20, nightFactor);
        vec3 sunDir = normalize(u_frame.sunDirIntensity.xyz);
        vec3 skyRad = sampleAerialSkyView(viewRayDir, sunDir) * skyExposure;

        // Subtle Rayleigh blue-shift away from the sun vs warm Mie tint looking toward the sun
        float mu = clamp(dot(viewRayDir, sunDir), -1.0, 1.0);
        float mieW = pow(max(mu, 0.0), 6.0) * (1.0 - nightFactor) * 0.45;
        vec3 rayleighShift = vec3(0.68, 0.84, 1.18);
        vec3 aerialCol = skyRad * mix(rayleighShift, vec3(1.12, 0.96, 0.80), mieW);
        // Clamp extreme solar-side HDR peaks so distant mountains stay crisp instead of glowing white
        float aerialPeak = max(aerialCol.r, max(aerialCol.g, aerialCol.b));
        if (aerialPeak > 1.35) {
            aerialCol *= (1.35 / aerialPeak);
        }

        // Preserve stormy/overcast neutral tint when fog is dense, pure sky-LUT chromatic perspective when clear
        float stormTintW = clamp((farFogStrength - 0.65) / 0.35, 0.0, 1.0) * clamp(lowCover, 0.0, 1.0);
        vec3 fogTint = mix(max(aerialCol, vec3(0.0)), max(u_frame.weatherTintParams.rgb, vec3(0.0)) * skyExposure, stormTintW * 0.65);
        scene.rgb = mix(fogTint, scene.rgb, farFogT);
    }
    if (hasCloud) {
        scene.rgb = scene.rgb * clamp(cloud.a, 0.0, 1.0) + max(cloud.rgb, vec3(0.0));
    }
    if (hasGodray) {
        scene.rgb += max(godray, vec3(0.0));
    }
    if (hasVol) {
        scene.rgb = scene.rgb * clamp(vol.a, 0.0, 1.0) + max(vol.rgb, vec3(0.0));
    }
    imageStore(u_colorImg, px, scene);
}
