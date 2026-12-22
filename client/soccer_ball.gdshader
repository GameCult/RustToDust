shader_type spatial;
render_mode cull_back, depth_draw_opaque;

// Classic 32-panel truncated-icosahedron soccer ball shader.
// 12 black pentagons (Voronoi around the 12 icosahedron vertices) and
// 20 ivory-white hexagons (Voronoi around the 20 icosahedron face centers).

varying vec3 v_local_pos;

float hash31(vec3 p) {
	p = fract(p * vec3(0.1031, 0.1030, 0.0973));
	p += dot(p, p.yxz + 33.33);
	return fract((p.x + p.y) * p.z);
}

void vertex() {
	v_local_pos = VERTEX;
}

void fragment() {
	vec3 p = normalize(v_local_pos);

	// 12 normalized icosahedron vertices (phi = (1 + sqrt(5)) / 2)
	const float ICO_A = 0.5257311121;
	const float ICO_B = 0.8506508084;
	vec3 verts[12] = vec3[12](
		vec3(-ICO_A,  ICO_B,  0.0), vec3( ICO_A,  ICO_B,  0.0), vec3(-ICO_A, -ICO_B,  0.0), vec3( ICO_A, -ICO_B,  0.0),
		vec3( 0.0, -ICO_A,  ICO_B), vec3( 0.0,  ICO_A,  ICO_B), vec3( 0.0, -ICO_A, -ICO_B), vec3( 0.0,  ICO_A, -ICO_B),
		vec3( ICO_B,  0.0, -ICO_A), vec3( ICO_B,  0.0,  ICO_A), vec3(-ICO_B,  0.0, -ICO_A), vec3(-ICO_B,  0.0,  ICO_A)
	);

	// 20 normalized icosahedron face centers (dodecahedron vertices)
	const float ICO_C = 0.5773502692;
	const float ICO_D = 0.3568220898;
	const float ICO_E = 0.9341723590;
	vec3 faces[20] = vec3[20](
		vec3( ICO_C,  ICO_C,  ICO_C), vec3( ICO_C,  ICO_C, -ICO_C), vec3( ICO_C, -ICO_C,  ICO_C), vec3( ICO_C, -ICO_C, -ICO_C),
		vec3(-ICO_C,  ICO_C,  ICO_C), vec3(-ICO_C,  ICO_C, -ICO_C), vec3(-ICO_C, -ICO_C,  ICO_C), vec3(-ICO_C, -ICO_C, -ICO_C),
		vec3( 0.0,  ICO_D,  ICO_E), vec3( 0.0, -ICO_D,  ICO_E), vec3( 0.0,  ICO_D, -ICO_E), vec3( 0.0, -ICO_D, -ICO_E),
		vec3( ICO_D,  ICO_E,  0.0), vec3(-ICO_D,  ICO_E,  0.0), vec3( ICO_D, -ICO_E,  0.0), vec3(-ICO_D, -ICO_E,  0.0),
		vec3( ICO_E,  0.0,  ICO_D), vec3( ICO_E,  0.0, -ICO_D), vec3(-ICO_E,  0.0,  ICO_D), vec3(-ICO_E,  0.0, -ICO_D)
	);

	float max_v = -1.0;
	for (int i = 0; i < 12; i++) {
		max_v = max(max_v, dot(p, verts[i]));
	}

	float f0 = -1.0;
	float f1 = -1.0;
	for (int i = 0; i < 20; i++) {
		float d = dot(p, faces[i]);
		if (d > f0) {
			f1 = f0;
			f0 = d;
		} else if (d > f1) {
			f1 = d;
		}
	}

	// Straight-edged Voronoi boundary between pentagon centers and hexagon centers
	float pent_margin = max_v - f0 * 1.004;
	float hex_seam = f0 - f1;
	float is_pentagon = smoothstep(-0.004, 0.004, pent_margin);
	float seam_dist = pent_margin > 0.0 ? abs(pent_margin) : min(abs(pent_margin), hex_seam * 0.65);
	float seam = 1.0 - smoothstep(0.004, 0.015, seam_dist);

	// Subtle leather micro-grain + stadium grass scuff near seams
	float grain = hash31(floor(p * 48.0)) * 0.035;
	vec3 white_panel = vec3(0.91, 0.89, 0.84) - vec3(grain);
	vec3 black_panel = vec3(0.032, 0.034, 0.038) + vec3(grain * 0.25);
	vec3 seam_col = vec3(0.015, 0.016, 0.018);

	vec3 col = mix(white_panel, black_panel, is_pentagon);
	col = mix(col, seam_col, seam * 0.88);

	ALBEDO = col;
	ROUGHNESS = mix(mix(0.36, 0.46, is_pentagon), 0.78, seam);
	METALLIC = 0.02;
	SPECULAR = mix(0.55, 0.25, seam);
}
