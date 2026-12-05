shader_type particles;
render_mode disable_velocity;

global uniform sampler3D rtd_flow_field;
global uniform vec3 rtd_flow_origin;
global uniform vec3 rtd_flow_inv_extent;

void start() {
	ACTIVE = true;
	TRANSFORM[0].xyz = VELOCITY;
	TRANSFORM[1].xyz = vec3(0.0, 1.0, 0.0);
	TRANSFORM[2].xyz = vec3(0.0, 0.0, 1.0);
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

		if (pType > 2.5) {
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

			if (pType < 0.5) {
				// Type 0: VelocitySpark (ballistic + flow drag + shock kick)
				VELOCITY += (flowVel - VELOCITY) * min(1.0, drag * DELTA);
				VELOCITY.y -= 11.0 * DELTA;
				if (shockP > 0.25) {
					VELOCITY += flowVel * (shockP * 0.45 * DELTA);
				}
			} else if (pType < 1.5) {
				// Type 1: BuoyantEmber (upward buoyancy + thermal swirl)
				VELOCITY += (flowVel - VELOCITY) * min(1.0, drag * DELTA);
				VELOCITY.y += 2.2 * DELTA;
				if (shockP > 0.25) {
					VELOCITY += flowVel * (shockP * 0.65 * DELTA);
				}
			} else {
				// Type 2: DustMote (heavily flow-entrained ground grit)
				float dustDrag = max(drag, 3.2);
				VELOCITY += (flowVel - VELOCITY) * min(1.0, dustDrag * DELTA);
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
