# Headless / offscreen-Vulkan Sion species tree baker using vendored cosmo_tree_gen (MIT).
# Exports 7 real Sion species x 2 variants + 3 arbres remarquables (0 wild beech!)
# into assets/maps/sion/trees/:
#   - <slug>.glb containing Intact_LOD0, Intact_LOD1, Intact_LOD2, SnappedStump, CharredSkeleton
#   - <slug>_impostor_albedo.png + <slug>_impostor_normal.png (6x6 octahedral atlas)
#   - textures/bark.png + branchlet_*.png
#   - trees_catalog.json
extends SceneTree

const CosmoTree := preload("res://addons/cosmo_tree_gen/core/cosmo_tree_gen.gd")
const TreeBuilder := preload("res://addons/cosmo_tree_gen/core/tree_builder.gd")
const MeshUtils := preload("res://addons/cosmo_tree_gen/core/mesh_utils.gd")
const ImpostorGen := preload("res://addons/cosmo_tree_gen/core/impostor_gen.gd")

const IMPOSTOR_FRAMES: int = 6
const IMPOSTOR_RES: int = 576  # 6x6 cells of 96x96 px
const BARK_RES: int = 512

var _repo_root: String
var _out_dir: String
var _tex_dir: String
var _bark_tex: Texture2D
var _leaf_textures: Dictionary = {}
var _canonical_impostors: Dictionary = {}


func _initialize() -> void:
	if DisplayServer.get_name() != "headless":
		DisplayServer.window_set_flag(DisplayServer.WINDOW_FLAG_NO_FOCUS, true)
		DisplayServer.window_set_flag(DisplayServer.WINDOW_FLAG_BORDERLESS, true)
		DisplayServer.window_set_position(Vector2i(-4000, -4000))
	call_deferred("_run_async")


func _run_async() -> void:
	var cosmo_root := ProjectSettings.globalize_path("res://").simplify_path()
	_repo_root = cosmo_root.path_join("../..").simplify_path()
	_out_dir = _repo_root.path_join("assets/maps/sion/trees")
	_tex_dir = _out_dir.path_join("textures")
	DirAccess.make_dir_recursive_absolute(_tex_dir)

	_copy_shared_textures()
	_bark_tex = _load_png_texture(_tex_dir.path_join("bark.png"))
	for key in ["broadleaf", "oak", "orchard", "birch", "spruce", "pine"]:
		_leaf_textures[key] = _load_png_texture(_tex_dir.path_join("branchlet_%s.png" % key))

	var specs := _build_species_specs()
	var catalog_entries: Array = []
	var can_capture_impostors := DisplayServer.get_name() != "headless"
	var skip_impostors := "--skip-impostors" in OS.get_cmdline_user_args()
	if skip_impostors:
		can_capture_impostors = false

	var total_glb_bytes := 0
	for spec in specs:
		var slug: String = spec["slug"]
		var entry := await _bake_archetype(spec, can_capture_impostors)
		catalog_entries.append(entry)
		var glb_path := _out_dir.path_join(slug + ".glb")
		var f := FileAccess.open(glb_path, FileAccess.READ)
		if f != null:
			total_glb_bytes += f.get_length()
			f.close()

	var catalog := {
		"version": 1,
		"impostorFrames": IMPOSTOR_FRAMES,
		"impostorResolution": IMPOSTOR_RES,
		"beechPresent": false,
		"archetypes": catalog_entries,
	}
	var json_file := FileAccess.open(_out_dir.path_join("trees_catalog.json"), FileAccess.WRITE)
	json_file.store_string(JSON.stringify(catalog, "  "))
	json_file.close()

	print("SION_TREES_BAKED count=%d glb_bytes=%d impostors_gpu=%s dir=%s" % [
		catalog_entries.size(), total_glb_bytes, str(can_capture_impostors), _out_dir
	])
	quit(0)


func _copy_shared_textures() -> void:
	_generate_furrowed_bark_textures()

	var copies := {
		"res://addons/cosmo_tree_gen/textures/branchlet_01.png": ["branchlet_broadleaf.png", Vector3(0.42, 0.50, 0.28), 0.78],
		"res://demo/textures/branchlet_05.png": ["branchlet_oak.png", Vector3(0.43, 0.50, 0.27), 0.64],
		"res://addons/cosmo_tree_gen/textures/branchlet_03.png": ["branchlet_orchard.png", Vector3(0.42, 0.50, 0.28), 0.78],
		"res://demo/textures/branchlet_04.png": ["branchlet_birch.png", Vector3(0.44, 0.51, 0.29), 0.78],
		"res://demo/textures/branchlet_06.png": ["branchlet_spruce.png", Vector3(0.36, 0.45, 0.30), 0.72],
		"res://demo/textures/branchlet_07.png": ["branchlet_pine.png", Vector3(0.38, 0.46, 0.28), 0.76],
	}
	for src_res: String in copies:
		var cfg: Array = copies[src_res]
		var dst_name: String = cfg[0]
		var target_lin: Vector3 = cfg[1]
		var sat_scale: float = cfg[2]
		var src_abs := ProjectSettings.globalize_path(src_res)
		var dst_abs := _tex_dir.path_join(dst_name)
		var img := Image.load_from_file(src_abs)
		if img == null:
			push_error("Failed to load texture: %s" % src_abs)
			quit(2)
			return
		_normalize_branchlet_image(img, target_lin, sat_scale)
		img.save_png(dst_abs)


func _srgb_to_lin(c: float) -> float:
	return pow(clampf(c, 0.0, 1.0), 2.2)


func _lin_to_srgb(c: float) -> float:
	return pow(clampf(c, 0.0, 1.0), 1.0 / 2.2)


func _normalize_branchlet_image(img: Image, target_lin: Vector3, sat_scale: float) -> void:
	img.convert(Image.FORMAT_RGBA8)
	var w := img.get_width()
	var h := img.get_height()
	var data := img.get_data()

	# Measure opaque chlorophyll pixel linear mean (excluding woody brown twigs where R > G * 0.96)
	var sum_r := 0.0
	var sum_g := 0.0
	var sum_b := 0.0
	var count := 0.0
	for i in range(0, data.size(), 4):
		var a := data[i + 3]
		if a < 128:
			continue
		var r := _srgb_to_lin(float(data[i]) / 255.0)
		var g := _srgb_to_lin(float(data[i + 1]) / 255.0)
		var b := _srgb_to_lin(float(data[i + 2]) / 255.0)
		if r > g * 0.98 and g < 0.14:
			continue
		sum_r += r
		sum_g += g
		sum_b += b
		count += 1.0

	if count < 10.0:
		img.fix_alpha_edges()
		return

	var mean_r := maxf(sum_r / count, 0.015)
	var mean_g := maxf(sum_g / count, 0.015)
	var mean_b := maxf(sum_b / count, 0.008)
	var mean_lum := mean_r * 0.2126 + mean_g * 0.7152 + mean_b * 0.0722
	var target_lum := target_lin.x * 0.2126 + target_lin.y * 0.7152 + target_lin.z * 0.0722

	var gain_r := clampf(target_lin.x / mean_r, 0.35, 6.0)
	var gain_g := clampf(target_lin.y / mean_g, 0.35, 5.5)
	var gain_b := clampf(target_lin.z / mean_b, 0.35, 8.0)
	var lum_gain := clampf(target_lum / maxf(mean_lum, 0.015), 0.45, 5.0)

	for i in range(0, data.size(), 4):
		var a := data[i + 3]
		if a == 0:
			continue
		var r := _srgb_to_lin(float(data[i]) / 255.0)
		var g := _srgb_to_lin(float(data[i + 1]) / 255.0)
		var b := _srgb_to_lin(float(data[i + 2]) / 255.0)

		# Preserve woody stems/twigs as natural dark olive-brown while normalizing leaf blades
		var is_twig := clampf((r - g * 0.90) * 6.0, 0.0, 1.0) * (1.0 - smoothstep(0.18, 0.35, g))
		var nr := lerpf(r * gain_r, r * clampf(lum_gain * 0.75, 0.55, 2.2), is_twig)
		var ng := lerpf(g * gain_g, g * clampf(lum_gain * 0.72, 0.55, 2.0), is_twig)
		var nb := lerpf(b * gain_b, b * clampf(lum_gain * 0.68, 0.55, 1.8), is_twig)

		# Desaturate excess acid-lime chroma gently toward natural Valais botanical olive
		var l := nr * 0.2126 + ng * 0.7152 + nb * 0.0722
		nr = lerpf(l, nr, sat_scale)
		ng = lerpf(l, ng, sat_scale)
		nb = lerpf(l, nb, sat_scale)

		# Soft shoulder compression prevents clipped white highlights on bleached spruce needles
		nr = nr / (1.0 + maxf(nr - 0.55, 0.0) * 0.95)
		ng = ng / (1.0 + maxf(ng - 0.62, 0.0) * 0.95)
		nb = nb / (1.0 + maxf(nb - 0.50, 0.0) * 0.95)

		data[i] = clampi(roundi(_lin_to_srgb(nr) * 255.0), 0, 255)
		data[i + 1] = clampi(roundi(_lin_to_srgb(ng) * 255.0), 0, 255)
		data[i + 2] = clampi(roundi(_lin_to_srgb(nb) * 255.0), 0, 255)

	img.set_data(w, h, false, Image.FORMAT_RGBA8, data)
	img.fix_alpha_edges()
	img.fix_alpha_edges()


