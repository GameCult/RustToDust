#version 450

layout(location = 0) in vec3 v_worldPos;
layout(location = 1) in vec3 v_worldNormal;
layout(location = 2) flat in int v_palId;
layout(location = 3) in float v_edgeAo;
layout(location = 4) flat in vec3 v_roofOrthoLin;
layout(location = 5) flat in int v_hasRoofOrtho;
layout(location = 6) flat in float v_dmg;

layout(location = 0) out vec4 out_color;

layout(set = 0, binding = 0, std140) uniform RcgaDisoccFrameUbo {
    mat4 viewProj;
    vec4 camPosKitFade;
    vec4 boundsMinHasTb;
    vec4 boundsSizeHasBb;
    vec4 sunDirEnergy;
    vec4 sunColorHorizon;
    vec4 liveAtmoParams;
} u_frame;

layout(set = 0, binding = 6) uniform sampler2D u_skyviewLut;

vec3 getPaletteAlbedo(int pal) {
    if (pal == 0) return vec3(0.0516, 0.0433, 0.0358);
    if (pal == 1) return vec3(0.1332, 0.1056, 0.0760);
    if (pal == 2) return vec3(0.5954, 0.3876, 0.1812);
    if (pal == 3) return vec3(0.7361, 0.6462, 0.5310);
    if (pal == 4) return vec3(0.4250, 0.1620, 0.0920);
    if (pal == 5) return vec3(0.3132, 0.3746, 0.2793);
    if (pal == 6) return vec3(0.6637, 0.5310, 0.3250);
    if (pal == 7) return vec3(0.3746, 0.3494, 0.3132);
    if (pal == 8) return vec3(0.1812, 0.1812, 0.1899);
    if (pal == 9) return vec3(0.1899, 0.2082, 0.2373);
    if (pal == 10) return vec3(0.2684, 0.2273, 0.1726);
    if (pal == 11) return vec3(0.0120, 0.0190, 0.0300);
    if (pal == 12) return vec3(0.0078, 0.0474, 0.0132);
    if (pal == 13) return vec3(0.2578, 0.0112, 0.0078);
    if (pal == 14) return vec3(0.0561, 0.0230, 0.0078);
    if (pal == 15) return vec3(0.1650, 0.0440, 0.0200);
    if (pal == 16) return vec3(0.0433, 0.0561, 0.0707);
    if (pal == 17) return vec3(0.0820, 0.0880, 0.0960);
    if (pal == 18) return vec3(0.5468, 0.5004, 0.4281);
    if (pal == 19) return vec3(0.0395, 0.0300, 0.0242);
    if (pal == 20) return vec3(0.2961, 0.3304, 0.3813);
    if (pal == 21) return vec3(0.5500, 0.6200, 0.7000);
    if (pal == 22) return vec3(0.0242, 0.1470, 0.0176);
    if (pal == 23) return vec3(0.5395, 0.5711, 0.6038);
    if (pal == 24) return vec3(0.0369, 0.0395, 0.0467);
    if (pal == 25) return vec3(0.2450, 0.2180, 0.1780);
    if (pal == 26) return vec3(0.4233, 0.3050, 0.1779);
    if (pal == 27) return vec3(0.9131, 0.5395, 0.0176);
    if (pal == 28) return vec3(0.0150, 0.0250, 0.0550);
    return vec3(0.5468, 0.5004, 0.4281);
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

void main() {
    float nLen2 = dot(v_worldNormal, v_worldNormal);
    vec3 N = (nLen2 > 1e-12) ? (v_worldNormal * inversesqrt(nLen2)) : vec3(0.0, 1.0, 0.0);

    vec3 albedo = getPaletteAlbedo(v_palId);
    if (v_hasRoofOrtho != 0 && N.y > 0.25) {
        albedo = mix(albedo, v_roofOrthoLin, 0.72);
    }
    if (v_dmg > 0.01) {
        albedo = mix(albedo, vec3(0.045, 0.040, 0.036), clamp(v_dmg, 0.0, 1.0) * 0.55);
    }

    vec3 sunDir = normalize(u_frame.sunDirEnergy.xyz);
    float sunEnergy = max(0.0, u_frame.sunDirEnergy.w);
    vec3 sunColor = max(u_frame.sunColorHorizon.rgb, vec3(0.0));
    float horizonElev = u_frame.sunColorHorizon.w;
    float skyExposure = max(0.05, u_frame.liveAtmoParams.x);
    float nightFactor = clamp(u_frame.liveAtmoParams.y, 0.0, 1.0);

    float ndotl = max(dot(N, sunDir), 0.0);
    vec3 directSun = sunColor * sunEnergy * ndotl;

    vec3 skyZenith = textureLod(u_skyviewLut, vec2(0.0, 127.5 / 128.0), 0.0).rgb * skyExposure;
    vec3 iblDir = normalize(mix(N, vec3(0.0, 1.0, 0.0), 0.45));
    vec3 skyDir = sampleSkyViewIbl(iblDir, sunDir, horizonElev) * skyExposure;
    vec3 skyIbl = mix(skyZenith, skyDir, 0.60) * 0.55;

    float groundBounceW = clamp(0.55 - 0.45 * N.y, 0.0, 0.75);
    vec3 groundBounce = vec3(0.11, 0.125, 0.145) * skyExposure * (1.0 - 0.80 * nightFactor) * groundBounceW;
    skyIbl += groundBounce + vec3(0.075, 0.115, 0.165) * nightFactor;

    float ao = mix(0.45, 1.0, clamp(v_edgeAo, 0.0, 1.0));
    vec3 radiance = albedo * (directSun * mix(0.75, 1.0, ao) + skyIbl * ao);
    out_color = vec4(max(radiance, vec3(0.0)), 1.0);
}
