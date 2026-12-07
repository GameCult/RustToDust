shader_type spatial;
render_mode cull_back, depth_draw_opaque;

// Single-pass PBR shader for city-wide constructive breach primitives & debris buckets.
// INSTANCE_CUSTOM:
//   x = blast soot (0..1)
//   y = role selector (0.0 = constructive member / outer block, 1.0 = inner blocage / fractured core)
//   z = blockSeed (0..1)
//   w = materialTintClass:
//       0.00          = Valere FortressStone (exclusive valere_* + blocage_*, mat_class < 0.03)
//       0.06 .. 0.312 = Sion facade palette ID 0..28 via 0.06 + pal * 0.009 (PBR Layer 0/1/2 + Layer 3 core)
//       0.35          = Dressed limestone trim/sill/lintel/quoin (PBR Layer 2)
//       0.42          = Backstein brick (PBR Layer 3)
//       0.50          = Reinforced concrete / floor slab (PBR Layer 4)
//       0.58          = Corrugated steel cladding (PBR Layer 5)
//       0.66          = Exposed concrete rebar lattice (oxidized iron + Layer 5 micro-roughness)
//       0.75          = Weathered timber beam / shutter (PBR Layer 9)
//       1.00          = Shattered window glass

uniform sampler2D valere_albedo_tex : source_color, filter_linear_mipmap, repeat_enable;
uniform sampler2D valere_normal_tex : hint_normal, filter_linear_mipmap, repeat_enable;
uniform sampler2D valere_orm_tex : filter_linear_mipmap, repeat_enable;
uniform sampler2D blocage_albedo_tex : source_color, filter_linear_mipmap, repeat_enable;
uniform sampler2D blocage_normal_tex : hint_normal, filter_linear_mipmap, repeat_enable;
uniform sampler2D blocage_orm_tex : filter_linear_mipmap, repeat_enable;

uniform sampler2DArray pbr_albedo_tex : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray pbr_normal_tex : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray pbr_ormh_tex : filter_linear_mipmap_anisotropic, repeat_enable;
uniform vec3 pbr_layer_means[10];
uniform float pbr_layer_scales[10];
uniform float has_pbr_array = 0.0;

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

vec3 get_sion_wall_palette(int pal) {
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
	if (pal == 12) return vec3(0.0078, 0.0474, 0.0132);
	if (pal == 13) return vec3(0.2578, 0.0112, 0.0078);
	if (pal == 14) return vec3(0.0561, 0.0230, 0.0078);
	if (pal == 18) return vec3(0.5468, 0.5004, 0.4281);
	if (pal == 19) return vec3(0.0395, 0.0300, 0.0242);
	if (pal == 20) return vec3(0.2961, 0.3304, 0.3813);
	if (pal == 23) return vec3(0.5395, 0.5711, 0.6038);
	if (pal == 24) return vec3(0.0369, 0.0395, 0.0467);
	if (pal == 25) return vec3(0.1620, 0.1329, 0.0953);
	if (pal == 26) return vec3(0.4233, 0.3050, 0.1779);
	return vec3(0.48, 0.44, 0.38);
}

