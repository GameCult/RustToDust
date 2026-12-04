#!/usr/bin/env python3
"""
Blender 5.3.0 headless preview renderer for Sion, Switzerland map assets.
Produces:
  - tools/maps/sion/previews/sion_overview.png
  - tools/maps/sion/previews/sion_lod1_closeup.png
"""

from __future__ import annotations

import json
import math
import os
import struct
import sys
from pathlib import Path

import bpy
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
    heights = struct.unpack(f"<{grid_res * grid_res}f", raw)

    # Map RustToDust (X, Y_up, Z_south) -> Blender (X_east, Y_north = -Z_south, Z_up = Y_up)
    verts = []
    for iz in range(grid_res):
        z_rtd = -half + iz * step
        y_bl = -z_rtd  # North (+768) -> South (-768)
        row_off = iz * grid_res
        for ix in range(grid_res):
            x_bl = -half + ix * step
            z_bl = heights[row_off + ix]
            verts.append((x_bl, y_bl, z_bl))

    faces = []
    for iz in range(grid_res - 1):
        r0 = iz * grid_res
        r1 = (iz + 1) * grid_res
        for ix in range(grid_res - 1):
            # iz increases southward (-Y_bl), ix increases eastward (+X_bl)
            # CCW looking from +Z_bl: (r1+ix) -> (r1+ix+1) -> (r0+ix+1) -> (r0+ix)
            faces.append((r1 + ix, r1 + ix + 1, r0 + ix + 1, r0 + ix))

    mesh = bpy.data.meshes.new("SionTerrainMesh")
    mesh.from_pydata(verts, [], faces)
    mesh.polygons.foreach_set("use_smooth", [True] * len(mesh.polygons))
    mesh.update()

    obj = bpy.data.objects.new("SionTerrain", mesh)
    bpy.context.collection.objects.link(obj)
    return obj


def build_terrain_material(meta: dict) -> bpy.types.Material:
    mat = bpy.data.materials.new("SionTerrainMat")
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()

    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    bsdf.inputs["Roughness"].default_value = 0.88
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])

    tex_coord = nt.nodes.new("ShaderNodeTexCoord")
    geom = nt.nodes.new("ShaderNodeNewGeometry")

    # Separate Z position (elevation) & Z normal (flatness)
    sep_pos = nt.nodes.new("ShaderNodeSeparateXYZ")
    nt.links.new(geom.outputs["Position"], sep_pos.inputs["Vector"])

    sep_nrm = nt.nodes.new("ShaderNodeSeparateXYZ")
    nt.links.new(geom.outputs["Normal"], sep_nrm.inputs["Vector"])

    # Procedural noise for alpine rock / grass variation
    noise = nt.nodes.new("ShaderNodeTexNoise")
    noise.inputs["Scale"].default_value = 0.035
    noise.inputs["Detail"].default_value = 6.0
    noise.inputs["Roughness"].default_value = 0.65
    nt.links.new(tex_coord.outputs["Object"], noise.inputs["Vector"])

    # Elevation ramp: valley floor -> mid-slope -> upper hill
    max_y = max(120.0, float(meta.get("maxY", 180.0)))
    map_elev = nt.nodes.new("ShaderNodeMapRange")
    map_elev.inputs["From Min"].default_value = -2.0
    map_elev.inputs["From Max"].default_value = max_y * 0.75
    nt.links.new(sep_pos.outputs["Z"], map_elev.inputs["Value"])

    # Valley floor urban/gravel vs hillside vineyard/alpine grass
    mix_elev = nt.nodes.new("ShaderNodeMix")
    mix_elev.data_type = "RGBA"
    mix_elev.inputs["A"].default_value = (0.28, 0.27, 0.24, 1.0)  # valley floor stone/asphalt
    mix_elev.inputs["B"].default_value = (0.19, 0.27, 0.13, 1.0)  # alpine grass & vineyard slope
    nt.links.new(map_elev.outputs["Result"], mix_elev.inputs["Factor"])

    # Subtle noise modulation on grass/ground
    mix_noise = nt.nodes.new("ShaderNodeMix")
    mix_noise.data_type = "RGBA"
    mix_noise.inputs["B"].default_value = (0.31, 0.34, 0.21, 1.0)
    map_n = nt.nodes.new("ShaderNodeMapRange")
    map_n.inputs["From Min"].default_value = 0.3
    map_n.inputs["From Max"].default_value = 0.75
    map_n.inputs["To Max"].default_value = 0.45
    nt.links.new(noise.outputs["Fac"], map_n.inputs["Value"])
    nt.links.new(map_n.outputs["Result"], mix_noise.inputs["Factor"])
    nt.links.new(mix_elev.outputs["Result"], mix_noise.inputs["A"])

    # Steep cliff rock mask (Normal.Z < 0.80 -> exposed Sion limestone/slate rock)
    slope_ramp = nt.nodes.new("ShaderNodeMapRange")
    slope_ramp.inputs["From Min"].default_value = 0.70
    slope_ramp.inputs["From Max"].default_value = 0.86
    slope_ramp.inputs["To Min"].default_value = 1.0
    slope_ramp.inputs["To Max"].default_value = 0.0
    nt.links.new(sep_nrm.outputs["Z"], slope_ramp.inputs["Value"])

    mix_cliff = nt.nodes.new("ShaderNodeMix")
    mix_cliff.data_type = "RGBA"
    mix_cliff.inputs["B"].default_value = (0.34, 0.31, 0.28, 1.0)  # cliff rock
    nt.links.new(slope_ramp.outputs["Result"], mix_cliff.inputs["Factor"])
    nt.links.new(mix_noise.outputs["Result"], mix_cliff.inputs["A"])

    nt.links.new(mix_cliff.outputs["Result"], bsdf.inputs["Base Color"])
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
    terrain_obj.data.materials.append(build_terrain_material(meta))

    # Import LOD1 glTF city
    bpy.ops.import_scene.gltf(filepath=str(assets_dir / "sion_lod1.glb"))

    scene = bpy.context.scene
    configure_renderer(scene, 1600, 1000)

    cam_data = bpy.data.cameras.new("PreviewCam")
    cam_data.clip_start = 0.5
    cam_data.clip_end = 6000.0
    cam_obj = bpy.data.objects.new("PreviewCam", cam_data)
    bpy.context.collection.objects.link(cam_obj)
    scene.camera = cam_obj

    # 1. Overview render: high WSW oblique aerial separating Valere & Tourbillon twin hills above Old Town & valley
    cam_data.lens = 30.0
    cam_obj.location = Vector((-920.0, -560.0, 560.0))
    point_camera_at(cam_obj, Vector((95.0, 125.0, 48.0)))
    scene.render.filepath = str(preview_dir / "sion_overview.png")
    bpy.ops.render.render(write_still=True)
    print(f"[Render] Saved {scene.render.filepath}")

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
