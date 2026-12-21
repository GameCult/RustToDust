shader_type spatial;
render_mode cull_back, depth_draw_opaque;

uniform sampler2D delta_height_tex : filter_linear, repeat_disable;
uniform sampler2D delta_albedo_tex : source_color, filter_linear, repeat_disable;
uniform sampler2D base_dem_tex : filter_linear, repeat_disable;
uniform float dem_min_y = 0.0;
uniform float dem_scale_span = 0.0;
uniform float dem_grid_res = 1.0;
uniform float map_size = 3072.0;
uniform float has_base_dem = 0.0;
uniform float tile_origin_x = 0.0;
uniform float tile_origin_z = 0.0;
uniform float tile_size = 192.0;
uniform float inner_span = 384.0;
uniform float tex_size = 388.0;
uniform float gutter_center = 2.5;

// 8-layer compressed TerrainPbrLibrary Texture2DArrays (shared with TerrainRenderer, 0 extra disk bytes)
// 0=00_valais_cliff, 1=01_alpine_turf, 2=02_scree_rubble, 3=03_urban_paver,
// 4=04_asphalt, 5=05_river_shingle, 6=06_alpine_snow, 7=07_desert_sand
uniform sampler2DArray pbr_albedo_tex : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray pbr_normal_tex : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray pbr_ormh_tex : filter_linear_mipmap_anisotropic, repeat_enable;
uniform vec3 pbr_layer_means[8];
uniform float pbr_layer_scales[8];
uniform float has_pbr_array = 0.0;

global uniform vec4 rtd_weather_surface;

#include "res://sky_visibility_common.gdshaderinc"

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec2 v_uv;
varying vec2 v_uv_baked;
varying flat int v_surf;
varying flat int v_feat;
varying float v_ao;
varying float v_half_width;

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

vec2 to_baked_uv(vec2 world_xz) {
	vec2 tile_uv = clamp((world_xz - vec2(tile_origin_x, tile_origin_z)) / tile_size, vec2(0.0), vec2(1.0));
	return (tile_uv * inner_span + gutter_center) / tex_size;
}

void eval_old_town_courses(
	vec2 wp_xz,
	float aa_xz,
	out float out_band,
	out float out_mortar,
	out float out_tint
) {
	// Clean architectural Valais granite framing/drainage courses aligned ~15 deg to the
	// Old Town street axis. Replaces the old random diamond/triangle scatter completely.
	vec2 q = vec2(wp_xz.x * 0.9659 - wp_xz.y * 0.2588, wp_xz.x * 0.2588 + wp_xz.y * 0.9659);
	float spacing_u = 12.0;
	float spacing_v = 12.0;
	float off_u = (fract(q.x / spacing_u) - 0.5) * spacing_u;
	float off_v = (fract(q.y / spacing_v) - 0.5) * spacing_v;
	float d_u = abs(off_u) - 0.17;
	float d_v = abs(off_v) - 0.17;
	float d_band = min(d_u, d_v);

	float aa_b = min(aa_xz, 0.06);
	out_band = 1.0 - smoothstep(-aa_b, aa_b, d_band);
	out_mortar = 1.0 - smoothstep(0.0, 0.016 + aa_b, abs(d_band));

	float along = (d_u < d_v) ? q.y : q.x;
	float j_along = abs(fract(along / 0.85) - 0.5) * 0.85;
	float j_mask = 1.0 - smoothstep(0.008, 0.015 + aa_b, j_along);
	out_mortar = max(out_mortar, j_mask * out_band);
	float band_id = (d_u < d_v) ? floor(q.x / spacing_u) : (floor(q.y / spacing_v) + 53.0);
	out_tint = mix(0.92, 1.07, hash21(vec2(floor(along / 0.85), band_id)));
}

void eval_plaza_granite_bands(
	vec2 wp_xz,
	float aa_xz,
	out float out_band,
	out float out_mortar,
	out float out_tint
) {
	// Intersecting linear pale dressed granite bands (~14m civic grid, 0.55m primary + 0.20m companion)
	// matching Place de la Planta's geometric granite band layout.
	vec2 p1 = vec2(wp_xz.x * 0.9135 - wp_xz.y * 0.4067, wp_xz.x * 0.4067 + wp_xz.y * 0.9135);
	vec2 p2 = vec2(wp_xz.x * 0.8290 + wp_xz.y * 0.5592, -wp_xz.x * 0.5592 + wp_xz.y * 0.8290);

	float spacing = 14.0;
	float off1 = (fract(p1.x / spacing) - 0.5) * spacing;
	float d1_main = abs(off1) - 0.275;
	float d1_sub = abs(off1 - 0.82) - 0.10;
	float d1 = min(d1_main, d1_sub);

	float off2 = (fract(p2.x / spacing) - 0.5) * spacing;
	float d2 = abs(off2) - 0.275;

	float d_band = min(d1, d2);
	float aa_b = min(aa_xz, 0.08);
	out_band = 1.0 - smoothstep(-aa_b, aa_b, d_band);
	out_mortar = 1.0 - smoothstep(0.0, 0.018 + aa_b, abs(d_band));

	float along = (d1 < d2) ? p1.y : p2.y;
	float j_along = abs(fract(along / 0.95) - 0.5) * 0.95;
	float j_mask = 1.0 - smoothstep(0.008, 0.016 + aa_b, j_along);
	out_mortar = max(out_mortar, j_mask * out_band);
	float band_id = (d1 < d2) ? floor(p1.x / spacing) : (floor(p2.x / spacing) + 37.0);
	out_tint = mix(0.86, 1.12, hash21(vec2(floor(along / 0.95), band_id)));
}

