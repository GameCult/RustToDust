"""Deterministic Blender 5.3.1 generator + RSTR placement sampler for Sion Zone 3:
Avenue du Midi / Manor Junction, Espace des Remparts, and Place du Scex.

Generates 5 watertight closed 2-manifold glTF 2.0 (.glb) props with `doubleSided: false`
and semantic PBR material slots matched directly to `client/SionCuratedPropsRenderer.cs`:
  1. midi_stepped_planter_bench.glb      - Stepped concrete corner planter + warm larch timber bench capping
  2. midi_corner_clock_sign.glb          - Architectural corner pylon with digital clock/thermometer + blade sign
  3. midi_tree_grate_and_signpost.glb    - Flush cast-iron tree grate + Swiss one-way & no-parking signpost pair
  4. scex_cliff_terrace_railing.glb      - Dark forged-steel 4m terrace balustrade on Valais granite curb
  5. scex_plaza_seating_island.glb       - Valais granite curb planter island with curved timber seating & bollards

Also validates and writes 30-45 grounded placements to:
  assets/kits/sion/props/avenue_du_midi_scex/placements.json

And optionally renders a labeled 5-prop studio contact sheet directly from the exported GLBs.

Coordinate contract (glTF Y-up via export_yup=True):
  +X = right, +Y = up (ground Y = 0.0; slope skirts dip cleanly below 0.0), +Z = front.
  Blender internal transform from glTF (x, y, z) -> (x, -z, y).

Usage:
  blender.exe --background --factory-startup --python tools/maps/sion/props/build_avenue_du_midi_scex.py -- \
      --out-dir assets/kits/sion/props/avenue_du_midi_scex \
      --sheet-out <path/to/prop_avenue_du_midi_scex_sheet.png>
"""
from __future__ import annotations

import argparse
import json
import math
import os
import struct
import sys
import zlib
from collections import Counter
from pathlib import Path
from typing import Sequence

import bmesh
import bpy
from mathutils import Matrix, Vector

REPO_ROOT = Path(__file__).resolve().parents[4]
SION_DIR = REPO_ROOT / "assets" / "maps" / "sion"
TILES_DIR = SION_DIR / "tiles"
CURATED_JSON = REPO_ROOT / "assets" / "kits" / "sion" / "sion_curated_placements.json"

# ---------------------------------------------------------------------------
# Semantic PBR Materials (exact names recognized by SionCuratedPropsRenderer.cs)
# ---------------------------------------------------------------------------
# name: (linear RGBA, metallic, roughness, emission_strength)
SEMANTIC_MATERIALS: dict[str, tuple[tuple[float, float, float, float], float, float, float]] = {
    "concrete_slab":    ((0.40, 0.39, 0.36, 1.0),    0.02, 0.88, 0.0),   # Cast concrete Manor planter body
    "stone_trim":       ((0.52, 0.49, 0.44, 1.0),    0.02, 0.82, 0.0),   # Light honed Valais granite coping
    "plinth_stone":     ((0.28, 0.27, 0.245, 1.0),   0.02, 0.90, 0.0),   # Valais granite curb / plinth
    "timber_warm":      ((0.38, 0.22, 0.11, 1.0),    0.00, 0.72, 0.0),   # Warm Swiss larch timber slats
    "timber_bark":      ((0.12, 0.085, 0.06, 1.0),   0.00, 0.92, 0.0),   # Woody shrub / courtyard tree bark
    "metal_dark":       ((0.052, 0.055, 0.062, 1.0), 0.78, 0.44, 0.0),   # Anthracite forged steel / bollards
    "metal_galv":       ((0.48, 0.51, 0.54, 1.0),    0.84, 0.34, 0.0),   # Galvanized Swiss signpost steel
    "cast_iron":        ((0.085, 0.084, 0.082, 1.0), 0.76, 0.56, 0.0),   # Cast-iron tree grate / brackets
    "frame_light":      ((0.82, 0.81, 0.77, 1.0),    0.04, 0.44, 0.0),   # Swiss white sign border / bezel
    "reflective_white": ((0.88, 0.87, 0.84, 1.0),    0.14, 0.28, 0.0),   # Bollard reflective collar
    "display_dark":     ((0.018, 0.022, 0.028, 1.0), 0.22, 0.18, 0.0),   # Digital clock smoked bezel
    "lamp_emissive":    ((0.96, 0.90, 0.76, 1.0),    0.00, 0.20, 1.15),  # Backlit commercial blade sign panel
    "swiss_blue":       ((0.018, 0.135, 0.56, 1.0),  0.06, 0.38, 0.0),   # Swiss one-way & brand blue
    "swiss_red":        ((0.68, 0.025, 0.025, 1.0),  0.06, 0.36, 0.0),   # Swiss no-parking red / LED digits
    "led_red":          ((0.95, 0.08, 0.04, 1.0),    0.00, 0.18, 2.20),  # Clock 7-segment red LED bars
    "soil_dark":        ((0.085, 0.062, 0.042, 1.0), 0.00, 0.95, 0.0),   # Damp potting soil / mulch bed
    "foliage_shrub":    ((0.105, 0.205, 0.068, 1.0), 0.00, 0.78, 0.0),   # Sunlit alpine shrub / tree foliage
    "foliage_deep":     ((0.052, 0.125, 0.038, 1.0), 0.00, 0.84, 0.0),   # Shaded inner foliage clusters
}

TRI_BUDGETS: dict[str, tuple[int, int]] = {
    "midi_stepped_planter_bench":   (500, 4400),
    "midi_corner_clock_sign":       (450, 2600),
    "midi_tree_grate_and_signpost": (550, 3200),
    "scex_cliff_terrace_railing":   (500, 3000),
    "scex_plaza_seating_island":    (750, 6200),
}

# Material name alias note: keep `timber_bark` -> `plinth_stone`? No, map `timber_bark` ->
# `soil_dark`? Better yet, `SionCuratedPropsRenderer.cs` maps unknown names to PowderCoat fallback,
# so let's stick STRICTLY to material names already explicitly handled in SionCuratedPropsRenderer.cs!
MATERIAL_REMAP = {
    "timber_bark": "soil_dark",
    "led_red": "swiss_red",
}


def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def ensure_materials() -> dict[str, bpy.types.Material]:
    mats: dict[str, bpy.types.Material] = {}
    for name, (rgba, metallic, roughness, emit) in SEMANTIC_MATERIALS.items():
        if name in MATERIAL_REMAP:
            continue
        mat = bpy.data.materials.get(name)
        if mat is None:
            mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        mat.use_backface_culling = True  # Exports glTF doubleSided: false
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
        if "Specular IOR Level" in bsdf.inputs:
            bsdf.inputs["Specular IOR Level"].default_value = 0.72 if name == "display_dark" else 0.48
        if emit > 0.0 and "Emission Color" in bsdf.inputs and "Emission Strength" in bsdf.inputs:
            bsdf.inputs["Emission Color"].default_value = rgba
            bsdf.inputs["Emission Strength"].default_value = emit
        mats[name] = mat
    return mats


# ---------------------------------------------------------------------------
# Watertight Closed 2-Manifold Prop Builder (glTF Y-up coordinates)
# ---------------------------------------------------------------------------

