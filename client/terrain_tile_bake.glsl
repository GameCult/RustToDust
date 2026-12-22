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

struct DesertSimplexCell {
    float n;
    float dny;
    float w0;
    float w1;
    float w2;
    float d0;
    float d1;
    float d2;
    float g01;
    float g12;
    float g20;
};

float desertMod289(float x) {
    return x - floor(x * (1.0 / 289.0)) * 289.0;
}

float desertPermute(float x) {
    return desertMod289(((x * 34.0) + 1.0) * x);
}

vec2 desertGradFromHash(float h, float windBias) {
    const float TWO_PI = 6.28318530;
    const float HALF_PI = 1.57079633;
    float ang = (h / 289.0) * TWO_PI;
    if (windBias > 0.001) {
        float halfH = floor(h * 0.5);
        float signVal = ((h - 2.0 * halfH) < 0.5) ? 1.0 : -1.0;
        float jitter = (halfH / 144.0 - 0.5) * 2.0 * (HALF_PI * (1.0 - windBias));
        ang = signVal * HALF_PI + jitter;
    }
    return vec2(cos(ang), sin(ang));
}

DesertSimplexCell evalDesertSimplexCell(vec2 p, float windBias) {
    const float F2 = 0.366025403784439;
    const float G2 = 0.211324865405187;

    float s = (p.x + p.y) * F2;
    vec2 ij = floor(p + s);
    float t = (ij.x + ij.y) * G2;
    vec2 x0y0 = p - (ij - t);

    vec2 off1 = (x0y0.x > x0y0.y) ? vec2(1.0, 0.0) : vec2(0.0, 1.0);
    vec2 x1y1 = x0y0 - off1 + G2;
    vec2 x2y2 = x0y0 - 1.0 + 2.0 * G2;

    float h0 = desertPermute(desertPermute(desertMod289(ij.y)) + desertMod289(ij.x));
    float h1 = desertPermute(desertPermute(desertMod289(ij.y + off1.y)) + desertMod289(ij.x + off1.x));
    float h2 = desertPermute(desertPermute(desertMod289(ij.y + 1.0)) + desertMod289(ij.x + 1.0));

    vec2 g0 = desertGradFromHash(h0, windBias);
    vec2 g1 = desertGradFromHash(h1, windBias);
    vec2 g2 = desertGradFromHash(h2, windBias);

    float t0 = max(0.0, 0.5 - dot(x0y0, x0y0));
    float t1 = max(0.0, 0.5 - dot(x1y1, x1y1));
    float t2 = max(0.0, 0.5 - dot(x2y2, x2y2));

    float t0_2 = t0 * t0;
    float t1_2 = t1 * t1;
    float t2_2 = t2 * t2;

    float w0 = t0_2 * t0_2;
    float w1 = t1_2 * t1_2;
    float w2 = t2_2 * t2_2;

    float d0 = dot(g0, x0y0);
    float d1 = dot(g1, x1y1);
    float d2 = dot(g2, x2y2);

    float n = 70.0 * (w0 * d0 + w1 * d1 + w2 * d2);
    float dny = 70.0 * (
        -8.0 * t0_2 * t0 * x0y0.y * d0 + w0 * g0.y +
        -8.0 * t1_2 * t1 * x1y1.y * d1 + w1 * g1.y +
        -8.0 * t2_2 * t2 * x2y2.y * d2 + w2 * g2.y
    );

    DesertSimplexCell cell;
    cell.n = n;
    cell.dny = dny;
    cell.w0 = w0;
    cell.w1 = w1;
    cell.w2 = w2;
    cell.d0 = d0;
    cell.d1 = d1;
    cell.d2 = d2;
    cell.g01 = dot(g0, g1);
    cell.g12 = dot(g1, g2);
    cell.g20 = dot(g2, g0);
    return cell;
}

