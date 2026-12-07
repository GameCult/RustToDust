#version 450

layout(local_size_x = 8, local_size_y = 4, local_size_z = 8) in;

struct FlowImpulse {
    vec4 posRadius;
    vec4 dirStrength;
    vec4 shellParams;
};

struct VortexBrush {
    vec4 posRadius;
    vec4 endAxis;
    vec4 flowParams;
    vec4 typeMeta;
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

layout(set = 0, binding = 1, std430) readonly buffer FlowImpulseBuffer {
    FlowImpulse impulses[];
} u_impulses;

layout(set = 0, binding = 2) uniform sampler3D u_prevFlow;
layout(set = 0, binding = 3, rgba16f) uniform writeonly image3D u_nextFlow;
layout(set = 0, binding = 4, std430) readonly buffer VortexBrushBuffer {
    VortexBrush vortices[];
} u_vortices;

shared FlowImpulse sImp[64];
shared VortexBrush sVortices[48];

void main() {
    uint tid = gl_LocalInvocationIndex;
    uint impulseCount = min(uint(max(0, u_frame.flowDeltaImpulse.w)), 64u);
    uint vortexCount = min(u_frame.qualityParams.w, 48u);
    if (tid < impulseCount) {
        sImp[tid] = u_impulses.impulses[tid];
    }
    if (tid < vortexCount) {
        sVortices[tid] = u_vortices.vortices[tid];
    }
    memoryBarrierShared();
    barrier();

    ivec3 g = ivec3(gl_GlobalInvocationID.xyz);
    const ivec3 gridDim = ivec3(64, 24, 64);
    if (any(greaterThanEqual(g, gridDim))) {
        return;
    }

    float voxelSize = u_frame.flowOriginVoxel.w;
    float dt = clamp(u_frame.flowInvExtentDt.w, 0.0, 0.05);
    float elapsed = u_frame.camPosTime.w;

    // Live weather wind (XZ m/s) + subtle turbulent gust breathing
    vec3 baseWind = u_frame.weatherWindParams.xyz;
    float gustAmp = 0.25 + 0.08 * length(baseWind.xz);
    vec3 ambientWind = baseWind + vec3(
        gustAmp * sin(elapsed * 0.23),
        0.14,
        gustAmp * 0.75 * cos(elapsed * 0.19)
    );

    ivec3 prevIdx = g + u_frame.flowDeltaImpulse.xyz;
    bool inPrev = all(greaterThanEqual(prevIdx, ivec3(0))) && all(lessThan(prevIdx, gridDim));
    vec3 prevVel = inPrev ? texelFetch(u_prevFlow, prevIdx, 0).rgb : ambientWind;

    vec3 srcUv = (vec3(prevIdx) + vec3(0.5) - (prevVel * dt) / voxelSize) / vec3(gridDim);
    vec4 advected = (inPrev && all(greaterThanEqual(srcUv, vec3(0.0))) && all(lessThanEqual(srcUv, vec3(1.0))))
        ? textureLod(u_prevFlow, srcUv, 0.0)
        : vec4(ambientWind, 0.0);

    vec3 vel = mix(ambientWind, advected.rgb, exp(-dt * 1.45));
    float shockP = advected.a * exp(-dt * 4.5);

    vec3 worldP = u_frame.flowOriginVoxel.xyz + (vec3(g) + vec3(0.5)) * voxelSize;

    for (uint i = 0u; i < impulseCount; i++) {
        FlowImpulse imp = sImp[i];
        uint typeBits = floatBitsToUint(imp.shellParams.z);
        float radius = max(0.5, imp.posRadius.w);
        float strength = imp.dirStrength.w;

        if (typeBits == 0u) {
            // ShockShell: expanding radial blast shell
            vec3 delta = worldP - imp.posRadius.xyz;
            float dist = length(delta);
            float thick = max(1.5, imp.shellParams.x);
            float dShell = (dist - radius) / thick;
            if (abs(dShell) < 3.0) {
                float shell = exp(-dShell * dShell);
                vec3 rDir = dist > 0.05 ? delta / dist : vec3(0.0, 1.0, 0.0);
                vel += rDir * (strength * shell);
                shockP = max(shockP, imp.shellParams.y * shell);
            }
        } else if (typeBits == 1u) {
            // RetroDownwash: radial ground deflection from pod retro thruster
            vec3 d = worldP - imp.posRadius.xyz;
            float rXZ = length(d.xz);
            float rNorm = rXZ / radius;
            float hNorm = abs(d.y) / max(3.0, radius * 0.55);
            if (rNorm < 1.35 && hNorm < 1.35) {
                float rFall = exp(-rNorm * rNorm * 1.6) * smoothstep(1.35, 0.08, rNorm);
                float hFall = exp(-hNorm * hNorm * 1.4);
                vec2 rXZDir = rXZ > 0.1 ? d.xz / rXZ : vec2(1.0, 0.0);
                vec3 outDir = normalize(vec3(rXZDir.x, 0.28, rXZDir.y));
                float w = rFall * hFall;
                vel += outDir * (strength * w);
                shockP = max(shockP, imp.shellParams.y * w);
            }
        } else {
            // ThermalUpdraft: buoyant rising column above fireballs & thermal pools
            vec3 d = worldP - imp.posRadius.xyz;
            float rXZ = length(d.xz);
            float rNorm = rXZ / radius;
            if (rNorm < 1.3 && d.y > -2.5 && d.y < radius * 2.8) {
                float hFall = smoothstep(-2.5, 1.5, d.y) * smoothstep(radius * 2.8, 0.0, max(0.0, d.y));
                float colFall = exp(-rNorm * rNorm * 1.5) * hFall;
                vel += vec3(0.0, strength * colFall, 0.0);
            }
        }
    }

    for (uint i = 0u; i < vortexCount; i++) {
        VortexBrush b = sVortices[i];
        if (floatBitsToUint(b.typeMeta.x) != 0u) {
            continue;
        }
        float br = b.posRadius.w;
        if (br < 4.0) {
            continue;
        }
        vec3 d = worldP - b.posRadius.xyz;
        float d2 = dot(d, d);
        if (d2 >= br * br) {
            continue;
        }

        float a2 = dot(b.endAxis.xyz, b.endAxis.xyz);
        vec3 a = a2 > 1e-8 ? b.endAxis.xyz * inversesqrt(a2) : vec3(0.0, 1.0, 0.0);
        float z = dot(d, a);
        vec3 dPerp = d - z * a;
        float rho2 = dot(dPerp, dPerp);
        float rho = sqrt(rho2);
        vec3 eRho = rho > 1e-5 ? dPerp / rho : vec3(0.0);

        float R = max(0.1, b.endAxis.w);
        float eps = max(0.25, b.flowParams.y);
        float gamma = b.flowParams.x;
        float dRho = rho - R;
        float dTorus2 = dRho * dRho + z * z;
        float omega = gamma / (6.283185307 * (dTorus2 + eps * eps));

        float wHole = smoothstep(0.0, 0.35 * R, rho);
        vec3 vToroidal = omega * (z * eRho - dRho * a);
        float jetDenom = R * R + z * z + eps * eps;
        float jetV = (gamma * R * R) / (2.0 * jetDenom * sqrt(jetDenom));
        vec3 vJet = (jetV * (1.0 - wHole)) * a;

        float wEnv = 1.0 - smoothstep(0.65 * br, br, sqrt(d2));
        vel += (wHole * vToroidal + vJet) * (0.35 * wEnv * b.typeMeta.w);
    }

    float vLen = length(vel);
    if (vLen > 120.0) {
        vel *= 120.0 / vLen;
    }
    shockP = clamp(shockP, 0.0, 2.0);

    imageStore(u_nextFlow, g, vec4(vel, shockP));
}
