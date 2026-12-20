shader_type spatial;
render_mode cull_back, depth_draw_opaque;

// Instanced Sion Brokkr modular architectural kit shader (Cut 40b1).
// Reads per-instance zone/palette/shutter/awning/slot from INSTANCE_CUSTOM and substitutes
// semantic material slots (31=wall_primary, 30=shutter_primary, 29=awning_primary) before
// delegating to res://sion_building_common.gdshaderinc (single PBR + interior-mapping authority).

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

global uniform vec4 rtd_weather_surface;
global uniform vec4 rtd_lighting_env;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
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
	if (choice == 6) return 18; // classic cream canvas (instead of raw steel on Old Town cafes)
	return 27;                  // swiss accent yellow
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize(MODEL_NORMAL_MATRIX * NORMAL);
	v_uv = UV;

	v_zone_idx = int(clamp(floor(INSTANCE_CUSTOM.r * 255.0 + 0.5), 0.0, 63.0));
	int inst_wall_raw = int(clamp(floor(INSTANCE_CUSTOM.g * 255.0 + 0.5), 0.0, 255.0));
	int inst_shutter_awning_raw = int(clamp(floor(INSTANCE_CUSTOM.b * 255.0 + 0.5), 0.0, 255.0));
	v_bldg_slot = int(clamp(floor(INSTANCE_CUSTOM.a * 255.0 + 0.5), 0.0, 63.0));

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
	v_is_civic = (inst_wall_raw >> 5) & 1; // Bit 5 is unused on kits (v_has_win is always 0)
	v_facade_style = (inst_wall_raw >> 6) & 3;
	v_kit_slot = mesh_pal_id;
	v_edge_ao = clamp(COLOR.b, 0.0, 1.0);
}

void fragment() {
	float dmg = 0.0;
	int strat_id = infer_stratigraphy_from_palette(v_pal_id);
	bool enable_dmg = has_damage_tex > 0.5;
	if (enable_dmg) {
		vec2 dmg_uv = vec2((float(v_zone_idx) + 0.5) / 64.0, (float(v_bldg_slot) + 0.5) / 64.0);
		vec2 dmg_rg = textureLod(damage_tex, dmg_uv, 0.0).rg;
		dmg = dmg_rg.r;
		if (dmg > 0.002) {
			strat_id = int(clamp(floor(dmg_rg.g * 3.0 + 0.5), 0.0, 3.0));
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

	eval_sion_building_fragment(
		v_world_pos,
		normalize(v_world_normal),
		v_uv,
		v_pal_id,
		v_has_win,
		v_facade_style,
		v_edge_ao,
		v_zone_idx,
		v_bldg_slot,
		dmg,
		strat_id,
		enable_dmg,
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

	if (custom_normal) {
		NORMAL = normalize((VIEW_MATRIX * vec4(surf_world_normal, 0.0)).xyz);
	}

	// Clean semantic kit slot overrides (zero collision with roof slate pal 16, timber pal 14, or floodlights pal 21!)
	float kit_cam_dist = length(v_world_pos - CAMERA_POSITION_WORLD);
	vec3 wn_safe = (length(v_world_normal) > 1e-4) ? normalize(v_world_normal) : vec3(0.0, 1.0, 0.0);
	if (v_kit_slot == 30 && v_facade_style <= 1) {
		// Historic Swiss painted wooden louvered shutters: crisp differentiated hues (never crushed black timber or roof slate)
		vec3 sh_col;
		if (v_pal_id == 12) {
			sh_col = vec3(0.088, 0.220, 0.112); // Alpine forest green
		} else if (v_pal_id == 13) {
			sh_col = vec3(0.32, 0.068, 0.060);  // Sion burgundy terracotta red
		} else if (v_pal_id == 16) {
			sh_col = vec3(0.21, 0.30, 0.41);    // Iconic Rue du Grand-Pont slate blue-grey
		} else if (v_pal_id == 14) {
			sh_col = vec3(0.155, 0.095, 0.056); // Warm dark walnut wood
		} else if (v_pal_id == 24) {
			sh_col = vec3(0.095, 0.102, 0.112); // Architectural charcoal
		} else {
			sh_col = albedo;
		}
		float slat_fade = 1.0 - smoothstep(28.0, 80.0, kit_cam_dist);
		float slat = 0.5 + 0.5 * sin(v_world_pos.y * 105.0);
		float rail = step(0.92, abs(sin(v_world_pos.y * 2.2)));
		sh_col *= mix(1.0, mix(0.80 + 0.28 * slat, 1.06, rail * 0.5), slat_fade);
		albedo = sh_col * mix(0.72, 1.04, v_edge_ao);
		metal = 0.02;
		rough = 0.68;
		spec = 0.44;
	} else if (v_kit_slot == 18 && v_facade_style <= 1) {
		// Crisp painted ivory-white window casements & mullions contrasting cleanly against colored plaster
		albedo = vec3(0.70, 0.68, 0.63) * mix(0.76, 1.04, v_edge_ao);
		metal = 0.00;
		rough = 0.76;
		spec = 0.42;
	} else if (v_kit_slot == 29 && v_facade_style <= 1) {
		// Historic Swiss canvas shopfront awnings with subtle 22 cm woven stripes
		vec3 aw_col = albedo;
		if (v_pal_id == 16) aw_col = vec3(0.16, 0.24, 0.34);
		else if (v_pal_id == 14) aw_col = vec3(0.19, 0.11, 0.065);
		else if (v_pal_id == 18) aw_col = vec3(0.66, 0.62, 0.54);
		else if (v_pal_id == 27) aw_col = vec3(0.78, 0.52, 0.06);
		float stripe_fade = 1.0 - smoothstep(25.0, 75.0, kit_cam_dist);
		float stripe_u = dot(v_world_pos.xz, vec2(wn_safe.z, -wn_safe.x));
		float stripe = step(0.5, fract(stripe_u / 0.22));
		aw_col = mix(aw_col, mix(aw_col, vec3(0.74, 0.71, 0.64), 0.38), stripe * stripe_fade * 0.55);
		albedo = aw_col * mix(0.72, 1.04, v_edge_ao);
		metal = 0.00;
		rough = 0.86;
		spec = 0.28;
	} else if (v_is_civic == 1 && (v_kit_slot == 10 || v_kit_slot == 0)) {
		// Civic buildings: slightly crisper dressed pale Valais limestone surrounds & plinths
		albedo = mix(albedo, vec3(0.56, 0.54, 0.49) * mix(0.74, 1.04, v_edge_ao), 0.35);
		rough = mix(rough, 0.82, 0.30);
	}

	ALBEDO = albedo;
	METALLIC = metal;
	ROUGHNESS = rough;
	SPECULAR = spec;
	vec3 bounce_gi;
	apply_sky_visibility_and_bounce(
		v_world_pos, wn_safe, albedo, terrain_y,
		surf_ao, (v_pal_id == 1) ? 0.55 : 0.25,
		AO, AO_LIGHT_AFFECT, bounce_gi);
	EMISSION = emiss + bounce_gi;
}
