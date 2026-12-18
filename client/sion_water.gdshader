shader_type spatial;
render_mode blend_mix, depth_draw_never, cull_back, specular_schlick_ggx;

global uniform vec4 rtd_weather_surface; // (wetness, snow_cover, snow_line_y, weather_time)
global uniform vec4 rtd_weather_wind;    // (wind_x, 0, wind_z, wind_speed_mps)
global uniform vec4 rtd_lighting_env;    // (night_factor, overcast_dim, fog_mix, precip_intensity)

uniform sampler2D depth_tex : hint_depth_texture, filter_nearest, repeat_disable;

uniform float u_flow_speed = 1.15;
uniform float u_normal_strength = 0.22;
uniform vec3 u_shallow_color : source_color = vec3(0.078, 0.228, 0.232);
uniform vec3 u_deep_color : source_color = vec3(0.014, 0.062, 0.084);
uniform vec3 u_silt_scatter : source_color = vec3(0.115, 0.275, 0.265);
uniform vec3 u_foam_color : source_color = vec3(0.76, 0.83, 0.85);

uniform int wake_count = 0;
uniform vec4 wake_pos_speed[12]; // xyz = world pos, w = speed m/s (> 0 active)
uniform vec4 wake_dir_age[12];   // xy = forward XZ, z = phase, w = hull radius (m)

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec2 v_flow_dir;
varying float v_flow_speed;
varying float v_bank_mask;

vec2 hash22(vec2 p) {
	vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973));
	p3 += dot(p3, p3.yzx + 33.33);
	return fract((p3.xx + p3.yz) * p3.zy);
}

// Analytic gradient noise: returns vec3(value [0..1], d/dx, d/dz) in a single pass
vec3 value_noise_grad(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	vec2 du = 6.0 * f * (1.0 - f);

	vec2 h00 = hash22(i);
	vec2 h10 = hash22(i + vec2(1.0, 0.0));
	vec2 h01 = hash22(i + vec2(0.0, 1.0));
	vec2 h11 = hash22(i + vec2(1.0, 1.0));

	float a = h00.x;
	float b = h10.x;
	float c = h01.x;
	float d = h11.x;

	float k0 = a;
	float k1 = b - a;
	float k2 = c - a;
	float k3 = a - b - c + d;

	float val = k0 + k1 * u.x + k2 * u.y + k3 * u.x * u.y;
	vec2 grad = du * vec2(k1 + k3 * u.y, k2 + k3 * u.x);
	return vec3(val, grad);
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_flow_dir = UV;
	v_flow_speed = COLOR.r;
	v_bank_mask = COLOR.g;
}

