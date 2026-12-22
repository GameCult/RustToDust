shader_type spatial;
render_mode cull_back, depth_draw_opaque;

global uniform sampler3D rtd_flow_field;
global uniform vec3 rtd_flow_origin;
global uniform vec3 rtd_flow_inv_extent;

uniform sampler2D albedo_texture : source_color, filter_linear_mipmap, repeat_disable;
uniform sampler2D normal_texture : hint_normal, filter_linear_mipmap, repeat_disable;
uniform vec2 impostor_frames = vec2(6.0);
uniform float scale = 1.0;
uniform vec3 position_offset = vec3(0.0);
uniform float alpha_scissor_threshold : hint_range(0.0, 1.0) = 0.42;
uniform float albedo_gain : hint_range(0.5, 2.0) = 1.0;
uniform vec3 backlight = vec3(0.24, 0.30, 0.08);
uniform float backlight_strength = 0.45;
uniform vec3 inst_tint_cool = vec3(0.85, 0.96, 0.88);
uniform vec3 inst_tint_warm = vec3(1.04, 0.99, 0.76);
uniform float roughness : hint_range(0.0, 1.0) = 0.84;
uniform float specular : hint_range(0.0, 1.0) = 0.14;
uniform vec3 ambient_wind_dir = vec3(0.85, 0.04, -0.52);
uniform float ambient_wind_speed = 1.6;

varying vec2 uv_a;
varying vec2 uv_b;
varying vec2 uv_c;
varying flat vec2 frame_a;
varying flat vec2 frame_b;
varying flat vec2 frame_c;
varying flat vec3 normal_a;
varying flat vec3 normal_b;
varying flat vec3 normal_c;
varying flat vec3 weights;
varying flat float v_charred;
varying flat float v_inst_phase;
varying float v_crown_y;
varying vec3 v_world_pos;

vec2 hemi_octahedron_grid(vec3 direction) {
	direction.y = max(direction.y, 0.001);
	direction = normalize(direction);
	vec3 octahedron = direction / dot(direction, sign(direction));
	return vec2(octahedron.x + octahedron.z, octahedron.z - octahedron.x);
}

vec3 hemi_octahedron(vec2 coord) {
	vec3 direction = vec3(coord.x - coord.y, 0.0, -1.0 + coord.x + coord.y);
	direction.y = 1.0 - abs(direction.x) - abs(direction.z);
	return normalize(direction);
}

vec2 frame_uv(vec3 frame_direction, vec3 pivot_to_camera, vec3 vertex_to_camera) {
	vec3 up = abs(frame_direction.y) > 0.999 ? vec3(0.0, 0.0, 1.0) : vec3(0.0, 1.0, 0.0);
	vec3 plane_x = normalize(cross(frame_direction, up));
	vec3 plane_y = normalize(cross(plane_x, frame_direction));
	float t = dot(frame_direction, pivot_to_camera) / dot(frame_direction, vertex_to_camera);
	vec3 offset = vertex_to_camera * t - pivot_to_camera;
	return vec2(dot(plane_x, offset), dot(plane_y, offset)) / (2.0 * scale) + 0.5;
}

void vertex() {
	v_charred = INSTANCE_CUSTOM.r;
	v_inst_phase = INSTANCE_CUSTOM.g;
	v_crown_y = clamp(1.0 - UV.y, 0.0, 1.0);
	vec2 frames_minus_one = impostor_frames - 1.0;
	vec3 camera = (inverse(MODEL_MATRIX) * vec4(INV_VIEW_MATRIX[3].xyz, 1.0)).xyz;
	vec3 pivot_to_camera = camera * 10.0;
	vec3 view_direction = normalize(camera);

	vec2 grid = clamp((hemi_octahedron_grid(view_direction) + 1.0) * 0.5, 0.0, 1.0) * frames_minus_one;
	vec2 grid_fract = fract(grid);
	frame_a = floor(grid);
	frame_b = clamp(
		frame_a + (grid_fract.x > grid_fract.y ? vec2(1.0, 0.0) : vec2(0.0, 1.0)),
		vec2(0.0), frames_minus_one
	);
	frame_c = min(frame_a + 1.0, frames_minus_one);
	weights = vec3(
		min(1.0 - grid_fract.x, 1.0 - grid_fract.y),
		abs(grid_fract.x - grid_fract.y),
		min(grid_fract.x, grid_fract.y)
	);

	vec3 direction_a = hemi_octahedron(frame_a / frames_minus_one);
	vec3 direction_b = hemi_octahedron(frame_b / frames_minus_one);
	vec3 direction_c = hemi_octahedron(frame_c / frames_minus_one);
	normal_a = (MODELVIEW_MATRIX * vec4(direction_a, 0.0)).xyz;
	normal_b = (MODELVIEW_MATRIX * vec4(direction_b, 0.0)).xyz;
	normal_c = (MODELVIEW_MATRIX * vec4(direction_c, 0.0)).xyz;

	vec3 up = abs(view_direction.y) > 0.999 ? vec3(0.0, 0.0, -1.0) : vec3(0.0, 1.0, 0.0);
	vec3 right = normalize(cross(up, view_direction));
	vec3 down = normalize(cross(right, view_direction));
	vec2 corner = (UV * 2.0 - 1.0) * scale;
	vec3 offset = right * corner.x + down * corner.y;

	// Subtle top-crown sway synced to valley wind / rtd_flow_field
	float top_w = clamp(1.0 - UV.y, 0.0, 1.0);
	vec3 world_pos = (MODEL_MATRIX * vec4(offset + position_offset, 1.0)).xyz;
	v_world_pos = world_pos;
	float phase = INSTANCE_CUSTOM.g * 6.2831853 + dot(world_pos.xz, vec2(0.11, 0.17));
	float sway = sin(TIME * ambient_wind_speed + phase) * 0.22 * top_w * top_w;
	vec3 flow_uv = (world_pos - rtd_flow_origin) * rtd_flow_inv_extent;
	vec3 edge_fade = smoothstep(vec3(0.0), vec3(0.10), flow_uv) *
		smoothstep(vec3(1.0), vec3(0.90), flow_uv);
	float in_flow = edge_fade.x * edge_fade.y * edge_fade.z;
	vec3 local_flow = vec3(0.0);
	if (in_flow > 0.001) {
		vec4 fs = textureLod(rtd_flow_field, clamp(flow_uv, vec3(0.0), vec3(1.0)), 0.0);
		vec3 flow_local = (inverse(MODEL_MATRIX) * vec4(fs.rgb, 0.0)).xyz;
		local_flow = flow_local * ((0.04 + fs.a * 0.10) * in_flow * top_w);
	}
	vec3 amb_local_raw = (inverse(MODEL_MATRIX) * vec4(ambient_wind_dir, 0.0)).xyz;
	float amb_len = length(amb_local_raw);
	vec3 ambient_local = amb_len > 1e-5 ? amb_local_raw / amb_len : vec3(1.0, 0.0, 0.0);
	offset += ambient_local * (sway * mix(1.0, 0.5, in_flow)) + local_flow;

	vec3 vertex_to_camera = pivot_to_camera - offset;
	uv_a = frame_uv(direction_a, pivot_to_camera, vertex_to_camera);
	uv_b = frame_uv(direction_b, pivot_to_camera, vertex_to_camera);
	uv_c = frame_uv(direction_c, pivot_to_camera, vertex_to_camera);

	VERTEX = offset + position_offset;
	NORMAL = view_direction;
	TANGENT = -right;
	BINORMAL = -down;
}

