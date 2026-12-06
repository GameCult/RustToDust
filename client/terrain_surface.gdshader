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
		vec2 tc = (world_xz + map_size * 0.5) / map_size * max_idx;
		vec2 ti = floor(tc);
		vec2 tf = tc - ti;
		vec2 ts = tf * tf * (3.0 - 2.0 * tf);
		vec2 dem_uv = (ti + ts + 0.5) / dem_grid_res;
		base_h = dem_min_y + textureLod(base_dem_tex, dem_uv, 0.0).r * dem_scale_span;
	}
	float delta_h = textureLod(delta_height_tex, to_baked_uv(mesh_uv), 0.0).r;
	return clamp(base_h + delta_h, height_min, height_max);
}

float sample_total_height_fast(vec2 mesh_uv) {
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
	vec3 cam_d = CAMERA_POSITION_WORLD - v_world_pos;
	float dist2 = dot(cam_d, cam_d);

	vec2 uv_baked = to_baked_uv(UV);
	vec4 mat = texture(delta_height_tex, uv_baked);
	float scorch = clamp(mat.b, 0.0, 1.0);
	float delta_mask = clamp(mat.a, 0.0, 1.0);
	float crater_w = smoothstep(-0.08, -0.35, mat.r);
	vec3 delta_alb = (delta_mask > 0.002 || is_sion <= 0.5) ? texture(delta_albedo_tex, uv_baked).rgb : vec3(0.0);

	vec3 world_normal;
	if (abs(mat.r) > 0.002 || delta_mask > 0.002 || dist2 < 900.0 || is_sion <= 0.5) {
		float hC = sample_total_height_fast(UV);
		float hR = sample_total_height_fast(UV + vec2(uv_step, 0.0));
		float hU = sample_total_height_fast(UV + vec2(0.0, uv_step));
		world_normal = normalize(vec3(hC - hR, world_step, hC - hU));
	} else {
		float max_idx = dem_grid_res - 1.0;
		vec2 dem_uv = ((v_world_pos.xz + map_size * 0.5) / map_size * max_idx + 0.5) / dem_grid_res;
		float dem_step = (world_step / map_size * max_idx) / dem_grid_res;
		float hC = textureLod(base_dem_tex, dem_uv, 0.0).r;
		float hR = textureLod(base_dem_tex, dem_uv + vec2(dem_step, 0.0), 0.0).r;
		float hU = textureLod(base_dem_tex, dem_uv + vec2(0.0, dem_step), 0.0).r;
		world_normal = normalize(vec3((hC - hR) * dem_scale_span, world_step, (hC - hU) * dem_scale_span));
	}
	vec3 view_normal = normalize((VIEW_MATRIX * vec4(world_normal, 0.0)).xyz);

	vec3 alb;
	float rough = clamp(mat.g, 0.35, 1.0);
	float spec = 0.40;
	float metal = 0.02;

	if (is_sion > 0.5) {
		vec2 world_uv = (v_world_pos.xz + map_size * 0.5) / map_size;
		vec3 base_col = texture(base_surface_tex, world_uv).rgb;
		vec4 cls = texture(base_mask_tex, world_uv);
		alb = mix(base_col, delta_alb, delta_mask);

		float water_w = smoothstep(0.28, 0.68, cls.a);
		float land_sum = max(0.001, cls.r + cls.g + cls.b);
		float w_rock = cls.r / land_sum;
		float w_grass = cls.g / land_sum;
		float w_asph = cls.b / land_sum;

		float macro_n = 0.5;
		float macro_fade = 0.0;
		if (dist2 < 22500.0) {
			macro_n = value_noise(v_world_pos.xz * 0.28);
			macro_fade = 1.0 - smoothstep(115.0, 150.0, sqrt(dist2));
		}
		float macro = (macro_n - 0.5) * 0.12 * macro_fade;
		float base_land_rgh = w_rock * 0.84 + w_grass * 0.82 + w_asph * 0.72;
		float land_rgh = base_land_rgh;
		float grit = 0.0;

		if (dist2 < 2500.0 && water_w < 0.98) {
			float micro_fade = 1.0 - smoothstep(22.0, 50.0, sqrt(dist2));
			grit = (hash21(floor(v_world_pos.xz * 8.0)) - 0.5) * 0.065 * micro_fade;
			float freq = (w_asph > 0.45) ? 15.0 : ((w_grass > 0.45) ? 6.5 : 3.8);
			float n_det = value_noise(v_world_pos.xz * freq);
			float alb_detail = mix(0.84, 1.16, n_det);
			land_rgh = mix(base_land_rgh - 0.12, base_land_rgh + 0.10, n_det);
			if (w_asph > 0.35) {
				float damp_patch = smoothstep(0.60, 0.82, macro_n);
				land_rgh = mix(land_rgh, 0.52, damp_patch * 0.50 * w_asph);
			}
			alb = clamp(alb * mix(1.0, alb_detail, micro_fade * 0.72), 0.0, 1.0);
		}

		alb = clamp(alb * (1.0 + macro * 1.4 + grit * 1.6), 0.0, 1.0) * (1.0 - 0.34 * scorch);
		land_rgh = mix(land_rgh, rough, delta_mask);
		land_rgh = mix(land_rgh, 0.94, clamp(crater_w + scorch * 0.5, 0.0, 1.0));

		// Animated downstream SSR Rhone river water (NE -> SW along (-0.59, +0.81))
		if (water_w > 0.01) {
			vec3 water_wn = vec3(0.0, 1.0, 0.0);
			float crest = 0.5;
			if (dist2 < 25600.0) {
				float water_fade = 1.0 - smoothstep(70.0, 160.0, sqrt(dist2));
				vec2 flow_p = v_world_pos.xz * 0.42 - vec2(-0.59, 0.81) * (TIME * 0.48);
				float w0 = value_noise(flow_p);
				float wx = value_noise(flow_p + vec2(0.18, 0.0)) - w0;
				float wz = value_noise(flow_p + vec2(0.0, 0.18)) - w0;
				vec2 w_grad = vec2(wx, wz) * (0.12 * water_w * water_fade);
				water_wn = normalize(vec3(-w_grad.x, 1.0, -w_grad.y));
				crest = w0;
			}
			vec3 water_vn = normalize((VIEW_MATRIX * vec4(water_wn, 0.0)).xyz);
			view_normal = normalize(mix(view_normal, water_vn, water_w * 0.96));
			vec3 deep_rhone = vec3(0.020, 0.060, 0.074) * mix(0.88, 1.14, crest);
			alb = mix(alb, deep_rhone, water_w * 0.92);
		}

		rough = mix(land_rgh, 0.06, water_w);
		spec = mix(0.40, 0.88, water_w);
		metal = mix(0.02, 0.04, water_w);
	} else {
		float grain = (hash21(floor(UV * 768.0)) - 0.5) * 0.045;
		alb = clamp(delta_alb * (1.0 + grain * 1.4), 0.0, 1.0) * (1.0 - 0.30 * scorch);
	}

	NORMAL = view_normal;
	ALBEDO = alb;
	ROUGHNESS = rough;
	METALLIC = metal;
	SPECULAR = spec;
}
