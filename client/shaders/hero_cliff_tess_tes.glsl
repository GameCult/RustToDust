#version 450

layout(triangles, fractional_odd_spacing, ccw) in;

layout(location = 0) in vec3 tc_pos[];
layout(location = 1) in vec3 tc_normal[];
layout(location = 2) in vec2 tc_uv[];
layout(location = 3) in vec4 tc_mask[];

layout(location = 0) out vec3 te_worldPos;
layout(location = 1) out vec3 te_worldNormal;
layout(location = 2) out vec2 te_uv;
layout(location = 3) out vec4 te_mask;
layout(location = 4) out vec3 te_tangent;
layout(location = 5) out vec3 te_bitangent;
layout(location = 6) out float te_dispH;

layout(set = 0, binding = 0, std140) uniform HeroCliffFrame {
    mat4 viewProj;
    vec4 frustumPlanes[6];
    vec4 camPosTime;
    vec4 sunDirEnergy;
    vec4 sunColorHorizon;
    vec4 screenDepthParams;
    vec4 tessDispParams;       // x=maxTess, y=dispAmpM, z=uvWorldScaleM, w=focalPxAt1080DivTargetPx
    vec4 liveAtmoParams;
    vec4 weatherSurfaceParams;
    vec4 skyBounceColor;
    vec4 layerMeans0;
    vec4 layerMeans1;
    vec4 layerMeans2;
    vec4 layerMeans6;
    vec4 layerWorldScales;
} u_frame;

layout(set = 0, binding = 4) uniform sampler2DArray u_pbrOrmhArr;

float evalRockHeight(vec2 uvWorld, vec2 pbrUv, float strataWarp) {
    float hRock = textureLod(u_pbrOrmhArr, vec3(pbrUv, 0.0), 0.0).a;
    // Irregular multi-octave bedding modulation (avoids periodic 4.2m horizontal stripes)
    float strata = sin(uvWorld.y * 0.72 + strataWarp * 2.4) * 0.35
                 + sin(uvWorld.y * 1.95 - strataWarp * 1.7) * 0.15 + 0.5;
    return mix(hRock, clamp(strata, 0.0, 1.0), 0.14);
}

void main() {
    vec3 b = gl_TessCoord;
    vec3 basePos = tc_pos[0] * b.x + tc_pos[1] * b.y + tc_pos[2] * b.z;
    vec3 baseN = tc_normal[0] * b.x + tc_normal[1] * b.y + tc_normal[2] * b.z;
    float nLen2 = dot(baseN, baseN);
    vec3 N = (nLen2 > 1e-12) ? (baseN * inversesqrt(nLen2)) : vec3(0.0, 1.0, 0.0);

    vec2 uv = tc_uv[0] * b.x + tc_uv[1] * b.y + tc_uv[2] * b.z;
    vec4 mask = tc_mask[0] * b.x + tc_mask[1] * b.y + tc_mask[2] * b.z;

    // Exact (T, B) tangent frame from triangle UV Jacobian with Soul cut-75a determinant & Gram-Schmidt guards
    vec3 dp1 = tc_pos[1] - tc_pos[0];
    vec3 dp2 = tc_pos[2] - tc_pos[0];
    vec2 duv1 = tc_uv[1] - tc_uv[0];
    vec2 duv2 = tc_uv[2] - tc_uv[0];
    float det = duv1.x * duv2.y - duv1.y * duv2.x;

    vec3 T;
    vec3 B;
    if (abs(det) >= 1e-6) {
        float invDet = 1.0 / det;
        vec3 tRaw = (dp1 * duv2.y - dp2 * duv1.y) * invDet;
        vec3 bRaw = (dp2 * duv1.x - dp1 * duv2.x) * invDet;

        vec3 tOrtho = tRaw - N * dot(tRaw, N);
        float tLen2 = dot(tOrtho, tOrtho);
        if (tLen2 > 1e-8) {
            T = tOrtho * inversesqrt(tLen2);
            vec3 bOrtho = bRaw - N * dot(bRaw, N) - T * dot(bRaw, T);
            float bLen2 = dot(bOrtho, bOrtho);
            if (bLen2 > 1e-8) {
                B = bOrtho * inversesqrt(bLen2);
            } else {
                vec3 bCross = cross(N, T);
                float bcLen2 = dot(bCross, bCross);
                B = (bcLen2 > 1e-8) ? (bCross * inversesqrt(bcLen2)) : vec3(0.0, 1.0, 0.0);
                if (dot(B, bRaw) < 0.0) {
                    B = -B;
                }
            }
        } else {
            vec3 ref = (abs(N.y) < 0.9) ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
            T = normalize(cross(ref, N));
            B = normalize(cross(N, T));
        }
    } else {
        vec3 ref = (abs(N.y) < 0.9) ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
        T = normalize(cross(ref, N));
        B = normalize(cross(N, T));
    }

    float uvScale = max(0.5, u_frame.tessDispParams.z);
    vec2 pbrUv = uv / uvScale;
    float camDist = length(basePos - u_frame.camPosTime.xyz);
    float distFade = 1.0 - smoothstep(320.0, 450.0, camDist);
    float dispAmp = u_frame.tessDispParams.y;
    float dispMask = clamp(mask.b, 0.0, 1.0) * distFade;

    float strataWarp = sin(basePos.x * 0.11 + basePos.z * 0.09 + basePos.y * 0.05) * 0.65
                     + sin(basePos.x * 0.27 - basePos.z * 0.23) * 0.35;
    float hMix = 0.5;
    vec3 displacedPos = basePos;
    vec3 finalN = N;

    if (dispMask > 0.002) {
        hMix = evalRockHeight(uv, pbrUv, strataWarp);
        float disp = (hMix - 0.5) * dispAmp * dispMask;
        displacedPos = basePos + N * disp;

        // Displaced finite-difference normal perturbation in TES tangent space so silhouette & surface lighting match
        float epsM = 0.12;
        float epsUv = epsM / uvScale;
        float hmU1 = evalRockHeight(uv + vec2(epsM, 0.0), pbrUv + vec2(epsUv, 0.0), strataWarp);
        float hmU0 = evalRockHeight(uv - vec2(epsM, 0.0), pbrUv - vec2(epsUv, 0.0), strataWarp);
        float hmV1 = evalRockHeight(uv + vec2(0.0, epsM), pbrUv + vec2(0.0, epsUv), strataWarp);
        float hmV0 = evalRockHeight(uv - vec2(0.0, epsM), pbrUv - vec2(0.0, epsUv), strataWarp);

        float dhdu = clamp((hmU1 - hmU0) * dispAmp * dispMask / (2.0 * epsM), -1.6, 1.6);
        float dhdv = clamp((hmV1 - hmV0) * dispAmp * dispMask / (2.0 * epsM), -1.6, 1.6);
        vec3 nPert = N - T * dhdu - B * dhdv;
        float npLen2 = dot(nPert, nPert);
        if (npLen2 > 1e-12) {
            finalN = nPert * inversesqrt(npLen2);
        }
    }

    te_worldPos = displacedPos;
    te_worldNormal = finalN;
    te_uv = uv;
    te_mask = mask;
    te_tangent = T;
    te_bitangent = B;
    te_dispH = hMix;
    gl_Position = u_frame.viewProj * vec4(displacedPos, 1.0);
}
