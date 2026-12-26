shader_type spatial;
render_mode cull_disabled, depth_draw_opaque;

uniform usampler2D u_page_atlas : filter_nearest, repeat_disable;
uniform vec3 u_bounds_min = vec3(-10.0, -1.0, -10.0);
uniform vec3 u_bounds_size = vec3(20.0, 21.0, 20.0);
uniform bool u_is_shadow_pass = false;

global uniform vec4 rtd_weather_wind;    // xyz = windVel, w = windSpeedMps
global uniform vec4 rtd_weather_surface; // x = wetness, y = snowCover, z = snowLineWorldY, w = elapsedTime

varying vec4 v_attr;      // x = interior canopy AO, y = bark(0..0.5)/leaf(0.5..1.0), z = wind flex, w = branchlet jitter
varying vec4 v_inst_col;  // r = tint01, g = windPhase, b = charred, a = scale
varying flat uint v_mat_id;
varying vec3 v_world_pos;
varying vec2 v_tree_xz;
varying float v_world_ny;

// Compact deterministic 2D hash for procedural bark plates & leaf micro-variation
float hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
	return fract(p.x * p.y);
}

// Smooth value noise for organic bark mottling (plane tree) & micro-roughness
float vnoise2(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	f = f * f * (3.0 - 2.0 * f);
	float a = hash21(i);
	float b = hash21(i + vec2(1.0, 0.0));
	float c = hash21(i + vec2(0.0, 1.0));
	float d = hash21(i + vec2(1.0, 1.0));
	return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
}

// Horizontally periodic cylindrical value noise (constant arc-length derivative, zero UV seam or pole stretching)
float vnoise2_cyl(vec2 p, float period_x) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	f = f * f * (3.0 - 2.0 * f);
	float ix0 = mod(i.x, period_x);
	float ix1 = mod(i.x + 1.0, period_x);
	float a = hash21(vec2(ix0, i.y));
	float b = hash21(vec2(ix1, i.y));
	float c = hash21(vec2(ix0, i.y + 1.0));
	float d = hash21(vec2(ix1, i.y + 1.0));
	return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
}

// Single pointed ovate leaflet SDF in local leaf frame (x = across, y = along tip)
float sd_ovate_leaf(vec2 q, float half_w, float half_l, float serrate) {
	float y_n = clamp(q.y / max(half_l, 1e-4), -1.0, 1.0);
	// Broadest slightly below middle, tapering to pointed tip & rounded base
	float profile = sin(clamp((y_n * 0.5 + 0.5), 0.0, 1.0) * 3.14159265);
	profile = pow(max(profile, 0.0), 0.78) * (1.0 - 0.16 * y_n);
	float edge_w = half_w * profile + serrate * sin(y_n * 15.0) * smoothstep(-0.6, 0.8, y_n);
	float dx = abs(q.x) - max(edge_w, 0.01);
	float dy = abs(q.y) - half_l;
	return max(dx, dy);
}

// Evaluate fine multi-leaf organic broadleaf twig spray inside UV in [0,1]^2
// Uses a seam-free 2x2 jittered cell neighborhood (~2.35x finer leaf scale than single-sprig cards)
// so close-up & telephoto foreground trees (e.g. valere_majorie_clear) show crisp ~8-12cm leaves instead of giant plates.
// Returns: x = alpha (0..1), y = leaf_id_01, z = vein/midrib height (0..1), w = edge translucency (0..1)
vec4 eval_broadleaf_sprig(vec2 uv, float jitter) {
	vec2 p = (uv - vec2(0.5)) * 2.0;
	float rot = jitter * 6.2831853;
	float cr = cos(rot);
	float sr = sin(rot);
	p = vec2(cr * p.x - sr * p.y, sr * p.x + cr * p.y);

	// Soft radial crown boundary so perimeter is formed by real small pointed leaves, never a square card edge
	float r_card = length(p);
	if (r_card > 1.04) {
		return vec4(0.0, 0.0, 0.5, 0.0);
	}

	vec2 g = p * 2.25;
	vec2 base_cell = floor(g - vec2(0.5));

	float best_d = 1e5;
	float best_id = 0.0;
	float best_vein = 0.5;

	for (int cy = 0; cy <= 1; ++cy) {
		for (int cx = 0; cx <= 1; ++cx) {
			vec2 cell = base_cell + vec2(float(cx), float(cy));
			float h0 = hash21(cell + vec2(jitter * 17.3, jitter * 31.7));
			float h1 = fract(h0 * 13.73 + 0.37);
			vec2 ctr = cell + vec2(0.5) + (vec2(h0, h1) - vec2(0.5)) * 0.62;
			// Skip cells outside the organic radial spray footprint
			if (length(ctr) > 1.88) {
				continue;
			}
			// Two crossed small ovate leaflets per branchlet node (8 SDF evals total -> zero tile seam clipping)
			for (int s = 0; s < 2; ++s) {
				float fs = float(s);
				float hs = fract(h0 * (7.1 + fs * 11.3) + fs * 0.43);
				float a = (h1 + fs * 0.38 + (hs - 0.5) * 0.24) * 6.2831853;
				float ca = cos(a);
				float sa = sin(a);
				vec2 off = vec2(ca, sa) * (0.14 + 0.10 * fs);
				vec2 lp = g - (ctr + off);
				vec2 q = vec2(-sa * lp.x + ca * lp.y, ca * lp.x + sa * lp.y);
				float sz = 0.86 + 0.32 * hs;
				float d = sd_ovate_leaf(q, 0.26 * sz, 0.44 * sz, 0.022 * sz);
				if (d < best_d) {
					best_d = d;
					best_id = fract(h0 + fs * 0.31);
					float midrib = exp(-abs(q.x) * 26.0);
					float lat_v = 0.5 + 0.5 * sin((q.y - abs(q.x) * 1.5) * 32.0);
					best_vein = clamp(0.32 + 0.48 * midrib + 0.20 * lat_v * (1.0 - midrib), 0.0, 1.0);
				}
			}
		}
	}

	float alpha = 1.0 - smoothstep(-0.035, 0.025, best_d);
	float edge_t = smoothstep(-0.15, 0.0, best_d) * alpha;
	return vec4(alpha, best_id, best_vein, edge_t);
}