func _hash_tile(ix: int, iy: int, px: int, py: int, seed_val: int) -> float:
	var wx := posmod(ix, px)
	var wy := posmod(iy, py)
	var n := (wx * 374761393 + wy * 668265263 + seed_val * 1442695041) & 0x7fffffff
	n = ((n ^ (n >> 13)) * 1274126177) & 0x7fffffff
	n = n ^ (n >> 16)
	return float(n & 0x00ffffff) / 16777215.0


func _tile_noise(u: float, v: float, px: int, py: int, seed_val: int) -> float:
	var x := u * float(px)
	var y := v * float(py)
	var ix := floori(x)
	var iy := floori(y)
	var fx := x - float(ix)
	var fy := y - float(iy)
	var sx := fx * fx * (3.0 - 2.0 * fx)
	var sy := fy * fy * (3.0 - 2.0 * fy)
	var n00 := _hash_tile(ix, iy, px, py, seed_val)
	var n10 := _hash_tile(ix + 1, iy, px, py, seed_val)
	var n01 := _hash_tile(ix, iy + 1, px, py, seed_val)
	var n11 := _hash_tile(ix + 1, iy + 1, px, py, seed_val)
	return lerpf(lerpf(n00, n10, sx), lerpf(n01, n11, sx), sy)


func _generate_furrowed_bark_textures() -> void:
	var res := BARK_RES
	var heights := PackedFloat32Array()
	heights.resize(res * res)

	var alb_bytes := PackedByteArray()
	alb_bytes.resize(res * res * 3)

	var inv_res := 1.0 / float(res)
	for y in res:
		var v := float(y) * inv_res
		for x in res:
			var u := float(x) * inv_res
			# Gentle horizontal meander along trunk height (long vertical bark fissures, zero wormy rings)
			var meander := (_tile_noise(u, v, 4, 4, 17) - 0.5) * 0.045 + (_tile_noise(u, v, 8, 8, 31) - 0.5) * 0.018
			var wu := fposmod(u + meander, 1.0)
			var wv := v

			# Primary deep vertical V-furrows (elongated 6:1..8:1 vertical bark ribs)
			var r1 := _tile_noise(wu, wv, 22, 3, 101)
			var r2 := _tile_noise(fposmod(wu + 0.37, 1.0), fposmod(wv + 0.19, 1.0), 38, 5, 211)
			var r3 := _tile_noise(fposmod(wu + 0.71, 1.0), fposmod(wv + 0.53, 1.0), 68, 9, 307)

			# Combine into sharp V-crevices between flat-ish rough bark ridge plates
			var furrow_field := r1 * 0.52 + r2 * 0.32 + r3 * 0.16
			var primary_plate := smoothstep(0.24, 0.62, furrow_field)

			# Vertical fibrous bark striations & flaky plate splits
			var fiber_hi := _tile_noise(wu, wv, 112, 16, 409)
			var flake := _tile_noise(wu, wv, 36, 18, 521)
			var micro := _tile_noise(u, v, 140, 48, 613)

			# Subtle irregular horizontal bark-plate breaks (short notches only inside ridge crests, never continuous rings)
			var h_notch := smoothstep(0.18, 0.42, _tile_noise(wu, wv, 24, 28, 719))
			var plate_detail := primary_plate * lerpf(0.84, 1.0, h_notch)

			var h := clampf(
				plate_detail * 0.72 + fiber_hi * 0.14 + flake * 0.09 + micro * 0.05,
				0.0, 1.0
			)
			heights[y * res + x] = h

			# Rich natural warm-grey / muted-brown furrowed bark albedo (species barkTint modulates into pine/plane/birch/oak/spruce)
			var warm_var := _tile_noise(u, v, 10, 4, 823)
			var crevice_ao := lerpf(0.20, 0.74, smoothstep(0.10, 0.88, h))
			var ridge_hi := smoothstep(0.62, 0.92, h) * 0.08
			var base_v := (crevice_ao + ridge_hi) * lerpf(0.90, 1.08, warm_var)
			var br := clampf(base_v * 1.04, 0.08, 0.84)
			var bg := clampf(base_v * 0.97, 0.07, 0.80)
			var bb := clampf(base_v * 0.88, 0.06, 0.74)

			var idx3 := (y * res + x) * 3
			alb_bytes[idx3] = clampi(roundi(br * 255.0), 0, 255)
			alb_bytes[idx3 + 1] = clampi(roundi(bg * 255.0), 0, 255)
			alb_bytes[idx3 + 2] = clampi(roundi(bb * 255.0), 0, 255)

	var alb_img := Image.create_from_data(res, res, false, Image.FORMAT_RGB8, alb_bytes)
	alb_img.save_png(_tex_dir.path_join("bark.png"))

	# Compute tileable Sobel tangent-space normal map (clean RGB8 — compact & crisp vertical bark relief)
	var nrm_bytes := PackedByteArray()
	nrm_bytes.resize(res * res * 3)
	var bump_strength := 5.2
	for y in res:
		var ym := posmod(y - 1, res)
		var yp := posmod(y + 1, res)
		for x in res:
			var xm := posmod(x - 1, res)
			var xp := posmod(x + 1, res)
			var h_tl := heights[ym * res + xm]
			var h_tc := heights[ym * res + x]
			var h_tr := heights[ym * res + xp]
			var h_ml := heights[y * res + xm]
			var h_mr := heights[y * res + xp]
			var h_bl := heights[yp * res + xm]
			var h_bc := heights[yp * res + x]
			var h_br := heights[yp * res + xp]

			var dx := (h_tr + 2.0 * h_mr + h_br) - (h_tl + 2.0 * h_ml + h_bl)
			var dy := (h_bl + 2.0 * h_bc + h_br) - (h_tl + 2.0 * h_tc + h_tr)
			# Godot OpenGL tangent-space normal convention (+X right, +Y up = -v, +Z out):
			# dy = h(bottom) - h(top) = +dh/dv = -dh/dY => n.y = +dy so upward-facing bark ridges catch sunlight from above.
			var n := Vector3(-dx * bump_strength, dy * bump_strength, 1.0).normalized()

			var idx3 := (y * res + x) * 3
			nrm_bytes[idx3] = clampi(roundi((n.x * 0.5 + 0.5) * 255.0), 0, 255)
			nrm_bytes[idx3 + 1] = clampi(roundi((n.y * 0.5 + 0.5) * 255.0), 0, 255)
			nrm_bytes[idx3 + 2] = clampi(roundi((n.z * 0.5 + 0.5) * 255.0), 0, 255)

	var nrm_img := Image.create_from_data(res, res, false, Image.FORMAT_RGB8, nrm_bytes)
	nrm_img.save_png(_tex_dir.path_join("bark_furrow_normal.png"))


func _load_png_texture(abs_path: String) -> ImageTexture:
	var img := Image.load_from_file(abs_path)
	return ImageTexture.create_from_image(img)


