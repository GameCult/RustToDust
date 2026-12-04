#!/usr/bin/env python3
"""
Blender 5.3.0 headless preview renderer for Sion, Switzerland 3km tiled map assets.
Produces:
  - tools/maps/sion/previews/sion_3km_overview.png
  - tools/maps/sion/previews/sion_lod1_closeup.png
"""

from __future__ import annotations

import json
import math
import struct
import sys
from pathlib import Path

import bpy
import numpy as np
from mathutils import Vector


def clear_scene() -> None:
    bpy.ops.wm.read_factory_settings(use_empty=True)


def create_terrain_mesh(hm_path: Path, meta: dict) -> bpy.types.Object:
    grid_res = int(meta["gridRes"])
    size_m = float(meta["sizeMeters"])
    half = size_m * 0.5
    step = size_m / (grid_res - 1)

    raw = hm_path.read_bytes()
    expected = grid_res * grid_res * 4
    if len(raw) != expected:
        raise RuntimeError(f"heightmap.f32 size mismatch: {len(raw)} != {expected}")
    heights = np.frombuffer(raw, dtype="<f4").reshape(grid_res, grid_res)

    # Map RustToDust (X, Y_up, Z_south) -> Blender (X_east, Y_north = -Z_south, Z_up = Y_up)
    xs = -half + np.arange(grid_res, dtype=np.float32) * step
    zs = -half + np.arange(grid_res, dtype=np.float32) * step
    gx, gz = np.meshgrid(xs, zs)  # (grid_res, grid_res), row iz=0..N-1 (North->South)
    verts_np = np.column_stack([gx.ravel(), (-gz).ravel(), heights.ravel()]).astype(np.float32)

    # Quad indices: iz increases southward (-Y_bl), ix increases eastward (+X_bl)
    # CCW looking from +Z_bl: (r1+ix) -> (r1+ix+1) -> (r0+ix+1) -> (r0+ix)
    ix = np.arange(grid_res - 1, dtype=np.int32)
    iz = np.arange(grid_res - 1, dtype=np.int32)
    ixg, izg = np.meshgrid(ix, iz)
    r0 = izg * grid_res + ixg
    r1 = (izg + 1) * grid_res + ixg
    quads = np.stack([r1, r1 + 1, r0 + 1, r0], axis=-1).reshape(-1, 4)

    mesh = bpy.data.meshes.new("SionTerrainMesh")
    n_verts = len(verts_np)
    n_faces = len(quads)
    mesh.vertices.add(n_verts)
    mesh.vertices.foreach_set("co", verts_np.ravel())
    mesh.loops.add(n_faces * 4)
    mesh.loops.foreach_set("vertex_index", quads.ravel())
    mesh.polygons.add(n_faces)
    mesh.polygons.foreach_set("loop_start", np.arange(0, n_faces * 4, 4, dtype=np.int32))
    mesh.polygons.foreach_set("loop_total", np.full(n_faces, 4, dtype=np.int32))
    mesh.polygons.foreach_set("use_smooth", [True] * n_faces)

    # UV coordinates matching terrain_surface.png (row 0 = North -> v=1.0, row H-1 = South -> v=0.0)
    u_vert = (gx.ravel() + half) / size_m
    v_vert = 1.0 - (gz.ravel() + half) / size_m
    uv_vert = np.column_stack([u_vert, v_vert]).astype(np.float32)
    loop_vidx = quads.ravel()
    uv_loops = uv_vert[loop_vidx]
    uv_layer = mesh.uv_layers.new(name="UVMap")
    uv_layer.data.foreach_set("uv", uv_loops.ravel())

    mesh.update()
    obj = bpy.data.objects.new("SionTerrain", mesh)
    bpy.context.collection.objects.link(obj)
    return obj


