shader_type spatial;
render_mode cull_back, depth_draw_opaque;

uniform usampler2D u_page_atlas : filter_nearest, repeat_disable;
uniform vec3 u_bounds_min = vec3(0.0);
uniform vec3 u_bounds_size = vec3(1.0);

uniform sampler2DArray u_pbr_albedo_arr : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray u_pbr_normal_arr : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray u_pbr_ormh_arr : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2D u_surface_tex : source_color, filter_linear_mipmap, repeat_disable;
uniform sampler2D u_base_mask_tex : filter_linear_mipmap, repeat_disable;

uniform vec4 u_layer_means_0 = vec4(0.140, 0.132, 0.118, 1.0);
uniform vec4 u_layer_means_1 = vec4(0.085, 0.145, 0.036, 1.0);
uniform vec4 u_layer_means_2 = vec4(0.175, 0.165, 0.148, 1.0);
uniform vec4 u_layer_means_6 = vec4(0.75, 0.78, 0.82, 1.0);
uniform vec4 u_layer_world_scales = vec4(8.0, 8.0, 8.0, 8.0);
uniform float u_map_size_meters = 3072.0;

global uniform vec4 rtd_weather_surface;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec2 v_uv;
varying vec4 v_mask; // r=moss, g=cavityAO, b=borderFade, a=skyOpenness
varying vec3 v_tangent;
varying vec3 v_bitangent;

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
	out vec4 out_mask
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

	out_mask = vec4(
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
	uint vert_count = max(1u, (packed_w >> 8u) & 0xFFu);
	uint clod_flags = (packed_w >> 16u) & 0xFFu;
	bool ccw_winding = (clod_flags & 4u) != 0u;

	uint vid = uint(VERTEX_ID);
	uint tri_idx = vid / 3u;
	uint corner = vid - tri_idx * 3u;

	// Soul Fix #2: finite 0-area degenerate collapse for padded triangles (never NaN)
	if (tri_idx >= tri_count) {
		vec3 p0;
		vec3 n0;
		vec2 uv0;
		vec4 m0;
		fetch_vertex(page_slot, base_texel, 0u, p0, n0, uv0, m0);
		VERTEX = p0;
		NORMAL = vec3(0.0, 1.0, 0.0);
		UV = vec2(0.0);
		v_world_pos = p0;
		v_world_normal = vec3(0.0, 1.0, 0.0);
		v_uv = vec2(0.0);
		v_mask = vec4(0.0, 1.0, 1.0, 1.0);
		v_tangent = vec3(1.0, 0.0, 0.0);
		v_bitangent = vec3(0.0, 0.0, 1.0);
	} else {
		// Soul Fix #3: swap corners 1 <-> 2 when source winding is CCW
		if (ccw_winding && corner != 0u) {
			corner = 3u - corner;
		}

		uint idx_base_texel = base_texel + vert_count * 2u;
		uint i0 = fetch_local_index(page_slot, idx_base_texel, tri_idx * 3u + 0u, vert_count);
		uint i1 = fetch_local_index(page_slot, idx_base_texel, tri_idx * 3u + 1u, vert_count);
		uint i2 = fetch_local_index(page_slot, idx_base_texel, tri_idx * 3u + 2u, vert_count);

		vec3 p0; vec3 n0; vec2 uv0; vec4 m0;
		vec3 p1; vec3 n1; vec2 uv1; vec4 m1;
		vec3 p2; vec3 n2; vec2 uv2; vec4 m2;
		fetch_vertex(page_slot, base_texel, i0, p0, n0, uv0, m0);
		fetch_vertex(page_slot, base_texel, i1, p1, n1, uv1, m1);
		fetch_vertex(page_slot, base_texel, i2, p2, n2, uv2, m2);

		vec3 pos = (corner == 0u) ? p0 : ((corner == 1u) ? p1 : p2);
		vec3 nrm = (corner == 0u) ? n0 : ((corner == 1u) ? n1 : n2);
		vec2 uv = (corner == 0u) ? uv0 : ((corner == 1u) ? uv1 : uv2);
		vec4 msk = (corner == 0u) ? m0 : ((corner == 1u) ? m1 : m2);

		// Exact (T, B) Jacobian from triangle vertices/UVs (matching hero_cliff_tess_tes.glsl:57-95)
		vec3 dp1 = p1 - p0;
		vec3 dp2 = p2 - p0;
		vec2 duv1 = uv1 - uv0;
		vec2 duv2 = uv2 - uv0;
		float det = duv1.x * duv2.y - duv1.y * duv2.x;

		vec3 T;
		vec3 B;
		if (abs(det) >= 1e-6) {
			float inv_det = 1.0 / det;
			vec3 t_raw = (dp1 * duv2.y - dp2 * duv1.y) * inv_det;
			vec3 b_raw = (dp2 * duv1.x - dp1 * duv2.x) * inv_det;

			vec3 t_ortho = t_raw - nrm * dot(t_raw, nrm);
			float t_len2 = dot(t_ortho, t_ortho);
			if (t_len2 > 1e-8) {
				T = t_ortho * inversesqrt(t_len2);
				vec3 b_ortho = b_raw - nrm * dot(b_raw, nrm) - T * dot(b_raw, T);
				float b_len2 = dot(b_ortho, b_ortho);
				if (b_len2 > 1e-8) {
					B = b_ortho * inversesqrt(b_len2);
				} else {
					vec3 b_cross = cross(nrm, T);
					float bc_len2 = dot(b_cross, b_cross);
					B = (bc_len2 > 1e-8) ? (b_cross * inversesqrt(bc_len2)) : vec3(0.0, 1.0, 0.0);
					if (dot(B, b_raw) < 0.0) {
						B = -B;
					}
				}
			} else {
				vec3 ref = (abs(nrm.y) < 0.9) ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
				T = normalize(cross(ref, nrm));
				B = normalize(cross(nrm, T));
			}
		} else {
			vec3 ref = (abs(nrm.y) < 0.9) ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
			T = normalize(cross(ref, nrm));
			B = normalize(cross(nrm, T));
		}

		VERTEX = pos;
		NORMAL = nrm;
		UV = uv;
		v_world_pos = (MODEL_MATRIX * vec4(pos, 1.0)).xyz;
		v_world_normal = normalize((MODEL_MATRIX * vec4(nrm, 0.0)).xyz);
		v_uv = uv;
		v_mask = msk;
		v_tangent = normalize((MODEL_MATRIX * vec4(T, 0.0)).xyz);
		v_bitangent = normalize((MODEL_MATRIX * vec4(B, 0.0)).xyz);
	}
}

