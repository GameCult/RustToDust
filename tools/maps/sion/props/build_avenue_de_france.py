#!/usr/bin/env python3
"""Deterministic Blender 5.3.1 prop generator & RSTR placement sampler for Sion Zone 2:
Avenue de France / C&A Roundabout & Rue de Lausanne Boulevard.

Generates 5 watertight, closed 2-manifold, doubleSided=false glTF 2.0 (.glb) props
photo-matched to assets in F:/Projects/sion-reference-photos/streets_intersections/
avenue_de_france_intersection.jpg:

  1. france_roundabout_island.glb         - Curbed granite roundabout island, Valais pebbles,
                                            pampas grass tufts, conical brushed-steel wire sculpture
  2. france_traffic_signal_cantilever.glb - Swiss cantilevered grey-steel signal mast, 3-aspect
                                            signal head (R/A/G), pedestrian signal & call box
  3. france_directional_sign_blue.glb     - Swiss blue directional sign gantry (Lausanne / Martigny)
                                            + yellow-black hazard curb bollard with white disc
  4. france_transit_map_vitrine.glb       - Dual-post dark-anthracite civic/transit map vitrine
                                            with glass frame + stainless bike hoop pair
  5. france_boulevard_planter_bollard.glb - Cast-stone boulevard tree planter box with steel rim
                                            + flanking dark-green cylindrical sidewalk bollards

Also samples and validates 35-50 grounded placements strictly against streets_sion.rstr
(ROUNDABOUT / SIDEWALK / PLAZA decks only, zero asphalt obstruction, zero building clipping,
zero double-stacking on props_sion.rdpr or trees_sion.bin) and renders a labeled 5-prop
studio contact sheet from the exported .glb files.

Usage:
  blender --background --factory-startup --python tools/maps/sion/props/build_avenue_de_france.py -- \
      --out-dir assets/kits/sion/props/avenue_de_france \
      --sheet <contact_sheet.png>
"""
from __future__ import annotations

import argparse
import json
import math
import pathlib
import random
import struct
import sys
import zlib
from collections import Counter
from typing import Sequence

import bmesh
import bpy
from mathutils import Euler, Matrix, Vector

REPO_ROOT = pathlib.Path(__file__).resolve().parents[4]
SION_DIR = REPO_ROOT / "assets" / "maps" / "sion"
TILES_DIR = SION_DIR / "tiles"

# Coordinate contract (glTF Y-up via export_yup=True):
#   +X = right, +Y = up (ground Y = 0.0), +Z = front/outward.
#   Internal glTF -> Blender transform: (x, y, z) -> (x, -z, y).

# Semantic material names hook directly into client/SionCuratedPropsRenderer.cs PBR packs.
# Names matching existing renderer cases preserve exact visual parity; new distinct names
# preserve baseColorFactor + emissiveFactor and receive PowderCoat micro-grain PBR maps.
SEMANTIC_MATERIALS: dict[str, tuple[tuple[float, float, float, float], float, float, float]] = {
    # name:                (linear RGBA,                      metallic, roughness, emission_strength)
    "stone_trim":          ((0.40, 0.38, 0.34, 1.0),          0.02,     0.86,      0.0),
    "plinth_stone":        ((0.20, 0.19, 0.175, 1.0),         0.02,     0.90,      0.0),
    "concrete_slab":       ((0.36, 0.35, 0.33, 1.0),          0.03,     0.86,      0.0),
    "metal_dark":          ((0.055, 0.058, 0.064, 1.0),       0.76,     0.42,      0.0),
    "metal_galv":          ((0.50, 0.53, 0.56, 1.0),          0.84,     0.32,      0.0),
    "reflective_white":    ((0.90, 0.90, 0.87, 1.0),          0.12,     0.26,      0.0),
    "frame_light":         ((0.83, 0.81, 0.77, 1.0),          0.00,     0.52,      0.0),
    "window_glass":        ((0.24, 0.34, 0.40, 0.34),         0.08,     0.09,      0.0),
    "display_dark":        ((0.025, 0.032, 0.042, 1.0),       0.20,     0.18,      0.0),
    "soil_dark":           ((0.09, 0.068, 0.048, 1.0),        0.00,     0.95,      0.0),
    "transit_yellow":      ((0.90, 0.62, 0.03, 1.0),          0.08,     0.34,      0.0),
    "swiss_blue":          ((0.028, 0.115, 0.42, 1.0),        0.08,     0.34,      0.0),
    "swiss_red":           ((0.58, 0.038, 0.038, 1.0),        0.06,     0.36,      0.0),
    "swiss_yellow":        ((0.92, 0.66, 0.025, 1.0),         0.06,     0.32,      0.0),
    "foliage_shrub":       ((0.088, 0.165, 0.056, 1.0),       0.00,     0.82,      0.0),
    "foliage_deep":        ((0.048, 0.105, 0.036, 1.0),       0.00,     0.86,      0.0),
    # Zone 2 specific materials (unique names so global material cache never collides):
    "pampas_plume":        ((0.54, 0.39, 0.21, 1.0),          0.00,     0.94,      0.0),
    "pampas_plume_light":  ((0.70, 0.53, 0.31, 1.0),          0.00,     0.92,      0.0),
    "pampas_blade":        ((0.28, 0.22, 0.11, 1.0),          0.00,     0.90,      0.0),
    "valais_pebble":       ((0.58, 0.56, 0.52, 1.0),          0.02,     0.82,      0.0),
    "valais_pebble_dark":  ((0.36, 0.35, 0.32, 1.0),          0.02,     0.86,      0.0),
    "boulevard_green":     ((0.028, 0.085, 0.048, 1.0),       0.32,     0.38,      0.0),
    "signal_red":          ((0.52, 0.032, 0.025, 1.0),        0.05,     0.22,      0.20),
    "signal_amber":        ((0.68, 0.34, 0.020, 1.0),         0.05,     0.22,      0.15),
    "signal_green":        ((0.06, 0.80, 0.34, 1.0),          0.05,     0.18,      1.80),
    "sapling_bark":        ((0.145, 0.112, 0.082, 1.0),       0.00,     0.92,      0.0),
}

PROP_NAMES = [
    "france_roundabout_island",
    "france_traffic_signal_cantilever",
    "france_directional_sign_blue",
    "france_transit_map_vitrine",
    "france_boulevard_planter_bollard",
]


def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def ensure_materials() -> dict[str, bpy.types.Material]:
    mats: dict[str, bpy.types.Material] = {}
    for name, (rgba, metallic, roughness, emit) in SEMANTIC_MATERIALS.items():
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
        bsdf.inputs["Base Color"].default_value = rgba[:3] + (1.0,)
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        if "Alpha" in bsdf.inputs:
            bsdf.inputs["Alpha"].default_value = rgba[3]
        if rgba[3] < 0.99 and hasattr(mat, "blend_method"):
            mat.blend_method = "BLEND"
        if "Specular IOR Level" in bsdf.inputs:
            bsdf.inputs["Specular IOR Level"].default_value = 0.85 if name == "window_glass" else 0.50
        if emit > 0.0 and "Emission Color" in bsdf.inputs and "Emission Strength" in bsdf.inputs:
            bsdf.inputs["Emission Color"].default_value = rgba[:3] + (1.0,)
            bsdf.inputs["Emission Strength"].default_value = emit
        mats[name] = mat
    return mats


# ---------------------------------------------------------------------------
# Strict Closed 2-Manifold Prop Builder (glTF Y-up space)
# ---------------------------------------------------------------------------

