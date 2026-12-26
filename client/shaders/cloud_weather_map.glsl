#version 450

layout(local_size_x = 16, local_size_y = 16, local_size_z = 1) in;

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

layout(set = 0, binding = 1, rgba8) uniform writeonly image2D u_weatherMap;

float hash21(ivec2 p, int period) {
    ivec2 w = ((p % period) + period) % period;
    uint h = uint(w.x) * 374761393u + uint(w.y) * 668265263u + 0x9E3779B9u;
    h = (h ^ (h >> 13u)) * 1274126177u;
    h ^= h >> 16u;
    return float(h & 0x00FFFFFFu) / 16777216.0;
}

float periodicValueNoise(vec2 uv, int period) {
    vec2 p = uv * float(period);
    ivec2 i = ivec2(floor(p));
    vec2 f = fract(p);
    vec2 u = f * f * (3.0 - 2.0 * f);

    float a = hash21(i + ivec2(0, 0), period);
    float b = hash21(i + ivec2(1, 0), period);
    float c = hash21(i + ivec2(0, 1), period);
    float d = hash21(i + ivec2(1, 1), period);
    return mix(mix(a, b, u.x), mix(c, d, u.x), u.y);
}

float periodicFbm(vec2 uv, int basePeriod) {
    float sum = 0.0;
    float amp = 0.5;
    float norm = 0.0;
    int p = basePeriod;
    vec2 shift = vec2(0.0);
    for (int i = 0; i < 4; i++) {
        sum += amp * periodicValueNoise(uv + shift, p);
        norm += amp;
        amp *= 0.5;
        p *= 2;
        shift += vec2(0.173, 0.319);
    }
    return sum / max(1e-4, norm);
}

void main() {
    ivec2 px = ivec2(gl_GlobalInvocationID.xy);
    if (any(greaterThanEqual(px, ivec2(256, 256)))) {
        return;
    }

    vec2 uv = (vec2(px) + 0.5) / 256.0;
    // 32.768 km x 32.768 km world tile drifted by upper-level Alpine cloud-deck wind (~3.5x surface wind)
    vec2 rawWindXz = u_frame.weatherWindParams.xz;
    vec2 deckWindXz = (dot(rawWindXz, rawWindXz) > 0.25) ? (rawWindXz * 3.5) : vec2(9.0, 4.5);
    vec2 windDriftUv = deckWindXz * u_frame.camPosTime.w * (1.0 / 32768.0);
    vec2 advUv = fract(uv - windDriftUv);

    float cloudCover = clamp(u_frame.cloudParams0.x, 0.0, 1.0);
    float lowCover = clamp(u_frame.cloudParams0.y, 0.0, 1.0);
    float highCover = clamp(u_frame.cloudParams0.z, 0.0, 1.0);
    float cloudType = clamp(u_frame.cloudParams0.w, 0.0, 1.0);
    float precipAbs = clamp(u_frame.cloudParams1.z, 0.0, 1.0);

    // Macro cloud clusters (8 km) + mesoscale cumulus banks (4 km) + valley-scale Alpine cumulus cells (~2.7 km)
    // Remapped from natural 4-octave fBm range [0.24..0.76] to [0..1] so fair-weather CloudCover (0.14..0.30)
    // produces genuine scattered drifting Alpine cumulus patches & readable ground shadows across Sion's 3 km valley.
    float macroN = periodicFbm(advUv, 4);
    float mesoN = periodicFbm(advUv + vec2(0.29, 0.61), 8);
    float cellN = periodicFbm(advUv + vec2(0.63, 0.17), 12);
    float rawSignal = macroN * 0.44 + mesoN * 0.32 + cellN * 0.24;
    float covSignal = smoothstep(0.24, 0.76, rawSignal);

    float targetCov = clamp(mix(cloudCover, lowCover, 0.35), 0.0, 1.0);
    float threshLo = clamp(1.0 - targetCov * 0.98 - 0.06, 0.05, 0.88);
    float threshHi = clamp(threshLo + mix(0.22, 0.14, targetCov), threshLo + 0.06, 1.0);
    float coverage = targetCov <= 0.005 ? 0.0 : smoothstep(threshLo, threshHi, covSignal);

    // Boost overcast saturation smoothly when targetCov > 0.82
    coverage = mix(coverage, max(coverage, smoothstep(0.82, 0.98, targetCov) * 0.92), smoothstep(0.75, 0.98, targetCov));

    // Moisture / rain core absorption (convective CB cells carry deep storm cores even at modest precip)
    float moistureN = periodicFbm(advUv + vec2(0.73, 0.19), 8);
    float convectiveBoost = smoothstep(0.55, 1.0, cloudType) * 0.72;
    float precipCore = clamp(pow(coverage, 1.25) * (0.42 + 0.58 * moistureN) * max(precipAbs, convectiveBoost), 0.0, 1.0);

    // Local cloud-type variation around WeatherState.CloudType
    float typeN = periodicFbm(advUv + vec2(0.41, 0.87), 5);
    float localType = clamp(cloudType + (typeN - 0.5) * 0.28, 0.0, 1.0);

    // High-altitude organic synoptic cirrus patches (domain-warped periodic fBm, zero straight shear bands)
    vec2 cAdvUv = fract(uv - windDriftUv * 1.85);
    vec2 cWarp = vec2(
        periodicValueNoise(cAdvUv + vec2(0.11, 0.47), 3),
        periodicValueNoise(cAdvUv + vec2(0.59, 0.23), 3)
    ) - 0.5;
    float cirrusN = periodicFbm(fract(cAdvUv + cWarp * 0.18), 4);
    float cirrus = highCover <= 0.01 ? 0.0 : smoothstep(0.32, 0.74, cirrusN) * highCover;

    imageStore(u_weatherMap, px, vec4(coverage, precipCore, localType, cirrus));
}
