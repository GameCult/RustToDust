shader_type spatial;
render_mode cull_back, depth_draw_opaque;

// Real-time Forward+ Vulkan port of Brokkr's 6-layer MechPaint.
// Samples 3D procedural noise in rest-pose object space (v_local_pos, v_local_nrm)
// so weathering never swims during skeletal/joint animation or chassis motion.
//
// Expects baked vertex COLOR_0:
//   R = geometric cavity AO (0 = deep crevice, 1 = open exposed face)
//   G = convex dihedral edge curvature (0 = flat, 1 = sharp exposed edge)
//   B = per-island connected-component hash (0..1)
//   A = rest-pose height above ground (meters / 6.0, clamped 0..1)
//
// Live combat channels (via INSTANCE_CUSTOM or uniform fallback for non-MultiMesh):
//   INSTANCE_CUSTOM.x / scorch    (0..1) -> char/soot darkening + matte roughness
//   INSTANCE_CUSTOM.y / heat_glow (0..1) -> incandescent orange-red emission without cloning materials

uniform vec4 base_color : source_color = vec4(0.306, 0.341, 0.251, 1.0);
uniform float roughness : hint_range(0.0, 1.0) = 0.58;
uniform float metallic : hint_range(0.0, 1.0) = 0.28;
uniform float tone_variation : hint_range(0.0, 1.0) = 0.30;
uniform float mottle : hint_range(0.0, 2.0) = 1.0;
uniform float noise_scale : hint_range(0.1, 10.0) = 1.0;

uniform float grime : hint_range(0.0, 2.0) = 0.90;
uniform vec4 grime_color : source_color = vec4(0.145, 0.133, 0.114, 1.0);

uniform float streaks : hint_range(0.0, 2.0) = 0.95;
uniform float dust : hint_range(0.0, 2.0) = 0.55;
uniform vec4 dust_color : source_color = vec4(0.451, 0.431, 0.388, 1.0);

uniform float wear : hint_range(0.0, 2.5) = 0.95;
uniform vec4 chip_color : source_color = vec4(0.460, 0.470, 0.465, 1.0);
uniform float chip_metallic : hint_range(0.0, 1.0) = 0.85;
uniform float chip_roughness : hint_range(0.0, 1.0) = 0.22;
uniform vec4 primer_color : source_color = vec4(0.345, 0.325, 0.286, 1.0);

uniform float mud : hint_range(0.0, 2.0) = 1.0;
uniform float mud_top : hint_range(0.1, 5.0) = 1.45;
uniform vec4 mud_color : source_color = vec4(0.180, 0.148, 0.118, 1.0);
uniform float wet : hint_range(0.0, 2.0) = 0.60;
uniform float wet_top : hint_range(0.1, 6.0) = 2.80;

uniform float scorch : hint_range(0.0, 1.0) = 0.0;
uniform float heat_glow : hint_range(0.0, 1.0) = 0.0;
uniform float heat_emission_energy : hint_range(0.0, 8.0) = 2.6;
uniform bool use_vertex_material = false;
uniform sampler2D paint_palette_lut : filter_nearest, repeat_disable;
uniform bool use_palette_lut = false;

varying vec3 v_local_pos;
varying vec3 v_local_nrm;
varying vec4 v_color;
varying vec4 v_mat_data;
varying float v_scorch;
varying float v_heat;
varying float v_reentry;
varying float v_role;
varying float v_alpha;
varying float v_cam_dist;

// Safe remapping helper supporting inverted bounds (lo > hi) without GLSL smoothstep UB.
float map_range(float v, float lo, float hi, float out_lo, float out_hi) {
	float denom = hi - lo;
	float t = abs(denom) > 1e-6 ? clamp((v - lo) / denom, 0.0, 1.0) : 0.0;
	t = t * t * (3.0 - 2.0 * t);
	return mix(out_lo, out_hi, t);
}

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
	float nxy0 = mix(nx00, nx10, u.y);
	float nxy1 = mix(nx01, nx11, u.y);
	return mix(nxy0, nxy1, u.z);
}

float fbm2(vec3 p) {
	// Rotate second octave to eliminate cubic lattice grid alignment
	const mat3 rot = mat3(
		vec3(0.80, -0.48, 0.36),
		vec3(0.60, 0.64, -0.48),
		vec3(0.00, 0.60, 0.80)
	);
	float a = noise3d(p);
	float b = noise3d((rot * p) * 2.17 + vec3(17.3, 9.1, 23.7));
	float c = noise3d((rot * p) * 4.61 + vec3(5.7, 31.4, 11.2));
	return a * 0.55 + b * 0.30 + c * 0.15;
}