void tri_sample_pbr_layer(
	int layer,
	vec3 wp,
	vec3 wn,
	vec3 tri_w,
	out vec3 out_alb,
	out vec3 out_wn,
	out vec4 out_ormh
) {
	if (has_pbr_array <= 0.5) {
		out_alb = pbr_layer_means[layer];
		out_wn = wn;
		out_ormh = vec4(1.0, 0.85, 0.42, 0.5);
		return;
	}
	float sc = max(0.25, pbr_layer_scales[layer]);
	float fl = float(layer);
	float sx = wn.x >= 0.0 ? 1.0 : -1.0;
	float sy = wn.y >= 0.0 ? 1.0 : -1.0;
	float sz = wn.z >= 0.0 ? 1.0 : -1.0;

	// Right-handed OpenGL tangent frames (cross(T, B) == N, +ny toward +B = image top -V)
	// matching sion_building_common.gdshaderinc:
	//   X-face: T = (0, 0, -sx), B = (0, 1, 0)
	//   Y-face: T = (1, 0, 0),   B = (0, 0, -sy)
	//   Z-face: T = (sz, 0, 0),  B = (0, 1, 0)
	vec2 uv_x = vec2(-sx * wp.z, -wp.y) / sc;
	vec2 uv_y = vec2(wp.x, sy * wp.z) / sc;
	vec2 uv_z = vec2(sz * wp.x, -wp.y) / sc;

	out_alb = texture(pbr_albedo_tex, vec3(uv_x, fl)).rgb * tri_w.x
		+ texture(pbr_albedo_tex, vec3(uv_y, fl)).rgb * tri_w.y
		+ texture(pbr_albedo_tex, vec3(uv_z, fl)).rgb * tri_w.z;

	out_ormh = texture(pbr_ormh_tex, vec3(uv_x, fl)) * tri_w.x
		+ texture(pbr_ormh_tex, vec3(uv_y, fl)) * tri_w.y
		+ texture(pbr_ormh_tex, vec3(uv_z, fl)) * tri_w.z;

	vec2 nx_rg = texture(pbr_normal_tex, vec3(uv_x, fl)).xy * 2.0 - 1.0;
	vec2 ny_rg = texture(pbr_normal_tex, vec3(uv_y, fl)).xy * 2.0 - 1.0;
	vec2 nz_rg = texture(pbr_normal_tex, vec3(uv_z, fl)).xy * 2.0 - 1.0;
	float nx_z = sqrt(max(0.08, 1.0 - clamp(dot(nx_rg, nx_rg), 0.0, 0.92)));
	float ny_z = sqrt(max(0.08, 1.0 - clamp(dot(ny_rg, ny_rg), 0.0, 0.92)));
	float nz_z = sqrt(max(0.08, 1.0 - clamp(dot(nz_rg, nz_rg), 0.0, 0.92)));

	vec3 tx = vec3(0.0, 0.0, -sx);
	vec3 bx = vec3(0.0, 1.0, 0.0);
	vec3 ty = vec3(1.0, 0.0, 0.0);
	vec3 by = vec3(0.0, 0.0, -sy);
	vec3 tz = vec3(sz, 0.0, 0.0);
	vec3 bz = vec3(0.0, 1.0, 0.0);

	vec3 delta_x = tx * nx_rg.x + bx * nx_rg.y;
	vec3 delta_y = ty * ny_rg.x + by * ny_rg.y;
	vec3 delta_z = tz * nz_rg.x + bz * nz_rg.y;
	float base_z = nx_z * tri_w.x + ny_z * tri_w.y + nz_z * tri_w.z;
	out_wn = normalize(wn * base_z + delta_x * tri_w.x + delta_y * tri_w.y + delta_z * tri_w.z);
}

