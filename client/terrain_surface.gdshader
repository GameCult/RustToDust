shader_type spatial;
render_mode cull_back, depth_draw_opaque;

uniform sampler2D base_dem_tex : filter_linear, repeat_disable;
uniform sampler2D base_surface_tex : source_color, filter_linear_mipmap, repeat_disable;
uniform sampler2D base_mask_tex : filter_linear_mipmap, repeat_disable;
uniform sampler2D outer_dem_tex : filter_linear, repeat_disable;
uniform sampler2D outer_mask_tex : filter_linear_mipmap, repeat_disable;
uniform sampler2D delta_height_tex : filter_linear, repeat_disable;
uniform sampler2D delta_albedo_tex : source_color, filter_linear, repeat_disable;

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
uniform float inner_span = 384.0;
uniform float tex_size = 388.0;
uniform float gutter_center = 2.5;
uniform float is_sion = 0.0;
uniform float tile_quads = 192.0;
uniform vec4 neighbor_quads = vec4(192.0, 192.0, 192.0, 192.0); // (-X, +X, -Z, +Z)
uniform float use_instance_data = 0.0;

global uniform vec4 rtd_weather_surface;

varying vec3 v_world_pos;
varying vec4 v_leaf_info; // x=originX, y=originZ, z=leafSize, w=hasDelta(1 or 0)
varying vec3 v_outer_normal;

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

