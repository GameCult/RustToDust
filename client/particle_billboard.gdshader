shader_type spatial;
render_mode unshaded, cull_disabled, blend_mix, depth_draw_never;

// OpenGL 3.3 (gl_compatibility) single-draw-call billboard particle shader for MultiMeshInstance3D.
// Zero texture binds; packs shape mode, normalized age, HDR emissive, and 2D rotation into INSTANCE_CUSTOM,
// and RGB tint + alpha fade into COLOR.
//
// INSTANCE_CUSTOM layout:
//   x = mode     (0.0 = soft wisp dust/smoke, 1.0 = 4-point HDR muzzle starburst, 2.0 = spark/ember streak, 3.0 = steam/fireball puff)
//   y = age_norm (0.0..1.0)
//   z = emissive (0.0..4.0+ HDR multiplier)
//   w = rot_rad  (2D billboard roll angle in radians)

varying vec4 v_color;
varying vec4 v_custom;

float hash21(vec2 p) {
	p = fract(p * vec2(127.1, 311.7));
	p += dot(p, p + 34.43);
	return fract(p.x * p.y);
}

float soft_noise(vec2 p) {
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
	v_custom = INSTANCE_CUSTOM;

	float rot = INSTANCE_CUSTOM.w;
	float c = cos(rot);
	float s = sin(rot);
	VERTEX.xy = vec2(VERTEX.x * c - VERTEX.y * s, VERTEX.x * s + VERTEX.y * c);

	vec3 world_pos = MODEL_MATRIX[3].xyz;
	float sx = length(MODEL_MATRIX[0].xyz);
	float sy = length(MODEL_MATRIX[1].xyz);

	MODELVIEW_MATRIX = VIEW_MATRIX * mat4(
		vec4(INV_VIEW_MATRIX[0].xyz * sx, 0.0),
		vec4(INV_VIEW_MATRIX[1].xyz * sy, 0.0),
		vec4(INV_VIEW_MATRIX[2].xyz, 0.0),
		vec4(world_pos, 1.0)
	);
}

void fragment() {
	vec2 centered = UV * 2.0 - vec2(1.0);
	float r = length(centered);
	if (r > 1.0) {
		discard;
	}

	float mode = floor(v_custom.x + 0.5);
	float age_norm = clamp(v_custom.y, 0.0, 1.0);
	float emissive = max(v_custom.z, 0.0);

	float shape_alpha = 0.0;
	float core_mask = 0.0;

	if (mode < 0.5) {
		// Mode 0: Soft wisp dust / smoke plume
		float wisp = soft_noise(centered * 2.4 + vec2(v_custom.w * 1.7, age_norm * 1.5));
		float radial = smoothstep(1.0, 0.14, r + (wisp - 0.5) * 0.34);
		shape_alpha = radial * (0.72 + 0.28 * wisp);
		core_mask = smoothstep(0.65, 0.0, r) * 0.4;
	} else if (mode < 1.5) {
		// Mode 1: Crisp 4-point HDR muzzle starburst
		float ax = abs(centered.x);
		float ay = abs(centered.y);
		float cross_x = exp(-ay * 10.5) * smoothstep(1.0, 0.08, ax);
		float cross_y = exp(-ax * 10.5) * smoothstep(1.0, 0.08, ay);
		float core = smoothstep(0.58, 0.0, r);
		float flash = max(core, max(cross_x, cross_y) * 0.92);
		shape_alpha = clamp(flash, 0.0, 1.0);
		core_mask = clamp(core * 1.35 + (cross_x + cross_y) * 0.55, 0.0, 1.5);
	} else if (mode < 2.5) {
		// Mode 2: Elongated spark / hot shrapnel streak
		vec2 stretched = vec2(centered.x * 1.0, centered.y * 2.6);
		float sr = length(stretched);
		float streak = smoothstep(1.0, 0.05, sr);
		shape_alpha = streak * streak;
		core_mask = smoothstep(0.75, 0.0, sr);
	} else {
		// Mode 3: Steam / fireball / thermal puff
		float billow = soft_noise(centered * 3.1 - vec2(age_norm * 1.9, v_custom.w));
		float radial = smoothstep(1.0, 0.08, r + (billow - 0.5) * 0.26);
		float hot_core = smoothstep(0.62, 0.0, r);
		shape_alpha = radial;
		core_mask = hot_core * (1.0 - age_norm * 0.55);
	}

	float alpha = clamp(shape_alpha * v_color.a, 0.0, 1.0);
	if (alpha < 0.005) {
		discard;
	}

	vec3 rgb = max(v_color.rgb, vec3(0.0)) * (1.0 + emissive * core_mask);
	ALBEDO = rgb;
	ALPHA = alpha;
}
