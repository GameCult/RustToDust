// Shared Sion Building PBR + Abandoned Dark Interior Mapping + Weathering + Stratigraphy module (Cut 19b-1).
// Included by both sion_building.gdshader (enable_damage_peel=true) and sion_building_intact.gdshader (false).
// Expects the including shader to declare:
//   base_dem_tex, has_dem_tex, dem_min_y, dem_scale_span, dem_grid_res, map_size, is_lod2
//   valere_{albedo,normal,orm,height_joint}_tex, has_valere_tex
//   pbr_{albedo,normal,ormh}_tex, pbr_layer_means[10], pbr_layer_scales[10], has_pbr_array
//   building_quality_tier (0.0=Medium, 1.0=High, 2.0=Ultra)
//   global uniform vec4 rtd_weather_surface, rtd_lighting_env

float hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
	return fract(p.x * p.y);
}

float hash31(vec3 p) {
	p = fract(p * vec3(0.1031, 0.1030, 0.0973));
	p += dot(p, p.yxz + 33.33);
	return fract((p.x + p.y) * p.z);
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
	else if (pal == 11) { albedo_lin = vec3(0.0120, 0.0190, 0.0300); metal = 0.08; rough = 0.07; }
	else if (pal == 12) { albedo_lin = vec3(0.0078, 0.0474, 0.0132); metal = 0.02; rough = 0.62; }
	else if (pal == 13) { albedo_lin = vec3(0.2578, 0.0112, 0.0078); metal = 0.02; rough = 0.62; }
	else if (pal == 14) { albedo_lin = vec3(0.0561, 0.0230, 0.0078); metal = 0.02; rough = 0.66; }
	else if (pal == 15) { albedo_lin = vec3(0.1650, 0.0440, 0.0200); metal = 0.02; rough = 0.78; }
	else if (pal == 16) { albedo_lin = vec3(0.0433, 0.0561, 0.0707); metal = 0.04; rough = 0.74; }
	else if (pal == 17) { albedo_lin = vec3(0.082, 0.088, 0.096); metal = 0.03; rough = 0.86; }
	else if (pal == 18) { albedo_lin = vec3(0.5468, 0.5004, 0.4281); metal = 0.00; rough = 0.90; }
	else if (pal == 19) { albedo_lin = vec3(0.0395, 0.0300, 0.0242); metal = 0.02; rough = 0.95; }
	else if (pal == 20) { albedo_lin = vec3(0.2961, 0.3304, 0.3813); metal = 0.76; rough = 0.42; }
	else if (pal == 21) { albedo_lin = vec3(0.5500, 0.6200, 0.7000); metal = 0.05; rough = 0.18; }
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

// Maps v_pal_id to BuildingPbrLibrary 10-layer index (-1 when non-PBR special surface).
int resolve_building_pbr_layer(int pal, bool is_flat_roof, bool is_wall, out float direct_pbr_w, out float n_strength) {
	direct_pbr_w = 0.28;
	n_strength = 1.0;
	if (is_flat_roof) {
		direct_pbr_w = 0.62;
		n_strength = 0.85;
		return 8; // 08_bitumen_roof
	}
	if ((pal >= 2 && pal <= 6) || pal == 18) {
		direct_pbr_w = 0.34;
		n_strength = 1.15;
		return 0; // 00_crepis_plaster
	}
	if (pal == 25) {
		direct_pbr_w = 0.68;
		n_strength = 1.15;
		return 1; // 01_valais_moellons
	}
	if (pal == 0 || pal == 10 || pal == 19 || pal == 26) {
		direct_pbr_w = (pal == 19) ? 0.24 : 0.56;
		n_strength = 1.08;
		return 2; // 02_limestone_ashlar
	}
	if (pal == 7 || pal == 8) {
		direct_pbr_w = 0.65;
		n_strength = 0.95;
		return 4; // 04_board_concrete
	}
	if (pal == 24) {
		direct_pbr_w = is_wall ? 0.58 : 0.48;
		n_strength = 0.90;
		return is_wall ? 4 : 8; // concrete bridge piers / asphalt bridge deck
	}
	if (pal == 9 || pal == 20 || pal == 23) {
		direct_pbr_w = (pal == 9) ? 0.50 : 0.34;
		n_strength = (pal == 9) ? 1.15 : 0.72;
		return 5; // 05_corrugated_metal
	}
	if (pal == 15) {
		direct_pbr_w = 0.65;
		n_strength = 1.12;
		return 6; // 06_clay_roof_tiles
	}
	if (pal == 16) {
		direct_pbr_w = 0.65;
		n_strength = 1.12;
		return 7; // 07_slate_roof_lauzes
	}
	if (pal == 17) {
		direct_pbr_w = 0.65;
		n_strength = 0.90;
		return 8; // 08_bitumen_roof
	}
	if (pal >= 12 && pal <= 14) {
		direct_pbr_w = 0.22;
		n_strength = 1.05;
		return 9; // 09_weathered_timber
	}
	if (pal == 27) {
		direct_pbr_w = 0.16;
		n_strength = 0.75;
		return 0;
	}
	if (pal == 1 && has_valere_tex <= 0.5) {
		direct_pbr_w = 0.65;
		n_strength = 1.15;
		return 1;
	}
	return -1;
}

void sample_building_pbr_layer(
	int layer,
	vec2 uv_m,
	vec2 ddx_m,
	vec2 ddy_m,
	out vec3 out_alb,
	out vec2 out_n_rg,
	out vec4 out_ormh
) {
	float sc = max(0.25, pbr_layer_scales[layer]);
	vec2 uv = uv_m / sc;
	vec2 ddx = ddx_m / sc;
	vec2 ddy = ddy_m / sc;
	float fl = float(layer);
	out_alb = textureGrad(pbr_albedo_tex, vec3(uv, fl), ddx, ddy).rgb;
	out_n_rg = textureGrad(pbr_normal_tex, vec3(uv, fl), ddx, ddy).xy;
	out_ormh = textureGrad(pbr_ormh_tex, vec3(uv, fl), ddx, ddy);
}

vec3 blend_luminance_anchored_albedo(vec3 pal_albedo, vec3 pbr_alb, int layer, float direct_pbr_weight) {
	vec3 layer_mean = max(pbr_layer_means[layer], vec3(0.035));
	float pbr_lum = dot(pbr_alb, vec3(0.2126, 0.7152, 0.0722));
	float mean_lum = max(0.04, dot(layer_mean, vec3(0.2126, 0.7152, 0.0722)));
	float lum_ratio = clamp(pbr_lum / mean_lum, 0.45, 1.85);
	vec3 rgb_ratio = clamp(pbr_alb / max(layer_mean, vec3(0.06)), vec3(0.70), vec3(1.40));
	vec3 detail_ratio = mix(vec3(lum_ratio), rgb_ratio, 0.25);
	return mix(pal_albedo * detail_ratio, pbr_alb, direct_pbr_weight);
}

vec3 apply_tangent_normal_rg(vec3 t_u, vec3 t_v, vec3 wn, vec2 n_rg, float strength) {
	vec2 xy = (n_rg * 2.0 - 1.0) * strength;
	float z = sqrt(max(0.08, 1.0 - clamp(dot(xy, xy), 0.0, 0.92)));
	return normalize(t_u * xy.x + t_v * xy.y + wn * z);
}

void apply_flat_roof_overlays(
	vec3 wp,
	vec3 wn,
	float cam_dist,
	int pal_id,
	bool lod2_flag,
	float edge_ao,
	inout vec3 albedo,
	inout float metal,
	inout float rough,
	inout float spec,
	inout vec3 out_world_normal
) {
	if (lod2_flag && pal_id >= 2 && pal_id <= 9) {
		albedo = mix(albedo, vec3(0.082, 0.088, 0.096), 0.75);
		metal = 0.03;
		spec = 0.36;
	} else if (pal_id == 15 || pal_id == 16) {
		albedo = mix(albedo, vec3(0.092, 0.096, 0.100), 0.65);
		metal = 0.03;
		spec = 0.36;
	} else {
		spec = 0.36;
	}

	// Macro drainage stains (12-35m scale)
	float n_macro = value_noise(wp.xz * 0.075);
	float n_stain = value_noise(wp.xz * 0.24 + vec2(17.3, 9.1));
	albedo *= mix(0.76, 1.14, n_macro * 0.60 + n_stain * 0.40);
	rough = clamp(rough + (n_macro - 0.5) * 0.12, 0.66, 0.96);

	// Per-building flat roof subtype: gravel ballast vs standing-seam/bitumen roll membrane
	float roof_type = hash21(floor(wp.xz * 0.035));
	float b_orient = step(0.5, hash21(floor(wp.xz * 0.04)));
	vec2 seam_p = mix(wp.xz, wp.zx, b_orient);

	if (pal_id == 17 && roof_type < 0.45) {
		// Weathered alpine gravel ballast roof
		float gravel_hi = value_noise(wp.xz * 4.8);
		float gravel_lo = value_noise(wp.xz * 1.3 + vec2(5.1, 13.7));
		float g_nyq = 1.0 - smoothstep(45.0, 140.0, cam_dist);
		vec3 gravel_col = mix(vec3(0.115, 0.112, 0.106), vec3(0.205, 0.198, 0.186), gravel_hi * 0.55 + gravel_lo * 0.45);
		albedo = mix(albedo, gravel_col, 0.55 * mix(0.55, 1.0, g_nyq));
		rough = mix(rough, 0.93, 0.75);
		metal = 0.02;
		spec = 0.26;
	} else {
		// Bitumen membrane / standing-seam ribs (0.75m or 1.0m strips + 8.0m cross-laps, Nyquist AA)
		bool is_standing_seam = (pal_id == 17 && roof_type >= 0.72);
		float pitch = is_standing_seam ? 0.65 : 1.0;
		float seam_u = seam_p.x / pitch;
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
		float strip_m = (1.0 - smoothstep(0.028 - aa_u, 0.028 + aa_u, edge_u)) * seam_nyq_u;
		float cross_m = (1.0 - smoothstep(0.008 - aa_v, 0.008 + aa_v, edge_v)) * seam_nyq_v;
		float seam_m = clamp(max(strip_m, cross_m), 0.0, 1.0);
		if (is_standing_seam) {
			albedo = mix(albedo, vec3(0.145, 0.155, 0.168), 0.38);
			albedo *= mix(1.0, 0.68, strip_m);
			metal = mix(0.22, 0.42, strip_m);
			rough = mix(0.58, 0.42, strip_m);
		} else {
			albedo *= mix(1.0, 0.66, seam_m);
			rough = mix(rough, 0.50, seam_m);
		}

		float roll_fade = 1.0 - smoothstep(180.0, 300.0, cam_dist);
		if (roll_fade > 0.01) {
			float roll_slope = (smoothstep(0.0, 0.06, fu) - smoothstep(0.94, 1.0, fu)) * seam_nyq_u * (is_standing_seam ? 0.18 : 0.09) * roll_fade;
			vec2 n_pert = mix(vec2(roll_slope, 0.0), vec2(0.0, roll_slope), b_orient);
			out_world_normal = normalize(vec3(out_world_normal.x - n_pert.x, out_world_normal.y, out_world_normal.z - n_pert.y));
		}
	}

	// Parapet coping / perimeter flashing contrast along roof edges
	if (pal_id == 17) {
		float parapet_edge = 1.0 - smoothstep(0.76, 0.90, edge_ao);
		if (parapet_edge > 0.01) {
			albedo = mix(albedo, vec3(0.23, 0.24, 0.25), parapet_edge * 0.35);
			rough = mix(rough, 0.62, parapet_edge * 0.35);
		}
	}
}

void apply_pitched_roof_detail(
	vec2 uv_m,
	vec3 wp,
	vec3 base_wn,
	vec3 t_u,
	vec3 t_v,
	float cam_dist,
	int pal_id,
	float edge_ao,
	inout vec3 albedo,
	inout float metal,
	inout float rough,
	inout float spec,
	inout vec3 surf_world_normal,
	inout bool custom_normal
) {
	// Tile-course lap shadow + staggered tile seams + weathered zinc ridge/hip flashing
	float course_pitch = (pal_id == 15) ? 0.34 : 0.28;
	float tile_pitch = (pal_id == 15) ? 0.22 : 0.30;
	float cy = uv_m.y / course_pitch;
	float row_id = floor(cy);
	float fy = fract(cy);
	float cx = (uv_m.x + mod(row_id, 2.0) * (tile_pitch * 0.5)) / tile_pitch;
	float fx = fract(cx);

	float fw_y = fwidth(cy);
	float fw_x = fwidth(cx);
	float nyq_y = 1.0 - smoothstep(0.32, 0.72, fw_y);
	float nyq_x = 1.0 - smoothstep(0.32, 0.72, fw_x);
	float detail_fade = 1.0 - smoothstep(140.0, 280.0, cam_dist);

	// Horizontal course lap shadow (dark lip under each overlapping tile course)
	float lap_shadow = (1.0 - smoothstep(0.0, 0.20, fy)) * nyq_y * detail_fade;
	float joint_x = (1.0 - smoothstep(0.0, 0.09, min(fx, 1.0 - fx))) * nyq_x * detail_fade;
	// Subtle per-tile color/weathering variation
	float tile_var = hash21(vec2(floor(cx), row_id));
	albedo *= mix(0.91, 1.09, tile_var * nyq_x * detail_fade + 0.5 * (1.0 - nyq_x * detail_fade));
	albedo *= mix(1.0, 0.64, lap_shadow * 0.72);
	albedo *= mix(1.0, 0.80, joint_x * 0.55);

	// Moss / alpine weathering along shaded eaves
	float moss_n = value_noise(wp.xz * 0.32 + vec2(3.7, 11.9));
	float moss_m = smoothstep(0.58, 0.86, moss_n) * (1.0 - smoothstep(0.72, 0.94, edge_ao)) * 0.28;
	albedo = mix(albedo, vec3(0.08, 0.10, 0.055), moss_m);
	rough = clamp(mix(rough, 0.92, moss_m), 0.45, 0.96);

	// Subtle weathered zinc ridge / hip flashing shimmer near shallow ridge crests
	float ridge_crest = smoothstep(0.84, 0.96, base_wn.y) * smoothstep(0.86, 0.98, edge_ao);
	if (ridge_crest > 0.01) {
		albedo = mix(albedo, vec3(0.24, 0.26, 0.28), ridge_crest * 0.42);
		metal = mix(metal, 0.42, ridge_crest * 0.42);
		rough = mix(rough, 0.46, ridge_crest * 0.42);
		spec = mix(spec, 0.58, ridge_crest * 0.42);
	}

	if (cam_dist < 110.0 && nyq_y > 0.05) {
		float lap_slope = ((1.0 - smoothstep(0.0, 0.18, fy)) * 0.55 - 0.10) * nyq_y * (1.0 - smoothstep(65.0, 110.0, cam_dist));
		surf_world_normal = normalize(surf_world_normal - t_v * (lap_slope * 0.30));
		custom_normal = true;
	}
}

vec3 pick_swiss_store_color(int bldg_slot, float w_seed, int facade_style) {
	if (facade_style == 2) {
		// Modern Vissigen concrete lamellenstoren: matte slate/charcoal/pewter aluminum
		float tone = hash21(vec2(float(bldg_slot), 53.1));
		vec3 base_c = mix(vec3(0.14, 0.15, 0.165), vec3(0.24, 0.25, 0.265), tone);
		return base_c * mix(0.92, 1.08, fract(w_seed * 11.7));
	}
	// 13 Rue des Rochers Valais residential stores: sage green, warm dusty beige, matte slate grey
	float pal_r = hash21(vec2(float(bldg_slot), 41.7));
	vec3 c;
	if (pal_r < 0.42) {
		c = vec3(0.21, 0.29, 0.16); // muted Valais sage green
	} else if (pal_r < 0.74) {
		c = vec3(0.37, 0.33, 0.25); // dusty warm beige / sand
	} else {
		c = vec3(0.19, 0.21, 0.22); // matte slate grey
	}
	return c * mix(0.90, 1.09, fract(w_seed * 13.1));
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

// Single-pass Abandoned Dark Hollow Interior Mapping (Section 4.3 + Fork #1 Option A).
// Strictly cold/desaturated dark hollow rooms with ZERO warm apartment glow (EMISSION = 0).
void eval_abandoned_window_pane(
	vec3 wp,
	vec3 cam_world_pos,
	vec3 wn,
	vec3 t_u,
	vec3 t_v,
	float wx,
	float wy,
	float w_seed,
	float cam_dist,
	float max_im_dist,
	float win_detail_fade,
	float reveal_ao,
	bool is_blast_broken,
	float blast_hole,
	float night_f,
	float overcast_dim,
	out vec3 out_col,
	out float out_rough,
	out float out_metal,
	out float out_spec
) {
	vec3 view_dir_w = normalize(cam_world_pos - wp);
	float ndotv = clamp(dot(wn, view_dir_w), 0.0, 1.0);
	float f1 = 1.0 - ndotv;
	float f2 = f1 * f1;
	float fresnel = 0.04 + 0.96 * f2 * f2 * f1;
	float refl_y = 2.0 * ndotv * wn.y - view_dir_w.y;
	float refl_t = clamp(refl_y * 0.8 + 0.38, 0.0, 1.0);

	// Dynamic sky reflection coupled to rtd_lighting_env (NEVER bright noon blue at night!)
	vec3 sky_day = mix(vec3(0.14, 0.22, 0.34), vec3(0.38, 0.56, 0.84), refl_t) * mix(0.45, 1.0, overcast_dim);
	vec3 sky_night = mix(vec3(0.012, 0.020, 0.036), vec3(0.045, 0.072, 0.120), refl_t);
	vec3 sky_refl = mix(sky_day, sky_night, night_f);

	vec3 room_col = vec3(0.012, 0.015, 0.018) * mix(0.80, 1.20, fract(w_seed * 5.3));
	float im_fade = (1.0 - smoothstep(max_im_dist * 0.72, max_im_dist, cam_dist)) * win_detail_fade;

	if (im_fade > 0.01) {
		vec3 R = -view_dir_w; // incoming ray into room (dot(R, N) < 0)
		vec2 room_uv = vec2((wx + 0.35) / 1.70, (wy + 0.25) / 1.50);
		vec3 dir = vec3(
			dot(R, t_u) / 1.70,
			dot(R, t_v) / 1.50,
			max(1e-4, dot(R, -wn)) / 2.60
		);
		float dx_s = (abs(dir.x) < 1e-4) ? (dir.x >= 0.0 ? 1e-4 : -1e-4) : dir.x;
		float dy_s = (abs(dir.y) < 1e-4) ? (dir.y >= 0.0 ? 1e-4 : -1e-4) : dir.y;
		vec3 t_planes = vec3(
			((dx_s >= 0.0 ? 1.0 : 0.0) - room_uv.x) / dx_s,
			((dy_s >= 0.0 ? 1.0 : 0.0) - room_uv.y) / dy_s,
			1.0 / dir.z
		);
		float t_hit = min(min(t_planes.x, t_planes.y), t_planes.z);
		vec3 p_hit = clamp(vec3(room_uv, 0.0) + dir * t_hit, vec3(0.0), vec3(1.0));

		float corner_ao = mix(
			0.28,
			1.0,
			smoothstep(0.0, 0.22, p_hit.x) * smoothstep(1.0, 0.78, p_hit.x)
				* smoothstep(0.0, 0.20, p_hit.y) * smoothstep(1.0, 0.80, p_hit.y)
		) * mix(1.0, 0.38, p_hit.z);

		vec3 surf_col;
		if (p_hit.y >= 0.996) {
			// Concrete slab ribs ceiling
			surf_col = mix(0.75, 1.0, step(0.10, fract(p_hit.z * 3.0))) * vec3(0.028, 0.029, 0.030);
		} else if (p_hit.y <= 0.004) {
			// Dark concrete floor
			surf_col = vec3(0.012, 0.013, 0.013);
		} else if (p_hit.z >= 0.996) {
			// Rear wall with 35% hollow dark doorway cutout
			float has_door = step(0.65, fract(w_seed * 19.1));
			float in_door = step(0.38, p_hit.x) * step(p_hit.x, 0.62) * step(p_hit.y, 0.78) * has_door;
			surf_col = mix(vec3(0.024, 0.025, 0.024), vec3(0.004, 0.005, 0.006), in_door);
		} else {
			// Stripped plaster side walls
			surf_col = vec3(0.020, 0.020, 0.019);
		}
		// Subtle ambient darkening at night inside unlit interiors
		surf_col *= mix(1.0, 0.38, night_f) * corner_ao;

		// Half-drawn / skewed Venetian blinds at z = 0.08 (42% of rooms)
		if (fract(w_seed * 13.7) < 0.42 && p_hit.z >= 0.08) {
			vec2 p_blind = room_uv + dir.xy * (0.08 / dir.z);
			float tilt = (fract(w_seed * 31.3) - 0.5) * 0.05;
			float blind_drop = 0.30 + 0.52 * fract(w_seed * 7.9);
			if (p_blind.x > 0.02 && p_blind.x < 0.98 && p_blind.y < 0.99 && (p_blind.y + p_blind.x * tilt) > (1.0 - blind_drop)) {
				float slat_shade = mix(0.55, 1.0, 0.5 + 0.5 * sin(p_blind.y * 85.0));
				vec3 blind_col = vec3(0.045, 0.046, 0.044) * slat_shade * mix(1.0, 0.42, night_f);
				surf_col = blind_col;
			}
		}

		room_col = mix(room_col, surf_col, im_fade);
	}

	room_col *= reveal_ao;

	// Dusty corner grime around sill & edges
	float dust = clamp(1.0 - smoothstep(0.0, 0.22, min(wx, 1.0 - wx)) * smoothstep(0.0, 0.25, wy), 0.0, 0.65);
	float glass_rough = mix(0.07, 0.36, dust);
	float glass_spec = mix(0.92, 0.55, dust);
	float glass_metal = 0.08;

	// Pre-broken (12%) or blast-shattered window void with jagged pale glass shards near rim (disabled when w_seed < 0)
	bool is_pre_broken = (w_seed >= 0.0) && (fract(w_seed * 29.3) > 0.88);
	float edge_d = min(min(wx, 1.0 - wx), min(wy, 1.0 - wy));
	float jagged = edge_d + (value_noise(vec2(wx * 9.0 + w_seed * 17.0, wy * 9.0)) - 0.5) * 0.08;
	float shard_rim = 1.0 - smoothstep(0.04, 0.11, jagged);

	float broken_hole = 0.0;
	if (is_pre_broken) {
		broken_hole = 1.0 - shard_rim;
	}
	if (is_blast_broken) {
		broken_hole = max(broken_hole, blast_hole * (1.0 - shard_rim * 0.65));
	}

	float eff_fresnel = fresnel * (1.0 - dust * 0.55) * mix(1.0, shard_rim, broken_hole);
	vec3 glass_col = mix(room_col, sky_refl, clamp(eff_fresnel * 0.78, 0.0, 0.88));
	// Dust film scattering near sill corners
	vec3 dust_col = mix(vec3(0.065, 0.064, 0.058), vec3(0.012, 0.014, 0.018), night_f);
	glass_col = mix(glass_col, dust_col, dust * 0.32 * (1.0 - broken_hole));

	if (broken_hole > 0.01) {
		// Deep raw unlit void inside broken opening, crisp glass shard edge glint on rim
		vec3 void_col = room_col * 0.45 + vec3(0.004, 0.005, 0.006);
		glass_col = mix(glass_col, void_col, broken_hole * 0.88);
		float shard_line = smoothstep(0.02, 0.055, jagged) * (1.0 - smoothstep(0.055, 0.10, jagged));
		vec3 shard_col = mix(vec3(0.24, 0.27, 0.30), vec3(0.05, 0.06, 0.08), night_f);
		glass_col = mix(glass_col, shard_col, shard_line * 0.55 * step(0.05, broken_hole + (is_pre_broken ? 0.5 : 0.0)));
		glass_rough = mix(glass_rough, 0.92, broken_hole);
		glass_spec = mix(glass_spec, 0.12, broken_hole);
		glass_metal *= (1.0 - broken_hole);
	}

	vec3 far_glass = mix(vec3(0.028, 0.042, 0.064) * mix(0.55, 1.0, overcast_dim), vec3(0.006, 0.009, 0.014), night_f);
	out_col = mix(far_glass, glass_col, win_detail_fade);
	out_rough = mix(0.16, glass_rough, win_detail_fade);
	out_metal = glass_metal;
	out_spec = mix(0.82, glass_spec, win_detail_fade);
}

void eval_sion_building_fragment(
	vec3 wp,
	vec3 base_wn,
	vec2 uv,
	int pal_id,
	int has_win,
	int facade_style,
	float edge_ao,
	int zone_idx,
	int bldg_slot,
	float dmg,
	int strat_id,
	bool enable_damage_peel,
	vec3 cam_world_pos,
	out vec3 out_albedo,
	out float out_metal,
	out float out_rough,
	out float out_spec,
	out float out_ao,
	out vec3 out_world_normal,
	out bool out_custom_normal,
	out vec3 out_emission,
	out float out_terrain_y
) {
	vec3 albedo;
	float metal;
	float rough;
	get_palette_pbr(pal_id, albedo, metal, rough);
	float spec = (pal_id == 11) ? 0.92 : 0.42;
	float surf_ao = 1.0;
	out_emission = vec3(0.0);

	vec3 cam_d = wp - cam_world_pos;
	float cam_d2 = dot(cam_d, cam_d);
	float cam_dist = sqrt(cam_d2);
	vec3 surf_world_normal = base_wn;
	bool custom_normal = false;

	float night_f = clamp(rtd_lighting_env.x, 0.0, 1.0);
	float overcast_dim = clamp(rtd_lighting_env.y, 0.15, 1.0);
	bool is_wall = abs(base_wn.y) < 0.35;
	bool is_solar_panel = (pal_id == 28);
	bool is_flat_roof = (base_wn.y > 0.965 && (pal_id == 17 || (is_lod2 && pal_id >= 2 && pal_id <= 9)))
		|| (base_wn.y > 0.985 && (pal_id == 15 || pal_id == 16));

	// Right-handed wall/roof tangent frame (t_u right, t_v up/upslope, base_wn outward)
	vec3 t_u = (abs(base_wn.y) > 0.92)
		? vec3(1.0, 0.0, 0.0)
		: normalize(cross(vec3(0.0, 1.0, 0.0), base_wn));
	t_u = normalize(t_u - base_wn * dot(t_u, base_wn));
	vec3 t_v = normalize(cross(base_wn, t_u));

	vec2 uv_m = is_wall
		? vec2(dot(wp, t_u), -wp.y)
		: (is_flat_roof ? wp.xz : vec2(dot(wp, t_u), -dot(wp, t_v)));
	// Compute screen-space derivatives unconditionally before any per-pixel branches
	vec2 ddx_m = dFdx(uv_m);
	vec2 ddy_m = dFdy(uv_m);
	float wall_u = dot(wp, t_u);

	// 1. Valere dressed masonry (pal 1) retains exact baked height_joint alignment (Smoke.cs:2518)
	vec2 val_uv = vec2(0.0);
	if (pal_id == 1 && has_valere_tex > 0.5) {
		val_uv = vec2(dot(wp, t_u), -dot(wp, t_v)) * 0.5;
		albedo = texture(valere_albedo_tex, val_uv).rgb;
		vec3 val_orm = texture(valere_orm_tex, val_uv).rgb;
		surf_ao = clamp(val_orm.r, 0.14, 1.0);
		rough = clamp(val_orm.g, 0.55, 0.99);
		metal = clamp(val_orm.b, 0.0, 0.25);
		if (cam_d2 <= 6400.0) {
			float n_fade = 1.0 - smoothstep(45.0, 80.0, cam_dist);
			vec3 n_ts = texture(valere_normal_tex, val_uv).xyz * 2.0 - 1.0;
			surf_world_normal = normalize(mix(base_wn, normalize(t_u * n_ts.x + t_v * n_ts.y + base_wn * max(0.15, n_ts.z)), n_fade));
			custom_normal = true;
		}
	} else if (is_solar_panel) {
		apply_solar_panel_surface(wp, albedo, metal, rough, spec);
	} else if (has_pbr_array > 0.5 && !(is_lod2 && building_quality_tier < 1.5)) {
		// 2. Shared 10-layer CC0 1.0 PolyHaven Building PBR Texture2DArray lookup
		float direct_pbr_w = 0.28;
		float n_strength = 1.0;
		int pbr_layer = resolve_building_pbr_layer(pal_id, is_flat_roof, is_wall, direct_pbr_w, n_strength);
		if (pbr_layer >= 0) {
			vec2 sample_uv_m = uv_m;
			// Optional subtle close-range POM on Ultra quality for textured masonry/plaster walls
			if (building_quality_tier >= 1.5 && is_wall && cam_d2 <= 900.0 && (pbr_layer == 1 || pbr_layer == 2 || pbr_layer == 3)) {
				vec3 v_w = normalize(cam_world_pos - wp);
				float vz = max(0.28, dot(v_w, base_wn));
				vec2 pom_dir = vec2(dot(v_w, t_u), -dot(v_w, t_v)) / vz;
				float sc = max(0.25, pbr_layer_scales[pbr_layer]);
				float pom_depth = 0.022 * (1.0 - smoothstep(16.0, 30.0, cam_dist));
				vec2 step_uv = (pom_dir * pom_depth) / 4.0;
				float cur_layer_h = 1.0;
				vec2 cur_uv = sample_uv_m;
				for (int s = 0; s < 4; s++) {
					float h_s = textureGrad(pbr_ormh_tex, vec3(cur_uv / sc, float(pbr_layer)), ddx_m / sc, ddy_m / sc).a;
					if (cur_layer_h <= h_s) {
						break;
					}
					cur_uv -= step_uv;
					cur_layer_h -= 0.25;
				}
				sample_uv_m = cur_uv;
			}

			vec3 pbr_alb;
			vec2 pbr_n_rg;
			vec4 pbr_ormh;
			sample_building_pbr_layer(pbr_layer, sample_uv_m, ddx_m, ddy_m, pbr_alb, pbr_n_rg, pbr_ormh);

			albedo = blend_luminance_anchored_albedo(albedo, pbr_alb, pbr_layer, direct_pbr_w);
			// Macro weathering variation breaks any periodic tiling across long walls/roofs
			float macro_var = value_noise(uv_m * 0.11 + vec2(float(bldg_slot) * 0.37, float(pal_id) * 1.13));
			albedo *= mix(0.88, 1.09, macro_var);
			surf_ao = clamp(pbr_ormh.r, 0.24, 1.0);
			rough = clamp(mix(rough, pbr_ormh.g, 0.78), 0.18, 0.98);
			spec = mix(spec, pbr_ormh.b, 0.65);

			float n_fade = 1.0 - smoothstep(85.0, 195.0, cam_dist);
			if (n_fade > 0.01) {
				vec3 pbr_wn = apply_tangent_normal_rg(t_u, t_v, base_wn, pbr_n_rg, n_strength * n_fade);
				surf_world_normal = pbr_wn;
				custom_normal = true;
			}
		}
	}

	// HeritageOldTown shutter louver & awning palette overrides (when facade_style == 0)
	if (facade_style == 0) {
		if (pal_id == 21) {
			// Iconic Sion Rue du Grand-Pont pale blue-grey louvered wooden shutters
			albedo = vec3(0.24, 0.31, 0.39);
			metal = 0.02;
			rough = 0.72;
		} else if (pal_id == 12) {
			// Valais heritage forest-green wooden shutters / awnings
			albedo = vec3(0.055, 0.145, 0.068);
			metal = 0.02;
			rough = 0.74;
		} else if (pal_id == 13) {
			// Sion Old Town burgundy-red shutters / shopfront awnings
			albedo = vec3(0.26, 0.055, 0.048);
			metal = 0.02;
			rough = 0.76;
		} else if (pal_id == 18) {
			// Crisp warm pale cream-white Valais limestone surrounds & casement trim
			albedo = vec3(0.68, 0.65, 0.59);
			metal = 0.00;
			rough = 0.84;
		} else if (is_wall && (pal_id >= 2 && pal_id <= 6)) {
			// World-space per-townhouse plaster variety every 15m (synchronized with SionTileMeshStaging shutter bands)
			float house_coord = (wp.x * 0.25 + wp.z * 0.97) / 15.0;
			float house_id = floor(house_coord);
			float h_pick = fract(abs(sin(house_id * 12.9898 + 4.1414) * 43758.5453));
			if (h_pick < 0.34) {
				albedo = vec3(0.56, 0.38, 0.30);
			} else if (h_pick < 0.62) {
				albedo = vec3(0.66, 0.56, 0.42);
			} else if (h_pick < 0.82) {
				albedo = vec3(0.60, 0.50, 0.31);
			} else {
				albedo = vec3(0.58, 0.44, 0.35);
			}
			// Subtle vertical townhouse party-wall seam line every 15m
			float seam_d = min(fract(house_coord), 1.0 - fract(house_coord)) * 15.0;
			float party_seam = 1.0 - smoothstep(0.02, 0.09, seam_d);
			albedo *= mix(1.0, 0.80, party_seam);
		}
		// Crisp horizontal louver slats on Old Town wooden shutters (pal 12, 13, 21)
		if ((pal_id == 12 || pal_id == 13 || pal_id == 21) && abs(base_wn.y) < 0.5 && cam_dist < 75.0) {
			float slat_fade = 1.0 - smoothstep(28.0, 75.0, cam_dist);
			float slat = 0.5 + 0.5 * sin(wp.y * 105.0);
			albedo *= mix(1.0, 0.78 + 0.32 * slat, slat_fade);
		}
	}

	if (is_flat_roof && !is_solar_panel && !(is_lod2 && building_quality_tier < 1.5)) {
		apply_flat_roof_overlays(wp, base_wn, cam_dist, pal_id, is_lod2, edge_ao, albedo, metal, rough, spec, surf_world_normal);
		custom_normal = true;
	} else if (!is_flat_roof && !is_solar_panel && base_wn.y >= 0.35 && (pal_id == 15 || pal_id == 16) && !(is_lod2 && building_quality_tier < 1.5)) {
		apply_pitched_roof_detail(uv_m, wp, base_wn, t_u, t_v, cam_dist, pal_id, edge_ao, albedo, metal, rough, spec, surf_world_normal, custom_normal);
	}

	// Quality-tiered Interior Mapping distance (Medium=55m, High=100m, Ultra=125m)
	float max_im_dist = (building_quality_tier < 0.5) ? 55.0 : ((building_quality_tier >= 1.5) ? 125.0 : 100.0);
	float win_max_dist = max_im_dist;
	bool mid_detail = cam_dist <= win_max_dist;
	bool near_detail = cam_d2 <= 3600.0; // 60m analytical sill/drip & spall-lip detail
	bool strat_active = enable_damage_peel && dmg >= 0.015 && cam_d2 <= 10000.0;

	float bump_u = 0.0;
	float bump_v = 0.0;
	bool is_proc_win = false;
	bool in_under_sill = false;

	float terrain_y = wp.y;
	bool sampled_dem = false;
	bool need_dem_mid = mid_detail && is_wall && pal_id != 11 && pal_id != 24 && pal_id != 18;
	if (has_dem_tex > 0.5 && (need_dem_mid || rtd_sky_vis_params.w > 0.001)) {
		float max_idx = dem_grid_res - 1.0;
		vec2 dem_uv = ((wp.xz + map_size * 0.5) / map_size * max_idx + 0.5) / dem_grid_res;
		terrain_y = dem_min_y + textureLod(base_dem_tex, clamp(dem_uv, vec2(0.0), vec2(1.0)), 0.0).r * dem_scale_span;
		sampled_dem = true;
	}

	if (mid_detail) {
		float h_local = 10.0;
		if (sampled_dem && need_dem_mid) {
			h_local = max(0.0, wp.y - terrain_y);
		}

		float zone_seed = float(bldg_slot) * 0.73 + float(zone_idx) * 1.91;
		vec3 spall_p = wp * 0.65 + vec3(zone_seed * 11.3);
		float spall_lo = 0.0;
		float spall_n = 0.5;
		float peel_field = 0.0;
		if (strat_active) {
			spall_lo = fbm2(spall_p);
			spall_n = spall_lo * 0.66 + noise3d(wp * 2.9 + vec3(zone_seed * 3.7)) * 0.34;
			peel_field = dmg * 0.80 + (spall_n - 0.5) * 0.82 * smoothstep(0.03, 0.22, dmg);
		}

		// Architectural detailing & Abandoned Dark Interior Mapping across all 4 Sion facade styles
		bool is_proc_window_palette = ((pal_id >= 2 && pal_id <= 6) || pal_id == 26 || pal_id == 7 || pal_id == 8);
		if (!is_flat_roof && !is_solar_panel && is_wall && facade_style == 3 && pal_id != 11 && pal_id != 24 && pal_id != 28) {
			// facade_style == 3 (IndustrialSteel: Ronquoz / SBB halls, has_win == 0)
			if (h_local < 1.10) {
				// 1.1m poured concrete industrial base dado
				if (has_pbr_array > 0.5) {
					vec3 dado_alb;
					vec2 dado_n;
					vec4 dado_ormh;
					sample_building_pbr_layer(4, uv_m, ddx_m, ddy_m, dado_alb, dado_n, dado_ormh);
					albedo = blend_luminance_anchored_albedo(vec3(0.28, 0.27, 0.25), dado_alb, 4, 0.62);
					rough = clamp(dado_ormh.g, 0.76, 0.96);
					surf_ao = min(surf_ao, dado_ormh.r);
				} else {
					albedo = vec3(0.26, 0.25, 0.24);
					rough = 0.88;
				}
				metal = 0.03;
				spec = 0.34;
				if (h_local > 1.03 && near_detail) {
					// Galvanized steel drip flashing lip at top of concrete dado
					albedo = mix(albedo, vec3(0.14, 0.15, 0.17), 0.70);
					metal = 0.55;
					rough = 0.44;
					bump_v += 0.50;
				}
			} else {
				// Standing-seam / trapezoidal vertical corrugated steel cladding + 2.4m horizontal girt seams
				float rib_phase = wall_u / 0.24;
				float fw_rib = fwidth(rib_phase);
				float rib_nyq = 1.0 - smoothstep(0.28, 0.68, fw_rib);
				float rib_wave = sin(rib_phase * 6.2831853);
				albedo *= mix(1.0, 0.84 + 0.28 * (0.5 + 0.5 * rib_wave), rib_nyq * 0.72);
				metal = clamp(metal + 0.08 * rib_wave * rib_nyq, 0.35, 0.78);
				if (near_detail && rib_nyq > 0.05) {
					bump_u += cos(rib_phase * 6.2831853) * 0.45 * rib_nyq;
				}

				float girt_phase = wp.y / 2.40;
				float girt_y = fract(girt_phase);
				float fw_g = fwidth(girt_phase);
				float girt_nyq = 1.0 - smoothstep(0.28, 0.68, fw_g);
				float girt_edge = min(girt_y, 1.0 - girt_y);
				float girt_m = (1.0 - smoothstep(0.012, 0.032, girt_edge)) * girt_nyq;
				albedo *= mix(1.0, 0.68, girt_m);
				if (near_detail) {
					bump_v += girt_m * 0.38;
				}

				// High frosted clerestory ribbon band on tall halls (dead-level world wp.y, guaranteed in >=5m halls!)
				float cl_period = fract(wp.y / 4.8);
				if (edge_ao > 0.72 && h_local >= 3.80 && h_local <= 8.60 && cl_period >= 0.74 && cl_period <= 0.90) {
					float cl_v = (cl_period - 0.74) / 0.16;
					float cl_u = fract(wall_u / 1.20);
					float mul_u = step(min(cl_u, 1.0 - cl_u), 0.045);
					float mul_v = step(min(cl_v, 1.0 - cl_v), 0.065);
					float cl_frame = clamp(mul_u + mul_v, 0.0, 1.0);
					float frost_n = value_noise(vec2(wall_u * 4.5, wp.y * 4.5));
					vec3 frost_day = mix(vec3(0.14, 0.17, 0.20), vec3(0.24, 0.28, 0.32), frost_n) * mix(0.55, 1.0, overcast_dim);
					vec3 frost_col = mix(frost_day, vec3(0.025, 0.032, 0.042), night_f);
					vec3 frame_col = vec3(0.075, 0.082, 0.090);
					albedo = mix(frost_col, frame_col, cl_frame);
					rough = mix(0.36, 0.50, cl_frame);
					metal = mix(0.08, 0.52, cl_frame);
					spec = mix(0.66, 0.45, cl_frame);
					surf_world_normal = base_wn;
					custom_normal = false;
				}
			}

			// Weathered steel roller loading doors on ground-level exterior bays (dead-level lintel anchored to bay-center DEM!)
			if (edge_ao > 0.72 && h_local < 4.40) {
				float bay_id = floor(wall_u / 14.0);
				float bay_u = fract(wall_u / 14.0);
				float bay_r = hash21(vec2(bay_id + float(bldg_slot) * 7.3, float(zone_idx) * 3.1 + 19.0));
				if (bay_r < 0.42 && bay_u > 0.33 && bay_u < 0.67) {
					float door_h = h_local;
					if (has_dem_tex > 0.5) {
						vec2 door_center_xz = wp.xz + t_u.xz * ((0.5 - bay_u) * 14.0);
						float max_idx_d = dem_grid_res - 1.0;
						vec2 door_dem_uv = ((door_center_xz + map_size * 0.5) / map_size * max_idx_d + 0.5) / dem_grid_res;
						float door_base_y = dem_min_y + textureLod(base_dem_tex, clamp(door_dem_uv, vec2(0.0), vec2(1.0)), 0.0).r * dem_scale_span;
						door_h = wp.y - door_base_y;
					}
					if (door_h >= -0.25 && door_h <= 3.40) {
						float du = (bay_u - 0.33) / 0.34;
						float dv = clamp(door_h / 3.40, 0.0, 1.0);
						bool in_portal = (du < 0.045 || du > 0.955 || dv > 0.94);
						if (in_portal) {
							albedo = vec3(0.075, 0.080, 0.086);
							rough = 0.56;
							metal = 0.52;
							// Subtle worn yellow/black safety bumper markings at lower jambs
							if (door_h < 0.85 && (du < 0.045 || du > 0.955)) {
								float stripe = step(0.5, fract((wp.y + du * 0.4) * 5.0));
								albedo = mix(vec3(0.05, 0.05, 0.05), vec3(0.46, 0.34, 0.04), stripe * 0.75);
								metal = 0.15;
								rough = 0.70;
							}
						} else {
							float slat_nyq = 1.0 - smoothstep(25.0, 75.0, cam_dist);
							float slat = 0.5 + 0.5 * sin(wp.y * 52.0);
							float edge_ao_d = mix(0.52, 1.0, smoothstep(0.045, 0.11, min(du, 1.0 - du)) * smoothstep(0.94, 0.84, dv));
							vec3 door_col = mix(vec3(0.14, 0.15, 0.16), vec3(0.21, 0.22, 0.23), slat * slat_nyq + 0.5 * (1.0 - slat_nyq));
							// Bottom dust splash
							door_col = mix(door_col * 0.68, door_col, smoothstep(0.0, 0.55, max(0.0, h_local)));
							albedo = door_col * edge_ao_d;
							rough = mix(0.48, 0.72, 1.0 - smoothstep(0.0, 0.8, max(0.0, h_local)));
							metal = 0.48;
							spec = 0.50;
							if (near_detail && slat_nyq > 0.05) {
								bump_v += cos(wp.y * 52.0) * 0.42 * slat_nyq;
							}
						}
					}
				}
			}
		} else if (!is_flat_roof && !is_solar_panel && is_proc_window_palette) {
			// Base wall detailing by facade_style BEFORE window evaluation
			if (is_wall && facade_style == 2) {
				// VissigenConcrete: board-formed / precast 2.4m x 1.55m panel seams + formwork tie-hole grid
				float pu = wall_u / 2.40;
				float pv = wp.y / 1.55;
				float fw_pu = fwidth(pu);
				float fw_pv = fwidth(pv);
				float nyq_pu = 1.0 - smoothstep(0.28, 0.68, fw_pu);
				float nyq_pv = 1.0 - smoothstep(0.28, 0.68, fw_pv);
				float fpu = fract(pu);
				float fpv = fract(pv);
				float seam_u = (1.0 - smoothstep(0.006, 0.018, min(fpu, 1.0 - fpu))) * nyq_pu;
				float seam_v = (1.0 - smoothstep(0.008, 0.022, min(fpv, 1.0 - fpv))) * nyq_pv;
				float panel_var = hash21(vec2(floor(pu), floor(pv)));
				albedo *= mix(0.95, 1.05, panel_var * min(nyq_pu, nyq_pv) + 0.5 * (1.0 - min(nyq_pu, nyq_pv)));
				float joint_m = clamp(max(seam_u, seam_v), 0.0, 1.0);
				albedo *= mix(1.0, 0.76, joint_m);
				if (near_detail) {
					bump_u += (smoothstep(0.0, 0.02, fpu) - smoothstep(0.98, 1.0, fpu)) * seam_u * 0.55;
					bump_v += (smoothstep(0.0, 0.025, fpv) - smoothstep(0.975, 1.0, fpv)) * seam_v * 0.55;
					// Subtle formwork tie-hole dimples (1.2m x 1.55m grid)
					if (cam_dist < 38.0) {
						vec2 tie_p = vec2(fract(wall_u / 1.20) - 0.5, fract((wp.y + 0.42) / 1.55) - 0.5) * vec2(1.20, 1.55);
						float tie_d = length(tie_p);
						float tie_m = (1.0 - smoothstep(0.018, 0.032, tie_d)) * (1.0 - smoothstep(22.0, 38.0, cam_dist));
						albedo *= mix(1.0, 0.64, tie_m);
					}
				}
			} else if (near_detail && is_wall && facade_style == 0) {
				// HeritageOldTown ONLY: historic stone floor stringcourse shadow band (CUT on SwissCrepis!)
				float story_f = fract(uv.y / 3.1);
				float d_s = max(0.0, 1.0 - abs(story_f - 0.03) * 35.0);
				float band = d_s * d_s;
				albedo *= mix(1.0, 0.84, band * 0.50);
				bump_v += (story_f - 0.03) * band * 2.0;
			}

			if (is_wall && has_win == 1 && edge_ao > 0.78) {
				if (uv.y < 0.0) {
					// Above-plinth guard: ONLY uv.y < 0.0 renders foundation plinth (ground-floor story 0 never chopped!)
					if (facade_style == 1) {
						// 13 Rue des Rochers smooth warm-tan/concrete foundation plinth
						vec3 pl_base = vec3(0.30, 0.26, 0.20);
						if (has_pbr_array > 0.5) {
							vec3 pl_alb;
							vec2 pl_n;
							vec4 pl_ormh;
							sample_building_pbr_layer(4, uv_m, ddx_m, ddy_m, pl_alb, pl_n, pl_ormh);
							albedo = blend_luminance_anchored_albedo(pl_base, pl_alb, 4, 0.36);
							rough = clamp(pl_ormh.g, 0.80, 0.96);
							surf_ao = min(surf_ao, pl_ormh.r);
						} else {
							albedo = pl_base;
							rough = 0.90;
						}
					} else if (facade_style == 2) {
						// Vissigen darker poured concrete foundation plinth
						albedo *= vec3(0.68, 0.68, 0.69);
						rough = 0.92;
					} else {
						// HeritageOldTown limestone ashlar plinth band
						if (has_pbr_array > 0.5) {
							vec3 pl_alb;
							vec2 pl_n;
							vec4 pl_ormh;
							sample_building_pbr_layer(2, uv_m, ddx_m, ddy_m, pl_alb, pl_n, pl_ormh);
							albedo = mix(albedo * vec3(0.62, 0.59, 0.55), pl_alb * 0.76, 0.68);
							rough = clamp(pl_ormh.g, 0.76, 0.96);
							surf_ao = min(surf_ao, pl_ormh.r);
						} else {
							albedo *= vec3(0.60, 0.57, 0.52);
							rough = 0.92;
						}
					}
					if (near_detail && uv.y > -0.07) {
						bump_v += 0.42;
					}
				} else {
					// Subtle 0.08m water-table AO lip where wall meets plinth
					if (uv.y < 0.08) {
						float wt = 1.0 - smoothstep(0.0, 0.08, uv.y);
						albedo *= mix(1.0, 0.80, wt * 0.60);
						if (near_detail) {
							bump_v -= wt * 0.28;
						}
					}

					float win_detail_fade = 1.0 - smoothstep(win_max_dist * 0.82, win_max_dist, cam_dist);
					float col_u = fract(uv.x);
					float col_idx = floor(uv.x);
					float story_v = fract(uv.y / 3.1);
					bool is_oldtown_shop = (facade_style == 0 && h_local < 3.35 && uv.y < 3.35);
					float u0 = is_oldtown_shop ? 0.12 : 0.24;
					float u1 = is_oldtown_shop ? 0.88 : 0.76;
					float v0 = is_oldtown_shop ? 0.08 : 0.26;
					float v1 = is_oldtown_shop ? 0.86 : 0.80;

					bool in_win = (col_u > u0 && col_u < u1 && story_v > v0 && story_v < v1);
					bool in_sill = false;
					bool in_lintel = false;
					bool in_reveal = false;

					if (facade_style == 0) {
						// HeritageOldTown: classic stone sill + heavy dressed ashlar lintel
						in_sill = (win_detail_fade > 0.01 && col_u > (u0 - 0.035) && col_u < (u1 + 0.035) && story_v >= (v0 - 0.065) && story_v <= v0);
						in_lintel = (win_detail_fade > 0.01 && col_u > (u0 - 0.035) && col_u < (u1 + 0.035) && story_v >= v1 && story_v <= (v1 + 0.055));
						in_under_sill = (win_detail_fade > 0.01 && col_u > (u0 - 0.04) && col_u < (u1 + 0.04) && story_v >= (v0 - 0.26) && story_v < (v0 - 0.065));
					} else {
						// SwissCrepis (1) & VissigenConcrete (2): recessed plaster/concrete reveal shadow + slim clean sill (NO medieval stone lintel!)
						float rev_w = (facade_style == 1) ? 0.042 : 0.036;
						float sill_h = (facade_style == 1) ? 0.046 : 0.040;
						in_sill = (win_detail_fade > 0.01 && col_u > (u0 - 0.028) && col_u < (u1 + 0.028) && story_v >= (v0 - sill_h) && story_v <= v0);
						in_reveal = (!in_win && !in_sill && win_detail_fade > 0.01
							&& col_u >= (u0 - rev_w) && col_u <= (u1 + rev_w)
							&& story_v >= v0 && story_v <= (v1 + rev_w));
						in_under_sill = (win_detail_fade > 0.01 && col_u > (u0 - 0.032) && col_u < (u1 + 0.032) && story_v >= (v0 - 0.20) && story_v < (v0 - sill_h));
					}

					if (in_sill || in_lintel) {
						vec3 sill_alb;
						if (facade_style == 1) {
							// Slim pale Valais limestone/concrete sill (13 Rue des Rochers)
							sill_alb = vec3(0.56, 0.54, 0.49);
							if (has_pbr_array > 0.5) {
								vec3 st_alb;
								vec2 st_n;
								vec4 st_ormh;
								sample_building_pbr_layer(2, uv_m, ddx_m, ddy_m, st_alb, st_n, st_ormh);
								sill_alb = blend_luminance_anchored_albedo(sill_alb, st_alb, 2, 0.28);
								rough = mix(rough, clamp(st_ormh.g, 0.72, 0.90), win_detail_fade);
							}
						} else if (facade_style == 2) {
							// Slim anodized concrete/metal sill on Vissigen blocks
							sill_alb = vec3(0.24, 0.25, 0.27);
							rough = mix(rough, 0.52, win_detail_fade);
							metal = mix(metal, 0.30, win_detail_fade);
						} else {
							sill_alb = vec3(0.64, 0.61, 0.55);
							if (has_pbr_array > 0.5) {
								vec3 st_alb;
								vec2 st_n;
								vec4 st_ormh;
								sample_building_pbr_layer(2, uv_m, ddx_m, ddy_m, st_alb, st_n, st_ormh);
								sill_alb = blend_luminance_anchored_albedo(vec3(0.66, 0.63, 0.57), st_alb, 2, 0.32);
								rough = mix(rough, st_ormh.g, win_detail_fade);
							} else {
								rough = mix(rough, 0.84, win_detail_fade);
							}
						}
						albedo = mix(albedo, sill_alb, win_detail_fade);
						if (near_detail) {
							bump_v += in_sill ? 0.50 : -0.45;
						}
					} else if (in_reveal) {
						// Crisp 15-20cm recessed plaster/concrete window reveal shadow (deepest next to aperture, smooth stucco bevel)
						float rev_w_cur = (facade_style == 1) ? 0.042 : 0.036;
						bool is_head = (story_v >= v1);
						bool is_left = (col_u < u0);
						float rev_d = is_head
							? clamp((story_v - v1) / rev_w_cur, 0.0, 1.0)
							: clamp((is_left ? (u0 - col_u) : (col_u - u1)) / rev_w_cur, 0.0, 1.0);
						float inner_depth = 1.0 - smoothstep(0.0, 1.0, rev_d);
						float base_shade = is_head ? 0.56 : (is_left ? 0.78 : 0.70);
						float rev_shade = mix(1.0, base_shade, 0.42 + 0.58 * inner_depth);
						albedo *= mix(1.0, rev_shade, win_detail_fade);
						surf_ao *= mix(1.0, mix(1.0, is_head ? 0.66 : 0.82, inner_depth), win_detail_fade);
						if (near_detail) {
							if (is_head) {
								bump_v -= 0.72 * (0.4 + 0.6 * inner_depth);
							} else {
								bump_u += (is_left ? -0.62 : 0.62) * (0.4 + 0.6 * inner_depth);
							}
						}
					} else if (in_win) {
						is_proc_win = true;
						float wx = (col_u - u0) / (u1 - u0);
						float wy = (story_v - v0) / (v1 - v0);
						float ex = min(wx, 1.0 - wx);
						float ey = min(wy, 1.0 - wy);
						float reveal_ao = mix(1.0, mix(0.28, 1.0, smoothstep(0.02, 0.14, ex) * smoothstep(0.02, 0.16, ey)), win_detail_fade);

						float w_seed = hash21(vec2(col_idx + float(bldg_slot) * 13.0, floor(uv.y / 3.1) + float(zone_idx) * 7.0));
						bool blast_broken = strat_active && dmg > 0.12 && peel_field > 0.22;
						float blast_hole = blast_broken ? smoothstep(0.22, 0.52, peel_field) : 0.0;

						// External Swiss roller shutters (stores / volets roulants) on SwissCrepis (~43%) & VissigenConcrete (~36%)
						bool in_store = false;
						float store_drop = 0.0;
						if (!blast_broken && (facade_style == 1 || facade_style == 2)) {
							float store_r = hash21(vec2(col_idx * 3.17 + float(bldg_slot) * 19.3, floor(uv.y / 3.1) * 5.71 + float(zone_idx) * 11.1));
							float store_prob = (facade_style == 1) ? 0.43 : 0.36;
							if (store_r < store_prob) {
								float closed_cut = (facade_style == 1) ? 0.23 : 0.18;
								store_drop = (store_r < closed_cut)
									? 1.0
									: (0.38 + 0.42 * fract(store_r * 17.3));
								in_store = (wy >= (1.0 - store_drop));
							}
						}

						if (in_store) {
							vec3 store_col = pick_swiss_store_color(bldg_slot, w_seed, facade_style);
							float slat_nyq = 1.0 - smoothstep(22.0, 68.0, cam_dist);
							float slat_freq = (facade_style == 1) ? 115.0 : 95.0;
							float slat = 0.5 + 0.5 * sin(wy * slat_freq);
							store_col *= mix(1.0, 0.84 + 0.26 * slat, slat_nyq);
							// Top roller-box shadow & bottom weighted hem bar
							float top_box = 1.0 - smoothstep(0.88, 0.96, wy);
							float bot_bar = 1.0 - smoothstep(0.0, 0.032, abs(wy - (1.0 - store_drop)));
							float side_rail = step(ex, 0.034);
							store_col *= mix(0.76, 1.0, top_box);
							store_col = mix(store_col, store_col * 0.72, bot_bar * 0.75);
							vec3 rail_col = (facade_style == 1) ? vec3(0.32, 0.31, 0.29) : vec3(0.08, 0.09, 0.10);
							albedo = mix(store_col, rail_col, side_rail * win_detail_fade) * mix(0.58, 1.0, reveal_ao);
							rough = mix(0.66, 0.48, side_rail);
							metal = mix((facade_style == 2) ? 0.34 : 0.12, 0.42, side_rail);
							spec = 0.42;
							surf_world_normal = base_wn;
							custom_normal = false;
							if (near_detail && slat_nyq > 0.05) {
								bump_v += cos(wy * slat_freq) * 0.32 * slat_nyq;
							}
							surf_ao = 1.0;
						} else {
							// Cast a short overhang shadow beneath a half-lowered store onto the glass below
							float store_shadow = (store_drop > 0.01)
								? mix(0.55, 1.0, smoothstep(0.0, 0.10, (1.0 - store_drop) - wy))
								: 1.0;
							float outer_t = (facade_style == 0) ? 0.068 : 0.055;
							float outer_frame = step(ex, outer_t) + step(ey, outer_t);
							float mullion_v = step(abs(wx - 0.5), (facade_style == 0) ? 0.032 : 0.026);
							float transom_h = (facade_style == 1)
								? step(abs(wy - 0.72), 0.022) * step(0.45, fract(w_seed * 7.3))
								: ((facade_style == 0)
									? max(step(abs(wy - 0.66), 0.024), step(abs(wy - 0.33), 0.022))
									: step(abs(wy - 0.66), 0.026));
							float frame_mask = clamp(outer_frame + mullion_v + transom_h, 0.0, 1.0) * win_detail_fade;

							vec3 glass_col;
							float g_rgh;
							float g_met;
							float g_spc;
							// Keep HeritageOldTown windows intact (negative seed disables pre-broken jagged black voids)
							float eff_w_seed = (facade_style == 0) ? -max(0.01, w_seed) : w_seed;
							eval_abandoned_window_pane(
								wp, cam_world_pos, base_wn, t_u, t_v,
								wx, wy, eff_w_seed, cam_dist, max_im_dist, win_detail_fade, reveal_ao * store_shadow,
								blast_broken, blast_hole, night_f, overcast_dim,
								glass_col, g_rgh, g_met, g_spc
							);
							if (facade_style == 0) {
								if (is_oldtown_shop) {
									// Warm dark boutique display interior behind ground-floor shopfront glass
									float warm_shop = smoothstep(0.15, 0.75, wy) * (1.0 - abs(wx - 0.5) * 1.4);
									glass_col = mix(glass_col * 0.65 + vec3(0.045, 0.032, 0.020) * max(0.0, warm_shop), vec3(0.16, 0.19, 0.22), 0.18 * (1.0 - night_f));
								} else {
									// Subtle bright alpine sky reflection + sheer warm curtain hint inside historic French windows
									float curtain_m = smoothstep(0.15, 0.45, abs(wx - 0.5)) * 0.24 * win_detail_fade;
									glass_col = mix(glass_col * 1.15 + vec3(0.035, 0.048, 0.065) * (1.0 - night_f), vec3(0.32, 0.31, 0.29) * reveal_ao, curtain_m);
								}
							}

							vec3 frame_col;
							float frame_rough;
							float frame_metal;
							if (facade_style == 1) {
								// Dusty off-white Swiss casements (matching 13 Rue des Rochers!)
								frame_col = vec3(0.56, 0.55, 0.51) * mix(0.55, 1.0, reveal_ao) * store_shadow;
								frame_rough = 0.58;
								frame_metal = 0.04;
							} else if (facade_style == 2) {
								// Dark anodized aluminum curtain frames (Vissigen concrete)
								frame_col = vec3(0.08, 0.09, 0.10) * reveal_ao * store_shadow;
								frame_rough = 0.36;
								frame_metal = 0.55;
							} else {
								// Heritage Old Town: dark timber/bronze shopfront frames on story 0, crisp white French muntins above
								frame_col = is_oldtown_shop
									? vec3(0.16, 0.12, 0.09) * mix(0.65, 1.0, reveal_ao)
									: vec3(0.74, 0.73, 0.69) * mix(0.65, 1.0, reveal_ao);
								frame_rough = 0.52;
								frame_metal = is_oldtown_shop ? 0.12 : 0.02;
							}
							albedo = mix(glass_col, frame_col, frame_mask);
							rough = mix(g_rgh, frame_rough, frame_mask);
							metal = mix(g_met, frame_metal, frame_mask);
							spec = mix(g_spc, 0.38, frame_mask);
							// Flat glass normal inside pane (do not inherit stucco wall bump)
							surf_world_normal = base_wn;
							custom_normal = false;
							surf_ao = 1.0;
						}
					} else if (in_under_sill) {
						// Crisp shadow ledge right beneath sill
						float sill_bot = (facade_style == 0) ? (v0 - 0.065) : (v0 - 0.046);
						float shadow_band = smoothstep(sill_bot - 0.055, sill_bot, story_v);
						albedo *= mix(1.0, 0.74, shadow_band * win_detail_fade);
					}
				}
			}
		} else if (pal_id == 11) {
			// Geometric recessed window glass & uncapped curtain-wall ribbons (PAL_WINDOW_DARK_GLASS)
			float win_detail_fade = 1.0 - smoothstep(win_max_dist * 0.82, win_max_dist, cam_dist);
			float frame_mask = 0.0;
			float reveal_ao = 1.0;
			float wx = (has_win == 1 && is_wall) ? fract(uv.x) : clamp(uv.x, 0.0, 1.0);
			float wy = clamp(uv.y, 0.0, 1.0);
			if (has_win == 1 && is_wall && win_detail_fade > 0.01) {
				float ex = min(wx, 1.0 - wx);
				float ey = min(wy, 1.0 - wy);
				reveal_ao = mix(1.0, mix(0.36, 1.0, smoothstep(0.015, 0.11, ex) * smoothstep(0.015, 0.13, ey)), win_detail_fade);
				float outer_bar = step(ex, 0.048) + step(ey, 0.065);
				float transom_h = step(abs(wy - 0.66), 0.028);
				frame_mask = clamp(outer_bar + transom_h, 0.0, 1.0) * win_detail_fade;
			}

			float pane_idx = (has_win == 1 && is_wall) ? floor(uv.x) : floor(wall_u * 0.65);
			float w_seed = hash21(vec2(pane_idx, floor(wp.y * 0.35)) + vec2(float(bldg_slot) * 3.1, float(zone_idx) * 1.7));
			bool blast_broken = strat_active && dmg > 0.12;
			float blast_hole = blast_broken ? smoothstep(0.25, 0.65, dmg * 1.15 + (spall_n - 0.5) * 0.35) : 0.0;

			vec3 glass_col;
			float g_rgh;
			float g_met;
			float g_spc;
			float eff_w_seed_g = (facade_style == 0) ? -max(0.01, w_seed) : w_seed;
			eval_abandoned_window_pane(
				wp, cam_world_pos, base_wn, t_u, t_v,
				wx, wy, eff_w_seed_g, cam_dist, max_im_dist, win_detail_fade, reveal_ao,
				blast_broken, blast_hole, night_f, overcast_dim,
				glass_col, g_rgh, g_met, g_spc
			);

			vec3 ribbon_frame = (facade_style == 1)
				? vec3(0.42, 0.41, 0.39) * reveal_ao
				: ((facade_style == 2) ? vec3(0.08, 0.09, 0.10) * reveal_ao : vec3(0.14, 0.13, 0.12) * reveal_ao);
			albedo = mix(glass_col, ribbon_frame, frame_mask);
			rough = mix(g_rgh, (facade_style == 2) ? 0.38 : 0.58, frame_mask);
			metal = mix(g_met, (facade_style == 2) ? 0.52 : 0.08, frame_mask);
			spec = mix(g_spc, 0.38, frame_mask);
		} else if (pal_id >= 12 && pal_id <= 14) {
			if (near_detail) {
				float slat = 0.5 + 0.5 * sin(wp.y * 90.0);
				albedo *= mix(0.82, 1.12, slat);
				bump_v += cos(wp.y * 90.0) * 0.42;
			}
		} else if (pal_id == 22) {
			float mow = 0.5 + 0.5 * sin((wp.x * 0.55 + wp.z * 0.85) * 0.65);
			albedo *= mix(0.86, 1.14, mow);
		} else if (pal_id == 24 && base_wn.y > 0.75) {
			float dash = step(0.45, fract(uv.x / 6.0));
			float lane_w = step(abs(uv.y - 5.7), 0.10) + step(abs(uv.y - 15.3), 0.10);
			float edge_w = step(abs(uv.y - 1.55), 0.08) + step(abs(uv.y - 19.45), 0.08);
			float paint = clamp(dash * lane_w + edge_w, 0.0, 1.0);
			albedo = mix(albedo, vec3(0.78, 0.78, 0.76), paint);
			rough = mix(rough, 0.65, paint);
		}

		// 3. Vertical Swiss rainwater runoff streaks & capillary ground dampness (cam_dist < 110m)
		if (is_wall && !is_proc_win && pal_id != 11 && pal_id != 21 && pal_id != 24 && pal_id != 28 && cam_dist < 110.0) {
			float weather_fade = 1.0 - smoothstep(75.0, 110.0, cam_dist);
			float drip = smoothstep(
				0.45,
				0.85,
				value_noise(vec2(wall_u * 2.1, wp.y * 0.12)) * 0.65
					+ value_noise(vec2(wall_u * 8.4, wp.y * 0.35)) * 0.35
			);
			float sill_boost = in_under_sill ? 1.0 : 0.38;
			float damp_zone = (has_dem_tex > 0.5) ? (1.0 - smoothstep(0.0, 1.25, h_local)) : 0.0;
			float grime = clamp((drip * sill_boost * 0.68 + damp_zone * (0.50 + 0.50 * drip)) * weather_fade, 0.0, 0.88);
			if (grime > 0.01) {
				albedo = mix(albedo, albedo * vec3(0.52, 0.54, 0.46) + vec3(0.015, 0.016, 0.013), grime * 0.56);
				rough = mix(rough, 0.95, grime * 0.72);
			}
		}

		// 4. Blast-peeled Valais construction stratigraphy (compile-time pruned in intact shader!)
		if (strat_active && pal_id == 1) {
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
		} else if (strat_active && pal_id != 11 && !is_proc_win) {
			float strat_fade = 1.0 - smoothstep(80.0, 100.0, cam_dist);
			float mid_mask = smoothstep(0.41, 0.45, peel_field) * strat_fade;
			float deep_mask = smoothstep(0.72, 0.88, peel_field) * strat_fade;
			float lip_d = (peel_field - 0.43) / 0.032;
			float lip_band = exp(-(lip_d * lip_d)) * strat_fade;

			float spall_du = 0.0;
			float spall_dv = 0.0;
			if (near_detail && lip_band > 0.02) {
				spall_du = (fbm2(spall_p + t_u * 0.05) - spall_lo) * 20.0;
				spall_dv = (fbm2(spall_p + t_v * 0.05) - spall_lo) * 20.0;
			}
			float lip_push = lip_band * 1.15;

			// Sample exposed substrate directly from BuildingPbrLibrary Texture2DArray
			int sub_layer = (strat_id == 1) ? 3 : ((strat_id == 2) ? 4 : 1);
			vec3 under_alb = albedo;
			vec2 under_n_rg = vec2(0.5);
			vec4 under_ormh = vec4(0.85, 0.92, 0.40, 0.5);
			if (has_pbr_array > 0.5) {
				sample_building_pbr_layer(sub_layer, uv_m, ddx_m, ddy_m, under_alb, under_n_rg, under_ormh);
			}
			float under_rgh = clamp(under_ormh.g, 0.72, 0.97);
			float under_met = 0.0;
			float joint_fissure = (1.0 - smoothstep(0.18, 0.42, under_ormh.a)) * smoothstep(0.60, 0.94, peel_field);

			if (strat_id == 2) {
				// Concrete / Industrial: exposed cylindrical 0.16m steel rebar lattice
				float dx = fract(wall_u / 0.16) - 0.5;
				float dy = fract(wp.y / 0.16) - 0.5;
				float rebar_h = 1.0 - smoothstep(0.038, 0.068, abs(dy));
				float rebar_v = 1.0 - smoothstep(0.038, 0.068, abs(dx));
				float rebar_fade = smoothstep(0.45, 0.60, peel_field);
				float rebar_mask = clamp(max(rebar_h, rebar_v), 0.0, 1.0) * rebar_fade;
				vec3 rebar_col = mix(vec3(0.18, 0.13, 0.10), vec3(0.36, 0.35, 0.34), under_ormh.a);
				under_alb = mix(under_alb, rebar_col, rebar_mask);
				under_rgh = mix(under_rgh, 0.38, rebar_mask);
				under_met = mix(0.04, 0.86, rebar_mask);
				if (near_detail) {
					bump_u += clamp(dx / 0.068, -1.0, 1.0) * rebar_v * rebar_fade * 1.8;
					bump_v += clamp(dy / 0.068, -1.0, 1.0) * rebar_h * rebar_fade * 1.8;
				}
			} else if (strat_id == 3) {
				under_alb *= 0.82;
			}

			vec3 intact_alb = albedo;
			albedo = mix(intact_alb, under_alb, mid_mask);
			bool outer_already_stone = (pal_id == 0 || pal_id == 10 || pal_id == 19 || pal_id == 25 || pal_id == 26);
			if (!outer_already_stone) {
				albedo = mix(albedo, intact_alb * 0.72 + vec3(0.26, 0.25, 0.22), lip_band * 0.78);
			}
			rough = mix(rough, under_rgh, mid_mask);
			metal = mix(metal, under_met, mid_mask);
			surf_ao = mix(surf_ao, clamp(under_ormh.r, 0.20, 1.0), mid_mask);

			if (has_pbr_array > 0.5 && mid_mask > 0.02) {
				vec3 sub_wn = apply_tangent_normal_rg(t_u, t_v, base_wn, under_n_rg, 1.25);
				surf_world_normal = normalize(mix(surf_world_normal, sub_wn, mid_mask));
				custom_normal = true;
			}

			float scorch = smoothstep(0.32, 0.84, peel_field) * (0.45 + 0.55 * spall_n);
			albedo *= mix(1.0, 0.30, scorch);
			albedo = mix(albedo, vec3(0.035, 0.032, 0.028), clamp(joint_fissure * 0.58 + deep_mask * 0.20, 0.0, 0.78));
			rough = mix(rough, 0.97, clamp(scorch * 0.75 + joint_fissure * 0.70, 0.0, 1.0));
			metal *= (1.0 - scorch * 0.55);

			if (near_detail) {
				bump_u += spall_du * lip_push;
				bump_v += spall_dv * lip_push;
			}
		} else if (enable_damage_peel && dmg >= 0.015 && pal_id != 11 && !is_proc_win) {
			float far_soot = smoothstep(0.15, 0.85, dmg) * 0.45;
			albedo *= (1.0 - far_soot);
			rough = mix(rough, 0.95, far_soot);
		}

		float detail_fade = near_detail ? (1.0 - smoothstep(38.0, 60.0, cam_dist)) : 0.0;
		if (detail_fade > 0.01 && (abs(bump_u) + abs(bump_v)) > 1e-4) {
			surf_world_normal = normalize(surf_world_normal - (t_u * bump_u + t_v * bump_v) * 0.38 * detail_fade);
			custom_normal = true;
		}
	} else {
		// Distant LOD1/LOD2 (> win_max_dist): AA UV-driven CGA windows out to 450m or world-metric LOD2
		vec3 far_glass = mix(vec3(0.028, 0.044, 0.068) * mix(0.55, 1.0, overcast_dim), vec3(0.006, 0.009, 0.015), night_f);
		if (!is_lod2 && has_win == 1) {
			if (((pal_id >= 2 && pal_id <= 6) || pal_id == 7 || pal_id == 8 || pal_id == 26) && is_wall && edge_ao > 0.78) {
				float uv_win_fade = 1.0 - smoothstep(350.0, 450.0, cam_dist);
				if (uv_win_fade > 0.01) {
					float u_phase = uv.x;
					float y_phase = uv.y / 3.1;
					float aa_u = clamp(fwidth(u_phase) * 1.1, 0.012, 0.24);
					float aa_y = clamp(fwidth(y_phase) * 1.1, 0.012, 0.24);
					float nyq = 1.0 - smoothstep(0.35, 0.72, max(fwidth(u_phase), fwidth(y_phase)));
					float col_u = fract(u_phase);
					float story_v = fract(y_phase);
					float win_u = smoothstep(0.24 - aa_u, 0.24 + aa_u, col_u) * (1.0 - smoothstep(0.76 - aa_u, 0.76 + aa_u, col_u));
					float win_y = smoothstep(0.26 - aa_y, 0.26 + aa_y, story_v) * (1.0 - smoothstep(0.80 - aa_y, 0.80 + aa_y, story_v));
					float win_m = win_u * win_y * nyq * uv_win_fade * step(0.0, y_phase);
					vec3 far_win_col = far_glass;
					float far_win_rgh = 0.18;
					float far_win_met = 0.08;
					float far_win_spc = 0.82;
					if (facade_style == 1 || facade_style == 2) {
						float col_idx = floor(u_phase);
						float store_r = hash21(vec2(col_idx * 3.17 + float(bldg_slot) * 19.3, floor(y_phase) * 5.71 + float(zone_idx) * 11.1));
						float store_prob = (facade_style == 1) ? 0.43 : 0.36;
						if (store_r < store_prob) {
							float w_seed = hash21(vec2(col_idx + float(bldg_slot) * 13.0, floor(y_phase) + float(zone_idx) * 7.0));
							float closed_cut = (facade_style == 1) ? 0.23 : 0.18;
							float wy = clamp((story_v - 0.26) / 0.54, 0.0, 1.0);
							float drop = (store_r < closed_cut) ? 1.0 : (0.38 + 0.42 * fract(store_r * 17.3));
							if (wy >= (1.0 - drop)) {
								far_win_col = pick_swiss_store_color(bldg_slot, w_seed, facade_style) * mix(1.0, 0.38, night_f);
								far_win_rgh = 0.68;
								far_win_met = (facade_style == 2) ? 0.32 : 0.10;
								far_win_spc = 0.40;
							}
						}
					}
					albedo = mix(albedo, far_win_col, win_m);
					rough = mix(rough, far_win_rgh, win_m);
					metal = mix(metal, far_win_met, win_m);
					spec = mix(spec, far_win_spc, win_m);
				}
			}
		} else if (!is_lod2 && is_wall && facade_style == 3 && pal_id != 11 && pal_id != 24 && pal_id != 28) {
			// Distant LOD1 Ronquoz/SBB IndustrialSteel clerestory hint
			float cl_y = fract(wp.y / 6.0);
			float aa_cl = clamp(fwidth(wp.y / 6.0) * 1.1, 0.015, 0.22);
			float cl_nyq = 1.0 - smoothstep(0.35, 0.72, fwidth(wp.y / 6.0));
			float cl_win = smoothstep(0.72 - aa_cl, 0.72 + aa_cl, cl_y) * (1.0 - smoothstep(0.86 - aa_cl, 0.86 + aa_cl, cl_y)) * cl_nyq * 0.65;
			albedo = mix(albedo, far_glass, cl_win);
			rough = mix(rough, 0.34, cl_win);
		} else if (is_lod2 && is_wall) {
			vec2 wall_t = normalize(vec2(-base_wn.z, base_wn.x));
			float u_m = dot(wp.xz, wall_t);
			float y_m = wp.y;
			float b_seed = hash21(floor(wp.xz * 0.08) + vec2(float(pal_id) * 3.17, 1.3));

			if (pal_id == 9 || facade_style == 3) {
				float cl_y = fract(y_m / 6.0);
				float aa_cl = clamp(fwidth(y_m / 6.0) * 1.1, 0.015, 0.22);
				float cl_nyq = 1.0 - smoothstep(0.35, 0.72, fwidth(y_m / 6.0));
				float cl_win = smoothstep(0.72 - aa_cl, 0.72 + aa_cl, cl_y) * (1.0 - smoothstep(0.88 - aa_cl, 0.88 + aa_cl, cl_y)) * cl_nyq;
				albedo = mix(albedo, far_glass, cl_win * 0.85);
				rough = mix(rough, 0.28, cl_win);
			} else if (pal_id == 8) {
				// Cut 21c: PAL_CONCRETE_SLAB (retaining plinth / subterranean foundation) NEVER receives procedural residential window grids.
				if (sampled_dem || has_dem_tex > 0.5) {
					float far_ty = terrain_y;
					if (!sampled_dem) {
						float max_idx = dem_grid_res - 1.0;
						vec2 dem_uv = ((wp.xz + map_size * 0.5) / map_size * max_idx + 0.5) / dem_grid_res;
						far_ty = dem_min_y + textureLod(base_dem_tex, clamp(dem_uv, vec2(0.0), vec2(1.0)), 0.0).r * dem_scale_span;
					}
					float h_local = max(0.0, wp.y - far_ty);
					float plinth_m = 1.0 - smoothstep(0.65, 1.45, h_local);
					albedo *= mix(1.0, 0.72, plinth_m);
					rough = mix(rough, 0.94, plinth_m);
				}
			} else if ((pal_id >= 2 && pal_id <= 7) || pal_id == 10 || pal_id == 26) {
				float plinth_clear = 1.0;
				if (sampled_dem || has_dem_tex > 0.5) {
					float far_ty = terrain_y;
					if (!sampled_dem) {
						float max_idx = dem_grid_res - 1.0;
						vec2 dem_uv = ((wp.xz + map_size * 0.5) / map_size * max_idx + 0.5) / dem_grid_res;
						far_ty = dem_min_y + textureLod(base_dem_tex, clamp(dem_uv, vec2(0.0), vec2(1.0)), 0.0).r * dem_scale_span;
					}
					float h_local = max(0.0, wp.y - far_ty);
					float plinth_m = 1.0 - smoothstep(0.65, 1.15, h_local);
					albedo *= mix(1.0, 0.68, plinth_m);
					rough = mix(rough, 0.92, plinth_m);
					plinth_clear = smoothstep(0.85, 1.30, h_local);
				}

				float u_phase = u_m / 2.70 + b_seed * 1.37;
				float y_phase = y_m / 3.15 + b_seed * 0.27;
				float fw_u = fwidth(u_phase);
				float fw_y = fwidth(y_phase);
				float fw_max = max(fw_u, fw_y);
				float aa_u = clamp(fw_u * 1.15, 0.015, 0.28);
				float aa_y = clamp(fw_y * 1.15, 0.015, 0.28);
				float nyq = 1.0 - smoothstep(0.28, 0.88, fw_max);
				float dist_atten = 1.0 - smoothstep(1350.0, 2200.0, cam_dist);
				float win_atten = nyq * dist_atten * plinth_clear;

				float fu = fract(u_phase);
				float fy = fract(y_phase);
				if (facade_style == 0) {
					float band_w = (1.0 - smoothstep(0.18 - aa_y, 0.18 + aa_y, fy)) * smoothstep(0.0, aa_y, fy);
					albedo = mix(albedo, albedo + vec3(0.05), band_w * win_atten);
				}

				float win_u = smoothstep(0.22 - aa_u, 0.22 + aa_u, fu) * (1.0 - smoothstep(0.78 - aa_u, 0.78 + aa_u, fu));
				float win_y = smoothstep(0.34 - aa_y, 0.34 + aa_y, fy) * (1.0 - smoothstep(0.82 - aa_y, 0.82 + aa_y, fy));
				float win_m = win_u * win_y * win_atten;

				vec3 view_dir_w = normalize(cam_world_pos - wp);
				float ndotv = clamp(dot(base_wn, view_dir_w), 0.0, 1.0);
				float one_m_ndv = 1.0 - ndotv;
				float fresnel = one_m_ndv * one_m_ndv * one_m_ndv;
				float top_reveal = smoothstep(0.68, 0.82, fy);
				vec3 glass_col = mix(far_glass, far_glass * 0.55, top_reveal * 0.60);
				vec3 lod2_sky = mix(vec3(0.14, 0.22, 0.34) * mix(0.5, 1.0, overcast_dim), vec3(0.018, 0.028, 0.048), night_f);
				glass_col = mix(glass_col, lod2_sky, fresnel * 0.35);

				albedo = mix(albedo, glass_col, win_m);
				rough = mix(rough, 0.28, win_m);
				metal = mix(metal, 0.06, win_m);
				spec = mix(spec, 0.75, win_m);
			}
		} else if (!is_flat_roof && base_wn.y >= 0.35 && (pal_id == 15 || pal_id == 16)) {
			float ridge_shade = mix(0.88, 1.08, clamp(base_wn.y, 0.35, 1.0));
			albedo *= ridge_shade;
		}
		if (pal_id == 11 && !is_solar_panel) {
			albedo = far_glass;
			rough = 0.16;
			metal = 0.08;
			spec = 0.82;
		} else if (pal_id == 24 && base_wn.y > 0.75) {
			float dash = step(0.45, fract(uv.x / 6.0));
			float lane_w = step(abs(uv.y - 5.7), 0.10) + step(abs(uv.y - 15.3), 0.10);
			float edge_w = step(abs(uv.y - 1.55), 0.08) + step(abs(uv.y - 19.45), 0.08);
			float paint = clamp(dash * lane_w + edge_w, 0.0, 1.0);
			albedo = mix(albedo, vec3(0.78, 0.78, 0.76), paint);
			rough = mix(rough, 0.65, paint);
		}
		if (enable_damage_peel && dmg >= 0.015 && pal_id != 11) {
			float far_soot = smoothstep(0.15, 0.85, dmg) * 0.45;
			albedo *= (1.0 - far_soot);
			rough = mix(rough, 0.95, far_soot);
		}
	}

	// Baked cavity/edge AO
	albedo *= mix(0.68, 1.04, edge_ao);

	// Dynamic wetness, roof puddles & snow cover
	if (rtd_weather_surface.x + rtd_weather_surface.y > 0.002 && pal_id != 11 && pal_id != 21 && pal_id != 28) {
		float roof_mask = smoothstep(0.45, 0.85, base_wn.y);
		if (roof_mask > 0.001) {
			float snow_alt = smoothstep(rtd_weather_surface.z - 90.0, rtd_weather_surface.z + 140.0, wp.y);
			float snow_mask = clamp(rtd_weather_surface.y, 0.0, 1.0) * smoothstep(0.48, 0.88, base_wn.y) * snow_alt;
			float wet = clamp(rtd_weather_surface.x, 0.0, 1.0) * roof_mask * (1.0 - snow_mask);
			if (base_wn.y > 0.85 && !(is_lod2 && building_quality_tier < 1.5) && (building_quality_tier >= 1.5 || cam_dist < 140.0)) {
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

	// Fork #1 Option A: Stade Tourbillon floodlight heads (pal 21) -> harsh cold metal-halide gated by night/storm
	if (pal_id == 21 && (!enable_damage_peel || dmg < 0.5)) {
		float storm_dark = clamp((1.0 - overcast_dim) / 0.66, 0.0, 1.0);
		float night_activation = smoothstep(0.18, 0.48, max(night_f, storm_dark * 0.72));
		out_emission = vec3(2.2, 2.7, 3.4) * night_activation;
	}

	out_albedo = albedo;
	out_metal = metal;
	out_rough = rough;
	out_spec = spec;
	out_ao = surf_ao;
	out_world_normal = surf_world_normal;
	out_custom_normal = custom_normal;
	out_terrain_y = terrain_y;
}
