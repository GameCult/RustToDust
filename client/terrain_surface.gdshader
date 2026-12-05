shader_type spatial;
render_mode cull_back, depth_draw_opaque;

uniform sampler2D base_dem_tex : filter_linear, repeat_disable;
uniform sampler2D base_surface_tex : source_color, filter_linear_mipmap, repeat_disable;
uniform sampler2D base_mask_tex : filter_linear_mipmap, repeat_disable;
uniform sampler2D delta_height_tex : filter_linear, repeat_disable;
uniform sampler2D delta_albedo_tex : source_color, filter_linear, repeat_disable;

uniform float dem_min_y = 0.0;
uniform float dem_scale_span = 0.0;
uniform float dem_grid_res = 6145.0;
uniform float height_min = -18.0;
uniform float height_max = 52.0;
uniform float map_size = 1536.0;
uniform float tile_origin_x = 0.0;
uniform float tile_origin_z = 0.0;
uniform float tile_size = 192.0;
uniform float inner_span = 384.0;
uniform float tex_size = 388.0;
uniform float gutter_center = 2.5;
uniform float is_sion = 0.0;
uniform float tile_quads = 192.0;
uniform vec4 neighbor_quads = vec4(192.0, 192.0, 192.0, 192.0); // (-X, +X, -Z, +Z)

varying vec3 v_world_pos;

float hash21(vec2 p) {
	p = fract(p * vec2(123.34, 456.21));
	p += dot(p, p + 45.32);
	return fract(p.x * p.y);
}

float value_noise(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	float a = hash21(i);
	float b = hash21(i + vec2(1.0, 0.0));
	float c = hash21(i + vec2(0.0, 1.0));
	float d = hash21(i + vec2(1.0, 1.0));
	return mix(mix(a, b, u.x), mix(c, d, u.x), u.y);
}

vec2 to_baked_uv(vec2 mesh_uv) {
	return (mesh_uv * inner_span + gutter_center) / tex_size;
}

float sample_total_height(vec2 mesh_uv) {
	vec2 world_xz = vec2(tile_origin_x, tile_origin_z) + mesh_uv * tile_size;
	float base_h = 0.0;
	if (is_sion > 0.5) {
		float max_idx = dem_grid_res - 1.0;
		vec2 dem_uv = ((world_xz + map_size * 0.5) / map_size * max_idx + 0.5) / dem_grid_res;
		base_h = dem_min_y + textureLod(base_dem_tex, dem_uv, 0.0).r * dem_scale_span;
	}
	float delta_h = textureLod(delta_height_tex, to_baked_uv(mesh_uv), 0.0).r;
	return clamp(base_h + delta_h, height_min, height_max);
}

float sample_edge_snapped_height(vec2 uv) {
	// Zero T-junction cracks: if an adjacent tile is coarser, snap edge vertex height
	// onto the exact linear segment connecting the neighbor's coarse edge vertices.
	if (uv.x < 0.0005 && neighbor_quads.x < tile_quads - 0.5) {
		float nq = neighbor_quads.x;
		float t = uv.y * nq;
		float i0 = floor(t);
		float u0 = i0 / nq;
		float u1 = min(1.0, (i0 + 1.0) / nq);
		return mix(sample_total_height(vec2(0.0, u0)), sample_total_height(vec2(0.0, u1)), t - i0);
	}
	if (uv.x > 0.9995 && neighbor_quads.y < tile_quads - 0.5) {
		float nq = neighbor_quads.y;
		float t = uv.y * nq;
		float i0 = floor(t);
		float u0 = i0 / nq;
		float u1 = min(1.0, (i0 + 1.0) / nq);
		return mix(sample_total_height(vec2(1.0, u0)), sample_total_height(vec2(1.0, u1)), t - i0);
	}
	if (uv.y < 0.0005 && neighbor_quads.z < tile_quads - 0.5) {
		float nq = neighbor_quads.z;
		float t = uv.x * nq;
		float i0 = floor(t);
		float u0 = i0 / nq;
		float u1 = min(1.0, (i0 + 1.0) / nq);
		return mix(sample_total_height(vec2(u0, 0.0)), sample_total_height(vec2(u1, 0.0)), t - i0);
	}
	if (uv.y > 0.9995 && neighbor_quads.w < tile_quads - 0.5) {
		float nq = neighbor_quads.w;
		float t = uv.x * nq;
		float i0 = floor(t);
		float u0 = i0 / nq;
		float u1 = min(1.0, (i0 + 1.0) / nq);
		return mix(sample_total_height(vec2(u0, 1.0)), sample_total_height(vec2(u1, 1.0)), t - i0);
	}
	return sample_total_height(uv);
}

void vertex() {
	float h = sample_edge_snapped_height(UV);
	VERTEX.y += h;
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment() {
	float world_step = tile_size / inner_span; // 0.5m
	float uv_step = world_step / tile_size;

	float hL = sample_total_height(UV - vec2(uv_step, 0.0));
	float hR = sample_total_height(UV + vec2(uv_step, 0.0));
	float hD = sample_total_height(UV - vec2(0.0, uv_step));
	float hU = sample_total_height(UV + vec2(0.0, uv_step));

	vec3 world_normal = normalize(vec3(hL - hR, 2.0 * world_step, hD - hU));
	NORMAL = normalize((VIEW_MATRIX * vec4(world_normal, 0.0)).xyz);

	vec2 uv_baked = to_baked_uv(UV);
	vec4 mat = texture(delta_height_tex, uv_baked);
	vec3 delta_alb = texture(delta_albedo_tex, uv_baked).rgb;
	float scorch = clamp(mat.b, 0.0, 1.0);

	vec3 alb;
	float rough = clamp(mat.g, 0.35, 1.0);
	if (is_sion > 0.5) {
		vec2 world_uv = (v_world_pos.xz + map_size * 0.5) / map_size;
		vec3 base_col = texture(base_surface_tex, world_uv).rgb;
		vec4 cls = texture(base_mask_tex, world_uv);
		alb = mix(base_col, delta_alb, clamp(mat.a, 0.0, 1.0));

		float dist = length((INV_VIEW_MATRIX * vec4(0.0, 0.0, 0.0, 1.0)).xyz - v_world_pos);
		float near_fade = clamp(1.0 - smoothstep(140.0, 480.0, dist), 0.12, 1.0);
		float macro = (value_noise(v_world_pos.xz * 0.28) - 0.5) * 0.07;
		float grit = (hash21(floor(v_world_pos.xz * 8.0)) - 0.5) * 0.045;
		alb = clamp(alb * (1.0 + macro * 1.4 + grit * 1.6 * near_fade), 0.0, 1.0) * (1.0 - 0.32 * scorch);

		float base_rough = cls.r * 0.94 + cls.g * 0.90 + cls.b * 0.80 + cls.a * 0.26;
		float cls_sum = max(0.001, cls.r + cls.g + cls.b + cls.a);
		rough = mix(clamp(base_rough / cls_sum, 0.26, 0.96), rough, clamp(mat.a, 0.0, 1.0));
	} else {
		float grain = (hash21(floor(UV * 768.0)) - 0.5) * 0.045;
		alb = clamp(delta_alb * (1.0 + grain * 1.4), 0.0, 1.0) * (1.0 - 0.30 * scorch);
	}

	ALBEDO = alb;
	ROUGHNESS = rough;
	METALLIC = 0.02;
}