void fragment() {
	// Single-tap DEPTH_TEXTURE reconstruction (no full-res color copy)
	float raw_depth = texture(depth_tex, SCREEN_UV).r;
	float optical_depth = 4.5;
	float vert_depth = 4.5;
	if (raw_depth > 0.0) {
		vec4 view_pos = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, raw_depth, 1.0);
		vec3 bg_view = view_pos.xyz / view_pos.w;
		optical_depth = length(bg_view) - length(VERTEX);
		float bg_world_y = (INV_VIEW_MATRIX * vec4(bg_view, 1.0)).y;
		vert_depth = v_world_pos.y - bg_world_y;
	}

	// If terrain/solid surface pokes above water apron, discard cleanly
	if (optical_depth <= 0.002 || vert_depth <= 0.001) {
		discard;
	}

	float water_depth = min(optical_depth, vert_depth);
	float cam_dist = length(CAMERA_POSITION_WORLD - v_world_pos);
	float detail_fade = 1.0 - smoothstep(35.0, 160.0, cam_dist);

	// Vlachos 2-tap phase-offset directional flow-mapped procedural normals
	vec2 flow_dir = v_flow_dir;
	float flen = length(flow_dir);
	flow_dir = (flen > 1e-4) ? (flow_dir / flen) : vec2(-0.59, 0.81);
	vec2 flow_perp = vec2(-flow_dir.y, flow_dir.x);
	float flow_rate = mix(0.45, 1.35, v_flow_speed) * u_flow_speed;

	float cycle = 2.2;
	float t_norm = TIME / cycle;
	float phase0 = fract(t_norm);
	float phase1 = fract(t_norm + 0.5);
	float blend_w = abs(phase0 * 2.0 - 1.0);

	// Flow-aligned anisotropic coordinate frame (elongated slightly along downstream axis)
	vec2 flow_coord = vec2(dot(v_world_pos.xz, flow_perp) * 0.48, dot(v_world_pos.xz, flow_dir) * 0.28);
	vec2 adv0 = flow_coord - vec2(0.0, phase0 * cycle * flow_rate * 0.34);
	vec2 adv1 = flow_coord - vec2(0.0, phase1 * cycle * flow_rate * 0.34) + vec2(3.7, 7.1);

	vec3 n_grad_world = vec3(0.0);
	float crest_val = 0.5;
	if (detail_fade > 0.01) {
		vec3 ng0 = value_noise_grad(adv0);
		vec3 ng1 = value_noise_grad(adv1);
		vec3 ng_flow = mix(ng0, ng1, blend_w);

		// Secondary finer ripple aligned to wind + cross-current
		float wind_spd = clamp(rtd_weather_wind.w, 0.0, 18.0);
		float chop_amp = 0.38 + wind_spd * 0.045;
		vec2 wind_dir = (length(rtd_weather_wind.xz) > 0.1) ? normalize(rtd_weather_wind.xz) : vec2(0.7, -0.7);
		vec2 chop_p = v_world_pos.xz * 0.95 - (flow_dir * flow_rate * 0.55 + wind_dir * wind_spd * 0.08) * TIME;
		vec3 ng_chop = value_noise_grad(chop_p);

		vec2 local_slope = ng_flow.yz * 0.72 + ng_chop.yz * (0.45 * chop_amp);
		vec2 world_slope = flow_perp * local_slope.x + flow_dir * local_slope.y;
		n_grad_world.xz = world_slope * (u_normal_strength * detail_fade * mix(1.0, 0.55, v_bank_mask));
		crest_val = ng_flow.x * 0.65 + ng_chop.x * 0.35;

		// Raindrop surface rings when precipitation is active (close range only)
		float precip = clamp(rtd_lighting_env.w, 0.0, 1.0);
		float rain_wet = clamp(rtd_weather_surface.x, 0.0, 1.0);
		if (precip > 0.02 && rain_wet > 0.05 && cam_dist < 42.0) {
			float rain_fade = precip * (1.0 - smoothstep(18.0, 42.0, cam_dist));
			vec2 rp = v_world_pos.xz * 1.15;
			vec2 ri = floor(rp);
			vec2 rf = fract(rp) - 0.5;
			vec2 rh = hash22(ri);
			vec2 drop_off = (rh - 0.5) * 0.55;
			vec2 dvec = rf - drop_off;
			float d = length(dvec);
			float age = fract(TIME * 2.1 + rh.x * 3.17 + rh.y * 5.41);
			float radius = age * 0.48;
			float ring = exp(-pow((d - radius) / 0.06, 2.0)) * (1.0 - age);
			vec2 rdir = (d > 1e-4) ? (dvec / d) : vec2(0.0);
			n_grad_world.xz += rdir * (sin((d - radius) * 42.0) * ring * 0.22 * rain_fade);
		}
	}

	// 12-slot analytic Kelvin V-wake + radial wading ripple uniform array (0 render targets)
	float wake_foam = 0.0;
	vec2 wake_slope = vec2(0.0);
	int active_wakes = min(wake_count, 12);
	if (active_wakes > 0 && cam_dist < 160.0) {
		for (int i = 0; i < 12; i++) {
			if (i >= active_wakes) {
				break;
			}
			vec4 wp = wake_pos_speed[i];
			float spd = wp.w;
			if (spd <= 0.0) {
				continue;
			}
			vec2 rel = v_world_pos.xz - wp.xz;
			float d2 = dot(rel, rel);
			if (d2 > 256.0 || d2 < 0.005) {
				continue;
			}

			vec4 wd = wake_dir_age[i];
			vec2 fwd = wd.xy;
			float fwd_len = length(fwd);
			fwd = (fwd_len > 1e-4) ? (fwd / fwd_len) : vec2(0.0, 1.0);
			vec2 right = vec2(-fwd.y, fwd.x);
			float hull_r = max(1.1, wd.w);
			float d_hull = sqrt(d2);

			// Hull collar + radial wading ripples
			float collar = exp(-pow((d_hull - hull_r) / 0.62, 2.0)) * 0.72;
			float rad_env = exp(-d_hull * 0.24) * smoothstep(hull_r * 0.5, hull_r * 1.15, d_hull);
			float rad_phase = d_hull * 5.0 - TIME * 4.6 + wd.z;
			vec2 rad_dir = rel / d_hull;
			wake_slope += rad_dir * (cos(rad_phase) * rad_env * 0.22);
			wake_foam = max(wake_foam, collar * 0.70 + max(0.0, sin(rad_phase)) * rad_env * 0.22);

			// Kelvin ~19.5 deg trailing V-wake when wading with velocity
			float along = dot(rel, fwd);
			if (spd > 0.35 && along < 0.5) {
				float side_signed = dot(rel, right);
				float side = abs(side_signed);
				float trail = max(0.0, -along);
				float v_half = hull_r * 0.55 + trail * 0.40;
				float arm_d = side - v_half;
				float arm_env = exp(-arm_d * arm_d * 1.7) * exp(-trail * 0.085)
					* smoothstep(0.35, 2.8, spd) * smoothstep(0.0, 1.4, trail);
				float v_phase = abs(arm_d) * 4.2 - TIME * 5.0 - trail * 1.5;
				float sgn = (side_signed >= 0.0) ? 1.0 : -1.0;
				vec2 arm_n = normalize(right * sgn - fwd * 0.40);
				wake_slope += arm_n * (cos(v_phase) * arm_env * 0.26);
				wake_foam = max(wake_foam, arm_env * (0.45 + 0.55 * max(0.0, sin(v_phase))));
			}
		}
	}

	vec3 water_wn = normalize(v_world_normal + vec3(-n_grad_world.x - wake_slope.x, 0.0, -n_grad_world.z - wake_slope.y));
	vec3 water_vn = normalize((VIEW_MATRIX * vec4(water_wn, 0.0)).xyz);

	// Beer-Lambert glacial rock-flour absorption + silt scatter
	vec3 sigma_ext = vec3(1.18, 0.44, 0.36);
	vec3 beer = exp(-sigma_ext * optical_depth);
	float depth_mix = clamp(1.0 - dot(beer, vec3(0.3333)), 0.0, 1.0);
	float overcast = clamp(rtd_lighting_env.y, 0.15, 1.0);
	vec3 water_body = mix(u_shallow_color, u_deep_color, depth_mix);
	water_body += u_silt_scatter * (0.28 * exp(-0.45 * water_depth) * (0.55 + 0.45 * overcast));

	// Automatic bank / pier / hull contact foam where waterDepth < 0.26m
	float shore_band = (1.0 - smoothstep(0.015, 0.25, water_depth)) * smoothstep(0.002, 0.020, water_depth);
	float foam_breakup = smoothstep(0.40, 0.78, crest_val + shore_band * 0.42);
	float shore_foam = shore_band * foam_breakup * 0.78;
	float rapid_foam = smoothstep(0.76, 0.96, crest_val) * smoothstep(0.65, 1.0, v_flow_speed) * 0.32 * detail_fade;
	float foam = clamp(max(shore_foam + rapid_foam, wake_foam), 0.0, 1.0);

	// Schlick Fresnel + Forward+ Sky IBL / GGX specular
	float ndotv = clamp(dot(water_vn, VIEW), 0.0, 1.0);
	float f1 = 1.0 - ndotv;
	float f2 = f1 * f1;
	float fresnel = 0.02 + 0.98 * (f2 * f2 * f1);

	float shore_alpha = smoothstep(0.0, 0.032, water_depth);
	float apron_fade = 1.0 - smoothstep(0.82, 1.0, v_bank_mask) * (1.0 - smoothstep(0.02, 0.10, water_depth));
	float body_alpha = 1.0 - exp(-1.35 * optical_depth);
	float alpha = clamp(max(max(body_alpha, fresnel * 0.90), foam * 0.88) * shore_alpha * apron_fade, 0.0, 0.98);
	if (alpha < 0.005) {
		discard;
	}

	vec3 final_albedo = mix(water_body, u_foam_color, foam);
	float base_rough = mix(0.055, 0.11, clamp(cam_dist / 220.0, 0.0, 1.0));
	float final_rough = mix(base_rough, 0.78, foam);

	NORMAL = water_vn;
	ALBEDO = final_albedo;
	ROUGHNESS = final_rough;
	METALLIC = 0.0;
	SPECULAR = mix(0.55, 0.25, foam);
	ALPHA = alpha;
}
