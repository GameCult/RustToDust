shader_type spatial;
render_mode unshaded, cull_front, blend_mix, depth_draw_never, depth_test_disabled;

uniform sampler2D depth_tex : hint_depth_texture, filter_nearest;

varying flat vec4 v_color;
varying flat vec4 v_custom;
varying flat vec3 v_ro;
varying flat float v_radius;
varying flat float v_halfLen;
varying vec3 v_fragCap;

void vertex() {
	v_color = COLOR;
	v_custom = INSTANCE_CUSTOM;

	vec3 eX = normalize(MODEL_MATRIX[0].xyz);
	vec3 eY = normalize(MODEL_MATRIX[1].xyz);
	vec3 eZ = normalize(MODEL_MATRIX[2].xyz);
	v_radius = max(0.005, 0.5 * length(MODEL_MATRIX[0].xyz));
	v_halfLen = max(0.0, 0.5 * length(MODEL_MATRIX[2].xyz) - v_radius);

	vec3 mid = MODEL_MATRIX[3].xyz;
	mat3 invR = transpose(mat3(eX, eY, eZ));
	v_ro = invR * (CAMERA_POSITION_WORLD - mid);

	vec3 worldVert = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_fragCap = invR * (worldVert - mid);
}

bool hitSphere(vec3 oc, vec3 rd, float r2, out float t0, out float t1) {
	float b = dot(oc, rd);
	float c = dot(oc, oc) - r2;
	float disc = b * b - c;
	if (disc <= 0.0) {
		return false;
	}
	float sq = sqrt(disc);
	t0 = -b - sq;
	t1 = -b + sq;
	return true;
}

bool hitLocalCapsule(vec3 ro, vec3 rd, float h, float r, out float outEnter, out float outExit) {
	float r2 = r * r;
	if (h < 0.005) {
		return hitSphere(ro, rd, r2, outEnter, outExit);
	}

	outEnter = 1e9;
	outExit = -1e9;
	bool hit = false;

	float s0, s1;
	if (hitSphere(ro - vec3(0.0, 0.0, -h), rd, r2, s0, s1)) {
		outEnter = min(outEnter, s0);
		outExit = max(outExit, s1);
		hit = true;
	}
	if (hitSphere(ro - vec3(0.0, 0.0, h), rd, r2, s0, s1)) {
		outEnter = min(outEnter, s0);
		outExit = max(outExit, s1);
		hit = true;
	}

	// Infinite Z-axis cylinder x^2 + y^2 <= r^2 clipped to z in [-h, +h]
	float a = dot(rd.xy, rd.xy);
	float b = dot(ro.xy, rd.xy);
	float c = dot(ro.xy, ro.xy) - r2;
	float disc = b * b - a * c;
	if (disc >= 0.0 && a > 1e-6) {
		float sq = sqrt(disc);
		float ct0 = (-b - sq) / a;
		float ct1 = (-b + sq) / a;
		if (abs(rd.z) > 1e-6) {
			float tz0 = (-h - ro.z) / rd.z;
			float tz1 = (h - ro.z) / rd.z;
			ct0 = max(ct0, min(tz0, tz1));
			ct1 = min(ct1, max(tz0, tz1));
			if (ct1 > ct0) {
				outEnter = min(outEnter, ct0);
				outExit = max(outExit, ct1);
				hit = true;
			}
		} else if (abs(ro.z) <= h) {
			outEnter = min(outEnter, ct0);
			outExit = max(outExit, ct1);
			hit = true;
		}
	}

	return hit && (outExit > outEnter);
}

void fragment() {
	vec3 rd = normalize(v_fragCap - v_ro);

	float tEnter, tExit;
	if (!hitLocalCapsule(v_ro, rd, v_halfLen, v_radius, tEnter, tExit)) {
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
	float depthFade = clamp((tScene - tEnter) / max(0.06, v_radius * 0.45), 0.0, 1.0);

	// Closest approach between clamped ray segment [tEnter, tClipExit] and capsule axis z in [-h, +h]
	float xy2 = dot(rd.xy, rd.xy);
	float tCyl = xy2 > 1e-6 ? -dot(v_ro.xy, rd.xy) / xy2 : 0.5 * (tEnter + tClipExit);
	float tBest = clamp(tCyl, tEnter, tClipExit);
	float s = v_ro.z + tBest * rd.z;
	if (abs(s) > v_halfLen) {
		s = clamp(s, -v_halfLen, v_halfLen);
		tBest = clamp(-dot(v_ro - vec3(0.0, 0.0, s), rd), tEnter, tClipExit);
		s = clamp(v_ro.z + tBest * rd.z, -v_halfLen, v_halfLen);
	}

	vec3 pRay = v_ro + rd * tBest;
	float dMin = length(pRay - vec3(0.0, 0.0, s));
	float rFrac = clamp(dMin / v_radius, 0.0, 1.0);
	float chord = sqrt(max(0.0, 1.0 - rFrac * rFrac));

	float coreSharpness = max(1.0, v_custom.x);
	float coreFrac = mix(0.10, 0.18, clamp(v_custom.y, 0.0, 1.0));
	float core = pow(clamp(1.0 - smoothstep(0.0, coreFrac, rFrac), 0.0, 1.0), coreSharpness);
	float sheath = pow(chord, 3.4) * 0.36;

	// Basis.LookingAt puts -Z forward: start (tail) is at +v_halfLen, end (head) is at -v_halfLen
	float tailT = v_halfLen > 0.01 ? clamp(0.5 - 0.5 * (s / v_halfLen), 0.0, 1.0) : 1.0;
	float axial = mix(1.0, smoothstep(0.0, 0.75, tailT), v_custom.z * step(0.01, v_halfLen));
	float pulse = v_custom.w > 0.0 ? (0.88 + 0.12 * sin(s * 2.4 + TIME * v_custom.w)) : 1.0;

	vec3 hotCore = vec3(3.8, 3.8, 4.0);
	vec3 rgb = mix(max(v_color.rgb, vec3(0.0)), hotCore, core * 0.85) * (0.45 + 0.55 * chord) * pulse;
	float alpha = clamp(max(core, sheath) * axial * depthFade * v_color.a, 0.0, 1.0);
	if (alpha < 0.005) {
		discard;
	}

	ALBEDO = rgb;
	ALPHA = alpha;
}
