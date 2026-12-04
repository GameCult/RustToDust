"""Shared Brokkr-powered vehicle construction, hardpoint sockets, joint tagging,
GLB export, manifest emission, and 4-panel preview rendering for Rust to Dust.

All Blender geometry is authored in Blender right-handed Z-up coordinates with:
  -Y = vehicle forward (+Z in exported glTF)
  +Y = vehicle rear    (-Z in exported glTF)
  +Z = vehicle up      (+Y in exported glTF, grounded at Z = 0)
  +X = vehicle left    (+X in exported glTF)
  -X = vehicle right   (-X in exported glTF)

Export uses bpy.ops.export_scene.gltf(..., export_yup=True, export_extras=True)
so Godot receives +Z forward, +Y up, minY ~ 0.0, and rtd.* custom properties.
"""
from __future__ import annotations

import json
import math
import sys
from pathlib import Path
from typing import Any, Callable, Sequence

import bmesh
import bpy
import numpy as np
from mathutils import Euler, Matrix, Vector

BROKKR_BLENDER_DIR = Path(r"F:\Projects\Brokkr\surfaces\blender")
if str(BROKKR_BLENDER_DIR) not in sys.path:
    sys.path.insert(0, str(BROKKR_BLENDER_DIR))

import brokkr_mesh_polish  # noqa: E402, F401
import brokkr_kitbash  # noqa: E402
from brokkr_kitbash import core, plate, ram  # noqa: E402, F401

REPO_ROOT = Path(__file__).resolve().parents[2]
ASSETS_VEHICLES_DIR = REPO_ROOT / "assets" / "vehicles"
ASSETS_GEAR_DIR = REPO_ROOT / "assets" / "gear"
PREVIEWS_DIR = Path(__file__).resolve().parent / "previews"

# Shared industrial PBR palette (sRGB hex -> linear PBR base color)
PALETTE: dict[str, dict[str, Any]] = {
    "olive_armor": {"hex": "#4e5740", "metallic": 0.28, "roughness": 0.58},
    "gunmetal": {"hex": "#2c302e", "metallic": 0.78, "roughness": 0.40},
    "rubber_dark": {"hex": "#191a19", "metallic": 0.04, "roughness": 0.86},
    "copper_rad": {"hex": "#9c5a34", "metallic": 0.86, "roughness": 0.34},
    "socket_bay": {"hex": "#151816", "metallic": 0.55, "roughness": 0.72},
    "signal_orange": {"hex": "#d96c27", "metallic": 0.18, "roughness": 0.44},
    "smoked_glass": {"hex": "#1e2a2d", "metallic": 0.12, "roughness": 0.10, "alpha": 0.82},
    # Imperial Tourist & salvage gear accents
    "imperial_gold": {"hex": "#d4a634", "metallic": 0.90, "roughness": 0.26},
    "imperial_ivory": {"hex": "#ebe4d1", "metallic": 0.16, "roughness": 0.38},
    "cyan_coil": {"hex": "#38c9d8", "metallic": 0.20, "roughness": 0.25, "emission": "#38c9d8", "emission_strength": 1.8},
}

_KITS_CACHE: dict[str, dict] = {}


def srgb_hex_to_linear(hex_str: str) -> tuple[float, float, float, float]:
    h = hex_str.lstrip("#")
    vals = [int(h[i : i + 2], 16) / 255.0 for i in (0, 2, 4)]

    def to_lin(c: float) -> float:
        return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4

    return (to_lin(vals[0]), to_lin(vals[1]), to_lin(vals[2]), 1.0)


def reset_scene() -> bpy.types.Scene:
    """Clear all objects, meshes, materials, cameras, lights, and orphan data."""
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    scene.unit_settings.system = "METRIC"
    scene.unit_settings.scale_length = 1.0
    return scene


def ensure_materials() -> dict[str, bpy.types.Material]:
    """Create shared industrial PBR materials cleanly on Principled BSDF."""
    mats: dict[str, bpy.types.Material] = {}
    for name, spec in PALETTE.items():
        mat = bpy.data.materials.get(name)
        if mat is None:
            mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        nt = mat.node_tree
        nt.nodes.clear()
        out = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
        bsdf.inputs["Base Color"].default_value = srgb_hex_to_linear(spec["hex"])
        bsdf.inputs["Metallic"].default_value = float(spec["metallic"])
        bsdf.inputs["Roughness"].default_value = float(spec["roughness"])
        if "alpha" in spec:
            bsdf.inputs["Alpha"].default_value = float(spec["alpha"])
            mat.blend_method = "BLEND" if hasattr(mat, "blend_method") else "HASHED"
        if "emission" in spec:
            bsdf.inputs["Emission Color"].default_value = srgb_hex_to_linear(spec["emission"])
            bsdf.inputs["Emission Strength"].default_value = float(spec.get("emission_strength", 1.0))
        mats[name] = mat
    return mats


def load_kit(name: str) -> dict:
    if name not in _KITS_CACHE:
        _KITS_CACHE[name] = core.load_kit(name)
    return _KITS_CACHE[name]


def _assign_material(obj: bpy.types.Object, mat_name: str) -> None:
    mat = bpy.data.materials.get(mat_name)
    if mat is None:
        ensure_materials()
        mat = bpy.data.materials[mat_name]
    if len(obj.data.materials):
        obj.data.materials[0] = mat
    else:
        obj.data.materials.append(mat)


def _link_object(
    obj: bpy.types.Object,
    parent: bpy.types.Object | None = None,
    location: Sequence[float] = (0.0, 0.0, 0.0),
    rotation_deg: Sequence[float] = (0.0, 0.0, 0.0),
) -> bpy.types.Object:
    scene = bpy.context.scene
    if obj.name not in scene.collection.objects:
        scene.collection.objects.link(obj)
    if parent is not None:
        obj.parent = parent
        obj.matrix_parent_inverse = Matrix.Identity(4)
    obj.location = Vector(location)
    obj.rotation_mode = "XYZ"
    obj.rotation_euler = Euler([math.radians(a) for a in rotation_deg], "XYZ")
    return obj


def _add_bevel(obj: bpy.types.Object, width: float, segments: int = 1, angle_deg: float = 30.0) -> None:
    if width <= 0.0:
        return
    mod = obj.modifiers.new("Bevel", "BEVEL")
    mod.width = width
    mod.segments = segments
    mod.limit_method = "ANGLE"
    mod.angle_limit = math.radians(angle_deg)
    mod.harden_normals = False


