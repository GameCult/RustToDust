shader_type spatial;
render_mode unshaded, cull_disabled, blend_add, depth_draw_never;

uniform sampler2D depth_tex : hint_depth_texture, filter_nearest;

varying flat vec4 v_color;
varying flat vec4 v_inst;
varying vec2 v_uv;
varying float v_axial;
varying float v_edgeFade;

float hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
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
	v_axial = clamp(UV.y, 0.0, 1.0);

	float ageNorm = clamp(INSTANCE_CUSTOM.x, 0.0, 1.0);
	float seed = INSTANCE_CUSTOM.y;
	float isBackblast = step(2.0, seed);

	// Fast gas expansion across petal lifetime (zero negative-base pow)
	float radialExpand = 1.0 + ageNorm * mix(0.55, 0.95, isBackblast);
	float axialExpand = mix(0.75, 1.28, 1.0 - pow(max(1.0 - ageNorm, 0.0), 2.5));
	float angle = UV.x * 6.2831853;
	float flutter = 0.88 + 0.12 * sin(angle * 5.0 + seed * 11.3 + v_axial * 7.0 - ageNorm * 9.0);

	VERTEX.xy *= radialExpand * flutter;
	VERTEX.z *= axialExpand;

	float lenN = dot(NORMAL, NORMAL);
	vec3 nrm = lenN > 1e-6 ? NORMAL * inversesqrt(lenN) : vec3(0.0, 1.0, 0.0);
	vec3 wNrm = mat3(MODEL_MATRIX) * nrm;
	float wNrmLen2 = dot(wNrm, wNrm);
	wNrm = wNrmLen2 > 1e-6 ? wNrm * inversesqrt(wNrmLen2) : vec3(0.0, 1.0, 0.0);
	vec3 wPos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	vec3 toCam = CAMERA_POSITION_WORLD - wPos;
	float tcLen2 = dot(toCam, toCam);
	vec3 viewDir = tcLen2 > 1e-6 ? toCam * inversesqrt(tcLen2) : vec3(0.0, 0.0, 1.0);
	// Soft grazing edge fade keeps 3D cones crisp without hard ribbon silhouettes
	v_edgeFade = pow(clamp(abs(dot(wNrm, viewDir)), 0.0, 1.0), 0.55);
}

void fragment() {
	float ageNorm = clamp(v_inst.x, 0.0, 1.0);
	float seed = v_inst.y;
	float intensity = max(v_inst.z, 0.0);
	float tempBias = clamp(v_inst.w, 0.0, 1.0);
	float baseAlpha = clamp(v_color.a, 0.0, 1.0);

	if (intensity <= 0.002 || baseAlpha <= 0.002 || ageNorm >= 0.999) {
		discard;
	}

	// Soft depth fade so petals never slice sharply against barrels or armor plates
	float rawDepth = texture(depth_tex, SCREEN_UV).r;
	float sceneDist = 1e6;
	if (rawDepth > 0.0) {
		vec4 viewPos = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, rawDepth, 1.0);
		if (abs(viewPos.w) > 1e-5) {
			sceneDist = length(viewPos.xyz / viewPos.w);
		}
	}
	float fragDist = length(VERTEX);
	float depthFade = clamp((sceneDist - fragDist) * 1.85, 0.0, 1.0);

	float v = v_axial;
	float angle = v_uv.x * 6.2831853;
	vec2 az = vec2(cos(angle), sin(angle));

	float flow = ageNorm * 3.8 + TIME * 4.5 + seed * 6.2831853;
	float n1 = vnoise2(az * 2.8 + vec2(v * 4.6 - flow, seed * 3.7));
	float n2 = vnoise2(az * 5.8 + vec2(v * 9.5 - flow * 1.55, seed * 9.1));
	float turb = n1 * 0.62 + n2 * 0.38;

	// Axial flame flutes give strong 3D volumetric gas-jet structure
	float flutes = 0.68 + 0.32 * sin(angle * 4.0 + n1 * 2.4 + seed * 5.2);

	// 2-stage slow-mo flash envelope:
	//   Stage 1 (0.00..0.32): crisp white-hot core spike right out of the bore
	//   Stage 2 (0.12..1.00): turbulent eroding amber/ionized crown
	float stage1Env = exp(-ageNorm * 5.8) * (1.0 - smoothstep(0.28, 0.58, v));
	float stage2Env = smoothstep(0.0, 0.14, ageNorm + 0.06) * pow(max(1.0 - ageNorm, 0.0), 1.65);

	float tipErode = 1.0 - smoothstep(max(0.05, 0.92 - ageNorm * 0.72), 1.0, v + (turb - 0.5) * 0.48);
	float baseFade = smoothstep(0.0, 0.07, v);
	float noiseCut = smoothstep(mix(0.05, 0.48, ageNorm), mix(0.32, 0.86, ageNorm), turb + (1.0 - v) * 0.46);

	float coreSpike = stage1Env * baseFade * (0.45 + 0.55 * pow(max(1.0 - v, 0.0), 1.8));
	float gasCrown = stage2Env * baseFade * tipErode * noiseCut * flutes;

	float edgeSoft = mix(0.38, 1.0, v_edgeFade);

	// Blackbody core-to-tip temperature shift:
	//   tempBias=0 -> ballistic white-yellow -> amber-orange -> crimson crown
	//   tempBias=1 -> rail/plasma ionized white -> electric cyan -> deep blue crown
	vec3 hotBallistic = vec3(4.2, 3.6, 2.2);
	vec3 hotPlasma = vec3(2.8, 3.9, 4.6);
	vec3 hotCore = mix(hotBallistic, hotPlasma, tempBias);
	vec3 crownCool = mix(max(v_color.rgb, vec3(0.0)), vec3(0.95, 0.22, 0.04) * (1.0 - tempBias) + vec3(0.10, 0.42, 0.95) * tempBias, clamp(v * 0.78 + ageNorm * 0.45, 0.0, 1.0));

	vec3 rgb = (hotCore * coreSpike * 1.45 + crownCool * gasCrown * 1.15) * intensity * edgeSoft * depthFade;
	float alpha = clamp((coreSpike + gasCrown) * baseAlpha * edgeSoft * depthFade, 0.0, 1.0);
	if (alpha < 0.005) {
		discard;
	}

	ALBEDO = rgb;
	ALPHA = alpha;
}