func _make_bark_mat(tint: Color) -> StandardMaterial3D:
	var mat := StandardMaterial3D.new()
	mat.albedo_texture = _bark_tex
	mat.albedo_color = tint
	mat.roughness = 0.92
	return mat


func _make_leaf_mat(tex_key: String, tint: Color, backlight: Color) -> ShaderMaterial:
	var mat := ShaderMaterial.new()
	mat.shader = preload("res://addons/cosmo_tree_gen/shaders/leaves.gdshader")
	mat.set_shader_parameter("albedo", tint)
	mat.set_shader_parameter("albedo_texture", _leaf_textures[tex_key])
	mat.set_shader_parameter("alpha_scissor_threshold", 0.45)
	mat.set_shader_parameter("backlight", backlight)
	mat.set_shader_parameter("ao_light_affect", 0.65)
	return mat


func _make_curve(points: Array) -> Curve:
	var c := Curve.new()
	for pt: Vector2 in points:
		c.add_point(pt)
	return c


func _branch_level(
	count: int,
	start: float,
	end: float,
	angle: float,
	length: float,
	radius: float,
	segments: int,
	gnarl: float,
	up_force: float,
	terminal: bool = false,
	broken: float = 0.0,
	curve: Curve = null,
) -> CosmoBranchLevel:
	var lvl := CosmoBranchLevel.new()
	lvl.count = count
	lvl.start = start
	lvl.end = end
	lvl.angle = angle
	lvl.length = length
	lvl.radius = radius
	lvl.segments = segments
	lvl.gnarl = gnarl
	lvl.up_force = up_force
	lvl.terminal = terminal
	lvl.broken_chance = broken
	lvl.length_curve = curve
	return lvl


