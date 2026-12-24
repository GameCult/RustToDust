shader_type spatial;
render_mode cull_disabled, depth_draw_opaque;

// Falling Brokkr modular architectural kit shader (Cut 68b).
// Shares sion_building_common.gdshaderinc with static kits while evaluating materials in
// locked assembly-rest coordinates and shading hollow interiors as darkened masonry.

uniform sampler2D damage_tex : filter_nearest, repeat_disable;
uniform float has_damage_tex = 0.0;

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

uniform bool use_local_space_coords = true;
uniform vec3 chunk_rest_offset = vec3(0.0);
uniform vec3 assembly_live_pos = vec3(0.0);
uniform mat3 assembly_inv_rot = mat3(1.0);

global uniform vec4 rtd_weather_surface;
global uniform vec4 rtd_lighting_env;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec3 v_rest_pos;
varying vec3 v_rest_normal;
varying vec2 v_uv;
varying flat int v_zone_idx;
varying flat int v_pal_id;
varying flat int v_has_win;
varying flat int v_facade_style;
varying flat int v_bldg_slot;
varying flat int v_kit_slot;
varying flat int v_is_civic;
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

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize(MODEL_NORMAL_MATRIX * NORMAL);
	v_rest_pos = use_local_space_coords
		? (chunk_rest_offset + assembly_inv_rot * (v_world_pos - assembly_live_pos))
		: v_world_pos;
	v_rest_normal = use_local_space_coords
		? normalize(assembly_inv_rot * v_world_normal)
		: v_world_normal;
	v_uv = UV;

	v_zone_idx = int(clamp(floor(INSTANCE_CUSTOM.r * 255.0 + 0.5), 0.0, 63.0));
	int inst_wall_raw = int(clamp(floor(INSTANCE_CUSTOM.g * 255.0 + 0.5), 0.0, 255.0));
	int inst_shutter_awning_raw = int(clamp(floor(INSTANCE_CUSTOM.b * 255.0 + 0.5), 0.0, 255.0));
	v_bldg_slot = int(clamp(floor(INSTANCE_CUSTOM.a * 255.0 + 0.5), 0.0, 255.0));

	int mesh_pal_raw = int(clamp(floor(COLOR.g * 255.0 + 0.5), 0.0, 255.0));
	int mesh_pal_id = mesh_pal_raw & 31;

	int resolved_pal;
	if (mesh_pal_id == 31) {
		resolved_pal = clamp(inst_wall_raw & 31, 0, 28);
	} else if (mesh_pal_id == 30) {
		resolved_pal = clamp(inst_shutter_awning_raw & 31, 0, 28);
	} else if (mesh_pal_id == 29) {
		resolved_pal = resolve_awning_palette((inst_shutter_awning_raw >> 5) & 7);
	} else {
		resolved_pal = clamp(mesh_pal_id, 0, 28);
	}

	v_pal_id = resolved_pal;
	v_has_win = 0;
	v_is_civic = (inst_wall_raw >> 5) & 1;
	v_facade_style = (inst_wall_raw >> 6) & 3;
	v_kit_slot = mesh_pal_id;
	v_edge_ao = clamp(COLOR.b, 0.0, 1.0);
}

void fragment() {
	vec3 albedo;
	float metal;
	float rough;
	float spec;
	float surf_ao;
	vec3 surf_world_normal;
	bool custom_normal;
	vec3 emiss;
	float terrain_y;

	vec3 wn_safe = (length(v_world_normal) > 1e-4) ? normalize(v_world_normal) : vec3(0.0, 1.0, 0.0);
	vec3 wp_eval = use_local_space_coords ? v_rest_pos : v_world_pos;
	vec3 wn_eval = use_local_space_coords
		? ((length(v_rest_normal) > 1e-4) ? normalize(v_rest_normal) : vec3(0.0, 1.0, 0.0))
		: wn_safe;
	vec3 cam_eval = use_local_space_coords
		? (chunk_rest_offset + assembly_inv_rot * (CAMERA_POSITION_WORLD - assembly_live_pos))
		: CAMERA_POSITION_WORLD;

	eval_sion_building_fragment(
		wp_eval,
		wn_eval,
		v_uv,
		v_pal_id,
		v_has_win,
		v_facade_style,
		v_edge_ao,
		v_zone_idx,
		v_bldg_slot,
		0.0,
		0,
		false,
		cam_eval,
		0.0,
		vec3(0.0),
		0,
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

	apply_kit_slot_surface(
		wp_eval,
		wn_eval,
		cam_eval,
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

	vec3 final_wn = custom_normal
		? (use_local_space_coords ? normalize(transpose(assembly_inv_rot) * surf_world_normal) : surf_world_normal)
		: wn_safe;

	if (!FRONT_FACING) {
		albedo *= 0.42;
		rough = 0.96;
		metal = 0.0;
		spec = 0.18;
		final_wn = -final_wn;
	}

	if (custom_normal || !FRONT_FACING) {
		NORMAL = normalize((VIEW_MATRIX * vec4(final_wn, 0.0)).xyz);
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
	EMISSION = emiss + bounce_gi;
}
