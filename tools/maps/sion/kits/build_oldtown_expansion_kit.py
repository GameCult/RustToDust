"""Reproducible Blender 5.x Python generator for Sion Old Town Expansion Kit.

Authors 6 new watertight, closed 2-manifold architectural expansion modules
(LOD0 + LOD1 = 12 GLBs) grounded in georeferenced photography of Sion Old Town:
  - Rue du Grand-Pont (La Grenette arcade, classical pediments, Juliette balconies)
  - Rue Saint-Theodule (bush-hammered rusticated stone ground floor, NO awnings)
  - Rue du Rawil (Valais slate hip roofs, attic lucarne dormers, chimneys)
  - Valere cobblestone walkway (deep timber-bracketed Swiss eaves + zinc gutter)

Outputs ONLY new files into assets/kits/sion/oldtown_expansion/ so zero
conflict with existing assets/kits/sion/oldtown_heritage/*.glb modules.

Pieces (LOD0 + *_lod1.glb):
  1. oldtown_heritage_roof_dormer_lucarne     (1.70 x 2.05 x 1.80 m, skirt -0.30)
  2. oldtown_heritage_roof_chimney_valais     (0.96 x 2.15 x 0.72 m, skirt -0.80)
  3. oldtown_heritage_ground_arcade_colonnade (5.00 x 3.10 x 2.41 m, skirt -1.20)
  4. oldtown_heritage_ground_rusticated_arch  (2.50 x 3.10 x 0.54 m, skirt -1.20, NO awning)
  5. oldtown_heritage_wall_juliette_balcony   (2.50 x 3.10 x 0.79 m)
  6. oldtown_heritage_eave_timber_bracket     (2.50 x 0.92 x 1.57 m)

Usage:
  blender --background --factory-startup ^
    --python tools/maps/sion/kits/build_oldtown_expansion_kit.py -- ^
    --out-dir assets/kits/sion/oldtown_expansion ^
    --sheet-path <path/to/kit_oldtown_expansion_sheet.png> ^
    --manifest <path/to/manifest.json>
"""
from __future__ import annotations

import argparse
import json
import math
import struct
import sys
from pathlib import Path
from typing import Callable, Sequence

import bmesh
import bpy
from mathutils import Matrix, Vector

# ---------------------------------------------------------------------------
# Coordinate Convention (matches build_oldtown_heritage.py exactly)
# ---------------------------------------------------------------------------
# All geometry is authored in target glTF/Godot right-handed Y-up space:
#   +X = right along facade ([-W/2, +W/2])
#   +Y = up (datum Y = 0.0; ground skirts descend to -1.20)
#   +Z = outward street normal (Z = 0.0 outer wall plane, Z = -0.45 back face)
# Conversion into Blender Z-up space:
#   g2b(x, y, z) = (x, -z, y)
# Exporting with export_yup=True maps (X, Y, Z) -> (X, Z, -Y) = (x, y, z).

WALL_W = 2.50
WALL_H = 3.10
WALL_BACK = -0.45
SKIRT_Y = -1.20

# Exact 11 SionKitCatalog semantic material names so SionKitGlbDecoder resolves
# every slot deterministically with zero fallback surprises.
SEMANTIC_MATERIALS: dict[str, tuple[tuple[float, float, float, float], float, float]] = {
    "wall_primary":     ((0.60, 0.48, 0.37, 1.0), 0.00, 0.88),  # warm Valais ochre-rose crepis plaster
    "shutter_primary":  ((0.23, 0.30, 0.36, 1.0), 0.02, 0.64),  # Valais slate blue-grey louvered shutters
    "awning_primary":   ((0.30, 0.08, 0.07, 1.0), 0.00, 0.88),  # muted heritage burgundy (reserved)
    "stone_trim":       ((0.69, 0.65, 0.58, 1.0), 0.02, 0.82),  # pale dressed Valais limestone
    "plinth_stone":     ((0.18, 0.17, 0.17, 1.0), 0.02, 0.90),  # matte dark Valais granite / slate stone
    "concrete_slab":    ((0.35, 0.34, 0.32, 1.0), 0.03, 0.86),  # honed stone/concrete deck & flue pots
    "window_glass":     ((0.028, 0.048, 0.074, 1.0), 0.16, 0.06),  # dark reflective architectural glass
    "frame_light":      ((0.82, 0.79, 0.74, 1.0), 0.00, 0.60),  # crisp Swiss off-white painted wood
    "metal_dark":       ((0.075, 0.060, 0.048, 1.0), 0.55, 0.52),  # forged dark iron / dark weathered timber
    "metal_galv":       ((0.40, 0.43, 0.47, 1.0), 0.82, 0.36),  # weathered zinc gutter & flashing
    "interior_plaster": ((0.52, 0.48, 0.42, 1.0), 0.00, 0.92),  # recessed/rear cavity plaster
}

TRI_BUDGETS: dict[str, tuple[int, int]] = {
    "oldtown_heritage_roof_dormer_lucarne":          (320, 780),
    "oldtown_heritage_roof_dormer_lucarne_lod1":     (28, 110),
    "oldtown_heritage_roof_chimney_valais":          (180, 520),
    "oldtown_heritage_roof_chimney_valais_lod1":     (24, 100),
    "oldtown_heritage_ground_arcade_colonnade":      (580, 1400),
    "oldtown_heritage_ground_arcade_colonnade_lod1": (56, 170),
    "oldtown_heritage_ground_rusticated_arch":       (420, 1020),
    "oldtown_heritage_ground_rusticated_arch_lod1":  (28, 110),
    "oldtown_heritage_wall_juliette_balcony":        (540, 1180),
    "oldtown_heritage_wall_juliette_balcony_lod1":   (44, 130),
    "oldtown_heritage_eave_timber_bracket":          (280, 680),
    "oldtown_heritage_eave_timber_bracket_lod1":     (28, 110),
}


def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def ensure_materials() -> dict[str, bpy.types.Material]:
    mats: dict[str, bpy.types.Material] = {}
    for name, (rgba, metallic, roughness) in SEMANTIC_MATERIALS.items():
        mat = bpy.data.materials.get(name)
        if mat is None:
            mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        mat.use_backface_culling = True  # exports doubleSided: false in glTF 2.0
        mat.diffuse_color = rgba
        nt = mat.node_tree
        bsdf = next((n for n in nt.nodes if n.type == "BSDF_PRINCIPLED"), None)
        if bsdf is None:
            nt.nodes.clear()
            out = nt.nodes.new("ShaderNodeOutputMaterial")
            bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
            nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
        bsdf.inputs["Base Color"].default_value = rgba
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        if name == "window_glass" and "Specular IOR Level" in bsdf.inputs:
            bsdf.inputs["Specular IOR Level"].default_value = 0.88
        mats[name] = mat
    return mats


# ---------------------------------------------------------------------------
# Right-Handed Closed 2-Manifold Mesh Builder
# ---------------------------------------------------------------------------