func _build_species_specs() -> Array[Dictionary]:
	# Canonical species IDs match RustToDust.Core.SionTreeSpecies (0..9, 0 wild beech).
	var specs: Array[Dictionary] = []

	# 0: PinusSylvestris (Scots Pine - Valere / dry rocky slopes)
	for v in 2:
		var t := CosmoTrunkParams.new()
		t.quality = 1
		t.height = 16.5 if v == 0 else 14.0
		t.radius_bottom = 0.34 if v == 0 else 0.29
		t.radius_top = 0.04
		t.lean = 0.55 if v == 0 else 0.85
		t.wobble = 0.22
		t.flare = 0.35
		t.sink_depth = 0.35
		var b0 := _branch_level(9 if v == 0 else 8, 0.52, 0.98, 72.0, 0.34, 0.55, 2, 0.38, 0.15, true, 0.12,
			_make_curve([Vector2(0.0, 1.0), Vector2(0.45, 0.90), Vector2(1.0, 0.35)]))
		var b1 := _branch_level(3, 0.40, 1.0, 48.0, 0.42, 0.55, 2, 0.32, 0.12, false, 0.05)
		var f := CosmoFoliageParams.new()
		f.type = CosmoFoliageParams.Type.LEAVES
		f.leaf_count = 7
		f.leaf_tip = true
		f.leaf_size = 1.35
		f.leaf_length_influence = 0.35
		f.leaf_start = 0.10
		f.leaf_angle = 35.0
		f.leaf_double = true
		f.leaf_canopy_normals = 0.78
		f.leaf_inner_ao = 0.24
		specs.append({
			"speciesId": 0, "speciesName": "PinusSylvestris", "variant": v,
			"slug": "pinus_sylvestris_v%d" % v, "seed": 1100 + v * 37,
			"trunk": t, "levels": [b0, b1], "foliage": f,
			"leafTex": "pine", "barkTint": Color(0.72, 0.48, 0.34), "leafTint": Color(0.28, 0.40, 0.24),
			"backlight": Color(0.24, 0.36, 0.20), "stumpH": 2.2 + v * 0.3,
		})

	# 1: QuercusPubescens (Downy Oak - Valere / Tourbillon limestone cliffs)
	for v in 2:
		var t := CosmoTrunkParams.new()
		t.quality = 1
		t.height = 10.5 if v == 0 else 9.0
		t.radius_bottom = 0.36 if v == 0 else 0.30
		t.radius_top = 0.06
		t.lean = 0.65 if v == 0 else 0.95
		t.wobble = 0.32
		t.flare = 0.55
		t.sink_depth = 0.35
		var b0 := _branch_level(7 if v == 0 else 6, 0.28, 0.92, 54.0, 0.48, 0.62, 2, 0.58, 0.30, true, 0.08)
		var b1 := _branch_level(3, 0.30, 0.98, 46.0, 0.44, 0.58, 2, 0.45, 0.18, false, 0.0)
		var f := CosmoFoliageParams.new()
		f.type = CosmoFoliageParams.Type.LEAVES
		f.leaf_count = 8
		f.leaf_tip = true
		f.leaf_size = 1.25
		f.leaf_length_influence = 0.30
		f.leaf_start = 0.05
		f.leaf_angle = 38.0
		f.leaf_double = true
		f.leaf_canopy_normals = 0.80
		f.leaf_inner_ao = 0.22
		specs.append({
			"speciesId": 1, "speciesName": "QuercusPubescens", "variant": v,
			"slug": "quercus_pubescens_v%d" % v, "seed": 2200 + v * 41,
			"trunk": t, "levels": [b0, b1], "foliage": f,
			"leafTex": "oak", "barkTint": Color(0.52, 0.47, 0.42), "leafTint": Color(0.37, 0.43, 0.24),
			"backlight": Color(0.42, 0.48, 0.18), "stumpH": 1.9 + v * 0.4,
		})

	# 2: PopulusNigra (Black / Lombardy Poplar - Rhone levees & valley floor)
	for v in 2:
		var t := CosmoTrunkParams.new()
		t.quality = 1
		t.height = 19.5 if v == 0 else 17.0
		t.radius_bottom = 0.38 if v == 0 else 0.33
		t.radius_top = 0.04
		t.lean = 0.22 if v == 0 else 0.36
		t.wobble = 0.12
		t.flare = 0.42
		t.sink_depth = 0.35
		var b0 := _branch_level(11 if v == 0 else 9, 0.18, 0.96, 22.0, 0.26, 0.46, 2, 0.20, 0.92, true, 0.0,
			_make_curve([Vector2(0.0, 0.62), Vector2(0.48, 1.0), Vector2(1.0, 0.30)]))
		var b1 := _branch_level(3, 0.24, 0.98, 22.0, 0.32, 0.52, 2, 0.18, 0.65, false, 0.0)
		var f := CosmoFoliageParams.new()
		f.type = CosmoFoliageParams.Type.LEAVES
		f.leaf_count = 8
		f.leaf_tip = true
		f.leaf_size = 1.22
		f.leaf_length_influence = 0.25
		f.leaf_start = 0.05
		f.leaf_angle = 30.0
		f.leaf_double = true
		f.leaf_canopy_normals = 0.78
		f.leaf_inner_ao = 0.24
		specs.append({
			"speciesId": 2, "speciesName": "PopulusNigra", "variant": v,
			"slug": "populus_nigra_v%d" % v, "seed": 3300 + v * 53,
			"trunk": t, "levels": [b0, b1], "foliage": f,
			"leafTex": "broadleaf", "barkTint": Color(0.62, 0.59, 0.54), "leafTint": Color(0.35, 0.45, 0.25),
			"backlight": Color(0.42, 0.48, 0.18), "stumpH": 2.4 + v * 0.3,
		})

	# 3: PlatanusAcerifolia (London Plane - urban avenues & parks)
	for v in 2:
		var t := CosmoTrunkParams.new()
		t.quality = 1
		t.height = 17.0 if v == 0 else 15.0
		t.radius_bottom = 0.42 if v == 0 else 0.36
		t.radius_top = 0.06
		t.lean = 0.35
		t.wobble = 0.18
		t.flare = 0.48
		t.sink_depth = 0.35
		var b0 := _branch_level(8, 0.30, 0.92, 48.0, 0.44, 0.60, 2, 0.30, 0.40, true, 0.02)
		var b1 := _branch_level(3, 0.25, 0.96, 44.0, 0.42, 0.58, 2, 0.28, 0.18, false, 0.0)
		var f := CosmoFoliageParams.new()
		f.type = CosmoFoliageParams.Type.LEAVES
		f.leaf_count = 8
		f.leaf_tip = true
		f.leaf_size = 1.45
		f.leaf_length_influence = 0.30
		f.leaf_start = 0.05
		f.leaf_angle = 40.0
		f.leaf_double = true
		f.leaf_canopy_normals = 0.82
		f.leaf_inner_ao = 0.22
		specs.append({
			"speciesId": 3, "speciesName": "PlatanusAcerifolia", "variant": v,
			"slug": "platanus_acerifolia_v%d" % v, "seed": 4400 + v * 61,
			"trunk": t, "levels": [b0, b1], "foliage": f,
			"leafTex": "broadleaf", "barkTint": Color(0.74, 0.71, 0.63), "leafTint": Color(0.34, 0.43, 0.24),
			"backlight": Color(0.42, 0.48, 0.18), "stumpH": 2.3 + v * 0.4,
		})

	# 4: BetulaPendula (Silver Birch - slender white trunk, weeping crown)
	for v in 2:
		var t := CosmoTrunkParams.new()
		t.quality = 1
		t.height = 13.5 if v == 0 else 11.5
		t.radius_bottom = 0.21 if v == 0 else 0.18
		t.radius_top = 0.025
		t.lean = 0.50 if v == 0 else 0.75
		t.wobble = 0.25
		t.flare = 0.25
		t.sink_depth = 0.30
		var b0 := _branch_level(9, 0.34, 0.96, 46.0, 0.34, 0.48, 2, 0.32, -0.35, true, 0.0)
		var b1 := _branch_level(3, 0.25, 0.98, 42.0, 0.40, 0.52, 2, 0.25, -0.65, false, 0.0)
		var f := CosmoFoliageParams.new()
		f.type = CosmoFoliageParams.Type.LEAVES
		f.leaf_count = 7
		f.leaf_tip = true
		f.leaf_size = 1.02
		f.leaf_length_influence = 0.25
		f.leaf_start = 0.05
		f.leaf_angle = 45.0
		f.leaf_gravity = 0.45
		f.leaf_double = true
		f.leaf_canopy_normals = 0.74
		f.leaf_inner_ao = 0.28
		specs.append({
			"speciesId": 4, "speciesName": "BetulaPendula", "variant": v,
			"slug": "betula_pendula_v%d" % v, "seed": 5500 + v * 67,
			"trunk": t, "levels": [b0, b1], "foliage": f,
			"leafTex": "birch", "barkTint": Color(0.84, 0.82, 0.78), "leafTint": Color(0.41, 0.48, 0.24),
			"backlight": Color(0.42, 0.48, 0.18), "stumpH": 1.8 + v * 0.3,
		})

	# 5: PiceaAbies (Norway Spruce - ravines / higher slopes)
	for v in 2:
		var t := CosmoTrunkParams.new()
		t.quality = 1
		t.height = 20.5 if v == 0 else 17.5
		t.radius_bottom = 0.32 if v == 0 else 0.27
		t.radius_top = 0.02
		t.lean = 0.14
		t.wobble = 0.08
		t.flare = 0.35
		t.sink_depth = 0.35
		var b0 := _branch_level(26 if v == 0 else 22, 0.16, 0.97, 86.0, 0.30, 0.48, 2, 0.12, -0.55, false, 0.0,
			_make_curve([Vector2(0.0, 0.95), Vector2(0.55, 0.55), Vector2(1.0, 0.08)]))
		var f := CosmoFoliageParams.new()
		f.type = CosmoFoliageParams.Type.LEAVES
		f.leaf_count = 8
		f.leaf_tip = true
		f.leaf_size = 1.45
		f.leaf_length_influence = 0.35
		f.leaf_start = 0.05
		f.leaf_angle = 26.0
		f.leaf_double = true
		f.leaf_canopy_normals = 0.76
		f.leaf_inner_ao = 0.20
		specs.append({
			"speciesId": 5, "speciesName": "PiceaAbies", "variant": v,
			"slug": "picea_abies_v%d" % v, "seed": 6600 + v * 71,
			"trunk": t, "levels": [b0], "foliage": f,
			"leafTex": "spruce", "barkTint": Color(0.48, 0.39, 0.33), "leafTint": Color(0.24, 0.36, 0.24),
			"backlight": Color(0.24, 0.36, 0.20), "stumpH": 2.0 + v * 0.4,
		})

	# 6: MalusOrchard (Orchard Apple / Apricot - valley orchards)
	for v in 2:
		var t := CosmoTrunkParams.new()
		t.quality = 1
		t.height = 5.2 if v == 0 else 4.6
		t.radius_bottom = 0.18 if v == 0 else 0.15
		t.radius_top = 0.04
		t.lean = 0.35
		t.wobble = 0.16
		t.flare = 0.25
		t.sink_depth = 0.25
		var b0 := _branch_level(6, 0.32, 0.90, 56.0, 0.48, 0.58, 2, 0.40, 0.22, true, 0.0)
		var b1 := _branch_level(3, 0.25, 0.96, 48.0, 0.44, 0.56, 2, 0.32, 0.15, false, 0.0)
		var f := CosmoFoliageParams.new()
		f.type = CosmoFoliageParams.Type.LEAVES
		f.leaf_count = 7
		f.leaf_tip = true
		f.leaf_size = 0.85
		f.leaf_length_influence = 0.25
		f.leaf_start = 0.08
		f.leaf_angle = 40.0
		f.leaf_double = true
		f.leaf_canopy_normals = 0.80
		f.leaf_inner_ao = 0.24
		specs.append({
			"speciesId": 6, "speciesName": "MalusOrchard", "variant": v,
			"slug": "malus_orchard_v%d" % v, "seed": 7700 + v * 79,
			"trunk": t, "levels": [b0, b1], "foliage": f,
			"leafTex": "orchard", "barkTint": Color(0.56, 0.50, 0.44), "leafTint": Color(0.36, 0.44, 0.24),
			"backlight": Color(0.42, 0.48, 0.18), "stumpH": 1.6 + v * 0.2,
		})

	# 7: Sequoiadendron (Arbre Remarquable - Planta d'en Haut Giant Sequoia)
	var seq_t := CosmoTrunkParams.new()
	seq_t.quality = 1
	seq_t.height = 29.0
	seq_t.radius_bottom = 0.88
	seq_t.radius_top = 0.06
	seq_t.lean = 0.15
	seq_t.wobble = 0.08
	seq_t.flare = 0.75
	seq_t.flare_height = 0.18
	seq_t.sink_depth = 0.50
	var seq_b0 := _branch_level(28, 0.20, 0.96, 82.0, 0.24, 0.42, 2, 0.18, -0.35, false, 0.0,
		_make_curve([Vector2(0.0, 1.0), Vector2(0.55, 0.65), Vector2(1.0, 0.10)]))
	var seq_f := CosmoFoliageParams.new()
	seq_f.type = CosmoFoliageParams.Type.LEAVES
	seq_f.leaf_count = 8
	seq_f.leaf_tip = true
	seq_f.leaf_size = 1.95
	seq_f.leaf_length_influence = 0.35
	seq_f.leaf_start = 0.08
	seq_f.leaf_angle = 28.0
	seq_f.leaf_double = true
	seq_f.leaf_canopy_normals = 0.78
	seq_f.leaf_inner_ao = 0.20
	specs.append({
		"speciesId": 7, "speciesName": "Sequoiadendron", "variant": 0,
		"slug": "sequoiadendron_v0", "seed": 8801,
		"trunk": seq_t, "levels": [seq_b0], "foliage": seq_f,
		"leafTex": "spruce", "barkTint": Color(0.68, 0.38, 0.27), "leafTint": Color(0.26, 0.38, 0.25),
		"backlight": Color(0.24, 0.36, 0.20), "stumpH": 2.8,
	})

	# 8: Cedrus (Arbre Remarquable - Cimetiere Saint-Francois / Pratifori Lebanon Cedar)
	var ced_t := CosmoTrunkParams.new()
	ced_t.quality = 1
	ced_t.height = 20.0
	ced_t.radius_bottom = 0.68
	ced_t.radius_top = 0.12
	ced_t.lean = 0.30
	ced_t.wobble = 0.18
	ced_t.flare = 0.60
	ced_t.sink_depth = 0.45
	var ced_b0 := _branch_level(10, 0.32, 0.96, 84.0, 0.44, 0.55, 2, 0.25, 0.08, true, 0.0,
		_make_curve([Vector2(0.0, 1.0), Vector2(0.6, 0.88), Vector2(1.0, 0.45)]))
	var ced_b1 := _branch_level(3, 0.25, 0.98, 65.0, 0.38, 0.50, 2, 0.20, 0.05, false, 0.0)
	var ced_f := CosmoFoliageParams.new()
	ced_f.type = CosmoFoliageParams.Type.LEAVES
	ced_f.leaf_count = 8
	ced_f.leaf_tip = true
	ced_f.leaf_size = 1.80
	ced_f.leaf_length_influence = 0.30
	ced_f.leaf_start = 0.08
	ced_f.leaf_angle = 20.0
	ced_f.leaf_double = true
	ced_f.leaf_canopy_normals = 0.80
	ced_f.leaf_inner_ao = 0.20
	specs.append({
		"speciesId": 8, "speciesName": "Cedrus", "variant": 0,
		"slug": "cedrus_v0", "seed": 8901,
		"trunk": ced_t, "levels": [ced_b0, ced_b1], "foliage": ced_f,
		"leafTex": "spruce", "barkTint": Color(0.54, 0.49, 0.44), "leafTint": Color(0.27, 0.39, 0.29),
		"backlight": Color(0.24, 0.36, 0.20), "stumpH": 2.6,
	})

	# 9: PlatanusMonumental (Arbre Remarquable - En Ville / Planta Monumental Plane)
	var pm_t := CosmoTrunkParams.new()
	pm_t.quality = 1
	pm_t.height = 22.0
	pm_t.radius_bottom = 0.72
	pm_t.radius_top = 0.14
	pm_t.lean = 0.40
	pm_t.wobble = 0.24
	pm_t.flare = 0.65
	pm_t.sink_depth = 0.45
	var pm_b0 := _branch_level(9, 0.28, 0.92, 52.0, 0.48, 0.62, 2, 0.35, 0.36, true, 0.0)
	var pm_b1 := _branch_level(3, 0.25, 0.96, 46.0, 0.42, 0.58, 2, 0.30, 0.16, false, 0.0)
	var pm_f := CosmoFoliageParams.new()
	pm_f.type = CosmoFoliageParams.Type.LEAVES
	pm_f.leaf_count = 8
	pm_f.leaf_tip = true
	pm_f.leaf_size = 1.85
	pm_f.leaf_length_influence = 0.30
	pm_f.leaf_start = 0.05
	pm_f.leaf_angle = 40.0
	pm_f.leaf_double = true
	pm_f.leaf_canopy_normals = 0.84
	pm_f.leaf_inner_ao = 0.22
	specs.append({
		"speciesId": 9, "speciesName": "PlatanusMonumental", "variant": 0,
		"slug": "platanus_monumental_v0", "seed": 9001,
		"trunk": pm_t, "levels": [pm_b0, pm_b1], "foliage": pm_f,
		"leafTex": "broadleaf", "barkTint": Color(0.75, 0.72, 0.64), "leafTint": Color(0.34, 0.43, 0.24),
		"backlight": Color(0.42, 0.48, 0.18), "stumpH": 2.7,
	})

	# MW5-style Multi-Tree Forest Copses (variant = 2, 3-4 clustered stems spanning 8-12m merged crown, -1.45m slope root sink)
	# 0v2: pinus_copse_v2 (4 clustered Scots pines, canonicalHeightM ~14.5m)
	var cp0_t := CosmoTrunkParams.new()
	cp0_t.quality = 1
	cp0_t.height = 10.8
	cp0_t.radius_bottom = 0.30
	cp0_t.radius_top = 0.04
	cp0_t.lean = 0.95
	cp0_t.wobble = 0.24
	cp0_t.flare = 0.32
	cp0_t.sink_depth = 1.45
	var cp0_b0 := _branch_level(6, 0.46, 0.97, 70.0, 0.38, 0.54, 1, 0.34, 0.16, true, 0.08,
		_make_curve([Vector2(0.0, 1.0), Vector2(0.5, 0.88), Vector2(1.0, 0.35)]))
	var cp0_f := CosmoFoliageParams.new()
	cp0_f.type = CosmoFoliageParams.Type.LEAVES
	cp0_f.leaf_count = 3
	cp0_f.leaf_tip = true
	cp0_f.leaf_size = 2.05
	cp0_f.leaf_length_influence = 0.35
	cp0_f.leaf_start = 0.12
	cp0_f.leaf_angle = 36.0
	cp0_f.leaf_double = true
	cp0_f.leaf_canopy_normals = 0.78
	cp0_f.leaf_inner_ao = 0.24
	specs.append({
		"speciesId": 0, "speciesName": "PinusSylvestris", "variant": 2,
		"slug": "pinus_copse_v2", "seed": 12100,
		"trunk": cp0_t, "levels": [cp0_b0], "foliage": cp0_f,
		"leafTex": "pine", "barkTint": Color(0.72, 0.48, 0.34), "leafTint": Color(0.28, 0.40, 0.24),
		"backlight": Color(0.24, 0.36, 0.20), "stumpH": 2.1,
		"copseStems": [
			Vector4(0.0, 0.0, 0.0, 1.02),
			Vector4(1.85, 0.0, 1.05, 0.94),
			Vector4(-1.75, 0.0, 1.15, 0.90),
			Vector4(0.10, 0.0, -1.95, 0.96),
		],
	})

	# 1v2: quercus_copse_v2 (4 clustered Downy Oaks, canonicalHeightM ~13.5m)
	var cp1_t := CosmoTrunkParams.new()
	cp1_t.quality = 1
	cp1_t.height = 7.6
	cp1_t.radius_bottom = 0.31
	cp1_t.radius_top = 0.05
	cp1_t.lean = 1.05
	cp1_t.wobble = 0.32
	cp1_t.flare = 0.45
	cp1_t.sink_depth = 1.45
	var cp1_b0 := _branch_level(5, 0.26, 0.94, 56.0, 0.52, 0.60, 1, 0.48, 0.28, true, 0.05)
	var cp1_f := CosmoFoliageParams.new()
	cp1_f.type = CosmoFoliageParams.Type.LEAVES
	cp1_f.leaf_count = 3
	cp1_f.leaf_tip = true
	cp1_f.leaf_size = 1.95
	cp1_f.leaf_length_influence = 0.32
	cp1_f.leaf_start = 0.08
	cp1_f.leaf_angle = 40.0
	cp1_f.leaf_double = true
	cp1_f.leaf_canopy_normals = 0.80
	cp1_f.leaf_inner_ao = 0.22
	specs.append({
		"speciesId": 1, "speciesName": "QuercusPubescens", "variant": 2,
		"slug": "quercus_copse_v2", "seed": 12200,
		"trunk": cp1_t, "levels": [cp1_b0], "foliage": cp1_f,
		"leafTex": "oak", "barkTint": Color(0.52, 0.47, 0.42), "leafTint": Color(0.37, 0.43, 0.24),
		"backlight": Color(0.42, 0.48, 0.18), "stumpH": 1.9,
		"copseStems": [
			Vector4(0.0, 0.0, 0.0, 1.02),
			Vector4(1.70, 0.0, 0.95, 0.92),
			Vector4(-1.60, 0.0, 0.95, 0.90),
			Vector4(-0.10, 0.0, -1.75, 0.95),
		],
	})

	# 2v2: populus_copse_v2 (3 clustered Black/Lombardy Poplars / riparian curtain, canonicalHeightM ~15m)
	var cp2_t := CosmoTrunkParams.new()
	cp2_t.quality = 1
	cp2_t.height = 11.2
	cp2_t.radius_bottom = 0.34
	cp2_t.radius_top = 0.04
	cp2_t.lean = 0.45
	cp2_t.wobble = 0.14
	cp2_t.flare = 0.38
	cp2_t.sink_depth = 1.45
	var cp2_b0 := _branch_level(9, 0.20, 0.96, 24.0, 0.30, 0.46, 1, 0.20, 0.86, true, 0.0,
		_make_curve([Vector2(0.0, 0.65), Vector2(0.5, 1.0), Vector2(1.0, 0.32)]))
	var cp2_f := CosmoFoliageParams.new()
	cp2_f.type = CosmoFoliageParams.Type.LEAVES
	cp2_f.leaf_count = 5
	cp2_f.leaf_tip = true
	cp2_f.leaf_size = 1.80
	cp2_f.leaf_length_influence = 0.28
	cp2_f.leaf_start = 0.06
	cp2_f.leaf_angle = 32.0
	cp2_f.leaf_double = true
	cp2_f.leaf_canopy_normals = 0.78
	cp2_f.leaf_inner_ao = 0.24
	specs.append({
		"speciesId": 2, "speciesName": "PopulusNigra", "variant": 2,
		"slug": "populus_copse_v2", "seed": 12300,
		"trunk": cp2_t, "levels": [cp2_b0], "foliage": cp2_f,
		"leafTex": "broadleaf", "barkTint": Color(0.62, 0.59, 0.54), "leafTint": Color(0.35, 0.45, 0.25),
		"backlight": Color(0.42, 0.48, 0.18), "stumpH": 2.3,
		"copseStems": [
			Vector4(0.0, 0.0, 0.0, 1.04),
			Vector4(2.55, 0.0, 1.45, 0.95),
			Vector4(-2.45, 0.0, -1.55, 0.91),
		],
	})

	# 5v2: picea_copse_v2 (4 clustered Alpine Spruces, canonicalHeightM ~14.2m)
	var cp5_t := CosmoTrunkParams.new()
	cp5_t.quality = 1
	cp5_t.height = 13.5
	cp5_t.radius_bottom = 0.29
	cp5_t.radius_top = 0.02
	cp5_t.lean = 0.22
	cp5_t.wobble = 0.10
	cp5_t.flare = 0.34
	cp5_t.sink_depth = 1.45
	var cp5_b0 := _branch_level(9, 0.18, 0.96, 84.0, 0.32, 0.48, 1, 0.12, -0.50, false, 0.0,
		_make_curve([Vector2(0.0, 0.95), Vector2(0.55, 0.58), Vector2(1.0, 0.10)]))
	var cp5_f := CosmoFoliageParams.new()
	cp5_f.type = CosmoFoliageParams.Type.LEAVES
	cp5_f.leaf_count = 3
	cp5_f.leaf_tip = true
	cp5_f.leaf_size = 1.95
	cp5_f.leaf_length_influence = 0.35
	cp5_f.leaf_start = 0.06
	cp5_f.leaf_angle = 28.0
	cp5_f.leaf_double = true
	cp5_f.leaf_canopy_normals = 0.76
	cp5_f.leaf_inner_ao = 0.20
	specs.append({
		"speciesId": 5, "speciesName": "PiceaAbies", "variant": 2,
		"slug": "picea_copse_v2", "seed": 12400,
		"trunk": cp5_t, "levels": [cp5_b0], "foliage": cp5_f,
		"leafTex": "spruce", "barkTint": Color(0.48, 0.39, 0.33), "leafTint": Color(0.24, 0.36, 0.24),
		"backlight": Color(0.24, 0.36, 0.20), "stumpH": 2.0,
		"copseStems": [
			Vector4(0.0, 0.0, 0.0, 1.02),
			Vector4(1.80, 0.0, 1.00, 0.92),
			Vector4(-1.70, 0.0, 1.05, 0.88),
			Vector4(0.08, 0.0, -1.85, 0.95),
		],
	})

	return specs


