shader_type spatial;
render_mode unshaded, cull_disabled, depth_draw_never, blend_add;

uniform sampler2D depth_tex : hint_depth_texture, filter_nearest;
uniform vec3 veil_tint : source_color = vec3(1.0, 0.42, 0.12);
uniform float veil_intensity = 0.38;
uniform float max_visible_dist = 1200.0;

varying vec3 v_world_pos;

float hash21(vec2 p) {
	p = fract(p * vec2(127.1, 311.7));
	p += dot(p, p + 34.23);
	return fract(p.x * p.y);
}

float noise2(vec2 p) {
	vec2 i = floor(p);
	vec2 f = fract(p);
	vec2 u = f * f * (3.0 - 2.0 * f);
	return mix(
		mix(hash21(i), hash21(i + vec2(1.0, 0.0)), u.x),
		mix(hash21(i + vec2(0.0, 1.0)), hash21(i + vec2(1.0, 1.0)), u.x),
		u.y
	);
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment() {
	float raw_depth = texture(depth_tex, SCREEN_UV).r;
	float scene_dist = 1e6;
	if (raw_depth > 0.0) {
		vec4 view_pos = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, raw_depth, 1.0);
		scene_dist = length(view_pos.xyz / view_pos.w);
	}
	float frag_dist = length(VERTEX);
	float depth_diff = scene_dist - frag_dist;
	if (depth_diff <= 0.0) {
		discard;
	}

	float ground_soft = smoothstep(0.0, 1.4, depth_diff);
	float vert_fade = pow(clamp(1.0 - UV.y, 0.0, 1.0), 2.4) * smoothstep(0.0, 0.04, UV.y);
	float cam_dist = length(v_world_pos - CAMERA_POSITION_WORLD);
	float dist_fade = 1.0 - smoothstep(max_visible_dist * 0.45, max_visible_dist, cam_dist);

	float n1 = noise2(vec2(UV.x * 24.0, UV.y * 4.5 - TIME * 0.65));
	float n2 = noise2(vec2(v_world_pos.x * 0.32 + v_world_pos.z * 0.32, UV.y * 7.0 - TIME * 1.15));
	float shimmer = 0.68 + 0.32 * sin(v_world_pos.x * 0.6 + v_world_pos.z * 0.6 + TIME * 1.4 + n1 * 3.2);
	float wisps = 0.55 + 0.45 * (n1 * 0.6 + n2 * 0.4);

	float alpha = clamp(ground_soft * vert_fade * dist_fade * shimmer * wisps, 0.0, 1.0);
	if (alpha < 0.004) {
		discard;
	}

	ALBEDO = veil_tint * (veil_intensity * (0.75 + 0.5 * wisps));
	ALPHA = alpha;
}
