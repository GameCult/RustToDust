shader_type spatial;
render_mode cull_back, depth_draw_opaque;

// Desert Recon Outpost PBR weathering shader (Cut 38g2):
// Precast concrete, Hesco gabion earth-tan, rusted structural steel, corrugated olive metal,
// photovoltaic panels, height-graded wind-blown desert sand accumulation, and SkyVisibility bounce GI.

uniform sampler2DArray pbr_albedo_tex : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray pbr_normal_tex : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray pbr_ormh_tex : filter_linear_mipmap_anisotropic, repeat_enable;
uniform float pbr_layer_scales[8];
uniform float has_pbr_array = 0.0;

global uniform vec4 rtd_weather_surface;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec2 v_uv;
varying float v_mat_id;
varying float v_height_norm;
varying float v_ao;
varying float v_accent;

#include "res://sky_visibility_common.gdshaderinc"

float hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
	return fract(p.x * p.y);
}

float value_noise(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	float a = hash21(i);
	float b = hash21(i + vec2(1.0, 0.0));
	float c = hash21(i + vec2(0.0, 1.0));
	float d = hash21(i + vec2(1.0, 1.0));
	return mix(mix(a, b, u.x), mix(c, d, u.x), u.y);
}

float fbm2(vec2 p) {
	float v = 0.0;
	v += 0.65 * value_noise(p);
	v += 0.35 * value_noise(p * 2.13 + vec2(7.3, 13.1));
	return v;
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_uv = UV;
	v_mat_id = COLOR.r;
	v_height_norm = COLOR.g;
	v_ao = COLOR.b;
	v_accent = COLOR.a;
}