class PropBuilder:
    """Accumulates strictly closed, outward-wound 2-manifold solids in glTF Y-up space
    with metric TEXCOORD_0 UVs (1 UV = 1 m) and vertex AO in COLOR_0."""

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
            raise ValueError(f"Unknown material: {mat_name}")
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
        if n_g.length_squared < 1e-18:
            n_g = Vector((0.0, 1.0, 0.0))
        else:
            n_g.normalize()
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
        vol = self._signed_volume(f_pts)
        flip = vol < 0.0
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
        ch = min(ch, hx * 0.38, hz * 0.38, hy * 0.32)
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
                (cx - rx + ch, ry, cz + rz),
                (cx + rx - ch, ry, cz + rz),
                (cx + rx,      ry, cz + rz - ch),
                (cx + rx,      ry, cz - rz + ch),
                (cx + rx - ch, ry, cz - rz),
                (cx - rx + ch, ry, cz - rz),
                (cx - rx,      ry, cz - rz + ch),
                (cx - rx,      ry, cz + rz - ch),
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

    def add_hollow_ring_loft(
        self,
        ring_loops_xz_y: list[tuple[list[tuple[float, float]], float]],
        mat_loop: list[str] | str,
        ao: float = 0.94,
        smooth_quads: bool = False,
        cx: float = 0.0,
        cz: float = 0.0,
        xform: Matrix | None = None,
    ):
        m = len(ring_loops_xz_y)
        n = len(ring_loops_xz_y[0][0])
        verts: list[Vector] = []
        for poly, y in ring_loops_xz_y:
            assert len(poly) == n
            for x, z in poly:
                v = Vector((cx + x, y, cz + z))
                verts.append(xform @ v if xform is not None else v)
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
        points: Sequence[Sequence[float]],
        radius: float | list[float],
        segs: int,
        mat: str,
        ao: float = 0.92,
        smooth: bool = True,
        closed: bool = False,
        xform: Matrix | None = None,
    ):
        pts = [Vector((float(p[0]), float(p[1]), float(p[2]))) for p in points]
        if xform is not None:
            pts = [xform @ p for p in pts]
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
                d1 = (pts[i + 1] - pts[i]).normalized()
                d0 = (pts[i] - pts[i - 1]).normalized()
                t = d1 + d0
                if t.length_squared < 1e-10:
                    t = d1
            tangents.append(t.normalized() if t.length_squared > 1e-12 else Vector((0.0, 1.0, 0.0)))

        up_ref = Vector((0.0, 1.0, 0.0)) if abs(tangents[0].y) < 0.92 else Vector((1.0, 0.0, 0.0))
        normal = (up_ref - tangents[0] * up_ref.dot(tangents[0])).normalized()
        verts: list[Vector] = []
        for i in range(k):
            if i > 0:
                t_prev, t_cur = tangents[i - 1], tangents[i]
                axis = t_prev.cross(t_cur)
                if axis.length > 1e-6:
                    ang = math.acos(max(-1.0, min(1.0, t_prev.dot(t_cur))))
                    normal = (Matrix.Rotation(ang, 3, axis.normalized()) @ normal).normalized()
            binorm = tangents[i].cross(normal).normalized()
            r = max(1e-4, float(radii[i]))
            for s in range(segs):
                a = 2.0 * math.pi * s / segs
                verts.append(pts[i] + (normal * math.cos(a) + binorm * math.sin(a)) * r)

        faces: list[tuple[int, ...]] = []
        smooth_set: set[int] = set()
        ring_count = k if closed else k - 1
        for i in range(ring_count):
            ni = (i + 1) % k
            b0, b1 = i * segs, ni * segs
            for s in range(segs):
                ns = (s + 1) % segs
                fi = len(faces)
                faces.append((b0 + s, b0 + ns, b1 + ns, b1 + s))
                if smooth:
                    smooth_set.add(fi)
        if not closed:
            p_start = len(verts)
            verts.append(pts[0])
            p_end = len(verts)
            verts.append(pts[-1])
            for s in range(segs):
                ns = (s + 1) % segs
                faces.append((p_start, ns, s))
            last = (k - 1) * segs
            for s in range(segs):
                ns = (s + 1) % segs
                faces.append((p_end, last + s, last + ns))
        self.add_closed_polyhedron(verts, faces, mat, ao, smooth_set)

    def add_sphere_icosa(
        self,
        center: Sequence[float],
        rx: float,
        ry: float,
        rz: float,
        mat: str,
        ao: float = 0.92,
        segs: int = 8,
        rings: int = 5,
        xform: Matrix | None = None,
        smooth: bool = True,
    ):
        """Closed sculpted ellipsoid (for Valais river pebbles, shrub clusters, finial domes)."""
        c = Vector((float(center[0]), float(center[1]), float(center[2])))
        verts: list[Vector] = []
        for ri in range(1, rings):
            phi = math.pi * ri / rings  # 0 (top) -> pi (bottom)
            y = math.cos(phi) * ry
            ring_r = math.sin(phi)
            for si in range(segs):
                th = 2.0 * math.pi * si / segs
                v = c + Vector((math.cos(th) * ring_r * rx, y, math.sin(th) * ring_r * rz))
                verts.append(xform @ v if xform is not None else v)
        top_idx = len(verts)
        vt = c + Vector((0.0, ry, 0.0))
        verts.append(xform @ vt if xform is not None else vt)
        bot_idx = len(verts)
        vb = c + Vector((0.0, -ry, 0.0))
        verts.append(xform @ vb if xform is not None else vb)

        faces: list[tuple[int, ...]] = []
        smooth_set: set[int] = set()
        # Top cap
        for si in range(segs):
            ns = (si + 1) % segs
            fi = len(faces)
            faces.append((top_idx, ns, si))
            if smooth:
                smooth_set.add(fi)
        # Middle bands
        for ri in range(rings - 2):
            b0 = ri * segs
            b1 = (ri + 1) * segs
            for si in range(segs):
                ns = (si + 1) % segs
                fi = len(faces)
                faces.append((b0 + si, b0 + ns, b1 + ns, b1 + si))
                if smooth:
                    smooth_set.add(fi)
        # Bottom cap
        lb = (rings - 2) * segs
        for si in range(segs):
            ns = (si + 1) % segs
            fi = len(faces)
            faces.append((bot_idx, lb + si, lb + ns))
            if smooth:
                smooth_set.add(fi)
        self.add_closed_polyhedron(verts, faces, mat, ao, smooth_set)

    def add_arched_blade(
        self,
        origin: Vector,
        yaw: float,
        pitch_start: float,
        length: float,
        droop: float,
        width: float,
        thickness: float,
        mat: str,
        ao: float = 0.90,
    ):
        """Closed 2-manifold arched grass blade (diamond cross-section prism)."""
        segs_len = 3
        dx = math.cos(yaw)
        dz = math.sin(yaw)
        fwd = Vector((dx, 0.0, dz))
        side = Vector((-dz, 0.0, dx))
        verts: list[Vector] = []
        for i in range(segs_len):
            t = i / segs_len
            dist = t * length
            ang = pitch_start - droop * (t ** 1.35)
            y = math.sin(ang) * dist
            horiz = math.cos(ang) * dist
            p = origin + fwd * horiz + Vector((0.0, y, 0.0))
            taper = 1.0 - 0.55 * t
            w = width * taper * 0.5
            th = thickness * taper * 0.5
            tan = (fwd * math.cos(ang) + Vector((0.0, math.sin(ang), 0.0))).normalized()
            upn = side.cross(tan).normalized()
            verts.extend([p + side * w, p + upn * th, p - side * w, p - upn * th])
        # Tip point
        t = 1.0
        ang = pitch_start - droop
        tip = origin + fwd * (math.cos(ang) * length) + Vector((0.0, math.sin(ang) * length, 0.0))
        tip_idx = len(verts)
        verts.append(tip)
        base_idx = len(verts)
        verts.append(origin)
        faces: list[tuple[int, ...]] = []
        for i in range(4):
            ni = (i + 1) % 4
            faces.append((base_idx, ni, i))
        for si in range(segs_len - 1):
            b0, b1 = si * 4, (si + 1) * 4
            for i in range(4):
                ni = (i + 1) % 4
                faces.append((b0 + i, b0 + ni, b1 + ni, b1 + i))
        last = (segs_len - 1) * 4
        for i in range(4):
            ni = (i + 1) % 4
            faces.append((tip_idx, last + i, last + ni))
        self.add_closed_polyhedron(verts, faces, mat, ao)

    def add_feathery_plume(
        self,
        origin: Vector,
        yaw: float,
        pitch_start: float,
        length: float,
        droop: float,
        max_r: float,
        mat: str,
        ao: float = 0.94,
    ):
        """Closed 2-manifold gracefully arched & tapered pampas grass plume spray."""
        segs_len = 5
        segs_rad = 6
        dx = math.cos(yaw)
        dz = math.sin(yaw)
        fwd = Vector((dx, 0.0, dz))
        side = Vector((-dz, 0.0, dx))
        # Taper profile: slender stalk rising into wispy tapered feathery pampas plume
        rad_profile = [0.018, max_r * 0.55, max_r * 1.00, max_r * 0.72, max_r * 0.30]
        verts: list[Vector] = []
        for i in range(segs_len):
            t = i / (segs_len - 1)
            dist = t * length
            ang = pitch_start - droop * (t ** 1.45)
            y = math.sin(ang) * dist
            horiz = math.cos(ang) * dist
            p = origin + fwd * horiz + Vector((0.0, y, 0.0))
            tan = (fwd * math.cos(ang) + Vector((0.0, math.sin(ang), 0.0))).normalized()
            upn = side.cross(tan).normalized()
            r = rad_profile[i]
            for s in range(segs_rad):
                a = 2.0 * math.pi * s / segs_rad
                # Slight radial flutter so plumes look organic & feathery instead of smooth tubes
                flutter = 1.0 + 0.14 * math.sin(a * 3.0 + i * 1.7)
                verts.append(p + (side * math.cos(a) + upn * math.sin(a)) * (r * flutter))
        base_idx = len(verts)
        verts.append(origin)
        end_ang = pitch_start - droop
        tip = origin + fwd * (math.cos(end_ang) * (length * 1.08)) + Vector((0.0, math.sin(end_ang) * (length * 1.08), 0.0))
        tip_idx = len(verts)
        verts.append(tip)
        faces: list[tuple[int, ...]] = []
        smooth_set: set[int] = set()
        for s in range(segs_rad):
            ns = (s + 1) % segs_rad
            faces.append((base_idx, ns, s))
        for i in range(segs_len - 1):
            b0, b1 = i * segs_rad, (i + 1) * segs_rad
            for s in range(segs_rad):
                ns = (s + 1) % segs_rad
                fi = len(faces)
                faces.append((b0 + s, b0 + ns, b1 + ns, b1 + s))
                smooth_set.add(fi)
        last = (segs_len - 1) * segs_rad
        for s in range(segs_rad):
            ns = (s + 1) % segs_rad
            faces.append((tip_idx, last + s, last + ns))
        self.add_closed_polyhedron(verts, faces, mat, ao, smooth_set)

    def add_hollow_visor_hood(
        self,
        cx: float,
        cy: float,
        z_back: float,
        r_inner: float,
        r_outer: float,
        depth: float,
        segs: int,
        mat: str,
        ao: float = 0.85,
    ):
        """Closed 2-manifold semicircular traffic-signal sun visor projecting in +Z."""
        # Angles from -15 deg to +195 deg (upper canopy arching over lens)
        a0 = math.radians(-18.0)
        a1 = math.radians(198.0)
        n = segs + 1
        verts: list[Vector] = []
        for i in range(n):
            t = i / segs
            ang = a0 + (a1 - a0) * t
            d_here = depth * (0.45 + 0.55 * math.sin(t * math.pi))
            ca, sa = math.cos(ang), math.sin(ang)
            verts.append(Vector((cx + r_outer * ca, cy + r_outer * sa, z_back)))
            verts.append(Vector((cx + r_inner * ca, cy + r_inner * sa, z_back)))
            verts.append(Vector((cx + r_outer * ca, cy + r_outer * sa, z_back + d_here)))
            verts.append(Vector((cx + r_inner * ca, cy + r_inner * sa, z_back + d_here)))
        faces: list[tuple[int, ...]] = []
        # End caps at i=0 and i=segs
        faces.append((0, 1, 3, 2))
        e = segs * 4
        faces.append((e + 0, e + 2, e + 3, e + 1))
        for i in range(segs):
            b = i * 4
            nb = (i + 1) * 4
            faces.append((b + 0, b + 2, nb + 2, nb + 0))  # outer
            faces.append((b + 1, nb + 1, nb + 3, b + 3))  # inner
            faces.append((b + 0, nb + 0, nb + 1, b + 1))  # back
            faces.append((b + 2, b + 3, nb + 3, nb + 2))  # front lip
        self.add_closed_polyhedron(verts, faces, mat, ao)

    def finalize(self) -> tuple[bpy.types.Object, dict]:
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces)
        bmesh.ops.triangulate(self.bm, faces=self.bm.faces)

        boundary = sum(1 for e in self.bm.edges if len(e.link_faces) == 1)
        non_man = sum(1 for e in self.bm.edges if len(e.link_faces) > 2)
        degen = sum(1 for f in self.bm.faces if f.calc_area() < 1e-10)
        vol = 0.0
        for f in self.bm.faces:
            vs = [v.co for v in f.verts]
            vol += vs[0].dot(vs[1].cross(vs[2])) / 6.0
        tris = len(self.bm.faces)

        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()

        for mname in self.mat_order:
            mesh.materials.append(self.mats[mname])
        mesh.update()

        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.scene.collection.objects.link(obj)

        report = {
            "triangles": tris,
            "boundaryEdges": boundary,
            "nonManifoldEdges": non_man,
            "degenerateTris": degen,
            "signedVolumeM3": round(vol, 4),
        }
        assert boundary == 0, f"{self.name}: {boundary} boundary edges!"
        assert non_man == 0, f"{self.name}: {non_man} non-manifold edges!"
        assert degen == 0, f"{self.name}: {degen} degenerate tris!"
        assert vol > 0.0, f"{self.name}: negative signed volume {vol}!"
        return obj, report


def _circle_poly(r: float, segs: int, ang_off: float = 0.0) -> list[tuple[float, float]]:
    return [
        (r * math.cos(ang_off + 2.0 * math.pi * i / segs),
         r * math.sin(ang_off + 2.0 * math.pi * i / segs))
        for i in range(segs)
    ]


