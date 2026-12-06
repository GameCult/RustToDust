shader_type canvas_item;
render_mode blend_mix;

// Forward+ Vulkan post-tonemap temporal film grain (CanvasLayer Layer=5 < Hud Layer=10).
// Runs strictly after AgX tonemapping & normalized additive bloom so HUD text stays razor-sharp.

uniform sampler2D screen_tex : hint_screen_texture, filter_nearest;
uniform float grain_strength : hint_range(0.0, 0.1) = 0.018;
uniform float post_gamma : hint_range(0.5, 2.5) = 1.32;

float interleaved_gradient_noise(vec2 frag_xy, float frame_idx) {
	vec2 p = frag_xy + vec2(frame_idx * 17.0, frame_idx * 31.0);
	return fract(52.9829189 * fract(dot(p, vec2(0.06711056, 0.00583715))));
}

void fragment() {
	vec4 src = texture(screen_tex, SCREEN_UV);
	vec3 graded = pow(max(src.rgb, vec3(0.0)), vec3(post_gamma));
	float frame_idx = mod(floor(fract(TIME * 0.001) * 60000.0), 64.0);
	float n = interleaved_gradient_noise(FRAGCOORD.xy, frame_idx);

	float luma = dot(graded, vec3(0.2126, 0.7152, 0.0722));
	float midtone_weight = smoothstep(0.02, 0.18, luma) * (1.0 - 0.65 * smoothstep(0.65, 1.0, luma));
	vec3 grained = clamp(graded + vec3((n - 0.5) * 2.0 * grain_strength * midtone_weight), vec3(0.0), vec3(1.0));

	COLOR = vec4(grained, src.a);
}
