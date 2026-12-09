shader_type spatial;
render_mode cull_back, depth_draw_opaque;

// Imperial Broadcast Camera Drone Hull + Tally-LED + Orbital Reentry Plasma Shader (Cut 27b).
// Reads the same UV/UV2/COLOR vertex-material layout as mech_paint.gdshader so the identical
// procedural ArrayMesh also spawns directly into DebrisSystem -> MultiMeshPartPool when shot down.
//
// INSTANCE_CUSTOM:
//   .r = damageScorch      [0..1]
//   .g = tallyState        [0..1] (0.28 Patrol, 0.62 Tracking, 1.0 SwatAlert)
//   .b = reentryPlasmaHeat [0..1] (>0 during orbital reentry streak)
//   .a = perInstancePhase  [0..1]

global uniform vec4 rtd_lighting_env;

varying vec3 v_local_pos;
varying vec4 v_color;
varying vec4 v_mat_data;
varying flat vec4 v_custom;

void vertex() {
	v_local_pos = VERTEX;
	v_color = COLOR;
	v_mat_data = vec4(UV.x, UV.y, UV2.x, UV2.y);
	v_custom = INSTANCE_CUSTOM;
}

void fragment() {
	int band = int(floor((v_mat_data.w + 0.5) * 0.5));
	float rough = clamp(v_mat_data.w - float(band) * 2.0, 0.08, 0.95);
	vec3 base_col = clamp(v_mat_data.rgb, vec3(0.0), vec3(1.0));

	float metal = 0.48;
	if (band == 0) {
		metal = 0.14;
	} else if (band == 1) {
		metal = 0.62;
	} else if (band == 2) {
		metal = 0.88;
	} else if (band == 5) {
		metal = 0.12;
	}

	float cavity_ao = clamp(v_color.r, 0.25, 1.0);
	float edge_curv = clamp(v_color.g, 0.0, 1.0);
	float part_tag = v_color.b;

	float scorch = clamp(v_custom.r, 0.0, 1.0);
	float tally_state = clamp(v_custom.g, 0.0, 1.0);
	float plasma = clamp(v_custom.b, 0.0, 1.0);
	float phase = v_custom.a;

	float night_factor = clamp(rtd_lighting_env.x, 0.0, 1.0);

	// Dark Imperial anodized hull with crisp machined edge catch and combat scorch
	vec3 col = base_col * mix(0.68, 1.08, cavity_ao);
	col += vec3(0.06, 0.07, 0.08) * edge_curv * (1.0 - scorch * 0.7);
	col = mix(col, vec3(0.025, 0.022, 0.020), scorch * 0.75);
	rough = mix(rough, 0.90, scorch * 0.65);

	vec3 emit = vec3(0.0);

	// Emissive tally-LED pods (band == 5 && part_tag > 0.75)
	if (band == 5 && part_tag > 0.75) {
		float phase_rad = phase * 6.2831853;
		float freq = mix(3.8, 11.5, tally_state);
		float wave = 0.5 + 0.5 * sin(TIME * freq + phase_rad);
		float pulse = smoothstep(0.12, 0.92, wave);

		vec3 patrol_red = vec3(1.00, 0.10, 0.06);
		vec3 track_red = vec3(1.00, 0.16, 0.05);
		vec3 alert_amber = vec3(1.00, 0.58, 0.08);
		float alert_mix = smoothstep(0.75, 0.95, tally_state) * step(0.45, wave);
		vec3 led_col = mix(mix(patrol_red, track_red, smoothstep(0.25, 0.70, tally_state)), alert_amber, alert_mix);

		float night_boost = mix(2.8, 8.5, night_factor);
		float min_floor = mix(0.32, 0.62, tally_state);
		emit += led_col * night_boost * mix(min_floor, 1.35, pulse);
		col = mix(col, led_col, 0.65);
		rough = 0.18;
	} else if (band == 5 || (part_tag > 0.42 && part_tag < 0.72)) {
		// Forward optical gimbal lens / spotlight aperture
		vec3 lens_col = mix(vec3(0.70, 0.90, 1.00), vec3(1.00, 0.52, 0.22), smoothstep(0.75, 0.95, tally_state));
		float lens_energy = mix(0.45, 5.2, night_factor) * mix(0.75, 1.35, tally_state);
		emit += lens_col * lens_energy;
		col = mix(col, lens_col * 0.5, 0.45);
		rough = 0.10;
	}

	// Orbital Reentry incandescent atmospheric streak plasma glow
	if (plasma > 0.01) {
		float nose_t = clamp((v_local_pos.z + 0.75) / 1.5, 0.0, 1.0);
		float flicker = 0.88 + 0.12 * sin(TIME * 28.0 + phase * 19.0 + v_local_pos.z * 6.0);
		vec3 tail_col = vec3(1.00, 0.26, 0.04);
		vec3 nose_col = vec3(1.00, 0.92, 0.74);
		vec3 plasma_col = mix(tail_col, nose_col, nose_t * nose_t);
		float plasma_energy = mix(6.5, 18.0, nose_t) * plasma * flicker;
		emit += plasma_col * plasma_energy;
		col = mix(col, plasma_col, clamp(plasma * 0.85, 0.0, 1.0));
	}

	ALBEDO = col;
	METALLIC = metal;
	ROUGHNESS = rough;
	AO = cavity_ao;
	EMISSION = emit;
}
