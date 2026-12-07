# Offline Vulkan G-buffer + Atomic GLB Baker for Valere Fortress Masonry (Cut 18a-1).
# Builds the canonical 84-primitive 2.0m x 2.0m x 0.68m opus emplecton cell,
# exports valere_moellon_chunk.glb (12 indexed meshes) + assembly_recipe.json (84 primitives + bond graph),
# and bakes seamless periodic G-buffer PBR maps straight from the 3D primitives on Vulkan.
#
# Usage:
#   Godot_v4.7.2-stable_mono_win64_console.exe --rendering-driver vulkan --audio-driver Dummy --path client -s ../tools/materials/bake_wall_assembly.gd
extends SceneTree

const CELL_W: float = 2.0
const CELL_H: float = 2.0
const WALL_THICK: float = 0.68
const MORTAR_THICK: float = 0.018
const MORTAR_BOND_STRENGTH: float = 0.38
const COURSE_HEIGHTS: Array[float] = [0.26, 0.23, 0.27, 0.22, 0.25, 0.24, 0.28, 0.25]
const OUTER_COURSE_COUNTS: Array[int] = [4, 5, 4, 4, 5, 4, 4, 4] # sum = 34
const INNER_COURSE_COUNTS: Array[int] = [4, 4, 3, 4, 4, 4, 3, 4] # sum = 30
# Total = 34 outer + 30 inner + 20 blocage = 84 primitives

const BAKE_SHADER_CODE: String = """
shader_type spatial;
render_mode unshaded, cull_back, depth_draw_opaque;

uniform int bake_mode = 0; // 0=normal, 1=albedo(linear->srgb), 2=orm, 3=height_joint

varying vec3 v_world_pos;
varying vec3 v_world_normal;
varying vec4 v_col;

float hash31(vec3 p) {
	p = fract(p * vec3(0.1031, 0.1030, 0.0973));
	p += dot(p, p.yxz + 33.33);
	return fract((p.x + p.y) * p.z);
}

// Smooth quintic C2 value noise + exact analytic 3D gradient (zero finite-difference grid artifacts!)
vec4 noise3d_deriv(vec3 p) {
	vec3 i = floor(p);
	vec3 f = fract(p);
	vec3 f2 = f * f;
	vec3 u = f2 * f * (f * (f * 6.0 - 15.0) + 10.0);
	vec3 du = 30.0 * f2 * (f - 1.0) * (f - 1.0);

	float n000 = hash31(i + vec3(0.0, 0.0, 0.0));
	float n100 = hash31(i + vec3(1.0, 0.0, 0.0));
	float n010 = hash31(i + vec3(0.0, 1.0, 0.0));
	float n110 = hash31(i + vec3(1.0, 1.0, 0.0));
	float n001 = hash31(i + vec3(0.0, 0.0, 1.0));
	float n101 = hash31(i + vec3(1.0, 0.0, 1.0));
	float n011 = hash31(i + vec3(0.0, 1.0, 1.0));
	float n111 = hash31(i + vec3(1.0, 1.0, 1.0));

	float k0 = n000;
	float k1 = n100 - n000;
	float k2 = n010 - n000;
	float k3 = n001 - n000;
	float k4 = n000 - n100 - n010 + n110;
	float k5 = n000 - n010 - n001 + n011;
	float k6 = n000 - n100 - n001 + n101;
	float k7 = -n000 + n100 + n010 - n110 + n001 - n101 - n011 + n111;

	float val = k0 + k1*u.x + k2*u.y + k3*u.z + k4*u.x*u.y + k5*u.y*u.z + k6*u.z*u.x + k7*u.x*u.y*u.z;
	vec3 d = du * vec3(
		k1 + k4*u.y + k6*u.z + k7*u.y*u.z,
		k2 + k5*u.z + k4*u.x + k7*u.z*u.x,
		k3 + k6*u.x + k5*u.y + k7*u.x*u.y
	);
	return vec4(val, d);
}

// Strictly periodic C2 noise + exact XY derivative via toroidal 4D->3D projection on period_xy
vec3 periodic_fbm_xy(vec2 xy, float z_val, float period_xy, float freq_mul) {
	float k = (6.2831853 / period_xy) * freq_mul;
	float ax = xy.x * k;
	float ay = xy.y * k;
	float sx = sin(ax);
	float cx = cos(ax);
	float sy = sin(ay);
	float cy = cos(ay);

	vec3 p1 = vec3(sx * 2.1 + cy * 0.7, cx * 2.1 + sy * 0.7, z_val * 6.0 + sx * 0.5);
	vec4 n1 = noise3d_deriv(p1);
	vec3 dp1_dx = vec3(cx * 2.1, -sx * 2.1, cx * 0.5) * k;
	vec3 dp1_dy = vec3(-sy * 0.7, cy * 0.7, 0.0) * k;
	float gx1 = dot(n1.yzw, dp1_dx);
	float gy1 = dot(n1.yzw, dp1_dy);

	vec3 p2 = vec3(cy * 4.3 + sx * 1.1, sy * 4.3 + cx * 1.1, z_val * 11.0 + 3.7);
	vec4 n2 = noise3d_deriv(p2);
	vec3 dp2_dx = vec3(cx * 1.1, -sx * 1.1, 0.0) * k;
	vec3 dp2_dy = vec3(-sy * 4.3, cy * 4.3, 0.0) * k;
	float gx2 = dot(n2.yzw, dp2_dx);
	float gy2 = dot(n2.yzw, dp2_dy);

	return vec3(n1.x * 0.65 + n2.x * 0.35, gx1 * 0.65 + gx2 * 0.35, gy1 * 0.65 + gy2 * 0.35);
}

float srgb_to_linear_ch(float c) {
	return (c <= 0.04045) ? (c / 12.92) : pow((c + 0.055) / 1.055, 2.4);
}

vec3 srgb_to_linear_v3(vec3 c) {
	return vec3(srgb_to_linear_ch(c.r), srgb_to_linear_ch(c.g), srgb_to_linear_ch(c.b));
}

void vertex() {
	v_world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	v_world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	v_col = COLOR;
}

void fragment() {
	bool is_stone = v_col.r > 0.5;
	float vert_ao = clamp(v_col.g, 0.2, 1.0);
	float block_seed = v_col.b;
	float period_xy = max(0.5, v_col.a * 4.0);

	vec3 wp = v_world_pos;
	vec3 g_lo = periodic_fbm_xy(wp.xy, wp.z, period_xy, 2.0);
	vec3 g_mid = periodic_fbm_xy(wp.xy + vec2(0.31, 0.73), wp.z + 0.2, period_xy, 6.0);
	vec3 g_fine = periodic_fbm_xy(wp.xy + vec2(0.17, 0.43), wp.z + 0.5, period_xy, 14.0);
	vec3 g_grit = periodic_fbm_xy(wp.xy + vec2(0.61, 0.19), wp.z + 0.9, period_xy, 28.0);

	vec3 wn = normalize(v_world_normal);
	vec2 grad_xy = g_lo.yz * 0.10 + g_mid.yz * 0.25 + g_fine.yz * 0.40 + g_grit.yz * 0.25;
	float bump_amp = is_stone ? 0.0055 : 0.0028;
	vec3 micro_n = normalize(wn - vec3(grad_xy.x, grad_xy.y, 0.0) * bump_amp);
	micro_n.z = max(0.35, micro_n.z);
	micro_n = normalize(micro_n);

	vec3 alb_lin;
	float rough;
	float metal;
	if (is_stone) {
		// Valais schist/limestone matched to basilique_de_valere_daylight.jpg:
		// cohesive ±14% cool-slate <-> neutral limestone <-> warm buff (avoids 2m tiling hotspots)
		vec3 cool_schist = vec3(0.114, 0.116, 0.120);
		vec3 neutral_lime = vec3(0.142, 0.132, 0.116);
		vec3 warm_buff = vec3(0.168, 0.150, 0.124);
		float hue_pick = fract(block_seed * 7.13);
		vec3 block_base = (hue_pick < 0.50)
			? mix(cool_schist, neutral_lime, hue_pick / 0.50)
			: mix(neutral_lime, warm_buff, (hue_pick - 0.50) / 0.50);
		if (fract(block_seed * 19.37) > 0.84) {
			block_base *= mix(0.82, 0.90, fract(block_seed * 31.7));
		}
		// Crisp high-frequency limestone grain, fine mineral pores & subtle bedding
		float grain = g_mid.x * 0.35 + g_fine.x * 0.40 + g_grit.x * 0.25;
		float pit = smoothstep(0.72, 0.92, g_grit.x);
		float speck = smoothstep(0.70, 0.90, g_fine.x);
		alb_lin = block_base * mix(0.84, 1.16, grain) * mix(0.93, 1.05, g_lo.x);
		alb_lin = mix(alb_lin, alb_lin * 0.72, pit * 0.38);
		alb_lin = mix(alb_lin, alb_lin * 1.24 + vec3(0.016), speck * 0.26);
		alb_lin *= mix(0.76, 1.05, vert_ao);
		rough = clamp(0.84 + (g_fine.x - 0.5) * 0.10 - speck * 0.04, 0.78, 0.92);
		metal = 0.02;
	} else {
		// Bramois chaux air-lime mortar: pale dusty grey-buff lime-sand matrix
		vec3 mortar_base = vec3(0.220, 0.202, 0.174);
		alb_lin = mortar_base * mix(0.82, 1.14, g_fine.x) * mix(0.88, 1.10, g_grit.x);
		rough = clamp(0.96 + (g_grit.x - 0.5) * 0.03, 0.93, 0.99);
		metal = 0.00;
	}

	if (bake_mode == 1) {
		ALBEDO = alb_lin;
	} else if (bake_mode == 0) {
		vec3 enc_n = clamp(micro_n * 0.5 + 0.5, vec3(0.0), vec3(1.0));
		ALBEDO = srgb_to_linear_v3(enc_n);
	} else if (bake_mode == 2) {
		vec3 orm = vec3(vert_ao, rough, metal);
		ALBEDO = srgb_to_linear_v3(orm);
	} else {
		float h_norm = clamp((wp.z + 0.042) / 0.046, 0.0, 1.0);
		vec3 hj = vec3(h_norm, is_stone ? 1.0 : 0.0, is_stone ? block_seed : 0.0);
		ALBEDO = srgb_to_linear_v3(hj);
	}
}
"""

