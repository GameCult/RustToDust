shader_type spatial;
render_mode cull_back, depth_draw_opaque;

// Watertight Sion CGA building shader (Cut 13f-2).
// Expects RCGA vertex attributes:
//   COLOR.r = ZoneIndex / 255.0
//   COLOR.g = MaterialPaletteId / 255.0
//   COLOR.b = EdgeWearAO (0..1)
//   COLOR.a = BldgLocalSlot / 255.0
//
// ZERO fake interior rooms: breached WallBays expose real 3D FloorSlabs & InteriorCore.
// damage_tex (Rg8 64x64): R = continuous zone damage [0..1], G = Valais stratigraphy class (0..3)/3.0.

uniform sampler2D damage_tex : filter_nearest, repeat_disable;
uniform float has_damage_tex = 0.0;

uniform sampler2D base_dem_tex : filter_linear, repeat_disable;
uniform float has_dem_tex = 0.0;
uniform float dem_min_y = 0.0;
uniform float dem_scale_span = 0.0;
uniform float dem_grid_res = 6145.0;
uniform float map_size = 3072.0;
uniform bool is_lod2 = false;

uniform sampler2D valere_albedo_tex : source_color, filter_linear_mipmap, repeat_enable;
uniform sampler2D valere_normal_tex : hint_normal, filter_linear_mipmap, repeat_enable;
uniform sampler2D valere_orm_tex : filter_linear_mipmap, repeat_enable;
uniform sampler2D valere_height_joint_tex : filter_linear_mipmap, repeat_enable;
uniform float has_valere_tex = 0.0;
global uniform vec4 rtd_weather_surface;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec2 v_uv;
varying flat int v_zone_idx;
varying flat int v_pal_id;
varying flat int v_win_cols;
varying flat int v_bldg_slot;
varying float v_edge_ao;

float hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
	return fract(p.x * p.y);
}

vec2 hash22(vec2 p) {
	vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973));
	p3 += dot(p3, p3.yzx + 33.33);
	return fract((p3.xx + p3.yz) * p3.zy);
}

float value_noise(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	float a = hash21(i);
	float b = hash21(i + vec2(1.0, 0.0));
	float c = hash21(i + vec2(0.0, 1.0));
	float d = hash21(i + vec2(1.0, 1.0));
	return mix(mix(a, b, u.x), mix(c, d, u.x), u.y);
}

vec3 value_noise_deriv2(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	vec2 du = 6.0 * f * (1.0 - f);
	float a = hash21(i);
	float b = hash21(i + vec2(1.0, 0.0));
	float c = hash21(i + vec2(0.0, 1.0));
	float d = hash21(i + vec2(1.0, 1.0));
	float k1 = b - a;
	float k2 = c - a;
	float k3 = a - b - c + d;
	return vec3(a + k1 * u.x + k2 * u.y + k3 * u.x * u.y, du * (vec2(k1, k2) + k3 * u.yx));
}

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

float fbm2(vec3 p) {
	return noise3d(p) * 0.67 + noise3d(p * 2.13 + vec3(7.1, 3.7, 5.3)) * 0.33;
}

// Returns vec4(edge_dist, cell_id_hash, edge_grad_x, edge_grad_y) in a single 3x3 Voronoi pass
vec4 voronoi_stone(vec2 uv) {
	vec2 n = floor(uv);
	vec2 f = fract(uv);
	float md1 = 8.0;
	float md2 = 8.0;
	vec2 best_r1 = vec2(0.0);
	vec2 best_r2 = vec2(0.0);
	vec2 best_cell = vec2(0.0);
	for (int j = -1; j <= 1; j++) {
		for (int i = -1; i <= 1; i++) {
			vec2 g = vec2(float(i), float(j));
			vec2 o = hash22(n + g);
			vec2 r = g + 0.15 + 0.70 * o - f;
			float d = dot(r, r);
			if (d < md1) {
				md2 = md1;
				best_r2 = best_r1;
				md1 = d;
				best_r1 = r;
				best_cell = n + g;
			} else if (d < md2) {
				md2 = d;
				best_r2 = r;
			}
		}
	}
	float d1 = sqrt(md1);
	float d2 = sqrt(md2);
	float edge_dist = (d2 - d1);
	vec2 e_dir = normalize(best_r2 - best_r1 + vec2(1e-5));
	return vec4(edge_dist, hash21(best_cell), e_dir.x, e_dir.y);
}

void get_palette_pbr(int pal, out vec3 albedo_lin, out float metal, out float rough) {
	if (pal == 0) { albedo_lin = vec3(0.0516, 0.0433, 0.0358); metal = 0.02; rough = 0.92; }
	else if (pal == 1) { albedo_lin = vec3(0.1332, 0.1056, 0.0760); metal = 0.02; rough = 0.90; }
	else if (pal == 2) { albedo_lin = vec3(0.5954, 0.3876, 0.1812); metal = 0.00; rough = 0.87; }
	else if (pal == 3) { albedo_lin = vec3(0.7361, 0.6462, 0.5310); metal = 0.00; rough = 0.85; }
	else if (pal == 4) { albedo_lin = vec3(0.4250, 0.1620, 0.0920); metal = 0.00; rough = 0.86; }
	else if (pal == 5) { albedo_lin = vec3(0.3132, 0.3746, 0.2793); metal = 0.00; rough = 0.86; }
	else if (pal == 6) { albedo_lin = vec3(0.6637, 0.5310, 0.3250); metal = 0.00; rough = 0.86; }
	else if (pal == 7) { albedo_lin = vec3(0.3746, 0.3494, 0.3132); metal = 0.04; rough = 0.88; }
	else if (pal == 8) { albedo_lin = vec3(0.1812, 0.1812, 0.1899); metal = 0.05; rough = 0.87; }
	else if (pal == 9) { albedo_lin = vec3(0.1899, 0.2082, 0.2373); metal = 0.58; rough = 0.50; }
	else if (pal == 10) { albedo_lin = vec3(0.2684, 0.2273, 0.1726); metal = 0.02; rough = 0.86; }
	else if (pal == 11) { albedo_lin = vec3(0.0120, 0.0190, 0.0300); metal = 0.08; rough = 0.06; }
	else if (pal == 12) { albedo_lin = vec3(0.0078, 0.0474, 0.0132); metal = 0.02; rough = 0.58; }
	else if (pal == 13) { albedo_lin = vec3(0.2578, 0.0112, 0.0078); metal = 0.02; rough = 0.58; }
	else if (pal == 14) { albedo_lin = vec3(0.0561, 0.0230, 0.0078); metal = 0.02; rough = 0.62; }
	else if (pal == 15) { albedo_lin = vec3(0.1650, 0.0440, 0.0200); metal = 0.02; rough = 0.78; }
	else if (pal == 16) { albedo_lin = vec3(0.0433, 0.0561, 0.0707); metal = 0.04; rough = 0.74; }
	else if (pal == 17) { albedo_lin = vec3(0.082, 0.088, 0.096); metal = 0.03; rough = 0.86; }
	else if (pal == 18) { albedo_lin = vec3(0.5468, 0.5004, 0.4281); metal = 0.00; rough = 0.90; }
	else if (pal == 19) { albedo_lin = vec3(0.0395, 0.0300, 0.0242); metal = 0.02; rough = 0.95; }
	else if (pal == 20) { albedo_lin = vec3(0.2961, 0.3304, 0.3813); metal = 0.76; rough = 0.42; }
	else if (pal == 21) { albedo_lin = vec3(0.9560, 0.8714, 0.6376); metal = 0.05; rough = 0.15; }
	else if (pal == 22) { albedo_lin = vec3(0.0242, 0.1470, 0.0176); metal = 0.00; rough = 0.88; }
	else if (pal == 23) { albedo_lin = vec3(0.5395, 0.5711, 0.6038); metal = 0.68; rough = 0.44; }
	else if (pal == 24) { albedo_lin = vec3(0.0369, 0.0395, 0.0467); metal = 0.02; rough = 0.82; }
	else if (pal == 25) { albedo_lin = vec3(0.1620, 0.1329, 0.0953); metal = 0.02; rough = 0.92; }
	else if (pal == 26) { albedo_lin = vec3(0.4233, 0.3050, 0.1779); metal = 0.01; rough = 0.82; }
	else if (pal == 27) { albedo_lin = vec3(0.9131, 0.5395, 0.0176); metal = 0.05; rough = 0.52; }
	else if (pal == 28) { albedo_lin = vec3(0.0150, 0.0250, 0.0550); metal = 0.12; rough = 0.22; }
	else { albedo_lin = vec3(0.5468, 0.5004, 0.4281); metal = 0.00; rough = 0.90; }
}