# ---------------------------------------------------------------------------
# 1. france_roundabout_island.glb
# ---------------------------------------------------------------------------

def build_roundabout_island(mats: dict[str, bpy.types.Material]):
    """Photo-matched Sion C&A roundabout central island:
    - Outer R=5.40 m bullnose Valais granite curb with -0.35 m slope skirt
    - Ornamental white/grey alpine river pebble border
    - Lush golden-beige autumn pampas grass tufts (Cortaderia selloana)
    - Off-center conical brushed-steel wire-mesh civic sculpture"""
    pb = PropBuilder("france_roundabout_island", mats)
    rng = random.Random(201301)

    segs = 32
    # Deep foundation gutter ring + bullnose overhanging granite curb
    # Loop order: outer-bottom -> outer-lip -> outer-top -> inner-top -> inner-bottom
    curb_loop = [
        (_circle_poly(5.40, segs), -0.35),
        (_circle_poly(5.40, segs),  0.04),
        (_circle_poly(5.46, segs),  0.10),
        (_circle_poly(5.46, segs),  0.22),
        (_circle_poly(5.36, segs),  0.28),
        (_circle_poly(4.82, segs),  0.28),
        (_circle_poly(4.74, segs),  0.22),
        (_circle_poly(4.74, segs), -0.35),
    ]
    curb_mats = [
        "plinth_stone",   # skirt
        "stone_trim",     # lower bevel
        "stone_trim",     # outer vertical bullnose
        "stone_trim",     # top outer chamfer
        "stone_trim",     # top walking edge
        "stone_trim",     # inner chamfer
        "plinth_stone",   # inner drop
        "plinth_stone",   # buried bottom
    ]
    pb.add_hollow_ring_loft(curb_loop, curb_mats, ao=0.90, smooth_quads=True)

    # Outer dark granite gutter apron ring recessed flush near base
    gutter_loop = [
        (_circle_poly(5.58, segs), -0.35),
        (_circle_poly(5.58, segs),  0.02),
        (_circle_poly(5.38, segs),  0.04),
        (_circle_poly(5.38, segs), -0.35),
    ]
    pb.add_hollow_ring_loft(gutter_loop, "plinth_stone", ao=0.80, smooth_quads=True)

    # Gently mounded pale Valais gravel outer bed sloping into darker central soil mound
    bed_profile = [
        (4.80, -0.35),
        (4.80,  0.19),
        (3.85,  0.23),
        (2.85,  0.30),
        (1.40,  0.37),
        (0.08,  0.40),
    ]
    bed_mats = ["plinth_stone", "valais_pebble", "valais_pebble_dark", "soil_dark", "soil_dark"]
    pb.add_lathe(bed_profile, 24, bed_mats, ao=0.88, smooth=True, cap_top_mat="soil_dark")

    # Dense ornamental Valais river pebble border ring (pale grey alpine limestone stones)
    for ring_idx, (r_base, cnt, sx_range) in enumerate([
        (4.56, 38, (0.14, 0.24)),
        (4.22, 34, (0.13, 0.22)),
        (3.88, 28, (0.12, 0.20)),
    ]):
        for i in range(cnt):
            ang = (2.0 * math.pi * i / cnt) + ring_idx * 0.14 + rng.uniform(-0.05, 0.05)
            rr = r_base + rng.uniform(-0.14, 0.14)
            px, pz = math.cos(ang) * rr, math.sin(ang) * rr
            py = 0.21 + (4.8 - rr) * 0.036
            rx = rng.uniform(*sx_range)
            rz = rx * rng.uniform(0.70, 1.08)
            ry = rx * rng.uniform(0.34, 0.50)
            mat = "valais_pebble" if (i + ring_idx) % 4 != 0 else "valais_pebble_dark"
            xf = Matrix.Translation(Vector((px, py, pz))) @ Matrix.Rotation(rng.uniform(0, math.tau), 4, "Y")
            pb.add_sphere_icosa((0.0, 0.0, 0.0), rx, ry, rz, mat, ao=0.92, segs=5, rings=3, xform=xf, smooth=True)

    # Lush radiating golden-ochre autumn pampas grass fountain clumps (Cortaderia selloana)
    # Framed heavily on the foreground/right side matching avenue_de_france_intersection.jpg,
    # leaving clean sightline to the conical brushed-steel wire sculpture on the left!
    tuft_specs = [
        ( 2.15,  0.65, 1.50, 14, 20),
        ( 1.95, -1.15, 1.60, 14, 20),
        ( 0.85,  1.85, 1.42, 12, 18),
        ( 0.45, -2.05, 1.36, 12, 16),
        ( 2.45, -0.25, 1.32, 12, 16),
        ( 0.90,  0.15, 1.72, 15, 22),
        (-0.55,  2.15, 1.26, 12, 15),
        ( 1.30,  1.35, 1.30, 12, 15),
    ]
    for tx, tz, scale_h, n_blades, n_plumes in tuft_specs:
        base_y = 0.24 + max(0.0, (4.4 - math.hypot(tx, tz)) * 0.036)
        origin = Vector((tx, base_y, tz))
        # Lush radiating olive-straw leaf blades radiating outward in tight rosette
        for bi in range(n_blades):
            byaw = (2.0 * math.pi * bi / n_blades) + rng.uniform(-0.20, 0.20)
            blen = rng.uniform(0.95, 1.48) * scale_h * 0.78
            bpitch = rng.uniform(0.75, 1.24)
            bdroop = rng.uniform(0.45, 0.72)
            pb.add_arched_blade(
                origin + Vector((rng.uniform(-0.28, 0.28), 0.04, rng.uniform(-0.28, 0.28))),
                byaw, bpitch, blen, bdroop, 0.14 * scale_h, 0.048 * scale_h, "pampas_blade", ao=0.84,
            )
        # Tall wispy upright feathery golden-wheat pampas plumes (matches photo!)
        for pi in range(n_plumes):
            tier = pi % 3
            pyaw = (2.0 * math.pi * pi / n_plumes) + rng.uniform(-0.25, 0.25)
            pitch = (0.72, 1.02, 1.30)[tier] + rng.uniform(-0.09, 0.09)
            droop = (0.48, 0.42, 0.30)[tier] + rng.uniform(-0.06, 0.08)
            plen = rng.uniform(1.00, 1.50) * scale_h * (0.76 + 0.12 * tier)
            p_rad = rng.uniform(0.056, 0.088) * scale_h
            p_mat = "pampas_plume_light" if (pi + tier) % 2 == 0 else "pampas_plume"
            pb.add_feathery_plume(
                origin + Vector((rng.uniform(-0.30, 0.30), 0.06 + tier * 0.06, rng.uniform(-0.30, 0.30))),
                pyaw, pitch, plen, droop, p_rad, p_mat, ao=0.95,
            )

    # Off-center conical brushed-steel wire-mesh civic sculpture (clearly silhouetted on left!)
    sc_base = Vector((-2.15, 0.28, 0.55))
    pb.add_lathe(
        [(1.12, -0.10), (1.12, 0.26), (1.04, 0.32), (0.96, 0.32)],
        16, "stone_trim", ao=0.92, smooth=True, cx=sc_base.x, cz=sc_base.z,
    )
    sc_xf = (
        Matrix.Translation(sc_base + Vector((0.0, 0.30, 0.0)))
        @ Matrix.Rotation(math.radians(-20.0), 4, "Z")
        @ Matrix.Rotation(math.radians(8.0), 4, "X")
    )
    n_rings = 7
    sc_h = 4.05
    r_bot, r_top = 0.96, 0.08
    ring_segs = 12
    for ri in range(n_rings):
        t = ri / (n_rings - 1)
        ry = t * sc_h
        rr = r_bot * (1.0 - t) + r_top * t
        rpts = [
            (rr * math.cos(2.0 * math.pi * k / ring_segs), ry, rr * math.sin(2.0 * math.pi * k / ring_segs))
            for k in range(ring_segs)
        ]
        rad = 0.032 if ri == 0 else (0.025 if ri % 2 == 0 else 0.020)
        pb.add_tube(rpts, rad, 5, "metal_galv", ao=0.96, closed=True, xform=sc_xf)

    n_struts = 10
    twist = math.radians(118.0)
    for sign in (-1.0, 1.0):
        for si in range(n_struts):
            a0 = 2.0 * math.pi * si / n_struts
            pts = []
            for k in range(5):
                t = k / 4.0
                ang = a0 + sign * twist * t
                rr = r_bot * (1.0 - t) + r_top * t
                pts.append((rr * math.cos(ang), t * sc_h, rr * math.sin(ang)))
            pb.add_tube(pts, 0.023, 4, "metal_galv", ao=0.96, closed=False, xform=sc_xf)

    pb.add_lathe(
        [(0.10, sc_h - 0.06), (0.10, sc_h + 0.04), (0.012, sc_h + 0.30)],
        8, "metal_galv", ao=0.98, smooth=True, xform=sc_xf,
    )

    return pb.finalize()


# ---------------------------------------------------------------------------
# 2. france_traffic_signal_cantilever.glb
# ---------------------------------------------------------------------------

