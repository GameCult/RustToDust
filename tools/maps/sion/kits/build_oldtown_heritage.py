"""Reproducible Blender Python generator for Sion Kit 1: oldtown_heritage.

Authors the 8 modular glTF 2.0 (.glb) facade kits for Sion Old Town
(Rue du Grand-Pont & Place de la Planta), including the awning-less
ground-floor arched shopfront variant for mid-width streets, with strict closed
2-manifold geometry, exact metric seams, semantic material slots, metric UVs
(1 UV = 1 m, zero mirroring), normalized [0, 1] x [0, 1] UVs per individual
window_glass pane, and crevice AO in COLOR_0.

Usage:
  blender --background --factory-startup --python tools/maps/sion/kits/build_oldtown_heritage.py -- \
      --out-dir assets/kits/sion/oldtown_heritage \
      --preview-dir <preview_output_dir>
"""
from __future__ import annotations

import argparse
import json
import math
import os
import sys
from pathlib import Path
from typing import Sequence

import bmesh
import bpy
from mathutils import Matrix, Vector

# ---------------------------------------------------------------------------
# Coordinate Convention
# ---------------------------------------------------------------------------
# All geometry functions work in target glTF/Godot right-handed space:
#   +X = right along facade ([-W/2, +W/2])
#   +Y = up ([0.0, H], ground skirt down to -1.20)
#   +Z = outward street normal (Z = 0.0 outer wall plane, Z = -0.45 back face)
# Before adding to Blender bmesh, points are rotated by +90 deg about X:
#   gltf(x, y, z) -> blender(x, -z, y)
# When Blender exports glTF with export_yup=True (blender(X, Y, Z) -> gltf(X, Z, -Y)),
# the exported asset lands back at exact gltf(x, y, z).

WALL_W = 2.50
WALL_H = 3.10
WALL_BACK = -0.45
SKIRT_Y = -1.20
CORNER_W = 0.50
CORNICE_H = 0.75

# Exact 11 semantic material slots from sion-brokkr-kits-map.md Section 2.3.
# Preview colors tuned directly against georeferenced Rue du Grand-Pont &
# Place de la Planta photography (rosy-ochre plaster, lighter pale limestone
# surrounds, dusty slate blue-grey shutters, crisp cream casements).
SEMANTIC_MATERIALS: dict[str, tuple[tuple[float, float, float, float], float, float]] = {
    "wall_primary":     ((0.58, 0.44, 0.35, 1.0), 0.00, 0.88),  # Valais rosy-ochre plaster (Hotel de Ville)
    "shutter_primary":  ((0.23, 0.29, 0.34, 1.0), 0.02, 0.64),  # dusty Valais slate blue-grey shutters
    "awning_primary":   ((0.28, 0.065, 0.06, 1.0), 0.00, 0.88), # muted heritage burgundy canvas
    "stone_trim":       ((0.68, 0.65, 0.59, 1.0), 0.02, 0.82),  # pale dressed limestone surrounds/belts
    "plinth_stone":     ((0.22, 0.21, 0.20, 1.0), 0.02, 0.90),  # warm grey Valais granite/ashlar base
    "concrete_slab":    ((0.36, 0.35, 0.33, 1.0), 0.04, 0.86),  # honed stone/concrete balcony deck
    "window_glass":     ((0.025, 0.042, 0.065, 1.0), 0.16, 0.06),  # dark reflective architectural glass
    "frame_light":      ((0.80, 0.78, 0.74, 1.0), 0.00, 0.62),  # crisp Swiss off-white painted wood
    "metal_dark":       ((0.062, 0.054, 0.048, 1.0), 0.70, 0.48),  # forged dark iron / weathered eave timber
    "metal_galv":       ((0.38, 0.41, 0.45, 1.0), 0.82, 0.38),  # weathered zinc gutter & flashing
    "interior_plaster": ((0.54, 0.50, 0.44, 1.0), 0.00, 0.92),  # interior wall face at Z=-0.45
}

TRI_BUDGETS: dict[str, tuple[int, int]] = {
    "oldtown_heritage_ground_shop":           (450, 750),
    "oldtown_heritage_ground_arch_no_awning": (450, 750),
    "oldtown_heritage_wall_window_a":         (350, 600),
    "oldtown_heritage_wall_window_b":         (350, 600),
    "oldtown_heritage_wall_balcony":          (550, 850),
    "oldtown_heritage_wall_solid":            (80, 180),
    "oldtown_heritage_corner_pilaster":       (120, 260),
    "oldtown_heritage_cornice_eave":          (140, 300),
}


def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def v_g2b(v: Sequence[float]) -> Vector:
    return Vector((float(v[0]), -float(v[2]), float(v[1])))


def ensure_materials() -> dict[str, bpy.types.Material]:
    mats: dict[str, bpy.types.Material] = {}
    for name, (rgba, metallic, roughness) in SEMANTIC_MATERIALS.items():
        mat = bpy.data.materials.get(name)
        if mat is None:
            mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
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
            bsdf.inputs["Specular IOR Level"].default_value = 0.85
        mat.use_backface_culling = True
        mats[name] = mat
    return mats


# ---------------------------------------------------------------------------
# Right-Handed Closed 2-Manifold Mesh Builder
# ---------------------------------------------------------------------------