vec3 rgb_to_hsv(vec3 c) {
	vec4 K = vec4(0.0, -1.0 / 3.0, 2.0 / 3.0, -1.0);
	vec4 p = mix(vec4(c.bg, K.wz), vec4(c.gb, K.xy), step(c.b, c.g));
	vec4 q = mix(vec4(p.xyw, c.r), vec4(c.r, p.yzx), step(p.x, c.r));
	float d = q.x - min(q.w, q.y);
	float e = 1.0e-6;
	return vec3(abs(q.z + (q.w - q.y) / (6.0 * d + e)), d / (q.x + e), q.x);
}

vec3 hsv_to_rgb(vec3 c) {
	vec4 K = vec4(1.0, 2.0 / 3.0, 1.0 / 3.0, 3.0);
	vec3 p = abs(fract(c.xxx + K.xyz) * 6.0 - K.www);
	return c.z * mix(K.xxx, clamp(p - K.xxx, 0.0, 1.0), c.y);
}

void vertex() {
	v_local_pos = VERTEX;
	v_local_nrm = NORMAL;
	v_color = COLOR;
	v_mat_data = vec4(UV.x, UV.y, UV2.x, UV2.y);
	v_scorch = clamp(max(INSTANCE_CUSTOM.x, scorch), 0.0, 1.0);
	v_reentry = step(1.5, INSTANCE_CUSTOM.y);
	v_heat = v_reentry > 0.5
		? clamp(INSTANCE_CUSTOM.y - 2.0, 0.0, 1.0)
		: clamp(max(INSTANCE_CUSTOM.y, heat_glow), 0.0, 1.0);
	v_role = INSTANCE_CUSTOM.z;
	v_alpha = use_vertex_material ? clamp(INSTANCE_CUSTOM.w, 0.0, 1.0) : 1.0;
	v_cam_dist = length((MODELVIEW_MATRIX * vec4(VERTEX, 1.0)).xyz);
}