func _configure_tree(tree: CosmoTree, spec: Dictionary, generate_lod: bool, create_foliage: bool) -> void:
	tree.auto_generate = false
	tree.noise_seed = spec["seed"]
	tree.trunk_params = (spec["trunk"] as CosmoTrunkParams).duplicate(true)
	var lvls: Array[CosmoBranchLevel] = []
	for l: CosmoBranchLevel in spec["levels"]:
		lvls.append(l.duplicate(true))
	tree.branch_levels = lvls
	tree.foliage_params = (spec["foliage"] as CosmoFoliageParams).duplicate(true)
	tree.generate_lod = generate_lod
	tree.combine_trunk_and_foliage = true
	tree.create_trunk = true
	tree.create_foliage = create_foliage
	tree.lod_trunk_share = 0.34
	tree.texel_density = 256.0
	tree.trunk_material = _make_bark_mat(spec["barkTint"])
	tree.foliage_material = _make_leaf_mat(spec["leafTex"], spec["leafTint"], spec["backlight"])


func _build_snapped_stump_mesh(spec: Dictionary) -> ArrayMesh:
	var stump_h: float = spec["stumpH"]
	var src_trunk: CosmoTrunkParams = spec["trunk"]
	var t_ratio := clampf(stump_h / maxf(src_trunk.height, 1.0), 0.08, 0.65)
	var stump_params := src_trunk.duplicate(true) as CosmoTrunkParams
	stump_params.height = stump_h
	stump_params.radius_top = lerpf(src_trunk.radius_bottom, src_trunk.radius_top, t_ratio) * 0.94
	stump_params.lean = src_trunk.lean * t_ratio * 0.45
	stump_params.wobble = src_trunk.wobble * 0.35
	stump_params.quality = 1
	stump_params.flare_height = clampf(src_trunk.flare_height / t_ratio, 0.20, 0.85)

	var rng := RandomNumberGenerator.new()
	rng.seed = int(spec["seed"]) + 991

	var radial := 8
	var rings := 5
	var sink := stump_params.sink_depth
	var vertices := PackedVector3Array()
	var indices := PackedInt32Array()
	var uvs := PackedVector2Array()
	var colors := PackedColorArray()

	var ring_stride := radial + 1
	var phase := float(posmod(hash(int(spec["seed"])), 10000)) / 10000.0
	var lean_dir := Vector3(cos(phase * TAU), 0.0, sin(phase * TAU)) * stump_params.lean

	for r in rings + 1:
		var p := float(r) / rings
		var y := -sink if r == 0 else lerpf(0.0, stump_h, p)
		var base_rad := lerpf(stump_params.radius_bottom, stump_params.radius_top, p)
		if r <= 2:
			base_rad *= 1.0 + stump_params.flare * pow(1.0 - p * 1.4, 2.0) * 0.45
		var center := Vector3(lean_dir.x * p * p, y, lean_dir.z * p * p)
		for j in radial:
			var ang := TAU * float(j) / radial
			var splinter := 0.0
			if r == rings:
				# Jagged artillery-sheared splinters at top rim
				splinter = rng.randf_range(-0.18, 0.32) if (j % 2 == 0) else rng.randf_range(-0.28, 0.08)
			var pt := center + Vector3(cos(ang) * base_rad, splinter, sin(ang) * base_rad)
			vertices.push_back(pt)
			uvs.push_back(Vector2(float(j) / radial, y * 0.5))
			var ao := clampf(lerpf(0.30, 0.72, p), 0.15, 1.0)
			colors.push_back(Color(ao, 0.0, phase, clampf(maxf(y, 0.0) / stump_h, 0.0, 1.0)))
		# Seam vertex
		vertices.push_back(vertices[vertices.size() - radial])
		uvs.push_back(Vector2(1.0, y * 0.5))
		colors.push_back(colors[colors.size() - radial])

	for r in rings:
		for j in radial:
			var a := r * ring_stride + j
			var b := a + 1
			var c := a + ring_stride
			var d := c + 1
			indices.append_array(PackedInt32Array([d, c, a, d, a, b]))

	# Jagged inner apex cap
	var apex_idx := vertices.size()
	vertices.push_back(Vector3(lean_dir.x, stump_h - 0.18, lean_dir.z))
	uvs.push_back(Vector2(0.5, stump_h * 0.5))
	colors.push_back(Color(0.22, 0.0, phase, 0.95))
	var top_ring := rings * ring_stride
	for j in radial:
		indices.append_array(PackedInt32Array([apex_idx, top_ring + j, top_ring + j + 1]))

	var mesh := MeshUtils.build_mesh(vertices, indices, false, uvs, colors)
	mesh.surface_set_name(0, TreeBuilder.TRUNK_SURFACE_NAME)
	return mesh