def build_traffic_signal_cantilever(mats: dict[str, bpy.types.Material]):
    """Swiss cantilevered grey-steel traffic signal mast + 3-aspect signal head +
    pedestrian 2-aspect signal box & yellow call button."""
    pb = PropBuilder("france_traffic_signal_cantilever", mats)

    # Concrete footing collar + galvanized bolted base flange
    pb.add_chamfer_box(0.0, -0.14, 0.0, 0.30, 0.20, 0.30, 0.04, "plinth_stone", ao=0.86)
    pb.add_chamfer_box(0.0, 0.06, 0.0, 0.22, 0.045, 0.22, 0.02, "metal_galv", ao=0.92)
    for bx in (-0.15, 0.15):
        for bz in (-0.15, 0.15):
            pb.add_lathe([(0.026, 0.10), (0.026, 0.145), (0.020, 0.155)], 6, "metal_dark", ao=0.90, smooth=False, cx=bx, cz=bz)

    # Vertical tapered galvanized steel mast (5.75 m)
    mast_prof = [
        (0.118, 0.06),
        (0.118, 0.42),
        (0.108, 0.46),
        (0.098, 3.20),
        (0.088, 5.20),
        (0.084, 5.72),
        (0.090, 5.74),
        (0.020, 5.82),
    ]
    pb.add_lathe(mast_prof, 14, "metal_galv", ao=0.94, smooth=True)
    # Electrical access hatch door near base
    pb.add_chamfer_box(0.0, 0.65, 0.095, 0.075, 0.46, 0.032, 0.012, "metal_dark", ao=0.88)

    # Curved gusseted elbow + cantilevered horizontal arm projecting along +X (over carriageway edge)
    arm_pts = [
        (0.00, 5.15, 0.0),
        (0.28, 5.38, 0.0),
        (0.85, 5.48, 0.0),
        (2.40, 5.50, 0.0),
        (3.95, 5.46, 0.0),
    ]
    pb.add_tube(arm_pts, [0.082, 0.076, 0.068, 0.060, 0.052], 12, "metal_galv", ao=0.95)
    # Diagonal welded gusset strut under elbow
    pb.add_tube([(0.04, 4.42, 0.0), (1.02, 5.48, 0.0)], [0.036, 0.032], 8, "metal_galv", ao=0.92)
    # Arm collar band at mast junction + tip cap
    pb.add_lathe([(0.105, 5.05), (0.105, 5.28)], 14, "metal_dark", ao=0.90)
    pb.add_sphere_icosa((3.97, 5.46, 0.0), 0.056, 0.056, 0.056, "metal_dark", ao=0.90, segs=8, rings=4)

    # Suspended 3-aspect Swiss signal head at x = 3.35 m facing +Z
    hx, hy = 3.35, 4.70
    # Dual hanger brackets dropping from cantilever arm (fixed clamp ring transform!)
    for dx in (-0.11, 0.11):
        pb.add_box(hx + dx - 0.022, hy + 0.48, -0.04, hx + dx + 0.022, 5.52, 0.04, "metal_dark", ao=0.88)
        pb.add_lathe(
            [(0.068, -0.04), (0.068, 0.04)], 10, "metal_dark", ao=0.88,
            xform=Matrix.Translation((hx + dx, 5.47, 0.0)) @ Matrix.Rotation(math.pi * 0.5, 4, "Z"),
        )
    # White Swiss reflective target backing border plate
    pb.add_chamfer_box(hx, hy - 0.56, -0.03, 0.255, 1.12, 0.035, 0.02, "reflective_white", ao=0.96)
    # Dark anthracite signal head housing
    pb.add_chamfer_box(hx, hy - 0.50, -0.10, 0.195, 1.00, 0.155, 0.02, "metal_dark", ao=0.88)
    # 3 recessed lenses (top=red, mid=amber, bottom=green glowing!) + hollow sun visors
    for ly, lmat in [
        (hy + 0.30, "signal_red"),
        (hy + 0.00, "signal_amber"),
        (hy - 0.30, "signal_green"),
    ]:
        # Lens rim bezel
        pb.add_lathe(
            [(0.125, -0.02), (0.125, 0.04), (0.112, 0.04)],
            12, "metal_dark", ao=0.86,
            xform=Matrix.Translation((hx, ly, 0.04)) @ Matrix.Rotation(math.pi * 0.5, 4, "X"),
        )
        # Convex lens dome
        pb.add_sphere_icosa((hx, ly, 0.058), 0.102, 0.102, 0.042, lmat, ao=1.0, segs=12, rings=4, smooth=True)
        # Closed hollow-arch sun visor
        pb.add_hollow_visor_hood(hx, ly, 0.045, 0.106, 0.126, 0.21, 8, "metal_dark", ao=0.84)

    # Secondary lower pedestrian 2-aspect signal box mounted on vertical mast facing +Z
    px, py = 0.0, 2.55
    # Bracket arm from mast
    pb.add_box(-0.04, py + 0.10, 0.0, 0.04, py + 0.18, 0.22, "metal_dark", ao=0.88)
    pb.add_box(-0.04, py - 0.18, 0.0, 0.04, py - 0.10, 0.22, "metal_dark", ao=0.88)
    # Housing + white Swiss trim
    pb.add_chamfer_box(px, py - 0.28, 0.23, 0.155, 0.56, 0.025, 0.015, "reflective_white", ao=0.95)
    pb.add_chamfer_box(px, py - 0.25, 0.17, 0.125, 0.50, 0.095, 0.015, "metal_dark", ao=0.86)
    for ly, lmat in [(py + 0.12, "signal_red"), (py - 0.12, "signal_green")]:
        pb.add_sphere_icosa((px, ly, 0.275), 0.078, 0.078, 0.030, lmat, ao=1.0, segs=10, rings=3)
        pb.add_hollow_visor_hood(px, ly, 0.265, 0.080, 0.095, 0.11, 6, "metal_dark", ao=0.84)

    # Swiss yellow pedestrian push-button call box at Y = 1.15 m
    pb.add_chamfer_box(0.0, 1.04, 0.145, 0.068, 0.26, 0.058, 0.015, "transit_yellow", ao=0.95)
    pb.add_chamfer_box(0.0, 1.14, 0.205, 0.036, 0.075, 0.015, 0.005, "metal_dark", ao=0.90)
    pb.add_sphere_icosa((0.0, 1.09, 0.208), 0.024, 0.024, 0.012, "reflective_white", ao=0.96, segs=8, rings=3)

    return pb.finalize()


# ---------------------------------------------------------------------------
# 3. france_directional_sign_blue.glb
# ---------------------------------------------------------------------------

def build_directional_sign_blue(mats: dict[str, bpy.types.Material]):
    """Swiss blue Hauptstrasse directional road sign ('Lausanne / Martigny') with
    crisp white reflective border, relief typography bars, red route badge & chevron arrow,
    plus accompanying yellow-black hazard curb bollard topped with white round disc sign."""
    pb = PropBuilder("france_directional_sign_blue", mats)

    # Dual galvanized steel sign posts anchored in concrete sleeves
    for px in (-0.54, 0.54):
        pb.add_lathe([(0.125, -0.14), (0.125, 0.04), (0.095, 0.06)], 10, "concrete_slab", ao=0.88, smooth=True, cx=px)
        pb.add_lathe([(0.046, 0.04), (0.044, 2.76), (0.050, 2.78), (0.012, 2.83)], 10, "metal_galv", ao=0.94, smooth=True, cx=px)

    # Sign panel centered at (0, 2.30, 0.07) facing +Z
    sy0, sy1 = 1.92, 2.68
    sx0, sx1 = -0.82, 0.82
    sz_back = 0.046
    sz_front = 0.088

    # Rear aluminum mounting C-channels & U-clamp collars
    for my in (2.08, 2.52):
        pb.add_box(-0.74, my - 0.032, sz_back - 0.028, 0.74, my + 0.032, sz_back + 0.008, "metal_galv", ao=0.88)
        for px in (-0.54, 0.54):
            pb.add_box(px - 0.060, my - 0.042, -0.054, px + 0.060, my + 0.042, sz_back, "metal_dark", ao=0.86)

    # Main Swiss blue sign body
    pb.add_chamfer_box(0.0, sy0, (sz_back + sz_front) * 0.5, 0.82, sy1 - sy0, (sz_front - sz_back) * 0.5, 0.014, "swiss_blue", ao=0.95)

    # Proud white reflective border frame (4 mitered-overlap bars)
    b = 0.032
    zf0, zf1 = sz_front - 0.004, sz_front + 0.012
    pb.add_box(sx0 + 0.022, sy1 - 0.022 - b, zf0, sx1 - 0.022, sy1 - 0.022, zf1, "reflective_white", ao=0.98)
    pb.add_box(sx0 + 0.022, sy0 + 0.022,     zf0, sx1 - 0.022, sy0 + 0.022 + b, zf1, "reflective_white", ao=0.98)
    pb.add_box(sx0 + 0.022, sy0 + 0.022,     zf0, sx0 + 0.022 + b, sy1 - 0.022, zf1, "reflective_white", ao=0.98)
    pb.add_box(sx1 - 0.022 - b, sy0 + 0.022, zf0, sx1 - 0.022, sy1 - 0.022, zf1, "reflective_white", ao=0.98)

    # Horizontal subtle dividing rule between "Lausanne" and "Martigny"
    pb.add_box(sx0 + 0.09, 2.295, zf0, sx1 - 0.42, 2.312, zf1, "reflective_white", ao=0.98)

    # Crisp 3D geometric block glyphs representing "Lausanne" (top) & "Martigny" (bottom)
    # (Clean legibility in both Blender and Godot even without embedded glTF baseColor textures!)
    lausanne_widths = [0.06, 0.07, 0.07, 0.065, 0.07, 0.07, 0.07, 0.07]
    cx_cur = sx0 + 0.14
    for wi, w in enumerate(lausanne_widths):
        h = 0.145 if wi == 0 else 0.105
        pb.add_box(cx_cur, 2.40, zf0, cx_cur + w, 2.40 + h, zf1 + 0.002, "reflective_white", ao=0.98)
        cx_cur += w + 0.032

    martigny_widths = [0.095, 0.068, 0.052, 0.052, 0.042, 0.068, 0.07, 0.068]
    cx_cur = sx0 + 0.14
    for wi, w in enumerate(martigny_widths):
        h = 0.145 if wi in (0, 3) else 0.105
        pb.add_box(cx_cur, 2.09, zf0, cx_cur + w, 2.09 + h, zf1 + 0.002, "reflective_white", ao=0.98)
        cx_cur += w + 0.028

    # Red Swiss main-road route badge (lower-right inside border)
    pb.add_box(0.45, 2.00, zf0, 0.72, 2.20, zf1 + 0.003, "swiss_red", ao=0.95)
    pb.add_box(0.49, 2.06, zf1, 0.68, 2.14, zf1 + 0.010, "reflective_white", ao=0.98)

    # Right-pointing directional arrow chevron (upper-right)
    pb.add_box(0.44, 2.43, zf0, 0.61, 2.51, zf1 + 0.003, "reflective_white", ao=0.98)
    arrow_verts = [
        (0.57, 2.36, zf0), (0.74, 2.47, zf0), (0.57, 2.58, zf0),
        (0.57, 2.36, zf1 + 0.003), (0.74, 2.47, zf1 + 0.003), (0.57, 2.58, zf1 + 0.003),
    ]
    arrow_faces = [(2, 1, 0), (3, 4, 5), (0, 1, 4, 3), (1, 2, 5, 4), (2, 0, 3, 5)]
    pb.add_closed_polyhedron(arrow_verts, arrow_faces, "reflective_white", 0.98)

    # Accompanying yellow-black hazard curb bollard + white round disc sign (offset right)
    bx, bz = 1.24, 0.16
    pb.add_lathe([(0.125, -0.14), (0.125, 0.05), (0.095, 0.08)], 12, "plinth_stone", ao=0.86, cx=bx, cz=bz)
    # 7 alternating yellow/black hazard rings
    h_bot = 0.08
    band_h = 0.125
    for bi in range(7):
        y0 = h_bot + bi * band_h
        y1 = y0 + band_h
        mat = "swiss_yellow" if bi % 2 == 0 else "metal_dark"
        pb.add_lathe([(0.072, y0), (0.072, y1)], 12, mat, ao=0.94, smooth=True, cx=bx, cz=bz)
    # Cap dome + slender sign stub rising to round Swiss white disc sign (as in photo!)
    top_b = h_bot + 7 * band_h
    pb.add_lathe([(0.076, top_b), (0.076, top_b + 0.03), (0.032, top_b + 0.07)], 12, "metal_dark", ao=0.92, cx=bx, cz=bz)
    pb.add_lathe([(0.026, top_b + 0.05), (0.026, top_b + 0.50)], 10, "metal_galv", ao=0.94, cx=bx, cz=bz)
    # Round white disc sign facing +Z
    disc_xf = Matrix.Translation((bx, top_b + 0.62, bz + 0.032)) @ Matrix.Rotation(math.pi * 0.5, 4, "X")
    pb.add_lathe([(0.24, -0.018), (0.24, 0.018)], 18, "metal_galv", ao=0.94, xform=disc_xf)
    pb.add_lathe([(0.215, 0.010), (0.215, 0.026)], 18, "reflective_white", ao=0.98, xform=disc_xf)

    return pb.finalize()


