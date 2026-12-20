shader_type spatial;
render_mode cull_disabled, depth_draw_opaque;

global uniform sampler3D rtd_flow_field;
global uniform vec3 rtd_flow_origin;
global uniform vec3 rtd_flow_inv_extent;
global uniform vec4 rtd_weather_wind;

uniform int flag_kind = 0; // 0 = Valais 13-star, 1 = Sion 2-star

varying vec2 v_uv;
varying float v_wave_slope;

float sd_star5(vec2 p, float r, float rf) {
	const vec2 k1 = vec2(0.809016994375, -0.587785252292);
	const vec2 k2 = vec2(-k1.x, k1.y);
	p.x = abs(p.x);
	p -= 2.0 * max(dot(k1, p), 0.0) * k1;
	p -= 2.0 * max(dot(k2, p), 0.0) * k2;
	p.x = abs(p.x);
	p.y -= r;
	vec2 ba = rf * vec2(-k1.y, k1.x) - vec2(0.0, 1.0);
	float h = clamp(dot(p, ba) / dot(ba, ba), 0.0, r);
	return length(p - ba * h) * sign(p.y * ba.x - p.x * ba.y);
}

void vertex() {
	v_uv = UV;
	vec3 world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	float weight = pow(clamp(UV.x, 0.0, 1.0), 1.35);
	float phase = INSTANCE_CUSTOM.g * 6.2831853 + dot(world_pos.xz, vec2(0.11, 0.17));

	vec3 flow_uv = (world_pos - rtd_flow_origin) * rtd_flow_inv_extent;
	vec3 edge_fade = smoothstep(vec3(0.0), vec3(0.10), flow_uv) *
		smoothstep(vec3(1.0), vec3(0.90), flow_uv);
	float in_flow = edge_fade.x * edge_fade.y * edge_fade.z;

	vec4 flow_sample = vec4(0.0);
	if (in_flow > 0.001) {
		flow_sample = textureLod(rtd_flow_field, clamp(flow_uv, vec3(0.0), vec3(1.0)), 0.0);
	}

	vec3 flow_vel = flow_sample.rgb;
	float shock_p = flow_sample.a;
	float wind_speed = max(0.0, rtd_weather_wind.w);
	float wind_t = clamp(wind_speed / 10.0, 0.0, 1.0);
	float flow_boost = clamp(length(flow_vel) * 0.15 + shock_p * 1.4, 0.0, 2.5);
	float gust_amp = mix(0.28, 1.15, clamp(wind_speed / 8.0, 0.0, 1.0)) + flow_boost;
	float wave_freq = mix(1.6, 5.2, wind_t);

	float t = TIME;
	float wave1 = sin(t * wave_freq - UV.x * 7.2 + phase) * 0.20;
	float wave2 = sin(t * (wave_freq * 1.95) - UV.x * 13.5 + UV.y * 3.6 + phase * 1.3) * 0.075;
	float lateral = (wave1 + wave2) * weight * gust_amp;
	v_wave_slope = cos(t * wave_freq - UV.x * 7.2 + phase) * weight;

	// Local Z displacement ripples perpendicular to flag plane; slight billow lift & flow push
	VERTEX.z += lateral;
	VERTEX.y -= weight * 0.08 * (1.0 - min(1.0, gust_amp * 0.5));

	vec3 combined_vel = rtd_weather_wind.xyz * 0.35;
	if (in_flow > 0.001) {
		combined_vel += flow_vel;
	}
	if (length(combined_vel) > 0.05) {
		mat3 inv_model = transpose(mat3(MODEL_MATRIX));
		vec3 inv_scale = vec3(
			1.0 / max(0.01, length(MODEL_MATRIX[0].xyz)),
			1.0 / max(0.01, length(MODEL_MATRIX[1].xyz)),
			1.0 / max(0.01, length(MODEL_MATRIX[2].xyz))
		);
		vec3 local_flow = (inv_model * (combined_vel * 0.035)) * (inv_scale * inv_scale);
		VERTEX += local_flow * weight;
	}
}

void fragment() {
	vec3 white_col = vec3(0.91, 0.91, 0.89);
	vec3 red_col = vec3(0.68, 0.015, 0.022);
	vec3 col;

	if (flag_kind == 0) {
		// Canonical Canton Valais 13-Star Flag: white hoist / red fly + 4 (red) + 5 (split) + 4 (white) = 13 stars
		bool on_right = v_uv.x >= 0.5;
		col = on_right ? red_col : white_col;
		float aspect = 1.5;
		vec2 p_aspect = vec2(v_uv.x * aspect, v_uv.y);
		float star_r = 0.066;

		float d = 10.0;
		// Left red column (4 stars) & right white column (4 stars)
		for (int i = 0; i < 4; i++) {
			float sy = 0.20 + float(i) * 0.20;
			d = min(d, sd_star5(p_aspect - vec2(0.24 * aspect, sy), star_r, 0.42));
			d = min(d, sd_star5(p_aspect - vec2(0.76 * aspect, sy), star_r, 0.42));
		}
		// Center split column (5 stars along seam, half red / half white)
		for (int i = 0; i < 5; i++) {
			float sy = 0.14 + float(i) * 0.18;
			d = min(d, sd_star5(p_aspect - vec2(0.50 * aspect, sy), star_r, 0.42));
		}

		if (d < 0.0) {
			col = on_right ? white_col : red_col;
		}
	} else {
		// Sion 2-Star Flag: white upper chief with 2 red stars, red lower field
		bool in_chief = v_uv.y >= 0.55;
		col = in_chief ? white_col : red_col;
		if (in_chief) {
			float aspect = 1.5;
			vec2 p_aspect = vec2(v_uv.x * aspect, v_uv.y);
			float d = min(
				sd_star5(p_aspect - vec2(0.33 * aspect, 0.775), 0.11, 0.42),
				sd_star5(p_aspect - vec2(0.67 * aspect, 0.775), 0.11, 0.42)
			);
			if (d < 0.0) {
				col = red_col;
			}
		}
	}

	float fold_shade = 1.0 + v_wave_slope * 0.12;
	ALBEDO = clamp(col * fold_shade, 0.0, 1.0);
	NORMAL = FRONT_FACING ? NORMAL : -NORMAL;
	ROUGHNESS = 0.78;
	SPECULAR = 0.15;
	BACKLIGHT = ALBEDO * 0.30;
}