const AO_POST_SHADER_CODE: String = """
shader_type canvas_item;

uniform sampler2D albedo_tex : filter_nearest, repeat_enable;
uniform sampler2D orm_tex : filter_nearest, repeat_enable;
uniform sampler2D height_joint_tex : filter_nearest, repeat_enable;
uniform int out_mode = 0; // 0=albedo, 1=orm
uniform float tex_size = 512.0;
uniform float world_span = 2.0;
uniform float height_span_m = 0.046;

float srgb_to_linear_ch(float c) {
	return (c <= 0.04045) ? (c / 12.92) : pow((c + 0.055) / 1.055, 2.4);
}

float linear_to_srgb_ch(float c) {
	return (c <= 0.0031308) ? (c * 12.92) : (1.055 * pow(c, 1.0 / 2.4) - 0.055);
}

void fragment() {
	vec2 uv = UV;
	vec3 hj = texture(height_joint_tex, uv).rgb;
	float h_center = hj.r * height_span_m;
	float is_stone = hj.g;

	float occ = 0.0;
	const int DIRS = 16;
	const int STEPS = 4;
	float px = 1.0 / tex_size;
	for (int d = 0; d < DIRS; d++) {
		float ang = float(d) * (6.2831853 / float(DIRS));
		vec2 dir = vec2(cos(ang), sin(ang));
		float max_slope = 0.0;
		for (int s = 1; s <= STEPS; s++) {
			float rad_px = float(s) * 2.0;
			vec2 suv = uv + dir * rad_px * px;
			float hs = texture(height_joint_tex, suv).r * height_span_m;
			float dist_m = rad_px * px * world_span;
			float slope = (hs - h_center) / max(0.002, dist_m);
			max_slope = max(max_slope, slope);
		}
		occ += max_slope / (1.0 + max_slope);
	}
	float ao_horizon = clamp(1.0 - (occ / float(DIRS)) * 1.25, 0.14, 1.0);

	vec3 base_orm = texture(orm_tex, uv).rgb;
	float final_ao = clamp(min(base_orm.r, mix(ao_horizon, 1.0, 0.08)), 0.14, 1.0);

	if (out_mode == 1) {
		COLOR = vec4(final_ao, base_orm.g, base_orm.b, 1.0);
	} else {
		vec3 srgb_alb = texture(albedo_tex, uv).rgb;
		vec3 lin_alb = vec3(srgb_to_linear_ch(srgb_alb.r), srgb_to_linear_ch(srgb_alb.g), srgb_to_linear_ch(srgb_alb.b));
		float crevice_shade = mix(mix(0.20, 0.92, final_ao), mix(0.76, 1.0, final_ao), is_stone);
		lin_alb *= crevice_shade;
		COLOR = vec4(linear_to_srgb_ch(lin_alb.r), linear_to_srgb_ch(lin_alb.g), linear_to_srgb_ch(lin_alb.b), 1.0);
	}
}
"""

var _repo_root: String
var _out_dir: String
var _bake_shader: Shader
var _ao_shader: Shader


func _initialize() -> void:
	if DisplayServer.get_name() != "headless":
		DisplayServer.window_set_flag(DisplayServer.WINDOW_FLAG_NO_FOCUS, true)
		DisplayServer.window_set_flag(DisplayServer.WINDOW_FLAG_BORDERLESS, true)
		DisplayServer.window_set_position(Vector2i(-4000, -4000))
	call_deferred("_run_async")


func _run_async() -> void:
	if DisplayServer.get_name() == "headless":
		push_error("bake_wall_assembly.gd requires Vulkan rendering (--rendering-driver vulkan), not --headless.")
		quit(2)
		return

	var client_root := ProjectSettings.globalize_path("res://").simplify_path()
	_repo_root = client_root.path_join("..").simplify_path()
	_out_dir = _repo_root.path_join("assets/materials/valere_fortress_wall")
	DirAccess.make_dir_recursive_absolute(_out_dir)

	_bake_shader = Shader.new()
	_bake_shader.code = BAKE_SHADER_CODE
	_ao_shader = Shader.new()
	_ao_shader.code = AO_POST_SHADER_CODE

	# 1. Build 12 canonical indexed atomic meshes (Moellon_0..5, Boutisse_0..1, Blocage_0..3)
	var atomic_meshes := _build_all_atomic_meshes()
	_export_atomic_glb(atomic_meshes, _out_dir.path_join("valere_moellon_chunk.glb"))

	# 2. Build deterministic 84-primitive cell recipe + symmetric bond graph
	var recipe := _build_cell_recipe()
	var json_path := _out_dir.path_join("assembly_recipe.json")
	var jf := FileAccess.open(json_path, FileAccess.WRITE)
	if jf == null:
		push_error("Failed to open assembly_recipe.json for writing: %s" % json_path)
		quit(3)
		return
	jf.store_string(JSON.stringify(recipe))
	jf.close()

	# 3. Bake 512x512 seamless G-buffer sheets off the real 3D primitives (supersampled 1024 -> 512)
	var wall_maps := await _bake_wall_gbuffer(atomic_meshes, recipe)
	wall_maps["albedo"].save_png(_out_dir.path_join("albedo.png"))
	wall_maps["normal"].save_png(_out_dir.path_join("normal.png"))
	wall_maps["orm"].save_png(_out_dir.path_join("orm.png"))
	wall_maps["height_joint"].save_png(_out_dir.path_join("height_joint.png"))

	# 4. Bake 256x256 seamless blocage rubble core sheets off Blocage_0..3 (supersampled 512 -> 256)
	var blocage_maps := await _bake_blocage_gbuffer(atomic_meshes)
	blocage_maps["albedo"].save_png(_out_dir.path_join("blocage_albedo.png"))
	blocage_maps["normal"].save_png(_out_dir.path_join("blocage_normal.png"))
	blocage_maps["orm"].save_png(_out_dir.path_join("blocage_orm.png"))

	# 5. Self-verify seam continuity, flat normal calibration, and total disk budget
	var verify := _self_verify_outputs(wall_maps)
	var total_bytes := _compute_dir_bytes(_out_dir)
	print("VALERE_WALL_BAKED primitives=%d bonds=%d boundary_links=%d bytes=%d (%.3f MiB) seam_max=%.4f flat_norm=(%d,%d,%d) dir=%s" % [
		recipe["primitives"].size(),
		recipe["bonds"].size(),
		recipe["boundaryLinks"].size(),
		total_bytes,
		float(total_bytes) / (1024.0 * 1024.0),
		verify["max_seam"],
		verify["flat_norm_r"], verify["flat_norm_g"], verify["flat_norm_b"],
		_out_dir
	])
	if total_bytes > 1572864:
		push_error("Budget exceeded: %d bytes > 1.50 MiB (1572864 B)" % total_bytes)
		quit(4)
		return
	quit(0)


