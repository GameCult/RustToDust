shader_type spatial;
render_mode cull_back, depth_draw_opaque;

// GPU-driven Cluster-LOD v2 (24B vertex) RCGA Sion city building shader (cut-vg4b2).
// Pulls ClodVertex24 (3 x RGBA16UI texels/vert) + u8 local indices from the shared
// ClusterPageCache atlas, performs single-fetch GPU zone collapse + damage lookup
// against the global 64 x maxBldgs u_city_damage_tex, and delegates shading to
// res://sion_building_common.gdshaderinc + res://sky_visibility_common.gdshaderinc.

uniform usampler2D u_page_atlas : filter_nearest, repeat_disable;
uniform vec3 u_bounds_min = vec3(0.0);
uniform vec3 u_bounds_size = vec3(1.0);
uniform sampler2D u_tile_bounds_tex : filter_nearest, repeat_disable;
uniform bool u_has_tile_bounds = false;
uniform sampler2D u_bldg_bounds_tex : filter_nearest, repeat_disable;
uniform bool u_has_bldg_bounds = false;
uniform float u_kit_fade_start_m = 75.0;
uniform float u_kit_fade_end_m = 105.0;
uniform bool u_is_kit_stream = false;
uniform bool u_is_shadow_pass = false;

uniform sampler2D u_city_damage_tex : filter_nearest, repeat_disable;
uniform float u_has_damage_tex = 0.0;

uniform sampler2D base_dem_tex : filter_linear, repeat_disable;
uniform float has_dem_tex = 0.0;
uniform float dem_min_y = 0.0;
uniform float dem_scale_span = 0.0;
uniform float dem_grid_res = 6145.0;
uniform float map_size = 3072.0;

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

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec2 v_uv;
varying flat float v_dmg;
varying flat int v_strat_id;
varying flat int v_zone_idx;
varying flat int v_pal_id;
varying flat int v_has_win;
varying flat int v_facade_style;
varying flat int v_bldg_slot;
varying flat int v_kit_slot;
varying flat int v_is_civic;
varying flat int v_is_kit;
varying flat int v_bldg_id;
varying float v_edge_ao;
varying flat vec3 v_roof_ortho_lin;
varying flat int v_has_roof_ortho;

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

vec3 decode_oct_normal(int qx, int qy) {
	float ox = clamp(float(qx) / 127.0, -1.0, 1.0);
	float oy = clamp(float(qy) / 127.0, -1.0, 1.0);
	float nz = 1.0 - abs(ox) - abs(oy);
	if (nz < 0.0) {
		float old_ox = ox;
		ox = (1.0 - abs(oy)) * (old_ox >= 0.0 ? 1.0 : -1.0);
		oy = (1.0 - abs(old_ox)) * (oy >= 0.0 ? 1.0 : -1.0);
	}
	vec3 n = vec3(ox, oy, nz);
	float len2 = dot(n, n);
	return (len2 > 1e-12) ? (n * inversesqrt(len2)) : vec3(0.0, 1.0, 0.0);
}

uint fetch_local_index(uint page_slot, uint idx_base_texel, uint byte_idx, uint vert_count) {
	uint t_off = byte_idx >> 3u;
	uint w_off = (byte_idx >> 1u) & 3u;
	uint b_off = byte_idx & 1u;
	uvec4 t = texelFetch(u_page_atlas, ivec2(int(idx_base_texel + t_off), int(page_slot)), 0);
	uint u16 = (w_off == 0u) ? t.x : ((w_off == 1u) ? t.y : ((w_off == 2u) ? t.z : t.w));
	uint idx = (u16 >> (b_off * 8u)) & 0xFFu;
	return min(idx, vert_count - 1u);
}

vec3 fetch_vertex_pos(uint page_slot, uint base_texel, uint local_vert, uint texels_per_vert, vec3 b_min, vec3 b_size) {
	int tx = int(base_texel + local_vert * texels_per_vert);
	uvec4 raw0 = texelFetch(u_page_atlas, ivec2(tx, int(page_slot)), 0);
	return b_min + vec3(float(raw0.x), float(raw0.y), float(raw0.z)) * (1.0 / 65535.0) * b_size;
}

