shader_type spatial;
render_mode cull_back, depth_draw_opaque;

// Watertight Sion CGA building shader (Cut 13c).
// Expects RCGA vertex attributes:
//   COLOR.r = ZoneIndex / 255.0
//   COLOR.g = MaterialPaletteId / 255.0
//   COLOR.b = EdgeWearAO (0..1)
//   COLOR.a = BldgLocalSlot / 255.0

uniform sampler2D damage_tex : filter_nearest, repeat_disable;
uniform float has_damage_tex = 0.0;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying flat int v_zone_idx;
varying flat int v_pal_id;
varying flat int v_bldg_slot;
varying float v_edge_ao;

float hash31(vec3 p) {
	p = fract(p * vec3(0.1031, 0.1030, 0.0973));
	p += dot(p, p.yxz + 33.33);
	return fract((p.x + p.y) * p.z);
}

float noise3d(vec3 p) {
	vec3 i = floor(p);
	vec3 f = fract(p);
	vec3 u = f * f * (3.0 - 2.0 * f);
	float n000 = hash31(i + vec3(0.0, 0.0, 0.0));
	float n100 = hash31(i + vec3(1.0, 0.0, 0.0));
	float n010 = hash31(i + vec3(0.0, 1.0, 0.0));
	float n110 = hash31(i + vec3(1.0, 1.0, 0.0));
	float n001 = hash31(i + vec3(0.0, 0.0, 1.0));
	float n101 = hash31(i + vec3(1.0, 0.0, 1.0));
	float n011 = hash31(i + vec3(0.0, 1.0, 1.0));
	float n111 = hash31(i + vec3(1.0, 1.0, 1.0));
	float nx00 = mix(n000, n100, u.x);
	float nx10 = mix(n010, n110, u.x);
	float nx01 = mix(n001, n101, u.x);
	float nx11 = mix(n011, n111, u.x);
	return mix(mix(nx00, nx10, u.y), mix(nx01, nx11, u.y), u.z);
}

vec3 srgb_to_linear(vec3 c) {
	return pow(max(c, vec3(0.0)), vec3(2.2));
}

void get_palette_pbr(int pal, out vec3 albedo_srgb, out float metal, out float rough) {
	if (pal == 0) { albedo_srgb = vec3(0.26, 0.24, 0.22); metal = 0.02; rough = 0.92; }
	else if (pal == 1) { albedo_srgb = vec3(0.40, 0.36, 0.31); metal = 0.02; rough = 0.90; }
	else if (pal == 2) { albedo_srgb = vec3(0.79, 0.65, 0.46); metal = 0.00; rough = 0.87; }
	else if (pal == 3) { albedo_srgb = vec3(0.87, 0.82, 0.75); metal = 0.00; rough = 0.85; }
	else if (pal == 4) { albedo_srgb = vec3(0.72, 0.43, 0.32); metal = 0.00; rough = 0.86; }
	else if (pal == 5) { albedo_srgb = vec3(0.59, 0.64, 0.56); metal = 0.00; rough = 0.86; }
	else if (pal == 6) { albedo_srgb = vec3(0.83, 0.75, 0.60); metal = 0.00; rough = 0.86; }
	else if (pal == 7) { albedo_srgb = vec3(0.64, 0.62, 0.59); metal = 0.04; rough = 0.88; }
	else if (pal == 8) { albedo_srgb = vec3(0.46, 0.46, 0.47); metal = 0.05; rough = 0.87; }
	else if (pal == 9) { albedo_srgb = vec3(0.47, 0.49, 0.52); metal = 0.35; rough = 0.62; }
	else if (pal == 10) { albedo_srgb = vec3(0.55, 0.51, 0.45); metal = 0.02; rough = 0.86; }
	else if (pal == 11) { albedo_srgb = vec3(0.05, 0.08, 0.12); metal = 0.30; rough = 0.14; }
	else if (pal == 12) { albedo_srgb = vec3(0.11, 0.25, 0.14); metal = 0.02; rough = 0.78; }
	else if (pal == 13) { albedo_srgb = vec3(0.54, 0.13, 0.11); metal = 0.02; rough = 0.78; }
	else if (pal == 14) { albedo_srgb = vec3(0.27, 0.18, 0.11); metal = 0.02; rough = 0.82; }
	else if (pal == 15) { albedo_srgb = vec3(0.53, 0.20, 0.12); metal = 0.02; rough = 0.75; }
	else if (pal == 16) { albedo_srgb = vec3(0.24, 0.27, 0.30); metal = 0.04; rough = 0.78; }
	else if (pal == 17) { albedo_srgb = vec3(0.31, 0.34, 0.37); metal = 0.15; rough = 0.78; }
	else { albedo_srgb = vec3(0.76, 0.73, 0.68); metal = 0.00; rough = 0.90; }
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_zone_idx = int(clamp(floor(COLOR.r * 255.0 + 0.5), 0.0, 63.0));
	v_pal_id = int(clamp(floor(COLOR.g * 255.0 + 0.5), 0.0, 18.0));
	v_edge_ao = clamp(COLOR.b, 0.0, 1.0);
	v_bldg_slot = int(clamp(floor(COLOR.a * 255.0 + 0.5), 0.0, 63.0));
}