// Single feathery conifer needle shoot SDF (V-chevron needles radiating along a branchlet twig)
vec3 eval_conifer_shoot(vec2 q, float shoot_len, float shoot_w, float freq, float seed) {
	// q.y in [-0.15, shoot_len] along shoot, q.x across shoot
	float t = clamp((q.y + 0.12) / max(shoot_len + 0.12, 0.1), 0.0, 1.0);
	// Slight natural organic bend
	float bend = 0.07 * sin(t * 3.14159 + seed * 6.28) * t;
	float ax = abs(q.x - bend);
	// Envelope tapers at base and pointed tip
	float env_w = shoot_w * sin(clamp(t, 0.0, 1.0) * 3.14159265);
	env_w = max(env_w, 0.03 * (1.0 - t));
	// Chevron needles angling forward along shoot
	float chevron = 0.5 + 0.5 * sin((q.y * freq - ax * freq * 0.72) + seed * 12.0);
	float fine_n = 0.5 + 0.5 * sin((q.y * freq * 1.85 - ax * freq * 1.15) - seed * 7.0);
	float needle_w = env_w * (0.58 + 0.52 * chevron);
	float in_len = step(-0.14, q.y) * (1.0 - smoothstep(shoot_len - 0.06, shoot_len + 0.06, q.y));
	float twig = 1.0 - smoothstep(0.028, 0.055, ax);
	float needles = (1.0 - smoothstep(needle_w - 0.035, needle_w + 0.025, ax)) * smoothstep(0.24, 0.52, chevron * 0.72 + fine_n * 0.38 + (1.0 - ax / max(env_w, 0.04)) * 0.35);
	float a = clamp(max(twig * 0.95, needles) * in_len, 0.0, 1.0);
	float ridge = clamp(0.35 + 0.45 * chevron + 0.20 * fine_n, 0.0, 1.0);
	float tip = smoothstep(0.35, 0.95, ax / max(env_w, 0.05)) * a;
	return vec3(a, ridge, tip);
}

// Evaluate asymmetric 3-shoot feathery conifer bough sprig (zero radial pinwheel artifacts!)
vec4 eval_conifer_sprig(vec2 uv, float jitter, bool is_cypress) {
	vec2 p = (uv - vec2(0.5)) * 2.0;
	float rot = jitter * 6.2831853;
	float cr = cos(rot);
	float sr = sin(rot);
	p = vec2(cr * p.x - sr * p.y, sr * p.x + cr * p.y);

	float freq = is_cypress ? 54.0 : 32.0;
	float sw = is_cypress ? 0.38 : 0.42;

	// Main central conifer shoot
	vec3 s0 = eval_conifer_shoot(p - vec2(0.0, -0.58), 1.48, sw, freq, jitter);

	// Left lateral branchlet shoot angling outward ~46 deg (tighter fastigiate ~28 deg on cypress)
	float al = (is_cypress ? 0.48 : 0.78) + 0.12 * sin(jitter * 13.0);
	vec2 pl = p - vec2(-0.04, -0.26);
	vec2 ql = vec2(cos(al) * pl.x - sin(al) * pl.y, sin(al) * pl.x + cos(al) * pl.y);
	vec3 s1 = eval_conifer_shoot(ql, 1.16, sw * 0.90, freq * 1.06, jitter + 0.31);

	// Right lateral branchlet shoot angling outward ~-48 deg (tighter fastigiate ~-30 deg on cypress)
	float ar = (is_cypress ? -0.52 : -0.84) + 0.12 * cos(jitter * 11.0);
	vec2 pr = p - vec2(0.05, -0.14);
	vec2 qr = vec2(cos(ar) * pr.x - sin(ar) * pr.y, sin(ar) * pr.x + cos(ar) * pr.y);
	vec3 s2 = eval_conifer_shoot(qr, 1.10, sw * 0.88, freq * 1.08, jitter + 0.67);

	// Lower opposite tuft so the base fills organically
	float ab = 2.55 + 0.25 * sin(jitter * 7.0);
	vec2 pb = p - vec2(0.0, -0.34);
	vec2 qb = vec2(cos(ab) * pb.x - sin(ab) * pb.y, sin(ab) * pb.x + cos(ab) * pb.y);
	vec3 s3 = eval_conifer_shoot(qb, 0.84, sw * 0.86, freq * 1.12, jitter + 0.89);

	float alpha = max(max(s0.x, s1.x), max(s2.x, s3.x));
	float ridge = (s0.x >= s1.x && s0.x >= s2.x) ? s0.y : ((s1.x >= s2.x) ? s1.y : s2.y);
	if (is_cypress) {
		// Italian cypress: dense velvety upward-feathered scale-leaf micro-texture (zero scalloped cabbage-card lobes!)
		float fine_grain = vnoise2(p * vec2(15.0, 22.0) + vec2(jitter * 19.0, jitter * 11.0));
		float fine_grain2 = vnoise2(p * vec2(32.0, 44.0) - vec2(jitter * 7.0, jitter * 23.0));
		float r_core = length(p * vec2(1.04, 0.86));
		float feather_edge = (fine_grain * 0.20 + fine_grain2 * 0.14) - 0.14;
		float cypress_core = 1.0 - smoothstep(0.60 + feather_edge, 0.94 + feather_edge, r_core);
		alpha = max(alpha, cypress_core);
		ridge = mix(ridge, clamp(0.28 + 0.44 * fine_grain + 0.28 * fine_grain2, 0.0, 1.0), 0.62);
	}
	float tip = max(max(s0.z, s1.z), max(s2.z, s3.z));
	float shoot_id = (s0.x >= s1.x && s0.x >= s2.x) ? 0.25 : ((s1.x >= s2.x) ? 0.62 : 0.88);
	return vec4(alpha, shoot_id, ridge, tip);
}

