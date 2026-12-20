shader_type spatial;
render_mode cull_back, depth_draw_opaque, depth_less;

// Instanced Sion Brokkr 2-level sparse 8^3 brickmap DDA shader (Cut 51a).
// Raycasts per-bay 12-triangle CW proxy AABBs via coarse 16 cm grid + mip-tiered 2/4/8 cm
// brick pool, writes exact Reverse-Z DEPTH, decodes Cigolle-2014 octahedral smooth normals,
// resolves semantic palette slots (31/30/29/civic) from INSTANCE_CUSTOM, and delegates
// shading to res://sion_building_common.gdshaderinc (single PBR + weather authority).

uniform sampler3D coarse_grid_tex : filter_nearest, repeat_disable;
uniform sampler3D brick_pool_tex : filter_nearest_mipmap, repeat_disable;
uniform vec3 brick_bounds_min = vec3(-1.26, -0.01, -0.46);
uniform vec3 brick_bounds_max = vec3(1.30, 3.19, 0.18);
uniform ivec3 coarse_dims = ivec3(16, 20, 4);
uniform float voxel_size = 0.02;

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

uniform sampler2DArray pbr_albedo_tex : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray pbr_normal_tex : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray pbr_ormh_tex : filter_linear_mipmap_anisotropic, repeat_enable;
uniform vec3 pbr_layer_means[10];
uniform float pbr_layer_scales[10];
uniform float has_pbr_array = 0.0;
uniform float building_quality_tier = 1.0;

global uniform vec4 rtd_weather_surface;
global uniform vec4 rtd_lighting_env;

varying vec3 v_local_pos;
varying flat vec3 v_cam_local;
varying flat vec3 v_ortho_rd_local;
varying flat vec3 v_model_x;
varying flat vec3 v_model_y;
varying flat vec3 v_model_z;
varying flat vec3 v_model_t;
varying flat ivec4 v_inst_ids;  // x=zone_idx, y=bldg_slot, z=is_civic, w=facade_style
varying flat ivec4 v_inst_pals; // x=wall_pal, y=shutter_pal, z=awning_pal, w=0

#include "res://sky_visibility_common.gdshaderinc"
#include "res://sion_building_common.gdshaderinc"

int resolve_awning_palette(int choice) {
	if (choice == 0) return 13; // burgundy red
	if (choice == 1) return 12; // forest green
	if (choice == 2) return 16; // dark slate
	if (choice == 3) return 14; // heritage brown
	if (choice == 4) return 24; // charcoal
	if (choice == 5) return 2;  // warm ochre
	if (choice == 6) return 18; // classic cream canvas
	return 27;                  // swiss accent yellow
}

vec3 oct_decode(vec2 f) {
	f = f * 2.0 - 1.0;
	vec3 n = vec3(f.x, f.y, 1.0 - abs(f.x) - abs(f.y));
	float t = max(-n.z, 0.0);
	n.x += (n.x >= 0.0) ? -t : t;
	n.y += (n.y >= 0.0) ? -t : t;
	return normalize(n);
}

void vertex() {
	mat4 inv_model = inverse(MODEL_MATRIX);
	v_local_pos = VERTEX;
	v_cam_local = (inv_model * vec4(INV_VIEW_MATRIX[3].xyz, 1.0)).xyz;
	v_ortho_rd_local = normalize((inv_model * vec4(-INV_VIEW_MATRIX[2].xyz, 0.0)).xyz);

	v_model_x = MODEL_MATRIX[0].xyz;
	v_model_y = MODEL_MATRIX[1].xyz;
	v_model_z = MODEL_MATRIX[2].xyz;
	v_model_t = MODEL_MATRIX[3].xyz;

	int zone_idx = int(clamp(floor(INSTANCE_CUSTOM.r * 255.0 + 0.5), 0.0, 63.0));
	int inst_wall_raw = int(clamp(floor(INSTANCE_CUSTOM.g * 255.0 + 0.5), 0.0, 255.0));
	int inst_shutter_awning_raw = int(clamp(floor(INSTANCE_CUSTOM.b * 255.0 + 0.5), 0.0, 255.0));
	int bldg_slot = int(clamp(floor(INSTANCE_CUSTOM.a * 255.0 + 0.5), 0.0, 63.0));

	v_inst_ids = ivec4(zone_idx, bldg_slot, (inst_wall_raw >> 5) & 1, (inst_wall_raw >> 6) & 3);
	v_inst_pals = ivec4(
		clamp(inst_wall_raw & 31, 0, 28),
		clamp(inst_shutter_awning_raw & 31, 0, 28),
		resolve_awning_palette((inst_shutter_awning_raw >> 5) & 7),
		0
	);
}

