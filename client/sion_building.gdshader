shader_type spatial;
render_mode cull_back, depth_draw_opaque;

// Watertight Sion CGA building shader (Cut 13c).
// Expects RCGA vertex attributes:
//   COLOR.r = ZoneIndex / 255.0
//   COLOR.g = MaterialPaletteId / 255.0
//   COLOR.b = EdgeWearAO (0..1)
//   COLOR.a = BldgLocalSlot / 255.0

uniform sampler2D damage_tex : filter_nearest, repeat_disable;
uniform float has_damage_tex = 0.0;

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec2 v_uv;
varying flat int v_zone_idx;
varying flat int v_pal_id;
varying flat int v_bldg_slot;
varying float v_edge_ao;

float hash31(vec3 p) {
	p = fract(p * vec3(0.1031, 0.1030, 0.0973));
	p += dot(p, p.yxz + 33.33);
	return fract((p.x + p.y) * p.z);
}

float noise3d(vec3 p) {
	vec3 i = floor(p);
	vec3 f = fract(p);
	vec3 u = f * f * (3.0 - 2.0 * f);
	float n000 = hash31(i + vec3(0.0, 0.0, 0.0));
	float n100 = hash31(i + vec3(1.0, 0.0, 0.0));
	float n010 = hash31(i + vec3(0.0, 1.0, 0.0));
	float n110 = hash31(i + vec3(1.0, 1.0, 0.0));
	float n001 = hash31(i + vec3(0.0, 0.0, 1.0));
	float n101 = hash31(i + vec3(1.0, 0.0, 1.0));
	float n011 = hash31(i + vec3(0.0, 1.0, 1.0));
	float n111 = hash31(i + vec3(1.0, 1.0, 1.0));
	float nx00 = mix(n000, n100, u.x);
	float nx10 = mix(n010, n110, u.x);
	float nx01 = mix(n001, n101, u.x);
	float nx11 = mix(n011, n111, u.x);
	return mix(mix(nx00, nx10, u.y), mix(nx01, nx11, u.y), u.z);
}

void get_palette_pbr(int pal, out vec3 albedo_lin, out float metal, out float rough) {
	if (pal == 0) { albedo_lin = vec3(0.0516, 0.0433, 0.0358); metal = 0.02; rough = 0.92; }
	else if (pal == 1) { albedo_lin = vec3(0.1332, 0.1056, 0.0760); metal = 0.02; rough = 0.90; }
	else if (pal == 2) { albedo_lin = vec3(0.5954, 0.3876, 0.1812); metal = 0.00; rough = 0.87; }
	else if (pal == 3) { albedo_lin = vec3(0.7361, 0.6462, 0.5310); metal = 0.00; rough = 0.85; }
	else if (pal == 4) { albedo_lin = vec3(0.4854, 0.1562, 0.0815); metal = 0.00; rough = 0.86; }
	else if (pal == 5) { albedo_lin = vec3(0.3132, 0.3746, 0.2793); metal = 0.00; rough = 0.86; }
	else if (pal == 6) { albedo_lin = vec3(0.6637, 0.5310, 0.3250); metal = 0.00; rough = 0.86; }
	else if (pal == 7) { albedo_lin = vec3(0.3746, 0.3494, 0.3132); metal = 0.04; rough = 0.88; }
	else if (pal == 8) { albedo_lin = vec3(0.1812, 0.1812, 0.1899); metal = 0.05; rough = 0.87; }
	else if (pal == 9) { albedo_lin = vec3(0.1899, 0.2082, 0.2373); metal = 0.35; rough = 0.62; }
	else if (pal == 10) { albedo_lin = vec3(0.2684, 0.2273, 0.1726); metal = 0.02; rough = 0.86; }
	else if (pal == 11) { albedo_lin = vec3(0.0014, 0.0039, 0.0094); metal = 0.30; rough = 0.14; }
	else if (pal == 12) { albedo_lin = vec3(0.0078, 0.0474, 0.0132); metal = 0.02; rough = 0.78; }
	else if (pal == 13) { albedo_lin = vec3(0.2578, 0.0112, 0.0078); metal = 0.02; rough = 0.78; }
	else if (pal == 14) { albedo_lin = vec3(0.0561, 0.0230, 0.0078); metal = 0.02; rough = 0.82; }
	else if (pal == 15) { albedo_lin = vec3(0.2474, 0.0290, 0.0094); metal = 0.02; rough = 0.75; }
	else if (pal == 16) { albedo_lin = vec3(0.0433, 0.0561, 0.0707); metal = 0.04; rough = 0.78; }
	else if (pal == 17) { albedo_lin = vec3(0.0760, 0.0932, 0.1122); metal = 0.15; rough = 0.78; }
	else if (pal == 18) { albedo_lin = vec3(0.5468, 0.5004, 0.4281); metal = 0.00; rough = 0.90; }
	else if (pal == 19) { albedo_lin = vec3(0.0395, 0.0300, 0.0242); metal = 0.02; rough = 0.95; }
	else if (pal == 20) { albedo_lin = vec3(0.2961, 0.3304, 0.3813); metal = 0.72; rough = 0.42; }
	else if (pal == 21) { albedo_lin = vec3(0.9560, 0.8714, 0.6376); metal = 0.05; rough = 0.15; }
	else if (pal == 22) { albedo_lin = vec3(0.0242, 0.1470, 0.0176); metal = 0.00; rough = 0.88; }
	else if (pal == 23) { albedo_lin = vec3(0.5395, 0.5711, 0.6038); metal = 0.45; rough = 0.48; }
	else if (pal == 24) { albedo_lin = vec3(0.0369, 0.0395, 0.0467); metal = 0.02; rough = 0.82; }
	else if (pal == 25) { albedo_lin = vec3(0.1620, 0.1329, 0.0953); metal = 0.02; rough = 0.94; }
	else if (pal == 26) { albedo_lin = vec3(0.4233, 0.3050, 0.1779); metal = 0.01; rough = 0.84; }
	else if (pal == 27) { albedo_lin = vec3(0.9131, 0.5395, 0.0176); metal = 0.05; rough = 0.55; }
	else { albedo_lin = vec3(0.5468, 0.5004, 0.4281); metal = 0.00; rough = 0.90; }
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_uv = UV;
	v_zone_idx = int(clamp(floor(COLOR.r * 255.0 + 0.5), 0.0, 63.0));
	v_pal_id = int(clamp(floor(COLOR.g * 255.0 + 0.5), 0.0, 27.0));
	v_edge_ao = clamp(COLOR.b, 0.0, 1.0);
	v_bldg_slot = int(clamp(floor(COLOR.a * 255.0 + 0.5), 0.0, 63.0));
}

