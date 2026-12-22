#version 450

layout(vertices = 3) out;

layout(location = 0) in vec3 v_pos[];
layout(location = 1) in vec3 v_normal[];
layout(location = 2) in vec2 v_uv[];
layout(location = 3) in vec4 v_mask[];

layout(location = 0) out vec3 tc_pos[];
layout(location = 1) out vec3 tc_normal[];
layout(location = 2) out vec2 tc_uv[];
layout(location = 3) out vec4 tc_mask[];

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

float computeEdgeTess(vec3 a, vec3 b) {
    vec3 mid = (a + b) * 0.5;
    float edgeLen = length(a - b);
    float dist = max(1.0, length(mid - u_frame.camPosTime.xyz));
    if (dist >= 460.0) {
        return 1.0;
    }
    vec4 clipMid = u_frame.viewProj * vec4(mid, 1.0);
    float w = max(1.0, abs(clipMid.w));
    float tessWanted = (edgeLen * u_frame.tessDispParams.w) / w;
    float fade = 1.0 - smoothstep(320.0, 450.0, dist);
    float tess = mix(1.0, tessWanted, fade);
    return clamp(tess, 1.0, max(1.0, u_frame.tessDispParams.x));
}

void main() {
    tc_pos[gl_InvocationID] = v_pos[gl_InvocationID];
    tc_normal[gl_InvocationID] = v_normal[gl_InvocationID];
    tc_uv[gl_InvocationID] = v_uv[gl_InvocationID];
    tc_mask[gl_InvocationID] = v_mask[gl_InvocationID];

    if (gl_InvocationID == 0) {
        vec3 p0 = v_pos[0];
        vec3 p1 = v_pos[1];
        vec3 p2 = v_pos[2];

        vec3 center = (p0 + p1 + p2) * (1.0 / 3.0);
        float maxDist = length(p0 - center);
        maxDist = max(maxDist, length(p1 - center));
        maxDist = max(maxDist, length(p2 - center));
        float sphereR = maxDist + 0.50;

        bool culled = false;
        for (int i = 0; i < 6; ++i) {
            if (dot(u_frame.frustumPlanes[i].xyz, center) + u_frame.frustumPlanes[i].w < -sphereR) {
                culled = true;
                break;
            }
        }

        if (!culled) {
            vec3 faceRaw = cross(p1 - p0, p2 - p0);
            float faceLen2 = dot(faceRaw, faceRaw);
            if (faceLen2 > 1e-12) {
                vec3 faceN = faceRaw * inversesqrt(faceLen2);
                vec3 toCam = u_frame.camPosTime.xyz - center;
                float camLen2 = dot(toCam, toCam);
                if (camLen2 > 1e-8) {
                    float invCam = inversesqrt(camLen2);
                    if (dot(faceN, toCam * invCam) < -0.35) {
                        culled = true;
                    }
                }
            } else {
                culled = true;
            }
        }

        if (culled) {
            gl_TessLevelOuter[0] = 0.0;
            gl_TessLevelOuter[1] = 0.0;
            gl_TessLevelOuter[2] = 0.0;
            gl_TessLevelInner[0] = 0.0;
            return;
        }

        // Edge opposite vertex i: Outer[0]=(1,2), Outer[1]=(2,0), Outer[2]=(0,1).
        // Each edge uses strictly symmetric (a, b) endpoints for 100% crack-free stitching.
        float e0 = computeEdgeTess(p1, p2);
        float e1 = computeEdgeTess(p2, p0);
        float e2 = computeEdgeTess(p0, p1);
        gl_TessLevelOuter[0] = e0;
        gl_TessLevelOuter[1] = e1;
        gl_TessLevelOuter[2] = e2;
        gl_TessLevelInner[0] = clamp((e0 + e1 + e2) * (1.0 / 3.0), 1.0, max(1.0, u_frame.tessDispParams.x));
    }
}