float hash21(vec2 p) {
	vec3 p3 = fract(vec3(p.xyx) * 0.1031);
	p3 += dot(p3, p3.yzx + 33.33);
	return fract((p3.x + p3.y) * p3.z);
}

vec2 hash22(vec2 p) {
	vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973));
	p3 += dot(p3, p3.yzx + 33.33);
	return fract((p3.xx + p3.yz) * p3.zy);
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

vec3 apply_arc_tangent_normal(vec3 N, vec3 T, vec3 B, vec2 n_rg, float strength) {
	vec2 xy = (n_rg * 2.0 - 1.0) * strength;
	float z = sqrt(max(0.08, 1.0 - clamp(dot(xy, xy), 0.0, 0.92)));
	vec3 perturbed = T * xy.x + B * xy.y + N * z;
	float len2 = dot(perturbed, perturbed);
	return (len2 > 1e-12) ? (perturbed * inversesqrt(len2)) : N;
}

void sample_cliff_stochastic_iso(
	vec2 te_uv,
	vec2 duv_dx,
	vec2 duv_dy,
	float iso_scale,
	float surf_scale,
	vec2 world_warp,
	float seed_offset,
	out vec3 out_alb,
	out vec2 out_nrg,
	out vec4 out_ormh
) {
	float s = iso_scale / surf_scale;
	vec2 uv = te_uv * s + world_warp;
	vec2 ddx = duv_dx * s;
	vec2 ddy = duv_dy * s;

	vec2 i_uv = floor(uv);
	vec2 f_uv = fract(uv);

	vec2 best_cell0 = i_uv;
	vec2 best_cell1 = i_uv;
	float d0 = 8.0;
	float d1 = 8.0;

	for (int dy = -1; dy <= 1; ++dy) {
		for (int dx = -1; dx <= 1; ++dx) {
			vec2 g = vec2(float(dx), float(dy));
			vec2 cell = i_uv + g;
			vec2 h = hash22(cell + vec2(seed_offset));
			vec2 diff = g + (0.20 + 0.60 * h) - f_uv;
			float d = dot(diff, diff);
			if (d < d0) {
				d1 = d0;
				best_cell1 = best_cell0;
				d0 = d;
				best_cell0 = cell;
			} else if (d < d1) {
				d1 = d;
				best_cell1 = cell;
			}
		}
	}

	float w_diff = sqrt(max(0.0, d1)) - sqrt(max(0.0, d0));
	float b = smoothstep(0.0, 0.28, w_diff);

	vec2 rnd0 = hash22(best_cell0 + vec2(seed_offset * 1.7 + 3.1));
	vec2 rnd1 = hash22(best_cell1 + vec2(seed_offset * 1.7 + 3.1));
	float ang0 = (rnd0.x - 0.5) * 0.70;
	float ang1 = (rnd1.x - 0.5) * 0.70;
	float c0 = cos(ang0); float s0 = sin(ang0);
	float c1 = cos(ang1); float s1 = sin(ang1);

	vec2 uv0 = vec2(c0 * uv.x - s0 * uv.y, s0 * uv.x + c0 * uv.y) + rnd0 * 3.7;
	vec2 uv1 = vec2(c1 * uv.x - s1 * uv.y, s1 * uv.x + c1 * uv.y) + rnd1 * 3.7;
	vec2 ddx0 = vec2(c0 * ddx.x - s0 * ddx.y, s0 * ddx.x + c0 * ddx.y);
	vec2 ddy0 = vec2(c0 * ddy.x - s0 * ddy.y, s0 * ddy.x + c0 * ddy.y);
	vec2 ddx1 = vec2(c1 * ddx.x - s1 * ddx.y, s1 * ddx.x + c1 * ddx.y);
	vec2 ddy1 = vec2(c1 * ddy.x - s1 * ddy.y, s1 * ddy.x + c1 * ddy.y);

	vec3 alb0 = textureGrad(u_pbr_albedo_arr, vec3(uv0, 0.0), ddx0, ddy0).rgb;
	vec3 alb1 = textureGrad(u_pbr_albedo_arr, vec3(uv1, 0.0), ddx1, ddy1).rgb;
	vec2 nrg0 = textureGrad(u_pbr_normal_arr, vec3(uv0, 0.0), ddx0, ddy0).xy * 2.0 - 1.0;
	vec2 nrg1 = textureGrad(u_pbr_normal_arr, vec3(uv1, 0.0), ddx1, ddy1).xy * 2.0 - 1.0;
	nrg0 = vec2(c0 * nrg0.x + s0 * nrg0.y, -s0 * nrg0.x + c0 * nrg0.y);
	nrg1 = vec2(c1 * nrg1.x + s1 * nrg1.y, -s1 * nrg1.x + c1 * nrg1.y);
	vec4 ormh0 = textureGrad(u_pbr_ormh_arr, vec3(uv0, 0.0), ddx0, ddy0);
	vec4 ormh1 = textureGrad(u_pbr_ormh_arr, vec3(uv1, 0.0), ddx1, ddy1);

	float blend_w = 0.5 + 0.5 * b;
	out_alb = mix(alb1, alb0, blend_w);
	out_nrg = mix(nrg1, nrg0, blend_w) * 0.5 + 0.5;
	out_ormh = mix(ormh1, ormh0, blend_w);
}