def make_empty(
    name: str,
    parent: bpy.types.Object | None = None,
    location: Sequence[float] = (0.0, 0.0, 0.0),
    rotation_deg: Sequence[float] = (0.0, 0.0, 0.0),
    display_type: str = "PLAIN_AXES",
    display_size: float = 0.12,
) -> bpy.types.Object:
    obj = bpy.data.objects.new(name, None)
    obj.empty_display_type = display_type
    obj.empty_display_size = display_size
    return _link_object(obj, parent=parent, location=location, rotation_deg=rotation_deg)


def make_mesh_from_swept(
    name: str,
    swept: Any,
    mat_name: str,
    parent: bpy.types.Object | None = None,
    location: Sequence[float] = (0.0, 0.0, 0.0),
    rotation_deg: Sequence[float] = (0.0, 0.0, 0.0),
    bevel: float = 0.0,
) -> bpy.types.Object:
    mesh = bpy.data.meshes.new(name)
    brokkr_kitbash.write_mesh(mesh, swept)
    obj = bpy.data.objects.new(name, mesh)
    _assign_material(obj, mat_name)
    _link_object(obj, parent=parent, location=location, rotation_deg=rotation_deg)
    if bevel > 0.0:
        _add_bevel(obj, bevel, segments=1)
    return obj


def _build_inline_shape(name: str, shape_dict: dict[str, Any]) -> core.Built:
    doc = {
        "schema": core.SCHEMA,
        "kit": "inline",
        "doc": "inline part",
        "socketTypes": {},
        "parts": [{
            "name": "p",
            "doc": name,
            "params": [],
            "shapes": [shape_dict],
            "sockets": [],
        }],
    }
    checked = core.check_kit(doc)
    return core.build(checked["parts"]["p"], {})


def make_tube_part(
    name: str,
    r0: float,
    r1: float,
    length: float,
    segments: int = 12,
    inner0: float = 0.0,
    inner1: float = 0.0,
    smooth: bool = True,
    mat_name: str = "gunmetal",
    parent: bpy.types.Object | None = None,
    location: Sequence[float] = (0.0, 0.0, 0.0),
    rotation_deg: Sequence[float] = (0.0, 0.0, 0.0),
    bevel: float = 0.0,
) -> bpy.types.Object:
    shape_dict: dict[str, Any] = {
        "shape": "tube",
        "r0": float(r0),
        "r1": float(r1),
        "length": float(length),
        "segments": int(segments),
        "smooth": bool(smooth),
    }
    if inner0 > 0.0 or inner1 > 0.0:
        shape_dict["inner0"] = float(inner0)
        shape_dict["inner1"] = float(inner1)
    return make_mesh_from_swept(
        name,
        _build_inline_shape(name, shape_dict),
        mat_name,
        parent=parent,
        location=location,
        rotation_deg=rotation_deg,
        bevel=bevel,
    )


def make_lathe_part(
    name: str,
    profile: Sequence[Sequence[float]],
    segments: int = 16,
    loop: bool = False,
    smooth: bool = True,
    mat_name: str = "gunmetal",
    parent: bpy.types.Object | None = None,
    location: Sequence[float] = (0.0, 0.0, 0.0),
    rotation_deg: Sequence[float] = (0.0, 0.0, 0.0),
    bevel: float = 0.0,
) -> bpy.types.Object:
    shape_dict = {
        "shape": "lathe",
        "segments": int(segments),
        "loop": bool(loop),
        "smooth": bool(smooth),
        "profile": [[float(p[0]), float(p[1])] for p in profile],
    }
    return make_mesh_from_swept(
        name,
        _build_inline_shape(name, shape_dict),
        mat_name,
        parent=parent,
        location=location,
        rotation_deg=rotation_deg,
        bevel=bevel,
    )


def make_kit_part(
    name: str,
    kit_name: str,
    part_name: str,
    params: dict[str, Any] | None = None,
    mat_name: str = "gunmetal",
    parent: bpy.types.Object | None = None,
    location: Sequence[float] = (0.0, 0.0, 0.0),
    rotation_deg: Sequence[float] = (0.0, 0.0, 0.0),
    bevel: float = 0.0,
) -> bpy.types.Object:
    kit = load_kit(kit_name)
    part_def = core.part(kit, part_name)
    built = core.build(part_def, params or {})
    return make_mesh_from_swept(
        name=name,
        swept=built,
        mat_name=mat_name,
        parent=parent,
        location=location,
        rotation_deg=rotation_deg,
        bevel=bevel,
    )


def _auto_ups(path: np.ndarray, closed: bool = False) -> np.ndarray:
    """Compute smooth non-collinear up vectors along any 3D polyline for core.sweep."""
    n = len(path)
    steps = (np.roll(path, -1, axis=0) - path)[: n if closed else n - 1]
    lengths = np.linalg.norm(steps, axis=1, keepdims=True)
    tangents = steps / np.maximum(lengths, 1e-9)
    if closed:
        vert_tan = tangents + np.roll(tangents, 1, axis=0)
    else:
        vert_tan = np.vstack([tangents[:1], tangents[:-1] + tangents[1:], tangents[-1:]])
    vert_tan /= np.maximum(np.linalg.norm(vert_tan, axis=1, keepdims=True), 1e-9)
    ups = np.zeros_like(vert_tan)
    ref = np.array([0.0, 0.0, 1.0]) if abs(vert_tan[0, 2]) < 0.85 else np.array([1.0, 0.0, 0.0])
    u0 = ref - vert_tan[0] * float(ref @ vert_tan[0])
    ups[0] = u0 / np.linalg.norm(u0)
    for i in range(1, n):
        u = ups[i - 1] - vert_tan[i] * float(ups[i - 1] @ vert_tan[i])
        norm = float(np.linalg.norm(u))
        if norm < 1e-5:
            alt = np.array([1.0, 0.0, 0.0]) if abs(vert_tan[i, 0]) < 0.85 else np.array([0.0, 1.0, 0.0])
            u = alt - vert_tan[i] * float(alt @ vert_tan[i])
            norm = float(np.linalg.norm(u))
        ups[i] = u / norm
    return ups


