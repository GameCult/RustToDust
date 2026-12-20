shader_type particles;
render_mode disable_velocity;

global uniform sampler3D rtd_flow_field;
global uniform vec3 rtd_flow_origin;
global uniform vec3 rtd_flow_inv_extent;

float tri(float x) {
	return abs(fract(x) - 0.5);
}

vec3 tri3(vec3 p) {
	return vec3(
		tri(p.z + tri(p.y)),
		tri(p.z + tri(p.x)),
		tri(p.y + tri(p.x))
	);
}

vec3 safeNorm(vec3 v) {
	float l2 = dot(v, v);
	return l2 > 1e-8 ? v * inversesqrt(l2) : vec3(0.0, 1.0, 0.0);
}

vec3 aetheriaCurl(vec3 pos, float flowScale, float scrollSpeed, float t) {
	vec3 field = pos / max(0.5, flowScale);
	float s1 = t * scrollSpeed;
	float s2 = t * scrollSpeed * 1.61803398875;
	vec3 t1 = safeNorm(tri3(field - vec3(0.0, s1, 0.0)));
	vec3 t2 = safeNorm(tri3(field * 1.61803398875 - vec3(0.0, s2, 0.0)));
	return cross(t1, t2);
}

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
	float pType = floor(CUSTOM.w + 0.001);

	if (abs(pType - 3.0) < 0.5) {
		// Type 3: MuzzleStarburst stays stationary at muzzle
		VELOCITY = vec3(0.0);
		TRANSFORM[0].xyz = vec3(1.0, 0.0, 0.0);
		TRANSFORM[1].xyz = vec3(0.0, 1.0, 0.0);
		TRANSFORM[2].xyz = vec3(0.0, 0.0, 1.0);
	} else {
		uint seed = INDEX ^ (NUMBER * 747796405u) ^ floatBitsToUint(TIME);
		float r0 = hash01(seed + 1u);
		float r1 = hash01(seed + 17u);
		float r2 = hash01(seed + 53u);
		float r3 = hash01(seed + 131u);
		float r4 = hash01(seed + 257u);
		float r5 = hash01(seed + 509u);

		if (pType > 3.5) {
			// Type 4: AshFlake - gentle curl-drifting wafer spawning exactly at emitter origin
			float ashSpeedMult = mix(0.45, 1.65, r0);
			float baseSpeed = length(VELOCITY);
			vec3 dirJitter = vec3(r2 * 2.0 - 1.0, r4 * 2.0 - 1.0, r5 * 2.0 - 1.0);
			VELOCITY = VELOCITY * ashSpeedMult + dirJitter * (baseSpeed * 0.22);
			CUSTOM.y = 0.0;

			// Pack tumble angle, tumble angular velocity (rad/s), and per-flake seed in TRANSFORM[1]
			float tumbleAngle = r1 * 6.2831853;
			float tumbleRate = mix(2.2, 6.8, r3) * (r4 < 0.5 ? -1.0 : 1.0);
			TRANSFORM[0].xyz = VELOCITY;
			TRANSFORM[1].xyz = vec3(tumbleAngle, tumbleRate, r5);
			TRANSFORM[2].xyz = vec3(0.0, 0.0, 1.0);
		} else {
			// Log-normal speed dispersion with tight directional jitter so C# reflection cones stay sharp
			float gauss = (r0 + r1 - 1.0) * 1.35;
			float speedMult = pType < 0.5
				? clamp(exp(gauss * 0.55), 0.42, 2.05)
				: clamp(exp(gauss * 0.68), 0.30, 2.40);
			float jitterScale = pType < 0.5 ? 0.08 : 0.24;
			float baseSpeed = length(VELOCITY);
			vec3 dirJitter = vec3(r2 * 2.0 - 1.0, r4 * 2.0 - 1.0, r5 * 2.0 - 1.0);
			VELOCITY = VELOCITY * speedMult + dirJitter * (baseSpeed * jitterScale);

			// Zero birth jump: particles spawn directly at the emitter origin for accurate slow-mo motion.
			CUSTOM.y = 0.0;

			TRANSFORM[0].xyz = VELOCITY;
			TRANSFORM[1].xyz = vec3(0.0, 1.0, 0.0);
			TRANSFORM[2].xyz = vec3(0.0, 0.0, 1.0);
		}
	}
}

