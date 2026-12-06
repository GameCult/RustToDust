shader_type spatial;
render_mode cull_back, depth_draw_opaque;

global uniform sampler3D rtd_flow_field;
global uniform vec3 rtd_flow_origin;
global uniform vec3 rtd_flow_inv_extent;

uniform vec4 albedo : source_color = vec4(0.7, 0.62, 0.52, 1.0);
uniform sampler2D albedo_texture : source_color, filter_linear_mipmap, repeat_enable;
uniform float ao_light_affect : hint_range(0.0, 1.0) = 0.6;
uniform vec3 ambient_wind_dir = vec3(0.85, 0.04, -0.52);
uniform float ambient_wind_speed = 1.6;
uniform float gust_scale = 0.045;

varying flat float v_charred;

void vertex() {
	v_charred = INSTANCE_CUSTOM.r;
	vec3 world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	float flex = COLOR.g;
	float limb_phase = COLOR.b;
	float norm_h = COLOR.a;
	float inst_phase = INSTANCE_CUSTOM.g;

	if (flex > 0.001) {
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

		vec3 wind_dir = normalize(ambient_wind_dir);
		vec3 ambient_disp = wind_dir * (macro_gust * 0.20 + branch_osc * 0.24);
		vec3 flow_vel = flow_sample.rgb;
		float shock_p = flow_sample.a;
		vec3 flow_disp = flow_vel * (0.04 + shock_p * 0.12);

		vec3 total_world_disp = mix(ambient_disp, ambient_disp * 0.5 + flow_disp, in_flow) * flex * (0.25 + 0.75 * norm_h);
		mat3 inv_model = transpose(mat3(MODEL_MATRIX));
		vec3 inv_scale = vec3(
			1.0 / max(0.01, length(MODEL_MATRIX[0].xyz)),
			1.0 / max(0.01, length(MODEL_MATRIX[1].xyz)),
			1.0 / max(0.01, length(MODEL_MATRIX[2].xyz))
		);
		VERTEX += (inv_model * total_world_disp) * (inv_scale * inv_scale);
	}
}

void fragment() {
	vec3 tex = texture(albedo_texture, UV).rgb;
	float is_charred = v_charred;
	vec3 base_col = albedo.rgb * tex;
	vec3 char_col = vec3(0.07, 0.06, 0.055) + base_col * 0.14;
	ALBEDO = mix(base_col, char_col, clamp(is_charred, 0.0, 1.0));
	AO = clamp(COLOR.r, 0.15, 1.0);
	AO_LIGHT_AFFECT = ao_light_affect;
	ROUGHNESS = mix(0.92, 0.98, is_charred);
	SPECULAR = 0.12;
}