float evalDesertCellCollision(vec2 pw, float windBias) {
    DesertSimplexCell c = evalDesertSimplexCell(pw, windBias);
    float opp01 = clamp(0.5 * (1.0 - c.g01), 0.0, 1.0);
    float opp12 = clamp(0.5 * (1.0 - c.g12), 0.0, 1.0);
    float opp20 = clamp(0.5 * (1.0 - c.g20), 0.0, 1.0);

    float r01 = max(0.0, min(0.45 + c.d0, 0.45 + c.d1)) * opp01 * sqrt(c.w0 * c.w1 + 1e-9);
    float r12 = max(0.0, min(0.45 + c.d1, 0.45 + c.d2)) * opp12 * sqrt(c.w1 * c.w2 + 1e-9);
    float r20 = max(0.0, min(0.45 + c.d2, 0.45 + c.d0)) * opp20 * sqrt(c.w2 * c.w0 + 1e-9);
    return r01 + r12 + r20;
}

float evalDesertErg(vec2 pw, float windBias) {
    DesertSimplexCell c = evalDesertSimplexCell(pw, windBias);
    float normDenom = 3.2 + (4.2 - 3.2) * windBias;
    float gradMod = clamp(abs(c.dny) / normDenom, 0.0, 1.0);
    float ridge = pow(max(1.0 - abs(c.n), 1e-5), 1.65);
    float h = ridge * (0.15 + 0.85 * gradMod);
    return clamp((h - 0.02) / 0.98, 0.0, 1.0);
}

float evalDesertReg2(vec2 pw, float windBias) {
    float bias2 = max(0.0, windBias - 0.05);
    float raw = evalDesertCellCollision(pw, windBias) +
        0.28 * evalDesertCellCollision(pw * vec2(1.9, 2.1) + vec2(5.1, 3.7), bias2);
    return clamp(raw * 88.0, 0.0, 1.0);
}

float evalDesertBaseHeight(float x, float z, vec2 seedOff) {
    const float WIND_X = 0.8411784;
    const float WIND_Z = 0.5407576;
    float sx = x + seedOff.x;
    float sz = z + seedOff.y;
    float u = sx * WIND_X + sz * WIND_Z;
    float v = -sx * WIND_Z + sz * WIND_X;

    vec2 p = vec2(u * 0.0019, v * 0.0029);
    DesertSimplexCell tw = evalDesertSimplexCell(p * 0.35 + vec2(11.3, 7.1), 0.0);
    vec2 pw = p + vec2(0.16, 0.14) * tw.n;

    DesertSimplexCell dm = evalDesertSimplexCell(pw * vec2(0.22, 0.16) + vec2(3.7, 9.2), 0.0);
    float maskT = clamp((clamp(0.55 + 0.55 * dm.n, 0.0, 1.0) - 0.18) / (0.82 - 0.18), 0.0, 1.0);
    float mask = maskT * maskT * (3.0 - 2.0 * maskT);

    float erg = (0.08 + 0.92 * evalDesertErg(pw, 0.72)) * 25.0;
    float reg = evalDesertReg2(pw * 1.25, 0.72) * 14.5;
    return reg + (erg - reg) * mask - 8.5;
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
    float trackRutDh = 0.0;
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
        if (kind == 5) {
            if (abs(u) >= 1.0 || abs(v) >= 1.0) {
                continue;
            }
        } else if (r2 >= 1.0) {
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
            // Track: crisp twin-tread rut + pushed outer sand berms on Desert; surface-only tread mark on Sion
            float env = clamp(1.0 - u * u, 0.0, 1.0);
            float av = abs(v);
            float treads = smoothstep(0.16, 0.34, av) * (1.0 - smoothstep(0.58, 0.76, av));
            float outerBerm = smoothstep(0.70, 0.82, av) * (1.0 - smoothstep(0.89, 0.99, av));
            if (!isSion) {
                dh = -0.12 * env * treads + 0.04 * env * outerBerm;
                dScorch = 0.54 * env * treads;
                col = vec3(0.35, 0.23, 0.13);
                alpha = clamp(env * treads * 0.86, 0.0, 0.86);
            } else {
                dh = 0.0;
                dScorch = 0.0;
                col = bCol;
                alpha = env * treads * 0.35;
            }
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
        } else if (kind == 5) {
            trackRutDh += dh;
        } else {
            totalDh += dh;
        }
        totalDg += dg;
        if (kind == 5) {
            totalScorch = max(totalScorch, dScorch);
        } else {
            totalScorch += dScorch;
        }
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
    if (abs(trackRutDh) > 1e-5) {
        totalDh += clamp(trackRutDh, -0.14, 0.05);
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
