shader_type spatial;
render_mode cull_back, depth_draw_opaque;

// Pure vertex-only directional shadow shader for CityRcga Cluster-LOD v3.
// Pulls ClodVertex24 quantized position + v3 tile bounds + zone 0x80 collapse,
// with zero varyings, zero fragment work, and zero sion_building_common include.

uniform usampler2D u_page_atlas : filter_nearest, repeat_disable;
uniform vec3 u_bounds_min = vec3(0.0);
uniform vec3 u_bounds_size = vec3(1.0);
uniform sampler2D u_tile_bounds_tex : filter_nearest, repeat_disable;
uniform bool u_has_tile_bounds = false;
uniform sampler2D u_city_damage_tex : filter_nearest, repeat_disable;
uniform float u_has_damage_tex = 0.0;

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
		uint tile_idx = packed_w & 0xFFu;
		uint vert_count = max(1u, (packed_w >> 8u) & 0xFFu);
		uint clod_flags = (packed_w >> 16u) & 0xFFu;
		bool ccw_winding = (clod_flags & 4u) != 0u;
		const uint texels_per_vert = 3u;

		uint corner = vid - tri_idx * 3u;
		if (ccw_winding && corner != 0u) {
			corner = 3u - corner;
		}

		uint idx_base_texel = base_texel + vert_count * texels_per_vert;
		uint local_vert = fetch_local_index(page_slot, idx_base_texel, tri_idx * 3u + corner, vert_count);
		int tx = int(base_texel + local_vert * texels_per_vert);
		uvec4 raw0 = texelFetch(u_page_atlas, ivec2(tx, int(page_slot)), 0);

		bool zone_hidden = false;
		if (u_has_damage_tex > 0.5) {
			uvec4 raw1 = texelFetch(u_page_atlas, ivec2(tx + 1, int(page_slot)), 0);
			uvec4 raw2 = texelFetch(u_page_atlas, ivec2(tx + 2, int(page_slot)), 0);
			int zone_idx = clamp(int(raw1.z & 0xFFu), 0, 63);
			int bldg_id_int = int(raw2.x | (raw2.y << 16u));
			ivec2 dmg_size = textureSize(u_city_damage_tex, 0);
			if (zone_idx < dmg_size.x && bldg_id_int < dmg_size.y) {
				float g_val = texelFetch(u_city_damage_tex, ivec2(zone_idx, bldg_id_int), 0).g;
				uint g_byte = uint(round(g_val * 255.0));
				zone_hidden = (g_byte & 128u) != 0u;
			}
		}

		if (!zone_hidden) {
			vec3 b_min = u_bounds_min;
			vec3 b_size = u_bounds_size;
			if (u_has_tile_bounds) {
				int tb_x = int(tile_idx) * 2;
				b_min = texelFetch(u_tile_bounds_tex, ivec2(tb_x, 0), 0).rgb;
				b_size = texelFetch(u_tile_bounds_tex, ivec2(tb_x + 1, 0), 0).rgb;
			}
			pos = b_min + vec3(float(raw0.x), float(raw0.y), float(raw0.z)) * (1.0 / 65535.0) * b_size;
		}
	}
	VERTEX = pos;
}

void fragment() {
}