vec3 anchor_palette_to_pbr(vec3 pal_albedo, vec3 pbr_alb, int layer, float direct_w) {
	vec3 layer_mean = max(pbr_layer_means[layer], vec3(0.035));
	float pbr_lum = dot(pbr_alb, vec3(0.2126, 0.7152, 0.0722));
	float mean_lum = max(0.04, dot(layer_mean, vec3(0.2126, 0.7152, 0.0722)));
	float lum_ratio = clamp(pbr_lum / mean_lum, 0.45, 1.85);
	vec3 rgb_ratio = clamp(pbr_alb / max(layer_mean, vec3(0.06)), vec3(0.70), vec3(1.40));
	vec3 detail_ratio = mix(vec3(lum_ratio), rgb_ratio, 0.25);
	return mix(pal_albedo * detail_ratio, pbr_alb, direct_w);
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
	float vert_ao = clamp(v_color.g, 0.25, 1.0);
	float soot = clamp(v_custom.x, 0.0, 1.0);
	bool is_blocage = v_custom.y >= 0.5;
	float block_seed = clamp(v_custom.z, 0.0, 1.0);
	float mat_class = clamp(v_custom.w, 0.0, 1.0);

	vec3 albedo;
	float rough;
	float metal;
	float spec_out = 0.42;
	float pbr_ao = 1.0;
	vec3 p_wn = wn;
	float normal_str = 0.0;
	bool use_valere_blocage_normal = false;

	if (mat_class >= 0.87) {
		// Shattered window glass panes (dark glazed reflection)
		albedo = mix(vec3(0.020, 0.034, 0.052), vec3(0.11, 0.14, 0.17), fract(block_seed * 5.71) * 0.35);
		rough = mix(0.12, 0.45, soot);
		metal = 0.12;
		spec_out = 0.88;
	} else if (mat_class >= 0.71) {
		// Weathered Timber beams & painted shutters -> BuildingPbrLibrary Layer 9 (09_weathered_timber)
		vec3 pbr_alb;
		vec3 pbr_wn;
		vec4 pbr_ormh;
		tri_sample_pbr_layer(9, wp, wn, tri_w, pbr_alb, pbr_wn, pbr_ormh);
		vec3 timber_tint = mix(pbr_alb, pbr_alb * vec3(0.62, 0.82, 0.66), step(0.82, block_seed) * 0.45);
		albedo = timber_tint * mix(0.82, 1.06, vert_ao);
		rough = clamp(pbr_ormh.g, 0.62, 0.94);
		metal = 0.01;
		spec_out = mix(0.38, pbr_ormh.b, 0.55);
		pbr_ao = clamp(pbr_ormh.r, 0.25, 1.0);
		p_wn = pbr_wn;
		normal_str = 0.78;
	} else if (mat_class >= 0.62) {
		// Exposed deformed concrete rebar lattice -> dark oxidized steel + Layer 5 micro-roughness
		vec3 pbr_alb;
		vec3 pbr_wn;
		vec4 pbr_ormh;
		tri_sample_pbr_layer(5, wp, wn, tri_w, pbr_alb, pbr_wn, pbr_ormh);
		vec3 rust_iron = mix(vec3(0.13, 0.09, 0.07), vec3(0.25, 0.24, 0.23), pbr_ormh.a);
		albedo = rust_iron * mix(0.76, 1.04, vert_ao);
		rough = clamp(mix(0.36, 0.58, pbr_ormh.g), 0.28, 0.68);
		metal = 0.84;
		spec_out = 0.64;
		pbr_ao = clamp(pbr_ormh.r, 0.25, 1.0);
		p_wn = pbr_wn;
		normal_str = 0.65;
	} else if (mat_class >= 0.54) {
		// Corrugated industrial Steel cladding -> BuildingPbrLibrary Layer 5 (05_corrugated_metal)
		vec3 pbr_alb;
		vec3 pbr_wn;
		vec4 pbr_ormh;
		tri_sample_pbr_layer(5, wp, wn, tri_w, pbr_alb, pbr_wn, pbr_ormh);
		albedo = pbr_alb * mix(0.82, 1.06, vert_ao) * mix(0.90, 1.08, fract(block_seed * 5.71));
		rough = clamp(pbr_ormh.g, 0.28, 0.72);
		metal = 0.68;
		spec_out = mix(0.45, pbr_ormh.b, 0.75);
		pbr_ao = clamp(pbr_ormh.r, 0.25, 1.0);
		p_wn = pbr_wn;
		normal_str = 0.82;
	} else if (mat_class >= 0.46) {
		// Reinforced Concrete / Floor Slabs -> BuildingPbrLibrary Layer 4 (04_board_concrete)
		vec3 pbr_alb;
		vec3 pbr_wn;
		vec4 pbr_ormh;
		tri_sample_pbr_layer(4, wp, wn, tri_w, pbr_alb, pbr_wn, pbr_ormh);
		albedo = pbr_alb * mix(0.80, 1.05, vert_ao) * mix(0.92, 1.08, fract(block_seed * 5.71));
		rough = clamp(pbr_ormh.g, 0.70, 0.96);
		metal = 0.03;
		spec_out = mix(0.38, pbr_ormh.b, 0.65);
		pbr_ao = clamp(pbr_ormh.r, 0.25, 1.0);
		p_wn = pbr_wn;
		normal_str = 0.85;
	} else if (mat_class >= 0.39) {
		// Backstein brick -> BuildingPbrLibrary Layer 3 (03_backstein_brick)
		vec3 pbr_alb;
		vec3 pbr_wn;
		vec4 pbr_ormh;
		tri_sample_pbr_layer(3, wp, wn, tri_w, pbr_alb, pbr_wn, pbr_ormh);
		albedo = pbr_alb * mix(0.82, 1.06, vert_ao) * mix(0.92, 1.08, fract(block_seed * 5.71));
		rough = clamp(pbr_ormh.g, 0.70, 0.96);
		metal = 0.01;
		spec_out = mix(0.38, pbr_ormh.b, 0.60);
		pbr_ao = clamp(pbr_ormh.r, 0.25, 1.0);
		p_wn = pbr_wn;
		normal_str = 0.90;
	} else if (mat_class >= 0.33) {
		// Dressed limestone architectural trim (sills, lintels, corner quoins) -> Layer 2 (02_limestone_ashlar)
		vec3 pbr_alb;
		vec3 pbr_wn;
		vec4 pbr_ormh;
		tri_sample_pbr_layer(2, wp, wn, tri_w, pbr_alb, pbr_wn, pbr_ormh);
		albedo = pbr_alb * mix(0.84, 1.05, vert_ao) * mix(0.94, 1.06, fract(block_seed * 5.71));
		rough = clamp(pbr_ormh.g, 0.72, 0.95);
		metal = 0.01;
		spec_out = mix(0.40, pbr_ormh.b, 0.60);
		pbr_ao = clamp(pbr_ormh.r, 0.25, 1.0);
		p_wn = pbr_wn;
		normal_str = 0.82;
	} else if (mat_class >= 0.03) {
		// Sion facade plaster/masonry matched 1:1 to exact Sion wall palette ID on dressed faces,
		// exposing BuildingPbrLibrary Layer 3 (Backstein brick) or Layer 1 (Valais moellons) on fractured cores/beds.
		int pal_id = int(round((mat_class - 0.06) / 0.009));
		bool stone_facade = (pal_id == 0 || pal_id == 10 || pal_id == 19 || pal_id == 25 || pal_id == 26);
		int face_layer = (pal_id == 25) ? 1 : (stone_facade ? 2 : 0);
		int core_layer = stone_facade ? 1 : 3;

		vec3 face_alb;
		vec3 face_wn;
		vec4 face_ormh;
		tri_sample_pbr_layer(face_layer, wp, wn, tri_w, face_alb, face_wn, face_ormh);

		vec3 core_alb;
		vec3 core_wn;
		vec4 core_ormh;
		tri_sample_pbr_layer(core_layer, wp, wn, tri_w, core_alb, core_wn, core_ormh);

		vec3 pal_col = get_sion_wall_palette(pal_id);
		float direct_w = stone_facade ? 0.56 : 0.34;
		vec3 dressed_facade = anchor_palette_to_pbr(pal_col, face_alb, face_layer, direct_w) * mix(0.86, 1.04, vert_ao);
		vec3 broken_core = core_alb * mix(0.80, 1.04, vert_ao) * mix(0.92, 1.08, fract(block_seed * 5.71));

		float face_w = is_blocage ? 0.0 : smoothstep(0.45, 0.12, abs(wn.y));
		albedo = mix(broken_core, dressed_facade, face_w);
		rough = clamp(mix(core_ormh.g, face_ormh.g, face_w), 0.72, 0.96);
		metal = 0.01;
		spec_out = mix(core_ormh.b, face_ormh.b, face_w);
		pbr_ao = clamp(mix(core_ormh.r, face_ormh.r, face_w), 0.25, 1.0);
		p_wn = normalize(mix(core_wn, face_wn, face_w));
		normal_str = mix(0.90, 0.65, face_w);
	} else {
		// Valere FortressStone exclusively (mat_class < 0.03): valere_* + blocage_* preserved 100%
		vec2 uv_x = wp.zy * 0.95;
		vec2 uv_y = wp.xz * 0.95;
		vec2 uv_z = wp.xy * 0.95;

		vec3 b_alb = texture(blocage_albedo_tex, uv_x).rgb * tri_w.x
			+ texture(blocage_albedo_tex, uv_y).rgb * tri_w.y
			+ texture(blocage_albedo_tex, uv_z).rgb * tri_w.z;
		vec3 b_orm = texture(blocage_orm_tex, uv_x).rgb * tri_w.x
			+ texture(blocage_orm_tex, uv_y).rgb * tri_w.y
			+ texture(blocage_orm_tex, uv_z).rgb * tri_w.z;

		if (is_blocage) {
			vec3 lime_grout = vec3(0.220, 0.202, 0.174);
			float grout_mask = smoothstep(0.86, 0.68, vert_ao);
			albedo = mix(b_alb, lime_grout, grout_mask * 0.55) * mix(0.76, 1.04, vert_ao);
			rough = clamp(mix(b_orm.g, 0.96, grout_mask * 0.6), 0.80, 0.98);
			metal = 0.01;
			pbr_ao = b_orm.r;
		} else {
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
		use_valere_blocage_normal = true;
	}

	// Triplanar micro-normal perturbation within 65 m
	float cam_d2 = dot(wp - CAMERA_POSITION_WORLD, wp - CAMERA_POSITION_WORLD);
	if (cam_d2 <= 4225.0) {
		float n_fade = 1.0 - smoothstep(35.0, 65.0, sqrt(cam_d2));
		if (use_valere_blocage_normal) {
			vec2 uv_x = wp.zy * 0.95;
			vec2 uv_y = wp.xz * 0.95;
			vec2 uv_z = wp.xy * 0.95;
			vec3 nx_ts = texture(blocage_normal_tex, uv_x).xyz * 2.0 - 1.0;
			vec3 ny_ts = texture(blocage_normal_tex, uv_y).xyz * 2.0 - 1.0;
			vec3 nz_ts = texture(blocage_normal_tex, uv_z).xyz * 2.0 - 1.0;
			vec3 n_wx = vec3(wn.x, nx_ts.y, nx_ts.x);
			vec3 n_wy = vec3(ny_ts.x, wn.y, ny_ts.y);
			vec3 n_wz = vec3(nz_ts.x, nz_ts.y, wn.z);
			vec3 tri_n = normalize(n_wx * tri_w.x + n_wy * tri_w.y + n_wz * tri_w.z);
			float n_str = is_blocage ? 0.85 : (0.18 * (1.0 - smoothstep(0.45, 0.12, abs(wn.y))));
			vec3 out_wn = normalize(mix(wn, tri_n, n_fade * n_str));
			NORMAL = normalize((VIEW_MATRIX * vec4(out_wn, 0.0)).xyz);
		} else if (normal_str > 0.01) {
			vec3 out_wn = normalize(mix(wn, p_wn, n_fade * normal_str));
			NORMAL = normalize((VIEW_MATRIX * vec4(out_wn, 0.0)).xyz);
		}
	}

	// Subtle blast soot only near broken rims
	if (soot > 0.005) {
		float soot_var = mix(0.60, 0.95, pbr_ao);
		float s_mask = clamp(soot * soot_var, 0.0, 0.45);
		albedo = mix(albedo, vec3(0.032, 0.028, 0.024), s_mask);
		rough = mix(rough, 0.95, s_mask);
		metal *= (1.0 - s_mask);
	}

	ALBEDO = albedo;
	METALLIC = clamp(metal, 0.0, 0.92);
	ROUGHNESS = clamp(rough, 0.10, 0.98);
	SPECULAR = spec_out;
	float dressed_face = (is_blocage || mat_class >= 0.03) ? 0.0 : smoothstep(0.45, 0.12, abs(wn.y));
	AO = mix(clamp(vert_ao * pbr_ao, 0.25, 1.0), 1.0, dressed_face * 0.90);
	AO_LIGHT_AFFECT = mix(0.65, 0.20, dressed_face);
}