# ---------------------------------------------------------------------------
# Atomic 3D Mesh Builders (canonical unit [-0.5, +0.5]^3)
# ---------------------------------------------------------------------------

func _build_all_atomic_meshes() -> Dictionary:
	var out := {}
	for i in 6:
		out["Moellon_%d" % i] = _build_stone_mesh(1000 + i * 97, false)
	for i in 2:
		out["Boutisse_%d" % i] = _build_stone_mesh(2000 + i * 131, true)
	for i in 4:
		out["Blocage_%d" % i] = _build_blocage_mesh(3000 + i * 173)
	return out


func _hash3(p: Vector3, seed_val: int) -> float:
	var x := p.x * 12.9898 + p.y * 78.233 + p.z * 37.719 + float(seed_val) * 0.137
	return fposmod(sin(x) * 43758.5453, 1.0)


func _build_stone_mesh(seed_val: int, is_boutisse: bool) -> ArrayMesh:
	var rng := RandomNumberGenerator.new()
	rng.seed = seed_val

	# Crisp quarry-dressed angular limestone block (~124 indexed triangles, closed watertight manifold)
	# Outer chamfered ring bevels tightly (~1.5cm) while main split face remains planar quarry-cleaved (never pillowy!).
	var nx := 4
	var ny := 3
	var nz := 2

	var plane_nx := rng.randf_range(-0.14, 0.14)
	var plane_ny := rng.randf_range(-0.14, 0.14)
	var chip_corner := Vector3(
		1.0 if rng.randf() > 0.5 else -1.0,
		1.0 if rng.randf() > 0.5 else -1.0,
		1.0
	)
	var chip_strength := rng.randf_range(0.010, 0.020) if is_boutisse else rng.randf_range(0.018, 0.036)

	var warp_vertex := func(v: Vector3) -> Vector3:
		var p := v
		var ax := absf(p.x)
		var ay := absf(p.y)
		var az := absf(p.z)
		# Crisp narrow chamfer around edges (tight 1.5cm perimeter bevel; subtle on Boutisse so no hex shape)
		var edge_x := maxf(0.0, ax - 0.44) / 0.06
		var edge_y := maxf(0.0, ay - 0.43) / 0.07
		var edge_z := maxf(0.0, az - 0.42) / 0.08
		var rim_x := 0.016 if is_boutisse else 0.026
		var rim_y := 0.020 if is_boutisse else 0.030
		p.x *= (1.0 - rim_x * clampf(edge_y + edge_z, 0.0, 1.3))
		p.y *= (1.0 - rim_y * clampf(edge_x + edge_z, 0.0, 1.3))
		p.z *= (1.0 - 0.026 * clampf(edge_x + edge_y, 0.0, 1.3))

		# Planar split-face cleavage on front (+Z) and back (-Z)
		if p.z > 0.1:
			var slope := (p.x * plane_nx + p.y * plane_ny) * 0.035
			var perim := maxf(edge_x, edge_y)
			var bevel_drop := perim * 0.020
			p.z = clampf(p.z - 0.010 - bevel_drop + slope, -0.5, 0.5)
		elif p.z < -0.1:
			p.z = clampf(p.z + 0.012, -0.5, 0.5)

		if signf(v.x) == chip_corner.x and signf(v.y) == chip_corner.y and v.z > 0.25:
			if ax > 0.40 and ay > 0.40:
				p.x -= chip_corner.x * chip_strength
				p.y -= chip_corner.y * chip_strength
				p.z -= chip_strength * 0.40

		if ax < 0.49 and ay < 0.49:
			p.x += (_hash3(v * 5.7 + Vector3(1.1, 0.0, 0.0), seed_val) - 0.5) * 0.012
			p.y += (_hash3(v * 5.7 + Vector3(0.0, 2.3, 0.0), seed_val) - 0.5) * 0.012
		return p.clamp(Vector3(-0.5, -0.5, -0.5), Vector3(0.5, 0.5, 0.5))

	var st := SurfaceTool.new()
	st.begin(Mesh.PRIMITIVE_TRIANGLES)

	var emit_face_cw := func(origin: Vector3, u_axis: Vector3, v_axis: Vector3, su: int, sv: int, is_front: bool) -> void:
		for iy in sv:
			for ix in su:
				var u0 := float(ix) / float(su)
				var u1 := float(ix + 1) / float(su)
				var v0 := float(iy) / float(sv)
				var v1 := float(iy + 1) / float(sv)

				var r00 := origin + u_axis * u0 + v_axis * v0
				var r10 := origin + u_axis * u1 + v_axis * v0
				var r11 := origin + u_axis * u1 + v_axis * v1
				var r01 := origin + u_axis * u0 + v_axis * v1

				var p00: Vector3 = warp_vertex.call(r00)
				var p10: Vector3 = warp_vertex.call(r10)
				var p11: Vector3 = warp_vertex.call(r11)
				var p01: Vector3 = warp_vertex.call(r01)

				var emit_tri := func(a: Vector3, b: Vector3, c: Vector3, ra: Vector3, rb: Vector3, rc: Vector3) -> void:
					var face_n := (c - a).cross(b - a).normalized()
					var raw_pts := [ra, rb, rc]
					var pts := [a, b, c]
					for k in 3:
						var pt: Vector3 = pts[k]
						var rpt: Vector3 = raw_pts[k]
						var n := face_n
						if is_front:
							# Crisp planar quarry face with narrow 1cm perimeter chamfer (never pillowy cushions!)
							var bx := clampf((absf(rpt.x) - 0.44) / 0.06, 0.0, 1.0)
							var by := clampf((absf(rpt.y) - 0.43) / 0.07, 0.0, 1.0)
							var edge_n := Vector3(
								signf(rpt.x) * bx * 0.20 - plane_nx * 0.18,
								signf(rpt.y) * by * 0.20 - plane_ny * 0.18,
								1.0
							).normalized()
							n = face_n.lerp(edge_n, 0.82).normalized()
						var ao := clampf(1.0 - maxf(absf(pt.x), absf(pt.y)) * 0.18, 0.82, 1.0)
						st.set_color(Color(1.0, ao, 0.5, 1.0))
						st.set_normal(n)
						st.set_uv(Vector2(pt.x + 0.5, 0.5 - pt.y))
						st.add_vertex(pt)

				if ((ix + iy + seed_val) & 1) == 0:
					emit_tri.call(p00, p01, p11, r00, r01, r11)
					emit_tri.call(p00, p11, p10, r00, r11, r10)
				else:
					emit_tri.call(p00, p01, p10, r00, r01, r10)
					emit_tri.call(p01, p11, p10, r01, r11, r10)

	emit_face_cw.call(Vector3(-0.5, -0.5,  0.5), Vector3(1, 0, 0),  Vector3(0, 1, 0),  nx, ny, true)
	emit_face_cw.call(Vector3( 0.5, -0.5, -0.5), Vector3(-1, 0, 0), Vector3(0, 1, 0),  nx, ny, false)
	emit_face_cw.call(Vector3(-0.5,  0.5,  0.5), Vector3(1, 0, 0),  Vector3(0, 0, -1), nx, nz, false)
	emit_face_cw.call(Vector3(-0.5, -0.5, -0.5), Vector3(1, 0, 0),  Vector3(0, 0, 1),  nx, nz, false)
	emit_face_cw.call(Vector3( 0.5, -0.5,  0.5), Vector3(0, 0, -1), Vector3(0, 1, 0),  nz, ny, false)
	emit_face_cw.call(Vector3(-0.5, -0.5, -0.5), Vector3(0, 0, 1),  Vector3(0, 1, 0),  nz, ny, false)

	st.index()
	return st.commit()