func _darken_charred_mesh(src: ArrayMesh) -> ArrayMesh:
	var out := ArrayMesh.new()
	for s in src.get_surface_count():
		var arrays := src.surface_get_arrays(s)
		var colors: PackedColorArray = arrays[Mesh.ARRAY_COLOR]
		if not colors.is_empty():
			for i in colors.size():
				var c := colors[i]
				colors[i] = Color(clampf(c.r * 0.35, 0.15, 0.45), c.g * 0.65, c.b, c.a)
			arrays[Mesh.ARRAY_COLOR] = colors
		out.add_surface_from_arrays(src.surface_get_primitive_type(s), arrays)
		out.surface_set_name(s, src.surface_get_name(s))
	return out


func _verify_mesh_colors(mesh: ArrayMesh, label: String) -> void:
	var has_flex := false
	for s in mesh.get_surface_count():
		var arrays := mesh.surface_get_arrays(s)
		var colors: PackedColorArray = arrays[Mesh.ARRAY_COLOR]
		if colors.is_empty():
			push_error("Missing ARRAY_COLOR on %s surface %d" % [label, s])
			quit(3)
			return
		for c in colors:
			if c.g > 0.05:
				has_flex = true
				break
	if not has_flex and not label.ends_with("SnappedStump"):
		push_error("Zero flex gradient on %s" % label)
		quit(4)