vec2 atlas_uv(vec2 uv, vec2 frame, vec2 frame_size) {
	return clamp(frame_size * (frame + clamp(uv, 0.0, 1.0)), 0.0, 1.0);
}

vec3 unpack_normal(vec4 tex, vec3 tangent, vec3 binormal, vec3 normal) {
	vec3 n_raw = tex.xyz * 2.0 - 1.0;
	float n_len = length(n_raw);
	vec3 n = n_len > 1e-4 ? (n_raw / n_len) : vec3(0.0, 0.0, 1.0);
	vec3 world_n = tangent * n.x + binormal * n.y + normal * n.z;
	float w_len = length(world_n);
	return w_len > 1e-4 ? (world_n / w_len) : normal;
}

void fragment() {
	vec2 frame_size = 1.0 / impostor_frames;
	vec2 atlas_a = atlas_uv(uv_a, frame_a, frame_size);
	vec2 atlas_b = atlas_uv(uv_b, frame_b, frame_size);
	vec2 atlas_c = atlas_uv(uv_c, frame_c, frame_size);

	vec4 color = texture(albedo_texture, atlas_a) * weights.x
		+ texture(albedo_texture, atlas_b) * weights.y
		+ texture(albedo_texture, atlas_c) * weights.z;
	vec4 tex_a = texture(normal_texture, atlas_a);
	vec4 tex_b = texture(normal_texture, atlas_b);
	vec4 tex_c = texture(normal_texture, atlas_c);
	vec3 normal = unpack_normal(tex_a, TANGENT, BINORMAL, normal_a) * weights.x
		+ unpack_normal(tex_b, TANGENT, BINORMAL, normal_b) * weights.y
		+ unpack_normal(tex_c, TANGENT, BINORMAL, normal_c) * weights.z;

	float leaf_alpha = tex_a.a * weights.x + tex_b.a * weights.y + tex_c.a * weights.z;
	// Impostor albedo is baked natively linear with mix(1.0, COLOR.r, 0.38) crown AO; apply matching upper/lower grounding.
	vec3 inst_var = mix(inst_tint_cool, inst_tint_warm, fract(v_inst_phase * 7.31));
	float crown_ground = mix(0.84, 0.96, v_crown_y);
	vec3 base_col = max(color.rgb * albedo_gain * inst_var * crown_ground, vec3(0.0));
	vec3 char_col = vec3(dot(color.rgb, vec3(0.25)) * 0.22);
	ALBEDO = mix(base_col, char_col, clamp(v_charred, 0.0, 1.0));
	float norm_len = length(normal);
	NORMAL = norm_len > 1e-4 ? (normal / norm_len) : vec3(0.0, 1.0, 0.0);
	AO = mix(0.38, 1.0, v_crown_y);
	AO_LIGHT_AFFECT = 0.52;
	// Analytical wrap-transmission BACKLIGHT (evaluated in Forward+ light loop; zero screen-space SSS pass).
	BACKLIGHT = mix(ALBEDO * backlight * 0.85 * mix(0.45, 1.0, v_crown_y), vec3(0.0), clamp(v_charred, 0.0, 1.0)) * leaf_alpha * backlight_strength;
	ROUGHNESS = roughness;
	SPECULAR = specular;
	float cam_dist = length(INV_VIEW_MATRIX[3].xyz - v_world_pos);
	float mip_boost = 1.0 + smoothstep(60.0, 450.0, cam_dist) * 0.25;
	ALPHA = clamp(color.a * mip_boost, 0.0, 1.0);
	ALPHA_SCISSOR_THRESHOLD = alpha_scissor_threshold;
}
