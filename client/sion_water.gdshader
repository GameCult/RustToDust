shader_type spatial;
render_mode blend_mix, depth_draw_always, cull_back, specular_schlick_ggx;

// Sion Alpine river water (Rhone, La Sionne canal, bisses).
// Optical absorption / internal surface return polynomial, two-sample inverse-depth ray-bed
// chord refraction, receiver-space regularized Jacobian caustics, dual-phase
// flow advection with variance-preserving crossfade, Voronoi cellular foam,
// aerated subsurface bubbles, and evening solar glint path adapted from
// Sierra Water (MIT License, Copyright (c) 2026 Rehan and Sierra Water contributors).

global uniform vec4 rtd_weather_surface; // (wetness, snow_cover, snow_line_y, weather_time)
global uniform vec4 rtd_weather_wind;    // (wind_x, 0, wind_z, wind_speed_mps)
global uniform vec4 rtd_lighting_env;    // (night_factor, overcast_dim, fog_mix, precip_intensity)

uniform sampler2D depth_tex : hint_depth_texture, filter_nearest, repeat_disable;
uniform sampler2D u_atlas : filter_linear_mipmap, repeat_enable;

uniform vec3 u_sun_dir = vec3(0.41, 0.59, 0.69);
uniform vec3 u_sun_color : source_color = vec3(1.0, 0.96, 0.90);
uniform vec3 u_haze_color : source_color = vec3(0.55, 0.62, 0.72);

uniform float u_flow_speed = 1.15;
// Scaled for surfaceAtlas slope packing (0.5 - dx * 3.6 has gentler RMS than analytic noise)
uniform float u_normal_strength = 0.88;
uniform float u_clarity = 1.05;
uniform vec3 u_foam_color : source_color = vec3(0.84, 0.90, 0.91);

uniform int wake_count = 0;
uniform vec4 wake_pos_speed[12]; // xyz = world pos, w = speed m/s (> 0 active)
uniform vec4 wake_dir_age[12];   // xy = forward XZ, z = phase, w = hull radius (m)

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec2 v_flow_dir;
varying float v_flow_speed;
varying float v_bank_mask;
varying float v_view_z;

vec2 hash22(vec2 p) {
	vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973));
	p3 += dot(p3, p3.yzx + 33.33);
	return fract((p3.xx + p3.yz) * p3.zy);
}

// Sierra Water (water.js:1133): variance-preserving blend gain for 2-phase advection.
// Integral of k^2 + (1-k)^2 over the cycle is 26/35 -> 0.861892 cancels pulsing blur at k=0.5.
float flow_gain(float k, float amount) {
	return 1.0 + amount * (0.861892 * inversesqrt(max(0.25, 1.0 - 2.0 * k * (1.0 - k))) - 1.0);
}

// Sierra Water (optics.js:201): polarization-averaged dielectric Fresnel for n = 1.333.
float film_fresnel(float ndotv, float path) {
	float v = clamp(ndotv, 0.0, 1.0);
	float t = sqrt(0.43722 + 0.56278 * v * v);
	float rs = (v - 1.333 * t) / max(1e-4, v + 1.333 * t);
	float rp = (t - 1.333 * v) / max(1e-4, t + 1.333 * v);
	float f = 0.5 * (rs * rs + rp * rp);
	return f * (0.43 + 0.57 * smoothstep(0.0, 0.13, path));
}

// Sierra Water (water.js:658): smooth edge compression before sampling refracted depth.
float available_refraction(vec2 uv, vec2 offset) {
	vec2 sgn = vec2(offset.x >= 0.0 ? 1.0 : -1.0, offset.y >= 0.0 ? 1.0 : -1.0);
	vec2 space = max(vec2(0.00001), 0.5 + (0.5 - uv) * sgn);
	vec2 fraction = abs(offset) / space;
	float m = max(fraction.x, fraction.y) / 0.674;
	return inversesqrt(1.0 + m * m);
}

// Sierra Water (water.js:677): intersect projected refracted ray with inverse-depth chord.
vec2 bed_intersection(float first, float last, float w, float dw, float edge) {
	float top = edge * first * (w + last);
	float gap = w * (first - last) + edge * dw * (w + first) * (w + last) / max(0.001, w + dw);
	float ee = edge * edge;
	float border = max(0.0, 1.0 - ee);
	float hi = edge * inversesqrt(max(1e-6, sqrt(0.0625 * ee * ee + border * border)));
	float t = clamp(top / max(0.000003, gap), 0.04 * edge, 2.0);
	return vec2(min(t, hi), t);
}

