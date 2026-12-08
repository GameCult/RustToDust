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
uniform float chip_roughness : hint_range(0.0, 1.0) = 0.28;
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

varying vec3 v_local_pos;
varying vec3 v_local_nrm;
varying vec4 v_color;
varying vec4 v_mat_data;
varying float v_scorch;
varying float v_heat;
varying float v_role;
varying float v_alpha;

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
	v_heat = clamp(max(INSTANCE_CUSTOM.y, heat_glow), 0.0, 1.0);
	v_role = INSTANCE_CUSTOM.z;
	v_alpha = use_vertex_material ? clamp(INSTANCE_CUSTOM.w, 0.0, 1.0) : 1.0;
}

void resolve_role_armor(int role, out vec3 col, out float met, out float rgh) {
	if (role == 1) {
		col = vec3(0.109, 0.074, 0.054); met = 0.26; rgh = 0.58; // Rival (#5d4d42)
	} else if (role == 2) {
		col = vec3(0.791, 0.479, 0.039); met = 0.72; rgh = 0.30; // SpectatorTourist (#e6b838)
	} else if (role == 3) {
		col = vec3(0.026, 0.195, 0.188); met = 0.32; rgh = 0.50; // SpectatorPatron (#2d7a78)
	} else if (role == 4) {
		col = vec3(0.011, 0.011, 0.016); met = 0.45; rgh = 0.42; // SpectatorExemplar (#1b1b22)
	} else if (role == 5) {
		col = vec3(0.089, 0.105, 0.107); met = 0.55; rgh = 0.48; // SalvageDrop (#545b5c)
	} else if (role == 10) {
		col = vec3(0.076, 0.095, 0.051); met = 0.30; rgh = 0.58; // ScrapFrontier (#4e5740)
	} else if (role == 11) {
		col = vec3(0.017, 0.019, 0.022); met = 0.72; rgh = 0.40; // KorrathiIronworks (#232629)
	} else if (role == 12) {
		col = vec3(0.888, 0.823, 0.687); met = 0.18; rgh = 0.34; // AuralianOptics (#f2ead8)
	} else if (role == 13) {
		col = vec3(0.023, 0.028, 0.039); met = 0.50; rgh = 0.38; // VexNineCollective (#2a2f38)
	} else if (role == 14) {
		col = vec3(0.013, 0.127, 0.138); met = 0.56; rgh = 0.36; // ThalassanForge (#1e6468)
	} else if (role == 15) {
		col = vec3(0.022, 0.068, 0.045); met = 0.30; rgh = 0.44; // SlowPatch Field Repair (#263b33)
	} else if (role == 16) {
		col = vec3(0.888, 0.823, 0.687); met = 0.24; rgh = 0.30; // InstantCoreKit Apex Nanokit (#f2ead8)
	} else {
		col = vec3(0.076, 0.095, 0.051); met = 0.28; rgh = 0.58; // Player (#4e5740)
	}
}