void vertex() {
	uint page_slot = uint(round(INSTANCE_CUSTOM.x));
	uint base_texel = uint(round(INSTANCE_CUSTOM.y));
	uint tri_count = uint(round(INSTANCE_CUSTOM.z));
	uint packed_w = uint(round(INSTANCE_CUSTOM.w));
	uint vert_count = max(1u, (packed_w >> 8u) & 0xFFu);
	uint clod_flags = (packed_w >> 16u) & 0xFFu;
	bool ccw_winding = (clod_flags & 4u) != 0u;
	uint texels_per_vert = u_is_kit_stream ? 2u : 3u;

	uint tile_idx = packed_w & 0xFFu;
	vec3 b_min = u_bounds_min;
	vec3 b_size = u_bounds_size;
	if (u_has_tile_bounds && !u_is_kit_stream) {
		int tb_x = int(tile_idx) * 2;
		b_min = texelFetch(u_tile_bounds_tex, ivec2(tb_x, 0), 0).rgb;
		b_size = texelFetch(u_tile_bounds_tex, ivec2(tb_x + 1, 0), 0).rgb;
	}

	uint vid = uint(VERTEX_ID);
	uint tri_idx = vid / 3u;
	uint corner = vid - tri_idx * 3u;

	if (tri_idx >= tri_count) {
		vec3 p0 = fetch_vertex_pos(page_slot, base_texel, 0u, texels_per_vert, b_min, b_size);
		VERTEX = p0;
		NORMAL = vec3(0.0, 1.0, 0.0);
		UV = vec2(0.0);
		v_world_pos = p0;
		v_world_normal = vec3(0.0, 1.0, 0.0);
		v_uv = vec2(0.0);
		v_dmg = 0.0;
		v_strat_id = 1;
		v_zone_idx = 0;
		v_pal_id = 0;
		v_has_win = 0;
		v_facade_style = 0;
		v_bldg_slot = 0;
		v_kit_slot = 0;
		v_is_civic = 0;
		v_is_kit = 0;
		v_bldg_id = 0;
		v_edge_ao = 1.0;
		v_roof_ortho_lin = vec3(0.0);
		v_has_roof_ortho = 0;
	} else {
		if (ccw_winding && corner != 0u) {
			corner = 3u - corner;
		}

		uint idx_base_texel = base_texel + vert_count * texels_per_vert;
		uint local_vert = fetch_local_index(page_slot, idx_base_texel, tri_idx * 3u + corner, vert_count);
		int tx = int(base_texel + local_vert * texels_per_vert);
		uvec4 raw0 = texelFetch(u_page_atlas, ivec2(tx, int(page_slot)), 0);

		// Fast shadow-pass vertex path for CityKit: Stage A already culled collapsed/hidden bays,
		// so directional shadow cascades only need quantized position (skip raw1, normal, UV, damage tex).
		if (u_is_shadow_pass && u_is_kit_stream) {
			vec3 spos = b_min + vec3(float(raw0.x), float(raw0.y), float(raw0.z)) * (1.0 / 65535.0) * b_size;
			VERTEX = spos;
			NORMAL = vec3(0.0, 1.0, 0.0);
			UV = vec2(0.0);
			v_world_pos = spos;
			v_world_normal = vec3(0.0, 1.0, 0.0);
			v_uv = vec2(0.0);
			v_dmg = 0.0;
			v_strat_id = 1;
			v_zone_idx = 0;
			v_pal_id = 0;
			v_has_win = 0;
			v_facade_style = 0;
			v_bldg_slot = 0;
			v_kit_slot = 0;
			v_is_civic = 0;
			v_is_kit = 1;
			v_bldg_id = 0;
			v_edge_ao = 1.0;
			v_roof_ortho_lin = vec3(0.0);
			v_has_roof_ortho = 0;
		} else {
		uvec4 raw1 = texelFetch(u_page_atlas, ivec2(tx + 1, int(page_slot)), 0);

		int zone_idx;
		int bldg_id_int;
		int pal_id;
		int has_win;
		int facade_style;
		int local_slot;
		int kit_slot;
		int is_civic;
		int is_kit;
		float edge_ao;
		vec3 roof_ortho_lin = vec3(0.0);
		int has_roof_ortho = 0;

		if (u_is_kit_stream) {
			uint zone_slot_packed = uint(round(COLOR.r));
			zone_idx = clamp(int(zone_slot_packed & 63u), 0, 63);
			local_slot = int((zone_slot_packed >> 6u) & 255u);
			int inst_wall_raw = int(clamp(floor(COLOR.g * 255.0 + 0.5), 0.0, 255.0));
			int inst_shutter_awning_raw = int(clamp(floor(COLOR.b * 255.0 + 0.5), 0.0, 255.0));
			bldg_id_int = max(0, int(round(COLOR.a)));

			kit_slot = int(raw1.z & 0xFFu);
			edge_ao = float((raw1.z >> 8u) & 0xFFu) * (1.0 / 255.0);
			if (kit_slot == 31) {
				pal_id = clamp(inst_wall_raw & 31, 0, 28);
			} else if (kit_slot == 30) {
				pal_id = clamp(inst_shutter_awning_raw & 31, 0, 28);
			} else if (kit_slot == 29) {
				pal_id = resolve_awning_palette((inst_shutter_awning_raw >> 5) & 7);
			} else {
				pal_id = clamp(kit_slot, 0, 28);
			}
			has_win = 0;
			is_civic = (inst_wall_raw >> 5) & 1;
			facade_style = (inst_wall_raw >> 6) & 3;
			is_kit = 1;
		} else {
			uvec4 raw2 = texelFetch(u_page_atlas, ivec2(tx + 2, int(page_slot)), 0);
			zone_idx = clamp(int(raw1.z & 0xFFu), 0, 63);
			int pal_raw = int((raw1.z >> 8u) & 0xFFu);
			bldg_id_int = int(raw2.x | (raw2.y << 16u));
			edge_ao = float(raw1.w & 0xFFu) * (1.0 / 255.0);
			local_slot = int((raw1.w >> 8u) & 0xFFu);

			is_kit = int((raw2.w >> 15u) & 1u);
			if (is_kit != 0) {
				kit_slot = pal_raw & 31;
				is_civic = (pal_raw >> 5) & 1;
				facade_style = (pal_raw >> 6) & 3;
				int wall_pal = int(raw2.w & 31u);
				int shutter_pal = int((raw2.w >> 5u) & 31u);
				int awning_choice = int((raw2.w >> 10u) & 7u);
				if (kit_slot == 31) {
					pal_id = clamp(wall_pal, 0, 28);
				} else if (kit_slot == 30) {
					pal_id = clamp(shutter_pal, 0, 28);
				} else if (kit_slot == 29) {
					pal_id = resolve_awning_palette(awning_choice);
				} else {
					pal_id = clamp(kit_slot, 0, 28);
				}
				has_win = 0;
				has_roof_ortho = 0;
			} else {
				pal_id = clamp(pal_raw & 31, 0, 28);
				has_win = (pal_raw >> 5) & 1;
				facade_style = (pal_raw >> 6) & 3;
				kit_slot = 0;
				is_civic = 0;

				uint roof555 = raw2.z;
				has_roof_ortho = ((roof555 & 0x8000u) != 0u) ? 1 : 0;
				vec3 roof_srgb = vec3(
					float((roof555 >> 10u) & 31u),
					float((roof555 >> 5u) & 31u),
					float(roof555 & 31u)
				) * (1.0 / 31.0);
				roof_ortho_lin = roof_srgb * (roof_srgb * (roof_srgb * 0.305306011 + 0.682171111) + 0.012522878);
			}
		}

		vec2 dmg_rg = vec2(0.0);
		if (u_has_damage_tex > 0.5) {
			ivec2 dmg_size = textureSize(u_city_damage_tex, 0);
			if (zone_idx < dmg_size.x && bldg_id_int < dmg_size.y) {
				dmg_rg = texelFetch(u_city_damage_tex, ivec2(zone_idx, bldg_id_int), 0).rg;
			}
		}
		uint g_byte = uint(round(dmg_rg.g * 255.0));
		// CityKit checks bit 6 (0x40 = collapsedOnly) so decomposed zones keep surviving intact sibling bays visible;
		// CityRcga checks bit 7 (0x80 = collapsed | decomposed).
		bool zone_hidden = u_is_kit_stream ? ((g_byte & 64u) != 0u) : ((g_byte & 128u) != 0u);

		if (zone_hidden) {
			vec3 p0 = fetch_vertex_pos(page_slot, base_texel, 0u, texels_per_vert, b_min, b_size);
			VERTEX = p0;
			NORMAL = vec3(0.0, 1.0, 0.0);
			UV = vec2(0.0);
			v_world_pos = p0;
			v_world_normal = vec3(0.0, 1.0, 0.0);
			v_uv = vec2(0.0);
			v_dmg = 0.0;
			v_strat_id = 1;
			v_zone_idx = 0;
			v_pal_id = 0;
			v_has_win = 0;
			v_facade_style = 0;
			v_bldg_slot = 0;
			v_kit_slot = 0;
			v_is_civic = 0;
			v_is_kit = 0;
			v_bldg_id = 0;
			v_edge_ao = 1.0;
			v_roof_ortho_lin = vec3(0.0);
			v_has_roof_ortho = 0;
		} else {
			vec3 pos = b_min + vec3(float(raw0.x), float(raw0.y), float(raw0.z)) * (1.0 / 65535.0) * b_size;

			int oct_x = int(raw0.w & 0xFFu);
			if (oct_x >= 128) oct_x -= 256;
			int oct_y = int((raw0.w >> 8u) & 0xFFu);
			if (oct_y >= 128) oct_y -= 256;
			vec3 nrm = decode_oct_normal(oct_x, oct_y);

			vec2 uv = unpackHalf2x16(raw1.x | (raw1.y << 16u));

			float dmg = dmg_rg.r;
			int strat_id = infer_stratigraphy_from_palette(pal_id);
			if (dmg > 0.002) {
				strat_id = int(g_byte & 3u);
			}

			VERTEX = pos;
			NORMAL = nrm;
			UV = uv;
			v_world_pos = (MODEL_MATRIX * vec4(pos, 1.0)).xyz;
			v_world_normal = u_is_kit_stream
				? normalize(MODEL_NORMAL_MATRIX * nrm)
				: normalize((MODEL_MATRIX * vec4(nrm, 0.0)).xyz);
			v_uv = uv;
			v_dmg = dmg;
			v_strat_id = strat_id;
			v_zone_idx = zone_idx;
			v_pal_id = pal_id;
			v_has_win = has_win;
			v_facade_style = facade_style;
			v_bldg_slot = local_slot;
			v_kit_slot = kit_slot;
			v_is_civic = is_civic;
			v_is_kit = is_kit;
			v_bldg_id = bldg_id_int;
			v_edge_ao = edge_ao;
			v_roof_ortho_lin = roof_ortho_lin;
			v_has_roof_ortho = has_roof_ortho;
		}
		}
	}
}

