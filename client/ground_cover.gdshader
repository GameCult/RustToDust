shader_type spatial;
render_mode cull_disabled, depth_draw_opaque;

// Camera-ring GPU alpine grass & scrub groundcover (Cut 13f-2).
// Placed on a world-snapped 1.15m forward-biased grid around camera; strictly masked off buildings,
// asphalt, craters, steep cliffs, and Rhone water.

global uniform sampler3D rtd_flow_field;
global uniform vec3 rtd_flow_origin;
global uniform vec3 rtd_flow_inv_extent;

uniform sampler2D base_dem_tex : filter_linear, repeat_disable;
uniform sampler2D base_surface_tex : source_color, filter_linear_mipmap, repeat_disable;
uniform sampler2D base_mask_tex : filter_linear_mipmap, repeat_disable;
uniform sampler2D bldg_excl_tex : filter_linear, repeat_disable;
uniform sampler2D delta_height_tex : filter_linear, repeat_disable;

uniform vec2 cam_fwd_xz = vec2(0.0, -1.0);

uniform float dem_min_y = 0.0;
uniform float dem_scale_span = 0.0;
uniform float dem_grid_res = 6145.0;
uniform float map_size = 3072.0;

uniform float has_delta_tex = 0.0;
uniform float tile_origin_x = 0.0;
uniform float tile_origin_z = 0.0;
uniform float tile_size = 192.0;
uniform float inner_span = 384.0;
uniform float tex_size = 388.0;
uniform float gutter_center = 2.5;

varying vec2 v_world_uv;
varying float v_tip;
varying float v_rand;

vec2 hash22(vec2 p) {
	return vec2(
		fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453123),
		fract(sin(dot(p, vec2(269.5, 183.3))) * 43758.5453123)
	);
}

float hash21(vec2 p) {
	return fract(sin(dot(p, vec2(419.2, 371.9))) * 43758.5453123);
}

float sample_dem_y(vec2 xz) {
	float max_idx = dem_grid_res - 1.0;
	vec2 dem_uv = ((xz + map_size * 0.5) / map_size * max_idx + 0.5) / dem_grid_res;
	return dem_min_y + textureLod(base_dem_tex, clamp(dem_uv, vec2(0.0), vec2(1.0)), 0.0).r * dem_scale_span;
}