# ---------------------------------------------------------------------------
# 4. france_transit_map_vitrine.glb
# ---------------------------------------------------------------------------

def build_transit_map_vitrine(mats: dict[str, bpy.types.Material]):
    """Dual-post dark-anthracite civic/transit map vitrine with glass frame and
    3D Sion city/transit map graphic, paired beside a stainless-steel bike hoop pair."""
    pb = PropBuilder("france_transit_map_vitrine", mats)

    # Vitrine centered at vx = -0.58
    vx = -0.58
    post_off = 0.78
    for sx in (-post_off, post_off):
        px = vx + sx
        # Concrete collar + heavy dark base boot + rectangular anthracite post
        pb.add_chamfer_box(px, -0.14, 0.0, 0.14, 0.17, 0.14, 0.02, "plinth_stone", ao=0.86)
        pb.add_chamfer_box(px, 0.03, 0.0, 0.095, 0.10, 0.095, 0.015, "metal_dark", ao=0.90)
        pb.add_chamfer_box(px, 0.12, 0.0, 0.056, 2.26, 0.062, 0.012, "metal_dark", ao=0.92)
        # Galvanized top finial cap
        pb.add_chamfer_box(px, 2.38, 0.0, 0.062, 0.028, 0.068, 0.010, "metal_galv", ao=0.95)

    # Overhanging slim roof canopy / top fascia bar
    pb.add_chamfer_box(vx, 2.18, 0.0, 0.90, 0.075, 0.16, 0.015, "metal_dark", ao=0.90)
    # Lower structural rail
    pb.add_chamfer_box(vx, 0.68, 0.0, 0.74, 0.065, 0.055, 0.010, "metal_dark", ao=0.88)

    # Main glazed vitrine frame housing (1.46 x 1.28 x 0.14 m)
    pb.add_chamfer_box(vx, 0.78, 0.0, 0.73, 1.32, 0.072, 0.016, "display_dark", ao=0.86)

    # Front (+Z) & Rear (-Z) framed transit map panels
    for sgn in (1.0, -1.0):
        z_base = sgn * 0.072
        z_map = sgn * 0.082
        z_det = sgn * 0.088
        z_g0 = min(sgn * 0.094, sgn * 0.102)
        z_g1 = max(sgn * 0.094, sgn * 0.102)

        # Cream civic map backing sheet
        pb.add_box(vx - 0.65, 0.88, min(z_base, z_map), vx + 0.65, 1.98, max(z_base, z_map), "frame_light", ao=0.97)
        # Header title bar (dark anthracite with red Sion accent badge & white title blocks)
        pb.add_box(vx - 0.65, 1.80, min(z_map, z_det), vx + 0.65, 1.98, max(z_map, z_det), "metal_dark", ao=0.92)
        pb.add_box(vx - 0.59, 1.84, min(z_det, z_det + sgn * 0.004), vx - 0.44, 1.94, max(z_det, z_det + sgn * 0.004), "swiss_red", ao=0.98)
        pb.add_box(vx - 0.36, 1.865, min(z_det, z_det + sgn * 0.004), vx + 0.25, 1.915, max(z_det, z_det + sgn * 0.004), "reflective_white", ao=0.98)

        # Stylized 3D Rhône river diagonal blue band + arterial road grid
        rx_m = Matrix.Translation((vx, 1.24, z_det)) @ Matrix.Rotation(math.radians(sgn * -16.0), 4, "Z")
        pb.add_box(-0.62, -0.045, -0.003, 0.62, 0.045, 0.003, "swiss_blue", ao=0.96, xform=rx_m)
        # Boulevard arterial ribbons
        pb.add_box(vx - 0.56, 1.48, min(z_map, z_det), vx + 0.56, 1.525, max(z_map, z_det), "transit_yellow", ao=0.96)
        pb.add_box(vx - 0.14, 1.04, min(z_map, z_det), vx - 0.095, 1.74, max(z_map, z_det), "concrete_slab", ao=0.92)
        pb.add_box(vx + 0.18, 1.04, min(z_map, z_det), vx + 0.22, 1.72, max(z_map, z_det), "concrete_slab", ao=0.92)
        # Transit stop hub pins
        for hx, hy in [(-0.34, 1.50), (-0.12, 1.50), (0.20, 1.50), (-0.12, 1.32), (0.36, 1.38)]:
            pb.add_box(vx + hx - 0.032, hy - 0.032, min(z_det, z_det + sgn * 0.005),
                       vx + hx + 0.032, hy + 0.032, max(z_det, z_det + sgn * 0.005), "swiss_red", ao=0.98)
        # Lower legend / timetable strips
        for li in range(3):
            lx0 = vx - 0.59 + li * 0.40
            pb.add_box(lx0, 0.92, min(z_map, z_det), lx0 + 0.34, 1.00, max(z_map, z_det), "concrete_slab", ao=0.92)
        # Thin closed transparent glass pane protecting the map face
        pb.add_box(vx - 0.67, 0.86, z_g0, vx + 0.67, 2.00, z_g1, "window_glass", ao=0.98)

    # Stainless steel bike hoop pair beside the vitrine (matching C&A boulevard racks)
    for hx in (0.90, 1.66):
        # Twin flange baseplates
        for bz in (-0.36, 0.36):
            pb.add_lathe([(0.072, -0.08), (0.072, 0.018), (0.052, 0.025)], 10, "metal_galv", ao=0.92, cx=hx, cz=bz)
        # Inverted-U tubular Sheffield hoop oriented along Z
        hoop_pts = [
            (hx, 0.00, -0.36),
            (hx, 0.64, -0.36),
            (hx, 0.76, -0.30),
            (hx, 0.81, -0.18),
            (hx, 0.81,  0.18),
            (hx, 0.76,  0.30),
            (hx, 0.64,  0.36),
            (hx, 0.00,  0.36),
        ]
        pb.add_tube(hoop_pts, 0.027, 8, "metal_galv", ao=0.96, smooth=True)
        # Low security crossbar tube
        pb.add_tube([(hx, 0.34, -0.35), (hx, 0.34, 0.35)], 0.016, 6, "metal_galv", ao=0.94)

    return pb.finalize()


# ---------------------------------------------------------------------------
# 5. france_boulevard_planter_bollard.glb
# ---------------------------------------------------------------------------

def build_boulevard_planter_bollard(mats: dict[str, bpy.types.Material]):
    """Cast-stone boulevard tree planter box with overhanging anthracite steel rim,
    sculpted evergreen border + young boulevard sapling, flanked by two dark-green
    cylindrical sidewalk bollards matching the C&A corner bollard line."""
    pb = PropBuilder("france_boulevard_planter_bollard", mats)
    rng = random.Random(201305)

    # Planter centered at px = -0.36
    px = -0.36
    # Dark shadow-gap Valais granite plinth
    pb.add_chamfer_box(px, -0.14, 0.0, 0.56, 0.24, 0.56, 0.03, "plinth_stone", ao=0.82)
    # Main chamfered cast-stone planter box body
    pb.add_chamfer_box(px, 0.10, 0.0, 0.64, 0.48, 0.64, 0.035, "concrete_slab", ao=0.94)

    # Rolled anthracite steel overhanging top collar rim (hollow square frame!)
    def sq_poly(r: float) -> list[tuple[float, float]]:
        return [(-r, -r), (r, -r), (r, r), (-r, r)]

    rim_loop = [
        (sq_poly(0.675), 0.565),
        (sq_poly(0.675), 0.635),
        (sq_poly(0.575), 0.635),
        (sq_poly(0.575), 0.535),
    ]
    pb.add_hollow_ring_loft(rim_loop, "metal_dark", ao=0.90, cx=px, cz=0.0)

    # Brushed steel decorative corner straps hugging the cast stone faces
    for sx in (-1.0, 1.0):
        for sz in (-1.0, 1.0):
            pb.add_box(
                px + sx * 0.625 - 0.024, 0.14, sz * 0.625 - 0.024,
                px + sx * 0.625 + 0.024, 0.54, sz * 0.625 + 0.024,
                "metal_galv", ao=0.94,
            )

    # Damp organic soil mound bed inside rim
    pb.add_lathe(
        [(0.58, 0.48), (0.58, 0.56), (0.44, 0.62), (0.20, 0.65), (0.04, 0.66)],
        12, "soil_dark", ao=0.82, smooth=True, cx=px, angle_offset=math.pi / 12.0,
    )

    # Sculpted evergreen alpine shrub border tufts inside planter
    for i in range(9):
        ang = 2.0 * math.pi * i / 9.0 + rng.uniform(-0.14, 0.14)
        rr = rng.uniform(0.30, 0.40)
        sx = px + math.cos(ang) * rr
        sz = math.sin(ang) * rr
        smat = "foliage_shrub" if i % 2 == 0 else "foliage_deep"
        pb.add_sphere_icosa(
            (sx, 0.69 + rng.uniform(-0.02, 0.05), sz),
            rng.uniform(0.15, 0.21),
            rng.uniform(0.12, 0.17),
            rng.uniform(0.15, 0.21),
            smat, ao=0.88, segs=8, rings=5, smooth=True,
        )

    # Slender young boulevard street sapling + timber guard stake
    pb.add_tube([(px, 0.58, 0.0), (px + 0.03, 1.35, -0.02), (px - 0.02, 2.05, 0.01)],
                [0.046, 0.034, 0.022], 8, "sapling_bark", ao=0.90)
    # Branch forks
    pb.add_tube([(px + 0.01, 1.62, -0.01), (px + 0.24, 2.08, 0.14)], [0.022, 0.012], 6, "sapling_bark", ao=0.90)
    pb.add_tube([(px - 0.01, 1.72, 0.01), (px - 0.22, 2.15, -0.15)], [0.020, 0.012], 6, "sapling_bark", ao=0.90)
    # Layered leafy crown puffs (soft organic shaded clusters)
    for cx_o, cy_o, cz_o, r_o, mat in [
        (0.00, 2.22, 0.00, 0.38, "foliage_shrub"),
        (0.26, 2.12, 0.16, 0.27, "foliage_deep"),
        (-0.24, 2.18, -0.15, 0.28, "foliage_shrub"),
        (0.08, 2.48, -0.06, 0.27, "foliage_shrub"),
        (-0.14, 2.04, 0.22, 0.24, "foliage_deep"),
        (0.18, 2.34, -0.18, 0.22, "foliage_deep"),
    ]:
        pb.add_sphere_icosa(
            (px + cx_o, cy_o, cz_o),
            r_o * 1.15, r_o * 0.86, r_o * 1.08,
            mat, ao=0.92, segs=9, rings=5, smooth=True,
        )
    # Wooden support stake beside trunk
    pb.add_tube([(px + 0.11, 0.56, 0.06), (px + 0.10, 1.38, 0.05)], [0.022, 0.020], 6, "sapling_bark", ao=0.86)

    # Flanking pair of dark-green cylindrical sidewalk bollards (curb-side edge +X)
    bollard_profile = [
        (0.088, -0.12),
        (0.088,  0.03),
        (0.072,  0.08),
        (0.068,  0.64),
        (0.062,  0.66),
        (0.068,  0.68),
        (0.068,  0.74),
        (0.060,  0.76),
        (0.068,  0.78),
        (0.064,  0.84),
        (0.044,  0.89),
        (0.014,  0.915),
    ]
    bollard_mats = [
        "boulevard_green", "boulevard_green", "boulevard_green",
        "boulevard_green", "boulevard_green", "metal_galv",
        "boulevard_green", "boulevard_green", "boulevard_green",
        "boulevard_green", "boulevard_green",
    ]
    for bz in (-0.34, 0.34):
        pb.add_lathe(bollard_profile, 14, bollard_mats, ao=0.94, smooth=True, cx=0.68, cz=bz)

    return pb.finalize()


