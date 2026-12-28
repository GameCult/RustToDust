shader_type spatial;
render_mode cull_back, depth_draw_opaque;

uniform sampler2D base_surface_tex : source_color, filter_linear_mipmap, repeat_disable;
uniform sampler2D veg_density_tex : filter_linear_mipmap, repeat_disable;
uniform float has_surface_tex = 0.0;
uniform float has_veg_density = 0.0;
uniform float map_size = 3072.0;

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
global uniform vec4 rtd_weather_wind;

#include "res://sky_visibility_common.gdshaderinc"

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec2 v_uv;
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
	bool fetch_normal,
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
	out_n_rg = fetch_normal ? textureGrad(pbr_normal_tex, vec3(uv, fl), ddx, ddy).xy : vec2(0.5, 0.5);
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
	bool need_normal = normal_fade > 0.01;
	float px_m_y = max(0.008, fwidth(wp.y));
	vec2 world_uv = clamp((wp.xz + map_size * 0.5) / max(1.0, map_size), vec2(0.0), vec2(1.0));
	vec3 macro_ortho = (has_surface_tex > 0.5) ? texture(base_surface_tex, world_uv).rgb : vec3(0.11, 0.13, 0.07);

	vec3 alb = vec3(0.06, 0.062, 0.068);
	float rough = 0.84;
	float metal = 0.02;
	float spec_val = 0.44;
	float pbr_ao = 1.0;
	float surf_h = 0.5;
	vec3 world_normal = wn;

	// Low-frequency rotated asphalt height sample breaks up long-avenue tiling and feeds puddle pooling
	float macro_sc = max(0.35, pbr_layer_scales[4] * 4.3);
	float macro_h = (has_pbr_array > 0.5)
		? textureGrad(pbr_ormh_tex, vec3(macro_uv / macro_sc, 4.0), dpx_macro / macro_sc, dpy_macro / macro_sc).a
		: 0.5;

	if (v_surf == 7) {
		// Opaque mowed FC Sion Stade de Tourbillon turf + crisp white chalk pitch markings (zero discard hole)
		vec3 t_alb;
		vec2 t_n_rg;
		vec4 t_ormh;
		sample_street_pbr(1, wp.xz, dpx_xz, dpy_xz, 0.90, need_normal, t_alb, t_n_rg, t_ormh);

		float stripe_id = floor(u_m / 5.5);
		float stripe_band = mod(stripe_id, 2.0);
		vec3 pitch_base = vec3(0.066, 0.142, 0.040) * mix(0.91, 1.09, stripe_band) * mix(0.94, 1.06, macro_h);
		alb = anchor_pbr_albedo(pitch_base, t_alb, 1, 0.36);
		rough = clamp(mix(0.84, t_ormh.g, 0.65), 0.72, 0.95);
		metal = 0.0;
		spec_val = mix(0.32, t_ormh.b, 0.50);
		pbr_ao = t_ormh.r;
		surf_h = t_ormh.a;
		world_normal = apply_xz_tangent_normal(wn, t_n_rg, 0.72 * normal_fade);

		float half_l = 52.5;
		float u_rel = u_m - half_l;
		float lw = 0.14;
		float aa_l = clamp(max(aa_u, aa_v), 0.015, 0.12);
		float line = 0.0;
		line = max(line, 1.0 - smoothstep(lw - aa_l, lw + aa_l, abs(abs(u_rel) - half_l)));
		line = max(line, 1.0 - smoothstep(lw - aa_l, lw + aa_l, abs(abs(v_m) - w_road)));
		line = max(line, 1.0 - smoothstep(lw - aa_l, lw + aa_l, abs(u_rel)));
		float r_c = length(vec2(u_rel, v_m));
		line = max(line, 1.0 - smoothstep(lw - aa_l, lw + aa_l, abs(r_c - 9.15)));
		line = max(line, 1.0 - smoothstep(0.30 - aa_l, 0.34 + aa_l, r_c));
		float au = abs(u_rel);
		float av = abs(v_m);
		if (au >= half_l - 16.5 - lw - aa_l && au <= half_l + aa_l && av <= 20.15 + lw + aa_l) {
			line = max(line, 1.0 - smoothstep(lw - aa_l, lw + aa_l, abs(au - (half_l - 16.5))));
			line = max(line, 1.0 - smoothstep(lw - aa_l, lw + aa_l, abs(av - 20.15)));
		}
		if (au >= half_l - 5.5 - lw - aa_l && au <= half_l + aa_l && av <= 9.15 + lw + aa_l) {
			line = max(line, 1.0 - smoothstep(lw - aa_l, lw + aa_l, abs(au - (half_l - 5.5))));
			line = max(line, 1.0 - smoothstep(lw - aa_l, lw + aa_l, abs(av - 9.15)));
		}
		if (line > 0.005) {
			alb = mix(alb, vec3(0.86, 0.86, 0.83), line * 0.92);
			rough = mix(rough, 0.90, line);
			world_normal = normalize(mix(world_normal, wn, line * 0.45));
		}
	} else if (v_surf == 0) {
			// Dry Weathered Mineral-Grey Swiss Asphalt (layer 4: 04_asphalt)
			vec3 p_alb;
			vec2 p_n_rg;
			vec4 p_ormh;
			sample_street_pbr(4, wp.xz, dpx_xz, dpy_xz, 1.0, need_normal, p_alb, p_n_rg, p_ormh);

			bool is_apron = (v_feat & 64) != 0;
			float curb_d = is_apron ? w_road : max(0.0, w_road - abs(v_m));
			float lane_off = w_road * 0.50;
			float tl = (abs(v_m) - (lane_off - 0.72)) / 0.34;
			float tr = (abs(v_m) - (lane_off + 0.72)) / 0.34;
			float track_l = exp(-(tl * tl));
			float track_r = exp(-(tr * tr));
			float tire_wear = is_apron ? 0.0 : clamp(max(track_l, track_r), 0.0, 1.0) * smoothstep(2.2, 3.0, w_road) * mix(0.76, 1.10, macro_h);
			tire_wear = clamp(tire_wear, 0.0, 1.0);

			float tc = abs(v_m) / 0.55;
			float crown_dust = is_apron ? 0.0 : exp(-(tc * tc)) * 0.07;
			float gutter_dust = is_apron ? 0.0 : (1.0 - smoothstep(0.10, 0.45, curb_d)) * 0.05;
			vec3 target_asph = vec3(0.108, 0.110, 0.116) * mix(0.90, 1.10, macro_h);
			target_asph *= mix(vec3(1.0), vec3(1.06, 1.02, 0.94), clamp(crown_dust + gutter_dust, 0.0, 1.0) * 1.35);
			target_asph *= mix(1.0, 0.78, tire_wear);
			alb = anchor_pbr_albedo(target_asph, p_alb, 4, 0.46);

			// Crisp 0.26m gutter silt & contact AO band hugging granite curbstones
			if (!is_apron) {
				alb *= mix(0.78, 1.0, smoothstep(0.0, 0.26, curb_d));
			}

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
			sample_street_pbr(3, wp.xz, dpx_xz, dpy_xz, 1.0, need_normal, p_alb, p_n_rg, p_ormh);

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
					sample_street_pbr(0, wp.xz, dpx_xz, dpy_xz, 0.42, need_normal, g_alb, g_n_rg, g_ormh);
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
			sample_street_pbr(4, wp.xz, dpx_xz, dpy_xz, 0.60, need_normal, asph_alb, asph_n_rg, asph_ormh);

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
			sample_street_pbr(0, curb_uv, curb_ddx, curb_ddy, 0.52, need_normal, g_alb, g_n_rg, g_ormh);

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
			sample_street_pbr(2, wp.xz, dpx_xz, dpy_xz, 0.64, need_normal, b_alb, b_n_rg, b_ormh);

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
			sample_street_pbr(2, wp.xz, dpx_xz, dpy_xz, 0.60, need_normal, grav_alb, grav_n_rg, grav_ormh);

			vec3 turf_alb;
			vec2 turf_n_rg;
			vec4 turf_ormh;
			sample_street_pbr(1, wp.xz, dpx_xz, dpy_xz, 0.85, need_normal, turf_alb, turf_n_rg, turf_ormh);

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
		} else if (v_surf == 9) {
			// MeadowTurf (layer 1 anti-tiled + 3-tone Valais green/olive/steppe palette + veg_density canopy shade + wind gust ripple)
			vec3 t1_alb;
			vec2 t1_n_rg;
			vec4 t1_ormh;
			sample_street_pbr(1, wp.xz, dpx_xz, dpy_xz, 1.0, need_normal, t1_alb, t1_n_rg, t1_ormh);
			vec3 t2_alb;
			vec2 t2_n_rg;
			vec4 t2_ormh;
			sample_street_pbr(1, macro_uv, dpx_macro, dpy_macro, 3.1, need_normal, t2_alb, t2_n_rg, t2_ormh);

			float anti_w = smoothstep(0.28, 0.72, vnoise2(wp.xz * 0.045 + vec2(2.3, -6.1)));
			vec3 turf_pbr = mix(t1_alb, t2_alb, anti_w * 0.48);
			vec2 turf_n = mix(t1_n_rg, t2_n_rg, anti_w * 0.45);
			vec4 turf_ormh = mix(t1_ormh, t2_ormh, anti_w * 0.45);

			float patch_n = vnoise2(wp.xz * 0.018 + vec2(4.1, 9.7)) * 0.60 + vnoise2(wp.xz * 0.075 + vec2(12.3, 2.8)) * 0.40;
			float scrub_n = vnoise2(wp.xz * 0.24 + vec2(-7.3, 5.1));
			vec3 valais_lush = vec3(0.056, 0.098, 0.036);
			vec3 valais_olive = vec3(0.082, 0.112, 0.044);
			vec3 valais_steppe = vec3(0.116, 0.120, 0.054);
			vec3 target_meadow = mix(mix(valais_lush, valais_olive, smoothstep(0.22, 0.68, patch_n)), valais_steppe, smoothstep(0.56, 0.88, patch_n) * 0.62);
			target_meadow = mix(target_meadow, vec3(0.036, 0.060, 0.024), smoothstep(0.54, 0.84, scrub_n) * 0.34);

			if (has_surface_tex > 0.5) {
				vec3 ortho_cal = clamp(macro_ortho, vec3(0.025), vec3(0.165));
				ortho_cal.g = max(ortho_cal.g, ortho_cal.r * 1.06);
				target_meadow = mix(target_meadow, ortho_cal, 0.30);
			}
			vec4 veg_d = (has_veg_density > 0.5) ? texture(veg_density_tex, world_uv) : vec4(0.0);
			float canopy_sh = (veg_d.a > 0.5) ? clamp(veg_d.b * 0.72 + veg_d.g * 0.28, 0.0, 1.0) : 0.0;
			target_meadow *= mix(1.0, 0.68, canopy_sh);

			float wind_spd = max(0.0, rtd_weather_wind.w);
			vec2 wind_dir = (length(rtd_weather_wind.xz) > 0.01) ? normalize(rtd_weather_wind.xz) : vec2(0.8, 0.6);
			float gust = sin(dot(wp.xz, wind_dir) * 0.24 - TIME * (1.2 + wind_spd * 0.22) + vnoise2(wp.xz * 0.08) * 3.5);
			float gust_fade = (1.0 - smoothstep(140.0, 380.0, cam_dist)) * clamp(wind_spd * 0.12, 0.0, 0.55);
			target_meadow *= (1.0 + gust * 0.055 * gust_fade);

			alb = anchor_pbr_albedo(target_meadow, turf_pbr, 1, 0.34);
			rough = clamp(turf_ormh.g, 0.78, 0.96);
			metal = 0.0;
			spec_val = mix(turf_ormh.b, 0.26, 0.35);
			pbr_ao = turf_ormh.r * mix(1.0, 0.78, canopy_sh);
			surf_h = turf_ormh.a;
			world_normal = apply_xz_tangent_normal(wn, turf_n, 0.84 * normal_fade);

			// Valere / Tourbillon limestone scree blend on elevated slopes
			float slope = clamp(1.0 - wn.y, 0.0, 1.0);
			float scree_w = smoothstep(0.24, 0.58, slope) * smoothstep(28.0, 62.0, wp.y);
			if (scree_w > 0.01) {
				vec3 sc_alb;
				vec2 sc_n_rg;
				vec4 sc_ormh;
				sample_street_pbr(2, wp.xz, dpx_xz, dpy_xz, 0.85, need_normal, sc_alb, sc_n_rg, sc_ormh);
				vec3 scree_col = anchor_pbr_albedo(vec3(0.168, 0.164, 0.156) * mix(0.88, 1.12, macro_h), sc_alb, 2, 0.42);
				alb = mix(alb, scree_col, scree_w);
				rough = mix(rough, clamp(sc_ormh.g, 0.82, 0.96), scree_w);
				pbr_ao = mix(pbr_ao, sc_ormh.r, scree_w);
				surf_h = mix(surf_h, sc_ormh.a, scree_w);
				world_normal = normalize(mix(world_normal, apply_xz_tangent_normal(wn, sc_n_rg, 0.95 * normal_fade), scree_w));
			}
		} else if (v_surf == 10) {
			// VineyardSoil: Clavau terraced dry-stone retaining walls & vine-row canopy ribbing
			vec3 t_alb;
			vec2 t_n_rg;
			vec4 t_ormh;
			sample_street_pbr(1, wp.xz, dpx_xz, dpy_xz, 1.1, need_normal, t_alb, t_n_rg, t_ormh);
			vec3 s_alb;
			vec2 s_n_rg;
			vec4 s_ormh;
			sample_street_pbr(2, wp.xz, dpx_xz, dpy_xz, 0.78, need_normal, s_alb, s_n_rg, s_ormh);

			float v_mac = vnoise2(wp.xz * 0.0055 + vec2(3.1, 7.7));
			float v_mid = vnoise2(wp.xz * 0.019 + vec2(11.4, 2.9));
			float v_mic = vnoise2(wp.xz * 0.052 + vec2(5.3, 19.1));
			vec2 v_rot = vec2(wp.x * 0.92 + wp.z * 0.39, -wp.x * 0.39 + wp.z * 0.92);
			vec2 p_cell = floor((v_rot + vec2((v_mac - 0.5) * 44.0, (v_mid - 0.5) * 38.0)) / 88.0);
			float p_id = hash21(p_cell);
			float p_space = mix(6.5, 10.5, fract(p_id * 3.7));
			float p_coord = wp.y + (v_mac - 0.5) * 7.5 + (v_mid - 0.5) * 2.5 + v_rot.x * (p_id - 0.5) * 0.10;
			float p_phase = fract(p_coord / p_space);
			float p_fw = max(px_m_y, aa_xz * 0.14) / max(1.0, p_space);
			float p_aa = clamp(p_fw * 1.35, 0.04, 0.42);
			float p_aa_keep = 1.0 - smoothstep(0.30, 0.72, p_fw);
			float p_wall = smoothstep(0.78 - p_aa, 0.86, p_phase) * (1.0 - smoothstep(0.89, 0.95 + p_aa, p_phase)) * p_aa_keep;
			float p_shd = smoothstep(0.70 - p_aa, 0.78, p_phase) * (1.0 - smoothstep(0.78, 0.84 + p_aa, p_phase)) * p_aa_keep;
			float p_break = smoothstep(0.30, 0.72, vnoise2(v_rot * 0.022 + p_id * 11.3));
			float v_det_fade = 1.0 - smoothstep(1100.0, 1900.0, cam_dist);

			vec3 v_olive = mix(vec3(0.058, 0.098, 0.038), vec3(0.096, 0.124, 0.048), v_mic);
			vec3 v_emerald = mix(vec3(0.052, 0.104, 0.036), vec3(0.086, 0.130, 0.046), v_mid);
			vec3 v_russet = mix(vec3(0.118, 0.090, 0.046), vec3(0.098, 0.102, 0.048), v_mic);
			vec3 v_parcel = mix(mix(v_olive, v_emerald, smoothstep(0.20, 0.76, p_id)), v_russet, smoothstep(0.48, 0.88, fract(p_id * 7.3) * 0.65 + v_mac * 0.35));
			float vine_row_rib = (0.5 + 0.5 * sin(p_phase * 25.1327 + v_mic * 2.4)) * p_aa_keep;
			v_parcel *= mix(0.82, 1.14, vine_row_rib);
			vec3 v_coh = mix(v_emerald, v_olive, smoothstep(0.32, 0.78, v_mac * 0.65 + v_mid * 0.35));
			vec3 v_stone = vec3(0.235, 0.226, 0.210) * mix(0.86, 1.12, v_mic);
			float wall_w = p_wall * p_break * 0.72 * v_det_fade;
			vec3 v_det = mix(v_parcel, v_stone, p_wall * p_break * 0.68) * (1.0 - p_shd * p_break * 0.36);
			vec3 v_target = mix(v_coh, v_det, v_det_fade);
			vec4 veg_v = (has_veg_density > 0.5) ? texture(veg_density_tex, world_uv) : vec4(0.0);
			float vine_canopy = (veg_v.a > 0.5) ? clamp(veg_v.b * 0.65 + veg_v.g * 0.25, 0.0, 1.0) : 0.0;
			v_target *= mix(1.0, 0.78, vine_canopy);

			vec3 vine_col = anchor_pbr_albedo(v_target, t_alb, 1, 0.30);
			vec3 stone_col = anchor_pbr_albedo(v_stone, s_alb, 2, 0.38);
			alb = mix(vine_col, stone_col, wall_w);
			rough = clamp(mix(t_ormh.g, max(0.84, s_ormh.g), wall_w), 0.78, 0.96);
			metal = 0.0;
			spec_val = mix(t_ormh.b, s_ormh.b, wall_w);
			pbr_ao = mix(t_ormh.r, s_ormh.r, wall_w) * (1.0 - p_shd * p_break * 0.24 * v_det_fade);
			surf_h = mix(t_ormh.a, s_ormh.a, wall_w);
			vec2 mix_n = mix(t_n_rg, s_n_rg, wall_w);
			world_normal = apply_xz_tangent_normal(wn, mix_n, 0.86 * normal_fade);
		} else if (v_surf == 11) {
			// ForestFloor (layer 1/2 woodland moss & duff + veg_density_tex canopy shade)
			vec3 t_alb;
			vec2 t_n_rg;
			vec4 t_ormh;
			sample_street_pbr(1, wp.xz, dpx_xz, dpy_xz, 1.15, need_normal, t_alb, t_n_rg, t_ormh);
			vec3 s_alb;
			vec2 s_n_rg;
			vec4 s_ormh;
			sample_street_pbr(2, wp.xz, dpx_xz, dpy_xz, 0.90, need_normal, s_alb, s_n_rg, s_ormh);

			float litter_w = smoothstep(0.32, 0.74, vnoise2(wp.xz * 0.16 + vec2(-5.4, 3.8)));
			vec4 veg_d = (has_veg_density > 0.5) ? texture(veg_density_tex, world_uv) : vec4(0.45, 0.45, 0.45, 1.0);
			float canopy_shade = (veg_d.a > 0.5) ? clamp(max(veg_d.b, max(veg_d.r, veg_d.g) * 0.85), 0.0, 1.0) : 0.45;
			vec3 humus_target = mix(vec3(0.044, 0.072, 0.028), vec3(0.064, 0.052, 0.034), litter_w);
			if (has_surface_tex > 0.5) {
				vec3 ortho_f = clamp(macro_ortho, vec3(0.020), vec3(0.115));
				humus_target = mix(humus_target, ortho_f * 0.85, 0.26);
			}
			humus_target *= mix(1.0, 0.62, canopy_shade * 0.76);
			vec3 pbr_mix = mix(t_alb, s_alb, litter_w * 0.50);
			alb = anchor_pbr_albedo(humus_target, pbr_mix, 1, 0.32);
			rough = clamp(mix(t_ormh.g, s_ormh.g, litter_w * 0.50), 0.84, 0.97);
			metal = 0.0;
			spec_val = mix(t_ormh.b, s_ormh.b, litter_w * 0.50) * 0.75;
			pbr_ao = mix(t_ormh.r, s_ormh.r, litter_w * 0.50) * mix(1.0, 0.70, canopy_shade);
			surf_h = mix(t_ormh.a, s_ormh.a, litter_w * 0.50);
			world_normal = apply_xz_tangent_normal(wn, mix(t_n_rg, s_n_rg, litter_w * 0.50), 0.88 * normal_fade);
		} else if (v_surf == 12) {
			// AlpineRock (biplanar layer 0 Valais limestone strata + layer 2 scree pockets)
			bool use_side = wn.y < 0.65;
			vec2 rock_uv = use_side ? side_uv : wp.xz;
			vec2 rock_ddx = use_side ? dpx_side : dpx_xz;
			vec2 rock_ddy = use_side ? dpy_side : dpy_xz;

			vec3 r_alb;
			vec2 r_n_rg;
			vec4 r_ormh;
			sample_street_pbr(0, rock_uv, rock_ddx, rock_ddy, 1.05, need_normal, r_alb, r_n_rg, r_ormh);

			float strata = 0.5 + 0.5 * sin(wp.y * 1.45 + vnoise2(wp.xz * 0.04) * 5.2);
			vec3 rock_target = mix(vec3(0.185, 0.180, 0.174), vec3(0.275, 0.268, 0.256), strata) * mix(0.88, 1.12, macro_h);
			if (has_surface_tex > 0.5) {
				rock_target = mix(rock_target, macro_ortho * 1.05, 0.28);
			}
			alb = anchor_pbr_albedo(rock_target, r_alb, 0, 0.44);
			rough = clamp(r_ormh.g, 0.74, 0.96);
			metal = 0.0;
			spec_val = r_ormh.b;
			pbr_ao = r_ormh.r;
			surf_h = r_ormh.a;
			world_normal = use_side
				? apply_side_tangent_normal(wn, side_t, side_b, r_n_rg, 0.95 * normal_fade)
				: apply_xz_tangent_normal(wn, r_n_rg, 0.95 * normal_fade);

			float ledge_w = smoothstep(0.68, 0.90, wn.y) * smoothstep(0.35, 0.72, macro_h);
			if (ledge_w > 0.01) {
				vec3 sc_alb;
				vec2 sc_n_rg;
				vec4 sc_ormh;
				sample_street_pbr(2, wp.xz, dpx_xz, dpy_xz, 0.85, false, sc_alb, sc_n_rg, sc_ormh);
				alb = mix(alb, anchor_pbr_albedo(vec3(0.21, 0.20, 0.19), sc_alb, 2, 0.48), ledge_w * 0.65);
				rough = mix(rough, clamp(sc_ormh.g, 0.82, 0.96), ledge_w * 0.65);
			}
		} else if (v_surf == 13) {
			// RiverShingle (layer 5 damp Rhone / La Sionne river cobble & bank shingle + base_surface_tex)
			vec3 sh_alb;
			vec2 sh_n_rg;
			vec4 sh_ormh;
			sample_street_pbr(5, wp.xz, dpx_xz, dpy_xz, 0.90, need_normal, sh_alb, sh_n_rg, sh_ormh);

			vec3 sh_target = (has_surface_tex > 0.5)
				? mix(vec3(0.165, 0.162, 0.156), macro_ortho, 0.55)
				: vec3(0.165, 0.162, 0.156);
			sh_target *= mix(0.86, 1.12, macro_h);
			alb = anchor_pbr_albedo(sh_target, sh_alb, 5, 0.52);
			float damp_w = smoothstep(0.86, 0.98, wn.y) * (1.0 - smoothstep(0.55, 0.95, v_ao));
			alb *= mix(1.0, 0.72, damp_w * 0.65);
			rough = clamp(mix(sh_ormh.g, 0.34, damp_w * 0.55), 0.28, 0.95);
			metal = 0.0;
			spec_val = mix(sh_ormh.b, 0.68, damp_w * 0.50);
			pbr_ao = sh_ormh.r;
			surf_h = sh_ormh.a;
			world_normal = apply_xz_tangent_normal(wn, sh_n_rg, 0.92 * normal_fade);
		} else if (v_surf == 14) {
			// CanalWall (biplanar layer 0 coursed Valais stone masonry + horizontal block joints + waterline darkening)
			bool use_side = wn.y < 0.65;
			vec2 wall_uv = use_side ? side_uv : wp.xz;
			vec2 wall_ddx = use_side ? dpx_side : dpx_xz;
			vec2 wall_ddy = use_side ? dpy_side : dpy_xz;

			vec3 w_alb;
			vec2 w_n_rg;
			vec4 w_ormh;
			sample_street_pbr(0, wall_uv, wall_ddx, wall_ddy, 0.58, need_normal, w_alb, w_n_rg, w_ormh);

			float course_h = 0.38;
			float block_w = 0.78;
			float course_idx = floor(wall_uv.y / course_h);
			float stagger = mod(course_idx, 2.0) * 0.5;
			float fy = fract(wall_uv.y / course_h);
			float fx = fract(wall_uv.x / block_w + stagger);
			float jy = min(fy, 1.0 - fy) * course_h;
			float jx = min(fx, 1.0 - fx) * block_w;
			float aa_j = clamp(max(aa_xz, px_m_y), 0.008, 0.05);
			float joint_h = smoothstep(0.010, 0.018 + aa_j, jy);
			float joint_v = smoothstep(0.010, 0.018 + aa_j, jx);
			float stone_mask = use_side ? (joint_h * joint_v) : smoothstep(0.010, 0.018 + aa_j, min(fract(u_m), 1.0 - fract(u_m)));
			float block_tint = mix(0.86, 1.12, hash21(vec2(floor(wall_uv.x / block_w + stagger), course_idx)));

			vec3 masonry_target = vec3(0.245, 0.238, 0.226) * block_tint;
			alb = anchor_pbr_albedo(masonry_target, w_alb, 0, 0.30);
			alb = mix(vec3(0.095, 0.088, 0.078), alb, stone_mask);

			// Waterline algae/damp darkening near canal floor (v_ao drops toward wall base)
			float wl_damp = (1.0 - smoothstep(0.42, 0.86, v_ao)) * (use_side ? 1.0 : 0.25);
			alb = mix(alb, alb * vec3(0.56, 0.62, 0.50), wl_damp * 0.72);
			rough = clamp(mix(mix(0.94, w_ormh.g, stone_mask), 0.42, wl_damp * 0.55), 0.38, 0.96);
			metal = 0.0;
			spec_val = mix(w_ormh.b, 0.58, wl_damp * 0.45);
			pbr_ao = mix(0.54, w_ormh.r, stone_mask);
			surf_h = mix(0.16, w_ormh.a, stone_mask);
			world_normal = use_side
				? apply_side_tangent_normal(wn, side_t, side_b, w_n_rg, 0.85 * normal_fade)
				: apply_xz_tangent_normal(wn, w_n_rg, 0.75 * normal_fade);
		} else if (v_surf == 15) {
			// SetbackGravel: urban lawns, grassy embankments & compacted Swiss mineral courtyard stone
			// Uses base_surface_tex + veg_density_tex + embankment slope so park lawns & road banks read as lush Valais turf, never bleached sand.
			vec4 veg_d = (has_veg_density > 0.5) ? texture(veg_density_tex, world_uv) : vec4(0.0);
			float veg_grass = (has_veg_density > 0.5 && veg_d.a > 0.5) ? smoothstep(0.05, 0.30, max(veg_d.r, max(veg_d.g, veg_d.b))) : 0.0;
			float canopy_sh = (has_veg_density > 0.5 && veg_d.a > 0.5) ? clamp(veg_d.b * 0.68 + veg_d.g * 0.25, 0.0, 1.0) : 0.0;
			float ortho_green = (has_surface_tex > 0.5)
				? smoothstep(-0.004, 0.024, macro_ortho.g - max(macro_ortho.r * 0.96, macro_ortho.b * 1.05))
				: 0.45;
			float olive_lawn = (has_surface_tex > 0.5)
				? smoothstep(0.012, 0.048, macro_ortho.g - macro_ortho.b * 1.12) * smoothstep(-0.016, 0.012, macro_ortho.g - macro_ortho.r * 0.90)
				: 0.0;
			float bank_slope = smoothstep(0.06, 0.22, 1.0 - wn.y);
			float turf_w = clamp(max(max(ortho_green * 0.95, olive_lawn * 0.90), max(veg_grass * 0.92, bank_slope * 0.94)), 0.0, 1.0);

			vec3 g_alb = vec3(0.14);
			vec2 g_n_rg = vec2(0.5, 0.5);
			vec4 g_ormh = vec4(1.0, 0.88, 0.42, 0.5);
			if (turf_w < 0.99) {
				sample_street_pbr(2, wp.xz, dpx_xz, dpy_xz, 0.62, need_normal, g_alb, g_n_rg, g_ormh);
			}
			vec3 t_alb = vec3(0.14);
			vec2 t_n_rg = vec2(0.5, 0.5);
			vec4 t_ormh = vec4(1.0, 0.86, 0.30, 0.5);
			if (turf_w > 0.01) {
				sample_street_pbr(1, wp.xz, dpx_xz, dpy_xz, 0.95, need_normal, t_alb, t_n_rg, t_ormh);
			}

			float lawn_n = vnoise2(wp.xz * 0.032 + vec2(3.1, -7.4)) * 0.58 + vnoise2(wp.xz * 0.14 + vec2(-5.2, 8.9)) * 0.42;
			float scrub_n = vnoise2(wp.xz * 0.26 + vec2(9.1, -3.7));
			vec3 lawn_target = mix(vec3(0.054, 0.096, 0.036), vec3(0.092, 0.116, 0.046), smoothstep(0.22, 0.78, lawn_n));
			lawn_target = mix(lawn_target, vec3(0.038, 0.064, 0.026), smoothstep(0.55, 0.85, scrub_n) * 0.30);
			if (has_surface_tex > 0.5) {
				vec3 ortho_turf = clamp(macro_ortho, vec3(0.026), vec3(0.155));
				ortho_turf.g = max(ortho_turf.g, ortho_turf.r * 1.08);
				lawn_target = mix(lawn_target, ortho_turf, 0.28);
			}
			lawn_target *= mix(1.0, 0.70, canopy_sh);
			vec3 turf_col = anchor_pbr_albedo(lawn_target, t_alb, 1, 0.34);

			// Grounded weathered Swiss mineral grey-stone gravel on non-grassy urban setbacks / building aprons
			vec3 gravel_target = vec3(0.144, 0.142, 0.138) * mix(0.88, 1.12, macro_h);
			if (has_surface_tex > 0.5) {
				vec3 ortho_stone = clamp(macro_ortho, vec3(0.065), vec3(0.195));
				float stone_lum = dot(ortho_stone, vec3(0.2126, 0.7152, 0.0722));
				gravel_target = mix(gravel_target, mix(vec3(stone_lum), ortho_stone, 0.45), 0.32);
			}
			gravel_target *= mix(1.0, 0.76, canopy_sh);
			vec3 gravel_col = anchor_pbr_albedo(gravel_target, g_alb, 2, 0.44);

			alb = mix(gravel_col, turf_col, turf_w);
			rough = clamp(mix(max(0.84, g_ormh.g), clamp(t_ormh.g, 0.78, 0.96), turf_w), 0.78, 0.97);
			metal = 0.0;
			spec_val = mix(g_ormh.b, mix(t_ormh.b, 0.26, 0.35), turf_w);
			pbr_ao = mix(g_ormh.r, t_ormh.r, turf_w) * mix(1.0, 0.78, canopy_sh);
			surf_h = mix(g_ormh.a, t_ormh.a, turf_w);
			world_normal = apply_xz_tangent_normal(wn, mix(g_n_rg, t_n_rg, turf_w), 0.86 * normal_fade);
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

		// Rain wetness, crevice puddles, and Alpine snow via rtd_weather_surface
		if (rtd_weather_surface.x + rtd_weather_surface.y > 0.002) {
			float snow_in = clamp(rtd_weather_surface.y, 0.0, 1.0);
			float snow_surf = (v_surf == 9 || v_surf == 10 || v_surf == 11 || v_surf == 15 || v_surf == 7)
				? 0.95
				: ((v_surf == 12 || v_surf == 13 || v_surf == 14)
					? smoothstep(0.45, 0.85, wn.y) * 0.85
					: ((v_surf == 2 || v_surf == 3 || v_surf == 4 || v_surf == 8)
						? 0.90
						: ((v_surf == 0) ? (1.0 - smoothstep(0.25, 0.75, abs(v_m / max(1.5, w_road))) * 0.65) * 0.35 : 0.45)));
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
				sample_street_pbr(6, wp.xz, dpx_xz, dpy_xz, 1.0, need_normal, sn_alb, sn_n_rg, sn_ormh);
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
		vec3 bounce_gi;
		apply_sky_visibility_and_bounce(
			wp, world_normal, ALBEDO, wp.y,
			clamp(pbr_ao * mix(0.45, 1.0, gutter_ao), 0.12, 1.0), 0.48,
			AO, AO_LIGHT_AFFECT, bounce_gi);
		EMISSION = bounce_gi;
		ROUGHNESS = clamp(rough, 0.12, 1.0);
		METALLIC = clamp(metal, 0.0, 1.0);
		SPECULAR = clamp(spec_val, 0.0, 1.0);
}
