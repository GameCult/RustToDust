shader_type spatial;
render_mode cull_back, depth_draw_opaque;

// Single-pass PBR shader for lazy 2x2 m FortressStone breach primitives:
// Moellon_0..5, Boutisse_0..1, and Blocage_0..3.
// INSTANCE_CUSTOM:
//   x = blast soot (0..1)
//   y = role selector (0.0 = Moellon/Boutisse/constructive member, 1.0 = Blocage rubble core)
//   z = blockSeed (0..1)
//   w = materialTintClass (0.00 = Valere FortressStone, 0.25 = OldTown Heritage Limestone/Sandstone/Crepis,
//                          0.50 = Concrete Slab/Lintel, 0.75 = Timber Shutter, 1.00 = Shattered Window Glass)

uniform sampler2D valere_albedo_tex : source_color, filter_linear_mipmap, repeat_enable;
uniform sampler2D valere_normal_tex : hint_normal, filter_linear_mipmap, repeat_enable;
uniform sampler2D valere_orm_tex : filter_linear_mipmap, repeat_enable;
uniform sampler2D blocage_albedo_tex : source_color, filter_linear_mipmap, repeat_enable;
uniform sampler2D blocage_normal_tex : hint_normal, filter_linear_mipmap, repeat_enable;
uniform sampler2D blocage_orm_tex : filter_linear_mipmap, repeat_enable;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec4 v_color;
varying vec4 v_custom;

float hash31(vec3 p) {
	p = fract(p * vec3(0.1031, 0.1030, 0.0973));
	p += dot(p, p.yxz + 33.33);
	return fract((p.x + p.y) * p.z);
}

float noise3d(vec3 p) {
	vec3 i = floor(p);
	vec3 f = fract(p);
	vec3 u = f * f * (3.0 - 2.0 * f);
	float n000 = hash31(i + vec3(0.0, 0.0, 0.0));
	float n100 = hash31(i + vec3(1.0, 0.0, 0.0));
	float n010 = hash31(i + vec3(0.0, 1.0, 0.0));
	float n110 = hash31(i + vec3(1.0, 1.0, 0.0));
	float n001 = hash31(i + vec3(0.0, 0.0, 1.0));
	float n101 = hash31(i + vec3(1.0, 0.0, 1.0));
	float n011 = hash31(i + vec3(0.0, 1.0, 1.0));
	float n111 = hash31(i + vec3(1.0, 1.0, 1.0));
	float nx00 = mix(n000, n100, u.x);
	float nx10 = mix(n010, n110, u.x);
	float nx01 = mix(n001, n101, u.x);
	float nx11 = mix(n011, n111, u.x);
	return mix(mix(nx00, nx10, u.y), mix(nx01, nx11, u.y), u.z);
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_color = COLOR;
	v_custom = INSTANCE_CUSTOM;
}