void vertex() {
	vec2 raw_cell_xz = (MODEL_MATRIX * vec4(0.0, 0.0, 0.0, 1.0)).xz;
	vec2 cell_id = floor(raw_cell_xz / 1.15 + 0.5);
	vec2 rnd2 = hash22(cell_id);
	vec2 cell_xz = raw_cell_xz + (rnd2 - 0.5) * 1.10;

	vec2 to_cell = cell_xz - CAMERA_POSITION_WORLD.xz;
	float cam_dist2 = dot(to_cell, to_cell);
	float fwd_dot = dot(to_cell, cam_fwd_xz);
	vec2 right_xz = vec2(-cam_fwd_xz.y, cam_fwd_xz.x);
	float side_dot = abs(dot(to_cell, right_xz));
	float in_bounds = step(abs(cell_xz.x), map_size * 0.492) * step(abs(cell_xz.y), map_size * 0.492);

	bool culled = (in_bounds < 0.5) || (cam_dist2 > 1936.0) || (fwd_dot < -4.0) || (side_dot > max(6.0, fwd_dot * 1.15 + 5.0));
	float total_scale = 0.0;
	float grass_mask = 0.0;
	float delta_h = 0.0;
	float ground_y = 0.0;
	float rnd_rot = 0.0;
	float rnd_scale = 0.0;
	vec2 world_uv = (cell_xz + map_size * 0.5) / map_size;

	if (!culled) {
		vec2 clamped_uv = clamp(world_uv, vec2(0.0), vec2(1.0));
		vec4 mask = textureLod(base_mask_tex, clamped_uv, 0.0);
		float excl = textureLod(bldg_excl_tex, clamped_uv, 0.0).r;

		grass_mask = smoothstep(0.28, 0.55, mask.g)
			* (1.0 - smoothstep(0.08, 0.24, mask.b))
			* (1.0 - smoothstep(0.04, 0.15, mask.a))
			* (1.0 - smoothstep(0.45, 0.72, mask.r))
			* (1.0 - smoothstep(0.15, 0.65, excl));

		if (grass_mask > 0.02) {
			if (has_delta_tex > 0.5) {
				vec2 tile_uv = (cell_xz - vec2(tile_origin_x, tile_origin_z)) / tile_size;
				if (tile_uv.x >= 0.0 && tile_uv.x <= 1.0 && tile_uv.y >= 0.0 && tile_uv.y <= 1.0) {
					vec2 baked_uv = (tile_uv * inner_span + gutter_center) / tex_size;
					delta_h = textureLod(delta_height_tex, baked_uv, 0.0).r;
				}
			}
			float crater_kill = 1.0 - smoothstep(0.04, 0.16, abs(delta_h));
			if (crater_kill > 0.02) {
				ground_y = sample_dem_y(cell_xz);
				float hx = sample_dem_y(cell_xz + vec2(0.75, 0.0)) - ground_y;
				float hz = sample_dem_y(cell_xz + vec2(0.0, 0.75)) - ground_y;
				float terrain_ny = inversesqrt(1.0 + (hx * hx + hz * hz) * 1.7778);
				float slope_keep = smoothstep(0.60, 0.80, terrain_ny);

				float cam_dist = sqrt(cam_dist2);
				float dist_scale = 1.0 - smoothstep(32.0, 44.0, cam_dist);
				rnd_rot = hash21(cell_id + vec2(19.3, 7.1));
				rnd_scale = hash21(cell_id + vec2(43.7, 13.9));
				total_scale = grass_mask * crater_kill * slope_keep * dist_scale * mix(0.72, 1.38, rnd_scale);
			}
		}
	}

	if (total_scale <= 0.02) {
		VERTEX = vec3(0.0);
		NORMAL = vec3(0.0, 1.0, 0.0);
		v_world_uv = vec2(0.0);
		v_tip = 0.0;
		v_rand = 0.0;
	} else {
		float tip = COLOR.r;
		float blade_phase = COLOR.g;
		float ang = rnd_rot * 6.2831853;
		float ca = cos(ang);
		float sa = sin(ang);

		vec3 local_p = VERTEX;
		local_p.xz *= mix(0.85, 1.25, rnd_scale);
		local_p.y *= total_scale;
		vec3 rot_p = vec3(
			local_p.x * ca - local_p.z * sa,
			local_p.y,
			local_p.x * sa + local_p.z * ca
		);

		vec3 base_world = vec3(cell_xz.x, ground_y + delta_h - 0.03, cell_xz.y);
		vec3 vert_world = base_world + rot_p;

		// Wind bend driven by ambient Alpine breeze + global rtd_flow_field blast/wake
		float wind_phase = rnd_rot * 6.2831853 + blade_phase * 2.5 + dot(cell_xz, vec2(0.22, 0.17));
		float gust = sin(TIME * 1.9 + wind_phase) * 0.08 + sin(TIME * 4.3 + wind_phase * 1.7) * 0.035;
		vec2 wind_dir = vec2(0.82, -0.57);
		vec2 bend_xz = wind_dir * gust * tip * tip * total_scale;

		vec3 flow_uv = (base_world - rtd_flow_origin) * rtd_flow_inv_extent;
		if (all(greaterThan(flow_uv, vec3(0.0))) && all(lessThan(flow_uv, vec3(1.0)))) {
			vec4 flow_s = textureLod(rtd_flow_field, flow_uv, 0.0);
			bend_xz += flow_s.xz * (0.04 + flow_s.a * 0.14) * tip * tip;
		}
		vert_world.xz += bend_xz;

		VERTEX = vert_world - vec3(raw_cell_xz.x, 0.0, raw_cell_xz.y);
		NORMAL = normalize(vec3(
			NORMAL.x * ca - NORMAL.z * sa,
			NORMAL.y,
			NORMAL.x * sa + NORMAL.z * ca
		));
		v_world_uv = clamp(world_uv, vec2(0.0), vec2(1.0));
		v_tip = tip;
		v_rand = rnd_scale;
	}
}

void fragment() {
	vec3 ground_col = texture(base_surface_tex, v_world_uv).rgb;
	vec3 tip_col = mix(vec3(0.84, 0.94, 0.68), vec3(1.22, 1.18, 0.78), v_rand);
	vec3 base_col = ground_col * 0.68;
	vec3 lit_tip = ground_col * tip_col * 1.35;

	ALBEDO = mix(base_col, lit_tip, v_tip);
	AO = mix(0.42, 1.0, v_tip);
	AO_LIGHT_AFFECT = 0.65;
	ROUGHNESS = 0.68;
	SPECULAR = 0.24;
	BACKLIGHT = vec3(0.40, 0.56, 0.18) * (0.35 + 0.65 * v_tip);
}
