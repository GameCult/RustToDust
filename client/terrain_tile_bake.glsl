#version 450

layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

struct GpuBrush {
    vec4 posRot;   // x, z, cosR, sinR
    vec4 radDelta; // invRx, invRz, heightDelta, maxRadiusSq
    vec4 matColor; // albedoR, albedoG, albedoB, float(kind)
};

layout(set = 0, binding = 0, rgba16f) uniform writeonly image2D u_delta_height;
layout(set = 0, binding = 1, rgba8) uniform writeonly image2D u_delta_albedo;

layout(set = 0, binding = 2, std430) readonly buffer BrushBuffer {
    GpuBrush brushes[];
} u_brushes;

layout(set = 0, binding = 3) uniform sampler2D u_base_dem;

layout(push_constant, std430) uniform TileBakeParams {
    vec4 tileOriginAndSpan;   // x=tileMinX, y=tileMinZ, z=tileSize(192), w=innerSpan(384)
    vec4 baseColorAndGutter;  // rgb=clearAlbedo, w=gutterStart(2.0)
    vec4 demInfo;             // x=demMinY, y=demScaleSpan, z=mapSize(3072), w=demGridRes(6145)
    uvec4 counts;             // x=brushStart, y=brushCount, z=texSize(388), w=isSion
} u_params;

