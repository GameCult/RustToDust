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

float hash21(vec2 p) {
	vec3 p3 = fract(vec3(p.xyx) * 0.1031);
	p3 += dot(p3, p3.yzx + 33.33);
	return fract((p3.x + p3.y) * p3.z);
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

float hg_phase(float cos_theta, float g) {
	float g2 = g * g;
	float denom = max(0.08, 1.0 + g2 - 2.0 * g * cos_theta);
	return (1.0 - g2) / (4.0 * 3.14159265 * pow(denom, 1.5));
}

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

bool hitTruncatedCone(vec3 ro, vec3 rd, float L, float r0, float r1, out float outEnter, out float outExit) {
	float k = (r1 - r0) / max(0.01, L);
	float k2 = k * k;
	float r_at_ro = r0 + k * ro.z;

	float a = dot(rd.xy, rd.xy) - k2 * rd.z * rd.z;
	float b = dot(ro.xy, rd.xy) - k * r_at_ro * rd.z;
	float c = dot(ro.xy, ro.xy) - r_at_ro * r_at_ro;

	float tMin = 1e9;
	float tMax = -1e9;
	bool hit = false;

	if (abs(a) > 1e-6) {
		float disc = b * b - a * c;
		if (disc >= 0.0) {
			float sq = sqrt(disc);
			float t0 = (-b - sq) / a;
			float t1 = (-b + sq) / a;
			float z0 = ro.z + t0 * rd.z;
			if (z0 >= 0.0 && z0 <= L) {
				tMin = min(tMin, t0);
				tMax = max(tMax, t0);
				hit = true;
			}
			float z1 = ro.z + t1 * rd.z;
			if (z1 >= 0.0 && z1 <= L) {
				tMin = min(tMin, t1);
				tMax = max(tMax, t1);
				hit = true;
			}
		}
	} else if (abs(b) > 1e-6) {
		float t0 = -0.5 * c / b;
		float z0 = ro.z + t0 * rd.z;
		if (z0 >= 0.0 && z0 <= L) {
			tMin = min(tMin, t0);
			tMax = max(tMax, t0);
			hit = true;
		}
	}

	// End cap planes z = 0 (r0) and z = L (r1)
	if (abs(rd.z) > 1e-6) {
		float tz0 = -ro.z / rd.z;
		vec2 p0 = ro.xy + rd.xy * tz0;
		if (dot(p0, p0) <= r0 * r0) {
			tMin = min(tMin, tz0);
			tMax = max(tMax, tz0);
			hit = true;
		}
		float tz1 = (L - ro.z) / rd.z;
		vec2 p1 = ro.xy + rd.xy * tz1;
		if (dot(p1, p1) <= r1 * r1) {
			tMin = min(tMin, tz1);
			tMax = max(tMax, tz1);
			hit = true;
		}
	}

	outEnter = tMin;
	outExit = tMax;
	return hit && (outExit > outEnter);
}

float evalConeSample(vec3 p_local, float k) {
	float z_m = clamp(p_local.z, 0.0, cone_length);
	float r_here = cone_r0 + k * z_m;
	float r_norm = length(p_local.xy) / max(0.01, r_here);
	float radial = pow(clamp(1.0 - r_norm * r_norm, 0.0, 1.0), 2.2);
	float axial = 1.0 / (1.0 + 0.0065 * z_m * z_m);
	float tip_ramp = smoothstep(0.0, 0.9, z_m);
	float end_fade = smoothstep(cone_length, cone_length * 0.72, z_m);

	vec3 wp = v_origin_world + v_rot_world * p_local;
	float mist = value_noise(wp.xz * 0.12 + vec2(TIME * 0.16, wp.y * 0.08));
	float mist_mod = mix(0.84, 1.16, mist);
	return radial * axial * tip_ramp * end_fade * mist_mod;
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
	if (!hitTruncatedCone(v_ro, rd, cone_length, cone_r0, cone_r1, tEnter, tExit)) {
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

	float pathLen = tClipExit - tEnter;
	float k = (cone_r1 - cone_r0) / max(0.01, cone_length);

	// 3-point Simpson optical integral along [tEnter, tClipExit]
	float s0 = tEnter + 0.12 * pathLen;
	float s1 = 0.5 * (tEnter + tClipExit);
	float s2 = tClipExit - 0.12 * pathLen;
	float d0 = evalConeSample(v_ro + rd * s0, k);
	float d1 = evalConeSample(v_ro + rd * s1, k);
	float d2 = evalConeSample(v_ro + rd * s2, k);
	float integral = ((d0 + 4.0 * d1 + d2) / 6.0) * min(pathLen, 26.0);

	// Forward Mie scattering phase (g = 0.56) + atmospheric fog/precipitation density
	vec3 rayWorld = normalize(v_rot_world * rd);
	float phase = clamp(hg_phase(dot(rayWorld, v_beam_world_dir), 0.56), 0.10, 1.35);
	float night_factor = clamp(lighting_env.x, 0.0, 1.0);
	float fog_mix = clamp(lighting_env.z, 0.0, 1.0);
	float precip = clamp(lighting_env.w, 0.0, 1.0);

	// Extinguish distant cone scatter through intervening valley fog (Beer-Lambert).
	float cam_sigma = 0.0006 + 0.0085 * fog_mix + 0.0022 * precip;
	float cam_fog_transmittance = exp(-camDist * cam_sigma);

	// Dim beams against bright daylight sky/fog so twilight/storm transitions never clip solid white.
	float night_contrast = mix(0.18, 1.0, smoothstep(0.0, 0.75, night_factor));
	float scatter_boost = mix(1.0, 1.45, night_factor);
	float scatter_density = mix(0.16, 0.34 * scatter_boost, clamp(fog_mix * 0.75 + precip * 0.6, 0.0, 1.0)) * activation;

	float softDepth = clamp((tScene - tEnter) / 1.35, 0.0, 1.0);
	float energy = integral * scatter_density * (0.45 + 0.85 * phase) * 0.145 * distFade * softDepth * cam_fog_transmittance * night_contrast;
	energy = energy / (1.0 + 0.35 * energy); // soft rolloff prevents solid white AgX clip
	if (energy < 0.002) {
		discard;
	}

	ALBEDO = beam_color * min(energy, 1.85);
	ALPHA = 1.0;
}
