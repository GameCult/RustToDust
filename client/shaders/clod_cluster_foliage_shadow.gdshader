shader_type spatial;
render_mode cull_disabled, depth_draw_opaque;

// Pure vertex-only directional shadow shader for Foliage Cluster-LOD.
// Pulls position + wind flex/jitter from the shared ClusterPageCache atlas,
// applies identical hierarchical wind sway as main pass, and collapses padded
// triangles to vec3(0.0) with zero varyings, zero alpha-scissor, and empty fragment().

uniform usampler2D u_page_atlas : filter_nearest, repeat_disable;
uniform vec3 u_bounds_min = vec3(-10.0, -1.0, -10.0);
uniform vec3 u_bounds_size = vec3(20.0, 21.0, 20.0);

global uniform vec4 rtd_weather_wind; // xyz = windVel, w = windSpeedMps

uint fetch_local_index(uint page_slot, uint idx_base_texel, uint byte_idx, uint vert_count) {
	uint t_off = byte_idx >> 3u;
	uint w_off = (byte_idx >> 1u) & 3u;
	uint b_off = byte_idx & 1u;
	uvec4 t = texelFetch(u_page_atlas, ivec2(int(idx_base_texel + t_off), int(page_slot)), 0);
	uint u16 = (w_off == 0u) ? t.x : ((w_off == 1u) ? t.y : ((w_off == 2u) ? t.z : t.w));
	uint idx = (u16 >> (b_off * 8u)) & 0xFFu;
	return min(idx, vert_count - 1u);
}

void vertex() {
	uint tri_count = uint(round(INSTANCE_CUSTOM.z));
	uint vid = uint(VERTEX_ID);
	uint tri_idx = vid / 3u;

	vec3 pos = vec3(0.0);
	if (tri_idx < tri_count) {
		uint page_slot = uint(round(INSTANCE_CUSTOM.x));
		uint base_texel = uint(round(INSTANCE_CUSTOM.y));
		uint packed_w = uint(round(INSTANCE_CUSTOM.w));
		uint vert_count = max(1u, (packed_w >> 8u) & 0xFFu);
		uint clod_flags = (packed_w >> 16u) & 0xFFu;
		bool ccw_winding = (clod_flags & 4u) != 0u;

		uint corner = vid - tri_idx * 3u;
		if (ccw_winding && corner != 0u) {
			corner = 3u - corner;
		}

		uint idx_base_texel = base_texel + vert_count * 2u;
		uint v_idx = fetch_local_index(page_slot, idx_base_texel, tri_idx * 3u + corner, vert_count);
		int tx = int(base_texel + v_idx * 2u);
		uvec4 raw0 = texelFetch(u_page_atlas, ivec2(tx, int(page_slot)), 0);
		uvec4 raw1 = texelFetch(u_page_atlas, ivec2(tx + 1, int(page_slot)), 0);

		pos = u_bounds_min + vec3(float(raw0.x), float(raw0.y), float(raw0.z)) * (1.0 / 65535.0) * u_bounds_size;
		float flex = float(raw1.w & 0xFFu) * (1.0 / 255.0);
		float branch_jit = float((raw1.w >> 8u) & 0xFFu) * (1.0 / 255.0);

		vec3 tree_origin = MODEL_MATRIX[3].xyz;
		float wind_speed = clamp(rtd_weather_wind.w, 0.5, 16.0);
		vec2 wind_xz = rtd_weather_wind.xz;
		float wlen = length(wind_xz);
		vec3 wind_dir = (wlen > 1e-3) ? vec3(wind_xz.x / wlen, 0.0, wind_xz.y / wlen) : vec3(0.85, 0.0, -0.52);

		float phase = COLOR.g * 6.2831853 + dot(tree_origin.xz, vec2(0.11, 0.17));
		float t = TIME * (0.9 + wind_speed * 0.14);
		float macro_gust = 0.55 + 0.45 * sin(t * 0.65 + dot(tree_origin.xz, vec2(0.032, 0.021)));
		float limb_sway = sin(t * 1.35 + phase) * 0.18 + sin(t * 2.9 + phase * 1.7 + branch_jit * 6.283) * 0.07;
		float flutter = sin(t * 5.6 + phase * 2.7 + pos.x * 1.9 + pos.z * 2.3) * 0.035 * smoothstep(0.45, 1.0, flex);

		float wind_amp = (0.14 + 0.045 * wind_speed) * flex;
		vec3 world_disp = wind_dir * ((macro_gust * 0.28 + limb_sway) * wind_amp)
			+ vec3(-wind_dir.z, 0.15, wind_dir.x) * (flutter * wind_amp);

		float inv_scale = 1.0 / max(0.1, COLOR.a);
		mat3 rot_inv = transpose(mat3(MODEL_MATRIX) * inv_scale);
		pos += (rot_inv * world_disp) * inv_scale;
	}
	VERTEX = pos;
}

void fragment() {
}