void fragment() {
	vec2 duv_dx = dFdx(v_uv);
	vec2 duv_dy = dFdy(v_uv);

	float cam_dist = max(1e-4, length(v_world_pos - CAMERA_POSITION_WORLD));

	float n_len2 = dot(v_world_normal, v_world_normal);
	vec3 N = (n_len2 > 1e-12) ? (v_world_normal * inversesqrt(n_len2)) : vec3(0.0, 1.0, 0.0);
	float t_len2 = dot(v_tangent, v_tangent);
	vec3 T = (t_len2 > 1e-12) ? (v_tangent * inversesqrt(t_len2)) : vec3(1.0, 0.0, 0.0);
	float b_len2 = dot(v_bitangent, v_bitangent);
	vec3 B = (b_len2 > 1e-12) ? (v_bitangent * inversesqrt(b_len2)) : vec3(0.0, 1.0, 0.0);

	float map_size = max(1.0, u_map_size_meters);
	float half_arena = map_size * 0.5;
	vec2 world_uv = clamp((v_world_pos.xz + half_arena) / map_size, vec2(0.0), vec2(1.0));
	vec3 surf_lin = textureLod(u_surface_tex, world_uv, 0.0).rgb;
	vec4 cls = textureLod(u_base_mask_tex, world_uv, 0.0);

	float scale0 = max(0.5, u_layer_world_scales.x);
	float scale1 = max(0.5, u_layer_world_scales.y);
	float scale2 = max(0.5, u_layer_world_scales.z);
	float scale6 = max(0.5, u_layer_world_scales.w);

	float geo_macro = value_noise(v_world_pos.xz * 0.032 + vec2(v_world_pos.y * 0.032, 4.7));
	float geo_block = value_noise(vec2(v_world_pos.x * 0.075 - v_world_pos.z * 0.075, v_world_pos.y * 0.075) + vec2(17.1, 6.3));
	float geo_crack = value_noise(vec2(v_world_pos.x + v_world_pos.z, v_world_pos.y) * 0.16 + vec2(11.3, 2.9));
	float geo_var = geo_macro * 0.45 + geo_block * 0.35 + geo_crack * 0.20;
	vec2 world_warp = vec2(geo_macro - 0.5, geo_block - 0.5) * 0.36;

	float t_mid = smoothstep(30.0, 110.0, cam_dist);
	float t_mac = smoothstep(100.0, 280.0, cam_dist);
	float w_close = 1.0 - t_mid;
	float w_mid = t_mid * (1.0 - t_mac);
	float w_mac = t_mac;

	vec3 alb0 = vec3(0.0);
	vec2 nrg0 = vec2(0.0);
	vec4 ormh0 = vec4(0.0);

	if (w_close > 0.005) {
		vec2 uv_c = (v_uv / scale0) + world_warp * 0.45;
		alb0 += textureGrad(u_pbr_albedo_arr, vec3(uv_c, 0.0), duv_dx / scale0, duv_dy / scale0).rgb * w_close;
		nrg0 += textureGrad(u_pbr_normal_arr, vec3(uv_c, 0.0), duv_dx / scale0, duv_dy / scale0).xy * w_close;
		ormh0 += textureGrad(u_pbr_ormh_arr, vec3(uv_c, 0.0), duv_dx / scale0, duv_dy / scale0) * w_close;
	}
	if (w_mid > 0.005) {
		vec3 m_alb; vec2 m_nrg; vec4 m_ormh;
		sample_cliff_stochastic_iso(v_uv, duv_dx, duv_dy, 0.3333, scale0, world_warp, 13.7, m_alb, m_nrg, m_ormh);
		alb0 += m_alb * w_mid;
		nrg0 += m_nrg * w_mid;
		ormh0 += m_ormh * w_mid;
	}
	if (w_mac > 0.005) {
		vec3 k_alb; vec2 k_nrg; vec4 k_ormh;
		sample_cliff_stochastic_iso(v_uv, duv_dx, duv_dy, 0.125, scale0, world_warp, 41.3, k_alb, k_nrg, k_ormh);
		alb0 += k_alb * w_mac;
		nrg0 += k_nrg * w_mac;
		ormh0 += k_ormh * w_mac;
	}
	alb0 *= mix(0.84, 1.16, geo_var);

	float ny_clamped = clamp(N.y, 0.0, 1.0);
	float w_turf_raw = clamp(v_mask.r * smoothstep(0.28, 0.72, ny_clamped) * 1.15 + cls.g * smoothstep(0.45, 0.80, ny_clamped) * 0.45, 0.0, 1.0);
	float w_scree_raw = clamp(smoothstep(0.26, 0.66, ny_clamped) * (1.0 - w_turf_raw * 0.70) * 0.42, 0.0, 1.0);
	float w_rock_raw = clamp(1.0 - max(w_turf_raw, w_scree_raw) * 0.55, 0.25, 1.0);

	vec3 alb1 = u_layer_means_1.rgb;
	vec2 nrg1 = vec2(0.5);
	vec4 ormh1 = vec4(1.0, 0.84, 0.34, 0.5);
	if (w_turf_raw > 0.03) {
		vec2 uv1 = v_uv / scale1;
		alb1 = textureGrad(u_pbr_albedo_arr, vec3(uv1, 1.0), duv_dx / scale1, duv_dy / scale1).rgb;
		nrg1 = textureGrad(u_pbr_normal_arr, vec3(uv1, 1.0), duv_dx / scale1, duv_dy / scale1).xy;
		ormh1 = textureGrad(u_pbr_ormh_arr, vec3(uv1, 1.0), duv_dx / scale1, duv_dy / scale1);
	}

	vec3 alb2 = u_layer_means_2.rgb;
	vec2 nrg2 = vec2(0.5);
	vec4 ormh2 = vec4(1.0, 0.85, 0.40, 0.5);
	if (w_scree_raw > 0.03) {
		vec2 uv2 = v_uv / scale2;
		alb2 = textureGrad(u_pbr_albedo_arr, vec3(uv2, 2.0), duv_dx / scale2, duv_dy / scale2).rgb;
		nrg2 = textureGrad(u_pbr_normal_arr, vec3(uv2, 2.0), duv_dx / scale2, duv_dy / scale2).xy;
		ormh2 = textureGrad(u_pbr_ormh_arr, vec3(uv2, 2.0), duv_dx / scale2, duv_dy / scale2);
	}

	vec3 w3 = vec3(w_rock_raw, w_turf_raw, w_scree_raw);
	w3 /= max(1e-5, w3.x + w3.y + w3.z);

	float steep_bias = smoothstep(0.68, 0.36, ny_clamped) * 0.28;
	float ledge_bias = smoothstep(0.45, 0.78, ny_clamped) * 0.24 * v_mask.r;
	vec3 h3 = vec3(
		clamp(ormh0.a * 0.85 + steep_bias, 0.0, 1.25),
		clamp(ormh1.a + ledge_bias, 0.0, 1.20),
		clamp(ormh2.a * 0.88, 0.0, 1.0)
	);
	const float HB_DEPTH = 0.14;
	vec3 act3 = step(vec3(0.03), w3);
	vec3 h_score = w3 + h3 * act3 * 0.65;
	float h_max = max(max(h_score.x, h_score.y), h_score.z) - HB_DEPTH;
	vec3 hb = max(h_score - vec3(h_max), vec3(0.0)) * w3 * act3;
	hb /= max(1e-5, hb.x + hb.y + hb.z);

	vec3 pbr_alb = alb0 * hb.x + alb1 * hb.y + alb2 * hb.z;
	vec3 pbr_mean = u_layer_means_0.rgb * hb.x + u_layer_means_1.rgb * hb.y + u_layer_means_2.rgb * hb.z;
	vec4 pbr_ormh = ormh0 * hb.x + ormh1 * hb.y + ormh2 * hb.z;

	float side_w = smoothstep(0.84, 0.42, ny_clamped);
	vec3 wn0 = apply_arc_tangent_normal(N, T, B, nrg0, mix(0.95, 1.22, side_w));
	vec3 wn1 = apply_arc_tangent_normal(N, T, B, nrg1, 0.85);
	vec3 wn2 = apply_arc_tangent_normal(N, T, B, nrg2, 0.95);
	vec3 pbr_n = normalize(wn0 * hb.x + wn1 * hb.y + wn2 * hb.z);
	float n_detail_fade = 1.0 - smoothstep(450.0, 1400.0, cam_dist);
	vec3 final_n = normalize(mix(N, pbr_n, clamp(n_detail_fade, 0.25, 1.0)));

	float pbr_lum = dot(pbr_alb, vec3(0.2126, 0.7152, 0.0722));
	float mean_lum = max(0.035, dot(pbr_mean, vec3(0.2126, 0.7152, 0.0722)));
	float lum_ratio = clamp(pbr_lum / mean_lum, 0.42, 1.82);
	vec3 rgb_ratio = clamp(pbr_alb / max(pbr_mean, vec3(0.055)), vec3(0.68), vec3(1.42));
	vec3 detail_ratio = mix(vec3(lum_ratio), rgb_ratio, 0.28);

	float border_keep = mix(0.62, 1.0, clamp(v_mask.b, 0.0, 1.0));
	float far_ortho_blend = mix(1.0, 0.74, smoothstep(110.0, 380.0, cam_dist));
	float direct_pbr_w = clamp(mix(0.68, 0.94, side_w) * hb.x + 0.50 * hb.y + 0.75 * hb.z, 0.0, 0.95) * border_keep * far_ortho_blend;
	vec3 albedo = mix(clamp(surf_lin * detail_ratio, 0.0, 1.0), pbr_alb, direct_pbr_w);

	if (hb.x > 0.12) {
		vec3 warm_limestone = vec3(1.06, 1.02, 0.95);
		vec3 cool_slate = vec3(0.80, 0.84, 0.90);
		float block_tone = clamp(geo_block * 0.65 + geo_macro * 0.35, 0.0, 1.0);
		vec3 rock_tint = mix(cool_slate, warm_limestone, smoothstep(0.24, 0.78, block_tone));
		albedo *= mix(vec3(1.0), rock_tint, hb.x * (0.34 + 0.28 * side_w));

		float ledge_up = smoothstep(0.45, 0.78, final_n.y) * smoothstep(0.35, 0.78, geo_var);
		float moss_patch = smoothstep(0.35, 0.75, value_noise(v_world_pos.xz * 0.24 + vec2(9.1, 4.3)));
		float moss_w = ledge_up * moss_patch * hb.x * clamp(v_mask.r * 1.4, 0.0, 1.0) * 0.48;
		vec3 alpine_moss = mix(vec3(0.068, 0.095, 0.042), vec3(0.118, 0.125, 0.052), moss_patch);
		albedo = mix(albedo, alpine_moss, moss_w);
	}

	float rough = clamp(pbr_ormh.g + (geo_var - 0.5) * 0.16, 0.14, 0.98);
	float spec = clamp(pbr_ormh.b, 0.05, 0.95);
	float pbr_ao = clamp(pbr_ormh.r, 0.24, 1.0);
	float pbr_h = pbr_ormh.a;

	float wet_in = clamp(rtd_weather_surface.x, 0.0, 1.0);
	float snow_in = clamp(rtd_weather_surface.y, 0.0, 1.0);
	if (wet_in + snow_in > 0.002) {
		float snow_line_y = rtd_weather_surface.z;
		float alt_snow = smoothstep(snow_line_y - 90.0, snow_line_y + 140.0, v_world_pos.y);
		float slope_snow = smoothstep(0.45, 0.82, final_n.y);
		float crevice_fill = mix(0.65, 1.25, 1.0 - pbr_h);
		float snow_amt = clamp(snow_in * alt_snow * slope_snow * crevice_fill, 0.0, 1.0);

		float wet_dist_fade = 1.0 - smoothstep(450.0, 1600.0, cam_dist);
		float wet = wet_in * (1.0 - snow_amt) * wet_dist_fade;
		if (wet > 0.002) {
			albedo *= mix(1.0, 0.74, wet * 0.85);
			rough = mix(rough, 0.44, wet);
		}
		if (snow_amt > 0.002) {
			vec2 uv6 = v_uv / scale6;
			vec3 sn_alb = textureGrad(u_pbr_albedo_arr, vec3(uv6, 6.0), duv_dx / scale6, duv_dy / scale6).rgb;
			vec4 sn_ormh = textureGrad(u_pbr_ormh_arr, vec3(uv6, 6.0), duv_dx / scale6, duv_dy / scale6);
			albedo = mix(albedo, sn_alb, snow_amt * 0.92);
			rough = mix(rough, sn_ormh.g, snow_amt);
			spec = mix(spec, sn_ormh.b, snow_amt * 0.65);
		}
	}

	float cav_ao = clamp(v_mask.g, 0.15, 1.0);
	float sky_open = clamp(v_mask.a, 0.15, 1.0);
	float total_ao = clamp(pbr_ao * mix(0.38, 1.0, cav_ao) * mix(0.42, 1.0, sky_open), 0.12, 1.0);

	ALBEDO = albedo;
	ROUGHNESS = rough;
	SPECULAR = spec;
	METALLIC = 0.0;
	AO = total_ao;
	AO_LIGHT_AFFECT = 0.35;
	NORMAL = normalize((VIEW_MATRIX * vec4(final_n, 0.0)).xyz);
}