def build_terrain_material(assets_dir: Path, meta: dict) -> bpy.types.Material:
    mat = bpy.data.materials.new("SionTerrainMat")
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()

    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    bsdf.inputs["Roughness"].default_value = 0.86
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])

    surf_name = meta.get("surfaceTexture", "terrain_surface.png")
    surf_path = assets_dir / surf_name
    if not surf_path.exists():
        raise FileNotFoundError(f"Missing terrain surface texture: {surf_path}")

    tex_coord = nt.nodes.new("ShaderNodeTexCoord")
    tex_img = nt.nodes.new("ShaderNodeTexImage")
    img = bpy.data.images.load(str(surf_path))
    img.colorspace_settings.name = "sRGB"
    tex_img.image = img
    tex_img.extension = "EXTEND"
    nt.links.new(tex_coord.outputs["UV"], tex_img.inputs["Vector"])
    nt.links.new(tex_img.outputs["Color"], bsdf.inputs["Base Color"])
    return mat


def setup_lighting_and_world() -> None:
    world = bpy.data.worlds.new("SionWorld")
    bpy.context.scene.world = world
    world.use_nodes = True
    nt = world.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputWorld")
    bg = nt.nodes.new("ShaderNodeBackground")
    sky = nt.nodes.new("ShaderNodeTexSky")
    sky_types = [i.identifier for i in sky.bl_rna.properties["sky_type"].enum_items]
    for candidate in ("MULTIPLE_SCATTERING", "NISHITA", "HOSEK_WILKIE", "PREETHAM"):
        if candidate in sky_types:
            sky.sky_type = candidate
            break
    sky.sun_elevation = math.radians(26.0)
    sky.sun_rotation = math.radians(235.0)  # SW afternoon sun
    if hasattr(sky, "sun_disc"):
        sky.sun_disc = False
    if hasattr(sky, "air_density"):
        sky.air_density = 1.2
    if hasattr(sky, "dust_density"):
        sky.dust_density = 1.4
    bg.inputs["Strength"].default_value = 0.045
    nt.links.new(sky.outputs["Color"], bg.inputs["Color"])
    nt.links.new(bg.outputs["Background"], out.inputs["Surface"])

    # Crisp directional sun matching sky direction
    sun_data = bpy.data.lights.new("AlpineSun", type="SUN")
    sun_data.energy = 2.6
    sun_data.color = (1.0, 0.96, 0.90)
    sun_data.angle = math.radians(1.0)
    sun_obj = bpy.data.objects.new("AlpineSun", sun_data)
    bpy.context.collection.objects.link(sun_obj)
    sun_dir = Vector((-0.72, -0.45, 0.52)).normalized()
    sun_obj.rotation_euler = sun_dir.to_track_quat("Z", "Y").to_euler()


def point_camera_at(cam_obj: bpy.types.Object, target: Vector) -> None:
    direction = target - cam_obj.location
    cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()


def configure_renderer(scene: bpy.types.Scene, width: int = 1600, height: int = 1000) -> None:
    scene.render.resolution_x = width
    scene.render.resolution_y = height
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"

    # Prefer Cycles (GPU if available, else CPU + denoiser) for crisp shadow/recess readability
    scene.render.engine = "CYCLES"
    prefs = bpy.context.preferences.addons["cycles"].preferences
    for dev_type in ("OPTIX", "CUDA", "HIP", "ONEAPI"):
        try:
            prefs.compute_device_type = dev_type
            prefs.get_devices()
            devices = [d for d in prefs.devices if d.type == dev_type]
            if devices:
                for d in prefs.devices:
                    d.use = (d.type == dev_type)
                scene.cycles.device = "GPU"
                print(f"[Render] Using Cycles GPU ({dev_type})")
                break
        except Exception:
            continue
    else:
        scene.cycles.device = "CPU"
        print("[Render] Using Cycles CPU")

    scene.cycles.samples = 48
    scene.cycles.use_denoising = True
    scene.view_settings.view_transform = "AgX" if "AgX" in [i.identifier for i in scene.view_settings.bl_rna.properties["view_transform"].enum_items] else "Filmic"
    scene.view_settings.exposure = -0.25