vec2 to_baked_uv(vec2 mesh_uv) {
	return (mesh_uv * inner_span + gutter_center) / tex_size;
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

// Synthesize Saharan linear dune ridges, transverse wind ripples, and distant flat-topped mesas
void eval_desert_outer(vec2 world_xz, out float out_h, out float out_mesa_w) {
	vec2 rot_p = vec2(world_xz.x * 0.84 + world_xz.y * 0.54, -world_xz.x * 0.54 + world_xz.y * 0.84);
	float warp = (fbm3(world_xz * 0.0014) - 0.5) * 180.0;
	float ridge_phase = (rot_p.x + warp) * 0.011;
	float s_wave = sin(ridge_phase);
	// Asymmetric windward / slip-face profile
	float dune_ridge = pow(0.5 + 0.5 * s_wave, 1.65) * 14.5 - 3.0;
	float dune_amp = 0.55 + 0.65 * value_noise(world_xz * 0.00055 + vec2(4.2, 9.1));
	float trans_ripple = sin((rot_p.y + warp * 0.35) * 0.032) * 1.8;

	// Sporadic distant ironstone mesa plateaus beyond 1050m
	vec2 cell = floor(world_xz / 920.0);
	float cell_h = hash21(cell + vec2(17.3, 41.9));
	vec2 cell_off = (vec2(hash21(cell + 1.7), hash21(cell + 8.3)) - 0.5) * 320.0;
	vec2 m_rel = world_xz - (cell + 0.5) * 920.0 - cell_off;
	float m_rad = 150.0 + cell_h * 110.0;
	float m_dist = length(m_rel * vec2(1.0, 1.35)) / m_rad;
	float mesa_env = 1.0 - smoothstep(0.62, 1.05, m_dist);
	float mesa_enable = step(0.76, cell_h) * smoothstep(950.0, 1500.0, max(abs(world_xz.x), abs(world_xz.y)));
	float mesa_h = mesa_enable * mesa_env * (24.0 + cell_h * 18.0);

	out_mesa_w = mesa_enable * clamp(1.0 - smoothstep(0.58, 1.02, m_dist), 0.0, 1.0);
	out_h = dune_ridge * dune_amp + trans_ripple + mesa_h;
}

float sample_world_height(vec2 world_xz, vec2 mesh_uv, float has_delta) {
	float half_arena = map_size * 0.5;
	vec2 over = max(abs(world_xz) - vec2(half_arena), vec2(0.0));
	float border_dist = length(over);

	if (is_sion > 0.5) {
		if (border_dist <= 0.0) {
			float base_h = sample_sion_inner_dem_fast(world_xz);
			float edge_dist = half_arena - max(abs(world_xz.x), abs(world_xz.y));
			float taper = smoothstep(0.0, 8.0, edge_dist);
			float delta_h = has_delta > 0.5 ? textureLod(delta_height_tex, to_baked_uv(mesh_uv), 0.0).r * taper : 0.0;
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
			float delta_h = textureLod(delta_height_tex, to_baked_uv(mesh_uv), 0.0).r;
			float edge_dist = half_arena - max(abs(world_xz.x), abs(world_xz.y));
			float taper = smoothstep(0.0, 8.0, edge_dist);
			return clamp(mix(edge_h, delta_h, taper), height_min, height_max);
		}
		return clamp(edge_h, height_min, height_max);
	}
	float base_edge_h = sample_desert_edge_dem(world_xz);
	float outer_disp;
	float unused_mw;
	eval_desert_outer(world_xz, outer_disp, unused_mw);
	float w = smoothstep(0.0, 96.0, border_dist);
	return clamp(base_edge_h + outer_disp * w, outer_height_min, outer_height_max);
}

float sample_total_height_fast(vec2 world_xz, vec2 mesh_uv, float has_delta) {
	float half_arena = map_size * 0.5;
	vec2 over = max(abs(world_xz) - vec2(half_arena), vec2(0.0));
	float border_dist = length(over);
	if (is_sion > 0.5) {
		if (border_dist <= 0.0) {
			float base_h = sample_sion_inner_dem_fast(world_xz);
			float edge_dist = half_arena - max(abs(world_xz.x), abs(world_xz.y));
			float taper = smoothstep(0.0, 8.0, edge_dist);
			float delta_h = has_delta > 0.5 ? textureLod(delta_height_tex, to_baked_uv(mesh_uv), 0.0).r * taper : 0.0;
			return clamp(base_h + delta_h, height_min, height_max);
		}
		if (has_outer_dem > 0.5) {
			float base_h = sample_sion_inner_dem_fast(world_xz);
			float outer_h = sample_sion_outer_dem(world_xz);
			float w = smoothstep(0.0, 32.0, border_dist);
			return clamp(mix(base_h, outer_h, w), outer_height_min, outer_height_max);
		}
		return clamp(sample_sion_inner_dem_fast(world_xz), height_min, height_max);
	}
	if (border_dist <= 0.0) {
		float edge_h = sample_desert_edge_dem(world_xz);
		if (has_delta > 0.5) {
			float delta_h = textureLod(delta_height_tex, to_baked_uv(mesh_uv), 0.0).r;
			float edge_dist = half_arena - max(abs(world_xz.x), abs(world_xz.y));
			float taper = smoothstep(0.0, 8.0, edge_dist);
			return clamp(mix(edge_h, delta_h, taper), height_min, height_max);
		}
		return clamp(edge_h, height_min, height_max);
	}
	float base_edge_h = sample_desert_edge_dem(world_xz);
	float outer_disp;
	float unused_mw;
	eval_desert_outer(world_xz, outer_disp, unused_mw);
	float w = smoothstep(0.0, 96.0, border_dist);
	return clamp(base_edge_h + outer_disp * w, outer_height_min, outer_height_max);
}

float resolve_edge_nq(float self_quads, int k) {
	return k > 0 ? max(1.0, self_quads / exp2(float(k))) : self_quads;
}

float sample_edge_snapped_height(
	vec2 leaf_origin,
	float leaf_size,
	float leaf_quads,
	vec2 uv,
	vec4 nq_vec,
	float has_delta
) {
	if (uv.x < 0.0005 && nq_vec.x < leaf_quads - 0.5) {
		float nq = nq_vec.x;
		float t = uv.y * nq;
		float i0 = floor(t);
		float u0 = i0 / nq;
		float u1 = min(1.0, (i0 + 1.0) / nq);
		return mix(
			sample_world_height(leaf_origin + vec2(0.0, u0) * leaf_size, vec2(0.0, u0), has_delta),
			sample_world_height(leaf_origin + vec2(0.0, u1) * leaf_size, vec2(0.0, u1), has_delta),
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
			sample_world_height(leaf_origin + vec2(1.0, u0) * leaf_size, vec2(1.0, u0), has_delta),
			sample_world_height(leaf_origin + vec2(1.0, u1) * leaf_size, vec2(1.0, u1), has_delta),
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
			sample_world_height(leaf_origin + vec2(u0, 0.0) * leaf_size, vec2(u0, 0.0), has_delta),
			sample_world_height(leaf_origin + vec2(u1, 0.0) * leaf_size, vec2(u1, 0.0), has_delta),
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
			sample_world_height(leaf_origin + vec2(u0, 1.0) * leaf_size, vec2(u0, 1.0), has_delta),
			sample_world_height(leaf_origin + vec2(u1, 1.0) * leaf_size, vec2(u1, 1.0), has_delta),
			t - i0
		);
	}
	return sample_world_height(leaf_origin + uv * leaf_size, uv, has_delta);
}

void vertex() {
	float leaf_size;
	vec2 leaf_origin;
	float leaf_quads;
	vec4 nq_vec;
	float morph_start;
	float morph_inv_range;
	float has_delta;

	if (use_instance_data > 0.5) {
		leaf_size = length(MODEL_MATRIX[0].xz);
		leaf_origin = MODEL_MATRIX[3].xz - vec2(0.5 * leaf_size);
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
		leaf_size = tile_size;
		leaf_origin = vec2(tile_origin_x, tile_origin_z);
		leaf_quads = tile_quads;
		nq_vec = neighbor_quads;
		morph_start = 0.0;
		morph_inv_range = 0.0;
		has_delta = 1.0;
	}

	vec2 use_uv = UV;
	if (morph_inv_range > 1e-6) {
		float interior_mask = step(0.001, UV.x) * step(UV.x, 0.999) * step(0.001, UV.y) * step(UV.y, 0.999);
		vec2 raw_xz = leaf_origin + UV * leaf_size;
		float cam_dist_xz = length(raw_xz - CAMERA_POSITION_WORLD.xz);
		float morph_t = clamp((cam_dist_xz - morph_start) * morph_inv_range, 0.0, 1.0) * interior_mask;
		vec2 grid_idx = floor(UV * leaf_quads + 0.5);
		vec2 odd_mask = mod(grid_idx, 2.0);
		use_uv = (grid_idx - odd_mask * morph_t) / leaf_quads;
		VERTEX.x = use_uv.x - 0.5;
		VERTEX.z = use_uv.y - 0.5;
	}

	float h = sample_edge_snapped_height(leaf_origin, leaf_size, leaf_quads, use_uv, nq_vec, has_delta);
	VERTEX.y += h;
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_leaf_info = vec4(leaf_origin.x, leaf_origin.y, leaf_size, has_delta);

	v_outer_normal = vec3(0.0, 1.0, 0.0);
	if (is_sion > 0.5) {
		float half_arena = map_size * 0.5;
		vec2 leaf_center = leaf_origin + vec2(0.5 * leaf_size);
		float v_bdist = length(max(abs(v_world_pos.xz) - vec2(half_arena), vec2(0.0)));
		if (has_outer_dem > 0.5 && (v_bdist > 0.0 || max(abs(leaf_center.x), abs(leaf_center.y)) > half_arena)) {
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
		} else if (length(v_world_pos - CAMERA_POSITION_WORLD) >= 110.0) {
			float inner_step = 2.0;
			float max_idx = dem_grid_res - 1.0;
			vec2 dem_uv = ((clamp(v_world_pos.xz, vec2(-half_arena), vec2(half_arena)) + half_arena) / map_size * max_idx + 0.5) / dem_grid_res;
			float dem_step = (inner_step / map_size * max_idx) / dem_grid_res;
			float bC = textureLod(base_dem_tex, dem_uv, 0.0).r * dem_scale_span;
			float bR = textureLod(base_dem_tex, dem_uv + vec2(dem_step, 0.0), 0.0).r * dem_scale_span;
			float bU = textureLod(base_dem_tex, dem_uv + vec2(0.0, dem_step), 0.0).r * dem_scale_span;
			v_outer_normal = normalize(vec3(bC - bR, inner_step, bC - bU));
		}
	}
}

void fragment() {
	float has_delta = v_leaf_info.w;
	float leaf_size = v_leaf_info.z;
	vec2 leaf_origin = v_leaf_info.xy;
	vec2 leaf_uv = clamp((v_world_pos.xz - leaf_origin) / leaf_size, 0.0, 1.0);

	float half_arena = map_size * 0.5;
	float border_dist = length(max(abs(v_world_pos.xz) - vec2(half_arena), vec2(0.0)));

	vec3 cam_d = CAMERA_POSITION_WORLD - v_world_pos;
	float dist2 = dot(cam_d, cam_d);
	float cam_dist = sqrt(dist2);

	vec4 mat = has_delta > 0.5 ? texture(delta_height_tex, to_baked_uv(leaf_uv)) : vec4(0.0, 0.88, 0.0, 0.0);
	float scorch = clamp(mat.b, 0.0, 1.0);
	float delta_mask = clamp(mat.a, 0.0, 1.0);
	float crater_w = smoothstep(-0.08, -0.35, mat.r);
	vec3 delta_alb = (has_delta > 0.5 && (delta_mask > 0.002 || is_sion <= 0.5))
		? texture(delta_albedo_tex, to_baked_uv(leaf_uv)).rgb
		: vec3(0.434, 0.214, 0.078);

	// World-space finite-difference normal
	vec3 world_normal;
	if (is_sion > 0.5) {
		if (border_dist <= 0.001 || has_outer_dem <= 0.5) {
			bool has_scar = has_delta > 0.5 && abs(mat.r) > 0.005 && dist2 < 40000.0;
			if (dist2 < 19600.0 || has_scar) {
				float world_step = 0.5;
				float max_idx = dem_grid_res - 1.0;
				vec2 dem_uv = ((v_world_pos.xz + half_arena) / map_size * max_idx + 0.5) / dem_grid_res;
				float dem_step = (world_step / map_size * max_idx) / dem_grid_res;
				float bC = textureLod(base_dem_tex, dem_uv, 0.0).r * dem_scale_span;
				float bR = textureLod(base_dem_tex, dem_uv + vec2(dem_step, 0.0), 0.0).r * dem_scale_span;
				float bU = textureLod(base_dem_tex, dem_uv + vec2(0.0, dem_step), 0.0).r * dem_scale_span;
				if (has_scar) {
					float uv_step = world_step / leaf_size;
					float dC = mat.r;
					float dR = textureLod(delta_height_tex, to_baked_uv(leaf_uv + vec2(uv_step, 0.0)), 0.0).r;
					float dU = textureLod(delta_height_tex, to_baked_uv(leaf_uv + vec2(0.0, uv_step)), 0.0).r;
					world_normal = normalize(vec3((bC + dC) - (bR + dR), world_step, (bC + dC) - (bU + dU)));
				} else {
					world_normal = normalize(vec3(bC - bR, world_step, bC - bU));
				}
			} else {
				world_normal = normalize(v_outer_normal);
			}
		} else {
			world_normal = normalize(v_outer_normal);
		}
	} else {
		if (border_dist <= 0.001) {
			float world_step = 0.5;
			float uv_step = world_step / leaf_size;
			float hC = sample_total_height_fast(v_world_pos.xz, leaf_uv, has_delta);
			float hR = sample_total_height_fast(v_world_pos.xz + vec2(world_step, 0.0), leaf_uv + vec2(uv_step, 0.0), has_delta);
			float hU = sample_total_height_fast(v_world_pos.xz + vec2(0.0, world_step), leaf_uv + vec2(0.0, uv_step), has_delta);
			world_normal = normalize(vec3(hC - hR, world_step, hC - hU));
		} else {
			float d_step = clamp(cam_dist * 0.008, 2.0, 16.0);
			float nw = smoothstep(0.0, 48.0, border_dist);
			float hL; float hR; float hD; float hU;
			float unused_mw;
			eval_desert_outer(v_world_pos.xz - vec2(d_step, 0.0), hL, unused_mw);
			eval_desert_outer(v_world_pos.xz + vec2(d_step, 0.0), hR, unused_mw);
			eval_desert_outer(v_world_pos.xz - vec2(0.0, d_step), hD, unused_mw);
			eval_desert_outer(v_world_pos.xz + vec2(0.0, d_step), hU, unused_mw);
			float wL = smoothstep(0.0, 96.0, length(max(abs(v_world_pos.xz - vec2(d_step, 0.0)) - vec2(half_arena), vec2(0.0))));
			float wR = smoothstep(0.0, 96.0, length(max(abs(v_world_pos.xz + vec2(d_step, 0.0)) - vec2(half_arena), vec2(0.0))));
			float wD = smoothstep(0.0, 96.0, length(max(abs(v_world_pos.xz - vec2(0.0, d_step)) - vec2(half_arena), vec2(0.0))));
			float wU = smoothstep(0.0, 96.0, length(max(abs(v_world_pos.xz + vec2(0.0, d_step)) - vec2(half_arena), vec2(0.0))));
			vec3 n_out = normalize(vec3(hL * wL - hR * wR, 2.0 * d_step, hD * wD - hU * wU));
			if (nw < 0.999) {
				float e_step = 6.0;
				vec2 edge_p = clamp(v_world_pos.xz, vec2(-half_arena + e_step), vec2(half_arena - e_step));
				float eL = sample_desert_edge_dem(edge_p - vec2(e_step, 0.0));
				float eR = sample_desert_edge_dem(edge_p + vec2(e_step, 0.0));
				float eD = sample_desert_edge_dem(edge_p - vec2(0.0, e_step));
				float eU = sample_desert_edge_dem(edge_p + vec2(0.0, e_step));
				vec3 n_in = normalize(vec3(eL - eR, 2.0 * e_step, eD - eU));
				world_normal = normalize(mix(n_in, n_out, nw));
			} else {
				world_normal = n_out;
			}
		}
	}
	vec3 view_normal = normalize((VIEW_MATRIX * vec4(world_normal, 0.0)).xyz);

	vec3 alb;
	float rough = clamp(mat.g, 0.35, 1.0);
	float spec = 0.40;
	float metal = 0.02;
	vec3 emissive_add = vec3(0.0);
	float water_mask = 0.0;

	if (is_sion > 0.5) {
		vec3 inner_alb = vec3(0.0);
		float inner_rough = 0.85;
		float inner_spec = 0.40;
		float inner_metal = 0.02;
		float inner_water = 0.0;

		if (border_dist < 140.0 || has_outer_dem <= 0.5) {
			vec2 clamped_xz = clamp(v_world_pos.xz, vec2(-half_arena), vec2(half_arena));
			vec2 world_uv = (clamped_xz + half_arena) / map_size;
			vec3 base_col = texture(base_surface_tex, world_uv).rgb;
			vec4 cls = texture(base_mask_tex, world_uv);
			inner_alb = mix(base_col, delta_alb, delta_mask);

			float water_w = smoothstep(0.28, 0.68, cls.a);
			float land_sum = max(0.001, cls.r + cls.g + cls.b);
			float w_rock = cls.r / land_sum;
			float w_grass = cls.g / land_sum;
			float w_asph = cls.b / land_sum;

			float is_paver = (cls.b >= 0.30 && cls.b < 0.72 && cls.g < 0.15)
				? clamp(smoothstep(0.28, 0.36, cls.b) * (1.0 - smoothstep(0.68, 0.76, cls.b)) * (1.0 - smoothstep(0.10, 0.18, cls.g)), 0.0, 1.0)
				: 0.0;
			float is_asphalt = smoothstep(0.68, 0.78, cls.b);

			float macro_n = 0.5;
			float macro_fade = 0.0;
			if (dist2 < 14400.0 && border_dist <= 0.0) {
				macro_n = value_noise(v_world_pos.xz * 0.28);
				macro_fade = 1.0 - smoothstep(95.0, 120.0, cam_dist);
			}
			float macro = (macro_n - 0.5) * 0.12 * macro_fade;
			float base_land_rgh = w_rock * 0.84 + w_grass * 0.82 + w_asph * mix(0.72, 0.79, is_paver);
			float land_rgh = base_land_rgh;
			float grit = 0.0;

			if (dist2 < 2025.0 && water_w < 0.98 && border_dist <= 0.0) {
				float micro_fade = 1.0 - smoothstep(20.0, 45.0, cam_dist);
				grit = (hash21(floor(v_world_pos.xz * 8.0)) - 0.5) * 0.065 * micro_fade;
				float freq = (is_paver > 0.35) ? 9.5 : ((w_asph > 0.45) ? 15.0 : ((w_grass > 0.45) ? 6.5 : 3.8));
				float n_det = value_noise(v_world_pos.xz * freq);
				float alb_detail = mix(0.84, 1.16, n_det);
				land_rgh = mix(base_land_rgh - 0.12, base_land_rgh + 0.10, n_det);
				if (is_paver > 0.35) {
					// Subtle 0.65m concrete/stone paver slab joint grid on sidewalks, courtyards & plazas
					vec2 p_cell = fract(v_world_pos.xz / 0.65);
					float p_seam = 1.0 - smoothstep(0.0, 0.055, min(min(p_cell.x, 1.0 - p_cell.x), min(p_cell.y, 1.0 - p_cell.y)));
					alb_detail *= mix(1.0, 0.88, p_seam * is_paver);
					land_rgh = mix(land_rgh, 0.88, p_seam * 0.4 * is_paver);
				} else if (w_asph > 0.35 && is_asphalt > 0.35) {
					float damp_patch = smoothstep(0.60, 0.82, macro_n);
					land_rgh = mix(land_rgh, 0.52, damp_patch * 0.50 * w_asph * is_asphalt);
				}
				inner_alb = clamp(inner_alb * mix(1.0, alb_detail, micro_fade * 0.72), 0.0, 1.0);
			}

			inner_alb = clamp(inner_alb * (1.0 + macro * 1.4 + grit * 1.6), 0.0, 1.0) * (1.0 - 0.34 * scorch);
			land_rgh = mix(land_rgh, rough, delta_mask);
			land_rgh = mix(land_rgh, 0.94, clamp(crater_w + scorch * 0.5, 0.0, 1.0));

			// Animated downstream SSR Rhone river water inside playable arena
			if (water_w > 0.01) {
				vec3 water_wn = vec3(0.0, 1.0, 0.0);
				float crest = 0.5;
				if (dist2 < 25600.0) {
					float water_fade = 1.0 - smoothstep(70.0, 160.0, cam_dist);
					vec2 flow_p = v_world_pos.xz * 0.42 - vec2(-0.59, 0.81) * (TIME * 0.48);
					float w0 = value_noise(flow_p);
					float wx = value_noise(flow_p + vec2(0.18, 0.0)) - w0;
					float wz = value_noise(flow_p + vec2(0.0, 0.18)) - w0;
					vec2 w_grad = vec2(wx, wz) * (0.12 * water_w * water_fade);
					water_wn = normalize(vec3(-w_grad.x, 1.0, -w_grad.y));
					crest = w0;
				}
				vec3 water_vn = normalize((VIEW_MATRIX * vec4(water_wn, 0.0)).xyz);
				view_normal = normalize(mix(view_normal, water_vn, water_w * 0.96 * (1.0 - smoothstep(0.0, 140.0, border_dist))));
				vec3 deep_rhone = vec3(0.020, 0.060, 0.074) * mix(0.88, 1.14, crest);
				inner_alb = mix(inner_alb, deep_rhone, water_w * 0.92);
			}

			inner_rough = mix(land_rgh, 0.06, water_w);
			inner_spec = mix(0.40, 0.88, water_w);
			inner_metal = mix(0.02, 0.04, water_w);
			inner_water = water_w;
		}

		if (border_dist > 0.001 && has_outer_dem > 0.5) {
			float outer_w = smoothstep(0.0, 140.0, border_dist);
			vec2 outer_uv = clamp((v_world_pos.xz + outer_size * 0.5) / outer_size, 0.0, 1.0);
			vec4 om = texture(outer_mask_tex, outer_uv);

			float o_water = 1.0 - smoothstep(0.14, 0.46, om.a);
			float o_snow = smoothstep(0.54, 0.86, om.a);
			float canopy_n = (cam_dist < 3000.0) ? value_noise(v_world_pos.xz * 0.048) : 0.5;
			float slope_steep = clamp(1.0 - world_normal.y, 0.0, 1.0);

			// Vibrant Section 6.5 dark-emerald Alpine pine/spruce woodland canopy vs lush Rhone valley meadow & alpine pasture
			float dense_forest = smoothstep(0.62, 0.85, om.g);
			vec3 conifer_dark = vec3(0.005, 0.026, 0.005);
			vec3 conifer_mid = vec3(0.009, 0.038, 0.007);
			vec3 forest_col = mix(conifer_dark, conifer_mid, canopy_n);
			vec3 valley_pasture = mix(vec3(0.024, 0.104, 0.011), vec3(0.032, 0.128, 0.014), canopy_n);
			vec3 high_pasture = mix(vec3(0.018, 0.080, 0.009), vec3(0.025, 0.100, 0.012), canopy_n);
			vec3 pasture_col = mix(valley_pasture, high_pasture, smoothstep(25.0, 180.0, v_world_pos.y));
			vec3 veg_col = mix(pasture_col, forest_col, dense_forest);

			// Cool grey-blue Valais limestone / gneiss rock (forest polygons shield moderate slopes from rock wash)
			float strata = 0.5 + 0.5 * sin(v_world_pos.y * 0.19 + canopy_n * 3.8);
			vec3 rock_col = mix(vec3(0.14, 0.16, 0.19), vec3(0.25, 0.27, 0.29), strata * 0.65 + canopy_n * 0.35);

			// Outer valley settlements, roads, A9 highway
			vec3 town_col = mix(vec3(0.09, 0.10, 0.11), vec3(0.17, 0.17, 0.18), canopy_n);

			// Blend vegetation, rock, urban, snow, water
			vec3 o_alb = mix(pasture_col, veg_col, clamp(om.g * 1.45, 0.0, 1.0));
			float auto_cliff = smoothstep(0.24, 0.46, slope_steep) * (1.0 - dense_forest * 0.88);
			float rock_w = clamp(max(om.r * (1.0 - dense_forest * 0.45), auto_cliff), 0.0, 1.0);
			o_alb = mix(o_alb, rock_col, rock_w);
			o_alb = mix(o_alb, town_col, clamp(om.b * 0.86, 0.0, 1.0) * (1.0 - rock_w * 0.72) * (1.0 - dense_forest * 0.85));

			// Sharp snow/glacier contrast above ~2100m ASL
			vec3 snow_col = mix(vec3(0.76, 0.81, 0.88), vec3(0.88, 0.91, 0.96), canopy_n);
			float snow_hold = smoothstep(0.45, 0.74, world_normal.y);
			float snow_blend = clamp(o_snow * snow_hold, 0.0, 1.0);
			o_alb = mix(o_alb, snow_col, snow_blend * 0.94);

			vec3 outer_water_col = vec3(0.020, 0.060, 0.074);
			o_alb = mix(o_alb, outer_water_col, o_water * 0.92);

			float o_rough = mix(mix(0.92, 0.56, snow_blend), 0.08, o_water);
			float o_spec = mix(0.08, 0.86, o_water);

			alb = mix(inner_alb, o_alb, outer_w);
			rough = mix(inner_rough, o_rough, outer_w);
			spec = mix(inner_spec, o_spec, outer_w);
			metal = mix(inner_metal, 0.03, outer_w);
			water_mask = mix(inner_water, o_water, outer_w);
		} else {
			alb = inner_alb;
			rough = inner_rough;
			spec = inner_spec;
			metal = inner_metal;
			water_mask = inner_water;
		}

		// Continuous Alpine Rayleigh depth layering across both inner and outer terrain beyond 1800 m
		if (has_outer_dem > 0.5 && cam_dist > 1800.0) {
			float ray_d = cam_dist - 1800.0;
			float alt_att = exp(-max(0.0, v_world_pos.y) / 2200.0);
			float ray_w = clamp(1.0 - exp(-ray_d * 0.000068 * (0.62 + 0.38 * alt_att)), 0.0, 0.80);
			vec3 alpine_blue = mix(vec3(0.13, 0.27, 0.60), vec3(0.24, 0.45, 0.80), clamp(v_world_pos.y / 2400.0, 0.0, 1.0));
			alb *= (1.0 - ray_w * 0.68);
			emissive_add = alpine_blue * (ray_w * 0.62);
		}
	} else {
		// Desert
		float grain = (hash21(floor(v_world_pos.xz * 4.0)) - 0.5) * 0.045;
		vec3 inner_alb = clamp(delta_alb * (1.0 + grain * 1.4), 0.0, 1.0) * (1.0 - 0.30 * scorch);
		if (border_dist > 0.0) {
			float outer_w = smoothstep(0.0, 96.0, border_dist);
			float unused_h;
			float mesa_w;
			eval_desert_outer(v_world_pos.xz, unused_h, mesa_w);
			float sand_n = fbm3(v_world_pos.xz * 0.025);
			float ripple = value_noise(v_world_pos.xz * 0.32);
			// Linear sRGB->linear match to DesertAlbedoClear (0.69, 0.50, 0.31) and Mesa (0.48, 0.25, 0.17)
			vec3 sand_lin = mix(vec3(0.395, 0.190, 0.068), vec3(0.475, 0.238, 0.090), sand_n * 0.7 + ripple * 0.3);
			vec3 mesa_lin = mix(vec3(0.185, 0.048, 0.023), vec3(0.245, 0.072, 0.036), ripple);
			float cliff_band = smoothstep(0.15, 0.42, 1.0 - world_normal.y) * mesa_w;
			vec3 outer_alb = mix(sand_lin, mesa_lin, clamp(mesa_w * 0.65 + cliff_band * 0.75, 0.0, 1.0));
			alb = mix(inner_alb, outer_alb, outer_w);
			rough = mix(0.91, 0.87, mesa_w);
		} else {
			alb = inner_alb;
		}
	}

	if (rtd_weather_surface.x + rtd_weather_surface.y > 0.002) {
		float dry_land = 1.0 - clamp(water_mask, 0.0, 1.0);
		float snow_in = clamp(rtd_weather_surface.y, 0.0, 1.0);
		float alt_snow = smoothstep(rtd_weather_surface.z - 90.0, rtd_weather_surface.z + 140.0, v_world_pos.y);
		float slope_snow = smoothstep(0.45, 0.82, world_normal.y);
		float snow_amt = clamp(snow_in * alt_snow * slope_snow * dry_land, 0.0, 1.0);

		float wet = clamp(rtd_weather_surface.x, 0.0, 1.0) * dry_land * (1.0 - snow_amt);
		if (wet > 0.002) {
			float flat_mask = smoothstep(0.88, 0.98, world_normal.y);
			float puddle_n = value_noise(v_world_pos.xz * 0.18 + vec2(3.1, 7.4));
			float puddle = smoothstep(0.52, 0.78, puddle_n) * flat_mask;
			alb *= mix(1.0, 0.72, wet * 0.85);
			rough = mix(rough, mix(0.42, 0.14, puddle), wet);
			spec = mix(spec, 0.72, wet * puddle);
		}
		if (snow_amt > 0.002) {
			alb = mix(alb, vec3(0.78, 0.82, 0.88), snow_amt * 0.92);
			rough = mix(rough, 0.78, snow_amt);
		}
	}

	NORMAL = view_normal;
	ALBEDO = alb;
	EMISSION = emissive_add;
	ROUGHNESS = rough;
	METALLIC = metal;
	SPECULAR = spec;
}
