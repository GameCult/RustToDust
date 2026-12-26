shader_type spatial;
render_mode blend_mix, depth_draw_never, depth_test_disabled, cull_front;

// Forward+ Vulkan screen-space depth-projected Parallax Occlusion Mapping (POM) decal shader
// for MultiMeshInstance3D unit cubes ([-0.5, 0.5]^3).
// Renders combat impacts, craters, scorch marks, hatches, and stencils in 1 draw call;
// fragments discard cleanly outside the decal box bounds or against sky/empty air so
// decals never float when cover/walls are breached or destroyed.
//
// INSTANCE_CUSTOM layout:
//   x = tile_index  (0..15 in 4x4 trim-sheet atlas)
//   y = heat_glow   (0..1, incandescent glow on rolled rim & core of fresh combat hits)
//   z = opacity     (0..1)
//   w = depth_scale (default ~0.06 when 0)
//
// Atlas textures (assets/decals/):
//   albedo_tex : RGBA albedo + alpha mask
//   normal_tex : tangent-space normal map (+X right, +Y down, +Z out)
//   ormh_tex   : R=AO, G=Roughness, B=Metallic, A=Height (1.0=flush surface, 0.0=deep recess)

uniform sampler2D depth_tex : hint_depth_texture, filter_nearest, repeat_disable;
uniform sampler2D albedo_tex : source_color, filter_linear_mipmap, repeat_disable;
uniform sampler2D normal_tex : hint_normal, filter_linear_mipmap, repeat_disable;
uniform sampler2D ormh_tex : filter_linear_mipmap, repeat_disable;

uniform bool use_instance_custom = true;
uniform float fallback_tile_index : hint_range(0.0, 15.0) = 0.0;
uniform float fallback_heat_glow : hint_range(0.0, 1.0) = 0.0;
uniform float fallback_opacity : hint_range(0.0, 1.0) = 1.0;
uniform float default_depth_scale : hint_range(0.0, 0.25) = 0.06;
uniform float normal_depth : hint_range(0.0, 3.0) = 1.15;
uniform float heat_emission_energy : hint_range(0.0, 10.0) = 2.6;

varying flat vec4 v_custom;
varying flat vec3 v_inv_r0;
varying flat vec3 v_inv_r1;
varying flat vec3 v_inv_r2;
varying flat vec3 v_box_origin;
varying flat vec3 v_box_x;
varying flat vec3 v_box_y;
varying flat vec3 v_box_z;

void vertex() {
	if (use_instance_custom) {
		v_custom = INSTANCE_CUSTOM;
	} else {
		v_custom = vec4(fallback_tile_index, fallback_heat_glow, fallback_opacity, default_depth_scale);
	}

	vec3 c0 = MODEL_MATRIX[0].xyz;
	vec3 c1 = MODEL_MATRIX[1].xyz;
	vec3 c2 = MODEL_MATRIX[2].xyz;
	vec3 r0 = cross(c1, c2);
	vec3 r1 = cross(c2, c0);
	vec3 r2 = cross(c0, c1);
	float det = dot(c0, r0);
	float inv_det = abs(det) > 1e-12 ? (1.0 / det) : 0.0;

	v_inv_r0 = r0 * inv_det;
	v_inv_r1 = r1 * inv_det;
	v_inv_r2 = r2 * inv_det;
	v_box_origin = MODEL_MATRIX[3].xyz;

	float l0 = length(c0);
	float l1 = length(c1);
	float l2 = length(c2);
	v_box_x = l0 > 1e-6 ? (c0 / l0) : vec3(1.0, 0.0, 0.0);
	v_box_y = l1 > 1e-6 ? (c1 / l1) : vec3(0.0, 1.0, 0.0);
	v_box_z = l2 > 1e-6 ? (c2 / l2) : vec3(0.0, 0.0, 1.0);
}

