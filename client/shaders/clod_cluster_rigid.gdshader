shader_type spatial;
render_mode cull_back, depth_draw_opaque;

// GPU-driven Cluster-LOD v1 (16B vertex) dynamic rigid-section shader (Cut 4b).
// Pulls ClodVertex16 (2 x RGBA16UI texels/vert) + u8 local indices from the shared
// ClusterPageCache atlas, transforms normals via normalize(MODEL_NORMAL_MATRIX * nrm),
// and relies on Godot 4.9 indirect MultiMesh paired prev_transform slots for TAA motion vectors.

uniform usampler2D u_page_atlas : filter_nearest, repeat_disable;
uniform vec3 u_bounds_min = vec3(0.0);
uniform vec3 u_bounds_size = vec3(1.0);
uniform bool u_is_shadow_pass = false;
uniform float u_roughness = 0.62;
uniform float u_metallic = 0.15;

varying vec3 v_world_normal;
varying vec2 v_uv;
varying vec4 v_tint;
varying float v_edge_ao;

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

vec3 fetch_vertex_pos(uint page_slot, uint base_texel, uint local_vert) {
	int tx = int(base_texel + local_vert * 2u);
	uvec4 raw0 = texelFetch(u_page_atlas, ivec2(tx, int(page_slot)), 0);
	return u_bounds_min + vec3(float(raw0.x), float(raw0.y), float(raw0.z)) * (1.0 / 65535.0) * u_bounds_size;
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

	if (tri_idx >= tri_count) {
		vec3 p0 = fetch_vertex_pos(page_slot, base_texel, 0u);
		VERTEX = p0;
		NORMAL = vec3(0.0, 1.0, 0.0);
		UV = vec2(0.0);
		v_world_normal = vec3(0.0, 1.0, 0.0);
		v_uv = vec2(0.0);
		v_tint = vec4(1.0);
		v_edge_ao = 1.0;
	} else {
		if (ccw_winding && corner != 0u) {
			corner = 3u - corner;
		}

		uint idx_base_texel = base_texel + vert_count * 2u;
		uint local_vert = fetch_local_index(page_slot, idx_base_texel, tri_idx * 3u + corner, vert_count);
		int tx = int(base_texel + local_vert * 2u);
		uvec4 raw0 = texelFetch(u_page_atlas, ivec2(tx, int(page_slot)), 0);

		vec3 pos = u_bounds_min + vec3(float(raw0.x), float(raw0.y), float(raw0.z)) * (1.0 / 65535.0) * u_bounds_size;
		VERTEX = pos;

		if (u_is_shadow_pass) {
			NORMAL = vec3(0.0, 1.0, 0.0);
			UV = vec2(0.0);
			v_world_normal = vec3(0.0, 1.0, 0.0);
			v_uv = vec2(0.0);
			v_tint = vec4(1.0);
			v_edge_ao = 1.0;
		} else {
			uvec4 raw1 = texelFetch(u_page_atlas, ivec2(tx + 1, int(page_slot)), 0);

			int oct_x = int(raw0.w & 0xFFu);
			if (oct_x >= 128) oct_x -= 256;
			int oct_y = int((raw0.w >> 8u) & 0xFFu);
			if (oct_y >= 128) oct_y -= 256;
			vec3 nrm = decode_oct_normal(oct_x, oct_y);

			vec2 uv = unpackHalf2x16(raw1.x | (raw1.y << 16u));
			float attr1_ao = float((raw1.z >> 8u) & 0xFFu) * (1.0 / 255.0);

			NORMAL = nrm;
			UV = uv;
			v_world_normal = normalize(MODEL_NORMAL_MATRIX * nrm);
			v_uv = uv;
			v_tint = COLOR;
			v_edge_ao = mix(0.35, 1.0, attr1_ao);
		}
	}
}

void fragment() {
	vec3 base_albedo = clamp(v_tint.rgb, vec3(0.0), vec3(4.0)) * v_edge_ao;
	ALBEDO = base_albedo;
	ROUGHNESS = u_roughness;
	METALLIC = u_metallic;
	AO = v_edge_ao;
}