void fragment() {
	bool is_ortho = PROJECTION_MATRIX[3][3] > 0.5;
	vec3 ro;
	vec3 rd;
	if (is_ortho) {
		rd = normalize(v_ortho_rd_local);
		ro = v_local_pos - rd * 20.0;
	} else {
		ro = v_cam_local;
		rd = normalize(v_local_pos - ro);
	}

	vec3 safe_rd = vec3(
		abs(rd.x) < 1e-6 ? (rd.x >= 0.0 ? 1e-6 : -1e-6) : rd.x,
		abs(rd.y) < 1e-6 ? (rd.y >= 0.0 ? 1e-6 : -1e-6) : rd.y,
		abs(rd.z) < 1e-6 ? (rd.z >= 0.0 ? 1e-6 : -1e-6) : rd.z
	);
	vec3 inv_rd = 1.0 / safe_rd;

	vec3 t0 = (brick_bounds_min - ro) * inv_rd;
	vec3 t1 = (brick_bounds_max - ro) * inv_rd;
	vec3 t_small = min(t0, t1);
	vec3 t_big = max(t0, t1);
	float t_near = max(max(t_small.x, t_small.y), t_small.z);
	float t_far = min(min(t_big.x, t_big.y), t_big.z);
	float t_start = max(0.0, t_near);

	if (t_far <= t_start) {
		discard;
	}

	int mip = 1;
	if (!is_ortho) {
		vec3 approx_local = ro + rd * t_start;
		vec3 approx_world = v_model_x * approx_local.x + v_model_y * approx_local.y + v_model_z * approx_local.z + v_model_t;
		float entry_dist = length(approx_world - CAMERA_POSITION_WORLD);
		mip = (entry_dist < 32.0) ? 0 : ((entry_dist < 75.0) ? 1 : 2);
	}
	int brick_dim = 8 >> mip;
	float coarse_size = voxel_size * 8.0;
	float fine_size = coarse_size / float(brick_dim);

	float t_entry_sample = mix(t_start, t_far, 1e-4);
	vec3 c_pos = (ro + rd * t_entry_sample - brick_bounds_min) / coarse_size;
	ivec3 c_cell = clamp(ivec3(floor(c_pos)), ivec3(0), coarse_dims - ivec3(1));
	ivec3 step_dir = ivec3(sign(safe_rd));
	vec3 t_delta_c = abs(inv_rd) * coarse_size;
	vec3 next_bound_c = (vec3(c_cell) + vec3(greaterThan(step_dir, ivec3(0)))) * coarse_size + brick_bounds_min;
	vec3 t_max_c = max((next_bound_c - ro) * inv_rd, vec3(t_start));

	vec3 t_delta_f = abs(inv_rd) * fine_size;
	vec3 step_pos_offset = vec3(greaterThan(step_dir, ivec3(0)));

	bool hit = false;
	float hit_t = t_start;
	vec4 hit_vox = vec4(0.0);
	int hit_mat_id = 255;

	int max_coarse_steps = coarse_dims.x + coarse_dims.y + coarse_dims.z;
	int max_fine_steps = brick_dim * 3;
	float t_c_cur = t_start;
	for (int cs = 0; cs < max_coarse_steps; cs++) {
		if (any(lessThan(c_cell, ivec3(0))) || any(greaterThanEqual(c_cell, coarse_dims)) || t_c_cur >= t_far) {
			break;
		}
		float t_c_next = min(t_far, min(min(t_max_c.x, t_max_c.y), t_max_c.z));
		vec4 coarse_val = texelFetch(coarse_grid_tex, c_cell, 0);
		if (coarse_val.a > 0.5 && t_c_next > t_c_cur) {
			ivec3 brick_coord = ivec3(round(coarse_val.rgb * 255.0));
			vec3 brick_bmin = brick_bounds_min + vec3(c_cell) * coarse_size;
			float t_f_sample = mix(t_c_cur, t_c_next, 1e-4);
			vec3 f_pos = (ro + rd * t_f_sample - brick_bmin) / fine_size;
			ivec3 f_cell = clamp(ivec3(floor(f_pos)), ivec3(0), ivec3(brick_dim - 1));
			vec3 next_bound_f = (vec3(f_cell) + step_pos_offset) * fine_size + brick_bmin;
			vec3 t_max_f = max((next_bound_f - ro) * inv_rd, vec3(t_c_cur));

			ivec3 pool_base = brick_coord * brick_dim;
			float t_f_cur = t_c_cur;
			for (int fs = 0; fs < max_fine_steps; fs++) {
				if (any(lessThan(f_cell, ivec3(0))) || any(greaterThanEqual(f_cell, ivec3(brick_dim))) || t_f_cur >= t_c_next) {
					break;
				}
				vec4 vox = texelFetch(brick_pool_tex, pool_base + f_cell, mip);
				int mat_id = int(round(vox.a * 255.0));
				if (mat_id <= 31) {
					hit = true;
					hit_t = t_f_cur;
					hit_vox = vox;
					hit_mat_id = mat_id;
					break;
				}
				if (t_max_f.x < t_max_f.y) {
					if (t_max_f.x < t_max_f.z) {
						t_f_cur = t_max_f.x;
						f_cell.x += step_dir.x;
						t_max_f.x += t_delta_f.x;
					} else {
						t_f_cur = t_max_f.z;
						f_cell.z += step_dir.z;
						t_max_f.z += t_delta_f.z;
					}
				} else {
					if (t_max_f.y < t_max_f.z) {
						t_f_cur = t_max_f.y;
						f_cell.y += step_dir.y;
						t_max_f.y += t_delta_f.y;
					} else {
						t_f_cur = t_max_f.z;
						f_cell.z += step_dir.z;
						t_max_f.z += t_delta_f.z;
					}
				}
			}
			if (hit) {
				break;
			}
		}

		if (t_max_c.x < t_max_c.y) {
			if (t_max_c.x < t_max_c.z) {
				t_c_cur = t_max_c.x;
				c_cell.x += step_dir.x;
				t_max_c.x += t_delta_c.x;
			} else {
				t_c_cur = t_max_c.z;
				c_cell.z += step_dir.z;
				t_max_c.z += t_delta_c.z;
			}
		} else {
			if (t_max_c.y < t_max_c.z) {
				t_c_cur = t_max_c.y;
				c_cell.y += step_dir.y;
				t_max_c.y += t_delta_c.y;
			} else {
				t_c_cur = t_max_c.z;
				c_cell.z += step_dir.z;
				t_max_c.z += t_delta_c.z;
			}
		}
	}

	if (!hit) {
		discard;
	}

	vec3 hit_local = ro + rd * hit_t;
	vec3 hit_world = v_model_x * hit_local.x + v_model_y * hit_local.y + v_model_z * hit_local.z + v_model_t;
	vec4 clip_pos = PROJECTION_MATRIX * VIEW_MATRIX * vec4(hit_world, 1.0);
	DEPTH = clip_pos.z / clip_pos.w;

	if (is_ortho) {
		ALBEDO = vec3(0.0);
	} else {
		vec3 local_n = oct_decode(hit_vox.rg);
		vec3 inv_scale_sq = 1.0 / max(vec3(dot(v_model_x, v_model_x), dot(v_model_y, v_model_y), dot(v_model_z, v_model_z)), vec3(1e-6));
		vec3 hit_world_normal = normalize(
			v_model_x * (local_n.x * inv_scale_sq.x) +
			v_model_y * (local_n.y * inv_scale_sq.y) +
			v_model_z * (local_n.z * inv_scale_sq.z)
		);
		float edge_ao = clamp(hit_vox.b, 0.25, 1.0);

		vec3 box_extent = max(brick_bounds_max - brick_bounds_min, vec3(0.01));
		vec2 hit_uv = clamp((hit_local.xy - brick_bounds_min.xy) / box_extent.xy, vec2(0.0), vec2(1.0));

		int resolved_pal;
		if (hit_mat_id == 31) {
			resolved_pal = v_inst_pals.x;
		} else if (hit_mat_id == 30) {
			resolved_pal = v_inst_pals.y;
		} else if (hit_mat_id == 29) {
			resolved_pal = v_inst_pals.z;
		} else {
			resolved_pal = clamp(hit_mat_id, 0, 28);
		}

		int zone_idx = v_inst_ids.x;
		int bldg_slot = v_inst_ids.y;
		int is_civic = v_inst_ids.z;
		int facade_style = v_inst_ids.w;

		vec3 albedo;
		float metal;
		float rough;
		float spec;
		float surf_ao;
		vec3 surf_world_normal;
		bool custom_normal;
		vec3 emiss;
		float terrain_y;

		eval_sion_building_fragment(
			hit_world,
			hit_world_normal,
			hit_uv,
			resolved_pal,
			0,
			facade_style,
			edge_ao,
			zone_idx,
			bldg_slot,
			0.0,
			infer_stratigraphy_from_palette(resolved_pal),
			false,
			CAMERA_POSITION_WORLD,
			albedo,
			metal,
			rough,
			spec,
			surf_ao,
			surf_world_normal,
			custom_normal,
			emiss,
			terrain_y
		);

		vec3 final_wn = custom_normal ? surf_world_normal : hit_world_normal;
		NORMAL = normalize((VIEW_MATRIX * vec4(final_wn, 0.0)).xyz);

		float kit_cam_dist = length(hit_world - CAMERA_POSITION_WORLD);
		if (hit_mat_id == 30 && facade_style <= 1) {
			vec3 sh_col;
			if (resolved_pal == 12) {
				sh_col = vec3(0.088, 0.220, 0.112);
			} else if (resolved_pal == 13) {
				sh_col = vec3(0.32, 0.068, 0.060);
			} else if (resolved_pal == 16) {
				sh_col = vec3(0.21, 0.30, 0.41);
			} else if (resolved_pal == 14) {
				sh_col = vec3(0.155, 0.095, 0.056);
			} else if (resolved_pal == 24) {
				sh_col = vec3(0.095, 0.102, 0.112);
			} else {
				sh_col = albedo;
			}
			float slat_fade = 1.0 - smoothstep(28.0, 80.0, kit_cam_dist);
			float slat = 0.5 + 0.5 * sin(hit_world.y * 105.0);
			float rail = step(0.92, abs(sin(hit_world.y * 2.2)));
			sh_col *= mix(1.0, mix(0.80 + 0.28 * slat, 1.06, rail * 0.5), slat_fade);
			albedo = sh_col * mix(0.72, 1.04, edge_ao);
			metal = 0.02;
			rough = 0.68;
			spec = 0.44;
		} else if (hit_mat_id == 18 && facade_style <= 1) {
			albedo = vec3(0.70, 0.68, 0.63) * mix(0.76, 1.04, edge_ao);
			metal = 0.00;
			rough = 0.76;
			spec = 0.42;
		} else if (hit_mat_id == 29 && facade_style <= 1) {
			vec3 aw_col = albedo;
			if (resolved_pal == 16) aw_col = vec3(0.16, 0.24, 0.34);
			else if (resolved_pal == 14) aw_col = vec3(0.19, 0.11, 0.065);
			else if (resolved_pal == 18) aw_col = vec3(0.66, 0.62, 0.54);
			else if (resolved_pal == 27) aw_col = vec3(0.78, 0.52, 0.06);
			float stripe_fade = 1.0 - smoothstep(25.0, 75.0, kit_cam_dist);
			float stripe_u = dot(hit_world.xz, vec2(hit_world_normal.z, -hit_world_normal.x));
			float stripe = step(0.5, fract(stripe_u / 0.22));
			aw_col = mix(aw_col, mix(aw_col, vec3(0.74, 0.71, 0.64), 0.38), stripe * stripe_fade * 0.55);
			albedo = aw_col * mix(0.72, 1.04, edge_ao);
			metal = 0.00;
			rough = 0.86;
			spec = 0.28;
		} else if (is_civic == 1 && (hit_mat_id == 10 || hit_mat_id == 0)) {
			albedo = mix(albedo, vec3(0.56, 0.54, 0.49) * mix(0.74, 1.04, edge_ao), 0.35);
			rough = mix(rough, 0.82, 0.30);
		}

		ALBEDO = albedo;
		METALLIC = metal;
		ROUGHNESS = rough;
		SPECULAR = spec;
		vec3 bounce_gi;
		apply_sky_visibility_and_bounce(
			hit_world, hit_world_normal, albedo, terrain_y,
			surf_ao, (resolved_pal == 1) ? 0.55 : 0.25,
			AO, AO_LIGHT_AFFECT, bounce_gi);
		EMISSION = emiss + bounce_gi;
	}
}