class KitBuilder:
    """Accumulates closed 2-manifold solids in glTF space with guaranteed outward
    winding, metric UVs (1 UV = 1 m), normalized glass pane UVs, and crevice AO
    baked into COLOR_0 (R=1, G=1, B=ao, A=1)."""

    def __init__(self, name: str, mats: dict[str, bpy.types.Material]):
        self.name = name
        self.mats = mats
        self.mat_order: list[str] = []
        self.mat_map: dict[str, int] = {}
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        self.col_layer = self.bm.loops.layers.color.new("COLOR_0")

    def mat_idx(self, mat_name: str) -> int:
        if mat_name not in self.mats:
            raise ValueError(f"Unknown semantic material: {mat_name}")
        idx = self.mat_map.get(mat_name)
        if idx is None:
            idx = len(self.mat_order)
            self.mat_order.append(mat_name)
            self.mat_map[mat_name] = idx
        return idx

    def _tangent_frame(self, n_gltf: Vector) -> tuple[Vector, Vector]:
        n = n_gltf.normalized()
        ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
        if az >= ax and az >= ay:
            ref = Vector((0.0, 1.0, 0.0))
            t = ref.cross(n).normalized()
            b = n.cross(t).normalized()
        elif ax >= ay:
            ref = Vector((0.0, 1.0, 0.0))
            t = ref.cross(n).normalized()
            b = n.cross(t).normalized()
        else:
            t = Vector((1.0, 0.0, 0.0)) if n.y >= 0 else Vector((-1.0, 0.0, 0.0))
            b = n.cross(t).normalized()
        return t, b

    def _apply_metric_uv(self, face: bmesh.types.BMFace, pts_gltf: list[Vector], ao: float, mat_name: str):
        n_g = Vector((0.0, 0.0, 0.0))
        m = len(pts_gltf)
        for i in range(m):
            p0 = pts_gltf[i]
            p1 = pts_gltf[(i + 1) % m]
            n_g.x += (p0.y - p1.y) * (p0.z + p1.z)
            n_g.y += (p0.z - p1.z) * (p0.x + p1.x)
            n_g.z += (p0.x - p1.x) * (p0.y + p1.y)
        n_g = Vector((0.0, 0.0, 1.0)) if n_g.length_squared < 1e-18 else n_g.normalized()
        t, b = self._tangent_frame(n_g)
        face.material_index = self.mat_idx(mat_name)
        face.smooth = False
        av = max(0.35, min(1.0, float(ao)))
        for i, loop in enumerate(face.loops):
            p = pts_gltf[i]
            loop[self.uv_layer].uv = (p.dot(t), p.dot(b))
            loop[self.col_layer] = (1.0, 1.0, av, 1.0)

    def _apply_explicit_uv(self, face: bmesh.types.BMFace, uvs: list[tuple[float, float]], ao: float, mat_name: str):
        face.material_index = self.mat_idx(mat_name)
        face.smooth = False
        av = max(0.35, min(1.0, float(ao)))
        for i, loop in enumerate(face.loops):
            loop[self.uv_layer].uv = uvs[i]
            loop[self.col_layer] = (1.0, 1.0, av, 1.0)

    def _signed_volume(self, faces_pts: list[list[Vector]]) -> float:
        vol = 0.0
        for pts in faces_pts:
            p0 = pts[0]
            for i in range(1, len(pts) - 1):
                vol += p0.dot(pts[i].cross(pts[i + 1])) / 6.0
        return vol

    def add_closed_polyhedron(
        self,
        verts_g: list[Sequence[float]],
        faces_idx: list[tuple[int, ...]],
        face_mats: list[str] | str,
        face_ao: list[float] | float = 0.94,
        face_uvs: list[list[tuple[float, float]] | None] | None = None,
        smooth_faces: set[int] | None = None,
    ) -> list[bmesh.types.BMFace]:
        vg = [Vector((float(p[0]), float(p[1]), float(p[2]))) for p in verts_g]
        f_pts = [[vg[i] for i in f] for f in faces_idx]
        flip = self._signed_volume(f_pts) < 0.0
        bverts = [self.bm.verts.new(g2b(p)) for p in vg]
        created: list[bmesh.types.BMFace] = []
        for fi, idxs in enumerate(faces_idx):
            mat_name = face_mats[fi] if isinstance(face_mats, list) else face_mats
            ao_val = face_ao[fi] if isinstance(face_ao, list) else face_ao
            uv_list = face_uvs[fi] if face_uvs is not None else None
            if flip:
                idxs = tuple(reversed(idxs))
                if uv_list is not None:
                    uv_list = list(reversed(uv_list))
            pts = [vg[i] for i in idxs]
            face = self.bm.faces.new([bverts[i] for i in idxs])
            if uv_list is not None:
                self._apply_explicit_uv(face, uv_list, ao_val, mat_name)
            else:
                self._apply_metric_uv(face, pts, ao_val, mat_name)
            if smooth_faces and fi in smooth_faces:
                face.smooth = True
            created.append(face)
        return created

    def add_box(
        self,
        x0: float, y0: float, z0: float,
        x1: float, y1: float, z1: float,
        mat: str,
        mat_back: str | None = None,
        mat_front: str | None = None,
        mat_top: str | None = None,
        mat_bot: str | None = None,
        ao: float = 0.94,
        ao_back: float | None = None,
        ao_sides: float | None = None,
        ao_bot: float | None = None,
        xform: Matrix | None = None,
    ):
        if x1 <= x0 + 1e-5 or y1 <= y0 + 1e-5 or z1 <= z0 + 1e-5:
            return []
        verts = [
            Vector((x0, y0, z0)), Vector((x1, y0, z0)),
            Vector((x1, y1, z0)), Vector((x0, y1, z0)),
            Vector((x0, y0, z1)), Vector((x1, y0, z1)),
            Vector((x1, y1, z1)), Vector((x0, y1, z1)),
        ]
        if xform is not None:
            verts = [xform @ v for v in verts]
        faces = [
            (4, 5, 6, 7), (1, 0, 3, 2), (5, 1, 2, 6),
            (0, 4, 7, 3), (7, 6, 2, 3), (0, 1, 5, 4),
        ]
        mats = [mat_front or mat, mat_back or mat, mat, mat, mat_top or mat, mat_bot or mat]
        sa = ao if ao_sides is None else ao_sides
        ba = ao if ao_back is None else ao_back
        boa = sa if ao_bot is None else ao_bot
        aos = [ao, ba, sa, sa, ao, boa]
        return self.add_closed_polyhedron(verts, faces, mats, aos)

    def add_beveled_box(
        self,
        x0: float, y0: float, z0: float,
        x1: float, y1: float, z1: float,
        bevel_front: float,
        mat: str,
        mat_back: str | None = None,
        ao: float = 0.96,
        ao_sides: float = 0.80,
    ):
        b = min(bevel_front, (x1 - x0) * 0.35, (y1 - y0) * 0.35, (z1 - z0) * 0.65)
        zm = z1 - b
        verts = [
            Vector((x0, y0, z0)), Vector((x1, y0, z0)),
            Vector((x1, y1, z0)), Vector((x0, y1, z0)),
            Vector((x0, y0, zm)), Vector((x1, y0, zm)),
            Vector((x1, y1, zm)), Vector((x0, y1, zm)),
            Vector((x0 + b, y0 + b, z1)), Vector((x1 - b, y0 + b, z1)),
            Vector((x1 - b, y1 - b, z1)), Vector((x0 + b, y1 - b, z1)),
        ]
        faces = [
            (1, 0, 3, 2), (5, 1, 2, 6), (0, 4, 7, 3), (7, 6, 2, 3), (0, 1, 5, 4),
            (8, 9, 10, 11), (4, 5, 9, 8), (5, 6, 10, 9), (6, 7, 11, 10), (7, 4, 8, 11),
        ]
        mats = [mat_back or mat] + [mat] * 9
        aos = [ao_sides] * 5 + [ao] + [ao_sides * 1.04] * 4
        return self.add_closed_polyhedron(verts, faces, mats, aos)

    def add_prism_extrude(
        self,
        poly_xy: list[tuple[float, float]],
        z0: float,
        z1: float,
        mat: str,
        mat_front: str | None = None,
        mat_back: str | None = None,
        ao: float = 0.94,
        ao_sides: float | None = None,
        xform: Matrix | None = None,
    ):
        n = len(poly_xy)
        area = sum(
            poly_xy[i][0] * poly_xy[(i + 1) % n][1] - poly_xy[(i + 1) % n][0] * poly_xy[i][1]
            for i in range(n)
        )
        pts = list(poly_xy) if area >= 0 else list(reversed(poly_xy))
        verts = [Vector((x, y, z0)) for x, y in pts] + [Vector((x, y, z1)) for x, y in pts]
        if xform is not None:
            verts = [xform @ v for v in verts]
        sa = ao if ao_sides is None else ao_sides
        faces = [tuple(range(n, 2 * n)), tuple(reversed(range(n)))]
        mats = [mat_front or mat, mat_back or mat]
        aos = [ao, ao]
        for i in range(n):
            j = (i + 1) % n
            faces.append((i, j, n + j, n + i))
            mats.append(mat)
            aos.append(sa)
        return self.add_closed_polyhedron(verts, faces, mats, aos)

    def add_profile_extrude_x(
        self,
        profile_yz: list[tuple[float, float]],
        x0: float,
        x1: float,
        mat: str,
        mat_back: str | None = None,
        back_face_idx: int | None = None,
        ao: float = 0.94,
        ao_map: dict[int, float] | None = None,
        smooth_side_idxs: set[int] | None = None,
    ):
        n = len(profile_yz)
        area = sum(
            profile_yz[i][0] * profile_yz[(i + 1) % n][1] - profile_yz[(i + 1) % n][0] * profile_yz[i][1]
            for i in range(n)
        )
        pts = list(profile_yz) if area >= 0 else list(reversed(profile_yz))
        verts = [Vector((x0, y, z)) for y, z in pts] + [Vector((x1, y, z)) for y, z in pts]
        faces: list[tuple[int, ...]] = [tuple(range(n, 2 * n)), tuple(reversed(range(n)))]
        mats = [mat, mat]
        aos = [ao, ao]
        smooth: set[int] = set()
        for i in range(n):
            j = (i + 1) % n
            fi = len(faces)
            faces.append((i, j, n + j, n + i))
            mats.append(mat_back if (mat_back and back_face_idx == i) else mat)
            aos.append(ao_map.get(i, ao) if ao_map else ao)
            if smooth_side_idxs and i in smooth_side_idxs:
                smooth.add(fi)
        return self.add_closed_polyhedron(verts, faces, mats, aos, smooth_faces=smooth or None)

    def add_glass_pane(
        self,
        x0: float, y0: float, x1: float, y1: float,
        z_front: float,
        thickness: float = 0.016,
        ao: float = 0.62,
    ):
        z0 = z_front - thickness
        z1 = z_front
        verts = [
            Vector((x0, y0, z0)), Vector((x1, y0, z0)),
            Vector((x1, y1, z0)), Vector((x0, y1, z0)),
            Vector((x0, y0, z1)), Vector((x1, y0, z1)),
            Vector((x1, y1, z1)), Vector((x0, y1, z1)),
        ]
        faces = [
            (4, 5, 6, 7), (1, 0, 3, 2), (5, 1, 2, 6),
            (0, 4, 7, 3), (7, 6, 2, 3), (0, 1, 5, 4),
        ]
        uvs = [
            [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)],
            [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)],
            [(0.0, 0.0), (0.05, 0.0), (0.05, 1.0), (0.0, 1.0)],
            [(0.0, 0.0), (0.05, 0.0), (0.05, 1.0), (0.0, 1.0)],
            [(0.0, 0.0), (1.0, 0.0), (1.0, 0.05), (0.0, 0.05)],
            [(0.0, 0.0), (1.0, 0.0), (1.0, 0.05), (0.0, 0.05)],
        ]
        return self.add_closed_polyhedron(verts, faces, "window_glass", ao, face_uvs=uvs)

    def add_wedge_louver(
        self,
        x0: float, x1: float,
        y_center: float,
        z_base: float,
        slat_h: float,
        proj: float,
        mat: str,
        ao: float = 0.90,
        xform: Matrix | None = None,
    ):
        y_bot = y_center - slat_h * 0.5
        y_top = y_center + slat_h * 0.5
        verts = [
            Vector((x0, y_bot, z_base)),
            Vector((x0, y_top, z_base)),
            Vector((x0, y_bot + slat_h * 0.16, z_base + proj)),
            Vector((x1, y_bot, z_base)),
            Vector((x1, y_top, z_base)),
            Vector((x1, y_bot + slat_h * 0.16, z_base + proj)),
        ]
        if xform is not None:
            verts = [xform @ v for v in verts]
        faces = [
            (0, 2, 1), (3, 4, 5),
            (0, 1, 4, 3), (1, 2, 5, 4), (2, 0, 3, 5),
        ]
        aos = [ao * 0.84, ao * 0.84, ao * 0.78, ao * 1.02, ao * 0.66]
        return self.add_closed_polyhedron(verts, faces, mat, aos)

    def add_cylinder_bar(
        self,
        p0: Sequence[float],
        p1: Sequence[float],
        radius: float,
        sides: int,
        mat: str,
        ao: float = 0.86,
        smooth: bool = False,
    ):
        a = Vector((float(p0[0]), float(p0[1]), float(p0[2])))
        b = Vector((float(p1[0]), float(p1[1]), float(p1[2])))
        axis = b - a
        length = axis.length
        if length < 1e-5:
            return []
        d = axis / length
        helper = Vector((0.0, 1.0, 0.0)) if abs(d.y) < 0.9 else Vector((1.0, 0.0, 0.0))
        u = helper.cross(d).normalized()
        v = d.cross(u).normalized()
        verts: list[Vector] = []
        for end in (a, b):
            for k in range(sides):
                ang = 2.0 * math.pi * k / sides
                verts.append(end + (u * math.cos(ang) + v * math.sin(ang)) * radius)
        faces: list[tuple[int, ...]] = [
            tuple(reversed(range(sides))),
            tuple(range(sides, 2 * sides)),
        ]
        smooth_set: set[int] = set()
        for k in range(sides):
            kn = (k + 1) % sides
            fi = len(faces)
            faces.append((k, kn, sides + kn, sides + k))
            if smooth:
                smooth_set.add(fi)
        return self.add_closed_polyhedron(verts, faces, mat, ao, smooth_faces=smooth_set or None)

    def add_polyline_rod(
        self,
        pts: Sequence[Sequence[float]],
        radius: float,
        sides: int,
        mat: str,
        ao: float = 0.88,
    ):
        """Add overlapping closed bar segments along a curve (watertight scroll bars)."""
        for i in range(len(pts) - 1):
            self.add_cylinder_bar(pts[i], pts[i + 1], radius, sides, mat, ao=ao, smooth=False)

    def finish(self) -> bpy.types.Object:
        bmesh.ops.triangulate(self.bm, faces=self.bm.faces[:], quad_method="SHORT_EDGE", ngon_method="EAR_CLIP")
        glass_idx = self.mat_map.get("window_glass")
        for f in self.bm.faces:
            if len(f.loops) != 3:
                continue
            if glass_idx is not None and f.material_index == glass_idx:
                continue
            pts_g = [Vector((l.vert.co.x, l.vert.co.z, -l.vert.co.y)) for l in f.loops]
            n_g = (pts_g[1] - pts_g[0]).cross(pts_g[2] - pts_g[0])
            if n_g.length_squared < 1e-18:
                continue
            n_g.normalize()
            t, b = self._tangent_frame(n_g)
            for l, p in zip(f.loops, pts_g):
                l[self.uv_layer].uv = (p.dot(t), p.dot(b))

        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for mat_name in self.mat_order:
            mesh.materials.append(self.mats[mat_name])
        mesh.update()
        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.scene.collection.objects.link(obj)
        return obj


# ---------------------------------------------------------------------------
# Reusable Architectural Helpers
# ---------------------------------------------------------------------------

def add_wall_with_rect_opening(
    kb: KitBuilder,
    w: float,
    h: float,
    z_back: float,
    ox0: float, oy0: float, ox1: float, oy1: float,
    z_reveal: float,
    mat_wall: str = "wall_primary",
    mat_reveal: str = "stone_trim",
    mat_back: str = "interior_plaster",
):
    hw = w * 0.5
    kb.add_box(-hw, 0.0, z_back, ox0, h, 0.0, mat_wall, mat_back=mat_back, ao=0.96, ao_back=0.80)
    kb.add_box(ox1, 0.0, z_back, hw, h, 0.0, mat_wall, mat_back=mat_back, ao=0.96, ao_back=0.80)
    kb.add_box(ox0, 0.0, z_back, ox1, oy0, 0.0, mat_wall, mat_back=mat_back, ao=0.96, ao_back=0.80)
    kb.add_box(ox0, oy1, z_back, ox1, h, 0.0, mat_wall, mat_back=mat_back, ao=0.96, ao_back=0.80)
    kb.add_box(ox0, oy0, z_back, ox1, oy1, z_reveal, mat_reveal, mat_back=mat_back, ao=0.48, ao_back=0.80, ao_sides=0.48)