void fragment() {
	vec3 wp = v_world_pos;
	vec3 wn = normalize(v_world_normal);
	float cam_dist = length(CAMERA_POSITION_WORLD - wp);

	// Box-projected world coordinates for crisp, stretch-free micro-grain
	vec3 an = abs(wn);
	vec2 box_uv = (an.y > 0.65) ? wp.xz : ((an.x > an.z) ? wp.zy : wp.xy);
	float n_macro = fbm2(box_uv * 0.65 + vec2(2.1, 5.7));
	float n_micro = value_noise(box_uv * 5.5);
	float n_micro_x = value_noise((box_uv + vec2(0.06, 0.0)) * 5.5);
	float n_micro_y = value_noise((box_uv + vec2(0.0, 0.06)) * 5.5);
	float n_streaks = value_noise(vec2(box_uv.x * 1.4, box_uv.y * 0.25 + n_macro * 1.2));

	vec3 alb = vec3(0.32, 0.29, 0.25);
	float rough = 0.88;
	float metal = 0.02;
	float spec = 0.38;
	float micro_bump = 0.0;

	if (v_mat_id < 0.125) {
		// 0.0: Reinforced precast desert concrete (warm sun-bleached limestone/sand concrete + formwork seams)
		vec3 conc_light = vec3(0.36, 0.31, 0.25);
		vec3 conc_dark = vec3(0.24, 0.20, 0.16);
		float seam = 1.0 - smoothstep(0.0, 0.06, abs(fract(wp.y * 0.625) - 0.5));
		alb = mix(conc_dark, conc_light, n_macro * 0.72 + n_micro * 0.28);
		alb *= (1.0 - seam * 0.16) * mix(0.88, 1.06, v_accent);
		alb = mix(alb, vec3(0.29, 0.24, 0.19), n_streaks * 0.22);
		rough = clamp(0.86 + (n_micro - 0.5) * 0.12, 0.72, 0.96);
		metal = 0.02;
		spec = 0.34;
		micro_bump = (n_micro - 0.5) * 0.16;
	} else if (v_mat_id < 0.375) {
		// 0.25: Hesco bastion geotextile tan/olive filled gabion + wire mesh impression
		vec3 hesco_tan = vec3(0.38, 0.30, 0.20);
		vec3 hesco_shadow = vec3(0.25, 0.19, 0.13);
		float weave = value_noise(box_uv * 11.0);
		float wire = max(
			1.0 - smoothstep(0.0, 0.08, abs(fract(box_uv.x * 2.5) - 0.5)),
			1.0 - smoothstep(0.0, 0.08, abs(fract(box_uv.y * 2.5) - 0.5))
		);
		alb = mix(hesco_shadow, hesco_tan, n_macro * 0.65 + weave * 0.35);
		alb = mix(alb, vec3(0.22, 0.20, 0.18), wire * 0.28 * (1.0 - step(0.85, wn.y)));
		rough = 0.93;
		metal = wire * 0.15;
		spec = 0.30;
		micro_bump = (weave - 0.5) * 0.22;
	} else if (v_mat_id < 0.625) {
		// 0.50: Rusted structural steel / radar mast / reinforcement brackets
		vec3 steel_base = vec3(0.14, 0.13, 0.12);
		vec3 rust_col = vec3(0.26, 0.11, 0.05);
		float rust_w = smoothstep(0.38, 0.78, n_macro * 0.65 + n_streaks * 0.35 + (1.0 - v_accent) * 0.2);
		alb = mix(steel_base, rust_col, rust_w);
		rough = mix(0.48, 0.88, rust_w);
		metal = mix(0.76, 0.22, rust_w);
		spec = 0.56;
		micro_bump = (n_micro - 0.5) * 0.12;
	} else if (v_mat_id < 0.875) {
		// 0.75: Corrugated desert-olive / sun-faded ochre supply container & generator housing
		vec3 paint_olive = vec3(0.21, 0.23, 0.16);
		vec3 paint_ochre = vec3(0.33, 0.24, 0.14);
		vec3 paint_col = mix(paint_olive, paint_ochre, smoothstep(0.25, 0.75, v_accent));
		vec3 chipped_rust = vec3(0.24, 0.11, 0.055);
		float chip = smoothstep(0.68, 0.88, n_macro * 0.6 + n_micro * 0.4);
		alb = mix(paint_col * mix(0.86, 1.08, n_macro), chipped_rust, chip * 0.72);
		rough = mix(0.68, 0.88, chip);
		metal = mix(0.32, 0.18, chip);
		spec = 0.36;
	} else {
		// 1.0: Dark photovoltaic solar panel / armored vent louver
		float cell_grid = max(
			1.0 - smoothstep(0.0, 0.05, abs(fract(v_uv.x * 6.0) - 0.5)),
			1.0 - smoothstep(0.0, 0.05, abs(fract(v_uv.y * 4.0) - 0.5))
		);
		vec3 silicon = vec3(0.035, 0.055, 0.095);
		vec3 frame = vec3(0.26, 0.25, 0.24);
		alb = mix(silicon, frame, cell_grid * 0.45 * v_accent);
		rough = mix(0.18, 0.55, cell_grid * v_accent);
		metal = mix(0.35, 0.65, cell_grid * v_accent);
		spec = 0.72;
	}

	// Height-graded wind-blown desert sand accumulation at wall bases & flat roofs/ledges
	float wind_drift = fbm2(wp.xz * 0.35 + vec2(3.7, 9.2));
	float sand_foot = (1.0 - smoothstep(0.02, 0.30, v_height_norm)) * smoothstep(-0.25, 0.55, wn.y);
	sand_foot *= clamp(0.62 + 0.55 * wind_drift, 0.0, 1.0);
	float sand_ledge = smoothstep(0.72, 0.96, wn.y) * smoothstep(0.32, 0.75, wind_drift) * (1.0 - step(0.88, v_mat_id) * 0.78);
	float sand_w = clamp(max(sand_foot * 0.88, sand_ledge * 0.45), 0.0, 0.88);

	if (sand_w > 0.01) {
		vec3 sand_alb = vec3(0.415, 0.205, 0.075);
		float sand_rough = 0.89;
		if (has_pbr_array > 0.5 && cam_dist < 420.0) {
			float sand_sc = max(0.5, pbr_layer_scales[7]) * 1.4;
			vec2 suv = wp.xz / sand_sc;
			sand_alb = texture(pbr_albedo_tex, vec3(suv, 7.0)).rgb;
			sand_rough = texture(pbr_ormh_tex, vec3(suv, 7.0)).g;
		}
		alb = mix(alb, sand_alb, sand_w);
		rough = mix(rough, sand_rough, sand_w);
		metal = mix(metal, 0.02, sand_w);
		spec = mix(spec, 0.38, sand_w);
	}

	if (rtd_weather_surface.x > 0.01) {
		float wet = clamp(rtd_weather_surface.x, 0.0, 1.0);
		alb *= mix(1.0, 0.78, wet * 0.7);
		rough = mix(rough, 0.42, wet * 0.55);
	}

	if (cam_dist < 90.0 && abs(micro_bump) > 0.001) {
		float bump_fade = 1.0 - smoothstep(35.0, 90.0, cam_dist);
		vec2 grad_2d = vec2(n_micro - n_micro_x, n_micro - n_micro_y) * (1.8 * bump_fade);
		vec3 bump_w = (an.y > 0.65)
			? vec3(grad_2d.x, 0.0, grad_2d.y)
			: ((an.x > an.z) ? vec3(0.0, grad_2d.y, grad_2d.x) : vec3(grad_2d.x, grad_2d.y, 0.0));
		wn = normalize(wn + bump_w * abs(micro_bump) * 4.0);
	}

	NORMAL = normalize((VIEW_MATRIX * vec4(wn, 0.0)).xyz);
	ALBEDO = alb;
	ROUGHNESS = rough;
	METALLIC = metal;
	SPECULAR = spec;

	float pad_y = wp.y - v_height_norm * 6.0;
	float base_ao = clamp(v_ao * (1.0 - sand_foot * 0.14), 0.25, 1.0);
	vec3 bounce_gi;
	apply_sky_visibility_and_bounce(
		wp, normalize(v_world_normal), alb, pad_y,
		base_ao, 0.32,
		AO, AO_LIGHT_AFFECT, bounce_gi);
	EMISSION = bounce_gi;
}