class PropBuilder:
    def __init__(self, name: str, mats: dict[str, bpy.types.Material]):
        self.name = name
        self.mats = mats
        self.mat_order: list[str] = []
        self.mat_map: dict[str, int] = {}
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        self.col_layer = self.bm.loops.layers.color.new("Col")

    def mat_idx(self, mat_name: str) -> int:
        mat_name = MATERIAL_REMAP.get(mat_name, mat_name)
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

    def _apply_metric_uv(self, face: bmesh.types.BMFace, pts_gltf: list[Vector], ao: float, mat_name: str):
        n_g = Vector((0.0, 0.0, 0.0))
        m = len(pts_gltf)
        for i in range(m):
            p0 = pts_gltf[i]
            p1 = pts_gltf[(i + 1) % m]
            n_g.x += (p0.y - p1.y) * (p0.z + p1.z)
            n_g.y += (p0.z - p1.z) * (p0.x + p1.x)
            n_g.z += (p0.x - p1.x) * (p0.y + p1.y)
        n_g = n_g.normalized() if n_g.length_squared >= 1e-18 else Vector((0.0, 1.0, 0.0))
        t, b = self._tangent_frame(n_g)
        face.material_index = self.mat_idx(mat_name)
        av = max(0.0, min(1.0, float(ao)))
        for i, loop in enumerate(face.loops):
            p = pts_gltf[i]
            loop[self.uv_layer].uv = (p.dot(t), p.dot(b))
            loop[self.col_layer] = (1.0, 1.0, av, 1.0)

    def add_closed_polyhedron(
        self,
        verts_g: list[Sequence[float]],
        faces_idx: list[tuple[int, ...]],
        face_mats: list[str] | str,
        face_ao: list[float] | float = 0.94,
        smooth_faces: set[int] | None = None,
    ):
        vg = [Vector((float(p[0]), float(p[1]), float(p[2]))) for p in verts_g]
        f_pts = [[vg[i] for i in f] for f in faces_idx]
        flip = self._signed_volume(f_pts) < 0.0
        bverts = [self.bm.verts.new(g2b(p)) for p in vg]
        for fi, idxs in enumerate(faces_idx):
            mat_name = face_mats[fi] if isinstance(face_mats, list) else face_mats
            ao_val = face_ao[fi] if isinstance(face_ao, list) else face_ao
            if flip:
                idxs = tuple(reversed(idxs))
            pts = [vg[i] for i in idxs]
            face = self.bm.faces.new([bverts[i] for i in idxs])
            self._apply_metric_uv(face, pts, ao_val, mat_name)
            face.smooth = bool(smooth_faces and fi in smooth_faces)

    def add_box(
        self,
        x0: float, y0: float, z0: float,
        x1: float, y1: float, z1: float,
        mat: str,
        ao: float = 0.94,
        ao_bottom: float | None = None,
        xform: Matrix | None = None,
    ):
        if x1 <= x0 + 1e-6 or y1 <= y0 + 1e-6 or z1 <= z0 + 1e-6:
            return
        verts = [
            Vector((x0, y0, z0)), Vector((x1, y0, z0)),
            Vector((x1, y1, z0)), Vector((x0, y1, z0)),
            Vector((x0, y0, z1)), Vector((x1, y0, z1)),
            Vector((x1, y1, z1)), Vector((x0, y1, z1)),
        ]
        if xform is not None:
            verts = [xform @ v for v in verts]
        faces = [
            (4, 5, 6, 7), (1, 0, 3, 2),
            (5, 1, 2, 6), (0, 4, 7, 3),
            (7, 6, 2, 3), (0, 1, 5, 4),
        ]
        ab = ao if ao_bottom is None else ao_bottom
        self.add_closed_polyhedron(verts, faces, mat, [ao, ao, ao, ao, ao, ab])

    def add_chamfer_box(
        self,
        cx: float, y0: float, cz: float,
        hx: float, hy: float, hz: float,
        ch: float,
        mat: str,
        ao: float = 0.94,
        xform: Matrix | None = None,
    ):
        ch = min(ch, hx * 0.4, hz * 0.4, hy * 0.35)
        y1 = y0 + hy
        rings = [
            (y0,      hx - ch, hz - ch),
            (y0 + ch, hx,      hz),
            (y1 - ch, hx,      hz),
            (y1,      hx - ch, hz - ch),
        ]
        verts: list[Vector] = []
        for ry, rx, rz in rings:
            pts = [
                (cx - rx + ch, ry, cz + rz), (cx + rx - ch, ry, cz + rz),
                (cx + rx, ry, cz + rz - ch), (cx + rx, ry, cz - rz + ch),
                (cx + rx - ch, ry, cz - rz), (cx - rx + ch, ry, cz - rz),
                (cx - rx, ry, cz - rz + ch), (cx - rx, ry, cz + rz - ch),
            ]
            for p in pts:
                v = Vector(p)
                verts.append(xform @ v if xform is not None else v)
        n = 8
        faces: list[tuple[int, ...]] = [tuple(range(n - 1, -1, -1))]
        for ri in range(len(rings) - 1):
            b0, b1 = ri * n, (ri + 1) * n
            for i in range(n):
                j = (i + 1) % n
                faces.append((b0 + i, b0 + j, b1 + j, b1 + i))
        top = (len(rings) - 1) * n
        faces.append(tuple(range(top, top + n)))
        self.add_closed_polyhedron(verts, faces, mat, ao)

    def add_lathe(
        self,
        profile_ry: list[tuple[float, float]],
        segs: int,
        mat: str | list[str],
        ao: float = 0.94,
        smooth: bool = True,
        angle_offset: float = 0.0,
        cx: float = 0.0,
        cz: float = 0.0,
        xform: Matrix | None = None,
        cap_bottom_mat: str | None = None,
        cap_top_mat: str | None = None,
    ):
        verts: list[Vector] = []
        for r, y in profile_ry:
            r = max(1e-4, float(r))
            for i in range(segs):
                ang = angle_offset + (2.0 * math.pi * i) / segs
                v = Vector((cx + r * math.cos(ang), float(y), cz + r * math.sin(ang)))
                verts.append(xform @ v if xform is not None else v)
        b_pole_idx = len(verts)
        bp = Vector((cx, float(profile_ry[0][1]), cz))
        verts.append(xform @ bp if xform is not None else bp)
        t_pole_idx = len(verts)
        tp = Vector((cx, float(profile_ry[-1][1]), cz))
        verts.append(xform @ tp if xform is not None else tp)

        faces: list[tuple[int, ...]] = []
        fmats: list[str] = []
        smooth_set: set[int] = set()
        default_mat = mat if isinstance(mat, str) else mat[0]
        for ri in range(len(profile_ry) - 1):
            rmat = mat[min(ri, len(mat) - 1)] if isinstance(mat, list) else mat
            b0, b1 = ri * segs, (ri + 1) * segs
            for i in range(segs):
                j = (i + 1) % segs
                fi = len(faces)
                faces.append((b0 + i, b1 + i, b1 + j, b0 + j))
                fmats.append(rmat)
                if smooth:
                    smooth_set.add(fi)
        bmat = cap_bottom_mat or default_mat
        for i in range(segs):
            j = (i + 1) % segs
            faces.append((b_pole_idx, i, j))
            fmats.append(bmat)
        tmat = cap_top_mat or default_mat
        top = (len(profile_ry) - 1) * segs
        for i in range(segs):
            j = (i + 1) % segs
            faces.append((t_pole_idx, top + j, top + i))
            fmats.append(tmat)
        self.add_closed_polyhedron(verts, faces, fmats, ao, smooth_set)

    def add_prism_y(
        self,
        poly_xz: list[tuple[float, float]],
        y0: float,
        y1: float,
        mat: str,
        mat_top: str | None = None,
        mat_bottom: str | None = None,
        ao: float = 0.94,
        smooth_sides: bool = False,
        xform: Matrix | None = None,
    ):
        n = len(poly_xz)
        area = sum(
            poly_xz[i][0] * poly_xz[(i + 1) % n][1] - poly_xz[(i + 1) % n][0] * poly_xz[i][1]
            for i in range(n)
        )
        pts = list(poly_xz) if area < 0 else list(reversed(poly_xz))
        verts = [Vector((x, y0, z)) for x, z in pts] + [Vector((x, y1, z)) for x, z in pts]
        if xform is not None:
            verts = [xform @ v for v in verts]
        faces: list[tuple[int, ...]] = [tuple(range(n - 1, -1, -1)), tuple(range(n, 2 * n))]
        fmats: list[str] = [mat_bottom or mat, mat_top or mat]
        smooth_set: set[int] = set()
        for i in range(n):
            j = (i + 1) % n
            fi = len(faces)
            faces.append((i, j, n + j, n + i))
            fmats.append(mat)
            if smooth_sides:
                smooth_set.add(fi)
        self.add_closed_polyhedron(verts, faces, fmats, ao, smooth_set)

    def add_hollow_ring_loft(
        self,
        ring_loops_xz_y: list[tuple[list[tuple[float, float]], float]],
        mat_loop: list[str] | str,
        ao: float = 0.94,
        smooth_quads: bool = False,
        cx: float = 0.0,
        cz: float = 0.0,
    ):
        m = len(ring_loops_xz_y)
        n = len(ring_loops_xz_y[0][0])
        verts: list[Vector] = []
        for poly, y in ring_loops_xz_y:
            assert len(poly) == n
            for x, z in poly:
                verts.append(Vector((cx + x, y, cz + z)))
        faces: list[tuple[int, ...]] = []
        fmats: list[str] = []
        smooth_set: set[int] = set()
        for ri in range(m):
            rn = (ri + 1) % m
            rmat = mat_loop[ri] if isinstance(mat_loop, list) else mat_loop
            b0, b1 = ri * n, rn * n
            for i in range(n):
                j = (i + 1) % n
                fi = len(faces)
                faces.append((b0 + i, b0 + j, b1 + j, b1 + i))
                fmats.append(rmat)
                if smooth_quads:
                    smooth_set.add(fi)
        self.add_closed_polyhedron(verts, faces, fmats, ao, smooth_set)

    def add_tube(
        self,
        points: list[Sequence[float]],
        radius: float | list[float],
        segs: int,
        mat: str,
        ao: float = 0.92,
        smooth: bool = True,
        closed: bool = False,
    ):
        pts = [Vector((float(p[0]), float(p[1]), float(p[2]))) for p in points]
        k = len(pts)
        assert k >= 2
        radii = radius if isinstance(radius, list) else [float(radius)] * k
        tangents: list[Vector] = []
        for i in range(k):
            if closed:
                t = pts[(i + 1) % k] - pts[(i - 1) % k]
            elif i == 0:
                t = pts[1] - pts[0]
            elif i == k - 1:
                t = pts[-1] - pts[-2]
            else:
                t = (pts[i + 1] - pts[i]).normalized() + (pts[i] - pts[i - 1]).normalized()
            tangents.append(t.normalized() if t.length_squared > 1e-12 else Vector((0.0, 1.0, 0.0)))

        up_ref = Vector((0.0, 1.0, 0.0)) if abs(tangents[0].y) < 0.92 else Vector((1.0, 0.0, 0.0))
        normal = tangents[0].cross(up_ref).normalized()
        verts: list[Vector] = []
        for i in range(k):
            t = tangents[i]
            if i > 0:
                prev_t = tangents[i - 1]
                axis = prev_t.cross(t)
                if axis.length_squared > 1e-10:
                    ang = math.acos(max(-1.0, min(1.0, prev_t.dot(t))))
                    normal = (Matrix.Rotation(ang, 3, axis.normalized()) @ normal).normalized()
                normal = (normal - t * normal.dot(t)).normalized()
            binorm = t.cross(normal).normalized()
            r = radii[i]
            for j in range(segs):
                a = 2.0 * math.pi * j / segs
                verts.append(pts[i] + r * (math.cos(a) * normal + math.sin(a) * binorm))

        faces: list[tuple[int, ...]] = []
        smooth_set: set[int] = set()
        ring_pairs = k if closed else k - 1
        for i in range(ring_pairs):
            inext = (i + 1) % k
            b0, b1 = i * segs, inext * segs
            for j in range(segs):
                jn = (j + 1) % segs
                fi = len(faces)
                faces.append((b0 + j, b0 + jn, b1 + jn, b1 + j))
                if smooth:
                    smooth_set.add(fi)
        if not closed:
            faces.append(tuple(range(segs - 1, -1, -1)))
            e = (k - 1) * segs
            faces.append(tuple(range(e, e + segs)))
        self.add_closed_polyhedron(verts, faces, mat, ao, smooth_set)

    def add_icosphere_cluster(
        self,
        center: Sequence[float],
        rx: float, ry: float, rz: float,
        mat: str,
        ao: float = 0.88,
        seed: float = 0.0,
        lump: float = 0.16,
        rings: int = 4,
        segs: int = 8,
    ):
        cx, cy, cz = center
        verts: list[Vector] = [Vector((cx, cy - ry, cz))]
        for ri in range(1, rings):
            theta = math.pi * ri / rings
            sy, sr = -math.cos(theta), math.sin(theta)
            for si in range(segs):
                phi = 2.0 * math.pi * si / segs
                wob = 1.0 + lump * (
                    math.sin(phi * 3.0 + seed) * math.cos(theta * 2.0 + seed * 0.7) * 0.65
                    + math.cos(phi * 2.0 - seed * 1.3) * 0.35
                )
                verts.append(Vector((
                    cx + rx * sr * math.cos(phi) * wob,
                    cy + ry * sy * (0.95 + 0.08 * math.sin(phi * 2.0 + seed)),
                    cz + rz * sr * math.sin(phi) * wob,
                )))
        top_idx = len(verts)
        verts.append(Vector((cx, cy + ry, cz)))
        faces: list[tuple[int, ...]] = []
        smooth_set: set[int] = set()
        for si in range(segs):
            sn = (si + 1) % segs
            fi = len(faces)
            faces.append((0, 1 + sn, 1 + si))
            smooth_set.add(fi)
        for ri in range(rings - 2):
            b0, b1 = 1 + ri * segs, 1 + (ri + 1) * segs
            for si in range(segs):
                sn = (si + 1) % segs
                fi = len(faces)
                faces.append((b0 + si, b0 + sn, b1 + sn, b1 + si))
                smooth_set.add(fi)
        lb = 1 + (rings - 2) * segs
        for si in range(segs):
            sn = (si + 1) % segs
            fi = len(faces)
            faces.append((top_idx, lb + si, lb + sn))
            smooth_set.add(fi)
        self.add_closed_polyhedron(verts, faces, mat, ao, smooth_set)

    def add_cylinder_axis(
        self,
        p0: Sequence[float],
        p1: Sequence[float],
        radius: float,
        segs: int,
        mat: str,
        ao: float = 0.92,
        smooth: bool = True,
    ):
        self.add_tube([p0, p1], radius=radius, segs=segs, mat=mat, ao=ao, smooth=smooth, closed=False)

    def validate_and_finish(self) -> tuple[bpy.types.Object, dict]:
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces)
        boundary_edges = sum(1 for e in self.bm.edges if len(e.link_faces) == 1)
        non_manifold_edges = sum(1 for e in self.bm.edges if len(e.link_faces) > 2)
        zero_area_faces = sum(1 for f in self.bm.faces if f.calc_area() < 1e-8)

        bm_chk = self.bm.copy()
        bmesh.ops.triangulate(bm_chk, faces=bm_chk.faces)
        degen_tris = sum(1 for f in bm_chk.faces if f.calc_area() < 1e-9)
        total_vol = 0.0
        for f in bm_chk.faces:
            p0, p1, p2 = (v.co for v in f.verts)
            total_vol += p0.dot(p1.cross(p2)) / 6.0
        tri_count = len(bm_chk.faces)
        bm_chk.free()

        mesh = bpy.data.meshes.new(self.name)
        for mname in self.mat_order:
            mesh.materials.append(self.mats[mname])
        self.bm.to_mesh(mesh)
        self.bm.free()

        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.scene.collection.objects.link(obj)
        mesh.update()

        if boundary_edges or non_manifold_edges or degen_tris or total_vol <= 0.0:
            raise RuntimeError(
                f"[{self.name}] VALIDATION FAILED: boundary={boundary_edges} "
                f"non_manifold={non_manifold_edges} zero_faces={zero_area_faces} "
                f"degen_tris={degen_tris} signed_vol={total_vol:.6f}"
            )
        return obj, {
            "boundaryEdges": boundary_edges,
            "nonManifoldEdges": non_manifold_edges,
            "degenerateTris": degen_tris,
            "signedVolumeM3": round(total_vol, 5),
            "triangles": tri_count,
        }


def _rect_poly(x0: float, z0: float, x1: float, z1: float) -> list[tuple[float, float]]:
    return [(x0, z1), (x1, z1), (x1, z0), (x0, z0)]


def _stadium_poly(hl: float, r: float, segs_half: int = 8) -> list[tuple[float, float]]:
    """Rounded stadium loop in XZ centered at origin, length 2*(hl+r), width 2*r."""
    pts: list[tuple[float, float]] = []
    # +X semicircle from -pi/2 to +pi/2
    for i in range(segs_half + 1):
        a = -math.pi * 0.5 + math.pi * i / segs_half
        pts.append((hl + r * math.cos(a), r * math.sin(a)))
    # -X semicircle from +pi/2 to 3*pi/2
    for i in range(segs_half + 1):
        a = math.pi * 0.5 + math.pi * i / segs_half
        pts.append((-hl + r * math.cos(a), r * math.sin(a)))
    return pts