// Reconstruct world-space normal from OpenGL tangent-space normal (nx, ny) sampled via BC5 RgtcRg
vec3 apply_xz_tangent_normal(vec3 wn, vec2 n_rg, float strength) {
	vec2 xy = (n_rg * 2.0 - 1.0) * strength;
	float z = sqrt(max(0.06, 1.0 - clamp(dot(xy, xy), 0.0, 0.94)));
	vec3 ref_x = (abs(wn.x) < 0.92) ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 0.0, 1.0);
	vec3 t = normalize(ref_x - wn * dot(ref_x, wn));
	vec3 b_neg_v = normalize(cross(wn, t));
	return normalize(t * xy.x + b_neg_v * xy.y + wn * z);
}

vec3 apply_side_tangent_normal(vec3 wn, vec3 side_t, vec3 side_b, vec2 n_rg, float strength) {
	vec2 xy = (n_rg * 2.0 - 1.0) * strength;
	float z = sqrt(max(0.06, 1.0 - clamp(dot(xy, xy), 0.0, 0.94)));
	return normalize(side_t * xy.x + side_b * xy.y + wn * z);
}

void sample_street_pbr(
	int layer,
	vec2 uv_m,
	vec2 ddx_m,
	vec2 ddy_m,
	float scale_mult,
	out vec3 out_alb,
	out vec2 out_n_rg,
	out vec4 out_ormh
) {
	if (has_pbr_array < 0.5) {
		out_alb = vec3(0.14);
		out_n_rg = vec2(0.5, 0.5);
		out_ormh = vec4(1.0, 0.84, 0.42, 0.5);
		return;
	}
	float sc = max(0.35, pbr_layer_scales[layer] * scale_mult);
	vec2 uv = uv_m / sc;
	vec2 ddx = ddx_m / sc;
	vec2 ddy = ddy_m / sc;
	float fl = float(layer);
	out_alb = textureGrad(pbr_albedo_tex, vec3(uv, fl), ddx, ddy).rgb;
	out_n_rg = textureGrad(pbr_normal_tex, vec3(uv, fl), ddx, ddy).xy;
	out_ormh = textureGrad(pbr_ormh_tex, vec3(uv, fl), ddx, ddy);
}

vec3 anchor_pbr_albedo(vec3 target_albedo, vec3 pbr_alb, int layer, float direct_weight) {
	if (has_pbr_array < 0.5) {
		return target_albedo;
	}
	vec3 layer_mean = max(pbr_layer_means[layer], vec3(0.035));
	float pbr_lum = dot(pbr_alb, vec3(0.2126, 0.7152, 0.0722));
	float mean_lum = max(0.035, dot(layer_mean, vec3(0.2126, 0.7152, 0.0722)));
	float lum_ratio = clamp(pbr_lum / mean_lum, 0.45, 1.85);
	vec3 rgb_ratio = clamp(pbr_alb / max(layer_mean, vec3(0.06)), vec3(0.70), vec3(1.40));
	vec3 detail_ratio = mix(vec3(lum_ratio), rgb_ratio, 0.25);
	return mix(target_albedo * detail_ratio, pbr_alb, direct_weight);
}

void vertex() {
	v_surf = int(floor(COLOR.r * 255.0 + 0.5));
	v_feat = int(floor(COLOR.g * 255.0 + 0.5));
	v_ao = clamp(COLOR.b, 0.0, 1.0);
	v_half_width = max(1.0, floor(COLOR.a * 255.0 + 0.5) * 0.1);
	v_uv = UV;

	vec3 wp = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_uv_baked = to_baked_uv(wp.xz);

	if (v_surf != 7) {
		// Gate displacement strictly to combat craters (scorch > 0.015) so intact roadbeds
		// stay razor-flat with zero DEM noise bleed-through or crossing-ramp lift.
		vec4 dh_sample = textureLod(delta_height_tex, v_uv_baked, 0.0);
		float delta_h = dh_sample.r;
		float crater_gate = smoothstep(0.015, 0.06, dh_sample.b);
		if (crater_gate > 0.001 && abs(delta_h) > 0.005) {
			float disp = delta_h * crater_gate;
			VERTEX.y += disp;
			wp.y += disp;
		}
	}
	v_world_pos = wp;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
}

