shader_type spatial;
render_mode cull_back, depth_draw_opaque;

// GPU-instanced Cluster-LOD near-range Brokkr CityKit shader (0..102m, decomposed zones 0..inf).
// Pulls ClodVertex16 (2 x RGBA16UI texels/vert) + u8 local indices from ClusterPageCache,
// evaluates per-zone collapse/decomposition bitmask (0x40 collapsed, 0x80 decomposed),
// and fades intact bays out across 88..102m with temporal-jittered IGN over solid CityRcga v3.

uniform usampler2D u_page_atlas : filter_nearest, repeat_disable;
uniform vec3 u_bounds_min = vec3(0.0);
uniform vec3 u_bounds_size = vec3(1.0);
uniform sampler2D u_bldg_bounds_tex : filter_nearest, repeat_disable;
uniform bool u_has_bldg_bounds = false;
uniform float u_kit_fade_start_m = 88.0;
uniform float u_kit_fade_end_m = 102.0;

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
varying flat int v_facade_style;
varying flat int v_bldg_slot;
varying flat int v_kit_slot;
varying flat int v_is_civic;
varying flat float v_kit_fade;
varying float v_edge_ao;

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

void vertex() {
	uint page_slot = uint(round(INSTANCE_CUSTOM.x));
	uint base_texel = uint(round(INSTANCE_CUSTOM.y));
	uint tri_count = uint(round(INSTANCE_CUSTOM.z));
	uint packed_w = uint(round(INSTANCE_CUSTOM.w));
	uint vert_count = max(1u, (packed_w >> 8u) & 0xFFu);
	uint clod_flags = (packed_w >> 16u) & 0xFFu;
	bool ccw_winding = (clod_flags & 4u) != 0u;
	const uint texels_per_vert = 2u;

	uint vid = uint(VERTEX_ID);
	uint tri_idx = vid / 3u;
	uint corner = vid - tri_idx * 3u;

	bool hidden = (tri_idx >= tri_count);
	vec3 pos = vec3(0.0);
	vec3 nrm = vec3(0.0, 1.0, 0.0);
	vec2 uv = vec2(0.0);
	vec3 world_pos = vec3(0.0);
	int zone_idx = 0;
	int local_slot = 0;
	int pal_id = 0;
	int facade_style = 0;
	int kit_slot = 0;
	int is_civic = 0;
	float edge_ao = 1.0;
	float dmg = 0.0;
	int strat_id = 1;
	float kit_fade = 0.0;

	if (!hidden) {
		if (ccw_winding && corner != 0u) {
			corner = 3u - corner;
		}

		uint idx_base_texel = base_texel + vert_count * texels_per_vert;
		uint local_vert = fetch_local_index(page_slot, idx_base_texel, tri_idx * 3u + corner, vert_count);
		int tx = int(base_texel + local_vert * texels_per_vert);
		uvec4 raw0 = texelFetch(u_page_atlas, ivec2(tx, int(page_slot)), 0);
		uvec4 raw1 = texelFetch(u_page_atlas, ivec2(tx + 1, int(page_slot)), 0);

		uint zone_slot_packed = uint(round(COLOR.r));
		zone_idx = clamp(int(zone_slot_packed & 63u), 0, 63);
		local_slot = int((zone_slot_packed >> 6u) & 255u);
		int inst_wall_raw = int(clamp(floor(COLOR.g * 255.0 + 0.5), 0.0, 255.0));
		int inst_shutter_awning_raw = int(clamp(floor(COLOR.b * 255.0 + 0.5), 0.0, 255.0));
		int bldg_id_int = max(0, int(round(COLOR.a)));

		vec2 dmg_rg = vec2(0.0);
		if (u_has_damage_tex > 0.5) {
			ivec2 dmg_size = textureSize(u_city_damage_tex, 0);
			if (zone_idx < dmg_size.x && bldg_id_int < dmg_size.y) {
				dmg_rg = texelFetch(u_city_damage_tex, ivec2(zone_idx, bldg_id_int), 0).rg;
			}
		}
		uint g_byte = uint(round(dmg_rg.g * 255.0));
		bool zone_collapsed = (g_byte & 64u) != 0u;
		bool zone_decomposed = !zone_collapsed && ((g_byte & 128u) != 0u);

		pos = u_bounds_min + vec3(float(raw0.x), float(raw0.y), float(raw0.z)) * (1.0 / 65535.0) * u_bounds_size;
		world_pos = (MODEL_MATRIX * vec4(pos, 1.0)).xyz;

		float bldg_dist = 0.0;
		if (u_has_bldg_bounds && bldg_id_int >= 0) {
			ivec2 bb_size = textureSize(u_bldg_bounds_tex, 0);
			int bx = bldg_id_int & 255;
			int by = bldg_id_int >> 8;
			if (by < bb_size.y && bx < bb_size.x) {
				vec4 bb = texelFetch(u_bldg_bounds_tex, ivec2(bx, by), 0);
				if (bb.w > 0.0) {
					bldg_dist = max(0.0, distance(CAMERA_POSITION_WORLD, bb.xyz) - bb.w);
				} else {
					bldg_dist = length(CAMERA_POSITION_WORLD - world_pos);
				}
			}
		} else {
			bldg_dist = length(CAMERA_POSITION_WORLD - world_pos);
		}

		// Intact zones cull beyond u_kit_fade_end_m (102m); decomposed zones stay active
		// at all distances so intact sibling bays keep recessed 3D windows when CityRcga hides 0x80.
		if (zone_collapsed || (!zone_decomposed && bldg_dist >= u_kit_fade_end_m)) {
			hidden = true;
			pos = vec3(0.0);
			world_pos = vec3(0.0);
		} else {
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

			int oct_x = int(raw0.w & 0xFFu);
			if (oct_x >= 128) oct_x -= 256;
			int oct_y = int((raw0.w >> 8u) & 0xFFu);
			if (oct_y >= 128) oct_y -= 256;
			nrm = decode_oct_normal(oct_x, oct_y);
			uv = unpackHalf2x16(raw1.x | (raw1.y << 16u));

			dmg = dmg_rg.r;
			strat_id = infer_stratigraphy_from_palette(pal_id);
			if (dmg > 0.002) {
				strat_id = int(g_byte & 3u);
			}

			facade_style = (inst_wall_raw >> 6) & 3;
			is_civic = (inst_wall_raw >> 5) & 1;
			kit_fade = zone_decomposed
				? 0.0
				: clamp((bldg_dist - u_kit_fade_start_m) / max(u_kit_fade_end_m - u_kit_fade_start_m, 1e-4), 0.0, 1.0);
		}
	}

	VERTEX = pos;
	NORMAL = nrm;
	UV = uv;
	v_world_pos = world_pos;
	v_world_normal = hidden ? vec3(0.0, 1.0, 0.0) : normalize(MODEL_NORMAL_MATRIX * nrm);
	v_uv = uv;
	v_dmg = dmg;
	v_strat_id = strat_id;
	v_zone_idx = zone_idx;
	v_pal_id = pal_id;
	v_facade_style = facade_style;
	v_bldg_slot = local_slot;
	v_kit_slot = kit_slot;
	v_is_civic = is_civic;
	v_kit_fade = kit_fade;
	v_edge_ao = edge_ao;
}

void fragment() {
	if (v_kit_fade > 0.0) {
		vec2 jitter = fract(vec2(0.754877666, 0.569840291) * (TIME * 60.0)) * 32.0;
		float ign = fract(52.9829189 * fract(dot(FRAGCOORD.xy + jitter, vec2(0.06711056, 0.00583715))));
		if (ign < v_kit_fade) {
			discard;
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
	eval_sion_building_fragment_core(
		v_world_pos,
		wn_geo,
		v_uv,
		v_pal_id,
		0,
		v_facade_style,
		v_edge_ao,
		v_zone_idx,
		v_bldg_slot,
		v_dmg,
		v_strat_id,
		true,
		CAMERA_POSITION_WORLD,
		0.0,
		vec3(0.0),
		0,
		v_kit_slot,
		v_is_civic,
		true,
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

	vec3 final_wn = custom_normal ? surf_world_normal : wn_geo;
	NORMAL = normalize((VIEW_MATRIX * vec4(final_wn, 0.0)).xyz);

	if (v_pal_id == 11) {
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
	EMISSION = emiss + bounce_gi * ((v_pal_id == 11) ? 0.15 : 1.0);
}
