shader_type canvas_item;
render_mode blend_mix;

// Tactical top-down cartography radar disc (Cut 56).
// Renders inside the Top-Right radar panel behind HbGpuCanvas (DrawPanelFrame drawBg: false).
// Transform matches TacticalRadarMath.RadarScreenToWorldPoint / WorldPointToMapUv exactly:
//   - PlayerRelative: center = (player_x, player_z), radius = TacticalRadiusMeters (400m), rotated by cam_yaw.
//   - NorthUp:        center = (0, 0), radius = arenaHalf, fixed North (-Z) UP (-Y).
uniform sampler2D map_tex : source_color, filter_linear_mipmap, repeat_disable;
uniform bool has_map = false;
uniform vec2 world_center = vec2(0.0);
uniform float world_radius = 400.0;
uniform float map_half_extent = 1536.0;
uniform float cam_sin = 0.0;
uniform float cam_cos = 1.0;
uniform bool north_up = false;
uniform float panel_size_px = 224.0;
uniform float disc_radius_px = 100.0;
uniform float time_sec = 0.0;
uniform vec4 bg_dark : source_color = vec4(0.075, 0.086, 0.075, 0.88);
uniform vec4 bg_inner : source_color = vec4(0.106, 0.122, 0.106, 1.0);
uniform vec4 border_col : source_color = vec4(0.243, 0.275, 0.220, 1.0);
uniform vec4 accent_col : source_color = vec4(0.267, 0.851, 0.910, 1.0);

void fragment() {
	vec2 p_px = (UV - vec2(0.5)) * panel_size_px;
	float r_px = length(p_px);

	// Outside circular radar disc: HUD panel backdrop with subtle bezel tick ring
	if (r_px > disc_radius_px + 1.0) {
		vec3 col = bg_dark.rgb;
		float a = bg_dark.a;

		// Delicate compass degree tick marks just outside the disc border
		if (r_px >= disc_radius_px + 2.5 && r_px <= disc_radius_px + 7.5) {
			float ang = atan(p_px.y, p_px.x);
			// Rotate tick dial with world compass in PlayerRelative mode
			float world_ang = north_up ? (ang + 1.5707963) : (ang + atan(cam_sin, -cam_cos) + 1.5707963);
			float deg = degrees(world_ang);
			float mod30 = abs(mod(deg + 15.0, 30.0) - 15.0);
			float mod10 = abs(mod(deg + 5.0, 10.0) - 5.0);
			bool is_major = (mod30 < 1.15) && (r_px <= disc_radius_px + 7.0);
			bool is_minor = (mod10 < 0.75) && (r_px <= disc_radius_px + 4.8);
			if (is_major) {
				col = mix(col, border_col.rgb * 1.45, 0.82);
			} else if (is_minor) {
				col = mix(col, border_col.rgb * 1.15, 0.45);
			}
		}

		COLOR = vec4(col, a);
	} else {
		// Normalized radial coordinate inside disc [0..1]
		float r_norm = clamp(r_px / max(disc_radius_px, 1.0), 0.0, 1.0);
		float aa = 1.0 - smoothstep(disc_radius_px - 0.8, disc_radius_px + 0.8, r_px);

		vec3 disc_rgb = bg_inner.rgb;
		if (has_map) {
			// Exact inverse of TacticalRadarMath.WorldOffsetToRadarScreen:
			vec2 s_m = (p_px / max(disc_radius_px, 1.0)) * world_radius;
			vec2 w_delta;
			if (north_up) {
				w_delta = s_m;
			} else {
				w_delta = vec2(
					-s_m.x * cam_cos - s_m.y * cam_sin,
					 s_m.x * cam_sin - s_m.y * cam_cos
				);
			}
			vec2 w_pos = world_center + w_delta;
			vec2 map_uv = (w_pos + vec2(map_half_extent)) * (0.5 / max(map_half_extent, 1.0));

			bool in_bounds = map_uv.x >= 0.0 && map_uv.x <= 1.0 && map_uv.y >= 0.0 && map_uv.y <= 1.0;
			if (in_bounds) {
				vec3 tex_col = texture(map_tex, map_uv).rgb;

				// Mild tactical contrast & slight cool-olive calibration so HUD blips always dominate
				tex_col = pow(max(tex_col, vec3(0.0)), vec3(1.03));
				tex_col = mix(bg_inner.rgb * 0.65, tex_col, 0.94);
				disc_rgb = tex_col;
			} else {
				// Out-of-bounds terrain apron: subtle diagonal crosshatch
				float hatch = mod(floor((p_px.x + p_px.y) * 0.25), 2.0);
				disc_rgb = mix(bg_inner.rgb * 0.62, bg_inner.rgb * 0.82, hatch);
			}

			// Subtle tactical CRT micro-scanlines & delicate rotating sweep echo
			float scan = 0.965 + 0.035 * sin(p_px.y * 1.9);
			disc_rgb *= scan;

			float sweep_ang = -time_sec * 1.05;
			float px_ang = atan(p_px.y, p_px.x);
			float d_ang = mod(sweep_ang - px_ang + 6.2831853, 6.2831853);
			float sweep_glow = exp(-d_ang * 4.8) * (0.045 + 0.025 * r_norm);
			disc_rgb += accent_col.rgb * sweep_glow * smoothstep(0.04, 0.20, r_norm);
		}

		// Subtle circular edge vignette so the map sinks cleanly into the radar bezel
		float vig = 1.0 - smoothstep(0.68, 1.0, r_norm) * 0.48;
		disc_rgb *= vig;

		// Subtle top-left glass reflection tint
		float glass = smoothstep(0.85, -0.35, dot(normalize(p_px + vec2(0.0001)), vec2(-0.6, -0.8))) * smoothstep(0.55, 0.98, r_norm) * 0.04;
		disc_rgb += vec3(0.65, 0.85, 0.80) * glass;

		vec3 final_rgb = mix(bg_dark.rgb, disc_rgb, aa);
		float final_a = mix(bg_dark.a, 0.98, aa);
		COLOR = vec4(final_rgb, final_a);
	}
}