func _build_blocage_mesh(seed_val: int) -> ArrayMesh:
	var rng := RandomNumberGenerator.new()
	rng.seed = seed_val

	var st := SurfaceTool.new()
	st.begin(Mesh.PRIMITIVE_TRIANGLES)

	var offsets := [
		Vector3(0.0, 0.0, 0.0),
		Vector3(-0.20, 0.16, 0.12),
		Vector3(0.21, 0.14, -0.10),
		Vector3(-0.18, -0.19, -0.11),
		Vector3(0.19, -0.17, 0.14),
	]
	for ci in offsets.size():
		var c: Vector3 = offsets[ci] + Vector3(
			rng.randf_range(-0.05, 0.05),
			rng.randf_range(-0.05, 0.05),
			rng.randf_range(-0.05, 0.05)
		)
		var sx := rng.randf_range(0.20, 0.30) if ci > 0 else 0.32
		var sy := rng.randf_range(0.18, 0.28) if ci > 0 else 0.30
		var sz := rng.randf_range(0.18, 0.28) if ci > 0 else 0.30
		var rot := Basis.from_euler(Vector3(
			rng.randf_range(-0.7, 0.7),
			rng.randf_range(-0.7, 0.7),
			rng.randf_range(-0.7, 0.7)
		))
		_append_angular_spall(st, c, Vector3(sx, sy, sz), rot, seed_val + ci * 31)

	for extra in 2:
		var c2 := Vector3(
			rng.randf_range(-0.24, 0.24),
			rng.randf_range(-0.24, 0.24),
			rng.randf_range(-0.22, 0.22)
		)
		var rot2 := Basis.from_euler(Vector3(rng.randf_range(-1.2, 1.2), rng.randf_range(-1.2, 1.2), rng.randf_range(-1.2, 1.2)))
		_append_angular_spall(st, c2, Vector3(0.19, 0.16, 0.17), rot2, seed_val + 400 + extra * 53)

	st.index()
	return st.commit()


func _append_angular_spall(st: SurfaceTool, center: Vector3, half_ext: Vector3, rot: Basis, seed_val: int) -> void:
	var rng := RandomNumberGenerator.new()
	rng.seed = seed_val
	var jitter := func(v: Vector3) -> Vector3:
		var j := Vector3(
			rng.randf_range(-0.18, 0.18),
			rng.randf_range(-0.18, 0.18),
			rng.randf_range(-0.18, 0.18)
		)
		var p := center + rot * ((v + j) * half_ext)
		return p.clamp(Vector3(-0.5, -0.5, -0.5), Vector3(0.5, 0.5, 0.5))

	var c000: Vector3 = jitter.call(Vector3(-0.75, -0.75, -0.75))
	var c100: Vector3 = jitter.call(Vector3( 0.75, -0.75, -0.75))
	var c110: Vector3 = jitter.call(Vector3( 0.75,  0.75, -0.75))
	var c010: Vector3 = jitter.call(Vector3(-0.75,  0.75, -0.75))
	var c001: Vector3 = jitter.call(Vector3(-0.75, -0.75,  0.75))
	var c101: Vector3 = jitter.call(Vector3( 0.75, -0.75,  0.75))
	var c111: Vector3 = jitter.call(Vector3( 0.75,  0.75,  0.75))
	var c011: Vector3 = jitter.call(Vector3(-0.75,  0.75,  0.75))

	var px_p: Vector3 = jitter.call(Vector3( 1.0, 0.0, 0.0))
	var px_n: Vector3 = jitter.call(Vector3(-1.0, 0.0, 0.0))
	var py_p: Vector3 = jitter.call(Vector3(0.0,  1.0, 0.0))
	var py_n: Vector3 = jitter.call(Vector3(0.0, -1.0, 0.0))
	var pz_p: Vector3 = jitter.call(Vector3(0.0, 0.0,  1.0))
	var pz_n: Vector3 = jitter.call(Vector3(0.0, 0.0, -1.0))

	var spall_seed := rng.randf_range(0.15, 0.92)
	var emit_cw := func(a: Vector3, b: Vector3, c: Vector3) -> void:
		var n := (c - a).cross(b - a).normalized()
		for pt: Vector3 in [a, b, c]:
			var ao := clampf(0.75 + pt.length() * 0.4, 0.70, 1.0)
			st.set_color(Color(1.0, ao, spall_seed, 1.0))
			st.set_normal(n)
			st.set_uv(Vector2(pt.x + 0.5, 0.5 - pt.y))
			st.add_vertex(pt)

	emit_cw.call(pz_p, c001, c011); emit_cw.call(pz_p, c011, c111); emit_cw.call(pz_p, c111, c101); emit_cw.call(pz_p, c101, c001)
	emit_cw.call(pz_n, c100, c110); emit_cw.call(pz_n, c110, c010); emit_cw.call(pz_n, c010, c000); emit_cw.call(pz_n, c000, c100)
	emit_cw.call(px_p, c101, c111); emit_cw.call(px_p, c111, c110); emit_cw.call(px_p, c110, c100); emit_cw.call(px_p, c100, c101)
	emit_cw.call(px_n, c000, c010); emit_cw.call(px_n, c010, c011); emit_cw.call(px_n, c011, c001); emit_cw.call(px_n, c001, c000)
	emit_cw.call(py_p, c011, c010); emit_cw.call(py_p, c010, c110); emit_cw.call(py_p, c110, c111); emit_cw.call(py_p, c111, c011)
	emit_cw.call(py_n, c000, c001); emit_cw.call(py_n, c001, c101); emit_cw.call(py_n, c101, c100); emit_cw.call(py_n, c100, c000)


func _export_atomic_glb(meshes: Dictionary, glb_path: String) -> void:
	var root := Node3D.new()
	root.name = "valere_moellon_chunk"
	var order := [
		"Moellon_0", "Moellon_1", "Moellon_2", "Moellon_3", "Moellon_4", "Moellon_5",
		"Boutisse_0", "Boutisse_1",
		"Blocage_0", "Blocage_1", "Blocage_2", "Blocage_3",
	]
	for mname: String in order:
		var mi := MeshInstance3D.new()
		mi.name = mname
		mi.mesh = meshes[mname]
		root.add_child(mi)
		mi.owner = root

	var doc := GLTFDocument.new()
	doc.set_image_format("None")
	var state := GLTFState.new()
	var err := doc.append_from_scene(root, state)
	if err == OK:
		err = doc.write_to_filesystem(state, glb_path)
	root.free()
	if err != OK:
		push_error("Failed to export GLB '%s': %s" % [glb_path, error_string(err)])
		quit(5)


