shader_type canvas_item;
render_mode blend_mix;

uniform int brush_kind = 0;
uniform vec3 brush_albedo = vec3(0.72, 0.53, 0.33);
uniform float height_delta = 0.0;

void fragment() {
	vec2 uv_local = UV * 2.0 - 1.0;
	float u = uv_local.x;
	float v = uv_local.y;
	float r2 = u * u + v * v;
	if (r2 >= 1.0) {
		discard;
	}

	vec3 col = brush_albedo;
	float alpha = 0.0;

	if (brush_kind == 0) {
		// DuneRidge: windward sunlit crest vs dry wash
		float env = 1.0 - r2;
		env *= env;
		float ridge = max(0.0, 1.0 - u * u);
		col = mix(brush_albedo * 0.90, brush_albedo * 1.12, ridge);
		alpha = env * 0.72;
	} else if (brush_kind == 1) {
		// Mesa: rust-basalt plateau + stratified skirt
		float r = sqrt(r2);
		float t = clamp((1.0 - r) / 0.45, 0.0, 1.0);
		float plateau = t * t * (3.0 - 2.0 * t);
		float cliff_band = clamp(1.0 - abs(r - 0.74) * 5.0, 0.0, 1.0);
		col = mix(brush_albedo, brush_albedo * 0.68, cliff_band);
		alpha = clamp(plateau + cliff_band * 0.5, 0.0, 0.94);
	} else if (brush_kind == 2) {
		// SalvagePad: compacted gravel & weathered concrete slab
		float env = 1.0 - r2;
		env *= env;
		float border = smoothstep(0.75, 0.92, sqrt(r2));
		col = mix(brush_albedo, vec3(0.32, 0.28, 0.24), border * 0.45);
		alpha = clamp(env * 1.15, 0.0, 0.88);
	} else if (brush_kind == 3) {
		// Road: twin packed dirt ruts running longitudinally along u (cross-track offset abs(v))
		float env = 1.0 - r2;
		env *= env;
		float rut = smoothstep(0.15, 0.45, abs(v)) * (1.0 - smoothstep(0.60, 0.92, abs(v)));
		col = mix(brush_albedo, brush_albedo * 0.76, rut);
		alpha = env * (0.45 + 0.35 * rut);
	} else if (brush_kind == 4) {
		// Crater: charred pit center + bright rust ejecta rim
		float r = sqrt(r2);
		float pit = clamp(1.0 - r / 0.62, 0.0, 1.0);
		float rim = sin(3.14159265 * clamp((r - 0.55) / 0.45, 0.0, 1.0));
		vec3 ejecta = vec3(0.62, 0.38, 0.22);
		col = mix(ejecta, brush_albedo, clamp(pit * 1.3, 0.0, 1.0));
		alpha = clamp(max(pit * 0.94, rim * rim * 0.72), 0.0, 0.95);
	} else if (brush_kind == 5) {
		// Track: twin tire ruts along local X
		float env = 1.0 - r2;
		env *= env;
		float treads = smoothstep(0.18, 0.45, abs(v)) * (1.0 - smoothstep(0.62, 0.92, abs(v)));
		col = brush_albedo;
		alpha = env * treads * 0.62;
	} else if (brush_kind == 6) {
		// Scorch
		float r = sqrt(r2);
		float mask = clamp(1.0 - r, 0.0, 1.0);
		col = brush_albedo;
		alpha = mask * mask * 0.88;
	}

	COLOR = vec4(col, alpha);
}