def fillet_polyline(points: Sequence[Sequence[float]], radius: float = 0.05, subdivs: int = 2, closed: bool = False) -> np.ndarray:
    """Round interior corners of a 3D polyline so core.sweep stays well below TURN_LIMIT."""
    pts = np.asarray(points, dtype=np.float64)
    if len(pts) < 3 or radius <= 0.0:
        return pts
    out: list[np.ndarray] = []
    n = len(pts)
    indices = range(n) if closed else range(1, n - 1)
    if not closed:
        out.append(pts[0])
    for i in indices:
        p_prev = pts[(i - 1) % n]
        p_curr = pts[i]
        p_next = pts[(i + 1) % n]
        v_in = p_curr - p_prev
        v_out = p_next - p_curr
        l_in = float(np.linalg.norm(v_in))
        l_out = float(np.linalg.norm(v_out))
        if l_in < 1e-6 or l_out < 1e-6:
            out.append(p_curr)
            continue
        d_in = v_in / l_in
        d_out = v_out / l_out
        if float(d_in @ d_out) > 0.995:
            out.append(p_curr)
            continue
        trim = min(radius, 0.35 * l_in, 0.35 * l_out)
        a = p_curr - d_in * trim
        b = p_curr + d_out * trim
        for k in range(subdivs + 1):
            t = k / subdivs
            # Quadratic Bezier corner blend
            pt = (1 - t) ** 2 * a + 2 * (1 - t) * t * p_curr + t ** 2 * b
            out.append(pt)
    if not closed:
        out.append(pts[-1])
    return np.array(out, dtype=np.float64)


def make_swept_tube(
    name: str,
    points: Sequence[Sequence[float]],
    radius: float,
    segments: int = 8,
    mat_name: str = "gunmetal",
    parent: bpy.types.Object | None = None,
    location: Sequence[float] = (0.0, 0.0, 0.0),
    rotation_deg: Sequence[float] = (0.0, 0.0, 0.0),
    closed: bool = False,
    fillet_r: float = 0.04,
) -> bpy.types.Object:
    path = fillet_polyline(points, radius=fillet_r, subdivs=2, closed=closed) if fillet_r > 0 else np.asarray(points, dtype=np.float64)
    ups = _auto_ups(path, closed=closed)
    swept = core.sweep(path, core.circle(radius, segments), ups, closed=closed)
    return make_mesh_from_swept(name, swept, mat_name, parent=parent, location=location, rotation_deg=rotation_deg)


def make_swept_profile(
    name: str,
    section: str,
    w: float,
    h: float,
    t: float,
    points: Sequence[Sequence[float]],
    up: Sequence[float] | None = None,
    mat_name: str = "gunmetal",
    parent: bpy.types.Object | None = None,
    location: Sequence[float] = (0.0, 0.0, 0.0),
    rotation_deg: Sequence[float] = (0.0, 0.0, 0.0),
    closed: bool = False,
) -> bpy.types.Object:
    path = np.asarray(points, dtype=np.float64)
    ups = np.asarray(up, dtype=np.float64) if up is not None else _auto_ups(path, closed=closed)
    swept = core.sweep(path, core.profile(section, w, h, t), ups, closed=closed)
    return make_mesh_from_swept(name, swept, mat_name, parent=parent, location=location, rotation_deg=rotation_deg)


def make_box(
    name: str,
    size: Sequence[float],
    mat_name: str = "olive_armor",
    parent: bpy.types.Object | None = None,
    location: Sequence[float] = (0.0, 0.0, 0.0),
    rotation_deg: Sequence[float] = (0.0, 0.0, 0.0),
    bevel: float = 0.008,
) -> bpy.types.Object:
    sx, sy, sz = (float(v) for v in size)
    V = core.BOX_SIGNS * np.array([sx, sy, sz], dtype=np.float64)
    swept = core.Swept(
        V=V,
        faces=core.BOX_FACES.ravel().astype(np.int32),
        counts=np.full(6, 4, dtype=np.int32),
        smooth=np.zeros(6, dtype=bool),
        sharp=core.NO_SHARP.astype(np.int32),
    )
    return make_mesh_from_swept(name, swept, mat_name, parent=parent, location=location, rotation_deg=rotation_deg, bevel=bevel)


def make_bmesh_object(
    name: str,
    builder: Callable[[bmesh.types.BMesh], None],
    mat_name: str = "olive_armor",
    parent: bpy.types.Object | None = None,
    location: Sequence[float] = (0.0, 0.0, 0.0),
    rotation_deg: Sequence[float] = (0.0, 0.0, 0.0),
    bevel: float = 0.0,
    smooth: bool = False,
) -> bpy.types.Object:
    bm = bmesh.new()
    builder(bm)
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    mesh = bpy.data.meshes.new(name)
    bm.to_mesh(mesh)
    bm.free()
    if smooth:
        for poly in mesh.polygons:
            poly.use_smooth = True
    obj = bpy.data.objects.new(name, mesh)
    _assign_material(obj, mat_name)
    _link_object(obj, parent=parent, location=location, rotation_deg=rotation_deg)
    if bevel > 0.0:
        _add_bevel(obj, bevel, segments=1)
    return obj


def _write_vf_mesh(name: str, V: np.ndarray, faces: list[list[int]], mat_name: str, parent: bpy.types.Object | None = None, bevel: float = 0.0) -> bpy.types.Object:
    mesh = bpy.data.meshes.new(name)
    mesh.from_pydata(np.asarray(V, dtype=np.float64).tolist(), [], [[int(k) for k in f] for f in faces])
    sharp = mesh.attributes.get("sharp_face") or mesh.attributes.new("sharp_face", "BOOLEAN", "FACE")
    sharp.data.foreach_set("value", np.ones(len(mesh.polygons), dtype=bool))
    mesh.update()
    obj = bpy.data.objects.new(name, mesh)
    _assign_material(obj, mat_name)
    _link_object(obj, parent=parent)
    if bevel > 0.0:
        _add_bevel(obj, bevel, segments=1, angle_deg=15.0)
    return obj


def make_plates(
    table_doc: dict[str, Any],
    parent: bpy.types.Object | None = None,
    prefix: str = "",
    side: int = 1,
) -> list[bpy.types.Object]:
    """Build Brokkr hard armour plates (brokkr.plates.v0) directly into Blender objects."""
    checked = plate.check(table_doc)
    entries = plate.build(checked, side=side)
    created: list[bpy.types.Object] = []
    for entry in entries:
        row = checked["plates"][entry["row"]]
        pname = f"{prefix}{entry['name']}"
        solid_obj = _write_vf_mesh(pname, entry["solid"][0], entry["solid"][1], row["mat"], parent=parent, bevel=row["bevel"])
        created.append(solid_obj)
        clad = row["clad"]
        if clad:
            if len(entry["panels"][1]):
                p_obj = _write_vf_mesh(f"{pname}.panels", entry["panels"][0], entry["panels"][1], clad["mat"], parent=solid_obj, bevel=clad["bevel"])
                created.append(p_obj)
            if len(entry["bolts"][1]):
                b_obj = _write_vf_mesh(f"{pname}.bolts", entry["bolts"][0], entry["bolts"][1], clad["bolt_mat"], parent=solid_obj, bevel=0.0)
                created.append(b_obj)
        for fit_mat, fit_mesh in entry["fits"].items():
            if len(fit_mesh[1]):
                f_obj = _write_vf_mesh(f"{pname}.fit.{fit_mat}", fit_mesh[0], fit_mesh[1], fit_mat, parent=solid_obj, bevel=0.0)
                created.append(f_obj)
    return created


