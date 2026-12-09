// Shared analytic truncated-cone volumetric beam raymarch helpers (Cut 27b).
// Included by both floodlight_beam_cone.gdshader and drone_beam_cone.gdshader.

float beam_hash21(vec2 p) {
	vec3 p3 = fract(vec3(p.xyx) * 0.1031);
	p3 += dot(p3, p3.yzx + 33.33);
	return fract((p3.x + p3.y) * p3.z);
}

float beam_value_noise(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	float a = beam_hash21(i);
	float b = beam_hash21(i + vec2(1.0, 0.0));
	float c = beam_hash21(i + vec2(0.0, 1.0));
	float d = beam_hash21(i + vec2(1.0, 1.0));
	return mix(mix(a, b, u.x), mix(c, d, u.x), u.y);
}

float beam_hg_phase(float cos_theta, float g) {
	float g2 = g * g;
	float denom = max(0.08, 1.0 + g2 - 2.0 * g * cos_theta);
	return (1.0 - g2) / (4.0 * 3.14159265 * pow(denom, 1.5));
}

bool beam_hit_truncated_cone(vec3 ro, vec3 rd, float p_len, float p_r0, float p_r1, out float outEnter, out float outExit) {
	float k = (p_r1 - p_r0) / max(0.01, p_len);
	float k2 = k * k;
	float r_at_ro = p_r0 + k * ro.z;

	float a = dot(rd.xy, rd.xy) - k2 * rd.z * rd.z;
	float b = dot(ro.xy, rd.xy) - k * r_at_ro * rd.z;
	float c = dot(ro.xy, ro.xy) - r_at_ro * r_at_ro;

	float tMin = 1e9;
	float tMax = -1e9;
	bool hit = false;

	if (abs(a) > 1e-6) {
		float disc = b * b - a * c;
		if (disc >= 0.0) {
			float sq = sqrt(disc);
			float t0 = (-b - sq) / a;
			float t1 = (-b + sq) / a;
			float z0 = ro.z + t0 * rd.z;
			if (z0 >= 0.0 && z0 <= p_len) {
				tMin = min(tMin, t0);
				tMax = max(tMax, t0);
				hit = true;
			}
			float z1 = ro.z + t1 * rd.z;
			if (z1 >= 0.0 && z1 <= p_len) {
				tMin = min(tMin, t1);
				tMax = max(tMax, t1);
				hit = true;
			}
		}
	} else if (abs(b) > 1e-6) {
		float t0 = -0.5 * c / b;
		float z0 = ro.z + t0 * rd.z;
		if (z0 >= 0.0 && z0 <= p_len) {
			tMin = min(tMin, t0);
			tMax = max(tMax, t0);
			hit = true;
		}
	}

	// End cap planes z = 0 (p_r0) and z = p_len (p_r1)
	if (abs(rd.z) > 1e-6) {
		float tz0 = -ro.z / rd.z;
		vec2 p0 = ro.xy + rd.xy * tz0;
		if (dot(p0, p0) <= p_r0 * p_r0) {
			tMin = min(tMin, tz0);
			tMax = max(tMax, tz0);
			hit = true;
		}
		float tz1 = (p_len - ro.z) / rd.z;
		vec2 p1 = ro.xy + rd.xy * tz1;
		if (dot(p1, p1) <= p_r1 * p_r1) {
			tMin = min(tMin, tz1);
			tMax = max(tMax, tz1);
			hit = true;
		}
	}

	outEnter = tMin;
	outExit = tMax;
	return hit && (outExit > outEnter);
}