def add_divided_casement(
    kb: KitBuilder,
    x0: float, y0: float, x1: float, y1: float,
    z_glass: float,
    cols: int = 2,
    rows: int = 3,
    outer_t: float = 0.042,
    mullion_t: float = 0.024,
    frame_depth: float = 0.050,
    lower_panel_h: float = 0.0,
):
    zf = z_glass + frame_depth
    kb.add_box(x0, y0, z_glass, x0 + outer_t, y1, zf, "frame_light", ao=0.72, ao_sides=0.60)
    kb.add_box(x1 - outer_t, y0, z_glass, x1, y1, zf, "frame_light", ao=0.72, ao_sides=0.60)
    kb.add_box(x0 + outer_t, y0, z_glass, x1 - outer_t, y0 + outer_t, zf, "frame_light", ao=0.72, ao_sides=0.60)
    kb.add_box(x0 + outer_t, y1 - outer_t, z_glass, x1 - outer_t, y1, zf, "frame_light", ao=0.72, ao_sides=0.60)
    ix0, ix1 = x0 + outer_t, x1 - outer_t
    iy0, iy1 = y0 + outer_t, y1 - outer_t
    if lower_panel_h > 0.0:
        py_top = iy0 + lower_panel_h
        mid_x = 0.5 * (ix0 + ix1)
        kb.add_box(ix0, iy0, z_glass, mid_x - mullion_t * 0.5, py_top, zf - 0.014, "frame_light", ao=0.66)
        kb.add_box(mid_x + mullion_t * 0.5, iy0, z_glass, ix1, py_top, zf - 0.014, "frame_light", ao=0.66)
        kb.add_box(ix0, py_top, z_glass, ix1, py_top + mullion_t * 1.4, zf, "frame_light", ao=0.70)
        iy0 = py_top + mullion_t * 1.4
    cell_w = (ix1 - ix0 - mullion_t * (cols - 1)) / cols
    cell_h = (iy1 - iy0 - mullion_t * (rows - 1)) / rows
    for c in range(1, cols):
        mx = ix0 + c * cell_w + (c - 1) * mullion_t
        proud = 0.016 if (cols == 2 and c == 1) else 0.004
        kb.add_box(mx, iy0, z_glass, mx + mullion_t, iy1, zf + proud, "frame_light", ao=0.74, ao_sides=0.60)
    for r in range(1, rows):
        my = iy0 + r * cell_h + (r - 1) * mullion_t
        for c in range(cols):
            cx0 = ix0 + c * (cell_w + mullion_t)
            cx1 = cx0 + cell_w
            kb.add_box(cx0, my, z_glass, cx1, my + mullion_t, zf - 0.004, "frame_light", ao=0.72, ao_sides=0.58)
    for c in range(cols):
        cx0 = ix0 + c * (cell_w + mullion_t)
        cx1 = cx0 + cell_w
        for r in range(rows):
            cy0 = iy0 + r * (cell_h + mullion_t)
            cy1 = cy0 + cell_h
            kb.add_glass_pane(cx0, cy0, cx1, cy1, z_front=z_glass + 0.020, thickness=0.014, ao=0.62)


