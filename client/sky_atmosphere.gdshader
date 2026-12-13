shader_type sky;

// Forward+ Vulkan precomputed Bruneton/Hillaire atmospheric scattering skybox
// (3D volumetric clouds render post-sky in VolumetricCompositorEffect).

uniform sampler2D skyview_lut : filter_linear, repeat_enable;
uniform vec3 sun_dir = vec3(0.41, 0.59, 0.69);
uniform vec3 sun_transmittance = vec3(0.88, 0.85, 0.78);
uniform float horizon_elev = -0.0124;
uniform float sun_disc_intensity = 8.5;
uniform float mie_aureole_strength = 0.24;
uniform float sky_exposure = 1.0;
uniform float cubemap_horizon_clamp = 1.0;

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

	if (!AT_CUBEMAP_PASS && LIGHT0_ENABLED) {
		float sun_dot = dot(dir, sdir);
		float disc = smoothstep(0.99985, 0.99997, sun_dot);
		float limb = smoothstep(0.99985, 0.99999, sun_dot) * 0.35 + 0.65;
		float aureole = pow(max(sun_dot, 0.0), 64.0) * mie_aureole_strength;
		float horizon_fade = smoothstep(-0.02, 0.04, dir.y);
		sky_rad += sun_transmittance * (disc * limb * sun_disc_intensity + aureole) * horizon_fade;
	} else if (AT_CUBEMAP_PASS && cubemap_horizon_clamp > 0.01) {
		vec3 zenith_rad = textureLod(skyview_lut, vec2(0.5, 0.99), 0.0).rgb * sky_exposure;
		float zenith_lum = max(0.04 * sky_exposure, dot(zenith_rad, vec3(0.2126, 0.7152, 0.0722)));
		float sky_lum = dot(sky_rad, vec3(0.2126, 0.7152, 0.0722));
		if (dir.y >= -0.05) {
			float horizon_w = 1.0 - smoothstep(0.0, 0.30, abs(dir.y));
			float max_lum = zenith_lum * 1.18;
			float clamped_lum = (sky_lum > max_lum) ? (max_lum + (sky_lum - max_lum) * 0.18) : sky_lum;
			vec3 clamped_rad = sky_rad * (clamped_lum / max(sky_lum, 1e-4));
			sky_rad = mix(sky_rad, clamped_rad, horizon_w * cubemap_horizon_clamp);
		}
		if (dir.y < 0.0) {
			float ground_w = (1.0 - smoothstep(-0.22, 0.02, dir.y)) * cubemap_horizon_clamp;
			vec3 ground_bounce = vec3(zenith_lum * 0.34) * vec3(1.06, 0.97, 0.85);
			sky_rad = mix(sky_rad, max(sky_rad, ground_bounce), ground_w);
		}
	}

	COLOR = sky_rad;
}