// Reconstruct linear view-space depth distance along camera ray (Godot reversed-Z safe).
float sample_view_depth(vec2 uv, mat4 inv_proj, float water_view_z) {
	float raw = textureLod(depth_tex, uv, 0.0).r;
	if (raw <= 0.0) {
		return 12.0;
	}
	vec4 vp = inv_proj * vec4(uv * 2.0 - 1.0, raw, 1.0);
	return max(0.0, -(vp.z / vp.w) - water_view_z);
}

// Sierra Water (caustics.js:6): receiver-space regularized Jacobian caustics.
// det(A^T A + variance*I) prevents single-point focus flicker and stretches smoothly with depth.
vec2 focus_projection(vec2 n, vec2 r) {
	return n + r * dot(n, r);
}

float bed_focus(vec2 p, float h, float force, vec3 L, float direct, float cam_dist) {
	// Hoist derivatives above divergent early return so Vulkan SPIR-V quad lanes stay defined
	vec2 dpdx = dFdx(p);
	vec2 dpdy = dFdy(p);
	if (direct < 0.015 || force <= 0.001 || h < 0.025 || h > 3.2 || cam_dist > 68.0) {
		return 1.0;
	}
	float dist_fade = 1.0 - smoothstep(32.0, 68.0, cam_dist);
	float ly = max(0.14, L.y);
	float inv_cos = 0.7502 * inversesqrt(0.43720 + 0.56280 * ly * ly);
	vec2 r = L.xz * inv_cos;

	const float inv_period = 1.0 / 5.2;
	vec2 px = dpdx * inv_period;
	vec2 pz = dpdy * inv_period;
	float pixel = max(dot(px, px), dot(pz, pz));
	float lod = max(0.0, 0.5 * log2(max(0.001, 256.0 * 256.0 * pixel)));

	float visible = direct * dist_fade
		* smoothstep(0.023, 0.24, h)
		* (1.0 - smoothstep(1.4, 3.1, h))
		* (1.0 - smoothstep(0.6, 3.0, lod));
	if (visible < 0.005) {
		return 1.0;
	}

	vec2 still = p + r * h;
	float strength = 0.62 * force;
	float travel = strength * min(h, 1.63) * (1.0 - ly * inv_cos);

	vec2 drift = vec2(TIME * 0.11, -TIME * 0.18);
	vec2 q = (still + drift) * inv_period;
	float span = 0.055 + 0.014 * min(2.0, h);
	vec2 e = vec2(span * inv_period, 0.0);

	vec2 n0 = textureLod(u_atlas, q, lod).rg - 0.5;
	vec2 x = textureLod(u_atlas, q + e, lod).rg - textureLod(u_atlas, q - e, lod).rg;
	vec2 z = textureLod(u_atlas, q + e.yx, lod).rg - textureLod(u_atlas, q - e.yx, lod).rg;

	float power = 0.65 * travel / max(0.02, span);
	vec2 a = power * focus_projection(x, r);
	vec2 b = power * focus_projection(z, r);

	vec2 N = 0.48 * strength * n0;
	a -= r * N.x;
	b -= r * N.y;

	float trace = a.x + b.y;
	float J = 1.0 - trace + a.x * b.y - a.y * b.x;
	float flux = 1.0 + clamp(dot(N, L.xz) / max(0.25, ly), -0.35, 0.48);
	float strain = dot(a, a) + dot(b, b);
	float stretch = 2.0 - 2.0 * trace + strain;

	float scatter = 0.176 + 0.055 * lod;
	float variance = scatter * scatter;
	float fold = variance / (variance * (stretch + variance + 0.42) + J * J)
	           - variance / (variance * (2.42 + variance) + 1.0);
	float diffuse = trace * inversesqrt(1.0 + trace * trace);
	float local = 1.0 + 0.58 * diffuse + 2.65 * fold;
	return mix(1.0, max(0.48, flux * local), visible);
}