# ---------------------------------------------------------------------------
# 1. midi_stepped_planter_bench.glb
#    Matched to lower-right foreground of avenue_du_midi_manor_junction.jpg
# ---------------------------------------------------------------------------
def build_midi_stepped_planter_bench(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    pb = PropBuilder("midi_stepped_planter_bench", mats)

    # Embedded slope skirt + darker granite shadow base (prevents floating on grades)
    pb.add_box(-1.44, -0.20, -0.66, 0.14, 0.08, 0.66, "plinth_stone", ao=0.72)
    pb.add_box(0.08, -0.20, -0.66, 1.48, 0.10, 0.66, "plinth_stone", ao=0.72)

    # Lower concrete planter trough (hollow outer wall + interior rim + coping lip)
    pb.add_hollow_ring_loft([
        (_rect_poly(-1.40, -0.62, 0.12, 0.62), 0.06),
        (_rect_poly(-1.40, -0.62, 0.12, 0.62), 0.50),
        (_rect_poly(-1.26, -0.48, -0.02, 0.48), 0.50),
        (_rect_poly(-1.26, -0.48, -0.02, 0.48), 0.28),
        (_rect_poly(-1.28, -0.50, 0.00, 0.50), 0.06),
    ], ["concrete_slab", "concrete_slab", "concrete_slab", "concrete_slab", "concrete_slab"], ao=0.90)
    # Coping cap overhanging lower trough (4 chamfered bars)
    pb.add_chamfer_box(-0.64, 0.495, 0.55, 0.79, 0.055, 0.095, 0.014, "stone_trim", ao=0.96)
    pb.add_chamfer_box(-0.64, 0.495, -0.55, 0.79, 0.055, 0.095, 0.014, "stone_trim", ao=0.96)
    pb.add_chamfer_box(-1.33, 0.495, 0.0, 0.095, 0.055, 0.56, 0.014, "stone_trim", ao=0.96)
    pb.add_chamfer_box(0.05, 0.495, 0.0, 0.095, 0.055, 0.56, 0.014, "stone_trim", ao=0.96)
    # Soil bed inside lower trough
    pb.add_box(-1.25, 0.26, -0.47, -0.03, 0.44, 0.47, "soil_dark", ao=0.72)

    # Upper stepped concrete planter trough (Manor junction rising terrace rhythm!)
    pb.add_hollow_ring_loft([
        (_rect_poly(0.10, -0.62, 1.44, 0.62), 0.08),
        (_rect_poly(0.10, -0.62, 1.44, 0.62), 0.78),
        (_rect_poly(0.24, -0.48, 1.30, 0.48), 0.78),
        (_rect_poly(0.24, -0.48, 1.30, 0.48), 0.50),
        (_rect_poly(0.22, -0.50, 1.32, 0.50), 0.08),
    ], ["concrete_slab", "concrete_slab", "concrete_slab", "concrete_slab", "concrete_slab"], ao=0.92)
    # Coping cap overhanging upper trough
    pb.add_chamfer_box(0.77, 0.775, 0.55, 0.70, 0.055, 0.095, 0.014, "stone_trim", ao=0.97)
    pb.add_chamfer_box(0.77, 0.775, -0.55, 0.70, 0.055, 0.095, 0.014, "stone_trim", ao=0.97)
    pb.add_chamfer_box(0.17, 0.775, 0.0, 0.095, 0.055, 0.56, 0.014, "stone_trim", ao=0.97)
    pb.add_chamfer_box(1.37, 0.775, 0.0, 0.095, 0.055, 0.56, 0.014, "stone_trim", ao=0.97)
    pb.add_box(0.25, 0.48, -0.47, 1.29, 0.72, 0.47, "soil_dark", ao=0.72)

    # Architectural concrete board-form seam pilasters on front +Z face
    for px in (-1.05, -0.35, 0.45, 1.12):
        h_top = 0.48 if px < 0.1 else 0.76
        pb.add_box(px - 0.025, 0.08, 0.618, px + 0.025, h_top, 0.635, "plinth_stone", ao=0.82)

    # Warm Swiss larch timber-slat cantilevered bench along +Z front (lower & upper stepped run!)
    # Lower bench (x=-1.36..0.06, z=0.63..1.01, seat top y=0.46)
    for bx in (-1.20, -0.64, -0.08):
        # Gusseted dark steel support bracket
        pb.add_box(bx - 0.025, 0.24, 0.61, bx + 0.025, 0.415, 0.65, "metal_dark", ao=0.76)
        pb.add_box(bx - 0.022, 0.37, 0.63, bx + 0.022, 0.415, 0.99, "metal_dark", ao=0.82)
        pb.add_tube([(bx, 0.27, 0.64), (bx, 0.39, 0.93)], radius=0.018, segs=4, mat="metal_dark", ao=0.78, smooth=False)
    for si in range(5):
        sz0 = 0.645 + si * 0.074
        pb.add_chamfer_box(-0.65, 0.415, sz0 + 0.031, 0.71, 0.044, 0.031, 0.008, "timber_warm", ao=0.95)

    # Upper stepped timber bench lip wrapping +Z front of the raised tier (x=0.14..1.42, z=0.63..0.98, y=0.46)
    for bx in (0.28, 0.78, 1.28):
        pb.add_box(bx - 0.025, 0.24, 0.61, bx + 0.025, 0.415, 0.65, "metal_dark", ao=0.76)
        pb.add_box(bx - 0.022, 0.37, 0.63, bx + 0.022, 0.415, 0.97, "metal_dark", ao=0.82)
        pb.add_tube([(bx, 0.27, 0.64), (bx, 0.39, 0.91)], radius=0.018, segs=4, mat="metal_dark", ao=0.78, smooth=False)
    for si in range(4):
        sz0 = 0.65 + si * 0.078
        pb.add_chamfer_box(0.78, 0.415, sz0 + 0.033, 0.64, 0.044, 0.033, 0.008, "timber_warm", ao=0.95)

    # End-wrap timber bench slats along -X corner (corner seating like Manor!)
    for bz in (-0.42, 0.0, 0.42):
        pb.add_box(-1.43, 0.24, bz - 0.025, -1.39, 0.415, bz + 0.025, "metal_dark", ao=0.76)
        pb.add_box(-1.74, 0.37, bz - 0.022, -1.40, 0.415, bz + 0.022, "metal_dark", ao=0.82)
        pb.add_tube([(-1.42, 0.27, bz), (-1.68, 0.39, bz)], radius=0.018, segs=4, mat="metal_dark", ao=0.78, smooth=False)
    for si in range(4):
        sx0 = -1.73 + si * 0.078
        pb.add_chamfer_box(sx0 + 0.032, 0.415, 0.0, 0.032, 0.044, 0.56, 0.008, "timber_warm", ao=0.94)

    # Slatted timber backrest bar mounted along the upper concrete step cap (+Z edge)
    for bx in (0.34, 0.78, 1.22):
        pb.add_box(bx - 0.018, 0.78, 0.54, bx + 0.018, 1.00, 0.57, "metal_dark", ao=0.82)
    pb.add_chamfer_box(0.78, 0.89, 0.59, 0.58, 0.11, 0.024, 0.007, "timber_warm", ao=0.96)

    # Sculpted alpine ornamental shrubs rising from both soil beds
    # Woody multi-stems in lower bed
    for sx, sz, tx, tz, th in [
        (-0.92, -0.04, -1.00, 0.05, 0.82),
        (-0.92, -0.04, -0.82, -0.10, 0.88),
        (-0.42, 0.06, -0.34, 0.14, 0.76),
    ]:
        pb.add_tube([(sx, 0.38, sz), (tx, th, tz)], radius=[0.028, 0.014], segs=5, mat="timber_bark", ao=0.76, smooth=True)
    # Lower shrub clusters
    for cx, cy, cz, rx, ry, rz, mat_n, sd in [
        (-0.95, 0.68, 0.02, 0.34, 0.28, 0.32, "foliage_deep", 1.1),
        (-0.78, 0.86, -0.08, 0.28, 0.24, 0.26, "foliage_shrub", 2.3),
        (-1.05, 0.82, 0.12, 0.24, 0.22, 0.24, "foliage_shrub", 3.5),
        (-0.42, 0.62, 0.08, 0.32, 0.24, 0.30, "foliage_deep", 4.7),
        (-0.30, 0.76, -0.04, 0.26, 0.20, 0.24, "foliage_shrub", 5.9),
        (-0.56, 0.78, 0.18, 0.22, 0.18, 0.22, "foliage_shrub", 7.1),
    ]:
        pb.add_icosphere_cluster((cx, cy, cz), rx, ry, rz, mat_n, ao=0.88, seed=sd, lump=0.14, rings=5, segs=10)

    # Upper shrub & ornamental small shrub-tree clusters
    for sx, sz, tx, tz, th in [
        (0.56, -0.05, 0.48, 0.06, 1.32),
        (0.56, -0.05, 0.66, -0.10, 1.44),
        (1.02, 0.08, 1.10, 0.02, 1.18),
    ]:
        pb.add_tube([(sx, 0.66, sz), (tx, th, tz)], radius=[0.032, 0.015], segs=5, mat="timber_bark", ao=0.76, smooth=True)
    for cx, cy, cz, rx, ry, rz, mat_n, sd in [
        (0.58, 1.04, -0.02, 0.34, 0.30, 0.32, "foliage_deep", 8.3),
        (0.46, 1.32, 0.08, 0.30, 0.28, 0.28, "foliage_shrub", 9.5),
        (0.70, 1.42, -0.10, 0.28, 0.26, 0.26, "foliage_shrub", 10.7),
        (1.02, 0.98, 0.06, 0.32, 0.26, 0.30, "foliage_deep", 11.9),
        (1.10, 1.18, 0.02, 0.24, 0.22, 0.24, "foliage_shrub", 13.1),
    ]:
        pb.add_icosphere_cluster((cx, cy, cz), rx, ry, rz, mat_n, ao=0.90, seed=sd, lump=0.14, rings=5, segs=10)

    return pb.validate_and_finish()


# ---------------------------------------------------------------------------
# 2. midi_corner_clock_sign.glb
#    Architectural corner pylon carrying cantilevered digital clock/thermometer
#    + vertical illuminated commercial blade sign (matched to Manor junction!)
# ---------------------------------------------------------------------------
def _add_7seg_digit(pb: PropBuilder, cx: float, cy: float, cz_front: float, w: float, h: float, pattern: str, mat: str, yaw_xform: Matrix):
    t = w * 0.16
    hh = h * 0.5
    segs = {
        "a": (cx - w * 0.36, cy + hh - t * 0.9, cx + w * 0.36, cy + hh),
        "g": (cx - w * 0.36, cy - t * 0.5, cx + w * 0.36, cy + t * 0.5),
        "d": (cx - w * 0.36, cy - hh, cx + w * 0.36, cy - hh + t * 0.9),
        "f": (cx - w * 0.5, cy + t * 0.2, cx - w * 0.5 + t, cy + hh - t * 0.2),
        "b": (cx + w * 0.5 - t, cy + t * 0.2, cx + w * 0.5, cy + hh - t * 0.2),
        "e": (cx - w * 0.5, cy - hh + t * 0.2, cx - w * 0.5 + t, cy - t * 0.2),
        "c": (cx + w * 0.5 - t, cy - hh + t * 0.2, cx + w * 0.5, cy - t * 0.2),
    }
    for ch in pattern:
        x0, y0, x1, y1 = segs[ch]
        pb.add_box(x0, y0, cz_front - 0.008, x1, y1, cz_front + 0.010, mat, ao=1.0, xform=yaw_xform)


def build_midi_corner_clock_sign(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    pb = PropBuilder("midi_corner_clock_sign", mats)

    # Stepped granite ground collar + slope skirt (-0.18 m) + bolted steel flange
    pb.add_chamfer_box(0.0, -0.18, 0.0, 0.28, 0.36, 0.28, 0.035, "plinth_stone", ao=0.80)
    pb.add_chamfer_box(0.0, 0.18, 0.0, 0.21, 0.055, 0.21, 0.02, "cast_iron", ao=0.86)
    for sx in (-0.15, 0.15):
        for sz in (-0.15, 0.15):
            pb.add_lathe([(0.018, 0.23), (0.018, 0.258), (0.012, 0.264)], segs=6, mat="metal_galv", cx=sx, cz=sz, ao=0.92, smooth=False)

    # Main architectural tapered octagonal steel pylon mast (0.22m -> 4.32m)
    pb.add_lathe([
        (0.115, 0.22), (0.115, 0.42), (0.095, 0.48),
        (0.088, 2.25), (0.102, 2.28), (0.102, 2.38), (0.084, 2.41),
        (0.078, 4.18), (0.096, 4.21), (0.096, 4.26), (0.055, 4.34), (0.02, 4.38),
    ], segs=8, mat="metal_dark", ao=0.90, smooth=False, cap_top_mat="metal_galv")

    # ---- Cantilevered Digital Clock / Thermometer Housing (+X side, y=3.75..4.18) ----
    # Twin diagonal structural arms + mounting plate (matching Manor junction projecting clock!)
    pb.add_box(0.06, 3.68, -0.09, 0.115, 4.16, 0.09, "cast_iron", ao=0.82)
    pb.add_tube([(0.09, 4.02, -0.06), (0.58, 4.02, -0.06)], radius=0.026, segs=6, mat="metal_dark", smooth=False)
    pb.add_tube([(0.09, 4.02, 0.06), (0.58, 4.02, 0.06)], radius=0.026, segs=6, mat="metal_dark", smooth=False)
    pb.add_tube([(0.09, 3.74, 0.0), (0.50, 3.98, 0.0)], radius=0.024, segs=6, mat="metal_dark", smooth=False)

    # Clock box tilted slightly downward for pedestrian readability from the sidewalk
    clk_xf = (
        Matrix.Translation(Vector((0.88, 3.96, 0.0)))
        @ Matrix.Rotation(math.radians(-6.0), 4, "X")
    )
    # Main chamfered anthracite housing (1.06m wide x 0.44m tall x 0.24m deep)
    pb.add_chamfer_box(0.0, -0.22, 0.0, 0.53, 0.44, 0.125, 0.026, "metal_dark", ao=0.90, xform=clk_xf)
    # Top overhanging rain hood visor
    pb.add_box(-0.54, 0.205, -0.155, 0.54, 0.24, 0.165, "cast_iron", ao=0.94, xform=clk_xf)
    # Front (+Z) and Back (-Z) smoked dark display bezels + glowing red 7-segment "14:27"
    for side_z, rot_y in [(0.122, 0.0), (-0.122, math.pi)]:
        f_xf = clk_xf @ Matrix.Translation(Vector((0.0, 0.0, side_z))) @ Matrix.Rotation(rot_y, 4, "Y")
        pb.add_box(-0.46, -0.16, -0.01, 0.46, 0.16, 0.012, "display_dark", ao=0.80, xform=f_xf)
        # 4 digits: "14:27" (iconic Sion afternoon!)
        _add_7seg_digit(pb, -0.31, 0.0, 0.012, 0.115, 0.22, "bc", "led_red", f_xf)
        _add_7seg_digit(pb, -0.13, 0.0, 0.012, 0.115, 0.22, "fgbc", "led_red", f_xf)
        # Colon dots
        pb.add_box(-0.022, 0.038, 0.004, 0.022, 0.080, 0.022, "led_red", ao=1.0, xform=f_xf)
        pb.add_box(-0.022, -0.080, 0.004, 0.022, -0.038, 0.022, "led_red", ao=1.0, xform=f_xf)
        _add_7seg_digit(pb, 0.13, 0.0, 0.012, 0.115, 0.22, "abged", "led_red", f_xf)
        _add_7seg_digit(pb, 0.31, 0.0, 0.012, 0.115, 0.22, "abc", "led_red", f_xf)

    # Small recessed Swiss blue temperature badge under right edge of housing
    pb.add_box(-0.18, -0.255, -0.04, 0.18, -0.215, 0.04, "frame_light", ao=0.92, xform=clk_xf)

    # ---- Illuminated Vertical Commercial Blade Sign (-X side, y=2.15..3.52) ----
    # Twin horizontal standoff struts with end flanges
    for sy in (2.38, 3.28):
        pb.add_box(-0.105, sy - 0.045, -0.07, -0.06, sy + 0.045, 0.07, "cast_iron", ao=0.84)
        pb.add_tube([(-0.08, sy, 0.0), (-0.34, sy, 0.0)], radius=0.022, segs=6, mat="metal_galv", smooth=False)
        pb.add_box(-0.36, sy - 0.04, -0.065, -0.32, sy + 0.04, 0.065, "cast_iron", ao=0.84)

    # Outer extruded anthracite frame (0.58m wide x 1.38m tall x 0.14m deep)
    pb.add_chamfer_box(-0.64, 2.15, 0.0, 0.295, 1.38, 0.074, 0.018, "metal_dark", ao=0.90)
    # Recessed illuminated cream-white faces (front +Z and back -Z) + Manor-inspired Swiss blue header/footer bars
    for sz in (0.072, -0.072):
        z0 = sz - 0.008 if sz > 0 else sz - 0.012
        z1 = sz + 0.012 if sz > 0 else sz + 0.008
        pb.add_box(-0.88, 2.22, z0, -0.40, 3.46, z1, "lamp_emissive", ao=0.98)
        # Clean blue band header + crisp offset white emblem square (zero z-fighting!)
        zp0 = sz + 0.008 if sz > 0 else sz - 0.018
        zp1 = sz + 0.018 if sz > 0 else sz - 0.008
        ze0 = sz + 0.017 if sz > 0 else sz - 0.025
        ze1 = sz + 0.025 if sz > 0 else sz - 0.017
        pb.add_box(-0.88, 2.86, zp0, -0.40, 3.46, zp1, "swiss_blue", ao=0.95)
        pb.add_box(-0.78, 3.04, ze0, -0.50, 3.28, ze1, "frame_light", ao=0.98)
        pb.add_box(-0.86, 2.38, zp0, -0.42, 2.48, zp1, "swiss_blue", ao=0.94)
        pb.add_box(-0.74, 2.58, zp0, -0.54, 2.66, zp1, "metal_dark", ao=0.92)

    return pb.validate_and_finish()


# ---------------------------------------------------------------------------
# 3. midi_tree_grate_and_signpost.glb
#    Flush cast-iron tree grate + Swiss one-way & no-parking traffic signpost pair
#    (matched to foreground right of avenue_du_midi_manor_junction.jpg!)
# ---------------------------------------------------------------------------
def build_midi_tree_grate_and_signpost(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    pb = PropBuilder("midi_tree_grate_and_signpost", mats)

    # Outer Valais granite tree-pit curb ring (1.56 x 1.56 m flush, skirt to -0.16m)
    pb.add_hollow_ring_loft([
        (_rect_poly(-0.78, -0.78, 0.78, 0.78), -0.16),
        (_rect_poly(-0.78, -0.78, 0.78, 0.78), 0.032),
        (_rect_poly(-0.68, -0.68, 0.68, 0.68), 0.032),
        (_rect_poly(-0.68, -0.68, 0.68, 0.68), -0.16),
    ], "plinth_stone", ao=0.84)

    # Recessed dark soil / mulch bed beneath the cast-iron grate bars
    pb.add_box(-0.69, -0.14, -0.69, 0.69, 0.004, 0.69, "soil_dark", ao=0.65)

    # Cast-iron outer square frame & inner trunk aperture ring (center r=0.22m open)
    pb.add_hollow_ring_loft([
        (_rect_poly(-0.68, -0.68, 0.68, 0.68), 0.002),
        (_rect_poly(-0.68, -0.68, 0.68, 0.68), 0.036),
        (_rect_poly(-0.61, -0.61, 0.61, 0.61), 0.036),
        (_rect_poly(-0.61, -0.61, 0.61, 0.61), 0.002),
    ], "cast_iron", ao=0.86)

    # Concentric cast-iron inner tree aperture collars (octagonal)
    def _oct(r: float) -> list[tuple[float, float]]:
        return [(r * math.cos(math.pi / 8.0 + 2.0 * math.pi * i / 8.0),
                 r * math.sin(math.pi / 8.0 + 2.0 * math.pi * i / 8.0)) for i in range(8)]

    for r_in, r_out in [(0.21, 0.255), (0.37, 0.405), (0.52, 0.555)]:
        pb.add_hollow_ring_loft([
            (_oct(r_out), 0.004), (_oct(r_out), 0.034),
            (_oct(r_in), 0.034), (_oct(r_in), 0.004),
        ], "cast_iron", ao=0.88)

    # 8 radial cast-iron spoke bars linking inner ring to outer frame
    for i in range(8):
        ang = 2.0 * math.pi * i / 8.0
        r0, r1 = 0.225, 0.64
        x0, z0 = r0 * math.cos(ang), r0 * math.sin(ang)
        x1, z1 = r1 * math.cos(ang), r1 * math.sin(ang)
        pb.add_tube([(x0, 0.020, z0), (x1, 0.020, z1)], radius=0.018, segs=4, mat="cast_iron", ao=0.86, smooth=False)

    # Subtle bolted corner plates linking tree grate quadrants
    for sx in (-0.64, 0.64):
        for sz in (-0.64, 0.64):
            pb.add_box(sx - 0.035, 0.032, sz - 0.035, sx + 0.035, 0.044, sz + 0.035, "metal_dark", ao=0.90)

    # ---- Swiss Galvanized Traffic Signpost Pair (mounted cleanly beside grate at x=0.96, z=0.0) ----
    px, pz = 0.96, 0.0
    # Granite collar + cast-iron socket flange
    pb.add_lathe([(0.135, -0.16), (0.135, 0.045), (0.10, 0.075), (0.072, 0.09)], segs=8, mat="plinth_stone", cx=px, cz=pz, ao=0.82, smooth=False)
    pb.add_lathe([(0.088, 0.07), (0.088, 0.115), (0.055, 0.14)], segs=8, mat="cast_iron", cx=px, cz=pz, ao=0.86, smooth=False)
    # Galvanized steel pole (height 3.12m)
    pb.add_lathe([(0.034, 0.12), (0.034, 3.08), (0.040, 3.09), (0.040, 3.12), (0.015, 3.14)], segs=10, mat="metal_galv", cx=px, cz=pz, ao=0.94, smooth=True)

    # Sign mounting clamps (behind plates at z = +0.035)
    for cy in (2.82, 2.48, 2.08, 1.82, 1.56):
        pb.add_box(px - 0.055, cy - 0.018, pz - 0.042, px + 0.055, cy + 0.018, pz + 0.048, "metal_galv", ao=0.86)

    # 1) Upper Sign: Swiss Blue Square ONE-WAY Arrow Sign (0.56m x 0.56m, center y=2.66m)
    sy1 = 2.66
    pb.add_box(px - 0.285, sy1 - 0.285, pz + 0.036, px + 0.285, sy1 + 0.285, pz + 0.052, "metal_galv", ao=0.90)
    pb.add_box(px - 0.275, sy1 - 0.275, pz + 0.050, px + 0.275, sy1 + 0.275, pz + 0.060, "frame_light", ao=0.96)
    pb.add_box(px - 0.242, sy1 - 0.242, pz + 0.058, px + 0.242, sy1 + 0.242, pz + 0.068, "swiss_blue", ao=0.96)
    # Crisp raised white upward arrow shaft + arrowhead
    pb.add_box(px - 0.048, sy1 - 0.175, pz + 0.066, px + 0.048, sy1 + 0.045, pz + 0.076, "frame_light", ao=0.98)
    arrow_poly = [
        (px - 0.135, sy1 + 0.025),
        (px + 0.135, sy1 + 0.025),
        (px, sy1 + 0.190),
    ]
    # Extrude arrow prism along Z
    av_f = [Vector((x, y, pz + 0.076)) for x, y in arrow_poly]
    av_b = [Vector((x, y, pz + 0.065)) for x, y in arrow_poly]
    pb.add_closed_polyhedron(av_f + av_b, [(0, 1, 2), (5, 4, 3), (0, 3, 4, 1), (1, 4, 5, 2), (2, 5, 3, 0)], "frame_light", 0.98)

    # 2) Lower Sign: Swiss Red/Blue NO-STOPPING Circular Sign (Ø 0.56m, center y=1.96m)
    sy2 = 1.96
    disc_xf = Matrix.Translation(Vector((px, sy2, pz + 0.048))) @ Matrix.Rotation(math.radians(90.0), 4, "X")
    # Aluminum backplate + thin white rim
    pb.add_lathe([(0.285, -0.012), (0.285, 0.004)], segs=24, mat="metal_galv", xform=disc_xf, ao=0.90, smooth=True)
    pb.add_lathe([(0.275, 0.002), (0.275, 0.011)], segs=24, mat="frame_light", xform=disc_xf, ao=0.96, smooth=True)
    # Red outer rim ring + inner blue field
    pb.add_lathe([(0.258, 0.009), (0.258, 0.017)], segs=24, mat="swiss_red", xform=disc_xf, ao=0.96, smooth=True)
    pb.add_lathe([(0.195, 0.015), (0.195, 0.021)], segs=24, mat="swiss_blue", xform=disc_xf, ao=0.96, smooth=True)
    # Bold red diagonal X crossbars (classic Swiss no-stopping sign at Manor junction!)
    for ang_deg in (45.0, -45.0):
        xf_bar = Matrix.Translation(Vector((px, sy2, pz + 0.071))) @ Matrix.Rotation(math.radians(ang_deg), 4, "Z")
        pb.add_box(-0.205, -0.028, -0.005, 0.205, 0.028, 0.006, "swiss_red", ao=0.98, xform=xf_bar)

    # 3) Small white supplementary street plaque below circular sign (0.42m x 0.16m, center y=1.54m)
    sy3 = 1.54
    pb.add_box(px - 0.21, sy3 - 0.082, pz + 0.036, px + 0.21, sy3 + 0.082, pz + 0.050, "metal_galv", ao=0.90)
    pb.add_box(px - 0.20, sy3 - 0.074, pz + 0.048, px + 0.20, sy3 + 0.074, pz + 0.058, "frame_light", ao=0.96)
    pb.add_box(px - 0.15, sy3 + 0.015, pz + 0.056, px + 0.15, sy3 + 0.036, pz + 0.062, "metal_dark", ao=0.92)
    pb.add_box(px - 0.11, sy3 - 0.035, pz + 0.056, px + 0.11, sy3 - 0.016, pz + 0.062, "metal_dark", ao=0.92)

    return pb.validate_and_finish()


# ---------------------------------------------------------------------------
# 4. scex_cliff_terrace_railing.glb
#    4.0 m modular dark forged-steel terrace balustrade on Valais granite curb
# ---------------------------------------------------------------------------
def build_scex_cliff_terrace_railing(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    pb = PropBuilder("scex_cliff_terrace_railing", mats)

    # Heavy Valais granite curb plinth (4.0m long, skirt down to -0.26m for slope safety)
    pb.add_box(-2.00, -0.26, -0.14, 2.00, 0.16, 0.14, "plinth_stone", ao=0.82)
    # Chamfered coping stones with rhythmic 1m expansion reveals
    for seg_x in (-1.50, -0.50, 0.50, 1.50):
        pb.add_chamfer_box(seg_x, 0.155, 0.0, 0.494, 0.055, 0.165, 0.012, "stone_trim", ao=0.94)

    # 3 primary square forged-steel newel posts with bolted base flanges & pyramidal finials
    for px in (-1.90, 0.0, 1.90):
        pb.add_chamfer_box(px, 0.205, 0.0, 0.072, 0.025, 0.072, 0.008, "cast_iron", ao=0.84)
        for bx in (-0.05, 0.05):
            for bz in (-0.05, 0.05):
                pb.add_lathe([(0.008, 0.228), (0.008, 0.242)], segs=6, mat="metal_galv", cx=px + bx, cz=bz, smooth=False)
        pb.add_box(px - 0.036, 0.225, -0.036, px + 0.036, 1.12, 0.036, "metal_dark", ao=0.90)
        # Decorative collar rings
        pb.add_box(px - 0.048, 0.30, -0.048, px + 0.048, 0.335, 0.048, "cast_iron", ao=0.88)
        pb.add_box(px - 0.048, 0.90, -0.048, px + 0.048, 0.935, 0.048, "cast_iron", ao=0.88)
        # Stepped pyramidal cap finial
        pb.add_lathe([(0.054, 1.12), (0.054, 1.155), (0.032, 1.19), (0.010, 1.22)], segs=4, mat="cast_iron", cx=px, cz=0.0, angle_offset=math.pi / 4.0, ao=0.96, smooth=False)

    # Continuous horizontal rails spanning full 4.0 m width (butts cleanly with neighboring modules)
    pb.add_box(-2.00, 0.295, -0.022, 2.00, 0.33, 0.022, "metal_dark", ao=0.88)       # lower shoe rail
    pb.add_box(-2.00, 0.905, -0.022, 2.00, 0.94, 0.022, "metal_dark", ao=0.90)       # frieze rail
    pb.add_box(-2.00, 1.075, -0.030, 2.00, 1.105, 0.030, "metal_dark", ao=0.92)      # upper rail
    pb.add_chamfer_box(0.0, 1.102, 0.0, 2.00, 0.032, 0.044, 0.008, "cast_iron", ao=0.96)  # gripping cap bar

    # Dense vertical square forged balusters across both bays (clear Swiss civic rhythm)
    for bay_x0, bay_x1 in [(-1.82, -0.08), (0.08, 1.82)]:
        count = 11
        for i in range(count):
            t = i / (count - 1)
            bx = bay_x0 + t * (bay_x1 - bay_x0)
            pb.add_box(bx - 0.011, 0.32, -0.011, bx + 0.011, 1.08, 0.011, "metal_dark", ao=0.88)
            # Diamond decorative accent ring in the frieze band on alternating balusters
            if i < count - 1:
                mx = bx + (bay_x1 - bay_x0) / (count - 1) * 0.5
                xf_d = Matrix.Translation(Vector((mx, 0.99, 0.0))) @ Matrix.Rotation(math.radians(45.0), 4, "Z")
                pb.add_box(-0.042, -0.042, -0.012, 0.042, -0.028, 0.012, "cast_iron", ao=0.92, xform=xf_d)
                pb.add_box(-0.042, 0.028, -0.012, 0.042, 0.042, 0.012, "cast_iron", ao=0.92, xform=xf_d)
                pb.add_box(-0.042, -0.042, -0.012, -0.028, 0.042, 0.012, "cast_iron", ao=0.92, xform=xf_d)
                pb.add_box(0.028, -0.042, -0.012, 0.042, 0.042, 0.012, "cast_iron", ao=0.92, xform=xf_d)

    return pb.validate_and_finish()


# ---------------------------------------------------------------------------
# 5. scex_plaza_seating_island.glb
#    Valais granite curb planter island with curved timber seating,
#    ornamental courtyard tree, & anthracite perimeter bollards
#    (Hero intervention breaking up Place du Scex cobble desert!)
# ---------------------------------------------------------------------------
def build_scex_plaza_seating_island(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    pb = PropBuilder("scex_plaza_seating_island", mats)

    # Rounded stadium-shaped Valais granite curb planter body (length 4.4m x width 2.2m, skirt to -0.28m)
    outer_base = _stadium_poly(1.10, 1.08, segs_half=8)
    outer_top = _stadium_poly(1.10, 1.06, segs_half=8)
    coping_out = _stadium_poly(1.10, 1.13, segs_half=8)
    coping_in = _stadium_poly(1.10, 0.84, segs_half=8)
    inner_wall = _stadium_poly(1.10, 0.86, segs_half=8)

    pb.add_hollow_ring_loft([
        (outer_base, -0.28),
        (outer_top, 0.44),
        (inner_wall, 0.44),
        (inner_wall, 0.24),
        (_stadium_poly(1.10, 0.88, segs_half=8), -0.28),
    ], "plinth_stone", ao=0.86, smooth_quads=True)

    # Wide overhanging bush-hammered granite coping cap ring
    pb.add_hollow_ring_loft([
        (coping_out, 0.43),
        (coping_out, 0.505),
        (coping_in, 0.505),
        (coping_in, 0.43),
    ], "stone_trim", ao=0.95, smooth_quads=True)

    # Raised dark soil bed inside island
    pb.add_prism_y(_stadium_poly(1.08, 0.85, segs_half=8), 0.16, 0.41, "soil_dark", ao=0.72, smooth_sides=True)

    # Integrated curved warm Swiss larch timber seating flanking BOTH long sides (+Z & -Z)
    for side in (1.0, -1.0):
        # 4 cast-iron cantilevered bench brackets bolted into the curved granite wall
        for bx in (-0.98, -0.34, 0.34, 0.98):
            pb.add_box(bx - 0.025, 0.24, side * 1.04 - 0.02, bx + 0.025, 0.44, side * 1.04 + 0.02, "cast_iron", ao=0.78)
            z_a = side * 1.04
            z_b = side * 1.48
            pb.add_box(bx - 0.022, 0.40, min(z_a, z_b), bx + 0.022, 0.44, max(z_a, z_b), "cast_iron", ao=0.82)
            pb.add_tube([(bx, 0.27, side * 1.07), (bx, 0.41, side * 1.42)], radius=0.018, segs=4, mat="cast_iron", ao=0.78, smooth=False)
        # 5 warm larch slats running cleanly across the straight central seating zone
        for si in range(5):
            sz = side * (1.13 + si * 0.078)
            pb.add_chamfer_box(0.0, 0.44, sz, 1.18, 0.044, 0.032, 0.008, "timber_warm", ao=0.96)
        # Gentle angled backrest slats supported by 2 curved end uprights near the coping edge
        for bx in (-0.72, 0.72):
            pb.add_tube([(bx, 0.46, side * 1.05), (bx, 0.80, side * 0.96)], radius=0.020, segs=5, mat="cast_iron", ao=0.86, smooth=True)
        pb.add_chamfer_box(0.0, 0.66, side * 0.99, 1.06, 0.13, 0.024, 0.007, "timber_warm", ao=0.96)

    # Low alpine boxwood / ornamental shrub mounds filling both curved end lobes
    for cx, cy, cz, rx, ry, rz, mat_n, sd in [
        (-1.26, 0.56, 0.04, 0.44, 0.28, 0.46, "foliage_deep", 1.2),
        (-1.42, 0.68, -0.10, 0.34, 0.24, 0.34, "foliage_shrub", 2.4),
        (-1.12, 0.64, 0.26, 0.28, 0.20, 0.26, "foliage_shrub", 3.6),
        (1.24, 0.58, -0.06, 0.46, 0.30, 0.44, "foliage_deep", 4.8),
        (1.40, 0.70, 0.14, 0.32, 0.24, 0.32, "foliage_shrub", 6.0),
        (1.06, 0.66, -0.24, 0.30, 0.22, 0.28, "foliage_shrub", 7.2),
        (-0.24, 0.54, 0.18, 0.36, 0.22, 0.32, "foliage_deep", 8.4),
        (0.28, 0.56, -0.18, 0.36, 0.24, 0.30, "foliage_deep", 9.6),
    ]:
        pb.add_icosphere_cluster((cx, cy, cz), rx, ry, rz, mat_n, ao=0.88, seed=sd, lump=0.14, rings=5, segs=10)

    # Graceful multi-stem ornamental courtyard tree centered on the island (breaks up cliff silhouette!)
    trunks = [
        [(0.0, 0.36, 0.0), (-0.12, 1.15, 0.08), (-0.36, 2.05, 0.26), (-0.54, 2.65, 0.36)],
        [(0.04, 0.36, -0.04), (0.18, 1.25, -0.10), (0.44, 2.15, -0.24), (0.62, 2.75, -0.30)],
        [(-0.04, 0.36, 0.02), (0.0, 1.38, 0.02), (0.06, 2.38, 0.10), (0.10, 3.05, 0.08)],
    ]
    for path in trunks:
        pb.add_tube(path, radius=[0.095, 0.072, 0.048, 0.024], segs=6, mat="timber_bark", ao=0.82, smooth=True)

    # Layered open airy alpine canopy clusters
    for cx, cy, cz, rx, ry, rz, mat_n, sd in [
        (-0.56, 2.78, 0.34, 0.82, 0.56, 0.78, "foliage_deep", 11.1),
        (-0.74, 3.02, 0.42, 0.62, 0.44, 0.58, "foliage_shrub", 12.2),
        (0.62, 2.86, -0.28, 0.86, 0.58, 0.80, "foliage_deep", 13.3),
        (0.78, 3.12, -0.18, 0.64, 0.46, 0.60, "foliage_shrub", 14.4),
        (0.08, 3.24, 0.08, 0.92, 0.64, 0.86, "foliage_deep", 15.5),
        (0.06, 3.56, 0.12, 0.74, 0.52, 0.68, "foliage_shrub", 16.6),
        (-0.22, 3.20, -0.40, 0.56, 0.42, 0.52, "foliage_shrub", 17.7),
        (0.32, 3.14, 0.46, 0.54, 0.40, 0.52, "foliage_shrub", 18.8),
    ]:
        pb.add_icosphere_cluster((cx, cy, cz), rx, ry, rz, mat_n, ao=0.90, seed=sd, lump=0.14, rings=5, segs=10)

    # 4 Swiss anthracite bollards guarding the rounded ends of the seating island
    for bx, bz in [(-2.36, -0.58), (-2.36, 0.58), (2.36, -0.58), (2.36, 0.58)]:
        pb.add_lathe([
            (0.092, -0.22), (0.092, 0.03), (0.072, 0.05),
            (0.068, 0.69), (0.070, 0.70), (0.070, 0.78),
            (0.068, 0.79), (0.068, 0.86), (0.054, 0.905), (0.020, 0.925),
        ], segs=12, mat=[
            "cast_iron", "cast_iron", "cast_iron", "metal_dark",
            "reflective_white", "reflective_white", "metal_dark",
            "metal_dark", "metal_dark",
        ], cx=bx, cz=bz, ao=0.92, smooth=True)

    return pb.validate_and_finish()


BUILDERS = [
    build_midi_stepped_planter_bench,
    build_midi_corner_clock_sign,
    build_midi_tree_grate_and_signpost,
    build_scex_cliff_terrace_railing,
    build_scex_plaza_seating_island,
]


# ---------------------------------------------------------------------------
# GLB Exporter & doubleSided: false Verifier
# ---------------------------------------------------------------------------
def clear_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)


def inspect_glb_doublesided(glb_path: Path) -> list[tuple[str, object]]:
    raw = glb_path.read_bytes()
    magic, version, length = struct.unpack_from("<4sII", raw, 0)
    assert magic == b"glTF" and version == 2
    chunk_len, chunk_type = struct.unpack_from("<II", raw, 12)
    assert chunk_type == 0x4E4F534A  # JSON
    meta = json.loads(raw[20 : 20 + chunk_len].decode("utf-8"))
    out = []
    for m in meta.get("materials", []):
        out.append((m.get("name", "?"), m.get("doubleSided", None)))
    return out


def export_prop(obj: bpy.types.Object, val_report: dict, out_path: Path) -> dict:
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

    ds = inspect_glb_doublesided(out_path)
    bad_ds = [item for item in ds if item[1] is not False]
    if bad_ds:
        # Blender 5.x sometimes omits doubleSided when False; explicitly enforce doubleSided: false in JSON chunk
        raw = out_path.read_bytes()
        magic, version, total_len = struct.unpack_from("<4sII", raw, 0)
        jlen, jtype = struct.unpack_from("<II", raw, 12)
        meta = json.loads(raw[20 : 20 + jlen].decode("utf-8"))
        for m in meta.get("materials", []):
            m["doubleSided"] = False
        new_json = json.dumps(meta, separators=(",", ":")).encode("utf-8")
        pad = (4 - (len(new_json) % 4)) % 4
        new_json += b" " * pad
        rest = raw[20 + jlen :]
        new_total = 12 + 8 + len(new_json) + len(rest)
        out_path.write_bytes(struct.pack("<4sII", magic, version, new_total) + struct.pack("<II", len(new_json), jtype) + new_json + rest)
        ds = inspect_glb_doublesided(out_path)

    mesh = obj.data
    xs = [v.co.x for v in mesh.vertices]
    ys = [v.co.z for v in mesh.vertices]
    zs = [-v.co.y for v in mesh.vertices]
    lo, hi = TRI_BUDGETS[obj.name]
    tris = val_report["triangles"]
    return {
        "name": obj.name,
        "glb": str(out_path),
        "bytes": out_path.stat().st_size,
        "triangles": tris,
        "budget": [lo, hi],
        "budgetStatus": "OK" if lo <= tris <= hi else "OUT_OF_BUDGET",
        "boundaryEdges": val_report["boundaryEdges"],
        "nonManifoldEdges": val_report["nonManifoldEdges"],
        "degenerateTris": val_report["degenerateTris"],
        "signedVolumeM3": val_report["signedVolumeM3"],
        "doubleSidedAllFalse": all(v is False for _, v in ds),
        "materials": [m.name for m in mesh.materials if m],
        "gltfBoundsMin": [round(min(xs), 4), round(min(ys), 4), round(min(zs), 4)],
        "gltfBoundsMax": [round(max(xs), 4), round(max(ys), 4), round(max(zs), 4)],
        "gltfExtent": [round(max(xs) - min(xs), 4), round(max(ys) - min(ys), 4), round(max(zs) - min(zs), 4)],
    }


# ---------------------------------------------------------------------------
# Labeled 5-Prop Contact Sheet Renderer (direct from exported GLBs!)
# ---------------------------------------------------------------------------
def setup_studio(scene: bpy.types.Scene, width: int = 1600, height: int = 960):
    scene.render.engine = "BLENDER_EEVEE"
    scene.render.resolution_x = width
    scene.render.resolution_y = height
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"

    world = bpy.data.worlds.new("Zone3SheetWorld")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg:
        bg.inputs["Color"].default_value = (0.52, 0.62, 0.78, 1.0)
        bg.inputs["Strength"].default_value = 0.85

    sun = bpy.data.lights.new("SunKey", type="SUN")
    sun.energy = 4.5
    sun.color = (1.0, 0.94, 0.84)
    sun.angle = math.radians(1.5)
    so = bpy.data.objects.new("SunKey", sun)
    scene.collection.objects.link(so)
    so.rotation_euler = (math.radians(52.0), math.radians(12.0), math.radians(-36.0))

    fill = bpy.data.lights.new("SkyFill", type="SUN")
    fill.energy = 1.15
    fill.color = (0.72, 0.85, 1.0)
    fill.angle = math.radians(22.0)
    fo = bpy.data.objects.new("SkyFill", fill)
    scene.collection.objects.link(fo)
    fo.rotation_euler = (math.radians(66.0), 0.0, math.radians(145.0))


def aim_camera(cam_obj: bpy.types.Object, loc: Vector, tgt: Vector, lens: float = 40.0):
    cam_obj.location = loc
    cam_obj.rotation_euler = (tgt - loc).to_track_quat("-Z", "Y").to_euler()
    cam_obj.data.type = "PERSP"
    cam_obj.data.lens = lens
    cam_obj.data.clip_start = 0.05
    cam_obj.data.clip_end = 150.0


def render_individual_tile(glb_path: Path, out_png: Path, cam_loc: tuple[float, float, float], cam_tgt: tuple[float, float, float], yaw_deg: float, lens: float):
    clear_scene()
    scene = bpy.context.scene
    setup_studio(scene, width=640, height=480)

    before = set(bpy.data.objects)
    bpy.ops.import_scene.gltf(filepath=str(glb_path))
    for o in bpy.data.objects:
        if o not in before and o.type == "MESH":
            o.rotation_euler = (0.0, 0.0, math.radians(yaw_deg))

    # Subtle cobble-toned ground reference plane at Y=0.0
    bpy.ops.mesh.primitive_plane_add(size=24.0, location=(0.0, 0.0, 0.0))
    g = bpy.context.active_object
    gmat = bpy.data.materials.new("StudioGround")
    gmat.use_nodes = True
    bsdf = next(n for n in gmat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
    bsdf.inputs["Base Color"].default_value = (0.24, 0.225, 0.205, 1.0)
    bsdf.inputs["Roughness"].default_value = 0.88
    g.data.materials.append(gmat)

    cam_data = bpy.data.cameras.new("TileCam")
    cam_obj = bpy.data.objects.new("TileCam", cam_data)
    scene.collection.objects.link(cam_obj)
    scene.camera = cam_obj
    aim_camera(cam_obj, g2b(cam_loc), g2b(cam_tgt), lens=lens)

    out_png.parent.mkdir(parents=True, exist_ok=True)
    scene.render.filepath = str(out_png)
    bpy.ops.render.render(write_still=True)


def render_contact_sheet(stats: list[dict], sheet_out: Path):
    """Renders 5 clean closeup studio tiles + 1 hero lineup tile and stitches a labeled 3x2 sheet."""
    tmp_dir = sheet_out.parent / "_tmp_z3_tiles"
    tmp_dir.mkdir(parents=True, exist_ok=True)
    by_name = {s["name"]: s for s in stats}

    specs = [
        ("midi_stepped_planter_bench",   (2.8, 1.55, 3.6),  (-0.05, 0.62, 0.15), -22.0, 40.0),
        ("midi_corner_clock_sign",       (2.2, 2.60, 7.6),  (0.18, 2.15, 0.0),   -12.0, 36.0),
        ("midi_tree_grate_and_signpost", (2.4, 1.95, 5.8),  (0.32, 1.48, 0.0),   -14.0, 36.0),
        ("scex_cliff_terrace_railing",   (3.3, 1.45, 3.9),  (0.0, 0.68, 0.0),     14.0, 38.0),
        ("scex_plaza_seating_island",    (5.2, 2.75, 6.8),  (0.0, 1.85, 0.0),    -20.0, 36.0),
    ]
    tile_paths: list[tuple[str, Path, dict]] = []
    for name, loc, tgt, yaw, lens in specs:
        p = tmp_dir / f"{name}.png"
        render_individual_tile(Path(by_name[name]["glb"]), p, loc, tgt, yaw, lens)
        tile_paths.append((name, p, by_name[name]))

    # Tile 6: assembled lineup overview
    clear_scene()
    scene = bpy.context.scene
    setup_studio(scene, width=640, height=480)
    lineup = [
        ("midi_stepped_planter_bench",   (-4.2, 0.0, 0.8), 16.0),
        ("midi_corner_clock_sign",       (-1.8, 0.0, -1.6), 12.0),
        ("midi_tree_grate_and_signpost", (-0.6, 0.0, 1.6), 0.0),
        ("scex_cliff_terrace_railing",   (3.2, 0.0, -2.0), -10.0),
        ("scex_plaza_seating_island",    (3.2, 0.0, 1.5), -14.0),
    ]
    for name, pos, yaw in lineup:
        before = set(bpy.data.objects)
        bpy.ops.import_scene.gltf(filepath=by_name[name]["glb"])
        for o in bpy.data.objects:
            if o not in before and o.type == "MESH":
                o.location = g2b(pos)
                o.rotation_euler = (0.0, 0.0, math.radians(yaw))
    bpy.ops.mesh.primitive_plane_add(size=30.0, location=(0.0, 0.0, 0.0))
    g = bpy.context.active_object
    gmat = bpy.data.materials.new("LineupGround")
    gmat.use_nodes = True
    bsdf = next(n for n in gmat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
    bsdf.inputs["Base Color"].default_value = (0.24, 0.225, 0.205, 1.0)
    bsdf.inputs["Roughness"].default_value = 0.88
    g.data.materials.append(gmat)
    cam_data = bpy.data.cameras.new("LineupCam")
    cam_obj = bpy.data.objects.new("LineupCam", cam_data)
    scene.collection.objects.link(cam_obj)
    scene.camera = cam_obj
    aim_camera(cam_obj, g2b((-0.6, 3.6, 11.4)), g2b((0.1, 1.35, -0.2)), lens=36.0)
    lineup_png = tmp_dir / "lineup.png"
    scene.render.filepath = str(lineup_png)
    bpy.ops.render.render(write_still=True)

    # Compose labeled 3x2 sheet using Windows System.Drawing (zero pip deps!)
    import subprocess

    tw, th, hdr_h = 640, 480, 52
    total_tris = sum(s["triangles"] for s in stats)
    total_kb = sum(s["bytes"] for s in stats) / 1024.0
    header = f"Sion Zone 3 Props  |  Avenue du Midi / Manor Junction & Place du Scex  |  {total_tris} tris  |  {total_kb:.1f} KiB  |  doubleSided: false"

    cells_meta = []
    for label, png_path, info in tile_paths + [("ALL 5 - ASSEMBLED LINEUP", lineup_png, None)]:
        if info is not None:
            txt = f"{label}  |  {info['triangles']} tris  |  {info['bytes']/1024:.1f} KiB  |  {info['gltfExtent'][0]:.2f}x{info['gltfExtent'][1]:.2f}x{info['gltfExtent'][2]:.2f}m"
        else:
            txt = label
        cells_meta.append({"path": str(png_path), "label": txt})

    meta_json = tmp_dir / "sheet_meta.json"
    sheet_out.parent.mkdir(parents=True, exist_ok=True)
    meta_json.write_text(json.dumps({
        "out": str(sheet_out),
        "tw": tw, "th": th, "hdr": hdr_h,
        "header": header,
        "cells": cells_meta,
    }), encoding="utf-8")

    ps_script = f"""
Add-Type -AssemblyName System.Drawing
$m = Get-Content -Raw '{meta_json}' | ConvertFrom-Json
$w = [int]$m.tw * 3
$h = [int]$m.th * 2 + [int]$m.hdr
$bmp = New-Object System.Drawing.Bitmap($w, $h)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = 'AntiAlias'
$g.TextRenderingHint = 'ClearTypeGridFit'
$g.Clear([System.Drawing.Color]::FromArgb(24, 26, 30))
$fHdr = New-Object System.Drawing.Font('Segoe UI', 15, [System.Drawing.FontStyle]::Bold)
$fLbl = New-Object System.Drawing.Font('Consolas', 10.5, [System.Drawing.FontStyle]::Regular)
$bHdr = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(236, 232, 224))
$bLbl = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(242, 214, 152))
$bBar = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(220, 16, 18, 22))
$pen  = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(72, 76, 84), 1)
$g.DrawString($m.header, $fHdr, $bHdr, 16, 12)
for ($i = 0; $i -lt $m.cells.Count; $i++) {{
    $c = $m.cells[$i]
    $col = $i % 3
    $row = [math]::Floor($i / 3)
    $x0 = $col * [int]$m.tw
    $y0 = [int]$m.hdr + $row * [int]$m.th
    $im = [System.Drawing.Image]::FromFile($c.path)
    $g.DrawImage($im, $x0, $y0, [int]$m.tw, [int]$m.th)
    $im.Dispose()
    $g.FillRectangle($bBar, $x0, $y0 + [int]$m.th - 28, [int]$m.tw, 28)
    $g.DrawString($c.label, $fLbl, $bLbl, $x0 + 10, $y0 + [int]$m.th - 21)
    $g.DrawRectangle($pen, $x0, $y0, [int]$m.tw - 1, [int]$m.th - 1)
}}
$bmp.Save($m.out, [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $bmp.Dispose()
"""
    subprocess.run(["powershell", "-NoProfile", "-Command", ps_script], check=True)
    print(f"[SHEET] Saved labeled 5-prop contact sheet -> {sheet_out}", flush=True)


# ---------------------------------------------------------------------------
# RSTR / RCGA / RDPR Grounded Placement Generator & Strict Validator
# ---------------------------------------------------------------------------
TILE_GRID = 16
TILE_SIZE = 192.0
ARENA_HALF = 1536.0

SURF_ASPHALT = 0
SURF_OLD_TOWN = 1
SURF_SIDEWALK = 2
SURF_CURB = 3
SURF_PLAZA = 4
SURF_RAIL_BALLAST = 5
SURF_RAIL_TIMBER = 6
SURF_STADIUM = 7

FEAT_CROSSWALK_A = 1 << 0
FEAT_CROSSWALK_B = 1 << 1
FEAT_BUS_ZIGZAG = 1 << 2
FEAT_DASHED_CENTER = 1 << 4
FEAT_OUTER_SKIRT = 1 << 6
FEAT_ROUNDABOUT_MARK = 1 << 7
CARRIAGEWAY_FEAT_MASK = FEAT_CROSSWALK_A | FEAT_CROSSWALK_B | FEAT_BUS_ZIGZAG | FEAT_DASHED_CENTER | FEAT_ROUNDABOUT_MARK
ALLOWED_SURFS = {SURF_OLD_TOWN, SURF_SIDEWALK, SURF_PLAZA}

PROP_RADIUS = {
    "midi_stepped_planter_bench":   1.55,
    "midi_corner_clock_sign":       0.55,
    "midi_tree_grate_and_signpost": 0.95,
    "scex_cliff_terrace_railing":   0.35,
    "scex_plaza_seating_island":    2.15,
}
PROP_SKIRT = {
    "midi_stepped_planter_bench":   0.20,
    "midi_corner_clock_sign":       0.18,
    "midi_tree_grate_and_signpost": 0.16,
    "scex_cliff_terrace_railing":   0.26,
    "scex_plaza_seating_island":    0.28,
}


class RstrIndex:
    def __init__(self, path: Path) -> None:
        self.raw = path.read_bytes()
        assert self.raw[:4] == b"RSTR"
        self.entries = [struct.unpack_from("<IIIIIII", self.raw, 40 + i * 28) for i in range(TILE_GRID * TILE_GRID)]
        self._cache: dict[tuple[int, int], list | None] = {}

    def load_tile(self, tx: int, tz: int):
        key = (tx, tz)
        if key in self._cache:
            return self._cache[key]
        if not (0 <= tx < TILE_GRID and 0 <= tz < TILE_GRID):
            self._cache[key] = None
            return None
        off, clen, ulen, rv, ri, cv, ci = self.entries[tz * TILE_GRID + tx]
        if ri < 3:
            self._cache[key] = None
            return None
        p = zlib.decompress(self.raw[off : off + clen])
        ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", p, 0)
        verts = []
        for i in range(rv):
            qx, qy, qz, nx, ny, qu, qv, surf, feat, ao, hwdm = struct.unpack_from("<hhhbbhhBBBB", p, 24 + i * 16)
            verts.append((ox + qx * sx, oy + qy * sy, oz + qz * sz, surf, feat))
        idxs = struct.unpack_from(f"<{ri}H", p, 24 + rv * 16)
        tris = []
        for i in range(0, ri, 3):
            v0, v1, v2 = verts[idxs[i]], verts[idxs[i + 1]], verts[idxs[i + 2]]
            if (v0[4] & FEAT_OUTER_SKIRT) or v0[3] == SURF_CURB:
                continue
            tris.append((
                min(v0[0], v1[0], v2[0]), max(v0[0], v1[0], v2[0]),
                min(v0[2], v1[2], v2[2]), max(v0[2], v1[2], v2[2]),
                v0, v1, v2,
            ))
        self._cache[key] = tris
        return tris

    def sample(self, x: float, z: float):
        tx = int(math.floor((x + ARENA_HALF) / TILE_SIZE))
        tz = int(math.floor((z + ARENA_HALF) / TILE_SIZE))
        tris = self.load_tile(tx, tz)
        if not tris:
            return None
        best = None
        for minx, maxx, minz, maxz, v0, v1, v2 in tris:
            if x < minx - 0.02 or x > maxx + 0.02 or z < minz - 0.02 or z > maxz + 0.02:
                continue
            v0x, v0z = v1[0] - v0[0], v1[2] - v0[2]
            v1x, v1z = v2[0] - v0[0], v2[2] - v0[2]
            den = v0x * v1z - v0z * v1x
            if abs(den) < 1e-6:
                continue
            dx, dz = x - v0[0], z - v0[2]
            u = (dx * v1z - dz * v1x) / den
            v = (v0x * dz - v0z * dx) / den
            if u >= -0.01 and v >= -0.01 and u + v <= 1.01:
                y = v0[1] + u * (v1[1] - v0[1]) + v * (v2[1] - v0[1])
                if best is None or y > best[0]:
                    best = (y, v0[3], v0[4])
        return best

    def footprint_ok(self, x: float, z: float, radius: float, yaw_deg: float, half_len: float | None = None):
        base = self.sample(x, z)
        if base is None:
            return False, "no_rstr_deck", None, 0.0
        cy, surf, feat = base
        if surf not in ALLOWED_SURFS:
            return False, f"surf_{surf}", base, 0.0
        if feat & CARRIAGEWAY_FEAT_MASK:
            return False, f"marking_{feat}", base, 0.0

        probes: list[tuple[float, float]] = []
        if half_len is not None:
            yr = math.radians(yaw_deg)
            fx, fz = math.cos(yr), -math.sin(yr)
            for s in (-1.0, -0.5, 0.5, 1.0):
                probes.append((x + fx * half_len * s, z + fz * half_len * s))
        else:
            r_chk = max(0.0, radius - 0.15)
            if r_chk >= 0.25:
                for k in range(8):
                    a = k * (math.pi * 0.25)
                    probes.append((x + math.cos(a) * r_chk, z + math.sin(a) * r_chk))

        min_y, max_y = cy, cy
        for px, pz in probes:
            s = self.sample(px, pz)
            if s is None:
                return False, "edge_no_deck", base, 0.0
            if s[1] not in ALLOWED_SURFS:
                return False, f"edge_surf_{s[1]}", base, 0.0
            if s[2] & CARRIAGEWAY_FEAT_MASK:
                return False, f"edge_marking_{s[2]}", base, 0.0
            min_y = min(min_y, s[0])
            max_y = max(max_y, s[0])
        return True, "ok", base, (max_y - min_y)


class RcgaIndex:
    def __init__(self, tiles_dir: Path) -> None:
        self.tiles_dir = tiles_dir
        self._cache: dict[tuple[int, int], list] = {}

    def load_tile(self, tx: int, tz: int):
        key = (tx, tz)
        if key in self._cache:
            return self._cache[key]
        fp = self.tiles_dir / f"city_{tx}_{tz}.rcga"
        if not fp.exists():
            self._cache[key] = []
            return []
        raw = fp.read_bytes()
        _, _, _, _, bcnt, _ = struct.unpack_from("<4sIIIII", raw, 0)
        p = zlib.decompress(raw[24:])
        off = 0
        bldgs = []
        total_slices = 0
        for _ in range(bcnt):
            bid, zcnt, _ = struct.unpack_from("<HBB", p, off)
            ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", p, off + 4)
            fs = struct.unpack_from("<I", p, off + 28)[0]
            bldgs.append((zcnt, (ox, oy, oz), (sx, sy, sz), fs))
            total_slices += zcnt
            off += 36
        slices = [struct.unpack_from("<IIII", p, off + i * 16) for i in range(total_slices)]
        off += total_slices * 16
        tris = []
        for zcnt, (ox, oy, oz), (sx, sy, sz), fs in bldgs:
            for s in range(fs, fs + zcnt):
                rvc, ric, cvc, cic = slices[s]
                verts = [
                    (ox + qx * sx, oy + qy * sy, oz + qz * sz)
                    for qx, qy, qz in (struct.unpack_from("<hhh", p, off + vi * 16) for vi in range(rvc))
                ]
                off += rvc * 16
                if ric >= 3:
                    idxs = struct.unpack_from(f"<{ric}H", p, off)
                    for k in range(0, ric, 3):
                        a, b, c = verts[idxs[k]], verts[idxs[k + 1]], verts[idxs[k + 2]]
                        tris.append((
                            min(a[0], b[0], c[0]), max(a[0], b[0], c[0]),
                            min(a[2], b[2], c[2]), max(a[2], b[2], c[2]),
                            a, b, c,
                        ))
                off += ric * 2 + cvc * 16 + cic * 2
        self._cache[key] = tris
        return tris

    def inside_building(self, x: float, z: float, radius: float) -> bool:
        txs = {
            (int(math.floor((x + ox + ARENA_HALF) / TILE_SIZE)),
             int(math.floor((z + oz + ARENA_HALF) / TILE_SIZE)))
            for ox in (-radius - 1.5, radius + 1.5)
            for oz in (-radius - 1.5, radius + 1.5)
        }
        pts = [(x, z), (x + radius * 0.7, z), (x - radius * 0.7, z), (x, z + radius * 0.7), (x, z - radius * 0.7)]
        for tx, tz in txs:
            for minx, maxx, minz, maxz, a, b, c in self.load_tile(tx, tz):
                if x + radius < minx or x - radius > maxx or z + radius < minz or z - radius > maxz:
                    continue
                v0x, v0z = b[0] - a[0], b[2] - a[2]
                v1x, v1z = c[0] - a[0], c[2] - a[2]
                den = v0x * v1z - v0z * v1x
                if abs(den) <= 1e-4:
                    continue
                for px, pz in pts:
                    dx, dz = px - a[0], pz - a[2]
                    u = (dx * v1z - dz * v1x) / den
                    v = (v0x * dz - v0z * dx) / den
                    if u >= -0.02 and v >= -0.02 and u + v <= 1.02:
                        return True
        return False


def load_rdpr(path: Path) -> list[tuple[int, float, float]]:
    raw = path.read_bytes()
    _, _, _, icnt, cbytes = struct.unpack_from("<4sIIII", raw, 0)
    unp = zlib.decompress(raw[24 : 24 + cbytes])
    return [
        (k, x, z)
        for i in range(icnt)
        for k, _, _, _, x, _, z, _, _ in [struct.unpack_from("<BBBBfffff", unp, i * 24)]
        if k != 0
    ]


def in_owned_zone(x: float, z: float) -> bool:
    # Exclude Place du Midi explicitly
    if -59.0 <= x <= -42.0 and 1.0 <= z <= 25.0:
        return False
    in_midi = (-290.0 <= x <= -100.0) and (50.0 <= z <= 190.0)
    in_scex = (10.0 <= x <= 90.0) and (-115.0 <= z <= -35.0)
    return in_midi or in_scex


def _mk(asset: str, group: str, x: float, z: float, yaw_deg: float, y_offset: float = -0.02, align_to_slope: bool = False):
    return {
        "kit": "props/avenue_du_midi_scex",
        "asset": asset,
        "group": group,
        "x": round(x, 3),
        "z": round(z, 3),
        "yOffset": round(y_offset, 3),
        "yawDeg": round(yaw_deg, 2),
        "scale": 1.0,
        "alignToSlope": align_to_slope,
        "cullDistM": 260.0,
        "shadow": True,
    }


def generate_placements(out_json: Path):
    rstr = RstrIndex(SION_DIR / "streets_sion.rstr")
    rcga = RcgaIndex(TILES_DIR)
    rdpr = load_rdpr(SION_DIR / "props_sion.rdpr")
    existing_curated = []
    if CURATED_JSON.exists():
        data = json.loads(CURATED_JSON.read_text(encoding="utf-8"))
        existing_curated = [(p["x"], p["z"], p["asset"]) for p in data.get("placements", [])]

    candidates: list[dict] = [
        # ---- PLACE DU SCEX (hero fix for barren sweep_04_place_du_scex.png!) ----
        # 3 Valais granite seating islands breaking up the massive open cobble expanse
        _mk("scex_plaza_seating_island", "place_du_scex", 37.5, -56.5, 16.0, -0.03),
        _mk("scex_plaza_seating_island", "place_du_scex", 54.5, -67.5, -18.0, -0.03),
        _mk("scex_plaza_seating_island", "place_du_scex", 48.0, -52.5, 92.0, -0.03),

        # Cliff-base & north terrace modular forged-steel balustrade runs (4m spacing, aligned to slope)
        _mk("scex_cliff_terrace_railing", "place_du_scex", 52.0, -83.5, 8.0, -0.04, align_to_slope=True),
        _mk("scex_cliff_terrace_railing", "place_du_scex", 56.0, -84.1, 8.0, -0.04, align_to_slope=True),
        _mk("scex_cliff_terrace_railing", "place_du_scex", 60.0, -84.6, 8.0, -0.04, align_to_slope=True),
        _mk("scex_cliff_terrace_railing", "place_du_scex", 64.0, -85.2, 8.0, -0.04, align_to_slope=True),
        # East unfinished concrete facade edge balustrade screen
        _mk("scex_cliff_terrace_railing", "place_du_scex", 68.5, -72.0, 90.0, -0.04, align_to_slope=True),
        _mk("scex_cliff_terrace_railing", "place_du_scex", 68.5, -68.0, 90.0, -0.04, align_to_slope=True),
        _mk("scex_cliff_terrace_railing", "place_du_scex", 68.5, -60.0, 90.0, -0.04, align_to_slope=True),

        # Stepped planter benches softening the western & eastern plaza walls
        _mk("midi_stepped_planter_bench", "place_du_scex", 26.5, -66.5, 90.0, -0.03),
        _mk("midi_stepped_planter_bench", "place_du_scex", 26.5, -56.5, 90.0, -0.03),
        _mk("midi_stepped_planter_bench", "place_du_scex", 61.5, -55.0, -90.0, -0.03),
        _mk("midi_stepped_planter_bench", "place_du_scex", 41.5, -74.5, 180.0, -0.03),

        # Tree grate + Swiss signpost pair flanking southern entry to Place du Scex
        _mk("midi_tree_grate_and_signpost", "place_du_scex", 32.0, -47.0, 180.0, -0.02),
        _mk("midi_tree_grate_and_signpost", "place_du_scex", 57.5, -47.5, 0.0, -0.02),

        # ---- AVENUE DU MIDI / MANOR JUNCTION (wx=-254.50, wz=101.54) ----
        # Stepped corner planter benches flanking broad verified SIDEWALK aprons
        _mk("midi_stepped_planter_bench", "manor_junction", -262.0, 112.0, 180.0, -0.02),
        _mk("midi_stepped_planter_bench", "manor_junction", -268.0, 84.0, 90.0, -0.02),
        _mk("midi_stepped_planter_bench", "manor_junction", -244.0, 90.0, -90.0, -0.02),
        _mk("midi_stepped_planter_bench", "manor_junction", -230.0, 100.0, -90.0, -0.02),
        _mk("midi_stepped_planter_bench", "manor_junction", -276.0, 68.0, 90.0, -0.02),

        # Cantilevered corner digital clock + blade sign pylons at the Manor junction approaches
        _mk("midi_corner_clock_sign", "manor_junction", -260.0, 107.8, -35.0, -0.02),
        _mk("midi_corner_clock_sign", "manor_junction", -240.0, 104.0, 145.0, -0.02),
        _mk("midi_corner_clock_sign", "manor_junction", -266.0, 96.0, 15.0, -0.02),

        # Flush cast-iron tree grates + Swiss one-way / no-parking signposts at crosswalk corners
        _mk("midi_tree_grate_and_signpost", "manor_junction", -246.0, 106.0, 180.0, -0.02),
        _mk("midi_tree_grate_and_signpost", "manor_junction", -268.0, 92.0, -90.0, -0.02),
        _mk("midi_tree_grate_and_signpost", "manor_junction", -222.0, 98.0, 90.0, -0.02),
        _mk("midi_tree_grate_and_signpost", "manor_junction", -272.0, 116.0, 0.0, -0.02),

        # ---- ESPACE DES REMPARTS (sweep_05_espace_des_remparts.png wide paved corridor) ----
        # Seating islands on the widest verified SIDEWALK plaza pockets
        _mk("scex_plaza_seating_island", "espace_des_remparts", -183.0, 113.0, 4.0, -0.03),
        _mk("scex_plaza_seating_island", "espace_des_remparts", -193.0, 183.0, 12.0, -0.03),
        _mk("scex_plaza_seating_island", "espace_des_remparts", -191.0, 87.0, 88.0, -0.03),

        # Stepped planter benches along broad Remparts sidewalks
        _mk("midi_stepped_planter_bench", "espace_des_remparts", -175.0, 127.0, 0.0, -0.02),
        _mk("midi_stepped_planter_bench", "espace_des_remparts", -199.0, 135.0, 90.0, -0.02),
        _mk("midi_stepped_planter_bench", "espace_des_remparts", -195.0, 147.0, 90.0, -0.02),
        _mk("midi_stepped_planter_bench", "espace_des_remparts", -195.0, 65.0, 0.0, -0.02),

        # Architectural corner clock/blade sign pylons framing Espace des Remparts
        _mk("midi_corner_clock_sign", "espace_des_remparts", -197.0, 117.0, 20.0, -0.02),
        _mk("midi_corner_clock_sign", "espace_des_remparts", -195.0, 71.0, -15.0, -0.02),

        # Tree grates + Swiss signposts along Remparts / east Midi intersections
        _mk("midi_tree_grate_and_signpost", "espace_des_remparts", -201.0, 113.0, 90.0, -0.02),
        _mk("midi_tree_grate_and_signpost", "espace_des_remparts", -203.0, 127.0, 90.0, -0.02),
        _mk("midi_tree_grate_and_signpost", "espace_des_remparts", -205.0, 161.0, 90.0, -0.02),
        _mk("midi_tree_grate_and_signpost", "espace_des_remparts", -189.0, 65.0, 0.0, -0.02),
    ]

    accepted: list[dict] = []
    rejected: list[tuple[str, float, float, str]] = []
    max_dz_seen = 0.0

    for item in candidates:
        asset = item["asset"]
        x, z, yaw = item["x"], item["z"], item["yawDeg"]
        if not in_owned_zone(x, z):
            rejected.append((asset, x, z, "outside_owned_zone"))
            continue
        rad = PROP_RADIUS[asset]
        half_len = 1.95 if asset == "scex_cliff_terrace_railing" else None
        ok, reason, sample, dz = rstr.footprint_ok(x, z, rad, yaw, half_len=half_len)
        if not ok:
            rejected.append((asset, x, z, reason))
            continue
        if dz > PROP_SKIRT[asset] + 0.08:
            rejected.append((asset, x, z, f"steep_dz_{dz:.2f}"))
            continue
        if rcga.inside_building(x, z, rad * 0.85 if half_len is None else 0.35):
            rejected.append((asset, x, z, "inside_building"))
            continue
        # Check clearance against existing rdpr props
        rdpr_hit = next((k for k, rx, rz in rdpr if math.hypot(x - rx, z - rz) < rad + 0.6), None)
        if rdpr_hit is not None:
            rejected.append((asset, x, z, f"rdpr_overlap_k{rdpr_hit}"))
            continue
        # Check clearance against existing curated placements
        cur_hit = next((ca for cx, cz, ca in existing_curated if math.hypot(x - cx, z - cz) < rad + 0.8), None)
        if cur_hit is not None:
            rejected.append((asset, x, z, f"curated_overlap_{cur_hit}"))
            continue
        # Check pairwise clearance among accepted (allow modular railing end-to-end runs)
        pair_hit = None
        for other in accepted:
            d = math.hypot(x - other["x"], z - other["z"])
            if asset == "scex_cliff_terrace_railing" and other["asset"] == "scex_cliff_terrace_railing":
                if d < 3.6:
                    pair_hit = other["asset"]
                    break
            else:
                if d < rad + PROP_RADIUS[other["asset"]] + 0.35:
                    pair_hit = other["asset"]
                    break
        if pair_hit is not None:
            rejected.append((asset, x, z, f"pairwise_overlap_{pair_hit}"))
            continue

        item["groundY"] = round(sample[0], 3)
        item["surfaceClass"] = sample[1]
        item["deckDeltaY"] = round(dz, 3)
        max_dz_seen = max(max_dz_seen, dz)
        accepted.append(item)

    payload = {
        "version": 1,
        "zone": "avenue_du_midi_scex",
        "notes": "Deterministic grounded Zone 3 placements across Place du Scex, Manor Junction, and Espace des Remparts.",
        "count": len(accepted),
        "placements": accepted,
    }
    out_json.parent.mkdir(parents=True, exist_ok=True)
    out_json.write_text(json.dumps(payload, indent=2), encoding="utf-8")

    by_group = Counter(p["group"] for p in accepted)
    by_asset = Counter(p["asset"] for p in accepted)
    print(f"[PLACEMENTS] Accepted {len(accepted)} / {len(candidates)} (rejected {len(rejected)}, max_dz={max_dz_seen:.3f}m)", flush=True)
    print(f"  Groups: {dict(by_group)}", flush=True)
    print(f"  Assets: {dict(by_asset)}", flush=True)
    for r in rejected:
        print(f"  [REJECT] {r[0]} at ({r[1]}, {r[2]}): {r[3]}", flush=True)
    return accepted, rejected


def parse_args() -> argparse.Namespace:
    argv = sys.argv[sys.argv.index("--") + 1 :] if "--" in sys.argv else []
    ap = argparse.ArgumentParser(description="Build Sion Zone 3 props & placements")
    ap.add_argument("--out-dir", default="assets/kits/sion/props/avenue_du_midi_scex")
    ap.add_argument("--sheet-out", default="")
    ap.add_argument("--skip-build", action="store_true")
    ap.add_argument("--skip-placements", action="store_true")
    return ap.parse_args(argv)


def main():
    args = parse_args()
    out_dir = Path(args.out_dir).resolve()
    stats = []

    if not args.skip_build:
        for fn in BUILDERS:
            clear_scene()
            mats = ensure_materials()
            obj, vrep = fn(mats)
            out_path = out_dir / f"{obj.name}.glb"
            info = export_prop(obj, vrep, out_path)
            stats.append(info)
            lo, hi = info["budget"]
            print(
                f"[BUILD] {info['name']}: {info['triangles']} tris (budget {lo}-{hi} {info['budgetStatus']}), "
                f"vol={info['signedVolumeM3']}m3, dsFalse={info['doubleSidedAllFalse']}, "
                f"extent={info['gltfExtent']}, bytes={info['bytes']}",
                flush=True,
            )
        total_tris = sum(s["triangles"] for s in stats)
        total_bytes = sum(s["bytes"] for s in stats)
        assert total_bytes <= int(2.5 * 1024 * 1024), f"Total GLB size {total_bytes} exceeds 2.5 MiB!"
        print(f"[GLB TOTAL] {len(stats)} watertight GLBs, {total_tris} tris, {total_bytes} bytes ({total_bytes/1024:.1f} KiB)", flush=True)

    if args.sheet_out and stats:
        render_contact_sheet(stats, Path(args.sheet_out).resolve())

    if not args.skip_placements:
        generate_placements(out_dir / "placements.json")


if __name__ == "__main__":
    main()