def make_knobby_wheel(
    name: str,
    radius: float,
    width: float,
    parent: bpy.types.Object | None = None,
    location: Sequence[float] = (0.0, 0.0, 0.0),
    tread_lugs: int = 18,
    rim_segments: int = 20,
    side_sign: int = 1,
) -> bpy.types.Object:
    """Build a crisp game-ready off-road wheel centered at (0,0,0) spinning about local X.

    side_sign = +1 for left (+X) wheel (hub faces +X), -1 for right (-X) wheel (hub faces -X).
    """
    hub_pivot = make_empty(f"{name}_hub", parent=parent, location=location)
    # Tire carcass via lathe rotated onto X axis (tube/lathe builds along +Z, so rot_y = 90)
    r_rim = radius * 0.56
    r_side = radius * 0.92
    hw = width * 0.5
    tire_profile = [
        [r_rim * 0.96, -hw * 0.85],
        [r_side, -hw * 0.95],
        [radius * 0.96, -hw * 0.72],
        [radius * 0.96, hw * 0.72],
        [r_side, hw * 0.95],
        [r_rim * 0.96, hw * 0.85],
    ]
    make_lathe_part(
        f"{name}_tire",
        tire_profile,
        segments=rim_segments,
        loop=True,
        smooth=True,
        mat_name="rubber_dark",
        parent=hub_pivot,
        rotation_deg=(0.0, 90.0, 0.0),
    )

    # Staggered knobby tread lugs around circumference (compact, low poly, high visual read)
    def build_tread(bm: bmesh.types.BMesh) -> None:
        lug_w = width * 0.38
        lug_h = radius * 0.055
        lug_len = (2.0 * math.pi * radius / tread_lugs) * 0.52
        for i in range(tread_lugs):
            ang = 2.0 * math.pi * i / tread_lugs
            for row_s in (-1.0, 1.0):
                a = ang + (0.5 if row_s > 0 else 0.0) * (2.0 * math.pi / tread_lugs)
                cy = math.cos(a) * (radius * 0.965)
                cz = math.sin(a) * (radius * 0.965)
                cx = row_s * hw * 0.42
                mat = (
                    Matrix.Translation((cx, cy, cz))
                    @ Matrix.Rotation(a, 4, "X")
                    @ Matrix.Scale(lug_w, 4, (1, 0, 0))
                    @ Matrix.Scale(lug_h, 4, (0, 1, 0))
                    @ Matrix.Scale(lug_len, 4, (0, 0, 1))
                )
                bmesh.ops.create_cube(bm, size=1.0, matrix=mat)

    make_bmesh_object(f"{name}_treads", build_tread, "rubber_dark", parent=hub_pivot)

    # Steel wheel dish rim + hub cap (CCW in (r, z); +Z points outward via rot_y = 90 * side_sign)
    rim_profile = [
        [0.0, -hw * 0.45],
        [r_rim * 0.98, -hw * 0.45],
        [r_rim * 0.98, hw * 0.86],
        [r_rim * 0.82, hw * 0.86],
        [r_rim * 0.72, hw * 0.48],
        [r_rim * 0.30, hw * 0.48],
        [r_rim * 0.25, hw * 0.82],
        [0.0, hw * 0.82],
    ]
    make_lathe_part(
        f"{name}_rim",
        rim_profile,
        segments=16,
        loop=False,
        smooth=True,
        mat_name="gunmetal",
        parent=hub_pivot,
        rotation_deg=(0.0, 90.0 * side_sign, 0.0),
    )

    # Hub lug ring
    def build_lugs(bm: bmesh.types.BMesh) -> None:
        hx = side_sign * hw * 0.62
        for i in range(6):
            a = 2.0 * math.pi * i / 6.0
            r_b = r_rim * 0.50
            m = Matrix.Translation((hx, math.cos(a) * r_b, math.sin(a) * r_b)) @ Matrix.Rotation(math.pi * 0.5, 4, "Y")
            bmesh.ops.create_cone(bm, cap_ends=True, cap_tris=False, segments=6, radius1=radius * 0.042, radius2=radius * 0.042, depth=width * 0.14, matrix=m)

    make_bmesh_object(f"{name}_hubbolts", build_lugs, "signal_orange", parent=hub_pivot)
    return hub_pivot


