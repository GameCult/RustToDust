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
	else if (pal == 17) { albedo_lin = vec3(0.0760, 0.0932, 0.1122); metal = 0.18; rough = 0.68; }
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
	else { albedo_lin = vec3(0.5468, 0.5004, 0.4281); metal = 0.00; rough = 0.90; }
}

int infer_stratigraphy_from_palette(int pal) {
	if (pal == 1 || pal == 19 || pal == 25) {
		return 3; // Fortress / dry-stone
	}
	if (pal == 7 || pal == 8 || pal == 9 || pal == 20 || pal == 23 || pal == 24) {
		return 2; // Concrete / steel / bridge
	}
	if (pal == 26 || pal == 10 || pal == 0) {
		return 0; // Heritage moellons
	}
	return 1; // Swiss terracotta brick
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_uv = UV;
	v_zone_idx = int(clamp(floor(COLOR.r * 255.0 + 0.5), 0.0, 63.0));
	int pal_raw = int(clamp(floor(COLOR.g * 255.0 + 0.5), 0.0, 255.0));
	v_pal_id = clamp(pal_raw & 31, 0, 27);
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

	vec3 wp = v_world_pos;
	vec3 wn = normalize(v_world_normal);
	vec3 cam_d = wp - CAMERA_POSITION_WORLD;
	float cam_d2 = dot(cam_d, cam_d);
	float cam_dist = sqrt(cam_d2);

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
	bool ultra_near = cam_d2 <= 2500.0;  // 50m: sub-10cm stipple & fine stone grain
	bool near_detail = cam_d2 <= 7225.0; // 85m: plaster variation & normal relief
	bool strat_active = dmg >= 0.015 && cam_d2 <= 11025.0; // 105m: Valais stratigraphy peel
	bool mid_detail = cam_d2 <= 16900.0;   // 130m: full procedural facade/windows & plinth
	float detail_fade = near_detail ? (1.0 - smoothstep(55.0, 85.0, cam_dist)) : 0.0;
	bool is_wall = abs(wn.y) < 0.35;
	vec3 t_u = vec3(1.0, 0.0, 0.0);
	vec3 t_v = vec3(0.0, 0.0, 1.0);

	float h_local = 10.0;
	if (has_dem_tex > 0.5 && is_wall && mid_detail && v_pal_id != 11 && v_pal_id != 24 && v_pal_id != 18) {
		float max_idx = dem_grid_res - 1.0;
		vec2 dem_uv = ((wp.xz + map_size * 0.5) / map_size * max_idx + 0.5) / dem_grid_res;
		float terrain_y = dem_min_y + textureLod(base_dem_tex, clamp(dem_uv, vec2(0.0), vec2(1.0)), 0.0).r * dem_scale_span;
		h_local = max(0.0, wp.y - terrain_y);
	}

	if (mid_detail) {
		t_u = (abs(wn.y) > 0.85)
			? vec3(1.0, 0.0, 0.0)
			: normalize(cross(vec3(0.0, 1.0, 0.0), wn));
		t_v = normalize(cross(wn, t_u));
		float fine_n = (near_detail || strat_active) ? noise3d(wp * 2.6) : 0.5;
		float coarse_n = near_detail ? noise3d(wp * 0.28) : 0.5;
		float wall_u = dot(wp, t_u);
		float wall_v = dot(wp, t_v);
		bool is_proc_win = false;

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

		// 1. Multi-scale outer PBR surface synthesis & analytical relief
		if (v_pal_id == 0 || v_pal_id == 1 || v_pal_id == 10 || v_pal_id == 19 || v_pal_id == 26) {
			// Coursed dressed limestone / gneiss ashlar blocks
			float row = floor(wp.y * 2.35);
			float col_off = mod(row, 2.0) * 0.5;
			float block_u = fract(wall_u * 0.88 + col_off);
			float course_v = fract(wp.y * 2.35);
			float mortar_u = smoothstep(0.0, 0.055, block_u) * smoothstep(0.0, 0.055, 1.0 - block_u);
			float mortar_v = smoothstep(0.0, 0.075, course_v) * smoothstep(0.0, 0.075, 1.0 - course_v);
			float mortar = mortar_u * mortar_v;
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
			// Dry-stone vineyard retaining wall (pierres seches): irregular Voronoi gneiss coursing (<= 105m)
			if (cam_d2 <= 11025.0) {
				vec4 vst = voronoi_stone(vec2(wall_u * 1.45, wp.y * 2.85));
				float joint = smoothstep(0.03, 0.14, vst.x);
				float slab_tint = mix(0.72, 1.24, vst.y);
				albedo *= slab_tint * mix(0.40, 1.0, joint) * mix(0.88, 1.10, fine_n);
				rough = clamp(rough + (1.0 - joint) * 0.06, 0.62, 0.96);
				if (near_detail) {
					float edge_slope = (1.0 - joint) * smoothstep(0.0, 0.06, vst.x);
					bump_u -= vst.z * edge_slope * 1.2;
					bump_v -= vst.w * edge_slope * 1.2;
				}
			}
		} else if ((v_pal_id >= 2 && v_pal_id <= 6) || v_pal_id == 18) {
			// Valais roughcast lime crepi + subtle rainwater vertical streaking + floor stringcourse (<= 85m grain)
			if (near_detail) {
				albedo *= mix(0.91, 1.06, fine_n) * mix(0.88, 1.07, coarse_n);
				if (ultra_near) {
					vec3 st_nd = value_noise_deriv2(vec2(wall_u, wp.y) * 18.0);
					rough = clamp(rough + (st_nd.x - 0.5) * 0.14, 0.68, 0.94);
					bump_u += st_nd.y * 0.012;
					bump_v += st_nd.z * 0.012;
				}
			}

			// Honest exterior story floor-slab stringcourse groove every ~3.1m (exterior walls only)
			if (near_detail && is_wall && v_pal_id != 18) {
				float story_f = fract(v_uv.y / 3.1);
				float band = exp(-pow((story_f - 0.03) / 0.018, 2.0));
				albedo *= mix(1.0, 0.84, band * 0.55);
				bump_v += (story_f - 0.03) * band * 2.4;
			}

			// Procedural multi-story recessed window grid on solid urban WallBays (smoothly fades sub-pixel detail 105..130m)
			if (is_wall && v_pal_id != 18 && v_win_cols > 0 && v_edge_ao > 0.78) {
				if (h_local < 0.78) {
					// Distinct urban stone base plinth course (bottom 0.78m)
					albedo *= mix(vec3(0.68, 0.65, 0.60), vec3(0.52, 0.49, 0.44), fine_n);
					rough = 0.92;
					if (near_detail && h_local > 0.70) {
						bump_v += 0.45;
					}
				} else {
					float win_detail_fade = 1.0 - smoothstep(105.0, 130.0, cam_dist);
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
						float fresnel = 0.04 + 0.96 * pow(1.0 - ndotv, 5.0);
						vec3 refl_w = reflect(-view_dir_w, wn);
						vec3 sky_refl = mix(vec3(0.14, 0.22, 0.34), vec3(0.38, 0.56, 0.84), clamp(refl_w.y * 0.8 + 0.38, 0.0, 1.0));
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
			// Board-formed concrete with lift tie-seams & fine aggregate grain
			float lift = smoothstep(0.0, 0.045, fract(wp.y * 0.42));
			float tie = smoothstep(0.02, 0.06, length(vec2(fract(wall_u * 0.5) - 0.5, fract(wp.y * 0.42) - 0.5)));
			float agg = near_detail ? noise3d(wp * 9.0) : 0.5;
			albedo *= mix(0.82, 1.0, lift) * mix(0.68, 1.0, tie) * mix(0.88, 1.10, agg);
			rough = clamp(rough + (agg - 0.5) * 0.14, 0.65, 0.94);
			if (near_detail) {
				bump_v += (1.0 - lift) * 0.25;
			}
		} else if (v_pal_id == 9) {
			// Industrial corrugated steel siding
			float phase = wall_u * 16.0;
			float rib = 0.5 + 0.5 * sin(phase);
			albedo *= mix(0.80, 1.14, rib) * mix(0.94, 1.05, coarse_n);
			rough = clamp(rough + (1.0 - rib) * 0.16, 0.28, 0.80);
			if (near_detail) {
				bump_u += cos(phase) * 0.55;
			}
		} else if (v_pal_id == 15 || v_pal_id == 16) {
			// Terracotta roof tiles (pal 15) / Alpine lauzes stone shingles (pal 16)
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
			// Honest window relief & high-Fresnel Alpine sky-reflecting dark glass (fades mullion detail 105..130m)
			float win_detail_fade = 1.0 - smoothstep(105.0, 130.0, cam_dist);
			bool has_win_uv = (abs(dFdx(v_uv.x)) + abs(dFdy(v_uv.y))) > 1e-6;
			float frame_mask = 0.0;
			if (has_win_uv && is_wall && win_detail_fade > 0.01) {
				// All 4 sides (left, right, bottom, top) normalized in [0..1] x [0..1]
				float ex = min(v_uv.x, 1.0 - v_uv.x);
				float ey = min(v_uv.y, 1.0 - v_uv.y);
				float reveal_ao = mix(1.0, mix(0.36, 1.0, smoothstep(0.015, 0.11, ex) * smoothstep(0.015, 0.13, ey)), win_detail_fade);
				albedo *= reveal_ao;

				// 4-sided casement border + multi-column mullions + upper transom bar
				float outer_bar = step(ex, 0.055) + step(ey, 0.065);
				float sub_u = fract(v_uv.x * float(max(1, v_win_cols)));
				float mullion_v = (v_win_cols <= 1)
					? step(abs(v_uv.x - 0.5), 0.032)
					: step(min(sub_u, 1.0 - sub_u), 0.042);
				float transom_h = step(abs(v_uv.y - 0.66), 0.030);
				frame_mask = clamp(outer_bar + mullion_v + transom_h, 0.0, 1.0) * win_detail_fade;
			}

			vec3 view_dir_w = normalize(CAMERA_POSITION_WORLD - wp);
			float ndotv = clamp(dot(wn, view_dir_w), 0.0, 1.0);
			float fresnel = 0.04 + 0.96 * pow(1.0 - ndotv, 5.0);
			vec3 refl_w = reflect(-view_dir_w, wn);
			vec3 sky_refl = mix(vec3(0.14, 0.22, 0.34), vec3(0.38, 0.56, 0.84), clamp(refl_w.y * 0.8 + 0.38, 0.0, 1.0));
			float pane_var = near_detail ? noise3d(wp * 0.75) : 0.5;
			vec3 glass_col = albedo * mix(0.85, 1.25, pane_var);
			glass_col = mix(glass_col, sky_refl, fresnel * 0.72);
			glass_col = mix(vec3(0.036, 0.056, 0.088), glass_col, win_detail_fade);
			rough = mix(0.14, 0.06, win_detail_fade);
			spec = mix(0.85, 0.92, win_detail_fade);

			// Shattered glass cracks when the bay takes damage (<= 105m)
			if (strat_active && dmg > 0.12) {
				float shard = 1.0 - smoothstep(0.0, 0.06, abs(noise3d(wp * 7.5) - 0.5));
				float hole = smoothstep(0.25, 0.65, dmg * 1.15 + (fine_n - 0.5) * 0.35);
				glass_col = mix(glass_col, vec3(0.006, 0.007, 0.009), hole * 0.85);
				glass_col = mix(glass_col, vec3(0.32, 0.35, 0.38), shard * (1.0 - hole) * 0.55);
				rough = mix(rough, 0.92, clamp(hole + shard * 0.6, 0.0, 1.0));
				spec = mix(spec, 0.12, hole);
				metal *= (1.0 - hole);
			}

			vec3 mullion_col = vec3(0.15, 0.14, 0.13);
			albedo = mix(glass_col, mullion_col, frame_mask);
			rough = mix(rough, 0.58, frame_mask);
			metal = mix(metal, 0.05, frame_mask);
			spec = mix(spec, 0.35, frame_mask);
		} else if (v_pal_id >= 12 && v_pal_id <= 14) {
			// Traditional Valais louvered timber shutters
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

		// Base-of-wall contact dampness & mineral grime (bottom 1.25m above terrain)
		if (has_dem_tex > 0.5 && is_wall && v_pal_id != 11 && v_pal_id != 24) {
			float damp = (1.0 - smoothstep(0.0, 1.25, h_local)) * mix(0.65, 1.0, coarse_n);
			albedo *= mix(vec3(1.0), vec3(0.62, 0.65, 0.58), damp * 0.78);
			rough = mix(rough, 0.94, damp * 0.65);
		}

		// 2. Blast-peeled Valais construction stratigraphy (strictly skipped when dmg < 0.015 or dist > 105m)
		if (strat_active && v_pal_id != 11 && !is_proc_win) {
			float strat_fade = 1.0 - smoothstep(85.0, 105.0, cam_dist);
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
			bool outer_already_stone = (v_pal_id == 0 || v_pal_id == 1 || v_pal_id == 10 || v_pal_id == 19 || v_pal_id == 25 || v_pal_id == 26);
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
			// Between 105m and 130m: cheap soot tint without Voronoi/fBm
			float far_soot = smoothstep(0.15, 0.85, dmg) * 0.45;
			albedo *= (1.0 - far_soot);
			rough = mix(rough, 0.95, far_soot);
		}
	} else {
		// Distant LOD2 (> 130m): crisp cheap window grid + road lines + soot tint (zero procedural noise/Voronoi/fBm)
		if ((v_pal_id >= 2 && v_pal_id <= 6) && is_wall && v_win_cols > 0 && v_edge_ao > 0.78) {
			float col_u = fract(v_uv.x * float(v_win_cols));
			float story_v = fract(v_uv.y / 3.1);
			if (col_u > 0.26 && col_u < 0.74 && story_v > 0.28 && story_v < 0.78) {
				albedo = vec3(0.036, 0.056, 0.088);
				rough = 0.14;
				metal = 0.08;
				spec = 0.85;
			}
		} else if (v_pal_id == 11) {
			albedo = vec3(0.036, 0.056, 0.088);
			rough = 0.14;
			metal = 0.08;
			spec = 0.85;
		} else if (v_pal_id == 24 && wn.y > 0.75) {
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

	// Apply view-space analytical normal perturbation cleanly
	if (detail_fade > 0.01 && (abs(bump_u) + abs(bump_v)) > 1e-4) {
		vec3 perturbed_wn = normalize(wn - (t_u * bump_u + t_v * bump_v) * 0.42 * detail_fade);
		NORMAL = normalize((VIEW_MATRIX * vec4(perturbed_wn, 0.0)).xyz);
	}

	// Baked cavity/edge AO
	albedo *= mix(0.68, 1.04, v_edge_ao);

	ALBEDO = albedo;
	METALLIC = metal;
	ROUGHNESS = rough;
	SPECULAR = spec;
	if (v_pal_id == 21 && dmg < 0.5) {
		EMISSION = vec3(1.85, 1.65, 1.10);
	}
}
