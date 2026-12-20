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

	vec3 m0 = MODEL_MATRIX[0].xyz;
	vec3 m1 = MODEL_MATRIX[1].xyz;
	vec3 m2 = MODEL_MATRIX[2].xyz;
	float l0 = max(1e-5, length(m0));
	float l1 = max(1e-5, length(m1));
	float l2 = max(1e-5, length(m2));
	vec3 eX = m0 / l0;
	vec3 eY = m1 / l1;
	vec3 eZ = m2 / l2;
	v_radius = max(0.005, 0.5 * l0);
	v_halfLen = max(0.0, 0.5 * l2 - v_radius);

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
	vec3 rdRaw = v_fragCap - v_ro;
	float rdLen2 = dot(rdRaw, rdRaw);
	if (rdLen2 < 1e-8) {
		discard;
	}
	vec3 rd = rdRaw * inversesqrt(rdLen2);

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
		if (abs(viewPos.w) > 1e-5) {
			tScene = length(viewPos.xyz / viewPos.w);
		}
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
	vec3 radialVec = pRay - vec3(0.0, 0.0, s);
	float dMin = length(radialVec);
	float rFrac = clamp(dMin / v_radius, 0.0, 1.0);
	float chord = sqrt(max(0.0, 1.0 - rFrac * rFrac));

	// Basis.LookingAt puts -Z forward: start (tail) is at +v_halfLen, end (head) is at -v_halfLen
	float tailT = v_halfLen > 0.01 ? clamp(0.5 - 0.5 * (s / v_halfLen), 0.0, 1.0) : 1.0;

	float coreSharpness = max(1.0, v_custom.x);
	float coreFrac = mix(0.10, 0.18, clamp(v_custom.y, 0.0, 1.0));
	float tailFadeParam = clamp(v_custom.z, 0.0, 1.0);
	float modePulse = v_custom.w;

	float core = pow(clamp(1.0 - smoothstep(0.0, coreFrac, rFrac), 0.0, 1.0), coreSharpness);
	float sheath = pow(max(chord, 0.0), 3.2) * 0.38;
	float axial = mix(1.0, smoothstep(0.0, 0.72, tailT), tailFadeParam * step(0.01, v_halfLen));
	float pulse = 1.0;
	vec3 tint = max(v_color.rgb, vec3(0.0));
	vec3 hotCore = vec3(3.8, 3.8, 4.0);

	if (modePulse >= 100.0) {
		// Supersonic rocket exhaust plume with 5 standing Mach shock diamonds
		float machFreq = max(1.0, modePulse - 100.0);
		float phase = (1.0 - tailT) * 15.707963 - TIME * machFreq;
		float shockWave = abs(cos(phase * 0.5));
		float diamond = pow(max(shockWave, 0.0), 4.2) * smoothstep(0.02, 0.25, tailT);
		float plumeTaper = mix(0.32, 1.0, smoothstep(0.0, 0.65, tailT));
		float radialMask = 1.0 - smoothstep(0.0, plumeTaper, rFrac);
		float machCore = diamond * pow(max(1.0 - smoothstep(0.0, 0.42 * plumeTaper, rFrac), 0.0), 2.2);

		float flicker = 0.88 + 0.12 * sin(s * 6.5 + TIME * (machFreq * 2.1));
		core = max(core * smoothstep(0.30, 0.96, tailT), machCore * 1.45) * radialMask;
		sheath = sheath * radialMask * (0.65 + 0.95 * diamond);
		axial = smoothstep(0.0, 0.18, tailT);
		hotCore = mix(vec3(4.2, 3.4, 2.0), vec3(4.5, 4.6, 5.0), diamond * 0.65);
		tint = mix(tint, vec3(3.6, 1.5, 0.32), (1.0 - tailT) * 0.45);
		pulse = flicker;
	} else if (modePulse > 0.0) {
		// Sustained energy beam / GaussRail / PlasmaPpc with helical ionization shimmer
		float az = dot(radialVec.xy, radialVec.xy) > 1e-8 ? atan(radialVec.y, radialVec.x) : 0.0;
		float helix = 0.5 + 0.5 * sin(s * 3.8 + az * 2.0 - TIME * modePulse);
		float arc = pow(max(helix, 0.0), 3.0) * pow(max(chord, 0.0), 1.6);
		pulse = 0.86 + 0.14 * sin(s * 2.4 + TIME * modePulse);
		sheath = max(sheath, arc * 0.42);
	} else {
		// Traveling ballistic/tracer slug: incandescent white-hot nose tip tapering to vapor wake
		float headFlare = smoothstep(0.68, 1.0, tailT);
		float noseCore = pow(max(1.0 - smoothstep(0.0, mix(coreFrac, 0.48, headFlare), rFrac), 0.0), max(1.0, coreSharpness * 0.72));
		core = max(core * (0.45 + 0.55 * tailT), noseCore * (0.55 + 0.85 * headFlare));
		sheath *= mix(0.65, 1.35, headFlare);
		hotCore = mix(vec3(3.6, 3.2, 2.2), vec3(4.6, 4.4, 3.8), headFlare);
		pulse = 0.92 + 0.08 * sin(s * 4.2 + TIME * 28.0);
	}

	vec3 rgb = mix(tint, hotCore, clamp(core * 0.88, 0.0, 1.0)) * (0.45 + 0.55 * chord) * pulse;
	float alpha = clamp(max(core, sheath) * axial * depthFade * v_color.a, 0.0, 1.0);
	if (alpha < 0.005) {
		discard;
	}

	ALBEDO = rgb;
	ALPHA = alpha;
}
