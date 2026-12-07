shader_type spatial;
render_mode unshaded, cull_disabled, depth_draw_never;

uniform sampler2D weather_roof_tex : filter_nearest, repeat_disable;
uniform vec4 weather_roof_bounds = vec4(-36.0, -36.0, 72.0, 0.01388889);
uniform float precip_rain_mix = 0.0;
uniform float precip_intensity = 0.0;
uniform vec3 precip_tint = vec3(0.78, 0.85, 0.94);

varying vec2 v_uvCentered;
varying vec3 v_worldPos;
varying float v_camFade;
varying float v_randSeed;

void vertex() {
	vec3 worldPos = MODEL_MATRIX[3].xyz;
	vec3 velWorld = MODEL_MATRIX[0].xyz;

	v_uvCentered = UV * 2.0 - vec2(1.0);
	v_randSeed = INSTANCE_CUSTOM.x;

	vec3 camRight = INV_VIEW_MATRIX[0].xyz;
	vec3 camUp = INV_VIEW_MATRIX[1].xyz;
	vec3 toCamVec = CAMERA_POSITION_WORLD - worldPos;
	float toCamLen2 = dot(toCamVec, toCamVec);
	float distToCam = sqrt(toCamLen2);

	v_camFade = smoothstep(0.9, 1.85, distToCam) * smoothstep(42.0, 18.0, distToCam);
	if (distToCam < 0.85) {
		MODELVIEW_MATRIX = VIEW_MATRIX;
		VERTEX = worldPos;
		v_worldPos = worldPos;
	} else {
		vec3 toCam = toCamLen2 > 1e-6 ? toCamVec * inversesqrt(toCamLen2) : INV_VIEW_MATRIX[2].xyz;
		float halfWidth;
		float halfLen;
		vec3 axisWorld;
		vec3 perpWorld;

		if (precip_rain_mix < 0.5) {
			vec3 vProj = velWorld - toCam * dot(velWorld, toCam);
			float vProjLen2 = dot(vProj, vProj);
			axisWorld = vProjLen2 > 1e-4 ? vProj * inversesqrt(vProjLen2) : vec3(0.0, -1.0, 0.0);
			vec3 rawPerp = cross(toCam, axisWorld);
			float rawPerpLen2 = dot(rawPerp, rawPerp);
			perpWorld = rawPerpLen2 > 1e-6 ? rawPerp * inversesqrt(rawPerpLen2) : camRight;

			halfWidth = max(0.018, distToCam * 0.0018);
			halfLen = mix(0.24, 0.40, v_randSeed);
		} else {
			axisWorld = camUp;
			perpWorld = camRight;
			float flakeR = mix(0.032, 0.056, v_randSeed);
			halfWidth = max(flakeR, distToCam * 0.0018);
			halfLen = halfWidth * 1.15;
		}

		vec3 displacedWorld = worldPos + axisWorld * (v_uvCentered.y * halfLen) + perpWorld * (v_uvCentered.x * halfWidth);
		v_worldPos = displacedWorld;
		MODELVIEW_MATRIX = VIEW_MATRIX;
		VERTEX = displacedWorld;
	}
}

void fragment() {
	if (v_camFade < 0.02 || precip_intensity < 0.02) {
		discard;
	}

	vec2 roofUv = (v_worldPos.xz - weather_roof_bounds.xy) * weather_roof_bounds.w;
	if (all(greaterThanEqual(roofUv, vec2(0.0))) && all(lessThanEqual(roofUv, vec2(1.0)))) {
		float roofY = textureLod(weather_roof_tex, roofUv, 0.0).r;
		if (v_worldPos.y < roofY - 0.15) {
			discard;
		}
	}

	float r2;
	if (precip_rain_mix < 0.5) {
		r2 = v_uvCentered.x * v_uvCentered.x * 1.6 + v_uvCentered.y * v_uvCentered.y * 0.85;
	} else {
		r2 = dot(v_uvCentered, v_uvCentered);
	}
	if (r2 >= 1.0) {
		discard;
	}

	float shapeAlpha = (1.0 - r2);
	shapeAlpha *= shapeAlpha;
	float baseAlpha = precip_rain_mix < 0.5 ? 0.52 : 0.72;
	float alpha = clamp(shapeAlpha * baseAlpha * v_camFade * clamp(precip_intensity * 1.25, 0.25, 1.0), 0.0, 0.85);
	if (alpha < 0.015) {
		discard;
	}

	ALBEDO = precip_tint;
	ALPHA = alpha;
}
