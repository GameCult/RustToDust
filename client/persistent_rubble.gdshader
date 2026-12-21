shader_type spatial;
render_mode cull_back, depth_draw_opaque;

// Persistent secondary-fracture rubble slabs & scree mounds (Cut 68c).
// Samples BuildingPbrLibrary (6 slab/beam buckets) or TerrainPbrLibrary layer 2
// (02_scree_rubble mound bucket) in object-meter triplanar space with per-instance
// building palette tint & scorch via INSTANCE_CUSTOM.

uniform sampler2DArray pbr_albedo_tex : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray pbr_normal_tex : filter_linear_mipmap_anisotropic, repeat_enable;
uniform sampler2DArray pbr_ormh_tex : filter_linear_mipmap_anisotropic, repeat_enable;
uniform int pbr_layer = 4;
uniform float has_pbr_array = 0.0;
uniform float tex_scale = 2.6;
uniform float base_metallic = 0.0;
uniform float base_roughness = 0.88;
uniform float tint_strength = 0.58;
uniform bool is_mound = false;

varying vec3 v_local_pos;
varying vec3 v_local_normal;
varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec3 v_obj_scale;
varying vec4 v_custom;

float hash31_rubble(vec3 p) {
	p = fract(p * vec3(0.1031, 0.1030, 0.0973));
	p += dot(p, p.yxz + 33.33);
	return fract((p.x + p.y) * p.z);
}

float noise3d_rubble(vec3 p) {
	vec3 i = floor(p);
	vec3 f = fract(p);
	vec3 u = f * f * (3.0 - 2.0 * f);
	float n000 = hash31_rubble(i + vec3(0.0, 0.0, 0.0));
	float n100 = hash31_rubble(i + vec3(1.0, 0.0, 0.0));
	float n010 = hash31_rubble(i + vec3(0.0, 1.0, 0.0));
	float n110 = hash31_rubble(i + vec3(1.0, 1.0, 0.0));
	float n001 = hash31_rubble(i + vec3(0.0, 0.0, 1.0));
	float n101 = hash31_rubble(i + vec3(1.0, 0.0, 1.0));
	float n011 = hash31_rubble(i + vec3(0.0, 1.0, 1.0));
	float n111 = hash31_rubble(i + vec3(1.0, 1.0, 1.0));
	return mix(
		mix(mix(n000, n100, u.x), mix(n010, n110, u.x), u.y),
		mix(mix(n001, n101, u.x), mix(n011, n111, u.x), u.y),
		u.z
	);
}

void vertex() {
	v_local_pos = VERTEX;
	v_local_normal = normalize(NORMAL);
	vec3 obj_scale = vec3(
		max(0.05, length(MODEL_MATRIX[0].xyz)),
		max(0.05, length(MODEL_MATRIX[1].xyz)),
		max(0.05, length(MODEL_MATRIX[2].xyz))
	);
	v_obj_scale = obj_scale;
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	// Exact inverse-transpose world normal for non-uniformly scaled MultiMesh slabs
	vec3 inv_sq_n = NORMAL / (obj_scale * obj_scale);
	v_world_normal = normalize((MODEL_MATRIX * vec4(inv_sq_n, 0.0)).xyz);
	v_custom = INSTANCE_CUSTOM;
}

