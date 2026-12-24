shader_type spatial;
render_mode cull_back, depth_draw_opaque;

uniform sampler2D base_dem_tex : filter_linear, repeat_disable;
uniform sampler2D base_surface_tex : source_color, filter_linear_mipmap, repeat_disable;
uniform sampler2D base_mask_tex : filter_linear_mipmap, repeat_disable;
uniform sampler2D cutout_mask_tex : filter_nearest, repeat_disable;
uniform float has_cutout_mask = 0.0;
uniform float cutout_max_dist_m = 436.0;
uniform sampler2D hero_cliff_mask_tex : filter_linear, repeat_disable;
uniform vec4 hero_cliff_mask_bounds = vec4(0.0, -750.0, 780.0, 650.0);
uniform float hero_cliff_active = 0.0;
uniform sampler2D outer_dem_tex : filter_linear, repeat_disable;
uniform sampler2D outer_mask_tex : filter_linear_mipmap, repeat_disable;
uniform sampler2D delta_height_tex : filter_linear, repeat_disable;
uniform sampler2D delta_albedo_tex : source_color, filter_linear, repeat_disable;
uniform sampler2D veg_density_tex : filter_linear_mipmap, repeat_disable;

// Cut 19a-1: 8-layer compressed PBR Texture2DArrays (Dxt5 albedo, RgtcRg/BC5 normal, Dxt5 ORMH)
uniform sampler2DArray pbr_albedo_tex : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray pbr_normal_tex : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray pbr_ormh_tex : filter_linear_mipmap_anisotropic, repeat_enable;
uniform vec3 pbr_layer_means[8];
uniform float pbr_layer_scales[8];

// Cut 19a-1: Track C RDLD v1 zero-repack LEADR moment pyramids (M1=RG16F, M2=RGBA16F)
uniform sampler2D leadr_m1_tex : filter_linear_mipmap_anisotropic, repeat_disable;
uniform sampler2D leadr_m2_tex : filter_linear_mipmap_anisotropic, repeat_disable;
uniform sampler2D outer_leadr_m1_tex : filter_linear_mipmap_anisotropic, repeat_disable;
uniform sampler2D outer_leadr_m2_tex : filter_linear_mipmap_anisotropic, repeat_disable;
uniform float has_leadr = 0.0;
uniform float has_outer_leadr = 0.0;

// Cut 19a-1: GraphicsSettings.TerrainQuality tier uniforms (0=Medium, 1=High, 2=Ultra)
uniform float terrain_quality_tier = 1.0;
uniform float terrain_disp_scale = 1.0;
uniform float terrain_pom_steps = 4.0;
uniform float terrain_dual_max_dist = 45.0;

uniform float dem_min_y = 0.0;
uniform float dem_scale_span = 0.0;
uniform float dem_grid_res = 6145.0;
uniform float outer_dem_min_y = 0.0;
uniform float outer_dem_scale_span = 0.0;
uniform float outer_dem_grid_res = 1537.0;
uniform float outer_size = 49152.0;
uniform float has_outer_dem = 0.0;

uniform float height_min = -18.0;
uniform float height_max = 52.0;
uniform float outer_height_min = -50.0;
uniform float outer_height_max = 4000.0;
uniform float map_size = 3072.0;
uniform float tile_origin_x = 0.0;
uniform float tile_origin_z = 0.0;
uniform float tile_size = 192.0;
uniform float leaf_origin_x = 0.0;
uniform float leaf_origin_z = 0.0;
uniform float leaf_size = 192.0;
uniform float leaf_morph_start = 0.0;
uniform float leaf_morph_inv_range = 0.0;
uniform float inner_span = 384.0;
uniform float tex_size = 388.0;
uniform float gutter_center = 2.5;
uniform float is_sion = 0.0;
uniform vec2 desert_seed_offset = vec2(0.0, 0.0);
uniform float tile_quads = 192.0;
uniform vec4 neighbor_quads = vec4(192.0, 192.0, 192.0, 192.0); // (-X, +X, -Z, +Z)
uniform float use_instance_data = 0.0;

global uniform vec4 rtd_weather_surface;
global uniform vec4 rtd_weather_wind; // (wind_x, 0, wind_z, wind_speed_mps)

#include "res://sky_visibility_common.gdshaderinc"

varying vec3 v_world_pos;
varying vec2 v_delta_macro; // x=0 no delta, 1 delta on <=96m leaf, 2 delta on >96m leaf; y=macro_n
varying vec3 v_outer_normal;
varying float v_desert_mesa_w;

float hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
	return fract(p.x * p.y);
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

float fbm3(vec2 p) {
	float v = 0.55 * value_noise(p);
	v += 0.30 * value_noise(p * 2.17 + vec2(13.7, 7.3));
	v += 0.15 * value_noise(p * 4.53 + vec2(5.1, 19.4));
	return v;
}

vec2 to_baked_uv_world(vec2 world_xz) {
	vec2 tile_uv = (world_xz - vec2(tile_origin_x, tile_origin_z)) / max(1.0, tile_size);
	vec2 baked_px = clamp(tile_uv * inner_span + gutter_center, vec2(0.5), vec2(tex_size - 0.5));
	return baked_px / tex_size;
}

float sample_sion_inner_dem_fast(vec2 world_xz) {
	float half_arena = map_size * 0.5;
	vec2 clamped = clamp(world_xz, vec2(-half_arena), vec2(half_arena));
	float max_idx = dem_grid_res - 1.0;
	vec2 dem_uv = ((clamped + half_arena) / map_size * max_idx + 0.5) / dem_grid_res;
	return dem_min_y + textureLod(base_dem_tex, dem_uv, 0.0).r * dem_scale_span;
}

float sample_sion_outer_dem(vec2 world_xz) {
	float half_outer = outer_size * 0.5;
	vec2 clamped = clamp(world_xz, vec2(-half_outer), vec2(half_outer));
	float max_idx = max(1.0, outer_dem_grid_res - 1.0);
	vec2 dem_uv = ((clamped + half_outer) / outer_size * max_idx + 0.5) / outer_dem_grid_res;
	return outer_dem_min_y + textureLod(outer_dem_tex, dem_uv, 0.0).r * outer_dem_scale_span;
}

float sample_desert_edge_dem(vec2 world_xz) {
	if (has_outer_dem <= 0.5) {
		return 0.0;
	}
	float half_arena = map_size * 0.5;
	vec2 clamped = clamp(world_xz, vec2(-half_arena), vec2(half_arena));
	float max_idx = max(1.0, outer_dem_grid_res - 1.0);
	vec2 dem_uv = ((clamped + half_arena) / map_size * max_idx + 0.5) / outer_dem_grid_res;
	return textureLod(outer_dem_tex, dem_uv, 0.0).r;
}

struct DesertSimplexCell {
	float n;
	float dny;
	float w0;
	float w1;
	float w2;
	float d0;
	float d1;
	float d2;
	float g01;
	float g12;
	float g20;
};

float desert_mod289(float x) {
	return x - floor(x * (1.0 / 289.0)) * 289.0;
}

float desert_permute(float x) {
	return desert_mod289(((x * 34.0) + 1.0) * x);
}

vec2 desert_grad_from_hash(float h, float wind_bias) {
	const float TWO_PI = 6.28318530;
	const float HALF_PI = 1.57079633;
	float ang = (h / 289.0) * TWO_PI;
	if (wind_bias > 0.001) {
		float half_h = floor(h * 0.5);
		float sign_val = ((h - 2.0 * half_h) < 0.5) ? 1.0 : -1.0;
		float jitter = (half_h / 144.0 - 0.5) * 2.0 * (HALF_PI * (1.0 - wind_bias));
		ang = sign_val * HALF_PI + jitter;
	}
	return vec2(cos(ang), sin(ang));
}

DesertSimplexCell eval_desert_simplex_cell(vec2 p, float wind_bias) {
	const float F2 = 0.366025403784439;
	const float G2 = 0.211324865405187;

	float s = (p.x + p.y) * F2;
	vec2 ij = floor(p + s);
	float t = (ij.x + ij.y) * G2;
	vec2 x0y0 = p - (ij - t);

	vec2 off1 = (x0y0.x > x0y0.y) ? vec2(1.0, 0.0) : vec2(0.0, 1.0);
	vec2 x1y1 = x0y0 - off1 + G2;
	vec2 x2y2 = x0y0 - 1.0 + 2.0 * G2;

	float h0 = desert_permute(desert_permute(desert_mod289(ij.y)) + desert_mod289(ij.x));
	float h1 = desert_permute(desert_permute(desert_mod289(ij.y + off1.y)) + desert_mod289(ij.x + off1.x));
	float h2 = desert_permute(desert_permute(desert_mod289(ij.y + 1.0)) + desert_mod289(ij.x + 1.0));

	vec2 g0 = desert_grad_from_hash(h0, wind_bias);
	vec2 g1 = desert_grad_from_hash(h1, wind_bias);
	vec2 g2 = desert_grad_from_hash(h2, wind_bias);

	float t0 = max(0.0, 0.5 - dot(x0y0, x0y0));
	float t1 = max(0.0, 0.5 - dot(x1y1, x1y1));
	float t2 = max(0.0, 0.5 - dot(x2y2, x2y2));

	float t0_2 = t0 * t0;
	float t1_2 = t1 * t1;
	float t2_2 = t2 * t2;

	float w0 = t0_2 * t0_2;
	float w1 = t1_2 * t1_2;
	float w2 = t2_2 * t2_2;

	float d0 = dot(g0, x0y0);
	float d1 = dot(g1, x1y1);
	float d2 = dot(g2, x2y2);

	float n = 70.0 * (w0 * d0 + w1 * d1 + w2 * d2);
	float dny = 70.0 * (
		-8.0 * t0_2 * t0 * x0y0.y * d0 + w0 * g0.y +
		-8.0 * t1_2 * t1 * x1y1.y * d1 + w1 * g1.y +
		-8.0 * t2_2 * t2 * x2y2.y * d2 + w2 * g2.y
	);

	DesertSimplexCell cell;
	cell.n = n;
	cell.dny = dny;
	cell.w0 = w0;
	cell.w1 = w1;
	cell.w2 = w2;
	cell.d0 = d0;
	cell.d1 = d1;
	cell.d2 = d2;
	cell.g01 = dot(g0, g1);
	cell.g12 = dot(g1, g2);
	cell.g20 = dot(g2, g0);
	return cell;
}

float eval_desert_cell_collision(vec2 pw, float wind_bias) {
	DesertSimplexCell c = eval_desert_simplex_cell(pw, wind_bias);
	float opp01 = clamp(0.5 * (1.0 - c.g01), 0.0, 1.0);
	float opp12 = clamp(0.5 * (1.0 - c.g12), 0.0, 1.0);
	float opp20 = clamp(0.5 * (1.0 - c.g20), 0.0, 1.0);

	float r01 = max(0.0, min(0.45 + c.d0, 0.45 + c.d1)) * opp01 * sqrt(c.w0 * c.w1 + 1e-9);
	float r12 = max(0.0, min(0.45 + c.d1, 0.45 + c.d2)) * opp12 * sqrt(c.w1 * c.w2 + 1e-9);
	float r20 = max(0.0, min(0.45 + c.d2, 0.45 + c.d0)) * opp20 * sqrt(c.w2 * c.w0 + 1e-9);
	return r01 + r12 + r20;
}

float eval_desert_erg(vec2 pw, float wind_bias) {
	DesertSimplexCell c = eval_desert_simplex_cell(pw, wind_bias);
	float norm_denom = 3.2 + (4.2 - 3.2) * wind_bias;
	float grad_mod = clamp(abs(c.dny) / norm_denom, 0.0, 1.0);
	float ridge = pow(max(1.0 - abs(c.n), 1e-5), 1.65);
	float h = ridge * (0.15 + 0.85 * grad_mod);
	return clamp((h - 0.02) / 0.98, 0.0, 1.0);
}

float eval_desert_reg2(vec2 pw, float wind_bias) {
	float bias2 = max(0.0, wind_bias - 0.05);
	float raw = eval_desert_cell_collision(pw, wind_bias) +
		0.28 * eval_desert_cell_collision(pw * vec2(1.9, 2.1) + vec2(5.1, 3.7), bias2);
	return clamp(raw * 88.0, 0.0, 1.0);
}

float eval_desert_base_height(vec2 world_xz, vec2 seed_off) {
	const float WIND_X = 0.8411784;
	const float WIND_Z = 0.5407576;
	float sx = world_xz.x + seed_off.x;
	float sz = world_xz.y + seed_off.y;
	float u = sx * WIND_X + sz * WIND_Z;
	float v = -sx * WIND_Z + sz * WIND_X;

	vec2 p = vec2(u * 0.0019, v * 0.0029);
	DesertSimplexCell tw = eval_desert_simplex_cell(p * 0.35 + vec2(11.3, 7.1), 0.0);
	vec2 pw = p + vec2(0.16, 0.14) * tw.n;

	DesertSimplexCell dm = eval_desert_simplex_cell(pw * vec2(0.22, 0.16) + vec2(3.7, 9.2), 0.0);
	float mask_t = clamp((clamp(0.55 + 0.55 * dm.n, 0.0, 1.0) - 0.18) / (0.82 - 0.18), 0.0, 1.0);
	float mask = mask_t * mask_t * (3.0 - 2.0 * mask_t);

	float erg = (0.08 + 0.92 * eval_desert_erg(pw, 0.72)) * 25.0;
	float reg = eval_desert_reg2(pw * 1.25, 0.72) * 14.5;
	return reg + (erg - reg) * mask - 8.5;
}

// Tricard et al. (2019) Phacelle / Gabor-phasor anisotropic wind-deflected sand ripples
void eval_phacelle_ripples(vec2 world_xz, vec3 macro_n, out vec2 out_slope_xz, out float out_crest) {
	const vec2 WIND_DIR = vec2(0.8411784, 0.5407576);
	const float CELL_M = 2.6;
	const float K_FREQ = 4.35;
	// Deflect wind wavevector gently around slopes so ripples wrap dune crests & outcrops
	vec2 slope_deflect = vec2(macro_n.x, macro_n.z);
	vec2 local_dir = normalize(WIND_DIR + slope_deflect * 0.55);

	vec2 p = world_xz / CELL_M;
	vec2 cell_id = floor(p);
	vec2 cell_f = fract(p);

	float re = 0.0;
	float im = 0.0;
	float dre_dx = 0.0;
	float dim_dx = 0.0;
	float dre_dz = 0.0;
	float dim_dz = 0.0;

	for (int j = 0; j <= 1; j++) {
		for (int i = 0; i <= 1; i++) {
			vec2 off = vec2(float(i), float(j));
			vec2 c = cell_id + off;
			float h1 = hash21(c + vec2(17.1, 31.7));
			float h2 = hash21(c + vec2(59.3, 11.9));
			float h3 = hash21(c + vec2(83.7, 47.2));
			vec2 jitter = (vec2(h1, h2) - 0.5) * 0.65;
			vec2 d_cell = cell_f - off - jitter;
			vec2 d_m = d_cell * CELL_M;
			float dist2 = dot(d_cell, d_cell);
			float g = exp(-3.4 * dist2);

			float ang_jit = (h3 - 0.5) * 0.36;
			float ca = cos(ang_jit);
			float sa = sin(ang_jit);
			vec2 k_vec = vec2(local_dir.x * ca - local_dir.y * sa, local_dir.x * sa + local_dir.y * ca) * (K_FREQ * (0.90 + 0.22 * h1));
			float phase = dot(k_vec, d_m) + h2 * 6.2831853;
			float cp = cos(phase);
			float sp = sin(phase);
			vec2 dg_dxz = (-6.8 / CELL_M) * d_cell * g;

			re += g * cp;
			im += g * sp;
			dre_dx += dg_dxz.x * cp - g * sp * k_vec.x;
			dim_dx += dg_dxz.x * sp + g * cp * k_vec.x;
			dre_dz += dg_dxz.y * cp - g * sp * k_vec.y;
			dim_dz += dg_dxz.y * sp + g * cp * k_vec.y;
		}
	}

	float mag2 = max(1e-4, re * re + im * im);
	float theta = atan(im, re);
	float dtheta_dx = (re * dim_dx - im * dre_dx) / mag2;
	float dtheta_dz = (re * dim_dz - im * dre_dz) / mag2;
	float amp_w = smoothstep(0.02, 0.22, sqrt(mag2));
	float dprof = cos(theta) + 0.44 * cos(2.0 * theta);

	out_slope_xz = vec2(dtheta_dx, dtheta_dz) * (dprof * amp_w);
	out_crest = clamp(0.5 + 0.5 * (sin(theta) + 0.22 * sin(2.0 * theta)) * amp_w, 0.0, 1.0);
}

// Synthesize continuous ridged dune field and distant flat-topped sandstone mesas beyond +-half_arena
void eval_desert_outer(vec2 world_xz, out float out_h, out float out_mesa_w) {
	float base_h = eval_desert_base_height(world_xz, desert_seed_offset);
	float half_arena = map_size * 0.5;

	vec2 cell = floor(world_xz / 1080.0);
	float cell_h = hash21(cell + vec2(17.3, 41.9));
	vec2 cell_off = (vec2(hash21(cell + 1.7), hash21(cell + 8.3)) - 0.5) * 380.0;
	vec2 m_rel = world_xz - (cell + 0.5) * 1080.0 - cell_off;
	float m_rad = 170.0 + cell_h * 130.0;
	float m_dist = length(m_rel * vec2(1.0, 1.32)) / m_rad;
	float mesa_env = 1.0 - smoothstep(0.60, 1.04, m_dist);
	float mesa_enable = step(0.76, cell_h) * smoothstep(half_arena + 180.0, half_arena + 730.0, max(abs(world_xz.x), abs(world_xz.y)));
	float mesa_h = mesa_enable * mesa_env * (26.0 + cell_h * 20.0);

	out_mesa_w = mesa_enable * clamp(1.0 - smoothstep(0.58, 1.02, m_dist), 0.0, 1.0);
	out_h = base_h + mesa_h;
}

float sample_world_height(vec2 world_xz, float has_delta) {
	float half_arena = map_size * 0.5;
	vec2 over = max(abs(world_xz) - vec2(half_arena), vec2(0.0));
	float border_dist = length(over);

	if (is_sion > 0.5) {
		if (border_dist <= 0.0) {
			float base_h = sample_sion_inner_dem_fast(world_xz);
			float edge_dist = half_arena - max(abs(world_xz.x), abs(world_xz.y));
			float taper = smoothstep(0.0, 8.0, edge_dist);
			float delta_h = has_delta > 0.5 ? textureLod(delta_height_tex, to_baked_uv_world(world_xz), 0.0).r * taper : 0.0;
			return clamp(base_h + delta_h, height_min, height_max);
		}
		if (has_outer_dem > 0.5) {
			float outer_h = sample_sion_outer_dem(world_xz);
			if (border_dist < 32.0) {
				float base_h = sample_sion_inner_dem_fast(world_xz);
				float w = smoothstep(0.0, 32.0, border_dist);
				return clamp(mix(base_h, outer_h, w), outer_height_min, outer_height_max);
			}
			return clamp(outer_h, outer_height_min, outer_height_max);
		}
		return clamp(sample_sion_inner_dem_fast(world_xz), height_min, height_max);
	}

	// Desert
	if (border_dist <= 0.0) {
		float edge_h = sample_desert_edge_dem(world_xz);
		if (has_delta > 0.5) {
			float delta_h = textureLod(delta_height_tex, to_baked_uv_world(world_xz), 0.0).r;
			float edge_dist = half_arena - max(abs(world_xz.x), abs(world_xz.y));
			float taper = smoothstep(0.0, 8.0, edge_dist);
			return clamp(mix(edge_h, delta_h, taper), height_min, height_max);
		}
		return clamp(edge_h, height_min, height_max);
	}
	float base_edge_h = sample_desert_edge_dem(world_xz);
	float outer_h;
	float unused_mw;
	eval_desert_outer(world_xz, outer_h, unused_mw);
	float w = smoothstep(0.0, 96.0, border_dist);
	return clamp(mix(base_edge_h, outer_h, w), outer_height_min, outer_height_max);
}