def make_ram_span(
    name: str,
    p_base: Sequence[float],
    p_tip: Sequence[float],
    body_r: float = 0.036,
    rod_r: float = 0.020,
    parent: bpy.types.Object | None = None,
    mat_barrel: str = "gunmetal",
    mat_rod: str = "copper_rad",
    coil_rings: int = 0,
) -> bpy.types.Object:
    """Create a realistic hydraulic actuator or coilover strut spanning p_base -> p_tip."""
    a = np.asarray(p_base, dtype=np.float64)
    b = np.asarray(p_tip, dtype=np.float64)
    vec = b - a
    total = float(np.linalg.norm(vec))
    if total < 1e-4:
        raise ValueError(f"Ram {name} has zero span")
    z_dir = Vector((vec / total).tolist())
    quat = Vector((0.0, 0.0, 1.0)).rotation_difference(z_dir)
    rot_deg = tuple(math.degrees(v) for v in quat.to_euler("XYZ"))
    root = make_empty(name, parent=parent, location=a.tolist(), rotation_deg=rot_deg)

    body_len = max(0.05, total * 0.54)
    rod_len = max(0.05, total * 0.56)
    if 0.05 <= body_r <= 0.12 and 0.2 <= body_len <= 1.0 and 0.2 <= rod_len <= 2.0 and 0.01 <= rod_r <= 0.02:
        make_kit_part(
            f"{name}_barrel",
            "mechanical",
            "ram_barrel",
            {"body_r": body_r, "body_len": body_len, "rod_r": rod_r, "segments": 10},
            mat_name=mat_barrel,
            parent=root,
        )
        make_kit_part(
            f"{name}_rod",
            "mechanical",
            "ram_rod",
            {"body_r": body_r, "rod_r": rod_r, "length": rod_len, "segments": 10},
            mat_name=mat_rod,
            parent=root,
            location=(0.0, 0.0, total),
            rotation_deg=(180.0, 0.0, 0.0),
        )
    else:
        make_tube_part(f"{name}_barrel", body_r, body_r, body_len, segments=10, mat_name=mat_barrel, parent=root)
        make_tube_part(
            f"{name}_rod",
            rod_r,
            rod_r,
            rod_len,
            segments=8,
            mat_name=mat_rod,
            parent=root,
            location=(0.0, 0.0, total - rod_len),
        )
    if coil_rings > 0:
        def build_coils(bm: bmesh.types.BMesh) -> None:
            z0 = total * 0.16
            z1 = total * 0.78
            for k in range(coil_rings):
                z = z0 + (z1 - z0) * (k / max(1, coil_rings - 1))
                # Octagonal spring ring
                pts = []
                rc = body_r * 1.48
                for s in range(10):
                    ang = 2.0 * math.pi * s / 10.0
                    pts.append((rc * math.cos(ang), rc * math.sin(ang), z))
                # Build small torus-like faceted collar ring
                for s in range(10):
                    p0 = Vector(pts[s])
                    p1 = Vector(pts[(s + 1) % 10])
                    mid = (p0 + p1) * 0.5
                    seg_dir = (p1 - p0).normalized()
                    q_seg = Vector((0, 0, 1)).rotation_difference(seg_dir)
                    m = Matrix.Translation(mid) @ q_seg.to_matrix().to_4x4()
                    bmesh.ops.create_cone(
                        bm, cap_ends=True, cap_tris=False, segments=6,
                        radius1=body_r * 0.24, radius2=body_r * 0.24,
                        depth=(p1 - p0).length * 1.08, matrix=m,
                    )

        make_bmesh_object(f"{name}_coil", build_coils, "signal_orange", parent=root)
    return root