void fragment() {
	vec3 srgb_col;
	float metal;
	float rough;
	get_palette_pbr(v_pal_id, srgb_col, metal, rough);
	vec3 albedo = srgb_to_linear(srgb_col);

	vec3 wp = v_world_pos;
	float fine_n = noise3d(wp * 2.4);
	float coarse_n = noise3d(wp * 0.28);

	if (v_pal_id == 0 || v_pal_id == 1 || v_pal_id == 10) {
		// Valais gneiss ashlar stone masonry courses + mineral grain
		float row = floor(wp.y * 2.2);
		float col_off = mod(row, 2.0) * 0.5;
		float block_u = fract((wp.x + wp.z) * 0.85 + col_off);
		float course_v = fract(wp.y * 2.2);
		float mortar = smoothstep(0.0, 0.07, block_u) * smoothstep(0.0, 0.08, course_v);
		float stone_tint = mix(0.86, 1.12, hash31(vec3(floor((wp.x + wp.z) * 0.85 + col_off), row, 1.0)));
		albedo *= stone_tint * mix(0.68, 1.0, mortar) * mix(0.90, 1.08, fine_n);
		rough = clamp(rough + (1.0 - mortar) * 0.06, 0.0, 1.0);
	} else if (v_pal_id >= 2 && v_pal_id <= 6 || v_pal_id == 18) {
		// Swiss lime crepis plaster + subtle weathering mottling
		float plaster = mix(0.92, 1.06, fine_n) * mix(0.94, 1.04, coarse_n);
		albedo *= plaster;
	} else if (v_pal_id == 7 || v_pal_id == 8) {
		// Exposed aggregate concrete + horizontal formwork seams
		float lift = smoothstep(0.0, 0.05, fract(wp.y * 0.35));
		float agg = noise3d(wp * 6.5);
		albedo *= mix(0.85, 1.0, lift) * mix(0.88, 1.10, agg);
	} else if (v_pal_id == 9) {
		// Corrugated industrial steel ribs
		float rib = 0.5 + 0.5 * sin((wp.x + wp.z) * 14.0);
		albedo *= mix(0.82, 1.12, rib) * mix(0.94, 1.04, coarse_n);
		rough = clamp(rough + (1.0 - rib) * 0.12, 0.15, 1.0);
	} else if (v_pal_id == 15 || v_pal_id == 16) {
		// Terracotta clay tiles or Valais lauzes slate shingles
		float course = floor((wp.x + wp.z) * 2.1 + wp.y * 2.6);
		float slab_var = hash31(vec3(floor((wp.x - wp.z) * 1.4), course, 3.0));
		float seam = smoothstep(0.0, 0.09, fract((wp.x + wp.z) * 2.1 + wp.y * 2.6));
		albedo *= mix(0.80, 1.16, slab_var) * mix(0.72, 1.0, seam);
	} else if (v_pal_id == 11) {
		// Dark reflective recessed glazing
		albedo *= mix(0.85, 1.18, coarse_n);
	}

	// Baked cavity/edge AO
	albedo *= mix(0.68, 1.04, v_edge_ao);

	// Procedural crack & soot overlay on damaged zones (without rebuilding mesh until collapse)
	if (has_damage_tex > 0.5) {
		vec2 dmg_uv = vec2((float(v_zone_idx) + 0.5) / 64.0, (float(v_bldg_slot) + 0.5) / 64.0);
		float dmg = textureLod(damage_tex, dmg_uv, 0.0).r;
		if (dmg > 0.5) {
			float c1 = abs(noise3d(wp * 1.65) - 0.5);
			float c2 = abs(noise3d(wp * 4.2 + vec3(11.3, 4.7, 7.1)) - 0.5);
			float crack = 1.0 - smoothstep(0.0, 0.055, min(c1, c2 * 1.15));
			float soot = smoothstep(0.22, 0.78, coarse_n * 0.65 + fine_n * 0.35);
			vec3 soot_col = vec3(0.045, 0.040, 0.038);
			albedo = mix(albedo, soot_col, soot * 0.68);
			albedo = mix(albedo, vec3(0.018, 0.016, 0.015), crack * 0.92);
			rough = mix(rough, 0.97, 0.85);
			metal *= 0.25;
		}
	}

	ALBEDO = albedo;
	METALLIC = metal;
	ROUGHNESS = rough;
	SPECULAR = v_pal_id == 11 ? 0.65 : 0.35;
}
