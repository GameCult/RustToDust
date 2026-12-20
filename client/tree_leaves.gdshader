shader_type spatial;
render_mode cull_disabled, depth_draw_opaque;

global uniform sampler3D rtd_flow_field;
global uniform vec3 rtd_flow_origin;
global uniform vec3 rtd_flow_inv_extent;

uniform vec4 leaf_tint_linear = vec4(1.0);
uniform sampler2D albedo_texture : source_color, filter_linear_mipmap, repeat_disable;
uniform float leaf_albedo_gain : hint_range(0.5, 2.0) = 1.0;
uniform float alpha_scissor_threshold : hint_range(0.0, 1.0) = 0.42;
uniform vec3 backlight = vec3(0.42, 0.48, 0.18);
uniform float backlight_strength : hint_range(0.0, 1.0) = 0.75;
uniform float ao_light_affect : hint_range(0.0, 1.0) = 0.38;
uniform vec3 inst_tint_cool = vec3(0.86, 0.96, 0.90);
uniform vec3 inst_tint_warm = vec3(1.12, 1.02, 0.76);
uniform vec3 ambient_wind_dir = vec3(0.85, 0.04, -0.52);
uniform float ambient_wind_speed = 1.6;
uniform float gust_scale = 0.045;

varying float v_norm_h;
varying flat float v_inst_phase;
varying float v_gust;
varying vec3 v_world_pos;

void vertex() {
	vec3 world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	float flex = COLOR.g;
	float limb_phase = COLOR.b;
	float norm_h = COLOR.a;
	float inst_phase = INSTANCE_CUSTOM.g;
	v_norm_h = norm_h;
	v_inst_phase = inst_phase;

	vec3 flow_uv = (world_pos - rtd_flow_origin) * rtd_flow_inv_extent;
	vec3 edge_fade = smoothstep(vec3(0.0), vec3(0.10), flow_uv) *
		smoothstep(vec3(1.0), vec3(0.90), flow_uv);
	float in_flow = edge_fade.x * edge_fade.y * edge_fade.z;

	vec4 flow_sample = vec4(0.0);
	if (in_flow > 0.001) {
		flow_sample = textureLod(rtd_flow_field, clamp(flow_uv, vec3(0.0), vec3(1.0)), 0.0);
	}

	float phase = (limb_phase + inst_phase) * 6.2831853 + dot(world_pos.xz, vec2(0.17, 0.23));
	float t = TIME * ambient_wind_speed;
	float macro_gust = 0.65 + 0.35 * sin(t * 0.7 + dot(world_pos.xz, vec2(gust_scale, gust_scale * 0.6)));
	float branch_osc = sin(t * 1.45 + phase) * 0.65 + sin(t * 3.1 + phase * 1.7) * 0.35;
	float flutter = sin(t * 6.8 + phase * 3.3 + (1.0 - UV.y) * 2.4) * (1.0 - UV.y) * 0.14;
	v_gust = (macro_gust - 0.65) * 1.6 + branch_osc * 0.45;
	v_world_pos = world_pos;

	vec3 wind_dir = normalize(ambient_wind_dir);
	vec3 ambient_disp = wind_dir * (macro_gust * 0.22 + branch_osc * 0.28) + vec3(-wind_dir.z, 0.15, wind_dir.x) * flutter;

	vec3 flow_vel = flow_sample.rgb;
	float shock_p = flow_sample.a;
	float flow_speed = length(flow_vel);
	vec3 flow_disp = flow_vel * (0.045 + shock_p * 0.14) +
		(flow_speed > 0.05 ? normalize(flow_vel) * (shock_p * 0.45 * sin(TIME * 14.0 + phase)) : vec3(0.0));

	vec3 total_world_disp = mix(ambient_disp, ambient_disp * 0.5 + flow_disp, in_flow) * flex * (0.35 + 0.65 * norm_h);
	// Convert world displacement into instance local space
	mat3 inv_model = transpose(mat3(MODEL_MATRIX));
	vec3 inv_scale = vec3(
		1.0 / max(0.01, length(MODEL_MATRIX[0].xyz)),
		1.0 / max(0.01, length(MODEL_MATRIX[1].xyz)),
		1.0 / max(0.01, length(MODEL_MATRIX[2].xyz))
	);
	VERTEX += (inv_model * total_world_disp) * (inv_scale * inv_scale);
}

void fragment() {
	vec2 tex_size = vec2(textureSize(albedo_texture, 0));
	vec2 texel = UV * tex_size;
	float mip = 0.5 * log2(max(dot(dFdx(texel), dFdx(texel)), dot(dFdy(texel), dFdy(texel))));
	vec4 tex = textureLod(albedo_texture, UV, clamp(mip, 0.0, log2(min(tex_size.x, tex_size.y)) - 3.0));

	float outer_crown = clamp(COLOR.r, 0.28, 1.0);
	float h = clamp(v_norm_h, 0.0, 1.0);
	float crown_ao = mix(0.62, 1.06, outer_crown * 0.65 + h * 0.35);
	// Per-species linear instance scatter (replaces universal olive tint across all 10 species)
	vec3 inst_var = mix(inst_tint_cool, inst_tint_warm, fract(v_inst_phase * 7.31));
	float dapple = 1.0 + v_gust * 0.07 * outer_crown;
	vec3 leaf_col = leaf_tint_linear.rgb * tex.rgb * leaf_albedo_gain * crown_ao * inst_var * dapple;
	ALBEDO = max(leaf_col, vec3(0.0));
	float cam_dist = length(INV_VIEW_MATRIX[3].xyz - v_world_pos);
	float mip_boost = 1.0 + smoothstep(10.0, 65.0, cam_dist) * 0.28;
	ALPHA = clamp(leaf_tint_linear.a * tex.a * mip_boost, 0.0, 1.0);
	ALPHA_SCISSOR_THRESHOLD = alpha_scissor_threshold;
	vec3 n = FRONT_FACING ? NORMAL : -NORMAL;
	NORMAL = normalize(n + vec3(v_gust * 0.06, 0.0, -v_gust * 0.04) * outer_crown);
	AO = mix(0.55, 1.0, outer_crown);
	AO_LIGHT_AFFECT = ao_light_affect;
	// Analytical wrap-transmission BACKLIGHT (evaluated in Forward+ light loop; zero screen-space SSS pass).
	BACKLIGHT = ALBEDO * backlight * (backlight_strength * 2.2) * mix(0.65, 1.35, outer_crown) * mix(0.70, 1.15, h);
	ROUGHNESS = mix(0.56, 0.76, 1.0 - outer_crown);
	SPECULAR = 0.24;
}