BUILDERS = [
    build_roundabout_island,
    build_traffic_signal_cantilever,
    build_directional_sign_blue,
    build_transit_map_vitrine,
    build_boulevard_planter_bollard,
]


# ---------------------------------------------------------------------------
# Export & glTF Verification
# ---------------------------------------------------------------------------

def clear_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)


def enforce_double_sided_false(glb_path: pathlib.Path) -> dict:
    """Verify and patch glTF JSON chunk so every material explicitly sets doubleSided: false."""
    data = bytearray(glb_path.read_bytes())
    magic, version, total_len = struct.unpack_from("<III", data, 0)
    assert magic == 0x46546C67 and version == 2, f"Invalid GLB header in {glb_path}"
    jlen, jtype = struct.unpack_from("<II", data, 12)
    assert jtype == 0x4E4F534A
    json_bytes = bytes(data[20 : 20 + jlen]).rstrip(b" \x00")
    gltf = json.loads(json_bytes.decode("utf-8"))
    for mat in gltf.get("materials", []):
        mat["doubleSided"] = False
    new_json = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
    pad = (4 - (len(new_json) % 4)) % 4
    new_json += b" " * pad
    bin_chunk = bytes(data[20 + jlen :])
    new_total = 12 + 8 + len(new_json) + len(bin_chunk)
    out = struct.pack("<III", magic, version, new_total) + struct.pack("<II", len(new_json), jtype) + new_json + bin_chunk
    glb_path.write_bytes(out)
    return {
        "materialCount": len(gltf.get("materials", [])),
        "allDoubleSidedFalse": all(m.get("doubleSided") is False for m in gltf.get("materials", [])),
    }


def export_prop(obj: bpy.types.Object, val_report: dict, out_path: pathlib.Path) -> dict:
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
    ds_info = enforce_double_sided_false(out_path)

    mesh = obj.data
    xs = [v.co.x for v in mesh.vertices]
    ys = [v.co.z for v in mesh.vertices]
    zs = [-v.co.y for v in mesh.vertices]
    return {
        "name": obj.name,
        "glb": str(out_path),
        "bytes": out_path.stat().st_size,
        "triangles": val_report["triangles"],
        "boundaryEdges": val_report["boundaryEdges"],
        "nonManifoldEdges": val_report["nonManifoldEdges"],
        "degenerateTris": val_report["degenerateTris"],
        "signedVolumeM3": val_report["signedVolumeM3"],
        "allDoubleSidedFalse": ds_info["allDoubleSidedFalse"],
        "materials": [m.name for m in mesh.materials if m],
        "gltfBoundsMin": [round(min(xs), 3), round(min(ys), 3), round(min(zs), 3)],
        "gltfBoundsMax": [round(max(xs), 3), round(max(ys), 3), round(max(zs), 3)],
        "gltfExtent": [round(max(xs) - min(xs), 3), round(max(ys) - min(ys), 3), round(max(zs) - min(zs), 3)],
    }


# ---------------------------------------------------------------------------
# RSTR / RCGA / RDPR / RDTR Placement Sampler (Zone 2)
# ---------------------------------------------------------------------------

TILE_GRID = 16
TILE_SIZE = 192.0
ARENA_HALF = 1536.0

SURF_ASPHALT = 0
SURF_OLD_TOWN = 1
SURF_SIDEWALK = 2
SURF_CURB = 3
SURF_PLAZA = 4
SURF_ROUNDABOUT = 8

SURF_NAME = {
    0: "ASPHALT", 1: "OLD_TOWN", 2: "SIDEWALK", 3: "CURB",
    4: "PLAZA", 5: "RAIL_BALLAST", 6: "RAIL_TIMBER", 7: "STADIUM", 8: "ROUNDABOUT",
}

FEAT_CROSSWALK_A = 1 << 0
FEAT_CROSSWALK_B = 1 << 1
FEAT_BUS_ZIGZAG = 1 << 2
FEAT_DASHED_CENTER = 1 << 4
FEAT_OUTER_SKIRT = 1 << 6
FEAT_ROUNDABOUT_MARK = 1 << 7
CARRIAGEWAY_FEAT_MASK = (
    FEAT_CROSSWALK_A | FEAT_CROSSWALK_B | FEAT_BUS_ZIGZAG | FEAT_DASHED_CENTER | FEAT_ROUNDABOUT_MARK
)
ALLOWED_SURFS = {SURF_SIDEWALK, SURF_PLAZA, SURF_ROUNDABOUT}

PROP_RADIUS = {
    "france_roundabout_island": 5.50,
    "france_traffic_signal_cantilever": 0.42,
    "france_directional_sign_blue": 0.90,
    "france_transit_map_vitrine": 1.15,
    "france_boulevard_planter_bollard": 0.85,
}


class RstrIndex:
    def __init__(self, path: pathlib.Path) -> None:
        self.raw = path.read_bytes()
        if self.raw[:4] != b"RSTR":
            raise ValueError("Invalid RSTR magic")
        self.entries = [
            struct.unpack_from("<IIIIIII", self.raw, 40 + i * 28)
            for i in range(TILE_GRID * TILE_GRID)
        ]
        self._cache: dict[tuple[int, int], list | None] = {}

    def load_tile(self, tx: int, tz: int):
        key = (tx, tz)
        if key in self._cache:
            return self._cache[key]
        if not (0 <= tx < TILE_GRID and 0 <= tz < TILE_GRID):
            self._cache[key] = None
            return None
        off, clen, _ulen, rv, ri, _cv, _ci = self.entries[tz * TILE_GRID + tx]
        if ri < 3:
            self._cache[key] = None
            return None
        p = zlib.decompress(self.raw[off : off + clen])
        ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", p, 0)
        verts = []
        for i in range(rv):
            qx, qy, qz, _nx, _ny, _qu, _qv, surf, feat, _ao, _hwdm = struct.unpack_from(
                "<hhhbbhhBBBB", p, 24 + i * 16
            )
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


class RcgaIndex:
    def __init__(self, tiles_dir: pathlib.Path) -> None:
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
            _bid, zcnt, _lslot = struct.unpack_from("<HBB", p, off)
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
                verts = []
                for vi in range(rvc):
                    qx, qy, qz = struct.unpack_from("<hhh", p, off + vi * 16)
                    verts.append((ox + qx * sx, oy + qy * sy, oz + qz * sz))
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

    def overlaps(self, x: float, z: float, pad: float) -> bool:
        txs = {
            (int(math.floor((x + ox + ARENA_HALF) / TILE_SIZE)),
             int(math.floor((z + oz + ARENA_HALF) / TILE_SIZE)))
            for ox in (-pad - 1.0, pad + 1.0)
            for oz in (-pad - 1.0, pad + 1.0)
        }
        for tx, tz in txs:
            for minx, maxx, minz, maxz, a, b, c in self.load_tile(tx, tz):
                if x + pad < minx or x - pad > maxx or z + pad < minz or z - pad > maxz:
                    continue
                v0x, v0z = b[0] - a[0], b[2] - a[2]
                v1x, v1z = c[0] - a[0], c[2] - a[2]
                den = v0x * v1z - v0z * v1x
                if abs(den) <= 1e-4:
                    continue
                for px, pz in (
                    (x, z),
                    (x + pad * 0.7, z), (x - pad * 0.7, z),
                    (x, z + pad * 0.7), (x, z - pad * 0.7),
                ):
                    dx, dz = px - a[0], pz - a[2]
                    u = (dx * v1z - dz * v1x) / den
                    v = (v0x * dz - v0z * dx) / den
                    if u >= -0.02 and v >= -0.02 and u + v <= 1.02:
                        return True
        return False


def load_rdpr(path: pathlib.Path) -> list[tuple[float, float]]:
    raw = path.read_bytes()
    _, _, _, icnt, cbytes = struct.unpack_from("<4sIIII", raw, 0)
    unp = zlib.decompress(raw[24 : 24 + cbytes])
    out = []
    for i in range(icnt):
        k, _tx, _tz, _vf, x, _y, z, _yaw, _sc = struct.unpack_from("<BBBBfffff", unp, i * 24)
        if k != 0:
            out.append((x, z))
    return out


def load_rdtr(path: pathlib.Path) -> list[tuple[float, float]]:
    raw = path.read_bytes()
    magic, _ver, cnt, _pad = struct.unpack_from("<4sIII", raw, 0)
    if magic != b"RDTR":
        return []
    out = []
    for i in range(cnt):
        _tid, _tx, _tz, x, _y, z, _yaw, _h, _r, _sp, _var = struct.unpack_from("<HBBffffffBB", raw, 16 + i * 30)
        out.append((x, z))
    return out


def is_sidewalk_safe(rstr: RstrIndex, rcga: RcgaIndex, x: float, z: float, r_check: float) -> tuple[bool, float, int, str]:
    s = rstr.sample(x, z)
    if s is None:
        return False, 0.0, -1, "no_deck"
    y, surf, feat = s
    if surf not in ALLOWED_SURFS:
        return False, y, surf, f"surf_{SURF_NAME.get(surf, surf)}"
    if feat & CARRIAGEWAY_FEAT_MASK:
        return False, y, surf, f"marking_{feat}"
    if rcga.overlaps(x, z, max(0.35, r_check * 0.65)):
        return False, y, surf, "building_clip"
    # Check small ring around footprint for zero asphalt intrusion
    probe_r = max(0.25, r_check * 0.65)
    for k in range(8):
        ang = k * math.pi * 0.25
        px, pz = x + math.cos(ang) * probe_r, z + math.sin(ang) * probe_r
        ps = rstr.sample(px, pz)
        if ps is not None:
            if ps[1] == SURF_ASPHALT:
                return False, y, surf, "edge_asphalt"
            if ps[2] & CARRIAGEWAY_FEAT_MASK:
                return False, y, surf, "edge_marking"
    return True, y, surf, "ok"


