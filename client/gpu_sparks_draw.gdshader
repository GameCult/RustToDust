shader_type spatial;
render_mode unshaded, cull_disabled, depth_draw_opaque;

varying vec4 v_color;
varying vec2 v_uvCentered;
varying vec2 v_kite;
varying float v_ageNorm;
varying float v_type;
varying float v_camFade;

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
		MODELVIEW_MATRIX = VIEW_MATRIX;
		VERTEX = worldPos;
	} else {
		vec3 toCam = toCamLen2 > 1e-6 ? toCamVec * inversesqrt(toCamLen2) : INV_VIEW_MATRIX[2].xyz;

		if (pType > 2.5) {
			// Type 3: Stationary 4-point HDR muzzle starburst
			float pulse = sin(ageNorm * 3.14159265);
			float sz = min(widthM * (0.65 + 0.45 * pulse), distToCam * 0.032);
			vec3 displacedWorld = worldPos + camRight * (v_uvCentered.x * sz) + camUp * (v_uvCentered.y * sz);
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
			float halfWidth;
			float halfLen;

			if (pType > 1.5) {
				// Type 2: Tiny flow-blown grit / dust mote
				float minGritPx = dist * 0.0010;
				halfWidth = max(clamp(widthM * (0.75 + 0.30 * ageNorm), 0.020, 0.055), minGritPx);
				halfLen = halfWidth + clamp(speed * 0.006, 0.01, 0.09);
			} else {
				// Type 0 (VelocitySpark) & Type 1 (BuoyantEmber): crisp short punchy streaks (halfLen capped 0.04..0.16m)
				float minSparkPx = dist * 0.0012;
				halfWidth = max(clamp(widthM * mix(0.82, 0.38, ageNorm), 0.012, 0.030), minSparkPx);
				float baseLen = clamp(halfWidth * 1.6 + speed * 0.008, 0.04, 0.16);
				halfLen = max(halfWidth * 1.8, min(0.16, max(baseLen, minSparkPx * 2.6)));
			}

			// Near-camera angular cap so sparks & dust motes at 1.8-2.5m never blow up into giant halftone spears
			float maxAngLen = dist * 0.022;
			halfLen = min(halfLen, maxAngLen);
			halfWidth = min(halfWidth, maxAngLen * 0.32);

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

	// Temporally animated Interleaved Gradient Noise for stochastic opaque TAA coverage (depth_draw_opaque)
	float frameIdx = mod(floor(TIME * 60.0), 64.0);
	float dither = fract(52.9829189 * fract(dot(FRAGCOORD.xy + 5.588238 * frameIdx, vec2(0.06711056, 0.00583715))));

	if (v_type > 2.5) {
		// 4-point HDR muzzle starburst
		float r = length(v_uvCentered);
		if (r > 1.0) {
			discard;
		}
		float cx = exp(-abs(v_uvCentered.y) * 9.5) * smoothstep(1.0, 0.05, abs(v_uvCentered.x));
		float cy = exp(-abs(v_uvCentered.x) * 9.5) * smoothstep(1.0, 0.05, abs(v_uvCentered.y));
		float core = smoothstep(0.55, 0.0, r);
		float mask = max(core, max(cx, cy) * 0.90);
		float coverage = clamp(mask * fade * 1.25, 0.0, 1.0);
		if (coverage <= dither) {
			discard;
		}
		ALBEDO = max(v_color.rgb, vec3(0.0)) * (1.0 + core * 0.95);
	} else if (v_type > 1.5) {
		// Flow-entrained grit / dust mote
		float r = length(v_kite);
		if (r > 0.92) {
			discard;
		}
		float coverage = smoothstep(0.92, 0.14, r) * fade * 0.85;
		if (coverage <= dither) {
			discard;
		}
		ALBEDO = max(v_color.rgb, vec3(0.0));
	} else {
		// Molten slag spark / ember: white-gold -> amber -> deep copper-orange cooling ramp
		float rKite = length(vec2(v_kite.x, v_kite.y * 1.15));
		if (rKite > 1.0) {
			discard;
		}
		float core = pow(clamp(1.0 - rKite, 0.0, 1.0), 1.45);
		float hotCenter = smoothstep(0.50, 0.0, rKite);
		float coverage = clamp(core * fade * 1.20, 0.0, 1.0);
		if (coverage <= dither) {
			discard;
		}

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
