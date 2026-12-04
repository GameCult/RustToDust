shader_type canvas_item;
render_mode blend_add;

// Encodes positive height deltas into R ([-12m, +16m] => span 28m),
// plus positive roughness delta (G), metallic (B), and scorch/wear (A).
uniform int brush_kind = 0;
uniform float height_delta = 0.0;
uniform float height_span = 28.0;

void fragment() {
	vec2 uv_local = UV * 2.0 - 1.0;
	float u = uv_local.x;
	float v = uv_local.y;
	float r2 = u * u + v * v;
	if (r2 >= 1.0) {
		discard;
	}

	float dh = 0.0;
	float dg = 0.0;
	float db = 0.0;
	float da = 0.0;

	if (brush_kind == 0) {
		// DuneRidge (positive)
		float env = 1.0 - r2;
		env *= env;
		float ridge = max(0.0, 1.0 - u * u);
		float asym = 1.0 + 0.32 * u;
		dh = max(0.0, height_delta) * env * (0.35 + 0.65 * ridge) * asym;
		dg = 0.02 * env;
	} else if (brush_kind == 1) {
		// Mesa
		float r = sqrt(r2);
		float t = clamp((1.0 - r) / 0.45, 0.0, 1.0);
		float plateau = t * t * (3.0 - 2.0 * t);
		dh = max(0.0, height_delta) * plateau;
		db = 0.05 * plateau;
	} else if (brush_kind == 2) {
		// SalvagePad (positive part)
		float env = 1.0 - r2;
		env *= env;
		dh = max(0.0, height_delta) * env;
		db = 0.03 * env;
	} else if (brush_kind == 4) {
		// Crater ejecta rim + slag/scorch
		float r = sqrt(r2);
		float depth = abs(height_delta);
		float rim_t = sin(3.14159265 * clamp((r - 0.55) / 0.45, 0.0, 1.0));
		dh = 0.32 * depth * rim_t * rim_t;
		float pit_t = clamp(1.0 - r / 0.65, 0.0, 1.0);
		dg = 0.04 * (1.0 - r);
		db = 0.10 * pit_t;
		da = 0.78 * clamp(1.0 - r * 0.9, 0.0, 1.0);
	} else if (brush_kind == 5) {
		// Track wear
		float env = 1.0 - r2;
		env *= env;
		da = 0.32 * env;
	} else if (brush_kind == 6) {
		// Scorch
		float r = sqrt(r2);
		float mask = clamp(1.0 - r, 0.0, 1.0);
		mask = mask * mask;
		dg = 0.02 * mask;
		db = 0.08 * mask;
		da = 0.85 * mask;
	}

	COLOR = vec4(dh / height_span, dg, db, da);
}
