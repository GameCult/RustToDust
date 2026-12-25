#version 450

#define MAX_VISIBLE_INSTANCES 221184u

struct GroundCoverInstance {
    vec4 posScale;     // xyz = worldPos, w = scale
    vec4 rotKindColor; // x = yawRad, y = biomeKind, z = rndSeed, w = terrainSunTerm
};

layout(location = 0) in vec3 in_pos;
layout(location = 1) in vec3 in_normal;
layout(location = 2) in vec2 in_uv;
layout(location = 3) in vec2 in_meta; // x = tip (0..1), y = cardPhase (0..1)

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
    vec4 valleyFogParams;
    vec4 liveAtmoParams;
    vec4 weatherWindParams; // xyz=rtd_weather_wind vel, w=windSpeedMps
} u_frame;

layout(set = 0, binding = 1, std430) readonly buffer InstanceBuffer {
    GroundCoverInstance instances[];
} u_instances;

layout(set = 0, binding = 2) uniform sampler3D u_flowField;

layout(location = 0) out vec3 v_worldPos;
layout(location = 1) out vec3 v_worldNormal;
layout(location = 2) out vec2 v_uv;
layout(location = 3) out vec4 v_meta; // x=tip, y=biomeKind+atlasVariant, z=rndSeed, w=terrainSunTerm
layout(location = 4) out vec3 v_worldTangent;

