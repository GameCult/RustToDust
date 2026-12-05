shader_type spatial;
render_mode unshaded, cull_disabled, blend_mix, depth_draw_never;

varying vec4 v_color;
varying vec2 v_uvCentered;
varying vec2 v_kite;
varying float v_ageNorm;
varying float v_type;

void vertex() {
	vec3 worldPos = MODEL_MATRIX[3].xyz;
	vec3 velWorld = MODEL_MATRIX[0].xyz;

	float widthM = max(0.015, INSTANCE_CUSTOM.x);
	float ageNorm = clamp(INSTANCE_CUSTOM.y / max(0.01, INSTANCE_CUSTOM.z), 0.0, 1.0);
	float pType = floor(INSTANCE_CUSTOM.w + 0.001);

	v_color = COLOR;
	v_ageNorm = ageNorm;
	v_type = pType;
	v_uvCentered = UV * 2.0 - vec2(1.0);

	// Kite-stretch trick: rotate quad coordinates 45 degrees so pointed ears align directly along velocity:
	// (-1,-1) -> u=-1,v=0 (tail tip); (+1,+1) -> u=+1,v=0 (nose tip); (+1,-1)/( -1,+1) -> v=±1 (side ears)
	float uKite = 0.5 * (v_uvCentered.x + v_uvCentered.y);
	float vKite = 0.5 * (v_uvCentered.x - v_uvCentered.y);
	v_kite = vec2(uKite, vKite);

	vec3 camRight = INV_VIEW_MATRIX[0].xyz;
	vec3 camUp = INV_VIEW_MATRIX[1].xyz;
	vec3 toCamVec = CAMERA_POSITION_WORLD - worldPos;
	float toCamLen2 = dot(toCamVec, toCamVec);
	vec3 toCam = toCamLen2 > 1e-6 ? toCamVec * inversesqrt(toCamLen2) : INV_VIEW_MATRIX[2].xyz;

	vec3 axisWorld;
	vec3 perpWorld;
	float halfWidth;
	float halfLen;

	if (pType > 2.5) {
		// Type 3: Stationary 4-point HDR muzzle starburst
		float pulse = sin(ageNorm * 3.14159265);
		float sz = widthM * (0.65 + 0.45 * pulse);
		vec3 displacedWorld = worldPos + camRight * (v_uvCentered.x * sz) + camUp * (v_uvCentered.y * sz);
		MODELVIEW_MATRIX = VIEW_MATRIX;
		VERTEX = displacedWorld;
	} else {
		float speed = length(velWorld);
		vec3 vProj = velWorld - toCam * dot(velWorld, toCam);
		float vProjLen2 = dot(vProj, vProj);
		axisWorld = vProjLen2 > 1e-4 ? vProj * inversesqrt(vProjLen2) : camRight;
		vec3 rawPerp = cross(toCam, axisWorld);
		float rawPerpLen2 = dot(rawPerp, rawPerp);
		perpWorld = rawPerpLen2 > 1e-6 ? rawPerp * inversesqrt(rawPerpLen2) : camUp;

		if (pType > 1.5) {
			// Type 2: Tiny flow-blown grit / dust mote
			float minGritPx = sqrt(toCamLen2) * 0.0011;
			halfWidth = max(clamp(widthM * (0.85 + 0.35 * ageNorm), 0.025, 0.07), minGritPx);
			halfLen = halfWidth + clamp(speed * 0.012, 0.01, 0.16);
		} else {
			// Type 0 (VelocitySpark) & Type 1 (BuoyantEmber): strictly tiny width + velocity-stretched kite ears
			float minSparkPx = sqrt(toCamLen2) * 0.0018;
			halfWidth = max(clamp(widthM * mix(1.0, 0.45, ageNorm), 0.015, 0.042), minSparkPx);
			halfLen = max(halfWidth * 2.4, clamp(halfWidth * 1.6 + speed * 0.028, 0.08, 0.48));
		}

		vec3 displacedWorld = worldPos + axisWorld * (uKite * halfLen) + perpWorld * (vKite * halfWidth);
		MODELVIEW_MATRIX = VIEW_MATRIX;
		VERTEX = displacedWorld;
	}
}

void fragment() {
	float fade = (1.0 - v_ageNorm * v_ageNorm) * clamp(v_color.a, 0.0, 1.0);
	if (fade < 0.01) {
		discard;
	}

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
		float alpha = clamp(mask * fade, 0.0, 1.0);
		if (alpha < 0.01) {
			discard;
		}
		ALBEDO = max(v_color.rgb, vec3(0.0)) * (1.0 + core * 0.9);
		ALPHA = alpha;
	} else if (v_type > 1.5) {
		// Tiny flow-entrained grit speck
		float r = length(v_kite);
		if (r > 0.92) {
			discard;
		}
		float alpha = smoothstep(0.92, 0.18, r) * fade * 0.78;
		if (alpha < 0.01) {
			discard;
		}
		ALBEDO = max(v_color.rgb, vec3(0.0));
		ALPHA = alpha;
	} else {
		// Kite-stretched HDR spark / ember: razor diamond falloff with hot core
		float rKite = length(vec2(v_kite.x, v_kite.y * 1.15));
		if (rKite > 1.0) {
			discard;
		}
		float core = pow(clamp(1.0 - rKite, 0.0, 1.0), 1.55);
		float hotCenter = smoothstep(0.45, 0.0, rKite);
		float alpha = clamp(core * fade, 0.0, 1.0);
		if (alpha < 0.01) {
			discard;
		}
		vec3 baseRgb = max(v_color.rgb, vec3(0.0));
		ALBEDO = mix(baseRgb, baseRgb * 1.65 + vec3(1.2), hotCenter * 0.45);
		ALPHA = alpha;
	}
}
