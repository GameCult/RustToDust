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

// Analytical 2D noise + derivative for smooth distance-faded ripples & micro-bumps
vec3 value_noise_deriv(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	vec2 du = 6.0 * f * (1.0 - f);
	float a = hash21(i);
	float b = hash21(i + vec2(1.0, 0.0));
	float c = hash21(i + vec2(0.0, 1.0));
	float d = hash21(i + vec2(1.0, 1.0));
	float k0 = a;
	float k1 = b - a;
	float k2 = c - a;
	float k3 = a - b - c + d;
	float val = k0 + k1 * u.x + k2 * u.y + k3 * u.x * u.y;
	vec2 grad = du * (vec2(k1, k2) + k3 * u.yx);
	return vec3(val, grad.x, grad.y);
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
		// Smooth Hermite interpolation prevents 0.5m bilinear texel creases in normals
		vec2 ts = tf * tf * (3.0 - 2.0 * tf);
		vec2 dem_uv = (ti + ts + 0.5) / dem_grid_res;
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

	vec2 uv_baked = to_baked_uv(UV);
	vec4 mat = texture(delta_height_tex, uv_baked);
	vec3 delta_alb = texture(delta_albedo_tex, uv_baked).rgb;
	float scorch = clamp(mat.b, 0.0, 1.0);
	float delta_mask = clamp(mat.a, 0.0, 1.0);
	float crater_w = smoothstep(-0.08, -0.35, mat.r);

	vec3 alb;
	float rough = clamp(mat.g, 0.35, 1.0);
	float spec = 0.40;
	float metal = 0.02;

	if (is_sion > 0.5) {
		vec2 world_uv = (v_world_pos.xz + map_size * 0.5) / map_size;
		vec3 base_col = texture(base_surface_tex, world_uv).rgb;
		vec4 cls = texture(base_mask_tex, world_uv);
		alb = mix(base_col, delta_alb, delta_mask);

		float dist = length(CAMERA_POSITION_WORLD - v_world_pos);
		float micro_fade = 1.0 - smoothstep(50.0, 140.0, dist);
		float water_fade = 1.0 - smoothstep(120.0, 420.0, dist);
		float near_fade = clamp(1.0 - smoothstep(120.0, 360.0, dist), 0.10, 1.0);

		float water_w = smoothstep(0.28, 0.68, cls.a);
		float land_sum = max(0.001, cls.r + cls.g + cls.b);
		float w_rock = cls.r / land_sum;
		float w_grass = cls.g / land_sum;
		float w_asph = cls.b / land_sum;

		float macro_n = value_noise(v_world_pos.xz * 0.28);
		float macro = (macro_n - 0.5) * 0.12;
		float grit = (hash21(floor(v_world_pos.xz * 8.0)) - 0.5) * 0.065;
		alb = clamp(alb * (1.0 + macro * 1.4 + grit * 1.6 * near_fade), 0.0, 1.0) * (1.0 - 0.34 * scorch);

		// Analytical high-frequency PBR micro-normals & roughness per material class
		vec2 micro_grad = vec2(0.0);
		float rock_rgh = 0.84;
		float grass_rgh = 0.82;
		float asph_rgh = 0.72;
		vec3 detail_alb_tint = vec3(1.0);

		if (micro_fade > 0.01 && water_w < 0.98) {
			vec2 g_rock = vec2(0.0);
			vec2 g_grass = vec2(0.0);
			vec2 g_asph = vec2(0.0);

			if (w_rock > 0.02 || crater_w > 0.02) {
				vec3 nd_rock = value_noise_deriv(v_world_pos.xz * 3.8);
				float strata_phase = v_world_pos.y * 5.2 + macro_n * 4.0;
				float strata = 0.5 + 0.5 * sin(strata_phase);
				vec2 strata_grad = vec2(world_normal.x, world_normal.z) * cos(strata_phase) * 0.45;
				rock_rgh = mix(0.68, 0.93, clamp(nd_rock.x * 0.7 + strata * 0.3, 0.0, 1.0));
				g_rock = nd_rock.yz;
				micro_grad += (g_rock * 0.22 + strata_grad) * w_rock + g_rock * 0.30 * crater_w;
				detail_alb_tint *= mix(vec3(1.0), mix(vec3(0.78, 0.76, 0.72), vec3(1.20, 1.18, 1.12), strata * 0.55 + nd_rock.x * 0.45), w_rock * 0.85);
			}
			if (w_grass > 0.02) {
				vec3 nd_grass = value_noise_deriv(v_world_pos.xz * 6.5);
				grass_rgh = mix(0.72, 0.90, nd_grass.x);
				g_grass = nd_grass.yz;
				micro_grad += g_grass * 0.14 * w_grass;
				float vine_band = 0.5 + 0.5 * sin(v_world_pos.y * 2.8 + macro_n * 2.5);
				detail_alb_tint *= mix(vec3(1.0), mix(vec3(0.84, 0.88, 0.78), vec3(1.16, 1.14, 0.92), nd_grass.x * 0.65 + vine_band * 0.35), w_grass * 0.70);
			}
			if (w_asph > 0.02) {
				vec3 nd_asph = value_noise_deriv(v_world_pos.xz * 15.0);
				float damp_patch = smoothstep(0.58, 0.78, value_noise(v_world_pos.xz * 0.14));
				asph_rgh = mix(mix(0.66, 0.88, nd_asph.x), 0.52, damp_patch * 0.55);
				g_asph = nd_asph.yz;
				micro_grad += g_asph * 0.09 * w_asph;
				detail_alb_tint *= mix(vec3(1.0), mix(vec3(0.90), vec3(1.10), nd_asph.x), w_asph * 0.65);
			}
			micro_grad *= micro_fade * (1.0 - water_w);
			alb = clamp(alb * mix(vec3(1.0), detail_alb_tint, micro_fade), 0.0, 1.0);
		}

		float land_rgh = w_rock * rock_rgh + w_grass * grass_rgh + w_asph * asph_rgh;
		land_rgh = mix(land_rgh, rough, delta_mask);
		land_rgh = mix(land_rgh, 0.94, clamp(crater_w + scorch * 0.5, 0.0, 1.0));

		// Animated downstream SSR Rhone river water (NE -> SW along (-0.59, +0.81))
		if (water_w > 0.01) {
			// Flatten underlying 0.5m DEM bank slope creases on the water surface before adding wavelets
			world_normal = normalize(mix(world_normal, vec3(0.0, 1.0, 0.0), water_w * 0.96));
			vec2 flow_dir = normalize(vec2(-0.59, 0.81));
			vec2 p = v_world_pos.xz;
			// 4 non-axis-aligned cross-propagating wavelets (zero bilinear grid creases)
			vec2 d1 = normalize(flow_dir * 0.85 + vec2(0.52, 0.18));
			vec2 d2 = normalize(flow_dir * 0.80 - vec2(0.60, 0.22));
			vec2 d3 = normalize(vec2(-flow_dir.y, flow_dir.x) * 0.65 + flow_dir * 0.76);
			vec2 d4 = normalize(vec2(flow_dir.y, -flow_dir.x) * 0.58 + flow_dir * 0.81);
			float ph1 = dot(p, d1) * 1.45 - TIME * 1.65;
			float ph2 = dot(p, d2) * 2.15 - TIME * 2.10;
			float ph3 = dot(p, d3) * 3.40 - TIME * 2.55;
			float ph4 = dot(p, d4) * 5.20 - TIME * 3.10;
			vec2 ripple_grad = (
				d1 * cos(ph1) * 0.022 +
				d2 * cos(ph2) * 0.018 +
				d3 * cos(ph3) * 0.013 +
				d4 * cos(ph4) * 0.008
			) * water_w * water_fade;
			micro_grad += ripple_grad;

			float crest = 0.5 + 0.5 * (sin(ph1) * 0.55 + sin(ph2) * 0.45);
			vec3 deep_rhone = vec3(0.020, 0.060, 0.074) * mix(0.88, 1.14, crest);
			alb = mix(alb, deep_rhone, water_w * 0.92);
		}

		world_normal = normalize(vec3(world_normal.x - micro_grad.x, world_normal.y, world_normal.z - micro_grad.y));
		rough = mix(land_rgh, 0.06, water_w);
		spec = mix(0.40, 0.88, water_w);
		metal = mix(0.02, 0.04, water_w);
	} else {
		float grain = (hash21(floor(UV * 768.0)) - 0.5) * 0.045;
		alb = clamp(delta_alb * (1.0 + grain * 1.4), 0.0, 1.0) * (1.0 - 0.30 * scorch);
	}

	NORMAL = normalize((VIEW_MATRIX * vec4(world_normal, 0.0)).xyz);
	ALBEDO = alb;
	ROUGHNESS = rough;
	METALLIC = metal;
	SPECULAR = spec;
}