# ---------------------------------------------------------------------------
# 84-Primitive Cell Recipe + Symmetric Bond Graph
# ---------------------------------------------------------------------------

func _build_cell_recipe() -> Dictionary:
	var rng := RandomNumberGenerator.new()
	rng.seed = 1810451 # Valere BID 451

	var primitives: Array = []
	var y_cursor := 0.0
	var boutisse_targets := {
		"0_1": true,
		"2_2": true,
		"3_1": true,
		"5_2": true,
		"7_1": true,
	}

	# 1. Outer parement (34 blocks = 29 outer_moellon d in [-0.180, 0.000] + 5 boutisse d in [-0.490, 0.000])
	var boutisse_count := 0
	var boutisses: Array = []
	for c in COURSE_HEIGHTS.size():
		var ch: float = COURSE_HEIGHTS[c]
		var y_min := snappedf(y_cursor + MORTAR_THICK * 0.5, 0.0001)
		var y_max := snappedf(y_cursor + ch - MORTAR_THICK * 0.5, 0.0001)
		var count: int = OUTER_COURSE_COUNTS[c]
		var odd := (c % 2) == 1

		var raw_w: Array[float] = []
		var sum_w := 0.0
		for i in count:
			var w := rng.randf_range(0.36, 0.54) if count == 4 else rng.randf_range(0.31, 0.44)
			raw_w.append(w)
			sum_w += w
		var avail_u := CELL_W - float(count) * MORTAR_THICK
		var scale_w := avail_u / sum_w

		var u_start := (-0.21 + rng.randf_range(-0.02, 0.02)) if odd else (MORTAR_THICK * 0.5)
		var u_cursor := u_start
		for i in count:
			var bw := raw_w[i] * scale_w
			var u_min := snappedf(u_cursor, 0.0001)
			var u_max := snappedf(u_cursor + bw, 0.0001)
			u_cursor += bw + MORTAR_THICK

			var key := "%d_%d" % [c, i]
			var is_boutisse := boutisse_targets.has(key)
			var d_min := -0.490 if is_boutisse else -0.180
			var d_max := 0.000
			var variant := ("Boutisse_%d" % (boutisse_count % 2)) if is_boutisse else ("Moellon_%d" % rng.randi_range(0, 5))
			var role := "boutisse" if is_boutisse else "outer_moellon"
			var wraps_u := (u_min < 0.0) or (u_max > CELL_W)
			var pid := primitives.size()
			var prim := _make_primitive(
				pid, role, variant, c,
				u_min, u_max, y_min, y_max, d_min, d_max,
				wraps_u, wraps_u, rng
			)
			primitives.append(prim)
			if is_boutisse:
				boutisse_count += 1
				boutisses.append(prim)
		y_cursor += ch

	# 2. Inner parement (30 blocks staggered opposite outer leaf, strictly in d in [-0.680, -0.502])
	y_cursor = 0.0
	for c in COURSE_HEIGHTS.size():
		var ch: float = COURSE_HEIGHTS[c]
		var y_min := snappedf(y_cursor + MORTAR_THICK * 0.5, 0.0001)
		var y_max := snappedf(y_cursor + ch - MORTAR_THICK * 0.5, 0.0001)
		var count: int = INNER_COURSE_COUNTS[c]
		var odd := (c % 2) == 0

		var raw_w: Array[float] = []
		var sum_w := 0.0
		for i in count:
			var w := rng.randf_range(0.38, 0.54)
			raw_w.append(w)
			sum_w += w
		var avail_u := CELL_W - float(count) * MORTAR_THICK
		var scale_w := avail_u / sum_w

		var u_start := (-0.23 + rng.randf_range(-0.02, 0.02)) if odd else (MORTAR_THICK * 0.5)
		var u_cursor := u_start
		for i in count:
			var bw := raw_w[i] * scale_w
			var u_min := snappedf(u_cursor, 0.0001)
			var u_max := snappedf(u_cursor + bw, 0.0001)
			u_cursor += bw + MORTAR_THICK

			var d_min := -WALL_THICK
			var d_max := -0.502
			var variant := "Moellon_%d" % rng.randi_range(0, 5)
			var wraps_u := (u_min < 0.0) or (u_max > CELL_W)
			var pid := primitives.size()
			primitives.append(_make_primitive(
				pid, "inner_moellon", variant, c,
				u_min, u_max, y_min, y_max, d_min, d_max,
				wraps_u, wraps_u, rng
			))
		y_cursor += ch

	# 3. Internal blocage_rubble_core (20 disjoint clusters in 4 course-pair bands x 5 cols, d in [-0.490, -0.192])
	# Trimmed cleanly around Boutisses with >= 0.014m mortar clearance so 3D AABB overlap == 0.000mm everywhere.
	var band_y_bounds: Array[Vector2] = [
		Vector2(0.0, COURSE_HEIGHTS[0] + COURSE_HEIGHTS[1]),
		Vector2(COURSE_HEIGHTS[0] + COURSE_HEIGHTS[1], COURSE_HEIGHTS[0] + COURSE_HEIGHTS[1] + COURSE_HEIGHTS[2] + COURSE_HEIGHTS[3]),
		Vector2(COURSE_HEIGHTS[0] + COURSE_HEIGHTS[1] + COURSE_HEIGHTS[2] + COURSE_HEIGHTS[3], 2.0 - COURSE_HEIGHTS[6] - COURSE_HEIGHTS[7]),
		Vector2(2.0 - COURSE_HEIGHTS[6] - COURSE_HEIGHTS[7], 2.0),
	]
	var core_gap := 0.014
	var cols := 5
	var cell_bu := CELL_W / float(cols)
	for ry in band_y_bounds.size():
		var by0 := band_y_bounds[ry].x
		var by1 := band_y_bounds[ry].y
		var band_mid := 0.5 * (by0 + by1)
		for cx in cols:
			var u_min := snappedf(float(cx) * cell_bu + core_gap * 0.5, 0.0001)
			var u_max := snappedf(float(cx + 1) * cell_bu - core_gap * 0.5, 0.0001)
			var y_min := snappedf(by0 + core_gap * 0.5, 0.0001)
			var y_max := snappedf(by1 - core_gap * 0.5, 0.0001)

			for bt: Dictionary in boutisses:
				var bu0: float = bt["uMinM"] - core_gap
				var bu1: float = bt["uMaxM"] + core_gap
				var bty0: float = bt["yMinM"] - core_gap
				var bty1: float = bt["yMaxM"] + core_gap
				if u_max <= bu0 or u_min >= bu1 or y_max <= bty0 or y_min >= bty1:
					continue
				# Boutisse sits inside either the bottom course or top course of this 2-course band; trim to the clear half!
				var bt_mid := 0.5 * (float(bt["yMinM"]) + float(bt["yMaxM"]))
				if bt_mid < band_mid:
					y_min = snappedf(maxf(y_min, bty1), 0.0001)
				else:
					y_max = snappedf(minf(y_max, bty0), 0.0001)

			if y_max - y_min < 0.12:
				push_error("Blocage cluster (%d, %d) collapsed too small after boutisse clearance: y=[%.4f, %.4f]" % [ry, cx, y_min, y_max])
				quit(6)
				return {}

			var d_min := -0.490
			var d_max := -0.192
			var pid := primitives.size()
			primitives.append(_make_primitive(
				pid, "blocage", "Blocage_%d" % rng.randi_range(0, 3), ry * 2,
				u_min, u_max, y_min, y_max, d_min, d_max,
				false, false, rng
			))

	var max_ov := _measure_max_3d_overlap(primitives)
	if max_ov > 0.001:
		push_error("Non-zero 3D primitive AABB overlap detected: %.4f m" % max_ov)
		quit(6)
		return {}

	var graph := _build_bond_graph(primitives)

	return {
		"version": 1,
		"materialId": "valere_fortress_wall",
		"paletteId": 1,
		"cellWidthM": CELL_W,
		"cellHeightM": CELL_H,
		"defaultWallThicknessM": WALL_THICK,
		"mortarBondStrength": MORTAR_BOND_STRENGTH,
		"mortarThicknessM": MORTAR_THICK,
		"courseCount": COURSE_HEIGHTS.size(),
		"courseHeightsM": COURSE_HEIGHTS,
		"primitiveCount": primitives.size(),
		"outerParementCount": 34,
		"boutisseCount": boutisse_count,
		"innerParementCount": 30,
		"blocageCount": 20,
		"primitives": primitives,
		"bonds": graph["bonds"],
		"boundaryLinks": graph["boundaryLinks"],
	}