// Evaluate hanging weeping-willow lanceolate frond curtain (UV.y = down the hanging whip)
vec4 eval_willow_sprig(vec2 uv, float jitter) {
	vec2 p = (uv - vec2(0.5)) * 2.0;
	// Central slender hanging whip stem
	float stem = 1.0 - smoothstep(0.04, 0.09, abs(p.x - 0.06 * sin(p.y * 3.5 + jitter * 6.28)));
	float best_d = 1e5;
	float best_id = 0.0;
	float best_vein = 0.5;
	// 6 pairs of slender downward-sweeping lanceolate willow blades
	for (int k = 0; k < 6; ++k) {
		float fk = float(k);
		float y0 = -0.78 + fk * 0.31;
		float side = ((k & 1) == 0) ? 1.0 : -1.0;
		vec2 lp = p - vec2(side * 0.26, y0 + 0.10);
		// Point downward & slightly outward
		float a = side * 0.42;
		float ca = cos(a);
		float sa = sin(a);
		vec2 q = vec2(ca * lp.x - sa * lp.y, sa * lp.x + ca * lp.y);
		float d = sd_ovate_leaf(q, 0.15, 0.42, 0.008);
		if (d < best_d) {
			best_d = d;
			best_id = (fk + 0.5) / 6.0;
			best_vein = clamp(0.4 + 0.5 * exp(-abs(q.x) * 30.0), 0.0, 1.0);
		}
	}
	float leaf_a = 1.0 - smoothstep(-0.02, 0.02, best_d);
	float alpha = max(stem, leaf_a);
	float edge_t = smoothstep(-0.08, 0.0, best_d) * leaf_a;
	return vec4(alpha, best_id, best_vein, edge_t);
}

vec3 decode_oct_normal(int qx, int qy) {
	float ox = clamp(float(qx) / 127.0, -1.0, 1.0);
	float oy = clamp(float(qy) / 127.0, -1.0, 1.0);
	float nz = 1.0 - abs(ox) - abs(oy);
	if (nz < 0.0) {
		float old_ox = ox;
		ox = (1.0 - abs(oy)) * (old_ox >= 0.0 ? 1.0 : -1.0);
		oy = (1.0 - abs(old_ox)) * (oy >= 0.0 ? 1.0 : -1.0);
	}
	vec3 n = vec3(ox, oy, nz);
	float len2 = dot(n, n);
	return (len2 > 1e-12) ? (n * inversesqrt(len2)) : vec3(0.0, 1.0, 0.0);
}

uint fetch_local_index(uint page_slot, uint idx_base_texel, uint byte_idx, uint vert_count) {
	uint t_off = byte_idx >> 3u;
	uint w_off = (byte_idx >> 1u) & 3u;
	uint b_off = byte_idx & 1u;
	uvec4 t = texelFetch(u_page_atlas, ivec2(int(idx_base_texel + t_off), int(page_slot)), 0);
	uint u16 = (w_off == 0u) ? t.x : ((w_off == 1u) ? t.y : ((w_off == 2u) ? t.z : t.w));
	uint idx = (u16 >> (b_off * 8u)) & 0xFFu;
	return min(idx, vert_count - 1u);
}

void fetch_vertex(
	uint page_slot,
	uint base_texel,
	uint local_vert,
	out vec3 out_pos,
	out vec3 out_nrm,
	out vec2 out_uv,
	out vec4 out_attr
) {
	int tx = int(base_texel + local_vert * 2u);
	uvec4 raw0 = texelFetch(u_page_atlas, ivec2(tx, int(page_slot)), 0);
	uvec4 raw1 = texelFetch(u_page_atlas, ivec2(tx + 1, int(page_slot)), 0);

	float qx = float(raw0.x) * (1.0 / 65535.0);
	float qy = float(raw0.y) * (1.0 / 65535.0);
	float qz = float(raw0.z) * (1.0 / 65535.0);
	out_pos = u_bounds_min + vec3(qx, qy, qz) * u_bounds_size;

	int oct_x = int(raw0.w & 0xFFu);
	if (oct_x >= 128) oct_x -= 256;
	int oct_y = int((raw0.w >> 8u) & 0xFFu);
	if (oct_y >= 128) oct_y -= 256;
	out_nrm = decode_oct_normal(oct_x, oct_y);

	out_uv = unpackHalf2x16(raw1.x | (raw1.y << 16u));

	out_attr = vec4(
		float(raw1.z & 0xFFu),
		float((raw1.z >> 8u) & 0xFFu),
		float(raw1.w & 0xFFu),
		float((raw1.w >> 8u) & 0xFFu)
	) * (1.0 / 255.0);
}

void vertex() {
	uint page_slot = uint(round(INSTANCE_CUSTOM.x));
	uint base_texel = uint(round(INSTANCE_CUSTOM.y));
	uint tri_count = uint(round(INSTANCE_CUSTOM.z));
	uint packed_w = uint(round(INSTANCE_CUSTOM.w));
	uint mat_id = packed_w & 0xFFu;
	uint vert_count = max(1u, (packed_w >> 8u) & 0xFFu);
	uint clod_flags = (packed_w >> 16u) & 0xFFu;
	bool ccw_winding = (clod_flags & 4u) != 0u;

	uint vid = uint(VERTEX_ID);
	uint tri_idx = vid / 3u;
	uint corner = vid - tri_idx * 3u;

	v_mat_id = mat_id;
	v_inst_col = COLOR;
	v_tree_xz = MODEL_MATRIX[3].xz;

	// Finite 0-area degenerate collapse for padded triangles (never NaN)
	if (tri_idx >= tri_count) {
		vec3 p0; vec3 n0; vec2 uv0; vec4 a0;
		fetch_vertex(page_slot, base_texel, 0u, p0, n0, uv0, a0);
		VERTEX = p0;
		NORMAL = vec3(0.0, 1.0, 0.0);
		UV = vec2(0.0);
		v_attr = a0;
		v_world_pos = (MODEL_MATRIX * vec4(p0, 1.0)).xyz;
		v_world_ny = 1.0;
	} else {
		if (ccw_winding && corner != 0u) {
			corner = 3u - corner;
		}
		uint idx_base_texel = base_texel + vert_count * 2u;
		uint v_idx = fetch_local_index(page_slot, idx_base_texel, tri_idx * 3u + corner, vert_count);

		vec3 pos; vec3 nrm; vec2 uv; vec4 attr;
		fetch_vertex(page_slot, base_texel, v_idx, pos, nrm, uv, attr);

		// Soul Fix 5C: identical hierarchical wind sway in main & shadow passes (derived from MODEL_MATRIX[3] + rtd_weather_wind)
		vec3 tree_origin = MODEL_MATRIX[3].xyz;
		float wind_speed = clamp(rtd_weather_wind.w, 0.5, 16.0);
		vec2 wind_xz = rtd_weather_wind.xz;
		float wlen = length(wind_xz);
		vec3 wind_dir = (wlen > 1e-3) ? vec3(wind_xz.x / wlen, 0.0, wind_xz.y / wlen) : vec3(0.85, 0.0, -0.52);

		float flex = attr.z;
		float phase = COLOR.g * 6.2831853 + dot(tree_origin.xz, vec2(0.11, 0.17));
		float t = TIME * (0.9 + wind_speed * 0.14);
		float macro_gust = 0.55 + 0.45 * sin(t * 0.65 + dot(tree_origin.xz, vec2(0.032, 0.021)));
		float limb_sway = sin(t * 1.35 + phase) * 0.18 + sin(t * 2.9 + phase * 1.7 + attr.w * 6.283) * 0.07;
		float flutter = sin(t * 5.6 + phase * 2.7 + pos.x * 1.9 + pos.z * 2.3) * 0.035 * smoothstep(0.45, 1.0, flex);

		float wind_amp = (0.14 + 0.045 * wind_speed) * flex;
		vec3 world_disp = wind_dir * ((macro_gust * 0.28 + limb_sway) * wind_amp)
			+ vec3(-wind_dir.z, 0.15, wind_dir.x) * (flutter * wind_amp);

		// Convert world displacement into tree-local space
		float inv_scale = 1.0 / max(0.1, COLOR.a);
		mat3 rot_inv = transpose(mat3(MODEL_MATRIX) * inv_scale);
		pos += (rot_inv * world_disp) * inv_scale;

		VERTEX = pos;
		NORMAL = nrm;
		UV = uv;
		v_attr = attr;
		v_world_pos = (MODEL_MATRIX * vec4(pos, 1.0)).xyz;
		v_world_ny = normalize((MODEL_MATRIX * vec4(nrm, 0.0)).xyz).y;
	}
}

