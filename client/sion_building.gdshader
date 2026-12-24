shader_type spatial;
render_mode cull_back, depth_draw_opaque;

// Watertight Sion CGA destructible building shader (Cut 19b-1).
// Delegates all shared PBR, Abandoned Dark Interior Mapping, weathering, and stratigraphy
// evaluation to res://sion_building_common.gdshaderinc (single authority).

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
varying float v_edge_ao;
varying flat vec3 v_roof_ortho_lin;
varying flat int v_has_roof_ortho;

#include "res://sky_visibility_common.gdshaderinc"
#include "res://sion_building_common.gdshaderinc"

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_uv = UV;
	v_zone_idx = int(clamp(floor(COLOR.r * 255.0 + 0.5), 0.0, 63.0));
	int pal_raw = int(clamp(floor(COLOR.g * 255.0 + 0.5), 0.0, 255.0));
	v_pal_id = clamp(pal_raw & 31, 0, 28);
	v_has_win = (pal_raw >> 5) & 1;
	v_facade_style = (pal_raw >> 6) & 3;
	v_edge_ao = clamp(COLOR.b, 0.0, 1.0);
	v_bldg_slot = int(clamp(floor(COLOR.a * 255.0 + 0.5), 0.0, 255.0));
	int uv2_rg = int(clamp(floor(UV2.x * 1023.0 + 0.5), 0.0, 1023.0));
	int uv2_bh = int(clamp(floor(UV2.y * 63.0 + 0.5), 0.0, 63.0));
	v_has_roof_ortho = uv2_bh & 1;
	vec3 roof_srgb = vec3(
		float((uv2_rg >> 5) & 31) / 31.0,
		float(uv2_rg & 31) / 31.0,
		float((uv2_bh >> 1) & 31) / 31.0
	);
	v_roof_ortho_lin = roof_srgb * (roof_srgb * (roof_srgb * 0.305306011 + 0.682171111) + 0.012522878);
}

void fragment() {
	float dmg = 0.0;
	int strat_id = infer_stratigraphy_from_palette(v_pal_id);
	if (has_damage_tex > 0.5) {
		vec2 dmg_uv = vec2((float(v_zone_idx) + 0.5) / 64.0, (float(v_bldg_slot) + 0.5) / 256.0);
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

	vec3 wn_geo = normalize(v_world_normal);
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
		dmg,
		strat_id,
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

	vec3 final_wn = custom_normal ? surf_world_normal : wn_geo;
	if (custom_normal) {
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