class KitBuilder:
    """Accumulates closed 2-manifold solids in glTF space with guaranteed outward
    winding, positive right-handed metric UVs, normalized glass pane UVs, and
    per-corner crevice AO in COLOR_0 (R=1, G=1, B=ao)."""

    def __init__(self, name: str, mats: dict[str, bpy.types.Material]):
        self.name = name
        self.mats = mats
        self.mat_order: list[str] = []
        self.mat_map: dict[str, int] = {}
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        self.col_layer = self.bm.loops.layers.color.new("Col")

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
        """Return (T, B) in glTF space such that T x B == +n_gltf."""
        n = n_gltf.normalized()
        ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
        if az >= ax and az >= ay:
            # Front (+Z) or back (-Z): up is +Y
            ref = Vector((0.0, 1.0, 0.0))
            t = ref.cross(n).normalized()
            b = n.cross(t).normalized()
        elif ax >= ay:
            # Side (+X or -X): up is +Y
            ref = Vector((0.0, 1.0, 0.0))
            t = ref.cross(n).normalized()
            b = n.cross(t).normalized()
        else:
            # Top (+Y) or bottom (-Y): align U with +X
            t = Vector((1.0, 0.0, 0.0)) if n.y >= 0 else Vector((-1.0, 0.0, 0.0))
            b = n.cross(t).normalized()
        return t, b

    def _apply_metric_uv(self, face: bmesh.types.BMFace, pts_gltf: list[Vector], ao: float | list[float], mat_name: str):
        # Compute glTF normal from first triangle (or Newell's method)
        n_g = Vector((0.0, 0.0, 0.0))
        m = len(pts_gltf)
        for i in range(m):
            p0 = pts_gltf[i]
            p1 = pts_gltf[(i + 1) % m]
            n_g.x += (p0.y - p1.y) * (p0.z + p1.z)
            n_g.y += (p0.z - p1.z) * (p0.x + p1.x)
            n_g.z += (p0.x - p1.x) * (p0.y + p1.y)
        if n_g.length_squared < 1e-18:
            n_g = Vector((0.0, 0.0, 1.0))
        else:
            n_g.normalize()
        t, b = self._tangent_frame(n_g)
        face.material_index = self.mat_idx(mat_name)
        face.smooth = False
        for i, loop in enumerate(face.loops):
            p = pts_gltf[i]
            loop[self.uv_layer].uv = (p.dot(t), p.dot(b))
            av = ao[i] if isinstance(ao, list) else ao
            loop[self.col_layer] = (1.0, 1.0, max(0.0, min(1.0, float(av))), 1.0)

    def _apply_explicit_uv(self, face: bmesh.types.BMFace, uvs: list[tuple[float, float]], ao: float | list[float], mat_name: str):
        face.material_index = self.mat_idx(mat_name)
        face.smooth = False
        for i, loop in enumerate(face.loops):
            loop[self.uv_layer].uv = uvs[i]
            av = ao[i] if isinstance(ao, list) else ao
            loop[self.col_layer] = (1.0, 1.0, max(0.0, min(1.0, float(av))), 1.0)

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
        face_ao: list[float] | float = 1.0,
        face_uvs: list[list[tuple[float, float]] | None] | None = None,
        smooth_faces: set[int] | None = None,
    ) -> list[bmesh.types.BMFace]:
        """Add a closed watertight shell with automatic outward volume check."""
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
        ao: float = 0.95,
        ao_back: float | None = None,
        ao_sides: float | None = None,
        xform: Matrix | None = None,
    ) -> list[bmesh.types.BMFace]:
        """Add an axis-aligned closed box in glTF space (optionally transformed)."""
        if x1 <= x0 + 1e-6 or y1 <= y0 + 1e-6 or z1 <= z0 + 1e-6:
            return []
        verts = [
            Vector((x0, y0, z0)),  # 0
            Vector((x1, y0, z0)),  # 1
            Vector((x1, y1, z0)),  # 2
            Vector((x0, y1, z0)),  # 3
            Vector((x0, y0, z1)),  # 4
            Vector((x1, y0, z1)),  # 5
            Vector((x1, y1, z1)),  # 6
            Vector((x0, y1, z1)),  # 7
        ]
        if xform is not None:
            verts = [xform @ v for v in verts]
        # Outward CCW faces in right-handed glTF space:
        faces = [
            (4, 5, 6, 7),  # +Z front
            (1, 0, 3, 2),  # -Z back
            (5, 1, 2, 6),  # +X right
            (0, 4, 7, 3),  # -X left
            (7, 6, 2, 3),  # +Y top
            (0, 1, 5, 4),  # -Y bottom
        ]
        mats = [
            mat_front or mat,
            mat_back or mat,
            mat, mat, mat, mat,
        ]
        sa = ao if ao_sides is None else ao_sides
        ba = ao if ao_back is None else ao_back
        aos = [ao, ba, sa, sa, ao, sa]
        return self.add_closed_polyhedron(verts, faces, mats, aos)

    def add_prism_extrude(
        self,
        poly_xy: list[tuple[float, float]],
        z0: float,
        z1: float,
        mat: str,
        mat_front: str | None = None,
        mat_back: str | None = None,
        ao: float = 0.95,
        ao_sides: float | None = None,
        xform: Matrix | None = None,
    ) -> list[bmesh.types.BMFace]:
        """Extrude a convex/simple CCW 2D polygon in XY from z0 to z1 as a closed solid."""
        n = len(poly_xy)
        area = sum(
            poly_xy[i][0] * poly_xy[(i + 1) % n][1] - poly_xy[(i + 1) % n][0] * poly_xy[i][1]
            for i in range(n)
        )
        pts = list(poly_xy) if area >= 0 else list(reversed(poly_xy))
        verts = [Vector((x, y, z0)) for x, y in pts] + [Vector((x, y, z1)) for x, y in pts]
        if xform is not None:
            verts = [xform @ v for v in verts]
        faces: list[tuple[int, ...]] = []
        mats: list[str] = []
        aos: list[float] = []
        sa = ao if ao_sides is None else ao_sides
        # Front cap (+Z)
        faces.append(tuple(range(n, 2 * n)))
        mats.append(mat_front or mat)
        aos.append(ao)
        # Back cap (-Z)
        faces.append(tuple(reversed(range(n))))
        mats.append(mat_back or mat)
        aos.append(ao)
        # Side quads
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
        ao: float = 0.95,
        ao_map: dict[int, float] | None = None,
        smooth_side_idxs: set[int] | None = None,
    ) -> list[bmesh.types.BMFace]:
        """Extrude a closed 2D profile in (y, z) along X from x0 to x1."""
        n = len(profile_yz)
        # Positive normal along +X: y x z = +x, so CCW in (y, z) means area > 0
        area = sum(
            profile_yz[i][0] * profile_yz[(i + 1) % n][1] - profile_yz[(i + 1) % n][0] * profile_yz[i][1]
            for i in range(n)
        )
        pts = list(profile_yz) if area >= 0 else list(reversed(profile_yz))
        verts = [Vector((x0, y, z)) for y, z in pts] + [Vector((x1, y, z)) for y, z in pts]
        faces: list[tuple[int, ...]] = []
        mats: list[str] = []
        aos: list[float] = []
        smooth: set[int] = set()
        # +X cap
        faces.append(tuple(range(n, 2 * n)))
        mats.append(mat)
        aos.append(ao)
        # -X cap
        faces.append(tuple(reversed(range(n))))
        mats.append(mat)
        aos.append(ao)
        for i in range(n):
            j = (i + 1) % n
            fi = len(faces)
            faces.append((i, j, n + j, n + i))
            mats.append(mat_back if (mat_back and back_face_idx == i) else mat)
            aos.append(ao_map.get(i, ao) if ao_map else ao)
            if smooth_side_idxs and i in smooth_side_idxs:
                smooth.add(fi)
        return self.add_closed_polyhedron(verts, faces, mats, aos, smooth_faces=smooth or None)

    def add_beveled_box(
        self,
        x0: float, y0: float, z0: float,
        x1: float, y1: float, z1: float,
        bevel_front: float,
        mat: str,
        mat_back: str | None = None,
        ao: float = 0.96,
        ao_sides: float = 0.85,
    ) -> list[bmesh.types.BMFace]:
        """Closed box whose +Z front face is inset by bevel_front on X and Y (chamfered stone block)."""
        b = min(bevel_front, (x1 - x0) * 0.35, (y1 - y0) * 0.35, (z1 - z0) * 0.65)
        zm = z1 - b
        verts = [
            Vector((x0, y0, z0)),            # 0
            Vector((x1, y0, z0)),            # 1
            Vector((x1, y1, z0)),            # 2
            Vector((x0, y1, z0)),            # 3
            Vector((x0, y0, zm)),            # 4
            Vector((x1, y0, zm)),            # 5
            Vector((x1, y1, zm)),            # 6
            Vector((x0, y1, zm)),            # 7
            Vector((x0 + b, y0 + b, z1)),    # 8
            Vector((x1 - b, y0 + b, z1)),    # 9
            Vector((x1 - b, y1 - b, z1)),    # 10
            Vector((x0 + b, y1 - b, z1)),    # 11
        ]
        faces = [
            (1, 0, 3, 2),      # -Z back
            (5, 1, 2, 6),      # +X
            (0, 4, 7, 3),      # -X
            (7, 6, 2, 3),      # +Y
            (0, 1, 5, 4),      # -Y
            (8, 9, 10, 11),    # +Z proud face
            (4, 5, 9, 8),      # bottom chamfer
            (5, 6, 10, 9),     # right chamfer
            (6, 7, 11, 10),    # top chamfer
            (7, 4, 8, 11),     # left chamfer
        ]
        mats = [mat_back or mat] + [mat] * 9
        aos = [ao_sides] * 5 + [ao] + [ao_sides * 1.05] * 4
        return self.add_closed_polyhedron(verts, faces, mats, aos)

    def add_glass_pane(
        self,
        x0: float, y0: float, x1: float, y1: float,
        z_front: float,
        thickness: float = 0.018,
        ao: float = 0.62,
    ) -> list[bmesh.types.BMFace]:
        """Add a thin closed glass pane whose +Z front face has exact normalized [0,1]x[0,1] UV
        (U=0..1 left-to-right, V=0..1 bottom-to-top)."""
        z0 = z_front - thickness
        z1 = z_front
        verts = [
            Vector((x0, y0, z0)),  # 0
            Vector((x1, y0, z0)),  # 1
            Vector((x1, y1, z0)),  # 2
            Vector((x0, y1, z0)),  # 3
            Vector((x0, y0, z1)),  # 4 BL
            Vector((x1, y0, z1)),  # 5 BR
            Vector((x1, y1, z1)),  # 6 TR
            Vector((x0, y1, z1)),  # 7 TL
        ]
        faces = [
            (4, 5, 6, 7),  # +Z front glass (normalized [0,1]x[0,1])
            (1, 0, 3, 2),  # -Z back
            (5, 1, 2, 6),  # +X
            (0, 4, 7, 3),  # -X
            (7, 6, 2, 3),  # +Y
            (0, 1, 5, 4),  # -Y
        ]
        uvs: list[list[tuple[float, float]] | None] = [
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
        flip_z: bool = False,
        ao: float = 0.90,
        xform: Matrix | None = None,
    ) -> list[bmesh.types.BMFace]:
        """Closed 8-triangle triangular wedge prism louver slat (crisp angled profile,
        33% cheaper than a 12-tri box)."""
        hz = -proj if flip_z else proj
        y_bot = y_center - slat_h * 0.5
        y_top = y_center + slat_h * 0.5
        # Triangle cross-section in (y, z): flat back at z_base, angled lip projecting down/out
        verts = [
            Vector((x0, y_bot, z_base)),
            Vector((x0, y_top, z_base)),
            Vector((x0, y_bot + slat_h * 0.16, z_base + hz)),
            Vector((x1, y_bot, z_base)),
            Vector((x1, y_top, z_base)),
            Vector((x1, y_bot + slat_h * 0.16, z_base + hz)),
        ]
        if xform is not None:
            verts = [xform @ v for v in verts]
        faces = [
            (0, 2, 1),        # -X cap
            (3, 4, 5),        # +X cap
            (0, 1, 4, 3),     # back flat
            (1, 2, 5, 4),     # angled sun-catching top louver face
            (2, 0, 3, 5),     # underside shadow face
        ]
        aos = [ao * 0.85, ao * 0.85, ao * 0.78, ao * 1.02, ao * 0.65]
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
    ) -> list[bmesh.types.BMFace]:
        """Add a closed rod/bar between p0 and p1 in glTF space."""
        a = Vector((float(p0[0]), float(p0[1]), float(p0[2])))
        b = Vector((float(p1[0]), float(p1[1]), float(p1[2])))
        axis = b - a
        length = axis.length
        if length < 1e-6:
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

    def finish(self) -> bpy.types.Object:
        # Triangulate safely with EAR_CLIP so concave profile end-caps never fold ears
        bmesh.ops.triangulate(self.bm, faces=self.bm.faces[:], quad_method="SHORT_EDGE", ngon_method="EAR_CLIP")
        glass_idx = self.mat_map.get("window_glass")
        for f in self.bm.faces:
            if len(f.loops) != 3:
                continue
            if glass_idx is not None and f.material_index == glass_idx:
                continue
            # Guarantee exact right-handed metric UV on every triangulated opaque face
            # Blender(X, Y, Z) -> glTF(X, Z, -Y)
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
# Reusable Architectural Sub-Assemblies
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
    """Build a single watertight wall bay with a real recessed rectangular opening.

    - Outer wall face at Z = 0.0, exact seams at X = +-w/2, Y = 0 and h.
    - Closed interior wall plane at Z = z_back wearing interior_plaster.
    - Deep window recess reveal extends from Z = 0.0 to Z = z_reveal with zero
      overlapping faces and zero z-fighting.
    """
    hw = w * 0.5
    # Left solid pier (full depth)
    kb.add_box(-hw, 0.0, z_back, ox0, h, 0.0, mat_wall, mat_back=mat_back, ao=0.96, ao_back=0.80)
    # Right solid pier (full depth)
    kb.add_box(ox1, 0.0, z_back, hw, h, 0.0, mat_wall, mat_back=mat_back, ao=0.96, ao_back=0.80)
    # Lower apron under sill (full depth)
    kb.add_box(ox0, 0.0, z_back, ox1, oy0, 0.0, mat_wall, mat_back=mat_back, ao=0.96, ao_back=0.80)
    # Upper header above lintel (full depth)
    kb.add_box(ox0, oy1, z_back, ox1, h, 0.0, mat_wall, mat_back=mat_back, ao=0.96, ao_back=0.80)
    # Backing cavity block behind recess (Z_back .. Z_reveal), wearing stone_trim/dark on front
    kb.add_box(ox0, oy0, z_back, ox1, oy1, z_reveal, mat_reveal, mat_back=mat_back, ao=0.46, ao_back=0.80, ao_sides=0.48)