func _make_primitive(
	pid: int,
	role: String,
	variant: String,
	course: int,
	u_min: float,
	u_max: float,
	y_min: float,
	y_max: float,
	d_min: float,
	d_max: float,
	wraps_u: bool,
	anchored: bool,
	rng: RandomNumberGenerator
) -> Dictionary:
	var vol := (u_max - u_min) * (y_max - y_min) * (d_max - d_min)
	var density := 1950.0 if role == "blocage" else 2420.0
	var seed_val := snappedf(rng.randf_range(0.08, 0.96), 0.0001)
	return {
		"id": pid,
		"role": role,
		"meshVariant": variant,
		"course": course,
		"uMinM": u_min,
		"uMaxM": u_max,
		"yMinM": y_min,
		"yMaxM": y_max,
		"dMinM": d_min,
		"dMaxM": d_max,
		"massKg": snappedf(vol * density, 0.1),
		"wrapsU": wraps_u,
		"anchoredToIntactNeighbor": anchored,
		"blockSeed": seed_val,
	}


func _build_bond_graph(primitives: Array) -> Dictionary:
	var bonds: Array = []
	var boundary_links: Array = []
	var n := primitives.size()

	for i in n:
		var a: Dictionary = primitives[i]
		for j in range(i + 1, n):
			var b: Dictionary = primitives[j]
			var edge := _try_make_bond(a, b, 0.0, 0.0)
			if not edge.is_empty():
				bonds.append(edge)

	var shifts := [
		Vector2i(-1, 0),
		Vector2i(1, 0),
		Vector2i(0, -1),
		Vector2i(0, 1),
	]
	for sh: Vector2i in shifts:
		var du := float(sh.x) * CELL_W
		var dy := float(sh.y) * CELL_H
		for i in n:
			var a: Dictionary = primitives[i]
			for j in n:
				var b: Dictionary = primitives[j]
				var link := _try_make_bond(a, b, du, dy)
				if not link.is_empty():
					boundary_links.append({
						"neighborDx": sh.x,
						"neighborDy": sh.y,
						"nodeLocal": int(a["id"]),
						"nodeNeighbor": int(b["id"]),
						"interfaceKind": link["interfaceKind"],
						"interfaceFactor": link["interfaceFactor"],
						"contactAreaM2": link["contactAreaM2"],
						"mortarMinLocal": link["mortarMinLocal"],
						"mortarMaxLocal": link["mortarMaxLocal"],
					})

	return {"bonds": bonds, "boundaryLinks": boundary_links}


func _measure_max_3d_overlap(primitives: Array) -> float:
	var max_ov := 0.0
	var n := primitives.size()
	var shifts := [
		Vector2i(0, 0), Vector2i(-1, 0), Vector2i(1, 0), Vector2i(0, -1), Vector2i(0, 1)
	]
	for sh: Vector2i in shifts:
		var du := float(sh.x) * CELL_W
		var dy := float(sh.y) * CELL_H
		for i in n:
			var a: Dictionary = primitives[i]
			for j in n:
				if sh == Vector2i(0, 0) and j <= i:
					continue
				var b: Dictionary = primitives[j]
				var ov_u := minf(float(a["uMaxM"]), float(b["uMaxM"]) + du) - maxf(float(a["uMinM"]), float(b["uMinM"]) + du)
				var ov_y := minf(float(a["yMaxM"]), float(b["yMaxM"]) + dy) - maxf(float(a["yMinM"]), float(b["yMinM"]) + dy)
				var ov_d := minf(float(a["dMaxM"]), float(b["dMaxM"])) - maxf(float(a["dMinM"]), float(b["dMinM"]))
				if ov_u > 0.0 and ov_y > 0.0 and ov_d > 0.0:
					max_ov = maxf(max_ov, minf(ov_u, minf(ov_y, ov_d)))
	return max_ov


func _try_make_bond(a: Dictionary, b: Dictionary, b_du: float, b_dy: float) -> Dictionary:
	var au0: float = a["uMinM"]
	var au1: float = a["uMaxM"]
	var ay0: float = a["yMinM"]
	var ay1: float = a["yMaxM"]
	var ad0: float = a["dMinM"]
	var ad1: float = a["dMaxM"]

	var bu0: float = b["uMinM"] + b_du
	var bu1: float = b["uMaxM"] + b_du
	var by0: float = b["yMinM"] + b_dy
	var by1: float = b["yMaxM"] + b_dy
	var bd0: float = b["dMinM"]
	var bd1: float = b["dMaxM"]

	var gap_u := maxf(au0, bu0) - minf(au1, bu1)
	var gap_y := maxf(ay0, by0) - minf(ay1, by1)
	var gap_d := maxf(ad0, bd0) - minf(ad1, bd1)

	var tol := 0.025
	if gap_u > tol or gap_y > tol or gap_d > tol:
		return {}

	var ov_u := maxf(0.0, minf(au1, bu1) - maxf(au0, bu0))
	var ov_y := maxf(0.0, minf(ay1, by1) - maxf(ay0, by0))
	var ov_d := maxf(0.0, minf(ad1, bd1) - maxf(ad0, bd0))

	var area := 0.0
	var kind := "blocage_core"
	var factor := 0.65

	var role_a: String = a["role"]
	var role_b: String = b["role"]
	var is_boutisse_tie := (role_a == "boutisse" and (role_b == "inner_moellon" or role_b == "blocage")) \
		or (role_b == "boutisse" and (role_a == "inner_moellon" or role_a == "blocage"))
	var involves_blocage := (role_a == "blocage") or (role_b == "blocage")

	var m_u0: float
	var m_u1: float
	var m_y0: float
	var m_y1: float
	var m_d0: float
	var m_d1: float

	if gap_y >= gap_u and gap_y >= gap_d and ov_u > 0.04 and ov_d > 0.04 and gap_y >= -0.001:
		area = ov_u * ov_d
		if is_boutisse_tie:
			kind = "boutisse_tie"
			factor = 1.35
		elif involves_blocage:
			kind = "parement_blocage" if not (role_a == "blocage" and role_b == "blocage") else "blocage_core"
			factor = 0.55 if kind == "parement_blocage" else 0.65
		else:
			kind = "bed"
			factor = 1.00
		m_u0 = maxf(au0, bu0); m_u1 = minf(au1, bu1)
		m_y0 = minf(ay1, by1); m_y1 = maxf(ay0, by0)
		m_d0 = maxf(ad0, bd0); m_d1 = minf(ad1, bd1)
	elif gap_u >= gap_y and gap_u >= gap_d and ov_y > 0.04 and ov_d > 0.04 and gap_u >= -0.001:
		area = ov_y * ov_d
		if is_boutisse_tie:
			kind = "boutisse_tie"
			factor = 1.35
		elif involves_blocage:
			kind = "parement_blocage" if not (role_a == "blocage" and role_b == "blocage") else "blocage_core"
			factor = 0.55 if kind == "parement_blocage" else 0.65
		else:
			kind = "head"
			factor = 0.72
		m_u0 = minf(au1, bu1); m_u1 = maxf(au0, bu0)
		m_y0 = maxf(ay0, by0); m_y1 = minf(ay1, by1)
		m_d0 = maxf(ad0, bd0); m_d1 = minf(ad1, bd1)
	elif ov_u > 0.04 and ov_y > 0.04 and gap_d >= -0.001:
		area = ov_u * ov_y
		if is_boutisse_tie:
			kind = "boutisse_tie"
			factor = 1.35
		elif involves_blocage:
			kind = "parement_blocage" if not (role_a == "blocage" and role_b == "blocage") else "blocage_core"
			factor = 0.55 if kind == "parement_blocage" else 0.65
		else:
			kind = "bed"
			factor = 1.00
		m_u0 = maxf(au0, bu0); m_u1 = minf(au1, bu1)
		m_y0 = maxf(ay0, by0); m_y1 = minf(ay1, by1)
		m_d0 = minf(ad1, bd1); m_d1 = maxf(ad0, bd0)
	else:
		return {}

	if area < 0.005:
		return {}

	return {
		"nodeA": int(a["id"]),
		"nodeB": int(b["id"]),
		"interfaceKind": kind,
		"interfaceFactor": factor,
		"contactAreaM2": snappedf(area, 0.0001),
		"mortarMinLocal": [snappedf(m_u0, 0.0001), snappedf(m_y0, 0.0001), snappedf(m_d0, 0.0001)],
		"mortarMaxLocal": [snappedf(m_u1, 0.0001), snappedf(m_y1, 0.0001), snappedf(m_d1, 0.0001)],
	}