void fragment() {
	if (v_alpha < 0.99) {
		float dither = fract(sin(dot(floor(FRAGCOORD.xy), vec2(12.9898, 78.233))) * 43758.5453);
		if (v_alpha < dither) {
			discard;
		}
	}

	vec3 mat_base_col = base_color.rgb;
	float mat_rough = roughness;
	float mat_metal = metallic;
	float mat_wear = wear;
	float mat_mud = mud;
	float mat_grime = grime;
	float mat_static_emit = 0.0;
	float mat_coat = 0.55;
	float mat_coat_rgh = 0.22;
	if (use_vertex_material) {
		int band = int(floor((v_mat_data.w + 0.5) * 0.5));
		mat_rough = clamp(v_mat_data.w - float(band) * 2.0, 0.08, 0.95);
		mat_base_col = clamp(v_mat_data.rgb, vec3(0.0), vec3(1.0));
		int role = clamp(int(floor(v_role + 0.5)), 0, 255);
		if (band == 0) {
			mat_metal = 0.12;
			mat_coat = 0.40;
			mat_coat_rgh = 0.24;
		} else if (band == 1) {
			mat_metal = 0.55;
			mat_coat = 0.22;
			mat_coat_rgh = 0.28;
		} else if (band == 2) {
			mat_metal = 0.85;
			mat_coat = 0.0;
			mat_coat_rgh = 0.35;
		} else if (band == 3) {
			if (use_palette_lut) {
				vec4 armor_rgba = texelFetch(paint_palette_lut, ivec2(0, role), 0);
				vec4 pbr_rgba = texelFetch(paint_palette_lut, ivec2(3, role), 0);
				mat_base_col = armor_rgba.rgb;
				mat_metal = pbr_rgba.r;
				mat_rough = pbr_rgba.g;
			} else {
				mat_base_col = vec3(0.076, 0.095, 0.051);
				mat_metal = 0.28;
				mat_rough = 0.58;
			}
			mat_coat = 0.62;
			mat_coat_rgh = 0.20;
		} else if (band == 4) {
			if (use_palette_lut) {
				vec4 accent_rgba = texelFetch(paint_palette_lut, ivec2(1, role), 0);
				vec4 pbr_rgba = texelFetch(paint_palette_lut, ivec2(3, role), 0);
				mat_base_col = accent_rgba.rgb;
				mat_static_emit = accent_rgba.a;
				mat_metal = pbr_rgba.b;
				mat_rough = pbr_rgba.a;
			} else {
				mat_base_col = vec3(0.694, 0.150, 0.020);
				mat_metal = 0.18;
				mat_rough = 0.44;
			}
			mat_coat = 0.78;
			mat_coat_rgh = 0.14;
		} else if (band == 5) {
			if (use_palette_lut) {
				vec4 glow_rgba = texelFetch(paint_palette_lut, ivec2(2, role), 0);
				if (glow_rgba.a > 0.5) {
					mat_base_col = glow_rgba.rgb;
				}
			}
			mat_metal = 0.15;
			mat_static_emit = 1.85;
			mat_wear = 0.0;
			mat_mud = 0.0;
			mat_coat = 0.45;
			mat_coat_rgh = 0.08;
		} else if (band == 6) {
			mat_metal = 0.26;
			mat_coat = 0.34;
			mat_coat_rgh = 0.26;
		} else if (band == 7) {
			mat_metal = 0.02;
			mat_wear = 0.0;
			mat_coat = 0.0;
			mat_coat_rgh = 0.50;
		} else if (band == 8) {
			mat_metal = 0.35;
			mat_wear = 0.0;
			mat_mud = 0.0;
			mat_grime = 0.15;
			mat_coat = 0.92;
			mat_coat_rgh = 0.06;
		} else {
			mat_metal = 0.65;
			mat_coat = 0.0;
			mat_coat_rgh = 0.35;
		}
	}

	vec3 pos = v_local_pos * noise_scale;
	vec3 nrm = normalize(v_local_nrm);
	float up = nrm.y;

	float occ = clamp(v_color.r, 0.0, 1.0);
	float edge = clamp(v_color.g, 0.0, 1.0);
	float island_rand = clamp(v_color.b, 0.0, 1.0);
	float height_m = clamp(v_color.a, 0.0, 1.0) * 6.0;

	// Distance-gated rotated multi-scale 3D noise basis:
	//   < 28m: 5x noise3d() | 28..65m: 2x noise3d() | >= 65m: 0x noise3d()
	float n_macro = 0.5;
	float n_mid = 0.5;
	float n_fine = 0.5;
	float n_speck = 0.5;
	float n_streak = 0.5;
	if (v_cam_dist < 65.0) {
		const mat3 rot = mat3(
			vec3(0.80, -0.48, 0.36),
			vec3(0.60, 0.64, -0.48),
			vec3(0.00, 0.60, 0.80)
		);
		vec3 rpos = rot * pos;
		float macro_fade = 1.0 - smoothstep(42.0, 65.0, v_cam_dist);
		n_macro = mix(0.5, noise3d(pos * 0.85), macro_fade);
		n_mid = mix(0.5, noise3d(rpos * 3.8 + vec3(17.3, 9.1, 23.7)), macro_fade);
		if (v_cam_dist < 28.0) {
			float fine_fade = 1.0 - smoothstep(18.0, 28.0, v_cam_dist);
			n_fine = mix(0.5, noise3d(pos * 10.5 + vec3(5.7, 31.4, 11.2)), fine_fade);
			n_speck = mix(0.5, noise3d(rpos * 27.0 + vec3(11.1, 3.7, 19.4)), fine_fade);
			n_streak = mix(0.5, noise3d(pos * vec3(13.0, 0.5, 13.0)), fine_fade);
		}
	}

	// Layer 1: Base paint + per-island tone variation + multi-octave mottle
	float rand2 = fract(island_rand * 7.31 + 0.37);
	vec3 hsv = rgb_to_hsv(mat_base_col);
	hsv.x = fract(hsv.x + (rand2 - 0.5) * tone_variation * 0.14);
	hsv.y = clamp(hsv.y * (1.0 + (rand2 - 0.5) * tone_variation * 0.75), 0.0, 1.0);
	hsv.z = clamp(hsv.z * (1.0 + (island_rand * 2.0 - 1.0) * tone_variation * 0.65), 0.01, 2.0);
	vec3 col = hsv_to_rgb(hsv);

	float blotch = n_macro * 0.70 + n_mid * 0.30;
	float mid_n = n_mid * 0.68 + n_fine * 0.32;
	float shade = map_range(blotch, 0.25, 0.75, -0.14, 0.14)
		+ map_range(n_speck, 0.25, 0.75, -0.07, 0.07)
		+ map_range(mid_n, 0.25, 0.75, -0.09, 0.09);
	col *= clamp(1.0 + shade * mottle, 0.55, 1.35);

	// Layer 2: Deep cavity grime pooling + matte roughness boost from (1 - AO)
	float cavity = clamp(map_range(occ, 0.90, 0.34, 0.0, 1.0) * map_range(mid_n, 0.28, 0.65, 0.52, 1.0) * mat_grime, 0.0, 1.0);
	float film = clamp(map_range(n_macro * 0.5 + n_mid * 0.5, 0.56, 0.74, 0.0, 1.0) * 0.28 * mat_grime, 0.0, 1.0);
	float grime_amt = max(cavity, film);
	col = mix(col, grime_color.rgb * 0.76, min(grime_amt, 0.88));

	// Layer 3: Vertical rain/oil streaks on upright surfaces boosted by cavity
	float upright = map_range(abs(up), 0.80, 0.35, 0.0, 1.0);
	float under = map_range(occ, 0.96, 0.65, 0.40, 1.0);
	float broken = map_range(n_macro, 0.35, 0.55, 0.15, 1.0);
	float streak_mix = n_streak * 0.72 + n_fine * 0.28;
	float dark_run = clamp(map_range(streak_mix, 0.52, 0.68, 0.0, 1.0) * upright * under * broken * streaks, 0.0, 1.0);
	float pale_run = clamp(map_range(1.0 - streak_mix, 0.62, 0.76, 0.0, 1.0) * upright * 0.28 * streaks, 0.0, 1.0);
	col = mix(col, dust_color.rgb, pale_run);
	col = mix(col, grime_color.rgb, dark_run * 0.85);

	// Layer 4: Pale dust on upward-facing normals (v_local_nrm.y)
	float dust_amt = clamp(map_range(up, 0.45, 0.95, 0.0, 1.0) * map_range(mid_n, 0.25, 0.70, 0.25, 1.0) * dust * 0.55, 0.0, 1.0);
	col = mix(col, dust_color.rgb, dust_amt);

	// Layer 5: Crisp metallic edge-wear chipping + recessed paint lip & primer halo
	float exposed = map_range(occ, 0.42, 0.88, 0.0, 1.0);
	float edge_sharp = pow(edge, 1.62);
	float chip_n = map_range(n_mid * 0.55 + n_fine * 0.45, 0.34, 0.72, 0.0, 0.34)
		+ map_range(n_speck, 0.30, 0.70, -0.05, 0.05);
	float wear_level = chip_n + edge_sharp * exposed * mat_wear * 0.68;
	float scuff = map_range(mid_n, 0.76, 0.80, 0.0, 1.0) * clamp(mat_wear / 2.2, 0.0, 1.0) * 0.30;
	float chip_metal_mask = clamp(max(map_range(wear_level, 0.72, 0.77, 0.0, 1.0), scuff * 0.80), 0.0, 1.0);
	float primer_mask = clamp(max(map_range(wear_level, 0.67, 0.72, 0.0, 1.0), scuff), 0.0, 1.0);
	// Subtle darkened paint lip around peeled edges sells physical enamel thickness
	col *= 1.0 - (primer_mask * (1.0 - chip_metal_mask)) * 0.14;
	col = mix(col, primer_color.rgb, primer_mask * 0.72);
	col = mix(col, chip_color.rgb, chip_metal_mask);

	// Layer 6: Lower-hull/foot mud & wet gloss driven by rest_height (COLOR.a)
	float wet_amt = clamp(map_range(height_m, wet_top, 0.0, 0.0, 1.0) * wet * clamp(mat_mud, 0.0, 1.0), 0.0, 1.0);
	col *= (1.0 - 0.50 * wet_amt);
	float mud_n = n_macro * 0.35 + n_mid * 0.65;
	float thick = map_range(height_m, mud_top, 0.0, 0.0, 1.0)
		* map_range(mud_n, 0.35, 0.62, 0.1, 1.5)
		* map_range(occ, 0.95, 0.50, 0.7, 1.6) * mat_mud;
	float splash = map_range(n_fine, 0.62, 0.66, 0.0, 1.0)
		* map_range(height_m, mud_top * 2.2, mud_top * 0.4, 0.0, 1.0) * mat_mud * 0.85;
	float mud_amt = clamp(max(map_range(thick, 0.20, 0.50, 0.0, 1.0), splash), 0.0, 1.0);
	col = mix(col, mud_color.rgb * map_range(mud_n, 0.30, 0.70, 0.70, 1.30), mud_amt);

	// PBR metallic & roughness synthesis
	float out_metallic = mix(mat_metal, chip_metallic, chip_metal_mask);
	out_metallic *= (1.0 - mud_amt) * (1.0 - grime_amt * 0.70);

	float out_rough = mat_rough + grime_amt * 0.22 + (1.0 - occ) * 0.12 * clamp(mat_grime, 0.0, 1.0);
	out_rough = mix(out_rough, chip_roughness, chip_metal_mask);
	out_rough -= wet_amt * 0.18;
	out_rough += mud_amt * 0.18;
	out_rough = clamp(out_rough, 0.08, 0.98);

	// Live combat channel 1: scorch (char/soot darkening + matte roughness)
	float soot_pat = mix(0.65, 1.0, mid_n);
	float scorch_mask = clamp(v_scorch * soot_pat, 0.0, 1.0);
	col = mix(col, vec3(0.022, 0.018, 0.016), scorch_mask * 0.88);
	out_metallic *= (1.0 - scorch_mask * 0.75);
	out_rough = mix(out_rough, 0.94, scorch_mask);

	// Live combat channel 2: heat_glow (standard combat heat vs orbital pod nose/skirt reentry incandescence)
	vec3 heat_emission;
	if (v_reentry > 0.5) {
		float shield_w = map_range(height_m, 2.25, 0.65, 0.0, 1.0);
		float rim_w = pow(edge, 1.25) * map_range(height_m, 2.55, 0.90, 0.0, 1.0) * 0.72;
		float flow_nrm = mix(0.28, 1.0, map_range(nrm.y, 0.55, -0.55, 0.0, 1.0));
		float reentry_w = clamp(max(shield_w, rim_w) * flow_nrm * mix(0.84, 1.14, mid_n), 0.0, 1.15);
		float h_reentry = clamp(v_heat * reentry_w, 0.0, 1.0);
		vec3 bb_low = mix(vec3(0.75, 0.06, 0.01), vec3(2.4, 0.78, 0.09), map_range(h_reentry, 0.05, 0.55, 0.0, 1.0));
		vec3 bb_col = mix(bb_low, vec3(5.8, 3.6, 1.4), map_range(h_reentry, 0.50, 0.98, 0.0, 1.0));
		heat_emission = bb_col * pow(h_reentry, 1.25);
	} else {
		float heat_mod = mix(0.25, 1.15, pow(edge, 1.4) * 0.6 + mid_n * 0.4);
		float h_val = clamp(v_heat * heat_mod, 0.0, 1.0);
		vec3 heat_col = mix(vec3(0.85, 0.12, 0.01), vec3(1.0, 0.52, 0.10), smoothstep(0.25, 0.95, h_val));
		heat_emission = heat_col * (pow(v_heat, 1.35) * heat_mod * heat_emission_energy);
	}

	// Industrial clearcoat enamel separated cleanly from matte grime, primer, mud, dust, scorch & bare steel chips
	float clearcoat_mask = (1.0 - mud_amt) * (1.0 - grime_amt * 0.85) * (1.0 - scorch_mask) * (1.0 - chip_metal_mask) * (1.0 - primer_mask * 0.85);
	float out_coat = clamp(mat_coat * clearcoat_mask + wet_amt * 0.22 * (1.0 - mud_amt) * (1.0 - scorch_mask), 0.0, 1.0);
	float out_coat_rgh = clamp(mix(mat_coat_rgh, 0.52, dust_amt * 0.85) - wet_amt * 0.08, 0.05, 0.65);

	ALBEDO = col;
	METALLIC = clamp(out_metallic, 0.0, 1.0);
	ROUGHNESS = out_rough;
	SPECULAR = mix(0.46, 0.64, clamp(out_coat + chip_metal_mask * 0.5, 0.0, 1.0));
	CLEARCOAT = out_coat;
	CLEARCOAT_ROUGHNESS = out_coat_rgh;
	AO = mix(1.0, occ, 0.76);
	AO_LIGHT_AFFECT = 0.72;
	EMISSION = mat_base_col * mat_static_emit + heat_emission;
}