void fragment() {
	vec3 wn = normalize(v_world_normal);
	vec3 aw = abs(wn);
	vec3 tri_w = pow(max(aw, vec3(1e-4)), vec3(4.0));
	tri_w /= max(1e-4, tri_w.x + tri_w.y + tri_w.z);

	vec3 wp = v_world_pos;
	vec2 uv_x = wp.zy * 0.95;
	vec2 uv_y = wp.xz * 0.95;
	vec2 uv_z = wp.xy * 0.95;

	vec3 b_alb = texture(blocage_albedo_tex, uv_x).rgb * tri_w.x
		+ texture(blocage_albedo_tex, uv_y).rgb * tri_w.y
		+ texture(blocage_albedo_tex, uv_z).rgb * tri_w.z;
	vec3 b_orm = texture(blocage_orm_tex, uv_x).rgb * tri_w.x
		+ texture(blocage_orm_tex, uv_y).rgb * tri_w.y
		+ texture(blocage_orm_tex, uv_z).rgb * tri_w.z;

	float vert_ao = clamp(v_color.g, 0.25, 1.0);
	float soot = clamp(v_custom.x, 0.0, 1.0);
	bool is_blocage = v_custom.y >= 0.5;
	float block_seed = clamp(v_custom.z, 0.0, 1.0);
	float mat_class = clamp(v_custom.w, 0.0, 1.0);

	vec3 albedo;
	float rough;
	float metal;
	float spec_out = 0.42;

	if (mat_class >= 0.87) {
		// Shattered window glass panes (dark glazed reflection + fine edge fractures)
		float shard_n = noise3d(wp * 8.5);
		albedo = mix(vec3(0.024, 0.038, 0.058), vec3(0.18, 0.22, 0.26), smoothstep(0.62, 0.90, shard_n) * 0.45);
		rough = mix(0.12, 0.45, soot);
		metal = 0.12;
		spec_out = 0.88;
	} else if (mat_class >= 0.62) {
		// OldTown painted timber shutters (Valais pine slats)
		float slat = 0.5 + 0.5 * sin(wp.y * 85.0);
		vec3 wood_col = mix(vec3(0.10, 0.22, 0.13), vec3(0.24, 0.16, 0.10), step(0.55, block_seed));
		albedo = wood_col * mix(0.78, 1.12, slat) * mix(0.86, 1.04, vert_ao);
		rough = 0.80;
		metal = 0.01;
	} else if (mat_class >= 0.37) {
		// Concrete floor slab chunks / reinforced lintels
		float agg = noise3d(wp * 11.0);
		albedo = mix(vec3(0.32, 0.31, 0.30), vec3(0.46, 0.45, 0.43), agg) * mix(0.80, 1.04, vert_ao);
		rough = clamp(0.86 + (agg - 0.5) * 0.10, 0.78, 0.95);
		metal = 0.03;
	} else if (is_blocage) {
		// Exposed 0.68 m blocage rubble core: angular quarry spalls in pale lime mortar matrix
		vec3 lime_grout = vec3(0.220, 0.202, 0.174);
		float grout_mask = smoothstep(0.86, 0.68, vert_ao);
		albedo = mix(b_alb, lime_grout, grout_mask * 0.55) * mix(0.76, 1.04, vert_ao);
		rough = clamp(mix(b_orm.g, 0.96, grout_mask * 0.6), 0.80, 0.98);
		metal = 0.01;
	} else if (mat_class >= 0.12) {
		// OldTown Heritage Limestone / Sandstone / Crepis masonry (warm ochre/buff lime plaster + stone quoins)
		float grain_lo = noise3d(wp * 4.2);
		float grain_hi = noise3d(wp * 16.0);
		vec3 sandstone = mix(vec3(0.38, 0.33, 0.26), vec3(0.54, 0.46, 0.35), fract(block_seed * 5.71));
		albedo = sandstone * mix(0.88, 1.12, grain_lo * 0.6 + grain_hi * 0.4) * mix(0.82, 1.04, vert_ao);
		rough = clamp(0.85 + (grain_hi - 0.5) * 0.10, 0.76, 0.95);
		metal = 0.01;
	} else {
		// Valais schist/limestone: match dressed wall face 1:1 to valere_albedo_tex while fractured bed/sides blend into quarry limestone
		vec3 cool_schist = vec3(0.114, 0.116, 0.120);
		vec3 neutral_lime = vec3(0.142, 0.132, 0.116);
		vec3 warm_buff = vec3(0.168, 0.150, 0.124);
		float hue_pick = fract(block_seed * 7.13);
		vec3 block_base = (hue_pick < 0.50)
			? mix(cool_schist, neutral_lime, hue_pick / 0.50)
			: mix(neutral_lime, warm_buff, (hue_pick - 0.50) / 0.50);
		if (fract(block_seed * 19.37) > 0.84) {
			block_base *= mix(0.82, 0.90, fract(block_seed * 31.7));
		}

		float grain_lo = noise3d(wp * 4.5);
		float grain_hi = noise3d(wp * 18.0);
		float mineral_var = mix(0.90, 1.12, grain_lo * 0.6 + grain_hi * 0.4);
		float rel_detail = dot(b_alb, vec3(0.3333)) / 0.145;
		vec3 quarry_alb = block_base * mineral_var * clamp(mix(0.92, 1.10, rel_detail), 0.85, 1.15);
		quarry_alb *= mix(0.84, 1.04, vert_ao);
		float quarry_rough = clamp(0.84 + (grain_hi - 0.5) * 0.10, 0.78, 0.93);

		float dress_w = smoothstep(0.45, 0.12, abs(wn.y));
		vec3 val_tu = (abs(wn.y) > 0.85) ? vec3(1.0, 0.0, 0.0) : normalize(cross(vec3(0.0, 1.0, 0.0), wn));
		val_tu = normalize(val_tu - wn * dot(val_tu, wn));
		vec3 val_tv = normalize(cross(wn, val_tu));
		vec2 val_uv = vec2(dot(wp, val_tu), -dot(wp, val_tv)) * 0.5;
		vec3 dressed_alb = texture(valere_albedo_tex, val_uv).rgb;
		vec3 dressed_orm = texture(valere_orm_tex, val_uv).rgb;
		float dressed_rough = clamp(dressed_orm.g, 0.72, 0.96);

		albedo = mix(quarry_alb, dressed_alb, dress_w);
		rough = mix(quarry_rough, dressed_rough, dress_w);
		metal = mix(0.02, clamp(dressed_orm.b, 0.0, 0.04), dress_w);
	}

	// Triplanar micro-normal perturbation within 65 m
	float cam_d2 = dot(wp - CAMERA_POSITION_WORLD, wp - CAMERA_POSITION_WORLD);
	if (cam_d2 <= 4225.0) {
		float n_fade = 1.0 - smoothstep(35.0, 65.0, sqrt(cam_d2));
		vec3 nx_ts = texture(blocage_normal_tex, uv_x).xyz * 2.0 - 1.0;
		vec3 ny_ts = texture(blocage_normal_tex, uv_y).xyz * 2.0 - 1.0;
		vec3 nz_ts = texture(blocage_normal_tex, uv_z).xyz * 2.0 - 1.0;
		vec3 n_wx = vec3(wn.x, nx_ts.y, nx_ts.x);
		vec3 n_wy = vec3(ny_ts.x, wn.y, ny_ts.y);
		vec3 n_wz = vec3(nz_ts.x, nz_ts.y, wn.z);
		vec3 tri_n = normalize(n_wx * tri_w.x + n_wy * tri_w.y + n_wz * tri_w.z);
		float n_str = is_blocage ? 0.85 : (0.18 * (1.0 - smoothstep(0.45, 0.12, abs(wn.y))));
		vec3 p_wn = normalize(mix(wn, tri_n, n_fade * n_str));
		NORMAL = normalize((VIEW_MATRIX * vec4(p_wn, 0.0)).xyz);
	}

	// Subtle blast soot only near broken rims
	if (soot > 0.005) {
		float soot_n = noise3d(wp * 5.2);
		float s_mask = clamp(soot * mix(0.50, 0.90, soot_n), 0.0, 0.45);
		albedo = mix(albedo, vec3(0.032, 0.028, 0.024), s_mask);
		rough = mix(rough, 0.95, s_mask);
		metal *= (1.0 - s_mask);
	}

	ALBEDO = albedo;
	METALLIC = clamp(metal, 0.0, 0.25);
	ROUGHNESS = clamp(rough, 0.10, 0.98);
	SPECULAR = spec_out;
	float dressed_face = (is_blocage || mat_class >= 0.12) ? 0.0 : smoothstep(0.45, 0.12, abs(wn.y));
	AO = mix(clamp(vert_ao * (is_blocage ? b_orm.r : 1.0), 0.25, 1.0), 1.0, dressed_face * 0.90);
	AO_LIGHT_AFFECT = mix(0.65, 0.20, dressed_face);
}