int infer_stratigraphy_from_palette(int pal) {
	if (pal == 19 || pal == 25) {
		return 3; // Dry-stone / scorched stone
	}
	if (pal == 7 || pal == 8 || pal == 9 || pal == 20 || pal == 23 || pal == 24 || pal == 28) {
		return 2; // Concrete / steel / bridge
	}
	if (pal == 26 || pal == 10 || pal == 0) {
		return 0; // Heritage moellons
	}
	return 1; // Swiss terracotta brick
}

void apply_flat_roof_surface(
	vec3 wp,
	vec3 wn,
	float cam_dist,
	int pal_id,
	bool lod2_flag,
	inout vec3 albedo,
	inout float metal,
	inout float rough,
	inout float spec,
	inout vec3 out_world_normal
) {
	if (lod2_flag && pal_id >= 2 && pal_id <= 9) {
		albedo = vec3(0.082, 0.088, 0.096);
		metal = 0.03;
		rough = 0.86;
		spec = 0.36;
	} else if (pal_id == 15 || pal_id == 16) {
		albedo = mix(albedo, vec3(0.092, 0.096, 0.100), 0.72);
		metal = 0.03;
		rough = 0.86;
		spec = 0.36;
	} else {
		spec = 0.36;
	}

	// Macro weathering & drainage stains (12-35m scale, active at all distances)
	float n_macro = value_noise(wp.xz * 0.075);
	float n_stain = value_noise(wp.xz * 0.24 + vec2(17.3, 9.1));
	float n_patch = value_noise(wp.xz * 0.035 + vec2(3.7, 29.4));
	albedo *= mix(0.68, 1.16, n_macro * 0.55 + n_stain * 0.30 + n_patch * 0.15);
	rough = clamp(0.84 + (n_macro - 0.5) * 0.16 + (n_stain - 0.5) * 0.10, 0.66, 0.96);

	// Bitumen membrane roll seams (1.0m strips + 8.0m cross-laps, fwidth Nyquist AA)
	float b_orient = step(0.5, hash21(floor(wp.xz * 0.04)));
	vec2 seam_p = mix(wp.xz, wp.zx, b_orient);
	float seam_u = seam_p.x;
	float seam_v = seam_p.y * 0.125;
	float fw_u = fwidth(seam_u);
	float fw_v = fwidth(seam_v);
	float seam_nyq_u = 1.0 - smoothstep(0.28, 0.65, fw_u);
	float seam_nyq_v = 1.0 - smoothstep(0.28, 0.65, fw_v);
	float fu = fract(seam_u);
	float fv = fract(seam_v);
	float edge_u = min(fu, 1.0 - fu);
	float edge_v = min(fv, 1.0 - fv);
	float aa_u = clamp(fw_u * 1.1, 0.008, 0.12);
	float aa_v = clamp(fw_v * 1.1, 0.008, 0.12);
	float strip_m = (1.0 - smoothstep(0.025 - aa_u, 0.025 + aa_u, edge_u)) * seam_nyq_u;
	float cross_m = (1.0 - smoothstep(0.008 - aa_v, 0.008 + aa_v, edge_v)) * seam_nyq_v;
	float seam_m = clamp(max(strip_m, cross_m), 0.0, 1.0);
	albedo *= mix(1.0, 0.62, seam_m);
	rough = mix(rough, 0.48, seam_m);

	// All-distance ballast / macro normal breakup (breaks uniform XY sky Fresnel mirrors)
	vec3 far_nd1 = value_noise_deriv2(wp.xz * 0.14);
	vec3 far_nd2 = value_noise_deriv2(wp.xz * 0.42 + vec2(11.3, 5.7));
	vec2 n_pert = far_nd1.yz * 0.055 + far_nd2.yz * 0.035;

	float roll_fade = 1.0 - smoothstep(180.0, 300.0, cam_dist);
	if (roll_fade > 0.01) {
		float roll_slope = (smoothstep(0.0, 0.06, fu) - smoothstep(0.94, 1.0, fu)) * seam_nyq_u * 0.10 * roll_fade;
		n_pert += mix(vec2(roll_slope, 0.0), vec2(0.0, roll_slope), b_orient);
	}

	float gravel_fade = 1.0 - smoothstep(90.0, 220.0, cam_dist);
	if (gravel_fade > 0.01) {
		vec3 gr_nd1 = value_noise_deriv2(wp.xz * 5.5);
		vec3 gr_nd2 = value_noise_deriv2(wp.xz * 19.0 + vec2(7.1, 13.4));
		n_pert += (gr_nd1.yz * 0.09 + gr_nd2.yz * 0.05) * gravel_fade;
		albedo *= mix(1.0, mix(0.84, 1.14, gr_nd1.x * 0.6 + gr_nd2.x * 0.4), gravel_fade * 0.75);
		rough = clamp(rough + (gr_nd1.x - 0.5) * 0.12 * gravel_fade, 0.60, 0.96);
	}

	out_world_normal = normalize(vec3(wn.x - n_pert.x, wn.y, wn.z - n_pert.y));
}

void apply_solar_panel_surface(
	vec3 wp,
	inout vec3 albedo,
	inout float metal,
	inout float rough,
	inout float spec
) {
	vec3 cell_col = vec3(0.010, 0.024, 0.058);
	vec2 grid_p = wp.xz / 0.24;
	vec2 fw = fwidth(grid_p);
	float nyq = 1.0 - smoothstep(0.30, 0.70, max(fw.x, fw.y));
	vec2 gf = fract(grid_p);
	vec2 edge = min(gf, 1.0 - gf);
	vec2 aa = clamp(fw * 1.15, vec2(0.012), vec2(0.20));
	float line_x = 1.0 - smoothstep(0.032 - aa.x, 0.032 + aa.x, edge.x);
	float line_y = 1.0 - smoothstep(0.032 - aa.y, 0.032 + aa.y, edge.y);
	float grid_m = clamp(max(line_x, line_y), 0.0, 1.0) * nyq;
	float panel_var = hash21(floor(wp.xz * 0.45));
	cell_col *= mix(0.84, 1.18, panel_var);
	albedo = mix(cell_col, vec3(0.32, 0.36, 0.40), grid_m * 0.72);
	metal = mix(0.14, 0.55, grid_m);
	rough = mix(0.12, 0.38, grid_m);
	spec = mix(0.88, 0.60, grid_m);
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_uv = UV;
	v_zone_idx = int(clamp(floor(COLOR.r * 255.0 + 0.5), 0.0, 63.0));
	int pal_raw = int(clamp(floor(COLOR.g * 255.0 + 0.5), 0.0, 255.0));
	v_pal_id = clamp(pal_raw & 31, 0, 28);
	v_win_cols = (pal_raw >> 5) & 7;
	v_edge_ao = clamp(COLOR.b, 0.0, 1.0);
	v_bldg_slot = int(clamp(floor(COLOR.a * 255.0 + 0.5), 0.0, 63.0));
}

