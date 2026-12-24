shader_type spatial;
render_mode cull_disabled, depth_draw_opaque;

uniform usampler2D u_page_atlas : filter_nearest, repeat_disable;
uniform vec3 u_bounds_min = vec3(-10.0, -1.0, -10.0);
uniform vec3 u_bounds_size = vec3(20.0, 21.0, 20.0);

global uniform vec4 rtd_weather_wind;    // xyz = windVel, w = windSpeedMps
global uniform vec4 rtd_weather_surface; // x = wetness, y = snowCover, z = snowLineWorldY, w = elapsedTime

varying vec4 v_attr;      // x = interior canopy AO, y = bark(0..0.5)/leaf(0.5..1.0), z = wind flex, w = branchlet jitter
varying vec4 v_inst_col;  // r = tint01, g = windPhase, b = charred, a = scale
varying flat uint v_mat_id;
varying vec3 v_world_pos;
varying float v_world_ny;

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
	uint arch = v_mat_id >> 1u;
	bool is_leaf = (v_mat_id & 1u) != 0u;

	float canopy_ao = clamp(v_attr.x, 0.12, 1.0);
	float tip_grad = clamp((v_attr.y - 0.5) * 2.0, 0.0, 1.0);
	float branch_jit = v_attr.w;
	float inst_tint = v_inst_col.r;
	float charred = v_inst_col.b;

	vec3 albedo;
	if (!is_leaf) {
		// Weathered alpine grey-brown bark (linear), darkened on interior forks & char
		vec3 bark_dark = vec3(0.042, 0.036, 0.030);
		vec3 bark_light = vec3(0.072, 0.062, 0.052);
		albedo = mix(bark_dark, bark_light, clamp(v_attr.y * 1.8, 0.0, 1.0));
		albedo *= mix(0.86, 1.12, branch_jit);
		if (arch == 1u && v_attr.y > 0.25) {
			// Subtle weathered Scots pine upper-trunk ochre-brown tint
			albedo = mix(albedo, vec3(0.088, 0.056, 0.036), 0.35);
		}
	} else {
		// Calibrated sunlit Valais alpine foliage (linear, naturally desaturated & matte, zero neon or inkblot crush)
		vec3 col_lo;
		vec3 col_hi;
		if (arch == 1u || arch == 2u) {
			// Valais Spruce / Scots Pine: natural alpine conifer green
			col_lo = vec3(0.056, 0.080, 0.046);
			col_hi = vec3(0.096, 0.124, 0.068);
		} else if (arch == 4u) {
			// Xeric Limestone Scrub: sunlit Valais dry olive-sage / warm ochre-green
			col_lo = vec3(0.092, 0.104, 0.060);
			col_hi = vec3(0.162, 0.158, 0.090);
		} else {
			// Downy Oak / Riparian Poplar / Orchard: sunlit Valais olive-green
			col_lo = vec3(0.080, 0.106, 0.056);
			col_hi = vec3(0.144, 0.162, 0.084);
		}

		// Per-tree + per-branchlet natural muted variation + warm sunlit upper-tip shift
		float mix_t = clamp(inst_tint * 0.50 + branch_jit * 0.30 + tip_grad * 0.20, 0.0, 1.0);
		albedo = mix(col_lo, col_hi, mix_t);
		float sun_crown_top = tip_grad * smoothstep(0.08, 0.75, v_world_ny);
		albedo = mix(albedo, albedo * vec3(1.22, 1.16, 0.90), sun_crown_top * 0.50);

		// Subtle interior tint shift only (single-authority AO channel below carves shadow cavities without inkblot crush)
		albedo *= mix(0.88, 1.08, canopy_ao);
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

	ALBEDO = albedo;
	METALLIC = 0.0;
	ROUGHNESS = is_leaf ? mix(0.96, 0.90, tip_grad) : 0.95;
	SPECULAR = is_leaf ? 0.04 : 0.03;

	vec3 n = FRONT_FACING ? NORMAL : -NORMAL;
	NORMAL = normalize(n);

	AO = mix(0.46, 1.0, canopy_ao);
	AO_LIGHT_AFFECT = 0.45;

	// Subtle sunlit outer-tip rim translucency ONLY on sunlit outer tips — zero lampshade glow
	BACKLIGHT = is_leaf ? (albedo * 0.18 * canopy_ao * (1.0 - charred)) : vec3(0.0);
}
