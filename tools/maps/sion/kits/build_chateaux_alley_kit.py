"""Reproducible Blender 5.x Python generator for Sion Kit: chateaux_alley.

Authors 9 modular, watertight, closed 2-manifold glTF 2.0 (.glb) assets matched
directly against georeferenced photography of Rue des Chateaux (14, 27, 33,
plaza terrace, uphill alley #41) and 11 Rue du Tunnel in Sion, Valais:

  1. chateaux_alley_wall_rubble_stepped.glb  (3.00 x 2.52 m stepped rubble/plaster wall)
  2. chateaux_alley_wall_plaster_bay.glb     (3.00 x 2.12 m plastered garden/retaining wall)
  3. chateaux_alley_wall_pier.glb            (0.77 x 2.28 m square masonry gate/corner pier)
  4. chateaux_alley_stair_flight.glb         (2.70 x 2.20 x 2.66 m 8-step granite stair + cheeks)
  5. chateaux_alley_iron_balustrade.glb      (2.50 x 1.08 m ornamental scrolled wrought-iron fence)
  6. chateaux_alley_wall_lantern.glb         (0.98 m reach scrolled wall lantern + gilt rosettes)
  7. chateaux_alley_granite_bollard.glb      (0.34 x 0.92 m stepped Valais granite bollard + ring)
  8. chateaux_alley_garage_cellar_door.glb   (2.50 x 2.80 m recessed sage-slat timber door + frame)
  9. chateaux_alley_drain_manhole.glb        (0.88 m dia circular cast-iron manhole + stone ring)

All exported GLBs enforce:
  - glTF 2.0 right-handed Y-up space (+X right, +Y up, +Z outward street normal)
  - 100% closed 2-manifold shells (0 boundary edges, 0 non-manifold edges)
  - 0 degenerate triangles (area > 1e-10 m^2)
  - 0 inverted windings (every connected shell has strictly positive signed volume
    and consistent half-edge winding)
  - Metric UVs (1 UV = 1 m) on opaque faces; normalized [0, 1] on window_glass panes
  - Crevice ambient occlusion baked into COLOR_0 (R=1, G=1, B=ao)
  - Semantic PBR materials compatible with SionKitCatalog + alley-specific extensions

Usage:
  "D:\\Steam\\steamapps\\common\\Blender\\blender.exe" --background --factory-startup \\
      --python tools/maps/sion/kits/build_chateaux_alley_kit.py -- \\
      --out-dir assets/kits/sion/chateaux_alley \\
      --preview-dir <scratch_dir> \\
      --manifest <scratch_dir>/chateaux_alley_manifest.json
"""
from __future__ import annotations

import argparse
import collections
import json
import math
import sys
from pathlib import Path
from typing import Sequence

import bmesh
import bpy
from mathutils import Matrix, Vector


# ---------------------------------------------------------------------------
# Coordinate Convention
# ---------------------------------------------------------------------------
# Geometry is authored in target glTF/Godot right-handed Y-up space:
#   +X = right along wall/street
#   +Y = up (ground datum Y = 0.0; skirts bury below 0.0 for sloped alleys)
#   +Z = outward street normal
# Conversion into Blender Z-up space:
#   g2b(x, y, z) = (x, -z, y)
# When Blender exports glTF with export_yup=True: (X, Y, Z) -> (X, Z, -Y) = (x, y, z).

def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


# ---------------------------------------------------------------------------
# Semantic PBR Materials (linear RGBA, metallic, roughness)
# Matched to Rue des Chateaux 14/27/33, plaza, uphill #41 & 11 Rue du Tunnel.
# ---------------------------------------------------------------------------
SEMANTIC_MATERIALS: dict[str, tuple[tuple[float, float, float, float], float, float]] = {
    # Shared SionKitCatalog names (compatible with existing Sion pipelines)
    "wall_primary":     ((0.56, 0.49, 0.39, 1.0), 0.00, 0.90),  # weathered Valais warm lime plaster
    "stone_trim":       ((0.60, 0.56, 0.49, 1.0), 0.02, 0.84),  # dressed pale limestone coping/surround
    "plinth_stone":     ((0.30, 0.29, 0.27, 1.0), 0.02, 0.88),  # Valais granite plinth/steps/bollard
    "concrete_slab":    ((0.38, 0.36, 0.32, 1.0), 0.02, 0.86),  # honed concrete/mortar core
    "window_glass":     ((0.03, 0.05, 0.075, 1.0), 0.14, 0.06), # dark reflective architectural glass
    "metal_dark":       ((0.045, 0.046, 0.050, 1.0), 0.82, 0.40), # forged black wrought iron
    "metal_galv":       ((0.40, 0.42, 0.45, 1.0), 0.82, 0.38),  # weathered zinc hardware/flashing
    "interior_plaster": ((0.44, 0.40, 0.34, 1.0), 0.00, 0.93),  # recessed/rear cavity plaster
    # Alley-specific semantic extensions (clearly documented PBR fallbacks)
    "rubble_stone":     ((0.23, 0.21, 0.18, 1.0), 0.02, 0.93),  # Valais metamorphic schist/gneiss rubble
    "rubble_stone_alt": ((0.33, 0.29, 0.24, 1.0), 0.02, 0.91),  # warm ochre/grey schist relief stone
    "timber_door_sage": ((0.30, 0.39, 0.32, 1.0), 0.00, 0.72),  # 33 Rue des Chateaux sage-green slats
    "brass_gilt":       ((0.80, 0.60, 0.22, 1.0), 0.90, 0.26),  # gilded scroll rosettes on hanging lantern
    "cast_iron":        ((0.085, 0.078, 0.072, 1.0), 0.74, 0.58), # weathered cast-iron manhole cover
}

TRI_BUDGETS: dict[str, tuple[int, int]] = {
    "chateaux_alley_wall_rubble_stepped": (450, 1600),
    "chateaux_alley_wall_plaster_bay":    (60, 280),
    "chateaux_alley_wall_pier":           (120, 480),
    "chateaux_alley_stair_flight":        (280, 960),
    "chateaux_alley_iron_balustrade":     (600, 3200),
    "chateaux_alley_wall_lantern":        (650, 3200),
    "chateaux_alley_granite_bollard":     (140, 520),
    "chateaux_alley_garage_cellar_door":  (280, 980),
    "chateaux_alley_drain_manhole":       (220, 1100),
}


def ensure_materials() -> dict[str, bpy.types.Material]:
    mats: dict[str, bpy.types.Material] = {}
    for name, (rgba, metallic, roughness) in SEMANTIC_MATERIALS.items():
        mat = bpy.data.materials.get(name)
        if mat is None:
            mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        mat.use_backface_culling = True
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
        mats[name] = mat
    return mats


# ---------------------------------------------------------------------------
# Closed 2-Manifold Mesh Builder in glTF Y-up space
# ---------------------------------------------------------------------------