def add_hardpoint_slot(
    hp_id: str,
    kind: str,
    parent: bpy.types.Object,
    location: Sequence[float],
    rotation_deg: Sequence[float] = (0.0, 0.0, 0.0),
    size: Sequence[float] = (0.55, 0.55, 0.12),
    plinth_depth: float = 0.0,
) -> bpy.types.Object:
    """Create standardized VISIBLE exterior hardpoint socket geometry + tagged rtd.id anchor Empty.

    The anchor Empty is named `hp_id`, carries custom properties `rtd.id` and `rtd.kind`,
    and sits at the mounting plane origin with local +Z normal (+Y in glTF) pointing outward.
    When `plinth_depth > 0`, a solid recessed base flange extends down to `z = -plinth_depth`
    so sloped/curved armor corners physically intersect the hull with zero air gap.
    """
    if kind not in ("weapon", "radiator", "engine", "armor"):
        raise ValueError(f"Unsupported hardpoint kind {kind!r}")

    sx, sy, sz = (float(v) for v in size)
    p_depth = max(0.0, float(plinth_depth))
    # Visual frame parented alongside the anchor
    bay_root = make_empty(f"slot_frame.{hp_id}", parent=parent, location=location, rotation_deg=rotation_deg)

    if kind == "weapon":
        r_outer = min(sx, sy) * 0.48
        r_inner = r_outer * 0.72
        collar_h = max(0.055, sz * 0.65)
        if p_depth > 0.0:
            make_tube_part(
                f"{hp_id}.plinth",
                r_outer * 0.96,
                r_outer * 0.96,
                p_depth + 0.025,
                segments=12,
                smooth=False,
                mat_name="gunmetal",
                parent=bay_root,
                location=(0.0, 0.0, -p_depth),
            )
        # Octagonal bolted collar ring via Brokkr lathe
        collar_prof = [
            [r_inner, 0.0],
            [r_outer, 0.0],
            [r_outer, collar_h * 0.65],
            [r_outer * 0.92, collar_h],
            [r_inner * 1.04, collar_h],
            [r_inner, collar_h * 0.35],
        ]
        make_lathe_part(
            f"{hp_id}.collar",
            collar_prof,
            segments=12,
            loop=True,
            smooth=False,
            mat_name="gunmetal",
            parent=bay_root,
        )
        # Recessed dark weapon socket floor
        make_box(f"{hp_id}.well", (r_inner * 1.65, r_inner * 1.65, 0.024), "socket_bay", parent=bay_root, location=(0.0, 0.0, 0.012), bevel=0.0)
        # Twin mounting rails + 4 signal-orange lock lugs + 8 perimeter bolts
        rail_sep = r_inner * 0.52
        for side in (-1.0, 1.0):
            make_box(
                f"{hp_id}.rail_{'l' if side > 0 else 'r'}",
                (0.04, r_inner * 1.45, collar_h * 0.72),
                "gunmetal",
                parent=bay_root,
                location=(side * rail_sep, 0.0, collar_h * 0.38),
                bevel=0.004,
            )
        def build_lugs_and_bolts(bm: bmesh.types.BMesh) -> None:
            for ang_deg in (45.0, 135.0, 225.0, 315.0):
                a = math.radians(ang_deg)
                rl = r_outer * 0.88
                m = Matrix.Translation((rl * math.cos(a), rl * math.sin(a), collar_h * 0.96)) @ Matrix.Rotation(a, 4, "Z")
                bmesh.ops.create_cube(bm, size=1.0, matrix=m @ Matrix.Diagonal((0.065, 0.042, 0.032, 1.0)))

        make_bmesh_object(f"{hp_id}.lugs", build_lugs_and_bolts, "signal_orange", parent=bay_root)

        def build_bolts(bm: bmesh.types.BMesh) -> None:
            for k in range(8):
                a = 2.0 * math.pi * k / 8.0
                rb = r_outer * 0.84
                m = Matrix.Translation((rb * math.cos(a), rb * math.sin(a), collar_h * 0.85))
                bmesh.ops.create_cone(bm, cap_ends=True, cap_tris=False, segments=6, radius1=0.016, radius2=0.014, depth=0.02, matrix=m)

        make_bmesh_object(f"{hp_id}.bolts", build_bolts, "gunmetal", parent=bay_root)
        anchor_z = collar_h * 0.82

    elif kind == "radiator":
        frame_t = max(0.035, min(sx, sy) * 0.09)
        depth = max(0.07, sz)
        if p_depth > 0.0:
            make_box(
                f"{hp_id}.plinth",
                (sx * 0.98, sy * 0.98, p_depth + 0.025),
                "gunmetal",
                parent=bay_root,
                location=(0.0, 0.0, (-p_depth + 0.025) * 0.5),
                bevel=0.0,
            )
        # Recessed dark bay floor
        make_box(f"{hp_id}.well", (sx * 0.92, sy * 0.92, depth * 0.4), "socket_bay", parent=bay_root, location=(0.0, 0.0, depth * 0.2), bevel=0.0)
        # Outer armored louver frame (4 bars)
        make_box(f"{hp_id}.frame_top", (sx, frame_t, depth), "gunmetal", parent=bay_root, location=(0.0, sy * 0.5 - frame_t * 0.5, depth * 0.5), bevel=0.005)
        make_box(f"{hp_id}.frame_bot", (sx, frame_t, depth), "gunmetal", parent=bay_root, location=(0.0, -sy * 0.5 + frame_t * 0.5, depth * 0.5), bevel=0.005)
        make_box(f"{hp_id}.frame_l", (frame_t, sy - frame_t * 2, depth), "gunmetal", parent=bay_root, location=(sx * 0.5 - frame_t * 0.5, 0.0, depth * 0.5), bevel=0.005)
        make_box(f"{hp_id}.frame_r", (frame_t, sy - frame_t * 2, depth), "gunmetal", parent=bay_root, location=(-sx * 0.5 + frame_t * 0.5, 0.0, depth * 0.5), bevel=0.005)
        # Copper radiator core louvers inside the bay
        n_fins = max(5, min(11, int(sy / 0.065)))
        def build_louvers(bm: bmesh.types.BMesh) -> None:
            inner_w = sx - frame_t * 2.2
            inner_h = sy - frame_t * 2.2
            for i in range(n_fins):
                y = -inner_h * 0.44 + inner_h * 0.88 * (i / max(1, n_fins - 1))
                m = (
                    Matrix.Translation((0.0, y, depth * 0.58))
                    @ Matrix.Rotation(math.radians(24.0), 4, "X")
                    @ Matrix.Diagonal((inner_w, 0.018, depth * 0.42, 1.0))
                )
                bmesh.ops.create_cube(bm, size=1.0, matrix=m)

        make_bmesh_object(f"{hp_id}.louvers", build_louvers, "copper_rad", parent=bay_root)
        # Corner flange bolts + signal-orange lock tabs
        def build_tabs(bm: bmesh.types.BMesh) -> None:
            for xs in (-1.0, 1.0):
                for ys in (-1.0, 1.0):
                    m = Matrix.Translation((xs * (sx * 0.42), ys * (sy * 0.42), depth * 1.02))
                    bmesh.ops.create_cube(bm, size=1.0, matrix=m @ Matrix.Diagonal((0.045, 0.045, 0.022, 1.0)))

        make_bmesh_object(f"{hp_id}.locktabs", build_tabs, "signal_orange", parent=bay_root)
        anchor_z = depth * 0.55

    elif kind == "engine":
        wall_t = max(0.045, min(sx, sy) * 0.10)
        depth = max(0.11, sz)
        if p_depth > 0.0:
            make_box(
                f"{hp_id}.plinth",
                (sx * 0.98, sy * 0.98, p_depth + 0.025),
                "gunmetal",
                parent=bay_root,
                location=(0.0, 0.0, (-p_depth + 0.025) * 0.5),
                bevel=0.0,
            )
        # Deep dark engine bay recess
        make_box(f"{hp_id}.well", (sx * 0.90, sy * 0.90, depth * 0.35), "socket_bay", parent=bay_root, location=(0.0, 0.0, depth * 0.18), bevel=0.0)
        # Armored coaming rails
        for xs in (-1.0, 1.0):
            make_box(f"{hp_id}.coam_{'l' if xs > 0 else 'r'}", (wall_t, sy, depth), "gunmetal", parent=bay_root, location=(xs * (sx * 0.5 - wall_t * 0.5), 0.0, depth * 0.5), bevel=0.006)
        for ys in (-1.0, 1.0):
            make_box(f"{hp_id}.coam_{'b' if ys > 0 else 'f'}", (sx - wall_t * 2, wall_t, depth * 0.85), "gunmetal", parent=bay_root, location=(0.0, ys * (sy * 0.5 - wall_t * 0.5), depth * 0.42), bevel=0.006)
        # Twin internal engine mount cradle rails + exhaust manifold stubs
        for xs in (-1.0, 1.0):
            make_box(f"{hp_id}.cradle_{'l' if xs > 0 else 'r'}", (0.05, sy * 0.72, depth * 0.45), "gunmetal", parent=bay_root, location=(xs * sx * 0.22, 0.0, depth * 0.45), bevel=0.004)
            make_swept_tube(
                f"{hp_id}.manifold_{'l' if xs > 0 else 'r'}",
                [
                    [xs * sx * 0.16, -sy * 0.26, depth * 0.55],
                    [xs * sx * 0.30, -sy * 0.12, depth * 0.74],
                    [xs * sx * 0.30, sy * 0.20, depth * 0.74],
                ],
                0.022,
                segments=8,
                mat_name="copper_rad",
                parent=bay_root,
                fillet_r=0.03,
            )
        # Signal-orange lock pins at corners
        def build_pins(bm: bmesh.types.BMesh) -> None:
            for xs in (-1.0, 1.0):
                for ys in (-1.0, 1.0):
                    m = Matrix.Translation((xs * (sx * 0.40), ys * (sy * 0.40), depth * 1.02))
                    bmesh.ops.create_cone(bm, cap_ends=True, cap_tris=False, segments=8, radius1=0.022, radius2=0.018, depth=0.036, matrix=m)

        make_bmesh_object(f"{hp_id}.lockpins", build_pins, "signal_orange", parent=bay_root)
        anchor_z = depth * 0.45

    else:  # "armor"
        rail_h = max(0.05, sz)
        if p_depth > 0.0:
            make_box(
                f"{hp_id}.plinth",
                (sx * 0.90, sy * 0.44, p_depth + 0.025),
                "gunmetal",
                parent=bay_root,
                location=(0.0, 0.0, (-p_depth + 0.025) * 0.5),
                bevel=0.0,
            )
        # Backing plate & stud rails across the glacis / flank
        make_box(f"{hp_id}.rail", (sx * 0.92, sy * 0.32, rail_h * 0.55), "gunmetal", parent=bay_root, location=(0.0, 0.0, rail_h * 0.28), bevel=0.006)
        n_boss = max(3, min(5, int(sx / 0.32) + 1))
        def build_bosses(bm: bmesh.types.BMesh) -> None:
            for i in range(n_boss):
                x = -sx * 0.38 + sx * 0.76 * (i / max(1, n_boss - 1))
                m = Matrix.Translation((x, 0.0, rail_h * 0.65))
                bmesh.ops.create_cube(bm, size=1.0, matrix=m @ Matrix.Diagonal((0.09, sy * 0.48, rail_h * 0.45, 1.0)))

        make_bmesh_object(f"{hp_id}.bosses", build_bosses, "gunmetal", parent=bay_root)

        def build_studs(bm: bmesh.types.BMesh) -> None:
            for i in range(n_boss):
                x = -sx * 0.38 + sx * 0.76 * (i / max(1, n_boss - 1))
                m = Matrix.Translation((x, 0.0, rail_h * 0.98))
                bmesh.ops.create_cone(bm, cap_ends=True, cap_tris=False, segments=8, radius1=0.024, radius2=0.018, depth=0.038, matrix=m)

        make_bmesh_object(f"{hp_id}.studs", build_studs, "signal_orange", parent=bay_root)
        anchor_z = rail_h * 0.75

    # Authoritative glTF Empty anchor
    anchor = make_empty(
        hp_id,
        parent=bay_root,
        location=(0.0, 0.0, anchor_z),
        rotation_deg=(0.0, 0.0, 0.0),
        display_type="ARROWS",
        display_size=0.18,
    )
    anchor["rtd.id"] = hp_id
    anchor["rtd.kind"] = kind
    anchor["rtd.size"] = [float(sx), float(sy), float(sz)]
    return anchor