void main() {
    uint instIdx = uint(gl_InstanceIndex);
    if (instIdx >= MAX_VISIBLE_INSTANCES) {
        gl_Position = vec4(0.0, 0.0, -2.0, 1.0);
        v_worldPos = vec3(0.0);
        v_worldNormal = vec3(0.0, 1.0, 0.0);
        v_uv = vec2(0.0);
        v_meta = vec4(0.0);
        v_worldTangent = vec3(1.0, 0.0, 0.0);
        return;
    }

    GroundCoverInstance inst = u_instances.instances[instIdx];
    vec3 baseWorld = inst.posScale.xyz;
    float scale = inst.posScale.w;
    float yaw = inst.rotKindColor.x;
    float biomeKind = inst.rotKindColor.y;
    float rndSeed = inst.rotKindColor.z;
    float terrainSunTerm = inst.rotKindColor.w;

    float ca = cos(yaw);
    float sa = sin(yaw);

    float isShrub = (biomeKind >= 0.5 && biomeKind < 4.5) ? 1.0 : 0.0;
    bool isCliffScrub = (biomeKind >= 0.5 && biomeKind < 1.5);
    bool isWildScrub = isCliffScrub || (biomeKind >= 1.5 && biomeKind < 2.5) || (biomeKind >= 3.5 && biomeKind < 4.5);
    bool isRock = (biomeKind >= 5.5);
    bool isTussock = (!isRock && isShrub < 0.5);

    float camDist = length(baseWorld - u_frame.camPosTime.xyz);
    float tip = in_meta.x;
    float cardPhase = in_meta.y;
    vec3 localP = in_pos * scale;
    vec2 outUv = in_uv;

    if (isTussock) {
        // Exact per-blade basis matching BuildSharedGeometryBuffers (5 blades, cardPhase = b / 5.0)
        int bIdx = clamp(int(floor(cardPhase * 5.0 + 0.5)), 0, 4);
        const float BLADE_AZ[5] = float[5](0.05, 1.31, 2.55, 3.84, 5.10);
        const float BLADE_HALF_W[5] = float[5](0.020, 0.023, 0.019, 0.022, 0.020);
        float bAz = BLADE_AZ[bIdx];
        vec2 bOut = vec2(cos(bAz), sin(bAz));
        vec2 bRight = vec2(bOut.y, -bOut.x); // cross(Up, outDir) in RHS

        // Slim close-range blades to delicate Valais alpine fescue wisps, slightly fuller on rocky scree tufts so they read as cushions not dark hair-sticks
        bool isRockyBladePre = (biomeKind >= 0.10 && biomeKind < 0.19);
        float nearSlim = mix(isRockyBladePre ? 0.36 : 0.24, 1.0, smoothstep(2.5, 16.0, camDist));
        float tipSlim = mix(1.0, 0.68, tip);
        float segW = (tip < 0.15) ? 1.00 : ((tip < 0.52) ? 0.78 : ((tip < 0.85) ? 0.44 : 0.0));
        float sideSign = (in_uv.x - 0.5) * 2.0; // -1 left, +1 right, 0 apex
        float exactHw = BLADE_HALF_W[bIdx] * segW * scale;
        localP.xz -= bRight * (sideSign * exactHw * (1.0 - nearSlim * tipSlim));

        // Per-blade irregular unkempt height, organic arch droop & lateral curl for Valais alpine steppe realism
        float bladeJitter = fract(rndSeed * 13.37 + cardPhase * 5.71);
        float curlSign = (fract(rndSeed * 29.7 + cardPhase * 11.3) > 0.5) ? 1.0 : -1.0;
        bool isRockyBlade = (biomeKind >= 0.10 && biomeKind < 0.19);
        bool isShaggyWeed = (biomeKind >= 0.19 && biomeKind < 0.32);
        bool isFloralSpeck = (biomeKind >= 0.32 && biomeKind < 0.48);

        if (isShaggyWeed) {
            // Shaggy weeds & dry seed stalks: compact on rocky verge (biomeKind >= 0.24) so zero spiky X-stalks poke up
            bool isRockyVergeWeed = (biomeKind >= 0.24);
            bool isTallStalk = (cardPhase < 0.10 || (cardPhase > 0.30 && cardPhase < 0.50) || cardPhase > 0.70);
            if (isTallStalk) {
                localP.y *= isRockyVergeWeed ? mix(0.84, 1.06, bladeJitter) : mix(1.12, 1.42, bladeJitter);
                localP.xz *= mix(0.56, 0.70, tip);
                float stalkDroop = tip * tip * (0.04 + 0.05 * bladeJitter) * scale;
                localP.y = max(0.0, localP.y - stalkDroop * 0.35);
                localP.xz += bOut * (stalkDroop * 0.70) + bRight * (curlSign * 0.012 * tip * tip * scale);
            } else {
                localP.y *= mix(0.58, 0.82, bladeJitter);
                float basalDroop = tip * tip * (0.06 + 0.08 * bladeJitter) * scale;
                localP.y = max(0.0, localP.y - basalDroop * 0.50);
                localP.xz += bOut * (basalDroop * 0.85);
            }
        } else if (isFloralSpeck) {
            // Sparse localized floral specks: 2 slender stems (blades 1, 3) carry tiny muted flower heads at apex
            bool isFlowerStem = ((cardPhase > 0.12 && cardPhase < 0.28) || (cardPhase > 0.52 && cardPhase < 0.68));
            if (isFlowerStem) {
                localP.y *= mix(1.06, 1.26, bladeJitter);
                localP.xz *= mix(0.62, 0.52, tip);
            } else {
                localP.y *= mix(0.68, 0.94, bladeJitter);
            }
        } else {
            // Fine alpine fescue/brome: low outward-splaying tufted cushions on rocky slopes (zero vertical X-billboard spikes)
            localP.y *= isRockyBlade ? mix(0.56, 0.84, bladeJitter) : mix(0.70, 1.12, bladeJitter);
            float extraDroop = tip * tip * (isRockyBlade ? (0.045 + 0.075 * bladeJitter) : (0.05 + 0.09 * bladeJitter)) * scale;
            localP.y = max(0.0, localP.y - extraDroop * 0.42);
            localP.xz += bOut * (extraDroop * (isRockyBlade ? 0.92 : 0.72)) + bRight * (curlSign * sin(tip * 2.4) * 0.012 * scale);
        }

        // Subtle width-preservation beyond 22m so opaque blades stay dense and anti-aliased at mid-range
        float farWiden = 1.0 + 0.55 * smoothstep(22.0, 110.0, camDist);
        localP.xz *= farWiden;
        // Pass bladePhase in outUv.y for Cmd 0 opaque blades (no atlas V needed)
        outUv.y = cardPhase;
    } else if (isRock) {
        // Flatten scree chunks into low weathered limestone cobbles/flagstones embedded in talus (never tall origami wedges)
        localP.y *= mix(0.38, 0.62, rndSeed);
        localP.xz *= mix(0.95, 1.28, fract(rndSeed * 7.31 + cardPhase * 3.1));
    } else if (isWildScrub) {
        // Low hugging cushion silhouette on steep Valais rock shelves & embankments
        localP.y *= isCliffScrub ? 0.78 : 0.84;
    }
    // Sink root slightly on slopes for tussocks/shrubs (scree rocks are pre-sunk in cull)
    if (!isRock) {
        baseWorld.y -= mix(0.03, (isWildScrub ? 0.18 : 0.12) * scale, isShrub);
    }

    vec3 rotPos = vec3(
        localP.x * ca - localP.z * sa,
        localP.y,
        localP.x * sa + localP.z * ca
    );
    vec3 rotNorm = normalize(vec3(
        in_normal.x * ca - in_normal.z * sa,
        in_normal.y,
        in_normal.x * sa + in_normal.z * ca
    ));
    // Analytical card-right tangent (+U) aligned with BuildSharedGeometryBuffers (cross(Up, outDir/perp))
    vec3 rawTan = cross(vec3(0.0, 1.0, 0.0), rotNorm);
    float tanLen = length(rawTan);
    vec3 rotTan = (tanLen > 1e-4) ? (rawTan / tanLen) : vec3(ca, 0.0, sa);

    vec3 worldPos = baseWorld + rotPos;

    // TAA-crisp wind sway strictly clamped <= 0.12 m and damped in mid/far rings (zero sway on scree rocks)
    vec2 bendXz = vec2(0.0);
    if (!isRock) {
        float windDamp = 1.0 - smoothstep(45.0, 150.0, camDist);
        float t = u_frame.camPosTime.w;
        float windPhase = yaw + cardPhase * 2.4 + dot(baseWorld.xz, vec2(0.21, 0.17));
        vec2 rawWind = u_frame.weatherWindParams.xz;
        float windSpeed = max(0.0, u_frame.weatherWindParams.w);
        float rawLen = length(rawWind);
        vec2 windDir = rawLen > 1e-4 ? (rawWind / rawLen) : vec2(1.0, 0.0);
        float windScale = clamp(windSpeed / 6.0, 0.0, 1.8);
        float travelWave = sin(t * (1.2 + windSpeed * 0.14) - dot(baseWorld.xz, windDir) * 0.085);
        float gust = (sin(t * 1.9 + windPhase) * 0.045 + sin(t * 4.1 + windPhase * 1.6) * 0.020) * (0.35 + 0.65 * windScale)
            + travelWave * 0.030 * windScale;
        bendXz = windDir * (gust * tip * tip * min(1.5, scale) * windDamp);

        // Subtle per-blade high-frequency tip flutter orthogonal to the main wind wave (TAA-safe, near-field only)
        float flutterDamp = (1.0 - smoothstep(14.0, 42.0, camDist)) * smoothstep(0.30, 1.0, tip);
        float flutterFreq = 5.4 + rndSeed * 2.8;
        float flutterPhase = windPhase * 2.7 + rndSeed * 19.3 + in_uv.x * 3.14159;
        float flutterAmt = sin(t * flutterFreq + flutterPhase) * (0.008 + 0.010 * windScale) * flutterDamp * min(1.3, scale);
        vec2 windPerp = vec2(-windDir.y, windDir.x);
        bendXz += windPerp * flutterAmt;

        if (tip > 0.05 && camDist < 90.0) {
            vec3 flowUv = (baseWorld - u_frame.flowOriginVoxel.xyz) * u_frame.flowInvExtentFlags.xyz;
            if (all(greaterThan(flowUv, vec3(0.0))) && all(lessThan(flowUv, vec3(1.0)))) {
                vec4 flowS = textureLod(u_flowField, flowUv, 0.0);
                bendXz += flowS.xz * (0.03 + flowS.a * 0.08) * tip * tip * windDamp;
            }
        }
        float bendLen = length(bendXz);
        if (bendLen > 0.12) {
            bendXz *= (0.12 / bendLen);
        }
    }
    worldPos.xz += bendXz;

    v_worldPos = worldPos;
    v_worldNormal = rotNorm;
    v_uv = outUv;
    v_meta = vec4(tip, biomeKind, rndSeed, terrainSunTerm);
    v_worldTangent = rotTan;

    gl_Position = u_frame.viewProj * vec4(worldPos, 1.0);
}