class KitBuilder:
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

    @staticmethod
    def _tangent_frame(n_gltf: Vector) -> tuple[Vector, Vector]:
        n = n_gltf.normalized()
        ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
        if az >= ax and az >= ay:
            t = Vector((0.0, 1.0, 0.0)).cross(n).normalized()
            b = n.cross(t).normalized()
        elif ax >= ay:
            t = Vector((0.0, 1.0, 0.0)).cross(n).normalized()
            b = n.cross(t).normalized()
        else:
            t = Vector((1.0, 0.0, 0.0)) if n.y >= 0.0 else Vector((-1.0, 0.0, 0.0))
            b = n.cross(t).normalized()
        return t, b

    @staticmethod
    def _signed_volume(faces_pts: list[list[Vector]]) -> float:
        vol = 0.0
        for pts in faces_pts:
            p0 = pts[0]
            for i in range(1, len(pts) - 1):
                vol += p0.dot(pts[i].cross(pts[i + 1])) / 6.0
        return vol

    def _apply_metric_uv(self, face: bmesh.types.BMFace, pts_g: list[Vector], ao: float, mat_name: str):
        n_g = Vector((0.0, 0.0, 0.0))
        m = len(pts_g)
        for i in range(m):
            p0, p1 = pts_g[i], pts_g[(i + 1) % m]
            n_g.x += (p0.y - p1.y) * (p0.z + p1.z)
            n_g.y += (p0.z - p1.z) * (p0.x + p1.x)
            n_g.z += (p0.x - p1.x) * (p0.y + p1.y)
        n_g = Vector((0.0, 0.0, 1.0)) if n_g.length_squared < 1e-18 else n_g.normalized()
        t, b = self._tangent_frame(n_g)
        face.material_index = self.mat_idx(mat_name)
        ao_c = max(0.0, min(1.0, float(ao)))
        for p, loop in zip(pts_g, face.loops):
            loop[self.uv_layer].uv = (p.dot(t), p.dot(b))
            loop[self.col_layer] = (1.0, 1.0, ao_c, 1.0)

    def _apply_explicit_uv(self, face: bmesh.types.BMFace, uvs: list[tuple[float, float]], ao: float, mat_name: str):
        face.material_index = self.mat_idx(mat_name)
        ao_c = max(0.0, min(1.0, float(ao)))
        for uv, loop in zip(uvs, face.loops):
            loop[self.uv_layer].uv = uv
            loop[self.col_layer] = (1.0, 1.0, ao_c, 1.0)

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
        out: list[bmesh.types.BMFace] = []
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
            face.smooth = bool(smooth_faces and fi in smooth_faces)
            out.append(face)
        return out

    def add_box(
        self,
        x0: float, y0: float, z0: float,
        x1: float, y1: float, z1: float,
        mat: str,
        mat_front: str | None = None,
        mat_back: str | None = None,
        mat_top: str | None = None,
        ao: float = 0.94,
        ao_sides: float | None = None,
        ao_back: float | None = None,
        ao_top: float | None = None,
        ao_bottom: float | None = None,
        xform: Matrix | None = None,
    ):
        if x1 <= x0 + 1e-6 or y1 <= y0 + 1e-6 or z1 <= z0 + 1e-6:
            return []
        verts = [
            Vector((x0, y0, z0)), Vector((x1, y0, z0)), Vector((x1, y1, z0)), Vector((x0, y1, z0)),
            Vector((x0, y0, z1)), Vector((x1, y0, z1)), Vector((x1, y1, z1)), Vector((x0, y1, z1)),
        ]
        if xform is not None:
            verts = [xform @ v for v in verts]
        faces = [
            (4, 5, 6, 7),  # +Z front
            (1, 0, 3, 2),  # -Z back
            (5, 1, 2, 6),  # +X right
            (0, 4, 7, 3),  # -X left
            (7, 6, 2, 3),  # +Y top
            (0, 1, 5, 4),  # -Y bottom
        ]
        mats = [mat_front or mat, mat_back or mat, mat, mat, mat_top or mat, mat]
        sa = ao if ao_sides is None else ao_sides
        ba = ao if ao_back is None else ao_back
        ta = min(1.0, ao + 0.04) if ao_top is None else ao_top
        bta = max(0.45, ao - 0.16) if ao_bottom is None else ao_bottom
        aos = [ao, ba, sa, sa, ta, bta]
        return self.add_closed_polyhedron(verts, faces, mats, aos)

    def add_beveled_top_box(
        self,
        x0: float, y0: float, z0: float,
        x1: float, y1: float, z1: float,
        bevel: float,
        mat: str,
        ao: float = 0.96,
        ao_sides: float = 0.86,
        ao_bottom: float = 0.68,
    ):
        """Box whose +Y top edges are chamfered inward by bevel (coping caps & sills)."""
        b = min(bevel, (x1 - x0) * 0.25, (z1 - z0) * 0.25, (y1 - y0) * 0.60)
        ym = y1 - b
        verts = [
            Vector((x0, y0, z0)), Vector((x1, y0, z0)), Vector((x1, y0, z1)), Vector((x0, y0, z1)),
            Vector((x0, ym, z0)), Vector((x1, ym, z0)), Vector((x1, ym, z1)), Vector((x0, ym, z1)),
            Vector((x0 + b, y1, z0 + b)), Vector((x1 - b, y1, z0 + b)),
            Vector((x1 - b, y1, z1 - b)), Vector((x0 + b, y1, z1 - b)),
        ]
        faces = [
            (0, 1, 2, 3),        # bottom -Y
            (8, 11, 10, 9),      # top +Y
            (0, 4, 5, 1),        # -Z lower
            (1, 5, 6, 2),        # +X lower
            (2, 6, 7, 3),        # +Z lower
            (3, 7, 4, 0),        # -X lower
            (4, 8, 9, 5),        # -Z chamfer
            (5, 9, 10, 6),       # +X chamfer
            (6, 10, 11, 7),      # +Z chamfer
            (7, 11, 8, 4),       # -X chamfer
        ]
        aos = [ao_bottom, min(1.0, ao + 0.04)] + [ao_sides] * 4 + [ao] * 4
        return self.add_closed_polyhedron(verts, faces, mat, aos)

    def add_beveled_front_box(
        self,
        x0: float, y0: float, z0: float,
        x1: float, y1: float, z1: float,
        bevel: float,
        mat: str,
        ao: float = 0.94,
        ao_sides: float = 0.80,
    ):
        """Box whose +Z front face is chamfered (rusticated rubble stones & timber slats)."""
        b = min(bevel, (x1 - x0) * 0.32, (y1 - y0) * 0.32, (z1 - z0) * 0.65)
        zm = z1 - b
        verts = [
            Vector((x0, y0, z0)), Vector((x1, y0, z0)), Vector((x1, y1, z0)), Vector((x0, y1, z0)),
            Vector((x0, y0, zm)), Vector((x1, y0, zm)), Vector((x1, y1, zm)), Vector((x0, y1, zm)),
            Vector((x0 + b, y0 + b, z1)), Vector((x1 - b, y0 + b, z1)),
            Vector((x1 - b, y1 - b, z1)), Vector((x0 + b, y1 - b, z1)),
        ]
        faces = [
            (1, 0, 3, 2), (5, 1, 2, 6), (0, 4, 7, 3), (7, 6, 2, 3), (0, 1, 5, 4),
            (8, 9, 10, 11),
            (4, 5, 9, 8), (5, 6, 10, 9), (6, 7, 11, 10), (7, 4, 8, 11),
        ]
        aos = [ao_sides] * 5 + [ao] + [ao_sides * 1.06] * 4
        return self.add_closed_polyhedron(verts, faces, mat, aos)

    def add_frustum_y(
        self,
        cx: float, cz: float,
        y0: float, y1: float,
        rx0: float, rz0: float,
        rx1: float, rz1: float,
        sides: int,
        mat: str,
        ao: float = 0.92,
        rot_y: float = 0.0,
        smooth: bool = False,
    ):
        """Closed vertical tapered prism/cylinder along +Y (supports square via sides=4, rot_y=pi/4)."""
        verts: list[Vector] = []
        for y, rx, rz in ((y0, rx0, rz0), (y1, rx1, rz1)):
            for k in range(sides):
                ang = rot_y + 2.0 * math.pi * k / sides
                verts.append(Vector((cx + math.cos(ang) * rx, y, cz + math.sin(ang) * rz)))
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

    def add_pyramid_y(
        self,
        cx: float, cz: float,
        y0: float, y1: float,
        r0: float,
        sides: int,
        mat: str,
        ao: float = 0.94,
        rot_y: float = 0.0,
        smooth: bool = False,
    ):
        verts: list[Vector] = []
        for k in range(sides):
            ang = rot_y + 2.0 * math.pi * k / sides
            verts.append(Vector((cx + math.cos(ang) * r0, y0, cz + math.sin(ang) * r0)))
        apex = sides
        verts.append(Vector((cx, y1, cz)))
        faces: list[tuple[int, ...]] = [tuple(reversed(range(sides)))]
        smooth_set: set[int] = set()
        for k in range(sides):
            kn = (k + 1) % sides
            fi = len(faces)
            faces.append((k, kn, apex))
            if smooth:
                smooth_set.add(fi)
        return self.add_closed_polyhedron(verts, faces, mat, ao, smooth_faces=smooth_set or None)

    def add_cylinder_bar(
        self,
        p0: Sequence[float],
        p1: Sequence[float],
        radius: float,
        sides: int,
        mat: str,
        ao: float = 0.88,
        smooth: bool = False,
    ):
        a = Vector((float(p0[0]), float(p0[1]), float(p0[2])))
        b = Vector((float(p1[0]), float(p1[1]), float(p1[2])))
        axis = b - a
        if axis.length < 1e-5:
            return []
        d = axis.normalized()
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

    def add_tube_path(
        self,
        pts: Sequence[Sequence[float]],
        radius: float,
        sides: int,
        mat: str,
        closed: bool = False,
        ao: float = 0.88,
        smooth: bool = True,
    ):
        """Extrude a closed 2-manifold tube along a 3D polyline (for wrought-iron scrolls!)."""
        pv = [Vector((float(p[0]), float(p[1]), float(p[2]))) for p in pts]
        n = len(pv)
        if n < (3 if closed else 2):
            return []

        rings: list[list[Vector]] = []
        prev_u: Vector | None = None
        for i in range(n):
            if closed:
                t = (pv[(i + 1) % n] - pv[(i - 1) % n]).normalized()
            elif i == 0:
                t = (pv[1] - pv[0]).normalized()
            elif i == n - 1:
                t = (pv[-1] - pv[-2]).normalized()
            else:
                t = (pv[i + 1] - pv[i - 1]).normalized()
            if t.length_squared < 1e-12:
                t = Vector((0.0, 1.0, 0.0))
            if prev_u is None:
                helper = Vector((0.0, 0.0, 1.0)) if abs(t.z) < 0.85 else Vector((1.0, 0.0, 0.0))
                u = helper.cross(t).normalized()
            else:
                u = prev_u - t * prev_u.dot(t)
                if u.length_squared < 1e-10:
                    helper = Vector((0.0, 0.0, 1.0)) if abs(t.z) < 0.85 else Vector((1.0, 0.0, 0.0))
                    u = helper.cross(t).normalized()
                else:
                    u.normalize()
            v = t.cross(u).normalized()
            prev_u = u
            ring = []
            for k in range(sides):
                ang = 2.0 * math.pi * k / sides
                ring.append(pv[i] + (u * math.cos(ang) + v * math.sin(ang)) * radius)
            rings.append(ring)

        verts: list[Vector] = [pt for ring in rings for pt in ring]
        faces: list[tuple[int, ...]] = []
        smooth_set: set[int] = set()
        seg_count = n if closed else (n - 1)
        for i in range(seg_count):
            ni = (i + 1) % n
            b0 = i * sides
            b1 = ni * sides
            for k in range(sides):
                kn = (k + 1) % sides
                fi = len(faces)
                faces.append((b0 + k, b0 + kn, b1 + kn, b1 + k))
                if smooth:
                    smooth_set.add(fi)
        if not closed:
            faces.append(tuple(reversed(range(sides))))
            last = (n - 1) * sides
            faces.append(tuple(range(last, last + sides)))
        return self.add_closed_polyhedron(verts, faces, mat, ao, smooth_faces=smooth_set or None)

    def add_torus_ring(
        self,
        center: Sequence[float],
        normal_axis: str,
        major_r: float,
        minor_r: float,
        major_segs: int,
        minor_segs: int,
        mat: str,
        ao: float = 0.88,
        smooth: bool = False,
    ):
        cx, cy, cz = float(center[0]), float(center[1]), float(center[2])
        pts = []
        for i in range(major_segs):
            a = 2.0 * math.pi * i / major_segs
            ca, sa = math.cos(a) * major_r, math.sin(a) * major_r
            if normal_axis == "z":
                pts.append((cx + ca, cy + sa, cz))
            elif normal_axis == "x":
                pts.append((cx, cy + ca, cz + sa))
            else:
                pts.append((cx + ca, cy, cz + sa))
        return self.add_tube_path(pts, minor_r, minor_segs, mat, closed=True, ao=ao, smooth=smooth)

    def add_disc_or_quad_pane(
        self,
        p0: Vector, p1: Vector, p2: Vector, p3: Vector,
        thickness: float,
        mat: str = "window_glass",
        ao: float = 0.65,
    ):
        """Thin closed 4-sided glass pane with normalized [0,1]x[0,1] UVs on outer face."""
        n = (p1 - p0).cross(p2 - p0).normalized()
        off = -n * thickness
        q0, q1, q2, q3 = p0 + off, p1 + off, p2 + off, p3 + off
        verts = [q0, q1, q2, q3, p0, p1, p2, p3]
        faces = [
            (4, 5, 6, 7), (1, 0, 3, 2),
            (5, 1, 2, 6), (0, 4, 7, 3), (7, 6, 2, 3), (0, 1, 5, 4),
        ]
        uvs: list[list[tuple[float, float]] | None] = [
            [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)],
            [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)],
            [(0.0, 0.0), (0.05, 0.0), (0.05, 1.0), (0.0, 1.0)],
            [(0.0, 0.0), (0.05, 0.0), (0.05, 1.0), (0.0, 1.0)],
            [(0.0, 0.0), (1.0, 0.0), (1.0, 0.05), (0.0, 0.05)],
            [(0.0, 0.0), (1.0, 0.0), (1.0, 0.05), (0.0, 0.05)],
        ]
        return self.add_closed_polyhedron(verts, faces, mat, ao, face_uvs=uvs)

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
            t, b = self._tangent_frame(n_g.normalized())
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
# Strict Watertight / Winding / Degenerate Audit
# ---------------------------------------------------------------------------