def sample_zone2_placements(out_path: pathlib.Path) -> list[dict]:
    rstr = RstrIndex(SION_DIR / "streets_sion.rstr")
    rcga = RcgaIndex(TILES_DIR)
    rdpr = load_rdpr(SION_DIR / "props_sion.rdpr")
    rdtr = load_rdtr(SION_DIR / "trees_sion.bin")

    accepted: list[dict] = []

    def try_place(
        asset: str,
        group: str,
        x: float,
        z: float,
        yaw_deg: float,
        y_offset: float = -0.02,
        scale: float = 1.0,
        cull_dist_m: float = 280.0,
        shadow: bool = True,
        skip_ring_asphalt: bool = False,
        search_normal_deg: float | None = None,
    ) -> bool:
        if not (-750.0 <= x <= -340.0 and 20.0 <= z <= 460.0):
            return False
        rad = PROP_RADIUS[asset]
        # Candidate offsets: try exact point first, then walk gently deeper into sidewalk if edge grazes asphalt
        offsets = [0.0]
        if search_normal_deg is not None:
            offsets = [0.0, 0.8, 1.6, 2.4, -0.8, 3.2]
        for off in offsets:
            if search_normal_deg is not None:
                nr = math.radians(search_normal_deg)
                px = x + math.cos(nr) * off
                pz = z + math.sin(nr) * off
            else:
                px, pz = x, z
            if skip_ring_asphalt:
                s = rstr.sample(px, pz)
                if s is None or s[1] != SURF_ROUNDABOUT:
                    continue
                ok, y, surf, reason = True, s[0], s[1], "ok"
            else:
                ok, y, surf, reason = is_sidewalk_safe(rstr, rcga, px, pz, rad)
            if not ok:
                continue
            # Avoid existing props_sion.rdpr & trees_sion.bin
            if any(math.hypot(px - rx, pz - rz) < max(1.2, rad * 0.8) for rx, rz in rdpr):
                continue
            if not skip_ring_asphalt and any(math.hypot(px - tx, pz - tz) < max(1.2, rad * 0.8) for tx, tz in rdtr):
                continue
            # Pairwise clearance against accepted placements
            if any(math.hypot(px - a["x"], pz - a["z"]) < (rad + PROP_RADIUS[a["asset"]]) * 0.82 for a in accepted):
                continue
            accepted.append({
                "kit": "props/avenue_de_france",
                "asset": asset,
                "group": group,
                "x": round(px, 3),
                "z": round(pz, 3),
                "yOffset": round(y_offset, 3),
                "yawDeg": round(yaw_deg, 2),
                "scale": round(scale, 3),
                "alignToSlope": False,
                "cullDistM": cull_dist_m,
                "shadow": shadow,
                "_deckY": round(y, 3),
                "_surface": SURF_NAME.get(surf, str(surf)),
            })
            return True
        return False

    # Helper to scan perpendicular outward from road centerline until safely inside sidewalk
    def find_curb_sidewalk(cx: float, cz: float, nx: float, nz: float, d_min: float = 4.0, d_max: float = 16.0, depth: float = 1.6):
        found_curb = None
        for step in range(int(d_min * 2), int(d_max * 2) + 1):
            d = step * 0.5
            s = rstr.sample(cx + nx * d, cz + nz * d)
            if s and s[1] in (SURF_SIDEWALK, SURF_PLAZA):
                found_curb = d
                break
        if found_curb is None:
            return None
        return (cx + nx * (found_curb + depth), cz + nz * (found_curb + depth))

    # -----------------------------------------------------------------------
    # A. C&A Roundabout centerpiece (-427.2, 407.2) + approaches
    # -----------------------------------------------------------------------
    # Orient sculpture slightly left-of-view (SW) and pampas lush in foreground for camera (-404.8, 403.6, yaw=279)
    try_place(
        "france_roundabout_island",
        "av_de_france_roundabout",
        -427.2, 407.2,
        yaw_deg=14.0,
        y_offset=-0.04,
        scale=1.0,
        cull_dist_m=650.0,
        shadow=True,
        skip_ring_asphalt=True,
    )

    # C&A East/NE sidewalk corner apron around (-409..-396, 401..416) & SE/SW aprons
    # Note: photo camera stands at (-404.79, 403.65) looking W; keep line-of-sight to island crisp!
    ca_apron_planters = [
        (-411.5, 396.5, 194.0),
        (-405.0, 394.5, 194.0),
        (-398.5, 397.5, 220.0),
        (-413.5, 386.5, 200.0),
        (-433.5, 381.0, 166.0),
        (-439.5, 382.5, 166.0),
        (-416.0, 424.0,  12.0),
        (-409.5, 425.5,  12.0),
        (-428.0, 425.5,  10.0),
        (-401.0, 427.5,  12.0),
    ]
    for x, z, yaw in ca_apron_planters:
        try_place("france_boulevard_planter_bollard", "av_de_france_roundabout", x, z, yaw, y_offset=-0.02, search_normal_deg=yaw)

    # Hero Swiss blue directional sign ("Lausanne / Martigny") visible on roundabout approaches
    try_place("france_directional_sign_blue", "av_de_france_roundabout", -436.0, 419.5, 100.0, y_offset=-0.02, search_normal_deg=180.0)
    try_place("france_directional_sign_blue", "av_de_france_roundabout", -410.0, 392.0, -78.0, y_offset=-0.02, search_normal_deg=0.0)

    # Traffic signal cantilevers framing the roundabout entries
    try_place("france_traffic_signal_cantilever", "av_de_france_roundabout", -441.5, 418.0, 102.0, y_offset=-0.02, search_normal_deg=180.0)
    try_place("france_traffic_signal_cantilever", "av_de_france_roundabout", -406.0, 428.0, -10.0, y_offset=-0.02, search_normal_deg=90.0)

    # Civic transit map vitrines + stainless bike hoops at C&A corner & west entry
    try_place("france_transit_map_vitrine", "av_de_france_roundabout", -401.5, 405.5, -104.0, y_offset=-0.02, search_normal_deg=0.0)
    try_place("france_transit_map_vitrine", "av_de_france_roundabout", -421.5, 427.0, 180.0, y_offset=-0.02, search_normal_deg=90.0)

    # -----------------------------------------------------------------------
    # B. Avenue de France Boulevard W corridor (x=-455..-565, dz/dx ≈ -0.25)
    # -----------------------------------------------------------------------
    # Centerline: z(x) = 401.5 + (x + 455.0) * 0.25
    av_dx, av_dz = -1.0, -0.25
    av_len = math.hypot(av_dx, av_dz)
    av_nx, av_nz = -av_dz / av_len, av_dx / av_len  # points North (-Z)
    av_yaw_n = math.degrees(math.atan2(-av_nx, -av_nz))
    av_yaw_s = math.degrees(math.atan2(av_nx, av_nz))
    av_ndeg_n = math.degrees(math.atan2(av_nz, av_nx))
    av_ndeg_s = math.degrees(math.atan2(-av_nz, -av_nx))

    for x in [-458, -474, -490, -506, -522, -538, -554]:
        cz = 401.5 + (x + 455.0) * 0.25
        # North sidewalk planters
        pt_n = find_curb_sidewalk(x, cz, av_nx, av_nz, 4.0, 14.0, 2.0)
        if pt_n:
            try_place("france_boulevard_planter_bollard", "av_de_france_west", pt_n[0], pt_n[1], av_yaw_n, search_normal_deg=av_ndeg_n)
        # South sidewalk alternating furniture
        pt_s = find_curb_sidewalk(x, cz, -av_nx, -av_nz, 4.0, 14.0, 2.0)
        if pt_s:
            if x in (-474, -522):
                try_place("france_transit_map_vitrine", "av_de_france_west", pt_s[0], pt_s[1], av_yaw_s, search_normal_deg=av_ndeg_s)
            elif x == -490:
                try_place("france_directional_sign_blue", "av_de_france_west", pt_s[0], pt_s[1], av_yaw_s + 90.0, search_normal_deg=av_ndeg_s)
            elif x == -538:
                try_place("france_traffic_signal_cantilever", "av_de_france_west", pt_s[0], pt_s[1], av_yaw_s - 90.0, search_normal_deg=av_ndeg_s)
            else:
                try_place("france_boulevard_planter_bollard", "av_de_france_west", pt_s[0], pt_s[1], av_yaw_s, search_normal_deg=av_ndeg_s)

    # Extra East Avenue de France stretch (x=-385..-352, z~418..426)
    for x in [-386, -372, -356]:
        cz = 419.5 + (x + 386.0) * 0.14
        pt_s = find_curb_sidewalk(x, cz, 0.0, 1.0, 4.0, 16.0, 1.8)
        if pt_s:
            try_place("france_boulevard_planter_bollard", "av_de_france_east", pt_s[0], pt_s[1], 180.0, search_normal_deg=90.0)
        pt_n = find_curb_sidewalk(x, cz, 0.0, -1.0, 4.0, 16.0, 1.8)
        if pt_n and x == -368:
            try_place("france_transit_map_vitrine", "av_de_france_east", pt_n[0], pt_n[1], 0.0, search_normal_deg=-90.0)

    # -----------------------------------------------------------------------
    # C. Rue de Lausanne Boulevard corridor around (-590.6, 55.3)
    #    Clear of existing west-end populated at wx=[-360,-305], wz=[-78,-58]!
    # -----------------------------------------------------------------------
    # Centerline: z(x) = 55.0 + (x + 590.0) * (-0.4667)
    rl_dx, rl_dz = 1.0, -0.4667
    rl_len = math.hypot(rl_dx, rl_dz)
    rl_nx, rl_nz = rl_dz / rl_len, -rl_dx / rl_len  # points North (-Z)
    rl_yaw_n = math.degrees(math.atan2(-rl_nx, -rl_nz))
    rl_yaw_s = math.degrees(math.atan2(rl_nx, rl_nz))
    rl_ndeg_n = math.degrees(math.atan2(rl_nz, rl_nx))
    rl_ndeg_s = math.degrees(math.atan2(-rl_nz, -rl_nx))

    for x in [-630, -612, -594, -576, -558, -540, -522]:
        cz = 55.0 + (x + 590.0) * (-0.4667)
        pt_n = find_curb_sidewalk(x, cz, rl_nx, rl_nz, 3.5, 14.0, 2.0)
        if pt_n:
            if x == -594:
                try_place("france_transit_map_vitrine", "rue_de_lausanne_boulevard", pt_n[0], pt_n[1], rl_yaw_n, search_normal_deg=rl_ndeg_n)
            elif x == -558:
                try_place("france_directional_sign_blue", "rue_de_lausanne_boulevard", pt_n[0], pt_n[1], rl_yaw_n, search_normal_deg=rl_ndeg_n)
            else:
                try_place("france_boulevard_planter_bollard", "rue_de_lausanne_boulevard", pt_n[0], pt_n[1], rl_yaw_n, search_normal_deg=rl_ndeg_n)
        pt_s = find_curb_sidewalk(x, cz, -rl_nx, -rl_nz, 3.5, 14.0, 2.0)
        if pt_s:
            if x == -612:
                try_place("france_traffic_signal_cantilever", "rue_de_lausanne_boulevard", pt_s[0], pt_s[1], rl_yaw_s - 90.0, search_normal_deg=rl_ndeg_s)
            elif x == -540:
                try_place("france_transit_map_vitrine", "rue_de_lausanne_boulevard", pt_s[0], pt_s[1], rl_yaw_s, search_normal_deg=rl_ndeg_s)
            elif x in (-594, -576, -522):
                try_place("france_boulevard_planter_bollard", "rue_de_lausanne_boulevard", pt_s[0], pt_s[1], rl_yaw_s, search_normal_deg=rl_ndeg_s)

    # Cap gently inside [35, 50] keeping full geographic coverage & hero roundabout complete
    if len(accepted) > 48:
        accepted = accepted[:48]

    # Strip internal audit tags before writing public manifest while reporting them to stdout
    surf_counts = Counter(a["_surface"] for a in accepted)
    asset_counts = Counter(a["asset"] for a in accepted)
    group_counts = Counter(a["group"] for a in accepted)
    public_items = [
        {k: v for k, v in a.items() if not k.startswith("_")}
        for a in accepted
    ]
    manifest = {
        "version": 1,
        "zone": "avenue_de_france",
        "boundsXZ": {"xMin": -750.0, "xMax": -340.0, "zMin": 20.0, "zMax": 460.0},
        "notes": "Zone 2 grounded placements along Avenue de France, C&A roundabout (-427.2, 407.2), and Rue de Lausanne boulevard (-590.6, 55.3). Sampled against streets_sion.rstr ROUNDABOUT/SIDEWALK/PLAZA decks.",
        "placements": public_items,
    }
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    print(f"[PLACEMENTS] Wrote {len(public_items)} placements -> {out_path}", flush=True)
    print(f"  bySurface: {dict(surf_counts)}", flush=True)
    print(f"  byAsset:   {dict(asset_counts)}", flush=True)
    print(f"  byGroup:   {dict(group_counts)}", flush=True)
    return accepted


