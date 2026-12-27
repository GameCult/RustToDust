shader_type particles;
render_mode disable_velocity;

global uniform vec4 rtd_weather_wind;

// Particle subtypes packed into floor(CUSTOM.w + 0.001):
// 0 = PrimaryStar       (spherical/ring/spiral/crossette burst stars)
// 1 = TrailGlitter      (kamuro/willow drooping sparks & chrysanthemum trail embers)
// 2 = MortarComet       (ascending shell comet head & wake sparks)
// 3 = StrobeStar        (14 Hz magnesium strobe flash stars)
// 4 = DragonEggCrackle  (crackling titanium micro-flash stars)
// 5 = GroundMine        (upward ground mine & Roman candle fan sparks)
// 6 = BurstFlashHalo    (brief stationary atmospheric ignition halo at burst apex)

uint hashU32(uint x) {
	x ^= x >> 16u;
	x *= 0x7FEB352Du;
	x ^= x >> 15u;
	x *= 0x846CA68Bu;
	x ^= x >> 16u;
	return x;
}

float hash01(uint x) {
	return float(hashU32(x) & 0x00FFFFFFu) / 16777216.0;
}

void start() {
	ACTIVE = true;

	uint seed = INDEX ^ (NUMBER * 747796405u) ^ floatBitsToUint(TIME * 1000.0);
	float r0 = hash01(seed + 1u);
	float r1 = hash01(seed + 19u);
	float r2 = hash01(seed + 53u);
	float r3 = hash01(seed + 131u);

	float pType = floor(CUSTOM.w + 0.001);
	float initTemp = clamp(COLOR.a, 0.05, 1.0);

	// Trail-delta interpolation: C# encodes (pos - prevPos) in TRANSFORM[1].xyz
	// so emitted trail sparks distribute seamlessly along the moving parent path (pos - rand * delta).
	vec3 trailDelta = TRANSFORM[1].xyz;
	if (dot(trailDelta, trailDelta) > 1e-6) {
		TRANSFORM[3].xyz -= trailDelta * r0;
	}

	CUSTOM.y = 0.0;

	if (pType > 5.5) {
		// Type 6: BurstFlashHalo stays anchored at burst apex
		VELOCITY = vec3(0.0);
		TRANSFORM[0].xyz = vec3(0.0, 1.0, 0.0);
		TRANSFORM[1].xyz = vec3(r1, initTemp, r2);
		TRANSFORM[2].xyz = vec3(0.0, 0.0, 1.0);
	} else {
		// Subtle organic dispersion so bursts look authentic while preserving rings/spirals
		float jitterFrac = (pType < 0.5 || abs(pType - 3.0) < 0.5) ? 0.022 : 0.075;
		float spd = length(VELOCITY);
		if (spd > 0.05) {
			vec3 jitter = vec3(r1 * 2.0 - 1.0, r2 * 2.0 - 1.0, r3 * 2.0 - 1.0);
			VELOCITY += jitter * (spd * jitterFrac);
		}

		TRANSFORM[0].xyz = VELOCITY;
		TRANSFORM[1].xyz = vec3(r1, initTemp, r2);
		TRANSFORM[2].xyz = vec3(0.0, 0.0, 1.0);
	}
}

void process() {
	float age = CUSTOM.y + DELTA;
	float maxLife = max(0.02, CUSTOM.z);
	if (age >= maxLife) {
		ACTIVE = false;
	} else {
		CUSTOM.y = age;
		float ageNorm = clamp(age / maxLife, 0.0, 1.0);
		float pType = floor(CUSTOM.w + 0.001);
		float drag = fract(CUSTOM.w) * 10.0;
		float initTemp = clamp(TRANSFORM[1].y, 0.05, 1.0);
		float pSeed = TRANSFORM[1].x;

		if (pType > 5.5) {
			// Type 6: BurstFlashHalo cools quickly after ignition bloom
			float flashTemp = pow(max(0.0, 1.0 - ageNorm), 1.85) * initTemp;
			COLOR.a = flashTemp;
			TRANSFORM[0].xyz = vec3(0.0, 1.0, 0.0);
		} else {
			// Alpine valley wind drift from global rtd_weather_wind (xyz = wind vector, w = m/s)
			vec3 windVel = vec3(rtd_weather_wind.x, 0.0, rtd_weather_wind.z) * 0.55;
			vec3 vRel = VELOCITY - windVel;
			float relSpeed = length(vRel);

			// Calibrated quadratic + linear air drag for grand 160-260m alpine shells:
			// stars rocket cleanly out to full blossom diameter over ~0.9-1.3s, then brake and droop!
			float quadCoef = (abs(pType - 1.0) < 0.5) ? 0.0068 : 0.0042;
			float linCoef = (abs(pType - 1.0) < 0.5) ? 0.30 : 0.18;
			float dragStep = min(0.65, (drag * quadCoef * relSpeed + drag * linCoef) * DELTA);
			VELOCITY -= vRel * dragStep;

			// Type-specific gravity & gentle alpine flutter
			float grav = 12.5;
			if (abs(pType - 1.0) < 0.5) {
				// TrailGlitter / GoldenWillow droops gracefully like glowing silk
				grav = 9.5;
				float flutter = sin(TIME * (5.0 + pSeed * 4.0) + pSeed * 25.13);
				VELOCITY.x += flutter * 0.85 * DELTA;
				VELOCITY.z += cos(TIME * (4.3 + pSeed * 3.5) + pSeed * 18.84) * 0.85 * DELTA;
			} else if (abs(pType - 2.0) < 0.5) {
				// MortarComet wake sparks
				grav = 8.5;
			} else if (abs(pType - 4.0) < 0.5) {
				// DragonEggCrackle: erratic late micro-pops
				grav = 11.0;
				if (ageNorm > 0.45) {
					float popPhase = sin(age * 46.0 + pSeed * 62.83);
					VELOCITY.x += popPhase * 8.5 * DELTA;
					VELOCITY.z += cos(age * 51.0 + pSeed * 41.2) * 8.5 * DELTA;
				}
			} else if (abs(pType - 5.0) < 0.5) {
				// GroundMine / RomanCandleFan
				grav = 14.0;
			}

			VELOCITY.y -= grav * DELTA;
			TRANSFORM[3].xyz += VELOCITY * DELTA;
			TRANSFORM[0].xyz = VELOCITY;

			// Temperature-in-alpha cooling curve (drives blackbody -> vivid pyro-salt HDR shift)
			float coolExp = (abs(pType - 1.0) < 0.5) ? 1.05 : 0.82;
			float temp = pow(max(0.0, 1.0 - ageNorm), coolExp) * initTemp;
			COLOR.a = clamp(temp, 0.0, 1.0);
		}
	}
}
