shader_type spatial;
render_mode unshaded, blend_mix, depth_draw_never, cull_disabled;

varying vec4 v_color;
varying vec2 v_uvCentered;
varying vec2 v_kite;
varying float v_ageNorm;
varying float v_type;
varying float v_camFade;
varying float v_pxCov;
varying float v_seed;

void vertex() {
	vec3 worldPos = MODEL_MATRIX[3].xyz;
	vec3 velWorld = MODEL_MATRIX[0].xyz;

	float widthM = max(0.012, INSTANCE_CUSTOM.x);
	float ageNorm = clamp(INSTANCE_CUSTOM.y / max(0.01, INSTANCE_CUSTOM.z), 0.0, 1.0);
	float pType = floor(INSTANCE_CUSTOM.w + 0.001);

	v_color = COLOR;
	v_ageNorm = ageNorm;
	v_type = pType;
	v_uvCentered = UV * 2.0 - vec2(1.0);
	v_seed = 0.0;

	// Kite-stretch trick: rotate quad coordinates 45 degrees so pointed ears align directly along velocity:
	// (-1,-1) -> u=-1,v=0 (tail tip); (+1,+1) -> u=+1,v=0 (nose tip); (+1,-1)/(-1,+1) -> v=±1 (side ears)
	float uKite = 0.5 * (v_uvCentered.x + v_uvCentered.y);
	float vKite = 0.5 * (v_uvCentered.x - v_uvCentered.y);
	v_kite = vec2(uKite, vKite);

	vec3 camRight = INV_VIEW_MATRIX[0].xyz;
	vec3 camUp = INV_VIEW_MATRIX[1].xyz;
	vec3 toCamVec = CAMERA_POSITION_WORLD - worldPos;
	float toCamLen2 = dot(toCamVec, toCamVec);
	float distToCam = sqrt(toCamLen2);
	v_camFade = smoothstep(1.2, 2.8, distToCam);
	if (distToCam < 1.2) {
		v_pxCov = 0.0;
		MODELVIEW_MATRIX = VIEW_MATRIX;
		VERTEX = worldPos;
	} else {
		vec3 toCam = toCamLen2 > 1e-6 ? toCamVec * inversesqrt(toCamLen2) : INV_VIEW_MATRIX[2].xyz;

		if (abs(pType - 3.0) < 0.5) {
			// Type 3: Stationary 4-point HDR muzzle starburst
			v_pxCov = 1.0;
			float pulse = sin(ageNorm * 3.14159265);
			float sz = min(widthM * (0.65 + 0.45 * pulse), distToCam * 0.032);
			vec3 displacedWorld = worldPos + camRight * (v_uvCentered.x * sz) + camUp * (v_uvCentered.y * sz);
			MODELVIEW_MATRIX = VIEW_MATRIX;
			VERTEX = displacedWorld;
		} else if (pType > 3.5) {
			// Type 4: Tumbling flaky ash wafer (spin + foreshortened flip)
			float tumbleAngle = MODEL_MATRIX[1].x;
			float flakeSeed = clamp(MODEL_MATRIX[1].z, 0.0, 1.0);
			v_seed = flakeSeed;

			float ca = cos(tumbleAngle);
			float sa = sin(tumbleAngle);
			vec3 rotRight = camRight * ca + camUp * sa;
			vec3 rotUp = -camRight * sa + camUp * ca;
			float flipScale = 0.22 + 0.78 * abs(sin(tumbleAngle * 1.37 + flakeSeed * 6.2831853));

			float minAshPx = distToCam * 0.0011;
			float physSz = clamp(widthM * mix(0.80, 1.20, flakeSeed), 0.025, 0.14);
			float sz = min(max(physSz, minAshPx), distToCam * 0.018);
			v_pxCov = clamp(physSz / max(sz, 1e-4), 0.25, 1.0);

			float aspectY = mix(0.55, 0.92, flakeSeed) * flipScale;
			vec3 displacedWorld = worldPos + rotRight * (v_uvCentered.x * sz) + rotUp * (v_uvCentered.y * sz * aspectY);
			MODELVIEW_MATRIX = VIEW_MATRIX;
			VERTEX = displacedWorld;
		} else {
			float speed = length(velWorld);
			vec3 vProj = velWorld - toCam * dot(velWorld, toCam);
			float vProjLen2 = dot(vProj, vProj);
			vec3 axisWorld = vProjLen2 > 1e-4 ? vProj * inversesqrt(vProjLen2) : camRight;
			vec3 rawPerp = cross(toCam, axisWorld);
			float rawPerpLen2 = dot(rawPerp, rawPerp);
			vec3 perpWorld = rawPerpLen2 > 1e-6 ? rawPerp * inversesqrt(rawPerpLen2) : camUp;

			float dist = distToCam;
			float physHalfW;
			float halfWidth;
			float halfLen;

			if (pType > 1.5) {
				// Type 2: Tiny flow-blown grit / dust mote
				float minGritPx = dist * 0.0010;
				physHalfW = clamp(widthM * (0.75 + 0.30 * ageNorm), 0.020, 0.055);
				halfWidth = max(physHalfW, minGritPx);
				halfLen = halfWidth + clamp(speed * 0.006, 0.01, 0.09);
			} else if (pType > 0.5) {
				// Type 1: BuoyantEmber (warmer, rounder glowing motes)
				float minEmberPx = dist * 0.0012;
				physHalfW = clamp(widthM * mix(0.84, 0.42, ageNorm), 0.014, 0.034);
				halfWidth = max(physHalfW, minEmberPx);
				float baseLen = clamp(halfWidth * 1.6 + speed * 0.014, 0.035, 0.28);
				halfLen = max(halfWidth * 1.4, max(baseLen, minEmberPx * 2.2));
			} else {
				// Type 0: VelocitySpark — lifted velocity-scaled slow-mo streaks (up to 0.58m halfLen at distance)
				float minSparkPx = dist * 0.0012;
				physHalfW = clamp(widthM * mix(0.82, 0.36, ageNorm), 0.011, 0.028);
				halfWidth = max(physHalfW, minSparkPx);
				float ageStretch = mix(1.0, 0.60, ageNorm);
				float baseLen = clamp((halfWidth * 1.8 + speed * 0.022) * ageStretch, 0.045, 0.58);
				halfLen = max(halfWidth * 1.8, min(0.58, max(baseLen, minSparkPx * 2.8)));
			}

			// Near-camera angular cap so sparks & dust motes at 1.8-2.5m never blow up into giant halftone spears
			float maxAngLen = dist * 0.035;
			halfLen = min(halfLen, maxAngLen);
			halfWidth = min(halfWidth, maxAngLen * 0.28);
			v_pxCov = clamp(physHalfW / max(halfWidth, 1e-4), 0.22, 1.0);

			vec3 displacedWorld = worldPos + axisWorld * (uKite * halfLen) + perpWorld * (vKite * halfWidth);
			MODELVIEW_MATRIX = VIEW_MATRIX;
			VERTEX = displacedWorld;
		}
	}
}