def main() -> None:
    argv = sys.argv
    if "--" in argv:
        argv = argv[argv.index("--") + 1 :]
    else:
        argv = []
    repo_root = Path(argv[0]) if argv else Path(__file__).resolve().parents[3]

    assets_dir = repo_root / "assets" / "maps" / "sion"
    preview_dir = repo_root / "tools" / "maps" / "sion" / "previews"
    preview_dir.mkdir(parents=True, exist_ok=True)

    meta = json.loads((assets_dir / "metadata.json").read_text(encoding="utf-8"))
    manifest = json.loads((assets_dir / "buildings_manifest.json").read_text(encoding="utf-8"))

    clear_scene()
    setup_lighting_and_world()

    terrain_obj = create_terrain_mesh(assets_dir / "heightmap.f32", meta)
    terrain_obj.data.materials.append(build_terrain_material(assets_dir, meta))

    # Load all tiled buildings (LOD1 for central core tiles, LOD2 for outer ring tiles)
    tiles = meta.get("tiles", [])
    if not tiles:
        raise RuntimeError("No tiles found in metadata.json")
    for t in tiles:
        tx, tz = int(t["tx"]), int(t["tz"])
        use_lod1 = (1 <= tx <= 4 and 1 <= tz <= 4)
        rel = t["lod1"] if use_lod1 else t["lod2"]
        bpy.ops.import_scene.gltf(filepath=str(assets_dir / rel))

    scene = bpy.context.scene
    configure_renderer(scene, 1600, 1000)

    cam_data = bpy.data.cameras.new("PreviewCam")
    cam_data.clip_start = 1.0
    cam_data.clip_end = 10000.0
    cam_obj = bpy.data.objects.new("PreviewCam", cam_data)
    bpy.context.collection.objects.link(cam_obj)
    scene.camera = cam_obj

    # 1. 3km Overview render: WSW elevated aerial framing Valere, Tourbillon, Old Town,
    #    railway/industrial yards, Rhone river + bridges, and terraced northern hillsides
    cam_data.lens = 25.0
    cam_obj.location = Vector((-1620.0, -1380.0, 960.0))
    point_camera_at(cam_obj, Vector((110.0, 90.0, 40.0)))
    scene.render.filepath = str(preview_dir / "sion_3km_overview.png")
    bpy.ops.render.render(write_still=True)
    print(f"[Render] Saved {scene.render.filepath}")

    # Remove obsolete 1.5km overview if present
    old_overview = preview_dir / "sion_overview.png"
    if old_overview.exists():
        old_overview.unlink()

    # 2. Low hero close-up: locate Valere from manifest and frame Old Town slope + Valere citadel + Tourbillon
    valere = None
    for b in manifest["buildings"]:
        if "valère" in b.get("name", "").lower() or "valere" in b.get("name", "").lower():
            valere = b
            break
    if valere is not None:
        vx, vy, vz = valere["center"]  # glTF coords: (X, Y_up, Z_south)
        target = Vector((vx - 70.0, -vz - 10.0, vy - 28.0))  # Blender coords: Old Town roofs + Valere
    else:
        target = Vector((15.0, 70.0, 105.0))

    cam_data.lens = 34.0
    # Street/rooftop-level vantage in Sion Old Town looking ENE up at multi-bay facades & Valere citadel
    cam_obj.location = Vector((target.x - 185.0, target.y - 125.0, target.z - 52.0))
    point_camera_at(cam_obj, target + Vector((15.0, 12.0, -6.0)))
    scene.render.filepath = str(preview_dir / "sion_lod1_closeup.png")
    bpy.ops.render.render(write_still=True)
    print(f"[Render] Saved {scene.render.filepath}")


if __name__ == "__main__":
    main()