void fragment() {
	vec3 coord_m = is_mound ? v_world_pos : (v_local_pos * v_obj_scale);
	vec3 n_ref = normalize(is_mound ? v_world_normal : v_local_normal);
	vec3 blend = abs(n_ref);
	blend = pow(blend, vec3(4.0));
	blend /= max(1e-4, blend.x + blend.y + blend.z);

	float inv_sc = 1.0 / max(0.35, tex_scale);
	vec2 uv_x = coord_m.zy * inv_sc;
	vec2 uv_y = coord_m.xz * inv_sc;
	vec2 uv_z = coord_m.xy * inv_sc;

	vec3 pbr_alb = vec3(0.34, 0.32, 0.29);
	vec4 pbr_ormh = vec4(1.0, base_roughness, 0.35, 0.5);
	vec2 pbr_n_rg = vec2(0.5);

	if (has_pbr_array > 0.5) {
		float fl = float(pbr_layer);
		vec3 ax = texture(pbr_albedo_tex, vec3(uv_x, fl)).rgb;
		vec3 ay = texture(pbr_albedo_tex, vec3(uv_y, fl)).rgb;
		vec3 az = texture(pbr_albedo_tex, vec3(uv_z, fl)).rgb;
		pbr_alb = ax * blend.x + ay * blend.y + az * blend.z;

		vec4 ox = texture(pbr_ormh_tex, vec3(uv_x, fl));
		vec4 oy = texture(pbr_ormh_tex, vec3(uv_y, fl));
		vec4 oz = texture(pbr_ormh_tex, vec3(uv_z, fl));
		pbr_ormh = ox * blend.x + oy * blend.y + oz * blend.z;

		vec2 nx = texture(pbr_normal_tex, vec3(uv_x, fl)).xy;
		vec2 ny = texture(pbr_normal_tex, vec3(uv_y, fl)).xy;
		vec2 nz = texture(pbr_normal_tex, vec3(uv_z, fl)).xy;
		pbr_n_rg = nx * blend.x + ny * blend.y + nz * blend.z;
	}

	vec3 inst_tint = max(v_custom.rgb, vec3(0.06));
	float pbr_lum = max(0.05, dot(pbr_alb, vec3(0.299, 0.587, 0.114)));
	vec3 detail_mod = pbr_alb / pbr_lum;
	vec3 tinted = inst_tint * clamp(mix(vec3(1.0), detail_mod, 0.78), vec3(0.40), vec3(1.75));
	vec3 albedo = mix(pbr_alb, tinted, tint_strength);

	float macro = noise3d_rubble(coord_m * 0.85);
	float grit = noise3d_rubble(coord_m * 3.1);
	albedo *= mix(0.76, 1.18, macro * 0.65 + grit * 0.35);

	// Scorch & settled concrete dust on upward/impacted surfaces
	float scorch = clamp(v_custom.a, 0.0, 1.0);
	albedo *= mix(1.0, 0.56, scorch * (0.55 + 0.45 * macro));
	if (is_mound) {
		float dust_cap = smoothstep(0.25, 0.88, v_world_normal.y);
		vec3 dust_col = mix(inst_tint * 0.92, vec3(0.44, 0.41, 0.36), 0.45);
		albedo = mix(albedo, mix(albedo * 1.25, dust_col, 0.42), dust_cap * 0.55);
	}

	// Smooth, continuous tangent basis for normal-map perturbation (zero axis-flip discontinuities)
	vec3 wn = normalize(v_world_normal);
	vec2 n_xy = (pbr_n_rg * 2.0 - 1.0) * (is_mound ? 0.65 : 0.48);
	vec3 ref_axis = abs(wn.z) < 0.85 ? vec3(0.0, 0.0, 1.0) : vec3(1.0, 0.0, 0.0);
	vec3 t_u = normalize(cross(ref_axis, wn));
	vec3 t_v = cross(wn, t_u);
	vec3 perturbed_wn = normalize(wn + t_u * n_xy.x + t_v * n_xy.y);

	ALBEDO = albedo;
	METALLIC = base_metallic;
	ROUGHNESS = clamp(mix(base_roughness, pbr_ormh.g, 0.78), 0.25, 0.97);
	SPECULAR = clamp(pbr_ormh.b * 0.65, 0.08, 0.65);
	AO = clamp(pbr_ormh.r * (1.0 - scorch * 0.22), 0.24, 1.0);
	NORMAL = normalize((VIEW_MATRIX * vec4(perturbed_wn, 0.0)).xyz);
}