void fragment() {
	const int POM_STEPS = 6;
	const float CELL_SIZE = 0.25;

	float raw_depth = textureLod(depth_tex, SCREEN_UV, 0.0).r;
	vec4 clip_pos = vec4(SCREEN_UV * 2.0 - 1.0, raw_depth, 1.0);
	vec4 view_pos = INV_PROJECTION_MATRIX * clip_pos;
	float safe_w = abs(view_pos.w) > 1e-6 ? view_pos.w : (view_pos.w >= 0.0 ? 1e-6 : -1e-6);
	vec3 view_xyz = view_pos.xyz / safe_w;
	vec3 world_pos = (INV_VIEW_MATRIX * vec4(view_xyz, 1.0)).xyz;

	vec3 rel = world_pos - v_box_origin;
	vec3 local_pos = vec3(dot(v_inv_r0, rel), dot(v_inv_r1, rel), dot(v_inv_r2, rel));
	vec2 base_uv = vec2(local_pos.x + 0.5, 0.5 - local_pos.y);

	// Hoist screen-space derivatives above any non-uniform discard (Vulkan SPIR-V quad-lane safety)
	vec3 d_world_dx = dFdx(world_pos);
	vec3 d_world_dy = dFdy(world_pos);
	vec2 d_uv_dx = clamp(dFdx(base_uv * CELL_SIZE), vec2(-0.08), vec2(0.08));
	vec2 d_uv_dy = clamp(dFdy(base_uv * CELL_SIZE), vec2(-0.08), vec2(0.08));

	// Sky / invalid projection / outside projected decal box bounds -> discard cleanly (0% floating decals)
	if (raw_depth <= 1e-6 || abs(view_pos.w) <= 1e-6) {
		discard;
	}
	if (abs(local_pos.x) > 0.5 || abs(local_pos.y) > 0.5 || abs(local_pos.z) > 0.5) {
		discard;
	}

	vec3 to_cam = CAMERA_POSITION_WORLD - world_pos;
	float cam_dist = length(to_cam);
	vec3 view_dir_w = cam_dist > 1e-5 ? (to_cam / cam_dist) : v_box_z;

	// Reconstruct world surface normal from depth derivatives, falling back to box normal on silhouette jumps
	float max_step = max(length(d_world_dx), length(d_world_dy));
	float edge_limit = max(0.35, cam_dist * 0.05);
	vec3 raw_n = cross(d_world_dy, d_world_dx);
	float raw_n2 = dot(raw_n, raw_n);
	vec3 surf_n = v_box_z;
	if (raw_n2 > 1e-12 && max_step < edge_limit) {
		surf_n = raw_n * inversesqrt(raw_n2);
		if (dot(surf_n, view_dir_w) < 0.0) {
			surf_n = -surf_n;
		}
	}

	// Grazing-angle and back-face rejection so decals never smear across perpendicular walls
	float normal_align = dot(surf_n, v_box_z);
	if (normal_align < 0.25) {
		discard;
	}
	float normal_fade = smoothstep(0.25, 0.45, normal_align);
	float depth_fade = 1.0 - smoothstep(0.36, 0.50, abs(local_pos.z));

	float tile_idx = floor(clamp(v_custom.x + 0.5, 0.0, 15.0));
	float heat_glow = clamp(v_custom.y, 0.0, 1.0);
	float opacity = clamp(v_custom.z, 0.0, 1.0);
	float depth_scale = v_custom.w > 0.0001 ? v_custom.w : default_depth_scale;

	float col_idx = mod(tile_idx, 4.0);
	float row_idx = floor(tile_idx * 0.25);
	vec2 cell_origin = vec2(col_idx, row_idx) * CELL_SIZE;

	// Soft outer edge fade on projected decal UV
	float edge_fade = smoothstep(0.0, 0.04, base_uv.x)
		* smoothstep(1.0, 0.96, base_uv.x)
		* smoothstep(0.0, 0.04, base_uv.y)
		* smoothstep(1.0, 0.96, base_uv.y);

	// Tangent-space view ray in decal box space (t = +X, b = -Y/+V, n = +Z)
	vec3 t_dir = v_box_x;
	vec3 b_dir = -v_box_y;
	vec3 n_dir = v_box_z;
	vec3 view_ts = normalize(vec3(dot(view_dir_w, t_dir), dot(view_dir_w, b_dir), dot(view_dir_w, n_dir)));

	// Clamp grazing Z so oblique rays stay well-behaved without sliding out of the tile
	float vz = max(view_ts.z, 0.22);
	vec2 p_dir = -(view_ts.xy / vz) * depth_scale;

	// 6 linear POM steps from surface (layer_depth=0, height=1) into recess (layer_depth=1, height=0)
	float step_size = 1.0 / float(POM_STEPS);
	vec2 delta_uv = p_dir * step_size;

	vec2 cur_uv = base_uv;
	float cur_layer_depth = 0.0;
	float cur_tex_depth = 1.0 - textureLod(ormh_tex, cell_origin + clamp(cur_uv, 0.002, 0.998) * CELL_SIZE, 0.0).a;

	vec2 prev_uv = cur_uv;
	float prev_layer_depth = cur_layer_depth;
	float prev_tex_depth = cur_tex_depth;

	for (int i = 0; i < POM_STEPS; i++) {
		if (cur_layer_depth >= cur_tex_depth) {
			break;
		}
		prev_uv = cur_uv;
		prev_layer_depth = cur_layer_depth;
		prev_tex_depth = cur_tex_depth;

		cur_uv += delta_uv;
		cur_layer_depth += step_size;
		cur_tex_depth = 1.0 - textureLod(ormh_tex, cell_origin + clamp(cur_uv, 0.002, 0.998) * CELL_SIZE, 0.0).a;
	}

	// 1 secant interpolation step
	float after_d = cur_tex_depth - cur_layer_depth;
	float before_d = prev_tex_depth - prev_layer_depth;
	float denom = after_d - before_d;
	float weight = abs(denom) > 1e-5 ? clamp(after_d / denom, 0.0, 1.0) : 0.0;
	vec2 final_uv = mix(cur_uv, prev_uv, weight);

	// Discard cleanly outside tile bounds so adjacent atlas cells never bleed
	if (final_uv.x < 0.002 || final_uv.x > 0.998 || final_uv.y < 0.002 || final_uv.y > 0.998) {
		discard;
	}

	vec2 atlas_uv = cell_origin + final_uv * CELL_SIZE;
	vec4 alb = textureGrad(albedo_tex, atlas_uv, d_uv_dx, d_uv_dy);
	vec3 nrm_sample = textureGrad(normal_tex, atlas_uv, d_uv_dx, d_uv_dy).rgb;
	vec4 ormh = textureGrad(ormh_tex, atlas_uv, d_uv_dx, d_uv_dy);

	float out_alpha = alb.a * edge_fade * depth_fade * normal_fade * opacity;
	if (out_alpha < 0.015) {
		discard;
	}

	// Perturb the reconstructed surface normal in decal tangent space so lighting/POM follow real geometry
	vec3 t_surf = t_dir - surf_n * dot(surf_n, t_dir);
	float t_len2 = dot(t_surf, t_surf);
	t_surf = t_len2 > 1e-6 ? (t_surf * inversesqrt(t_len2)) : t_dir;
	vec3 b_surf = b_dir - surf_n * dot(surf_n, b_dir);
	float b_len2 = dot(b_surf, b_surf);
	b_surf = b_len2 > 1e-6 ? (b_surf * inversesqrt(b_len2)) : b_dir;
	vec2 nm_xy = nrm_sample.xy * 2.0 - 1.0;
	float nm_z = sqrt(max(0.0, 1.0 - dot(nm_xy, nm_xy)));
	vec3 pert_w = normalize(t_surf * nm_xy.x + b_surf * nm_xy.y + surf_n * nm_z);
	vec3 final_n_w = normalize(mix(surf_n, pert_w, clamp(normal_depth, 0.0, 2.0)));

	// Shade at the reconstructed wall/armor position (not the back face of the decal box)
	LIGHT_VERTEX = view_xyz;
	NORMAL = normalize((VIEW_MATRIX * vec4(final_n_w, 0.0)).xyz);

	// Emissive rim & molten crater mask: metallic armor hits (tiles 12..14) + fresh blast craters/scorch bowls (tiles 11 & 15)
	float is_armor_combat = step(11.5, tile_idx) * step(tile_idx, 14.5);
	float is_ground_crater = step(10.5, tile_idx) * step(tile_idx, 11.5) + step(14.5, tile_idx) * step(tile_idx, 15.5);
	float metal_gate = smoothstep(0.35, 0.75, ormh.b);
	// Rolled metallic lip & crater wall glow hot while keeping pitch-black bore contrast
	float rim_band = smoothstep(0.94, 0.50, ormh.a) * smoothstep(0.08, 0.55, ormh.b);
	float bore_inner_ring = smoothstep(0.35, 0.10, ormh.a) * smoothstep(0.01, 0.16, ormh.a);
	float armor_mask = clamp((rim_band * 1.15 + bore_inner_ring * 0.45) * is_armor_combat * metal_gate, 0.0, 1.0);
	// Ground blast crater rim cools nonlinearly from molten orange rim down to dark cherry embers
	float ground_rim = smoothstep(0.92, 0.56, ormh.a) * smoothstep(0.18, 0.52, ormh.a);
	float ground_mask = clamp(ground_rim * 0.92 * is_ground_crater, 0.0, 1.0);
	float hot_mask = max(armor_mask, ground_mask);
	float hot_intensity = clamp(heat_glow * hot_mask, 0.0, 1.0);
	// Nonlinear blackbody cooling ramp (T^4-like): deep cherry -> molten orange -> white-gold
	float t2 = hot_intensity * hot_intensity;
	vec3 cherry = vec3(0.75, 0.08, 0.008);
	vec3 orange = vec3(1.0, 0.36, 0.04);
	vec3 gold = vec3(1.0, 0.78, 0.34);
	vec3 hot_col = hot_intensity < 0.5
		? mix(cherry, orange, hot_intensity * 2.0)
		: mix(orange, gold, (hot_intensity - 0.5) * 2.0);

	ALBEDO = alb.rgb;
	ALPHA = out_alpha;
	AO = ormh.r;
	AO_LIGHT_AFFECT = 0.85;
	ROUGHNESS = clamp(ormh.g, 0.12, 0.98);
	METALLIC = clamp(ormh.b, 0.0, 1.0);
	EMISSION = hot_col * ((hot_intensity * 0.55 + t2 * 0.45) * heat_emission_energy);
}
