shader_type spatial;
render_mode cull_disabled, depth_draw_opaque;

// Opaque Early-Z main-pass foliage shader for midground/distant trees beyond leafCutoutDistM.
// Zero alpha-scissor, zero procedural sprig SDF, zero Mikkelsen bump -> full Pascal Early-Z
// while matching clod_cluster_foliage.gdshader species palette at the handoff distance.

uniform usampler2D u_page_atlas : filter_nearest, repeat_disable;
uniform vec3 u_bounds_min = vec3(-10.0, -1.0, -10.0);
uniform vec3 u_bounds_size = vec3(20.0, 21.0, 20.0);

global uniform vec4 rtd_weather_wind;    // xyz = windVel, w = windSpeedMps
global uniform vec4 rtd_weather_surface; // x = wetness, y = snowCover, z = snowLineWorldY, w = elapsedTime

varying vec4 v_attr;      // x = interior canopy AO, y = bark(0..0.5)/leaf(0.5..1.0), z = wind flex, w = branchlet jitter
varying vec4 v_inst_col;  // r = tint01, g = windPhase, b = charred, a = scale
varying flat uint v_mat_id;
varying vec3 v_world_pos;
varying vec2 v_tree_xz;
varying float v_world_ny;

float hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
	return fract(p.x * p.y);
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

	if (tri_idx >= tri_count) {
		VERTEX = vec3(0.0);
		NORMAL = vec3(0.0, 1.0, 0.0);
		v_attr = vec4(1.0, 0.0, 0.0, 0.0);
		v_world_pos = vec3(0.0);
		v_world_ny = 1.0;
	} else {
		if (ccw_winding && corner != 0u) {
			corner = 3u - corner;
		}
		uint idx_base_texel = base_texel + vert_count * 2u;
		uint v_idx = fetch_local_index(page_slot, idx_base_texel, tri_idx * 3u + corner, vert_count);

		vec3 pos; vec3 nrm; vec4 attr;
		fetch_vertex(page_slot, base_texel, v_idx, pos, nrm, attr);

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

		float inv_scale = 1.0 / max(0.1, COLOR.a);
		mat3 rot_inv = transpose(mat3(MODEL_MATRIX) * inv_scale);
		pos += (rot_inv * world_disp) * inv_scale;

		VERTEX = pos;
		NORMAL = nrm;
		v_attr = attr;
		v_world_pos = (MODEL_MATRIX * vec4(pos, 1.0)).xyz;
		v_world_ny = normalize((MODEL_MATRIX * vec4(nrm, 0.0)).xyz).y;
	}
}