def add_louvered_shutter(
    kb: KitBuilder,
    hinge_x: float,
    y0: float,
    y1: float,
    z_hinge: float,
    width: float,
    side: int,
    yaw_deg: float,
    num_louvers: int = 5,
    thickness: float = 0.028,
    mat_shutter: str = "shutter_primary",
):
    rad = math.radians(yaw_deg)
    rot_y = Matrix.Rotation(-side * rad, 4, "Y")
    xf = Matrix.Translation(Vector((hinge_x, 0.0, z_hinge))) @ rot_y
    ux0, ux1 = (0.0, width) if side > 0 else (-width, 0.0)
    stile, rail_b, rail_t, rail_m = 0.048, 0.068, 0.062, 0.048
    mid_y = y0 + (y1 - y0) * 0.48
    core_z0, core_z1 = 0.0, thickness * 0.45
    face_z0, face_z1 = thickness * 0.45, thickness
    kb.add_box(ux0, y0, core_z0, ux1, y1, core_z1, mat_shutter, ao=0.84, ao_sides=0.72, xform=xf)
    kb.add_box(ux0, y0, face_z0, ux0 + stile, y1, face_z1, mat_shutter, ao=0.95, xform=xf)
    kb.add_box(ux1 - stile, y0, face_z0, ux1, y1, face_z1, mat_shutter, ao=0.95, xform=xf)
    lx0, lx1 = ux0 + stile, ux1 - stile
    kb.add_box(lx0, y0, face_z0, lx1, y0 + rail_b, face_z1, mat_shutter, ao=0.94, xform=xf)
    kb.add_box(lx0, mid_y - rail_m * 0.5, face_z0, lx1, mid_y + rail_m * 0.5, face_z1, mat_shutter, ao=0.94, xform=xf)
    kb.add_box(lx0, y1 - rail_t, face_z0, lx1, y1, face_z1, mat_shutter, ao=0.94, xform=xf)

    def fill_louvers(by0: float, by1: float, count: int):
        span = by1 - by0
        if count <= 0 or span <= 0.05:
            return
        step = span / (count + 0.4)
        slat_h = step * 0.72
        for i in range(count):
            sy = by0 + (i + 0.65) * step
            kb.add_wedge_louver(lx0, lx1, sy, face_z0, slat_h, thickness * 0.56, mat_shutter, ao=0.92, xform=xf)

    n_lo = max(2, num_louvers // 2)
    n_hi = max(2, num_louvers - n_lo)
    fill_louvers(y0 + rail_b + 0.025, mid_y - rail_m * 0.5 - 0.025, n_lo)
    fill_louvers(mid_y + rail_m * 0.5 + 0.025, y1 - rail_t - 0.025, n_hi)

    hinge_w = min(0.14, width * 0.32)
    for hy in (y0 + 0.22, y1 - 0.22):
        h_base = 0.0
        h_tip = hinge_w if side > 0 else -hinge_w
        verts = [
            Vector((h_base, hy - 0.016, thickness)),
            Vector((h_base, hy + 0.016, thickness)),
            Vector((h_tip, hy, thickness)),
            Vector((h_base, hy - 0.016, thickness + 0.010)),
            Vector((h_base, hy + 0.016, thickness + 0.010)),
            Vector((h_tip, hy, thickness + 0.010)),
        ]
        verts = [xf @ v for v in verts]
        kb.add_closed_polyhedron(
            verts,
            [(0, 2, 1), (3, 4, 5), (0, 1, 4, 3), (1, 2, 5, 4), (2, 0, 3, 5)],
            "metal_dark",
            0.86,
        )


def add_half_round_gutter_x(kb: KitBuilder, x0: float, x1: float, cy: float, cz: float, r_out: float, r_in: float, segs: int = 6):
    for k in range(segs):
        a0 = -math.pi * k / segs
        a1 = -math.pi * (k + 1) / segs
        quad_yz = [
            (cy + r_out * math.sin(a0), cz + r_out * math.cos(a0)),
            (cy + r_out * math.sin(a1), cz + r_out * math.cos(a1)),
            (cy + r_in * math.sin(a1), cz + r_in * math.cos(a1)),
            (cy + r_in * math.sin(a0), cz + r_in * math.cos(a0)),
        ]
        kb.add_profile_extrude_x(quad_yz, x0, x1, "metal_galv", ao=0.92, smooth_side_idxs={0, 2})


# ---------------------------------------------------------------------------
# 1. oldtown_heritage_roof_dormer_lucarne (LOD0 + LOD1)
# ---------------------------------------------------------------------------

def build_dormer_lucarne(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """Valais gabled attic dormer (lucarne) with timber frame, recessed divided
    casement window, dark Valais slate pitched cap, zinc flashing & ridge crest."""
    kb = KitBuilder("oldtown_heritage_roof_dormer_lucarne", mats)
    body_hw = 0.62
    z_back = -1.55
    eave_y = 1.38
    ridge_y = 1.92
    skirt_y = -0.30

    # Recessed window opening on front face (X in [-0.42, 0.42], Y in [0.24, 1.24])
    ox0, oy0, ox1, oy1 = -0.40, 0.24, 0.40, 1.24
    z_glass = -0.20

    # Roof-embedding base skirt (buried below roof slope Y=0.0)
    kb.add_box(-body_hw, skirt_y, z_back, body_hw, 0.0, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.72, ao_back=0.70)
    # Zinc base apron flashing lip at Y = 0.0..0.10
    kb.add_box(-body_hw - 0.05, -0.02, -0.02, body_hw + 0.05, 0.06, 0.06, "metal_galv", ao=0.90)
    kb.add_box(-body_hw - 0.05, -0.02, z_back, -body_hw, 0.06, -0.02, "metal_galv", ao=0.86)
    kb.add_box(body_hw, -0.02, z_back, body_hw + 0.05, 0.06, -0.02, "metal_galv", ao=0.86)

    # Front & cheek watertight wall box with recessed casement opening
    kb.add_box(-body_hw, 0.0, z_back, ox0, eave_y, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.94, ao_back=0.78)
    kb.add_box(ox1, 0.0, z_back, body_hw, eave_y, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.94, ao_back=0.78)
    kb.add_box(ox0, 0.0, z_back, ox1, oy0, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.94, ao_back=0.78)
    kb.add_box(ox0, oy1, z_back, ox1, eave_y, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.94, ao_back=0.78)
    kb.add_box(ox0, oy0, z_back, ox1, oy1, z_glass, "stone_trim", mat_back="interior_plaster", ao=0.52, ao_back=0.78, ao_sides=0.50)

    # Solid triangular gable tympanum filling eave_y..ridge_y
    gable_poly = [(-body_hw, eave_y), (body_hw, eave_y), (0.0, ridge_y)]
    kb.add_prism_extrude(gable_poly, z_back, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.95, ao_sides=0.82)

    # Exposed dark Valais timber framing on dormer front + corner posts
    for sx in (-1, 1):
        px0 = -body_hw - 0.03 if sx < 0 else body_hw - 0.06
        px1 = -body_hw + 0.06 if sx < 0 else body_hw + 0.03
        kb.add_box(px0, 0.06, -0.02, px1, eave_y + 0.02, 0.045, "metal_dark", ao=0.84)
    # Tie beam header + king post + collar struts
    kb.add_box(-body_hw - 0.03, eave_y - 0.09, -0.02, body_hw + 0.03, eave_y + 0.02, 0.048, "metal_dark", ao=0.84)
    kb.add_box(-0.042, eave_y + 0.01, -0.01, 0.042, ridge_y - 0.02, 0.042, "metal_dark", ao=0.88)
    for sx in (-1, 1):
        kb.add_cylinder_bar((sx * 0.02, eave_y + 0.06, 0.022), (sx * 0.36, eave_y + 0.28, 0.022), 0.026, 4, "metal_dark", ao=0.86)

    # Dressed pale stone surround & projecting drip sill (header tucks cleanly under tie beam)
    kb.add_box(ox0 - 0.065, oy0, 0.0, ox0, oy1, 0.028, "stone_trim", ao=0.96)
    kb.add_box(ox1, oy0, 0.0, ox1 + 0.065, oy1, 0.028, "stone_trim", ao=0.96)
    sill_prof = [(oy0 - 0.075, 0.0), (oy0 - 0.075, 0.062), (oy0 - 0.045, 0.085), (oy0, 0.075), (oy0, 0.0)]
    kb.add_profile_extrude_x(sill_prof, ox0 - 0.09, ox1 + 0.09, "stone_trim", ao=0.97)
    kb.add_box(ox0 - 0.065, oy1, 0.0, ox1 + 0.065, eave_y - 0.09, 0.036, "stone_trim", ao=0.96)

    # Recessed divided Swiss casement window (2x2 -> 4 normalized glass panes)
    add_divided_casement(kb, ox0 + 0.01, oy0 + 0.01, ox1 - 0.01, oy1 - 0.01, z_glass=z_glass, cols=2, rows=2, outer_t=0.036, mullion_t=0.022, frame_depth=0.046)

    # Steep overhanging pitched dark Valais slate roof cap + dark timber bargeboards
    roof_hw = 0.85
    roof_eave_y = 1.24
    roof_ridge_y = 1.98
    roof_t = 0.075
    rz0, rz1 = z_back - 0.04, 0.25

    for sx in (-1, 1):
        # Sloped slate plane (thick closed slab)
        p_out_lo = (sx * roof_hw, roof_eave_y)
        p_out_hi = (0.0, roof_ridge_y)
        p_in_hi = (0.0, roof_ridge_y + roof_t)
        p_in_lo = (sx * roof_hw, roof_eave_y + roof_t)
        kb.add_prism_extrude([p_out_lo, p_out_hi, p_in_hi, p_in_lo], rz0, rz1, "plinth_stone", ao=0.92, ao_sides=0.78)
        # Proud front dark timber bargeboard trim under slate lip
        bb_poly = [
            (sx * (roof_hw - 0.02), roof_eave_y - 0.055),
            (0.0, roof_ridge_y - 0.065),
            (0.0, roof_ridge_y),
            (sx * (roof_hw - 0.02), roof_eave_y),
        ]
        kb.add_prism_extrude(bb_poly, 0.0, rz1 - 0.035, "metal_dark", ao=0.80)
        # Subtle zinc standing-seam ridge battens along slate slope
        for z_seam in (-1.20, -0.70, -0.20, 0.14):
            s_poly = [
                (sx * (roof_hw - 0.03), roof_eave_y + roof_t),
                (0.0, roof_ridge_y + roof_t),
                (0.0, roof_ridge_y + roof_t + 0.024),
                (sx * (roof_hw - 0.03), roof_eave_y + roof_t + 0.024),
            ]
            kb.add_prism_extrude(s_poly, z_seam - 0.015, z_seam + 0.015, "metal_galv", ao=0.96)
        # Small knee-bracket under overhanging front gable eave
        kb.add_box(sx * (body_hw + 0.01) - 0.032, eave_y - 0.16, 0.0, sx * (body_hw + 0.01) + 0.032, eave_y + 0.02, 0.16, "metal_dark", ao=0.76)

    # Zinc ridge cap + small traditional finial spire
    ridge_poly = [(-0.085, roof_ridge_y + roof_t - 0.015), (0.085, roof_ridge_y + roof_t - 0.015), (0.0, roof_ridge_y + roof_t + 0.065)]
    kb.add_prism_extrude(ridge_poly, rz0 - 0.01, rz1 + 0.01, "metal_galv", ao=0.96)
    kb.add_cylinder_bar((0.0, roof_ridge_y + roof_t + 0.05, rz1 - 0.04), (0.0, roof_ridge_y + roof_t + 0.30, rz1 - 0.04), 0.016, 6, "metal_galv", ao=0.95)
    kb.add_box(-0.032, roof_ridge_y + roof_t + 0.11, rz1 - 0.072, 0.032, roof_ridge_y + roof_t + 0.175, rz1 - 0.008, "metal_galv", ao=0.98)

    return kb.finish()


def build_dormer_lucarne_lod1(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    kb = KitBuilder("oldtown_heritage_roof_dormer_lucarne_lod1", mats)
    body_hw, z_back, eave_y = 0.62, -1.55, 1.38
    kb.add_box(-body_hw, -0.30, z_back, body_hw, eave_y, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.90)
    kb.add_prism_extrude([(-body_hw, eave_y), (body_hw, eave_y), (0.0, 1.92)], z_back, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.92)
    kb.add_prism_extrude([(-0.85, 1.24), (0.0, 1.98), (0.0, 2.055), (-0.85, 1.315)], -1.59, 0.25, "plinth_stone", ao=0.90)
    kb.add_prism_extrude([(0.85, 1.24), (0.0, 1.98), (0.0, 2.055), (0.85, 1.315)], -1.59, 0.25, "plinth_stone", ao=0.90)
    kb.add_glass_pane(-0.38, 0.25, 0.38, 1.22, z_front=0.018, thickness=0.016, ao=0.62)
    kb.add_box(-0.46, 0.18, 0.0, 0.46, 0.25, 0.075, "stone_trim", ao=0.94)
    return kb.finish()


# ---------------------------------------------------------------------------
# 2. oldtown_heritage_roof_chimney_valais (LOD0 + LOD1)
# ---------------------------------------------------------------------------

def build_chimney_valais(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """Plastered masonry Valais chimney stack with zinc flashing collar, corner
    stone trim, stepped limestone coping, 4 piers, flue pots & slate rain cap."""
    kb = KitBuilder("oldtown_heritage_roof_chimney_valais", mats)
    sx, sz = 0.38, 0.26  # 0.76 x 0.52 m masonry stack
    skirt_y = -0.80
    shaft_top = 1.56

    # Buried roof-embedding masonry skirt
    kb.add_box(-sx, skirt_y, -sz, sx, 0.0, sz, "plinth_stone", ao=0.70, ao_sides=0.68)

    # Weathered zinc roof flashing apron & collar at Y = 0.0
    kb.add_box(-sx - 0.09, -0.04, -sz - 0.09, sx + 0.09, 0.03, sz + 0.09, "metal_galv", ao=0.88)
    kb.add_box(-sx - 0.04, 0.03, -sz - 0.04, sx + 0.04, 0.17, sz + 0.04, "metal_galv", ao=0.92)

    # Main plastered masonry stack
    kb.add_box(-sx, 0.17, -sz, sx, shaft_top, sz, "wall_primary", ao=0.94, ao_sides=0.90)

    # Subtle vertical dressed limestone corner bands (classic Valais edge crispness)
    for cx in (-1, 1):
        for cz in (-1, 1):
            bx0 = -sx - 0.012 if cx < 0 else sx - 0.068
            bx1 = -sx + 0.068 if cx < 0 else sx + 0.012
            bz0 = -sz - 0.012 if cz < 0 else sz - 0.068
            bz1 = -sz + 0.068 if cz < 0 else sz + 0.012
            kb.add_box(bx0, 0.17, bz0, bx1, shaft_top, bz1, "stone_trim", ao=0.96)

    # Subtle horizontal plaster shadow reveal necking band
    kb.add_box(-sx - 0.022, 1.40, -sz - 0.022, sx + 0.022, 1.46, sz + 0.022, "stone_trim", ao=0.94)

    # 3-tier stepped dressed limestone coping cornice
    tiers = [
        (1.56, 1.63, 0.045),
        (1.63, 1.71, 0.088),
        (1.71, 1.79, 0.105),
    ]
    for y0, y1, ext in tiers:
        kb.add_beveled_box(-sx - ext, y0, -sz - ext, sx + ext, y1, sz + ext, 0.016, "stone_trim", ao=0.97, ao_sides=0.84)

    # Two subtle flue pots peeking up under the rain cap
    for fx in (-0.18, 0.18):
        kb.add_cylinder_bar((fx, 1.79, 0.0), (fx, 1.98, 0.0), 0.088, 10, "concrete_slab", ao=0.84, smooth=False)
        kb.add_cylinder_bar((fx, 1.95, 0.0), (fx, 2.00, 0.0), 0.102, 10, "stone_trim", ao=0.92, smooth=False)

    # 4 corner masonry piers supporting the Valais slate rain cap
    for cx in (-1, 1):
        for cz in (-1, 1):
            px = cx * (sx - 0.02)
            pz = cz * (sz - 0.02)
            kb.add_box(px - 0.058, 1.79, pz - 0.058, px + 0.058, 2.03, pz + 0.058, "stone_trim", ao=0.94, ao_sides=0.78)

    # Pitched Valais slate rain cap slab (wider overhang for crisp alpine silhouette)
    cap_x = sx + 0.13
    cap_z = sz + 0.12
    cap_y0 = 2.03
    cap_y_edge = 2.080
    cap_y_ridge = 2.18
    # Two clean sloped slate faces over a flat underside plate
    kb.add_box(-cap_x, cap_y0, -cap_z, cap_x, cap_y_edge, cap_z, "plinth_stone", ao=0.86, ao_bot=0.58)
    cap_poly_yz = [(cap_y_edge, -cap_z), (cap_y_edge, cap_z), (cap_y_ridge, 0.0)]
    kb.add_profile_extrude_x(cap_poly_yz, -cap_x, cap_x, "plinth_stone", ao=0.94)
    # Zinc ridge cap bar
    kb.add_box(-cap_x - 0.008, cap_y_ridge - 0.014, -0.04, cap_x + 0.008, cap_y_ridge + 0.016, 0.04, "metal_galv", ao=0.96)

    return kb.finish()


def build_chimney_valais_lod1(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    kb = KitBuilder("oldtown_heritage_roof_chimney_valais_lod1", mats)
    sx, sz = 0.38, 0.26
    kb.add_box(-sx, -0.80, -sz, sx, 0.0, sz, "plinth_stone", ao=0.70)
    kb.add_box(-sx - 0.06, 0.0, -sz - 0.06, sx + 0.06, 0.14, sz + 0.06, "metal_galv", ao=0.88)
    kb.add_box(-sx, 0.14, -sz, sx, 1.56, sz, "wall_primary", ao=0.92)
    kb.add_box(-sx - 0.10, 1.56, -sz - 0.10, sx + 0.10, 1.79, sz + 0.10, "stone_trim", ao=0.95)
    # 2 side cheek piers under cap (clean silhouette, lower tri count)
    for cx in (-1, 1):
        px = cx * (sx - 0.02)
        kb.add_box(px - 0.055, 1.79, -sz + 0.04, px + 0.055, 2.03, sz - 0.04, "stone_trim", ao=0.92)
    kb.add_box(-0.50, 2.03, -0.38, 0.50, 2.08, 0.38, "plinth_stone", ao=0.88)
    kb.add_profile_extrude_x([(2.08, -0.38), (2.08, 0.38), (2.17, 0.0)], -0.50, 0.50, "plinth_stone", ao=0.94)
    return kb.finish()


# ---------------------------------------------------------------------------
# 3. oldtown_heritage_ground_arcade_colonnade (LOD0 + LOD1)
# ---------------------------------------------------------------------------

def build_ground_arcade_colonnade(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """La Grenette two-bay Valais granite colonnade archway (5.00 x 3.10 m + 1.20 m
    ground skirt, deep 1.80 m shadowed gallery recess with recessed shop portals)."""
    kb = KitBuilder("oldtown_heritage_ground_arcade_colonnade", mats)
    hw = WALL_W  # 2.50 -> total width 5.00 m (two 2.50 m bays!)
    z_front = 0.0
    z_pier_back = -0.52
    z_gallery_wall = -1.80
    z_back = -2.25
    spring_y = 1.66
    bay_centers = (-1.25, 1.25)
    arch_r = 0.90  # 1.80 m wide clear archway per bay
    crown_y = spring_y + arch_r  # 2.56 m

    # 1. Full-footprint 1.20 m buried masonry ground skirt + front granite curb step
    kb.add_box(-hw, SKIRT_Y, z_back, hw, 0.0, z_front, "plinth_stone", mat_back="interior_plaster", ao=0.82, ao_back=0.72)
    kb.add_box(-hw, SKIRT_Y, z_front, hw, 0.11, 0.12, "plinth_stone", ao=0.92)
    # Gallery floor paving deck
    kb.add_box(-hw, 0.0, z_gallery_wall, hw, 0.10, z_front, "concrete_slab", ao=0.62)

    # 2. Deep rear gallery wall + dark vaulted soffit ceiling deck
    kb.add_box(-hw, 0.0, z_back, hw, WALL_H, z_gallery_wall, "wall_primary", mat_back="interior_plaster", ao=0.50, ao_back=0.76)
    kb.add_box(-hw, crown_y + 0.04, z_gallery_wall, hw, WALL_H, z_front, "wall_primary", mat_back="interior_plaster", ao=0.94, ao_back=0.78)
    # Gallery dark underside ceiling slab + transverse shadow ribs
    kb.add_box(-hw, crown_y - 0.02, z_gallery_wall, hw, crown_y + 0.04, z_pier_back, "concrete_slab", ao=0.42, ao_bot=0.38)
    for rx in (-2.38, -1.25, 0.0, 1.25, 2.38):
        kb.add_box(rx - 0.08, crown_y - 0.18, z_gallery_wall, rx + 0.08, crown_y - 0.02, z_pier_back, "stone_trim", ao=0.46, ao_bot=0.40)

    # Solid side closure walls enclosing the two-bay colonnade module watertightly
    kb.add_box(-hw, 0.10, z_gallery_wall, -hw + 0.16, crown_y + 0.04, z_pier_back, "plinth_stone", ao=0.56)
    kb.add_box(hw - 0.16, 0.10, z_gallery_wall, hw, crown_y + 0.04, z_pier_back, "plinth_stone", ao=0.56)

    # 3. Three heroic granite piers (left edge, center freestanding, right edge)
    pier_specs = [
        (-hw, -hw + 0.35),       # left half-pier (0.35 m)
        (-0.35, 0.35),           # central La Grenette pier (0.70 m wide)
        (hw - 0.35, hw),         # right half-pier (0.35 m)
    ]
    for px0, px1 in pier_specs:
        # Heavy molded granite plinth base
        kb.add_beveled_box(px0 - 0.03 if px0 > -hw else px0, 0.0, z_pier_back - 0.03,
                           px1 + 0.03 if px1 < hw else px1, 0.38, z_front + 0.075,
                           0.022, "plinth_stone", ao=0.94, ao_sides=0.78)
        # Main Valais granite shaft (articulated 2 courses for crisp ashlar scale)
        kb.add_box(px0, 0.38, z_pier_back, px1, 1.00, z_front + 0.025, "plinth_stone", ao=0.92, ao_sides=0.74)
        kb.add_box(px0, 1.00, z_pier_back, px1, spring_y - 0.14, z_front + 0.025, "stone_trim", ao=0.95, ao_sides=0.76)
        # Flared Tuscan impost capital
        cx0 = px0 - 0.045 if px0 > -hw else px0
        cx1 = px1 + 0.045 if px1 < hw else px1
        kb.add_box(px0, spring_y - 0.14, z_pier_back - 0.015, px1, spring_y - 0.06, z_front + 0.055, "stone_trim", ao=0.96)
        kb.add_beveled_box(cx0, spring_y - 0.06, z_pier_back - 0.04, cx1, spring_y + 0.04, z_front + 0.095,
                           0.020, "stone_trim", ao=0.98, ao_sides=0.80)

    # 4. Two broad semicircular granite archways with radial voussoirs & proud keystones
    n_arch = 8
    for bx in bay_centers:
        for i in range(n_arch):
            ang0 = math.pi * (1.0 - i / n_arch)
            ang1 = math.pi * (1.0 - (i + 1) / n_arch)
            ix0 = bx + arch_r * math.cos(ang0)
            iy0 = spring_y + arch_r * math.sin(ang0)
            ix1 = bx + arch_r * math.cos(ang1)
            iy1 = spring_y + arch_r * math.sin(ang1)
            # Spandrel masonry wedge between arch curve and top lintel line (crown_y + 0.04)
            sp_poly = [(ix0, iy0), (ix1, iy1), (ix1, crown_y + 0.04), (ix0, crown_y + 0.04)]
            kb.add_prism_extrude(sp_poly, z_pier_back, z_front, "wall_primary", ao=0.90, ao_sides=0.58)
            # Radial dressed granite/limestone voussoirs projecting proud on front face
            is_key = i in (n_arch // 2 - 1, n_arch // 2)
            v_thick = 0.24 if is_key else 0.18
            ox0 = bx + (arch_r + v_thick) * math.cos(ang0)
            oy0 = spring_y + (arch_r + v_thick) * math.sin(ang0)
            ox1 = bx + (arch_r + v_thick) * math.cos(ang1)
            oy1 = spring_y + (arch_r + v_thick) * math.sin(ang1)
            v_proj = 0.072 if is_key else 0.044
            kb.add_prism_extrude([(ix0, iy0), (ix1, iy1), (ox1, oy1), (ox0, oy0)],
                                 z_pier_back - 0.015, z_front + v_proj, "stone_trim", ao=0.97, ao_sides=0.76)

        # Recessed shopfront / portal inside deep shadowed gallery (at Z = -1.78)
        px0, px1 = bx - 0.84, bx + 0.84
        # Stone threshold + dark granite apron + slate stallriser panel
        kb.add_box(px0, 0.10, z_gallery_wall, bx + 0.16, 0.56, z_gallery_wall + 0.09, "shutter_primary", ao=0.54)
        kb.add_box(bx + 0.16, 0.10, z_gallery_wall, px1, 0.14, z_gallery_wall + 0.09, "plinth_stone", ao=0.54)
        # Divided timber window & door frame inside shadow
        add_divided_casement(kb, px0 + 0.03, 0.56, bx + 0.14, 2.28, z_glass=z_gallery_wall + 0.02,
                             cols=2, rows=2, outer_t=0.042, mullion_t=0.024, frame_depth=0.056)
        add_divided_casement(kb, bx + 0.18, 0.14, px1 - 0.03, 2.28, z_glass=z_gallery_wall + 0.02,
                             cols=1, rows=2, outer_t=0.044, mullion_t=0.024, frame_depth=0.056, lower_panel_h=0.40)
        kb.add_box(bx + 0.28, 0.96, z_gallery_wall + 0.076, bx + 0.315, 1.22, z_gallery_wall + 0.105, "metal_dark", ao=0.70)
        # Subtle stone lintel above inner portal
        kb.add_box(px0 - 0.06, 2.28, z_gallery_wall, px1 + 0.06, 2.40, z_gallery_wall + 0.09, "stone_trim", ao=0.58)

    # 5. Continuous molded pale limestone stringcourse belt at Y = 2.94..3.10 (matches ground_shop!)
    belt_prof = [(2.92, 0.0), (2.92, 0.052), (2.99, 0.092), (3.10, 0.092), (3.10, 0.0)]
    kb.add_profile_extrude_x(belt_prof, -hw, hw, "stone_trim", ao=0.97)

    return kb.finish()


def build_ground_arcade_colonnade_lod1(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    kb = KitBuilder("oldtown_heritage_ground_arcade_colonnade_lod1", mats)
    hw, z_back, z_gal, z_pier = WALL_W, -2.25, -1.80, -0.52
    kb.add_box(-hw, SKIRT_Y, z_back, hw, 0.0, 0.12, "plinth_stone", ao=0.82)
    kb.add_box(-hw, 0.0, z_gal, hw, 0.10, 0.0, "concrete_slab", ao=0.60)
    kb.add_box(-hw, 0.0, z_back, hw, WALL_H, z_gal, "wall_primary", mat_back="interior_plaster", ao=0.52)
    kb.add_box(-hw, 2.52, z_gal, hw, WALL_H, 0.0, "wall_primary", ao=0.92)
    kb.add_box(-hw, 0.10, z_gal, -hw + 0.16, 2.52, z_pier, "plinth_stone", ao=0.58)
    kb.add_box(hw - 0.16, 0.10, z_gal, hw, 2.52, z_pier, "plinth_stone", ao=0.58)
    for px0, px1 in ((-hw, -hw + 0.35), (-0.35, 0.35), (hw - 0.35, hw)):
        kb.add_box(px0, 0.0, z_pier, px1, 2.52, 0.04, "stone_trim", ao=0.92)
    for bx in (-1.25, 1.25):
        kb.add_glass_pane(bx - 0.78, 0.56, bx + 0.78, 2.24, z_front=z_gal + 0.03, thickness=0.018, ao=0.60)
    kb.add_box(-hw, 2.94, 0.0, hw, WALL_H, 0.068, "stone_trim", ao=0.96)
    return kb.finish()


# ---------------------------------------------------------------------------
# 4. oldtown_heritage_ground_rusticated_arch (LOD0 + LOD1) — NO AWNING!
# ---------------------------------------------------------------------------

def build_ground_rusticated_arch(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """Bush-hammered rusticated Valais stone ground story with crisp horizontal
    drafting courses, recessed arched window & keystone lintel (NO awning —
    matches Rue Saint-Theodule right-hand wall directly!)."""
    kb = KitBuilder("oldtown_heritage_ground_rusticated_arch", mats)
    hw = WALL_W * 0.5  # 1.25
    arch_hw = 0.62     # 1.24 m classic narrow Rue Saint-Theodule arched window bay
    sill_y = 0.52
    spring_y = 1.82
    crown_y = 2.44     # semicircular arch (rise 0.62 == arch_hw)
    z_recess = -0.30
    n_arch = 10

    # 1. Sub-sill masonry skirt (Y in [-1.20, 0.0]) + pale plinth water table
    kb.add_box(-hw, SKIRT_Y, WALL_BACK, hw, 0.0, 0.0, "plinth_stone", mat_back="interior_plaster", ao=0.84, ao_back=0.78)
    kb.add_beveled_box(-hw, 0.0, -0.01, hw, 0.36, 0.068, 0.018, "concrete_slab", ao=0.92, ao_sides=0.82)

    # 2. Structural backing body behind rusticated ashlar courses
    kb.add_box(-hw, 0.0, WALL_BACK, -arch_hw, WALL_H, 0.0, "plinth_stone", mat_back="interior_plaster", ao=0.72, ao_back=0.78)
    kb.add_box(arch_hw, 0.0, WALL_BACK, hw, WALL_H, 0.0, "plinth_stone", mat_back="interior_plaster", ao=0.72, ao_back=0.78)
    kb.add_box(-arch_hw, 0.0, WALL_BACK, arch_hw, sill_y, 0.0, "plinth_stone", mat_back="interior_plaster", ao=0.72, ao_back=0.78)
    kb.add_box(-arch_hw, crown_y, WALL_BACK, arch_hw, WALL_H, 0.0, "plinth_stone", mat_back="interior_plaster", ao=0.72, ao_back=0.78)
    # Recessed cavity backing block
    kb.add_box(-arch_hw, sill_y, WALL_BACK, arch_hw, crown_y, z_recess, "stone_trim", mat_back="interior_plaster", ao=0.46, ao_back=0.78, ao_sides=0.48)

    # Arch spandrel wedges closing corners around semicircular opening
    for i in range(n_arch):
        ang0 = math.pi * (1.0 - i / n_arch)
        ang1 = math.pi * (1.0 - (i + 1) / n_arch)
        x0, y0 = arch_hw * math.cos(ang0), spring_y + arch_hw * math.sin(ang0)
        x1, y1 = arch_hw * math.cos(ang1), spring_y + arch_hw * math.sin(ang1)
        sp_poly = [(x0, y0), (x1, y1), (x1, crown_y + 0.02), (x0, crown_y + 0.02)]
        kb.add_prism_extrude(sp_poly, z_recess, 0.0, "plinth_stone", ao=0.72, ao_sides=0.52)

    # 3. Bush-hammered horizontal rusticated stone courses (deep mortar groove channels!)
    # Use nearest edge dy = max(0, cy0 - spring_y) so zero course corner overlaps the circular voussoirs!
    course_h = 0.255
    groove = 0.024
    y_cursor = 0.38
    while y_cursor < 2.90:
        cy0 = y_cursor
        cy1 = min(2.92, y_cursor + course_h - groove)
        if cy1 - cy0 > 0.06:
            if cy1 <= sill_y - 0.09:
                kb.add_beveled_box(-hw, cy0, 0.0, hw, cy1, 0.056, 0.016, "plinth_stone", ao=0.92, ao_sides=0.68)
            elif cy0 < spring_y:
                kb.add_beveled_box(-hw, cy0, 0.0, -arch_hw - 0.14, cy1, 0.056, 0.016, "plinth_stone", ao=0.92, ao_sides=0.68)
                kb.add_beveled_box(arch_hw + 0.14, cy0, 0.0, hw, cy1, 0.056, 0.016, "plinth_stone", ao=0.92, ao_sides=0.68)
            elif cy0 < crown_y + 0.20:
                min_dy = max(0.0, cy0 - spring_y)
                r_out = arch_hw + 0.18
                cut_x = math.sqrt(max(0.0, r_out * r_out - min_dy * min_dy))
                if -hw + 0.08 < -cut_x:
                    kb.add_beveled_box(-hw, cy0, 0.0, -cut_x, cy1, 0.056, 0.016, "plinth_stone", ao=0.92, ao_sides=0.68)
                if cut_x < hw - 0.08:
                    kb.add_beveled_box(cut_x, cy0, 0.0, hw, cy1, 0.056, 0.016, "plinth_stone", ao=0.92, ao_sides=0.68)
            else:
                kb.add_beveled_box(-hw, cy0, 0.0, hw, cy1, 0.056, 0.016, "plinth_stone", ao=0.92, ao_sides=0.68)
        y_cursor += course_h

    # 4. Crisp pale chamfered limestone arched surround, jambs, sill & keystone
    kb.add_box(-arch_hw - 0.11, sill_y, 0.0, -arch_hw, spring_y, 0.044, "stone_trim", ao=0.96, ao_sides=0.80)
    kb.add_box(arch_hw, sill_y, 0.0, arch_hw + 0.11, spring_y, 0.044, "stone_trim", ao=0.96, ao_sides=0.80)
    sill_prof = [(sill_y - 0.095, 0.0), (sill_y - 0.095, 0.072), (sill_y - 0.055, 0.092), (sill_y, 0.080), (sill_y, 0.0)]
    kb.add_profile_extrude_x(sill_prof, -arch_hw - 0.13, arch_hw + 0.13, "stone_trim", ao=0.97)
    for i in range(n_arch):
        ang0 = math.pi * (1.0 - i / n_arch)
        ang1 = math.pi * (1.0 - (i + 1) / n_arch)
        is_key = i in (n_arch // 2 - 1, n_arch // 2)
        v_t = 0.21 if is_key else 0.15
        v_p = 0.086 if is_key else 0.058
        ix0, iy0 = arch_hw * math.cos(ang0), spring_y + arch_hw * math.sin(ang0)
        ix1, iy1 = arch_hw * math.cos(ang1), spring_y + arch_hw * math.sin(ang1)
        ox0, oy0 = (arch_hw + v_t) * math.cos(ang0), spring_y + (arch_hw + v_t) * math.sin(ang0)
        ox1, oy1 = (arch_hw + v_t) * math.cos(ang1), spring_y + (arch_hw + v_t) * math.sin(ang1)
        kb.add_prism_extrude([(ix0, iy0), (ix1, iy1), (ox1, oy1), (ox0, oy0)], 0.0, v_p, "stone_trim", ao=0.98, ao_sides=0.82)

    # 5. Deeply recessed window frame + normalized glass panes + subtle iron guard bar
    add_divided_casement(kb, -arch_hw + 0.02, sill_y + 0.02, arch_hw - 0.02, spring_y + 0.04,
                         z_glass=z_recess, cols=2, rows=2, outer_t=0.042, mullion_t=0.024, frame_depth=0.055)
    # Semicircular fanlight transom + glass behind arch
    kb.add_box(-arch_hw + 0.02, spring_y + 0.04, z_recess, arch_hw - 0.02, spring_y + 0.095, z_recess + 0.062, "frame_light", ao=0.72)
    kb.add_glass_pane(-0.42, spring_y + 0.095, -0.015, crown_y - 0.16, z_front=z_recess + 0.022, thickness=0.014, ao=0.58)
    kb.add_glass_pane(0.015, spring_y + 0.095, 0.42, crown_y - 0.16, z_front=z_recess + 0.022, thickness=0.014, ao=0.58)
    kb.add_box(-0.015, spring_y + 0.095, z_recess, 0.015, crown_y - 0.12, z_recess + 0.050, "frame_light", ao=0.68)
    # Minimal forged iron sill rail (authentic Rue Saint-Theodule detail, NO awning!)
    for ry in (sill_y + 0.16, sill_y + 0.32):
        kb.add_cylinder_bar((-arch_hw + 0.01, ry, -0.06), (arch_hw - 0.01, ry, -0.06), 0.009, 5, "metal_dark", ao=0.84)

    # 6. Continuous upper stringcourse belt separating rusticated ground floor from crepis above
    belt_prof = [(2.92, 0.0), (2.92, 0.056), (2.99, 0.084), (3.10, 0.084), (3.10, 0.0)]
    kb.add_profile_extrude_x(belt_prof, -hw, hw, "stone_trim", ao=0.97)

    return kb.finish()


def build_ground_rusticated_arch_lod1(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    kb = KitBuilder("oldtown_heritage_ground_rusticated_arch_lod1", mats)
    hw = WALL_W * 0.5
    kb.add_box(-hw, SKIRT_Y, WALL_BACK, hw, 0.0, 0.0, "plinth_stone", mat_back="interior_plaster", ao=0.82)
    kb.add_box(-hw, 0.0, WALL_BACK, hw, 0.36, 0.068, "concrete_slab", ao=0.90)
    kb.add_box(-hw, 0.36, WALL_BACK, hw, 2.92, 0.045, "plinth_stone", mat_back="interior_plaster", ao=0.90)
    kb.add_glass_pane(-0.58, 0.54, 0.58, 2.34, z_front=0.064, thickness=0.016, ao=0.60)
    kb.add_box(-0.74, 0.44, 0.045, 0.74, 0.54, 0.088, "stone_trim", ao=0.94)
    kb.add_box(-0.72, 2.34, 0.045, 0.72, 2.58, 0.086, "stone_trim", ao=0.96)
    kb.add_box(-hw, 2.92, WALL_BACK, hw, WALL_H, 0.084, "stone_trim", ao=0.96)
    return kb.finish()


# ---------------------------------------------------------------------------
# 5. oldtown_heritage_wall_juliette_balcony (LOD0 + LOD1)
# ---------------------------------------------------------------------------

def build_wall_juliette_balcony(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """Historic shuttered French window with carved stone corbel sill & ornate
    black wrought-iron Juliette scroll guardrail (compact +0.34 m projection)."""
    kb = KitBuilder("oldtown_heritage_wall_juliette_balcony", mats)
    ox0, oy0, ox1, oy1 = -0.54, 0.24, 0.54, 2.56
    z_glass = -0.22
    sill_hw = 0.74
    sill_z = 0.32

    add_wall_with_rect_opening(kb, WALL_W, WALL_H, WALL_BACK, ox0, oy0, ox1, oy1, z_reveal=z_glass)

    # Dressed limestone jambs + gentle segmental-arched head + proud keystone
    kb.add_box(ox0 - 0.10, oy0, 0.0, ox0, oy1, 0.028, "stone_trim", ao=0.96)
    kb.add_box(ox1, oy0, 0.0, ox1 + 0.10, oy1, 0.028, "stone_trim", ao=0.96)
    rise = 0.082
    lx0, lx1 = ox0 - 0.125, ox1 + 0.125
    hw_l = 0.5 * (lx1 - lx0)
    for i in range(3):
        t0, t1 = -1.0 + 2.0 * i / 3, -1.0 + 2.0 * (i + 1) / 3
        poly = [
            (hw_l * t0, oy1 - 0.01 + rise * (1.0 - t0 * t0) * 0.65),
            (hw_l * t1, oy1 - 0.01 + rise * (1.0 - t1 * t1) * 0.65),
            (hw_l * t1, oy1 + 0.125 + rise * (1.0 - t1 * t1)),
            (hw_l * t0, oy1 + 0.125 + rise * (1.0 - t0 * t0)),
        ]
        kb.add_prism_extrude(poly, 0.0, 0.056, "stone_trim", ao=0.97)
    kb.add_prism_extrude([(-0.068, oy1 + 0.03), (0.068, oy1 + 0.03), (0.098, oy1 + 0.25), (-0.098, oy1 + 0.25)],
                         0.0, 0.088, "stone_trim", ao=0.98)

    # Tall French window casement with lower wood kick panels & 6 normalized panes
    add_divided_casement(kb, ox0 + 0.01, oy0 + 0.01, ox1 - 0.01, oy1 - 0.01,
                         z_glass=z_glass, cols=2, rows=3, outer_t=0.040, mullion_t=0.024,
                         frame_depth=0.050, lower_panel_h=0.28)

    # Open hinged louvered Valais slate blue-grey shutters (subtle asymmetric splay)
    add_louvered_shutter(kb, ox0 - 0.024, oy0 + 0.02, oy1 - 0.01, z_hinge=0.034, width=0.50, side=-1, yaw_deg=8.0, num_louvers=5)
    add_louvered_shutter(kb, ox1 + 0.024, oy0 + 0.02, oy1 - 0.01, z_hinge=0.034, width=0.50, side=1, yaw_deg=15.0, num_louvers=5)

    # Carved stone corbel sill shelf + 2 scrolled/stepped corbel brackets (strictly inside Y>=0)
    sill_prof = [(0.14, 0.0), (0.14, sill_z - 0.05), (0.18, sill_z - 0.015), (0.24, sill_z), (0.24, 0.0)]
    kb.add_profile_extrude_x(sill_prof, -sill_hw, sill_hw, "stone_trim", ao=0.96)
    corbel_prof = [(0.00, 0.0), (0.00, 0.11), (0.045, 0.16), (0.075, 0.24), (0.14, sill_z - 0.05), (0.14, 0.0)]
    for cx in (-0.54, 0.54):
        kb.add_profile_extrude_x(corbel_prof, cx - 0.062, cx + 0.062, "stone_trim", ao=0.89)

    # Ornate wrought-iron Juliette scroll guardrail (height ~0.94 m, Y in [0.24, 1.18])
    rx = sill_hw - 0.042
    rz = sill_z - 0.036
    ry0, ry_mid, ry1 = 0.30, 0.99, 1.17
    for y_rail, rad in ((ry1, 0.015), (ry_mid, 0.010), (ry0, 0.010)):
        kb.add_box(-rx - 0.012, y_rail - rad, rz - rad, rx + 0.012, y_rail + rad, rz + rad, "metal_dark", ao=0.88)
        kb.add_box(-rx - rad, y_rail - rad, 0.0, -rx + rad, y_rail + rad, rz, "metal_dark", ao=0.86)
        kb.add_box(rx - rad, y_rail - rad, 0.0, rx + rad, y_rail + rad, rz, "metal_dark", ao=0.86)

    # Corner posts + small finial knobs
    for sx in (-1, 1):
        px = sx * rx
        kb.add_box(px - 0.014, oy0, rz - 0.014, px + 0.014, ry1 + 0.055, rz + 0.014, "metal_dark", ao=0.88)
        kb.add_box(px - 0.022, ry1 + 0.050, rz - 0.022, px + 0.022, ry1 + 0.088, rz + 0.022, "metal_dark", ao=0.92)

    # Slim intermediate balusters + delicate arched upper frieze scrollwork
    n_bal = 7
    bxs = [-rx + (2.0 * rx) * i / (n_bal - 1) for i in range(n_bal)]
    for bx in bxs[1:-1]:
        kb.add_box(bx - 0.007, oy0, rz - 0.007, bx + 0.007, ry1, rz + 0.007, "metal_dark", ao=0.86)
    for i in range(n_bal - 1):
        xa, xb = bxs[i], bxs[i + 1]
        xm = 0.5 * (xa + xb)
        kb.add_polyline_rod([
            (xa + 0.015, ry_mid + 0.015, rz),
            (xm, ry1 - 0.018, rz),
            (xb - 0.015, ry_mid + 0.015, rz),
        ], 0.007, 3, "metal_dark", ao=0.90)

    # Heroic symmetric S-scroll medallion filling center two bays (bxs[2]..bxs[4])
    cx_m, cy_m = 0.0, 0.5 * (ry0 + ry_mid)
    for sx in (-1, 1):
        s_pts = []
        for k in range(6):
            t = k / 5.0
            ang = math.pi * (0.15 + 1.70 * t)
            r_x = 0.14
            r_y = 0.24
            s_pts.append((cx_m + sx * (r_x * math.sin(ang) + 0.065), cy_m + r_y * math.cos(ang)))
        kb.add_polyline_rod([(p[0], p[1], rz) for p in s_pts], 0.010, 3, "metal_dark", ao=0.90)

    # Slim wrought-iron shutter-dog holdbacks flanking bottom corners
    for sx in (-1, 1):
        hx = sx * 0.96
        kb.add_box(hx - 0.014, oy0 + 0.06, 0.0, hx + 0.014, oy0 + 0.14, 0.052, "metal_dark", ao=0.88)

    return kb.finish()


def build_wall_juliette_balcony_lod1(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    kb = KitBuilder("oldtown_heritage_wall_juliette_balcony_lod1", mats)
    ox0, oy0, ox1, oy1 = -0.54, 0.24, 0.54, 2.56
    # Compact watertight LOD1 shell (stays cleanly under 130 tris!)
    kb.add_box(-WALL_W * 0.5, 0.0, WALL_BACK, WALL_W * 0.5, WALL_H, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.92)
    kb.add_glass_pane(ox0 + 0.02, oy0 + 0.28, ox1 - 0.02, oy1 - 0.02, z_front=0.018, thickness=0.016, ao=0.62)
    kb.add_box(ox0 - 0.52, oy0 + 0.02, 0.0, ox0 - 0.02, oy1 - 0.01, 0.048, "shutter_primary", ao=0.92)
    kb.add_box(ox1 + 0.02, oy0 + 0.02, 0.0, ox1 + 0.52, oy1 - 0.01, 0.048, "shutter_primary", ao=0.92)
    kb.add_box(-0.74, 0.14, 0.0, 0.74, 0.24, 0.32, "stone_trim", ao=0.95)
    kb.add_box(-0.66, 2.56, 0.0, 0.66, 2.74, 0.068, "stone_trim", ao=0.96)
    # Open 4-bar thin Juliette railing silhouette (still <= 130 tris!)
    kb.add_box(-0.70, 1.15, 0.27, 0.70, 1.19, 0.30, "metal_dark", ao=0.88)
    kb.add_box(-0.70, 0.26, 0.27, 0.70, 0.30, 0.30, "metal_dark", ao=0.86)
    kb.add_box(-0.70, 0.24, 0.27, -0.66, 1.19, 0.30, "metal_dark", ao=0.86)
    kb.add_box(0.66, 0.24, 0.27, 0.70, 1.19, 0.30, "metal_dark", ao=0.86)
    return kb.finish()


# ---------------------------------------------------------------------------
# 6. oldtown_heritage_eave_timber_bracket (LOD0 + LOD1)
# ---------------------------------------------------------------------------

def build_eave_timber_bracket(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """Deep overhanging Swiss roof eave (1.05 m projection!) supported by 3
    carved Valais timber knee-brackets, exposed rafter tails, slate roof skirt
    & half-round weathered zinc gutter (matches Valere walkway photo!)."""
    kb = KitBuilder("oldtown_heritage_eave_timber_bracket", mats)
    hw = WALL_W * 0.5  # 1.25

    # 1. Wall-top plaster frieze band + timber wall-plate beam
    kb.add_box(-hw, 0.0, WALL_BACK, hw, 0.92, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.86, ao_back=0.78)
    kb.add_box(-hw, 0.0, 0.0, hw, 0.14, 0.11, "metal_dark", ao=0.74)

    # 2. Three heroic carved Valais timber knee-brackets (consoles)
    for bx in (-0.96, 0.0, 0.96):
        bw = 0.068
        # Vertical wall-mounted post pad
        kb.add_box(bx - bw, 0.0, 0.0, bx + bw, 0.68, 0.11, "metal_dark", ao=0.72)
        # Projecting horizontal support strut with stepped Swiss chamfered nose
        top_prof = [
            (0.58, 0.0), (0.58, 0.88), (0.62, 0.95), (0.72, 0.95), (0.72, 0.0),
        ]
        kb.add_profile_extrude_x(top_prof, bx - bw, bx + bw, "metal_dark", ao=0.70)
        # Concave-notched diagonal carved knee-brace connecting post to strut (tucks cleanly into strut!)
        brace_prof = [
            (0.06, 0.08),
            (0.14, 0.24),
            (0.32, 0.44),
            (0.50, 0.64),
            (0.60, 0.78),
            (0.60, 0.56),
            (0.42, 0.36),
            (0.24, 0.18),
            (0.14, 0.08),
        ]
        kb.add_profile_extrude_x(brace_prof, bx - bw * 0.82, bx + bw * 0.82, "metal_dark", ao=0.66)

    # 3. Continuous deep sloped timber plank soffit deck + dark Valais fascia board
    soffit_prof = [
        (0.66, 0.0), (0.66, 1.00), (0.76, 1.00), (0.86, 0.0),
    ]
    kb.add_profile_extrude_x(soffit_prof, -hw, hw, "metal_dark", ao=0.64)
    # 5 exposed intermediate rafter tails visible along underside overhang
    for rx in (-1.20, -0.48, 0.48, 1.20):
        rafter_prof = [(0.59, 0.11), (0.59, 0.98), (0.67, 0.98), (0.67, 0.11)]
        kb.add_profile_extrude_x(rafter_prof, rx - 0.036, rx + 0.036, "metal_dark", ao=0.68)

    # 4. Sloped dark Valais slate roof skirt over timber overhang + zinc drip edge
    kb.add_profile_extrude_x([(0.72, 1.02), (0.76, 1.02), (0.92, 0.0), (0.86, 0.0)], -hw, hw, "plinth_stone", ao=0.92)
    kb.add_box(-hw, 0.72, 0.96, hw, 0.765, 1.04, "metal_galv", ao=0.96)

    # 5. Half-round weathered zinc gutter slung cleanly under drip edge + 4 iron straps
    add_half_round_gutter_x(kb, -hw, hw, cy=0.695, cz=1.055, r_out=0.068, r_in=0.054, segs=6)
    for hx in (-0.96, -0.32, 0.32, 0.96):
        kb.add_box(hx - 0.014, 0.61, 0.99, hx + 0.014, 0.75, 1.015, "metal_dark", ao=0.82)

    return kb.finish()


def build_eave_timber_bracket_lod1(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    kb = KitBuilder("oldtown_heritage_eave_timber_bracket_lod1", mats)
    hw = WALL_W * 0.5
    kb.add_box(-hw, 0.0, WALL_BACK, hw, 0.92, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.86)
    kb.add_profile_extrude_x([(0.66, 0.0), (0.66, 1.00), (0.76, 1.00), (0.86, 0.0)], -hw, hw, "metal_dark", ao=0.66)
    kb.add_profile_extrude_x([(0.72, 1.02), (0.76, 1.02), (0.92, 0.0), (0.86, 0.0)], -hw, hw, "plinth_stone", ao=0.90)
    for bx in (-0.96, 0.0, 0.96):
        kb.add_profile_extrude_x([(0.06, 0.0), (0.06, 0.14), (0.66, 0.88), (0.66, 0.0)], bx - 0.072, bx + 0.072, "metal_dark", ao=0.70)
    kb.add_box(-hw, 0.627, 0.99, hw, 0.705, 1.123, "metal_galv", ao=0.92)
    return kb.finish()


# ---------------------------------------------------------------------------
# Post-Export GLB Hardening (guarantee doubleSided: false in glTF JSON chunk)
# ---------------------------------------------------------------------------

def enforce_double_sided_false(glb_path: Path) -> None:
    data = glb_path.read_bytes()
    magic, version, total_len = struct.unpack_from("<III", data, 0)
    if magic != 0x46546C67:
        raise ValueError(f"Not a GLB file: {glb_path}")
    json_len, json_type = struct.unpack_from("<II", data, 12)
    if json_type != 0x4E4F534A:
        raise ValueError(f"First GLB chunk not JSON: {glb_path}")
    json_bytes = data[20:20 + json_len]
    bin_chunk = data[20 + json_len:]

    gltf = json.loads(json_bytes.decode("utf-8"))
    for mat in gltf.get("materials", []):
        mat["doubleSided"] = False

    new_json = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
    pad = (4 - (len(new_json) % 4)) % 4
    new_json += b" " * pad
    new_total = 12 + 8 + len(new_json) + len(bin_chunk)
    out = struct.pack("<III", magic, version, new_total)
    out += struct.pack("<II", len(new_json), json_type)
    out += new_json + bin_chunk
    glb_path.write_bytes(out)


def verify_object_manifold_and_uv(obj: bpy.types.Object) -> dict:
    bm = bmesh.new()
    bm.from_mesh(obj.data)
    bm.edges.ensure_lookup_table()
    bm.faces.ensure_lookup_table()
    open_edges = sum(1 for e in bm.edges if len(e.link_faces) == 1)
    non_manifold = sum(1 for e in bm.edges if len(e.link_faces) > 2 or len(e.link_faces) == 0)
    degen_tris = sum(1 for f in bm.faces if f.calc_area() < 1e-8)
    uv_layer = bm.loops.layers.uv.active
    col_layer = bm.loops.layers.color.get("COLOR_0")
    bad_uv = 0
    if uv_layer is not None:
        for f in bm.faces:
            for l in f.loops:
                u, v = l[uv_layer].uv
                if not (math.isfinite(u) and math.isfinite(v)):
                    bad_uv += 1
    else:
        bad_uv = -1
    has_color0 = col_layer is not None
    bm.free()
    return {
        "open_edges": open_edges,
        "non_manifold": non_manifold,
        "degen_tris": degen_tris,
        "bad_uv": bad_uv,
        "has_color0": has_color0,
    }


def clear_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)


def export_module(obj: bpy.types.Object, out_path: Path) -> dict:
    checks = verify_object_manifold_and_uv(obj)
    bpy.ops.object.select_all(action="DESELECT")
    obj.select_set(True)
    bpy.context.view_layer.objects.active = obj

    out_path.parent.mkdir(parents=True, exist_ok=True)
    bpy.ops.export_scene.gltf(
        filepath=str(out_path),
        export_format="GLB",
        use_selection=True,
        export_yup=True,
        export_apply=True,
        export_normals=True,
        export_texcoords=True,
        export_materials="EXPORT",
        export_attributes=True,
    )
    enforce_double_sided_false(out_path)

    mesh = obj.data
    mesh.calc_loop_triangles()
    tri_count = len(mesh.loop_triangles)
    xs = [v.co.x for v in mesh.vertices]
    ys = [v.co.z for v in mesh.vertices]
    zs = [-v.co.y for v in mesh.vertices]
    return {
        "name": obj.name,
        "glb": str(out_path),
        "bytes": out_path.stat().st_size,
        "triangles": tri_count,
        "budget": list(TRI_BUDGETS[obj.name]),
        "materials": [m.name for m in mesh.materials if m],
        "gltfBoundsMin": [round(min(xs), 4), round(min(ys), 4), round(min(zs), 4)],
        "gltfBoundsMax": [round(max(xs), 4), round(max(ys), 4), round(max(zs), 4)],
        "gltfExtent": [round(max(xs) - min(xs), 4), round(max(ys) - min(ys), 4), round(max(zs) - min(zs), 4)],
        **checks,
    }


# ---------------------------------------------------------------------------
# Studio Contact Sheet Renderer (LOD0 hero + LOD1 inset + crisp bitmap labels)
# ---------------------------------------------------------------------------

FONT_5X7: dict[str, list[str]] = {
    "A": ["01110", "10001", "10001", "11111", "10001", "10001", "10001"],
    "B": ["11110", "10001", "10001", "11110", "10001", "10001", "11110"],
    "C": ["01111", "10000", "10000", "10000", "10000", "10000", "01111"],
    "D": ["11110", "10001", "10001", "10001", "10001", "10001", "11110"],
    "E": ["11111", "10000", "10000", "11110", "10000", "10000", "11111"],
    "F": ["11111", "10000", "10000", "11110", "10000", "10000", "10000"],
    "G": ["01111", "10000", "10000", "10111", "10001", "10001", "01110"],
    "H": ["10001", "10001", "10001", "11111", "10001", "10001", "10001"],
    "I": ["11111", "00100", "00100", "00100", "00100", "00100", "11111"],
    "J": ["00111", "00010", "00010", "00010", "10010", "10010", "01100"],
    "K": ["10001", "10010", "10100", "11000", "10100", "10010", "10001"],
    "L": ["10000", "10000", "10000", "10000", "10000", "10000", "11111"],
    "M": ["10001", "11011", "10101", "10101", "10001", "10001", "10001"],
    "N": ["10001", "11001", "10101", "10011", "10001", "10001", "10001"],
    "O": ["01110", "10001", "10001", "10001", "10001", "10001", "01110"],
    "P": ["11110", "10001", "10001", "11110", "10000", "10000", "10000"],
    "Q": ["01110", "10001", "10001", "10001", "10101", "10010", "01101"],
    "R": ["11110", "10001", "10001", "11110", "10100", "10010", "10001"],
    "S": ["01111", "10000", "10000", "01110", "00001", "00001", "11110"],
    "T": ["11111", "00100", "00100", "00100", "00100", "00100", "00100"],
    "U": ["10001", "10001", "10001", "10001", "10001", "10001", "01110"],
    "V": ["10001", "10001", "10001", "10001", "10001", "01010", "00100"],
    "W": ["10001", "10001", "10001", "10101", "10101", "11011", "10001"],
    "X": ["10001", "10001", "01010", "00100", "01010", "10001", "10001"],
    "Y": ["10001", "10001", "01010", "00100", "00100", "00100", "00100"],
    "Z": ["11111", "00001", "00010", "00100", "01000", "10000", "11111"],
    "0": ["01110", "10001", "10011", "10101", "11001", "10001", "01110"],
    "1": ["00100", "01100", "00100", "00100", "00100", "00100", "01110"],
    "2": ["01110", "10001", "00001", "00110", "01000", "10000", "11111"],
    "3": ["11110", "00001", "00001", "01110", "00001", "00001", "11110"],
    "4": ["00010", "00110", "01010", "10010", "11111", "00010", "00010"],
    "5": ["11111", "10000", "11110", "00001", "00001", "10001", "01110"],
    "6": ["01110", "10000", "11110", "10001", "10001", "10001", "01110"],
    "7": ["11111", "00001", "00010", "00100", "01000", "01000", "01000"],
    "8": ["01110", "10001", "10001", "01110", "10001", "10001", "01110"],
    "9": ["01110", "10001", "10001", "01111", "00001", "00001", "01110"],
    "_": ["00000", "00000", "00000", "00000", "00000", "00000", "11111"],
    "-": ["00000", "00000", "00000", "11111", "00000", "00000", "00000"],
    ".": ["00000", "00000", "00000", "00000", "00000", "01100", "01100"],
    ":": ["00000", "01100", "01100", "00000", "01100", "01100", "00000"],
    "/": ["00001", "00010", "00010", "00100", "01000", "01000", "10000"],
    "(": ["00010", "00100", "01000", "01000", "01000", "00100", "00010"],
    ")": ["01000", "00100", "00010", "00010", "00010", "00100", "01000"],
    ",": ["00000", "00000", "00000", "00000", "00110", "00100", "01000"],
    "=": ["00000", "00000", "11111", "00000", "11111", "00000", "00000"],
    " ": ["00000", "00000", "00000", "00000", "00000", "00000", "00000"],
    "|": ["00100", "00100", "00100", "00100", "00100", "00100", "00100"],
    "+": ["00000", "00100", "00100", "11111", "00100", "00100", "00000"],
}


def draw_text_rgba(buf, w: int, h: int, text: str, x0: int, y0: int, scale: int, color: tuple[float, float, float, float]):
    """Draw crisp bitmap text with top-down pixel coordinates (y0=0 is top)."""
    cx = x0
    r, g, b, a = color
    for ch in text.upper():
        glyph = FONT_5X7.get(ch, FONT_5X7[" "])
        for ry, row in enumerate(glyph):
            for rx, bit in enumerate(row):
                if bit == "1":
                    for sy in range(scale):
                        py = y0 + ry * scale + sy
                        if 0 <= py < h:
                            by = h - 1 - py  # Blender image buffer row 0 is bottom
                            for sx in range(scale):
                                px = cx + rx * scale + sx
                                if 0 <= px < w:
                                    buf[by, px, 0] = r
                                    buf[by, px, 1] = g
                                    buf[by, px, 2] = b
                                    buf[by, px, 3] = a
        cx += 6 * scale


def render_single_piece(glb_path: Path, out_png: Path, res_x: int, res_y: int, cam_offset: tuple[float, float, float], has_ground_plane: bool):
    clear_scene()
    scene = bpy.context.scene
    scene.render.engine = "BLENDER_EEVEE"
    scene.render.resolution_x = res_x
    scene.render.resolution_y = res_y
    scene.render.image_settings.file_format = "PNG"
    scene.render.film_transparent = False
    scene.view_settings.view_transform = "AgX"

    world = bpy.data.worlds.new("Studio")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg:
        bg.inputs["Color"].default_value = (0.72, 0.78, 0.86, 1.0)
        bg.inputs["Strength"].default_value = 0.82

    sun = bpy.data.lights.new("Key", type="SUN")
    sun.energy = 4.4
    sun.color = (1.0, 0.94, 0.84)
    sun.angle = math.radians(1.8)
    sun_o = bpy.data.objects.new("Key", sun)
    scene.collection.objects.link(sun_o)
    sun_o.rotation_euler = (math.radians(52.0), math.radians(10.0), math.radians(-38.0))

    fill = bpy.data.lights.new("Fill", type="SUN")
    fill.energy = 1.15
    fill.color = (0.74, 0.84, 1.0)
    fill.angle = math.radians(22.0)
    fill_o = bpy.data.objects.new("Fill", fill)
    scene.collection.objects.link(fill_o)
    fill_o.rotation_euler = (math.radians(64.0), 0.0, math.radians(142.0))

    bpy.ops.import_scene.gltf(filepath=str(glb_path))
    objs = [o for o in bpy.context.selected_objects if o.type == "MESH"]
    xs, ys, zs = [], [], []
    for o in objs:
        for corner in o.bound_box:
            wc = o.matrix_world @ Vector(corner)
            xs.append(wc.x)
            ys.append(wc.y)
            zs.append(wc.z)
    bmin = Vector((min(xs), min(ys), min(zs)))
    bmax = Vector((max(xs), max(ys), max(zs)))
    # Frame visible above-ground / above-datum portion cleanly when piece has skirt
    z_vis_min = 0.0 if has_ground_plane else bmin.z
    center = Vector(((bmin.x + bmax.x) * 0.5, (bmin.y + bmax.y) * 0.5, (z_vis_min + bmax.z) * 0.5))
    ext = Vector((bmax.x - bmin.x, bmax.y - bmin.y, bmax.z - z_vis_min))
    radius = max(ext.x, ext.y, ext.z)

    if has_ground_plane:
        bpy.ops.mesh.primitive_plane_add(size=18.0, location=(center.x, center.y, -0.01))
        gp = bpy.context.active_object
        gmat = bpy.data.materials.new("CobbleGround")
        gmat.use_nodes = True
        bsdf = next(n for n in gmat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
        bsdf.inputs["Base Color"].default_value = (0.24, 0.22, 0.20, 1.0)
        bsdf.inputs["Roughness"].default_value = 0.90
        gp.data.materials.append(gmat)

    cam_d = bpy.data.cameras.new("Cam")
    cam_d.lens = 42.0
    cam_d.clip_start = 0.05
    cam_d.clip_end = 200.0
    cam_o = bpy.data.objects.new("Cam", cam_d)
    scene.collection.objects.link(cam_o)
    scene.camera = cam_o

    off = Vector(cam_offset).normalized()
    dist = radius * 2.38
    cam_o.location = center + off * dist
    cam_o.rotation_euler = (center - cam_o.location).to_track_quat("-Z", "Y").to_euler()

    scene.render.filepath = str(out_png)
    bpy.ops.render.render(write_still=True)


def build_contact_sheet(piece_entries: list[dict], sheet_path: Path, tmp_dir: Path):
    import numpy as np

    tmp_dir.mkdir(parents=True, exist_ok=True)
    cell_w, cell_h = 640, 440
    lod1_w, lod1_h = 180, 130
    cols, rows = 3, 2
    header_h = 56
    sheet_w, sheet_h = cols * cell_w, header_h + rows * cell_h
    canvas = np.zeros((sheet_h, sheet_w, 4), dtype=np.float32)
    canvas[:, :, 0] = 0.09
    canvas[:, :, 1] = 0.10
    canvas[:, :, 2] = 0.12
    canvas[:, :, 3] = 1.0

    # Header bar
    draw_text_rgba(canvas, sheet_w, sheet_h,
                   "SION OLD TOWN EXPANSION KIT  |  LOD0 HERO + LOD1 INSET  |  WATERTIGHT 2-MANIFOLD  DOUBLESIDED=FALSE",
                   24, 18, 2, (0.94, 0.91, 0.84, 1.0))

    cam_views = {
        "oldtown_heritage_roof_dormer_lucarne":     ((0.62, -0.95, 0.42), False),
        "oldtown_heritage_roof_chimney_valais":     ((0.68, -0.92, 0.36), False),
        "oldtown_heritage_ground_arcade_colonnade": ((0.44, -0.96, 0.24), True),
        "oldtown_heritage_ground_rusticated_arch":  ((0.46, -0.98, 0.22), True),
        "oldtown_heritage_wall_juliette_balcony":   ((0.48, -0.95, 0.22), False),
        "oldtown_heritage_eave_timber_bracket":     ((0.64, -0.92, -0.34), False),
    }

    for idx, entry in enumerate(piece_entries):
        name = entry["name"]
        lod0_glb = Path(entry["lod0"]["glb"])
        lod1_glb = Path(entry["lod1"]["glb"])
        cam_off, has_ground = cam_views[name]

        p0 = tmp_dir / f"{name}_lod0.png"
        p1 = tmp_dir / f"{name}_lod1.png"
        render_single_piece(lod0_glb, p0, cell_w - 8, cell_h - 68, cam_off, has_ground)
        render_single_piece(lod1_glb, p1, lod1_w, lod1_h, cam_off, has_ground)

        img0 = bpy.data.images.load(str(p0))
        arr0 = np.array(img0.pixels[:], dtype=np.float32).reshape((img0.size[1], img0.size[0], 4))
        bpy.data.images.remove(img0)

        img1 = bpy.data.images.load(str(p1))
        arr1 = np.array(img1.pixels[:], dtype=np.float32).reshape((img1.size[1], img1.size[0], 4))
        bpy.data.images.remove(img1)

        col = idx % cols
        row = idx // cols
        x0 = col * cell_w + 4
        y_top = header_h + row * cell_h + 4
        ih, iw = arr0.shape[0], arr0.shape[1]
        by0 = sheet_h - (y_top + ih)
        canvas[by0:by0 + ih, x0:x0 + iw, :] = arr0

        # Place LOD1 inset at top-right of panel with subtle crisp border + dark label pill
        ix0 = x0 + iw - lod1_w - 10
        iy_top = y_top + 10
        biy0 = sheet_h - (iy_top + lod1_h)
        canvas[biy0 - 2:biy0 + lod1_h + 2, ix0 - 2:ix0 + lod1_w + 2, :3] = (0.92, 0.78, 0.38)
        canvas[biy0:biy0 + lod1_h, ix0:ix0 + lod1_w, :] = arr1
        lbl_y0 = iy_top + 4
        lbl_by0 = sheet_h - (lbl_y0 + 20)
        canvas[lbl_by0:lbl_by0 + 20, ix0 + 4:ix0 + 58, :3] = (0.08, 0.09, 0.11)
        draw_text_rgba(canvas, sheet_w, sheet_h, "LOD1", ix0 + 8, iy_top + 7, 2, (0.98, 0.86, 0.44, 1.0))

        # Crisp dark label bar at bottom of panel
        bar_top = y_top + ih
        bar_by0 = sheet_h - (bar_top + 60)
        canvas[bar_by0:bar_by0 + 60, x0:x0 + iw, :3] = (0.13, 0.14, 0.17)
        short = name.replace("oldtown_heritage_", "")
        l0_t = entry["lod0"]["triangles"]
        l1_t = entry["lod1"]["triangles"]
        ext = entry["lod0"]["gltfExtent"]
        kb_tot = (entry["lod0"]["bytes"] + entry["lod1"]["bytes"]) / 1024.0
        draw_text_rgba(canvas, sheet_w, sheet_h, short, x0 + 10, bar_top + 10, 2, (0.97, 0.94, 0.86, 1.0))
        metrics = f"LOD0:{l0_t}T  LOD1:{l1_t}T  {ext[0]:.1f}X{ext[1]:.1f}X{ext[2]:.1f}M  {kb_tot:.0f}KB"
        draw_text_rgba(canvas, sheet_w, sheet_h, metrics, x0 + 10, bar_top + 34, 1, (0.74, 0.82, 0.88, 1.0))

    sheet_path.parent.mkdir(parents=True, exist_ok=True)
    out_img = bpy.data.images.new("ContactSheet", width=sheet_w, height=sheet_h, alpha=True)
    out_img.colorspace_settings.name = "Non-Color"
    out_img.pixels[:] = canvas.ravel().tolist()
    out_img.filepath_raw = str(sheet_path)
    out_img.file_format = "PNG"
    out_img.save()
    bpy.data.images.remove(out_img)
    print(f"[SHEET] {sheet_path} ({sheet_w}x{sheet_h})", flush=True)


# ---------------------------------------------------------------------------
# Entry Point
# ---------------------------------------------------------------------------

def build_all(out_dir: Path) -> tuple[list[dict], list[dict]]:
    pairs: list[tuple[str, Callable, Callable]] = [
        ("oldtown_heritage_roof_dormer_lucarne",     build_dormer_lucarne,            build_dormer_lucarne_lod1),
        ("oldtown_heritage_roof_chimney_valais",     build_chimney_valais,            build_chimney_valais_lod1),
        ("oldtown_heritage_ground_arcade_colonnade", build_ground_arcade_colonnade,   build_ground_arcade_colonnade_lod1),
        ("oldtown_heritage_ground_rusticated_arch",  build_ground_rusticated_arch,    build_ground_rusticated_arch_lod1),
        ("oldtown_heritage_wall_juliette_balcony",   build_wall_juliette_balcony,     build_wall_juliette_balcony_lod1),
        ("oldtown_heritage_eave_timber_bracket",     build_eave_timber_bracket,       build_eave_timber_bracket_lod1),
    ]
    all_stats: list[dict] = []
    entries: list[dict] = []
    for base_name, fn0, fn1 in pairs:
        clear_scene()
        mats = ensure_materials()
        obj0 = fn0(mats)
        info0 = export_module(obj0, out_dir / f"{base_name}.glb")
        all_stats.append(info0)

        clear_scene()
        mats = ensure_materials()
        obj1 = fn1(mats)
        info1 = export_module(obj1, out_dir / f"{base_name}_lod1.glb")
        all_stats.append(info1)

        entries.append({"name": base_name, "lod0": info0, "lod1": info1})
        for info in (info0, info1):
            lo, hi = info["budget"]
            flag = "OK" if lo <= info["triangles"] <= hi else "BUDGET_WARN"
            print(
                f"[BUILD] {info['name']:48s} tris={info['triangles']:4d} ({lo}-{hi} {flag}) "
                f"open={info['open_edges']} nm={info['non_manifold']} degen={info['degen_tris']} "
                f"col0={info['has_color0']} bytes={info['bytes']:6d} ext={info['gltfExtent']}",
                flush=True,
            )
    return all_stats, entries


def parse_args() -> argparse.Namespace:
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    parser = argparse.ArgumentParser(description="Build Sion Old Town Expansion Kit (6 pieces x LOD0/LOD1)")
    parser.add_argument("--out-dir", default="assets/kits/sion/oldtown_expansion")
    parser.add_argument("--sheet-path", default="")
    parser.add_argument("--manifest", default="")
    return parser.parse_args(argv)


def main():
    args = parse_args()
    out_dir = Path(args.out_dir).resolve()
    all_stats, entries = build_all(out_dir)
    total_bytes = sum(s["bytes"] for s in all_stats)
    print(f"[SUMMARY] {len(all_stats)} GLBs, total={total_bytes} bytes ({total_bytes / (1024*1024):.3f} MiB)", flush=True)
    if args.manifest:
        mpath = Path(args.manifest).resolve()
        mpath.parent.mkdir(parents=True, exist_ok=True)
        mpath.write_text(json.dumps(all_stats, indent=2), encoding="utf-8")
    if args.sheet_path:
        sheet_path = Path(args.sheet_path).resolve()
        tmp_dir = sheet_path.parent / "_tmp_oldtown_expansion"
        build_contact_sheet(entries, sheet_path, tmp_dir)


if __name__ == "__main__":
    main()