void fragment() {
	vec3 albedo;
	float metal;
	float rough;
	get_palette_pbr(v_pal_id, albedo, metal, rough);
	float spec = (v_pal_id == 11) ? 0.92 : 0.42;
	float surf_ao = 1.0;

	vec3 wp = v_world_pos;
	vec3 cam_d = wp - CAMERA_POSITION_WORLD;
	float cam_d2 = dot(cam_d, cam_d);
	float cam_dist = sqrt(cam_d2);
	vec3 base_wn = normalize(v_world_normal);
	vec3 surf_world_normal = base_wn;
	bool custom_normal = false;

	vec2 val_uv = vec2(0.0);
	if (v_pal_id == 1 && has_valere_tex > 0.5) {
		vec3 val_wn = base_wn;
		vec3 val_tu = (abs(val_wn.y) > 0.85) ? vec3(1.0, 0.0, 0.0) : normalize(cross(vec3(0.0, 1.0, 0.0), val_wn));
		val_tu = normalize(val_tu - val_wn * dot(val_tu, val_wn));
		vec3 val_tv = normalize(cross(val_wn, val_tu));
		val_uv = vec2(dot(wp, val_tu), -dot(wp, val_tv)) * 0.5;
		albedo = texture(valere_albedo_tex, val_uv).rgb;
		vec3 val_orm = texture(valere_orm_tex, val_uv).rgb;
		surf_ao = clamp(val_orm.r, 0.14, 1.0);
		rough = clamp(val_orm.g, 0.55, 0.99);
		metal = clamp(val_orm.b, 0.0, 0.25);
		if (cam_d2 <= 6400.0) {
			float n_fade = 1.0 - smoothstep(45.0, 80.0, cam_dist);
			vec3 n_ts = texture(valere_normal_tex, val_uv).xyz * 2.0 - 1.0;
			surf_world_normal = normalize(mix(val_wn, normalize(val_tu * n_ts.x + val_tv * n_ts.y + val_wn * max(0.15, n_ts.z)), n_fade));
			custom_normal = true;
		}
	}

	bool is_solar_panel = (v_pal_id == 28);
	bool is_flat_roof = (base_wn.y > 0.965 && (v_pal_id == 17 || (is_lod2 && v_pal_id >= 2 && v_pal_id <= 9)))
		|| (base_wn.y > 0.985 && (v_pal_id == 15 || v_pal_id == 16));
	if (is_solar_panel) {
		apply_solar_panel_surface(wp, albedo, metal, rough, spec);
	} else if (is_flat_roof) {
		apply_flat_roof_surface(wp, base_wn, cam_dist, v_pal_id, is_lod2, albedo, metal, rough, spec, surf_world_normal);
		custom_normal = true;
	}

	float dmg = 0.0;
	int strat_id = infer_stratigraphy_from_palette(v_pal_id);
	if (has_damage_tex > 0.5) {
		vec2 dmg_uv = vec2((float(v_zone_idx) + 0.5) / 64.0, (float(v_bldg_slot) + 0.5) / 64.0);
		vec2 dmg_rg = textureLod(damage_tex, dmg_uv, 0.0).rg;
		dmg = dmg_rg.r;
		if (dmg > 0.002) {
			strat_id = int(clamp(floor(dmg_rg.g * 3.0 + 0.5), 0.0, 3.0));
		}
	}

	float bump_u = 0.0;
	float bump_v = 0.0;
	bool near_detail = cam_d2 <= 2500.0;                   // 50m: plaster/stone grain & normal relief
	bool strat_active = dmg >= 0.015 && cam_d2 <= 10000.0; // 100m: Valais stratigraphy peel
	bool mid_detail = cam_d2 <= 10000.0;                   // 100m: procedural facade/windows & plinth
	bool is_wall = abs(v_world_normal.y) < 0.35;
	vec3 t_u = vec3(1.0, 0.0, 0.0);
	vec3 t_v = vec3(0.0, 0.0, 1.0);

	if (mid_detail) {
		vec3 wn = normalize(v_world_normal);
		bool ultra_near = cam_d2 <= 1225.0; // 35m: sub-10cm stipple & fine stone grain
		t_u = (abs(wn.y) > 0.85)
			? vec3(1.0, 0.0, 0.0)
			: normalize(cross(vec3(0.0, 1.0, 0.0), wn));
		t_v = normalize(cross(wn, t_u));
		float wall_u = dot(wp, t_u);
		float fine_n = (near_detail || strat_active) ? noise3d(wp * 2.6) : 0.5;
		float coarse_n = near_detail ? noise3d(wp * 0.28) : 0.5;
		bool is_proc_win = false;

		float h_local = 10.0;
		bool need_dem = is_wall && (near_detail || (v_pal_id >= 2 && v_pal_id <= 6 && v_win_cols > 0 && v_edge_ao > 0.78)) && v_pal_id != 11 && v_pal_id != 24 && v_pal_id != 18;
		if (has_dem_tex > 0.5 && need_dem) {
			float max_idx = dem_grid_res - 1.0;
			vec2 dem_uv = ((wp.xz + map_size * 0.5) / map_size * max_idx + 0.5) / dem_grid_res;
			float terrain_y = dem_min_y + textureLod(base_dem_tex, clamp(dem_uv, vec2(0.0), vec2(1.0)), 0.0).r * dem_scale_span;
			h_local = max(0.0, wp.y - terrain_y);
		}

		float zone_seed = float(v_bldg_slot) * 0.73 + float(v_zone_idx) * 1.91;
		vec3 spall_p = wp * 0.65 + vec3(zone_seed * 11.3);
		float spall_lo = 0.0;
		float spall_n = 0.5;
		float peel_field = 0.0;
		if (strat_active) {
			spall_lo = fbm2(spall_p);
			spall_n = spall_lo * 0.66 + noise3d(wp * 2.9 + vec3(zone_seed * 3.7)) * 0.34;
			peel_field = dmg * 0.80 + (spall_n - 0.5) * 0.82 * smoothstep(0.03, 0.22, dmg);
		}

		// 1. Multi-scale outer PBR surface synthesis & analytical relief (identical to sion_building_intact.gdshader when dmg == 0)
		if (is_flat_roof || is_solar_panel) {
			// Handled at all distances by apply_flat_roof_surface / apply_solar_panel_surface
		} else if (v_pal_id == 0 || v_pal_id == 10 || v_pal_id == 19 || v_pal_id == 26) {
			float row = floor(wp.y * 2.35);
			float col_off = mod(row, 2.0) * 0.5;
			float block_u = fract(wall_u * 0.88 + col_off);
			float course_v = fract(wp.y * 2.35);
			float mortar = smoothstep(0.0, 0.055, block_u) * smoothstep(0.0, 0.055, 1.0 - block_u)
				* smoothstep(0.0, 0.075, course_v) * smoothstep(0.0, 0.075, 1.0 - course_v);
			float stone_tint = mix(0.84, 1.14, hash21(vec2(floor(wall_u * 0.88 + col_off), row)));
			if (v_pal_id == 19) {
				stone_tint *= mix(0.60, 1.04, coarse_n);
			}
			albedo *= stone_tint * mix(0.64, 1.0, mortar) * mix(0.90, 1.10, fine_n);
			rough = clamp(rough + (1.0 - mortar) * 0.08 + (fine_n - 0.5) * 0.10, 0.55, 0.96);

			if (near_detail) {
				bump_u += (smoothstep(0.0, 0.055, block_u) - smoothstep(0.945, 1.0, block_u)) * 0.28;
				bump_v += (smoothstep(0.0, 0.075, course_v) - smoothstep(0.925, 1.0, course_v)) * 0.32;
				if (ultra_near) {
					vec3 g_nd = value_noise_deriv2(vec2(wall_u, wp.y) * 8.0);
					bump_u += g_nd.y * 0.015;
					bump_v += g_nd.z * 0.015;
				}
			}
		} else if (v_pal_id == 25) {
			// Dry-stone vineyard retaining wall (pierres seches): irregular gneiss coursing + mineral relief
			float row = floor(wp.y * 3.2 + coarse_n * 0.75 + sin(wall_u * 2.3) * 0.18);
			float jitter_w = 0.62 + 0.78 * hash21(vec2(row, floor(wall_u * 0.55)));
			float block_u = fract(wall_u * (1.25 * jitter_w) + mod(row, 2.0) * 0.43 + coarse_n * 0.12);
			float course_v = fract(wp.y * 3.2 + coarse_n * 0.75 + sin(wall_u * 2.3) * 0.18);
			float joint = smoothstep(0.03, 0.13, block_u) * smoothstep(0.03, 0.13, 1.0 - block_u)
				* smoothstep(0.04, 0.14, course_v) * smoothstep(0.04, 0.14, 1.0 - course_v);
			float slab_tint = mix(0.76, 1.28, hash21(vec2(floor(wall_u * (1.25 * jitter_w) + mod(row, 2.0) * 0.43), row)));
			albedo *= slab_tint * mix(0.52, 1.0, joint) * mix(0.88, 1.12, fine_n);
			rough = clamp(rough + (1.0 - joint) * 0.06, 0.62, 0.96);
			if (near_detail) {
				vec3 r_nd = value_noise_deriv2(vec2(wall_u * 3.2, wp.y * 4.5));
				bump_u += (smoothstep(0.0, 0.08, block_u) - smoothstep(0.92, 1.0, block_u)) * 0.45 + r_nd.y * 0.02;
				bump_v += (smoothstep(0.0, 0.10, course_v) - smoothstep(0.90, 1.0, course_v)) * 0.55 + r_nd.z * 0.02;
			}
		} else if ((v_pal_id >= 2 && v_pal_id <= 6) || v_pal_id == 18) {
			if (near_detail) {
				albedo *= mix(0.91, 1.06, fine_n) * mix(0.88, 1.07, coarse_n);
				if (ultra_near) {
					vec3 st_nd = value_noise_deriv2(vec2(wall_u, wp.y) * 18.0);
					rough = clamp(rough + (st_nd.x - 0.5) * 0.14, 0.68, 0.94);
					bump_u += st_nd.y * 0.012;
					bump_v += st_nd.z * 0.012;
				}
			}

			if (near_detail && is_wall && v_pal_id != 18) {
				float story_f = fract(v_uv.y / 3.1);
				float d_s = max(0.0, 1.0 - abs(story_f - 0.03) * 35.0);
				float band = d_s * d_s;
				albedo *= mix(1.0, 0.84, band * 0.55);
				bump_v += (story_f - 0.03) * band * 2.4;
			}

			if (is_wall && v_pal_id != 18 && v_win_cols > 0 && v_edge_ao > 0.78) {
				if (h_local < 0.78) {
					albedo *= mix(vec3(0.68, 0.65, 0.60), vec3(0.52, 0.49, 0.44), fine_n);
					rough = 0.92;
					if (near_detail && h_local > 0.70) {
						bump_v += 0.45;
					}
				} else {
					float win_detail_fade = 1.0 - smoothstep(80.0, 100.0, cam_dist);
					float col_u = fract(v_uv.x * float(v_win_cols));
					float story_v = fract(v_uv.y / 3.1);
					bool is_ground = (h_local < 3.35);
					float u0 = is_ground ? 0.21 : 0.26;
					float u1 = is_ground ? 0.79 : 0.74;
					float v0 = is_ground ? 0.24 : 0.28;
					float v1 = is_ground ? 0.84 : 0.78;

					bool in_win = (col_u > u0 && col_u < u1 && story_v > v0 && story_v < v1);
					bool in_sill = (win_detail_fade > 0.01 && !is_ground && col_u > (u0 - 0.03) && col_u < (u1 + 0.03) && story_v >= (v0 - 0.065) && story_v <= v0);
					bool in_lintel = (win_detail_fade > 0.01 && col_u > (u0 - 0.03) && col_u < (u1 + 0.03) && story_v >= v1 && story_v <= (v1 + 0.055));
					bool under_sill_shadow = (win_detail_fade > 0.01 && !is_ground && col_u > (u0 - 0.03) && col_u < (u1 + 0.03) && story_v >= (v0 - 0.11) && story_v < (v0 - 0.065));

					if (under_sill_shadow) {
						albedo *= mix(1.0, 0.68, win_detail_fade);
					} else if (in_sill || in_lintel) {
						vec3 sill_alb = vec3(0.48, 0.44, 0.38) * mix(0.90, 1.08, fine_n);
						albedo = mix(albedo, sill_alb, win_detail_fade);
						rough = mix(rough, 0.84, win_detail_fade);
						if (near_detail) {
							bump_v += in_sill ? 0.55 : -0.45;
						}
					} else if (in_win) {
						is_proc_win = true;
						float wx = (col_u - u0) / (u1 - u0);
						float wy = (story_v - v0) / (v1 - v0);
						float ex = min(wx, 1.0 - wx);
						float ey = min(wy, 1.0 - wy);
						float reveal_ao = mix(1.0, mix(0.28, 1.0, smoothstep(0.02, 0.14, ex) * smoothstep(0.02, 0.16, ey)), win_detail_fade);

						float outer_frame = step(ex, 0.065) + step(ey, 0.065);
						float mullion = step(abs(wx - 0.5), 0.034) + step(abs(wy - 0.66), 0.034);
						float frame_mask = clamp(outer_frame + mullion, 0.0, 1.0) * win_detail_fade;

						vec3 view_dir_w = normalize(CAMERA_POSITION_WORLD - wp);
						float ndotv = clamp(dot(wn, view_dir_w), 0.0, 1.0);
						float f1 = 1.0 - ndotv;
						float f2 = f1 * f1;
						float fresnel = 0.04 + 0.96 * f2 * f2 * f1;
						float refl_y = 2.0 * ndotv * wn.y - view_dir_w.y;
						vec3 sky_refl = mix(vec3(0.14, 0.22, 0.34), vec3(0.38, 0.56, 0.84), clamp(refl_y * 0.8 + 0.38, 0.0, 1.0));
						float pane_var = hash21(vec2(floor(v_uv.x * float(v_win_cols)), floor(v_uv.y / 3.1)));
						vec3 glass_col = vec3(0.012, 0.019, 0.030) * mix(0.80, 1.30, pane_var) * reveal_ao;
						glass_col = mix(glass_col, sky_refl, fresnel * 0.70);
						glass_col = mix(vec3(0.036, 0.056, 0.088), glass_col, win_detail_fade);
						float g_rgh = mix(0.14, 0.08, win_detail_fade);
						float g_met = 0.08;
						float g_spc = mix(0.85, 0.90, win_detail_fade);

						if (strat_active && dmg > 0.12 && peel_field > 0.22) {
							float shard = 1.0 - smoothstep(0.0, 0.07, abs(noise3d(wp * 7.5) - 0.5));
							float hole = smoothstep(0.22, 0.52, peel_field);
							glass_col = mix(glass_col, vec3(0.008, 0.009, 0.011), hole * 0.90);
							glass_col = mix(glass_col, vec3(0.30, 0.33, 0.36), shard * (1.0 - hole) * 0.50);
							g_rgh = mix(g_rgh, 0.92, clamp(hole + shard * 0.5, 0.0, 1.0));
							g_spc = mix(g_spc, 0.12, hole);
							g_met *= (1.0 - hole);
						}

						vec3 frame_col = vec3(0.16, 0.14, 0.12) * reveal_ao;
						albedo = mix(glass_col, frame_col, frame_mask);
						rough = mix(g_rgh, 0.58, frame_mask);
						metal = mix(g_met, 0.04, frame_mask);
						spec = mix(g_spc, 0.35, frame_mask);
					}
				}
			}
		} else if (v_pal_id == 7 || v_pal_id == 8) {
			float lift = smoothstep(0.0, 0.045, fract(wp.y * 0.42));
			float tie = smoothstep(0.02, 0.06, length(vec2(fract(wall_u * 0.5) - 0.5, fract(wp.y * 0.42) - 0.5)));
			float agg = near_detail ? noise3d(wp * 9.0) : 0.5;
			albedo *= mix(0.82, 1.0, lift) * mix(0.68, 1.0, tie) * mix(0.88, 1.10, agg);
			rough = clamp(rough + (agg - 0.5) * 0.14, 0.65, 0.94);
			if (near_detail) {
				bump_v += (1.0 - lift) * 0.25;
			}
		} else if (v_pal_id == 9) {
			float phase = wall_u * 16.0;
			float rib = 0.5 + 0.5 * sin(phase);
			albedo *= mix(0.80, 1.14, rib) * mix(0.94, 1.05, coarse_n);
			rough = clamp(rough + (1.0 - rib) * 0.16, 0.28, 0.80);
			if (near_detail) {
				bump_u += cos(phase) * 0.55;
			}
		} else if (v_pal_id == 15 || v_pal_id == 16) {
			if (v_pal_id == 15) {
				float tile_u = dot(wp.xz, vec2(0.7071, 0.7071)) * 7.5;
				float rib = 0.5 + 0.5 * cos(tile_u * 6.28318);
				float course_f = fract(wp.y * 3.4);
				float step_shadow = smoothstep(0.0, 0.12, course_f);
				float tile_var = hash21(vec2(floor(tile_u), floor(wp.y * 3.4)));
				albedo *= mix(0.84, 1.14, tile_var) * mix(0.76, 1.04, rib) * mix(0.68, 1.0, step_shadow) * mix(0.86, 1.08, coarse_n);
				rough = clamp(rough + (1.0 - step_shadow) * 0.14, 0.56, 0.92);
				if (near_detail) {
					bump_u += sin(tile_u * 6.28318) * 0.42;
					bump_v += (1.0 - step_shadow) * 0.45;
				}
			} else {
				float course = floor((wp.x + wp.z) * 2.1 + wp.y * 2.8);
				float slab_var = hash31(vec3(floor((wp.x - wp.z) * 1.4), course, 3.0));
				float seam = smoothstep(0.0, 0.10, fract((wp.x + wp.z) * 2.1 + wp.y * 2.8));
				albedo *= mix(0.78, 1.18, slab_var) * mix(0.66, 1.0, seam);
				rough = clamp(rough + (1.0 - seam) * 0.12, 0.55, 0.90);
				if (near_detail) {
					bump_v += (1.0 - seam) * 0.35;
				}
			}
		} else if (v_pal_id == 11) {
			float win_detail_fade = 1.0 - smoothstep(80.0, 100.0, cam_dist);
			float frame_mask = 0.0;
			if (v_win_cols > 0 && is_wall && win_detail_fade > 0.01) {
				float ex = min(v_uv.x, 1.0 - v_uv.x);
				float ey = min(v_uv.y, 1.0 - v_uv.y);
				float reveal_ao = mix(1.0, mix(0.36, 1.0, smoothstep(0.015, 0.11, ex) * smoothstep(0.015, 0.13, ey)), win_detail_fade);
				albedo *= reveal_ao;
				float outer_bar = step(ex, 0.055) + step(ey, 0.065);
				float sub_u = fract(v_uv.x * float(v_win_cols));
				float mullion_v = (v_win_cols <= 1)
					? step(abs(v_uv.x - 0.5), 0.032)
					: step(min(sub_u, 1.0 - sub_u), 0.042);
				float transom_h = step(abs(v_uv.y - 0.66), 0.030);
				frame_mask = clamp(outer_bar + mullion_v + transom_h, 0.0, 1.0) * win_detail_fade;
			}

			vec3 view_dir_w = normalize(CAMERA_POSITION_WORLD - wp);
			float ndotv = clamp(dot(wn, view_dir_w), 0.0, 1.0);
			float f1 = 1.0 - ndotv;
			float f2 = f1 * f1;
			float fresnel = 0.04 + 0.96 * f2 * f2 * f1;
			float refl_y = 2.0 * ndotv * wn.y - view_dir_w.y;
			vec3 sky_refl = mix(vec3(0.14, 0.22, 0.34), vec3(0.38, 0.56, 0.84), clamp(refl_y * 0.8 + 0.38, 0.0, 1.0));
			float pane_var = near_detail ? noise3d(wp * 0.75) : 0.5;
			vec3 glass_col = albedo * mix(0.85, 1.25, pane_var);
			glass_col = mix(glass_col, sky_refl, fresnel * 0.72);
			glass_col = mix(vec3(0.036, 0.056, 0.088), glass_col, win_detail_fade);
			rough = mix(0.14, 0.06, win_detail_fade);
			spec = mix(0.85, 0.92, win_detail_fade);

			// Shattered glass cracks when the bay takes damage (<= 100m)
			if (strat_active && dmg > 0.12) {
				float shard = 1.0 - smoothstep(0.0, 0.06, abs(noise3d(wp * 7.5) - 0.5));
				float hole = smoothstep(0.25, 0.65, dmg * 1.15 + (fine_n - 0.5) * 0.35);
				glass_col = mix(glass_col, vec3(0.006, 0.007, 0.009), hole * 0.85);
				glass_col = mix(glass_col, vec3(0.32, 0.35, 0.38), shard * (1.0 - hole) * 0.55);
				rough = mix(rough, 0.92, clamp(hole + shard * 0.6, 0.0, 1.0));
				spec = mix(spec, 0.12, hole);
				metal *= (1.0 - hole);
			}

			albedo = mix(glass_col, vec3(0.15, 0.14, 0.13), frame_mask);
			rough = mix(rough, 0.58, frame_mask);
			metal = mix(metal, 0.05, frame_mask);
			spec = mix(spec, 0.35, frame_mask);
		} else if (v_pal_id >= 12 && v_pal_id <= 14) {
			if (near_detail) {
				float slat = 0.5 + 0.5 * sin(wp.y * 90.0);
				albedo *= mix(0.76, 1.14, slat) * mix(0.92, 1.08, fine_n);
				bump_v += cos(wp.y * 90.0) * 0.55;
			}
		} else if (v_pal_id == 22) {
			float mow = 0.5 + 0.5 * sin((wp.x * 0.55 + wp.z * 0.85) * 0.65);
			albedo *= mix(0.86, 1.14, mow) * mix(0.92, 1.08, fine_n);
		} else if (v_pal_id == 24) {
			float agg = ultra_near ? noise3d(wp * 8.0) : 0.5;
			albedo *= mix(0.88, 1.10, agg);
			if (wn.y > 0.75) {
				float dash = step(0.45, fract(v_uv.x / 6.0));
				float lane_w = step(abs(v_uv.y - 5.7), 0.10) + step(abs(v_uv.y - 15.3), 0.10);
				float edge_w = step(abs(v_uv.y - 1.55), 0.08) + step(abs(v_uv.y - 19.45), 0.08);
				float paint = clamp(dash * lane_w + edge_w, 0.0, 1.0);
				albedo = mix(albedo, vec3(0.78, 0.78, 0.76), paint);
				rough = mix(rough, 0.65, paint);
			}
		}

		// Base-of-wall contact dampness & mineral grime (bottom 1.25m above terrain, <= 50m)
		if (has_dem_tex > 0.5 && is_wall && v_pal_id != 11 && v_pal_id != 24 && near_detail) {
			float damp = (1.0 - smoothstep(0.0, 1.25, h_local)) * mix(0.65, 1.0, coarse_n);
			albedo *= mix(vec3(1.0), vec3(0.62, 0.65, 0.58), damp * 0.78);
			rough = mix(rough, 0.94, damp * 0.65);
		}

		// 2. Blast-peeled Valais construction stratigraphy (strictly skipped when dmg < 0.015 or dist > 100m)
		if (strat_active && v_pal_id == 1) {
			if (has_valere_tex > 0.5) {
				vec3 hj = texture(valere_height_joint_tex, val_uv).rgb;
				float block_stress = clamp(dmg * 1.15 + (hj.b - 0.5) * 0.28 * smoothstep(0.05, 0.35, dmg), 0.0, 1.0);
				float joint_fissure = (1.0 - hj.g) * smoothstep(0.10, 0.65, dmg);
				float block_scorch = smoothstep(0.18, 0.88, block_stress);
				albedo *= mix(1.0, 0.34, block_scorch * 0.78);
				albedo = mix(albedo, vec3(0.032, 0.029, 0.026), clamp(joint_fissure * 0.75, 0.0, 0.82));
				rough = clamp(mix(rough, 0.97, clamp(block_scorch * 0.65 + joint_fissure * 0.80, 0.0, 1.0)), 0.55, 0.99);
				metal *= (1.0 - block_scorch * 0.50);
			}
		} else if (strat_active && v_pal_id != 11 && !is_proc_win) {
			float strat_fade = 1.0 - smoothstep(80.0, 100.0, cam_dist);
			float mid_mask = smoothstep(0.41, 0.45, peel_field) * strat_fade;
			float deep_mask = smoothstep(0.72, 0.88, peel_field) * strat_fade;
			float lip_band = exp(-pow((peel_field - 0.43) / 0.032, 2.0)) * strat_fade;

			// Analytical gradient of peel_field for crisp raised spall lip normal (<= 85m only)
			float spall_du = 0.0;
			float spall_dv = 0.0;
			if (near_detail && lip_band > 0.02) {
				spall_du = (fbm2(spall_p + t_u * 0.05) - spall_lo) * 20.0;
				spall_dv = (fbm2(spall_p + t_v * 0.05) - spall_lo) * 20.0;
			}
			float lip_push = lip_band * 1.15;

			vec3 under_alb = albedo;
			float under_rgh = 0.92;
			float under_met = 0.0;
			float joint_fissure = 0.0;

			if (strat_id == 0) {
				// A) OldTown / Civic Heritage: Alpine rubble-stone (moellons) + recessed lime-sand mortar
				vec4 vst = voronoi_stone(vec2(wall_u * 2.4, wp.y * 3.1));
				float stone_mask = smoothstep(0.03, 0.14, vst.x);
				vec3 cobble_col = mix(vec3(0.20, 0.18, 0.16), vec3(0.38, 0.34, 0.28), vst.y) * mix(0.84, 1.14, fine_n);
				vec3 lime_mortar = vec3(0.36, 0.33, 0.28) * mix(0.86, 1.06, fine_n);
				under_alb = mix(lime_mortar, cobble_col, stone_mask);
				under_rgh = mix(0.95, 0.82, stone_mask);
				joint_fissure = (1.0 - stone_mask) * smoothstep(0.68, 0.96, peel_field);

				if (near_detail) {
					float edge_slope = (1.0 - stone_mask) * smoothstep(0.0, 0.07, vst.x);
					bump_u -= vst.z * edge_slope * mid_mask * 1.55;
					bump_v -= vst.w * edge_slope * mid_mask * 1.55;
				}
			} else if (strat_id == 1) {
				// B) Residential / Suburban / Vissigen: Swiss terracotta hollow clay brick (Backstein)
				float b_row = floor(wp.y / 0.075);
				float b_u = fract(wall_u / 0.26 + mod(b_row, 2.0) * 0.5);
				float b_v = fract(wp.y / 0.075);
				float m_u = smoothstep(0.0, 0.048, b_u) * smoothstep(0.0, 0.048, 1.0 - b_u);
				float m_v = smoothstep(0.0, 0.15, b_v) * smoothstep(0.0, 0.15, 1.0 - b_v);
				float brick_mask = m_u * m_v;
				float brick_var = hash21(vec2(floor(wall_u / 0.26 + mod(b_row, 2.0) * 0.5), b_row));
				float extrude_rib = 0.90 + 0.10 * sin(b_v * 25.13);
				vec3 brick_col = mix(vec3(0.36, 0.11, 0.06), vec3(0.52, 0.19, 0.09), brick_var) * extrude_rib;
				vec3 cement_mortar = vec3(0.24, 0.23, 0.21) * mix(0.88, 1.08, fine_n);
				under_alb = mix(cement_mortar, brick_col, brick_mask);
				under_rgh = mix(0.95, 0.80, brick_mask);
				joint_fissure = (1.0 - brick_mask) * smoothstep(0.65, 0.96, peel_field);

				if (near_detail) {
					bump_u += (smoothstep(0.0, 0.048, b_u) - smoothstep(0.952, 1.0, b_u)) * mid_mask * 0.95;
					bump_v += (smoothstep(0.0, 0.15, b_v) - smoothstep(0.85, 1.0, b_v)) * mid_mask * 1.15;
				}
			} else if (strat_id == 2) {
				// C) Industrial / Ronquoz / Concrete: spalled aggregate + signed cylindrical 0.16m rebar grid
				float agg_n = noise3d(wp * 14.0);
				under_alb = mix(vec3(0.18, 0.18, 0.17), vec3(0.34, 0.32, 0.30), agg_n);
				under_rgh = 0.94;

				float dx = fract(wall_u / 0.16) - 0.5;
				float dy = fract(wp.y / 0.16) - 0.5;
				float rx = abs(dx);
				float ry = abs(dy);
				float rebar_h = 1.0 - smoothstep(0.038, 0.068, ry);
				float rebar_v = 1.0 - smoothstep(0.038, 0.068, rx);
				float rebar_fade = smoothstep(0.45, 0.60, peel_field);
				float rebar_mask = clamp(max(rebar_h, rebar_v), 0.0, 1.0) * rebar_fade;
				vec3 rebar_col = mix(vec3(0.18, 0.13, 0.10), vec3(0.38, 0.37, 0.36), fine_n);
				under_alb = mix(under_alb, rebar_col, rebar_mask);
				under_rgh = mix(under_rgh, 0.38, rebar_mask);
				under_met = mix(0.04, 0.86, rebar_mask);
				if (near_detail) {
					bump_u += clamp(dx / 0.068, -1.0, 1.0) * rebar_v * rebar_fade * 1.8;
					bump_v += clamp(dy / 0.068, -1.0, 1.0) * rebar_h * rebar_fade * 1.8;
				}
			} else {
				// D) Fortress / Clavau stone / plinth: spalled gneiss blocks & widened stone-joint crevices
				vec4 vst = voronoi_stone(vec2(wall_u * 1.45, wp.y * 2.85));
				float stone_mask = smoothstep(0.03, 0.14, vst.x);
				float chip = hash21(vec2(floor(wall_u * 3.0), floor(wp.y * 4.0)));
				vec3 raw_gneiss = mix(vec3(0.22, 0.20, 0.17), vec3(0.34, 0.31, 0.26), mix(vst.y, chip, 0.35)) * mix(0.84, 1.12, fine_n);
				vec3 joint_dust = vec3(0.16, 0.14, 0.12);
				under_alb = mix(joint_dust, raw_gneiss, stone_mask);
				under_rgh = mix(0.96, 0.84, stone_mask);
				joint_fissure = (1.0 - stone_mask) * smoothstep(0.55, 0.92, peel_field);

				if (near_detail) {
					float edge_slope = (1.0 - stone_mask) * smoothstep(0.0, 0.07, vst.x);
					bump_u -= vst.z * edge_slope * mid_mask * 1.35;
					bump_v -= vst.w * edge_slope * mid_mask * 1.35;
				}
			}

			vec3 intact_alb = albedo;
			albedo = mix(intact_alb, under_alb, mid_mask);
			// Pale chalky exposed plaster edge right along the spall peel lip
			bool outer_already_stone = (v_pal_id == 0 || v_pal_id == 10 || v_pal_id == 19 || v_pal_id == 25 || v_pal_id == 26);
			if (!outer_already_stone) {
				albedo = mix(albedo, intact_alb * 0.72 + vec3(0.26, 0.25, 0.22), lip_band * 0.78);
			}
			rough = mix(rough, under_rgh, mid_mask);
			metal = mix(metal, under_met, mid_mask);

			// Natural combat soot halo starting just outside the peel lip + widened stone/mortar fissures
			float scorch = smoothstep(0.32, 0.84, peel_field) * (0.45 + 0.55 * spall_n);
			albedo *= mix(1.0, 0.30, scorch);
			albedo = mix(albedo, vec3(0.035, 0.032, 0.028), clamp(joint_fissure * 0.58 + deep_mask * 0.20, 0.0, 0.78));
			rough = mix(rough, 0.97, clamp(scorch * 0.75 + joint_fissure * 0.70, 0.0, 1.0));
			metal *= (1.0 - scorch * 0.55);

			if (near_detail) {
				bump_u += spall_du * lip_push;
				bump_v += spall_dv * lip_push;
			}
		} else if (dmg >= 0.015 && v_pal_id != 11 && !is_proc_win) {
			float far_soot = smoothstep(0.15, 0.85, dmg) * 0.45;
			albedo *= (1.0 - far_soot);
			rough = mix(rough, 0.95, far_soot);
		}

		// Apply view-space analytical normal perturbation cleanly inside mid_detail
		float detail_fade = near_detail ? (1.0 - smoothstep(32.0, 50.0, cam_dist)) : 0.0;
		if (detail_fade > 0.01 && (abs(bump_u) + abs(bump_v)) > 1e-4) {
			surf_world_normal = normalize(surf_world_normal - (t_u * bump_u + t_v * bump_v) * 0.42 * detail_fade);
			custom_normal = true;
		}
	} else {
		// Distant LOD1/LOD2 (> 100m): AA UV-driven CGA windows out to Lod1DistanceM (450m) on RcgaMesh,
		// or world-metric LOD2 facades when is_lod2 is true (never on RcgaMesh v_win_cols==0 piers).
		if (!is_lod2 && v_win_cols > 0) {
			if ((v_pal_id >= 2 && v_pal_id <= 6) && is_wall && v_edge_ao > 0.78) {
				float uv_win_fade = 1.0 - smoothstep(350.0, 450.0, cam_dist);
				if (uv_win_fade > 0.01) {
					float u_phase = v_uv.x * float(v_win_cols);
					float y_phase = v_uv.y / 3.1;
					float aa_u = clamp(fwidth(u_phase) * 1.1, 0.012, 0.24);
					float aa_y = clamp(fwidth(y_phase) * 1.1, 0.012, 0.24);
					float nyq = 1.0 - smoothstep(0.35, 0.72, max(fwidth(u_phase), fwidth(y_phase)));
					float col_u = fract(u_phase);
					float story_v = fract(y_phase);
					float win_u = smoothstep(0.26 - aa_u, 0.26 + aa_u, col_u) * (1.0 - smoothstep(0.74 - aa_u, 0.74 + aa_u, col_u));
					float win_y = smoothstep(0.28 - aa_y, 0.28 + aa_y, story_v) * (1.0 - smoothstep(0.78 - aa_y, 0.78 + aa_y, story_v));
					float win_m = win_u * win_y * nyq * uv_win_fade;
					albedo = mix(albedo, vec3(0.036, 0.056, 0.088), win_m);
					rough = mix(rough, 0.18, win_m);
					metal = mix(metal, 0.08, win_m);
					spec = mix(spec, 0.85, win_m);
				}
			}
		} else if (is_lod2 && is_wall) {
			vec3 wn = normalize(v_world_normal);
			vec2 wall_t = normalize(vec2(-wn.z, wn.x));
			float u_m = dot(wp.xz, wall_t);
			float y_m = wp.y;
			float b_seed = hash21(floor(wp.xz * 0.08) + vec2(float(v_pal_id) * 3.17, 1.3));

			if (v_pal_id == 19 || v_pal_id == 25 || v_pal_id == 0) {
				// Fortress / stone masonry exemption: coarse ashlar modulation, no apartment grid
				float s_u = u_m * 0.45 + b_seed * 0.7;
				float s_y = y_m * 1.10;
				float s_nyq = 1.0 - smoothstep(0.35, 0.75, max(fwidth(s_u), fwidth(s_y)));
				float course_n = hash21(vec2(floor(s_u), floor(s_y)));
				albedo *= mix(1.0, mix(0.86, 1.12, course_n), s_nyq * 0.75);
			} else if (v_pal_id == 9) {
				// Corrugated steel warehouse exemption: vertical ribbing + sparse clerestory band
				float rib_phase = u_m * 2.5;
				float rib_nyq = 1.0 - smoothstep(0.25, 0.65, fwidth(rib_phase));
				float rib = 0.5 + 0.5 * sin(rib_phase * 6.28318);
				albedo *= mix(1.0, mix(0.88, 1.10, rib), rib_nyq * 0.7);
				float cl_y = fract(y_m / 6.0);
				float aa_cl = clamp(fwidth(y_m / 6.0) * 1.1, 0.015, 0.22);
				float cl_nyq = 1.0 - smoothstep(0.35, 0.72, fwidth(y_m / 6.0));
				float cl_win = smoothstep(0.72 - aa_cl, 0.72 + aa_cl, cl_y) * (1.0 - smoothstep(0.88 - aa_cl, 0.88 + aa_cl, cl_y)) * cl_nyq;
				albedo = mix(albedo, vec3(0.05, 0.08, 0.11), cl_win * 0.85);
				rough = mix(rough, 0.28, cl_win);
			} else if ((v_pal_id >= 2 && v_pal_id <= 8) || v_pal_id == 10 || v_pal_id == 26) {
				// World-metric LOD2 Swiss facades (3.15m stories x 2.70m bays, fwidth AA)
				float plinth_clear = 1.0;
				if (has_dem_tex > 0.5) {
					float max_idx = dem_grid_res - 1.0;
					vec2 dem_uv = ((wp.xz + map_size * 0.5) / map_size * max_idx + 0.5) / dem_grid_res;
					float terrain_y = dem_min_y + textureLod(base_dem_tex, clamp(dem_uv, vec2(0.0), vec2(1.0)), 0.0).r * dem_scale_span;
					float h_local = max(0.0, wp.y - terrain_y);
					float plinth_m = 1.0 - smoothstep(0.65, 1.05, h_local);
					albedo *= mix(1.0, 0.68, plinth_m);
					rough = mix(rough, 0.92, plinth_m);
					plinth_clear = smoothstep(0.75, 1.05, h_local);
				}

				float u_phase = u_m / 2.70 + b_seed * 1.37;
				float y_phase = y_m / 3.15 + b_seed * 0.27;
				float fw_u = fwidth(u_phase);
				float fw_y = fwidth(y_phase);
				float aa_u = clamp(fw_u * 1.1, 0.015, 0.24);
				float aa_y = clamp(fw_y * 1.1, 0.015, 0.24);
				float nyq = 1.0 - smoothstep(0.32, 0.72, max(fw_u, fw_y));

				float fu = fract(u_phase);
				float fy = fract(y_phase);
				float band_w = (1.0 - smoothstep(0.18 - aa_y, 0.18 + aa_y, fy)) * smoothstep(0.0, aa_y, fy);
				albedo = mix(albedo, albedo + vec3(0.06), band_w * nyq * plinth_clear);

				float win_u = smoothstep(0.22 - aa_u, 0.22 + aa_u, fu) * (1.0 - smoothstep(0.78 - aa_u, 0.78 + aa_u, fu));
				float win_y = smoothstep(0.34 - aa_y, 0.34 + aa_y, fy) * (1.0 - smoothstep(0.82 - aa_y, 0.82 + aa_y, fy));
				float win_m = win_u * win_y * nyq * plinth_clear;

				vec3 view_dir_w = normalize(CAMERA_POSITION_WORLD - wp);
				float ndotv = clamp(dot(wn, view_dir_w), 0.0, 1.0);
				float fresnel = pow(1.0 - ndotv, 3.0);
				float top_reveal = smoothstep(0.68, 0.82, fy);
				vec3 glass_col = mix(vec3(0.05, 0.08, 0.11), vec3(0.025, 0.04, 0.06), top_reveal * 0.60);
				glass_col = mix(glass_col, vec3(0.16, 0.24, 0.36), fresnel * 0.35);

				albedo = mix(albedo, glass_col, win_m);
				rough = mix(rough, 0.28, win_m);
				metal = mix(metal, 0.06, win_m);
				spec = mix(spec, 0.75, win_m);
			}
		} else if (!is_flat_roof && v_world_normal.y >= 0.35 && (v_pal_id == 15 || v_pal_id == 16)) {
			// Sloped roof parapet / ridge contrast at drone distance
			float tile_p = dot(wp.xz, vec2(0.7071, 0.7071)) * 1.4;
			float tile_nyq = 1.0 - smoothstep(0.30, 0.70, fwidth(tile_p));
			float ridge_shade = mix(0.86, 1.08, clamp(v_world_normal.y, 0.35, 1.0));
			float course = 0.5 + 0.5 * cos(tile_p * 6.28318);
			albedo *= ridge_shade * mix(1.0, mix(0.90, 1.08, course), tile_nyq * 0.55);
		}
		if (v_pal_id == 11 && !is_solar_panel) {
			albedo = vec3(0.036, 0.056, 0.088);
			rough = 0.14;
			metal = 0.08;
			spec = 0.85;
		} else if (v_pal_id == 24 && v_world_normal.y > 0.75) {
			float dash = step(0.45, fract(v_uv.x / 6.0));
			float lane_w = step(abs(v_uv.y - 5.7), 0.10) + step(abs(v_uv.y - 15.3), 0.10);
			float edge_w = step(abs(v_uv.y - 1.55), 0.08) + step(abs(v_uv.y - 19.45), 0.08);
			float paint = clamp(dash * lane_w + edge_w, 0.0, 1.0);
			albedo = mix(albedo, vec3(0.78, 0.78, 0.76), paint);
			rough = mix(rough, 0.65, paint);
		}
		if (dmg >= 0.015 && v_pal_id != 11) {
			float far_soot = smoothstep(0.15, 0.85, dmg) * 0.45;
			albedo *= (1.0 - far_soot);
			rough = mix(rough, 0.95, far_soot);
		}
	}

	// Baked cavity/edge AO
	albedo *= mix(0.68, 1.04, v_edge_ao);

	if (rtd_weather_surface.x + rtd_weather_surface.y > 0.002 && v_pal_id != 11 && v_pal_id != 21 && v_pal_id != 28) {
		float roof_mask = smoothstep(0.45, 0.85, base_wn.y);
		if (roof_mask > 0.001) {
			float snow_alt = smoothstep(rtd_weather_surface.z - 90.0, rtd_weather_surface.z + 140.0, v_world_pos.y);
			float snow_mask = clamp(rtd_weather_surface.y, 0.0, 1.0) * smoothstep(0.48, 0.88, base_wn.y) * snow_alt;
			float wet = clamp(rtd_weather_surface.x, 0.0, 1.0) * roof_mask * (1.0 - snow_mask);
			if (base_wn.y > 0.85) {
				float pond_macro = value_noise(wp.xz * 0.055 + vec2(13.1, 7.4));
				float pond_n = pond_macro * 0.45 + value_noise(wp.xz * 0.16 + vec2(4.7, 11.2)) * 0.38 + value_noise(wp.xz * 0.48) * 0.17;
				float puddle = smoothstep(0.66, 0.80, pond_n) * smoothstep(0.42, 0.68, pond_macro) * wet * smoothstep(0.92, 0.99, base_wn.y);
				albedo *= mix(1.0, 0.78, wet * 0.80);
				rough = mix(rough, max(0.66, rough * 0.88), wet);
				if (puddle > 0.01) {
					surf_world_normal = normalize(mix(surf_world_normal, vec3(0.0, 1.0, 0.0), puddle * 0.45));
					custom_normal = true;
					albedo *= mix(1.0, 0.70, puddle);
					float aer_r = mix(0.24, 0.44, smoothstep(80.0, 260.0, cam_dist));
					rough = mix(rough, aer_r, puddle);
					spec = mix(spec, 0.60, puddle);
				}
			} else {
				albedo *= mix(1.0, 0.78, wet);
				rough *= mix(1.0, 0.72, wet);
			}
			albedo = mix(albedo, vec3(0.78, 0.82, 0.88), snow_mask * 0.92);
			rough = mix(rough, 0.78, snow_mask);
		}
	}

	if (custom_normal) {
		NORMAL = normalize((VIEW_MATRIX * vec4(surf_world_normal, 0.0)).xyz);
	}

	ALBEDO = albedo;
	METALLIC = metal;
	ROUGHNESS = rough;
	SPECULAR = spec;
	AO = surf_ao;
	AO_LIGHT_AFFECT = (v_pal_id == 1) ? 0.55 : 0.0;
	if (v_pal_id == 21 && dmg < 0.5) {
		EMISSION = vec3(1.85, 1.65, 1.10);
	}
}
