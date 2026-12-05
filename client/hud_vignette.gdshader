shader_type canvas_item;
render_mode blend_mix;

// OpenGL 3.3 (gl_compatibility) fullscreen combat vignette for damage impact, low core HP, and thermal overheat.
uniform float damage_pulse : hint_range(0.0, 1.0) = 0.0;
uniform float low_core_ratio : hint_range(0.0, 1.0) = 0.0;
uniform float overheat_pulse : hint_range(0.0, 1.0) = 0.0;
uniform float time_sec = 0.0;

void fragment() {
	vec2 p = UV * 2.0 - vec2(1.0);
	float ellip_r = length(vec2(p.x * 0.88, p.y));
	float edge_mask = smoothstep(0.42, 1.18, ellip_r);
	float tight_edge = smoothstep(0.68, 1.24, ellip_r);

	float low_heartbeat = low_core_ratio * (0.55 + 0.45 * sin(time_sec * 5.2));
	float red_strength = clamp(damage_pulse * 0.82 + low_heartbeat * 0.48, 0.0, 0.92);

	float thermal_wave = 0.72 + 0.28 * sin(time_sec * 11.0 + UV.y * 16.0);
	float heat_strength = clamp(overheat_pulse * thermal_wave * 0.72, 0.0, 0.85);

	vec3 dmg_col = vec3(0.92, 0.14, 0.09);
	vec3 heat_col = vec3(0.98, 0.50, 0.10);

	float dmg_a = edge_mask * red_strength * 0.58;
	float heat_a = tight_edge * heat_strength * 0.52;

	float total_a = clamp(dmg_a + heat_a, 0.0, 0.78);
	vec3 rgb = (dmg_col * dmg_a + heat_col * heat_a) / max(dmg_a + heat_a, 0.0001);

	COLOR = vec4(rgb, total_a);
}