def audit_mesh_integrity(obj: bpy.types.Object) -> dict:
    mesh = obj.data
    bm = bmesh.new()
    bm.from_mesh(mesh)
    bm.verts.ensure_lookup_table()
    bm.edges.ensure_lookup_table()
    bm.faces.ensure_lookup_table()

    degen = sum(1 for f in bm.faces if f.calc_area() < 1e-10)
    boundary = sum(1 for e in bm.edges if len(e.link_faces) == 1)
    non_manifold = sum(1 for e in bm.edges if len(e.link_faces) != 2)

    # Check half-edge consistency across every shared edge
    bad_winding_edges = 0
    for e in bm.edges:
        if len(e.link_faces) == 2:
            l0, l1 = e.link_loops[0], e.link_loops[1]
            if l0.vert == l1.vert:
                bad_winding_edges += 1

    # Check per-connected-shell signed volume > 0 (zero inverted shells)
    visited: set[int] = set()
    inverted_shells = 0
    shell_count = 0
    for f in bm.faces:
        if f.index in visited:
            continue
        shell_count += 1
        comp: list[bmesh.types.BMFace] = []
        q = collections.deque([f])
        visited.add(f.index)
        while q:
            cur = q.popleft()
            comp.append(cur)
            for e in cur.edges:
                for nf in e.link_faces:
                    if nf.index not in visited:
                        visited.add(nf.index)
                        q.append(nf)
        vol = 0.0
        for cf in comp:
            vs = [v.co for v in cf.verts]
            for i in range(1, len(vs) - 1):
                vol += vs[0].dot(vs[i].cross(vs[i + 1])) / 6.0
        if vol <= 0.0:
            inverted_shells += 1

    bm.free()
    return {
        "shells": shell_count,
        "degenerateTris": degen,
        "boundaryEdges": boundary,
        "nonManifoldEdges": non_manifold,
        "badWindingEdges": bad_winding_edges,
        "invertedShells": inverted_shells,
    }


# ---------------------------------------------------------------------------
# 1. Stepped Rubble-Stone & Plastered Garden Wall (27 & 33 Rue des Chateaux)
# ---------------------------------------------------------------------------

