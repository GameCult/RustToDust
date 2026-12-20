shader_type spatial;
render_mode unshaded, cull_disabled, blend_add, depth_draw_never;

uniform sampler2D depth_tex : hint_depth_texture, filter_nearest;

varying flat vec4 v_color;
varying flat vec4 v_inst;
varying vec2 v_uv;
varying vec3 v_worldNrm;
varying vec3 v_worldPos;

float hash21(vec2 p) {
	p = fract(p * vec2(127.1, 311.7));
	p += dot(p, p + 34.53);
	return fract(p.x * p.y);
}

float vnoise2(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	float a = hash21(i);
	float b = hash21(i + vec2(1.0, 0.0));
	float c = hash21(i + vec2(0.0, 1.0));
	float d = hash21(i + vec2(1.0, 1.0));
	return mix(mix(a, b, u.x), mix(c, d, u.x), u.y);
}

void vertex() {
	v_color = COLOR;
	v_inst = INSTANCE_CUSTOM;
	v_uv = UV;

	vec3 n = NORMAL;
	float nLen2 = dot(n, n);
	n = nLen2 > 1e-6 ? n * inversesqrt(nLen2) : vec3(0.0, 1.0, 0.0);
	vec3 wn = mat3(MODEL_MATRIX) * n;
	float wnLen2 = dot(wn, wn);
	v_worldNrm = wnLen2 > 1e-6 ? wn * inversesqrt(wnLen2) : vec3(0.0, 1.0, 0.0);
	v_worldPos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment() {
	float ageNorm = clamp(v_inst.x, 0.0, 1.0);
	float seed = v_inst.y;
	float intensity = max(v_inst.z, 0.0);
	float mode = v_inst.w;
	float baseAlpha = clamp(v_color.a, 0.0, 1.0);

	if (intensity <= 0.002 || baseAlpha <= 0.002 || ageNorm >= 0.999) {
		discard;
	}

	float rawDepth = texture(depth_tex, SCREEN_UV).r;
	float sceneDist = 1e6;
	if (rawDepth > 0.0) {
		vec4 viewPos = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, rawDepth, 1.0);
		if (abs(viewPos.w) > 1e-5) {
			sceneDist = length(viewPos.xyz / viewPos.w);
		}
	}
	float fragDist = length(VERTEX);
	float depthFade = clamp((sceneDist - fragDist) * 1.15, 0.0, 1.0);

	float angle = v_uv.x * 6.2831853;
	vec2 az = vec2(cos(angle), sin(angle));
	float v = clamp(v_uv.y, 0.0, 1.0);

	float wnLen2 = dot(v_worldNrm, v_worldNrm);
	vec3 nrm = wnLen2 > 1e-6 ? v_worldNrm * inversesqrt(wnLen2) : vec3(0.0, 1.0, 0.0);
	vec3 toCam = CAMERA_POSITION_WORLD - v_worldPos;
	float tcLen2 = dot(toCam, toCam);
	vec3 viewDir = tcLen2 > 1e-6 ? toCam * inversesqrt(tcLen2) : vec3(0.0, 0.0, 1.0);
	float ndotv = clamp(abs(dot(nrm, viewDir)), 0.0, 1.0);
	float fresnel = pow(max(1.0 - ndotv, 0.0), 2.35);

	float energy = 0.0;
	vec3 col = max(v_color.rgb, vec3(0.0));

	if (mode < 0.5) {
		// Mode 0: Expanding translucent hemispherical pressure-wave dome
		float n1 = vnoise2(az * 3.6 + vec2(v * 6.0 - ageNorm * 2.8, seed * 7.1));
		float n2 = vnoise2(az * 8.2 + vec2(v * 11.0 - ageNorm * 5.2, seed * 13.7));
		float breakup = mix(0.62, 1.24, n1 * 0.6 + n2 * 0.4);

		float baseSoft = smoothstep(0.0, 0.16, v);
		float innerFlash = exp(-ageNorm * 7.5) * (0.28 + 0.55 * fresnel);
		float shell = (0.08 + 1.08 * fresnel) * pow(max(1.0 - ageNorm, 0.0), 1.35) * breakup;
		// Crisp white-hot leading edge fading to tinted pressure dome
		vec3 whiteEdge = vec3(3.2, 3.3, 3.5);
		col = mix(col, whiteEdge, clamp(fresnel * 0.55 + exp(-ageNorm * 8.0) * 0.55, 0.0, 1.0));
		energy = (innerFlash + shell) * baseSoft;
	} else if (mode < 1.5) {
		// Mode 1: Ground-skimming shock skirt / blast pressure ring / pulsing ordnance halo
		float tScroll = TIME * 2.2 + seed * 6.2831853 + ageNorm * 3.4;
		float n = vnoise2(az * 5.2 + vec2(v * 4.0 - tScroll, seed * 4.3));
		float nFine = vnoise2(az * 11.0 + vec2(v * 8.0 - tScroll * 1.4, seed * 9.7));
		float wave = mix(0.65, 1.30, n * 0.65 + nFine * 0.35);

		// Tapered profile: sharp leading compression lip near v=0.80, soft trailing wake toward v=0.0
		float lipDist = (v - 0.80) * 6.5;
		float leadingLip = exp(-lipDist * lipDist);
		float innerSkirt = smoothstep(0.0, 0.68, v) * (1.0 - smoothstep(0.84, 1.0, v)) * 0.52;
		float lifeFade = pow(max(1.0 - ageNorm, 0.0), 1.25);

		vec3 lipTint = mix(col, vec3(3.5, 3.2, 2.8), leadingLip * 0.48 * max(1.0 - ageNorm, 0.0));
		col = lipTint;
		energy = (leadingLip * 1.18 + innerSkirt * wave) * lifeFade * (0.72 + 0.28 * wave);
	} else {
		// Mode 2: Supersonic toroidal Mach / Wilson condensation ring (GaussRail / gilded_lance)
		float tScroll = TIME * 8.0 + seed * 6.2831853;
		float n = vnoise2(az * 6.5 + vec2(v * 9.0 - tScroll, seed * 5.9));
		float swirl = vnoise2(az * 13.0 + vec2(angle * 0.9 - v * 5.0 - tScroll * 1.2, seed * 2.7));
		float vapor = mix(0.55, 1.35, n * 0.55 + swirl * 0.45);

		float ringDist = (v - 0.58) * 5.4;
		float coreRing = exp(-ringDist * ringDist);
		float outerHalo = smoothstep(0.05, 0.52, v) * (1.0 - smoothstep(0.68, 1.0, v)) * 0.48;
		float lifeFade = pow(max(1.0 - ageNorm, 0.0), 1.10);

		vec3 ionizedCore = mix(col, vec3(3.2, 3.8, 4.4), coreRing * 0.62);
		col = ionizedCore;
		energy = (coreRing * 1.35 + outerHalo) * vapor * lifeFade * (0.55 + 0.45 * fresnel);
	}

	float outAlpha = clamp(energy * baseAlpha * depthFade, 0.0, 1.0);
	if (outAlpha < 0.005) {
		discard;
	}

	ALBEDO = col * energy * intensity * depthFade;
	ALPHA = outAlpha;
}