// Crack-free 0.50m vertex displacement evaluated strictly as a function of (world_xz, cam_xz)
// and faded to 0.0 by 33.0m (before morph_start = 34.0m) and on roads, pavers, water & combat scars.
float sample_vertex_disp(vec2 world_xz, vec2 cam_xz, float has_delta) {
	if (terrain_disp_scale <= 0.001) {
		return 0.0;
	}
	float cam_dist_xz = length(world_xz - cam_xz);
	if (cam_dist_xz >= 33.0) {
		return 0.0;
	}

	float half_arena = map_size * 0.5;
	float edge_dist = half_arena - max(abs(world_xz.x), abs(world_xz.y));
	if (edge_dist <= 0.0) {
		return 0.0;
	}

	float fade = (1.0 - smoothstep(20.0, 33.0, cam_dist_xz)) * smoothstep(0.0, 8.0, edge_dist);
	if (fade <= 0.001) {
		return 0.0;
	}

	if (is_sion > 0.5) {
		vec2 world_uv = (clamp(world_xz, vec2(-half_arena), vec2(half_arena)) + half_arena) / map_size;
		vec4 cls = textureLod(base_mask_tex, world_uv, 0.0);
		// Strictly 0 on urban pavers/asphalt/roads/buildings (cls.b >= 0.22) and water (cls.a >= 0.10)
		float urban_excl = 1.0 - smoothstep(0.18, 0.28, cls.b);
		float water_excl = 1.0 - smoothstep(0.08, 0.20, cls.a);
		float surf_allow = clamp(cls.r * 1.0 + cls.g * 0.42, 0.0, 1.0) * urban_excl * water_excl;
		if (has_delta > 0.5 && surf_allow > 0.001) {
			float d_mask = textureLod(delta_height_tex, to_baked_uv_world(world_xz), 0.0).a;
			surf_allow *= (1.0 - smoothstep(0.04, 0.14, d_mask));
		}
		if (surf_allow <= 0.001) {
			return 0.0;
		}
		float h_rock = textureLod(pbr_ormh_tex, vec3(world_xz / max(0.5, pbr_layer_scales[0]), 0.0), 0.0).a;
		float h_turf = textureLod(pbr_ormh_tex, vec3(world_xz / max(0.5, pbr_layer_scales[1]), 1.0), 0.0).a;
		float disp_raw = (mix(h_turf, h_rock, clamp(cls.r * 1.4, 0.0, 1.0)) - 0.5) * 0.14 * terrain_disp_scale;
		return disp_raw * surf_allow * fade;
	}

	// Desert: subtle wind-ripple micro-relief outside scorched craters and tire tracks
	float desert_allow = 0.65;
	if (has_delta > 0.5) {
		vec2 d_uv = to_baked_uv_world(world_xz);
		float d_scorch = textureLod(delta_height_tex, d_uv, 0.0).b;
		vec4 d_alb_rgba = textureLod(delta_albedo_tex, d_uv, 0.0);
		float d_outcrop = clamp(1.0 - d_alb_rgba.a, 0.0, 1.0);
		float d_lum = dot(d_alb_rgba.rgb, vec3(0.2126, 0.7152, 0.0722));
		float track_disturb = clamp(max(smoothstep(0.06, 0.24, d_scorch), smoothstep(0.20, 0.11, d_lum) * (1.0 - d_outcrop) * smoothstep(0.04, 0.18, d_scorch)), 0.0, 1.0);
		desert_allow *= (1.0 - track_disturb);
	}
	float h_sand = textureLod(pbr_ormh_tex, vec3(world_xz / max(0.5, pbr_layer_scales[7]), 7.0), 0.0).a;
	return (h_sand - 0.5) * 0.09 * terrain_disp_scale * desert_allow * fade;
}

float sample_world_height_plus_disp(vec2 world_xz, vec2 cam_xz, float has_delta) {
	return sample_world_height(world_xz, has_delta)
		+ sample_vertex_disp(world_xz, cam_xz, has_delta);
}

float sample_hero_cliff_mask(vec2 world_xz) {
	if (hero_cliff_active <= 0.5 || is_sion <= 0.5) {
		return 0.0;
	}
	vec2 rel = (world_xz - hero_cliff_mask_bounds.xy) / max(hero_cliff_mask_bounds.zw, vec2(1.0));
	if (rel.x <= 0.0 || rel.x >= 1.0 || rel.y <= 0.0 || rel.y >= 1.0) {
		return 0.0;
	}
	return textureLod(hero_cliff_mask_tex, rel, 0.0).r;
}

// Normal-aligned stratified Valais limestone displacement for steep inner crags (Valere & Tourbillon).
// Strictly gated to exposed rock (cls.r) with a 4.5m cutout safety collar so zero displaced stone
// ever clips into castle masonry, bastion walls, ramps, or streets.
vec3 sample_cliff_disp_vec(vec2 world_xz, vec2 cam_xz, float has_delta, out float out_ledge_grad_y) {
	out_ledge_grad_y = 0.0;
	if (is_sion <= 0.5) {
		return vec3(0.0);
	}
	if (hero_cliff_active > 0.5) {
		float hero_dist_fade = 1.0 - smoothstep(1850.0, 1950.0, length(world_xz - cam_xz));
		vec2 rel_h = (world_xz - hero_cliff_mask_bounds.xy) / max(hero_cliff_mask_bounds.zw, vec2(1.0));
		if (hero_dist_fade > 0.001 && rel_h.x > 0.0 && rel_h.x < 1.0 && rel_h.y > 0.0 && rel_h.y < 1.0) {
			float hero_mask = textureLod(hero_cliff_mask_tex, rel_h, 0.0).r;
			if (hero_mask <= 0.001) {
				return vec3(0.0);
			}
			float half_arena_h = map_size * 0.5;
			float max_idx_h = dem_grid_res - 1.0;
			vec2 dem_uv_h = ((clamp(world_xz, vec2(-half_arena_h), vec2(half_arena_h)) + half_arena_h) / map_size * max_idx_h + 0.5) / dem_grid_res;
			float dem_step_h = (1.0 / map_size * max_idx_h) / dem_grid_res;
			float bC_h = textureLod(base_dem_tex, dem_uv_h, 0.0).r * dem_scale_span;
			float bR_h = textureLod(base_dem_tex, dem_uv_h + vec2(dem_step_h, 0.0), 0.0).r * dem_scale_span;
			float bU_h = textureLod(base_dem_tex, dem_uv_h + vec2(0.0, dem_step_h), 0.0).r * dem_scale_span;
			vec3 n_dem_h = normalize(vec3(bC_h - bR_h, 1.0, bC_h - bU_h));
			float slope_tuck = mix(0.45, 1.0, smoothstep(0.10, 0.45, 1.0 - n_dem_h.y));
			return -n_dem_h * (2.8 * hero_mask * hero_dist_fade * slope_tuck);
		}
	}
	float cam_dist_xz = length(world_xz - cam_xz);
	if (cam_dist_xz >= 340.0) {
		return vec3(0.0);
	}
	float half_arena = map_size * 0.5;
	float edge_dist = half_arena - max(abs(world_xz.x), abs(world_xz.y));
	if (edge_dist <= 8.0) {
		return vec3(0.0);
	}
	vec2 world_uv = (clamp(world_xz, vec2(-half_arena), vec2(half_arena)) + half_arena) / map_size;
	vec4 cls = textureLod(base_mask_tex, world_uv, 0.0);
	float rock_allow = smoothstep(0.24, 0.60, cls.r);
	float urban_excl = 1.0 - smoothstep(0.05, 0.15, cls.b);
	float water_excl = 1.0 - smoothstep(0.05, 0.15, cls.a);
	float mask_gate = rock_allow * urban_excl * water_excl;
	if (mask_gate <= 0.005) {
		return vec3(0.0);
	}

	float max_idx = dem_grid_res - 1.0;
	vec2 dem_uv = ((clamp(world_xz, vec2(-half_arena), vec2(half_arena)) + half_arena) / map_size * max_idx + 0.5) / dem_grid_res;
	float dem_step = (1.0 / map_size * max_idx) / dem_grid_res;
	float bC = textureLod(base_dem_tex, dem_uv, 0.0).r * dem_scale_span;
	float bR = textureLod(base_dem_tex, dem_uv + vec2(dem_step, 0.0), 0.0).r * dem_scale_span;
	float bU = textureLod(base_dem_tex, dem_uv + vec2(0.0, dem_step), 0.0).r * dem_scale_span;
	vec3 n_dem = normalize(vec3(bC - bR, 1.0, bC - bU));
	float slope = clamp(1.0 - n_dem.y, 0.0, 1.0);
	float steep_gate = smoothstep(0.32, 0.54, slope);
	if (steep_gate <= 0.005) {
		return vec3(0.0);
	}

	// 5-tap 4.5m safety halo on cutout_mask_tex so masonry walls & street cutouts stay 100% clear
	float cutout_clear = 1.0;
	if (has_cutout_mask > 0.5) {
		float halo_uv = 4.5 / max(1.0, map_size);
		float c0 = textureLod(cutout_mask_tex, world_uv, 0.0).r;
		float c1 = textureLod(cutout_mask_tex, world_uv + vec2(halo_uv, 0.0), 0.0).r;
		float c2 = textureLod(cutout_mask_tex, world_uv - vec2(halo_uv, 0.0), 0.0).r;
		float c3 = textureLod(cutout_mask_tex, world_uv + vec2(0.0, halo_uv), 0.0).r;
		float c4 = textureLod(cutout_mask_tex, world_uv - vec2(0.0, halo_uv), 0.0).r;
		float c_max = max(c0, max(max(c1, c2), max(c3, c4)));
		cutout_clear = 1.0 - smoothstep(0.05, 0.25, c_max);
		if (cutout_clear <= 0.005) {
			return vec3(0.0);
		}
	}

	if (has_delta > 0.5) {
		float d_mask = textureLod(delta_height_tex, to_baked_uv_world(world_xz), 0.0).a;
		mask_gate *= (1.0 - smoothstep(0.04, 0.14, d_mask));
	}

	float base_h = dem_min_y + bC;
	float dip_y = base_h + world_xz.x * 0.11 - world_xz.y * 0.08;
	float warp_n = value_noise(world_xz * 0.055 + vec2(3.1, 7.4));
	float ph1 = dip_y * 0.92 + warp_n * 3.4;
	float ph2 = dip_y * 2.30 + value_noise(world_xz * 0.16 + vec2(11.2, 4.9)) * 2.6;
	float strata = sin(ph1) * 0.62 + sin(ph2) * 0.38;
	vec2 side_coord = (abs(n_dem.x) > abs(n_dem.z)) ? vec2(world_xz.y, base_h) : vec2(world_xz.x, base_h);
	float h_rock = textureLod(pbr_ormh_tex, vec3(side_coord / 11.0, 0.0), 0.0).a;
	float frac_n = value_noise(side_coord * 0.22 + vec2(5.7, 13.3));

	float disp_raw = strata * 0.52 + (h_rock - 0.5) * 0.85 + (frac_n - 0.5) * 0.45;
	float cliff_scale = (terrain_disp_scale > 0.001) ? terrain_disp_scale : 0.88;
	float dist_fade = (1.0 - smoothstep(230.0, 340.0, cam_dist_xz)) * smoothstep(8.0, 24.0, edge_dist);
	float amp = 1.02 * cliff_scale * mask_gate * steep_gate * cutout_clear * dist_fade;
	out_ledge_grad_y = (cos(ph1) * 0.62 + cos(ph2) * 0.66) * mask_gate * steep_gate * cutout_clear * dist_fade;
	vec3 out_dir = normalize(vec3(n_dem.x, n_dem.y * 0.40, n_dem.z));
	return out_dir * (disp_raw * amp);
}

vec3 sample_edge_snapped_cliff_disp(
	vec2 cur_leaf_origin,
	float cur_leaf_size,
	float leaf_quads,
	vec2 uv,
	vec4 nq_vec,
	vec2 cam_xz,
	float has_delta,
	out float out_ledge_grad_y
) {
	float g0 = 0.0;
	float g1 = 0.0;
	if (uv.x < 0.0005 && nq_vec.x < leaf_quads - 0.5) {
		float nq = nq_vec.x;
		float t = uv.y * nq;
		float i0 = floor(t);
		float u0 = i0 / nq;
		float u1 = min(1.0, (i0 + 1.0) / nq);
		vec3 d0 = sample_cliff_disp_vec(cur_leaf_origin + vec2(0.0, u0) * cur_leaf_size, cam_xz, has_delta, g0);
		vec3 d1 = sample_cliff_disp_vec(cur_leaf_origin + vec2(0.0, u1) * cur_leaf_size, cam_xz, has_delta, g1);
		out_ledge_grad_y = mix(g0, g1, t - i0);
		return mix(d0, d1, t - i0);
	}
	if (uv.x > 0.9995 && nq_vec.y < leaf_quads - 0.5) {
		float nq = nq_vec.y;
		float t = uv.y * nq;
		float i0 = floor(t);
		float u0 = i0 / nq;
		float u1 = min(1.0, (i0 + 1.0) / nq);
		vec3 d0 = sample_cliff_disp_vec(cur_leaf_origin + vec2(1.0, u0) * cur_leaf_size, cam_xz, has_delta, g0);
		vec3 d1 = sample_cliff_disp_vec(cur_leaf_origin + vec2(1.0, u1) * cur_leaf_size, cam_xz, has_delta, g1);
		out_ledge_grad_y = mix(g0, g1, t - i0);
		return mix(d0, d1, t - i0);
	}
	if (uv.y < 0.0005 && nq_vec.z < leaf_quads - 0.5) {
		float nq = nq_vec.z;
		float t = uv.x * nq;
		float i0 = floor(t);
		float u0 = i0 / nq;
		float u1 = min(1.0, (i0 + 1.0) / nq);
		vec3 d0 = sample_cliff_disp_vec(cur_leaf_origin + vec2(u0, 0.0) * cur_leaf_size, cam_xz, has_delta, g0);
		vec3 d1 = sample_cliff_disp_vec(cur_leaf_origin + vec2(u1, 0.0) * cur_leaf_size, cam_xz, has_delta, g1);
		out_ledge_grad_y = mix(g0, g1, t - i0);
		return mix(d0, d1, t - i0);
	}
	if (uv.y > 0.9995 && nq_vec.w < leaf_quads - 0.5) {
		float nq = nq_vec.w;
		float t = uv.x * nq;
		float i0 = floor(t);
		float u0 = i0 / nq;
		float u1 = min(1.0, (i0 + 1.0) / nq);
		vec3 d0 = sample_cliff_disp_vec(cur_leaf_origin + vec2(u0, 1.0) * cur_leaf_size, cam_xz, has_delta, g0);
		vec3 d1 = sample_cliff_disp_vec(cur_leaf_origin + vec2(u1, 1.0) * cur_leaf_size, cam_xz, has_delta, g1);
		out_ledge_grad_y = mix(g0, g1, t - i0);
		return mix(d0, d1, t - i0);
	}
	return sample_cliff_disp_vec(cur_leaf_origin + uv * cur_leaf_size, cam_xz, has_delta, out_ledge_grad_y);
}

float resolve_edge_nq(float self_quads, int k) {
	return k > 0 ? max(1.0, self_quads / exp2(float(k))) : self_quads;
}

float sample_edge_snapped_height(
	vec2 cur_leaf_origin,
	float cur_leaf_size,
	float leaf_quads,
	vec2 uv,
	vec4 nq_vec,
	vec2 cam_xz,
	float has_delta
) {
	if (uv.x < 0.0005 && nq_vec.x < leaf_quads - 0.5) {
		float nq = nq_vec.x;
		float t = uv.y * nq;
		float i0 = floor(t);
		float u0 = i0 / nq;
		float u1 = min(1.0, (i0 + 1.0) / nq);
		return mix(
			sample_world_height_plus_disp(cur_leaf_origin + vec2(0.0, u0) * cur_leaf_size, cam_xz, has_delta),
			sample_world_height_plus_disp(cur_leaf_origin + vec2(0.0, u1) * cur_leaf_size, cam_xz, has_delta),
			t - i0
		);
	}
	if (uv.x > 0.9995 && nq_vec.y < leaf_quads - 0.5) {
		float nq = nq_vec.y;
		float t = uv.y * nq;
		float i0 = floor(t);
		float u0 = i0 / nq;
		float u1 = min(1.0, (i0 + 1.0) / nq);
		return mix(
			sample_world_height_plus_disp(cur_leaf_origin + vec2(1.0, u0) * cur_leaf_size, cam_xz, has_delta),
			sample_world_height_plus_disp(cur_leaf_origin + vec2(1.0, u1) * cur_leaf_size, cam_xz, has_delta),
			t - i0
		);
	}
	if (uv.y < 0.0005 && nq_vec.z < leaf_quads - 0.5) {
		float nq = nq_vec.z;
		float t = uv.x * nq;
		float i0 = floor(t);
		float u0 = i0 / nq;
		float u1 = min(1.0, (i0 + 1.0) / nq);
		return mix(
			sample_world_height_plus_disp(cur_leaf_origin + vec2(u0, 0.0) * cur_leaf_size, cam_xz, has_delta),
			sample_world_height_plus_disp(cur_leaf_origin + vec2(u1, 0.0) * cur_leaf_size, cam_xz, has_delta),
			t - i0
		);
	}
	if (uv.y > 0.9995 && nq_vec.w < leaf_quads - 0.5) {
		float nq = nq_vec.w;
		float t = uv.x * nq;
		float i0 = floor(t);
		float u0 = i0 / nq;
		float u1 = min(1.0, (i0 + 1.0) / nq);
		return mix(
			sample_world_height_plus_disp(cur_leaf_origin + vec2(u0, 1.0) * cur_leaf_size, cam_xz, has_delta),
			sample_world_height_plus_disp(cur_leaf_origin + vec2(u1, 1.0) * cur_leaf_size, cam_xz, has_delta),
			t - i0
		);
	}
	return sample_world_height_plus_disp(cur_leaf_origin + uv * cur_leaf_size, cam_xz, has_delta);
}

