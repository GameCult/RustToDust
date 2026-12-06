shader_type spatial;
render_mode cull_back, depth_draw_opaque, fog_disabled;

uniform sampler2D albedo_tex : source_color, filter_linear_mipmap, repeat_disable;
uniform sampler2D skyview_lut : filter_linear, repeat_enable;
uniform vec3 sun_dir = vec3(0.41, 0.59, 0.69);
uniform vec3 sun_transmittance = vec3(0.88, 0.85, 0.78);
uniform float horizon_elev = -0.0124;
uniform float outer_half_extent = 18000.0;
uniform float sea_floor_y = 0.0;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying float v_snow_mask;

float hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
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

vec3 sample_skyview_dir(vec3 dir, vec3 sdir) {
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
	return textureLod(skyview_lut, vec2(u, v), 0.0).rgb;
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_snow_mask = COLOR.r;
}

void fragment() {
	vec3 sdir = normalize(sun_dir);
	vec2 macro_uv = clamp((v_world_pos.xz + outer_half_extent) / (2.0 * outer_half_extent), 0.0, 1.0);
	vec3 macro_alb = texture(albedo_tex, macro_uv).rgb;

	float macro_var = (value_noise(v_world_pos.xz * 0.012) - 0.5) * 0.10;
	float rock_grain = (value_noise(v_world_pos.xz * 0.065) - 0.5) * 0.06;
	vec3 base_alb = clamp(macro_alb * (1.0 + macro_var + rock_grain), 0.0, 1.0);

	float ridge_snow = clamp(v_snow_mask * smoothstep(0.50, 0.78, v_world_normal.y), 0.0, 1.0);
	float sun_wrap = clamp(dot(v_world_normal, sdir) * 0.55 + 0.45, 0.0, 1.0);
	vec3 snow_shade = mix(vec3(0.42, 0.52, 0.70), vec3(0.92, 0.94, 0.98), sun_wrap);
	vec3 lit_alb = mix(base_alb, snow_shade, ridge_snow * 0.48);

	// Dual-scale Rayleigh + height-stratified valley Mie optical depth
	vec3 view_vec = v_world_pos - CAMERA_POSITION_WORLD;
	float dist = length(view_vec);
	vec3 view_dir = view_vec / max(dist, 1e-4);
	float avg_alt = max(0.0, 0.5 * (CAMERA_POSITION_WORLD.y + v_world_pos.y) - sea_floor_y);
	float valley_mie = exp(-avg_alt / 950.0) * 0.000088;
	float rayleigh = exp(-avg_alt / 6800.0) * 0.000042;
	float haze_alpha = clamp(1.0 - exp(-max(0.0, dist - 1150.0) * (valley_mie + rayleigh)), 0.0, 0.88);

	vec3 sky_haze = sample_skyview_dir(view_dir, sdir);
	float sun_align = max(dot(view_dir, sdir), 0.0);
	vec3 inscatter = mix(
		sky_haze * vec3(0.86, 0.92, 1.06),
		sun_transmittance * vec3(1.05, 0.96, 0.86),
		pow(sun_align, 6.0) * 0.35
	);

	NORMAL = normalize((VIEW_MATRIX * vec4(v_world_normal, 0.0)).xyz);
	ALBEDO = lit_alb * (1.0 - haze_alpha);
	EMISSION = inscatter * haze_alpha;
	ROUGHNESS = mix(0.90, 0.55, ridge_snow);
	METALLIC = 0.0;
	SPECULAR = 0.25;
}
