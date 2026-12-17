shader_type spatial;
render_mode unshaded, cull_disabled, blend_add, depth_draw_never;

uniform sampler2D depth_tex : hint_depth_texture, filter_nearest;

varying vec4 v_inst;
varying vec2 v_uv;
varying vec3 v_local_nrm;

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
	v_inst = INSTANCE_CUSTOM;
	v_uv = UV;
	v_local_nrm = NORMAL;
}

void fragment() {
	float bow_intensity = max(v_inst.r, 0.0);
	float inst_alpha = clamp(v_inst.a, 0.0, 1.0);
	if (bow_intensity <= 0.002 || inst_alpha <= 0.002) {
		discard;
	}

	float phase_seed = v_inst.g;
	float speed_frac = clamp(v_inst.b, 0.0, 1.0);

	// Soft depth fade against terrain/buildings so shock cone never slices harshly.
	float raw_depth = texture(depth_tex, SCREEN_UV).r;
	float scene_dist = 1e6;
	if (raw_depth > 0.0) {
		vec4 view_pos = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, raw_depth, 1.0);
		scene_dist = length(view_pos.xyz / view_pos.w);
	}
	float frag_dist = length(VERTEX);
	float depth_fade = clamp((scene_dist - frag_dist) * 0.85, 0.0, 1.0);

	float v = clamp(v_uv.y, 0.0, 1.0);
	float angle = v_uv.x * 6.2831853;

	// Seamless azimuthal coordinates to eliminate seam at UV.x = 0/1.
	vec2 az = vec2(cos(angle), sin(angle));
	float t_scroll = TIME * (8.5 + speed_frac * 9.5) + phase_seed * 6.2831;
	float striation_a = vnoise2(az * 3.5 + vec2(v * 7.0 - t_scroll, phase_seed * 3.1));
	float striation_b = vnoise2(az * 7.5 + vec2(v * 14.0 - t_scroll * 1.45, phase_seed * 7.7));
	float plasma_flicker = mix(0.68, 1.32, striation_a * 0.6 + striation_b * 0.4);

	// Fresnel grazing boost keeps the hollow Mach cone legible as a thin luminous shell.
	float ndotv = abs(dot(normalize(NORMAL), normalize(VIEW)));
	float fresnel = pow(clamp(1.0 - ndotv, 0.0, 1.0), 1.65);
	float cap_profile = 1.0 - smoothstep(0.08, 0.36, v);
	float wake_fade = 1.0 - smoothstep(0.32, 1.0, v);

	// Leading stagnation shock front (bright white-gold / ionized blue-white lip) + swept Mach skirt.
	float shock_front = exp(-pow((v - 0.14) * 5.2, 2.0)) * 0.65 + cap_profile * 0.85;
	float cone_shell = smoothstep(0.10, 0.34, v) * wake_fade * (0.16 + 0.95 * fresnel);

	vec3 stag_col = mix(vec3(3.4, 2.1, 1.05), vec3(1.8, 2.4, 3.8), (1.0 - smoothstep(0.0, 0.16, v)) * 0.45);
	vec3 mach_col = mix(vec3(3.1, 1.45, 0.32), vec3(1.15, 0.32, 0.08), smoothstep(0.28, 0.95, v));

	vec3 col = stag_col * shock_front + mach_col * cone_shell;
	col *= plasma_flicker * bow_intensity * inst_alpha * depth_fade;

	float out_alpha = clamp((shock_front * 0.85 + cone_shell * 0.75) * plasma_flicker * bow_intensity * inst_alpha * depth_fade, 0.0, 1.0);
	ALBEDO = col;
	ALPHA = out_alpha;
}