void fragment() {
	vec3 albedo;
	float metal;
	float rough;
	get_palette_pbr(v_pal_id, albedo, metal, rough);

	vec3 wp = v_world_pos;
	vec3 cam_d = wp - CAMERA_POSITION_WORLD;
	float cam_d2 = dot(cam_d, cam_d);

	float dmg = 0.0;
	if (has_damage_tex > 0.5) {
		vec2 dmg_uv = vec2((float(v_zone_idx) + 0.5) / 64.0, (float(v_bldg_slot) + 0.5) / 64.0);
		dmg = textureLod(damage_tex, dmg_uv, 0.0).r;
	}

	if (cam_d2 <= 62500.0 || dmg > 0.5) {
		float fine_n = noise3d(wp * 2.4);
		float coarse_n = noise3d(wp * 0.28);

		if (v_pal_id == 0 || v_pal_id == 1 || v_pal_id == 10 || v_pal_id == 19 || v_pal_id == 26) {
			float row = floor(wp.y * 2.2);
			float col_off = mod(row, 2.0) * 0.5;
			float block_u = fract((wp.x + wp.z) * 0.85 + col_off);
			float course_v = fract(wp.y * 2.2);
			float mortar = smoothstep(0.0, 0.07, block_u) * smoothstep(0.0, 0.08, course_v);
			float stone_tint = mix(0.86, 1.12, hash31(vec3(floor((wp.x + wp.z) * 0.85 + col_off), row, 1.0)));
			if (v_pal_id == 19) {
				stone_tint *= mix(0.62, 1.04, coarse_n);
			}
			albedo *= stone_tint * mix(0.68, 1.0, mortar) * mix(0.90, 1.08, fine_n);
			rough = clamp(rough + (1.0 - mortar) * 0.06, 0.0, 1.0);
		} else if (v_pal_id == 25) {
			// Dry-stone vineyard retaining wall: irregular slate/limestone coursing with deep dry joints
			float row = floor(wp.y * 3.8 + coarse_n * 0.55);
			float jitter_w = 0.65 + 0.75 * hash31(vec3(row, floor((wp.x + wp.z) * 0.5), 2.0));
			float block_u = fract((wp.x + wp.z) * (1.25 * jitter_w) + mod(row, 2.0) * 0.45);
			float course_v = fract(wp.y * 3.8 + coarse_n * 0.55);
			float joint = smoothstep(0.0, 0.11, block_u) * smoothstep(0.0, 0.12, course_v);
			float slab_tint = mix(0.74, 1.22, hash31(vec3(floor((wp.x + wp.z) * 1.3), row, 5.0)));
			albedo *= slab_tint * mix(0.45, 1.0, joint) * mix(0.88, 1.10, fine_n);
			rough = clamp(rough + (1.0 - joint) * 0.05, 0.0, 1.0);
		} else if (v_pal_id >= 2 && v_pal_id <= 6 || v_pal_id == 18) {
			float plaster = mix(0.92, 1.06, fine_n) * mix(0.94, 1.04, coarse_n);
			albedo *= plaster;
		} else if (v_pal_id == 7 || v_pal_id == 8) {
			float lift = smoothstep(0.0, 0.05, fract(wp.y * 0.35));
			float agg = noise3d(wp * 6.5);
			albedo *= mix(0.85, 1.0, lift) * mix(0.88, 1.10, agg);
		} else if (v_pal_id == 9) {
			float rib = 0.5 + 0.5 * sin((wp.x + wp.z) * 14.0);
			albedo *= mix(0.82, 1.12, rib) * mix(0.94, 1.04, coarse_n);
			rough = clamp(rough + (1.0 - rib) * 0.12, 0.15, 1.0);
		} else if (v_pal_id == 15 || v_pal_id == 16) {
			float course = floor((wp.x + wp.z) * 2.1 + wp.y * 2.6);
			float slab_var = hash31(vec3(floor((wp.x - wp.z) * 1.4), course, 3.0));
			float seam = smoothstep(0.0, 0.09, fract((wp.x + wp.z) * 2.1 + wp.y * 2.6));
			albedo *= mix(0.80, 1.16, slab_var) * mix(0.72, 1.0, seam);
		} else if (v_pal_id == 11) {
			albedo *= mix(0.85, 1.18, coarse_n);
		} else if (v_pal_id == 22) {
			float mow = 0.5 + 0.5 * sin((wp.x * 0.55 + wp.z * 0.85) * 0.65);
			albedo *= mix(0.86, 1.14, mow) * mix(0.92, 1.08, fine_n);
		} else if (v_pal_id == 24) {
			float agg = noise3d(wp * 8.0);
			albedo *= mix(0.88, 1.10, agg);
			// Dual-carriageway Swiss white dashed lane markings along Pont de Chandoline (v_uv.y in [0..21])
			if (v_world_normal.y > 0.75) {
				float dash = step(0.45, fract(v_uv.x / 6.0));
				float lane_w = step(abs(v_uv.y - 5.7), 0.10) + step(abs(v_uv.y - 15.3), 0.10);
				float edge_w = step(abs(v_uv.y - 1.55), 0.08) + step(abs(v_uv.y - 19.45), 0.08);
				float paint = clamp(dash * lane_w + edge_w, 0.0, 1.0);
				albedo = mix(albedo, vec3(0.78, 0.78, 0.76), paint);
				rough = mix(rough, 0.65, paint);
			}
		}

		if (dmg > 0.5) {
			float c1 = abs(noise3d(wp * 1.65) - 0.5);
			float c2 = abs(noise3d(wp * 4.2 + vec3(11.3, 4.7, 7.1)) - 0.5);
			float crack = 1.0 - smoothstep(0.0, 0.055, min(c1, c2 * 1.15));
			float soot = smoothstep(0.22, 0.78, coarse_n * 0.65 + fine_n * 0.35);
			vec3 soot_col = vec3(0.045, 0.040, 0.038);
			albedo = mix(albedo, soot_col, soot * 0.68);
			albedo = mix(albedo, vec3(0.018, 0.016, 0.015), crack * 0.92);
			rough = mix(rough, 0.97, 0.85);
			metal *= 0.25;
		}
	}

	// Baked cavity/edge AO
	albedo *= mix(0.68, 1.04, v_edge_ao);

	ALBEDO = albedo;
	METALLIC = metal;
	ROUGHNESS = rough;
	SPECULAR = v_pal_id == 11 ? 0.65 : 0.35;
	if (v_pal_id == 21 && dmg < 0.5) {
		EMISSION = vec3(1.85, 1.65, 1.10);
	}
}
