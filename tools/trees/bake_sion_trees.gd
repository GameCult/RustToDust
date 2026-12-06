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
const IMPOSTOR_RES: int = 384  # 6x6 cells of 64x64 px

var _repo_root: String
var _out_dir: String
var _tex_dir: String
var _bark_tex: Texture2D
var _leaf_textures: Dictionary = {}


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
	var copies := {
		"res://addons/cosmo_tree_gen/textures/bark.png": "bark.png",
		"res://addons/cosmo_tree_gen/textures/branchlet_01.png": "branchlet_broadleaf.png",
		"res://demo/textures/branchlet_02.png": "branchlet_oak.png",
		"res://addons/cosmo_tree_gen/textures/branchlet_03.png": "branchlet_orchard.png",
		"res://demo/textures/branchlet_04.png": "branchlet_birch.png",
		"res://demo/textures/branchlet_06.png": "branchlet_spruce.png",
		"res://demo/textures/branchlet_07.png": "branchlet_pine.png",
	}
	for src_res: String in copies:
		var src_abs := ProjectSettings.globalize_path(src_res)
		var dst_abs := _tex_dir.path_join(copies[src_res])
		var img := Image.load_from_file(src_abs)
		if img == null:
			push_error("Failed to load texture: %s" % src_abs)
			quit(2)
			return
		img.save_png(dst_abs)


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
	mat.set_shader_parameter("ao_light_affect", 0.55)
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
		f.leaf_canopy_normals = 0.65
		f.leaf_inner_ao = 0.40
		specs.append({
			"speciesId": 0, "speciesName": "PinusSylvestris", "variant": v,
			"slug": "pinus_sylvestris_v%d" % v, "seed": 1100 + v * 37,
			"trunk": t, "levels": [b0, b1], "foliage": f,
			"leafTex": "pine", "barkTint": Color(0.76, 0.54, 0.40), "leafTint": Color(0.56, 0.68, 0.44),
			"backlight": Color(0.32, 0.42, 0.18), "stumpH": 2.2 + v * 0.3,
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
		f.leaf_canopy_normals = 0.70
		f.leaf_inner_ao = 0.38
		specs.append({
			"speciesId": 1, "speciesName": "QuercusPubescens", "variant": v,
			"slug": "quercus_pubescens_v%d" % v, "seed": 2200 + v * 41,
			"trunk": t, "levels": [b0, b1], "foliage": f,
			"leafTex": "oak", "barkTint": Color(0.56, 0.50, 0.44), "leafTint": Color(0.62, 0.70, 0.40),
			"backlight": Color(0.38, 0.46, 0.20), "stumpH": 1.9 + v * 0.4,
		})

	# 2: PopulusNigra (Black Poplar - Rhone levees & valley floor)
	for v in 2:
		var t := CosmoTrunkParams.new()
		t.quality = 1
		t.height = 19.5 if v == 0 else 17.0
		t.radius_bottom = 0.38 if v == 0 else 0.33
		t.radius_top = 0.04
		t.lean = 0.28 if v == 0 else 0.45
		t.wobble = 0.14
		t.flare = 0.40
		t.sink_depth = 0.35
		var b0 := _branch_level(11 if v == 0 else 9, 0.24, 0.95, 28.0, 0.32, 0.48, 2, 0.22, 0.85, true, 0.0,
			_make_curve([Vector2(0.0, 0.65), Vector2(0.5, 1.0), Vector2(1.0, 0.35)]))
		var b1 := _branch_level(3, 0.25, 0.98, 28.0, 0.38, 0.55, 2, 0.22, 0.50, false, 0.0)
		var f := CosmoFoliageParams.new()
		f.type = CosmoFoliageParams.Type.LEAVES
		f.leaf_count = 7
		f.leaf_tip = true
		f.leaf_size = 1.25
		f.leaf_length_influence = 0.25
		f.leaf_start = 0.05
		f.leaf_angle = 32.0
		f.leaf_double = true
		f.leaf_canopy_normals = 0.60
		f.leaf_inner_ao = 0.42
		specs.append({
			"speciesId": 2, "speciesName": "PopulusNigra", "variant": v,
			"slug": "populus_nigra_v%d" % v, "seed": 3300 + v * 53,
			"trunk": t, "levels": [b0, b1], "foliage": f,
			"leafTex": "broadleaf", "barkTint": Color(0.68, 0.65, 0.58), "leafTint": Color(0.66, 0.78, 0.46),
			"backlight": Color(0.45, 0.55, 0.25), "stumpH": 2.4 + v * 0.3,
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
		t.flare = 0.45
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
		f.leaf_canopy_normals = 0.72
		f.leaf_inner_ao = 0.42
		specs.append({
			"speciesId": 3, "speciesName": "PlatanusAcerifolia", "variant": v,
			"slug": "platanus_acerifolia_v%d" % v, "seed": 4400 + v * 61,
			"trunk": t, "levels": [b0, b1], "foliage": f,
			"leafTex": "broadleaf", "barkTint": Color(0.76, 0.72, 0.62), "leafTint": Color(0.64, 0.76, 0.42),
			"backlight": Color(0.45, 0.52, 0.24), "stumpH": 2.3 + v * 0.4,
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
		f.leaf_canopy_normals = 0.55
		f.leaf_inner_ao = 0.50
		specs.append({
			"speciesId": 4, "speciesName": "BetulaPendula", "variant": v,
			"slug": "betula_pendula_v%d" % v, "seed": 5500 + v * 67,
			"trunk": t, "levels": [b0, b1], "foliage": f,
			"leafTex": "birch", "barkTint": Color(0.92, 0.90, 0.86), "leafTint": Color(0.70, 0.82, 0.46),
			"backlight": Color(0.48, 0.56, 0.26), "stumpH": 1.8 + v * 0.3,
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
		f.leaf_canopy_normals = 0.55
		f.leaf_inner_ao = 0.42
		specs.append({
			"speciesId": 5, "speciesName": "PiceaAbies", "variant": v,
			"slug": "picea_abies_v%d" % v, "seed": 6600 + v * 71,
			"trunk": t, "levels": [b0], "foliage": f,
			"leafTex": "spruce", "barkTint": Color(0.54, 0.42, 0.34), "leafTint": Color(0.42, 0.56, 0.36),
			"backlight": Color(0.24, 0.34, 0.16), "stumpH": 2.0 + v * 0.4,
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
		f.leaf_canopy_normals = 0.72
		f.leaf_inner_ao = 0.45
		specs.append({
			"speciesId": 6, "speciesName": "MalusOrchard", "variant": v,
			"slug": "malus_orchard_v%d" % v, "seed": 7700 + v * 79,
			"trunk": t, "levels": [b0, b1], "foliage": f,
			"leafTex": "orchard", "barkTint": Color(0.62, 0.54, 0.46), "leafTint": Color(0.68, 0.78, 0.44),
			"backlight": Color(0.45, 0.52, 0.24), "stumpH": 1.6 + v * 0.2,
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
	seq_f.leaf_canopy_normals = 0.60
	seq_f.leaf_inner_ao = 0.38
	specs.append({
		"speciesId": 7, "speciesName": "Sequoiadendron", "variant": 0,
		"slug": "sequoiadendron_v0", "seed": 8801,
		"trunk": seq_t, "levels": [seq_b0], "foliage": seq_f,
		"leafTex": "spruce", "barkTint": Color(0.72, 0.42, 0.30), "leafTint": Color(0.46, 0.60, 0.38),
		"backlight": Color(0.28, 0.38, 0.18), "stumpH": 2.8,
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
	ced_f.leaf_canopy_normals = 0.68
	ced_f.leaf_inner_ao = 0.36
	specs.append({
		"speciesId": 8, "speciesName": "Cedrus", "variant": 0,
		"slug": "cedrus_v0", "seed": 8901,
		"trunk": ced_t, "levels": [ced_b0, ced_b1], "foliage": ced_f,
		"leafTex": "spruce", "barkTint": Color(0.58, 0.52, 0.46), "leafTint": Color(0.48, 0.64, 0.46),
		"backlight": Color(0.30, 0.42, 0.24), "stumpH": 2.6,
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
	pm_f.leaf_canopy_normals = 0.74
	pm_f.leaf_inner_ao = 0.40
	specs.append({
		"speciesId": 9, "speciesName": "PlatanusMonumental", "variant": 0,
		"slug": "platanus_monumental_v0", "seed": 9001,
		"trunk": pm_t, "levels": [pm_b0, pm_b1], "foliage": pm_f,
		"leafTex": "broadleaf", "barkTint": Color(0.78, 0.74, 0.64), "leafTint": Color(0.64, 0.76, 0.42),
		"backlight": Color(0.45, 0.52, 0.24), "stumpH": 2.7,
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
	tree.texel_density = 64.0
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


func _bake_archetype(spec: Dictionary, capture_impostors: bool) -> Dictionary:
	var slug: String = spec["slug"]

	var intact_tree := CosmoTree.new()
	_configure_tree(intact_tree, spec, true, true)
	get_root().add_child(intact_tree)
	intact_tree.generate()

	var lod0 := intact_tree.get_meshes(0)[0].mesh as ArrayMesh
	var lod1 := intact_tree.get_meshes(1)[0].mesh as ArrayMesh
	var lod2 := intact_tree.get_meshes(2)[0].mesh as ArrayMesh
	_verify_mesh_colors(lod0, slug + "_LOD0")
	_verify_mesh_colors(lod1, slug + "_LOD1")
	_verify_mesh_colors(lod2, slug + "_LOD2")

	var bounds := lod0.get_aabb()
	var canon_h := maxf(bounds.end.y, (spec["trunk"] as CosmoTrunkParams).height)
	var canon_r := (spec["trunk"] as CosmoTrunkParams).radius_bottom

	var imp_scale := canon_h * 0.65
	var imp_offset_y := canon_h * 0.5
	if capture_impostors:
		var imp := await ImpostorGen.bake_octahedral_images(intact_tree, IMPOSTOR_FRAMES, IMPOSTOR_RES)
		var alb_img: Image = imp["albedo"]
		var nrm_img: Image = imp["normal"]
		alb_img.save_png(_out_dir.path_join(slug + "_impostor_albedo.png"))
		nrm_img.save_png(_out_dir.path_join(slug + "_impostor_normal.png"))
		imp_scale = float(imp["scale"])
		imp_offset_y = float((imp["position_offset"] as Vector3).y)

	intact_tree.queue_free()

	# Charred skeleton: leafless, broken limbs, darkened COLOR.r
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
	var charred_lod := _darken_charred_mesh(charred_tree.get_meshes(2)[0].mesh as ArrayMesh)
	_verify_mesh_colors(charred_lod, slug + "_CharredSkeleton")
	charred_tree.queue_free()

	var stump_mesh := _build_snapped_stump_mesh(spec)
	_verify_mesh_colors(stump_mesh, slug + "_SnappedStump")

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
		"barkTint": [bark_c.r, bark_c.g, bark_c.b],
		"leafTint": [leaf_c.r, leaf_c.g, leaf_c.b],
		"canonicalHeightM": snappedf(canon_h, 0.01),
		"canonicalRadiusM": snappedf(canon_r, 0.001),
		"impostorAlbedo": slug + "_impostor_albedo.png",
		"impostorNormal": slug + "_impostor_normal.png",
		"impostorFrames": IMPOSTOR_FRAMES,
		"impostorScale": snappedf(imp_scale, 0.01),
		"impostorOffsetY": snappedf(imp_offset_y, 0.01),
		"lod0Tris": MeshUtils.count_triangles(lod0),
		"lod1Tris": MeshUtils.count_triangles(lod1),
		"lod2Tris": MeshUtils.count_triangles(lod2),
	}