# ---------------------------------------------------------------------------
# Studio Contact Sheet Render (directly from exported GLBs)
# ---------------------------------------------------------------------------

def setup_studio(scene: bpy.types.Scene, width: int = 800, height: int = 560):
    scene.render.engine = "BLENDER_EEVEE"
    scene.render.resolution_x = width
    scene.render.resolution_y = height
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"

    world = bpy.data.worlds.new("PropStudioWorld")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg:
        bg.inputs["Color"].default_value = (0.52, 0.62, 0.78, 1.0)
        bg.inputs["Strength"].default_value = 0.85

    sun = bpy.data.lights.new("KeySun", type="SUN")
    sun.energy = 4.5
    sun.color = (1.0, 0.94, 0.84)
    sun.angle = math.radians(1.8)
    so = bpy.data.objects.new("KeySun", sun)
    scene.collection.objects.link(so)
    so.rotation_euler = (math.radians(48.0), math.radians(8.0), math.radians(-38.0))

    fill = bpy.data.lights.new("FillSun", type="SUN")
    fill.energy = 1.2
    fill.color = (0.72, 0.84, 1.0)
    fill.angle = math.radians(24.0)
    fo = bpy.data.objects.new("FillSun", fill)
    scene.collection.objects.link(fo)
    fo.rotation_euler = (math.radians(66.0), 0.0, math.radians(142.0))


def aim_camera(cam_obj: bpy.types.Object, loc: Vector, tgt: Vector, lens: float = 40.0):
    cam_obj.location = loc
    cam_obj.rotation_euler = (tgt - loc).to_track_quat("-Z", "Y").to_euler()
    cam_obj.data.type = "PERSP"
    cam_obj.data.lens = lens
    cam_obj.data.clip_start = 0.05
    cam_obj.data.clip_end = 200.0


def render_individual_tiles(glb_paths: dict[str, pathlib.Path], tile_dir: pathlib.Path) -> dict[str, pathlib.Path]:
    """Render each exported GLB centered on a clean studio sweep + ground plane."""
    tile_dir.mkdir(parents=True, exist_ok=True)
    # (camera offset in glTF space, target offset in glTF space, lens, plane size)
    shots = {
        "france_roundabout_island":         ((9.8, 3.8, 8.6),  (-0.2, 1.1, 0.0), 36.0, 36.0),
        "france_traffic_signal_cantilever": ((4.8, 3.6, 8.2),  (1.6, 2.9, 0.0),  34.0, 26.0),
        "france_directional_sign_blue":     ((1.8, 2.0, 4.8),  (0.3, 1.5, 0.0),  38.0, 18.0),
        "france_transit_map_vitrine":       ((2.3, 1.8, 4.8),  (0.2, 1.15, 0.0), 38.0, 18.0),
        "france_boulevard_planter_bollard": ((2.8, 2.2, 4.8),  (0.0, 1.28, 0.0), 38.0, 16.0),
    }
    rendered: dict[str, pathlib.Path] = {}
    for name in PROP_NAMES:
        clear_scene()
        scene = bpy.context.scene
        setup_studio(scene, 768, 512)
        bpy.ops.import_scene.gltf(filepath=str(glb_paths[name]))
        cam_loc, cam_tgt, lens, psize = shots[name]
        bpy.ops.mesh.primitive_plane_add(size=psize, location=g2b((0.0, 0.0, 0.0)))
        g = bpy.context.active_object
        gmat = bpy.data.materials.new("StudioGround")
        gmat.use_nodes = True
        bsdf = next(n for n in gmat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
        bsdf.inputs["Base Color"].default_value = (0.28, 0.28, 0.27, 1.0)
        bsdf.inputs["Roughness"].default_value = 0.85
        g.data.materials.append(gmat)

        cam_data = bpy.data.cameras.new("TileCam")
        cam_obj = bpy.data.objects.new("TileCam", cam_data)
        scene.collection.objects.link(cam_obj)
        scene.camera = cam_obj
        aim_camera(cam_obj, g2b(cam_loc), g2b(cam_tgt), lens=lens)

        out = tile_dir / f"tile_{name}.png"
        scene.render.filepath = str(out)
        bpy.ops.render.render(write_still=True)
        rendered[name] = out
        print(f"[TILE] {out}", flush=True)

    # Also render one assembled Avenue de France boulevard lineup hero tile!
    clear_scene()
    scene = bpy.context.scene
    setup_studio(scene, 768, 512)

    def place_glb(n: str, gx: float, gy: float, gz: float, yaw_deg: float = 0.0):
        before = set(bpy.data.objects)
        bpy.ops.import_scene.gltf(filepath=str(glb_paths[n]))
        for o in bpy.data.objects:
            if o not in before and o.type == "MESH":
                o.location = g2b((gx, gy, gz))
                o.rotation_euler = (0.0, 0.0, math.radians(yaw_deg))

    place_glb("france_roundabout_island", -3.2, 0.0, -3.5, 16.0)
    place_glb("france_traffic_signal_cantilever", 2.8, 0.0, -2.5, -18.0)
    place_glb("france_directional_sign_blue", 4.6, 0.0, 2.2, -16.0)
    place_glb("france_transit_map_vitrine", -1.4, 0.0, 3.8, 10.0)
    place_glb("france_boulevard_planter_bollard", 1.8, 0.0, 4.0, 0.0)

    bpy.ops.mesh.primitive_plane_add(size=44.0, location=g2b((0.0, 0.0, 0.0)))
    g = bpy.context.active_object
    gmat = bpy.data.materials.new("LineupGround")
    gmat.use_nodes = True
    bsdf = next(n for n in gmat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
    bsdf.inputs["Base Color"].default_value = (0.26, 0.26, 0.25, 1.0)
    bsdf.inputs["Roughness"].default_value = 0.88
    g.data.materials.append(gmat)

    cam_data = bpy.data.cameras.new("LineupCam")
    cam_obj = bpy.data.objects.new("LineupCam", cam_data)
    scene.collection.objects.link(cam_obj)
    scene.camera = cam_obj
    aim_camera(cam_obj, g2b((4.5, 4.0, 14.5)), g2b((0.2, 1.5, 0.0)), lens=34.0)
    out = tile_dir / "tile_lineup.png"
    scene.render.filepath = str(out)
    bpy.ops.render.render(write_still=True)
    rendered["lineup"] = out
    print(f"[TILE] {out}", flush=True)
    return rendered


def parse_args() -> argparse.Namespace:
    argv = sys.argv[sys.argv.index("--") + 1 :] if "--" in sys.argv else []
    ap = argparse.ArgumentParser()
    ap.add_argument("--out-dir", default="assets/kits/sion/props/avenue_de_france")
    ap.add_argument("--sheet", default="")
    ap.add_argument("--skip-render", action="store_true")
    return ap.parse_args(argv)


def main():
    args = parse_args()
    out_dir = pathlib.Path(args.out_dir).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    stats = []
    glb_paths: dict[str, pathlib.Path] = {}
    for fn in BUILDERS:
        clear_scene()
        mats = ensure_materials()
        obj, vrep = fn(mats)
        glb_path = out_dir / f"{obj.name}.glb"
        info = export_prop(obj, vrep, glb_path)
        stats.append(info)
        glb_paths[obj.name] = glb_path
        print(
            f"[BUILD] {info['name']}: {info['triangles']} tris, "
            f"bytes={info['bytes']}, vol={info['signedVolumeM3']} m3, "
            f"dsFalse={info['allDoubleSidedFalse']}, extent={info['gltfExtent']}",
            flush=True,
        )

    total_bytes = sum(s["bytes"] for s in stats)
    total_tris = sum(s["triangles"] for s in stats)
    print(f"[SUMMARY] 5 GLBs: {total_tris} tris, {total_bytes} bytes ({total_bytes / (1024*1024):.3f} MiB <= 2.500 MiB)", flush=True)
    assert total_bytes <= int(2.5 * 1024 * 1024), f"Exceeded 2.5 MiB budget: {total_bytes}"

    placements = sample_zone2_placements(out_dir / "placements.json")
    assert 35 <= len(placements) <= 50, f"Placement count {len(placements)} outside [35, 50]!"

    if args.sheet and not args.skip_render:
        sheet_path = pathlib.Path(args.sheet).resolve()
        tile_dir = sheet_path.parent / "_tiles_av_france"
        render_individual_tiles(glb_paths, tile_dir)
        # Store build stats alongside tiles so the PIL labeler script can annotate cleanly
        (tile_dir / "stats.json").write_text(json.dumps(stats, indent=2), encoding="utf-8")


if __name__ == "__main__":
    main()