// Reconstruct world-space normal from OpenGL tangent-space normal (nx, ny) sampled via BC5 RgtcRg
// Empirical convention verified against baked PolyHaven nor_gl: nx ~ -dh/du, ny ~ +dh/dv.
vec3 apply_xz_tangent_normal(vec3 wn, vec2 n_rg, float strength) {
	vec2 xy = (n_rg * 2.0 - 1.0) * strength;
	float z = sqrt(max(0.06, 1.0 - clamp(dot(xy, xy), 0.0, 0.94)));
	vec3 t = normalize(vec3(1.0, 0.0, 0.0) - wn * wn.x);
	vec3 b_neg_v = normalize(cross(wn, t)); // points along -Z on horizontal ground
	return normalize(t * xy.x + b_neg_v * xy.y + wn * z);
}

vec3 apply_side_tangent_normal(vec3 wn, vec2 n_rg, float strength) {
	vec2 xy = (n_rg * 2.0 - 1.0) * strength;
	float z = sqrt(max(0.06, 1.0 - clamp(dot(xy, xy), 0.0, 0.94)));
	vec3 b_raw = vec3(0.0, 1.0, 0.0) - wn * wn.y;
	float b_len2 = dot(b_raw, b_raw);
	if (b_len2 < 1e-6) {
		return apply_xz_tangent_normal(wn, n_rg, strength);
	}
	vec3 u_axis = (abs(wn.x) > abs(wn.z)) ? vec3(0.0, 0.0, 1.0) : vec3(1.0, 0.0, 0.0);
	vec3 t_raw = u_axis - wn * dot(u_axis, wn);
	float t_len2 = dot(t_raw, t_raw);
	vec3 t = (t_len2 > 1e-6) ? t_raw * inversesqrt(t_len2) : normalize(cross(b_raw, wn));
	vec3 b_up = b_raw * inversesqrt(b_len2);
	return normalize(t * xy.x + b_up * xy.y + wn * z);
}

vec2 rot2d_cs(vec2 p, float c, float s) {
	return vec2(c * p.x - s * p.y, s * p.x + c * p.y);
}

void get_pbr_octave_params(int k, out float out_scale, out float out_c, out float out_s, out vec2 out_off) {
	if (k <= 0) {
		out_scale = 1.0; out_c = 1.0; out_s = 0.0; out_off = vec2(0.0);
	} else if (k == 1) {
		out_scale = 2.0; out_c = 0.8746197; out_s = 0.4848096; out_off = vec2(0.37, 0.71);
	} else if (k == 2) {
		out_scale = 4.0; out_c = 0.7986355; out_s = -0.6018150; out_off = vec2(0.61, 0.29);
	} else if (k == 3) {
		out_scale = 8.0; out_c = 0.6018150; out_s = 0.7986355; out_off = vec2(0.19, 0.83);
	} else {
		out_scale = 16.0; out_c = 0.9205049; out_s = -0.3907311; out_off = vec2(0.73, 0.41);
	}
}

void sample_pbr_anti_tiled(
	int layer,
	vec2 uv_base,
	vec2 ddx_base,
	vec2 ddy_base,
	float cam_dist,
	bool is_side,
	bool allow_dist_scale,
	bool allow_dual_octave,
	bool sample_detail_maps,
	out vec3 out_alb,
	out vec2 out_n_rg,
	out vec4 out_ormh
) {
	float fl = float(layer);
	if (!allow_dist_scale) {
		out_alb = textureGrad(pbr_albedo_tex, vec3(uv_base, fl), ddx_base, ddy_base).rgb;
		out_n_rg = sample_detail_maps ? textureGrad(pbr_normal_tex, vec3(uv_base, fl), ddx_base, ddy_base).xy : vec2(0.5);
		out_ormh = sample_detail_maps ? textureGrad(pbr_ormh_tex, vec3(uv_base, fl), ddx_base, ddy_base) : vec4(1.0, 0.84, 0.40, 0.5);
		if (layer == 4 && terrain_quality_tier >= 0.5 && cam_dist < terrain_dual_max_dist) {
			float dual_fade = 1.0 - smoothstep(terrain_dual_max_dist * 0.65, terrain_dual_max_dist, cam_dist);
			const float C_A = 0.8;
			const float S_A = -0.6;
			vec2 uv2 = rot2d_cs(uv_base * 0.27, C_A, S_A) + vec2(0.37, 0.71);
			vec2 ddx2 = rot2d_cs(ddx_base * 0.27, C_A, S_A);
			vec2 ddy2 = rot2d_cs(ddy_base * 0.27, C_A, S_A);
			float bw = 0.18 * dual_fade;
			out_alb = mix(out_alb, textureGrad(pbr_albedo_tex, vec3(uv2, fl), ddx2, ddy2).rgb, bw);
			if (sample_detail_maps) {
				vec2 xy1 = out_n_rg * 2.0 - 1.0;
				vec2 xy2 = rot2d_cs(textureGrad(pbr_normal_tex, vec3(uv2, fl), ddx2, ddy2).xy * 2.0 - 1.0, C_A, S_A);
				out_n_rg = mix(xy1, xy2, bw * 0.60) * 0.5 + 0.5;
			}
		}
		return;
	}

	float dist_oct = clamp(log2(max(1.0, cam_dist / 26.0)), 0.0, 3.9999);
	float o_lo = floor(dist_oct);
	float o_hi = o_lo + 1.0;
	float o_frac = dist_oct - o_lo;

	vec2 w_uv = uv_base;
	if (is_side) {
		float dip_warp = (value_noise(uv_base * 0.14 + vec2(3.7, 9.1)) - 0.5) * 1.45
					   + (value_noise(uv_base * 0.045 + vec2(17.3, 5.2)) - 0.5) * 2.8;
		w_uv.y += dip_warp;
	}

	float s_lo; float c_lo; float sn_lo; vec2 off_lo;
	float s_hi; float c_hi; float sn_hi; vec2 off_hi;
	get_pbr_octave_params(int(o_lo + 0.5), s_lo, c_lo, sn_lo, off_lo);
	get_pbr_octave_params(int(o_hi + 0.5), s_hi, c_hi, sn_hi, off_hi);

	float t = smoothstep(0.0, 1.0, o_frac);
	float bw = t;
	if (!allow_dual_octave) {
		bw = smoothstep(0.35, 0.65, o_frac);
	} else if (terrain_quality_tier >= 0.5) {
		float n_mix = value_noise(uv_base * 0.09 + vec2(11.7, 23.3));
		bw = clamp(t + (n_mix - 0.5) * 0.55 * (4.0 * t * (1.0 - t)), 0.0, 1.0);
	}

	if (bw <= 0.001) {
		vec2 uv_a = rot2d_cs(w_uv / s_lo, c_lo, sn_lo) + off_lo;
		vec2 ddx_a = rot2d_cs(ddx_base / s_lo, c_lo, sn_lo);
		vec2 ddy_a = rot2d_cs(ddy_base / s_lo, c_lo, sn_lo);
		out_alb = textureGrad(pbr_albedo_tex, vec3(uv_a, fl), ddx_a, ddy_a).rgb;
		out_n_rg = sample_detail_maps ? (rot2d_cs(textureGrad(pbr_normal_tex, vec3(uv_a, fl), ddx_a, ddy_a).xy * 2.0 - 1.0, c_lo, sn_lo) * 0.5 + 0.5) : vec2(0.5);
		out_ormh = sample_detail_maps ? textureGrad(pbr_ormh_tex, vec3(uv_a, fl), ddx_a, ddy_a) : vec4(1.0, 0.84, 0.40, 0.5);
		return;
	}
	if (bw >= 0.999) {
		vec2 uv_b = rot2d_cs(w_uv / s_hi, c_hi, sn_hi) + off_hi;
		vec2 ddx_b = rot2d_cs(ddx_base / s_hi, c_hi, sn_hi);
		vec2 ddy_b = rot2d_cs(ddy_base / s_hi, c_hi, sn_hi);
		out_alb = textureGrad(pbr_albedo_tex, vec3(uv_b, fl), ddx_b, ddy_b).rgb;
		out_n_rg = sample_detail_maps ? (rot2d_cs(textureGrad(pbr_normal_tex, vec3(uv_b, fl), ddx_b, ddy_b).xy * 2.0 - 1.0, c_hi, sn_hi) * 0.5 + 0.5) : vec2(0.5);
		out_ormh = sample_detail_maps ? textureGrad(pbr_ormh_tex, vec3(uv_b, fl), ddx_b, ddy_b) : vec4(1.0, 0.84, 0.40, 0.5);
		return;
	}

	vec2 uv_a = rot2d_cs(w_uv / s_lo, c_lo, sn_lo) + off_lo;
	vec2 ddx_a = rot2d_cs(ddx_base / s_lo, c_lo, sn_lo);
	vec2 ddy_a = rot2d_cs(ddy_base / s_lo, c_lo, sn_lo);

	vec2 uv_b = rot2d_cs(w_uv / s_hi, c_hi, sn_hi) + off_hi;
	vec2 ddx_b = rot2d_cs(ddx_base / s_hi, c_hi, sn_hi);
	vec2 ddy_b = rot2d_cs(ddy_base / s_hi, c_hi, sn_hi);

	vec3 alb_a = textureGrad(pbr_albedo_tex, vec3(uv_a, fl), ddx_a, ddy_a).rgb;
	vec3 alb_b = textureGrad(pbr_albedo_tex, vec3(uv_b, fl), ddx_b, ddy_b).rgb;
	out_alb = mix(alb_a, alb_b, bw);
	if (sample_detail_maps) {
		vec2 n_a = rot2d_cs(textureGrad(pbr_normal_tex, vec3(uv_a, fl), ddx_a, ddy_a).xy * 2.0 - 1.0, c_lo, sn_lo);
		vec4 ormh_a = textureGrad(pbr_ormh_tex, vec3(uv_a, fl), ddx_a, ddy_a);
		vec2 n_b = rot2d_cs(textureGrad(pbr_normal_tex, vec3(uv_b, fl), ddx_b, ddy_b).xy * 2.0 - 1.0, c_hi, sn_hi);
		vec4 ormh_b = textureGrad(pbr_ormh_tex, vec3(uv_b, fl), ddx_b, ddy_b);
		out_n_rg = mix(n_a, n_b, bw) * 0.5 + 0.5;
		out_ormh = mix(ormh_a, ormh_b, bw);
	} else {
		out_n_rg = vec2(0.5);
		out_ormh = vec4(1.0, 0.84, 0.40, 0.5);
	}
}

void sample_pbr_layer_planar(
	int layer,
	vec2 uv_xz,
	vec2 ddx_xz,
	vec2 ddy_xz,
	float cam_dist,
	bool allow_dist_scale,
	bool allow_dual_octave,
	bool sample_detail_maps,
	out vec3 out_alb,
	out vec2 out_n_rg,
	out vec4 out_ormh
) {
	sample_pbr_anti_tiled(layer, uv_xz, ddx_xz, ddy_xz, cam_dist, false, allow_dist_scale, allow_dual_octave, sample_detail_maps, out_alb, out_n_rg, out_ormh);
}

void sample_pbr_layer_biplanar(
	int layer,
	vec2 uv_xz,
	vec2 ddx_xz,
	vec2 ddy_xz,
	vec2 uv_side,
	vec2 ddx_side,
	vec2 ddy_side,
	float side_w,
	float cam_dist,
	bool allow_dist_scale,
	bool allow_dual_octave,
	bool sample_detail_maps,
	vec3 wn,
	out vec3 out_alb,
	out vec3 out_wn,
	out vec4 out_ormh
) {
	// On steep vertical faces (>92% side), avoid redundant XZ planar taps completely
	if (side_w > 0.92) {
		vec2 s_n_rg;
		sample_pbr_anti_tiled(layer, uv_side, ddx_side, ddy_side, cam_dist, true, allow_dist_scale, allow_dual_octave, sample_detail_maps, out_alb, s_n_rg, out_ormh);
		out_wn = sample_detail_maps ? apply_side_tangent_normal(wn, s_n_rg, 1.0) : wn;
		return;
	}

	vec2 n_rg_top;
	sample_pbr_anti_tiled(layer, uv_xz, ddx_xz, ddy_xz, cam_dist, false, allow_dist_scale, allow_dual_octave, sample_detail_maps, out_alb, n_rg_top, out_ormh);
	vec3 wn_top = sample_detail_maps ? apply_xz_tangent_normal(wn, n_rg_top, 1.0) : wn;

	if (side_w > 0.20) {
		vec3 s_alb;
		vec2 s_n_rg;
		vec4 s_ormh;
		sample_pbr_anti_tiled(layer, uv_side, ddx_side, ddy_side, cam_dist, true, allow_dist_scale, allow_dual_octave, sample_detail_maps, s_alb, s_n_rg, s_ormh);
		vec3 wn_side = sample_detail_maps ? apply_side_tangent_normal(wn, s_n_rg, 1.0) : wn;
		out_alb = mix(out_alb, s_alb, side_w);
		out_ormh = mix(out_ormh, s_ormh, side_w);
		out_wn = sample_detail_maps ? normalize(mix(wn_top, wn_side, side_w)) : wn;
	} else {
		out_wn = wn_top;
	}
}

void vertex() {
	float cur_leaf_size;
	vec2 cur_leaf_origin;
	float leaf_quads;
	vec4 nq_vec;
	float morph_start;
	float morph_inv_range;
	float has_delta;

	if (use_instance_data > 0.5) {
		cur_leaf_size = length(MODEL_MATRIX[0].xz);
		cur_leaf_origin = MODEL_MATRIX[3].xz - vec2(0.5 * cur_leaf_size);
		morph_start = INSTANCE_CUSTOM.r;
		morph_inv_range = INSTANCE_CUSTOM.g;
		int code = int(INSTANCE_CUSTOM.b + 0.5);
		leaf_quads = max(1.0, INSTANCE_CUSTOM.a);
		nq_vec = vec4(
			resolve_edge_nq(leaf_quads, code & 15),
			resolve_edge_nq(leaf_quads, (code >> 4) & 15),
			resolve_edge_nq(leaf_quads, (code >> 8) & 15),
			resolve_edge_nq(leaf_quads, (code >> 12) & 15)
		);
		has_delta = 0.0;
	} else {
		cur_leaf_size = leaf_size;
		cur_leaf_origin = vec2(leaf_origin_x, leaf_origin_z);
		leaf_quads = tile_quads;
		nq_vec = neighbor_quads;
		morph_start = leaf_morph_start;
		morph_inv_range = leaf_morph_inv_range;
		has_delta = 1.0;
	}

	vec2 use_uv = UV;
	vec2 cam_xz = CAMERA_POSITION_WORLD.xz;
	if (morph_inv_range > 1e-6) {
		float interior_mask = step(0.001, UV.x) * step(UV.x, 0.999) * step(0.001, UV.y) * step(UV.y, 0.999);
		vec2 raw_xz = cur_leaf_origin + UV * cur_leaf_size;
		float cam_dist_xz = length(raw_xz - cam_xz);
		float morph_t = clamp((cam_dist_xz - morph_start) * morph_inv_range, 0.0, 1.0) * interior_mask;
		vec2 grid_idx = floor(UV * leaf_quads + 0.5);
		vec2 odd_mask = mod(grid_idx, 2.0);
		use_uv = (grid_idx - odd_mask * morph_t) / leaf_quads;
		VERTEX.x = use_uv.x - 0.5;
		VERTEX.z = use_uv.y - 0.5;
	}

	float h = sample_edge_snapped_height(cur_leaf_origin, cur_leaf_size, leaf_quads, use_uv, nq_vec, cam_xz, has_delta);
	VERTEX.y += h;
	float half_arena = map_size * 0.5;
	vec2 leaf_center = cur_leaf_origin + vec2(0.5 * cur_leaf_size);
	bool is_inner_sion = is_sion > 0.5 && max(abs(leaf_center.x), abs(leaf_center.y)) <= half_arena;
	// 2-tier cutout mask (ZERO fragment discard -> skybox void cracks are architecturally impossible):
	//   tier 160 (r > 0.45): depresses terrain -0.50 m beneath normal streets/aprons/buildings
	//   tier 255 (r > 0.85): depresses terrain -6.50 m beneath deep sunken underpasses (5-tap 1.0 m
	//   neighborhood inside cut_mask so no LOD vertex on a 160/255 transition can spike as a pillar).
	if (is_inner_sion && has_cutout_mask > 0.5) {
		vec2 v_xz = cur_leaf_origin + use_uv * cur_leaf_size;
		float v_bdist = length(max(abs(v_xz) - vec2(half_arena), vec2(0.0)));
		float v_cam_dist_xz = length(v_xz - cam_xz);
		if (v_bdist <= 0.001 && v_cam_dist_xz < cutout_max_dist_m) {
			vec2 cutout_uv = (v_xz + half_arena) / map_size;
			float c0 = textureLod(cutout_mask_tex, cutout_uv, 0.0).r;
			if (c0 > 0.45) {
				float u_step = 1.0 / max(1.0, map_size);
				float c_max = max(c0, max(
					max(textureLod(cutout_mask_tex, cutout_uv + vec2(u_step, 0.0), 0.0).r,
						textureLod(cutout_mask_tex, cutout_uv - vec2(u_step, 0.0), 0.0).r),
					max(textureLod(cutout_mask_tex, cutout_uv + vec2(0.0, u_step), 0.0).r,
						textureLod(cutout_mask_tex, cutout_uv - vec2(0.0, u_step), 0.0).r)));
				VERTEX.y -= (c_max > 0.85) ? 6.50 : 0.50;
			}
		}
	}
	float cliff_ledge_grad_y = 0.0;
	if (is_inner_sion && cur_leaf_size <= 192.5) {
		vec3 cliff_disp = sample_edge_snapped_cliff_disp(cur_leaf_origin, cur_leaf_size, leaf_quads, use_uv, nq_vec, cam_xz, has_delta, cliff_ledge_grad_y);
		VERTEX += vec3(cliff_disp.x / max(1.0, cur_leaf_size), cliff_disp.y, cliff_disp.z / max(1.0, cur_leaf_size));
	}
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	float macro_v = (is_inner_sion && cur_leaf_size <= 96.5) ? value_noise(v_world_pos.xz * 0.28) : 0.5;
	float delta_code = (has_delta > 0.5) ? ((cur_leaf_size > 96.5) ? 2.0 : 1.0) : 0.0;
	v_delta_macro = vec2(delta_code, macro_v);

	// Compute v_outer_normal strictly from DEM + delta_h (without micro displacement)
	v_outer_normal = vec3(0.0, 1.0, 0.0);
	v_desert_mesa_w = 0.0;
	if (is_sion > 0.5) {
		float v_bdist = length(max(abs(v_world_pos.xz) - vec2(half_arena), vec2(0.0)));
		if (has_outer_dem > 0.5 && (v_bdist > 0.0 || !is_inner_sion)) {
			float outer_step = max(16.0, outer_size / max(1.0, outer_dem_grid_res - 1.0));
			float hC_out = sample_sion_outer_dem(v_world_pos.xz);
			float hR_out = sample_sion_outer_dem(v_world_pos.xz + vec2(outer_step, 0.0));
			float hU_out = sample_sion_outer_dem(v_world_pos.xz + vec2(0.0, outer_step));
			vec3 n_out = normalize(vec3(hC_out - hR_out, outer_step, hC_out - hU_out));
			float nw = smoothstep(0.0, 32.0, v_bdist);
			if (nw < 0.999) {
				float inner_step = 1.0;
				float hC_in = sample_sion_inner_dem_fast(v_world_pos.xz);
				float hR_in = sample_sion_inner_dem_fast(v_world_pos.xz + vec2(inner_step, 0.0));
				float hU_in = sample_sion_inner_dem_fast(v_world_pos.xz + vec2(0.0, inner_step));
				vec3 n_in = normalize(vec3(hC_in - hR_in, inner_step, hC_in - hU_in));
				v_outer_normal = normalize(mix(n_in, n_out, nw));
			} else {
				v_outer_normal = n_out;
			}
		} else {
			float inner_step = (cur_leaf_size <= 96.5) ? 0.5 : 1.0;
			float max_idx = dem_grid_res - 1.0;
			vec2 dem_uv = ((clamp(v_world_pos.xz, vec2(-half_arena), vec2(half_arena)) + half_arena) / map_size * max_idx + 0.5) / dem_grid_res;
			float dem_step = (inner_step / map_size * max_idx) / dem_grid_res;
			float bC = textureLod(base_dem_tex, dem_uv, 0.0).r * dem_scale_span;
			float bR = textureLod(base_dem_tex, dem_uv + vec2(dem_step, 0.0), 0.0).r * dem_scale_span;
			float bU = textureLod(base_dem_tex, dem_uv + vec2(0.0, dem_step), 0.0).r * dem_scale_span;
			if (has_delta > 0.5 && cur_leaf_size <= 96.5) {
				float e_dist = half_arena - max(abs(v_world_pos.x), abs(v_world_pos.z));
				float taper = smoothstep(0.0, 8.0, e_dist);
				float dC = textureLod(delta_height_tex, to_baked_uv_world(v_world_pos.xz), 0.0).r * taper;
				float dR = textureLod(delta_height_tex, to_baked_uv_world(v_world_pos.xz + vec2(inner_step, 0.0)), 0.0).r * taper;
				float dU = textureLod(delta_height_tex, to_baked_uv_world(v_world_pos.xz + vec2(0.0, inner_step)), 0.0).r * taper;
				v_outer_normal = normalize(vec3((bC + dC) - (bR + dR), inner_step, (bC + dC) - (bU + dU)));
			} else {
				v_outer_normal = normalize(vec3(bC - bR, inner_step, bC - bU));
			}
			if (abs(cliff_ledge_grad_y) > 0.005) {
				vec3 up_tang = vec3(0.0, 1.0, 0.0) - v_outer_normal * v_outer_normal.y;
				v_outer_normal = normalize(v_outer_normal - up_tang * (cliff_ledge_grad_y * 0.34));
			}
		}
	} else {
		float v_bdist = length(max(abs(v_world_pos.xz) - vec2(half_arena), vec2(0.0)));
		if (v_bdist <= 0.001) {
			float world_step = (cur_leaf_size <= 96.5) ? 0.5 : 2.0;
			float hC = sample_world_height(v_world_pos.xz, has_delta);
			float hR = sample_world_height(v_world_pos.xz + vec2(world_step, 0.0), has_delta);
			float hU = sample_world_height(v_world_pos.xz + vec2(0.0, world_step), has_delta);
			v_outer_normal = normalize(vec3(hC - hR, world_step, hC - hU));
		} else {
			float v_cam_dist = length(v_world_pos.xz - cam_xz);
			float d_step = clamp(v_cam_dist * 0.008, 2.0, 16.0);
			float nw = smoothstep(0.0, 48.0, v_bdist);
			float hL; float hR; float hD; float hU;
			float unused_mw;
			eval_desert_outer(v_world_pos.xz, hL, v_desert_mesa_w);
			eval_desert_outer(v_world_pos.xz - vec2(d_step, 0.0), hL, unused_mw);
			eval_desert_outer(v_world_pos.xz + vec2(d_step, 0.0), hR, unused_mw);
			eval_desert_outer(v_world_pos.xz - vec2(0.0, d_step), hD, unused_mw);
			eval_desert_outer(v_world_pos.xz + vec2(0.0, d_step), hU, unused_mw);
			float wL = smoothstep(0.0, 96.0, length(max(abs(v_world_pos.xz - vec2(d_step, 0.0)) - vec2(half_arena), vec2(0.0))));
			float wR = smoothstep(0.0, 96.0, length(max(abs(v_world_pos.xz + vec2(d_step, 0.0)) - vec2(half_arena), vec2(0.0))));
			float wD = smoothstep(0.0, 96.0, length(max(abs(v_world_pos.xz - vec2(0.0, d_step)) - vec2(half_arena), vec2(0.0))));
			float wU = smoothstep(0.0, 96.0, length(max(abs(v_world_pos.xz + vec2(0.0, d_step)) - vec2(half_arena), vec2(0.0))));
			float bL = sample_desert_edge_dem(v_world_pos.xz - vec2(d_step, 0.0));
			float bR = sample_desert_edge_dem(v_world_pos.xz + vec2(d_step, 0.0));
			float bD = sample_desert_edge_dem(v_world_pos.xz - vec2(0.0, d_step));
			float bU = sample_desert_edge_dem(v_world_pos.xz + vec2(0.0, d_step));
			vec3 n_out = normalize(vec3(mix(bL, hL, wL) - mix(bR, hR, wR), 2.0 * d_step, mix(bD, hD, wD) - mix(bU, hU, wU)));
			if (nw < 0.999) {
				float e_step = 6.0;
				vec2 edge_p = clamp(v_world_pos.xz, vec2(-half_arena + e_step), vec2(half_arena - e_step));
				float eL = sample_desert_edge_dem(edge_p - vec2(e_step, 0.0));
				float eR = sample_desert_edge_dem(edge_p + vec2(e_step, 0.0));
				float eD = sample_desert_edge_dem(edge_p - vec2(0.0, e_step));
				float eU = sample_desert_edge_dem(edge_p + vec2(0.0, e_step));
				vec3 n_in = normalize(vec3(eL - eR, 2.0 * e_step, eD - eU));
				v_outer_normal = normalize(mix(n_in, n_out, nw));
			} else {
				v_outer_normal = n_out;
			}
		}
	}
}

