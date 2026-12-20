shader_type canvas_item;
render_mode blend_mix;

// Forward+ Vulkan post-tonemap AMD FidelityFX RCAS sharpen + temporal film grain
// (CanvasLayer Layer=5 < Hud Layer=10).
// Runs strictly after TAA resolve, AgX tonemapping & normalized additive bloom so HUD text stays razor-sharp.

uniform sampler2D screen_tex : hint_screen_texture, filter_nearest;
uniform float grain_strength : hint_range(0.0, 0.1) = 0.018;
uniform float rcas_sharpness : hint_range(0.0, 1.0) = 0.30;

float interleaved_gradient_noise(vec2 frag_xy, float frame_idx) {
	vec2 p = frag_xy + vec2(frame_idx * 17.0, frame_idx * 31.0);
	return fract(52.9829189 * fract(dot(p, vec2(0.06711056, 0.00583715))));
}

// Single-pass 5-tap AMD FidelityFX Robust Contrast Adaptive Sharpening (RCAS).
// Operates in display space directly after TAA + AgX with noise suppression and clipping protection.
vec3 apply_rcas(sampler2D tex, vec2 uv, vec2 px, float sharpness) {
	vec3 e = texture(tex, uv).rgb;
	if (sharpness <= 0.001) {
		return e;
	}
	vec3 b = texture(tex, uv + vec2(0.0, -px.y)).rgb;
	vec3 d = texture(tex, uv + vec2(-px.x, 0.0)).rgb;
	vec3 f = texture(tex, uv + vec2(px.x, 0.0)).rgb;
	vec3 h = texture(tex, uv + vec2(0.0, px.y)).rgb;

	float bL = b.b * 0.5 + (b.r * 0.5 + b.g);
	float dL = d.b * 0.5 + (d.r * 0.5 + d.g);
	float eL = e.b * 0.5 + (e.r * 0.5 + e.g);
	float fL = f.b * 0.5 + (f.r * 0.5 + f.g);
	float hL = h.b * 0.5 + (h.r * 0.5 + h.g);

	// Attenuate sharpening on high-frequency grain/dither spikes
	float nz = 0.25 * (bL + dL + fL + hL) - eL;
	float maxL = max(max(max(bL, dL), max(eL, fL)), hL);
	float minL = min(min(min(bL, dL), min(eL, fL)), hL);
	nz = clamp(abs(nz) / max(maxL - minL, 1e-4), 0.0, 1.0);
	nz = -0.5 * nz + 1.0;

	vec3 mn = min(min(min(b, d), min(f, h)), e);
	vec3 mx = max(max(max(b, d), max(f, h)), e);
	vec3 amp_min = mn / max(4.0 * mx, vec3(1e-4));
	vec3 amp_max = (1.0 - mx) / max(4.0 * (1.0 - mn), vec3(1e-4));
	vec3 lobe_bound = -min(amp_min, amp_max);
	float w_limit = max(lobe_bound.r, max(lobe_bound.g, lobe_bound.b));
	float peak_c = -1.0 / mix(12.0, 5.0, clamp(sharpness, 0.0, 1.0));
	float w = clamp(max(w_limit, peak_c), -0.1875, 0.0) * nz;
	return clamp((e + w * (b + d + f + h)) / (1.0 + 4.0 * w), vec3(0.0), vec3(1.0));
}

void fragment() {
	vec4 src = texture(screen_tex, SCREEN_UV);
	vec3 sharp = apply_rcas(screen_tex, SCREEN_UV, SCREEN_PIXEL_SIZE, rcas_sharpness);
	float frame_idx = mod(floor(fract(TIME * 0.001) * 60000.0), 64.0);
	float n = interleaved_gradient_noise(FRAGCOORD.xy, frame_idx);

	float luma = dot(sharp, vec3(0.2126, 0.7152, 0.0722));
	float midtone_weight = smoothstep(0.02, 0.18, luma) * (1.0 - 0.65 * smoothstep(0.65, 1.0, luma));
	vec3 grained = clamp(sharp + vec3((n - 0.5) * 2.0 * grain_strength * midtone_weight), vec3(0.0), vec3(1.0));

	COLOR = vec4(grained, src.a);
}