float hash21(vec2 p) {
    p = fract(p * vec2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return fract(p.x * p.y);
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

vec3 mod289_3(vec3 x) { return x - floor(x * (1.0 / 289.0)) * 289.0; }
vec2 mod289_2(vec2 x) { return x - floor(x * (1.0 / 289.0)) * 289.0; }
vec3 permute_3(vec3 x) { return mod289_3(((x * 34.0) + 1.0) * x); }

float snoise2d(vec2 v) {
    const vec4 C = vec4(0.211324865405187, 0.366025403784439, -0.577350269189626, 0.024390243902439);
    vec2 i = floor(v + dot(v, C.yy));
    vec2 x0 = v - i + dot(i, C.xx);
    vec2 i1 = (x0.x > x0.y) ? vec2(1.0, 0.0) : vec2(0.0, 1.0);
    vec4 x12 = x0.xyxy + C.xxzz;
    x12.xy -= i1;
    i = mod289_2(i);
    vec3 p = permute_3(permute_3(i.y + vec3(0.0, i1.y, 1.0)) + i.x + vec3(0.0, i1.x, 1.0));
    vec3 m = max(0.5 - vec3(dot(x0, x0), dot(x12.xy, x12.xy), dot(x12.zw, x12.zw)), 0.0);
    m = m * m;
    m = m * m;
    vec3 x = 2.0 * fract(p * C.www) - 1.0;
    vec3 h = abs(x) - 0.5;
    vec3 ox = floor(x + 0.5);
    vec3 a0 = x - ox;
    m *= 1.79284291400159 - 0.85373472095314 * (a0 * a0 + h * h);
    vec3 g;
    g.x = a0.x * x0.x + h.x * x0.y;
    g.y = a0.y * x12.x + h.y * x12.y;
    g.z = a0.z * x12.z + h.z * x12.w;
    return 130.0 * dot(m, g);
}

float snoise01(vec2 v) {
    return 0.5 + 0.5 * snoise2d(v);
}

float sharpRidge(float n01, float curve) {
    float t = clamp(1.0 - abs(0.5 - n01) * 2.0, 0.0, 1.0);
    return (t > 1e-6) ? pow(t, curve) : 0.0;
}

float evalDesertBaseHeight(float x, float z, vec2 seedOff) {
    const float WIND_X = 0.8411784;
    const float WIND_Z = 0.5407576;
    float sx = x + seedOff.x;
    float sz = z + seedOff.y;
    float u = sx * WIND_X + sz * WIND_Z;
    float v = -sx * WIND_Z + sz * WIND_X;

    float warpX = snoise2d(vec2(u * 0.00075 + 11.3, v * 0.00075 + 4.7));
    float warpZ = snoise2d(vec2(u * 0.00075 + 27.9, v * 0.00075 + 19.1));

    float p1x = u * 0.00115 + warpX * 0.36;
    float p1y = v * 0.00310 + warpZ * 0.28;
    float n1 = snoise01(vec2(p1x, p1y));
    float r1 = sharpRidge(n1, 1.65);

    float u2 = u * 0.92 + v * 0.39;
    float v2 = -u * 0.39 + v * 0.92;
    float p2x = u2 * 0.00210 + warpX * 0.24 + 5.4;
    float p2y = v2 * 0.00520 + warpZ * 0.20 + 9.2;
    float n2 = snoise01(vec2(p2x, p2y));
    float r2 = sharpRidge(n2, 1.85) * (0.45 + 0.55 * r1);

    float p3x = u * 0.00420 + warpX * 0.16 + 17.1;
    float p3y = v * 0.00850 + warpZ * 0.14 + 31.6;
    float n3 = snoise01(vec2(p3x, p3y));
    float r3 = sharpRidge(n3, 2.10) * (0.30 + 0.70 * r1);

    float swell = snoise2d(vec2(u * 0.00065 + 41.2, v * 0.00065 + 13.7));
    return r1 * 9.6 + r2 * 2.2 + r3 * 0.7 + swell * 4.2 - 6.0;
}

float sampleBaseDem(float wx, float wz) {
    if (u_params.counts.w == 0u || u_params.demInfo.w <= 1.5) {
        return 0.0;
    }
    float mapSize = u_params.demInfo.z;
    float gridRes = u_params.demInfo.w;
    vec2 clampedXz = clamp(vec2(wx, wz), vec2(-mapSize * 0.5), vec2(mapSize * 0.5));
    vec2 demUv = ((clampedXz + mapSize * 0.5) / mapSize * (gridRes - 1.0) + 0.5) / gridRes;
    return u_params.demInfo.x + textureLod(u_base_dem, demUv, 0.0).r * u_params.demInfo.y;
}

void main() {
    ivec2 gid = ivec2(gl_GlobalInvocationID.xy);
    int texSize = int(u_params.counts.z);
    if (gid.x >= texSize || gid.y >= texSize) {
        return;
    }

    float tileMinX = u_params.tileOriginAndSpan.x;
    float tileMinZ = u_params.tileOriginAndSpan.y;
    float tileSize = u_params.tileOriginAndSpan.z;
    float innerSpan = u_params.tileOriginAndSpan.w;
    float gutterStart = u_params.baseColorAndGutter.w;

    float stepM = tileSize / innerSpan;
    float wx = tileMinX + (float(gid.x) - gutterStart) * stepM;
    float wz = tileMinZ + (float(gid.y) - gutterStart) * stepM;

    bool isSion = u_params.counts.w != 0u;
    uint brushStart = u_params.counts.x;
    uint brushEnd = brushStart + u_params.counts.y;

    float baseH = isSion ? sampleBaseDem(wx, wz) : evalDesertBaseHeight(wx, wz, u_params.demInfo.xy);
    float totalDh = isSion ? 0.0 : baseH;
    float rubbleDh = 0.0;
    float totalDg = 0.0;
    float totalScorch = 0.0;
    float rubbleMask = 0.0;
    float outcropRockW = 0.0;
    float trackDhAccum = 0.0;
    float trackGeomWAccum = 0.0;
    float trackMaxGeomW = 0.0;
    float padDhAccum = 0.0;
    float padGeomWAccum = 0.0;
    float padMaxGeomW = 0.0;
    vec3 albedoAcc = isSion ? vec3(0.45, 0.43, 0.39) : u_params.baseColorAndGutter.rgb;
    float albedoWAcc = isSion ? 0.0 : 1.0;
    float deltaBlendAcc = isSion ? 0.0 : 1.0;

    for (uint i = brushStart; i < brushEnd; i++) {
        GpuBrush b = u_brushes.brushes[i];
        float dx = wx - b.posRot.x;
        float dz = wz - b.posRot.y;
        if (dx * dx + dz * dz >= b.radDelta.w) {
            continue;
        }

        float cosR = b.posRot.z;
        float sinR = b.posRot.w;
        float lx = dx * cosR + dz * sinR;
        float lz = -dx * sinR + dz * cosR;

        int kind = int(floor(b.matColor.w + 0.01));
        if (kind == 8 || kind == 9) {
            // GradedTrack (8) or Ramp (9) (capsule SDF sampling Layer-0 0.5m DEM)
            float halfLen = 1.0 / max(1e-4, b.radDelta.x);
            float endGap = max(0.0, abs(lx) - halfLen);
            float d = sqrt(endGap * endGap + lz * lz) * b.radDelta.y;
            if (d >= 1.0) {
                continue;
            }
            float sAlong = clamp(lx, -halfLen, halfLen);
            float hAxis;
            if (kind == 9) {
                float tAlong = clamp((sAlong + halfLen) / (2.0 * halfLen), 0.0, 1.0);
                float hA = sampleBaseDem(b.posRot.x - halfLen * cosR, b.posRot.y - halfLen * sinR);
                float hB = sampleBaseDem(b.posRot.x + halfLen * cosR, b.posRot.y + halfLen * sinR);
                hAxis = mix(hA, hB, tAlong);
            } else {
                float px = b.posRot.x + sAlong * cosR;
                float pz = b.posRot.y + sAlong * sinR;
                hAxis = sampleBaseDem(px, pz);
            }

            float tBed = clamp((d - 0.55) / 0.37, 0.0, 1.0);
            float bedW = 1.0 - tBed * tBed * (3.0 - 2.0 * tBed);
            float tBerm = clamp((d - 0.65) / 0.35, 0.0, 1.0);
            float sBerm = sin(3.14159265 * tBerm);
            float bermW = sBerm * sBerm;

            float gradeWeight = clamp((b.matColor.w - float(kind)) * 2.0, 0.0, 1.0);
            float dhTrack = (hAxis + b.radDelta.z - baseH) * (bedW * gradeWeight) + 0.22 * bermW * gradeWeight;
            float geomW = max(bedW, bermW);
            trackDhAccum += dhTrack;
            trackGeomWAccum += geomW;
            trackMaxGeomW = max(trackMaxGeomW, geomW);

            float grit = 0.65 * valueNoise(vec2(wx, wz) * 1.8) + 0.35 * valueNoise(vec2(wx, wz) * 4.6 + vec2(7.3, 13.1));
            vec3 trackCol = mix(b.matColor.rgb * 0.88, b.matColor.rgb * 1.12, grit);
            float trackAlpha = clamp(bedW * 0.90 + bermW * 0.50, 0.0, 0.94);
            if (trackAlpha > 1e-4) {
                if (albedoWAcc < 1e-4) {
                    albedoAcc = trackCol;
                    albedoWAcc = trackAlpha;
                } else {
                    float outA = trackAlpha + albedoWAcc * (1.0 - trackAlpha);
                    albedoAcc = (trackCol * trackAlpha + albedoAcc * albedoWAcc * (1.0 - trackAlpha)) / max(1e-4, outA);
                    albedoWAcc = outA;
                }
            }
            deltaBlendAcc = max(deltaBlendAcc, trackAlpha);
            totalDg += 0.02 * bedW;
            continue;
        }

        float u = lx * b.radDelta.x;
        float v = lz * b.radDelta.y;
        float r2 = u * u + v * v;
        if (r2 >= 1.0) {
            continue;
        }

        float heightDelta = b.radDelta.z;
        vec3 bCol = b.matColor.rgb;
        float dh = 0.0;
        float dg = 0.0;
        float dScorch = 0.0;
        vec3 col = bCol;
        float alpha = 0.0;

        if (kind == 0) {
            // DuneRidge (positive = hero wind-aligned dune; negative = carved dry wadi/arroyo wash)
            float env = 1.0 - r2;
            env *= env;
            float ridgeBase = max(0.0, 1.0 - abs(u));
            float ridge = (ridgeBase > 1e-6) ? pow(ridgeBase, 1.45) : 0.0;
            float asym = 1.0 + 0.32 * u;
            dh = heightDelta * env * (0.35 + 0.65 * ridge) * asym;
            if (heightDelta > 0.0) {
                dg = 0.02 * env;
                col = mix(bCol * 0.92, bCol * 1.12, ridge);
                alpha = env * 0.68;
            } else {
                dg = 0.06 * env;
                float washBed = clamp(env * (0.45 + 0.55 * ridge), 0.0, 1.0);
                col = mix(bCol * 1.05, vec3(0.46, 0.34, 0.23), washBed);
                alpha = clamp(env * 0.82, 0.0, 0.86);
                outcropRockW = max(outcropRockW, washBed * 0.62);
            }
        } else if (kind == 1) {
            // Mesa (organic world-space rock buttresses, stepped sandstone strata + outcrop mask)
            float r = sqrt(r2);
            float w1 = sin(wx * 0.068 + wz * 0.041 + b.posRot.x * 0.11);
            float w2 = cos(wx * -0.052 + wz * 0.089 + w1 * 1.15);
            float w3 = sin(wx * 0.135 - wz * 0.112 + b.posRot.y * 0.07);
            float rockRib = (0.068 * w1 + 0.042 * w2 + 0.025 * w3) * clamp(r * (1.0 - r) * 4.0, 0.0, 1.0);
            float rEff = clamp(r + rockRib, 0.0, 1.0);
            float t = clamp((1.0 - rEff) / 0.48, 0.0, 1.0);
            float plateau = t * t * (3.0 - 2.0 * t);
            float ledge = clamp(plateau - 0.026 * sin(plateau * 14.5 + w1 * 1.4) * plateau * (1.0 - plateau) * 4.0, 0.0, 1.0);
            dh = heightDelta * ledge;
            float nMineral = valueNoise(vec2(wx, wz) * 0.045 + vec2(3.1, 7.9));
            float nFine = valueNoise(vec2(wx, wz) * 0.16 + vec2(12.4, 5.2));
            float strataHint = 0.5 + 0.5 * sin((baseH + dh) * 0.65 + nMineral * 3.2);
            float mineral = clamp(nMineral * 0.52 + nFine * 0.30 + strataHint * 0.18, 0.0, 1.0);
            float cliffBand = clamp(1.0 - abs(rEff - 0.76) * 4.0, 0.0, 1.0);
            vec3 ironstone = vec3(0.56, 0.35, 0.21);
            vec3 warmOchre = vec3(0.70, 0.48, 0.30);
            vec3 capDust = mix(bCol * 1.12, vec3(0.72, 0.51, 0.33), 0.50);
            col = mix(mix(ironstone, warmOchre, mineral), capDust, ledge * 0.55);
            col = mix(col, ironstone * 0.90, cliffBand * 0.32);
            alpha = clamp(ledge * 0.90 + cliffBand * 0.65, 0.0, 0.95);
            outcropRockW = max(outcropRockW, clamp(ledge * 0.85 + cliffBand * 0.95, 0.0, 1.0));
        } else if (kind == 2) {
            // SalvagePad (plateau-graded on Desert inside r <= 0.55)
            float r = sqrt(r2);
            if (!isSion) {
                float t = clamp((r - 0.55) / 0.45, 0.0, 1.0);
                float w = 1.0 - t * t * (3.0 - 2.0 * t);
                float baseCenter = evalDesertBaseHeight(b.posRot.x, b.posRot.y, u_params.demInfo.xy);
                padDhAccum += (baseCenter + heightDelta - baseH) * w;
                padGeomWAccum += w;
                padMaxGeomW = max(padMaxGeomW, w);
                dg = 0.03 * w;
                float border = smoothstep(0.75, 0.92, r);
                col = mix(bCol, vec3(0.32, 0.28, 0.24), border * 0.45);
                alpha = clamp(w * 0.92, 0.0, 0.88);
                dh = 0.0;
            } else {
                float env = 1.0 - r2;
                env *= env;
                dh = heightDelta * env;
                if (heightDelta > 0.0) {
                    dg = 0.03 * env;
                }
                float border = smoothstep(0.75, 0.92, r);
                col = mix(bCol, vec3(0.32, 0.28, 0.24), border * 0.45);
                alpha = clamp(env * 1.15, 0.0, 0.88);
            }
        } else if (kind == 3) {
            // Road
            float env = 1.0 - r2;
            env *= env;
            dh = heightDelta * env;
            float rut = smoothstep(0.18, 0.46, abs(v)) * (1.0 - smoothstep(0.58, 0.88, abs(v)));
            col = mix(bCol, bCol * 0.89, rut * 0.45);
            alpha = env * (0.22 + 0.14 * rut);
        } else if (kind == 4) {
            // Crater
            float r = sqrt(r2);
            float depth = abs(heightDelta);
            float pitT = clamp(1.0 - r / 0.62, 0.0, 1.0);
            float pit = -depth * pitT * pitT * (3.0 - 2.0 * pitT);
            float rimT = sin(3.14159265 * clamp((r - 0.55) / 0.45, 0.0, 1.0));
            float theta = (r2 > 1e-8) ? atan(v, u) : 0.0;
            float rimRay = 0.80 + 0.20 * cos(theta * 7.0 + sin(theta * 3.0) * 1.4);
            float rim = 0.32 * depth * rimT * rimT * rimRay;
            dh = pit + rim;
            dg = 0.04 * (1.0 - r);
            dScorch = 0.78 * clamp(1.0 - r * 0.9, 0.0, 1.0);
            vec3 ejecta = isSion ? vec3(0.34, 0.31, 0.27) : vec3(0.62, 0.38, 0.22);
            col = mix(ejecta, bCol, clamp(pitT * 1.3, 0.0, 1.0));
            alpha = clamp(max(pitT * 0.94, rimT * rimT * 0.72), 0.0, 0.95);
        } else if (kind == 5) {
            // Track
            float env = 1.0 - r2;
            env *= env;
            dh = heightDelta * env;
            dScorch = 0.32 * env;
            float treads = smoothstep(0.18, 0.45, abs(v)) * (1.0 - smoothstep(0.62, 0.92, abs(v)));
            col = bCol;
            alpha = env * treads * 0.62;
        } else if (kind == 6) {
            // Scorch (attenuated over freshly collapsed limestone rubble talus)
            float r = sqrt(r2);
            float mask = clamp(1.0 - r, 0.0, 1.0);
            float mask2 = mask * mask;
            dg = 0.02 * mask2;
            dScorch = 0.85 * mask2 * (1.0 - 0.72 * rubbleMask);
            col = bCol;
            alpha = mask2 * 0.88 * (1.0 - 0.78 * rubbleMask);
        } else if (kind == 7) {
            // Rubble (multi-frequency angular talus relief parity-locked with TerrainField.cs)
            float env = 1.0 - r2;
            env *= env;
            float w1 = 0.5 + 0.5 * cos(wx * 2.35 + wz * 1.65);
            float w2 = 0.5 + 0.5 * sin(wx * -1.85 + wz * 2.60 + w1 * 1.4);
            float w3 = 0.5 + 0.5 * cos(wx * 4.10 - wz * 3.30);
            float rockRelief = clamp(0.42 + 0.30 * w1 + 0.18 * w2 + 0.10 * w3, 0.45, 1.0);
            float centerCore = 1.0 - smoothstep(0.02, 0.18, r2);
            float mound = mix(rockRelief, max(rockRelief, 0.78), centerCore);
            dh = heightDelta * env * mound;
            dg = 0.08 * env;
            vec2 rp1 = vec2(wx * 0.866 - wz * 0.5, wx * 0.5 + wz * 0.866);
            vec2 rp2 = vec2(wx * 0.60 + wz * 0.80, -wx * 0.80 + wz * 0.60);
            float chipLo = valueNoise(rp1 * 1.65);
            float chipHi = valueNoise(rp2 * 3.85 + vec2(11.7, 5.3));
            float chip = clamp(chipLo * 0.58 + chipHi * 0.42, 0.0, 1.0);
            float spallContrast = smoothstep(0.24, 0.78, chip);
            if (isSion) {
                vec3 coolStone = bCol * 0.62;
                vec3 paleLime = min(vec3(1.0), bCol * 1.08);
                col = mix(coolStone, paleLime, spallContrast);
                float mortar = smoothstep(0.72, 0.92, chipHi) * 0.24;
                col = mix(col, min(vec3(1.0), bCol * 1.15), mortar);
            } else {
                col = mix(bCol * 0.78, bCol * 1.18, spallContrast);
            }
            alpha = clamp(env * 1.2, 0.0, 0.96);
            rubbleMask = max(rubbleMask, alpha);
            outcropRockW = max(outcropRockW, alpha * 0.85);
            totalScorch *= (1.0 - 0.85 * alpha);
            dScorch = 0.0;
        }

        if (kind == 7) {
            rubbleDh += dh;
        } else {
            totalDh += dh;
        }
        totalDg += dg;
        totalScorch += dScorch;
        if (alpha > 1e-4) {
            if (albedoWAcc < 1e-4) {
                albedoAcc = col;
                albedoWAcc = alpha;
            } else {
                float outA = alpha + albedoWAcc * (1.0 - alpha);
                albedoAcc = (col * alpha + albedoAcc * albedoWAcc * (1.0 - alpha)) / max(1e-4, outA);
                albedoWAcc = outA;
            }
        }
        deltaBlendAcc = max(deltaBlendAcc, alpha);
    }

    if (padGeomWAccum > 1e-5) {
        totalDh += (padDhAccum / padGeomWAccum) * padMaxGeomW;
    }
    if (trackGeomWAccum > 1e-5) {
        totalDh += (trackDhAccum / trackGeomWAccum) * trackMaxGeomW;
    }
    if (rubbleDh > 0.0) {
        totalDh += min(1.10, rubbleDh);
    }
    if (!isSion) {
        totalDh = clamp(totalDh, -18.0, 52.0);
    }

    float roughness = clamp(0.88 + totalDg, 0.35, 1.0);
    float scorch = clamp(totalScorch, 0.0, 1.0);
    imageStore(u_delta_height, gid, vec4(totalDh, roughness, scorch, clamp(deltaBlendAcc, 0.0, 1.0)));
    imageStore(u_delta_albedo, gid, vec4(clamp(albedoAcc, 0.0, 1.0), 1.0 - clamp(outcropRockW, 0.0, 1.0)));
}