void fragment() {
	float delta_code = v_delta_macro.x;
	float has_delta = step(0.5, delta_code);
	float macro_n = v_delta_macro.y;
	vec3 wp = v_world_pos;

	// Pre-branch screen-space derivatives for divergence-free textureGrad sampling
	vec2 dpx_xz = dFdx(wp.xz);
	vec2 dpy_xz = dFdy(wp.xz);
	vec2 wp_side_zy = vec2(wp.z, -wp.y);
	vec2 dpx_zy = dFdx(wp_side_zy);
	vec2 dpy_zy = dFdy(wp_side_zy);
	vec2 wp_side_xy = vec2(wp.x, -wp.y);
	vec2 dpx_xy = dFdx(wp_side_xy);
	vec2 dpy_xy = dFdy(wp_side_xy);
	vec3 geom_cross = cross(dFdx(wp), dFdy(wp));
	float geom_len2 = dot(geom_cross, geom_cross);
	float geom_inv_len = (geom_len2 > 1e-12) ? inversesqrt(geom_len2) : 0.0;
	float geom_ny = (geom_len2 > 1e-12) ? abs(geom_cross.y) * geom_inv_len : 1.0;
	vec2 geom_abs_xz = (geom_len2 > 1e-12) ? abs(geom_cross.xz) * geom_inv_len : vec2(0.0);
	float px_m_xz = max(length(dpx_xz), length(dpy_xz));
	float px_m_y = max(abs(dpx_zy.y), abs(dpy_zy.y));

	float half_arena = map_size * 0.5;
	float border_dist = length(max(abs(wp.xz) - vec2(half_arena), vec2(0.0)));

	// 2-tier urban cutout mask: terrain is depressed in vertex() (-0.50 m for tier 160, -6.50 m for tier 255)
	// with ZERO fragment discard, darkened here so any sub-millimeter seam shows shadow instead of skybox.
	vec3 cam_d = CAMERA_POSITION_WORLD - wp;
	float cam_dist_xz = length(cam_d.xz);
	float cut_depress = 0.0;
	if (is_sion > 0.5 && has_cutout_mask > 0.5 && border_dist <= 0.001 && cam_dist_xz < cutout_max_dist_m) {
		vec2 cutout_uv = (wp.xz + half_arena) / map_size;
		if (textureLod(cutout_mask_tex, cutout_uv, 0.0).r > 0.45) {
			cut_depress = 1.0;
		}
	}

	float dist2 = dot(cam_d, cam_d);
	float cam_dist = sqrt(dist2);
	vec3 view_dir = cam_d / max(1e-4, cam_dist);

	vec2 baked_uv = has_delta > 0.5 ? to_baked_uv_world(wp.xz) : vec2(0.5);
	vec4 mat = has_delta > 0.5 ? textureLod(delta_height_tex, baked_uv, 0.0) : vec4(0.0, 0.88, 0.0, 0.0);
	float scorch = clamp(mat.b, 0.0, 1.0);
	float delta_mask = clamp(mat.a, 0.0, 1.0);
	float crater_rel_dh = (is_sion > 0.5)
		? mat.r
		: (has_delta > 0.5 ? (mat.r - eval_desert_base_height(wp.xz, desert_seed_offset)) : 0.0);
	float crater_w = 1.0 - smoothstep(-0.40, -0.10, crater_rel_dh);
	if (is_sion <= 0.5) {
		crater_w *= smoothstep(0.08, 0.30, scorch);
	}
	vec4 delta_alb_rgba = (has_delta > 0.5 && (delta_mask > 0.002 || is_sion <= 0.5))
		? textureLod(delta_albedo_tex, baked_uv, 0.0)
		: vec4(0.434, 0.214, 0.078, 1.0);
	vec3 delta_alb = delta_alb_rgba.rgb;
	float desert_outcrop_rock = (is_sion <= 0.5 && has_delta > 0.5) ? clamp(1.0 - delta_alb_rgba.a, 0.0, 1.0) : 0.0;

	// Base macro world-space normal
	vec3 world_normal;
	if (is_sion > 0.5) {
		world_normal = normalize(v_outer_normal);
		if (delta_code > 1.5 && abs(mat.r) > 0.005 && border_dist <= 0.001 && dist2 < 22500.0) {
			float world_step = 0.5;
			float dC = mat.r;
			float dR = textureLod(delta_height_tex, to_baked_uv_world(wp.xz + vec2(world_step, 0.0)), 0.0).r;
			float dU = textureLod(delta_height_tex, to_baked_uv_world(wp.xz + vec2(0.0, world_step)), 0.0).r;
			vec3 d_grad = vec3((dR - dC) / world_step, 0.0, (dU - dC) / world_step);
			world_normal = normalize(world_normal - (d_grad - world_normal * dot(world_normal, d_grad)));
		}
	} else {
		world_normal = normalize(v_outer_normal);
		if (has_delta > 0.5 && abs(mat.r) > 0.005 && border_dist <= 0.001 && dist2 < 22500.0) {
			float world_step = 0.5;
			float hC = sample_world_height(wp.xz, has_delta);
			float hR = sample_world_height(wp.xz + vec2(world_step, 0.0), has_delta);
			float hU = sample_world_height(wp.xz + vec2(0.0, world_step), has_delta);
			world_normal = normalize(vec3(hC - hR, world_step, hC - hU));
		}
	}

	vec3 base_macro_wn = world_normal;
	bool tier_high = terrain_quality_tier >= 0.5;

	vec3 view_normal;
	vec3 alb;
	float rough = clamp(mat.g, 0.35, 1.0);
	float spec = 0.40;
	float metal = 0.02;
	float pbr_ao = 1.0;
	float leadr_ao = 1.0;
	float pbr_h_out = 0.5;
	float veg_canopy_w = 0.0;
	float dense_forest_out = 0.0;
	float rock_ao_boost = 0.0;
	vec3 emissive_add = vec3(0.0);
	float water_mask = 0.0;

	if (is_sion > 0.5) {
		vec3 inner_alb = vec3(0.0);
		vec3 inner_wn = world_normal;
		float inner_rough = 0.85;
		float inner_spec = 0.40;
		float inner_metal = 0.02;
		float inner_water = 0.0;
		float inner_ao = 1.0;
		float inner_leadr_ao = 1.0;
		float inner_veg_canopy = 0.0;
		float inner_dense_forest = 0.0;
		float inner_rock_w = 0.0;
		float water_w = 0.0;

		float signed_border = max(abs(v_world_pos.x), abs(v_world_pos.z)) - half_arena;
		float border_warp = (fbm3(v_world_pos.xz * 0.0038 + vec2(9.1, 4.3)) - 0.5) * 190.0;
		float warped_border = signed_border + border_warp;

		if (warped_border < 220.0 || has_outer_dem <= 0.5) {
			vec2 clamped_xz = clamp(wp.xz, vec2(-half_arena), vec2(half_arena));
			vec2 world_uv = (clamped_xz + half_arena) / map_size;
			vec3 base_col = texture(base_surface_tex, world_uv).rgb;
			vec4 cls = texture(base_mask_tex, world_uv);
			vec4 veg_d = texture(veg_density_tex, world_uv);

			// Kill baked horizontal green zebra contour stripes in terrain_surface.png on Clavau north-bank vineyards
			// without touching assets/maps/sion/* or roads/plazas/buildings/rock.
			float inner_slope = clamp(1.0 - world_normal.y, 0.0, 1.0);
			float inner_vine_mask = smoothstep(-180.0, -340.0, wp.z)
				* smoothstep(0.14, 0.38, cls.g)
				* (1.0 - smoothstep(0.30, 0.50, cls.r))
				* (1.0 - smoothstep(0.22, 0.36, cls.b))
				* (1.0 - smoothstep(0.08, 0.22, cls.a))
				* smoothstep(0.03, 0.12, inner_slope)
				* (1.0 - smoothstep(0.56, 0.76, inner_slope))
				* (1.0 - smoothstep(0.02, 0.10, delta_mask));
			if (inner_vine_mask > 0.01) {
				float v_mac = value_noise(wp.xz * 0.0055 + vec2(3.1, 7.7));
				float v_mid = value_noise(wp.xz * 0.019 + vec2(11.4, 2.9));
				float v_mic = value_noise(wp.xz * 0.052 + vec2(5.3, 19.1));
				vec2 v_rot = vec2(wp.x * 0.92 + wp.z * 0.39, -wp.x * 0.39 + wp.z * 0.92);
				vec2 p_cell = floor((v_rot + vec2((v_mac - 0.5) * 44.0, (v_mid - 0.5) * 38.0)) / 88.0);
				float p_id = hash21(p_cell);
				float p_space = mix(6.5, 10.5, fract(p_id * 3.7));
				float p_coord = wp.y + (v_mac - 0.5) * 7.5 + (v_mid - 0.5) * 2.5 + v_rot.x * (p_id - 0.5) * 0.10;
				float p_phase = fract(p_coord / p_space);
				float p_fw = max(px_m_y, px_m_xz * 0.14) / max(1.0, p_space);
				float p_aa = clamp(p_fw * 1.35, 0.04, 0.42);
				float p_aa_keep = 1.0 - smoothstep(0.30, 0.72, p_fw);
				float p_wall = smoothstep(0.78 - p_aa, 0.86, p_phase) * (1.0 - smoothstep(0.89, 0.95 + p_aa, p_phase)) * p_aa_keep;
				float p_shd = smoothstep(0.70 - p_aa, 0.78, p_phase) * (1.0 - smoothstep(0.78, 0.84 + p_aa, p_phase)) * p_aa_keep;
				float p_break = smoothstep(0.30, 0.72, value_noise(v_rot * 0.022 + p_id * 11.3));
				float v_det_fade = 1.0 - smoothstep(1100.0, 1900.0, cam_dist);

				vec3 v_olive = mix(vec3(0.088, 0.118, 0.048), vec3(0.128, 0.136, 0.056), v_mic);
				vec3 v_emerald = mix(vec3(0.074, 0.124, 0.044), vec3(0.114, 0.148, 0.052), v_mid);
				vec3 v_russet = mix(vec3(0.172, 0.114, 0.064), vec3(0.140, 0.118, 0.062), v_mic);
				vec3 v_parcel = mix(mix(v_olive, v_emerald, smoothstep(0.22, 0.78, p_id)), v_russet, smoothstep(0.40, 0.84, fract(p_id * 7.3) * 0.65 + v_mac * 0.35));
				vec3 v_coh = mix(v_olive, v_russet, smoothstep(0.34, 0.78, v_mac * 0.65 + v_mid * 0.35));
				vec3 v_stone = vec3(0.26, 0.245, 0.215) * mix(0.88, 1.10, v_mic);
				vec3 v_det = mix(v_parcel, v_stone, p_wall * p_break * 0.30) * (1.0 - p_shd * p_break * 0.15);
				vec3 v_final = mix(v_coh, v_det, v_det_fade);
				base_col = mix(base_col, v_final, inner_vine_mask);
			}

			float bed_flat = smoothstep(0.84, 0.94, world_normal.y);
			water_w = smoothstep(0.28, 0.68, cls.a) * bed_flat;
			float urban_flat_slope = smoothstep(0.58, 0.82, min(max(0.0, world_normal.y), geom_ny));
			float is_paver = 0.0;
			float is_asphalt = 0.0;
			if (cls.b >= 0.30 && urban_flat_slope > 0.005) {
				is_asphalt = smoothstep(0.68, 0.78, cls.b) * urban_flat_slope;
				if (cls.b < 0.72 && cls.g < 0.15) {
					is_paver = clamp(
						smoothstep(0.28, 0.36, cls.b) *
						(1.0 - smoothstep(0.68, 0.76, cls.b)) *
						(1.0 - smoothstep(0.10, 0.18, cls.g)),
						0.0,
						1.0
					) * urban_flat_slope;
				}
			}

			// Inner LEADR slope-moment evaluation (Track C RDLD v1 LiDAR or DEM fallback)
			// Live combat scars (delta_mask > 0.08) retain full normal & roughness authority over static LEADR.
			float inner_slope_var = 0.0;
			if (has_leadr > 0.5 && border_dist <= 140.0) {
				vec2 m1 = texture(leadr_m1_tex, world_uv).xy;
				vec4 m2 = texture(leadr_m2_tex, world_uv);
				float valid_g = clamp(m2.w, 0.0, 1.0);
				if (valid_g > 0.02) {
					vec3 n_leadr = normalize(vec3(-m1.x, 1.0, -m1.y));
					float vx = max(0.0, m2.x - m1.x * m1.x);
					float vy = max(0.0, m2.y - m1.y * m1.y);
					float scar_keep = 1.0 - smoothstep(0.06, 0.16, delta_mask);
					float urban_flat = clamp(max(is_asphalt, is_paver), 0.0, 1.0);
					float leadr_urban_keep = 1.0 - urban_flat * 0.90;
					inner_slope_var = (vx + vy) * valid_g * scar_keep * leadr_urban_keep;
					float leadr_n_w = valid_g * scar_keep * (1.0 - water_w) * leadr_urban_keep
						* smoothstep(18.0, 75.0, cam_dist);
					inner_wn = normalize(mix(inner_wn, n_leadr, leadr_n_w * 0.85));
					inner_leadr_ao = 1.0 / (1.0 + 0.72 * sqrt(inner_slope_var) * (1.0 - water_w));
				}
			}

			// True slope normal y combining smoothed vertex/LEADR normal with geometric triangle slope
			// so vertical cliff triangles spanning flatter shelf vertices never project top-down XZ.
			float steep_ny = min(max(0.0, inner_wn.y), geom_ny);

			// Compute 4 active biome weights: x=cliff(0), y=turf(1), z=scree/rubble(2), w=urban(3/4)/shingle(5)
			float w_rock = clamp(
				max(cls.r, smoothstep(0.20, 0.44, 1.0 - steep_ny) * (1.0 - is_paver - is_asphalt)),
				0.0,
				1.0
			);
			float w_rubble = clamp(delta_mask * (1.0 - crater_w * 0.35), 0.0, 1.0);
			// Broaden river-shingle coverage onto damp shoreline banks (not just strictly flat bed pixels)
			float bank_shingle_slope = smoothstep(0.60, 0.86, world_normal.y);
			float w_shingle = clamp(smoothstep(0.05, 0.40, cls.a), 0.0, 1.0) * bank_shingle_slope;
			float w_urban = clamp(max(is_asphalt, is_paver), 0.0, 1.0);
			float w_slot3 = max(w_urban, w_shingle);
			int layer3 = (w_urban >= w_shingle) ? ((is_asphalt >= is_paver) ? 4 : 3) : 5;
			float w_turf = clamp(cls.g * (1.0 - w_rock * 0.85) * (1.0 - w_rubble * 0.85) * (1.0 - w_urban * 0.85), 0.0, 1.0);

			vec4 w4 = vec4(w_rock, w_turf, w_rubble, w_slot3);
			float w_sum = w4.x + w4.y + w4.z + w4.w;
			if (w_sum < 0.005) {
				// Fallback to turf/cliff neutral mix on unmasked apron pixels
				w4 = vec4(0.35, 0.65, 0.0, 0.0);
			} else {
				w4 /= w_sum;
			}

			// Close-up Parallax Occlusion Mapping (High=4 steps <14m, Ultra=10 steps <22m) on high-relief surfaces
			vec2 pom_uv_offset_m = vec2(0.0);
			float pom_max_dist = (terrain_quality_tier > 1.5) ? 22.0 : 14.0;
			float pom_surf_w = w4.x + w4.z + ((layer3 == 3 || layer3 == 5) ? w4.w * 0.8 : 0.0);
			if (terrain_pom_steps > 0.5 && cam_dist < pom_max_dist && pom_surf_w > 0.35 && water_w < 0.5 && border_dist <= 0.0) {
				float pom_fade = (1.0 - smoothstep(pom_max_dist * 0.55, pom_max_dist, cam_dist)) * clamp(pom_surf_w, 0.0, 1.0);
				int pom_layer = (w4.z > w4.x && w4.z > 0.25) ? 2 : ((w4.x >= 0.25) ? 0 : layer3);
				float pom_scale = max(0.5, pbr_layer_scales[pom_layer]);
				vec3 t_pom = normalize(vec3(1.0, 0.0, 0.0) - inner_wn * inner_wn.x);
				vec3 b_pom = normalize(cross(t_pom, inner_wn)); // +Z aligned
				float v_dot_n = max(0.32, dot(view_dir, inner_wn));
				vec2 ray_m = vec2(dot(view_dir, t_pom), dot(view_dir, b_pom)) / v_dot_n * (0.032 * pom_fade);
				int steps = int(clamp(terrain_pom_steps, 1.0, 10.0));
				float step_h = 1.0 / float(steps);
				vec2 step_uv = (ray_m / pom_scale) * step_h;
				vec2 cur_uv = wp.xz / pom_scale;
				float cur_layer_h = 1.0;
				float sampled_h = textureLod(pbr_ormh_tex, vec3(cur_uv, float(pom_layer)), 0.0).a;
				float prev_h = sampled_h;
				for (int s = 0; s < 10; s++) {
					if (s >= steps || cur_layer_h <= sampled_h) {
						break;
					}
					prev_h = sampled_h;
					cur_uv -= step_uv;
					cur_layer_h -= step_h;
					sampled_h = textureLod(pbr_ormh_tex, vec3(cur_uv, float(pom_layer)), 0.0).a;
				}
				float after_d = sampled_h - cur_layer_h;
				float before_d = prev_h - (cur_layer_h + step_h);
				float interp_w = clamp(after_d / max(1e-4, after_d - before_d), 0.0, 1.0);
				vec2 final_uv = cur_uv + step_uv * interp_w;
				pom_uv_offset_m = (final_uv * pom_scale) - wp.xz;
			}

			vec2 sample_xz = wp.xz + pom_uv_offset_m;
			vec2 wall_abs_xz = mix(geom_abs_xz, abs(inner_wn.xz), smoothstep(0.05, 0.25, length(inner_wn.xz)));
			bool use_zy_side = wall_abs_xz.x > wall_abs_xz.y;
			vec2 side_pos = use_zy_side ? wp_side_zy : wp_side_xy;
			vec2 dpx_s = use_zy_side ? dpx_zy : dpx_xy;
			vec2 dpy_s = use_zy_side ? dpy_zy : dpy_xy;
			// Biplanar steep-wall projection active on ALL tiers (including Medium) so Valere & Tourbillon crags never stretch
			float side_w = (steep_ny < 0.80) ? smoothstep(0.80, 0.45, steep_ny) : 0.0;

			vec4 active_mask = step(vec4(0.12), w4);
			vec4 w4_pruned = w4 * active_mask;
			w4 = w4_pruned / max(1e-5, w4_pruned.x + w4_pruned.y + w4_pruned.z + w4_pruned.w);
			bool steep_cliff = (w4.x > 0.15 && side_w > 0.15);
			// Sample active layers: prune < 0.12; extend steep cliff rock biplanar PBR out to 2000m on all tiers
			// so Valere & Tourbillon crags never fall back to top-down XZ orthophoto anywhere in Sion.
			float pbr_max_dist = steep_cliff ? 2000.0 : ((terrain_quality_tier >= 1.5) ? 600.0 : ((w4.x > 0.22) ? 480.0 : ((terrain_quality_tier >= 0.5) ? 320.0 : 220.0)));
			float w_dom = max(max(w4.x, w4.y), max(w4.z, w4.w));
			bool dual_eligible = (terrain_quality_tier >= 1.5) || (terrain_quality_tier >= 0.5 && cam_dist < 85.0);
			bool detail_eligible = (terrain_quality_tier >= 1.5) || (terrain_quality_tier >= 0.5 && cam_dist < 160.0) || (cam_dist < 90.0);

			// Wind-advected inner meadow turf (< 120m, border_dist <= 0): ripples ground micro-detail coherently with 3D grass blades
			vec2 turf_sample_xz = sample_xz;
			vec2 turf_wind_dir = vec2(0.84, 0.54);
			float turf_gust_wave = 0.5;
			float turf_wind_fade = 0.0;
			if (border_dist <= 0.001 && cam_dist < 120.0 && w4.y > 0.12 && w_urban < 0.35 && water_w < 0.35) {
				float wlen = length(rtd_weather_wind.xz);
				if (wlen > 0.05) {
					turf_wind_dir = rtd_weather_wind.xz / wlen;
				}
				float wind_spd = clamp(rtd_weather_wind.w, 0.8, 16.0);
				float gust_phase = dot(wp.xz, turf_wind_dir) * 0.34 - TIME * (0.95 + wind_spd * 0.28);
				float cross_n = value_noise(wp.xz * 0.075 - turf_wind_dir * (TIME * 0.35));
				turf_gust_wave = sin(gust_phase + cross_n * 3.2) * 0.5 + 0.5;
				turf_wind_fade = (1.0 - smoothstep(72.0, 120.0, cam_dist)) * w4.y * (1.0 - w_urban) * (1.0 - water_w);
				turf_sample_xz += turf_wind_dir * ((turf_gust_wave - 0.5) * (0.048 + 0.012 * wind_spd) * turf_wind_fade);
			}

			vec4 hb = w4;
			vec4 pbr_ormh = vec4(1.0, 0.84, 0.40, 0.5);
			if (cam_dist <= pbr_max_dist) {
				vec3 alb0 = pbr_layer_means[0]; vec3 wn0 = inner_wn; vec4 ormh0 = vec4(1.0, 0.84, 0.42, 0.5);
				vec3 alb1 = pbr_layer_means[1]; vec3 wn1 = inner_wn; vec4 ormh1 = vec4(1.0, 0.84, 0.34, 0.5);
				vec3 alb2 = pbr_layer_means[2]; vec3 wn2 = inner_wn; vec4 ormh2 = vec4(1.0, 0.85, 0.40, 0.5);
				vec3 alb3 = pbr_layer_means[layer3]; vec3 wn3 = inner_wn; vec4 ormh3 = vec4(1.0, 0.76, 0.46, 0.5);

				bool secondary_pbr = (terrain_quality_tier >= 1.5) || (cam_dist < 180.0);
				if (w4.x > 0.12 && (secondary_pbr || w4.x >= w_dom - 1e-4 || steep_cliff)) {
					float sc = max(0.5, pbr_layer_scales[0]);
					bool is_primary = w4.x >= w_dom - 1e-4;
					bool det = (terrain_quality_tier >= 1.5) || (steep_cliff ? (cam_dist < 1400.0) : (cam_dist < 420.0)) || (detail_eligible && (is_primary || w4.x >= 0.25));
					sample_pbr_layer_biplanar(0, sample_xz / sc, dpx_xz / sc, dpy_xz / sc, side_pos / sc, dpx_s / sc, dpy_s / sc, side_w, cam_dist, true, dual_eligible && is_primary, det, inner_wn, alb0, wn0, ormh0);
					// Boost steep Valais limestone crag normal relief (1.28x)
					if (det) {
						vec3 n_delta = wn0 - inner_wn;
						wn0 = normalize(inner_wn + n_delta * mix(1.05, 1.32, side_w));
					}
				}
				if (w4.y > 0.12 && (secondary_pbr || w4.y >= w_dom - 1e-4)) {
					float sc = max(0.5, pbr_layer_scales[1]);
					vec2 n_rg;
					bool is_primary = w4.y >= w_dom - 1e-4;
					bool det = (terrain_quality_tier >= 1.5) || (detail_eligible && (is_primary || w4.y >= 0.25));
					sample_pbr_layer_planar(1, turf_sample_xz / sc, dpx_xz / sc, dpy_xz / sc, cam_dist, true, dual_eligible && is_primary, det, alb1, n_rg, ormh1);
					wn1 = det ? apply_xz_tangent_normal(inner_wn, n_rg, 0.95) : inner_wn;
					if (turf_wind_fade > 0.005) {
						wn1 = normalize(wn1 + vec3(turf_wind_dir.x, 0.0, turf_wind_dir.y) * ((turf_gust_wave - 0.5) * 0.14 * turf_wind_fade));
						alb1 *= mix(1.0, mix(0.94, 1.07, turf_gust_wave), turf_wind_fade * 0.55);
					}
				}
				if (w4.z > 0.12 && (secondary_pbr || w4.z >= w_dom - 1e-4)) {
					float sc = max(0.5, pbr_layer_scales[2]);
					bool is_primary = w4.z >= w_dom - 1e-4;
					bool det = (terrain_quality_tier >= 1.5) || (detail_eligible && (is_primary || w4.z >= 0.25));
					sample_pbr_layer_biplanar(2, sample_xz / sc, dpx_xz / sc, dpy_xz / sc, side_pos / sc, dpx_s / sc, dpy_s / sc, side_w * 0.85, cam_dist, true, dual_eligible && is_primary, det, inner_wn, alb2, wn2, ormh2);
				}
				if (w4.w > 0.12 && (secondary_pbr || w4.w >= w_dom - 1e-4)) {
					float sc = max(0.5, pbr_layer_scales[layer3]);
					vec2 n_rg;
					bool is_primary = w4.w >= w_dom - 1e-4;
					bool det = (terrain_quality_tier >= 1.5) || (detail_eligible && (is_primary || w4.w >= 0.25));
					sample_pbr_layer_planar(layer3, sample_xz / sc, dpx_xz / sc, dpy_xz / sc, cam_dist, layer3 == 5, dual_eligible && is_primary, det, alb3, n_rg, ormh3);
					float n3_strength = (layer3 == 5) ? 1.42 : ((layer3 == 4) ? 0.75 : 1.0);
					wn3 = det ? apply_xz_tangent_normal(inner_wn, n_rg, n3_strength) : inner_wn;
				}

				// MaskyMix multi-lever height-contrast + directional-slope blend (GameCult MaskyMixPro)
				float cliff_rock_present = smoothstep(0.15, 0.50, w4.x);
				float dip_y = wp.y + wp.x * 0.11 - wp.z * 0.08;
				float strata_warp = value_noise(wp.xz * 0.055 + vec2(3.1, 7.4)) * 3.4;
				float strata_wave = sin(dip_y * 0.92 + strata_warp) * 0.62 + sin(dip_y * 2.30 + value_noise(wp.xz * 0.16 + vec2(11.2, 4.9)) * 2.6) * 0.38;
				float strata_h = clamp(0.5 + 0.42 * strata_wave, 0.0, 1.0);
				// Upward-facing ledges collect moss/turf; steep faces expose fractured Valais limestone
				float ledge_moss_bias = smoothstep(0.45, 0.78, inner_wn.y) * 0.26 * cliff_rock_present;
				float steep_rock_bias = smoothstep(0.68, 0.38, steep_ny) * 0.30 * cliff_rock_present;

				float hb_depth = mix(0.20, 0.13, cliff_rock_present);
				vec4 h4 = vec4(
					clamp(ormh0.a * 0.68 + strata_h * 0.32 + steep_rock_bias, 0.0, 1.25),
					clamp(ormh1.a + ledge_moss_bias, 0.0, 1.20),
					clamp(ormh2.a * 0.75 + (1.0 - strata_h) * 0.25, 0.0, 1.0),
					ormh3.a
				);
				vec4 h_score = w4 + h4 * active_mask * 0.68;
				float h_max = max(max(h_score.x, h_score.y), max(h_score.z, h_score.w)) - hb_depth;
				hb = max(h_score - vec4(h_max), vec4(0.0)) * w4 * active_mask;
				hb /= max(1e-5, hb.x + hb.y + hb.z + hb.w);

				vec3 pbr_alb = alb0 * hb.x + alb1 * hb.y + alb2 * hb.z + alb3 * hb.w;
				vec3 pbr_mean = pbr_layer_means[0] * hb.x + pbr_layer_means[1] * hb.y + pbr_layer_means[2] * hb.z + pbr_layer_means[layer3] * hb.w;
				pbr_ormh = ormh0 * hb.x + ormh1 * hb.y + ormh2 * hb.z + ormh3 * hb.w;
				vec3 pbr_wn = normalize(wn0 * hb.x + wn1 * hb.y + wn2 * hb.z + wn3 * hb.w);

				// Keep steep Valere/Tourbillon cliff rock normals crisp out to 1400m; fade flat turf into LEADR by 240m
				float flat_n_fade = 1.0 - smoothstep(95.0, 240.0, cam_dist);
				float cliff_n_fade = 1.0 - smoothstep(700.0, 1400.0, cam_dist);
				float pbr_n_fade = mix(flat_n_fade, cliff_n_fade, clamp(hb.x * (0.45 + 0.55 * side_w), 0.0, 1.0));
				inner_wn = normalize(mix(inner_wn, pbr_wn, clamp(pbr_n_fade, 0.22, 1.0)));

				// Macro aerial base_surface_tex preservation using luminance-anchored detail ratio
				float pbr_lum = dot(pbr_alb, vec3(0.2126, 0.7152, 0.0722));
				float mean_lum = max(0.035, dot(pbr_mean, vec3(0.2126, 0.7152, 0.0722)));
				float lum_ratio = clamp(pbr_lum / mean_lum, 0.38, 1.88);
				vec3 rgb_ratio = clamp(pbr_alb / max(pbr_mean, vec3(0.065)), vec3(0.68), vec3(1.42));
				vec3 detail_ratio = mix(vec3(lum_ratio), rgb_ratio, 0.26);
				float urban_direct = (layer3 == 5) ? mix(0.86, 0.52, smoothstep(85.0, 260.0, cam_dist)) : 0.22;
				float far_ortho_keep = (layer3 == 5)
					? mix(1.0, 0.68, smoothstep(95.0, 320.0, cam_dist))
					: mix(1.0, 0.38, smoothstep(95.0, 360.0, cam_dist));
				float steep_rock_keep = clamp(hb.x * smoothstep(0.12, 0.55, side_w), 0.0, 1.0);
				far_ortho_keep = mix(far_ortho_keep, 1.0, steep_rock_keep);
				float rock_direct_boost = mix(0.76, 0.96, side_w);
				float direct_pbr_w = clamp((hb.x * rock_direct_boost + hb.y * mix(0.34, 0.86, steep_rock_keep) + hb.z * mix(0.68, 0.88, steep_rock_keep) + hb.w * urban_direct) * far_ortho_keep, 0.0, mix(0.92, 0.97, steep_rock_keep));
				// Prevent water-mask bleed in aerial orthophoto from painting steep canal retaining walls blue
				float wall_bleed = (1.0 - bed_flat) * smoothstep(0.08, 0.35, cls.a) * hb.x;
				direct_pbr_w = mix(direct_pbr_w, 0.94, wall_bleed);
				inner_alb = mix(base_col * detail_ratio, pbr_alb, direct_pbr_w);

				// Valere & Tourbillon stratified cliff shading: bedding overhang shadow, fracture cavity AO,
				// warm limestone ribs vs cool slate fractures, and alpine moss/lichen clinging to upper ledges.
				if (hb.x > 0.15) {
					float overhang_shd = smoothstep(0.32, 0.06, strata_h) * side_w;
					float crevice_ao = smoothstep(0.44, 0.12, ormh0.a);
					float cav_darken = clamp(overhang_shd * 0.36 + crevice_ao * 0.30, 0.0, 0.56) * hb.x;
					vec3 warm_limestone = vec3(1.08, 1.03, 0.94);
					vec3 cool_slate = vec3(0.76, 0.81, 0.88);
					vec3 strata_tint = mix(cool_slate, warm_limestone, smoothstep(0.28, 0.78, strata_h));
					inner_alb *= mix(vec3(1.0), strata_tint, hb.x * (0.45 + 0.40 * side_w));
					inner_alb *= (1.0 - cav_darken);
					pbr_ormh.r = clamp(pbr_ormh.r * (1.0 - cav_darken * 0.65), 0.24, 1.0);
					// Subtle alpine moss/lichen clinging to upward-facing limestone shelves
					float ledge_up = smoothstep(0.45, 0.76, inner_wn.y) * smoothstep(0.45, 0.82, strata_h);
					float moss_patch = smoothstep(0.36, 0.74, value_noise(wp.xz * 0.24 + vec2(9.1, 4.3)));
					float moss_w = ledge_up * moss_patch * hb.x * (1.0 - w_urban) * 0.52;
					vec3 alpine_moss = mix(vec3(0.068, 0.095, 0.042), vec3(0.118, 0.125, 0.052), moss_patch);
					inner_alb = mix(inner_alb, alpine_moss, moss_w);
				}

				// Multi-scale alpine river-shingle mineral breakup (cool pale granite, slate, subtle damp quartzite)
				if (layer3 == 5 && hb.w > 0.15) {
					float bar_n = value_noise(wp.xz * 0.085 + vec2(3.7, -5.2));
					vec3 granite_bar = vec3(1.12, 1.15, 1.18);
					vec3 cool_slate = vec3(0.82, 0.88, 0.96);
					vec3 shingle_tint = mix(cool_slate, granite_bar, smoothstep(0.28, 0.72, bar_n));
					float silt_pocket = smoothstep(0.36, 0.10, ormh3.a) * smoothstep(0.45, 0.85, bar_n) * 0.22;
					vec3 river_tinted = mix(inner_alb * shingle_tint, vec3(0.115, 0.118, 0.120), silt_pocket);
					inner_alb = mix(inner_alb, river_tinted, hb.w * 0.76);
				}

				// Root-mat humic soil tinting in turf height lows + LiDAR woodland duff
				if (hb.y > 0.15 && is_paver < 0.25 && is_asphalt < 0.25) {
					float root_w = smoothstep(0.42, 0.10, pbr_ormh.a) * hb.y * 0.65;
					float duff_w = (veg_d.a > 0.5) ? clamp((veg_d.r * 0.45 + veg_d.b * 0.55) * hb.y * 0.35, 0.0, 0.38) : 0.0;
					inner_alb = mix(inner_alb, vec3(0.036, 0.030, 0.018), clamp(root_w + duff_w, 0.0, 0.72));
				}

				// Combat craters, tracks & rubble mounds modulated by Layer 2 scree photogrammetry
				if (delta_mask > 0.002) {
					vec3 scree_ratio = clamp(alb2 / max(pbr_layer_means[2], vec3(0.04)), vec3(0.55), vec3(1.55));
					vec3 scarred_alb = delta_alb * scree_ratio;
					inner_alb = mix(inner_alb, scarred_alb, delta_mask);
				}
			} else {
				inner_alb = base_col;
				if (delta_mask > 0.002) {
					inner_alb = mix(inner_alb, delta_alb, delta_mask);
				}
			}

			float macro_fade = (border_dist <= 0.0) ? (1.0 - smoothstep(55.0, 80.0, cam_dist)) : 0.0;
			float macro = (macro_n - 0.5) * 0.10 * macro_fade;
			inner_alb = clamp(inner_alb * (1.0 + macro), 0.0, 1.0) * (1.0 - 0.34 * scorch);

			// LEADR roughness broadening (prevents distant specular sparkle on rough cliffs/scree)
			float land_rgh = pbr_ormh.g;
			if (inner_slope_var > 1e-4) {
				land_rgh = sqrt(clamp(land_rgh * land_rgh + 0.42 * inner_slope_var, 0.01, 0.96));
			}
			land_rgh = mix(land_rgh, rough, delta_mask * 0.40);
			land_rgh = mix(land_rgh, 0.94, clamp(crater_w + scorch * 0.5, 0.0, 1.0));

			inner_ao = pbr_ormh.r;
			pbr_h_out = pbr_ormh.a;
			inner_rock_w = hb.x + hb.z;
			inner_dense_forest = (veg_d.a > 0.5) ? clamp(veg_d.b * 1.15, 0.0, 1.0) * (1.0 - delta_mask) : 0.0;
			inner_veg_canopy = clamp(hb.y * smoothstep(45.0, 120.0, cam_dist) + inner_dense_forest * 0.45, 0.0, 1.0) * (1.0 - water_w) * (1.0 - delta_mask);

			view_normal = (VIEW_MATRIX * vec4(inner_wn, 0.0)).xyz;

			// Damp/submerged river-shingle PBR bed underneath SionWaterRenderer
			// Keep cobbles individually rough & textured (no flat 0.35 plastic sheen or 0.42 black mud crush).
			if (water_w > 0.01) {
				inner_alb *= mix(1.0, 0.74, water_w);
			}

			float shingle_crest = smoothstep(0.32, 0.80, pbr_h_out);
			float damp_shingle_rgh = mix(0.78, 0.56, shingle_crest);
			float damp_shingle_spec = mix(0.26, 0.44, shingle_crest);
			inner_rough = mix(land_rgh, damp_shingle_rgh, water_w);
			inner_spec = mix(pbr_ormh.b, damp_shingle_spec, water_w);
			inner_metal = 0.01;
			inner_water = water_w;
		} else {
			view_normal = (VIEW_MATRIX * vec4(world_normal, 0.0)).xyz;
		}

		if (warped_border > -120.0 && has_outer_dem > 0.5) {
			float outer_w = smoothstep(-120.0, 220.0, warped_border);
			vec2 outer_uv = clamp((v_world_pos.xz + outer_size * 0.5) / outer_size, 0.0, 1.0);
			vec4 om = texture(outer_mask_tex, outer_uv);

			// Outer 49.152 km Alps LEADR macro normal + slope variance
			vec3 outer_wn = base_macro_wn;
			float outer_slope_var = 0.0;
			float outer_leadr_ao = 1.0;
			if (has_outer_leadr > 0.5) {
				vec2 om1 = texture(outer_leadr_m1_tex, outer_uv).xy;
				vec4 om2 = texture(outer_leadr_m2_tex, outer_uv);
				float ov = clamp(om2.w, 0.0, 1.0);
				if (ov > 0.05) {
					vec3 n_oleadr = normalize(vec3(-om1.x, 1.0, -om1.y));
					float ovx = max(0.0, om2.x - om1.x * om1.x);
					float ovy = max(0.0, om2.y - om1.y * om1.y);
					outer_slope_var = (ovx + ovy) * ov;
					outer_wn = normalize(mix(outer_wn, n_oleadr, 0.40 * ov));
					outer_leadr_ao = 1.0 / (1.0 + 0.85 * sqrt(outer_slope_var));
				}
			}

			float o_water = 1.0 - smoothstep(0.14, 0.46, om.a);
			float o_snow = smoothstep(0.48, 0.88, om.a);
			float macro_f = value_noise(v_world_pos.xz * 0.0011 + vec2(4.7, 13.3));
			float mid_f = value_noise(v_world_pos.xz * 0.0062 + vec2(17.2, 5.9));
			float fine_f = value_noise(v_world_pos.xz * 0.022 + vec2(8.3, 19.7));
			float canopy_n = mix(value_noise(v_world_pos.xz * 0.048), 0.5, smoothstep(3200.0, 5200.0, cam_dist));
			float slope_steep = clamp(1.0 - outer_wn.y, 0.0, 1.0);

			// Live sun horizontal direction for aspect melt, canopy clump shading & ridge relief
			vec2 sun_xz = vec2(0.35, 0.936);
			if (length(rtd_sun_bounce_dir.xz) > 0.05) {
				sun_xz = normalize(rtd_sun_bounce_dir.xz);
			}
			// Valais solar aspect: south-facing (+Z) and direct sun-facing slopes melt snow higher;
			// shaded north gullies & couloirs hold snow lower and deeper.
			float south_sun_aspect = clamp(outer_wn.z * 0.58 + dot(outer_wn.xz, sun_xz) * 0.42, -1.0, 1.0);

			// Macro Alpine strata & vertical couloir fracture field (dipped Valais limestone/gneiss)
			float strata_warp = (macro_f - 0.5) * 180.0 + (mid_f - 0.5) * 58.0;
			float strata_coord = (v_world_pos.y + v_world_pos.x * 0.09 - v_world_pos.z * 0.06 + strata_warp);
			float strata_low = 0.5 + 0.5 * sin(strata_coord * 0.026);
			float strata_hi = 0.5 + 0.5 * sin(strata_coord * 0.088 + fine_f * 2.8);
			float ridge_n = 1.0 - abs(value_noise(v_world_pos.xz * 0.0052 + vec2(v_world_pos.y * 0.0024, 11.3)) * 2.0 - 1.0);
			float couloir_n = 1.0 - abs(value_noise(v_world_pos.xz * 0.0115 + vec2(v_world_pos.y * 0.0042, 23.1)) * 2.0 - 1.0);
			float crevasse_n = 1.0 - abs(value_noise(v_world_pos.xz * 0.021 + vec2(3.9, v_world_pos.y * 0.0065)) * 2.0 - 1.0);
			float macro_rock_h = clamp(strata_low * 0.28 + strata_hi * 0.20 + ridge_n * 0.24 + couloir_n * 0.16 + crevasse_n * 0.12, 0.0, 1.0);

			// Compute outer biome masks FIRST from DEM + outer LEADR normal.
			// Organic fBm treeline elevation + denser Valais conifer transition to erase the +-1536m foreground edge.
			float treeline_y = 940.0 + (macro_f - 0.5) * 280.0 + (mid_f - 0.5) * 110.0;
			float treeline_env = 1.0 - smoothstep(treeline_y - 180.0, treeline_y + 180.0, v_world_pos.y);
			float dense_forest = smoothstep(0.32, 0.72, om.g + (mid_f - 0.5) * 0.18 + (macro_f - 0.5) * 0.14) * treeline_env;
			float auto_cliff = smoothstep(0.20, 0.46, slope_steep + (mid_f - 0.5) * 0.12) * (1.0 - dense_forest * 0.78);
			float rock_w = clamp(max(om.r * smoothstep(0.12, 0.40, slope_steep + (mid_f - 0.5) * 0.10) * (1.0 - dense_forest * 0.40), auto_cliff), 0.0, 1.0);

			float snow_micro_breakup = (macro_f - 0.5) * 0.12 + (mid_f - 0.5) * 0.10 + (0.5 - macro_rock_h) * 0.22 + (0.5 - couloir_n) * 0.12;
			float snow_slope_test = outer_wn.y + snow_micro_breakup - south_sun_aspect * 0.10;
			float snow_hold = smoothstep(0.49, 0.81, snow_slope_test);
			float snow_elev_warp = (macro_f - 0.5) * 260.0 + (mid_f - 0.5) * 110.0 - south_sun_aspect * 235.0;
			float alpine_snow_boost = smoothstep(790.0, 1360.0, v_world_pos.y + snow_elev_warp) * snow_hold;
			float snow_raw = clamp(max(o_snow * snow_hold, alpine_snow_boost), 0.0, 1.0);
			// Treat high-altitude steep rock faces as exposed rock even inside the snow elevation band
			float alpine_rock_zone = clamp(max(rock_w, smoothstep(550.0, 1150.0, v_world_pos.y) * smoothstep(0.16, 0.44, slope_steep + (mid_f - 0.5) * 0.10)), 0.0, 1.0);
			float exposed_rock_w = clamp(alpine_rock_zone * (1.0 - snow_raw * 0.60) * (1.0 - o_water), 0.0, 1.0);

			// Footprint-adaptive multi-octave + biplanar cliff PBR detail on exposed Alpine rock out to 22 km (ALL tiers!)
			float o_pbr_ao = 1.0;
			float o_pbr_rgh = 0.86;
			float o_rock_h = macro_rock_h;
			vec3 rock_detail_ratio = vec3(1.0);
			vec3 snow_detail_ratio = vec3(1.0);
			vec3 o_snow_wn = outer_wn;
			const mat2 OUTER_ROT = mat2(vec2(0.7986355, -0.6018150), vec2(0.6018150, 0.7986355)); // ~37 deg
			float outer_rock_max_dist = (terrain_quality_tier >= 0.5) ? 23000.0 : 20000.0;
			if ((exposed_rock_w > 0.04 || (v_world_pos.y > 620.0 && slope_steep > 0.16)) && cam_dist < outer_rock_max_dist) {
				float rock_eval_w = max(exposed_rock_w, smoothstep(620.0, 1050.0, v_world_pos.y) * smoothstep(0.16, 0.40, slope_steep) * (1.0 - o_water));
				float dist_amp = smoothstep(outer_rock_max_dist, outer_rock_max_dist * 0.62, cam_dist);
				// Distance-adaptive octave scale keeps rock fractures crisp from 1 km to 22 km with zero mip-mud or shimmer
				float r_oct = clamp(log2(max(1.0, cam_dist / 1100.0)), 0.0, 3.499);
				float r_lo = floor(r_oct);
				float r_hi = min(4.0, r_lo + 1.0);
				float r_frac = smoothstep(0.18, 0.82, r_oct - r_lo);
				float sc_a = 48.0 * exp2(r_lo);
				float sc_b = 48.0 * exp2(r_hi);

				vec2 uv_a = wp.xz / sc_a;
				vec2 ddx_a = dpx_xz / sc_a;
				vec2 ddy_a = dpy_xz / sc_a;
				vec3 alb_a = textureGrad(pbr_albedo_tex, vec3(uv_a, 0.0), ddx_a, ddy_a).rgb;
				vec2 n_a = textureGrad(pbr_normal_tex, vec3(uv_a, 0.0), ddx_a, ddy_a).xy;
				vec4 ormh_a = textureGrad(pbr_ormh_tex, vec3(uv_a, 0.0), ddx_a, ddy_a);

				vec3 o_r_alb = alb_a;
				vec4 o_r_ormh = ormh_a;
				vec2 o_r_n = n_a;
				if ((r_frac > 0.06 && r_frac < 0.94) || terrain_quality_tier >= 0.5) {
					float w_oct = (terrain_quality_tier >= 0.5) ? max(r_frac, 0.36) : r_frac;
					vec2 uv_b = OUTER_ROT * (wp.xz / sc_b) + vec2(0.31, 0.67);
					vec2 ddx_b = OUTER_ROT * (dpx_xz / sc_b);
					vec2 ddy_b = OUTER_ROT * (dpy_xz / sc_b);
					vec3 alb_b = textureGrad(pbr_albedo_tex, vec3(uv_b, 0.0), ddx_b, ddy_b).rgb;
					vec2 n_b = textureGrad(pbr_normal_tex, vec3(uv_b, 0.0), ddx_b, ddy_b).xy;
					vec4 ormh_b = textureGrad(pbr_ormh_tex, vec3(uv_b, 0.0), ddx_b, ddy_b);
					o_r_alb = mix(alb_a, alb_b, w_oct);
					o_r_ormh = mix(ormh_a, ormh_b, w_oct);
					o_r_n = mix(n_a, n_b, w_oct);
				}
				vec3 o_r_wn = apply_xz_tangent_normal(outer_wn, o_r_n, 1.18);

				// Steep Alpine walls: biplanar side-axis projection out to 20 km on ALL tiers
				float o_side_w = smoothstep(0.80, 0.44, outer_wn.y);
				if (o_side_w > 0.05 && cam_dist < 20500.0) {
					bool o_use_zy = abs(outer_wn.x) > abs(outer_wn.z);
					vec2 o_spos = o_use_zy ? wp_side_zy : wp_side_xy;
					vec2 o_sdx = o_use_zy ? dpx_zy : dpx_xy;
					vec2 o_sdy = o_use_zy ? dpy_zy : dpy_xy;
					o_spos.y += (macro_f - 0.5) * 42.0 + o_spos.x * 0.08;
					float sc_sa = 54.0 * exp2(r_lo);
					vec2 suv_a = o_spos / sc_sa;
					vec3 salb = textureGrad(pbr_albedo_tex, vec3(suv_a, 0.0), o_sdx / sc_sa, o_sdy / sc_sa).rgb;
					vec2 sn = textureGrad(pbr_normal_tex, vec3(suv_a, 0.0), o_sdx / sc_sa, o_sdy / sc_sa).xy;
					vec4 sormh = textureGrad(pbr_ormh_tex, vec3(suv_a, 0.0), o_sdx / sc_sa, o_sdy / sc_sa);
					if (terrain_quality_tier >= 0.5 && r_frac > 0.06 && r_frac < 0.94) {
						float sc_sb = 54.0 * exp2(r_hi);
						vec2 suv_b = OUTER_ROT * (o_spos / sc_sb) + vec2(0.19, 0.53);
						salb = mix(salb, textureGrad(pbr_albedo_tex, vec3(suv_b, 0.0), OUTER_ROT * (o_sdx / sc_sb), OUTER_ROT * (o_sdy / sc_sb)).rgb, r_frac);
						sn = mix(sn, textureGrad(pbr_normal_tex, vec3(suv_b, 0.0), OUTER_ROT * (o_sdx / sc_sb), OUTER_ROT * (o_sdy / sc_sb)).xy, r_frac);
						sormh = mix(sormh, textureGrad(pbr_ormh_tex, vec3(suv_b, 0.0), OUTER_ROT * (o_sdx / sc_sb), OUTER_ROT * (o_sdy / sc_sb)), r_frac);
					}
					vec3 s_wn = apply_side_tangent_normal(outer_wn, sn, 1.28);
					o_r_alb = mix(o_r_alb, salb, o_side_w);
					o_r_ormh = mix(o_r_ormh, sormh, o_side_w);
					o_r_wn = normalize(mix(o_r_wn, s_wn, o_side_w));
				}

				// Unclamped sculptural rock relief ratio (replaces old [0.84, 1.16] nerf)
				float o_rlum = dot(o_r_alb, vec3(0.2126, 0.7152, 0.0722)) / max(0.04, dot(pbr_layer_means[0], vec3(0.2126, 0.7152, 0.0722)));
				float fracture_contrast = mix(0.62, 1.32, macro_rock_h);
				float combined_ratio = clamp(o_rlum * fracture_contrast, 0.36, 1.78);
				rock_detail_ratio = mix(vec3(1.0), vec3(combined_ratio), dist_amp * rock_eval_w);
				o_rock_h = clamp(o_r_ormh.a * 0.54 + macro_rock_h * 0.46, 0.0, 1.0);
				o_pbr_ao = mix(1.0, clamp(o_r_ormh.r * mix(0.62, 1.06, macro_rock_h), 0.22, 1.0), 0.68 * dist_amp * rock_eval_w);
				o_pbr_rgh = mix(0.86, o_r_ormh.g, rock_eval_w);
				float o_n_fade = 1.0 - smoothstep(15000.0, 22500.0, cam_dist);
				outer_wn = normalize(mix(outer_wn, o_r_wn, dist_amp * rock_eval_w * 0.82 * o_n_fade));
			}

			// MaskyMix height-contrast blend between snow and fractured Alpine rock:
			// snow settles into recessed ledges & couloirs while dark limestone spines punch straight through!
			float snow_h = clamp(0.44 + 0.38 * (1.0 - o_rock_h) + 0.18 * (mid_f * 0.55 + couloir_n * 0.45), 0.0, 1.0);
			float rock_spine_h = clamp(o_rock_h * 0.76 + slope_steep * 0.42 + (1.0 - couloir_n) * 0.14, 0.0, 1.22);
			const float ALPINE_HB_DEPTH = 0.13;
			float hs_snow = snow_raw + snow_h * 0.62 * step(0.01, snow_raw);
			float hs_rock = (1.0 - snow_raw) + rock_spine_h * 0.62 * step(0.01, 1.0 - snow_raw);
			float hs_max = max(hs_snow, hs_rock) - ALPINE_HB_DEPTH;
			float w_sn_mm = max(hs_snow - hs_max, 0.0) * snow_raw;
			float w_rk_mm = max(hs_rock - hs_max, 0.0) * (1.0 - snow_raw);
			float snow_eff = clamp(w_sn_mm / max(1e-5, w_sn_mm + w_rk_mm), 0.0, 1.0);
			float snow_blend = snow_eff;

			// Footprint-adaptive snow PBR detail + wind-sculpted sastrugi normal out to 19 km
			float outer_snow_max_dist = 19500.0;
			if (snow_eff > 0.04 && cam_dist < outer_snow_max_dist) {
				float sn_amp = smoothstep(outer_snow_max_dist, 12000.0, cam_dist) * snow_eff;
				float sn_oct = clamp(log2(max(1.0, cam_dist / 1400.0)), 0.0, 3.0);
				float sn_sc = 64.0 * exp2(floor(sn_oct));
				vec3 o_s_alb = textureGrad(pbr_albedo_tex, vec3(wp.xz / sn_sc, 6.0), dpx_xz / sn_sc, dpy_xz / sn_sc).rgb;
				vec2 o_s_n = textureGrad(pbr_normal_tex, vec3(wp.xz / sn_sc, 6.0), dpx_xz / sn_sc, dpy_xz / sn_sc).xy;
				if (terrain_quality_tier >= 0.5) {
					float sn_sc2 = sn_sc * 2.0;
					vec2 suv2 = OUTER_ROT * (wp.xz / sn_sc2) + vec2(0.41, 0.23);
					o_s_alb = mix(o_s_alb, textureGrad(pbr_albedo_tex, vec3(suv2, 6.0), OUTER_ROT * (dpx_xz / sn_sc2), OUTER_ROT * (dpy_xz / sn_sc2)).rgb, 0.45);
					o_s_n = mix(o_s_n, textureGrad(pbr_normal_tex, vec3(suv2, 6.0), OUTER_ROT * (dpx_xz / sn_sc2), OUTER_ROT * (dpy_xz / sn_sc2)).xy, 0.45);
				}
				snow_detail_ratio = mix(vec3(1.0), clamp(o_s_alb / max(pbr_layer_means[6], vec3(0.1)), vec3(0.78), vec3(1.18)), sn_amp);
				o_snow_wn = apply_xz_tangent_normal(outer_wn, o_s_n, 0.48 * sn_amp);
				outer_wn = normalize(mix(outer_wn, o_snow_wn, snow_eff * 0.58));
			}

			// Midground foothills (1-14 km): rich Valais conifer clusters, autumn russet/ochre scrub, and craggy outcrops
			float macro_patch = value_noise(v_world_pos.xz * 0.0045 + vec2(3.1, 7.7));
			float micro_patch = value_noise(v_world_pos.xz * 0.018 + vec2(11.4, 2.9));

			// Distant procedural tree-crown cluster clump, sun-shadow & canopy normal breakup out to 14 km (footprint-safe AA)
			float crown_dist_fade = (1.0 - smoothstep(9500.0, 14500.0, cam_dist)) * (1.0 - smoothstep(1050.0, 1480.0, v_world_pos.y));
			float crown_clump = 0.5;
			float crown_sun_lit = 0.5;
			vec2 crown_grad = vec2(0.0);
			if (crown_dist_fade > 0.01 && snow_eff < 0.85 && o_water < 0.5) {
				float c_aa1 = 1.0 - smoothstep(8.0, 24.0, px_m_xz);
				float c_aa2 = 1.0 - smoothstep(20.0, 56.0, px_m_xz);
				float c1 = value_noise(v_world_pos.xz * 0.068 + vec2(5.1, 17.3));
				float c2 = value_noise(v_world_pos.xz * 0.026 + vec2(19.7, 3.4));
				float c1_x = value_noise((v_world_pos.xz + vec2(6.5, 0.0)) * 0.068 + vec2(5.1, 17.3));
				float c1_z = value_noise((v_world_pos.xz + vec2(0.0, 6.5)) * 0.068 + vec2(5.1, 17.3));
				float c2_sun = value_noise((v_world_pos.xz + sun_xz * 15.0) * 0.026 + vec2(19.7, 3.4));
				float clump_raw = mix(0.5, c1, c_aa1) * 0.58 + mix(0.5, c2, c_aa2) * 0.42;
				float c1_sun_diff = (c1 - c1_x) * sun_xz.x + (c1 - c1_z) * sun_xz.y;
				float clump_sun_diff = c1_sun_diff * c_aa1 * 1.45 + (c2 - c2_sun) * c_aa2 * 1.35;
				crown_clump = mix(0.5, smoothstep(0.24, 0.78, clump_raw), crown_dist_fade);
				crown_sun_lit = mix(0.5, clamp(0.5 + clump_sun_diff * 1.65, 0.08, 1.0), crown_dist_fade);
				crown_grad = vec2(c1 - c1_x, c1 - c1_z) * (c_aa1 * crown_dist_fade);
			}

			// Calibrated to match 3D Valais foliage canopy tone (sunlit desaturated olive/pine) so +-1536m treeline merges seamlessly
			vec3 conifer_dark = vec3(0.052, 0.074, 0.042);
			vec3 conifer_mid = vec3(0.096, 0.118, 0.064);
			vec3 autumn_russet = mix(vec3(0.118, 0.092, 0.050), vec3(0.104, 0.098, 0.048), micro_patch);
			vec3 autumn_ochre = mix(vec3(0.098, 0.102, 0.050), vec3(0.078, 0.092, 0.046), canopy_n);
			vec3 autumn_scrub = mix(autumn_ochre, autumn_russet, smoothstep(0.28, 0.74, macro_patch * 0.55 + (1.0 - crown_clump) * 0.45));
			// Break foothill vegetation into distinct dark pine/spruce clusters vs sunlit olive-ochre broadleaf pockets
			float conifer_cluster_w = smoothstep(0.24, 0.66, crown_clump * 0.74 + (1.0 - macro_patch) * 0.26);
			vec3 forest_col = mix(autumn_scrub, mix(conifer_dark, conifer_mid, crown_sun_lit), conifer_cluster_w);
			forest_col *= mix(0.68, 1.20, crown_sun_lit);

			vec3 valley_pasture = mix(vec3(0.052, 0.070, 0.034), vec3(0.098, 0.090, 0.048), canopy_n * 0.55 + mid_f * 0.45);
			vec3 high_pasture = mix(vec3(0.066, 0.074, 0.044), vec3(0.118, 0.102, 0.062), macro_f * 0.55 + mid_f * 0.45);
			vec3 pasture_col = mix(valley_pasture, high_pasture, smoothstep(60.0, 420.0, v_world_pos.y));
			// Scatter rich conifer & scrub clusters across foothill slopes with organic treeline elevation breakup
			float foothill_band = smoothstep(18.0, 90.0, v_world_pos.y) * treeline_env;
			float foothill_mosaic = foothill_band * smoothstep(0.18, 0.72, crown_clump * 0.75 + mid_f * 0.25);
			pasture_col = mix(pasture_col, forest_col, foothill_mosaic * 0.90);
			float scree_chute = smoothstep(0.18, 0.42, slope_steep + (mid_f - 0.5) * 0.14) * smoothstep(0.36, 0.74, value_noise(vec2(v_world_pos.x * 0.012, v_world_pos.z * 0.012 + v_world_pos.y * 0.004)));
			vec3 veg_col = mix(pasture_col, forest_col, clamp(dense_forest * 0.92 + foothill_band * 0.52, 0.0, 1.0));
			veg_col = mix(veg_col, vec3(0.165, 0.164, 0.162) * rock_detail_ratio, scree_chute * 0.48 * (1.0 - dense_forest * 0.45));

			// Valais terraced vineyard parcels (Clavau + Mont d'Orge south-facing slopes, following the ENE-WSW Rhone valley axis).
			// Extended out to 4,200 m with divergence-free px_m_y AA so dry-stone walls read crisply from Av. de France with zero shimmer.
			float valley_north_z = -260.0 - min(0.0, v_world_pos.x) * 0.28;
			float vine_north_bank = smoothstep(valley_north_z + 120.0, valley_north_z - 80.0, v_world_pos.z);
			float vine_elev = smoothstep(10.0, 32.0, v_world_pos.y) * (1.0 - smoothstep(165.0, 235.0, v_world_pos.y));
			float vine_slope = smoothstep(0.04, 0.15, slope_steep) * (1.0 - smoothstep(0.44, 0.64, slope_steep));
			float vine_aspect = smoothstep(-0.10, 0.18, outer_wn.z);
			float vine_w = clamp(vine_north_bank * vine_elev * vine_slope * vine_aspect * (1.0 - dense_forest * 0.42), 0.0, 1.0);
			float vine_detail_fade = 1.0 - smoothstep(3200.0, 4400.0, cam_dist);

			vec2 vine_rot = vec2(v_world_pos.x * 0.92 + v_world_pos.z * 0.39, -v_world_pos.x * 0.39 + v_world_pos.z * 0.92);
			vec2 parcel_cell = floor((vine_rot + vec2((macro_patch - 0.5) * 42.0, (mid_f - 0.5) * 42.0)) / 84.0);
			float parcel_id = hash21(parcel_cell);
			float parcel_angle = (parcel_id - 0.5) * 0.32;
			float parcel_row_coord = (v_world_pos.y + (macro_patch - 0.5) * 5.5 + (micro_patch - 0.5) * 2.0) + vine_rot.x * (0.035 + parcel_angle * 0.10);
			float parcel_spacing = mix(6.4, 10.6, fract(parcel_id * 3.7));
			float terr_phase = fract(parcel_row_coord / parcel_spacing);
			float terr_fw = max(px_m_y, px_m_xz * 0.14) / max(1.0, parcel_spacing);
			float terr_aa = clamp(terr_fw * 1.35, 0.04, 0.42);
			float terr_aa_keep = 1.0 - smoothstep(0.32, 0.74, terr_fw);
			float terr_wall = smoothstep(0.73 - terr_aa, 0.83, terr_phase) * (1.0 - smoothstep(0.89, 0.96 + terr_aa, terr_phase)) * terr_aa_keep;
			float terr_shadow = smoothstep(0.62 - terr_aa, 0.74, terr_phase) * (1.0 - smoothstep(0.75, 0.84 + terr_aa, terr_phase)) * terr_aa_keep;
			float parcel_break = smoothstep(0.22, 0.68, value_noise(vine_rot * 0.022 + parcel_id * 11.3));

			vec3 vine_russet = mix(vec3(0.235, 0.120, 0.076), vec3(0.175, 0.112, 0.072), micro_patch);
			vec3 vine_olive = mix(vec3(0.082, 0.108, 0.046), vec3(0.125, 0.126, 0.056), canopy_n);
			vec3 vine_brown = mix(vec3(0.145, 0.112, 0.082), vec3(0.185, 0.142, 0.108), micro_patch);
			vec3 vine_parcel_col = mix(mix(vine_olive, vine_brown, smoothstep(0.22, 0.72, parcel_id)), vine_russet, smoothstep(0.30, 0.78, fract(parcel_id * 7.3) * 0.65 + macro_patch * 0.35));
			vec3 vine_cohesive = mix(vine_brown, vine_russet, smoothstep(0.34, 0.76, macro_f * 0.6 + mid_f * 0.4));
			vec3 terr_stone = vec3(0.38, 0.355, 0.325) * mix(0.84, 1.14, micro_patch);
			vec3 vine_detailed = mix(vine_parcel_col, terr_stone, terr_wall * parcel_break * 0.62);
			vine_detailed *= (1.0 - terr_shadow * parcel_break * 0.34);
			vec3 vine_col = mix(vine_cohesive, vine_detailed, vine_detail_fade);

			// Valais Alpine limestone/gneiss rock: crisp dark charcoal fractures vs lit cool-slate & warm scree ribs
			float strata_mix = strata_low * 0.46 + strata_hi * 0.24 + mid_f * 0.30;
			vec3 rock_slate = mix(vec3(0.085, 0.096, 0.116), vec3(0.275, 0.280, 0.290), strata_mix);
			vec3 rock_warm = mix(vec3(0.142, 0.132, 0.120), vec3(0.285, 0.268, 0.248), macro_f * 0.6 + mid_f * 0.4);
			float high_alpine_cool = smoothstep(680.0, 1450.0, v_world_pos.y);
			vec3 rock_col = mix(mix(rock_slate, rock_warm, smoothstep(0.32, 0.78, macro_f) * 0.45), rock_slate * 0.85, high_alpine_cool) * rock_detail_ratio;
			vec3 town_col = mix(vec3(0.16, 0.158, 0.155), vec3(0.28, 0.27, 0.25), canopy_n);

			// Smooth out blocky outer_mask_tex islands with FBM so distant foothills read continuously
			float om_veg_smooth = clamp(smoothstep(0.10, 0.78, om.g + (macro_f - 0.5) * 0.18 + (mid_f - 0.5) * 0.10), 0.0, 1.0);
			vec3 o_alb = mix(pasture_col, veg_col, om_veg_smooth);
			o_alb = mix(o_alb, vine_col, vine_w * 0.92);
			// Craggy limestone outcrops on steep foothill ribs & high alpine ridges (including Mont d'Orge upper crags!)
			float crag_noise = (mid_f - 0.5) * 0.14 + (macro_f - 0.5) * 0.10 + (macro_rock_h - 0.5) * 0.18;
			float foothill_crag = smoothstep(0.16, 0.42, slope_steep + crag_noise) * smoothstep(105.0, 240.0, v_world_pos.y) * 0.82;
			float high_crag = smoothstep(0.16, 0.42, slope_steep + crag_noise) * smoothstep(620.0, 1180.0, v_world_pos.y);
			float crag_rock = clamp(max(rock_w * 0.80, max(foothill_crag, high_crag)), 0.0, 1.0);
			o_alb = mix(o_alb, rock_col, crag_rock * (1.0 - dense_forest * 0.42));
			// Gate misclassified om.b (blue) strictly to flat valley floor (<120m elevation, gentle slope)
			float valley_urban_gate = (1.0 - smoothstep(65.0, 145.0, v_world_pos.y)) * (1.0 - smoothstep(0.08, 0.22, slope_steep));
			o_alb = mix(o_alb, town_col, clamp(om.b * 0.80, 0.0, 1.0) * valley_urban_gate * (1.0 - rock_w * 0.72) * (1.0 - dense_forest * 0.85));

			// Sculpted Alpine snow with cool-blue shaded facets vs bright sunlit crests (MaskyMix blended via snow_eff)
			vec3 snow_shadow = vec3(0.68, 0.78, 0.92);
			vec3 snow_lit = vec3(0.97, 0.98, 1.00);
			vec3 snow_col = mix(snow_shadow, snow_lit, clamp(0.32 + 0.38 * mid_f + 0.30 * snow_h, 0.0, 1.0)) * snow_detail_ratio;
			o_alb = mix(o_alb, snow_col, snow_eff * 0.96);

			// Add subtle tree-crown canopy normal breakup on wooded foothills so conifer clusters catch sunlight
			if (crown_dist_fade > 0.01 && snow_eff < 0.5 && o_water < 0.5) {
				float canopy_n_w = clamp(foothill_band * (1.0 - vine_w * 0.85) * (1.0 - crag_rock * 0.65), 0.0, 1.0);
				outer_wn = normalize(outer_wn + vec3(crown_grad.x, 0.0, crown_grad.y) * (0.65 * canopy_n_w));
			}

			// Distance-adaptive multi-scale analytical ridged/crevasse bump out to 20 km (zero aliasing, crisp Alpine facets)
			if (cam_dist < 20500.0 && o_water < 0.5) {
				float bump_fade = 1.0 - smoothstep(13000.0, 20500.0, cam_dist);
				float high_boost = mix(1.0, 1.45, smoothstep(650.0, 1350.0, v_world_pos.y));
				float bump_amp = mix(0.10, 0.32, clamp(crag_rock + rock_w * 0.5, 0.0, 1.0)) * high_boost * mix(1.0, 0.52, snow_eff) * bump_fade;
				float b_eps = clamp(cam_dist * 0.0065, 16.0, 82.0);
				float b_freq = 0.0085 * clamp(2800.0 / max(1800.0, cam_dist), 0.28, 1.0);
				float b_c = 1.0 - abs(value_noise(v_world_pos.xz * b_freq + vec2(3.7, 9.1)) * 2.0 - 1.0);
				float b_x = 1.0 - abs(value_noise((v_world_pos.xz + vec2(b_eps, 0.0)) * b_freq + vec2(3.7, 9.1)) * 2.0 - 1.0);
				float b_z = 1.0 - abs(value_noise((v_world_pos.xz + vec2(0.0, b_eps)) * b_freq + vec2(3.7, 9.1)) * 2.0 - 1.0);
				vec3 b_pert = vec3((b_c - b_x) * bump_amp, 0.0, (b_c - b_z) * bump_amp);
				outer_wn = normalize(outer_wn + b_pert);
			}

			// 6-step outer_dem_tex sun-angle ridge self-shadowing (Ghost of Tsushima style, outer horizon ridges)
			if (outer_w > 0.25 && border_dist > 300.0 && rtd_sun_bounce_dir.w > 0.01) {
				vec3 sdir = rtd_sun_bounce_dir.xyz;
				float s_xz_len = length(sdir.xz);
				if (s_xz_len > 0.02 && sdir.y > 0.03) {
					vec2 s_dir_xz = sdir.xz / s_xz_len;
					float sun_elev_slope = sdir.y / s_xz_len;
					float h_orig = sample_sion_outer_dem(v_world_pos.xz);
					float max_occ = 0.0;
					const float STEP_DISTS[6] = float[6](180.0, 420.0, 820.0, 1480.0, 2500.0, 4000.0);
					for (int si = 0; si < 6; ++si) {
						float td = STEP_DISTS[si];
						float h_tap = sample_sion_outer_dem(v_world_pos.xz + s_dir_xz * td);
						float occ = (h_tap - h_orig - td * sun_elev_slope) / max(36.0, td * 0.18);
						max_occ = max(max_occ, occ);
					}
					float ridge_vis = 1.0 - clamp(max_occ, 0.0, 1.0);
					vec3 shadow_tint = mix(vec3(0.54, 0.66, 0.88), vec3(1.0), ridge_vis);
					o_alb *= mix(vec3(1.0), shadow_tint, outer_w * 0.82);
				}
			}

			vec3 outer_water_col = vec3(0.020, 0.060, 0.074);
			o_alb = mix(o_alb, outer_water_col, o_water * 0.92);

			// LEADR-broadened physical outer roughness & specular (replaces hardcoded 0.92/0.08)
			float o_base_rgh = mix(o_pbr_rgh, 0.56, snow_blend);
			float o_rough = sqrt(clamp(o_base_rgh * o_base_rgh + 0.55 * outer_slope_var, 0.04, 0.97));
			o_rough = mix(o_rough, 0.08, o_water);
			float o_spec = mix(mix(0.36, 0.52, snow_blend), 0.86, o_water);

			float outer_veg_w = clamp(om.g * 1.2, 0.0, 1.0) * (1.0 - rock_w * 0.7) * (1.0 - snow_blend * 0.85) * (1.0 - o_water);

			vec3 outer_vn = normalize((VIEW_MATRIX * vec4(outer_wn, 0.0)).xyz);
			view_normal = normalize(mix(view_normal, outer_vn, outer_w));
			world_normal = normalize(mix(inner_wn, outer_wn, outer_w));
			alb = mix(inner_alb, o_alb, outer_w);
			rough = mix(inner_rough, o_rough, outer_w);
			spec = mix(inner_spec, o_spec, outer_w);
			metal = mix(inner_metal, 0.03, outer_w);
			water_mask = mix(inner_water, o_water, outer_w);
			pbr_ao = mix(inner_ao, o_pbr_ao, outer_w);
			leadr_ao = mix(inner_leadr_ao, outer_leadr_ao, outer_w);
			veg_canopy_w = mix(inner_veg_canopy, outer_veg_w, outer_w);
			dense_forest_out = mix(inner_dense_forest, dense_forest, outer_w);
			rock_ao_boost = mix(inner_rock_w, rock_w, outer_w);
		} else {
			world_normal = inner_wn;
			alb = inner_alb;
			rough = inner_rough;
			spec = inner_spec;
			metal = inner_metal;
			water_mask = inner_water;
			pbr_ao = inner_ao;
			leadr_ao = inner_leadr_ao;
			veg_canopy_w = inner_veg_canopy;
			dense_forest_out = inner_dense_forest;
			rock_ao_boost = inner_rock_w;
		}

		// Distant SGGX Canopy Micro-Self-Shadowing (Alpine conifer forest & highland pasture)
		float sggx_ao = 1.0;
		if (tier_high && veg_canopy_w > 0.01) {
			vec3 w_ax = normalize(mix(world_normal, vec3(0.0, 1.0, 0.0), 0.72));
			float sig_par = mix(0.45, 0.88, dense_forest_out);
			float sig_perp = mix(0.82, 0.54, dense_forest_out);
			float dv = abs(dot(view_dir, w_ax));
			float sggx_proj = sqrt(sig_par * sig_par * dv * dv + sig_perp * sig_perp * (1.0 - dv * dv));
			sggx_ao = mix(0.46, 0.94, 1.0 - pow(max(dv, 1e-4), 1.25));
			float sggx_albedo_lift = mix(0.88, 1.12, 1.0 - dv);
			alb *= mix(1.0, sggx_albedo_lift, veg_canopy_w);
			rough = mix(rough, clamp(0.70 + 0.22 * (1.0 - sggx_proj), 0.62, 0.95), veg_canopy_w * 0.65);
			spec = mix(spec, 0.18, dense_forest_out * veg_canopy_w);
		}
		pbr_ao = clamp(min(pbr_ao, leadr_ao) * mix(1.0, sggx_ao, veg_canopy_w), 0.22, 1.0);
	} else {
		// Desert: Sion-grade MaskyMix height-contrast blend across Layer 0 Sandstone Cliff, Layer 7 Sand + Phacelle Ripples, Layer 2 Warm Scree/Wadi + LEADR
		float alb_lum = dot(delta_alb, vec3(0.2126, 0.7152, 0.0722));
		float alb_dark = smoothstep(0.20, 0.10, alb_lum) * (1.0 - desert_outcrop_rock);
		float track_disturb = clamp(max(smoothstep(0.06, 0.28, scorch), alb_dark * smoothstep(0.03, 0.15, scorch)), 0.0, 1.0);
		vec3 inner_alb = clamp(delta_alb, 0.0, 1.0) * (1.0 - 0.30 * scorch);
		float d_slope_var = 0.0;
		if (has_leadr > 0.5 && border_dist <= 0.001) {
			vec2 d_uv = (clamp(wp.xz, vec2(-half_arena), vec2(half_arena)) + half_arena) / map_size;
			vec2 dm1 = texture(leadr_m1_tex, d_uv).xy;
			vec4 dm2 = texture(leadr_m2_tex, d_uv);
			float vx = max(0.0, dm2.x - dm1.x * dm1.x);
			float vy = max(0.0, dm2.y - dm1.y * dm1.y);
			d_slope_var = (vx + vy) * clamp(dm2.w, 0.0, 1.0);
			leadr_ao = 1.0 / (1.0 + 0.65 * sqrt(d_slope_var));
		}

		float steep_w = smoothstep(0.14, 0.38, 1.0 - world_normal.y);
		float cliff_w = clamp(max(steep_w, desert_outcrop_rock * 0.85) * (1.0 - crater_w * 0.45), 0.0, 1.0);
		float talus_w = clamp(max(crater_w, max(smoothstep(0.58, 0.85, scorch) * 0.85, desert_outcrop_rock * smoothstep(0.70, 0.94, world_normal.y) * 0.72)), 0.0, 1.0);
		float rock_w = clamp(max(cliff_w, talus_w), 0.0, 1.0);
		float sand_w = clamp(1.0 - rock_w, 0.0, 1.0);

		const vec3 SANDSTONE_TINT = vec3(1.85, 1.15, 0.62);
		const vec3 SCREE_OCHRE_TINT = vec3(1.62, 1.04, 0.56);
		vec4 d_w4 = vec4(cliff_w, sand_w, talus_w, 0.0);
		d_w4.xyz /= max(1e-5, d_w4.x + d_w4.y + d_w4.z);
		vec4 d_active = vec4(step(0.01, d_w4.x), step(0.01, d_w4.y), step(0.01, d_w4.z), 0.0);

		float d_pbr_max_dist = (terrain_quality_tier >= 1.5) ? 720.0 : ((terrain_quality_tier >= 0.5) ? 450.0 : 280.0);
		bool d_dual_eligible = (terrain_quality_tier >= 1.5) || (terrain_quality_tier >= 0.5 && cam_dist < 110.0);
		vec4 d_ormh = vec4(1.0, 0.84, 0.40, 0.5);
		vec3 d_ratio = vec3(1.0);
		vec4 d_hb = d_w4;
		if (cam_dist <= d_pbr_max_dist) {
			float cliff_sc = max(0.5, pbr_layer_scales[0] * 0.55);
			float sand_sc = max(0.5, pbr_layer_scales[7]) * 1.65;
			float scree_sc = max(0.5, pbr_layer_scales[2] * 0.75);
			bool d_sand_det = (terrain_quality_tier >= 1.5) || (terrain_quality_tier >= 0.5 && cam_dist < 140.0) || (cam_dist < 90.0);
			bool d_cliff_det = (terrain_quality_tier >= 1.5) || (terrain_quality_tier >= 0.5 && cam_dist < 420.0) || (cam_dist < 280.0);

			vec3 alb0 = pbr_layer_means[0] * SANDSTONE_TINT; vec3 wn0 = world_normal; vec4 ormh0 = vec4(1.0, 0.86, 0.42, 0.5);
			vec3 alb1 = pbr_layer_means[7]; vec3 wn1 = world_normal; vec4 ormh1 = vec4(1.0, 0.88, 0.36, 0.4);
			vec3 alb2 = pbr_layer_means[2] * SCREE_OCHRE_TINT; vec3 wn2 = world_normal; vec4 ormh2 = vec4(1.0, 0.86, 0.40, 0.5);

			bool use_zy_side = abs(world_normal.x) > abs(world_normal.z);
			vec2 side_pos = use_zy_side ? wp_side_zy : wp_side_xy;
			vec2 dpx_s = use_zy_side ? dpx_zy : dpx_xy;
			vec2 dpy_s = use_zy_side ? dpy_zy : dpy_xy;
			float side_w = (world_normal.y < 0.88) ? smoothstep(0.88, 0.45, world_normal.y) : 0.0;

			if (d_w4.x > 0.02) {
				sample_pbr_layer_biplanar(0, wp.xz / cliff_sc, dpx_xz / cliff_sc, dpy_xz / cliff_sc, side_pos / cliff_sc, dpx_s / cliff_sc, dpy_s / cliff_sc, side_w, cam_dist, true, d_dual_eligible && d_w4.x >= 0.40, d_cliff_det, world_normal, alb0, wn0, ormh0);
				float rock_var = fbm3(wp.xz * 0.065 + vec2(wp.y * 0.08, 1.7));
				alb0 = clamp(alb0 * SANDSTONE_TINT * mix(0.86, 1.14, rock_var), 0.0, 1.0);
			}
			if (d_w4.y > 0.02) {
				vec2 s_n;
				sample_pbr_layer_planar(7, wp.xz / sand_sc, dpx_xz / sand_sc, dpy_xz / sand_sc, cam_dist, true, d_dual_eligible, d_sand_det, alb1, s_n, ormh1);
				wn1 = d_sand_det ? apply_xz_tangent_normal(world_normal, s_n, mix(0.80, 0.35, track_disturb)) : world_normal;
			}
			if (d_w4.z > 0.02) {
				sample_pbr_layer_biplanar(2, wp.xz / scree_sc, dpx_xz / scree_sc, dpy_xz / scree_sc, side_pos / scree_sc, dpx_s / scree_sc, dpy_s / scree_sc, side_w * 0.72, cam_dist, true, d_dual_eligible && d_w4.z >= 0.45, d_cliff_det, world_normal, alb2, wn2, ormh2);
				alb2 = clamp(alb2 * SCREE_OCHRE_TINT, 0.0, 1.0);
			}

			// Exact Sion MaskyMix height-contrast blend (HB_DEPTH = 0.22)
			const float HB_DEPTH = 0.22;
			vec4 d_h4 = vec4(ormh0.a, ormh1.a, ormh2.a, 0.0);
			vec4 d_h_score = d_w4 + d_h4 * d_active * 0.65;
			float d_h_max = max(max(d_h_score.x, d_h_score.y), d_h_score.z) - HB_DEPTH;
			d_hb = max(d_h_score - vec4(d_h_max), vec4(0.0)) * d_w4 * d_active;
			d_hb /= max(1e-5, d_hb.x + d_hb.y + d_hb.z);

			vec3 d_pbr_alb = alb0 * d_hb.x + alb1 * d_hb.y + alb2 * d_hb.z;
			vec3 d_pbr_mean = (pbr_layer_means[0] * SANDSTONE_TINT) * d_hb.x + pbr_layer_means[7] * d_hb.y + (pbr_layer_means[2] * SCREE_OCHRE_TINT) * d_hb.z;
			d_ormh = ormh0 * d_hb.x + ormh1 * d_hb.y + ormh2 * d_hb.z;
			vec3 d_wn = normalize(wn0 * d_hb.x + wn1 * d_hb.y + wn2 * d_hb.z);

			// Phacelle / Gabor-phasor wind ripples on sand, flattened inside tire tracks & fading smoothly into LEADR before 95m
			if (cam_dist < 95.0 && d_hb.y > 0.02) {
				vec2 ph_slope;
				float ph_crest;
				eval_phacelle_ripples(wp.xz, world_normal, ph_slope, ph_crest);
				float ph_fade = (1.0 - smoothstep(32.0, 92.0, cam_dist)) * d_hb.y * (1.0 - track_disturb);
				d_wn = normalize(d_wn + vec3(-ph_slope.x, 0.0, -ph_slope.y) * (0.052 * ph_fade));
				d_pbr_alb *= mix(1.0, mix(0.91, 1.09, ph_crest), ph_fade * 0.85);
				d_ormh.g = mix(d_ormh.g, mix(0.91, 0.75, ph_crest), ph_fade * 0.65);
			}
			d_ormh.g = mix(d_ormh.g, 0.94, track_disturb * 0.45);

			float cliff_presence = clamp(d_hb.x + d_hb.z * 0.85, 0.0, 1.0);
			float d_n_fade = mix(1.0 - smoothstep(36.0, 140.0, cam_dist), 1.0 - smoothstep(140.0, 420.0, cam_dist), cliff_presence);
			world_normal = normalize(mix(world_normal, d_wn, clamp(d_n_fade, 0.14, 1.0)));

			float d_lum = dot(d_pbr_alb, vec3(0.2126, 0.7152, 0.0722));
			float d_mean_lum = max(0.035, dot(d_pbr_mean, vec3(0.2126, 0.7152, 0.0722)));
			float d_lum_ratio = clamp(d_lum / d_mean_lum, 0.45, 1.80);
			vec3 d_rgb_ratio = clamp(d_pbr_alb / max(d_pbr_mean, vec3(0.055)), vec3(0.68), vec3(1.42));
			float d_alb_fade = 1.0 - smoothstep(120.0, d_pbr_max_dist, cam_dist);
			d_ratio = mix(vec3(1.0), mix(vec3(d_lum_ratio), d_rgb_ratio, 0.35), clamp(d_alb_fade, 0.25, 1.0));
			float direct_pbr_w = clamp(d_hb.x * 0.74 + d_hb.z * 0.62 + d_hb.y * 0.24 * (1.0 - 0.85 * track_disturb), 0.0, 0.76) * clamp(d_alb_fade, 0.30, 1.0);
			inner_alb = mix(clamp(inner_alb * d_ratio, 0.0, 1.0), d_pbr_alb, direct_pbr_w);
		}
		rough = sqrt(clamp(d_ormh.g * d_ormh.g + 0.40 * d_slope_var, 0.04, 0.96));
		spec = d_ormh.b;
		pbr_ao = clamp(min(d_ormh.r, leadr_ao), 0.25, 1.0);
		pbr_h_out = d_ormh.a;
		rock_ao_boost = clamp(d_hb.x + d_hb.z, 0.0, 1.0);

		view_normal = normalize((VIEW_MATRIX * vec4(world_normal, 0.0)).xyz);

		if (border_dist > 0.0) {
			float outer_w = smoothstep(0.0, 96.0, border_dist);
			float mesa_w = clamp(v_desert_mesa_w, 0.0, 1.0);
			float sand_max_d = (terrain_quality_tier >= 1.5) ? 1400.0 : 1200.0;
			float ripple_max_d = (terrain_quality_tier >= 1.5) ? 650.0 : 550.0;
			float sand_n = (cam_dist < sand_max_d) ? fbm3(wp.xz * 0.025) : 0.5;
			float ripple = (cam_dist < ripple_max_d) ? value_noise(wp.xz * 0.32) : 0.5;
			vec3 sand_lin = mix(vec3(0.395, 0.190, 0.068), vec3(0.475, 0.238, 0.090), sand_n * 0.7 + ripple * 0.3) * d_ratio;
			vec3 mesa_lin = mix(vec3(0.240, 0.125, 0.065), vec3(0.320, 0.180, 0.092), sand_n * 0.6 + ripple * 0.4);
			float cliff_band = smoothstep(0.15, 0.42, 1.0 - world_normal.y) * mesa_w;
			float outer_rock_w = clamp(mesa_w * 0.68 + cliff_band * 0.80, 0.0, 1.0);
			if (outer_rock_w > 0.05 && cam_dist < 2200.0) {
				bool o_zy = abs(world_normal.x) > abs(world_normal.z);
				vec2 o_side = o_zy ? wp_side_zy : wp_side_xy;
				vec2 o_dpx = o_zy ? dpx_zy : dpx_xy;
				vec2 o_dpy = o_zy ? dpy_zy : dpy_xy;
				float o_sw = smoothstep(0.88, 0.45, world_normal.y);
				float o_sc = max(0.5, pbr_layer_scales[0] * 0.75);
				vec3 om_alb; vec3 om_wn; vec4 om_ormh;
				sample_pbr_layer_biplanar(0, wp.xz / o_sc, dpx_xz / o_sc, dpy_xz / o_sc, o_side / o_sc, o_dpx / o_sc, o_dpy / o_sc, o_sw, cam_dist, true, false, cam_dist < 1400.0, world_normal, om_alb, om_wn, om_ormh);
				om_alb = clamp(om_alb * SANDSTONE_TINT, 0.0, 1.0);
				mesa_lin = mix(mesa_lin, om_alb, 0.70 * (1.0 - smoothstep(1400.0, 2200.0, cam_dist)));
				if (cam_dist < 1400.0) {
					vec3 blended_wn = normalize(mix(world_normal, om_wn, outer_rock_w * (1.0 - smoothstep(420.0, 1400.0, cam_dist))));
					view_normal = normalize((VIEW_MATRIX * vec4(blended_wn, 0.0)).xyz);
				}
			}
			vec3 outer_alb = mix(sand_lin, mesa_lin, outer_rock_w);
			alb = mix(inner_alb, outer_alb, outer_w);
			rough = mix(rough, mix(0.89, 0.85, mesa_w), outer_w);
		} else {
			alb = inner_alb;
		}
	}

	if (rtd_weather_surface.x + rtd_weather_surface.y > 0.002) {
		float dry_land = 1.0 - clamp(water_mask, 0.0, 1.0);
		float snow_in = clamp(rtd_weather_surface.y, 0.0, 1.0);
		float alt_snow = smoothstep(rtd_weather_surface.z - 90.0, rtd_weather_surface.z + 140.0, v_world_pos.y);
		float slope_snow = smoothstep(0.45, 0.82, world_normal.y);
		float crevice_fill = mix(0.65, 1.25, 1.0 - pbr_h_out);
		float snow_amt = clamp(snow_in * alt_snow * slope_snow * dry_land * crevice_fill, 0.0, 1.0);

		float wet_dist_fade = 1.0 - smoothstep(450.0, 1600.0, cam_dist);
		float wet_canopy_mask = 1.0 - clamp(veg_canopy_w * 0.72 + dense_forest_out * 0.28, 0.0, 0.88);
		float wet = clamp(rtd_weather_surface.x, 0.0, 1.0) * dry_land * (1.0 - snow_amt) * wet_dist_fade * wet_canopy_mask;
		if (wet > 0.002) {
			float flat_mask = smoothstep(0.88, 0.98, world_normal.y);
			float puddle_max_d = (terrain_quality_tier >= 1.5) ? 1600.0 : 320.0;
			float puddle = 0.0;
			if (flat_mask > 0.01 && cam_dist < puddle_max_d) {
				float puddle_n = value_noise(v_world_pos.xz * 0.18 + vec2(3.1, 7.4));
				puddle = smoothstep(0.52, 0.78, puddle_n + (0.5 - pbr_h_out) * 0.25) * flat_mask;
			}
			alb *= mix(1.0, 0.74, wet * 0.85);
			rough = mix(rough, mix(0.46, 0.14, puddle), wet);
			spec = mix(spec, 0.72, wet * puddle);
		}
		if (snow_amt > 0.002) {
			if (terrain_quality_tier >= 1.5 || cam_dist < 600.0) {
				float sn_sc = max(0.5, pbr_layer_scales[6]);
				vec3 sn_alb = textureGrad(pbr_albedo_tex, vec3(wp.xz / sn_sc, 6.0), dpx_xz / sn_sc, dpy_xz / sn_sc).rgb;
				vec4 sn_ormh = textureGrad(pbr_ormh_tex, vec3(wp.xz / sn_sc, 6.0), dpx_xz / sn_sc, dpy_xz / sn_sc);
				alb = mix(alb, sn_alb, snow_amt * 0.92);
				rough = mix(rough, sn_ormh.g, snow_amt);
				spec = mix(spec, sn_ormh.b, snow_amt * 0.65);
			} else {
				alb = mix(alb, pbr_layer_means[6], snow_amt * 0.92);
				rough = mix(rough, 0.76, snow_amt);
				spec = mix(spec, 0.52, snow_amt * 0.65);
			}
		}
	}

	if (cut_depress > 0.5) {
		alb *= 0.25;
	}
	NORMAL = view_normal;
	ALBEDO = alb;
	float base_affect = mix(0.28, 0.68, clamp(veg_canopy_w + rock_ao_boost * 0.5, 0.0, 1.0));
	vec3 bounce_gi;
	apply_sky_visibility_and_bounce(
		wp, world_normal, alb, wp.y,
		pbr_ao, base_affect,
		AO, AO_LIGHT_AFFECT, bounce_gi);
	EMISSION = emissive_add + bounce_gi;
	ROUGHNESS = rough;
	METALLIC = metal;
	SPECULAR = spec;
}