void process() {
	float age = CUSTOM.y + DELTA;
	float maxLife = max(0.01, CUSTOM.z);
	if (age >= maxLife) {
		ACTIVE = false;
	} else {
		CUSTOM.y = age;
		float pType = floor(CUSTOM.w + 0.001);
		float drag = fract(CUSTOM.w) * 20.0;

		if (abs(pType - 3.0) < 0.5) {
			// Type 3: MuzzleStarburst (stationary HDR flash)
			VELOCITY = vec3(0.0);
			TRANSFORM[0].xyz = vec3(1.0, 0.0, 0.0);
			TRANSFORM[1].xyz = vec3(0.0, 1.0, 0.0);
			TRANSFORM[2].xyz = vec3(0.0, 0.0, 1.0);
		} else {
			vec3 worldPos = TRANSFORM[3].xyz;
			vec3 flowUv = (worldPos - rtd_flow_origin) * rtd_flow_inv_extent;
			vec4 flowSample = vec4(0.0);
			if (all(greaterThanEqual(flowUv, vec3(0.0))) && all(lessThanEqual(flowUv, vec3(1.0)))) {
				flowSample = textureLod(rtd_flow_field, flowUv, 0.0);
			}

			vec3 flowVel = flowSample.rgb;
			float shockP = flowSample.a;

			if (pType > 3.5) {
				// Type 4: AshFlake (drag-entrained curl drift, gentle flutter, slow settle/thermal lift)
				float tumbleAngle = TRANSFORM[1].x;
				float tumbleRate = TRANSFORM[1].y;
				float flakeSeed = TRANSFORM[1].z;

				vec3 curl = aetheriaCurl(worldPos, 2.6, 0.55, TIME);
				float ashDrag = max(drag, 2.4);
				VELOCITY += (flowVel - VELOCITY) * min(1.0, ashDrag * DELTA);
				VELOCITY += curl * (9.5 * DELTA);

				float flutterPhase = TIME * (2.6 + flakeSeed * 2.4) + tumbleAngle;
				VELOCITY.x += cos(flutterPhase) * (1.8 * DELTA);
				VELOCITY.z += sin(flutterPhase * 1.17) * (1.8 * DELTA);
				// Slight buoyant lift early while warm, then gentle ash sink
				float ageNorm = clamp(age / maxLife, 0.0, 1.0);
				VELOCITY.y += mix(1.35, -1.05, ageNorm) * DELTA;
				if (shockP > 0.20) {
					VELOCITY += flowVel * (shockP * 0.75 * DELTA);
				}

				TRANSFORM[3].xyz += VELOCITY * DELTA;
				TRANSFORM[0].xyz = VELOCITY;
				TRANSFORM[1].xyz = vec3(tumbleAngle + tumbleRate * DELTA, tumbleRate, flakeSeed);
				TRANSFORM[2].xyz = vec3(0.0, 0.0, 1.0);
			} else {
				vec3 curl = aetheriaCurl(worldPos, 3.2, 0.85, TIME);

				if (pType < 0.5) {
					// Type 0: VelocitySpark (ballistic + wispy Tri3D curl streams + flow drag + shock kick)
					VELOCITY += (flowVel - VELOCITY) * min(1.0, drag * DELTA);
					VELOCITY += curl * (18.0 * DELTA);
					VELOCITY.y -= 11.0 * DELTA;
					if (shockP > 0.20) {
						VELOCITY += flowVel * (shockP * 0.55 * DELTA);
					}
				} else if (pType < 1.5) {
					// Type 1: BuoyantEmber (upward buoyancy + swirling Tri3D thermal streams)
					VELOCITY += (flowVel - VELOCITY) * min(1.0, drag * DELTA);
					VELOCITY += curl * (15.5 * DELTA);
					VELOCITY.y += 3.0 * DELTA;
					if (shockP > 0.20) {
						VELOCITY += flowVel * (shockP * 0.70 * DELTA);
					}
				} else {
					// Type 2: DustMote (heavily flow-entrained ground grit + curl wisps)
					float dustDrag = max(drag, 3.2);
					VELOCITY += (flowVel - VELOCITY) * min(1.0, dustDrag * DELTA);
					VELOCITY += curl * (11.0 * DELTA);
					VELOCITY.y -= 1.2 * DELTA;
				}

				TRANSFORM[3].xyz += VELOCITY * DELTA;
				// Pass world VELOCITY to gpu_sparks_draw.gdshader cleanly via MODEL_MATRIX[0]
				TRANSFORM[0].xyz = VELOCITY;
				TRANSFORM[1].xyz = vec3(0.0, 1.0, 0.0);
				TRANSFORM[2].xyz = vec3(0.0, 0.0, 1.0);
			}
		}
	}
}
