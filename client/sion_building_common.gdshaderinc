// Shared Sion Building PBR + Abandoned Dark Interior Mapping + Weathering + Stratigraphy module (Cut 19b-1).
// Included by both sion_building.gdshader (enable_damage_peel=true) and sion_building_intact.gdshader (false).
// Expects the including shader to declare:
//   base_dem_tex, has_dem_tex, dem_min_y, dem_scale_span, dem_grid_res, map_size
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
	else if (pal == 25) { albedo_lin = vec3(0.2450, 0.2180, 0.1780); metal = 0.02; rough = 0.92; }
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
		direct_pbr_w = 0.66;
		n_strength = 1.35;
		return 8; // 08_bitumen_roof
	}
	if ((pal >= 2 && pal <= 6) || pal == 18) {
		direct_pbr_w = 0.42;
		n_strength = 1.75;
		return 0; // 00_crepis_plaster
	}
	if (pal == 25) {
		direct_pbr_w = 0.68;
		n_strength = 1.60;
		return 1; // 01_valais_moellons
	}
	if (pal == 0 || pal == 10 || pal == 19 || pal == 26) {
		direct_pbr_w = (pal == 19) ? 0.28 : 0.58;
		n_strength = 1.55;
		return 2; // 02_limestone_ashlar
	}
	if (pal == 7 || pal == 8) {
		direct_pbr_w = 0.68;
		n_strength = 1.55;
		return 4; // 04_board_concrete
	}
	if (pal == 24) {
		direct_pbr_w = is_wall ? 0.62 : 0.52;
		n_strength = is_wall ? 1.45 : 1.25;
		return is_wall ? 4 : 8; // concrete bridge piers / asphalt bridge deck
	}
	if (pal == 9 || pal == 20 || pal == 23) {
		direct_pbr_w = (pal == 9) ? 0.52 : 0.36;
		n_strength = (pal == 9) ? 1.45 : 0.95;
		return 5; // 05_corrugated_metal
	}
	if (pal == 15) {
		direct_pbr_w = 0.66;
		n_strength = 1.40;
		return 6; // 06_clay_roof_tiles
	}
	if (pal == 16) {
		direct_pbr_w = 0.66;
		n_strength = 1.40;
		return 7; // 07_slate_roof_lauzes
	}
	if (pal == 17) {
		direct_pbr_w = 0.66;
		n_strength = 1.35;
		return 8; // 08_bitumen_roof
	}
	if (pal >= 12 && pal <= 14) {
		direct_pbr_w = 0.26;
		n_strength = 1.45;
		return 9; // 09_weathered_timber
	}
	if (pal == 27) {
		direct_pbr_w = 0.18;
		n_strength = 1.05;
		return 0;
	}
	if (pal == 1 && has_valere_tex <= 0.5) {
		direct_pbr_w = 0.68;
		n_strength = 1.60;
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

float eval_pbr_layer_detail_factor(vec3 pbr_alb, int layer, float contrast_gain) {
	vec3 layer_mean = max(pbr_layer_means[layer], vec3(0.035));
	float pbr_lum = dot(pbr_alb, vec3(0.2126, 0.7152, 0.0722));
	float mean_lum = max(0.04, dot(layer_mean, vec3(0.2126, 0.7152, 0.0722)));
	return clamp(1.0 + (pbr_lum / mean_lum - 1.0) * contrast_gain, 0.52, 1.58);
}

vec3 blend_luminance_anchored_albedo(vec3 pal_albedo, vec3 pbr_alb, int layer, float direct_pbr_weight) {
	vec3 layer_mean = max(pbr_layer_means[layer], vec3(0.035));
	float pbr_lum = dot(pbr_alb, vec3(0.2126, 0.7152, 0.0722));
	float mean_lum = max(0.04, dot(layer_mean, vec3(0.2126, 0.7152, 0.0722)));
	// Boost micro-contrast around 1.0 for low-std wall/roof photogrammetry layers (plaster, board concrete, bitumen)
	float contrast_gain = (layer == 0 || layer == 4 || layer == 8) ? 2.10 : 1.35;
	float lum_ratio = clamp(1.0 + (pbr_lum / mean_lum - 1.0) * contrast_gain, 0.42, 1.88);
	vec3 rgb_ratio = clamp(vec3(1.0) + (pbr_alb / max(layer_mean, vec3(0.06)) - vec3(1.0)) * contrast_gain, vec3(0.55), vec3(1.65));
	vec3 detail_ratio = mix(vec3(lum_ratio), rgb_ratio, 0.25);
	return mix(pal_albedo * detail_ratio, pbr_alb * mix(vec3(1.0), detail_ratio / max(pbr_alb / max(layer_mean, vec3(0.06)), vec3(0.25)), (layer == 0 || layer == 4 || layer == 8) ? 0.45 : 0.0), direct_pbr_weight);
}

vec3 apply_tangent_normal_rg(vec3 t_u, vec3 t_v, vec3 wn, vec2 n_rg, float strength) {
	vec2 xy = (n_rg * 2.0 - 1.0) * strength;
	float len2 = dot(xy, xy);
	if (len2 > 0.90) {
		xy *= inversesqrt(len2) * 0.9486833;
	}
	float z = sqrt(max(0.08, 1.0 - dot(xy, xy)));
	return normalize(t_u * xy.x + t_v * xy.y + wn * z);
}

void apply_flat_roof_overlays(
	vec3 wp,
	vec3 wn,
	float cam_dist,
	int pal_id,
	float edge_ao,
	int has_roof_ortho,
	inout vec3 albedo,
	inout float metal,
	inout float rough,
	inout float spec,
	inout vec3 out_world_normal
) {
	spec = 0.36;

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
		float g_f = gravel_hi * 0.55 + gravel_lo * 0.45;
		if (has_roof_ortho == 1) {
			albedo *= mix(1.0, mix(0.80, 1.20, g_f), 0.55 * mix(0.55, 1.0, g_nyq));
		} else {
			vec3 gravel_col = mix(vec3(0.055, 0.056, 0.058), vec3(0.105, 0.104, 0.102), g_f);
			albedo = mix(albedo, gravel_col, 0.55 * mix(0.55, 1.0, g_nyq));
		}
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
			if (has_roof_ortho == 0) {
				albedo = mix(albedo, vec3(0.145, 0.155, 0.168), 0.38);
			}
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
			if (has_roof_ortho == 1) {
				albedo *= mix(1.0, 1.18, parapet_edge * 0.42);
			} else {
				albedo = mix(albedo, vec3(0.23, 0.24, 0.25), parapet_edge * 0.35);
			}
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
	// Subtle per-tile color/weathering & split-slate mineral sheen variation
	float tile_var = hash21(vec2(floor(cx), row_id));
	float slate_cleave = hash21(vec2(floor(cx) * 1.7 + 3.1, row_id * 2.3 + 1.9));
	albedo *= mix(0.91, 1.09, tile_var * nyq_x * detail_fade + 0.5 * (1.0 - nyq_x * detail_fade));
	albedo *= mix(1.0, 0.64, lap_shadow * 0.72);
	albedo *= mix(1.0, 0.80, joint_x * 0.55);

	// Valais ardoise split-slate mineral sheen: individual cleaved slates catch subtle sky/sun specular
	if (pal_id == 16) {
		float tile_sheen = mix(0.56, 0.92, slate_cleave * nyq_x * detail_fade + 0.5 * (1.0 - nyq_x * detail_fade));
		rough = clamp(mix(0.44, 0.74, tile_sheen), 0.42, 0.86);
		spec = mix(0.48, 0.34, tile_sheen);
		metal = max(metal, 0.05);
	}

	// Moss / alpine weathering along shaded eaves
	float moss_n = value_noise(wp.xz * 0.32 + vec2(3.7, 11.9));
	float moss_m = smoothstep(0.58, 0.86, moss_n) * (1.0 - smoothstep(0.72, 0.94, edge_ao)) * 0.28;
	albedo = mix(albedo, vec3(0.08, 0.10, 0.055), moss_m);
	rough = clamp(mix(rough, 0.92, moss_m), 0.42, 0.96);

	// Subtle weathered zinc ridge / hip flashing shimmer strictly at near-horizontal apex crests
	// (never wash entire 18-30 deg Valais pitched roofs where cos(pitch) = 0.86..0.95 in bright zinc!).
	float ridge_crest = smoothstep(0.955, 0.992, base_wn.y) * smoothstep(0.94, 0.995, edge_ao);
	if (ridge_crest > 0.01) {
		albedo = mix(albedo, vec3(0.11, 0.12, 0.135), ridge_crest * 0.22);
		metal = mix(metal, 0.22, ridge_crest * 0.22);
		rough = mix(rough, 0.62, ridge_crest * 0.22);
		spec = mix(spec, 0.36, ridge_crest * 0.22);
	}

	if (cam_dist < 110.0 && nyq_y > 0.05) {
		float lap_slope = ((1.0 - smoothstep(0.0, 0.18, fy)) * 0.55 - 0.10) * nyq_y * (1.0 - smoothstep(65.0, 110.0, cam_dist));
		surf_world_normal = normalize(surf_world_normal - t_v * (lap_slope * 0.30));
		custom_normal = true;
	}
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

// Single-pass Dark Reflective Fresnel Glazing + Interior Mapping + Varied Curtains/Blinds.
// Unified authority across all 4 Sion building shaders (kills both flat cyan stickers and void-black holes).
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
	out float out_spec,
	out vec3 out_glass_emiss
) {
	vec3 view_dir_w = normalize(cam_world_pos - wp);
	float ndotv = clamp(dot(wn, view_dir_w), 0.0, 1.0);
	float f1 = 1.0 - ndotv;
	float f2 = f1 * f1;
	float fresnel = 0.04 + 0.96 * f2 * f2 * f1;

	// Sun-azimuth / elevation-aware muted Valais sky + Alpine horizon + opposing warm facade reflection.
	vec3 refl_dir_w = reflect(-view_dir_w, wn);
	vec3 sun_d_raw = rtd_sun_bounce_dir.xyz;
	float sun_d_len = length(sun_d_raw);
	vec3 sun_d = (sun_d_len > 1e-4) ? (sun_d_raw / sun_d_len) : vec3(0.45, 0.55, 0.70);
	float sun_elev = clamp(sun_d.y, 0.0, 1.0);
	float ry = refl_dir_w.y;
	float horiz_band = exp(-abs(ry) * 4.2);
	float sky_mu = clamp(dot(refl_dir_w, sun_d), 0.0, 1.0);
	float warm_low_sun = 1.0 - smoothstep(0.08, 0.45, sun_elev);
	float abs_seed = abs(w_seed);
	// Calibrated Valais alpine sky + warm opposing-plaster reflection (photographic slate-blue-grey, never neon cyan!)
	vec3 zenith_col = mix(vec3(0.095, 0.135, 0.205), vec3(0.14, 0.155, 0.175), warm_low_sun);
	vec3 horiz_col = mix(vec3(0.225, 0.238, 0.252), vec3(0.28, 0.22, 0.16), warm_low_sun);
	vec3 facade_ground_refl = mix(vec3(0.042, 0.038, 0.034), vec3(0.095, 0.078, 0.060), fract(abs_seed * 3.7));
	vec3 sky_up = mix(horiz_col * 0.78, zenith_col * 0.85, pow(max(ry, 0.0), 0.62));
	vec3 sky_day = (ry >= 0.0)
		? sky_up
		: mix(facade_ground_refl * 1.25, facade_ground_refl * 0.62, clamp(-ry * 2.4, 0.0, 1.0));
	float mie_lobe = pow(max(sky_mu, 0.0), 10.0) * 0.10 + pow(max(sky_mu, 0.0), 56.0) * 0.36;
	vec3 sun_tint = mix(vec3(1.0, 0.94, 0.84), vec3(1.0, 0.72, 0.44), warm_low_sun);
	float sun_vis_w = clamp(rtd_sun_bounce_dir.w * 1.10, 0.25, 1.0);
	sky_day = (sky_day + horiz_col * horiz_band * 0.06 + sun_tint * mie_lobe * sun_vis_w) * mix(0.55, 1.0, overcast_dim);
	float refl_t = clamp(ry * 0.8 + 0.38, 0.0, 1.0);
	vec3 sky_night = mix(vec3(0.006, 0.010, 0.018), vec3(0.020, 0.034, 0.058), refl_t);
	vec3 sky_refl = mix(sky_day, sky_night, night_f);

	// Subtle interior room parallax tint (realistic unlit daylight bounce inside rooms)
	vec3 room_tint = mix(vec3(0.016, 0.019, 0.022), vec3(0.048, 0.038, 0.028), smoothstep(0.18, 0.88, fract(abs_seed * 11.7)) * (1.0 - night_f));
	vec3 room_col = room_tint * mix(0.76, 1.28, fract(abs_seed * 5.3));
	float im_fade = (1.0 - smoothstep(max_im_dist * 0.72, max_im_dist, cam_dist)) * win_detail_fade;
	float curtain_vis = 0.0;

	if (im_fade > 0.01) {
		vec3 R = -view_dir_w; // incoming ray into room (dot(R, N) < 0)
		vec2 room_uv = vec2(clamp(wx, 0.02, 0.98), clamp(wy, 0.02, 0.98));
		vec3 dir = vec3(
			dot(R, t_u) / 1.50,
			dot(R, t_v) / 1.65,
			max(1e-4, dot(R, -wn)) / 2.50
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
			0.34,
			1.0,
			smoothstep(0.0, 0.22, p_hit.x) * smoothstep(1.0, 0.78, p_hit.x)
				* smoothstep(0.0, 0.20, p_hit.y) * smoothstep(1.0, 0.80, p_hit.y)
		) * mix(1.0, 0.42, p_hit.z);

		vec3 surf_col;
		if (p_hit.y >= 0.996) {
			// Ceiling plaster / timber joists
			surf_col = mix(0.76, 1.0, step(0.10, fract(p_hit.z * 3.0))) * vec3(0.058, 0.054, 0.048);
		} else if (p_hit.y <= 0.004) {
			// Dark wood/stone floor
			surf_col = vec3(0.022, 0.019, 0.016);
		} else if (p_hit.z >= 0.996) {
			// Rear wall with 35% hollow dark doorway cutout
			float has_door = step(0.65, fract(abs_seed * 19.1));
			float in_door = step(0.38, p_hit.x) * step(p_hit.x, 0.62) * step(p_hit.y, 0.78) * has_door;
			surf_col = mix(vec3(0.050, 0.046, 0.040), vec3(0.008, 0.008, 0.009), in_door);
		} else {
			// Shaded interior plaster side walls
			surf_col = vec3(0.042, 0.038, 0.033);
		}
		// Subtle ambient darkening at night inside unlit interiors
		surf_col *= mix(1.0, 0.34, night_f) * corner_ao;
		// Subtle warm unlit interior depth (wood/plaster bounce behind glass)
		float warm_room = smoothstep(0.30, 0.88, fract(abs_seed * 17.3)) * (1.0 - night_f);
		surf_col += vec3(0.028, 0.020, 0.011) * warm_room * corner_ao * (1.0 - p_hit.z * 0.45);

		// Varied Swiss window treatments at z = 0.05..0.08: sheer lace curtains, Venetian/roller blinds,
		// or closed/half-closed interior wooden shutters (readable behind dark Fresnel glass!)
		float win_treat = fract(abs_seed * 13.73);
		if (win_treat < 0.76 && p_hit.z >= 0.06) {
			vec2 p_blind = room_uv + dir.xy * (0.06 / dir.z);
			if (win_treat < 0.36) {
				// Soft pleated Swiss sheer/lace curtains framing window sides (or full sheer voile)
				float full_voile = step(0.20, win_treat);
				float side_d = min(p_blind.x, 1.0 - p_blind.x);
				float curt_w = mix(0.26 + 0.14 * fract(abs_seed * 23.9), 0.54, full_voile);
				float fold = 0.76 + 0.24 * sin(p_blind.x * 46.0 + abs_seed * 19.0);
				float curt_m = (1.0 - smoothstep(curt_w * 0.62, curt_w, side_d)) * step(0.02, p_blind.y) * step(p_blind.y, 0.99);
				vec3 curt_col = mix(vec3(0.185, 0.178, 0.162), vec3(0.245, 0.228, 0.198), warm_room) * fold * mix(1.0, 0.28, night_f);
				float c_blend = curt_m * mix(0.82, 0.64, full_voile);
				surf_col = mix(surf_col, curt_col, c_blend);
				curtain_vis = max(curtain_vis, c_blend);
			} else if (win_treat < 0.60) {
				// Half-drawn Venetian blinds or roller shade dropped to varied height
				float tilt = (fract(abs_seed * 31.3) - 0.5) * 0.04;
				float blind_drop = 0.24 + 0.58 * fract(abs_seed * 7.9);
				if (p_blind.x > 0.02 && p_blind.x < 0.98 && p_blind.y < 0.99 && (p_blind.y + p_blind.x * tilt) > (1.0 - blind_drop)) {
					float slat_shade = mix(0.62, 1.0, 0.5 + 0.5 * sin(p_blind.y * 78.0));
					vec3 blind_base = mix(vec3(0.115, 0.110, 0.100), vec3(0.175, 0.165, 0.145), fract(abs_seed * 41.1));
					surf_col = blind_base * slat_shade * mix(1.0, 0.34, night_f);
					curtain_vis = max(curtain_vis, 0.65);
				}
			} else {
				// Closed or half-closed interior wooden shutters / dark slatted volet (varied shutter state!)
				float shut_h = 0.50 + 0.48 * fract(abs_seed * 29.1);
				if (p_blind.x > 0.02 && p_blind.x < 0.98 && p_blind.y > (1.0 - shut_h)) {
					float slat_s = mix(0.50, 1.0, 0.5 + 0.5 * sin(p_blind.y * 62.0));
					float center_seam = smoothstep(0.015, 0.04, abs(p_blind.x - 0.5));
					vec3 shut_col = mix(vec3(0.056, 0.048, 0.040), vec3(0.082, 0.086, 0.094), fract(abs_seed * 17.7));
					surf_col = shut_col * slat_s * mix(0.55, 1.0, center_seam) * mix(1.0, 0.32, night_f);
					curtain_vis = max(curtain_vis, 0.35);
				}
			}
		}

		room_col = mix(room_col, surf_col, im_fade);
	}

	room_col *= mix(0.62, 1.0, reveal_ao);

	// Smooth architectural glazing with subtle corner dust near sill & edges.
	float dust = clamp(1.0 - smoothstep(0.0, 0.18, min(wx, 1.0 - wx)) * smoothstep(0.0, 0.20, wy), 0.0, 0.42);
	float glass_rough = mix(0.11, 0.26, dust);
	float glass_spec = mix(0.46, 0.24, dust) * mix(0.55, 1.0, reveal_ao);
	float glass_metal = 0.0;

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

	// View-dependent Fresnel sky/facade reflection carried as physical reflected sky radiance in out_glass_emiss
	// so shadowed facades (rue_du_grand_pont, place_de_la_planta, av_de_france) reflect real sky instead of void-black!
	float eff_fresnel = clamp((0.09 + fresnel * 0.78) * mix(0.55, 1.0, reveal_ao) * (1.0 - dust * 0.32) * mix(1.0, shard_rim, broken_hole), 0.0, 0.72);
	vec3 glass_col = mix(room_col, sky_refl * 0.55, eff_fresnel * 0.35);
	// Light dust film near sill corners
	vec3 dust_col = mix(vec3(0.046, 0.043, 0.039), vec3(0.008, 0.010, 0.013), night_f);
	glass_col = mix(glass_col, dust_col, dust * 0.14 * (1.0 - broken_hole));

	// Reflected sky radiance + subtle backlit daylight bounce on sheer curtains/blinds behind glass
	vec3 refl_radiance = sky_refl * (eff_fresnel * 0.72) * (1.0 - broken_hole);
	vec3 curtain_bounce = room_col * (0.14 + 0.24 * curtain_vis) * (1.0 - night_f) * mix(0.55, 1.0, overcast_dim) * (1.0 - broken_hole);

	if (broken_hole > 0.01) {
		// Deep raw unlit void inside broken opening, crisp glass shard edge glint on rim
		vec3 void_col = room_col * 0.45 + vec3(0.004, 0.005, 0.006);
		glass_col = mix(glass_col, void_col, broken_hole * 0.88);
		float shard_line = smoothstep(0.02, 0.055, jagged) * (1.0 - smoothstep(0.055, 0.10, jagged));
		vec3 shard_col = mix(vec3(0.24, 0.27, 0.30), vec3(0.05, 0.06, 0.08), night_f);
		glass_col = mix(glass_col, shard_col, shard_line * 0.55 * step(0.05, broken_hole + (is_pre_broken ? 0.5 : 0.0)));
		glass_rough = mix(glass_rough, 0.92, broken_hole);
		glass_spec = mix(glass_spec, 0.10, broken_hole);
		glass_metal *= (1.0 - broken_hole);
	}

	vec3 far_glass = mix(vec3(0.016, 0.020, 0.026) * mix(0.55, 1.0, overcast_dim), vec3(0.003, 0.004, 0.006), night_f);
	vec3 far_emiss = sky_refl * clamp(0.08 + fresnel * 0.48, 0.0, 0.42) * (1.0 - night_f) * mix(0.55, 1.0, overcast_dim);
	out_col = mix(far_glass, glass_col, win_detail_fade);
	out_rough = mix(0.18, glass_rough, win_detail_fade);
	out_metal = glass_metal;
	out_spec = mix(0.38, glass_spec, win_detail_fade);
	out_glass_emiss = mix(far_emiss, refl_radiance + curtain_bounce, win_detail_fade);
}

// Deep shadowed Valais Old Town ground-floor shopfront interior parallax (kills fog-blank white grazing frames).
void eval_shopfront_window_pane(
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
	float night_f,
	float overcast_dim,
	out vec3 out_col,
	out float out_rough,
	out float out_metal,
	out float out_spec,
	out vec3 out_shop_emiss
) {
	vec3 view_dir_w = normalize(cam_world_pos - wp);
	float ndotv = clamp(dot(wn, view_dir_w), 0.0, 1.0);
	float f1 = 1.0 - ndotv;
	float f2 = f1 * f1;
	float fresnel = 0.03 + 0.97 * f2 * f2 * f1;

	float shop_var = fract(w_seed * 13.37);
	float warm_shop = smoothstep(0.15, 0.85, fract(w_seed * 7.91));
	vec3 room_col = mix(vec3(0.012, 0.011, 0.010), vec3(0.026, 0.018, 0.011), warm_shop);
	vec3 shop_glow = vec3(0.0);

	float im_fade = (1.0 - smoothstep(max_im_dist * 0.72, max_im_dist, cam_dist)) * win_detail_fade;
	if (im_fade > 0.01) {
		vec3 R = -view_dir_w;
		vec2 room_uv = vec2(clamp(wx, 0.02, 0.98), clamp(wy, 0.02, 0.98));
		vec3 dir = vec3(
			dot(R, t_u) / 2.20,
			dot(R, t_v) / 2.60,
			max(1e-4, dot(R, -wn)) / 3.40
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

		// Deep interior shadow falloff (dark recessed cavity under street arch/awning)
		float depth_ao = mix(0.92, 0.28, p_hit.z);
		float edge_box_ao = smoothstep(0.0, 0.22, p_hit.x) * smoothstep(1.0, 0.78, p_hit.x)
			* smoothstep(0.0, 0.16, p_hit.y) * smoothstep(1.0, 0.82, p_hit.y);
		float corner_ao = mix(0.28, 1.0, edge_box_ao) * depth_ao;

		vec3 surf_col;
		if (p_hit.y >= 0.994) {
			// Dark timber-beamed boutique ceiling + warm recessed pendant/track spots
			float lamp_d = length((p_hit.xz - vec2(0.5, 0.34)) * vec2(1.0, 1.2));
			float lamp = (1.0 - smoothstep(0.05, 0.22, lamp_d)) * (0.45 + 0.55 * warm_shop);
			surf_col = vec3(0.026, 0.020, 0.015) + vec3(0.24, 0.15, 0.065) * lamp;
			shop_glow += vec3(0.32, 0.20, 0.085) * lamp;
		} else if (p_hit.y <= 0.006) {
			// Oiled dark oak / quarry-tile shop floor catching display light
			surf_col = vec3(0.024, 0.018, 0.013);
		} else if (p_hit.z >= 0.994) {
			// Recessed shop back wall: warm display shelving / framed boutique backdrop
			float shelf_row = smoothstep(0.06, 0.14, fract(p_hit.y * 4.5));
			float shelf_col = step(0.14, p_hit.x) * step(p_hit.x, 0.86) * step(0.20, p_hit.y) * step(p_hit.y, 0.86);
			vec3 back_wall = mix(vec3(0.044, 0.036, 0.028), vec3(0.072, 0.048, 0.030), warm_shop);
			vec3 shelf_wood = vec3(0.024, 0.016, 0.010);
			surf_col = mix(back_wall, mix(shelf_wood, back_wall * 1.32, shelf_row), shelf_col);
			// Warm tungsten boutique display accent pool on back wall & shelving
			float back_pool = exp(-length((p_hit.xy - vec2(0.5, 0.55)) * vec2(1.10, 1.35)) * 1.55) * (0.60 + 0.40 * warm_shop);
			surf_col += vec3(0.22, 0.14, 0.058) * back_pool;
			shop_glow += vec3(0.32, 0.20, 0.082) * back_pool;
		} else {
			// Warm paneled boutique side walls with illuminated display shelving (visible at grazing street angles!)
			float side_shelf = smoothstep(0.08, 0.16, fract(p_hit.y * 4.2));
			float side_pool = exp(-abs(p_hit.y - 0.55) * 2.4) * (1.0 - p_hit.z * 0.55) * (0.55 + 0.45 * warm_shop);
			surf_col = mix(vec3(0.036, 0.026, 0.018), vec3(0.062, 0.046, 0.030), side_shelf) + vec3(0.14, 0.095, 0.044) * side_pool;
			shop_glow += vec3(0.20, 0.135, 0.060) * side_pool;
		}

		// Foreground display plinth, merchandise silhouettes & warm backlit boutique display signage at z = 0.24
		if (p_hit.z >= 0.24) {
			vec2 p_disp = room_uv + dir.xy * (0.24 / dir.z);
			if (p_disp.x > 0.06 && p_disp.x < 0.94 && p_disp.y > 0.0 && p_disp.y < 0.34) {
				// Warm-lit display pedestal / window counter
				vec3 ped_col = mix(vec3(0.078, 0.060, 0.042), vec3(0.145, 0.112, 0.076), shop_var);
				float ped_lit = 0.72 + 0.28 * (p_disp.y / 0.34);
				surf_col = mix(surf_col, ped_col * ped_lit, 0.90);
				shop_glow += vec3(0.12, 0.082, 0.036) * (0.50 + 0.50 * warm_shop) * ped_lit;
			} else if (p_disp.y >= 0.34 && p_disp.y < 0.70) {
				// Boutique display merchandise / framed showcase posters catching warm display light
				float item_x = fract(p_disp.x * (2.0 + floor(shop_var * 2.0)));
				float item_m = smoothstep(0.20, 0.28, item_x) * (1.0 - smoothstep(0.72, 0.80, item_x))
					* (1.0 - smoothstep(0.56, 0.70, p_disp.y));
				vec3 item_col = mix(vec3(0.11, 0.065, 0.038), vec3(0.074, 0.084, 0.088), fract(w_seed * 21.1));
				surf_col = mix(surf_col, item_col, item_m * 0.72);
				shop_glow += vec3(0.11, 0.070, 0.032) * item_m * (0.55 + 0.45 * warm_shop);
			}
			// Warm backlit interior boutique signage header / framed display lightbox (y in 0.70..0.87)
			if (p_disp.x > 0.12 && p_disp.x < 0.88 && p_disp.y >= 0.70 && p_disp.y <= 0.87) {
				float sign_edge = smoothstep(0.12, 0.16, p_disp.x) * smoothstep(0.88, 0.84, p_disp.x)
					* smoothstep(0.70, 0.73, p_disp.y) * smoothstep(0.87, 0.84, p_disp.y);
				float sign_type = fract(w_seed * 31.7);
				vec3 sign_tint = (sign_type < 0.42)
					? vec3(0.40, 0.27, 0.12) // warm amber-gold Swiss boutique plaque
					: ((sign_type < 0.76) ? vec3(0.36, 0.30, 0.22) : vec3(0.34, 0.12, 0.075)); // warm ivory or burgundy backlit box
				// Subtle calligraphic letter-band modulation (never flat rectangle)
				float glyph_band = smoothstep(0.75, 0.77, p_disp.y) * (1.0 - smoothstep(0.81, 0.83, p_disp.y));
				float glyph_pat = 0.70 + 0.30 * sin(p_disp.x * 58.0 + shop_var * 17.0);
				vec3 sign_val = sign_tint * mix(1.0, glyph_pat, glyph_band * 0.65);
				surf_col = mix(surf_col, sign_val * 0.55, sign_edge * 0.78);
				shop_glow += sign_val * sign_edge * (0.72 + 0.28 * warm_shop);
			}
		}

		surf_col *= corner_ao * mix(1.0, 0.55, night_f);
		room_col = mix(room_col, surf_col, im_fade);
		shop_glow *= im_fade * mix(0.95, 1.45, night_f);
	}

	// Upper arch & awning overhang shadow across top 35% of ground-floor display window
	float arch_shadow = mix(1.0, 0.42, smoothstep(0.60, 0.96, wy));
	room_col *= reveal_ao * arch_shadow;
	shop_glow *= mix(0.76, 1.0, reveal_ao) * mix(1.0, 0.68, smoothstep(0.68, 0.98, wy));

	// Restrained Alpine sky + warm street Fresnel reflection carried as physical reflection radiance
	float refl_y = reflect(-view_dir_w, wn).y;
	vec3 street_refl = mix(vec3(0.052, 0.056, 0.062), vec3(0.145, 0.165, 0.195), smoothstep(-0.08, 0.42, refl_y)) * mix(0.52, 1.0, overcast_dim);
	street_refl = mix(street_refl, vec3(0.008, 0.010, 0.015), night_f);
	float shop_fresnel = clamp((0.08 + fresnel * 0.68) * mix(0.60, 1.0, reveal_ao), 0.0, 0.62);
	vec3 glass_col = mix(room_col, street_refl * 0.45, shop_fresnel * 0.35);

	vec3 far_shop = vec3(0.018, 0.016, 0.014);
	out_col = mix(far_shop, glass_col, win_detail_fade);
	out_rough = mix(0.20, 0.14, win_detail_fade);
	out_metal = 0.0;
	out_spec = mix(0.32, 0.46, win_detail_fade);
	out_shop_emiss = (shop_glow + street_refl * shop_fresnel * 0.58 * (1.0 - night_f)) * win_detail_fade;
}

// Shared Old Town Valais plaster base palette (single authority for RCGA shells and Brokkr kit CLOD).
vec3 eval_oldtown_plaster_base(int pal_id, int bldg_slot) {
	float h_pick = hash21(vec2(float(bldg_slot) * 1.73 + 0.31, float(pal_id) * 3.11 + 0.79));
	float h_var = hash21(vec2(float(bldg_slot) * 3.91 + 2.3, float(pal_id) * 1.47 + 0.61));
	float h_lum = hash21(vec2(float(bldg_slot) * 5.17 + 1.9, float(pal_id) * 0.83 + 4.7));
	vec3 target_plaster;
	if (pal_id == 2) {
		// Valais sunshine butter-ochre / warm honey yellow family (valere_majorie.jpg)
		if (h_pick < 0.48) {
			target_plaster = vec3(0.71, 0.57, 0.30); // Valais butter ochre
		} else if (h_pick < 0.80) {
			target_plaster = vec3(0.66, 0.58, 0.41); // sunlit straw-sand
		} else {
			target_plaster = vec3(0.70, 0.64, 0.50); // pale champagne cream
		}
	} else if (pal_id == 3) {
		// Crisp ivory-cream / alpine whitewash / pale stone-grey family
		if (h_pick < 0.38) {
			target_plaster = vec3(0.69, 0.66, 0.59); // warm ivory cream
		} else if (h_pick < 0.66) {
			target_plaster = vec3(0.70, 0.69, 0.66); // sunlit alpine whitewash
		} else if (h_pick < 0.84) {
			target_plaster = vec3(0.52, 0.51, 0.48); // pale stone grey
		} else {
			target_plaster = vec3(0.67, 0.56, 0.36); // golden yellow-cream accent
		}
	} else if (pal_id == 4) {
		// Dusty Venetian salmon-rose / Palais du Gouvernement blush family (place_de_la_planta.jpg)
		if (h_pick < 0.48) {
			target_plaster = vec3(0.61, 0.40, 0.34); // dusty Valais salmon-rose
		} else if (h_pick < 0.78) {
			target_plaster = vec3(0.65, 0.50, 0.44); // soft alpine blush plaster
		} else {
			target_plaster = vec3(0.67, 0.59, 0.51); // warm travertine cream
		}
	} else if (pal_id == 5) {
		// Muted historic Alpine sage green / celadon stone family
		if (h_pick < 0.50) {
			target_plaster = vec3(0.41, 0.49, 0.40); // alpine sage green
		} else if (h_pick < 0.78) {
			target_plaster = vec3(0.51, 0.55, 0.49); // pale celadon mineral grey-green
		} else {
			target_plaster = vec3(0.58, 0.57, 0.53); // pale limestone grey
		}
	} else {
		// pal_id == 6: Warm sandstone / Valais travertine / bright ochre-cream mix
		if (h_pick < 0.30) {
			target_plaster = vec3(0.63, 0.54, 0.41); // warm sandstone
		} else if (h_pick < 0.55) {
			target_plaster = vec3(0.70, 0.65, 0.56); // bright ivory cream
		} else if (h_pick < 0.72) {
			target_plaster = vec3(0.52, 0.52, 0.50); // crisp alpine stone-grey
		} else if (h_pick < 0.86) {
			target_plaster = vec3(0.70, 0.55, 0.31); // Valais sunshine ochre
		} else {
			target_plaster = vec3(0.60, 0.41, 0.34); // dusty Venetian rose
		}
	}
	target_plaster *= mix(vec3(0.96, 0.99, 1.02), vec3(1.03, 0.99, 0.95), h_var);
	return target_plaster * mix(0.91, 1.08, h_lum);
}

// Shared kit semantic slot detailing: modulates shutters (30), casements (18),
// awnings (29), and civic stone surrounds (10/0) with BuildingPbrLibrary detail + cavity AO.
// Accepts optional cached PBR sample from eval_sion_building_fragment_core so kit slots
// never perform redundant sample_building_pbr_layer fetches.
void apply_kit_slot_surface_cached(
	vec3 wp,
	vec3 base_wn,
	vec3 t_u,
	vec3 t_v,
	vec2 uv_m,
	vec2 ddx_m,
	vec2 ddy_m,
	float kit_cam_dist,
	int kit_slot,
	int resolved_pal,
	int facade_style,
	int is_civic,
	float edge_ao,
	int cached_pbr_layer,
	vec3 cached_pbr_alb,
	vec4 cached_pbr_ormh,
	inout vec3 albedo,
	inout float metal,
	inout float rough,
	inout float spec,
	inout float surf_ao,
	inout vec3 surf_world_normal,
	inout bool custom_normal
) {
	float n_fade = 1.0 - smoothstep(75.0, 165.0, kit_cam_dist);
	float safe_edge = clamp(edge_ao, 0.0, 1.0);
	float punch_ao = pow(max(safe_edge, 0.0001), 1.65);
	float cavity_alb = mix(0.50, 1.03, pow(max(safe_edge, 0.0001), 1.45));
	float inv_cavity = 1.0 / max(cavity_alb, 0.20);
	bool is_wall = abs(base_wn.y) < 0.35;

	if (kit_slot == 30 && facade_style <= 1) {
		// Calibrated painted Valais louvered wood shutters (kills charred bark-noise 09_weathered_timber!)
		bool is_palais_gouv_shutter = (wp.x >= -350.0 && wp.x <= -290.0 && wp.z >= -165.0 && wp.z <= -120.0);
		vec3 sh_col;
		if (is_palais_gouv_shutter) {
			sh_col = vec3(0.135, 0.024, 0.026);
		} else if (resolved_pal == 12) {
			sh_col = vec3(0.115, 0.215, 0.138);
		} else if (resolved_pal == 13) {
			sh_col = vec3(0.225, 0.054, 0.048);
		} else if (resolved_pal == 16) {
			sh_col = (facade_style == 0) ? vec3(0.155, 0.185, 0.215) : vec3(0.095, 0.105, 0.122);
		} else if (resolved_pal == 14) {
			float sh_pick = hash21(floor(wp.xz * 0.22));
			sh_col = (facade_style == 0 && sh_pick < 0.62)
				? vec3(0.165, 0.195, 0.225)
				: vec3(0.165, 0.132, 0.102);
		} else if (resolved_pal == 24) {
			sh_col = vec3(0.105, 0.112, 0.125);
		} else {
			sh_col = albedo * inv_cavity;
		}
		float paint_grain = 1.0;
		float sh_ormh_ao = 1.0;
		if (has_pbr_array > 0.5) {
			vec3 t_alb;
			vec2 t_n_rg;
			vec4 t_ormh;
			sample_building_pbr_layer(9, uv_m * 0.65, ddx_m * 0.65, ddy_m * 0.65, t_alb, t_n_rg, t_ormh);
			paint_grain = eval_pbr_layer_detail_factor(t_alb, 9, 0.22);
			sh_ormh_ao = clamp(t_ormh.r, 0.18, 1.0);
		}
		float slat_pitch = 0.042;
		float slat_coord = wp.y / slat_pitch;
		float fw_slat = fwidth(slat_coord);
		float slat_nyq = (1.0 - smoothstep(0.25, 0.65, fw_slat)) * (1.0 - smoothstep(32.0, 82.0, kit_cam_dist));
		float slat_f = fract(slat_coord);
		float louver_shadow = smoothstep(0.0, 0.22, slat_f) * (1.0 - smoothstep(0.86, 1.0, slat_f));
		float louver_lit = mix(0.56, 1.10, louver_shadow);
		float rail_y = fract(wp.y / 1.35);
		float is_rail = (1.0 - smoothstep(0.0, 0.055, min(rail_y, 1.0 - rail_y))) + (1.0 - smoothstep(0.0, 0.035, abs(rail_y - 0.5)));
		is_rail = clamp(is_rail, 0.0, 1.0);
		float sh_bay_h = hash21(vec2(floor(dot(wp.xz, t_u.xz) / 2.15), floor(wp.y / 3.00)) + vec2(3.17, 7.91));
		sh_col *= mix(0.86, 1.14, sh_bay_h);
		float slat_mod = mix(louver_lit, 1.04, is_rail);
		sh_col *= mix(1.0, slat_mod, slat_nyq);
		if (slat_nyq > 0.02 && is_wall) {
			float louver_tilt = ((slat_f - 0.5) * 0.85 - 0.22) * (1.0 - is_rail) * slat_nyq;
			float ajar_yaw = (sh_bay_h - 0.5) * 0.14 * slat_nyq;
			surf_world_normal = normalize(base_wn + t_v * (louver_tilt * 0.55) + t_u * ajar_yaw);
			custom_normal = true;
		}
		albedo = sh_col * paint_grain * cavity_alb;
		metal = 0.02;
		rough = clamp(mix(0.48, 0.62, 1.0 - louver_shadow * slat_nyq) + (1.0 - safe_edge) * 0.14, 0.42, 0.84);
		spec = 0.46;
		surf_ao = clamp(min(surf_ao, sh_ormh_ao) * mix(0.14, 1.0, punch_ao), 0.10, 1.0);
	} else if (kit_slot == 18 && facade_style <= 1) {
		float frame_detail = 1.0;
		float frame_rough = 0.76;
		float frame_ao = 1.0;
		if (has_pbr_array > 0.5) {
			vec3 f_alb;
			vec2 f_n_rg;
			vec4 f_ormh;
			sample_building_pbr_layer(2, uv_m, ddx_m, ddy_m, f_alb, f_n_rg, f_ormh);
			frame_detail = eval_pbr_layer_detail_factor(f_alb, 2, 0.85);
			frame_rough = f_ormh.g;
			frame_ao = f_ormh.r;
			if (n_fade > 0.01) {
				surf_world_normal = apply_tangent_normal_rg(t_u, t_v, base_wn, f_n_rg, 0.55 * n_fade);
				custom_normal = true;
			}
		}
		bool is_palais_mullion = (wp.x >= -350.0 && wp.x <= -290.0 && wp.z >= -165.0 && wp.z <= -120.0);
		vec3 frame_base = is_palais_mullion ? vec3(0.20, 0.18, 0.16) : vec3(0.39, 0.37, 0.33);
		albedo = frame_base * frame_detail * cavity_alb;
		metal = 0.00;
		rough = clamp(mix(0.72, frame_rough, 0.55) + (1.0 - safe_edge) * 0.12, 0.54, 0.92);
		spec = 0.36;
		surf_ao = clamp(min(surf_ao, frame_ao) * mix(0.10, 0.92, punch_ao), 0.08, 0.95);
		if (facade_style == 0 && has_dem_tex > 0.5) {
			float max_idx = dem_grid_res - 1.0;
			vec2 dem_uv = ((wp.xz + map_size * 0.5) / map_size * max_idx + 0.5) / dem_grid_res;
			float kit_terrain_y = dem_min_y + textureLod(base_dem_tex, clamp(dem_uv, vec2(0.0), vec2(1.0)), 0.0).r * dem_scale_span;
			if ((wp.y - kit_terrain_y) < 3.15) {
				albedo *= vec3(0.58, 0.54, 0.48);
				rough = clamp(rough, 0.52, 0.88);
			}
		}
	} else if (kit_slot == 29 && facade_style <= 1) {
		vec3 aw_col = albedo * inv_cavity;
		if (resolved_pal == 16) aw_col = vec3(0.16, 0.24, 0.34);
		else if (resolved_pal == 14) aw_col = vec3(0.19, 0.11, 0.065);
		else if (resolved_pal == 18) aw_col = vec3(0.62, 0.58, 0.50);
		else if (resolved_pal == 27) aw_col = vec3(0.44, 0.31, 0.12);
		float cloth_detail = 1.0;
		float cloth_rough = 0.86;
		float cloth_ao = 1.0;
		if (has_pbr_array > 0.5) {
			vec3 a_alb;
			vec2 a_n_rg;
			vec4 a_ormh;
			sample_building_pbr_layer(0, uv_m, ddx_m, ddy_m, a_alb, a_n_rg, a_ormh);
			cloth_detail = eval_pbr_layer_detail_factor(a_alb, 0, 1.45);
			cloth_rough = a_ormh.g;
			cloth_ao = clamp(a_ormh.r, 0.18, 1.0);
		}
		float stripe_fade = 1.0 - smoothstep(25.0, 75.0, kit_cam_dist);
		float stripe_u = dot(wp.xz, vec2(base_wn.z, -base_wn.x));
		float stripe = step(0.5, fract(stripe_u / 0.22));
		float weave = sin(stripe_u * 85.0) * cos(wp.y * 85.0);
		float cloth_macro = value_noise(wp.xz * 0.85 + vec2(3.1, 7.7));
		aw_col = mix(aw_col, mix(aw_col, vec3(0.74, 0.71, 0.64), 0.38), stripe * stripe_fade * 0.55);
		aw_col *= cloth_detail * (1.0 + 0.05 * weave * stripe_fade) * mix(0.86, 1.10, cloth_macro);
		albedo = aw_col * cavity_alb;
		metal = 0.00;
		rough = clamp(mix(0.88, cloth_rough, 0.45) + (cloth_macro - 0.5) * 0.14 + (1.0 - safe_edge) * 0.08, 0.78, 0.97);
		spec = 0.20;
		surf_ao = clamp(min(surf_ao, cloth_ao) * mix(0.10, 1.0, punch_ao), 0.08, 1.0);
	} else if (is_civic == 1 && (kit_slot == 10 || kit_slot == 0)) {
		float c_detail = 1.0;
		float c_rough = 0.82;
		if (has_pbr_array > 0.5) {
			vec3 c_alb;
			vec4 c_ormh;
			if (cached_pbr_layer == 2) {
				c_alb = cached_pbr_alb;
				c_ormh = cached_pbr_ormh;
			} else {
				vec2 c_n_rg;
				sample_building_pbr_layer(2, uv_m, ddx_m, ddy_m, c_alb, c_n_rg, c_ormh);
			}
			c_detail = eval_pbr_layer_detail_factor(c_alb, 2, 1.45);
			c_rough = c_ormh.g;
		}
		vec3 civic_stone = vec3(0.56, 0.54, 0.49) * c_detail * cavity_alb;
		albedo = mix(albedo, civic_stone, 0.35);
		rough = clamp(mix(rough, c_rough, 0.30), 0.56, 0.95);
	}

	if (kit_slot == 31 && resolved_pal == 4 && wp.x >= -350.0 && wp.x <= -290.0 && wp.z >= -165.0 && wp.z <= -120.0) {
		albedo = mix(albedo, vec3(0.455, 0.285, 0.225) * mix(0.45, 1.02, pow(max(safe_edge, 0.0001), 1.50)), 0.55);
	}
}

void eval_sion_building_fragment_core(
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
	float max_uv_grad_m,
	vec3 roof_ortho_lin,
	int has_roof_ortho,
	int kit_slot,
	int is_civic,
	bool apply_kit_slot,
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
	// Guard degenerate input normals so normalize/cross can never emit NaN -> void-black pixels
	base_wn = (length(base_wn) > 1e-4) ? normalize(base_wn) : vec3(0.0, 1.0, 0.0);
	vec3 surf_world_normal = base_wn;
	bool custom_normal = false;

	float night_f = clamp(rtd_lighting_env.x, 0.0, 1.0);
	float overcast_dim = clamp(rtd_lighting_env.y, 0.15, 1.0);
	bool is_wall = abs(base_wn.y) < 0.35;
	bool is_solar_panel = (pal_id == 28);
	bool is_flat_roof = (base_wn.y > 0.965 && pal_id == 17)
		|| (base_wn.y > 0.985 && (pal_id == 15 || pal_id == 16));

	// Right-handed wall/roof tangent frame (t_u right, t_v up/upslope, base_wn outward)
	vec3 raw_tu = (abs(base_wn.y) > 0.92)
		? vec3(1.0, 0.0, 0.0)
		: cross(vec3(0.0, 1.0, 0.0), base_wn);
	vec3 t_u = (length(raw_tu) > 1e-4) ? normalize(raw_tu) : vec3(1.0, 0.0, 0.0);
	vec3 ortho_tu = t_u - base_wn * dot(t_u, base_wn);
	t_u = (length(ortho_tu) > 1e-4) ? normalize(ortho_tu) : vec3(1.0, 0.0, 0.0);
	vec3 t_v = normalize(cross(base_wn, t_u));

	vec2 uv_m = is_wall
		? vec2(dot(wp, t_u), -wp.y)
		: (is_flat_roof ? wp.xz : vec2(dot(wp, t_u), -dot(wp, t_v)));
	// Compute screen-space derivatives unconditionally before any per-pixel branches
	vec2 ddx_m = dFdx(uv_m);
	vec2 ddy_m = dFdy(uv_m);
	float fw_wp_y = fwidth(wp.y);
	if (max_uv_grad_m > 0.0) {
		float lx = length(ddx_m);
		float ly = length(ddy_m);
		if (lx > max_uv_grad_m) ddx_m *= (max_uv_grad_m / lx);
		if (ly > max_uv_grad_m) ddy_m *= (max_uv_grad_m / ly);
		fw_wp_y = min(fw_wp_y, max_uv_grad_m);
	}
	float wall_u = dot(wp, t_u);
	float pbr_crepis_detail = 1.0;
	float pbr_roof_detail = 1.0;
	float macro_var = value_noise(uv_m * 0.11 + vec2(float(bldg_slot) * 0.37, float(pal_id) * 1.13));
	float blotch_var = value_noise(uv_m * 0.34 + vec2(float(zone_idx) * 2.13, float(bldg_slot) * 1.71));
	float macro_weather = macro_var * 0.58 + blotch_var * 0.42;

	int cached_pbr_layer = -1;
	vec3 cached_pbr_alb = vec3(1.0);
	vec4 cached_pbr_ormh = vec4(1.0);
	bool kit_pbr_override = apply_kit_slot && (facade_style <= 1) && (kit_slot == 30 || kit_slot == 18 || kit_slot == 29);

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
	} else if (has_pbr_array > 0.5 && !kit_pbr_override) {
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
			if (sample_uv_m == uv_m) {
				cached_pbr_layer = pbr_layer;
				cached_pbr_alb = pbr_alb;
				cached_pbr_ormh = pbr_ormh;
			}

			albedo = blend_luminance_anchored_albedo(albedo, pbr_alb, pbr_layer, direct_pbr_w);
			pbr_crepis_detail = eval_pbr_layer_detail_factor(pbr_alb, pbr_layer, (pbr_layer == 0 || pbr_layer == 4 || pbr_layer == 8) ? 1.85 : 1.35);
			pbr_roof_detail = eval_pbr_layer_detail_factor(pbr_alb, pbr_layer, 1.35);
			// Macro weathering variation breaks any periodic tiling across long walls/roofs
			albedo *= mix(0.84, 1.12, macro_weather);
			surf_ao = clamp(pbr_ormh.r, 0.18, 1.0);
			bool is_metal_cladding = (pbr_layer == 5 || pal_id == 9 || pal_id == 20 || pal_id == 23);
			if (is_metal_cladding) {
				rough = clamp(mix(rough, pbr_ormh.g, 0.78), 0.18, 0.96);
			} else {
				float r_contrast = clamp(0.80 + (pbr_ormh.g - 0.80) * 1.80, 0.46, 0.97);
				rough = clamp(mix(rough, r_contrast, 0.82) + (macro_weather - 0.5) * 0.24, 0.56, 0.96);
			}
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
	// Per-building Swiss Valais alpine plaster palette preserving pal_id character + crepis relief!
	if (facade_style == 0) {
		if (pal_id == 12) {
			// Valais heritage muted alpine sage-green wooden shutters / awnings
			albedo = vec3(0.105, 0.205, 0.125);
			metal = 0.02;
			rough = 0.54;
		} else if (pal_id == 13) {
			// Sion Old Town muted oxblood/burgundy shutters / shopfront awnings
			albedo = vec3(0.225, 0.052, 0.046);
			metal = 0.02;
			rough = 0.54;
		} else if (pal_id == 18) {
			// Weathered warm cream-limestone surrounds & casement trim (never plastic PVC white)
			albedo = vec3(0.55, 0.52, 0.46);
			metal = 0.00;
			rough = 0.82;
		} else if (is_wall && (pal_id >= 2 && pal_id <= 6)) {
			vec3 target_plaster = eval_oldtown_plaster_base(pal_id, bldg_slot);
			albedo = target_plaster * pbr_crepis_detail * mix(0.86, 1.12, macro_weather);
			rough = clamp(rough + (macro_weather - 0.5) * 0.20, 0.58, 0.96);
		}
		// Crisp horizontal painted louver slats on Old Town wooden shutters (pal 12, 13)
		if ((pal_id == 12 || pal_id == 13) && abs(base_wn.y) < 0.5 && cam_dist < 75.0) {
			float slat_fade = 1.0 - smoothstep(28.0, 75.0, cam_dist);
			float slat_ph = fract(wp.y / 0.038);
			float slat_shade = mix(0.52, 1.08, smoothstep(0.08, 0.36, slat_ph) * (1.0 - smoothstep(0.84, 0.98, slat_ph)));
			albedo *= mix(1.0, slat_shade, slat_fade);
		}
	} else if (is_wall && facade_style == 1 && (pal_id >= 2 && pal_id <= 6)) {
		// SwissCrepis (Clavau hillside / Suburban): unified Valais plaster palette matching Brokkr kit CLOD
		vec3 target_plaster = eval_oldtown_plaster_base(pal_id, bldg_slot);
		albedo = target_plaster * pbr_crepis_detail * mix(0.88, 1.11, macro_weather);
		rough = clamp(rough + (macro_weather - 0.5) * 0.18, 0.58, 0.96);
	} else if (is_wall && facade_style == 2 && (pal_id == 7 || pal_id == 8)) {
		// VissigenConcrete: per-building architectural concrete sub-palettes (travertine, cream precast, stone-grey, bronze/slate)
		float h_c = hash21(vec2(float(bldg_slot) * 2.37 + 0.41, float(pal_id) * 4.19 + 1.13));
		float h_clum = hash21(vec2(float(bldg_slot) * 5.03 + 1.7, float(pal_id) * 1.31 + 2.9));
		vec3 conc_base;
		if (h_c < 0.28) {
			conc_base = vec3(0.46, 0.43, 0.37); // warm travertine concrete
		} else if (h_c < 0.56) {
			conc_base = vec3(0.56, 0.53, 0.47); // cream precast panel
		} else if (h_c < 0.80) {
			conc_base = vec3(0.38, 0.39, 0.40); // cool architectural stone-grey
		} else {
			conc_base = vec3(0.32, 0.30, 0.28); // warm bronze-slate concrete
		}
		albedo = conc_base * pbr_crepis_detail * mix(0.88, 1.10, macro_weather) * mix(0.92, 1.08, h_clum);
	} else if (is_wall && facade_style == 3 && (pal_id == 9 || pal_id == 20)) {
		// IndustrialSteel: per-building cladding sub-palettes (anthracite, zinc, alpine blue-grey, sage, warm sand)
		float h_s = hash21(vec2(float(bldg_slot) * 3.17 + 0.53, float(pal_id) * 2.83 + 0.71));
		float h_slum = hash21(vec2(float(bldg_slot) * 4.61 + 2.1, float(pal_id) * 1.17 + 3.3));
		vec3 steel_base;
		if (h_s < 0.22) {
			steel_base = vec3(0.14, 0.15, 0.17); // anthracite metal cladding
		} else if (h_s < 0.44) {
			steel_base = vec3(0.34, 0.36, 0.38); // weathered zinc
		} else if (h_s < 0.66) {
			steel_base = vec3(0.24, 0.30, 0.35); // alpine blue-grey
		} else if (h_s < 0.84) {
			steel_base = vec3(0.28, 0.34, 0.29); // muted sage cladding
		} else {
			steel_base = vec3(0.42, 0.38, 0.31); // warm sand corrugated cladding
		}
		albedo = steel_base * pbr_crepis_detail * mix(0.90, 1.10, macro_weather) * mix(0.93, 1.07, h_slum);
	}

	// Cut S4 + Wave 1 Valais Slate calibration: real SWISSIMAGE 10cm roof albedo replacement
	// with noon-glare compression on pitched Valais slate roofs (valere_majorie.jpg / place_de_la_planta.jpg).
	bool is_pitched_roof_surface = (!is_flat_roof && !is_solar_panel && base_wn.y >= 0.35 && (pal_id == 15 || pal_id == 16 || pal_id == 17));
	if (base_wn.y >= 0.35 && !is_solar_panel && has_roof_ortho == 1) {
		float o_lum = dot(roof_ortho_lin, vec3(0.2126, 0.7152, 0.0722));
		if (is_pitched_roof_surface) {
			bool is_terra_ortho = (pal_id == 15)
				|| (roof_ortho_lin.r > roof_ortho_lin.b * 1.32 && roof_ortho_lin.r > roof_ortho_lin.g * 1.14 && o_lum > 0.04);
			if (is_terra_ortho) {
				float o_clamped_lum = mix(0.055, 0.165, smoothstep(0.04, 0.38, o_lum));
				vec3 o_alb = (o_lum > 1e-4) ? (roof_ortho_lin * (o_clamped_lum / o_lum)) : vec3(o_clamped_lum);
				albedo = clamp(o_alb, vec3(0.025), vec3(0.32)) * pbr_roof_detail * mix(0.90, 1.10, macro_weather);
			} else {
				// Compress summer-noon ortho specular wash into authentic cool mid-dark Valais ardoise slate
				// with cleaved-slate mineral sheen (matching Cathedral Notre-Dame & real Sion roofs).
				float o_clamped_lum = mix(0.032, 0.088, smoothstep(0.03, 0.44, o_lum));
				vec3 o_alb = (o_lum > 1e-4) ? (roof_ortho_lin * (o_clamped_lum / o_lum)) : vec3(o_clamped_lum);
				vec3 slate_col = vec3(o_clamped_lum) * vec3(0.84, 0.92, 1.08);
				albedo = clamp(mix(o_alb, slate_col, 0.64), vec3(0.022), vec3(0.115)) * pbr_roof_detail * mix(0.90, 1.10, macro_weather);
				rough = clamp(mix(rough, 0.58, 0.65), 0.46, 0.78);
				spec = 0.44;
				metal = 0.05;
			}
		} else {
			// Compress summer-noon SWISSIMAGE glare on flat gravel/bitumen roofs so hillside & urban boxes
			// never read as bleached white slabs (valere_majorie.jpg / valere_tourbillon_hills.jpg).
			float o_clamped_lum = mix(0.024, 0.082, smoothstep(0.03, 0.52, o_lum));
			vec3 o_alb = (o_lum > 1e-4) ? (roof_ortho_lin * (o_clamped_lum / o_lum)) : vec3(o_clamped_lum);
			vec3 neutral_gravel = vec3(o_clamped_lum) * vec3(0.88, 0.93, 1.04);
			albedo = clamp(mix(o_alb, neutral_gravel, 0.50), vec3(0.016), vec3(0.105)) * pbr_roof_detail * mix(0.90, 1.10, macro_weather);
			rough = clamp(mix(rough, 0.89, 0.60), 0.74, 0.96);
			spec = 0.20;
		}
	} else if (is_pitched_roof_surface && (pal_id == 16 || pal_id == 17)) {
		// Fallback dark cool Valais ardoise slate with subtle mineral sheen on distant CLOD LODs
		albedo = clamp(albedo * 0.72, vec3(0.022), vec3(0.095));
		rough = clamp(mix(rough, 0.58, 0.55), 0.46, 0.78);
		spec = 0.42;
		metal = 0.05;
	} else if (base_wn.y >= 0.35 && !is_solar_panel && (pal_id == 16 || pal_id == 17 || is_flat_roof || (cam_dist > 160.0 && base_wn.y >= 0.72 && (pal_id == 7 || pal_id == 8)))) {
		// Fallback dark weathered Valais slate/gravel on distant CLOD LODs or flat hillside caps without ortho
		float f_lum = dot(albedo, vec3(0.2126, 0.7152, 0.0722));
		float target_lum = clamp(f_lum * 0.38, 0.024, 0.072);
		vec3 f_alb = (f_lum > 1e-4) ? (albedo * (target_lum / f_lum)) : vec3(target_lum);
		albedo = mix(f_alb, vec3(target_lum) * vec3(0.88, 0.93, 1.04), 0.55);
		rough = clamp(max(rough, 0.84), 0.74, 0.96);
		spec = 0.22;
	}

	if (is_flat_roof && !is_solar_panel) {
		apply_flat_roof_overlays(wp, base_wn, cam_dist, pal_id, edge_ao, has_roof_ortho, albedo, metal, rough, spec, surf_world_normal);
		custom_normal = true;
	} else if (is_pitched_roof_surface) {
		apply_pitched_roof_detail(uv_m, wp, base_wn, t_u, t_v, cam_dist, (pal_id == 15) ? 15 : 16, edge_ao, albedo, metal, rough, spec, surf_world_normal, custom_normal);
	}

	// Quality-tiered Interior Mapping distance (Medium=65m, High=145m so Palais @105m gets full curtains/blinds, Ultra=165m)
	float max_im_dist = (building_quality_tier < 0.5) ? 65.0 : ((building_quality_tier >= 1.5) ? 165.0 : 145.0);
	float win_max_dist = max_im_dist;
	bool mid_detail = cam_dist <= win_max_dist;
	bool near_detail = cam_d2 <= 3600.0; // 60m analytical sill/drip & spall-lip detail
	bool band_detail = cam_dist <= 155.0; // Crisp limestone plinth & horizontal stringcourse belt molding up to 155m
	bool strat_active = enable_damage_peel && dmg >= 0.015 && cam_d2 <= 10000.0;

	float bump_u = 0.0;
	float bump_v = 0.0;

	float terrain_y = wp.y;
	bool sampled_dem = false;
	bool need_dem_mid = (mid_detail || band_detail) && is_wall && pal_id != 24;
	if (has_dem_tex > 0.5 && (need_dem_mid || rtd_sky_vis_params.w > 0.001)) {
		float max_idx = dem_grid_res - 1.0;
		vec2 dem_uv = ((wp.xz + map_size * 0.5) / map_size * max_idx + 0.5) / dem_grid_res;
		terrain_y = dem_min_y + textureLod(base_dem_tex, clamp(dem_uv, vec2(0.0), vec2(1.0)), 0.0).r * dem_scale_span;
		sampled_dem = true;
	}

	if (mid_detail || band_detail) {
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
			} else if (band_detail && is_wall && (facade_style == 0 || facade_style == 1) && (pal_id >= 2 && pal_id <= 6)) {
				// Dressed limestone ground-floor base contrast + crisp horizontal belt molding / stringcourse
				// Anchored to ground height h_local (0..3.1m ground story) rather than wrapped kit UV!
				float band_fade = 1.0 - smoothstep(105.0, 155.0, cam_dist);
				float aa_y = clamp(fw_wp_y * 1.15, 0.015, 0.14);
				float base_style_h = hash21(vec2(float(bldg_slot) * 2.13 + 0.41, float(pal_id) * 1.79 + 0.23));

				if (sampled_dem) {
					// 1) Granite/limestone splash plinth band (0..0.48m)
					float plinth_m = (1.0 - smoothstep(0.42 - aa_y, 0.50 + aa_y, h_local)) * band_fade;
					if (plinth_m > 0.005) {
						vec3 plinth_col = mix(vec3(0.32, 0.31, 0.29), vec3(0.42, 0.40, 0.37), step(0.5, base_style_h));
						float ash_tex = 0.86 + 0.28 * value_noise(vec2(wall_u * 1.4, h_local * 3.8));
						albedo = mix(albedo, plinth_col * ash_tex * mix(1.0, pbr_crepis_detail, 0.70), plinth_m * 0.85);
						rough = mix(rough, clamp(0.84 + (macro_weather - 0.5) * 0.16, 0.68, 0.94), plinth_m);
					}

					// 2) Contrasting ground-floor facade base (0.48..3.08m) on ~62% of OldTownHeritage buildings
					//    (rusticated pale limestone ashlar OR warm Valais ochre-stone base band under cream/rose upper!)
					if (facade_style == 0 && base_style_h < 0.62) {
						float gf_mask = smoothstep(0.44 - aa_y, 0.52 + aa_y, h_local)
							* (1.0 - smoothstep(3.00 - aa_y, 3.08 + aa_y, h_local)) * band_fade;
						if (gf_mask > 0.005) {
							vec3 gf_col = (base_style_h < 0.36)
								? vec3(0.60, 0.58, 0.53) // pale dressed Valais limestone ashlar
								: vec3(0.66, 0.52, 0.30); // warm Place du Midi ochre civic base
							// Subtle horizontal rustication courses every 0.52m
							float course_f = fract(h_local / 0.52);
							float course_nyq = 1.0 - smoothstep(0.18, 0.52, fw_wp_y / 0.52);
							float groove = (1.0 - smoothstep(0.02, 0.085, min(course_f, 1.0 - course_f))) * course_nyq;
							float gf_noise = 0.90 + 0.20 * value_noise(vec2(wall_u * 0.75, h_local * 1.8));
							vec3 rust_col = gf_col * gf_noise * mix(1.0, pbr_crepis_detail, 0.75) * mix(1.0, 0.74, groove * 0.55);
							albedo = mix(albedo, rust_col, gf_mask * 0.72);
							if (near_detail) {
								bump_v += (course_f < 0.085 ? -0.42 : (course_f > 0.915 ? 0.42 : 0.0)) * groove * gf_mask;
							}
						}
					}

					// 3) Subtle stone belt course / stringcourse molding between ground floor & upper stories (~3.10m)
					//    Blended with building plaster hue so yellow Valais facades never get a stark horizontal stripe.
					float belt_d = h_local - 3.08;
					float belt_m = (1.0 - smoothstep(0.08, 0.12 + aa_y, abs(belt_d))) * band_fade;
					float belt_top_lit = (1.0 - smoothstep(0.0, 0.06 + aa_y, abs(belt_d - 0.08))) * band_fade;
					float belt_under_ao = (1.0 - smoothstep(0.0, 0.09 + aa_y, abs(belt_d + 0.11))) * band_fade;
					if (belt_m > 0.005 || belt_under_ao > 0.005) {
						vec3 mold_stone = mix(albedo * 1.06, vec3(0.66, 0.64, 0.58) * mix(1.0, pbr_crepis_detail, 0.55), 0.42);
						albedo *= mix(1.0, 0.76, belt_under_ao * 0.65);
						surf_ao *= mix(1.0, 0.68, belt_under_ao * 0.70);
						albedo = mix(albedo, mold_stone, belt_m * 0.58);
						albedo = mix(albedo, mold_stone * 1.10, belt_top_lit * 0.26);
						rough = mix(rough, clamp(0.78 + (macro_weather - 0.5) * 0.14, 0.64, 0.92), belt_m);
						if (near_detail) {
							bump_v += clamp(-belt_d * 8.5, -1.0, 1.0) * belt_m * 0.62;
						}
					}

					// 4) Whisper-subtle upper-story sill lines on non-ochre OldTownHeritage only (prevents yellow plaster banding)
					if (facade_style == 0 && pal_id != 2 && h_local > 4.2) {
						float ustory_f = fract((h_local - 3.08) / 3.10);
						float us_dist = min(ustory_f, 1.0 - ustory_f) * 3.10;
						float us_nyq = 1.0 - smoothstep(0.16, 0.48, fw_wp_y / 3.10);
						float us_band = (1.0 - smoothstep(0.03, 0.065 + aa_y, us_dist)) * band_fade * us_nyq;
						albedo = mix(albedo, albedo * 1.06, us_band * 0.06);
						if (near_detail && us_band > 0.02) {
							bump_v += (ustory_f < 0.08 ? -0.10 : 0.10) * us_band;
						}
					}
				}
			}
		} else if (pal_id == 11) {
			// Geometric recessed window glass & uncapped curtain-wall ribbons (PAL_WINDOW_DARK_GLASS)
			float win_detail_fade = 1.0 - smoothstep(win_max_dist * 0.82, win_max_dist, cam_dist);
			float frame_mask = 0.0;
			float reveal_ao = 1.0;
			float wx = (has_win == 1 && is_wall)
				? fract(uv.x)
				: clamp(uv.x, 0.0, 1.0);
			float wy = clamp(uv.y, 0.0, 1.0);
			if (is_wall && win_detail_fade > 0.01) {
				float ex = min(wx, 1.0 - wx);
				float ey = min(wy, 1.0 - wy);
				reveal_ao = mix(1.0, mix(0.28, 1.0, smoothstep(0.01, 0.15, ex) * smoothstep(0.01, 0.17, ey)), win_detail_fade);
				if (has_win == 1) {
					float outer_bar = step(ex, 0.048) + step(ey, 0.065);
					float transom_h = step(abs(wy - 0.66), 0.028);
					frame_mask = clamp(outer_bar + transom_h, 0.0, 1.0) * win_detail_fade;
				}
			}

			float pane_idx = (has_win == 1 && is_wall)
				? floor(uv.x)
				: floor(wall_u * 0.65);
			float w_seed = hash21(vec2(pane_idx, floor(wp.y / 3.00)) + vec2(float(bldg_slot) * 3.1, float(zone_idx) * 1.7));
			bool blast_broken = strat_active && dmg > 0.12;
			float blast_hole = blast_broken ? smoothstep(0.25, 0.65, dmg * 1.15 + (spall_n - 0.5) * 0.35) : 0.0;

			// Subtle historical float-glass pane warp so adjacent windows reflect slightly distinct sky/street angles
			vec3 glass_wn = base_wn;
			if (is_wall && win_detail_fade > 0.05) {
				float warp_u = (fract(w_seed * 19.3) - 0.5) * 0.055 + sin(wx * 3.14159) * 0.018;
				float warp_v = (fract(w_seed * 37.1) - 0.5) * 0.045 + cos(wy * 3.14159) * 0.015;
				glass_wn = normalize(base_wn + t_u * warp_u + t_v * warp_v);
				surf_world_normal = glass_wn;
				custom_normal = true;
			}

			vec3 glass_col;
			float g_rgh;
			float g_met;
			float g_spc;
			bool is_ground_shopfront = (facade_style == 0 && is_wall && sampled_dem && h_local < 3.60);
			if (is_ground_shopfront) {
				vec3 shop_emiss = vec3(0.0);
				eval_shopfront_window_pane(
					wp, cam_world_pos, glass_wn, t_u, t_v,
					wx, wy, w_seed, cam_dist, max_im_dist, win_detail_fade, reveal_ao,
					night_f, overcast_dim,
					glass_col, g_rgh, g_met, g_spc, shop_emiss
				);
				out_emission += shop_emiss;
			} else {
				float eff_w_seed_g = (enable_damage_peel && dmg > 0.01) ? w_seed : -max(0.01, w_seed);
				vec3 glass_emiss = vec3(0.0);
				eval_abandoned_window_pane(
					wp, cam_world_pos, glass_wn, t_u, t_v,
					wx, wy, eff_w_seed_g, cam_dist, max_im_dist, win_detail_fade, reveal_ao,
					blast_broken, blast_hole, night_f, overcast_dim,
					glass_col, g_rgh, g_met, g_spc, glass_emiss
				);
				out_emission += glass_emiss * (1.0 - frame_mask);
			}

			vec3 ribbon_frame = (facade_style == 1)
				? vec3(0.42, 0.41, 0.39) * reveal_ao
				: ((facade_style == 2) ? vec3(0.08, 0.09, 0.10) * reveal_ao : vec3(0.14, 0.13, 0.12) * reveal_ao);
			albedo = mix(glass_col, ribbon_frame, frame_mask);
			rough = mix(g_rgh, (facade_style == 2) ? 0.38 : 0.58, frame_mask);
			metal = mix(g_met, (facade_style == 2) ? 0.52 : 0.08, frame_mask);
			spec = mix(g_spc, 0.38, frame_mask);
			// Balanced reveal AO: prevents unoccluded sky cubemap cyan glare while keeping glass alive in shadow
			surf_ao = min(surf_ao, mix(0.28, 0.52, reveal_ao));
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

		// 3. Subtle Valais limewash blotchiness, rainwater runoff streaks, under-sill/cornice staining & ground-splash damp zone
		if (is_wall && pal_id != 11 && pal_id != 21 && pal_id != 24 && pal_id != 28 && cam_dist < 220.0) {
			float weather_fade = 1.0 - smoothstep(145.0, 220.0, cam_dist);
			float style_grime_scale = (facade_style == 0 && (pal_id >= 2 && pal_id <= 6)) ? 1.22 : 1.10;
			float streak_lo = value_noise(vec2(wall_u * 0.72, wp.y * 0.075 + 3.1));
			float streak_hi = (cam_dist < 105.0) ? value_noise(vec2(wall_u * 3.15, wp.y * 0.24 + 11.7)) : streak_lo;
			float blotch = value_noise(vec2(wall_u * 0.28 + float(bldg_slot) * 0.71, wp.y * 0.22 + 5.9));
			float lime_wash = value_noise(vec2(wall_u * 0.14 + float(bldg_slot) * 1.93, wp.y * 0.15 + 2.7));
			// Subtle historic Valais limewash tonal drift (breaks uniform flat CG plaster without looking muddy)
			if ((pal_id >= 2 && pal_id <= 6) || pal_id == 18 || pal_id == 25) {
				albedo *= mix(0.92, 1.07, lime_wash * 0.65 + blotch * 0.35);
			}
			float drip = smoothstep(0.32, 0.82, streak_lo * 0.50 + streak_hi * 0.50);
			float story_phase = fract((wp.y + streak_lo * 0.85) / 3.10);
			float under_sill = smoothstep(0.02, 0.16, story_phase) * (1.0 - smoothstep(0.16, 0.52, story_phase));
			float vert_col = smoothstep(0.42, 0.82, streak_hi) * smoothstep(0.32, 0.78, streak_lo);
			float sill_drip = under_sill * vert_col * 0.28;
			float cornice_stain = smoothstep(0.78, 0.99, story_phase) * vert_col * 0.18;
			float eave_ao = (1.0 - smoothstep(0.68, 0.96, edge_ao)) * 0.42;
			float splash_h = 1.15 + 0.50 * streak_lo;
			float damp_zone = (has_dem_tex > 0.5) ? (1.0 - smoothstep(0.0, splash_h, h_local)) : 0.0;
			float grime = clamp((drip * 0.36 + blotch * 0.20 + sill_drip + cornice_stain + eave_ao + damp_zone * (0.64 + 0.32 * drip)) * weather_fade * style_grime_scale, 0.0, 0.82);
			if (grime > 0.01) {
				vec3 grime_tint = mix(vec3(0.44, 0.42, 0.38), vec3(0.28, 0.26, 0.23), damp_zone);
				albedo = mix(albedo, albedo * grime_tint + vec3(0.005, 0.005, 0.004), grime * 0.70);
				float streak_rough = mix(0.95, 0.64, clamp(damp_zone * 0.75 + sill_drip * 1.15 + (1.0 - blotch) * 0.25, 0.0, 1.0));
				rough = clamp(mix(rough, streak_rough, grime * 0.78), 0.58, 0.95);
			}
			if (damp_zone > 0.01) {
				surf_ao *= mix(1.0, 0.48, damp_zone * 0.82);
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
		} else if (strat_active && pal_id != 11) {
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
		} else if (enable_damage_peel && dmg >= 0.015 && pal_id != 11) {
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
		// Distant (> win_max_dist): facades are Brokkr kit CLOD; shells only need roofs/glass/damage.
		vec3 far_glass = mix(vec3(0.011, 0.014, 0.018) * mix(0.55, 1.0, overcast_dim), vec3(0.003, 0.004, 0.006), night_f);
		if (!is_flat_roof && base_wn.y >= 0.35 && (pal_id == 15 || pal_id == 16)) {
			float ridge_shade = mix(0.88, 1.08, clamp(base_wn.y, 0.35, 1.0));
			albedo *= ridge_shade;
		}
		if (pal_id == 11 && !is_solar_panel) {
			vec3 v_far = normalize(cam_world_pos - wp);
			float f_far = 0.06 + 0.94 * pow(1.0 - clamp(dot(base_wn, v_far), 0.0, 1.0), 4.5);
			float ry_far = reflect(-v_far, base_wn).y;
			vec3 sky_far = mix(vec3(0.065, 0.072, 0.082), vec3(0.165, 0.195, 0.235), smoothstep(-0.10, 0.45, ry_far)) * mix(0.55, 1.0, overcast_dim);
			albedo = far_glass;
			rough = 0.18;
			metal = 0.0;
			spec = 0.38;
			surf_ao = min(surf_ao, 0.38);
			out_emission += sky_far * clamp(0.08 + f_far * 0.50, 0.0, 0.44) * (1.0 - night_f);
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

	// Baked corner/cavity AO on masonry/plaster/shutters (skip pal_id == 11 glass which already applies reveal_ao,
	// and keep shadowed masonry floors >= 0.50 / 0.22 so recessed balconies & shadowed facades never crush void-black!)
	float safe_edge_ao = clamp(edge_ao, 0.0, 1.0);
	if (pal_id != 11) {
		float punch_ao = pow(max(safe_edge_ao, 0.0001), 1.65);
		albedo *= mix(0.50, 1.03, pow(max(safe_edge_ao, 0.0001), 1.45));
		surf_ao = clamp(surf_ao * mix(0.22, 1.0, punch_ao), 0.20, 1.0);
	}

	// Dynamic wetness, roof puddles & snow cover
	if (rtd_weather_surface.x + rtd_weather_surface.y > 0.002 && pal_id != 11 && pal_id != 21 && pal_id != 28) {
		float roof_mask = smoothstep(0.45, 0.85, base_wn.y);
		if (roof_mask > 0.001) {
			float snow_alt = smoothstep(rtd_weather_surface.z - 90.0, rtd_weather_surface.z + 140.0, wp.y);
			float snow_mask = clamp(rtd_weather_surface.y, 0.0, 1.0) * smoothstep(0.48, 0.88, base_wn.y) * snow_alt;
			float wet = clamp(rtd_weather_surface.x, 0.0, 1.0) * roof_mask * (1.0 - snow_mask);
			if (base_wn.y > 0.85 && (building_quality_tier >= 1.5 || cam_dist < 140.0)) {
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

	if (apply_kit_slot) {
		apply_kit_slot_surface_cached(
			wp, base_wn, t_u, t_v, uv_m, ddx_m, ddy_m, cam_dist,
			kit_slot, pal_id, facade_style, is_civic, edge_ao,
			cached_pbr_layer, cached_pbr_alb, cached_pbr_ormh,
			albedo, metal, rough, spec, surf_ao, surf_world_normal, custom_normal);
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
	float max_uv_grad_m,
	vec3 roof_ortho_lin,
	int has_roof_ortho,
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
	eval_sion_building_fragment_core(
		wp, base_wn, uv, pal_id, has_win, facade_style, edge_ao, zone_idx, bldg_slot,
		dmg, strat_id, enable_damage_peel, cam_world_pos, max_uv_grad_m, roof_ortho_lin, has_roof_ortho,
		-1, 0, false,
		out_albedo, out_metal, out_rough, out_spec, out_ao, out_world_normal, out_custom_normal, out_emission, out_terrain_y);
}

void apply_kit_slot_surface(
	vec3 wp,
	vec3 base_wn,
	vec3 cam_world_pos,
	int kit_slot,
	int resolved_pal,
	int facade_style,
	int is_civic,
	float edge_ao,
	float max_uv_grad_m,
	inout vec3 albedo,
	inout float metal,
	inout float rough,
	inout float spec,
	inout float surf_ao,
	inout vec3 surf_world_normal,
	inout bool custom_normal
) {
	base_wn = (length(base_wn) > 1e-4) ? normalize(base_wn) : vec3(0.0, 1.0, 0.0);
	bool is_wall = abs(base_wn.y) < 0.35;
	vec3 raw_tu = (abs(base_wn.y) > 0.92)
		? vec3(1.0, 0.0, 0.0)
		: cross(vec3(0.0, 1.0, 0.0), base_wn);
	vec3 t_u = (length(raw_tu) > 1e-4) ? normalize(raw_tu) : vec3(1.0, 0.0, 0.0);
	vec3 ortho_tu = t_u - base_wn * dot(t_u, base_wn);
	t_u = (length(ortho_tu) > 1e-4) ? normalize(ortho_tu) : vec3(1.0, 0.0, 0.0);
	vec3 t_v = normalize(cross(base_wn, t_u));
	vec2 uv_m = is_wall
		? vec2(dot(wp, t_u), -wp.y)
		: vec2(dot(wp, t_u), -dot(wp, t_v));
	vec2 ddx_m = dFdx(uv_m);
	vec2 ddy_m = dFdy(uv_m);
	if (max_uv_grad_m > 0.0) {
		float lx = length(ddx_m);
		float ly = length(ddy_m);
		if (lx > max_uv_grad_m) ddx_m *= (max_uv_grad_m / lx);
		if (ly > max_uv_grad_m) ddy_m *= (max_uv_grad_m / ly);
	}
	float kit_cam_dist = length(wp - cam_world_pos);
	apply_kit_slot_surface_cached(
		wp, base_wn, t_u, t_v, uv_m, ddx_m, ddy_m, kit_cam_dist,
		kit_slot, resolved_pal, facade_style, is_civic, edge_ao,
		-1, vec3(1.0), vec4(1.0),
		albedo, metal, rough, spec, surf_ao, surf_world_normal, custom_normal);
}