def add_divided_casement(
    kb: KitBuilder,
    x0: float, y0: float, x1: float, y1: float,
    z_glass: float,
    cols: int = 2,
    rows: int = 3,
    outer_t: float = 0.048,
    mullion_t: float = 0.032,
    frame_depth: float = 0.055,
    lower_panel_h: float = 0.0,
):
    """Add a cream-painted timber casement window/door with individual normalized glass panes."""
    zf = z_glass + frame_depth
    # Outer frame bars
    kb.add_box(x0, y0, z_glass, x0 + outer_t, y1, zf, "frame_light", ao=0.68, ao_sides=0.58)
    kb.add_box(x1 - outer_t, y0, z_glass, x1, y1, zf, "frame_light", ao=0.68, ao_sides=0.58)
    kb.add_box(x0 + outer_t, y0, z_glass, x1 - outer_t, y0 + outer_t, zf, "frame_light", ao=0.68, ao_sides=0.58)
    kb.add_box(x0 + outer_t, y1 - outer_t, z_glass, x1 - outer_t, y1, zf, "frame_light", ao=0.68, ao_sides=0.58)

    ix0, ix1 = x0 + outer_t, x1 - outer_t
    iy0, iy1 = y0 + outer_t, y1 - outer_t

    if lower_panel_h > 0.0:
        py_top = iy0 + lower_panel_h
        # Raised solid French door lower panel (split by central stile)
        mid_x = 0.5 * (ix0 + ix1)
        kb.add_box(ix0, iy0, z_glass, mid_x - mullion_t * 0.5, py_top, zf - 0.015, "frame_light", ao=0.64)
        kb.add_box(mid_x + mullion_t * 0.5, iy0, z_glass, ix1, py_top, zf - 0.015, "frame_light", ao=0.64)
        # Horizontal rail above kick panels
        kb.add_box(ix0, py_top, z_glass, ix1, py_top + mullion_t * 1.4, zf, "frame_light", ao=0.68)
        iy0 = py_top + mullion_t * 1.4

    # Vertical meeting stiles / mullions
    cell_w = (ix1 - ix0 - mullion_t * (cols - 1)) / cols
    cell_h = (iy1 - iy0 - mullion_t * (rows - 1)) / rows
    for c in range(1, cols):
        mx = ix0 + c * cell_w + (c - 1) * mullion_t
        # Center meeting stile slightly prouder for casement realism
        proud = 0.018 if (cols == 2 and c == 1) else 0.004
        kb.add_box(mx, iy0, z_glass, mx + mullion_t, iy1, zf + proud, "frame_light", ao=0.72, ao_sides=0.60)

    # Horizontal transom bars
    for r in range(1, rows):
        my = iy0 + r * cell_h + (r - 1) * mullion_t
        for c in range(cols):
            cx0 = ix0 + c * (cell_w + mullion_t)
            cx1 = cx0 + cell_w
            kb.add_box(cx0, my, z_glass, cx1, my + mullion_t, zf - 0.005, "frame_light", ao=0.70, ao_sides=0.58)

    # Individual glass panes (each normalized [0, 1] x [0, 1] UV)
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
    side: int,          # -1 = opens to left (-X), +1 = opens to right (+X)
    yaw_deg: float,     # rotation outward (+Z) around hinge Y axis
    num_louvers: int = 5,
    thickness: float = 0.028,
    mat_shutter: str = "shutter_primary",
):
    """Build a hinged louvered wooden shutter leaf (volet battant) with real 3D
    angled wedge slats. Automatically orients the louvered face + strap hinges
    outward toward the street when rotated closed (yaw_deg > 90)."""
    rad = math.radians(yaw_deg)
    rot_y = Matrix.Rotation(-side * rad, 4, "Y")
    xf = Matrix.Translation(Vector((hinge_x, 0.0, z_hinge))) @ rot_y

    ux0, ux1 = (0.0, width) if side > 0 else (-width, 0.0)
    stile = 0.050
    rail_b = 0.070
    rail_t = 0.064
    rail_m = 0.050
    mid_y = y0 + (y1 - y0) * 0.48

    # When swung past 90 deg (closed across window), local -Z points toward the street!
    street_flip = yaw_deg > 90.0
    # Also slightly sharpen louver shadow relief
    louver_proj = thickness * 0.68
    if street_flip:
        # Solid core on back (+Z local, toward glass); louvers & hardware on front (-Z local, toward street)
        core_z0, core_z1 = thickness * 0.56, thickness
        face_z0, face_z1 = 0.0, thickness * 0.56
        louver_z_base = thickness * 0.56
        louver_proj = thickness * 0.54
        hinge_z0, hinge_z1 = -0.010, 0.0
    else:
        core_z0, core_z1 = 0.0, thickness * 0.44
        face_z0, face_z1 = thickness * 0.44, thickness
        louver_z_base = thickness * 0.44
        louver_proj = thickness * 0.54
        hinge_z0, hinge_z1 = thickness, thickness + 0.010

    # Inner solid backing plank (keeps shutter watertight)
    kb.add_box(ux0, y0, core_z0, ux1, y1, core_z1, mat_shutter, ao=0.82, ao_sides=0.72, xform=xf)
    # Outer stiles
    kb.add_box(ux0, y0, face_z0, ux0 + stile, y1, face_z1, mat_shutter, ao=0.95, xform=xf)
    kb.add_box(ux1 - stile, y0, face_z0, ux1, y1, face_z1, mat_shutter, ao=0.95, xform=xf)

    lx0, lx1 = ux0 + stile, ux1 - stile
    # Rails (bottom, mid, top)
    kb.add_box(lx0, y0, face_z0, lx1, y0 + rail_b, face_z1, mat_shutter, ao=0.94, xform=xf)
    kb.add_box(lx0, mid_y - rail_m * 0.5, face_z0, lx1, mid_y + rail_m * 0.5, face_z1, mat_shutter, ao=0.94, xform=xf)
    kb.add_box(lx0, y1 - rail_t, face_z0, lx1, y1, face_z1, mat_shutter, ao=0.94, xform=xf)

    # Crisp 8-tri angled wedge louver slats in lower and upper bays
    def fill_louvers(by0: float, by1: float, count: int):
        span = by1 - by0
        if count <= 0 or span <= 0.05:
            return
        step = span / (count + 0.4)
        slat_h = step * 0.72
        for i in range(count):
            sy = by0 + (i + 0.65) * step
            kb.add_wedge_louver(
                lx0, lx1, sy, louver_z_base, slat_h, louver_proj,
                mat_shutter, flip_z=street_flip, ao=0.92, xform=xf,
            )

    n_lo = max(2, num_louvers // 2)
    n_hi = max(2, num_louvers - n_lo)
    fill_louvers(y0 + rail_b + 0.03, mid_y - rail_m * 0.5 - 0.03, n_lo)
    fill_louvers(mid_y + rail_m * 0.5 + 0.03, y1 - rail_t - 0.03, n_hi)

    # Forged tapered wrought-iron strap hinges (8-tri triangular wedge straps — authentic & lighter!)
    hinge_w = min(0.15, width * 0.34)
    for hy in (y0 + 0.22, y1 - 0.22):
        hx0, hx1 = (0.0, hinge_w) if side > 0 else (-hinge_w, 0.0)
        h_tip = hx1 if side > 0 else hx0
        h_base = hx0 if side > 0 else hx1
        z_in = hinge_z1 if street_flip else hinge_z0
        z_out = hinge_z0 if street_flip else hinge_z1
        verts = [
            Vector((h_base, hy - 0.017, z_in)),
            Vector((h_base, hy + 0.017, z_in)),
            Vector((h_tip, hy, z_in)),
            Vector((h_base, hy - 0.017, z_out)),
            Vector((h_base, hy + 0.017, z_out)),
            Vector((h_tip, hy, z_out)),
        ]
        if xf is not None:
            verts = [xf @ v for v in verts]
        faces = [
            (0, 2, 1), (3, 4, 5),
            (0, 1, 4, 3), (1, 2, 5, 4), (2, 0, 3, 5),
        ]
        kb.add_closed_polyhedron(verts, faces, "metal_dark", 0.88)


def add_stone_surround(
    kb: KitBuilder,
    ox0: float, oy0: float, ox1: float, oy1: float,
    jamb_w: float = 0.105,
    sill_h: float = 0.090,
    sill_proj: float = 0.082,
    lintel_h: float = 0.130,
    lintel_proj: float = 0.056,
    segmental_arch: bool = False,
    keystone: bool = False,
    consoles: bool = False,
):
    """Add refined, shallow pale dressed Valais limestone surrounds matching
    Rue du Grand-Pont (slim jambs, crisp drip sill, flat or gentle segmental head)."""
    # Shallow proud jamb architraves
    kb.add_box(ox0 - jamb_w, oy0, 0.0, ox0, oy1, 0.028, "stone_trim", ao=0.96, ao_sides=0.86)
    kb.add_box(ox1, oy0, 0.0, ox1 + jamb_w, oy1, 0.028, "stone_trim", ao=0.96, ao_sides=0.86)

    # Slim molded projecting drip sill (5-point crisp chamfer)
    sx0 = ox0 - jamb_w - 0.032
    sx1 = ox1 + jamb_w + 0.032
    sill_prof = [
        (oy0 - sill_h, 0.0),
        (oy0 - sill_h, sill_proj * 0.78),
        (oy0 - sill_h + 0.028, sill_proj),
        (oy0, sill_proj * 0.88),
        (oy0, 0.0),
    ]
    kb.add_profile_extrude_x(sill_prof, sx0, sx1, "stone_trim", ao=0.97)

    lx0 = ox0 - jamb_w - 0.022
    lx1 = ox1 + jamb_w + 0.022
    if segmental_arch:
        # Subtle Rue du Grand-Pont segmental-arched head (gentle 0.08 m crown rise)
        rise = 0.082
        hw_l = 0.5 * (lx1 - lx0)
        cx_l = 0.5 * (lx0 + lx1)
        segs = 3
        for i in range(segs):
            t0 = -1.0 + 2.0 * i / segs
            t1 = -1.0 + 2.0 * (i + 1) / segs
            x_a = cx_l + hw_l * t0
            x_b = cx_l + hw_l * t1
            ya_bot = oy1 - 0.01 + rise * (1.0 - t0 * t0) * 0.65
            yb_bot = oy1 - 0.01 + rise * (1.0 - t1 * t1) * 0.65
            ya_top = oy1 + lintel_h + rise * (1.0 - t0 * t0)
            yb_top = oy1 + lintel_h + rise * (1.0 - t1 * t1)
            poly = [(x_a, ya_bot), (x_b, yb_bot), (x_b, yb_top), (x_a, ya_top)]
            kb.add_prism_extrude(poly, 0.0, lintel_proj * 0.90, "stone_trim", ao=0.97, ao_sides=0.86)
        if keystone:
            ky0 = oy1 + rise * 0.42
            ky1 = oy1 + lintel_h + rise + 0.048
            poly_k = [(-0.068, ky0), (0.068, ky0), (0.095, ky1), (-0.095, ky1)]
            kb.add_prism_extrude(poly_k, 0.0, lintel_proj * 1.38, "stone_trim", ao=0.98, ao_sides=0.86)
    else:
        # Refined slim flat lintel with delicate cornice cap
        lintel_prof = [
            (oy1, 0.0),
            (oy1, lintel_proj * 0.55),
            (oy1 + lintel_h * 0.68, lintel_proj * 0.62),
            (oy1 + lintel_h * 0.75, lintel_proj * 1.05),
            (oy1 + lintel_h, lintel_proj * 1.12),
            (oy1 + lintel_h, 0.0),
        ]
        kb.add_profile_extrude_x(lintel_prof, lx0, lx1, "stone_trim", ao=0.97)
        if keystone:
            ky0 = oy1 - 0.02
            ky1 = oy1 + lintel_h + 0.055
            poly_k = [(-0.065, ky0), (0.065, ky0), (0.090, ky1), (-0.090, ky1)]
            kb.add_prism_extrude(poly_k, 0.0, lintel_proj * 1.35, "stone_trim", ao=0.98, ao_sides=0.86)

    if consoles:
        # Slender shallow sill brackets (4-point chamfered corbel)
        for cx in (ox0 - jamb_w * 0.25, ox1 + jamb_w * 0.25):
            cw = 0.046
            prof = [
                (oy0 - sill_h - 0.11, 0.0),
                (oy0 - sill_h - 0.11, sill_proj * 0.30),
                (oy0 - sill_h, sill_proj * 0.76),
                (oy0 - sill_h, 0.0),
            ]
            kb.add_profile_extrude_x(prof, cx - cw, cx + cw, "stone_trim", ao=0.93)


# ---------------------------------------------------------------------------
# The 8 Kit Modules (7 base + awning-less ground arch variant)
# ---------------------------------------------------------------------------

def _populate_ground_arch_base(kb: KitBuilder):
    """Shared 2.5 x 3.1 m + 1.20 m sub-sill masonry skirt (Y in [-1.20, 3.10]):
    broad segmental-arched stone shopfront/arcade, plinth, limestone voussoirs,
    and recessed display glass (Z_max <= +0.075 m)."""
    hw = WALL_W * 0.5  # 1.25
    arch_hw = 0.96     # 1.92 m broad clear arcade opening (Rue du Grand-Pont proportion)
    spring_y = 1.90
    crown_y = 2.46     # gentle 0.56 m segmental rise across 1.92 m
    rise = crown_y - spring_y
    z_shop = -0.26
    n_arch = 10

    # 1. Sub-sill masonry skirt (Y in [-1.20, 0.0]) + threshold water table
    kb.add_box(-hw, SKIRT_Y, WALL_BACK, hw, 0.0, 0.0, "plinth_stone", mat_back="interior_plaster", ao=0.90, ao_back=0.80)
    kb.add_box(-arch_hw - 0.04, -0.02, -0.02, arch_hw + 0.04, 0.11, 0.075, "plinth_stone", ao=0.92)
    kb.add_box(-hw, 0.0, 0.0, -arch_hw, 0.34, 0.046, "plinth_stone", ao=0.94)
    kb.add_box(arch_hw, 0.0, 0.0, hw, 0.34, 0.046, "plinth_stone", ao=0.94)

    # 2. Refined pale limestone piers flanking the broad opening
    kb.add_box(-hw, 0.0, WALL_BACK, -arch_hw, WALL_H, 0.0, "stone_trim", mat_back="interior_plaster", ao=0.96, ao_back=0.80)
    kb.add_box(arch_hw, 0.0, WALL_BACK, hw, WALL_H, 0.0, "stone_trim", mat_back="interior_plaster", ao=0.96, ao_back=0.80)
    kb.add_box(-hw, 0.34, 0.0, -arch_hw, spring_y - 0.06, 0.032, "stone_trim", ao=0.96, ao_sides=0.86)
    kb.add_box(arch_hw, 0.34, 0.0, hw, spring_y - 0.06, 0.032, "stone_trim", ao=0.96, ao_sides=0.86)
    # Slim spring-line impost capitals
    kb.add_box(-hw, spring_y - 0.06, 0.0, -arch_hw + 0.02, spring_y + 0.03, 0.058, "stone_trim", ao=0.97)
    kb.add_box(arch_hw - 0.02, spring_y - 0.06, 0.0, hw, spring_y + 0.03, 0.058, "stone_trim", ao=0.97)

    # 3. Backing cavity wall behind recessed shopfront + plastered upper spandrel
    kb.add_box(-arch_hw, 0.0, WALL_BACK, arch_hw, crown_y, z_shop, "stone_trim", mat_back="interior_plaster", ao=0.52, ao_back=0.80)
    kb.add_box(-arch_hw, crown_y, WALL_BACK, arch_hw, WALL_H, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.95, ao_back=0.80)

    # 4. Segmental arch spandrel wedges + dressed flush-proud voussoirs
    arch_pts = []
    for i in range(n_arch + 1):
        ang = math.pi * (1.0 - i / n_arch)
        ax = arch_hw * math.cos(ang)
        ay = spring_y + rise * math.sin(ang)
        arch_pts.append((ax, ay))

    for i in range(n_arch):
        x0, y0 = arch_pts[i]
        x1, y1 = arch_pts[i + 1]
        poly_sp = [(x0, y0), (x1, y1), (x1, crown_y + 0.02), (x0, crown_y + 0.02)]
        kb.add_prism_extrude(poly_sp, z_shop, 0.0, "wall_primary", ao=0.88, ao_sides=0.60)
        ang0 = math.pi * (1.0 - i / n_arch)
        ang1 = math.pi * (1.0 - (i + 1) / n_arch)
        is_key = (i == n_arch // 2 - 1 or i == n_arch // 2)
        v_thick = 0.21 if is_key else 0.16
        ox0 = (arch_hw + v_thick) * math.cos(ang0)
        oy0 = spring_y + (rise + v_thick) * math.sin(ang0)
        ox1 = (arch_hw + v_thick) * math.cos(ang1)
        oy1 = spring_y + (rise + v_thick) * math.sin(ang1)
        v_proj = 0.056 if is_key else 0.036
        kb.add_prism_extrude([(x0, y0), (x1, y1), (ox1, oy1), (ox0, oy0)], 0.0, v_proj, "stone_trim", ao=0.97, ao_sides=0.84)

    # Slim continuous horizontal pale limestone belt separating shopfront from piano nobile
    belt_prof = [
        (2.96, 0.0),
        (2.96, 0.032),
        (3.01, 0.052),
        (3.10, 0.052),
        (3.10, 0.0),
    ]
    kb.add_profile_extrude_x(belt_prof, -hw, hw, "stone_trim", ao=0.97)

    # 5. Deep recessed shopfront timber enclosure (stallriser + wide display glass + side door + fanlight)
    door_x0 = 0.30
    kb.add_box(-arch_hw, 0.11, z_shop, door_x0, 0.56, z_shop + 0.062, "shutter_primary", ao=0.68)
    kb.add_box(-arch_hw, 0.54, z_shop, door_x0, 0.60, z_shop + 0.088, "frame_light", ao=0.72)
    add_divided_casement(kb, -arch_hw + 0.02, 0.60, door_x0 - 0.02, spring_y, z_glass=z_shop, cols=2, rows=1, outer_t=0.044, mullion_t=0.028, frame_depth=0.058)
    add_divided_casement(kb, door_x0 + 0.02, 0.11, arch_hw - 0.02, spring_y, z_glass=z_shop, cols=1, rows=1, outer_t=0.046, mullion_t=0.028, frame_depth=0.058, lower_panel_h=0.40)
    kb.add_box(door_x0 + 0.09, 0.94, z_shop + 0.058, door_x0 + 0.125, 1.18, z_shop + 0.086, "metal_dark", ao=0.78)
    # Transom bar + clean fanlight glass behind arch voussoirs
    kb.add_box(-arch_hw, spring_y - 0.02, z_shop, arch_hw, spring_y + 0.05, z_shop + 0.068, "frame_light", ao=0.72)
    kb.add_glass_pane(-0.62, spring_y + 0.05, -0.02, 2.28, z_front=z_shop + 0.022, thickness=0.014, ao=0.58)
    kb.add_glass_pane(0.02, spring_y + 0.05, 0.62, 2.28, z_front=z_shop + 0.022, thickness=0.014, ao=0.58)
    kb.add_box(-0.02, spring_y + 0.05, z_shop, 0.02, 2.40, z_shop + 0.054, "frame_light", ao=0.68)


def build_ground_shop(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """2.5 x 3.1 m + 1.20 m sub-sill masonry skirt (Y in [-1.20, 3.10]).
    Broad segmental-arched stone shopfront/arcade, recessed display glass,
    and retracted-cassette Rue du Grand-Pont awning mounted cleanly ABOVE the
    arch keystone (Y >= 2.72) with pier-mounted side brackets clearing the
    opening and glazing completely (450-750 tris)."""
    kb = KitBuilder("oldtown_heritage_ground_shop", mats)
    _populate_ground_arch_base(kb)

    # 6. Classic Swiss retractable shopfront awning (store banne) mounted cleanly
    #    ABOVE the limestone arch keystone (arch voussoirs max Y=2.67, belt course Y=2.96).
    #    Open sides keep the dressed limestone arch & fanlight fully legible;
    #    brackets anchor to the solid flanking piers (X=+-1.06, outside +-0.96 arch).
    aw_hw = 1.04
    aw_y_back = 2.74
    aw_y_front = 2.46
    aw_z_back = 0.085
    aw_z_front = 0.880
    val_h = 0.085

    # Slim dark-iron rolled cassette headbox bolted above keystone
    kb.add_box(-aw_hw - 0.02, 2.715, 0.0, aw_hw + 0.02, 2.835, 0.095, "metal_dark", ao=0.86)

    # Shallow-pitched taut fabric canopy (no heavy side wedge curtains clipping the arch!)
    aw_prof = [
        (aw_y_back, aw_z_back),
        (aw_y_back + 0.028, aw_z_back),
        (aw_y_front + 0.028, aw_z_front),
        (aw_y_front, aw_z_front),
    ]
    kb.add_profile_extrude_x(aw_prof, -aw_hw, aw_hw, "awning_primary", ao=0.95)
    # Slim straight front valance hem hanging clearly in front of the facade (Z=0.86..0.88)
    kb.add_box(-aw_hw, aw_y_front - val_h, aw_z_front - 0.018, aw_hw, aw_y_front + 0.002, aw_z_front, "awning_primary", ao=0.92)
    # Front anodized/iron lead bar stiffening the valance lip
    kb.add_box(-aw_hw - 0.005, aw_y_front - 0.012, aw_z_front - 0.042, aw_hw + 0.005, aw_y_front + 0.016, aw_z_front + 0.006, "metal_dark", ao=0.86)

    # Pier-mounted steel arm brackets strictly OUTSIDE the arch opening (X=+-1.06 > 0.96)
    for sx in (-1, 1):
        bx = sx * 1.06
        kb.add_cylinder_bar((bx, 2.08, 0.032), (sx * 1.01, aw_y_front + 0.005, aw_z_front - 0.09), 0.013, 4, "metal_dark", ao=0.84)

    return kb.finish()


def build_ground_arch_no_awning(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """2.5 x 3.1 m + 1.20 m sub-sill masonry skirt (Y in [-1.20, 3.10]).
    Awning-less variant of ground_shop for mid-width (5.5-7.0 m) Old Town streets:
    identical limestone arch surround, plinth, recessed shopfront glass, and
    material slots 0..7 without the +0.84 m fabric awning (Z_max = +0.075 m)."""
    kb = KitBuilder("oldtown_heritage_ground_arch_no_awning", mats)
    _populate_ground_arch_base(kb)
    return kb.finish()


def build_wall_window_a(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """2.5 x 3.1 m: tall slender Rue du Grand-Pont French casement window,
    22 cm recess, slim pale limestone surround, delicate cream mullions,
    open thin louvered slate blue-grey shutters (350-600 tris)."""
    kb = KitBuilder("oldtown_heritage_wall_window_a", mats)
    ox0, oy0, ox1, oy1 = -0.52, 0.68, 0.52, 2.54  # tall 1.04 x 1.86 m proportion
    z_glass = -0.22

    add_wall_with_rect_opening(kb, WALL_W, WALL_H, WALL_BACK, ox0, oy0, ox1, oy1, z_reveal=z_glass)
    add_stone_surround(kb, ox0, oy0, ox1, oy1, jamb_w=0.105, sill_h=0.090, sill_proj=0.082, lintel_h=0.130, lintel_proj=0.056)
    add_divided_casement(
        kb, ox0 + 0.01, oy0 + 0.01, ox1 - 0.01, oy1 - 0.01,
        z_glass=z_glass, cols=2, rows=3, outer_t=0.038, mullion_t=0.022, frame_depth=0.048,
    )

    # Open thin hinged louvered shutters hugging the wall (7 deg splay)
    add_louvered_shutter(kb, ox0 - 0.025, oy0 + 0.01, oy1 - 0.01, z_hinge=0.034, width=0.50, side=-1, yaw_deg=7.0, num_louvers=5, thickness=0.028)
    add_louvered_shutter(kb, ox1 + 0.025, oy0 + 0.01, oy1 - 0.01, z_hinge=0.034, width=0.50, side=1, yaw_deg=7.0, num_louvers=5, thickness=0.028)

    # Slim wrought-iron shutter-dog holdbacks
    for sx in (-1, 1):
        hx = sx * 0.94
        kb.add_box(hx - 0.014, oy0 + 0.03, 0.0, hx + 0.014, oy0 + 0.11, 0.052, "metal_dark", ao=0.88)

    return kb.finish()


def build_wall_window_b(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """2.5 x 3.1 m: tall French window with gentle segmental-arch lintel + keystone,
    slim sill brackets, and asymmetric closed/ajar Rue du Grand-Pont shutters (350-600 tris)."""
    kb = KitBuilder("oldtown_heritage_wall_window_b", mats)
    ox0, oy0, ox1, oy1 = -0.52, 0.68, 0.52, 2.54
    z_glass = -0.22

    add_wall_with_rect_opening(kb, WALL_W, WALL_H, WALL_BACK, ox0, oy0, ox1, oy1, z_reveal=z_glass)
    add_stone_surround(
        kb, ox0, oy0, ox1, oy1,
        jamb_w=0.105, sill_h=0.090, sill_proj=0.084, lintel_h=0.125, lintel_proj=0.058,
        segmental_arch=True, keystone=True, consoles=True,
    )
    add_divided_casement(
        kb, ox0 + 0.01, oy0 + 0.01, ox1 - 0.01, oy1 - 0.01,
        z_glass=z_glass, cols=2, rows=3, outer_t=0.038, mullion_t=0.022, frame_depth=0.048,
    )

    # Authentic Rue du Grand-Pont lived-in rhythm: left shutter ajar (128 deg), right nearly closed (172 deg)
    # Street-facing wedge louvers automatically orient outward!
    add_louvered_shutter(kb, ox0 - 0.025, oy0 + 0.01, oy1 - 0.01, z_hinge=0.036, width=0.50, side=-1, yaw_deg=128.0, num_louvers=4, thickness=0.028)
    add_louvered_shutter(kb, ox1 + 0.025, oy0 + 0.01, oy1 - 0.01, z_hinge=0.036, width=0.50, side=1, yaw_deg=172.0, num_louvers=4, thickness=0.028)

    return kb.finish()


def build_wall_balcony(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """2.5 x 3.1 m: tall French balcony door + slim stone corbel slab +
    airy ornate black wrought-iron Juliet railing (550-850 tris)."""
    kb = KitBuilder("oldtown_heritage_wall_balcony", mats)
    # Keep entire module strictly inside Y in [0.0, 3.10] for exact extent.y == 3.10
    slab_y0 = 0.10
    slab_y1 = 0.20
    slab_hw = 0.80
    slab_z = 0.50

    ox0, oy0, ox1, oy1 = -0.56, slab_y1, 0.56, 2.54  # aligns head height 2.54 with window_a/b
    z_glass = -0.22

    add_wall_with_rect_opening(kb, WALL_W, WALL_H, WALL_BACK, ox0, oy0, ox1, oy1, z_reveal=z_glass)
    # Slim pale limestone jambs + keystone lintel
    kb.add_box(ox0 - 0.105, oy0, 0.0, ox0, oy1, 0.028, "stone_trim", ao=0.96)
    kb.add_box(ox1, oy0, 0.0, ox1 + 0.105, oy1, 0.028, "stone_trim", ao=0.96)
    lintel_prof = [
        (oy1, 0.0), (oy1, 0.045), (oy1 + 0.095, 0.050),
        (oy1 + 0.105, 0.082), (oy1 + 0.145, 0.088), (oy1 + 0.145, 0.0),
    ]
    kb.add_profile_extrude_x(lintel_prof, ox0 - 0.135, ox1 + 0.135, "stone_trim", ao=0.97)
    kb.add_prism_extrude([(-0.072, oy1 - 0.02), (0.072, oy1 - 0.02), (0.102, oy1 + 0.20), (-0.102, oy1 + 0.20)], 0.0, 0.105, "stone_trim", ao=0.98)

    # Tall delicate French doors with low kick panels + 6 airy vertical glass panes
    add_divided_casement(
        kb, ox0 + 0.01, oy0 + 0.01, ox1 - 0.01, oy1 - 0.01,
        z_glass=z_glass, cols=2, rows=3, outer_t=0.040, mullion_t=0.024,
        frame_depth=0.050, lower_panel_h=0.28,
    )

    # Slim molded pale limestone balcony slab + deck
    slab_prof = [
        (slab_y0, 0.0),
        (slab_y0, slab_z - 0.048),
        (slab_y0 + 0.036, slab_z - 0.016),
        (slab_y1 - 0.022, slab_z - 0.016),
        (slab_y1 - 0.022, slab_z),
        (slab_y1, slab_z),
        (slab_y1, 0.0),
    ]
    kb.add_profile_extrude_x(slab_prof, -slab_hw, slab_hw, "stone_trim", ao=0.96)
    kb.add_box(-slab_hw + 0.035, slab_y1, 0.0, slab_hw - 0.035, slab_y1 + 0.015, slab_z - 0.035, "concrete_slab", ao=0.88)

    # 3 slim carved stone corbel brackets strictly inside Y in [0.00, 0.10]
    corbel_prof = [
        (0.00, 0.0),
        (0.00, 0.18),
        (0.038, 0.28),
        (0.068, 0.39),
        (slab_y0, slab_z - 0.048),
        (slab_y0, 0.0),
    ]
    for cx in (-0.60, 0.0, 0.60):
        kb.add_profile_extrude_x(corbel_prof, cx - 0.058, cx + 0.058, "stone_trim", ao=0.89)

    # Airy refined black wrought-iron Juliet railing (1.00 m guard height -> Y in [0.20, 1.20])
    rx = slab_hw - 0.040
    rz = slab_z - 0.048
    ry0 = slab_y1 + 0.045
    ry1 = slab_y1 + 0.99
    ry_mid = ry1 - 0.16

    for y_rail, r_rad, h_extra in ((ry1, 0.016, 0.010), (ry_mid, 0.010, 0.0), (ry0, 0.011, 0.0)):
        kb.add_box(-rx - 0.014, y_rail - r_rad, rz - r_rad, rx + 0.014, y_rail + r_rad + h_extra, rz + r_rad, "metal_dark", ao=0.88)
        kb.add_box(-rx - r_rad, y_rail - r_rad, 0.0, -rx + r_rad, y_rail + r_rad + h_extra, rz, "metal_dark", ao=0.86)
        kb.add_box(rx - r_rad, y_rail - r_rad, 0.0, rx + r_rad, y_rail + r_rad + h_extra, rz, "metal_dark", ao=0.86)

    n_bal = 8
    front_xs = [-rx + (2.0 * rx) * i / (n_bal - 1) for i in range(n_bal)]
    for i, bx in enumerate(front_xs):
        rad = 0.013 if i in (0, n_bal - 1) else 0.0075
        kb.add_box(bx - rad, slab_y1, rz - rad, bx + rad, ry1, rz + rad, "metal_dark", ao=0.86)

    for sx in (-1, 1):
        for sz in (0.15, 0.31):
            kb.add_box(sx * rx - 0.0075, slab_y1, sz - 0.0075, sx * rx + 0.0075, ry1, sz + 0.0075, "metal_dark", ao=0.84)

    # Delicate upper frieze chevron filigree (triangular-section bars = 8 tris each)
    for i in range(n_bal - 1):
        xa = front_xs[i] + 0.008
        xb = front_xs[i + 1] - 0.008
        xm = 0.5 * (xa + xb)
        kb.add_cylinder_bar((xa, ry_mid + 0.012, rz), (xm, ry1 - 0.014, rz), 0.006, 3, "metal_dark", ao=0.90)
        kb.add_cylinder_bar((xm, ry1 - 0.014, rz), (xb, ry_mid + 0.012, rz), 0.006, 3, "metal_dark", ao=0.90)

    # Symmetric central X-scroll accent across middle bay (3..4)
    bx0, bx1 = front_xs[3], front_xs[4]
    kb.add_cylinder_bar((bx0, ry0 + 0.06, rz), (bx1, ry_mid - 0.06, rz), 0.007, 3, "metal_dark", ao=0.88)
    kb.add_cylinder_bar((bx0, ry_mid - 0.06, rz), (bx1, ry0 + 0.06, rz), 0.007, 3, "metal_dark", ao=0.88)

    return kb.finish()


def build_wall_solid(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """2.5 x 3.1 m: calm warm plaster bay with refined pale limestone horizontal
    stringcourse belt aligned to window sill datum (80-180 tris)."""
    kb = KitBuilder("oldtown_heritage_wall_solid", mats)
    hw = WALL_W * 0.5

    kb.add_box(-hw, 0.0, WALL_BACK, hw, WALL_H, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.96, ao_back=0.80)

    # Molded pale limestone horizontal stringcourse aligned to window sill datum (Y = 0.59..0.69)
    belt_prof = [
        (0.585, 0.0),
        (0.585, 0.022),
        (0.605, 0.044),
        (0.635, 0.048),
        (0.672, 0.044),
        (0.690, 0.026),
        (0.690, 0.0),
    ]
    kb.add_profile_extrude_x(belt_prof, -hw, hw, "stone_trim", ao=0.97)

    # Upper floor-line molded stone band (matches ground_shop top datum)
    top_prof = [
        (2.96, 0.0),
        (2.96, 0.020),
        (2.99, 0.036),
        (3.04, 0.038),
        (3.10, 0.036),
        (3.10, 0.0),
    ]
    kb.add_profile_extrude_x(top_prof, -hw, hw, "stone_trim", ao=0.96)

    # Clean pale limestone bottom floor-line datum band (no dark stripe on upper stories!)
    base_prof = [
        (0.0, 0.0),
        (0.0, 0.028),
        (0.08, 0.028),
        (0.11, 0.014),
        (0.11, 0.0),
    ]
    kb.add_profile_extrude_x(base_prof, -hw, hw, "stone_trim", ao=0.94)

    # Subtle slim recessed vertical ashlar shadow seams at quarter-bays (authentic Old Town masonry rhythm)
    for sx in (-hw + 0.06, hw - 0.06):
        kb.add_box(sx - 0.05, 0.11, 0.0, sx + 0.05, 0.585, 0.016, "stone_trim", ao=0.94)
        kb.add_box(sx - 0.05, 0.690, 0.0, sx + 0.05, 2.96, 0.016, "stone_trim", ao=0.94)

    return kb.finish()


def build_corner_pilaster(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """0.50 x 3.1 m (depth 0.50 m: Z in [-0.45, +0.05]): crisp low-relief alternating
    dressed pale limestone corner quoins matching Place de la Planta (120-260 tris)."""
    kb = KitBuilder("oldtown_heritage_corner_pilaster", mats)
    hw = CORNER_W * 0.5  # 0.25

    kb.add_box(-hw, 0.0, WALL_BACK, hw, WALL_H, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.94, ao_back=0.80)

    n_courses = 7
    gap = 0.018
    ch = (WALL_H - gap * (n_courses - 1)) / n_courses
    for i in range(n_courses):
        y0 = i * (ch + gap)
        y1 = WALL_H if i == n_courses - 1 else y0 + ch
        if i % 2 == 0:
            kb.add_beveled_box(-hw, y0, 0.0, hw, y1, 0.050, bevel_front=0.014, mat="stone_trim", ao=0.98, ao_sides=0.88)
        else:
            kb.add_beveled_box(-hw + 0.055, y0, 0.0, hw - 0.055, y1, 0.042, bevel_front=0.012, mat="stone_trim", ao=0.96, ao_sides=0.86)

    return kb.finish()


def build_cornice_eave(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """2.5 x 0.75 m: refined classical pale-limestone cornice + delicate shallow
    Swiss Valais timber eave overhang (0.33m) + slim rafter tails + slender zinc
    gutter (140-300 tris)."""
    kb = KitBuilder("oldtown_heritage_cornice_eave", mats)
    hw = WALL_W * 0.5

    kb.add_box(-hw, 0.0, WALL_BACK, hw, CORNICE_H, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.90, ao_back=0.80)

    # Refined classical Valais pale-limestone cornice (3 convex tiers, 0.22m max proj)
    bed_a = [(0.00, 0.0), (0.00, 0.045), (0.08, 0.068), (0.08, 0.0)]
    bed_b = [(0.08, 0.0), (0.08, 0.068), (0.14, 0.125), (0.21, 0.150), (0.21, 0.0)]
    corona_prof = [
        (0.21, 0.0),
        (0.21, 0.150),
        (0.25, 0.215),
        (0.32, 0.222),
        (0.35, 0.195),
        (0.35, 0.0),
    ]
    kb.add_profile_extrude_x(bed_a, -hw, hw, "stone_trim", ao=0.95)
    kb.add_profile_extrude_x(bed_b, -hw, hw, "stone_trim", ao=0.96)
    kb.add_profile_extrude_x(corona_prof, -hw, hw, "stone_trim", ao=0.98)

    # Delicate shallow Swiss timber avant-toit soffit (projects +0.33m, warm light soffit)
    soffit_prof = [
        (0.35, 0.0),
        (0.35, 0.195),
        (0.56, 0.330),
        (0.66, 0.330),
        (0.75, 0.0),
    ]
    kb.add_profile_extrude_x(soffit_prof, -hw, hw, "frame_light", ao=0.86)

    # 6 slender delicate timber rafter tails tucked snugly beneath the 0.33m eave
    for i in range(6):
        rx = -1.04 + i * (2.08 / 5.0)
        prof = [
            (0.35, 0.190),
            (0.51, 0.312),
            (0.55, 0.312),
            (0.39, 0.190),
        ]
        kb.add_profile_extrude_x(prof, rx - 0.018, rx + 0.018, "metal_dark", ao=0.74)

    # Slender half-round weathered zinc gutter (46mm radius)
    cx_g, cy_g, r_out, r_in = 0.372, 0.625, 0.046, 0.036
    segs = 6
    for k in range(segs):
        a0 = -math.pi * k / segs
        a1 = -math.pi * (k + 1) / segs
        quad_yz = [
            (cy_g + r_out * math.sin(a0), cx_g + r_out * math.cos(a0)),
            (cy_g + r_out * math.sin(a1), cx_g + r_out * math.cos(a1)),
            (cy_g + r_in * math.sin(a1), cx_g + r_in * math.cos(a1)),
            (cy_g + r_in * math.sin(a0), cx_g + r_in * math.cos(a0)),
        ]
        kb.add_profile_extrude_x(quad_yz, -hw, hw, "metal_galv", ao=0.92, smooth_side_idxs={0, 2})

    # Slim zinc fascia drip strip + 3 fine gutter brackets
    kb.add_box(-hw, 0.62, 0.320, hw, 0.67, 0.345, "metal_galv", ao=0.94)
    for hx in (-0.85, 0.0, 0.85):
        kb.add_box(hx - 0.010, 0.56, 0.322, hx + 0.010, 0.64, 0.342, "metal_dark", ao=0.84)

    return kb.finish()


# ---------------------------------------------------------------------------
# Export, Scene Reset & Assembled 3x2 Facade Preview Renderer
# ---------------------------------------------------------------------------

def clear_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)


def export_module(obj: bpy.types.Object, out_path: Path) -> dict:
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

    # Measure in Blender space (converted back to glTF axes for readable reporting)
    mesh = obj.data
    mesh.calc_loop_triangles()
    tri_count = len(mesh.loop_triangles)
    xs = [v.co.x for v in mesh.vertices]
    ys = [v.co.z for v in mesh.vertices]    # glTF Y = Blender Z
    zs = [-v.co.y for v in mesh.vertices]   # glTF Z = -Blender Y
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
    }


def build_all_glbs(out_dir: Path) -> tuple[list[dict], dict[str, Path]]:
    builders = [
        build_ground_shop,
        build_ground_arch_no_awning,
        build_wall_window_a,
        build_wall_window_b,
        build_wall_balcony,
        build_wall_solid,
        build_corner_pilaster,
        build_cornice_eave,
    ]
    stats = []
    glb_paths: dict[str, Path] = {}
    for fn in builders:
        clear_scene()
        mats = ensure_materials()
        obj = fn(mats)
        out_path = out_dir / f"{obj.name}.glb"
        info = export_module(obj, out_path)
        stats.append(info)
        glb_paths[obj.name] = out_path
        lo, hi = info["budget"]
        flag = "OK" if lo <= info["triangles"] <= hi else "OUT_OF_BUDGET"
        print(f"[BUILD] {obj.name}: {info['triangles']} tris (budget {lo}-{hi} {flag}), "
              f"extent={info['gltfExtent']}, bytes={info['bytes']}", flush=True)
    return stats, glb_paths


def setup_render_world_and_lights(scene: bpy.types.Scene):
    scene.render.engine = "BLENDER_EEVEE"
    scene.render.resolution_x = 1280
    scene.render.resolution_y = 960
    scene.render.image_settings.file_format = "PNG"
    scene.render.film_transparent = False
    scene.view_settings.view_transform = "AgX"

    world = bpy.data.worlds.new("OldTownPreviewWorld")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg:
        bg.inputs["Color"].default_value = (0.58, 0.67, 0.80, 1.0)
        bg.inputs["Strength"].default_value = 0.72

    # Crisp raking alpine sunlight from front-left-upper so 22 cm window reveals,
    # stone voussoirs, louvers, corbels, and cornice throw rich shadows.
    sun_data = bpy.data.lights.new("SunKey", type="SUN")
    sun_data.energy = 4.2
    sun_data.color = (1.0, 0.94, 0.84)
    sun_data.angle = math.radians(1.6)
    sun_obj = bpy.data.objects.new("SunKey", sun_data)
    scene.collection.objects.link(sun_obj)
    sun_obj.rotation_euler = (math.radians(54.0), math.radians(12.0), math.radians(-42.0))

    # Gentle cool sky bounce fill from opposite side so rear/shadow faces remain readable
    fill_data = bpy.data.lights.new("SkyFill", type="SUN")
    fill_data.energy = 0.95
    fill_data.color = (0.72, 0.82, 1.0)
    fill_data.angle = math.radians(18.0)
    fill_obj = bpy.data.objects.new("SkyFill", fill_data)
    scene.collection.objects.link(fill_obj)
    fill_obj.rotation_euler = (math.radians(66.0), 0.0, math.radians(145.0))


def aim_camera(cam_obj: bpy.types.Object, loc: tuple[float, float, float], target: tuple[float, float, float], lens: float = 38.0):
    cam_obj.location = Vector(loc)
    direction = Vector(target) - Vector(loc)
    cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
    cam_obj.data.type = "PERSP"
    cam_obj.data.lens = lens
    cam_obj.data.clip_start = 0.1
    cam_obj.data.clip_end = 200.0


def render_assembled_preview(glb_paths: dict[str, Path], preview_dir: Path):
    """Assemble a 3x2 Old Town facade (plus corner quoins & eaves) directly from
    the exported .glb files and render front, 3/4 oblique grazing, and rear views."""
    preview_dir.mkdir(parents=True, exist_ok=True)
    clear_scene()
    scene = bpy.context.scene
    setup_render_world_and_lights(scene)

    def place_glb(mod_name: str, gx: float, gy: float, gz: float = 0.0, label: str = ""):
        bpy.ops.import_scene.gltf(filepath=str(glb_paths[mod_name]))
        imported = [o for o in bpy.context.selected_objects if o.type == "MESH"]
        for obj in imported:
            obj.location = g2b((gx, gy, gz))
            if label:
                obj.name = label

    # Row 0 (Ground, Y=0.0): 3 shopfront bays flanked by corner pilasters
    # Bay centers at X = -2.5, 0.0, +2.5; corner pilasters at X = -4.0 and +4.0
    place_glb("oldtown_heritage_corner_pilaster", -4.00, 0.0, label="quoin_L0")
    place_glb("oldtown_heritage_ground_shop", -2.50, 0.0, label="shop_L")
    place_glb("oldtown_heritage_ground_shop", 0.00, 0.0, label="shop_C")
    place_glb("oldtown_heritage_ground_shop", 2.50, 0.0, label="shop_R")
    place_glb("oldtown_heritage_corner_pilaster", 4.00, 0.0, label="quoin_R0")

    # Row 1 (Piano nobile, Y=3.10): window_a, balcony, window_b + corner pilasters
    place_glb("oldtown_heritage_corner_pilaster", -4.00, 3.10, label="quoin_L1")
    place_glb("oldtown_heritage_wall_window_a", -2.50, 3.10, label="winA_1")
    place_glb("oldtown_heritage_wall_balcony", 0.00, 3.10, label="balcony_1")
    place_glb("oldtown_heritage_wall_window_b", 2.50, 3.10, label="winB_1")
    place_glb("oldtown_heritage_corner_pilaster", 4.00, 3.10, label="quoin_R1")

    # Row 2 (Top floor, Y=6.20): window_b, solid (shows stringcourse seam), window_a + pilasters
    place_glb("oldtown_heritage_corner_pilaster", -4.00, 6.20, label="quoin_L2")
    place_glb("oldtown_heritage_wall_window_b", -2.50, 6.20, label="winB_2")
    place_glb("oldtown_heritage_wall_solid", 0.00, 6.20, label="solid_2")
    place_glb("oldtown_heritage_wall_window_a", 2.50, 6.20, label="winA_2")
    place_glb("oldtown_heritage_corner_pilaster", 4.00, 6.20, label="quoin_R2")

    # Cornice eave cap across all 3 bays (Y=9.30)
    for cx in (-2.50, 0.00, 2.50):
        place_glb("oldtown_heritage_cornice_eave", cx, 9.30, label=f"eave_{cx:+.1f}")

    # Subtle cobble/ground reference plane at Y = -0.02 (shows skirt burial cleanly!)
    bpy.ops.mesh.primitive_plane_add(size=24.0, location=g2b((0.0, -0.02, 2.5)))
    ground = bpy.context.active_object
    gmat = bpy.data.materials.new("PreviewStreet")
    gmat.use_nodes = True
    bsdf = next(n for n in gmat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
    bsdf.inputs["Base Color"].default_value = (0.16, 0.15, 0.14, 1.0)
    bsdf.inputs["Roughness"].default_value = 0.90
    ground.data.materials.append(gmat)

    cam_data = bpy.data.cameras.new("PreviewCam")
    cam_obj = bpy.data.objects.new("PreviewCam", cam_data)
    scene.collection.objects.link(cam_obj)
    scene.camera = cam_obj

    # Also shift the cornice_eave sun-facing soffit angle slightly visible
    views = [
        ("assembled_front.png",   g2b((0.0, 4.2, 16.5)),    g2b((0.0, 4.6, 0.0)), 38.0),
        ("assembled_oblique.png", g2b((10.6, 5.2, 9.6)),    g2b((-0.4, 4.4, 0.0)), 40.0),
        ("assembled_closeup.png", g2b((4.4, 3.8, 5.6)),     g2b((0.4, 3.7, 0.0)), 42.0),
        ("assembled_rear.png",    g2b((-5.2, 5.2, -13.5)),  g2b((0.0, 4.6, -0.45)), 38.0),
    ]
    for fname, loc, tgt, lens in views:
        aim_camera(cam_obj, loc, tgt, lens=lens)
        out = preview_dir / fname
        scene.render.filepath = str(out)
        bpy.ops.render.render(write_still=True)
        print(f"[RENDER] {out}", flush=True)


def parse_args() -> argparse.Namespace:
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    parser = argparse.ArgumentParser(description="Build Sion Kit 1: oldtown_heritage")
    parser.add_argument("--out-dir", default="assets/kits/sion/oldtown_heritage")
    parser.add_argument("--preview-dir", default="")
    parser.add_argument("--manifest", default="")
    return parser.parse_args(argv)


def main():
    args = parse_args()
    out_dir = Path(args.out_dir).resolve()
    stats, glb_paths = build_all_glbs(out_dir)
    if args.manifest:
        mpath = Path(args.manifest).resolve()
        mpath.parent.mkdir(parents=True, exist_ok=True)
        mpath.write_text(json.dumps(stats, indent=2), encoding="utf-8")
    if args.preview_dir:
        render_assembled_preview(glb_paths, Path(args.preview_dir).resolve())
    print(f"[DONE] Built {len(stats)} modules in {out_dir}", flush=True)


if __name__ == "__main__":
    main()