void fragment() {
	float u_m = v_uv.x;
	float v_m = v_uv.y;
	float w_road = v_half_width;
	vec3 wp = v_world_pos;
	vec3 wn = normalize(v_world_normal);

	// Pre-branch screen-space derivatives for divergence-free textureGrad sampling
	vec2 dpx_xz = dFdx(wp.xz);
	vec2 dpy_xz = dFdy(wp.xz);
	vec3 c_side = cross(vec3(0.0, 1.0, 0.0), wn);
	vec3 side_t = (dot(c_side, c_side) > 1e-6) ? normalize(c_side) : vec3(1.0, 0.0, 0.0);
	vec3 side_b = normalize(cross(wn, side_t));
	vec2 side_uv = vec2(dot(wp, side_t), -wp.y);
	vec2 dpx_side = dFdx(side_uv);
	vec2 dpy_side = dFdy(side_uv);
	float aa_u = max(0.012, fwidth(u_m));
	float aa_v = max(0.012, fwidth(v_m));
	float aa_xz = max(0.008, max(length(dpx_xz), length(dpy_xz)));

	vec2 macro_uv = vec2(wp.x * 0.80 - wp.z * 0.60, wp.x * 0.60 + wp.z * 0.80);
	vec2 dpx_macro = vec2(dpx_xz.x * 0.80 - dpx_xz.y * 0.60, dpx_xz.x * 0.60 + dpx_xz.y * 0.80);
	vec2 dpy_macro = vec2(dpy_xz.x * 0.80 - dpy_xz.y * 0.60, dpy_xz.x * 0.60 + dpy_xz.y * 0.80);

	float cam_dist = length(CAMERA_POSITION_WORLD - wp);
	float normal_fade = 1.0 - smoothstep(65.0, 185.0, cam_dist);

	// Stadium pitch chalk lines overlay (surfaceClass == 7)
	if (v_surf == 7) {
		float half_l = 52.5;
		float u_rel = u_m - half_l;
		float lw = 0.14;
		float line = 0.0;
		line = max(line, 1.0 - step(lw, abs(abs(u_rel) - half_l)));
		line = max(line, 1.0 - step(lw, abs(abs(v_m) - w_road)));
		line = max(line, 1.0 - step(lw, abs(u_rel)));
		float r_c = length(vec2(u_rel, v_m));
		line = max(line, 1.0 - step(lw, abs(r_c - 9.15)));
		line = max(line, 1.0 - step(0.32, r_c));
		float au = abs(u_rel);
		float av = abs(v_m);
		if (au >= half_l - 16.5 - lw && au <= half_l && av <= 20.15 + lw) {
			line = max(line, 1.0 - step(lw, abs(au - (half_l - 16.5))));
			line = max(line, 1.0 - step(lw, abs(av - 20.15)));
		}
		if (au >= half_l - 5.5 - lw && au <= half_l && av <= 9.15 + lw) {
			line = max(line, 1.0 - step(lw, abs(au - (half_l - 5.5))));
			line = max(line, 1.0 - step(lw, abs(av - 9.15)));
		}
		if (line < 0.5) {
			discard;
		}
		NORMAL = normalize((VIEW_MATRIX * vec4(wn, 0.0)).xyz);
		ALBEDO = vec3(0.86, 0.86, 0.83);
		ROUGHNESS = 0.90;
		METALLIC = 0.0;
	} else {
		vec3 alb = vec3(0.06, 0.062, 0.068);
		float rough = 0.84;
		float metal = 0.02;
		float spec_val = 0.44;
		float pbr_ao = 1.0;
		float surf_h = 0.5;
		vec3 world_normal = wn;

		// Low-frequency rotated asphalt ORMH sample breaks up long-avenue tiling and feeds puddle pooling
		vec3 macro_alb;
		vec2 macro_n;
		vec4 macro_ormh;
		sample_street_pbr(4, macro_uv, dpx_macro, dpy_macro, 4.3, macro_alb, macro_n, macro_ormh);
		float macro_h = macro_ormh.a;

		if (v_surf == 0) {
			// Dry Weathered Mineral-Grey Swiss Asphalt (layer 4: 04_asphalt)
			vec3 p_alb;
			vec2 p_n_rg;
			vec4 p_ormh;
			sample_street_pbr(4, wp.xz, dpx_xz, dpy_xz, 1.0, p_alb, p_n_rg, p_ormh);

			float curb_d = max(0.0, w_road - abs(v_m));
			float lane_off = w_road * 0.50;
			float tl = (abs(v_m) - (lane_off - 0.72)) / 0.34;
			float tr = (abs(v_m) - (lane_off + 0.72)) / 0.34;
			float track_l = exp(-(tl * tl));
			float track_r = exp(-(tr * tr));
			float tire_wear = clamp(max(track_l, track_r), 0.0, 1.0) * smoothstep(2.2, 3.0, w_road) * mix(0.76, 1.10, macro_h);
			tire_wear = clamp(tire_wear, 0.0, 1.0);

			float tc = abs(v_m) / 0.55;
			float crown_dust = exp(-(tc * tc)) * 0.07;
			float gutter_dust = (1.0 - smoothstep(0.10, 0.45, curb_d)) * 0.05;
			vec3 target_asph = vec3(0.108, 0.110, 0.116) * mix(0.90, 1.10, macro_h);
			target_asph *= mix(vec3(1.0), vec3(1.06, 1.02, 0.94), clamp(crown_dust + gutter_dust, 0.0, 1.0) * 1.35);
			target_asph *= mix(1.0, 0.78, tire_wear);
			alb = anchor_pbr_albedo(target_asph, p_alb, 4, 0.46);

			// Crisp 0.26m gutter silt & contact AO band hugging granite curbstones
			alb *= mix(0.78, 1.0, smoothstep(0.0, 0.26, curb_d));

			rough = clamp(mix(mix(p_ormh.g, 0.89, 0.30), 0.56, tire_wear), 0.52, 0.95);
			spec_val = mix(p_ormh.b, 0.54, tire_wear * 0.55);
			pbr_ao = p_ormh.r;
			surf_h = p_ormh.a;
			world_normal = apply_xz_tangent_normal(wn, p_n_rg, mix(0.86, 0.66, tire_wear) * normal_fade);

			// Hairline tar crack-seal seams meandering subtly across weathered asphalt patches
			if ((v_feat & 64) == 0 && cam_dist < 65.0) {
				float patch_age = smoothstep(0.54, 0.80, vnoise2(wp.xz * 0.055));
				if (patch_age > 0.01) {
					float c_n = vnoise2(wp.xz * 0.55 + vec2(3.7, -1.9)) * 0.65 + vnoise2(wp.xz * 1.45) * 0.35;
					float c_dist = abs(c_n - 0.50);
					float c_aa = max(0.0022, fwidth(c_n) * 0.85);
					float crack = (1.0 - smoothstep(0.0022, 0.0022 + c_aa, c_dist)) * patch_age * (1.0 - smoothstep(32.0, 65.0, cam_dist));
					if (crack > 0.01) {
						alb *= mix(1.0, 0.58, crack);
						rough = mix(rough, 0.64, crack);
						spec_val = mix(spec_val, 0.48, crack);
					}
				}
			}

			// Cast-iron curb storm grates (avaloirs) & circular manhole covers (tampons)
			if ((v_feat & 64) == 0 && (v_feat & 3) == 0 && w_road >= 2.6 && cam_dist < 95.0) {
				float detail_fade = 1.0 - smoothstep(14.0, 32.0, cam_dist);
				float du_grate = abs(fract(u_m / 18.0) - 0.5) * 18.0;
				float dv_grate = abs(curb_d - 0.28);
				if (du_grate < 0.26 && dv_grate < 0.22) {
					float inner_u = 1.0 - smoothstep(0.19 - aa_u, 0.21 + aa_u, du_grate);
					float inner_v = 1.0 - smoothstep(0.15 - aa_v, 0.17 + aa_v, dv_grate);
					float inner_mask = inner_u * inner_v;
					float slot_d = abs(fract(u_m / 0.065) - 0.5);
					float aa_slot = max(0.04, fwidth(u_m / 0.065) * 0.75);
					float slot_raw = 1.0 - smoothstep(0.22 - aa_slot, 0.22 + aa_slot, slot_d);
					float slot_w = inner_mask * mix(0.42, slot_raw, detail_fade);
					alb = mix(vec3(0.046, 0.048, 0.052), vec3(0.014, 0.015, 0.017), slot_w);
					metal = mix(0.72, 0.10, slot_w);
					rough = mix(0.48, 0.96, slot_w);
					spec_val = mix(0.65, 0.15, slot_w);
					pbr_ao = mix(0.72, 0.25, slot_w);
					world_normal = wn;
				} else {
					float mh_cell = floor(u_m / 20.0);
					float mh_h = hash21(vec2(mh_cell, floor(w_road * 2.0) + 13.7));
					if (mh_h > 0.35) {
						float u_c = (mh_cell + 0.25 + 0.50 * mh_h) * 20.0;
						float v_c = (mh_h > 0.68 ? 1.0 : -1.0) * max(0.85, lane_off - 0.55);
						float r_mh = length(vec2(u_m - u_c, v_m - v_c));
						if (r_mh < 0.34) {
							float rim_aa = max(0.008, fwidth(r_mh));
							float rim_w = smoothstep(0.295 - rim_aa, 0.295 + rim_aa, r_mh);
							float g1_coord = (wp.x + wp.z) * 16.0;
							float g2_coord = (wp.x - wp.z) * 16.0;
							float aa_g1 = max(0.06, fwidth(g1_coord) * 0.75);
							float aa_g2 = max(0.06, fwidth(g2_coord) * 0.75);
							float g1 = 1.0 - smoothstep(0.25 - aa_g1, 0.25 + aa_g1, abs(fract(g1_coord) - 0.5));
							float g2 = 1.0 - smoothstep(0.25 - aa_g2, 0.25 + aa_g2, abs(fract(g2_coord) - 0.5));
							float grip = mix(0.25, g1 * g2, detail_fade);
							vec3 lid_alb = vec3(0.054, 0.056, 0.060) * mix(0.92, 1.08, grip);
							alb = mix(lid_alb, vec3(0.024, 0.025, 0.028), rim_w);
							metal = mix(0.68, 0.35, rim_w);
							rough = mix(0.54, 0.78, rim_w);
							spec_val = mix(0.62, 0.35, rim_w);
							pbr_ao = mix(0.85, 0.45, rim_w);
							world_normal = wn;
						}
					}
				}
			}
		} else if (v_surf == 1 || v_surf == 4) {
			// Old Town & Civic Plaza Pavés (layer 3: 03_urban_paver) + flush pale Valais granite inlays (layer 0)
			vec3 p_alb;
			vec2 p_n_rg;
			vec4 p_ormh;
			sample_street_pbr(3, wp.xz, dpx_xz, dpy_xz, 1.0, p_alb, p_n_rg, p_ormh);

			vec3 target_pave = (v_surf == 4)
				? vec3(0.212, 0.194, 0.180)
				: vec3(0.170, 0.156, 0.148);
			target_pave *= mix(0.83, 1.17, macro_h);
			float direct_w = (v_surf == 4) ? 0.54 : 0.46;
			alb = anchor_pbr_albedo(target_pave, p_alb, 3, direct_w);

			pbr_ao = p_ormh.r;
			surf_h = p_ormh.a;
			// Dry-weather porphyry variation, warm mineral mortar joints, shaded crevice moss & worn crown sheen
			float stone_drift = vnoise2(wp.xz * 0.34 + vec2(7.3, -4.1));
			vec3 porphyry_tint = mix(vec3(0.91, 0.93, 0.99), vec3(1.10, 0.98, 0.90), stone_drift);
			float crown = smoothstep(0.42, 0.78, surf_h);
			float joint_mask = (1.0 - smoothstep(0.14, 0.42, surf_h)) * (1.0 - smoothstep(0.48, 0.88, pbr_ao) * 0.50);
			vec3 warm_mortar = vec3(0.132, 0.112, 0.088);
			float alley_shade = 1.0 - smoothstep(0.68, 0.95, v_ao);
			if (alley_shade > 0.02) {
				float moss_hint = alley_shade * smoothstep(0.48, 0.82, vnoise2(wp.xz * 0.95 + vec2(-2.7, 9.4))) * 0.48;
				warm_mortar = mix(warm_mortar, vec3(0.068, 0.086, 0.048), moss_hint);
			}
			alb = mix(alb * porphyry_tint, warm_mortar, joint_mask * 0.56);

			float lw = v_m / max(1.6, w_road * 0.48);
			float lane_wear = (v_surf == 1) ? exp(-(lw * lw)) : smoothstep(0.35, 0.85, macro_h) * 0.55;
			if (v_surf == 4) {
				float plaza_stain = vnoise2(wp.xz * 0.19 + vec2(5.1, -3.7)) * 0.55 + macro_h * 0.45;
				float stain_mask = smoothstep(0.44, 0.82, plaza_stain);
				alb *= mix(1.06, 0.80, stain_mask * 0.55);
				lane_wear = clamp(lane_wear + (1.0 - stain_mask) * 0.35, 0.0, 1.0);
			}
			float dry_rough = clamp(p_ormh.g, 0.55, 0.92);
			dry_rough = mix(dry_rough, clamp(dry_rough - 0.20 - 0.10 * lane_wear, 0.55, 0.86), crown);
			rough = mix(dry_rough, 0.94, joint_mask * 0.85);
			spec_val = mix(mix(p_ormh.b, 0.58, crown * (0.45 + 0.40 * lane_wear)), 0.22, joint_mask * 0.80);
			world_normal = apply_xz_tangent_normal(wn, p_n_rg, 1.12 * normal_fade);

			float inlay_fade = 1.0 - smoothstep(105.0, 175.0, cam_dist);
			if (inlay_fade > 0.01) {
				float inlay_w = 0.0;
				float mortar_w = 0.0;
				float slab_tint = 1.0;
				if (v_surf == 1) {
					eval_old_town_courses(wp.xz, aa_xz, inlay_w, mortar_w, slab_tint);
				} else {
					eval_plaza_granite_bands(wp.xz, aa_xz, inlay_w, mortar_w, slab_tint);
				}
				inlay_w *= inlay_fade * ((v_surf == 1) ? 0.62 : 0.72);
				mortar_w *= inlay_fade * 0.72;
				if (inlay_w > 0.005 || mortar_w > 0.005) {
					vec3 g_alb;
					vec2 g_n_rg;
					vec4 g_ormh;
					sample_street_pbr(0, wp.xz, dpx_xz, dpy_xz, 0.42, g_alb, g_n_rg, g_ormh);
					vec3 granite_hue = mix(vec3(0.96, 0.96, 0.99), vec3(1.04, 1.00, 0.95), smoothstep(0.92, 1.07, slab_tint));
					// Restraint: cohesive grey-warm dressed Valais granite aligned gently with the porphyry cobble value
					vec3 granite_col = anchor_pbr_albedo(vec3(0.242, 0.232, 0.218) * slab_tint * granite_hue, g_alb, 0, (v_surf == 4) ? 0.38 : 0.24);
					vec3 granite_wn = apply_xz_tangent_normal(wn, g_n_rg, 0.48 * normal_fade);

					alb = mix(alb, granite_col, inlay_w);
					alb = mix(alb, mix(alb * 0.72, vec3(0.118, 0.102, 0.084), 0.50), mortar_w);
					rough = mix(rough, clamp(g_ormh.g - 0.12 * lane_wear, 0.55, 0.90), inlay_w);
					rough = mix(rough, 0.94, mortar_w);
					spec_val = mix(spec_val, mix(g_ormh.b, 0.50, 0.30 + 0.20 * lane_wear), inlay_w);
					pbr_ao = mix(pbr_ao, g_ormh.r, inlay_w);
					pbr_ao = mix(pbr_ao, 0.62, mortar_w);
					surf_h = mix(surf_h, g_ormh.a, inlay_w);
					world_normal = normalize(mix(world_normal, granite_wn, inlay_w));
				}
			}
		} else if (v_surf == 2) {
			// Raised Neutral Grey Swiss Tarmac / Concrete Sidewalks (fine 1.8m 04_asphalt micro-grain, 13 Rue des Rochers)
			vec3 asph_alb;
			vec2 asph_n_rg;
			vec4 asph_ormh;
			sample_street_pbr(4, wp.xz, dpx_xz, dpy_xz, 0.60, asph_alb, asph_n_rg, asph_ormh);

			vec3 fine_alb = anchor_pbr_albedo(vec3(0.146, 0.149, 0.155), asph_alb, 4, 0.38);
			float sw_stain = vnoise2(wp.xz * 0.24 + vec2(3.7, 9.1)) * 0.58 + macro_h * 0.42;
			float stain_d = smoothstep(0.42, 0.84, sw_stain);
			fine_alb *= mix(1.06, 0.82, stain_d * 0.55);

			// Crisp 2.0m sidewalk expansion joints along street & 1.8m transverse joint (in meters)
			float ju_m = (1.0 - abs(fract(u_m / 2.0) - 0.5) * 2.0) * 1.0;
			float jv_m = (1.0 - abs(fract((abs(v_m) - w_road) / 1.8) - 0.5) * 2.0) * 0.9;
			float joint_u = smoothstep(0.012, 0.012 + aa_u, ju_m);
			float joint_v = smoothstep(0.012, 0.012 + aa_v, jv_m);
			float joint_mask = joint_u * joint_v;
			float slab_tint = mix(0.95, 1.05, hash21(vec2(floor(u_m / 2.0), floor((abs(v_m) - w_road) / 1.8))));

			float curb_seam = smoothstep(0.0, 0.24, abs(abs(v_m) - w_road));
			alb = fine_alb * slab_tint * mix(0.68, 1.0, joint_mask) * mix(0.68, 1.0, curb_seam);
			float base_sw_r = mix(clamp(asph_ormh.g, 0.62, 0.92), 0.55, (1.0 - stain_d) * 0.52);
			rough = clamp(mix(0.92, base_sw_r, joint_mask) + (1.0 - curb_seam) * 0.12, 0.55, 0.92);
			spec_val = mix(asph_ormh.b, 0.52, (1.0 - stain_d) * 0.35);
			pbr_ao = mix(0.54, asph_ormh.r * mix(0.70, 1.0, curb_seam), joint_mask);
			surf_h = mix(0.20, asph_ormh.a, joint_mask);

			world_normal = apply_xz_tangent_normal(wn, asph_n_rg, 0.92 * normal_fade);
		} else if (v_surf == 3) {
			// Crisp Pale Dressed Valais Granite Curbstones (layer 0: 00_valais_cliff, biplanar on curb risers)
			bool use_side = wn.y < 0.65;
			vec2 curb_uv = use_side ? side_uv : wp.xz;
			vec2 curb_ddx = use_side ? dpx_side : dpx_xz;
			vec2 curb_ddy = use_side ? dpy_side : dpy_xz;

			vec3 g_alb;
			vec2 g_n_rg;
			vec4 g_ormh;
			sample_street_pbr(0, curb_uv, curb_ddx, curb_ddy, 0.52, g_alb, g_n_rg, g_ormh);

			float ju = fract(u_m);
			float j_dist = min(ju, 1.0 - ju);
			float aa_curb_u = clamp(aa_u, 0.008, 0.06);
			float joint = smoothstep(0.009, 0.018 + aa_curb_u, j_dist);
			float curb_tint = mix(0.86, 1.12, hash21(vec2(floor(u_m), 7.0)));
			vec3 target_granite = vec3(0.302, 0.295, 0.282) * curb_tint;

			alb = anchor_pbr_albedo(target_granite, g_alb, 0, 0.14);
			alb = mix(mix(alb * 0.66, vec3(0.122, 0.104, 0.082), 0.50), alb, joint);
			rough = clamp(mix(0.94, g_ormh.g, joint), 0.72, 0.94);
			spec_val = g_ormh.b;
			pbr_ao = mix(0.58, g_ormh.r, joint);
			surf_h = mix(0.15, g_ormh.a, joint);
			world_normal = use_side
				? apply_side_tangent_normal(wn, side_t, side_b, g_n_rg, 0.68 * normal_fade)
				: apply_xz_tangent_normal(wn, g_n_rg, 0.68 * normal_fade);
		} else if (v_surf == 5 || v_surf == 6) {
			// SBB Crushed Granite Rail Ballast (layer 2: 02_scree_rubble)
			vec3 b_alb;
			vec2 b_n_rg;
			vec4 b_ormh;
			sample_street_pbr(2, wp.xz, dpx_xz, dpy_xz, 0.64, b_alb, b_n_rg, b_ormh);

			alb = anchor_pbr_albedo(vec3(0.118, 0.114, 0.110), b_alb, 2, 0.52);
			rough = clamp(max(0.84, b_ormh.g), 0.80, 0.98);
			spec_val = b_ormh.b;
			pbr_ao = b_ormh.r;
			surf_h = b_ormh.a;
			world_normal = apply_xz_tangent_normal(wn, b_n_rg, 0.95 * normal_fade);

			if (v_surf == 6) {
				// SBB Sleepers (0.60m pitch) + Standard-Gauge Steel Rails (1.435m)
				float sleeper_f = fract(u_m / 0.60);
				if (sleeper_f < 0.38 && abs(v_m) < 1.10) {
					vec3 timber_target = vec3(0.078, 0.058, 0.042) * mix(0.90, 1.08, macro_h);
					alb = anchor_pbr_albedo(timber_target, b_alb, 2, 0.08);
					rough = 0.91;
					world_normal = apply_xz_tangent_normal(wn, b_n_rg, 0.40 * normal_fade);
				}
				float rail_d = abs(abs(v_m) - 0.718);
				if (rail_d < 0.065) {
					bool is_head = rail_d < 0.035;
					alb = is_head ? vec3(0.54, 0.56, 0.60) : vec3(0.20, 0.13, 0.09);
					metal = is_head ? 0.88 : 0.35;
					rough = is_head ? 0.26 : 0.72;
					spec_val = is_head ? 0.85 : 0.45;
					world_normal = wn;
				}
			}
		} else if (v_surf == 8) {
			// Roundabout Central Island (planted mulch/soil bed + alpine gravel collar, layer 2 + layer 1)
			vec3 grav_alb;
			vec2 grav_n_rg;
			vec4 grav_ormh;
			sample_street_pbr(2, wp.xz, dpx_xz, dpy_xz, 0.60, grav_alb, grav_n_rg, grav_ormh);

			vec3 turf_alb;
			vec2 turf_n_rg;
			vec4 turf_ormh;
			sample_street_pbr(1, wp.xz, dpx_xz, dpy_xz, 0.85, turf_alb, turf_n_rg, turf_ormh);

			float bed_n = vnoise2(wp.xz * 0.65) * 0.65 + vnoise2(wp.xz * 2.15 + vec2(4.2, -7.1)) * 0.35;
			float collar_w = smoothstep(0.92, 0.84, v_ao);
			float gravel_w = clamp(max(collar_w, smoothstep(0.52, 0.78, bed_n)), 0.0, 1.0);
			float tuft_w = smoothstep(0.32, 0.54, bed_n) * (1.0 - gravel_w * 0.75);

			vec3 soil_col = anchor_pbr_albedo(vec3(0.056, 0.044, 0.034), grav_alb, 2, 0.16);
			vec3 gravel_col = anchor_pbr_albedo(vec3(0.205, 0.198, 0.188), grav_alb, 2, 0.45);
			vec3 turf_col = anchor_pbr_albedo(vec3(0.078, 0.098, 0.054), turf_alb, 1, 0.40);

			alb = mix(soil_col, turf_col, tuft_w);
			alb = mix(alb, gravel_col, gravel_w);
			rough = clamp(mix(mix(0.92, turf_ormh.g, tuft_w), max(0.84, grav_ormh.g), gravel_w), 0.78, 0.97);
			spec_val = mix(turf_ormh.b, grav_ormh.b, gravel_w);
			pbr_ao = mix(turf_ormh.r, grav_ormh.r, gravel_w);
			surf_h = mix(turf_ormh.a, grav_ormh.a, gravel_w);
			vec2 mix_n = mix(turf_n_rg, grav_n_rg, gravel_w);
			world_normal = apply_xz_tangent_normal(wn, mix_n, 0.88 * normal_fade);
		}

		// Weathered Swiss Road Markings (strictly on SURF_ASPHALT == 0, never on Old Town cobble or civic plazas)
		if (v_surf == 0 && (v_feat & 64) == 0) {
			vec3 faded_white = vec3(0.60, 0.60, 0.57);
			vec3 faded_yellow = vec3(0.64, 0.45, 0.09);
			vec3 faded_blue = vec3(0.095, 0.185, 0.340);

			float paint_mask = 0.0;
			vec3 paint_col = faded_white;

			float dist_from_curb = w_road - abs(v_m);
			float aa_mk_u = clamp(aa_u, 0.012, 0.15);
			float aa_mk_v = clamp(aa_v, 0.012, 0.15);

			if ((v_feat & 16) != 0 && (v_feat & 3) == 0) {
				float dash_d = abs(fract(u_m / 9.0) - 0.19) * 9.0;
				float m_dash = 1.0 - smoothstep(1.71 - aa_mk_u, 1.71 + aa_mk_u, dash_d);
				float m_c = (1.0 - smoothstep(0.075 - aa_mk_v, 0.075 + aa_mk_v, abs(v_m))) * m_dash;
				paint_mask = max(paint_mask, m_c);
			}
			if ((v_feat & 32) != 0 && (v_feat & 4) == 0 && (v_feat & 8) == 0) {
				float m_e = 1.0 - smoothstep(0.07 - aa_mk_v, 0.07 + aa_mk_v, abs(dist_from_curb - 0.18));
				paint_mask = max(paint_mask, m_e);
			}

			// fwidth-antialiased Swiss pedestrian zebra crosswalk (0.50m bar / 0.50m gap) + white stop line
			if ((v_feat & 3) != 0) {
				float cw_u = 1.0 - smoothstep(1.75 - aa_mk_u, 1.75 + aa_mk_u, abs(u_m - 1.90));
				float cw_v_bound = 1.0 - smoothstep((w_road - 0.25) - aa_mk_v, (w_road - 0.25) + aa_mk_v, abs(v_m));
				float bar_d = abs(fract(v_m + 0.5) - 0.5);
				float cw_bar = 1.0 - smoothstep(0.25 - aa_mk_v, 0.25 + aa_mk_v, bar_d);
				float m_zebra = cw_u * cw_v_bound * cw_bar;
				if (m_zebra > 0.01) {
					paint_mask = max(paint_mask, m_zebra);
					paint_col = mix(paint_col, faded_yellow, m_zebra);
				}

				float stop_u = 1.0 - smoothstep(0.09 - aa_mk_u, 0.09 + aa_mk_u, abs(u_m - 3.89));
				float stop_v = 1.0 - smoothstep((w_road - 0.20) - aa_mk_v, (w_road - 0.20) + aa_mk_v, abs(v_m));
				float m_stop = stop_u * stop_v;
				if (m_stop > 0.01) {
					paint_mask = max(paint_mask, m_stop);
					paint_col = mix(paint_col, faded_white, m_stop);
				}
			}

			// Curved white dashed roundabout lane/yield arcs (FEAT_ROUNDABOUT_MARKING == bit 7 / 128)
			if ((v_feat & 128) != 0 && (v_feat & 3) == 0) {
				float rb_dash_d = abs(fract(u_m / 6.0) - 0.5) * 6.0;
				float rb_dash = 1.0 - smoothstep(1.50 - aa_mk_u, 1.50 + aa_mk_u, rb_dash_d);
				float rb_lane_v = clamp(w_road * 0.90, 2.8, 4.2);
				float rb_line = 1.0 - smoothstep(0.075 - aa_mk_v, 0.075 + aa_mk_v, abs(v_m - rb_lane_v));
				float m_rb = rb_dash * rb_line * smoothstep(0.6, 1.2, v_m);
				if (m_rb > 0.01) {
					paint_mask = max(paint_mask, m_rb);
					paint_col = mix(paint_col, faded_white, m_rb);
				}
			}

			// Per-side curb-anchored Swiss bus-stop yellow zigzag (Art. 79 SSV; uniform 0.13m stroke width)
			if ((v_feat & 4) != 0 && (v_feat & 3) == 0 && dist_from_curb >= 0.08 && dist_from_curb <= 1.35) {
				float tri_u = abs(fract(u_m / 2.2) * 2.0 - 1.0);
				float zig_curb = mix(0.22, 0.88, tri_u);
				// Slope |d(zig_curb)/du| = 0.66 * 2.0 / 2.2 = 0.60 -> perpendicular distance divides by sqrt(1 + 0.60^2) = 1.16619
				float zig_d = abs(dist_from_curb - zig_curb) * 0.85749;
				float aa_zig = max(0.014, fwidth(dist_from_curb - zig_curb) * 0.85749);
				float m_zig = 1.0 - smoothstep(0.065 - aa_zig, 0.065 + aa_zig, zig_d);
				if (m_zig > 0.01) {
					paint_mask = max(paint_mask, m_zig);
					paint_col = mix(paint_col, faded_yellow, m_zig);
				}
			}

			// Per-side curb-anchored Swiss muted zone bleue parking bays
			if ((v_feat & 8) != 0 && (v_feat & 7) == 0) {
				if (dist_from_curb >= 0.15 && dist_from_curb <= 1.95) {
					float m_long = 1.0 - smoothstep(0.055 - aa_mk_v, 0.055 + aa_mk_v, abs(dist_from_curb - 1.85));
					float tick_d = min(fract(u_m / 5.2), 1.0 - fract(u_m / 5.2)) * 5.2;
					float m_tick = 1.0 - smoothstep(0.065 - aa_mk_u, 0.065 + aa_mk_u, tick_d);
					float m_blue = max(m_long, m_tick);
					if (m_blue > 0.01) {
						paint_mask = max(paint_mask, m_blue);
						paint_col = mix(paint_col, faded_blue, m_blue);
					}
				}
			}

			if (paint_mask > 0.005) {
				// Aggregate pores and macro wear bleed through aged road paint
				float pore_keep = smoothstep(0.16, 0.58, surf_h);
				float weather_keep = mix(0.56, 0.86, macro_h);
				float paint_cov = paint_mask * mix(0.42, 0.88, pore_keep) * weather_keep;
				alb = mix(alb, paint_col, paint_cov);
				rough = mix(rough, 0.72, paint_cov);
				world_normal = normalize(mix(world_normal, wn, paint_cov * 0.35));
			}
		}

		// Live crater scorch & blast fracture from TerrainRenderer delta textures + 02_scree_rubble detail
		vec4 mat = texture(delta_height_tex, v_uv_baked);
		float scorch = clamp(mat.b, 0.0, 1.0);
		float crater_frag_gate = smoothstep(0.015, 0.06, scorch);
		if ((mat.r < -0.05 && crater_frag_gate > 0.01) || scorch > 0.05) {
			vec3 delta_alb = texture(delta_albedo_tex, v_uv_baked).rgb;
			vec3 rubble_alb;
			vec2 rubble_n_rg;
			vec4 rubble_ormh;
			sample_street_pbr(2, wp.xz, dpx_xz, dpy_xz, 0.85, rubble_alb, rubble_n_rg, rubble_ormh);

			float pit_mask = clamp(-mat.r * 1.8, 0.0, 1.0) * crater_frag_gate;
			vec3 scarred_alb = anchor_pbr_albedo(delta_alb * 0.85, rubble_alb, 2, 0.25);
			alb = mix(alb, scarred_alb, pit_mask * 0.86);
			alb *= (1.0 - 0.45 * scorch);
			rough = mix(rough, max(0.88, rubble_ormh.g), max(pit_mask, scorch));
			metal *= (1.0 - max(pit_mask, scorch));
			pbr_ao = mix(pbr_ao, rubble_ormh.r, pit_mask);
			vec3 rubble_wn = apply_xz_tangent_normal(wn, rubble_n_rg, 0.90 * normal_fade);
			world_normal = normalize(mix(world_normal, rubble_wn, pit_mask * 0.85));
		}

		// Rain wetness, crevice puddles, and Alpine snow via rtd_weather_surface
		if (rtd_weather_surface.x + rtd_weather_surface.y > 0.002) {
			float snow_in = clamp(rtd_weather_surface.y, 0.0, 1.0);
			float snow_surf = (v_surf == 2 || v_surf == 3 || v_surf == 4 || v_surf == 8)
				? 0.90
				: ((v_surf == 0) ? (1.0 - smoothstep(0.25, 0.75, abs(v_m / max(1.5, w_road))) * 0.65) * 0.35 : 0.45);
			float crevice_fill = mix(0.68, 1.25, 1.0 - surf_h);
			float snow_amt = clamp(snow_in * snow_surf * smoothstep(0.20, 0.72, macro_h * 0.45 + snow_in * 0.55) * crevice_fill, 0.0, 1.0);

			float wet = clamp(rtd_weather_surface.x, 0.0, 1.0) * (1.0 - snow_amt);
			float flat_mask = smoothstep(0.85, 0.97, wn.y);
			float puddle = smoothstep(0.46, 0.76, (1.0 - surf_h) * 0.45 + (1.0 - macro_h) * 0.55) * flat_mask;

			if (wet > 0.002) {
				alb *= mix(1.0, 0.68, wet);
				rough = mix(rough, mix(0.36, 0.14, puddle), wet);
				spec_val = mix(spec_val, 0.82, wet * puddle);
				world_normal = normalize(mix(world_normal, wn, wet * puddle * 0.82));
			}
			if (snow_amt > 0.002) {
				vec3 sn_alb;
				vec2 sn_n_rg;
				vec4 sn_ormh;
				sample_street_pbr(6, wp.xz, dpx_xz, dpy_xz, 1.0, sn_alb, sn_n_rg, sn_ormh);
				alb = mix(alb, sn_alb, snow_amt * 0.92);
				rough = mix(rough, sn_ormh.g, snow_amt);
				spec_val = mix(spec_val, sn_ormh.b, snow_amt * 0.65);
				vec3 sn_wn = apply_xz_tangent_normal(wn, sn_n_rg, 0.65 * normal_fade);
				world_normal = normalize(mix(world_normal, sn_wn, snow_amt * 0.80));
			}
		}

		NORMAL = normalize((VIEW_MATRIX * vec4(world_normal, 0.0)).xyz);
		float gutter_ao = pow(max(clamp(v_ao, 0.0, 1.0), 0.0001), 1.45);
		ALBEDO = clamp(alb * mix(0.50, 1.02, gutter_ao), 0.0, 1.0);
		float street_terrain_y = wp.y;
		if (has_base_dem > 0.5 && rtd_sky_vis_params.w > 0.001) {
			float max_idx = dem_grid_res - 1.0;
			vec2 dem_uv = ((wp.xz + map_size * 0.5) / map_size * max_idx + 0.5) / dem_grid_res;
			street_terrain_y = dem_min_y + textureLod(base_dem_tex, clamp(dem_uv, vec2(0.0), vec2(1.0)), 0.0).r * dem_scale_span;
		}
		vec3 bounce_gi;
		apply_sky_visibility_and_bounce(
			wp, world_normal, ALBEDO, street_terrain_y,
			clamp(pbr_ao * mix(0.45, 1.0, gutter_ao), 0.12, 1.0), 0.48,
			AO, AO_LIGHT_AFFECT, bounce_gi);
		EMISSION = bounce_gi;
		ROUGHNESS = clamp(rough, 0.12, 1.0);
		METALLIC = clamp(metal, 0.0, 1.0);
		SPECULAR = clamp(spec_val, 0.0, 1.0);
	}
}