void fragment() {
	// Daria Rule 1: shadow pass casts 100% solid 3D botanical cluster shadows (zero screen-door alpha-scissor stippling!)
	// Also skips procedural sprig SDF / bark / bump ALU during shadow map generation for faster GTX 1070 perf.
	if (u_is_shadow_pass) {
		ALBEDO = vec3(0.0);
		ALPHA = 1.0;
		ALPHA_SCISSOR_THRESHOLD = 0.5;
	} else {
	uint arch = v_mat_id >> 1u;
	bool is_leaf = (v_mat_id & 1u) != 0u;
	bool is_cedar = (arch == 7u);
	bool is_cypress = (arch == 8u);
	bool is_willow = (arch == 9u);
	bool is_plane = (arch == 10u);
	bool is_apricot = (arch == 11u);
	bool is_conifer = (arch == 1u || arch == 2u || is_cedar || is_cypress);
	bool is_bare = (arch == 6u);

	float canopy_ao = clamp(v_attr.x, 0.12, 1.0);
	float tip_grad = clamp((v_attr.y - 0.5) * 2.0, 0.0, 1.0);
	float branch_jit = v_attr.w;
	float inst_tint = v_inst_col.r;
	float charred = v_inst_col.b;

	// FOV-invariant screen-space detail factor from UV footprint:
	// 1.0 when a rosette/trunk spans >= ~18px on screen (close-up OR telephoto foreground),
	// smoothly 0.0 when <= ~5px (distant hillside canopies stay 100% solid & flicker-free!).
	vec2 duv_x = dFdx(UV);
	vec2 duv_y = dFdy(UV);
	float uv_px = max(length(duv_x), length(duv_y));
	float close_leaf = 1.0 - smoothstep(0.11, 0.34, uv_px);
	float close_bark = 1.0 - smoothstep(0.05, 0.28, uv_px);

	float alpha_out = 1.0;
	float micro_height = 0.5;
	float bump_strength = 0.0;
	float leaf_id_var = 0.5;
	float leaf_vein = 0.5;
	float leaf_edge_trans = 0.0;

	bool is_palais_plum_zone = (arch == 0u || arch == 3u || arch == 5u)
		&& v_tree_xz.x >= -360.5 && v_tree_xz.x <= -340.5
		&& v_tree_xz.y >= -151.0 && v_tree_xz.y <= -119.5;
	bool is_cypress_inner_core = is_cypress && is_leaf && tip_grad < 0.08;

	if (is_leaf && !is_bare && close_leaf > 0.01) {
		if (is_cypress_inner_core) {
			// Cycle 5: 100% opaque velvety inner cypress emerald core (never alpha-discarded -> zero see-through trunk!)
			float wg1 = vnoise2(v_world_pos.xz * 7.5 + vec2(v_world_pos.y * 5.2, branch_jit * 17.0));
			float wg2 = vnoise2(v_world_pos.xy * 14.0 - vec2(v_world_pos.z * 9.0, branch_jit * 11.0));
			alpha_out = 1.0;
			leaf_id_var = wg1;
			leaf_vein = clamp(0.25 + 0.45 * wg1 + 0.30 * wg2, 0.0, 1.0);
			leaf_edge_trans = 0.0;
			micro_height = leaf_vein;
			bump_strength = 0.24 * close_leaf;
		} else {
			vec4 sprig = is_conifer
				? eval_conifer_sprig(UV, branch_jit, is_cypress)
				: (is_willow
					? eval_willow_sprig(UV, branch_jit)
					: eval_broadleaf_sprig(UV, branch_jit));
			float sprig_a = is_palais_plum_zone ? smoothstep(0.16, 0.56, sprig.x) : sprig.x;
			alpha_out = mix(1.0, sprig_a, close_leaf);
			leaf_id_var = sprig.y;
			leaf_vein = sprig.z;
			leaf_edge_trans = sprig.w * close_leaf;
			micro_height = sprig.z;
			bump_strength = (is_conifer ? 0.30 : 0.22) * close_leaf;
		}
	}

	vec3 albedo;
	float rough_out = 0.92;
	float spec_out = 0.10;
	float ao_floor = 0.54;
	float ao_light_affect = 0.18;
	vec3 backlight_out = vec3(0.0);

	if (is_bare) {
		// Population 3: Bare Silvery-Grey Winter Deciduous (Betula / Fraxinus / dormant Valais crowns)
		if (!is_leaf) {
			float height_t = clamp(v_attr.y * 2.1, 0.0, 1.0);
			float u_wrap = fract(UV.x);
			float bv = UV.y * 2.4;
			// Seamless broken horizontal birch/ash lenticels + fine lower-trunk bark grain (zero accordion sine stripes!)
			float lent_n = vnoise2_cyl(vec2(u_wrap * 12.0 + branch_jit * 5.0, bv * 11.0), 12.0);
			float lent_band = vnoise2_cyl(vec2(u_wrap * 6.0 - 1.7, bv * 5.5), 6.0);
			float lenticel = smoothstep(0.68, 0.88, lent_n * 0.65 + lent_band * 0.35) * (1.0 - height_t * 0.55);
			float base_fissure = (1.0 - smoothstep(0.24, 0.52, vnoise2_cyl(vec2(u_wrap * 20.0, bv * 2.2), 20.0))) * (1.0 - smoothstep(0.08, 0.34, height_t));
			vec3 bark_base = vec3(0.118, 0.112, 0.106);
			vec3 twig_silver = vec3(0.248, 0.240, 0.230);
			albedo = mix(bark_base, twig_silver, height_t);
			albedo = mix(albedo, albedo * 0.64, lenticel * close_bark * 0.55);
			albedo = mix(albedo, albedo * 0.54, base_fissure * close_bark * 0.65);
			albedo *= mix(0.90, 1.12, inst_tint * 0.55 + branch_jit * 0.45);
			float top_silver = smoothstep(0.05, 0.75, v_world_ny) * height_t;
			albedo = mix(albedo, albedo * vec3(1.14, 1.15, 1.16), top_silver * 0.45);
			micro_height = clamp(0.55 - 0.28 * lenticel - 0.35 * base_fissure, 0.0, 1.0);
			bump_strength = 0.22 * close_bark;
			rough_out = mix(0.84, 0.94, base_fissure);
			spec_out = 0.14;
		} else {
			vec3 wisp_lo = vec3(0.175, 0.165, 0.150);
			vec3 wisp_hi = vec3(0.255, 0.236, 0.210);
			albedo = mix(wisp_lo, wisp_hi, clamp(inst_tint * 0.55 + branch_jit * 0.30 + tip_grad * 0.15, 0.0, 1.0));
			albedo *= mix(0.92, 1.08, canopy_ao);
			rough_out = 0.84;
			spec_out = 0.14;
			backlight_out = albedo * 0.14 * canopy_ao * (1.0 - charred);
		}
		ao_floor = 0.68;
		ao_light_affect = 0.12;
	} else if (!is_leaf) {
		// Seamless anisotropic fine-plated alpine bark (zero UV seam pinch, zero vertical accordion pleats!)
		float u_wrap = fract(UV.x);
		float bv = UV.y * 2.2;
		float p_u = is_plane ? 10.0 : (is_cypress ? 24.0 : 18.0);
		float g_coarse = vnoise2_cyl(vec2(u_wrap * p_u + branch_jit * 7.0, bv * 1.4), p_u);
		float g_mid    = vnoise2_cyl(vec2(u_wrap * (p_u * 2.0) + (g_coarse - 0.5) * 1.4, bv * 3.1), p_u * 2.0);
		float g_fine   = vnoise2_cyl(vec2(u_wrap * (p_u * 3.0) + (g_mid - 0.5) * 0.8, bv * 7.2), p_u * 3.0);
		float bark_h = clamp(g_coarse * 0.36 + g_mid * 0.42 + g_fine * 0.22, 0.0, 1.0);
		float fissure = 1.0 - smoothstep(0.24, 0.52, bark_h);

		vec3 bark_dark = vec3(0.058, 0.049, 0.042);
		vec3 bark_light = vec3(0.128, 0.112, 0.094);

		if (is_plane) {
			// Iconic London Plane mottled peeling camouflage bark (cream-buff, olive-grey, warm taupe)
			float patch_n = vnoise2_cyl(vec2(u_wrap * 6.0 + branch_jit * 5.0, bv * 1.8), 6.0);
			vec3 plane_cream = vec3(0.245, 0.228, 0.188);
			vec3 plane_olive = vec3(0.128, 0.132, 0.102);
			vec3 plane_taupe = vec3(0.095, 0.086, 0.072);
			albedo = mix(plane_taupe, plane_olive, smoothstep(0.25, 0.55, patch_n));
			albedo = mix(albedo, plane_cream, smoothstep(0.60, 0.84, patch_n));
			bark_h = mix(bark_h, patch_n, 0.55);
		} else {
			albedo = mix(bark_dark, bark_light, clamp(v_attr.y * 1.35 + bark_h * 0.40, 0.0, 1.0));
			if (arch == 1u && v_attr.y > 0.18) {
				// Scots pine upper-trunk warm terracotta-sienna flaking bark plates
				float plate_t = smoothstep(0.18, 0.36, v_attr.y) * smoothstep(0.35, 0.72, bark_h);
				albedo = mix(albedo, vec3(0.155, 0.084, 0.046), plate_t * 0.65);
			} else if (arch == 2u) {
				// Valais spruce reddish-grey scaly bark
				albedo = mix(albedo, vec3(0.088, 0.064, 0.052), smoothstep(0.42, 0.78, bark_h) * 0.45);
			} else if (is_cypress) {
				// Italian cypress silvery-ash fibrous vertical strips
				albedo = mix(albedo, vec3(0.118, 0.112, 0.100), 0.45);
			} else if (is_apricot) {
				// Dark gnarled Valais fruitwood bark
				albedo = mix(albedo, vec3(0.068, 0.044, 0.032), 0.45);
			}
		}

		// Gentle crevice darkening & subtle sunlit pale-grey alpine lichen on upper/north crevices
		albedo *= mix(1.0, 0.72, fissure * close_bark);
		if (is_palais_plum_zone) {
			// Soften stark black Palais plum trunks into natural weathered Valais plum-bark grey-brown
			albedo = mix(albedo, vec3(0.076, 0.064, 0.056), 0.48);
		}
		float lichen = smoothstep(0.62, 0.86, vnoise2_cyl(vec2(u_wrap * 12.0, bv * 2.5), 12.0)) * smoothstep(-0.1, 0.6, v_world_ny);
		albedo = mix(albedo, vec3(0.145, 0.152, 0.118), lichen * close_bark * 0.28);
		albedo *= mix(0.88, 1.12, branch_jit);

		micro_height = bark_h;
		bump_strength = (is_plane ? 0.22 : 0.34) * close_bark;
		rough_out = mix(0.84, 0.96, fissure);
		spec_out = mix(0.12, 0.05, fissure);
		ao_floor = 0.50;
		ao_light_affect = 0.20;
	} else if (is_conifer) {
		// Population 1: Sunlit Alpine & Mediterranean Conifers (Scots Pine / Valais Spruce / Atlas Cedar / Italian Cypress)
		vec3 col_lo = is_cypress
			? vec3(0.012, 0.028, 0.015)   // Italian Cypress deep velvety Mediterranean emerald
			: (is_cedar
				? vec3(0.025, 0.047, 0.022)
				: ((arch == 1u)
					? vec3(0.026, 0.042, 0.022)
					: vec3(0.022, 0.038, 0.022)));
		vec3 col_hi = is_cypress
			? vec3(0.035, 0.062, 0.028)   // Sunlit cypress fine velvety scale-leaf highlights
			: (is_cedar
				? vec3(0.078, 0.110, 0.044)
				: ((arch == 1u)
					? vec3(0.072, 0.096, 0.044)
					: vec3(0.062, 0.088, 0.042)));

		float mix_t = clamp(inst_tint * 0.42 + branch_jit * 0.28 + tip_grad * 0.22 + (leaf_id_var - 0.5) * 0.18 * close_leaf, 0.0, 1.0);
		albedo = mix(col_lo, col_hi, mix_t);
		// Fine needle contrast breakup up close
		albedo *= mix(1.0, mix(0.84, 1.18, leaf_vein), close_leaf * (is_cypress ? 0.55 : 0.65));

		float sun_crown_top = smoothstep(0.04, 0.74, v_world_ny) * mix(0.45, 1.0, tip_grad);
		float top_scatter_w = is_cedar ? 0.62 : (is_cypress ? 0.34 : 0.56);
		albedo = mix(albedo, albedo * vec3(1.24, 1.20, 0.88), sun_crown_top * top_scatter_w);
		albedo *= mix(0.92, 1.12, canopy_ao);

		rough_out = is_cypress
			? mix(0.94, 0.84, tip_grad * 0.5 + leaf_vein * 0.5 * close_leaf)
			: mix(0.90, 0.76, tip_grad * 0.6 + leaf_vein * 0.4 * close_leaf);
		spec_out = is_cypress ? 0.09 : 0.13;
		ao_floor = 0.56;
		ao_light_affect = 0.14;
		backlight_out = albedo * ((is_cypress ? 0.16 : 0.22) + 0.18 * leaf_edge_trans) * canopy_ao * (1.0 - charred);
	} else if (is_willow) {
		// Rhone Weeping Willow / River Alder: luminous silvery sage-green & sunlit chartreuse curtains
		vec3 col_lo = vec3(0.074, 0.108, 0.054);
		vec3 col_hi = vec3(0.172, 0.206, 0.092);
		float mix_t = clamp(inst_tint * 0.40 + branch_jit * 0.30 + tip_grad * 0.22 + (leaf_id_var - 0.5) * 0.22 * close_leaf, 0.0, 1.0);
		albedo = mix(col_lo, col_hi, mix_t);
		albedo *= mix(1.0, mix(0.88, 1.14, leaf_vein), close_leaf * 0.60);
		float sun_crown_top = smoothstep(0.05, 0.72, v_world_ny) * mix(0.45, 1.0, tip_grad);
		albedo = mix(albedo, albedo * vec3(1.20, 1.22, 0.92), sun_crown_top * 0.48);
		albedo *= mix(0.90, 1.10, canopy_ao);
		rough_out = mix(0.84, 0.70, tip_grad);
		spec_out = 0.20;
		ao_floor = 0.58;
		ao_light_affect = 0.16;
		backlight_out = albedo * (0.30 + 0.24 * leaf_edge_trans) * canopy_ao * (1.0 - charred);
	} else if (is_plane) {
		// Cycle 5: Av. de France & Old-Town Boulevard Plane Trees — lush golden-amber, honey-ochre & russet-bronze autumn canopies
		float plane_h = hash21(floor(v_tree_xz * 0.5));
		vec3 col_lo = mix(vec3(0.142, 0.106, 0.032), vec3(0.188, 0.098, 0.030), plane_h);
		vec3 col_hi = mix(vec3(0.325, 0.238, 0.054), vec3(0.358, 0.194, 0.048), plane_h);
		float mix_t = clamp(inst_tint * 0.40 + branch_jit * 0.32 + tip_grad * 0.20 + (leaf_id_var - 0.5) * 0.24 * close_leaf, 0.0, 1.0);
		albedo = mix(col_lo, col_hi, mix_t);
		albedo *= mix(1.0, mix(0.86, 1.16, leaf_vein), close_leaf * 0.65);
		float sun_crown_top = smoothstep(0.06, 0.74, v_world_ny) * mix(0.42, 1.0, tip_grad);
		albedo = mix(albedo, albedo * vec3(1.22, 1.15, 0.86), sun_crown_top * 0.48);
		albedo *= mix(0.90, 1.12, canopy_ao);
		rough_out = mix(0.84, 0.70, tip_grad);
		spec_out = 0.20;
		ao_floor = 0.56;
		ao_light_affect = 0.18;
		backlight_out = albedo * (0.34 + 0.28 * leaf_edge_trans) * canopy_ao * (1.0 - charred);
	} else if (is_apricot) {
		// Valais Apricot / Orchard Tree: muted russet-brown, warm tawny ochre & olive-sage
		vec3 col_lo = vec3(0.104, 0.086, 0.042);
		vec3 col_hi = vec3(0.205, 0.142, 0.060);
		float mix_t = clamp(inst_tint * 0.44 + branch_jit * 0.28 + tip_grad * 0.20 + (leaf_id_var - 0.5) * 0.24 * close_leaf, 0.0, 1.0);
		albedo = mix(col_lo, col_hi, mix_t);
		albedo *= mix(1.0, mix(0.86, 1.16, leaf_vein), close_leaf * 0.65);
		float sun_crown_top = smoothstep(0.06, 0.74, v_world_ny) * mix(0.42, 1.0, tip_grad);
		albedo = mix(albedo, albedo * vec3(1.16, 1.10, 0.92), sun_crown_top * 0.44);
		albedo *= mix(0.90, 1.10, canopy_ao);
		rough_out = mix(0.84, 0.70, tip_grad);
		spec_out = 0.20;
		ao_floor = 0.56;
		ao_light_affect = 0.18;
		backlight_out = albedo * (0.26 + 0.22 * leaf_edge_trans) * canopy_ao * (1.0 - charred);
	} else if (arch == 4u) {
		// Cathedral Notre-Dame de Sion crucifix-shrine blooming pink rose bush (LDV-L4A, refs/cathedral_exterior.jpg)
		bool is_cathedral_rose_bush = abs(v_tree_xz.x + 268.5) < 2.5 && abs(v_tree_xz.y + 217.2) < 2.5;
		if (is_cathedral_rose_bush) {
			vec3 rose_leaf_lo = vec3(0.026, 0.072, 0.022);
			vec3 rose_leaf_hi = vec3(0.062, 0.132, 0.038);
			vec3 petal_lo = vec3(0.56, 0.22, 0.29);
			vec3 petal_hi = vec3(0.78, 0.42, 0.48);
			float bloom_hash = fract(branch_jit * 7.31 + leaf_id_var * 3.17);
			float bloom_mask = smoothstep(0.46, 0.64, bloom_hash) * smoothstep(0.18, 0.65, tip_grad + 0.28);
			vec3 leaf_col = mix(rose_leaf_lo, rose_leaf_hi, clamp(branch_jit * 0.5 + tip_grad * 0.5, 0.0, 1.0));
			vec3 petal_col = mix(petal_lo, petal_hi, clamp(tip_grad * 0.6 + leaf_id_var * 0.4, 0.0, 1.0));
			albedo = mix(leaf_col, petal_col, bloom_mask);
			albedo *= mix(0.88, 1.12, canopy_ao);
			rough_out = mix(0.72, 0.54, bloom_mask);
			spec_out = 0.22;
			ao_floor = 0.58;
			ao_light_affect = 0.16;
			backlight_out = albedo * (0.28 + 0.28 * bloom_mask) * canopy_ao * (1.0 - charred);
		} else {
			// Xeric Limestone Scrub: warm dry Valais steppe olive-ochre & sun-baked russet shrub
			vec3 col_lo = vec3(0.092, 0.102, 0.056);
			vec3 col_hi = vec3(0.175, 0.152, 0.078);
			float mix_t = clamp(inst_tint * 0.46 + branch_jit * 0.28 + tip_grad * 0.18 + (leaf_id_var - 0.5) * 0.22 * close_leaf, 0.0, 1.0);
			albedo = mix(col_lo, col_hi, mix_t);
			albedo *= mix(1.0, mix(0.86, 1.14, leaf_vein), close_leaf * 0.60);
			float sun_crown_top = tip_grad * smoothstep(0.06, 0.72, v_world_ny);
			albedo = mix(albedo, albedo * vec3(1.15, 1.10, 0.92), sun_crown_top * 0.42);
			albedo *= mix(0.90, 1.08, canopy_ao);
			rough_out = mix(0.88, 0.76, tip_grad);
			spec_out = 0.16;
			ao_floor = 0.56;
			ao_light_affect = 0.18;
			backlight_out = albedo * (0.20 + 0.18 * leaf_edge_trans) * canopy_ao * (1.0 - charred);
		}
	} else {
		// Population 2: Natural Muted Valais Broadleaves (Downy Oak, Poplar, Orchard Fringe)
		if (is_palais_plum_zone) {
			float plum_h = hash21(floor(v_tree_xz * 0.5));
			vec3 plum_lo = mix(vec3(0.024, 0.011, 0.015), vec3(0.034, 0.014, 0.018), plum_h);
			vec3 plum_hi = mix(vec3(0.082, 0.030, 0.036), vec3(0.102, 0.038, 0.042), plum_h);
			float mix_t = clamp(inst_tint * 0.34 + branch_jit * 0.34 + tip_grad * 0.24 + (leaf_id_var - 0.5) * 0.22 * close_leaf, 0.0, 1.0);
			albedo = mix(plum_lo, plum_hi, mix_t);
			albedo *= mix(1.0, mix(0.88, 1.14, leaf_vein), close_leaf * 0.58);
			float sun_crown_top = smoothstep(0.06, 0.74, v_world_ny) * mix(0.42, 1.0, tip_grad);
			albedo = mix(albedo, albedo * vec3(1.24, 1.06, 1.04), sun_crown_top * 0.42);
			albedo *= mix(0.90, 1.12, canopy_ao);
			rough_out = mix(0.86, 0.72, tip_grad);
			spec_out = 0.16;
			ao_floor = 0.56;
			ao_light_affect = 0.15;
			backlight_out = vec3(0.14, 0.042, 0.048) * (0.28 + 0.28 * leaf_edge_trans) * canopy_ao * (1.0 - charred);
		} else {
			// Per-tree deterministic hash + spatial grove variation + gentle within-crown mottling
			// Breaks up uniform SimCity mustard polka-dots into a natural Valais mosaic:
			// muted olive, pale dusty sage, russet-brown/bronze, and warm muted ochre.
			float tree_h = hash21(floor(v_tree_xz * 0.45));
			float grove_n = 0.5
				+ 0.28 * sin(v_tree_xz.x * 0.018 + v_tree_xz.y * 0.015)
				+ 0.22 * cos(v_tree_xz.x * 0.011 - v_tree_xz.y * 0.021);
			float pop_t = clamp(tree_h * 0.58 + grove_n * 0.26 + inst_tint * 0.16 + (branch_jit - 0.5) * 0.14, 0.0, 1.0);
			// Warm golden-autumn Valere foreground slope (valere_majorie.jpg)
			bool is_valere_fg = v_tree_xz.x >= 0.0 && v_tree_xz.x <= 36.0
				&& v_tree_xz.y >= -236.0 && v_tree_xz.y <= -208.0;
			if (is_valere_fg) {
				pop_t = mix(pop_t, 0.94, 0.88);
			}
			// Cathedral exterior left overhanging crown is deep Valais summer green (refs/cathedral_exterior.jpg)
			bool is_cathedral_summer_green = abs(v_tree_xz.x + 277.0) < 4.0 && abs(v_tree_xz.y + 209.0) < 4.0;
			if (is_cathedral_summer_green) {
				pop_t = 0.05;
			}

			vec3 olive_lo  = vec3(0.082, 0.110, 0.050);
			vec3 olive_hi  = vec3(0.158, 0.176, 0.080);
			vec3 sage_lo   = vec3(0.106, 0.126, 0.086);
			vec3 sage_hi   = vec3(0.188, 0.204, 0.138);
			vec3 russet_lo = vec3(0.146, 0.088, 0.044);
			vec3 russet_hi = vec3(0.244, 0.142, 0.066);
			vec3 ochre_lo  = vec3(0.175, 0.138, 0.056);
			vec3 ochre_hi  = vec3(0.278, 0.206, 0.078);

			// 4-stop Valais palette: ~38% muted olive, ~22% pale sage, ~22% russet-brown, ~18% warm muted ochre
			float w_sage   = smoothstep(0.32, 0.46, pop_t);
			float w_russet = smoothstep(0.54, 0.68, pop_t);
			float w_ochre  = smoothstep(0.76, 0.90, pop_t);
			vec3 col_lo = mix(mix(mix(olive_lo, sage_lo, w_sage), russet_lo, w_russet), ochre_lo, w_ochre);
			vec3 col_hi = mix(mix(mix(olive_hi, sage_hi, w_sage), russet_hi, w_russet), ochre_hi, w_ochre);

			float mix_t = clamp(inst_tint * 0.32 + branch_jit * 0.36 + tip_grad * 0.22 + (leaf_id_var - 0.5) * 0.26 * close_leaf, 0.0, 1.0);
			albedo = mix(col_lo, col_hi, mix_t);
			albedo *= mix(1.0, mix(0.84, 1.16, leaf_vein), close_leaf * 0.70);

			float sun_crown_top = smoothstep(0.06, 0.74, v_world_ny) * mix(0.40, 1.0, tip_grad);
			albedo = mix(albedo, albedo * vec3(1.15, 1.11, 0.94), sun_crown_top * 0.44);
			albedo *= mix(0.90, 1.10, canopy_ao);

			rough_out = mix(0.84, 0.70, tip_grad * 0.65 + leaf_vein * 0.35 * close_leaf);
			spec_out = 0.20;
			ao_floor = 0.56;
			ao_light_affect = 0.18;
			backlight_out = albedo * (0.26 + 0.28 * leaf_edge_trans) * canopy_ao * (1.0 - charred);
		}
	}

	// Cycle 5: Blend distant southern Alpine foothills behind Valere (Z>900m, Y>26m) smoothly into
	// deep conifer-forested mountainside hue so no pale-green speckled carpet stands out against the Alps.
	if (is_leaf && v_tree_xz.y > 900.0 && v_world_pos.y > 26.0) {
		float south_blend = smoothstep(900.0, 1360.0, v_tree_xz.y) * smoothstep(26.0, 72.0, v_world_pos.y);
		albedo = mix(albedo, vec3(0.022, 0.036, 0.028), south_blend * 0.62);
	}

	// Optional winter snow dusting on upper sunlit boughs when weather snowCover > 0
	float snow_cov = clamp(rtd_weather_surface.y, 0.0, 1.0);
	if (snow_cov > 0.02 && v_world_pos.y > rtd_weather_surface.z - 8.0) {
		float snow_mask = smoothstep(0.35, 0.85, v_world_ny) * canopy_ao * snow_cov * 0.55;
		albedo = mix(albedo, vec3(0.55, 0.58, 0.62), snow_mask);
	}

	// Charred ordnance scar state (dark soot-charcoal)
	if (charred > 0.5) {
		albedo = mix(albedo, vec3(0.010, 0.010, 0.011), is_leaf ? 0.82 : 0.72);
	}

	// ProcThreeTree botanical leaf underside tint: broadleaf abaxial surfaces are slightly paler/cooler
	// than sunlit upper blades (skipped on conifer needle tufts per ProcThreeTree's bothFaces rule).
	if (is_leaf && !is_conifer && !is_bare && !FRONT_FACING && charred < 0.5) {
		float luma = dot(albedo, vec3(0.2126, 0.7152, 0.0722));
		vec3 under_col = mix(albedo * vec3(1.16, 1.18, 1.12), vec3(luma) * vec3(1.12, 1.16, 1.06), 0.35);
		albedo = mix(albedo, under_col, 0.24);
		rough_out = min(1.0, rough_out + 0.08);
	}

	ALBEDO = albedo;
	ALPHA = alpha_out;
	ALPHA_SCISSOR_THRESHOLD = 0.5;
	METALLIC = 0.0;
	ROUGHNESS = rough_out;

	vec3 n = normalize(FRONT_FACING ? NORMAL : -NORMAL);
	// Singularity-safe Mikkelsen surface-gradient bump perturbation for close bark ridges & leaf veins
	if (bump_strength > 0.005) {
		vec3 dpx = dFdx(VERTEX);
		vec3 dpy = dFdy(VERTEX);
		vec3 r1 = cross(dpy, n);
		vec3 r2 = cross(n, dpx);
		float det = dot(dpx, r1);
		if (abs(det) > 1e-7) {
			vec3 surf_grad = sign(det) * (dFdx(micro_height) * r1 + dFdy(micro_height) * r2);
			float g_len = length(surf_grad);
			float max_g = abs(det) * 1.35;
			if (g_len > max_g && g_len > 1e-7) {
				surf_grad *= (max_g / g_len);
			}
			n = normalize(abs(det) * n - bump_strength * surf_grad);
		}
	}
	NORMAL = n;

	// ProcThreeTree NdotV horizon specular fade: smoothed crown-radial normals can tilt past
	// the viewer grazing horizon; fade direct specular smoothly while keeping BACKLIGHT intact.
	if (is_leaf) {
		spec_out *= smoothstep(0.0, 0.5, max(dot(n, VIEW), 0.0));
	}
	SPECULAR = spec_out;

	AO = mix(ao_floor, 1.0, canopy_ao);
	AO_LIGHT_AFFECT = ao_light_affect;

	BACKLIGHT = backlight_out;
	}
}