void resolve_role_accent(int role, out vec3 col, out float met, out float rgh, out float emit_e) {
	emit_e = 0.0;
	if (role == 1) {
		col = vec3(0.468, 0.068, 0.032); met = 0.20; rgh = 0.46; // Rival (#b64a32)
	} else if (role == 2) {
		col = vec3(0.896, 0.823, 0.687); met = 0.16; rgh = 0.38; // SpectatorTourist (#f2ead8)
	} else if (role == 3) {
		col = vec3(0.392, 0.147, 0.037); met = 0.65; rgh = 0.36; // SpectatorPatron (#a86c36)
	} else if (role == 4) {
		col = vec3(0.584, 0.023, 0.023); met = 0.25; rgh = 0.36; emit_e = 0.65; // SpectatorExemplar (#c92a2a)
	} else if (role == 5) {
		col = vec3(0.058, 0.694, 0.807); met = 0.22; rgh = 0.34; emit_e = 0.45; // SalvageDrop (#44d9e8)
	} else if (role == 10) {
		col = vec3(0.258, 0.068, 0.024); met = 0.34; rgh = 0.52; // ScrapFrontier rust (#8b4a2b)
	} else if (role == 11) {
		col = vec3(0.753, 0.048, 0.010); met = 0.22; rgh = 0.42; // KorrathiIronworks hazard-red (#e13e1a)
	} else if (role == 12) {
		col = vec3(0.791, 0.479, 0.039); met = 0.88; rgh = 0.26; // AuralianOptics gold (#e6b838)
	} else if (role == 13) {
		col = vec3(0.258, 0.061, 0.658); met = 0.32; rgh = 0.36; emit_e = 0.15; // VexNineCollective violet (#8b46d4)
	} else if (role == 14) {
		col = vec3(0.578, 0.168, 0.039); met = 0.86; rgh = 0.30; // ThalassanForge copper-brass (#c87238)
	} else if (role == 15) {
		col = vec3(0.039, 0.680, 0.305); met = 0.24; rgh = 0.34; emit_e = 0.55; // SlowPatch emerald (#38d896)
	} else if (role == 16) {
		col = vec3(0.098, 1.000, 0.745); met = 0.35; rgh = 0.24; emit_e = 0.85; // InstantCoreKit aqua-mint (#58ffe0)
	} else {
		col = vec3(0.694, 0.150, 0.020); met = 0.18; rgh = 0.44; // Player (#d96c27)
	}
}