// Sierra Water (optics.js:9, lake-optics.js:3): 3-band glacial absorption + internal return polynomial.
vec3 alpine_scatter(float path, float drop, vec3 bottom, float sediment, float agitation, float sun_lit, float night_f, float overcast, vec3 N, vec3 V, vec3 sun_dir) {
	float clear_basin = smoothstep(0.95, 3.8, drop) * (1.0 - sediment) * smoothstep(0.35, 1.1, u_clarity);

	// Alpine Rhone glacial rock-flour extinction: strong red absorption -> rich emerald-teal depth
	vec3 dissolved_ext = vec3(1.28, 0.56, 0.46);
	vec3 silt_ext = vec3(0.42, 0.72, 0.88) * sediment;
	vec3 extinction = dissolved_ext + silt_ext - vec3(0.05, 0.04, 0.08) * clear_basin;

	// Diffuse sky dome transmission T = 0.93359, mean path 1.193 * drop, emergent factor 0.93359
	float ly = max(0.15, sun_dir.y);
	float down_path = min(drop * mix(1.193, 1.0 / max(0.35, sqrt(0.43722 + 0.56278 * ly * ly)), sun_lit), path * 1.95);
	float L = path + down_path;

	vec3 lake_abs = vec3(0.298, 0.058, 0.044);
	vec3 tau_clear = lake_abs * L + 0.22 * path + 0.03 * drop;
	vec3 transmission = exp(-mix(extinction * L, tau_clear, clear_basin * 0.42) / max(0.25, u_clarity));

	// Return trip veil from bed to surface only
	vec3 view_trans = exp(-extinction * path / max(0.25, u_clarity));
	vec3 veil = 1.0 - view_trans;

	// Internal surface return polynomial (lake-optics.js returnFit = [0.47459, 5.8254, 2.6168, 29.6214])
	vec3 tau_ret = max(vec3(0.0), drop * (lake_abs + 0.03));
	vec3 poly = 1.0 + tau_ret * (5.8254 + tau_ret * (2.6168 + 29.6214 * tau_ret));
	float ret_w = smoothstep(0.04, 0.40, drop) * (1.0 - sediment * 0.55);
	vec3 bed_ret = bottom * (poly / max(vec3(0.25), poly - 0.47459 * ret_w * min(bottom, vec3(0.81))));

	// Rich deep glacial slate-teal & sunlit emerald-turquoise shallow body
	vec3 glacial_base = vec3(0.011, 0.056, 0.072) + vec3(0.032, 0.128, 0.122) * exp(-0.68 * drop);
	vec3 silt_col = vec3(0.062, 0.142, 0.156);
	vec3 source = mix(glacial_base, silt_col, sediment * (0.50 + 0.50 * overcast));
	vec3 light_tint = mix(vec3(0.145, 0.231, 0.297), mix(vec3(0.92, 1.05, 1.02), u_sun_color * 1.08, 0.38), sun_lit * (1.0 - night_f * 0.85));
	source *= light_tint * (0.85 + 0.30 * agitation);

	// Diffuse skylight escape/aperture modulation in shadows & deep water
	float escape = smoothstep(0.105, 0.78, dot(V, N));
	float sunward = clamp(0.66 + 1.4 * dot(N.xz, sun_dir.xz), 0.28, 1.18);
	vec3 sky_return = u_haze_color * (0.028 + 0.018 * sun_lit * sunward) * (1.0 - night_f * 0.72);
	source += sky_return * (0.28 + 0.72 * escape) * smoothstep(0.25, 1.6, drop);

	float emerge = mix(0.93359, 0.89, sun_lit);
	vec3 refracted = bed_ret * vec3(1.02, 1.015, 0.955) * mix(view_trans, transmission, 0.30) * emerge;
	return source * veil + refracted;
}

// Sierra Water (water.js:835): subsurface entrained air cloud distinct from surface bubble film.
vec3 aerated_subsurface(vec3 water, float air_level, float path, vec3 N, vec3 sun_dir, float lit, vec3 breakup) {
	if (air_level <= 0.015) {
		return water;
	}
	float depth = clamp(path, 0.0, 0.38);
	float body = clamp(air_level + 0.26 * dot(breakup - 0.5, vec3(0.48, 0.52, 0.62)), 0.0, 1.0);
	float thick = max(0.0, body - 0.22);
	float tau = 42.0 * thick * thick * depth;
	float alpha = tau / (1.0 + tau);
	float face = clamp(0.63 + 0.78 * max(0.0, dot(N, sun_dir)), 0.32, 1.42);
	vec3 mint = mix(vec3(0.014, 0.056, 0.058), vec3(0.065, 0.185, 0.162), lit);
	vec3 pearl = mix(vec3(0.115, 0.175, 0.185), vec3(0.39, 0.54, 0.50), lit);
	vec3 bounce = mix(mint, pearl, 0.80 * smoothstep(0.42, 0.92, body));
	return mix(water, bounce * face, alpha * 0.80);
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_flow_dir = UV;
	v_flow_speed = COLOR.r;
	v_bank_mask = COLOR.g;
	v_view_z = -(MODELVIEW_MATRIX * vec4(VERTEX, 1.0)).z;
}