void fragment() {
	if (!u_is_shadow_pass) {
		if (u_is_kit_stream || v_is_kit == 1) {
			float bldg_dist = length(CAMERA_POSITION_WORLD - v_world_pos);
			if (u_has_bldg_bounds && v_bldg_id >= 0) {
				ivec2 bb_size = textureSize(u_bldg_bounds_tex, 0);
				int bx = v_bldg_id & 255;
				int by = v_bldg_id >> 8;
				if (by < bb_size.y && bx < bb_size.x) {
					vec4 bb = texelFetch(u_bldg_bounds_tex, ivec2(bx, by), 0);
					if (bb.w > 0.0) {
						bldg_dist = max(0.0, distance(CAMERA_POSITION_WORLD, bb.xyz) - bb.w);
					}
				}
			}
			float fade = clamp((bldg_dist - u_kit_fade_start_m) / max(u_kit_fade_end_m - u_kit_fade_start_m, 1e-4), 0.0, 1.0);
			float ign = fract(52.9829189 * fract(dot(FRAGCOORD.xy, vec2(0.06711056, 0.00583715))));
			if (u_is_kit_stream) {
				if (bldg_dist >= u_kit_fade_end_m || (bldg_dist > u_kit_fade_start_m && ign < fade)) {
					discard;
				}
			} else {
				if (bldg_dist <= u_kit_fade_start_m || (bldg_dist < u_kit_fade_end_m && ign >= fade)) {
					discard;
				}
			}
		}

		vec3 albedo;
		float metal;
		float rough;
		float spec;
		float surf_ao;
		vec3 surf_world_normal;
		bool custom_normal;
		vec3 emiss;
		float terrain_y;

		vec3 wn_geo = (length(v_world_normal) > 1e-4) ? normalize(v_world_normal) : vec3(0.0, 1.0, 0.0);
		eval_sion_building_fragment(
			v_world_pos,
			wn_geo,
			v_uv,
			v_pal_id,
			v_has_win,
			v_facade_style,
			v_edge_ao,
			v_zone_idx,
			v_bldg_slot,
			v_dmg,
			v_strat_id,
			true,
			CAMERA_POSITION_WORLD,
			0.0,
			v_roof_ortho_lin,
			v_has_roof_ortho,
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

		if (v_is_kit == 1) {
			apply_kit_slot_surface(
				v_world_pos,
				wn_geo,
				CAMERA_POSITION_WORLD,
				v_kit_slot,
				v_pal_id,
				v_facade_style,
				v_is_civic,
				v_edge_ao,
				0.0,
				albedo,
				metal,
				rough,
				spec,
				surf_ao,
				surf_world_normal,
				custom_normal
			);
		}

		vec3 final_wn = custom_normal ? surf_world_normal : wn_geo;
		NORMAL = normalize((VIEW_MATRIX * vec4(final_wn, 0.0)).xyz);

		if (v_is_kit == 1 && v_pal_id == 11) {
			// Preserve crisp Fresnel sky reflection on CityKit glazing beyond Medium win_max_dist (65m),
			// matching polish_final_v2 brickmap reflections on Place de la Planta & Palais du Gouvernement.
			vec3 to_cam = CAMERA_POSITION_WORLD - v_world_pos;
			float cam_dist = length(to_cam);
			float far_glass_w = smoothstep(55.0, 75.0, cam_dist) * clamp(1.0 - v_dmg, 0.0, 1.0);
			if (far_glass_w > 0.001) {
				vec3 vd = to_cam / max(cam_dist, 1e-4);
				float ndv = clamp(dot(final_wn, vd), 0.0, 1.0);
				float fres = 0.06 + 0.94 * pow(1.0 - ndv, 4.0);
				vec3 rdir = reflect(-vd, final_wn);
				float sky_g = smoothstep(-0.15, 0.45, rdir.y);
				float night_f = clamp(rtd_lighting_env.x, 0.0, 1.0);
				float overcast_dim = clamp(rtd_lighting_env.y, 0.15, 1.0);
				vec3 sky_tint = mix(vec3(0.11, 0.145, 0.185), vec3(0.22, 0.285, 0.365), sky_g) * mix(0.55, 1.0, overcast_dim);
				rough = mix(rough, min(rough, 0.12), far_glass_w);
				spec = mix(spec, max(spec, 0.72), far_glass_w);
				float refl_w = clamp(0.18 + fres * 0.65, 0.18, 0.78);
				emiss = max(emiss, sky_tint * refl_w * (1.0 - night_f) * far_glass_w);
			}
		}

		ALBEDO = albedo;
		METALLIC = metal;
		ROUGHNESS = rough;
		SPECULAR = spec;
		float bldg_ao_affect = (v_pal_id == 1) ? 0.68 : mix(0.72, 0.52, smoothstep(0.20, 0.90, v_edge_ao));
		vec3 bounce_gi;
		apply_sky_visibility_and_bounce(
			v_world_pos, final_wn, albedo, terrain_y,
			surf_ao, bldg_ao_affect,
			AO, AO_LIGHT_AFFECT, bounce_gi);
		// Unified with brickmap & kit shaders: suppress diffuse canyon-bounce glow on window glass (ARCH-V1)
		EMISSION = emiss + bounce_gi * ((v_pal_id == 11) ? 0.15 : 1.0);
	}
}
