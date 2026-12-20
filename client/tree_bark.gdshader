shader_type spatial;
render_mode cull_back, depth_draw_opaque;

global uniform sampler3D rtd_flow_field;
global uniform vec3 rtd_flow_origin;
global uniform vec3 rtd_flow_inv_extent;

uniform vec4 albedo : source_color = vec4(0.7, 0.62, 0.52, 1.0);
uniform sampler2D albedo_texture : source_color, filter_linear_mipmap, repeat_enable;
uniform sampler2D normal_texture : hint_normal, filter_linear_mipmap, repeat_enable;
uniform float normal_strength : hint_range(0.0, 2.0) = 1.05;
uniform int species_bark_mode = 0;
uniform float ao_light_affect : hint_range(0.0, 1.0) = 0.55;
uniform vec3 ambient_wind_dir = vec3(0.85, 0.04, -0.52);
uniform float ambient_wind_speed = 1.6;
uniform float gust_scale = 0.045;

varying flat float v_charred;
varying flat float v_inst_phase;
varying float v_norm_h;
varying vec3 v_local_pos;

float bark_hash21(vec2 p) {
	vec3 p3 = fract(vec3(p.xyx) * 0.1031);
	p3 += dot(p3, p3.yzx + 33.33);
	return fract((p3.x + p3.y) * p3.z);
}

float bark_noise(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	return mix(
		mix(bark_hash21(i), bark_hash21(i + vec2(1.0, 0.0)), u.x),
		mix(bark_hash21(i + vec2(0.0, 1.0)), bark_hash21(i + vec2(1.0, 1.0)), u.x),
		u.y
	);
}

void vertex() {
	v_charred = INSTANCE_CUSTOM.r;
	v_inst_phase = INSTANCE_CUSTOM.g;
	v_norm_h = COLOR.a;
	v_local_pos = VERTEX;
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
	vec3 nrm_sample = texture(normal_texture, UV).rgb;
	float furrow_h = smoothstep(0.04, 0.48, dot(tex, vec3(0.299, 0.587, 0.114)));
	float is_charred = clamp(v_charred, 0.0, 1.0);

	// Subtle per-instance warmth variation + species bark character
	float inst_v = fract(v_inst_phase * 5.17);
	vec3 base_col = albedo.rgb * tex * mix(vec3(0.92, 0.93, 0.95), vec3(1.08, 1.02, 0.95), inst_v);

	if (species_bark_mode == 1) {
		// Scots Pine (PinusSylvestris): muted grey-brown fissured lower bark -> softened Valais terracotta upper bark
		float upper_t = smoothstep(0.32, 0.68, v_norm_h);
		vec3 pine_lower = mix(base_col * vec3(0.55, 0.60, 0.68), vec3(0.085, 0.068, 0.056) * mix(0.75, 1.25, furrow_h), 0.55);
		vec3 pine_upper = vec3(0.15, 0.075, 0.044) * mix(0.78, 1.22, furrow_h);
		base_col = mix(pine_lower, pine_upper, upper_t * 0.58);
	} else if (species_bark_mode == 2) {
		// London Plane (Platanus): mottled exfoliating olive-grey / pale cream bark plates
		float mottle = bark_noise(UV * vec2(1.4, 0.9) + vec2(v_inst_phase * 11.0, 3.7));
		float plate_mask = smoothstep(0.42, 0.68, mottle) * smoothstep(0.06, 0.22, v_norm_h);
		vec3 pale_plate = vec3(0.28, 0.26, 0.20) * mix(0.82, 1.12, furrow_h);
		vec3 dark_scale = base_col * vec3(0.68, 0.72, 0.64);
		base_col = mix(dark_scale, pale_plate, plate_mask * 0.62);
	} else if (species_bark_mode == 3) {
		// Silver Birch (BetulaPendula): chalky white bark with dark horizontal lenticel bands & fissured collar
		float lower_fissure = 1.0 - smoothstep(0.05, 0.18, v_norm_h);
		float lenticel_n = bark_noise(vec2(UV.x * 1.8, UV.y * 16.0) + vec2(v_inst_phase * 7.0, 0.0));
		float lenticel = smoothstep(0.70, 0.86, lenticel_n);
		vec3 chalk = vec3(0.46, 0.44, 0.40) * mix(0.84, 1.08, furrow_h);
		vec3 birch_col = mix(chalk, vec3(0.065, 0.060, 0.055), lenticel * 0.72);
		base_col = mix(birch_col, base_col * 0.42, lower_fissure * 0.82);
	} else if (species_bark_mode == 4) {
		// Giant Sequoia: deep cinnamon-red fibrous ridges
		base_col *= mix(vec3(0.78, 0.56, 0.48), vec3(1.18, 0.88, 0.72), furrow_h);
	}

	// Grounded root-flare contact AO & subtle mossy soil collar (eliminates stick-on trunk base seam!)
	float root_ao = smoothstep(0.0, 0.085, clamp(v_norm_h, 0.0, 1.0));
	vec3 collar_col = base_col * vec3(0.46, 0.50, 0.40);
	base_col = mix(collar_col, base_col, root_ao);

	vec3 char_col = vec3(0.055, 0.048, 0.044) + base_col * 0.14;
	ALBEDO = mix(base_col, char_col, is_charred);
	NORMAL_MAP = nrm_sample.rgb;
	NORMAL_MAP_DEPTH = normal_strength * mix(1.0, 0.65, is_charred);
	AO = clamp(COLOR.r, 0.15, 1.0) * mix(0.48, 1.0, root_ao) * mix(0.76, 1.0, furrow_h);
	AO_LIGHT_AFFECT = ao_light_affect;
	ROUGHNESS = mix(clamp(0.74 + (1.0 - furrow_h) * 0.22, 0.70, 0.96), 0.98, is_charred);
	SPECULAR = 0.14;
}