def build_wall_rubble_stepped(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """3.00 m wide stepped Valais schist/rubble-stone & weathered plaster wall.

    Tier A (X in [-1.50, 0.00]): top coping at Y = 2.52 m.
    Tier B (X in [0.00, +1.50]): top coping at Y = 2.12 m (0.40 m drop step).
    Lower band features proud staggered Valais schist rubble courses over a
    recessed mortar core, matching 27 Rue des Chateaux spalled render sections.
    Skirt buried to Y = -0.80 m for steep alley slopes.
    """
    kb = KitBuilder("chateaux_alley_wall_rubble_stepped", mats)
    y_bot = -0.80
    z_back, z_front = -0.52, 0.00

    # Tier A core (higher left section)
    kb.add_box(-1.50, y_bot, z_back, 0.00, 1.32, -0.04, "concrete_slab", mat_back="rubble_stone", ao=0.78, ao_back=0.80)
    kb.add_box(-1.50, 1.32, z_back, 0.00, 2.38, z_front, "wall_primary", mat_back="wall_primary", ao=0.92, ao_back=0.82)
    # Tier A flat horizontal limestone coping cap (overhangs front & back)
    kb.add_beveled_top_box(-1.50, 2.38, z_back - 0.055, 0.035, 2.52, z_front + 0.06, 0.024, "stone_trim", ao=0.98)

    # Tier B core (stepped lower right section)
    kb.add_box(0.00, y_bot, z_back, 1.50, 1.12, -0.04, "concrete_slab", mat_back="rubble_stone", ao=0.78, ao_back=0.80)
    kb.add_box(0.00, 1.12, z_back, 1.50, 1.98, z_front, "wall_primary", mat_back="wall_primary", ao=0.92, ao_back=0.82)
    # Tier B flat horizontal limestone coping cap
    kb.add_beveled_top_box(0.00, 1.98, z_back - 0.055, 1.50, 2.12, z_front + 0.06, 0.024, "stone_trim", ao=0.98)

    # Subtle weathered plaster transition ledge where spalled plaster meets rubble
    kb.add_box(-1.50, 1.29, -0.042, 0.00, 1.34, 0.008, "wall_primary", ao=0.86)
    kb.add_box(0.00, 1.09, -0.042, 1.50, 1.14, 0.008, "wall_primary", ao=0.86)

    # Hand-laid staggered Valais schist/gneiss rubble relief blocks on lower faces
    # Deterministic varied widths & slight depths for crisp raking-sun masonry read
    def populate_rubble(x_start: float, x_end: float, y_lo: float, y_hi: float, seed: int):
        row_h = 0.195
        y = y_lo
        row_idx = 0
        while y < y_hi - 0.06:
            rh = min(row_h, y_hi - y)
            x = x_start
            col = 0
            # Alternate half-offset courses
            if row_idx % 2 == 1:
                w0 = 0.20 + ((seed + row_idx * 7) % 3) * 0.04
                w = min(w0, x_end - x)
                if w > 0.08:
                    h_var = ((seed + row_idx * 11 + col) % 3) * 0.014
                    mat_s = "rubble_stone_alt" if (row_idx + col + seed) % 3 == 0 else "rubble_stone"
                    proj = 0.012 + ((row_idx * 5 + col * 3 + seed) % 4) * 0.010
                    kb.add_beveled_front_box(
                        x + 0.012, y + 0.012, -0.045, x + w - 0.012, y + rh - 0.012, proj,
                        bevel=0.018 + h_var * 0.3, mat=mat_s, ao=0.90 + (col % 2) * 0.04, ao_sides=0.70
                    )
                x += w
                col += 1
            while x < x_end - 0.05:
                pat = (seed * 3 + row_idx * 13 + col * 7) % 5
                w = [0.34, 0.44, 0.28, 0.48, 0.38][pat]
                if x + w > x_end - 0.04:
                    w = x_end - x
                mat_s = "rubble_stone_alt" if (row_idx + col * 2 + seed) % 3 == 0 else "rubble_stone"
                proj = 0.014 + ((row_idx * 3 + col * 5 + seed) % 4) * 0.011
                kb.add_beveled_front_box(
                    x + 0.012, y + 0.012, -0.045, x + w - 0.012, y + rh - 0.012, proj,
                    bevel=0.020, mat=mat_s, ao=0.88 + ((row_idx + col) % 3) * 0.03, ao_sides=0.68
                )
                x += w
                col += 1
            y += rh
            row_idx += 1

    populate_rubble(-1.50, 0.00, 0.04, 1.29, seed=1)
    populate_rubble(0.00, 1.50, 0.04, 1.09, seed=4)

    # Low stone footing strip across front base (-0.04..+0.045)
    kb.add_box(-1.50, y_bot, -0.045, 1.50, 0.045, 0.045, "plinth_stone", ao=0.78)
    return kb.finish()


# ---------------------------------------------------------------------------
# 2. Weathered Plaster Garden / Retaining Wall Bay (14, 33 & Uphill #41)
# ---------------------------------------------------------------------------

def build_wall_plaster_bay(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """3.00 m clean weathered plaster retaining/garden wall with granite plinth
    and overhanging flat horizontal dressed limestone coping cap."""
    kb = KitBuilder("chateaux_alley_wall_plaster_bay", mats)
    y_bot = -0.80
    # Granite/concrete base plinth
    kb.add_box(-1.50, y_bot, -0.54, 1.50, 0.42, 0.025, "plinth_stone", ao=0.84, ao_back=0.80)
    kb.add_beveled_top_box(-1.50, 0.42, -0.545, 1.50, 0.46, 0.032, 0.016, "stone_trim", ao=0.90)
    # Plaster main shaft
    kb.add_box(-1.50, 0.46, -0.52, 1.50, 1.98, 0.00, "wall_primary", ao=0.94, ao_back=0.82)
    # Flat horizontal pale limestone coping cap
    kb.add_beveled_top_box(-1.50, 1.98, -0.575, 1.50, 2.12, 0.06, 0.024, "stone_trim", ao=0.98)
    return kb.finish()


# ---------------------------------------------------------------------------
# 3. Square Rubble-Stone & Limestone Gate Pier (Rue des Chateaux Plaza)
# ---------------------------------------------------------------------------

def build_wall_pier(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """0.77 x 2.28 m square masonry gate/corner pier with quoin relief and cap."""
    kb = KitBuilder("chateaux_alley_wall_pier", mats)
    # Buried foundation + chamfered granite plinth
    kb.add_box(-0.34, -0.80, -0.34, 0.34, 0.24, 0.34, "plinth_stone", ao=0.82)
    kb.add_beveled_top_box(-0.36, 0.24, -0.36, 0.36, 0.32, 0.36, 0.022, "stone_trim", ao=0.92)
    # Core shaft
    kb.add_box(-0.31, 0.32, -0.31, 0.31, 2.06, 0.31, "rubble_stone", ao=0.88)
    # Alternating corner quoin bands (6 crisp courses)
    for i in range(6):
        y0 = 0.34 + i * 0.285
        y1 = y0 + 0.255
        if i % 2 == 0:
            kb.add_box(-0.335, y0, -0.335, 0.335, y1, 0.335, "stone_trim" if i in (0, 5) else "rubble_stone_alt", ao=0.94)
        else:
            kb.add_box(-0.325, y0, -0.325, 0.325, y1, 0.325, "rubble_stone", ao=0.90)
    # Overhanging chamfered limestone cap + low crown
    kb.add_beveled_top_box(-0.385, 2.06, -0.385, 0.385, 2.19, 0.385, 0.028, "stone_trim", ao=0.98)
    kb.add_beveled_top_box(-0.29, 2.19, -0.29, 0.29, 2.28, 0.29, 0.045, "stone_trim", ao=1.00)
    return kb.finish()


# ---------------------------------------------------------------------------
# 4. Stepped Granite Stair Flight + Cheek Parapets (Plaza Descent)
# ---------------------------------------------------------------------------

def build_stair_flight(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """2.70 m wide (2.10 m clear tread), 2.60 m run, 1.60 m rise (8 steps)
    with solid buried foundation and stepped coping-capped cheek walls."""
    kb = KitBuilder("chateaux_alley_stair_flight", mats)
    steps = 8
    run = 0.325
    rise = 0.20
    hw_clear = 1.05
    cheek_w = 0.30
    y_bot = -0.80

    # 8 solid granite steps descending from Z = -2.60 (Y = 1.60) to Z = 0.00 (Y = 0.00)
    for i in range(steps):
        y_top = (steps - i) * rise
        z0 = -steps * run + i * run
        z1 = z0 + run
        # Solid riser/body down to burial skirt
        kb.add_box(-hw_clear, y_bot, z0, hw_clear, y_top - 0.055, z1, "concrete_slab", ao=0.84)
        # Overhanging bullnose granite tread slab
        kb.add_beveled_top_box(-hw_clear, y_top - 0.055, z0, hw_clear, y_top, z1 + 0.032, 0.014, "plinth_stone", ao=0.95)

    # Stepped cheek parapet walls flanking left and right (3 crisp tiers)
    tiers = [
        (-steps * run, -1.72, 2.10),
        (-1.72, -0.86, 1.56),
        (-0.86, 0.06, 1.02),
    ]
    for side in (-1, 1):
        if side < 0:
            x0, x1 = -hw_clear - cheek_w, -hw_clear
        else:
            x0, x1 = hw_clear, hw_clear + cheek_w
        for tz0, tz1, ty_top in tiers:
            kb.add_box(x0, y_bot, tz0, x1, 0.25, tz1, "rubble_stone", ao=0.82)
            kb.add_box(x0, 0.25, tz0, x1, ty_top - 0.11, tz1, "wall_primary", ao=0.92)
            kb.add_beveled_top_box(
                x0 - 0.03, ty_top - 0.11, tz0 - 0.02,
                x1 + 0.03, ty_top, tz1 + 0.02,
                0.018, "stone_trim", ao=0.98
            )
    return kb.finish()


# ---------------------------------------------------------------------------
# 5. Ornamental Wrought-Iron Balustrade Fence (14 Rue des Chateaux)
# ---------------------------------------------------------------------------

def build_iron_balustrade(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """2.50 m wide x 1.08 m tall wrought-iron balustrade fence with scrolled
    upper/lower frieze rings matching 14 Rue des Chateaux right foreground."""
    kb = KitBuilder("chateaux_alley_iron_balustrade", mats)
    hw = 1.25

    # Corner square posts with embedded mounting stubs & pyramid finials
    for px in (-hw + 0.026, hw - 0.026):
        kb.add_box(px - 0.026, -0.08, -0.026, px + 0.026, 0.99, 0.026, "metal_dark", ao=0.88)
        kb.add_box(px - 0.044, -0.01, -0.044, px + 0.044, 0.025, 0.044, "metal_dark", ao=0.80)
        kb.add_box(px - 0.036, 0.99, -0.036, px + 0.036, 1.018, 0.036, "metal_dark", ao=0.92)
        kb.add_pyramid_y(px, 0.0, 1.018, 1.08, 0.038, 4, "metal_dark", ao=0.96, rot_y=math.pi / 4.0)

    # Four horizontal flat forged rails (top handrail, upper frieze, lower frieze, bottom rail)
    rail_specs = [
        (0.928, 0.966, 0.032),  # molded wide top handrail
        (0.752, 0.778, 0.018),  # upper frieze divider
        (0.228, 0.254, 0.018),  # lower frieze divider
        (0.088, 0.118, 0.022),  # bottom rail
    ]
    for y0, y1, hz in rail_specs:
        kb.add_box(-hw + 0.052, y0, -hz, hw - 0.052, y1, hz, "metal_dark", ao=0.90)

    # Vertical forged iron pickets (8 bays across inner 2.396 m)
    n_bays = 8
    span_x0 = -hw + 0.052
    span_x1 = hw - 0.052
    bay_w = (span_x1 - span_x0) / n_bays
    for i in range(1, n_bays):
        vx = span_x0 + i * bay_w
        kb.add_box(vx - 0.010, 0.118, -0.010, vx + 0.010, 0.928, 0.010, "metal_dark", ao=0.86)
        # Small mid-height forged collar node on alternate pickets
        if i % 2 == 0:
            kb.add_box(vx - 0.018, 0.49, -0.018, vx + 0.018, 0.53, 0.018, "metal_dark", ao=0.90)

    # Center ornamental slim secondary picket + upper circular scroll ring + lower oval scroll ring per bay
    for i in range(n_bays):
        bx = span_x0 + (i + 0.5) * bay_w
        # Middle vertical bar inside central tall zone
        kb.add_box(bx - 0.007, 0.254, -0.007, bx + 0.007, 0.752, 0.007, "metal_dark", ao=0.85)
        # Upper frieze scrolled circular ring (welded solidly into rails y=0.778 and y=0.928)
        kb.add_torus_ring((bx, 0.853, 0.0), "z", major_r=0.072, minor_r=0.0095, major_segs=12, minor_segs=4, mat="metal_dark", ao=0.90)
        # Lower frieze scrolled circular ring (welded solidly into rails y=0.118 and y=0.228)
        kb.add_torus_ring((bx, 0.173, 0.0), "z", major_r=0.053, minor_r=0.0090, major_segs=10, minor_segs=4, mat="metal_dark", ao=0.88)
        # Alternating top rosette scroll accent welded to upper ring via crossed wrought-iron bars
        if i % 2 == 0:
            kb.add_box(bx - 0.072, 0.847, -0.006, bx + 0.072, 0.859, 0.006, "metal_dark", ao=0.86)
            kb.add_box(bx - 0.006, 0.781, -0.006, bx + 0.006, 0.925, 0.006, "metal_dark", ao=0.86)
            kb.add_box(bx - 0.015, 0.838, -0.011, bx + 0.015, 0.868, 0.011, "brass_gilt", ao=0.94)

    return kb.finish()


# ---------------------------------------------------------------------------
# 6. Scrolled Wrought-Iron Wall-Mounted Hanging Lantern (33 & Alley #41)
# ---------------------------------------------------------------------------

def build_wall_lantern(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """Signature scrolled wrought-iron wall-mounted hanging lantern with gilded
    rosette accents and tapered hexagonal lantern cage (33 Rue des Chateaux & #41).

    Back plate rests flush on wall plane Z = 0.0; bracket projects to +Z = 0.96 m.
    """
    kb = KitBuilder("chateaux_alley_wall_lantern", mats)

    # Wall mounting spine bar & bolted plates (Z = -0.016..+0.016)
    kb.add_box(-0.022, -0.14, -0.016, 0.022, 0.72, 0.016, "metal_dark", ao=0.88)
    for by in (-0.06, 0.28, 0.62):
        kb.add_box(-0.048, by - 0.048, -0.016, 0.048, by + 0.048, 0.020, "metal_dark", ao=0.84)
        kb.add_frustum_y(0.0, 0.028, by - 0.014, by + 0.014, 0.014, 0.012, 0.014, 0.012, 6, "metal_galv", ao=0.90)

    # Main horizontal tie strut from wall plate out to lantern neck
    kb.add_box(-0.012, 0.42, 0.012, 0.012, 0.448, 0.64, "metal_dark", ao=0.90)

    # Smoothly interpolated curved swan-neck upper bracket arm (Catmull-Rom)
    def catmull_rom(cps: list[Vector], sub: int = 3) -> list[Vector]:
        pts: list[Vector] = []
        n = len(cps)
        for i in range(n - 1):
            p0 = cps[max(0, i - 1)]
            p1 = cps[i]
            p2 = cps[i + 1]
            p3 = cps[min(n - 1, i + 2)]
            for s in range(sub):
                t = s / sub
                t2 = t * t
                t3 = t2 * t
                v = 0.5 * (
                    (2.0 * p1)
                    + (-p0 + p2) * t
                    + (2.0 * p0 - 5.0 * p1 + 4.0 * p2 - p3) * t2
                    + (-p0 + 3.0 * p1 - 3.0 * p2 + p3) * t3
                )
                pts.append(v)
        pts.append(cps[-1])
        return pts

    ctrl = [Vector(p) for p in (
        (0.0, 0.66, 0.01),
        (0.0, 0.74, 0.16),
        (0.0, 0.85, 0.35),
        (0.0, 0.81, 0.55),
        (0.0, 0.66, 0.70),
        (0.0, 0.49, 0.78),
        (0.0, 0.40, 0.78),
    )]
    kb.add_tube_path(catmull_rom(ctrl, sub=3), radius=0.013, sides=6, mat="metal_dark", closed=False, ao=0.92, smooth=True)

    # Lower S-scroll brace curving smoothly from low spine (Y=0.02) up to horizontal strut (Z=0.52)
    s_ctrl = [Vector(p) for p in (
        (0.0, 0.02, 0.02),
        (0.0, 0.00, 0.14),
        (0.0, 0.12, 0.24),
        (0.0, 0.32, 0.30),
        (0.0, 0.41, 0.43),
        (0.0, 0.43, 0.56),
    )]
    kb.add_tube_path(catmull_rom(s_ctrl, sub=2), radius=0.010, sides=5, mat="metal_dark", closed=False, ao=0.88, smooth=True)

    # Upper C-scroll volute nested smoothly between horizontal strut & swan-neck arch
    c_ctrl = [Vector(p) for p in (
        (0.0, 0.45, 0.12),
        (0.0, 0.55, 0.10),
        (0.0, 0.65, 0.18),
        (0.0, 0.69, 0.32),
        (0.0, 0.60, 0.44),
        (0.0, 0.48, 0.40),
    )]
    kb.add_tube_path(catmull_rom(c_ctrl, sub=2), radius=0.009, sides=5, mat="metal_dark", closed=False, ao=0.88, smooth=True)

    # Ornamental scrollwork curls + gilded brass rosette medallions welded via crossed forged spokes
    rosette_centers = [
        (0.0, 0.60, 0.22),
        (0.0, 0.49, 0.43),
        (0.0, 0.72, 0.58),
        (0.0, 0.22, 0.26),
    ]
    for rx, ry, rz in rosette_centers:
        kb.add_torus_ring((rx, ry, rz), "x", major_r=0.054, minor_r=0.009, major_segs=10, minor_segs=4, mat="metal_dark", ao=0.90)
        kb.add_cylinder_bar((rx, ry - 0.056, rz), (rx, ry + 0.056, rz), 0.0055, 4, "metal_dark", ao=0.86)
        kb.add_cylinder_bar((rx, ry, rz - 0.056), (rx, ry, rz + 0.056), 0.0055, 4, "metal_dark", ao=0.86)
        kb.add_cylinder_bar((-0.020, ry, rz), (0.020, ry, rz), 0.024, 6, "brass_gilt", ao=0.98, smooth=False)

    # Drop hanging ring & vertical stem at lantern center Z = 0.78
    lz = 0.78
    kb.add_torus_ring((0.0, 0.38, lz), "x", major_r=0.028, minor_r=0.006, major_segs=8, minor_segs=4, mat="metal_dark", ao=0.90)
    kb.add_cylinder_bar((0.0, 0.28, lz), (0.0, 0.36, lz), 0.008, 6, "metal_dark", ao=0.88)

    # Tapered hexagonal wrought-iron lantern cage
    r_bot = 0.105
    r_top = 0.168
    y_bot = -0.14
    y_top = 0.16
    sides = 6
    # Bottom hex collar + top hex eave collar
    kb.add_frustum_y(0.0, lz, y_bot - 0.025, y_bot, r_bot * 0.84, r_bot * 0.84, r_bot, r_bot, sides, "metal_dark", ao=0.82)
    kb.add_frustum_y(0.0, lz, y_top, y_top + 0.028, r_top, r_top, r_top * 1.12, r_top * 1.12, sides, "metal_dark", ao=0.92)
    # Bottom finial pendant
    kb.add_pyramid_y(0.0, lz, y_bot - 0.025, y_bot - 0.095, 0.042, sides, "metal_dark", ao=0.78)
    # Peaked hexagonal pagoda hood + vent chimney + top finial spire
    kb.add_frustum_y(0.0, lz, y_top + 0.028, y_top + 0.115, r_top * 1.14, r_top * 1.14, 0.056, 0.056, sides, "metal_dark", ao=0.95)
    kb.add_frustum_y(0.0, lz, y_top + 0.115, y_top + 0.155, 0.046, 0.046, 0.046, 0.046, sides, "metal_dark", ao=0.92)
    kb.add_pyramid_y(0.0, lz, y_top + 0.155, y_top + 0.215, 0.058, sides, "metal_dark", ao=0.96)

    # 6 corner ribs + 6 individual normalized glass panes
    for k in range(sides):
        a0 = 2.0 * math.pi * k / sides
        a1 = 2.0 * math.pi * (k + 1) / sides
        p_b0 = Vector((math.cos(a0) * r_bot, y_bot, lz + math.sin(a0) * r_bot))
        p_t0 = Vector((math.cos(a0) * r_top, y_top, lz + math.sin(a0) * r_top))
        p_b1 = Vector((math.cos(a1) * r_bot, y_bot, lz + math.sin(a1) * r_bot))
        p_t1 = Vector((math.cos(a1) * r_top, y_top, lz + math.sin(a1) * r_top))
        kb.add_cylinder_bar(p_b0, p_t0, 0.0085, 4, "metal_dark", ao=0.90)
        # Glass pane seated solidly inside hexagonal corner ribs & top/bottom collars
        kb.add_disc_or_quad_pane(
            p_b1.lerp(p_b0, 0.01).lerp(p_t1.lerp(p_t0, 0.01), -0.02),
            p_b0.lerp(p_b1, 0.01).lerp(p_t0.lerp(p_t1, 0.01), -0.02),
            p_t0.lerp(p_t1, 0.01).lerp(p_b0.lerp(p_b1, 0.01), -0.02),
            p_t1.lerp(p_t0, 0.01).lerp(p_b1.lerp(p_b0, 0.01), -0.02),
            thickness=0.012,
            mat="window_glass",
            ao=0.66,
        )

    return kb.finish()


# ---------------------------------------------------------------------------
# 7. Stepped Valais Granite Bollard (11 Rue du Tunnel & 14 Plaza)
# ---------------------------------------------------------------------------

def build_granite_bollard(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """0.34 x 0.92 m stepped Valais granite bollard with chamfered shaft,
    pyramid crown, embedded root skirt, and forged iron chain-eye loops."""
    kb = KitBuilder("chateaux_alley_granite_bollard", mats)
    # Buried root skirt (-0.30..0.005)
    kb.add_box(-0.16, -0.30, -0.16, 0.16, 0.005, 0.16, "plinth_stone", ao=0.68)
    # Stepped wide plinth collar
    kb.add_beveled_top_box(-0.17, -0.005, -0.17, 0.17, 0.19, 0.17, 0.024, "plinth_stone", ao=0.88)
    # Mid stepped square-chamfer shaft
    kb.add_beveled_top_box(-0.14, 0.184, -0.14, 0.14, 0.48, 0.14, 0.022, "plinth_stone", ao=0.92)
    # Tapered octagonal upper shaft
    kb.add_frustum_y(0.0, 0.0, 0.474, 0.785, 0.132, 0.132, 0.114, 0.114, 8, "stone_trim", ao=0.95, rot_y=math.pi / 8.0)
    # Neck ring collar & pyramid crown cap
    kb.add_frustum_y(0.0, 0.0, 0.78, 0.825, 0.105, 0.105, 0.118, 0.118, 8, "plinth_stone", ao=0.90, rot_y=math.pi / 8.0)
    kb.add_pyramid_y(0.0, 0.0, 0.825, 0.92, 0.118, 8, "stone_trim", ao=0.98, rot_y=math.pi / 8.0)
    # Forged iron chain eye rings on -X and +X faces (14 Rue des Chateaux plaza bollards)
    for sx in (-1.0, 1.0):
        kb.add_cylinder_bar((sx * 0.11, 0.65, 0.0), (sx * 0.145, 0.65, 0.0), 0.011, 6, "metal_dark", ao=0.84)
        kb.add_torus_ring((sx * 0.158, 0.635, 0.0), "z", major_r=0.024, minor_r=0.006, major_segs=8, minor_segs=4, mat="metal_dark", ao=0.88)
    return kb.finish()


# ---------------------------------------------------------------------------
# 8. Recessed Timber Garage / Cellar Door (33 Rue des Chateaux & 11 Tunnel)
# ---------------------------------------------------------------------------

def build_garage_cellar_door(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """2.50 x 2.80 m bay with deep 0.28 m plaster reveal, dressed pale limestone
    surround pilasters & lintel, granite threshold sill, and 14-slat weathered
    sage-green recessed timber garage door (matching 33 Rue des Chateaux)."""
    kb = KitBuilder("chateaux_alley_garage_cellar_door", mats)
    hw = 1.25
    y_bot, y_top = -0.40, 2.80
    z_back, z_reveal = -0.50, -0.28
    ox0, ox1, oy0, oy1 = -0.88, 0.88, 0.06, 2.24

    # Watertight surround wall piers, apron, header, and backing cavity
    kb.add_box(-hw, y_bot, z_back, ox0, y_top, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.94, ao_back=0.80)
    kb.add_box(ox1, y_bot, z_back, hw, y_top, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.94, ao_back=0.80)
    kb.add_box(ox0, y_bot, z_back, ox1, oy0, 0.0, "plinth_stone", mat_back="interior_plaster", ao=0.86, ao_back=0.80)
    kb.add_box(ox0, oy1, z_back, ox1, y_top, 0.0, "wall_primary", mat_back="interior_plaster", ao=0.94, ao_back=0.80)
    kb.add_box(ox0, oy0, z_back, ox1, oy1, z_reveal, "stone_trim", mat_back="interior_plaster", ao=0.58, ao_back=0.80)

    # Dressed pale limestone surround pilasters & lintel beam (11 Rue du Tunnel style)
    kb.add_box(ox0 - 0.16, 0.04, 0.0, ox0 + 0.01, oy1 + 0.01, 0.048, "stone_trim", ao=0.96)
    kb.add_box(ox1 - 0.01, 0.04, 0.0, ox1 + 0.16, oy1 + 0.01, 0.048, "stone_trim", ao=0.96)
    kb.add_beveled_top_box(ox0 - 0.18, oy1, -0.02, ox1 + 0.18, oy1 + 0.19, 0.058, 0.020, "stone_trim", ao=0.98)
    # Granite drive-over threshold sill
    kb.add_beveled_top_box(ox0 - 0.14, -0.02, -0.28, ox1 + 0.14, 0.06, 0.055, 0.016, "plinth_stone", ao=0.90)

    # Recessed outer wooden door frame
    kb.add_box(ox0 + 0.01, oy0, z_reveal, ox0 + 0.06, oy1, z_reveal + 0.055, "metal_dark", ao=0.68)
    kb.add_box(ox1 - 0.06, oy0, z_reveal, ox1 - 0.01, oy1, z_reveal + 0.055, "metal_dark", ao=0.68)
    kb.add_box(ox0 + 0.06, oy1 - 0.05, z_reveal, ox1 - 0.06, oy1, z_reveal + 0.055, "metal_dark", ao=0.68)

    # 14 horizontal beveled sage-green timber slats (33 Rue des Chateaux!)
    n_slats = 14
    sx0, sx1 = ox0 + 0.062, ox1 - 0.062
    sy0, sy1 = oy0 + 0.008, oy1 - 0.052
    slat_h = (sy1 - sy0) / n_slats
    for i in range(n_slats):
        y0 = sy0 + i * slat_h
        y1 = y0 + slat_h - 0.006
        kb.add_beveled_front_box(sx0, y0, z_reveal - 0.004, sx1, y1, z_reveal + 0.044, bevel=0.010, mat="timber_door_sage", ao=0.88 + (i % 2) * 0.03, ao_sides=0.64)

    # Recessed iron center lock plate & handle
    kb.add_box(-0.045, 0.90, z_reveal + 0.042, 0.045, 1.04, z_reveal + 0.056, "metal_dark", ao=0.78)
    kb.add_box(-0.075, 0.96, z_reveal + 0.054, 0.075, 0.985, z_reveal + 0.078, "metal_galv", ao=0.90)
    return kb.finish()


# ---------------------------------------------------------------------------
# 9. Circular Cast-Iron Drain Manhole Cover (All 6 Photos!)
# ---------------------------------------------------------------------------

def build_drain_manhole(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """0.88 m outer diameter circular cast-iron drain manhole cover with
    flush embedded Valais granite paving ring, concentric rim ribs, radial
    traction lugs, and recessed lifting key notch."""
    kb = KitBuilder("chateaux_alley_drain_manhole", mats)
    # Embedded granite paving ring skirt (flush at Y=0.00, buried to Y=-0.14)
    kb.add_frustum_y(0.0, 0.0, -0.14, 0.002, 0.44, 0.44, 0.44, 0.44, 16, "plinth_stone", ao=0.88, smooth=True)
    # Cast-iron outer rim frame collar (0.37 m outer radius)
    kb.add_frustum_y(0.0, 0.0, -0.02, 0.009, 0.37, 0.37, 0.365, 0.365, 16, "cast_iron", ao=0.82, smooth=True)
    # Slightly domed circular cast-iron lid (0.315 m radius)
    kb.add_frustum_y(0.0, 0.0, 0.004, 0.017, 0.315, 0.315, 0.305, 0.305, 16, "cast_iron", ao=0.88, smooth=True)
    # Raised central cast medallion ring
    kb.add_torus_ring((0.0, 0.018, 0.0), "y", major_r=0.115, minor_r=0.007, major_segs=12, minor_segs=4, mat="cast_iron", ao=0.94)
    # Outer raised rim rib
    kb.add_torus_ring((0.0, 0.018, 0.0), "y", major_r=0.258, minor_r=0.007, major_segs=16, minor_segs=4, mat="cast_iron", ao=0.94)
    # 12 radial waffle-grid traction lugs catching grazing alpine sun
    for k in range(12):
        ang = 2.0 * math.pi * k / 12.0
        xf = Matrix.Rotation(-ang, 4, "Y")
        kb.add_box(0.145, 0.015, -0.013, 0.232, 0.024, 0.013, "cast_iron", ao=0.96, xform=xf)
        if k % 2 == 0:
            kb.add_box(0.278, 0.014, -0.011, 0.300, 0.022, 0.011, "cast_iron", ao=0.92, xform=xf)
    # Central iron lifting bar recess hint (two parallel grip lugs)
    kb.add_box(-0.048, 0.015, -0.026, 0.048, 0.023, -0.012, "metal_dark", ao=0.72)
    kb.add_box(-0.048, 0.015, 0.012, 0.048, 0.023, 0.026, "metal_dark", ao=0.72)
    return kb.finish()


# ---------------------------------------------------------------------------
# Export & Manifest Builder
# ---------------------------------------------------------------------------

def clear_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)


def export_module(obj: bpy.types.Object, out_path: Path) -> dict:
    audit = audit_mesh_integrity(obj)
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

    mesh = obj.data
    mesh.calc_loop_triangles()
    tri_count = len(mesh.loop_triangles)
    xs = [v.co.x for v in mesh.vertices]
    ys = [v.co.z for v in mesh.vertices]   # glTF Y = Blender Z
    zs = [-v.co.y for v in mesh.vertices]  # glTF Z = -Blender Y
    lo, hi = TRI_BUDGETS[obj.name]
    ok = (
        lo <= tri_count <= hi
        and audit["degenerateTris"] == 0
        and audit["boundaryEdges"] == 0
        and audit["nonManifoldEdges"] == 0
        and audit["badWindingEdges"] == 0
        and audit["invertedShells"] == 0
    )
    return {
        "name": obj.name,
        "glb": str(out_path),
        "bytes": out_path.stat().st_size,
        "triangles": tri_count,
        "budget": [lo, hi],
        "pass": ok,
        "audit": audit,
        "materials": [m.name for m in mesh.materials if m],
        "gltfBoundsMin": [round(min(xs), 4), round(min(ys), 4), round(min(zs), 4)],
        "gltfBoundsMax": [round(max(xs), 4), round(max(ys), 4), round(max(zs), 4)],
        "gltfExtent": [round(max(xs) - min(xs), 4), round(max(ys) - min(ys), 4), round(max(zs) - min(zs), 4)],
    }


def build_all_glbs(out_dir: Path) -> tuple[list[dict], dict[str, Path]]:
    builders = [
        build_wall_rubble_stepped,
        build_wall_plaster_bay,
        build_wall_pier,
        build_stair_flight,
        build_iron_balustrade,
        build_wall_lantern,
        build_granite_bollard,
        build_garage_cellar_door,
        build_drain_manhole,
    ]
    stats: list[dict] = []
    glb_paths: dict[str, Path] = {}
    for fn in builders:
        clear_scene()
        mats = ensure_materials()
        obj = fn(mats)
        out_path = out_dir / f"{obj.name}.glb"
        info = export_module(obj, out_path)
        stats.append(info)
        glb_paths[obj.name] = out_path
        a = info["audit"]
        print(
            f"[BUILD] {obj.name}: {info['triangles']} tris "
            f"(budget {info['budget'][0]}-{info['budget'][1]}) "
            f"shells={a['shells']} degen={a['degenerateTris']} bnd={a['boundaryEdges']} "
            f"nm={a['nonManifoldEdges']} badW={a['badWindingEdges']} inv={a['invertedShells']} "
            f"bytes={info['bytes']} {'PASS' if info['pass'] else 'FAIL'}",
            flush=True,
        )
        if not info["pass"]:
            raise RuntimeError(f"Integrity or budget check failed for {obj.name}: {info}")
    return stats, glb_paths


# ---------------------------------------------------------------------------
# Preview Scene Helpers (Procedural Materials for Photo-Match Previews ONLY)
# ---------------------------------------------------------------------------

def _pick_eevee_engine() -> str:
    items = [e.identifier for e in bpy.types.RenderSettings.bl_rna.properties["engine"].enum_items]
    for cand in ("BLENDER_EEVEE_NEXT", "BLENDER_EEVEE", "CYCLES"):
        if cand in items:
            return cand
    return items[0]


def make_procedural_mat(name: str, base_a, base_b, scale: float, rough: float, bump_strength: float = 0.25, metal: float = 0.0, detail: float = 6.0):
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    bsdf.inputs["Roughness"].default_value = rough
    bsdf.inputs["Metallic"].default_value = metal
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])

    tc = nt.nodes.new("ShaderNodeTexCoord")
    noise = nt.nodes.new("ShaderNodeTexNoise")
    noise.inputs["Scale"].default_value = scale
    noise.inputs["Detail"].default_value = detail
    noise.inputs["Roughness"].default_value = 0.65
    nt.links.new(tc.outputs["Object"], noise.inputs["Vector"])

    ramp = nt.nodes.new("ShaderNodeValToRGB")
    ramp.color_ramp.elements[0].position = 0.28
    ramp.color_ramp.elements[0].color = (*base_a, 1.0)
    ramp.color_ramp.elements[1].position = 0.72
    ramp.color_ramp.elements[1].color = (*base_b, 1.0)
    nt.links.new(noise.outputs["Fac"], ramp.inputs["Fac"])
    nt.links.new(ramp.outputs["Color"], bsdf.inputs["Base Color"])

    if bump_strength > 0.0:
        bump = nt.nodes.new("ShaderNodeBump")
        bump.inputs["Strength"].default_value = bump_strength
        bump.inputs["Distance"].default_value = 0.025
        nt.links.new(noise.outputs["Fac"], bump.inputs["Height"])
        nt.links.new(bump.outputs["Normal"], bsdf.inputs["Normal"])
    return mat


def make_cobble_mat(name: str, col_a, col_b, mortar_col, scale: float = 9.0, rough: float = 0.78):
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    bsdf.inputs["Roughness"].default_value = rough
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])

    tc = nt.nodes.new("ShaderNodeTexCoord")
    geom = nt.nodes.new("ShaderNodeNewGeometry")
    vor = nt.nodes.new("ShaderNodeTexVoronoi")
    vor.feature = "F1"
    vor.inputs["Scale"].default_value = scale
    vor.inputs["Randomness"].default_value = 0.65
    nt.links.new(geom.outputs["Position"], vor.inputs["Vector"])

    vor_edge = nt.nodes.new("ShaderNodeTexVoronoi")
    vor_edge.feature = "DISTANCE_TO_EDGE"
    vor_edge.inputs["Scale"].default_value = scale
    vor_edge.inputs["Randomness"].default_value = 0.65
    nt.links.new(geom.outputs["Position"], vor_edge.inputs["Vector"])

    stone_ramp = nt.nodes.new("ShaderNodeValToRGB")
    stone_ramp.color_ramp.elements[0].position = 0.15
    stone_ramp.color_ramp.elements[0].color = (*col_a, 1.0)
    stone_ramp.color_ramp.elements[1].position = 0.85
    stone_ramp.color_ramp.elements[1].color = (*col_b, 1.0)
    nt.links.new(vor.outputs["Color"], stone_ramp.inputs["Fac"])

    edge_ramp = nt.nodes.new("ShaderNodeValToRGB")
    edge_ramp.color_ramp.elements[0].position = 0.04
    edge_ramp.color_ramp.elements[0].color = (0.0, 0.0, 0.0, 1.0)
    edge_ramp.color_ramp.elements[1].position = 0.14
    edge_ramp.color_ramp.elements[1].color = (1.0, 1.0, 1.0, 1.0)
    nt.links.new(vor_edge.outputs["Distance"], edge_ramp.inputs["Fac"])

    mix = nt.nodes.new("ShaderNodeMix")
    mix.data_type = "RGBA"
    mix.inputs["A"].default_value = (*mortar_col, 1.0)
    nt.links.new(edge_ramp.outputs["Color"], mix.inputs["Factor"])
    nt.links.new(stone_ramp.outputs["Color"], mix.inputs["B"])
    nt.links.new(mix.outputs["Result"], bsdf.inputs["Base Color"])

    bump = nt.nodes.new("ShaderNodeBump")
    bump.inputs["Strength"].default_value = 0.35
    bump.inputs["Distance"].default_value = 0.02
    nt.links.new(edge_ramp.outputs["Color"], bump.inputs["Height"])
    nt.links.new(bump.outputs["Normal"], bsdf.inputs["Normal"])
    return mat


def setup_world_alpine(scene: bpy.types.Scene, sun_dir_euler_deg: tuple[float, float, float], sun_energy: float = 5.0, sky_strength: float = 0.88):
    scene.render.engine = _pick_eevee_engine()
    scene.render.image_settings.file_format = "PNG"
    scene.render.film_transparent = False
    scene.view_settings.view_transform = "AgX"
    scene.view_settings.exposure = -0.35

    world = bpy.data.worlds.new("AlpineSkyWorld")
    scene.world = world
    world.use_nodes = True
    nt = world.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputWorld")
    bg = nt.nodes.new("ShaderNodeBackground")
    bg.inputs["Strength"].default_value = sky_strength
    nt.links.new(bg.outputs["Background"], out.inputs["Surface"])

    # Clear deep alpine blue sky gradient matching Valais August sky
    tc = nt.nodes.new("ShaderNodeTexCoord")
    sep = nt.nodes.new("ShaderNodeSeparateXYZ")
    nt.links.new(tc.outputs["Generated"], sep.inputs["Vector"])
    ramp = nt.nodes.new("ShaderNodeValToRGB")
    ramp.color_ramp.elements[0].position = 0.0
    ramp.color_ramp.elements[0].color = (0.52, 0.66, 0.88, 1.0)
    ramp.color_ramp.elements[1].position = 0.55
    ramp.color_ramp.elements[1].color = (0.085, 0.24, 0.68, 1.0)
    nt.links.new(sep.outputs["Z"], ramp.inputs["Fac"])
    nt.links.new(ramp.outputs["Color"], bg.inputs["Color"])

    sun = bpy.data.lights.new("AlpineSun", type="SUN")
    sun.energy = sun_energy
    sun.color = (1.0, 0.96, 0.89)
    sun.angle = math.radians(0.85)
    sobj = bpy.data.objects.new("AlpineSun", sun)
    scene.collection.objects.link(sobj)
    sobj.rotation_euler = tuple(math.radians(a) for a in sun_dir_euler_deg)

    fill = bpy.data.lights.new("SkyBounce", type="SUN")
    fill.energy = 0.42
    fill.color = (0.86, 0.88, 0.94)
    fill.angle = math.radians(32.0)
    fobj = bpy.data.objects.new("SkyBounce", fill)
    scene.collection.objects.link(fobj)
    fobj.rotation_euler = (math.radians(65.0), 0.0, math.radians(155.0))


def aim_camera(cam_obj: bpy.types.Object, loc_g: tuple[float, float, float], tgt_g: tuple[float, float, float], lens_35mm: float = 24.0):
    cam_obj.location = g2b(loc_g)
    direction = g2b(tgt_g) - g2b(loc_g)
    cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
    cam_obj.data.type = "PERSP"
    cam_obj.data.sensor_width = 36.0
    cam_obj.data.lens = lens_35mm
    cam_obj.data.clip_start = 0.1
    cam_obj.data.clip_end = 300.0


def place_glb(glb_path: Path, loc_g: tuple[float, float, float], rot_y_deg: float = 0.0, rot_x_deg: float = 0.0, scale: tuple[float, float, float] = (1.0, 1.0, 1.0), label: str = ""):
    bpy.ops.import_scene.gltf(filepath=str(glb_path))
    objs = [o for o in bpy.context.selected_objects if o.type == "MESH"]
    for o in objs:
        o.rotation_mode = "XYZ"
        o.location = g2b(loc_g)
        o.rotation_euler = (math.radians(rot_x_deg), 0.0, math.radians(rot_y_deg))
        # Convert glTF scale (sx, sy_up, sz_depth) -> Blender Z-up scale (sx, sz_depth, sy_up)
        o.scale = (scale[0], scale[2], scale[1])
        if label:
            o.name = label
    return objs


def upgrade_imported_preview_weathering(objs: list[bpy.types.Object], wall_mat, rubble_mat, coping_mat):
    for o in objs:
        for i, slot in enumerate(o.material_slots):
            if not slot.material:
                continue
            mn = slot.material.name.split(".")[0]
            if mn == "wall_primary" and wall_mat is not None:
                o.material_slots[i].material = wall_mat
            elif mn in ("rubble_stone", "rubble_stone_alt") and rubble_mat is not None:
                o.material_slots[i].material = rubble_mat
            elif mn == "stone_trim" and coping_mat is not None:
                o.material_slots[i].material = coping_mat


def _add_plane_box(loc_g, size_g, mat, rot_x_deg=0.0):
    bpy.ops.mesh.primitive_cube_add(size=1.0, location=g2b(loc_g))
    o = bpy.context.active_object
    o.scale = (size_g[0], size_g[2], size_g[1])  # Blender (X, Z_g, Y_g)
    o.rotation_euler = (math.radians(rot_x_deg), 0.0, 0.0)
    o.data.materials.append(mat)
    return o


# ---------------------------------------------------------------------------
# 1:1 Geotag Camera-Matched Previews + Kit Lineup
# ---------------------------------------------------------------------------

def render_previews(glb_paths: dict[str, Path], preview_dir: Path) -> list[str]:
    preview_dir.mkdir(parents=True, exist_ok=True)
    rendered: list[str] = []

    # ---- Render 1: Uphill Rue des Chateaux cobblestone alley (24 mm, 1280x853) ----
    # Matches rue_des_chateaux_cobblestone_alley.jpg (LV95 2594179.06, 1120387.95, 2019-08-23 13:15)
    clear_scene()
    sc = bpy.context.scene
    sc.render.resolution_x, sc.render.resolution_y = 1280, 853
    setup_world_alpine(sc, sun_dir_euler_deg=(36.0, 8.0, 122.0), sun_energy=5.6, sky_strength=0.92)

    cobble_porphyry = make_cobble_mat("CobblePorphyry", (0.28, 0.18, 0.14), (0.44, 0.29, 0.22), (0.14, 0.10, 0.08), scale=9.5, rough=0.82)
    gutter_granite = make_cobble_mat("GutterGranite", (0.42, 0.40, 0.36), (0.58, 0.55, 0.49), (0.20, 0.18, 0.16), scale=8.5, rough=0.84)
    whitewash = make_procedural_mat("Whitewash41", (0.78, 0.75, 0.70), (0.88, 0.85, 0.79), scale=2.2, rough=0.92, bump_strength=0.14)
    plinth_grey = make_procedural_mat("PlinthGrey", (0.42, 0.42, 0.42), (0.54, 0.53, 0.52), scale=2.5, rough=0.88, bump_strength=0.10)
    wall_ochre_w = make_procedural_mat("WallOchreWeathered", (0.44, 0.35, 0.24), (0.68, 0.58, 0.43), scale=1.4, rough=0.92, bump_strength=0.22)
    rubble_w = make_procedural_mat("RubbleWeathered", (0.20, 0.18, 0.15), (0.36, 0.31, 0.25), scale=3.5, rough=0.94, bump_strength=0.35)
    coping_w = make_procedural_mat("CopingLimestone", (0.52, 0.48, 0.40), (0.70, 0.65, 0.55), scale=2.6, rough=0.85, bump_strength=0.16)
    red_shutter = make_procedural_mat("RedShutter", (0.34, 0.055, 0.04), (0.48, 0.08, 0.055), scale=6.0, rough=0.60, bump_strength=0.06)
    frame_cream = make_procedural_mat("FrameCream", (0.82, 0.80, 0.76), (0.90, 0.88, 0.84), scale=3.0, rough=0.65, bump_strength=0.04)
    dark_glass = bpy.data.materials.new("WindowGlassDark")
    dark_glass.use_nodes = True
    bs = dark_glass.node_tree.nodes["Principled BSDF"]
    bs.inputs["Base Color"].default_value = (0.04, 0.055, 0.075, 1.0)
    bs.inputs["Roughness"].default_value = 0.06
    bs.inputs["Metallic"].default_value = 0.25

    slope_deg = 7.4  # ~13% uphill slope ascending toward -Z
    # Cobbled alley road deck + signature pale granite central gutter band
    _add_plane_box((0.0, 0.0, -14.0), (6.4, 0.20, 34.0), cobble_porphyry, rot_x_deg=slope_deg)
    _add_plane_box((0.0, 0.012, -14.0), (0.72, 0.20, 34.0), gutter_granite, rot_x_deg=slope_deg)

    def sy(z: float) -> float:
        return (-z - 14.0) * math.tan(math.radians(slope_deg)) + 0.10

    # Left (#41 bright whitewashed townhouse with grey concrete plinth & oxide-red louvered shutters!)
    _add_plane_box((-3.7, 4.9 + sy(-10.0), -10.0), (2.2, 10.6, 20.0), whitewash, rot_x_deg=slope_deg)
    _add_plane_box((-2.56, 0.45 + sy(-10.0), -10.0), (0.14, 1.15, 20.0), plinth_grey, rot_x_deg=slope_deg)
    for wz in (-3.2, -5.6, -8.2, -10.8, -13.4, -16.0):
        base_y = sy(wz)
        for wy_off in (2.3, 4.8):
            _add_plane_box((-2.58, base_y + wy_off, wz), (0.10, 1.25, 0.86), dark_glass)
            _add_plane_box((-2.53, base_y + wy_off, wz - 0.01), (0.04, 1.25, 0.06), frame_cream)
            _add_plane_box((-2.53, base_y + wy_off - 0.64, wz), (0.10, 0.08, 0.96), coping_w)
            _add_plane_box((-2.53, base_y + wy_off, wz - 0.58), (0.08, 1.25, 0.29), red_shutter)
            _add_plane_box((-2.53, base_y + wy_off, wz + 0.58), (0.08, 1.25, 0.29), red_shutter)
        if wz in (-4.4, -9.5):
            _add_plane_box((-2.50, base_y + 0.40, wz + 0.9), (0.06, 0.30, 0.30), dark_glass)

    # Mount exported scrolled wrought-iron hanging lantern projecting from #41 wall over alley!
    place_glb(glb_paths["chateaux_alley_wall_lantern"], (-2.55, sy(-11.2) + 3.65, -11.2), rot_y_deg=90.0, label="lantern_41")
    # Right side: stepped gallery/garden wall built from exported kit modules ascending slope!
    for idx, wz in enumerate((-2.5, -5.5, -8.5, -11.5, -14.5, -17.5)):
        y_base = sy(wz) + 0.05
        if idx in (0, 2):
            objs = place_glb(glb_paths["chateaux_alley_wall_plaster_bay"], (2.82, y_base, wz), rot_y_deg=-90.0, label=f"rwall_{idx}")
        else:
            objs = place_glb(glb_paths["chateaux_alley_wall_rubble_stepped"], (2.82, y_base, wz), rot_y_deg=-90.0, label=f"rwall_{idx}")
        upgrade_imported_preview_weathering(objs, wall_ochre_w, rubble_w, coping_w)
    # Recessed framed display window flush against right foreground wall (X = 2.82 inner face)
    _add_plane_box((2.81, sy(-4.2) + 1.18, -4.2), (0.04, 1.38, 0.90), coping_w)
    _add_plane_box((2.79, sy(-4.2) + 1.18, -4.2), (0.03, 1.24, 0.78), dark_glass)

    # Distant hill/crested plaza silhouette with bollard & pier at top of alley
    place_glb(glb_paths["chateaux_alley_wall_pier"], (2.55, sy(-21.0), -21.0), rot_y_deg=0.0, label="crest_pier")
    place_glb(glb_paths["chateaux_alley_granite_bollard"], (1.75, sy(-21.5), -21.5), label="crest_bollard")
    place_glb(glb_paths["chateaux_alley_drain_manhole"], (-0.78, sy(-4.6) + 0.01, -4.6), rot_x_deg=slope_deg, label="manhole_41")
    place_glb(glb_paths["chateaux_alley_drain_manhole"], (0.08, sy(-13.2) + 0.01, -13.2), rot_x_deg=slope_deg, label="manhole_mid")

    cam_d = bpy.data.cameras.new("Cam")
    cam = bpy.data.objects.new("Cam", cam_d)
    sc.collection.objects.link(cam)
    sc.camera = cam
    aim_camera(cam, (0.35, sy(-0.2) + 1.62, -0.2), (-0.15, sy(-18.0) + 3.05, -18.0), lens_35mm=24.0)
    out1 = preview_dir / "render_01_rue_des_chateaux_uphill_24mm.png"
    sc.render.filepath = str(out1)
    bpy.ops.render.render(write_still=True)
    rendered.append(str(out1))

    # ---- Render 2: Downhill 27 & 33 Rue des Chateaux (stepped rubble wall + lantern + sage garage!) ----
    clear_scene()
    sc = bpy.context.scene
    sc.render.resolution_x, sc.render.resolution_y = 1280, 720
    setup_world_alpine(sc, sun_dir_euler_deg=(42.0, -6.0, -52.0), sun_energy=5.2, sky_strength=0.90)

    cobble_p = make_cobble_mat("CobblePorphyry2", (0.28, 0.20, 0.17), (0.42, 0.31, 0.25), (0.13, 0.11, 0.10), scale=11.0)
    gutter_g = make_cobble_mat("GutterGranite2", (0.44, 0.43, 0.40), (0.58, 0.56, 0.52), (0.22, 0.21, 0.20), scale=10.0)
    cream_p = make_procedural_mat("CreamPlaster33", (0.68, 0.64, 0.57), (0.78, 0.74, 0.67), scale=2.0, rough=0.90, bump_strength=0.14)
    sooty_wall = make_procedural_mat("SootyWall33", (0.18, 0.16, 0.13), (0.46, 0.41, 0.34), scale=1.5, rough=0.94, bump_strength=0.28, detail=8.0)
    rubble_27 = make_procedural_mat("Rubble27", (0.22, 0.21, 0.19), (0.42, 0.39, 0.34), scale=3.8, rough=0.94, bump_strength=0.38)
    coping_27 = make_procedural_mat("Coping27", (0.42, 0.40, 0.36), (0.60, 0.57, 0.51), scale=2.8, rough=0.86, bump_strength=0.16)
    plinth_b = make_procedural_mat("PlinthBlueGrey", (0.34, 0.37, 0.42), (0.44, 0.47, 0.52), scale=2.5, rough=0.88, bump_strength=0.08)

    dslope = -7.0
    _add_plane_box((0.0, 0.0, -12.0), (7.5, 0.20, 30.0), cobble_p, rot_x_deg=dslope)
    _add_plane_box((-0.25, 0.014, -12.0), (0.62, 0.20, 30.0), gutter_g, rot_x_deg=dslope)

    def dy(z: float) -> float:
        return (-z - 12.0) * math.tan(math.radians(dslope)) + 0.10

    # Left wall (33 cream plaster over blue-grey plinth)
    _add_plane_box((-3.3, dy(-9.0) + 4.0, -9.0), (1.6, 8.8, 18.0), cream_p, rot_x_deg=dslope)
    _add_plane_box((-2.48, dy(-9.0) + 0.42, -9.0), (0.14, 1.0, 18.0), plinth_b, rot_x_deg=dslope)

    # Right foreground: recessed sage-green timber garage door bay flush on alley edge!
    place_glb(glb_paths["chateaux_alley_garage_cellar_door"], (2.78, dy(-2.8) + 0.04, -2.8), rot_y_deg=-90.0, label="garage_33")
    # Iconic weathered bastion/garden wall stub (now properly 3.14 m tall via corrected glTF->Blender scale!)
    stub_objs = place_glb(glb_paths["chateaux_alley_wall_plaster_bay"], (2.68, dy(-6.2), -6.2), rot_y_deg=-90.0, scale=(1.0, 1.56, 1.0), label="stub_33")
    upgrade_imported_preview_weathering(stub_objs, sooty_wall, rubble_27, coping_27)
    # Mounted flush on front edge of bastion wall stub
    place_glb(glb_paths["chateaux_alley_wall_lantern"], (2.68, dy(-6.2) + 2.55, -6.2), rot_y_deg=-90.0, label="lantern_33")
    # Continuing stepped rubble-stone & plastered garden walls matching 27 Rue des Chateaux!
    for idx, wz in enumerate((-9.2, -12.2, -15.2, -18.2)):
        ro = place_glb(glb_paths["chateaux_alley_wall_rubble_stepped"], (2.68, dy(wz), wz), rot_y_deg=-90.0, label=f"rubble_27_{idx}")
        upgrade_imported_preview_weathering(ro, sooty_wall, rubble_27, coping_27)
    place_glb(glb_paths["chateaux_alley_drain_manhole"], (0.65, dy(-3.4) + 0.01, -3.4), rot_x_deg=dslope, label="manhole_33")
    place_glb(glb_paths["chateaux_alley_drain_manhole"], (-0.95, dy(-11.4) + 0.01, -11.4), rot_x_deg=dslope, label="manhole_27")

    cam_d = bpy.data.cameras.new("Cam2")
    cam = bpy.data.objects.new("Cam2", cam_d)
    sc.collection.objects.link(cam)
    sc.camera = cam
    aim_camera(cam, (-0.35, dy(1.2) + 1.95, 1.2), (1.05, dy(-12.5) + 1.75, -12.5), lens_35mm=22.0)
    out2 = preview_dir / "render_02_27_33_chateaux_downhill.png"
    sc.render.filepath = str(out2)
    bpy.ops.render.render(write_still=True)
    rendered.append(str(out2))

    # ---- Render 3: 14 Rue des Chateaux Plaza Terrace + Stairs + Bollards + Balustrade ----
    clear_scene()
    sc = bpy.context.scene
    sc.render.resolution_x, sc.render.resolution_y = 1280, 720
    setup_world_alpine(sc, sun_dir_euler_deg=(38.0, 10.0, 48.0), sun_energy=5.2, sky_strength=0.92)

    cobble_plaza = make_cobble_mat("CobblePlaza", (0.36, 0.31, 0.28), (0.48, 0.42, 0.38), (0.18, 0.16, 0.15), scale=12.0)
    plaza_wall = make_procedural_mat("PlazaWall", (0.40, 0.37, 0.32), (0.56, 0.52, 0.45), scale=1.8, rough=0.91, bump_strength=0.22)
    plaza_rubble = make_procedural_mat("PlazaRubble", (0.26, 0.24, 0.21), (0.42, 0.38, 0.33), scale=3.6, rough=0.93, bump_strength=0.35)
    plaza_coping = make_procedural_mat("PlazaCoping", (0.54, 0.51, 0.45), (0.68, 0.65, 0.58), scale=2.4, rough=0.85, bump_strength=0.14)

    _add_plane_box((0.0, -0.10, -2.0), (18.0, 0.20, 14.0), cobble_plaza)
    # Center stepped stairs descending behind terrace
    st = place_glb(glb_paths["chateaux_alley_stair_flight"], (0.0, -1.60, -7.2), rot_y_deg=0.0, label="plaza_stairs")
    upgrade_imported_preview_weathering(st, plaza_wall, plaza_rubble, plaza_coping)
    # Flanking piers + plaster/rubble parapet walls + ornamental wrought-iron balustrade
    p_l = place_glb(glb_paths["chateaux_alley_wall_pier"], (-1.65, 0.0, -4.6), label="pier_L")
    p_r = place_glb(glb_paths["chateaux_alley_wall_pier"], (1.65, 0.0, -4.6), label="pier_R")
    upgrade_imported_preview_weathering(p_l + p_r, plaza_wall, plaza_rubble, plaza_coping)
    w_l = place_glb(glb_paths["chateaux_alley_wall_rubble_stepped"], (-3.50, -0.60, -4.6), label="wall_L")
    w_r = place_glb(glb_paths["chateaux_alley_wall_plaster_bay"], (3.55, -0.80, -4.6), label="wall_R")
    upgrade_imported_preview_weathering(w_l + w_r, plaza_wall, plaza_rubble, plaza_coping)
    # Right terrace ornamental wrought-iron balustrade fence joined end-to-end (14 Rue des Chateaux!)
    place_glb(glb_paths["chateaux_alley_iron_balustrade"], (3.05, 0.0, -1.2), rot_y_deg=-22.0, label="balustrade_14a")
    place_glb(glb_paths["chateaux_alley_iron_balustrade"], (5.36, 0.0, -2.14), rot_y_deg=-22.0, label="balustrade_14b")
    # Row of stepped Valais granite bollards (11 Rue du Tunnel & 14 plaza)
    for bi, (bx, bz) in enumerate([(-2.8, -1.9), (-1.9, -2.3), (-1.0, -2.7), (1.1, -2.5), (2.2, -2.9)]):
        place_glb(glb_paths["chateaux_alley_granite_bollard"], (bx, 0.0, bz), label=f"bollard_{bi}")
    # Flush drain manhole covers
    place_glb(glb_paths["chateaux_alley_drain_manhole"], (0.0, 0.0, -1.5), label="manhole_plaza")
    place_glb(glb_paths["chateaux_alley_drain_manhole"], (-1.8, 0.0, -0.8), label="manhole_plaza2")

    cam_d = bpy.data.cameras.new("Cam3")
    cam = bpy.data.objects.new("Cam3", cam_d)
    sc.collection.objects.link(cam)
    sc.camera = cam
    aim_camera(cam, (-1.8, 1.95, 3.6), (0.65, 0.90, -4.2), lens_35mm=24.0)
    out3 = preview_dir / "render_03_14_plaza_tunnel.png"
    sc.render.filepath = str(out3)
    bpy.ops.render.render(write_still=True)
    rendered.append(str(out3))

    # ---- Render 4: Clean Kit Lineup Sheet (all 9 modular GLBs verbatim!) ----
    clear_scene()
    sc = bpy.context.scene
    sc.render.resolution_x, sc.render.resolution_y = 1600, 820
    setup_world_alpine(sc, sun_dir_euler_deg=(48.0, 6.0, -34.0), sun_energy=4.8, sky_strength=0.80)
    ground_mat = make_procedural_mat("StudioFloor", (0.28, 0.27, 0.25), (0.34, 0.33, 0.31), scale=1.5, rough=0.90, bump_strength=0.04)
    _add_plane_box((0.0, -0.10, 0.0), (26.0, 0.20, 12.0), ground_mat)

    placements = [
        ("chateaux_alley_wall_rubble_stepped", (-6.4, 0.0, -1.2), 0.0),
        ("chateaux_alley_wall_plaster_bay",    (-3.0, 0.0, -1.2), 0.0),
        ("chateaux_alley_wall_pier",           (-0.6, 0.0, -1.2), 0.0),
        ("chateaux_alley_stair_flight",        (2.0, 0.0, -0.2),  0.0),
        ("chateaux_alley_garage_cellar_door",  (5.4, 0.0, -1.2),  0.0),
        ("chateaux_alley_iron_balustrade",     (-4.2, 0.0, 2.2),  0.0),
        ("chateaux_alley_wall_lantern",        (-1.2, 0.9, 2.2), -25.0),
        ("chateaux_alley_granite_bollard",     (0.6, 0.0, 2.3),   0.0),
        ("chateaux_alley_drain_manhole",       (2.2, 0.02, 2.3),  0.0),
    ]
    for name, loc, ry in placements:
        place_glb(glb_paths[name], loc, rot_y_deg=ry, label=name)

    cam_d = bpy.data.cameras.new("Cam4")
    cam = bpy.data.objects.new("Cam4", cam_d)
    sc.collection.objects.link(cam)
    sc.camera = cam
    aim_camera(cam, (-0.4, 3.3, 13.8), (-0.4, 1.0, 0.0), lens_35mm=32.0)
    out4 = preview_dir / "render_04_kit_lineup.png"
    sc.render.filepath = str(out4)
    bpy.ops.render.render(write_still=True)
    rendered.append(str(out4))

    return rendered


def parse_args() -> argparse.Namespace:
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    parser = argparse.ArgumentParser(description="Build Sion Kit: chateaux_alley")
    parser.add_argument("--out-dir", default="assets/kits/sion/chateaux_alley")
    parser.add_argument("--preview-dir", default="")
    parser.add_argument("--manifest", default="")
    return parser.parse_args(argv)


def main():
    args = parse_args()
    out_dir = Path(args.out_dir).resolve()
    stats, glb_paths = build_all_glbs(out_dir)
    if args.manifest:
        mp = Path(args.manifest).resolve()
        mp.parent.mkdir(parents=True, exist_ok=True)
        mp.write_text(json.dumps(stats, indent=2), encoding="utf-8")
    if args.preview_dir:
        render_previews(glb_paths, Path(args.preview_dir).resolve())
    print(f"[DONE] Built {len(stats)} chateaux_alley GLB modules -> {out_dir}", flush=True)


if __name__ == "__main__":
    main()
