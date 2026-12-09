shader_type spatial;
render_mode unshaded, cull_front, blend_add, depth_draw_never, depth_test_disabled;

uniform sampler2D depth_tex : hint_depth_texture, filter_nearest;

// Passed directly by FloodlightRenderer from AtmosphereSystem / WeatherState
// (x = nightFactor [0..1], y = skyBrightness/overcastDim [1.0 clear -> 0.34 dark overcast], z = fogMix [0..1], w = precipitation [0..1])
uniform vec4 lighting_env = vec4(0.0, 1.0, 0.0, 0.0);
uniform float activation = 0.0;
uniform float cone_length = 42.0;
uniform float cone_r0 = 0.85;
uniform float cone_r1 = 15.5;
uniform float max_beam_dist = 360.0;
uniform vec3 beam_color = vec3(0.82, 0.91, 1.00);

varying flat vec3 v_ro;
varying flat vec3 v_beam_world_dir;
varying flat vec3 v_origin_world;
varying flat mat3 v_rot_world;
varying vec3 v_frag_local;

#include "res://beam_cone_common.gdshaderinc"

void vertex() {
	vec3 eX = normalize(MODEL_MATRIX[0].xyz);
	vec3 eY = normalize(MODEL_MATRIX[1].xyz);
	vec3 eZ = normalize(MODEL_MATRIX[2].xyz);
	mat3 rotW = mat3(eX, eY, eZ);
	mat3 invR = transpose(rotW);

	vec3 originW = MODEL_MATRIX[3].xyz;
	v_rot_world = rotW;
	v_beam_world_dir = eZ;
	v_origin_world = originW;
	v_ro = invR * (CAMERA_POSITION_WORLD - originW);

	vec3 worldVert = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_frag_local = invR * (worldVert - originW);
}

void fragment() {
	if (activation <= 0.01) {
		discard;
	}

	float camDist = length(CAMERA_POSITION_WORLD - v_origin_world);
	float distFade = 1.0 - smoothstep(max_beam_dist * 0.78, max_beam_dist, camDist);
	if (distFade <= 0.004) {
		discard;
	}

	vec3 rd = normalize(v_frag_local - v_ro);
	float tEnter, tExit;
	if (!beam_hit_truncated_cone(v_ro, rd, cone_length, cone_r0, cone_r1, tEnter, tExit)) {
		discard;
	}

	tEnter = max(0.0, tEnter);
	if (tExit <= tEnter) {
		discard;
	}

	float rawDepth = texture(depth_tex, SCREEN_UV).r;
	float tScene = 1e6;
	if (rawDepth > 0.0) {
		vec4 viewPos = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, rawDepth, 1.0);
		tScene = length(viewPos.xyz / viewPos.w);
	}

	float tClipExit = min(tExit, tScene);
	if (tClipExit <= tEnter) {
		discard;
	}

	float integral = beam_simpson_integral(
		v_ro, rd, tEnter, tClipExit,
		cone_length, cone_r0, cone_r1,
		2.2, 0.0065, 0.9, 0.72, 26.0,
		v_origin_world, v_rot_world, TIME
	);

	vec3 rayWorld = normalize(v_rot_world * rd);
	float energy = beam_compute_scatter_energy(
		integral, rayWorld, v_beam_world_dir,
		camDist, tEnter, tScene,
		activation, lighting_env, distFade,
		0.145, 1.35, 0.35
	);
	if (energy < 0.002) {
		discard;
	}

	ALBEDO = beam_color * min(energy, 1.85);
	ALPHA = 1.0;
}