def tag_joint(
    node: bpy.types.Object,
    joint_id: str,
    axis_gltf: Sequence[float],
    min_val: float,
    max_val: float,
) -> bpy.types.Object:
    """Tag a pivot/mechanism node with rtd.joint metadata exported in glTF extras."""
    node["rtd.joint"] = joint_id
    node["rtd.axis"] = [float(axis_gltf[0]), float(axis_gltf[1]), float(axis_gltf[2])]
    node["rtd.min"] = float(min_val)
    node["rtd.max"] = float(max_val)
    return node


def scene_triangle_count(context: bpy.types.Context | None = None) -> int:
    ctx = context or bpy.context
    depsgraph = ctx.evaluated_depsgraph_get()
    total = 0
    for obj in ctx.scene.objects:
        if obj.type != "MESH" or obj.name.startswith("_preview_"):
            continue
        ev = obj.evaluated_get(depsgraph)
        me = ev.to_mesh()
        me.calc_loop_triangles()
        total += len(me.loop_triangles)
        ev.to_mesh_clear()
    return total


def scene_bounds_blender(context: bpy.types.Context | None = None) -> tuple[Vector, Vector]:
    ctx = context or bpy.context
    depsgraph = ctx.evaluated_depsgraph_get()
    mins = [math.inf, math.inf, math.inf]
    maxs = [-math.inf, -math.inf, -math.inf]
    for obj in ctx.scene.objects:
        if obj.type != "MESH" or obj.name.startswith("_preview_"):
            continue
        ev = obj.evaluated_get(depsgraph)
        me = ev.to_mesh()
        mw = obj.matrix_world
        for v in me.vertices:
            w = mw @ v.co
            for i in range(3):
                mins[i] = min(mins[i], w[i])
                maxs[i] = max(maxs[i], w[i])
        ev.to_mesh_clear()
    return Vector(mins), Vector(maxs)


def ground_root_to_z0(root: bpy.types.Object) -> float:
    """Shift root along Z so the lowest evaluated mesh vertex sits at Z = 0."""
    bpy.context.view_layer.update()
    b_min, _ = scene_bounds_blender()
    if math.isfinite(b_min.z) and abs(b_min.z) > 1e-5:
        root.location.z -= b_min.z
        bpy.context.view_layer.update()
        return -b_min.z
    return 0.0


def bounds_gltf_from_blender(b_min: Vector, b_max: Vector) -> dict[str, list[float]]:
    """Convert Blender Z-up bounds to glTF Y-up bounds: (x, y, z)_gltf = (x, z, -y)_blender."""
    g_min = [round(b_min.x, 4), round(b_min.z, 4), round(-b_max.y, 4)]
    g_max = [round(b_max.x, 4), round(b_max.z, 4), round(-b_min.y, 4)]
    size = [round(g_max[i] - g_min[i], 4) for i in range(3)]
    return {"min": g_min, "max": g_max, "size": size}


def export_vehicle_glb(glb_path: Path, root: bpy.types.Object | None = None) -> tuple[int, dict[str, list[float]]]:
    """Ground scene (if root given), measure evaluated tris & glTF bounds, and export .glb."""
    if root is not None:
        ground_root_to_z0(root)
    bpy.context.view_layer.update()
    tri_count = scene_triangle_count()
    b_min, b_max = scene_bounds_blender()
    bounds_gltf = bounds_gltf_from_blender(b_min, b_max)

    glb_path.parent.mkdir(parents=True, exist_ok=True)
    # Hide any preview helper objects if present
    bpy.ops.export_scene.gltf(
        filepath=str(glb_path),
        export_format="GLB",
        export_yup=True,
        export_extras=True,
        export_apply=True,
        export_materials="EXPORT",
        export_normals=True,
        export_texcoords=True,
        use_visible=True,
    )
    return tri_count, bounds_gltf


def write_manifest(
    manifest_path: Path,
    *,
    vehicle_id: str,
    name: str,
    vehicle_class: str,
    grid_width: int,
    grid_height: int,
    mask: Sequence[str] | Sequence[bool],
    hardpoints: list[dict[str, Any]],
    joints: list[dict[str, Any]],
    bounds: dict[str, list[float]],
    tri_count: int,
    plane: str = "Dorsal",
    mechanisms: dict[str, Any] | None = None,
) -> None:
    if len(mask) == grid_height and isinstance(mask[0], str):
        mask_bools = [ch == "#" for row in mask for ch in row]
    else:
        mask_bools = [bool(v) for v in mask]
    doc = {
        "schema": "rtd.vehicle.manifest.v1",
        "id": vehicle_id,
        "name": name,
        "class": vehicle_class,
        "plane": plane,
        "gridWidth": grid_width,
        "gridHeight": grid_height,
        "mask": mask_bools,
        "hardpoints": hardpoints,
        "joints": joints,
        "bounds": bounds,
        "triCount": int(tri_count),
    }
    if mechanisms is not None:
        doc["mechanisms"] = mechanisms
    manifest_path.parent.mkdir(parents=True, exist_ok=True)
    manifest_path.write_text(json.dumps(doc, indent=2) + "\n", encoding="utf-8")