func _merge_stem_meshes(meshes: Array[ArrayMesh], stems: Array) -> ArrayMesh:
	var surf_buckets: Dictionary = {}
	var surf_order: Array[String] = []
	var surf_mats: Dictionary = {}

	for k in meshes.size():
		var src := meshes[k]
		var stem: Vector4 = stems[k]
		var offset := Vector3(stem.x, stem.y, stem.z)
		var sc := stem.w
		var yaw := float(k) * 2.0943951
		var rot := Basis(Vector3.UP, yaw)
		var xform := Transform3D(rot.scaled(Vector3(sc, sc, sc)), offset)
		var n_rot := rot

		for s in src.get_surface_count():
			var sname := src.surface_get_name(s)
			if sname.is_empty():
				sname = "surface_%d" % s
			if not surf_buckets.has(sname):
				surf_buckets[sname] = {
					"verts": PackedVector3Array(),
					"norms": PackedVector3Array(),
					"uvs": PackedVector2Array(),
					"colors": PackedColorArray(),
					"indices": PackedInt32Array(),
				}
				surf_order.append(sname)
				surf_mats[sname] = src.surface_get_material(s)

			var b: Dictionary = surf_buckets[sname]
			var arrays := src.surface_get_arrays(s)
			var v_arr: PackedVector3Array = arrays[Mesh.ARRAY_VERTEX]
			var n_arr: PackedVector3Array = arrays[Mesh.ARRAY_NORMAL]
			var uv_arr: PackedVector2Array = arrays[Mesh.ARRAY_TEX_UV]
			var c_arr: PackedColorArray = arrays[Mesh.ARRAY_COLOR]
			var i_arr: PackedInt32Array = arrays[Mesh.ARRAY_INDEX]

			var base_v := (b["verts"] as PackedVector3Array).size()
			var dst_v: PackedVector3Array = b["verts"]
			var dst_n: PackedVector3Array = b["norms"]
			var dst_uv: PackedVector2Array = b["uvs"]
			var dst_c: PackedColorArray = b["colors"]
			var dst_i: PackedInt32Array = b["indices"]

			for vi in v_arr.size():
				dst_v.push_back(xform * v_arr[vi])
				dst_n.push_back((n_rot * n_arr[vi]).normalized())
				if vi < uv_arr.size():
					dst_uv.push_back(uv_arr[vi])
				if vi < c_arr.size():
					dst_c.push_back(c_arr[vi])
			for ii in i_arr.size():
				dst_i.push_back(base_v + i_arr[ii])

	var out := ArrayMesh.new()
	for sname: String in surf_order:
		var b: Dictionary = surf_buckets[sname]
		var arr := []
		arr.resize(Mesh.ARRAY_MAX)
		arr[Mesh.ARRAY_VERTEX] = b["verts"]
		arr[Mesh.ARRAY_NORMAL] = b["norms"]
		if not (b["uvs"] as PackedVector2Array).is_empty():
			arr[Mesh.ARRAY_TEX_UV] = b["uvs"]
		if not (b["colors"] as PackedColorArray).is_empty():
			arr[Mesh.ARRAY_COLOR] = b["colors"]
		arr[Mesh.ARRAY_INDEX] = b["indices"]
		out.add_surface_from_arrays(Mesh.PRIMITIVE_TRIANGLES, arr)
		var si := out.get_surface_count() - 1
		out.surface_set_name(si, sname)
		if surf_mats[sname] != null:
			out.surface_set_material(si, surf_mats[sname])
	return out


func _compute_octahedral_bounds(mesh: ArrayMesh) -> Dictionary:
	var bounds := mesh.get_aabb()
	var center := Vector3(0.0, bounds.get_center().y, 0.0)
	var radius := 0.0
	for s in mesh.get_surface_count():
		var verts: PackedVector3Array = mesh.surface_get_arrays(s)[Mesh.ARRAY_VERTEX]
		for v: Vector3 in verts:
			radius = maxf(radius, v.distance_squared_to(center))
	radius = sqrt(radius)
	var frame_pixels := floori(float(IMPOSTOR_RES) / IMPOSTOR_FRAMES / 4.0) * 4.0
	var imp_scale := radius * frame_pixels / maxf(1.0, frame_pixels - 4.0)
	return {"scale": imp_scale, "offsetY": center.y}