void fragment() {
	if (v_camFade < 0.02) {
		discard;
	}
	float fade = (1.0 - v_ageNorm * v_ageNorm) * clamp(v_color.a, 0.0, 1.0) * v_camFade;
	if (fade < 0.02) {
		discard;
	}

	if (abs(v_type - 3.0) < 0.5) {
		// 4-point HDR muzzle starburst
		float r = length(v_uvCentered);
		if (r > 1.0) {
			discard;
		}
		float cx = exp(-abs(v_uvCentered.y) * 9.5) * smoothstep(1.0, 0.05, abs(v_uvCentered.x));
		float cy = exp(-abs(v_uvCentered.x) * 9.5) * smoothstep(1.0, 0.05, abs(v_uvCentered.y));
		float core = smoothstep(0.55, 0.0, r);
		float mask = max(core, max(cx, cy) * 0.90);
		float alpha = clamp(mask * fade * 1.15 * v_pxCov, 0.0, 1.0);
		if (alpha < 0.01) {
			discard;
		}
		ALPHA = alpha;
		ALBEDO = max(v_color.rgb, vec3(0.0)) * (1.0 + core * 0.95);
	} else if (v_type > 3.5) {
		// Irregular burnt-charcoal / pale-grey ash flake wafer
		float ang = dot(v_uvCentered, v_uvCentered) > 1e-8 ? atan(v_uvCentered.y, v_uvCentered.x) : 0.0;
		float edgeJagged = 0.72 + 0.16 * sin(ang * 3.0 + v_seed * 12.0) + 0.10 * sin(ang * 5.0 - v_seed * 19.0);
		float r = length(v_uvCentered);
		if (r > edgeJagged) {
			discard;
		}
		float birthFade = smoothstep(0.0, 0.06, v_ageNorm);
		float tailFade = smoothstep(1.0, 0.58, v_ageNorm);
		float mask = smoothstep(edgeJagged, max(0.0, edgeJagged - 0.22), r);
		float alpha = clamp(mask * birthFade * tailFade * clamp(v_color.a, 0.0, 1.0) * v_camFade * v_pxCov, 0.0, 1.0);
		if (alpha < 0.01) {
			discard;
		}
		ALPHA = alpha;
		vec3 ashRgb = max(v_color.rgb, vec3(0.0));
		// Subtle dying orange rim on freshly torn ash flecks cooling quickly into matte charcoal
		float rimHot = smoothstep(edgeJagged - 0.28, edgeJagged, r) * smoothstep(0.28, 0.0, v_ageNorm) * step(0.80, v_seed);
		ALBEDO = ashRgb + vec3(2.2, 0.55, 0.08) * rimHot;
	} else if (v_type > 1.5) {
		// Flow-entrained grit / dust mote
		float r = length(v_kite);
		if (r > 0.92) {
			discard;
		}
		float alpha = clamp(smoothstep(0.92, 0.14, r) * fade * 0.85 * v_pxCov, 0.0, 1.0);
		if (alpha < 0.01) {
			discard;
		}
		ALPHA = alpha;
		ALBEDO = max(v_color.rgb, vec3(0.0));
	} else {
		// Molten slag spark / ember: white-gold -> amber -> deep copper-orange cooling ramp
		float rKite = length(vec2(v_kite.x, v_kite.y * 1.15));
		if (rKite > 1.0) {
			discard;
		}
		float core = pow(max(1.0 - rKite, 0.0), 1.45);
		float hotCenter = smoothstep(0.50, 0.0, rKite);
		float alpha = clamp(core * fade * 1.15 * v_pxCov, 0.0, 1.0);
		if (alpha < 0.01) {
			discard;
		}
		ALPHA = alpha;

		vec3 whiteGold = vec3(6.2, 4.2, 1.65);
		vec3 moltenAmber = vec3(4.3, 1.85, 0.30);
		vec3 copperEmber = vec3(1.85, 0.42, 0.05);
		vec3 ramp = v_ageNorm < 0.38
			? mix(whiteGold, moltenAmber, v_ageNorm / 0.38)
			: mix(moltenAmber, copperEmber, clamp((v_ageNorm - 0.38) / 0.62, 0.0, 1.0));

		// Subtle caller tint (20%) so plasma/thermal slag still reads predominantly as molten fire
		vec3 tintRgb = max(v_color.rgb, vec3(0.0));
		vec3 moltenRgb = mix(ramp, tintRgb, 0.20);
		ALBEDO = mix(moltenRgb, whiteGold * 1.15, hotCenter * (1.0 - 0.55 * v_ageNorm));
	}
}