# ---------------------------------------------------------------------------
# Vulkan Orthographic G-Buffer Baking
# ---------------------------------------------------------------------------

func _make_bake_viewport(res: int, cam_span: float, period_xy: float) -> Dictionary:
	var vp := SubViewport.new()
	vp.size = Vector2i(res, res)
	vp.own_world_3d = true
	vp.render_target_update_mode = SubViewport.UPDATE_DISABLED
	vp.msaa_3d = Viewport.MSAA_DISABLED
	vp.transparent_bg = false

	var world := World3D.new()
	var env := Environment.new()
	env.background_mode = Environment.BG_COLOR
	env.background_color = Color(0.0, 0.0, 0.0, 1.0)
	env.tonemap_mode = Environment.TONE_MAPPER_LINEAR
	env.tonemap_exposure = 1.0
	env.tonemap_white = 1.0
	env.glow_enabled = false
	env.ssao_enabled = false
	env.sdfgi_enabled = false
	env.ssr_enabled = false
	env.volumetric_fog_enabled = false
	env.adjustment_enabled = false
	world.environment = env
	vp.world_3d = world

	var cam := Camera3D.new()
	cam.projection = Camera3D.PROJECTION_ORTHOGONAL
	cam.size = cam_span
	cam.near = 0.05
	cam.far = 3.0
	vp.add_child(cam)
	cam.look_at_from_position(
		Vector3(cam_span * 0.5, cam_span * 0.5, 1.0),
		Vector3(cam_span * 0.5, cam_span * 0.5, 0.0),
		Vector3.UP
	)

	var mat := ShaderMaterial.new()
	mat.shader = _bake_shader

	# Flat recessed periodic chaux lime mortar substrate plane at z = -0.026
	var mortar_plane := MeshInstance3D.new()
	var pm := PlaneMesh.new()
	pm.size = Vector2(cam_span * 2.0, cam_span * 2.0)
	pm.subdivide_width = 4
	pm.subdivide_depth = 4
	pm.orientation = PlaneMesh.FACE_Z
	var st := SurfaceTool.new()
	st.create_from(pm, 0)
	var arr := st.commit_to_arrays()
	var verts: PackedVector3Array = arr[Mesh.ARRAY_VERTEX]
	var norms: PackedVector3Array = arr[Mesh.ARRAY_NORMAL]
	var cols := PackedColorArray()
	cols.resize(verts.size())
	for vi in verts.size():
		verts[vi] = verts[vi] + Vector3(cam_span * 0.5, cam_span * 0.5, -0.026)
		norms[vi] = Vector3(0.0, 0.0, 1.0)
		cols[vi] = Color(0.0, 0.85, 0.0, period_xy / 4.0)
	arr[Mesh.ARRAY_VERTEX] = verts
	arr[Mesh.ARRAY_NORMAL] = norms
	arr[Mesh.ARRAY_COLOR] = cols
	var mortar_am := ArrayMesh.new()
	mortar_am.add_surface_from_arrays(Mesh.PRIMITIVE_TRIANGLES, arr)
	mortar_plane.mesh = mortar_am
	mortar_plane.material_override = mat
	vp.add_child(mortar_plane)

	get_root().add_child(vp)
	return {"vp": vp, "mat": mat}


func _add_stone_instance(parent: Node, mesh: ArrayMesh, mat: ShaderMaterial, center: Vector3, scale_v: Vector3, block_seed: float, period_xy: float) -> void:
	var dup_mesh := ArrayMesh.new()
	for s in mesh.get_surface_count():
		var arr := mesh.surface_get_arrays(s)
		var cols: PackedColorArray = arr[Mesh.ARRAY_COLOR]
		var out_cols := PackedColorArray()
		out_cols.resize(cols.size())
		for i in cols.size():
			var c := cols[i]
			var mixed_seed := fposmod(block_seed + c.b * 0.37, 0.96) + 0.02
			out_cols[i] = Color(c.r, c.g, mixed_seed, period_xy / 4.0)
		arr[Mesh.ARRAY_COLOR] = out_cols
		dup_mesh.add_surface_from_arrays(Mesh.PRIMITIVE_TRIANGLES, arr)

	var mi := MeshInstance3D.new()
	mi.mesh = dup_mesh
	mi.material_override = mat
	mi.position = center
	mi.scale = scale_v
	parent.add_child(mi)


func _capture_mode(vp: SubViewport, mat: ShaderMaterial, mode: int) -> Image:
	mat.set_shader_parameter("bake_mode", mode)
	vp.render_target_update_mode = SubViewport.UPDATE_ONCE
	await RenderingServer.frame_post_draw
	var img := vp.get_texture().get_image()
	return img.duplicate() as Image


func _apply_periodic_horizon_ao(alb_img: Image, orm_img: Image, hj_img: Image, world_span: float) -> Dictionary:
	var res := alb_img.get_width()
	var alb_tex := ImageTexture.create_from_image(alb_img)
	var orm_tex := ImageTexture.create_from_image(orm_img)
	var hj_tex := ImageTexture.create_from_image(hj_img)

	var vp := SubViewport.new()
	vp.size = Vector2i(res, res)
	vp.render_target_update_mode = SubViewport.UPDATE_DISABLED
	vp.transparent_bg = false

	# Use explicit top-left size (no PRESET_FULL_RECT anchor override) so UV spans exact [0, 1]^2!
	var rect := ColorRect.new()
	rect.position = Vector2.ZERO
	rect.size = Vector2(res, res)
	var mat := ShaderMaterial.new()
	mat.shader = _ao_shader
	mat.set_shader_parameter("albedo_tex", alb_tex)
	mat.set_shader_parameter("orm_tex", orm_tex)
	mat.set_shader_parameter("height_joint_tex", hj_tex)
	mat.set_shader_parameter("tex_size", float(res))
	mat.set_shader_parameter("world_span", world_span)
	rect.material = mat
	vp.add_child(rect)
	get_root().add_child(vp)

	mat.set_shader_parameter("out_mode", 0)
	vp.render_target_update_mode = SubViewport.UPDATE_ONCE
	await RenderingServer.frame_post_draw
	var out_alb := vp.get_texture().get_image().duplicate() as Image

	mat.set_shader_parameter("out_mode", 1)
	vp.render_target_update_mode = SubViewport.UPDATE_ONCE
	await RenderingServer.frame_post_draw
	var out_orm := vp.get_texture().get_image().duplicate() as Image

	vp.queue_free()
	return {"albedo": out_alb, "orm": out_orm}