void fragment() {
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

	bool is_palais_plum_zone = (arch == 0u || arch == 3u || arch == 5u)
		&& v_tree_xz.x >= -360.5 && v_tree_xz.x <= -340.5
		&& v_tree_xz.y >= -151.0 && v_tree_xz.y <= -119.5;

	vec3 albedo;
	float rough_out = 0.92;
	float spec_out = 0.10;
	float ao_floor = 0.54;
	float ao_light_affect = 0.18;
	vec3 backlight_out = vec3(0.0);

	if (is_bare) {
		if (!is_leaf) {
			float height_t = clamp(v_attr.y * 2.1, 0.0, 1.0);
			albedo = mix(vec3(0.118, 0.112, 0.106), vec3(0.248, 0.240, 0.230), height_t);
			albedo *= mix(0.90, 1.12, inst_tint * 0.55 + branch_jit * 0.45);
			float top_silver = smoothstep(0.05, 0.75, v_world_ny) * height_t;
			albedo = mix(albedo, albedo * vec3(1.14, 1.15, 1.16), top_silver * 0.45);
			rough_out = 0.88;
			spec_out = 0.14;
		} else {
			albedo = mix(vec3(0.175, 0.165, 0.150), vec3(0.255, 0.236, 0.210), clamp(inst_tint * 0.55 + branch_jit * 0.30 + tip_grad * 0.15, 0.0, 1.0));
			albedo *= mix(0.92, 1.08, canopy_ao);
			rough_out = 0.84;
			spec_out = 0.14;
			backlight_out = albedo * 0.14 * canopy_ao * (1.0 - charred);
		}
		ao_floor = 0.68;
		ao_light_affect = 0.12;
	} else if (!is_leaf) {
		if (is_plane) {
			albedo = vec3(0.152, 0.148, 0.120);
		} else {
			albedo = mix(vec3(0.058, 0.049, 0.042), vec3(0.128, 0.112, 0.094), clamp(v_attr.y * 1.35 + 0.20, 0.0, 1.0));
			if (arch == 1u && v_attr.y > 0.18) {
				albedo = mix(albedo, vec3(0.155, 0.084, 0.046), smoothstep(0.18, 0.36, v_attr.y) * 0.35);
			} else if (arch == 2u) {
				albedo = mix(albedo, vec3(0.088, 0.064, 0.052), 0.22);
			} else if (is_cypress) {
				albedo = mix(albedo, vec3(0.118, 0.112, 0.100), 0.45);
			} else if (is_apricot) {
				albedo = mix(albedo, vec3(0.068, 0.044, 0.032), 0.45);
			}
		}
		if (is_palais_plum_zone) {
			albedo = mix(albedo, vec3(0.076, 0.064, 0.056), 0.48);
		}
		albedo *= mix(0.88, 1.12, branch_jit);
		rough_out = 0.90;
		spec_out = 0.08;
		ao_floor = 0.50;
		ao_light_affect = 0.20;
	} else if (is_conifer) {
		vec3 col_lo = is_cypress
			? vec3(0.012, 0.028, 0.015)
			: (is_cedar ? vec3(0.025, 0.047, 0.022) : ((arch == 1u) ? vec3(0.026, 0.042, 0.022) : vec3(0.022, 0.038, 0.022)));
		vec3 col_hi = is_cypress
			? vec3(0.035, 0.062, 0.028)
			: (is_cedar ? vec3(0.078, 0.110, 0.044) : ((arch == 1u) ? vec3(0.072, 0.096, 0.044) : vec3(0.062, 0.088, 0.042)));
		float mix_t = clamp(inst_tint * 0.42 + branch_jit * 0.28 + tip_grad * 0.22, 0.0, 1.0);
		albedo = mix(col_lo, col_hi, mix_t);
		float sun_crown_top = smoothstep(0.04, 0.74, v_world_ny) * mix(0.45, 1.0, tip_grad);
		float top_scatter_w = is_cedar ? 0.62 : (is_cypress ? 0.34 : 0.56);
		albedo = mix(albedo, albedo * vec3(1.24, 1.20, 0.88), sun_crown_top * top_scatter_w);
		albedo *= mix(0.92, 1.12, canopy_ao);
		rough_out = is_cypress ? mix(0.94, 0.84, tip_grad * 0.5) : mix(0.90, 0.76, tip_grad * 0.6);
		spec_out = is_cypress ? 0.09 : 0.13;
		ao_floor = 0.56;
		ao_light_affect = 0.14;
		backlight_out = albedo * (is_cypress ? 0.16 : 0.22) * canopy_ao * (1.0 - charred);
	} else if (is_willow) {
		float mix_t = clamp(inst_tint * 0.40 + branch_jit * 0.30 + tip_grad * 0.22, 0.0, 1.0);
		albedo = mix(vec3(0.074, 0.108, 0.054), vec3(0.172, 0.206, 0.092), mix_t);
		float sun_crown_top = smoothstep(0.05, 0.72, v_world_ny) * mix(0.45, 1.0, tip_grad);
		albedo = mix(albedo, albedo * vec3(1.20, 1.22, 0.92), sun_crown_top * 0.48);
		albedo *= mix(0.90, 1.10, canopy_ao);
		rough_out = mix(0.84, 0.70, tip_grad);
		spec_out = 0.20;
		ao_floor = 0.58;
		ao_light_affect = 0.16;
		backlight_out = albedo * 0.30 * canopy_ao * (1.0 - charred);
	} else if (is_plane) {
		float plane_h = hash21(floor(v_tree_xz * 0.5));
		vec3 col_lo = mix(vec3(0.142, 0.106, 0.032), vec3(0.188, 0.098, 0.030), plane_h);
		vec3 col_hi = mix(vec3(0.325, 0.238, 0.054), vec3(0.358, 0.194, 0.048), plane_h);
		float mix_t = clamp(inst_tint * 0.40 + branch_jit * 0.32 + tip_grad * 0.20, 0.0, 1.0);
		albedo = mix(col_lo, col_hi, mix_t);
		float sun_crown_top = smoothstep(0.06, 0.74, v_world_ny) * mix(0.42, 1.0, tip_grad);
		albedo = mix(albedo, albedo * vec3(1.22, 1.15, 0.86), sun_crown_top * 0.48);
		albedo *= mix(0.90, 1.12, canopy_ao);
		rough_out = mix(0.84, 0.70, tip_grad);
		spec_out = 0.20;
		ao_floor = 0.56;
		ao_light_affect = 0.18;
		backlight_out = albedo * 0.34 * canopy_ao * (1.0 - charred);
	} else if (is_apricot) {
		float mix_t = clamp(inst_tint * 0.44 + branch_jit * 0.28 + tip_grad * 0.20, 0.0, 1.0);
		albedo = mix(vec3(0.104, 0.086, 0.042), vec3(0.205, 0.142, 0.060), mix_t);
		float sun_crown_top = smoothstep(0.06, 0.74, v_world_ny) * mix(0.42, 1.0, tip_grad);
		albedo = mix(albedo, albedo * vec3(1.16, 1.10, 0.92), sun_crown_top * 0.44);
		albedo *= mix(0.90, 1.10, canopy_ao);
		rough_out = mix(0.84, 0.70, tip_grad);
		spec_out = 0.20;
		ao_floor = 0.56;
		ao_light_affect = 0.18;
		backlight_out = albedo * 0.26 * canopy_ao * (1.0 - charred);
	} else if (arch == 4u) {
		float mix_t = clamp(inst_tint * 0.46 + branch_jit * 0.28 + tip_grad * 0.18, 0.0, 1.0);
		albedo = mix(vec3(0.092, 0.102, 0.056), vec3(0.175, 0.152, 0.078), mix_t);
		float sun_crown_top = tip_grad * smoothstep(0.06, 0.72, v_world_ny);
		albedo = mix(albedo, albedo * vec3(1.15, 1.10, 0.92), sun_crown_top * 0.42);
		albedo *= mix(0.90, 1.08, canopy_ao);
		rough_out = mix(0.88, 0.76, tip_grad);
		spec_out = 0.16;
		ao_floor = 0.56;
		ao_light_affect = 0.18;
		backlight_out = albedo * 0.20 * canopy_ao * (1.0 - charred);
	} else {
		if (is_palais_plum_zone) {
			float plum_h = hash21(floor(v_tree_xz * 0.5));
			vec3 plum_lo = mix(vec3(0.024, 0.011, 0.015), vec3(0.034, 0.014, 0.018), plum_h);
			vec3 plum_hi = mix(vec3(0.082, 0.030, 0.036), vec3(0.102, 0.038, 0.042), plum_h);
			float mix_t = clamp(inst_tint * 0.34 + branch_jit * 0.34 + tip_grad * 0.24, 0.0, 1.0);
			albedo = mix(plum_lo, plum_hi, mix_t);
			float sun_crown_top = smoothstep(0.06, 0.74, v_world_ny) * mix(0.42, 1.0, tip_grad);
			albedo = mix(albedo, albedo * vec3(1.24, 1.06, 1.04), sun_crown_top * 0.42);
			albedo *= mix(0.90, 1.12, canopy_ao);
			rough_out = mix(0.86, 0.72, tip_grad);
			spec_out = 0.16;
			ao_floor = 0.56;
			ao_light_affect = 0.15;
			backlight_out = vec3(0.14, 0.042, 0.048) * 0.28 * canopy_ao * (1.0 - charred);
		} else {
			float tree_h = hash21(floor(v_tree_xz * 0.45));
			float grove_n = 0.5
				+ 0.28 * sin(v_tree_xz.x * 0.018 + v_tree_xz.y * 0.015)
				+ 0.22 * cos(v_tree_xz.x * 0.011 - v_tree_xz.y * 0.021);
			float pop_t = clamp(tree_h * 0.58 + grove_n * 0.26 + inst_tint * 0.16 + (branch_jit - 0.5) * 0.14, 0.0, 1.0);
			bool is_valere_fg = v_tree_xz.x >= 0.0 && v_tree_xz.x <= 36.0
				&& v_tree_xz.y >= -236.0 && v_tree_xz.y <= -208.0;
			if (is_valere_fg) {
				pop_t = mix(pop_t, 0.94, 0.88);
			}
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

			float w_sage   = smoothstep(0.32, 0.46, pop_t);
			float w_russet = smoothstep(0.54, 0.68, pop_t);
			float w_ochre  = smoothstep(0.76, 0.90, pop_t);
			vec3 col_lo = mix(mix(mix(olive_lo, sage_lo, w_sage), russet_lo, w_russet), ochre_lo, w_ochre);
			vec3 col_hi = mix(mix(mix(olive_hi, sage_hi, w_sage), russet_hi, w_russet), ochre_hi, w_ochre);

			float mix_t = clamp(inst_tint * 0.32 + branch_jit * 0.36 + tip_grad * 0.22, 0.0, 1.0);
			albedo = mix(col_lo, col_hi, mix_t);
			float sun_crown_top = smoothstep(0.06, 0.74, v_world_ny) * mix(0.40, 1.0, tip_grad);
			albedo = mix(albedo, albedo * vec3(1.15, 1.11, 0.94), sun_crown_top * 0.44);
			albedo *= mix(0.90, 1.10, canopy_ao);

			rough_out = mix(0.84, 0.70, tip_grad * 0.65);
			spec_out = 0.20;
			ao_floor = 0.56;
			ao_light_affect = 0.18;
			backlight_out = albedo * 0.26 * canopy_ao * (1.0 - charred);
		}
	}

	if (is_leaf && v_tree_xz.y > 900.0 && v_world_pos.y > 26.0) {
		float south_blend = smoothstep(900.0, 1360.0, v_tree_xz.y) * smoothstep(26.0, 72.0, v_world_pos.y);
		albedo = mix(albedo, vec3(0.022, 0.036, 0.028), south_blend * 0.62);
	}

	float snow_cov = clamp(rtd_weather_surface.y, 0.0, 1.0);
	if (snow_cov > 0.02 && v_world_pos.y > rtd_weather_surface.z - 8.0) {
		float snow_mask = smoothstep(0.35, 0.85, v_world_ny) * canopy_ao * snow_cov * 0.55;
		albedo = mix(albedo, vec3(0.55, 0.58, 0.62), snow_mask);
	}

	if (charred > 0.5) {
		albedo = mix(albedo, vec3(0.010, 0.010, 0.011), is_leaf ? 0.82 : 0.72);
	}

	if (is_leaf && !is_conifer && !is_bare && !FRONT_FACING && charred < 0.5) {
		float luma = dot(albedo, vec3(0.2126, 0.7152, 0.0722));
		vec3 under_col = mix(albedo * vec3(1.16, 1.18, 1.12), vec3(luma) * vec3(1.12, 1.16, 1.06), 0.35);
		albedo = mix(albedo, under_col, 0.24);
		rough_out = min(1.0, rough_out + 0.08);
	}

	ALBEDO = albedo;
	METALLIC = 0.0;
	ROUGHNESS = rough_out;

	vec3 n = normalize(FRONT_FACING ? NORMAL : -NORMAL);
	NORMAL = n;
	if (is_leaf) {
		spec_out *= smoothstep(0.0, 0.5, max(dot(n, VIEW), 0.0));
	}
	SPECULAR = spec_out;
	AO = mix(ao_floor, 1.0, canopy_ao);
	AO_LIGHT_AFFECT = ao_light_affect;
	BACKLIGHT = backlight_out;
}