float beam_eval_cone_sample(
	vec3 p_local,
	float p_len,
	float p_r0,
	float p_k,
	float p_radial_pow,
	float p_axial_falloff,
	float p_tip_ramp_m,
	float p_end_fade_ratio,
	vec3 p_origin_world,
	mat3 p_rot_world,
	float p_time_sec
) {
	float z_m = clamp(p_local.z, 0.0, p_len);
	float r_here = p_r0 + p_k * z_m;
	float r_norm = length(p_local.xy) / max(0.01, r_here);
	float radial = pow(clamp(1.0 - r_norm * r_norm, 0.0, 1.0), p_radial_pow);
	float axial = 1.0 / (1.0 + p_axial_falloff * z_m * z_m);
	float tip_ramp = smoothstep(0.0, p_tip_ramp_m, z_m);
	float end_fade = smoothstep(p_len, p_len * p_end_fade_ratio, z_m);

	vec3 wp = p_origin_world + p_rot_world * p_local;
	float mist = beam_value_noise(wp.xz * 0.12 + vec2(p_time_sec * 0.16, wp.y * 0.08));
	float mist_mod = mix(0.84, 1.16, mist);
	return radial * axial * tip_ramp * end_fade * mist_mod;
}

float beam_simpson_integral(
	vec3 p_ro,
	vec3 p_rd,
	float p_t_enter,
	float p_t_clip_exit,
	float p_len,
	float p_r0,
	float p_r1,
	float p_radial_pow,
	float p_axial_falloff,
	float p_tip_ramp_m,
	float p_end_fade_ratio,
	float p_max_path_len,
	vec3 p_origin_world,
	mat3 p_rot_world,
	float p_time_sec
) {
	float pathLen = p_t_clip_exit - p_t_enter;
	float k = (p_r1 - p_r0) / max(0.01, p_len);
	float s0 = p_t_enter + 0.12 * pathLen;
	float s1 = 0.5 * (p_t_enter + p_t_clip_exit);
	float s2 = p_t_clip_exit - 0.12 * pathLen;
	float d0 = beam_eval_cone_sample(p_ro + p_rd * s0, p_len, p_r0, k, p_radial_pow, p_axial_falloff, p_tip_ramp_m, p_end_fade_ratio, p_origin_world, p_rot_world, p_time_sec);
	float d1 = beam_eval_cone_sample(p_ro + p_rd * s1, p_len, p_r0, k, p_radial_pow, p_axial_falloff, p_tip_ramp_m, p_end_fade_ratio, p_origin_world, p_rot_world, p_time_sec);
	float d2 = beam_eval_cone_sample(p_ro + p_rd * s2, p_len, p_r0, k, p_radial_pow, p_axial_falloff, p_tip_ramp_m, p_end_fade_ratio, p_origin_world, p_rot_world, p_time_sec);
	return ((d0 + 4.0 * d1 + d2) / 6.0) * min(pathLen, p_max_path_len);
}

float beam_compute_scatter_energy(
	float p_integral,
	vec3 p_ray_world,
	vec3 p_beam_world_dir,
	float p_cam_dist,
	float p_t_enter,
	float p_t_scene,
	float p_activation,
	vec4 p_env,
	float p_dist_fade,
	float p_energy_gain,
	float p_soft_depth_m,
	float p_rolloff_k
) {
	float phase = clamp(beam_hg_phase(dot(p_ray_world, p_beam_world_dir), 0.56), 0.10, 1.35);
	float night_factor = clamp(p_env.x, 0.0, 1.0);
	float fog_mix = clamp(p_env.z, 0.0, 1.0);
	float precip = clamp(p_env.w, 0.0, 1.0);

	// Extinguish distant cone scatter through intervening valley fog (Beer-Lambert).
	float cam_sigma = 0.0006 + 0.0085 * fog_mix + 0.0022 * precip;
	float cam_fog_transmittance = exp(-p_cam_dist * cam_sigma);

	// Dim beams against bright daylight sky/fog so twilight/storm transitions never clip solid white.
	float night_contrast = mix(0.18, 1.0, smoothstep(0.0, 0.75, night_factor));
	float scatter_boost = mix(1.0, 1.45, night_factor);
	float scatter_density = mix(0.16, 0.34 * scatter_boost, clamp(fog_mix * 0.75 + precip * 0.6, 0.0, 1.0)) * p_activation;

	float soft_depth = clamp((p_t_scene - p_t_enter) / p_soft_depth_m, 0.0, 1.0);
	float energy = p_integral * scatter_density * (0.45 + 0.85 * phase) * p_energy_gain * p_dist_fade * soft_depth * cam_fog_transmittance * night_contrast;
	return energy / (1.0 + p_rolloff_k * energy);
}