void fragment() {
	float raw_depth = texture(depth_tex, SCREEN_UV).r;
	float optical_depth = 4.5;
	float vert_depth = 4.5;
	float water_vz = max(0.05, v_view_z);
	if (raw_depth > 0.0) {
		vec4 vp = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, raw_depth, 1.0);
		vec3 bg_view = vp.xyz / vp.w;
		optical_depth = length(bg_view) - length(VERTEX);
		float bg_world_y = (INV_VIEW_MATRIX * vec4(bg_view, 1.0)).y;
		vert_depth = v_world_pos.y - bg_world_y;
	}

	if (optical_depth <= 0.002 || vert_depth <= 0.001) {
		discard;
	}

	float water_depth = min(optical_depth, vert_depth);
	vec3 cam_delta = CAMERA_POSITION_WORLD - v_world_pos;
	float cam_dist = length(cam_delta);
	vec3 V_world = cam_delta / max(0.001, cam_dist);
	float detail_fade = 1.0 - smoothstep(80.0, 320.0, cam_dist);
	float dual_w = 1.0 - smoothstep(65.0, 125.0, cam_dist);

	float night_f = clamp(rtd_lighting_env.x, 0.0, 1.0);
	float overcast = clamp(rtd_lighting_env.y, 0.15, 1.0);
	float wind_spd = clamp(rtd_weather_wind.w, 0.0, 18.0);
	float wind_force = clamp(0.60 + wind_spd * 0.095, 0.50, 1.45);

	// Dual-phase flow advection at 1.65 Hz with spatial sinusoidal phase warp (water.js:1156-1218)
	vec2 flow_dir = v_flow_dir;
	float flen = length(flow_dir);
	flow_dir = (flen > 1e-4) ? (flow_dir / flen) : vec2(-0.59, 0.81);
	float flow_rate = mix(0.55, 1.55, v_flow_speed) * u_flow_speed;
	vec2 skin = flow_dir * flow_rate;

	const float rate = 1.65;
	const vec2 span_a = vec2(0.19, 0.09);
	const vec2 span_b = vec2(-0.071, 0.17);
	vec2 st = v_world_pos.xz;
	vec2 wave_phase = vec2(dot(st, span_a), dot(st, span_b));
	float p_off = 0.112 * sin(wave_phase.x) + 0.063 * sin(wave_phase.y);
	float phase = fract(TIME * rate + 0.365 + p_off);
	float phase_b = fract(phase + 0.5);
	float k = smoothstep(0.0, 1.0, abs(2.0 * phase - 1.0));

	vec2 drift = flow_dir * 0.65;
	vec2 origin = st - drift * TIME;
	vec2 travel = (skin - drift) / rate;
	vec2 adv_a = origin - travel * (phase - 0.5);
	vec2 adv_b = origin - travel * (phase_b - 0.5);

	float contrast = 0.72 * smoothstep(0.04, 0.48, v_flow_speed) * smoothstep(0.02, 0.40, dot(travel, travel));
	float gain = flow_gain(k, contrast);

	vec4 wave_a = texture(u_atlas, adv_a * vec2(0.088, 0.132));
	vec4 waves = wave_a;
	if (dual_w > 0.005) {
		vec4 wave_b = texture(u_atlas, adv_b * vec2(0.088, 0.132));
		waves = mix(wave_a, wave_b, k * dual_w);
	}
	waves.rgb = 0.5 + (waves.rgb - 0.5) * mix(1.0, gain, dual_w);

	// Quarter-phase fine capillary/foam layer (smoothly fades second tap out over 65..125m — zero seam!)
	vec2 wind_dir = (length(rtd_weather_wind.xz) > 0.1) ? normalize(rtd_weather_wind.xz) : vec2(0.7, -0.7);
	vec2 rot_st = mat2(vec2(0.83, -0.56), vec2(0.56, 0.83)) * st;
	float p_fine = fract(phase + 0.25);
	vec2 adv_fa = origin - travel * (p_fine - 0.5);
	vec2 swirl_uv_a = adv_fa * vec2(0.185, 0.118) + (waves.rg - 0.5) * 0.08;
	vec4 swirl_a = texture(u_atlas, swirl_uv_a);
	vec4 swirls = swirl_a;
	if (dual_w > 0.005) {
		vec2 adv_fb = origin - travel * (fract(p_fine + 0.5) - 0.5);
		float k_fine = smoothstep(0.0, 1.0, abs(2.0 * p_fine - 1.0));
		float gain_fine = flow_gain(k_fine, contrast);
		vec4 swirl_b = texture(u_atlas, adv_fb * vec2(0.185, 0.118) + (waves.rg - 0.5) * 0.08);
		swirls = mix(swirl_a, swirl_b, k_fine * dual_w);
		swirls.rgb = 0.5 + (swirls.rgb - 0.5) * mix(1.0, gain_fine, dual_w);
	}

	vec2 slope_world = vec2(0.0);
	float crest_val = waves.b * 0.56 + swirls.b * 0.44;
	float bubble_edge = swirls.a;
	vec4 wind_rip = vec4(0.5);

	if (detail_fade > 0.01) {
		wind_rip = texture(u_atlas, rot_st * 0.26 - (flow_dir * flow_rate * 0.40 + wind_dir * wind_spd * 0.08) * TIME);
		vec2 cap_slope = (waves.rg - 0.5) * 1.15 + (swirls.rg - 0.5) * 0.95 + (wind_rip.rg - 0.5) * (0.72 * wind_force);
		if (cam_dist < 48.0) {
			vec4 micro = texture(u_atlas, st * 0.58 + vec2(TIME * 0.09, -TIME * 0.16) + (swirls.rg - 0.5) * 0.06);
			float m_fade = 1.0 - smoothstep(18.0, 48.0, cam_dist);
			cap_slope += (micro.rg - 0.5) * (0.68 * wind_force * m_fade);
			bubble_edge = mix(swirls.a, micro.a, 0.40 * m_fade);
		}
		slope_world = cap_slope * (u_normal_strength * mix(0.26, 1.0, detail_fade) * mix(1.0, 0.65, v_bank_mask));

		float precip = clamp(rtd_lighting_env.w, 0.0, 1.0);
		float rain_wet = clamp(rtd_weather_surface.x, 0.0, 1.0);
		if (precip > 0.02 && rain_wet > 0.05 && cam_dist < 42.0) {
			float rain_fade = precip * (1.0 - smoothstep(18.0, 42.0, cam_dist));
			vec2 rp = st * 1.15;
			vec2 ri = floor(rp);
			vec2 rf = fract(rp) - 0.5;
			vec2 rh = hash22(ri);
			vec2 dvec = rf - (rh - 0.5) * 0.55;
			float d = length(dvec);
			float age = fract(TIME * 2.1 + rh.x * 3.17 + rh.y * 5.41);
			float radius = age * 0.48;
			float ring_t = (d - radius) / 0.06;
			float ring = exp(-(ring_t * ring_t)) * (1.0 - age);
			vec2 rdir = (d > 1e-4) ? (dvec / d) : vec2(0.0);
			slope_world += rdir * (sin((d - radius) * 42.0) * ring * 0.24 * rain_fade);
		}
	} else {
		slope_world = (waves.rg - 0.5) * (u_normal_strength * 0.42);
	}

	// 12-slot analytic Kelvin V-wake + frothy hull collar (smooth radial taper, zero hard cutoff!)
	float wake_foam = 0.0;
	float wake_air = 0.0;
	vec2 wake_slope = vec2(0.0);
	int active_wakes = min(wake_count, 12);
	if (active_wakes > 0 && cam_dist < 145.0) {
		for (int i = 0; i < 12; i++) {
			if (i >= active_wakes) {
				break;
			}
			vec4 wp = wake_pos_speed[i];
			float spd = wp.w;
			if (spd <= 0.0) {
				continue;
			}
			vec2 rel = st - wp.xz;
			if (abs(rel.x) > 16.5 || abs(rel.y) > 16.5) {
				continue;
			}
			float d2 = dot(rel, rel);
			if (d2 > 272.25 || d2 < 0.005) {
				continue;
			}

			vec4 wd = wake_dir_age[i];
			vec2 fwd = wd.xy;
			float fwd_len = length(fwd);
			fwd = (fwd_len > 1e-4) ? (fwd / fwd_len) : vec2(0.0, 1.0);
			vec2 right = vec2(-fwd.y, fwd.x);
			float hull_r = max(1.1, wd.w);
			float d_hull = sqrt(d2);
			float far_fade = 1.0 - smoothstep(9.0, 16.0, d_hull);

			// Frothy hull collar + damped radial wading rings
			float collar_t = (d_hull - hull_r) / 0.62;
			float collar = exp(-(collar_t * collar_t)) * 0.78 * far_fade;
			float rad_env = exp(-d_hull * 0.46)
				* smoothstep(hull_r * 0.45, hull_r * 1.1, d_hull)
				* far_fade;
			float rad_phase = d_hull * 5.2 - TIME * 4.6 + wd.z;
			vec2 rad_dir = rel / d_hull;
			wake_slope += rad_dir * (cos(rad_phase) * rad_env * 0.14);
			float collar_lace = smoothstep(0.16, 0.74, (1.0 - bubble_edge) * 0.72 + crest_val * 0.52);
			wake_foam = max(wake_foam, collar * (0.40 + 0.60 * collar_lace) + max(0.0, sin(rad_phase)) * rad_env * 0.18);
			wake_air = max(wake_air, collar * 0.70 + rad_env * 0.28);

			// Kelvin ~19.5 deg trailing V-wake with curled noise breakup and smooth fade-out
			float along = dot(rel, fwd);
			if (spd > 0.35 && along < 0.5) {
				float side_signed = dot(rel, right);
				float side = abs(side_signed);
				float trail = max(0.0, -along);
				float v_half = hull_r * 0.55 + trail * 0.39 + (waves.r - 0.5) * (0.18 + trail * 0.08);
				float arm_d = side - v_half;
				float arm_width = 1.65 / (1.0 + trail * 0.09);
				float arm_env = exp(-arm_d * arm_d * arm_width)
					* exp(-trail * 0.155)
					* smoothstep(0.35, 2.8, spd)
					* smoothstep(0.0, 1.1, trail)
					* far_fade;
				float v_phase = abs(arm_d) * 4.2 - TIME * 5.0 - trail * 1.4;
				float sgn = (side_signed >= 0.0) ? 1.0 : -1.0;
				vec2 arm_n = normalize(right * sgn - fwd * 0.40);
				wake_slope += arm_n * clamp(cos(v_phase) * arm_env * 0.24, -0.24, 0.24);

				float churn_lace = smoothstep(0.16, 0.74, (1.0 - bubble_edge) * 0.78 + waves.b * 0.52 + (wind_rip.b - 0.5) * 0.32);
				float center_wash = exp(-side * side / max(0.5, v_half * v_half * 0.70))
					* exp(-trail * 0.19) * far_fade * smoothstep(0.35, 2.8, spd);
				wake_foam = max(wake_foam, arm_env * (0.24 + 0.76 * churn_lace) * (0.52 + 0.48 * max(0.0, sin(v_phase))));
				wake_air = max(wake_air, max(arm_env * 0.85, center_wash * 0.65));
			}
		}
	}

	vec3 water_wn = normalize(v_world_normal + vec3(-slope_world.x - wake_slope.x, 0.0, -slope_world.y - wake_slope.y));
	vec3 water_vn = normalize((VIEW_MATRIX * vec4(water_wn, 0.0)).xyz);

	// Two-sample inverse-depth ray-bed chord optical path (water.js:705-738, zero screen-copy RT!)
	vec3 refr_ray = refract(-V_world, water_wn, 0.7502);
	float refr_path = min(optical_depth, 4.5);
	float chord_w = 1.0 - smoothstep(60.0, 95.0, cam_dist);
	if (chord_w > 0.005) {
		float ray_dist = min(water_depth, 4.5) / max(0.52, -refr_ray.y);
		vec3 shift_view = mat3(VIEW_MATRIX) * refr_ray * ray_dist;
		vec4 base_clip = PROJECTION_MATRIX * vec4(VERTEX, 1.0);
		vec4 proj_clip = base_clip + PROJECTION_MATRIX * vec4(shift_view, 0.0);
		vec2 to_bed = (0.5 + 0.5 * proj_clip.xy / max(0.001, proj_clip.w)) - SCREEN_UV;
		float edge_mask = available_refraction(SCREEN_UV, to_bed);
		float closest_t = sample_view_depth(SCREEN_UV + to_bed * edge_mask, INV_PROJECTION_MATRIX, water_vz);
		float valid = smoothstep(0.009, 0.12, closest_t) * step(0.001, proj_clip.w);
		float dw = proj_clip.w - base_clip.w;
		vec2 hit = bed_intersection(optical_depth, closest_t, base_clip.w, dw, edge_mask);
		float step_len = hit.y * base_clip.w / max(0.001, base_clip.w + (1.0 - hit.y) * dw);
		float chord_path = mix(min(ray_dist, optical_depth), ray_dist * min(1.75, step_len), valid * smoothstep(0.045, 0.64, edge_mask));
		refr_path = mix(refr_path, chord_path, chord_w);
	}
	float refr_drop = clamp(refr_path * max(0.52, -refr_ray.y), 0.0, 10.0);

	// Receiver-space regularized Jacobian caustics (caustics.js:6-119)
	vec3 sun_dir = normalize(u_sun_dir);
	float sun_elev_lit = smoothstep(-0.02, 0.14, sun_dir.y) * (1.0 - night_f * 0.90) * (0.35 + 0.65 * overcast);
	vec3 bed_pt = v_world_pos + refr_ray * min(refr_path, 3.5);
	float caustic = bed_focus(bed_pt.xz, refr_drop, wind_force * (0.70 + 0.30 * v_flow_speed), sun_dir, sun_elev_lit, cam_dist);

	// Three-band optical absorption + internal surface return polynomial (optics.js / lake-optics.js)
	// No hint_screen_texture copy: blend_mix hardware-transmits the real riverbed below!
	float sediment = clamp(0.16 + 0.24 * v_flow_speed + 0.16 * (1.0 - overcast), 0.0, 0.56);
	float agitation = clamp(v_flow_speed * 0.85 + wake_air, 0.0, 1.0);
	vec3 caustic_tint = vec3(max(0.0, caustic - 1.0)) * u_sun_color * (0.32 * exp(-0.62 * refr_drop));
	vec3 water_body = alpine_scatter(refr_path, refr_drop, vec3(0.0), sediment, agitation, sun_elev_lit, night_f, overcast, water_wn, V_world, sun_dir) + caustic_tint;

	// Subsurface entrained air bubbles beneath choppy rapids, shorelines/piers, and mech Kelvin wakes
	float shore_band = (1.0 - smoothstep(0.015, 0.42, water_depth)) * smoothstep(0.002, 0.022, water_depth);
	float air_level = max(wake_air, max(shore_band * 0.72, smoothstep(0.50, 0.95, v_flow_speed) * 0.40 * crest_val));
	water_body = aerated_subsurface(water_body, air_level, refr_path, water_wn, sun_dir, sun_elev_lit * 0.82, vec3(waves.b, swirls.b, wind_rip.b));

	// Pier / bank / boulder contact darkening meniscus (water.js:1353-1355)
	float contact_shade = 0.24 * (1.0 - smoothstep(0.01, 0.16, optical_depth)) * (1.0 - wake_foam * 0.65);
	water_body *= 1.0 - contact_shade * vec3(0.96, 0.88, 0.78);

	// Lacy streaky Voronoi cellular foam along piers, banks, rapids, and wakes (water.js:1420-1534)
	float weave = (swirls.b - 0.5) * 0.62 + (waves.b - 0.5) * 0.48 + (wind_rip.b - 0.5) * 0.25;
	float voronoi_web = 1.0 - smoothstep(0.08, 0.48, bubble_edge);
	float shore_lace = smoothstep(0.30, 0.82, voronoi_web * 0.74 + weave + shore_band * 0.46);
	float shore_foam = shore_band * shore_lace * 0.68;
	float rapid_mask = smoothstep(0.45, 0.95, v_flow_speed) * detail_fade;
	float rapid_foam = rapid_mask * smoothstep(0.48, 0.88, crest_val + voronoi_web * 0.40 - 0.14) * 0.44;
	float foam = clamp(max(shore_foam + rapid_foam, wake_foam), 0.0, 1.0);

	// Exact dielectric Fresnel for water (n = 1.333)
	float ndotv = clamp(dot(water_vn, VIEW), 0.0, 1.0);
	float fresnel = film_fresnel(ndotv, refr_path);

	float shore_alpha = smoothstep(0.0, 0.055, water_depth);
	float apron_fade = 1.0 - smoothstep(0.80, 1.0, v_bank_mask) * (1.0 - smoothstep(0.04, 0.16, water_depth));
	// Beer-Lambert opacity preserves alpine emerald-teal glacial body while letting shallow cobbles show through
	vec3 view_trans = exp(-vec3(1.28, 0.56, 0.46) * refr_path / max(0.25, u_clarity * 1.02));
	float body_alpha = clamp(1.0 - dot(view_trans, vec3(0.3333)), 0.0, 1.0);
	float alpha = clamp(max(max(body_alpha, fresnel * 0.85), foam * 0.90) * shore_alpha * apron_fade, 0.0, 0.985);
	if (alpha < 0.005) {
		discard;
	}

	float base_rough = mix(0.065, 0.14, clamp(cam_dist / 240.0, 0.0, 1.0));
	float refr_weight = mix(1.0 - fresnel * 0.65, 0.0, foam);

	NORMAL = water_vn;
	EMISSION = water_body * refr_weight;
	ALBEDO = u_foam_color * foam;
	ROUGHNESS = mix(base_rough, 0.88, foam);
	METALLIC = 0.0;
	SPECULAR = mix(0.27, 0.02, foam);
	ALPHA = alpha;
}

