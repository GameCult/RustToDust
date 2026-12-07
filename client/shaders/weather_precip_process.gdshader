shader_type particles;
render_mode disable_velocity;

global uniform sampler3D rtd_flow_field;
global uniform vec3 rtd_flow_origin;
global uniform vec3 rtd_flow_inv_extent;

uniform vec3 precip_box_center = vec3(0.0);
uniform vec3 precip_box_size = vec3(64.0, 32.0, 64.0);
uniform vec3 precip_wind_xz = vec3(2.0, 0.0, 0.0);
uniform float precip_intensity = 0.0;
uniform float precip_rain_mix = 0.0;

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
	ACTIVE = precip_intensity >= 0.02;
	uint seed = INDEX ^ (NUMBER * 747796405u) ^ 0xA511E9B3u;
	float rx = hash01(seed + 1u);
	float ry = hash01(seed + 17u);
	float rz = hash01(seed + 53u);
	float rs = hash01(seed + 131u);

	vec3 halfBox = precip_box_size * 0.5;
	TRANSFORM[3].xyz = precip_box_center + (vec3(rx, ry, rz) - vec3(0.5)) * precip_box_size;
	CUSTOM = vec4(rs, rx, ry, rz);
	COLOR = vec4(1.0);

	if (precip_rain_mix < 0.5) {
		float fall = mix(18.0, 22.0, rs);
		VELOCITY = vec3(precip_wind_xz.x * 0.65, -fall, precip_wind_xz.z * 0.65);
	} else {
		float fall = mix(1.8, 3.0, rs);
		VELOCITY = vec3(precip_wind_xz.x * 0.45, -fall, precip_wind_xz.z * 0.45);
	}
	TRANSFORM[0].xyz = VELOCITY;
	TRANSFORM[1].xyz = vec3(0.0, 1.0, 0.0);
	TRANSFORM[2].xyz = vec3(0.0, 0.0, 1.0);
}

void process() {
	if (precip_intensity < 0.02) {
		ACTIVE = false;
	} else {
		ACTIVE = true;

		vec3 worldPos = TRANSFORM[3].xyz;
		float rs = CUSTOM.x;

		if (precip_rain_mix < 0.5) {
			float fall = mix(18.0, 22.0, rs);
			vec3 targetVel = vec3(precip_wind_xz.x * 0.65, -fall, precip_wind_xz.z * 0.65);
			VELOCITY = mix(VELOCITY, targetVel, min(1.0, 8.0 * DELTA));
		} else {
			vec3 flowUv = (worldPos - rtd_flow_origin) * rtd_flow_inv_extent;
			vec3 flowVel = vec3(0.0);
			if (all(greaterThanEqual(flowUv, vec3(0.0))) && all(lessThanEqual(flowUv, vec3(1.0)))) {
				flowVel = textureLod(rtd_flow_field, flowUv, 0.0).rgb;
			}
			vec3 curl = aetheriaCurl(worldPos, 4.5, 0.45, TIME);
			float fall = mix(1.8, 3.0, rs);
			vec3 targetVel = flowVel * 0.55 + curl * 1.45 + vec3(precip_wind_xz.x * 0.42, -fall, precip_wind_xz.z * 0.42);
			VELOCITY = mix(VELOCITY, targetVel, min(1.0, 4.2 * DELTA));
		}

		worldPos += VELOCITY * DELTA;
		vec3 halfBox = precip_box_size * 0.5;
		vec3 rel = worldPos - (precip_box_center - halfBox);
		rel = mod(rel, precip_box_size);
		TRANSFORM[3].xyz = (precip_box_center - halfBox) + rel;

		// Pass world velocity to weather_precip_draw.gdshader via MODEL_MATRIX[0]
		TRANSFORM[0].xyz = VELOCITY;
		TRANSFORM[1].xyz = vec3(0.0, 1.0, 0.0);
		TRANSFORM[2].xyz = vec3(0.0, 0.0, 1.0);
	}
}