def _aim_camera_at(cam_obj: bpy.types.Object, eye: Vector, target: Vector) -> None:
    cam_obj.location = eye
    direction = (target - eye).normalized()
    cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()


def render_four_panel_preview(preview_path: Path, panel_w: int = 640, panel_h: int = 480) -> Path:
    """Render 3/4 Hero, Front (-Y), Side (+X), and Top Dorsal (+Z) views via EEVEE into one 2x2 PNG."""
    scene = bpy.context.scene
    bpy.context.view_layer.update()
    b_min, b_max = scene_bounds_blender()
    center = (b_min + b_max) * 0.5
    extent = max((b_max - b_min).length, 1.5)

    # Setup world + studio lighting + ground plinth
    world = bpy.data.worlds.new("_preview_world")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg:
        bg.inputs["Color"].default_value = (0.045, 0.050, 0.048, 1.0)
        bg.inputs["Strength"].default_value = 1.1

    # Ground disc (dark slate)
    floor_mat = bpy.data.materials.new("_preview_floor_mat")
    floor_mat.use_nodes = True
    f_bsdf = floor_mat.node_tree.nodes.get("Principled BSDF")
    if f_bsdf:
        f_bsdf.inputs["Base Color"].default_value = (0.08, 0.085, 0.082, 1.0)
        f_bsdf.inputs["Roughness"].default_value = 0.88
    bpy.ops.mesh.primitive_cylinder_add(vertices=48, radius=extent * 1.4, depth=0.04, location=(center.x, center.y, b_min.z - 0.021))
    floor_obj = bpy.context.active_object
    floor_obj.name = "_preview_floor"
    floor_obj.data.materials.append(floor_mat)

    def add_sun(name: str, rot_deg: Sequence[float], energy: float, color: Sequence[float]) -> bpy.types.Object:
        ldata = bpy.data.lights.new(name, type="SUN")
        ldata.energy = energy
        ldata.color = color
        lobj = bpy.data.objects.new(name, ldata)
        scene.collection.objects.link(lobj)
        lobj.rotation_euler = Euler([math.radians(a) for a in rot_deg], "XYZ")
        return lobj

    lights = [
        add_sun("_preview_key", (48.0, 12.0, -35.0), 3.4, (1.0, 0.96, 0.90)),
        add_sun("_preview_fill", (55.0, -15.0, 135.0), 1.4, (0.78, 0.86, 0.98)),
        add_sun("_preview_rim", (25.0, 0.0, 175.0), 1.6, (1.0, 0.90, 0.78)),
    ]

    cam_data = bpy.data.cameras.new("_preview_cam")
    cam_data.lens = 42.0
    cam_obj = bpy.data.objects.new("_preview_cam", cam_data)
    scene.collection.objects.link(cam_obj)
    scene.camera = cam_obj

    scene.render.engine = "BLENDER_EEVEE"
    scene.render.resolution_x = panel_w
    scene.render.resolution_y = panel_h
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"
    scene.render.image_settings.color_mode = "RGBA"
    if hasattr(scene, "eevee"):
        scene.eevee.taa_render_samples = 16

    size_vec = b_max - b_min
    d_hero = extent * 1.18
    d_ortho = max(size_vec.x, size_vec.y, size_vec.z) * 1.25

    views = [
        ("hero", "PERSP", center + Vector((d_hero * 0.72, -d_hero * 0.85, d_hero * 0.46)), center),
        ("front", "ORTHO", center + Vector((0.0, -d_ortho * 2.0, size_vec.z * 0.04)), center),
        ("side", "ORTHO", center + Vector((d_ortho * 2.0, 0.0, size_vec.z * 0.04)), center),
        ("top", "ORTHO", center + Vector((0.0, 0.0, d_ortho * 2.0)), center),
    ]

    preview_path.parent.mkdir(parents=True, exist_ok=True)
    tmp_files: list[Path] = []
    panels: list[np.ndarray] = []

    for idx, (tag, proj, eye, tgt) in enumerate(views):
        cam_data.type = proj
        if proj == "ORTHO":
            aspect = panel_w / max(1, panel_h)
            if tag == "front":
                cam_data.ortho_scale = max(size_vec.x * 1.32, size_vec.z * aspect * 1.38)
            elif tag == "side":
                cam_data.ortho_scale = max(size_vec.y * 1.24, size_vec.z * aspect * 1.35)
            else:
                cam_data.ortho_scale = max(size_vec.x * 1.30, size_vec.y * aspect * 1.22)
        _aim_camera_at(cam_obj, eye, tgt)
        # Keep top view upright with nose (-Y) pointing up in image
        if tag == "top":
            cam_obj.rotation_euler = Euler((0.0, 0.0, math.radians(180.0)), "XYZ")

        tmp_png = preview_path.with_name(f".tmp_{preview_path.stem}_{tag}.png")
        tmp_files.append(tmp_png)
        scene.render.filepath = str(tmp_png)
        bpy.ops.render.render(write_still=True)

        img = bpy.data.images.load(str(tmp_png), check_existing=False)
        arr = np.empty(panel_w * panel_h * 4, dtype=np.float32)
        img.pixels.foreach_get(arr)
        bpy.data.images.remove(img)
        panels.append(arr.reshape((panel_h, panel_w, 4)))

    # Stitch 2x2 grid (note Blender image pixel row 0 is bottom):
    # Top row in final PNG = [hero (TL), front (TR)] -> higher Y in Blender image space
    # Bottom row in final PNG = [side (BL), top (BR)] -> lower Y in Blender image space
    top_row = np.concatenate([panels[0], panels[1]], axis=1)
    bot_row = np.concatenate([panels[2], panels[3]], axis=1)
    # 4px dark divider lines
    grid = np.concatenate([bot_row, top_row], axis=0)
    grid[:, panel_w - 2 : panel_w + 2, :3] = 0.25
    grid[panel_h - 2 : panel_h + 2, :, :3] = 0.25

    out_img = bpy.data.images.new("_preview_composite", width=panel_w * 2, height=panel_h * 2, alpha=True)
    out_img.pixels.foreach_set(grid.ravel().tolist())
    out_img.filepath_raw = str(preview_path)
    out_img.file_format = "PNG"
    out_img.save()
    bpy.data.images.remove(out_img)

    # Cleanup temp renders and preview objects
    for tmp in tmp_files:
        if tmp.exists():
            tmp.unlink()
    for obj in [floor_obj, cam_obj, *lights]:
        bpy.data.objects.remove(obj, do_unlink=True)
    bpy.data.materials.remove(floor_mat)
    bpy.data.worlds.remove(world)

    return preview_path
