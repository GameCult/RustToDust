shader_type canvas_item;
render_mode blend_premul_alpha;

// Resolution-independent industrial panel chrome using the same analytical corner-folded
// Box / L-bracket + hairline border + inset fill math as inventory_grid.gdshader (1x1 cell).
// Stays razor-sharp at 720p, 1080p, 1440p, and 4K.

uniform vec2 rect_size = vec2(320.0, 160.0);
uniform float corner_len = 12.0;
uniform float border_px = 1.5;
uniform float fill_inset = 2.0;
uniform float rule_inset = 1.5;
uniform float rule_alpha = 0.55;
uniform float bracket_alpha = 1.0;
uniform float top_bar_px = 2.0;
uniform float scanline_strength = 0.045;

uniform vec4 bg_color : source_color = vec4(0.075, 0.086, 0.075, 0.88);
uniform vec4 border_color : source_color = vec4(0.243, 0.275, 0.220, 1.0);
uniform vec4 accent_color : source_color = vec4(0.878, 0.541, 0.290, 1.0);

const float FAR = 10000.0;

float box_profile(float x, float lo, float hi, float soft) {
	if (hi < lo) {
		return 0.0;
	}
	float outside = max(max(lo - x, x - hi), 0.0);
	return clamp(1.0 - outside / max(soft, 0.05), 0.0, 1.0);
}

void fragment() {
	vec2 size = max(rect_size, vec2(4.0));
	vec2 p = UV * size;
	float aa = clamp(max(fwidth(UV.x) * size.x, fwidth(UV.y) * size.y), 0.2, 2.0);

	// Fold into nearest corner quadrant (1x1 cell, all 4 cardinal edges active)
	bool left = p.x < size.x * 0.5;
	bool top = p.y < size.y * 0.5;
	float x = max(left ? p.x : size.x - p.x, 0.5 * aa);
	float y = max(top ? p.y : size.y - p.y, 0.5 * aa);

	// Inset background fill
	float fx = box_profile(x, fill_inset, FAR, aa);
	float fy = box_profile(y, fill_inset, FAR, aa);
	float fill_mask = fx * fy;

	// Hairline border and corner L-brackets (logical thickness stays fixed in rect_size units)
	float ri = rule_inset;
	float half_w = max(border_px - 1.0, 0.0) * 0.5;
	float rlo = ri - half_w;
	float rhi = ri + half_w;
	float rx = box_profile(x, rlo, rhi, aa);
	float ry = box_profile(y, rlo, rhi, aa);

	float rule_mask = max(ry * box_profile(x, rlo, FAR, aa), rx * box_profile(y, rlo, FAR, aa));
	float clen = min(corner_len, min(size.x, size.y) * 0.35);
	float bracket_mask = max(ry * box_profile(x, rlo, ri + clen, aa), rx * box_profile(y, rlo, ri + clen, aa));

	// Subtle top-bar & micro-scanline accent inside the fill
	float top_bar = box_profile(p.y, fill_inset + 0.5, fill_inset + 0.5 + top_bar_px, aa) * fx;
	float scan = 1.0 - scanline_strength * (0.5 + 0.5 * sin(p.y * 2.0943951));

	vec3 fill_rgb = mix(bg_color.rgb * scan, accent_color.rgb, top_bar * 0.24);
	float fill_a = fill_mask * bg_color.a;

	float edge_rule = clamp(rule_mask - bracket_mask, 0.0, 1.0) * rule_alpha * border_color.a;
	float edge_bracket = bracket_mask * bracket_alpha * accent_color.a;

	vec3 rgb = fill_rgb * fill_a;
	float alpha = fill_a;

	rgb = border_color.rgb * edge_rule + rgb * (1.0 - edge_rule);
	alpha = edge_rule + alpha * (1.0 - edge_rule);

	rgb = accent_color.rgb * edge_bracket + rgb * (1.0 - edge_bracket);
	alpha = edge_bracket + alpha * (1.0 - edge_bracket);

	COLOR = vec4(rgb, clamp(alpha, 0.0, 1.0));
}