void resolve_role_glow(int role, inout vec3 col) {
	if (role == 10) {
		col = vec3(1.000, 0.402, 0.033); // ScrapFrontier amber (#ffaa33)
	} else if (role == 11) {
		col = vec3(0.888, 0.552, 0.016); // KorrathiIronworks hazard-yellow (#f2c422)
	} else if (role == 12) {
		col = vec3(0.039, 0.807, 1.000); // AuralianOptics cyan (#38e8ff)
	} else if (role == 13) {
		col = vec3(0.201, 0.888, 0.030); // VexNineCollective lime-optic (#7cf230)
	} else if (role == 14) {
		col = vec3(0.025, 0.479, 1.000); // ThalassanForge electric-blue (#2cb8ff)
	} else if (role == 15) {
		col = vec3(0.080, 0.820, 0.380); // SlowPatch emerald glow (#38d896)
	} else if (role == 16) {
		col = vec3(0.160, 1.000, 0.800); // InstantCoreKit bright cyan-mint glow (#58ffe0)
	}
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
	if (use_vertex_material) {
		int band = int(floor((v_mat_data.w + 0.5) * 0.5));
		mat_rough = clamp(v_mat_data.w - float(band) * 2.0, 0.08, 0.95);
		mat_base_col = clamp(v_mat_data.rgb, vec3(0.0), vec3(1.0));
		int role = int(floor(v_role + 0.5));
		if (band == 0) {
			mat_metal = 0.12;
		} else if (band == 1) {
			mat_metal = 0.55;
		} else if (band == 2) {
			mat_metal = 0.85;
		} else if (band == 3) {
			resolve_role_armor(role, mat_base_col, mat_metal, mat_rough);
		} else if (band == 4) {
			resolve_role_accent(role, mat_base_col, mat_metal, mat_rough, mat_static_emit);
		} else if (band == 5) {
			if (role >= 10 && role <= 16) {
				resolve_role_glow(role, mat_base_col);
			}
			mat_metal = 0.15;
			mat_static_emit = 1.85;
			mat_wear = 0.0;
			mat_mud = 0.0;
		} else if (band == 6) {
			mat_metal = 0.26;
		} else if (band == 7) {
			mat_metal = 0.02;
			mat_wear = 0.0;
		} else if (band == 8) {
			mat_metal = 0.35;
			mat_wear = 0.0;
			mat_mud = 0.0;
			mat_grime = 0.15;
		} else {
			mat_metal = 0.65;
		}
	}

	vec3 pos = v_local_pos * noise_scale;
	vec3 nrm = normalize(v_local_nrm);
	float up = nrm.y;

	float occ = clamp(v_color.r, 0.0, 1.0);
	float edge = clamp(v_color.g, 0.0, 1.0);
	float island_rand = clamp(v_color.b, 0.0, 1.0);
	float height_m = clamp(v_color.a, 0.0, 1.0) * 6.0;

	// Shared rotated multi-scale 3D noise basis (5 lookups total vs 352 hashes across 6 layers)
	const mat3 rot = mat3(
		vec3(0.80, -0.48, 0.36),
		vec3(0.60, 0.64, -0.48),
		vec3(0.00, 0.60, 0.80)
	);
	vec3 rpos = rot * pos;
	float n_macro = noise3d(pos * 0.85);
	float n_mid = noise3d(rpos * 3.8 + vec3(17.3, 9.1, 23.7));
	float n_fine = noise3d(pos * 10.5 + vec3(5.7, 31.4, 11.2));
	float n_speck = noise3d(rpos * 27.0 + vec3(11.1, 3.7, 19.4));
	float n_streak = noise3d(pos * vec3(13.0, 0.5, 13.0));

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

	// Layer 2: Cavity grime darkening + roughness boost from (1 - AO)
	float cavity = clamp(map_range(occ, 0.90, 0.42, 0.0, 1.0) * map_range(mid_n, 0.30, 0.65, 0.45, 1.0) * mat_grime, 0.0, 1.0);
	float film = clamp(map_range(n_macro * 0.5 + n_mid * 0.5, 0.54, 0.72, 0.0, 1.0) * 0.30 * mat_grime, 0.0, 1.0);
	float grime_amt = max(cavity, film);
	col = mix(col, grime_color.rgb, min(grime_amt, 0.85));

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

	// Layer 5: Metallic edge chipping + thin primer_color halo from edge_curvature * noise
	float exposed = map_range(occ, 0.42, 0.88, 0.0, 1.0);
	float edge_sharp = pow(edge, 1.85);
	float chip_n = map_range(n_mid * 0.6 + n_fine * 0.4, 0.30, 0.72, 0.0, 0.44)
		+ map_range(n_speck, 0.30, 0.70, -0.06, 0.06);
	float wear_level = chip_n + edge_sharp * exposed * mat_wear * 0.56;
	float scuff = map_range(mid_n, 0.68, 0.72, 0.0, 1.0) * clamp(mat_wear / 1.8, 0.0, 1.0) * 0.55;
	float chip_metal_mask = clamp(max(map_range(wear_level, 0.76, 0.80, 0.0, 1.0), scuff * 0.85), 0.0, 1.0);
	float primer_mask = clamp(max(map_range(wear_level, 0.71, 0.75, 0.0, 1.0), scuff), 0.0, 1.0);
	col = mix(col, primer_color.rgb, primer_mask * 0.75);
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

	// Live combat channel 2: heat_glow (incandescent orange-red emission without cloning material)
	float heat_mod = mix(0.25, 1.15, pow(edge, 1.4) * 0.6 + mid_n * 0.4);
	float h_val = clamp(v_heat * heat_mod, 0.0, 1.0);
	vec3 heat_col = mix(vec3(0.85, 0.12, 0.01), vec3(1.0, 0.52, 0.10), smoothstep(0.25, 0.95, h_val));

	ALBEDO = col;
	METALLIC = clamp(out_metallic, 0.0, 1.0);
	ROUGHNESS = out_rough;
	AO = mix(1.0, occ, 0.65);
	AO_LIGHT_AFFECT = 0.65;
	EMISSION = mat_base_col * mat_static_emit + heat_col * (pow(v_heat, 1.35) * heat_mod * heat_emission_energy);
}
