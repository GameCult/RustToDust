shader_type spatial;
render_mode unshaded, blend_add, depth_draw_never, cull_disabled;

varying vec4 v_color;
varying vec2 v_uvCentered;
varying float v_ageNorm;
varying float v_type;
varying float v_seed;
varying float v_sizeRand;
varying float v_temp;
varying float v_stretchRatio;
varying float v_camFade;

void vertex() {
	vec3 worldPos = MODEL_MATRIX[3].xyz;
	vec3 velWorld = MODEL_MATRIX[0].xyz;

	float baseSizeM = max(0.08, INSTANCE_CUSTOM.x);
	float age = INSTANCE_CUSTOM.y;
	float maxLife = max(0.02, INSTANCE_CUSTOM.z);
	float ageNorm = clamp(age / maxLife, 0.0, 1.0);
	float pType = floor(INSTANCE_CUSTOM.w + 0.001);

	float seed01 = clamp(MODEL_MATRIX[1].x, 0.0, 1.0);
	float sizeRand = clamp(MODEL_MATRIX[1].z, 0.0, 1.0);

	v_color = COLOR;
	v_temp = clamp(COLOR.a, 0.0, 1.0);
	v_ageNorm = ageNorm;
	v_type = pType;
	v_seed = seed01;
	v_sizeRand = sizeRand;
	v_uvCentered = UV * 2.0 - vec2(1.0);

	vec3 camRight = INV_VIEW_MATRIX[0].xyz;
	vec3 camUp = INV_VIEW_MATRIX[1].xyz;
	vec3 toCamVec = CAMERA_POSITION_WORLD - worldPos;
	float toCamLen2 = dot(toCamVec, toCamVec);
	float distToCam = sqrt(max(toCamLen2, 1e-6));

	v_camFade = smoothstep(2.5, 8.0, distToCam);
	if (distToCam < 2.5) {
		v_stretchRatio = 1.0;
		MODELVIEW_MATRIX = VIEW_MATRIX;
		VERTEX = worldPos;
	} else {
		vec3 toCam = toCamVec / distToCam;

		if (pType > 5.5) {
			// Type 6: BurstFlashHalo — soft spherical sky-flash at shell break
			float expand = mix(0.45, 1.35, smoothstep(0.0, 0.45, ageNorm));
			float sz = min(baseSizeM * expand, distToCam * 0.28);
			v_stretchRatio = 1.0;
			vec3 displaced = worldPos + camRight * (v_uvCentered.x * sz) + camUp * (v_uvCentered.y * sz);
			MODELVIEW_MATRIX = VIEW_MATRIX;
			VERTEX = displaced;
		} else {
			// Cubic star-size distribution: (1 - ageNorm)^3 burn-down + cubic birth radius distribution r^3
			float lifeLeft = max(0.0, 1.0 - ageNorm);
			float ageCubic = 0.22 + 0.78 * (lifeLeft * lifeLeft * lifeLeft);
			float birthCubic = 0.62 + 0.75 * (sizeRand * sizeRand * sizeRand);
			float physRadius = baseSizeM * ageCubic * birthCubic;

			// Distance-adaptive angular floor so stars over Valere & Tourbillon (600-900m away)
			// sparkle crisply as distinct jewel points without merging into a solid core or aliasing to TAA
			float floorScale = (abs(pType - 1.0) < 0.5) ? 0.0023 : 0.0030;
			float angularFloor = distToCam * floorScale * (0.42 + 0.58 * lifeLeft);
			float halfWidth = max(physRadius, angularFloor);

			// Near-camera angular cap for freecam inside bursts
			float maxAngW = distToCam * 0.038;
			halfWidth = min(halfWidth, maxAngW);

			// Project world velocity onto camera plane for blazing comet/willow/star streaks
			vec3 vProj = velWorld - toCam * dot(velWorld, toCam);
			float vProjLen2 = dot(vProj, vProj);
			float vProjSpeed = sqrt(vProjLen2);
			vec3 axisWorld = vProjLen2 > 1e-4 ? vProj / vProjSpeed : camRight;
			vec3 rawPerp = cross(toCam, axisWorld);
			float rawPerpLen2 = dot(rawPerp, rawPerp);
			vec3 perpWorld = rawPerpLen2 > 1e-6 ? rawPerp * inversesqrt(rawPerpLen2) : camUp;

			float stretchCoef = 0.16;
			float maxStretchMul = 8.5;
			if (abs(pType - 1.0) < 0.5) {
				// TrailGlitter / GoldenWillow: graceful weeping golden ribbons
				stretchCoef = 0.18;
				maxStretchMul = 9.5;
			} else if (abs(pType - 2.0) < 0.5) {
				// MortarComet: bold upward propellant wake
				stretchCoef = 0.22;
				maxStretchMul = 10.0;
			} else if (abs(pType - 3.0) < 0.5 || abs(pType - 4.0) < 0.5) {
				// Strobe & DragonEgg: tight blazing jewel flashes
				stretchCoef = 0.055;
				maxStretchMul = 3.5;
			} else if (abs(pType - 5.0) < 0.5) {
				// GroundMine / RomanCandle: bright shooting spears
				stretchCoef = 0.19;
				maxStretchMul = 9.0;
			}

			float halfLen = halfWidth + min(vProjSpeed * stretchCoef, halfWidth * maxStretchMul);
			halfLen = min(halfLen, distToCam * 0.12);
			v_stretchRatio = halfLen / max(halfWidth, 1e-4);

			// Shift quad slightly rearward along velocity so the incandescent star head leads the luminous tail
			vec3 streakCenter = worldPos - axisWorld * ((halfLen - halfWidth) * 0.45);
			vec3 displaced = streakCenter + axisWorld * (v_uvCentered.x * halfLen) + perpWorld * (v_uvCentered.y * halfWidth);
			MODELVIEW_MATRIX = VIEW_MATRIX;
			VERTEX = displaced;
		}
	}
}