void light() {
	vec3 nx = dFdx(NORMAL);
	vec3 ny = dFdy(NORMAL);
	float norm_var = clamp(dot(nx, nx) + dot(ny, ny), 0.0, 0.12);

	float ndl = max(dot(NORMAL, LIGHT), 0.0);
	DIFFUSE_LIGHT += LIGHT_COLOR * (ndl * ATTENUATION / PI);

	float water_mask = clamp((SPECULAR_AMOUNT - 0.02) / 0.25, 0.0, 1.0);
	if (water_mask > 0.001) {
		float nv = max(dot(NORMAL, VIEW), 0.001);
		if (LIGHT_IS_DIRECTIONAL) {
			// Sierra Water (optics.js:225-406): finite solar disk GGX with subpixel normal variance
			vec3 R = 2.0 * nv * NORMAL - VIEW;
			float ldotr = clamp(dot(R, LIGHT), 0.0, 1.0);
			vec3 to_ray = R - LIGHT * ldotr;
			const float sun_rad = 0.00465;
			vec3 closest = normalize(LIGHT + to_ray * min(1.0, sun_rad * inversesqrt(max(1e-6, dot(to_ray, to_ray)))));
			vec3 h_sum = VIEW + closest;
			vec3 H = h_sum * inversesqrt(max(1e-6, dot(h_sum, h_sum)));
			float nh = max(dot(NORMAL, H), 0.0);
			float hv = max(dot(H, VIEW), 0.0);
			float f1 = 1.0 - hv;
			float f2 = f1 * f1;
			float fresnel = 0.0204 + 0.9796 * (f2 * f2 * f1);

			float a = 0.018 + 0.048 * ROUGHNESS;
			float aa = a * a + min(0.0055, 0.075 * norm_var);
			float denom = nh * nh * (aa - 1.0) + 1.0;
			float D = aa / max(1e-5, PI * denom * denom);
			float mask = smoothstep(0.001, 0.08, ndl) * smoothstep(0.0, 0.045, nv);
			float spec = min(14.0, D * fresnel * 0.24 / max(0.18, nv)) * mask * ATTENUATION;

			// Low-sun evening solar sky arc glint path (optics.js:259-313)
			vec3 sun_w = normalize((INV_VIEW_MATRIX * vec4(LIGHT, 0.0)).xyz);
			vec3 r_w = normalize((INV_VIEW_MATRIX * vec4(R, 0.0)).xyz);
			float spread = 1.0 - smoothstep(0.18, 0.44, sun_w.y);
			float haze_arc = 0.0;
			if (spread > 0.001 && r_w.y > -0.02) {
				float phi = clamp(dot(normalize(r_w.xz + vec2(1e-5)), normalize(sun_w.xz + vec2(1e-5))), 0.0, 1.0);
				float elev = r_w.y - 0.62 * sun_w.y;
				float log_phi = log2(max(1e-6, phi));
				float e2 = -1.442695 * elev * elev;
				vec4 hl = exp2(vec4(15.0, 56.0, 68.0, 128.0) * log_phi + vec4(48.0, 1100.0, 16.0, 320.0) * e2);
				float penumbra = 0.42 + 0.58 * ATTENUATION;
				haze_arc = dot(hl, vec4(0.055, 0.36, 0.22, 0.28)) * (fresnel * 1.65 + 0.02) * spread * penumbra;
				haze_arc = min(3.0, haze_arc);
			}

			SPECULAR_LIGHT += LIGHT_COLOR * (spec + haze_arc) * water_mask;
		} else {
			vec3 h_sum = VIEW + LIGHT;
			vec3 H = h_sum * inversesqrt(max(1e-6, dot(h_sum, h_sum)));
			float nh = max(dot(NORMAL, H), 0.0);
			float a = max(0.035, ROUGHNESS * ROUGHNESS);
			float a2 = a * a + min(0.004, 0.05 * norm_var);
			float d = nh * nh * (a2 - 1.0) + 1.0;
			float D = a2 / max(1e-5, PI * d * d);
			SPECULAR_LIGHT += LIGHT_COLOR * (min(8.0, D * 0.04) * ndl * ATTENUATION * water_mask);
		}
	}
}
