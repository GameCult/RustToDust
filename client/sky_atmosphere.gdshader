shader_type sky;

// Forward+ Vulkan precomputed Bruneton/Hillaire atmospheric scattering skybox
// + curved-dome layered fBm Alpine cumulus & cirrus clouds with directional self-shadowing.

uniform sampler2D skyview_lut : filter_linear, repeat_enable;
uniform vec3 sun_dir = vec3(0.41, 0.59, 0.69);
uniform vec3 sun_transmittance = vec3(0.88, 0.85, 0.78);
uniform float horizon_elev = -0.0124;
uniform float sun_disc_intensity = 8.5;
uniform float mie_aureole_strength = 0.24;
uniform float sky_exposure = 1.0;
uniform float cloud_coverage : hint_range(0.0, 1.5) = 1.0;

float hash21(vec2 p) {
	p = fract(p * vec2(127.1, 311.7));
	p += dot(p, p + 34.45);
	return fract(p.x * p.y);
}

float value_noise(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	return mix(
		mix(hash21(i), hash21(i + vec2(1.0, 0.0)), u.x),
		mix(hash21(i + vec2(0.0, 1.0)), hash21(i + vec2(1.0, 1.0)), u.x),
		u.y
	);
}

float fbm4(vec2 p) {
	float v = 0.0;
	float a = 0.5;
	mat2 rot = mat2(vec2(0.8, 0.6), vec2(-0.6, 0.8));
	for (int i = 0; i < 4; i++) {
		v += a * value_noise(p);
		p = rot * p * 2.04 + vec2(11.3, 7.1);
		a *= 0.5;
	}
	return v;
}

float fbm3(vec2 p) {
	float v = 0.0;
	float a = 0.5;
	mat2 rot = mat2(vec2(0.8, -0.6), vec2(0.6, 0.8));
	for (int i = 0; i < 3; i++) {
		v += a * value_noise(p);
		p = rot * p * 2.06 + vec2(5.7, 13.9);
		a *= 0.5;
	}
	return v;
}

void sky() {
	vec3 dir = normalize(EYEDIR);
	vec3 sdir = normalize(sun_dir);

	vec2 dir_xz = dir.xz;
	vec2 sun_xz = sdir.xz;
	float dir_len = length(dir_xz);
	float sun_len = length(sun_xz);
	float u = 0.0;
	if (dir_len > 1e-5 && sun_len > 1e-5) {
		vec2 d2 = dir_xz / dir_len;
		vec2 s2 = sun_xz / sun_len;
		float c = clamp(dot(d2, s2), -1.0, 1.0);
		float s = d2.x * s2.y - d2.y * s2.x;
		float dphi = atan(s, c);
		if (dphi < 0.0) {
			dphi += 2.0 * PI;
		}
		u = dphi / (2.0 * PI);
	}

	float alpha = asin(clamp(dir.y, -1.0, 1.0));
	float v;
	if (alpha >= horizon_elev) {
		float l = sqrt(clamp((alpha - horizon_elev) / max(0.0001, PI * 0.5 - horizon_elev), 0.0, 1.0));
		v = 0.5 + 0.5 * l;
	} else {
		float l = sqrt(clamp((horizon_elev - alpha) / max(0.0001, PI * 0.5 + horizon_elev), 0.0, 1.0));
		v = 0.5 - 0.5 * l;
	}
	v = clamp(v, 0.5 / 128.0, 127.5 / 128.0);

	vec3 sky_rad = textureLod(skyview_lut, vec2(u, v), 0.0).rgb * sky_exposure;

	float cloud_occlude = 0.0;
	if (dir.y > 0.008 && cloud_coverage > 0.01) {
		float horizon_fade = smoothstep(0.008, 0.085, dir.y);
		vec3 sky_ambient = max(vec3(0.22, 0.28, 0.42), textureLod(skyview_lut, vec2(u, 0.72), 0.0).rgb * sky_exposure);

		// High thin cirrus layer
		float t_cirrus = 4200.0 / (dir.y + 0.14);
		vec2 uv_cirrus = dir.xz * (t_cirrus * vec2(0.00009, 0.00026)) + vec2(TIME * 0.0009, TIME * -0.0004);
		float cirrus_n = fbm3(uv_cirrus);
		float cirrus = smoothstep(0.52, 0.80, cirrus_n) * 0.28 * clamp(cloud_coverage, 0.0, 1.0);
		vec3 cirrus_col = mix(sky_ambient * 1.20, sun_transmittance * 1.25, 0.68);
		sky_rad = mix(sky_rad, cirrus_col, cirrus * horizon_fade);

		// Curved-dome Alpine cumulus layer
		float t_cloud = 2400.0 / (dir.y + 0.11);
		vec2 uv_cloud = dir.xz * (t_cloud * 0.00055) + vec2(TIME * 0.0018, TIME * -0.0009);
		float base_n = fbm4(uv_cloud);
		float detail_n = fbm3(uv_cloud * 2.8 + vec2(base_n * 0.45));
		float thresh_shift = (1.0 - clamp(cloud_coverage, 0.0, 1.3)) * 0.20;
		float cover = smoothstep(0.48 + thresh_shift, 0.72 + thresh_shift, base_n * 0.72 + detail_n * 0.28);

		float shadow_tap = smoothstep(0.44 + thresh_shift, 0.72 + thresh_shift, fbm4(uv_cloud + sdir.xz * 0.085));
		float light_term = mix(1.0, 0.30, shadow_tap);
		float silver_lining = pow(max(dot(dir, sdir), 0.0), 10.0) * 0.95;
		vec3 cloud_lit = sky_ambient * mix(vec3(0.54, 0.62, 0.78), vec3(1.55, 1.48, 1.38) * sun_transmittance, light_term)
			+ sun_transmittance * silver_lining * (1.0 - shadow_tap * 0.65);

		float cloud_alpha = cover * 0.90 * horizon_fade;
		sky_rad = mix(sky_rad, cloud_lit, cloud_alpha);
		cloud_occlude = cloud_alpha;
	}

	if (!AT_CUBEMAP_PASS && LIGHT0_ENABLED) {
		float sun_dot = dot(dir, sdir);
		float disc = smoothstep(0.99985, 0.99997, sun_dot);
		float limb = smoothstep(0.99985, 0.99999, sun_dot) * 0.35 + 0.65;
		float aureole = pow(max(sun_dot, 0.0), 64.0) * mie_aureole_strength;
		float horizon_fade = smoothstep(-0.02, 0.04, dir.y);
		sky_rad += sun_transmittance * (disc * limb * sun_disc_intensity * (1.0 - cloud_occlude * 0.82) + aureole * (1.0 - cloud_occlude * 0.45)) * horizon_fade;
	}

	COLOR = sky_rad;
}