func _downsample_normal_image(src: Image, dst_size: int) -> Image:
	var dst := src.duplicate() as Image
	dst.resize(dst_size, dst_size, Image.INTERPOLATE_BILINEAR)
	for y in dst_size:
		for x in dst_size:
			var c := dst.get_pixel(x, y)
			var n := Vector3(c.r * 2.0 - 1.0, c.g * 2.0 - 1.0, c.b * 2.0 - 1.0)
			if n.length_squared() < 1e-5:
				n = Vector3(0.0, 0.0, 1.0)
			else:
				n = n.normalized()
			dst.set_pixel(x, y, Color(n.x * 0.5 + 0.5, n.y * 0.5 + 0.5, n.z * 0.5 + 0.5, 1.0))
	return dst


func _bake_wall_gbuffer(atomic_meshes: Dictionary, recipe: Dictionary) -> Dictionary:
	var rig := _make_bake_viewport(1024, CELL_W, CELL_W)
	var vp: SubViewport = rig["vp"]
	var mat: ShaderMaterial = rig["mat"]

	for p: Dictionary in recipe["primitives"]:
		var role: String = p["role"]
		if role != "outer_moellon" and role != "boutisse":
			continue
		var mesh: ArrayMesh = atomic_meshes[p["meshVariant"]]
		var u0: float = p["uMinM"]
		var u1: float = p["uMaxM"]
		var y0: float = p["yMinM"]
		var y1: float = p["yMaxM"]
		var d0: float = p["dMinM"]
		var d1: float = p["dMaxM"]
		var bseed: float = p["blockSeed"]
		var scale_v := Vector3(u1 - u0, y1 - y0, d1 - d0)
		var base_c := Vector3(0.5 * (u0 + u1), 0.5 * (y0 + y1), 0.5 * (d0 + d1))

		for sy in [-1, 0, 1]:
			for su in [-1, 0, 1]:
				var c := base_c + Vector3(float(su) * CELL_W, float(sy) * CELL_H, 0.0)
				if c.x + scale_v.x * 0.5 < -0.15 or c.x - scale_v.x * 0.5 > CELL_W + 0.15:
					continue
				if c.y + scale_v.y * 0.5 < -0.15 or c.y - scale_v.y * 0.5 > CELL_H + 0.15:
					continue
				_add_stone_instance(vp, mesh, mat, c, scale_v, bseed, CELL_W)

	var raw_norm := await _capture_mode(vp, mat, 0)
	var raw_alb := await _capture_mode(vp, mat, 1)
	var raw_orm := await _capture_mode(vp, mat, 2)
	var raw_hj := await _capture_mode(vp, mat, 3)
	vp.queue_free()

	raw_alb.resize(512, 512, Image.INTERPOLATE_BILINEAR)
	var out_norm := _downsample_normal_image(raw_norm, 512)
	raw_orm.resize(512, 512, Image.INTERPOLATE_BILINEAR)
	raw_hj.resize(512, 512, Image.INTERPOLATE_NEAREST)

	var ao_res := await _apply_periodic_horizon_ao(raw_alb, raw_orm, raw_hj, CELL_W)
	return {
		"albedo": ao_res["albedo"],
		"normal": out_norm,
		"orm": ao_res["orm"],
		"height_joint": raw_hj,
	}


func _bake_blocage_gbuffer(atomic_meshes: Dictionary) -> Dictionary:
	var span := 1.0
	var rig := _make_bake_viewport(512, span, span)
	var vp: SubViewport = rig["vp"]
	var mat: ShaderMaterial = rig["mat"]

	var rng := RandomNumberGenerator.new()
	rng.seed = 90451
	var grid := 3
	var step := span / float(grid)
	for gy in grid:
		for gx in grid:
			var cx := (float(gx) + 0.5) * step + rng.randf_range(-0.04, 0.04)
			var cy := (float(gy) + 0.5) * step + rng.randf_range(-0.04, 0.04)
			var variant := "Blocage_%d" % ((gx + gy * 2) % 4)
			var mesh: ArrayMesh = atomic_meshes[variant]
			var sv := Vector3(step * 1.18, step * 1.18, 0.095)
			var bseed := rng.randf_range(0.10, 0.90)
			for sy in [-1, 0, 1]:
				for sx in [-1, 0, 1]:
					var c := Vector3(cx + float(sx) * span, cy + float(sy) * span, -0.025)
					if absf(c.x - 0.5) > 0.95 or absf(c.y - 0.5) > 0.95:
						continue
					_add_stone_instance(vp, mesh, mat, c, sv, bseed, span)

	var raw_norm := await _capture_mode(vp, mat, 0)
	var raw_alb := await _capture_mode(vp, mat, 1)
	var raw_orm := await _capture_mode(vp, mat, 2)
	var raw_hj := await _capture_mode(vp, mat, 3)
	vp.queue_free()

	raw_alb.resize(256, 256, Image.INTERPOLATE_BILINEAR)
	var out_norm := _downsample_normal_image(raw_norm, 256)
	raw_orm.resize(256, 256, Image.INTERPOLATE_BILINEAR)
	raw_hj.resize(256, 256, Image.INTERPOLATE_NEAREST)

	var ao_res := await _apply_periodic_horizon_ao(raw_alb, raw_orm, raw_hj, span)
	return {
		"albedo": ao_res["albedo"],
		"normal": out_norm,
		"orm": ao_res["orm"],
	}


func _self_verify_outputs(wall_maps: Dictionary) -> Dictionary:
	var alb: Image = wall_maps["albedo"]
	var norm: Image = wall_maps["normal"]
	var hj: Image = wall_maps["height_joint"]
	var w := alb.get_width()
	var h := alb.get_height()

	var max_seam := 0.0
	for y in h:
		var c0 := alb.get_pixel(0, y)
		var c1 := alb.get_pixel(w - 1, y)
		var d := maxf(absf(c0.r - c1.r), maxf(absf(c0.g - c1.g), absf(c0.b - c1.b)))
		max_seam = maxf(max_seam, d)
	for x in w:
		var c0 := alb.get_pixel(x, 0)
		var c1 := alb.get_pixel(x, h - 1)
		var d := maxf(absf(c0.r - c1.r), maxf(absf(c0.g - c1.g), absf(c0.b - c1.b)))
		max_seam = maxf(max_seam, d)

	var fn_r := 128
	var fn_g := 128
	var fn_b := 255
	for x in w:
		var hc := hj.get_pixel(x, 0)
		if hc.g < 0.1:
			var nc := norm.get_pixel(x, 0)
			fn_r = roundi(nc.r * 255.0)
			fn_g = roundi(nc.g * 255.0)
			fn_b = roundi(nc.b * 255.0)
			break

	return {
		"max_seam": max_seam,
		"flat_norm_r": fn_r,
		"flat_norm_g": fn_g,
		"flat_norm_b": fn_b,
	}


func _compute_dir_bytes(dir_path: String) -> int:
	var total := 0
	var da := DirAccess.open(dir_path)
	if da == null:
		return 0
	da.list_dir_begin()
	var fname := da.get_next()
	while fname != "":
		if not da.current_is_dir():
			var f := FileAccess.open(dir_path.path_join(fname), FileAccess.READ)
			if f != null:
				total += f.get_length()
				f.close()
		fname = da.get_next()
	da.list_dir_end()
	return total
