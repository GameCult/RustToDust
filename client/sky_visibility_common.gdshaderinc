// Shared 2.5D Heightfield Sky-Visibility + Dynamic Sun-Facing Facade Bounce GI (Cut 35a).
// Consumed by sion_building.gdshader, sion_building_intact.gdshader, urban_street.gdshader, and terrain_surface.gdshader.
// Active strictly when !SdfgiEnabled (rtd_sky_vis_params.w > 0.0); 0 ALU/tap cost when SDFGI is On.

global uniform sampler2D rtd_sky_vis_map; // RGBA8: (sin_E, sin_W, sin_S, sin_N)
global uniform sampler2D rtd_h_occ_map;   // R16F 6-mip max-height pyramid
global uniform vec4 rtd_sky_vis_params;   // x=-halfMap, y=1/mapSize, z=texelSizeM, w=strength (0 when SDFGI On)
global uniform vec4 rtd_sun_bounce_dir;   // xyz=liveSunDir, w=sunBounceStrength (0 at night / overcast / SDFGI)
global uniform vec3 rtd_sun_bounce_color; // map-calibrated warm facade bounce tint * sunColor

void apply_sky_visibility_and_bounce(
	vec3 wp,
	vec3 wn,
	vec3 albedo,
	float terrain_y,
	float base_ao,
	float base_ao_light_affect,
	out float out_ao,
	out float out_ao_light_affect,
	out vec3 out_bounce_gi
) {
	out_bounce_gi = vec3(0.0);
	float strength = rtd_sky_vis_params.w;
	if (strength <= 0.001) {
		out_ao = base_ao;
		out_ao_light_affect = base_ao_light_affect;
		return;
	}

	// 1. Offset vertical walls outward along wn.xz by 1.25 texels (2.5m) into the adjacent street air column.
	//    Horizontal ground/roofs have wn.xz ~ 0, so zero offset.
	vec2 sample_xz = wp.xz + wn.xz * (rtd_sky_vis_params.z * 1.25);
	vec2 uv = (sample_xz - vec2(rtd_sky_vis_params.x)) * rtd_sky_vis_params.y;

	// Smoothly fade out over the last 32m before playable arena edge (leaves outer Alps/Desert untouched).
	vec2 edge_d = min(uv, 1.0 - uv);
	float edge_fade = smoothstep(0.0, 32.0 * rtd_sky_vis_params.y, min(edge_d.x, edge_d.y));
	if (edge_fade <= 0.001) {
		out_ao = base_ao;
		out_ao_light_affect = base_ao_light_affect;
		return;
	}
	uv = clamp(uv, vec2(0.0), vec2(1.0));

	// 2. Tap 1: 4-cardinal ground-level horizon sines (E=+X, W=-X, S=+Z, N=-Z).
	vec4 s_horiz = textureLod(rtd_sky_vis_map, uv, 0.0);

	// 3. Tap 2: local ~16m neighborhood roofline height from H_occ mip 3.0.
	//    Scales horizon sines linearly to 0 as wp.y rises from terrain_y to hood_top_y (rooftops stay 1.0 unoccluded).
	float hood_top_y = textureLod(rtd_h_occ_map, uv, 3.0).r;
	float h_above = max(0.0, wp.y - terrain_y);
	float canyon_h = max(4.0, hood_top_y - terrain_y);
	float h_frac = clamp(h_above / canyon_h, 0.0, 1.0);
	vec4 s_eff = s_horiz * (1.0 - h_frac);

	// 4. Exact hemispherical quadrant weights for any normal wn (sum == 1.0):
	//    Floor (0,1,0) -> (0.25, 0.25, 0.25, 0.25); East wall (1,0,0) -> (0.50, 0.00, 0.25, 0.25).
	vec4 w_hemi = vec4(0.25) + 0.25 * vec4(wn.x, -wn.x, wn.z, -wn.z);

	// Lambert cosine law: horizontal floor blocks sin^2(theta); vertical wall faces horizon directly -> ~sin(theta).
	float wall_mask = 1.0 - smoothstep(0.25, 0.75, wn.y);
	vec4 blocked = mix(s_eff * s_eff, s_eff, wall_mask * 0.75);
	float sky_vis = clamp(1.0 - dot(w_hemi, blocked), 0.0, 1.0);

	// 5. Apply macro sky_vis strictly to indirect/ambient AO while preserving exact direct-light micro-AO.
	float macro_ao = mix(1.0, clamp(sky_vis, 0.18, 1.0), strength * edge_fade);
	float total_ao = clamp(base_ao * macro_ao, 0.12, 1.0);
	out_ao = total_ao;
	out_ao_light_affect = base_ao_light_affect * (1.0 - base_ao) / max(1e-4, 1.0 - total_ao);

	// 6. Dynamic Sun-Facing Facade Bounce GI (0 per-frame rebaking; gated to 0 at night / overcast / SDFGI):
	//    A blocker in direction d has a facade facing -d, sunlit by max(0, dot(-d, sun_dir.xz)).
	float bounce_gate = rtd_sun_bounce_dir.w * strength * edge_fade;
	if (bounce_gate > 0.005) {
		vec3 sdir = rtd_sun_bounce_dir.xyz;
		float sun_elev_w = smoothstep(0.03, 0.25, sdir.y);
		vec4 sun_lit = max(vec4(0.0), vec4(-sdir.x, sdir.x, -sdir.z, sdir.z)) * sun_elev_w;
		// Weight by opposing wall angular height (s_eff), receiver facing (w_hemi), and sunlit facade factor.
		float bounce_irrad = dot(w_hemi * s_eff, sun_lit) * bounce_gate * 0.14;
		out_bounce_gi = albedo * rtd_sun_bounce_color * bounce_irrad;
	}
}