void fragment() {
	if (v_camFade < 0.02 || v_temp < 0.01) {
		discard;
	}

	vec3 saltRgb = max(v_color.rgb, vec3(0.02));

	if (v_type > 5.5) {
		// Type 6: Soft atmospheric ignition flash halo in the night sky
		float r = length(v_uvCentered);
		if (r > 1.0) {
			discard;
		}
		float glow = exp(-r * r * 5.8) * (1.0 - smoothstep(0.60, 1.0, r));
		float strength = glow * v_temp * v_camFade;
		if (strength < 0.004) {
			discard;
		}
		vec3 haloColor = mix(saltRgb, vec3(1.0, 0.96, 0.88), 0.18);
		ALBEDO = haloColor * 1.55;
		ALPHA = clamp(strength * 0.22, 0.0, 1.0);
	} else {
		// Elongated glowing pyrotechnic star kernel: white-hot pinpoint head + rich chromatic streak tail
		float u = v_uvCentered.x;
		float v = v_uvCentered.y;
		float stretchNorm = clamp((v_stretchRatio - 1.0) * 0.28, 0.0, 1.0);
		float headShift = mix(0.0, 0.52, stretchNorm);
		float duHead = (u - headShift) * mix(1.0, 1.75, stretchNorm);
		float rHead = length(vec2(duHead, v));

		// Tapered luminous wake behind the star head along [-1, headShift]
		float alongTail = clamp((u + 1.0) / max(0.05, headShift + 1.0), 0.0, 1.0);
		float tailRadial = abs(v) / mix(0.20, 0.82, alongTail);
		float tailMask = (1.0 - smoothstep(0.0, 1.0, tailRadial)) * pow(alongTail, 1.45) * step(u, headShift + 0.10);

		float headCore = exp(-rHead * rHead * 7.2);
		float headHalo = exp(-rHead * rHead * 2.2) * (1.0 - smoothstep(0.55, 1.0, length(v_uvCentered)));
		float shape = max(headCore + headHalo * 0.38, tailMask * 0.65);

		// Crisp 4-point diffraction star glint on primary, comet, and strobe stars
		if (v_type < 0.5 || abs(v_type - 2.0) < 0.5 || abs(v_type - 3.0) < 0.5) {
			float sx = exp(-abs(v) * 12.5) * exp(-abs(u - headShift) * 3.8);
			float sy = exp(-abs(u - headShift) * 12.5) * exp(-abs(v) * 3.8);
			shape += (sx + sy) * 0.30 * v_temp;
		}

		if (shape < 0.008) {
			discard;
		}

		// Subtype temporal modulation & HDR AgX radiance (4.5 - 9.5) calibrated to preserve rich
		// metal-salt color saturation (crimson, sapphire, emerald, amethyst, gold) through AgX bloom!
		float modGain = 1.0;
		float hdrScale = 5.4;

		if (abs(v_type - 1.0) < 0.5) {
			// TrailGlitter / GoldenWillow: warm silky golden shimmer
			float shimmer = 0.65 + 0.35 * sin(TIME * (11.0 + v_seed * 9.0) + v_seed * 43.0);
			modGain = shimmer;
			hdrScale = 4.6;
		} else if (abs(v_type - 2.0) < 0.5) {
			// MortarComet: blazing propellant flare
			hdrScale = 6.8;
		} else if (abs(v_type - 3.0) < 0.5) {
			// StrobeStar: sharp 14 Hz magnesium strobe pulse
			float strobeWave = sin(TIME * (14.0 * 6.2831853) + v_seed * 6.2831853);
			float pulse = smoothstep(0.14, 0.72, strobeWave);
			modGain = 0.10 + 1.35 * pulse;
			hdrScale = 7.8;
		} else if (abs(v_type - 4.0) < 0.5) {
			// DragonEggCrackle: calm glide -> fierce crackling white-gold micro-pops
			float lateFactor = smoothstep(0.35, 0.65, v_ageNorm);
			float crackWave = sin(TIME * ((24.0 + v_seed * 16.0) * 6.2831853) + v_sizeRand * 37.0);
			float pop = pow(max(0.0, crackWave), 5.0);
			modGain = mix(0.72, 0.16 + 2.0 * pop, lateFactor);
			hdrScale = mix(4.8, 9.2, pop * lateFactor);
		} else if (abs(v_type - 5.0) < 0.5) {
			// GroundMine / RomanCandleFan
			hdrScale = 5.6;
		}

		// Boost pyrotechnic metal-salt chroma so AgX bloom radiates pure crimson/cyan/violet/gold
		// while only the tiny dead-center star pinpoint hits incandescent white-hot!
		vec3 vividSalt = pow(clamp(saltRgb, vec3(0.0), vec3(1.5)), vec3(1.28));
		vec3 whiteHot = vec3(1.0, 0.97, 0.90);
		vec3 deepEmber = mix(vividSalt * 0.45, vec3(0.98, 0.28, 0.04), 0.48);
		vec3 cooledSalt = mix(deepEmber, vividSalt, smoothstep(0.08, 0.36, v_temp));
		float hotCoreBlend = clamp(pow(headCore, 3.2) * 0.58 * smoothstep(0.35, 0.95, v_temp), 0.0, 0.62);
		vec3 finalColor = mix(cooledSalt, whiteHot, hotCoreBlend);

		float birthFade = smoothstep(0.0, 0.025, v_ageNorm);
		float energy = shape * birthFade * (0.20 + 0.80 * v_temp) * modGain * v_camFade;
		if (energy < 0.005) {
			discard;
		}

		// blend_add adds (ALBEDO * ALPHA) into HDR buffer — apply energy strictly once via ALPHA!
		ALBEDO = finalColor * hdrScale;
		ALPHA = clamp(energy, 0.0, 1.0);
	}
}
