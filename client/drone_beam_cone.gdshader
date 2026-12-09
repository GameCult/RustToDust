shader_type spatial;
render_mode unshaded, cull_front, blend_add, depth_draw_never, depth_test_disabled;

// Imperial Camera Drone Volumetric Night/Storm Spotlight Cone Shader (Cut 27b).
// Shares analytic truncated-cone raymarch and atmospheric scatter math via beam_cone_common.gdshaderinc.
//
// INSTANCE_CUSTOM:
//   .r = intensity          [0.4..1.5]
//   .g = alertMix           [0.0 Patrol cyan-white, 0.4 Tracking crisp white, 1.0 SwatAlert crimson-amber]
//   .b = coneActivationMult [0..1]
//   .a = perInstancePhase   [0..1]

uniform sampler2D depth_tex : hint_depth_texture, filter_nearest;
global uniform vec4 rtd_lighting_env;

uniform float activation = 0.0;
uniform float cone_length = 34.0;
uniform float cone_r0 = 0.24;
uniform float cone_r1 = 5.4;
uniform float max_beam_dist = 320.0;

varying flat vec3 v_ro;
varying flat vec3 v_beam_world_dir;
varying flat vec3 v_origin_world;
varying flat mat3 v_rot_world;
varying flat vec4 v_custom;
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
	v_custom = INSTANCE_CUSTOM;

	vec3 worldVert = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_frag_local = invR * (worldVert - originW);
}

void fragment() {
	float eff_activation = activation * clamp(v_custom.b, 0.0, 1.5);
	if (eff_activation <= 0.01) {
		discard;
	}

	float camDist = length(CAMERA_POSITION_WORLD - v_origin_world);
	float distFade = 1.0 - smoothstep(max_beam_dist * 0.72, max_beam_dist, camDist);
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
		2.0, 0.0085, 0.45, 0.68, 16.0,
		v_origin_world, v_rot_world, TIME
	);

	vec3 rayWorld = normalize(v_rot_world * rd);
	float alert_mix = clamp(v_custom.g, 0.0, 1.0);
	float pulse = 1.0 + 0.14 * alert_mix * sin(TIME * 9.0 + v_custom.a * 6.2831853);
	float energy = beam_compute_scatter_energy(
		integral, rayWorld, v_beam_world_dir,
		camDist, tEnter, tScene,
		eff_activation, rtd_lighting_env, distFade,
		0.22 * max(0.1, v_custom.r) * pulse, 0.95, 0.55
	);
	if (energy < 0.002) {
		discard;
	}

	vec3 patrol_col = vec3(0.68, 0.88, 1.00);
	vec3 track_col = vec3(0.94, 0.97, 1.00);
	vec3 alert_col = vec3(1.00, 0.42, 0.16);
	vec3 beam_col = alert_mix < 0.5
		? mix(patrol_col, track_col, alert_mix * 2.0)
		: mix(track_col, alert_col, (alert_mix - 0.5) * 2.0);

	ALBEDO = beam_col * min(energy, 0.78);
	ALPHA = 1.0;
}