func _bake_archetype(spec: Dictionary, capture_impostors: bool) -> Dictionary:
	var slug: String = spec["slug"]
	var is_copse: bool = spec.has("copseStems")

	var lod0: ArrayMesh
	var lod1: ArrayMesh
	var lod2: ArrayMesh
	var charred_lod: ArrayMesh
	var stump_mesh: ArrayMesh

	var imp_scale := 0.0
	var imp_offset_y := 0.0
	var variant := int(spec["variant"])
	var species_id := int(spec["speciesId"])
	var imp_alb_rel := slug + "_impostor_albedo.png"
	var imp_nrm_rel := slug + "_impostor_normal.png"
	var reuse_canonical_impostor := (variant == 1 and _canonical_impostors.has(species_id))

	if not is_copse:
		var intact_tree := CosmoTree.new()
		_configure_tree(intact_tree, spec, true, true)
		get_root().add_child(intact_tree)
		intact_tree.generate()

		lod0 = intact_tree.get_meshes(0)[0].mesh as ArrayMesh
		lod1 = intact_tree.get_meshes(1)[0].mesh as ArrayMesh
		lod2 = intact_tree.get_meshes(2)[0].mesh as ArrayMesh
		_verify_mesh_colors(lod0, slug + "_LOD0")
		_verify_mesh_colors(lod1, slug + "_LOD1")
		_verify_mesh_colors(lod2, slug + "_LOD2")

		if reuse_canonical_impostor:
			var canon: Dictionary = _canonical_impostors[species_id]
			imp_alb_rel = String(canon["albedo"])
			imp_nrm_rel = String(canon["normal"])
			imp_scale = float(canon["scale"])
			imp_offset_y = float(canon["offsetY"])
			# Remove stale unrendered variant=1 impostor PNGs so disk & VRAM stay strictly inside budget
			var stale_alb := _out_dir.path_join(slug + "_impostor_albedo.png")
			var stale_nrm := _out_dir.path_join(slug + "_impostor_normal.png")
			if FileAccess.file_exists(stale_alb):
				DirAccess.remove_absolute(stale_alb)
			if FileAccess.file_exists(stale_nrm):
				DirAccess.remove_absolute(stale_nrm)
		else:
			var ob := _compute_octahedral_bounds(lod0)
			imp_scale = float(ob["scale"])
			imp_offset_y = float(ob["offsetY"])
			if capture_impostors:
				var imp := await ImpostorGen.bake_octahedral_images(intact_tree, IMPOSTOR_FRAMES, IMPOSTOR_RES)
				var alb_img: Image = imp["albedo"]
				var nrm_img: Image = imp["normal"]
				alb_img.save_png(_out_dir.path_join(imp_alb_rel))
				nrm_img.save_png(_out_dir.path_join(imp_nrm_rel))
				imp_scale = float(imp["scale"])
				imp_offset_y = float((imp["position_offset"] as Vector3).y)
			if variant == 0:
				_canonical_impostors[species_id] = {
					"albedo": imp_alb_rel,
					"normal": imp_nrm_rel,
					"scale": imp_scale,
					"offsetY": imp_offset_y,
				}

		intact_tree.queue_free()

		var charred_spec := spec.duplicate(false)
		var charred_levels: Array[CosmoBranchLevel] = []
		for l: CosmoBranchLevel in spec["levels"]:
			var cl := l.duplicate(true) as CosmoBranchLevel
			cl.broken_chance = maxf(cl.broken_chance, 0.35)
			charred_levels.append(cl)
		charred_spec["levels"] = charred_levels
		var charred_tree := CosmoTree.new()
		_configure_tree(charred_tree, charred_spec, true, false)
		get_root().add_child(charred_tree)
		charred_tree.generate()
		charred_lod = _darken_charred_mesh(charred_tree.get_meshes(2)[0].mesh as ArrayMesh)
		_verify_mesh_colors(charred_lod, slug + "_CharredSkeleton")
		charred_tree.queue_free()

		stump_mesh = _build_snapped_stump_mesh(spec)
		_verify_mesh_colors(stump_mesh, slug + "_SnappedStump")
	else:
		var stems: Array = spec["copseStems"]
		var lod0_parts: Array[ArrayMesh] = []
		var lod1_parts: Array[ArrayMesh] = []
		var lod2_parts: Array[ArrayMesh] = []
		var charred_parts: Array[ArrayMesh] = []
		var stump_parts: Array[ArrayMesh] = []

		for k in stems.size():
			var stem_spec := spec.duplicate(false)
			stem_spec["seed"] = int(spec["seed"]) + k * 137
			var st_tree := CosmoTree.new()
			_configure_tree(st_tree, stem_spec, true, true)
			get_root().add_child(st_tree)
			st_tree.generate()
			lod0_parts.append(st_tree.get_meshes(0)[0].mesh as ArrayMesh)
			lod1_parts.append(st_tree.get_meshes(1)[0].mesh as ArrayMesh)
			lod2_parts.append(st_tree.get_meshes(2)[0].mesh as ArrayMesh)
			st_tree.queue_free()

			var c_spec := stem_spec.duplicate(false)
			var c_levels: Array[CosmoBranchLevel] = []
			for l: CosmoBranchLevel in stem_spec["levels"]:
				var cl := l.duplicate(true) as CosmoBranchLevel
				cl.broken_chance = maxf(cl.broken_chance, 0.35)
				c_levels.append(cl)
			c_spec["levels"] = c_levels
			var ch_tree := CosmoTree.new()
			_configure_tree(ch_tree, c_spec, true, false)
			get_root().add_child(ch_tree)
			ch_tree.generate()
			charred_parts.append(_darken_charred_mesh(ch_tree.get_meshes(2)[0].mesh as ArrayMesh))
			ch_tree.queue_free()

			stump_parts.append(_build_snapped_stump_mesh(stem_spec))

		lod0 = _merge_stem_meshes(lod0_parts, stems)
		lod1 = _merge_stem_meshes(lod1_parts, stems)
		lod2 = _merge_stem_meshes(lod2_parts, stems)
		charred_lod = _merge_stem_meshes(charred_parts, stems)
		stump_mesh = _merge_stem_meshes(stump_parts, stems)

		_verify_mesh_colors(lod0, slug + "_LOD0")
		_verify_mesh_colors(lod1, slug + "_LOD1")
		_verify_mesh_colors(lod2, slug + "_LOD2")
		_verify_mesh_colors(charred_lod, slug + "_CharredSkeleton")
		_verify_mesh_colors(stump_mesh, slug + "_SnappedStump")

		var ob := _compute_octahedral_bounds(lod0)
		imp_scale = float(ob["scale"])
		imp_offset_y = float(ob["offsetY"])
		if capture_impostors:
			var copse_host := CosmoTree.new()
			copse_host.auto_generate = false
			get_root().add_child(copse_host)
			# CosmoTree._ready() unconditionally invokes generate() once; replace its placeholder nodes with merged lod0.
			for child in copse_host.get_children():
				copse_host.remove_child(child)
				child.free()
			var copse_mi := MeshInstance3D.new()
			copse_mi.name = CosmoTree.COMBINED_NODE_NAME
			copse_mi.mesh = lod0
			copse_host.add_child(copse_mi)
			var imp := await ImpostorGen.bake_octahedral_images(copse_host, IMPOSTOR_FRAMES, IMPOSTOR_RES)
			var alb_img: Image = imp["albedo"]
			var nrm_img: Image = imp["normal"]
			alb_img.save_png(_out_dir.path_join(slug + "_impostor_albedo.png"))
			nrm_img.save_png(_out_dir.path_join(slug + "_impostor_normal.png"))
			imp_scale = float(imp["scale"])
			imp_offset_y = float((imp["position_offset"] as Vector3).y)
			copse_host.queue_free()

	var bounds := lod0.get_aabb()
	var canon_h := maxf(bounds.end.y, (spec["trunk"] as CosmoTrunkParams).height)
	var canon_r := (spec["trunk"] as CosmoTrunkParams).radius_bottom

	# Export single GLB containing all 5 named MeshInstance3D states (no embedded textures)
	var export_root := Node3D.new()
	export_root.name = slug
	var states := {
		"Intact_LOD0": lod0,
		"Intact_LOD1": lod1,
		"Intact_LOD2": lod2,
		"SnappedStump": stump_mesh,
		"CharredSkeleton": charred_lod,
	}
	for node_name: String in states:
		var mi := MeshInstance3D.new()
		mi.name = node_name
		mi.mesh = states[node_name]
		export_root.add_child(mi)
		mi.owner = export_root

	var doc := GLTFDocument.new()
	doc.set_image_format("None")
	var state := GLTFState.new()
	var glb_path := _out_dir.path_join(slug + ".glb")
	var err := doc.append_from_scene(export_root, state)
	if err == OK:
		err = doc.write_to_filesystem(state, glb_path)
	export_root.free()
	if err != OK:
		push_error("GLTF export failed for %s: %s" % [slug, error_string(err)])
		quit(5)

	var bark_c: Color = spec["barkTint"]
	var leaf_c: Color = spec["leafTint"]
	return {
		"speciesId": int(spec["speciesId"]),
		"speciesName": String(spec["speciesName"]),
		"variant": int(spec["variant"]),
		"slug": slug,
		"glb": slug + ".glb",
		"leafTexture": "textures/branchlet_%s.png" % spec["leafTex"],
		"barkTexture": "textures/bark.png",
		"barkNormalTexture": "textures/bark_furrow_normal.png",
		"barkTint": [bark_c.r, bark_c.g, bark_c.b],
		"leafTint": [leaf_c.r, leaf_c.g, leaf_c.b],
		"canonicalHeightM": snappedf(canon_h, 0.01),
		"canonicalRadiusM": snappedf(canon_r, 0.001),
		"impostorAlbedo": imp_alb_rel,
		"impostorNormal": imp_nrm_rel,
		"impostorFrames": IMPOSTOR_FRAMES,
		"impostorScale": snappedf(imp_scale, 0.01),
		"impostorOffsetY": snappedf(imp_offset_y, 0.01),
		"lod0Tris": MeshUtils.count_triangles(lod0),
		"lod1Tris": MeshUtils.count_triangles(lod1),
		"lod2Tris": MeshUtils.count_triangles(lod2),
	}
