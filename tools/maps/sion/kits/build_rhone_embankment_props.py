"""Reproducible Blender generator for Sion Artist Pass A: `rhone_embankment`.

Photo-matched against 5 real geotagged Sion reference photographs:
  1. passerelle_de_vissigen_bridge.jpg      (LV95 2594755.03, 1120098.92)
  2. rhone_and_passerelle_de_vissigen.jpg   (LV95 2594675.45, 1119677.58)
  3. rhone_and_pont_de_chandoline.jpg       (LV95 2594677.75, 1119662.02)
  4. rhone_river_embankment_sion.jpg        (LV95 2594743.11, 1120286.71)
  5. promenade_du_rhone_bus_stop.jpg        (LV95 2594796.00, 1120251.98)

Exports 12 strictly closed, outward-wound, 2-manifold glTF 2.0 (.glb) assets
under `assets/kits/sion/rhone_embankment/`:
  - rhone_riprap_bank_4m.glb
  - rhone_embankment_parapet_4m.glb
  - rhone_guardrail_barrier_4m.glb
  - rhone_promenade_bench.glb
  - rhone_trash_bin.glb
  - rhone_milepost_sign.glb
  - rhone_promenade_lamp.glb
  - rhone_bus_shelter_4m.glb
  - rhone_bus_stop_totem.glb
  - rhone_refuge_bollard.glb
  - passerelle_vissigen_detail.glb
  - pont_chandoline_pylon_detail.glb

Coordinate convention:
  Authored in glTF / Godot right-handed Y-up space:
    +X = right / along levee / across river span
    +Y = up (ground or waterline at Y = 0.0)
    +Z = outward / river-facing / street-facing normal
  Mapped to Blender Z-up via (x, y, z)_gltf -> (x, -z, y)_bl so glTF export
  with export_yup=True lands back at exact glTF coordinates.

Usage:
  blender --background --factory-startup \
    --python tools/maps/sion/kits/build_rhone_embankment_props.py -- \
    --out-dir assets/kits/sion/rhone_embankment \
    [--preview-dir <dir>]
"""

from __future__ import annotations

import argparse
import json
import math
import random
import sys
from collections import deque
from pathlib import Path
from typing import Sequence

import bmesh
import bpy
from mathutils import Matrix, Vector

# ---------------------------------------------------------------------------
# PBR Semantic Materials (reuses core Sion names + honest bridge/prop finishes)
# Format: name -> (sRGB (r, g, b), metallic, roughness, emission_srgb_or_None, emission_strength)
# ---------------------------------------------------------------------------
MATERIAL_SPECS: dict[
    str, tuple[tuple[float, float, float], float, float, tuple[float, float, float] | None, float]
] = {
    "concrete_slab":      ((0.62, 0.61, 0.58), 0.02, 0.87, None, 0.0),
    "plinth_stone":       ((0.30, 0.29, 0.28), 0.02, 0.91, None, 0.0),
    "stone_trim":         ((0.66, 0.64, 0.59), 0.02, 0.84, None, 0.0),
    "window_glass":       ((0.18, 0.30, 0.34), 0.14, 0.06, None, 0.0),
    "frame_light":        ((0.86, 0.84, 0.79), 0.06, 0.55, None, 0.0),
    "metal_dark":         ((0.14, 0.15, 0.16), 0.74, 0.42, None, 0.0),
    "metal_galv":         ((0.66, 0.69, 0.71), 0.82, 0.34, None, 0.0),
    "arch_steel_white":   ((0.80, 0.82, 0.84), 0.32, 0.38, None, 0.0),
    "bridge_corten":      ((0.31, 0.16, 0.13), 0.42, 0.58, None, 0.0),
    "railing_green_grey": ((0.24, 0.33, 0.29), 0.55, 0.44, None, 0.0),
    "timber_warm":        ((0.56, 0.42, 0.26), 0.00, 0.74, None, 0.0),
    "shelter_bronze":     ((0.20, 0.16, 0.12), 0.52, 0.44, None, 0.0),
    "shelter_roof_sand":  ((0.72, 0.62, 0.44), 0.08, 0.62, None, 0.0),
    "shelter_cream":      ((0.86, 0.83, 0.70), 0.00, 0.66, None, 0.0),
    "swiss_red":          ((0.76, 0.14, 0.14), 0.02, 0.44, None, 0.0),
    "swiss_blue":         ((0.14, 0.36, 0.68), 0.06, 0.46, None, 0.0),
    "swiss_yellow":       ((0.92, 0.72, 0.08), 0.02, 0.46, None, 0.0),
    "marker_orange":      ((0.86, 0.28, 0.08), 0.04, 0.46, None, 0.0),
    "deck_asphalt":       ((0.23, 0.24, 0.25), 0.00, 0.90, None, 0.0),
    "levee_grass":        ((0.24, 0.37, 0.17), 0.00, 0.95, None, 0.0),
    "lamp_glow":          ((1.00, 0.86, 0.60), 0.00, 0.25, (1.00, 0.80, 0.42), 3.6),
    "bridge_under_blue":  ((0.14, 0.44, 0.95), 0.00, 0.28, (0.12, 0.42, 1.00), 1.4),
}


def srgb_to_linear(c: float) -> float:
    return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4


def g2b(v: Sequence[float] | Vector) -> Vector:
    return Vector((float(v[0]), -float(v[2]), float(v[1])))


def b2g(v: Sequence[float] | Vector) -> Vector:
    return Vector((float(v[0]), float(v[2]), -float(v[1])))


def ensure_materials() -> dict[str, bpy.types.Material]:
    mats: dict[str, bpy.types.Material] = {}
    for name, (srgb, metal, rough, em_srgb, em_str) in MATERIAL_SPECS.items():
        mat = bpy.data.materials.get(name)
        if mat is None:
            mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        nt = mat.node_tree
        bsdf = next((n for n in nt.nodes if n.type == "BSDF_PRINCIPLED"), None)
        if bsdf is None:
            nt.nodes.clear()
            out = nt.nodes.new("ShaderNodeOutputMaterial")
            bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
            nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
        lin = (srgb_to_linear(srgb[0]), srgb_to_linear(srgb[1]), srgb_to_linear(srgb[2]), 1.0)
        bsdf.inputs["Base Color"].default_value = lin
        bsdf.inputs["Metallic"].default_value = metal
        bsdf.inputs["Roughness"].default_value = rough
        mat.diffuse_color = lin
        if em_srgb is not None and em_str > 0.0:
            elin = (srgb_to_linear(em_srgb[0]), srgb_to_linear(em_srgb[1]), srgb_to_linear(em_srgb[2]), 1.0)
            if "Emission Color" in bsdf.inputs:
                bsdf.inputs["Emission Color"].default_value = elin
            if "Emission Strength" in bsdf.inputs:
                bsdf.inputs["Emission Strength"].default_value = em_str
        if name == "window_glass":
            if "Alpha" in bsdf.inputs:
                bsdf.inputs["Alpha"].default_value = 0.42
            if "Transmission Weight" in bsdf.inputs:
                bsdf.inputs["Transmission Weight"].default_value = 0.55
            if "Specular IOR Level" in bsdf.inputs:
                bsdf.inputs["Specular IOR Level"].default_value = 0.85
            if hasattr(mat, "blend_method"):
                mat.blend_method = "BLEND"
        mat.use_backface_culling = name != "window_glass"
        mats[name] = mat
    return mats


# ---------------------------------------------------------------------------
# Strict Closed 2-Manifold Mesh Builder (glTF Y-up authoring)
# ---------------------------------------------------------------------------
class SolidBuilder:
    """Builds closed, outward-wound, non-degenerate solids with metric UVs & AO."""

    def __init__(self, name: str, materials: dict[str, bpy.types.Material]) -> None:
        self.name = name
        self.materials = materials
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        self.col_layer = self.bm.loops.layers.color.new("COLOR_0")
        self.mat_names: list[str] = []
        self.mat_idx: dict[str, int] = {}

    def _get_mat_idx(self, mat_name: str) -> int:
        if mat_name not in self.mat_idx:
            if mat_name not in self.materials:
                raise KeyError(f"{self.name}: unknown material '{mat_name}'")
            self.mat_idx[mat_name] = len(self.mat_names)
            self.mat_names.append(mat_name)
        return self.mat_idx[mat_name]

    @staticmethod
    def _face_basis_g(normal: Vector) -> tuple[Vector, Vector]:
        n = normal.normalized()
        if abs(n.y) < 0.88:
            b = Vector((0.0, 1.0, 0.0))
            b = (b - n * b.dot(n)).normalized()
            t = b.cross(n).normalized()
        else:
            t = Vector((1.0, 0.0, 0.0))
            t = (t - n * t.dot(n)).normalized()
            b = n.cross(t).normalized()
        if t.cross(b).dot(n) < 0.0:
            t = -t
        return t, b

    def _add_face_g(
        self,
        pts_g: Sequence[Vector],
        mat_name: str,
        *,
        ao: float = 0.94,
        smooth: bool = False,
        unit_uv: bool = False,
    ) -> bmesh.types.BMFace:
        n_pts = len(pts_g)
        normal = Vector((0.0, 0.0, 0.0))
        p0 = pts_g[0]
        for i in range(1, n_pts - 1):
            normal += (pts_g[i] - p0).cross(pts_g[i + 1] - p0)
        if normal.length_squared < 1e-16:
            raise ValueError(f"{self.name}: degenerate polygon on material {mat_name}")
        normal.normalize()
        verts = [self.bm.verts.new(g2b(p)) for p in pts_g]
        face = self.bm.faces.new(verts)
        face.material_index = self._get_mat_idx(mat_name)
        face.smooth = smooth
        t, b = self._face_basis_g(normal)
        coords = [(p.dot(t), p.dot(b)) for p in pts_g]
        if unit_uv:
            us = [c[0] for c in coords]
            vs = [c[1] for c in coords]
            du = max(max(us) - min(us), 1e-6)
            dv = max(max(vs) - min(vs), 1e-6)
            u0, v0 = min(us), min(vs)
            for loop, (u, v) in zip(face.loops, coords):
                loop[self.uv_layer].uv = ((u - u0) / du, (v - v0) / dv)
        else:
            for loop, (u, v) in zip(face.loops, coords):
                loop[self.uv_layer].uv = (u, v)
        c = max(0.35, min(1.0, ao))
        for loop in face.loops:
            loop[self.col_layer] = (1.0, 1.0, c, 1.0)
        return face

    def add_box(
        self,
        x0: float,
        x1: float,
        y0: float,
        y1: float,
        z0: float,
        z1: float,
        mat: str,
        *,
        face_mats: dict[str, str] | None = None,
        ao: float = 0.94,
        unit_uv_faces: Sequence[str] = (),
    ) -> list[bmesh.types.BMFace]:
        if x1 <= x0 + 1e-5 or y1 <= y0 + 1e-5 or z1 <= z0 + 1e-5:
            return []
        fm = face_mats or {}
        uset = set(unit_uv_faces)
        p = [
            Vector((x0, y0, z0)),  # 0
            Vector((x1, y0, z0)),  # 1
            Vector((x1, y1, z0)),  # 2
            Vector((x0, y1, z0)),  # 3
            Vector((x0, y0, z1)),  # 4
            Vector((x1, y0, z1)),  # 5
            Vector((x1, y1, z1)),  # 6
            Vector((x0, y1, z1)),  # 7
        ]
        # Every face wound CCW when viewed from outside in right-handed glTF space
        quads = [
            ("+z", (p[4], p[5], p[6], p[7]), ao),
            ("-z", (p[1], p[0], p[3], p[2]), ao * 0.94),
            ("+x", (p[5], p[1], p[2], p[6]), ao * 0.90),
            ("-x", (p[0], p[4], p[7], p[3]), ao * 0.90),
            ("+y", (p[7], p[6], p[2], p[3]), min(1.0, ao * 1.04)),
            ("-y", (p[0], p[1], p[5], p[4]), ao * 0.78),
        ]
        # Deduplicate vertices per shell so the box is a closed 2-manifold shell!
        verts = [self.bm.verts.new(g2b(pt)) for pt in p]
        idx_quads = [
            ("+z", (4, 5, 6, 7), ao),
            ("-z", (1, 0, 3, 2), ao * 0.94),
            ("+x", (5, 1, 2, 6), ao * 0.90),
            ("-x", (0, 4, 7, 3), ao * 0.90),
            ("+y", (7, 6, 2, 3), min(1.0, ao * 1.04)),
            ("-y", (0, 1, 5, 4), ao * 0.78),
        ]
        faces = []
        for key, idxs, fao in idx_quads:
            pts_g = [p[i] for i in idxs]
            fverts = [verts[i] for i in idxs]
            face = self.bm.faces.new(fverts)
            m = fm.get(key, mat)
            face.material_index = self._get_mat_idx(m)
            face.smooth = False
            n = (pts_g[1] - pts_g[0]).cross(pts_g[2] - pts_g[0]).normalized()
            t, b = self._face_basis_g(n)
            coords = [(pt.dot(t), pt.dot(b)) for pt in pts_g]
            if key in uset:
                us = [c[0] for c in coords]
                vs = [c[1] for c in coords]
                du = max(max(us) - min(us), 1e-6)
                dv = max(max(vs) - min(vs), 1e-6)
                u0, v0 = min(us), min(vs)
                for loop, (u, v) in zip(face.loops, coords):
                    loop[self.uv_layer].uv = ((u - u0) / du, (v - v0) / dv)
            else:
                for loop, (u, v) in zip(face.loops, coords):
                    loop[self.uv_layer].uv = (u, v)
            c = max(0.35, min(1.0, fao))
            for loop in face.loops:
                loop[self.col_layer] = (1.0, 1.0, c, 1.0)
            faces.append(face)
        return faces

    def add_prism_yz(
        self,
        profile_yz: Sequence[tuple[float, float]],
        x0: float,
        x1: float,
        mat: str,
        *,
        ao: float = 0.94,
        side_mats: Sequence[str] | None = None,
        cap_mat: str | None = None,
    ) -> None:
        """Extrude a 2D (y, z) polygon along X from x0 to x1 as a closed 2-manifold shell."""
        pts = list(profile_yz)
        n = len(pts)
        # Ensure positive signed area in (z, y) plane so +X face is outward
        # Using right-hand rule: +X x +Y = +Z -> in (y, z), CCW wrt +X has cross(dy, dz) > 0?
        # Check: v0=(x1,y0,z0), v1=(x1,y1,z1), v2=(x1,y2,z2):
        # (v1-v0)x(v2-v0) has X component (y1-y0)(z2-z0) - (z1-z0)(y2-y0).
        area2 = sum(
            pts[i][0] * pts[(i + 1) % n][1] - pts[(i + 1) % n][0] * pts[i][1] for i in range(n)
        )
        if area2 < 0.0:
            pts.reverse()
        p_l = [Vector((x0, y, z)) for (y, z) in pts]
        p_r = [Vector((x1, y, z)) for (y, z) in pts]
        v_l = [self.bm.verts.new(g2b(p)) for p in p_l]
        v_r = [self.bm.verts.new(g2b(p)) for p in p_r]
        self._finish_closed_ring(v_l, v_r, p_l, p_r, mat, cap_mat=cap_mat, side_mats=side_mats, ao=ao)

    def add_prism_xy(
        self,
        profile_xy: Sequence[tuple[float, float]],
        z0: float,
        z1: float,
        mat: str,
        *,
        ao: float = 0.94,
        side_mats: Sequence[str] | None = None,
        cap_mat: str | None = None,
    ) -> None:
        pts = list(profile_xy)
        n = len(pts)
        area2 = sum(
            pts[i][0] * pts[(i + 1) % n][1] - pts[(i + 1) % n][0] * pts[i][1] for i in range(n)
        )
        if area2 < 0.0:
            pts.reverse()
        p_b = [Vector((x, y, z0)) for (x, y) in pts]
        p_f = [Vector((x, y, z1)) for (x, y) in pts]
        v_b = [self.bm.verts.new(g2b(p)) for p in p_b]
        v_f = [self.bm.verts.new(g2b(p)) for p in p_f]
        self._finish_closed_ring(v_b, v_f, p_b, p_f, mat, cap_mat=cap_mat, side_mats=side_mats, ao=ao)

    def add_prism_xz(
        self,
        profile_xz: Sequence[tuple[float, float]],
        y0: float,
        y1: float,
        mat: str,
        *,
        ao: float = 0.94,
        side_mats: Sequence[str] | None = None,
        cap_mat: str | None = None,
    ) -> None:
        pts = list(profile_xz)
        n = len(pts)
        # Positive +Y normal needs (x1-x0)(z2-z0) - (z1-z0)(x2-x0) < 0 (since X x Z = -Y)
        area2 = sum(
            pts[i][0] * pts[(i + 1) % n][1] - pts[(i + 1) % n][0] * pts[i][1] for i in range(n)
        )
        if area2 > 0.0:
            pts.reverse()
        p_bot = [Vector((x, y0, z)) for (x, z) in pts]
        p_top = [Vector((x, y1, z)) for (x, z) in pts]
        v_bot = [self.bm.verts.new(g2b(p)) for p in p_bot]
        v_top = [self.bm.verts.new(g2b(p)) for p in p_top]
        self._finish_closed_ring(v_bot, v_top, p_bot, p_top, mat, cap_mat=cap_mat, side_mats=side_mats, ao=ao)

    def add_cylinder(
        self,
        p0: Sequence[float] | Vector,
        p1: Sequence[float] | Vector,
        r0: float,
        r1: float | None = None,
        segments: int = 10,
        mat: str = "metal_galv",
        *,
        ao: float = 0.94,
        smooth: bool = True,
        cap_mat: str | None = None,
    ) -> None:
        """Closed tapered cylinder/rod connecting p0 -> p1 in glTF space."""
        a = Vector(p0)
        b = Vector(p1)
        rb = r0 if r1 is None else r1
        axis = b - a
        length = axis.length
        if length < 1e-5:
            return
        d = axis / length
        ref = Vector((0.0, 1.0, 0.0)) if abs(d.y) < 0.92 else Vector((1.0, 0.0, 0.0))
        u = ref.cross(d).normalized()
        v = d.cross(u).normalized()
        ring0_p: list[Vector] = []
        ring1_p: list[Vector] = []
        for i in range(segments):
            ang = 2.0 * math.pi * i / segments
            ca, sa = math.cos(ang), math.sin(ang)
            off = u * ca + v * sa
            ring0_p.append(a + off * r0)
            ring1_p.append(b + off * rb)
        v0 = [self.bm.verts.new(g2b(p)) for p in ring0_p]
        v1 = [self.bm.verts.new(g2b(p)) for p in ring1_p]
        self._finish_closed_ring(v0, v1, ring0_p, ring1_p, mat, cap_mat=cap_mat, ao=ao, smooth=smooth)

    def add_tube_rings(
        self,
        rings: Sequence[Sequence[Vector]],
        mat: str,
        *,
        ao: float = 0.94,
        smooth: bool = False,
        cap_mat: str | None = None,
    ) -> None:
        """Sweep a closed multi-ring tube (e.g., curved steel arch rib) with end caps."""
        n_rings = len(rings)
        if n_rings < 2:
            return
        n_seg = len(rings[0])
        v_rings = [[self.bm.verts.new(g2b(p)) for p in r] for r in rings]
        cm = cap_mat or mat
        c_start = sum(rings[0], Vector((0, 0, 0))) / n_seg
        c_end = sum(rings[-1], Vector((0, 0, 0))) / n_seg
        dir_start = (rings[1][0] - rings[0][0]).normalized()
        n0 = (rings[0][1] - rings[0][0]).cross(rings[0][2] - rings[0][0])
        flip = n0.dot(dir_start) < 0.0

        def make_face(fverts: list[bmesh.types.BMVert], fpts: list[Vector], mname: str, sm: bool, fao: float) -> None:
            f = self.bm.faces.new(fverts)
            f.material_index = self._get_mat_idx(mname)
            f.smooth = sm
            nrm = Vector((0, 0, 0))
            for k in range(1, len(fpts) - 1):
                nrm += (fpts[k] - fpts[0]).cross(fpts[k + 1] - fpts[0])
            if nrm.length_squared < 1e-16:
                raise ValueError(f"{self.name}: degenerate swept face on {mname}")
            nrm.normalize()
            t, b = self._face_basis_g(nrm)
            c = max(0.35, min(1.0, fao))
            for lp, pt in zip(f.loops, fpts):
                lp[self.uv_layer].uv = (pt.dot(t), pt.dot(b))
                lp[self.col_layer] = (1.0, 1.0, c, 1.0)

        # Start cap (outward normal opposite dir_start)
        if flip:
            make_face(v_rings[0], list(rings[0]), cm, False, ao * 0.85)
            make_face(list(reversed(v_rings[-1])), list(reversed(rings[-1])), cm, False, ao * 0.85)
        else:
            make_face(list(reversed(v_rings[0])), list(reversed(rings[0])), cm, False, ao * 0.85)
            make_face(v_rings[-1], list(rings[-1]), cm, False, ao * 0.85)

        for r in range(n_rings - 1):
            for i in range(n_seg):
                j = (i + 1) % n_seg
                if flip:
                    fv = [v_rings[r][j], v_rings[r][i], v_rings[r + 1][i], v_rings[r + 1][j]]
                    fp = [rings[r][j], rings[r][i], rings[r + 1][i], rings[r + 1][j]]
                else:
                    fv = [v_rings[r][i], v_rings[r][j], v_rings[r + 1][j], v_rings[r + 1][i]]
                    fp = [rings[r][i], rings[r][j], rings[r + 1][j], rings[r + 1][i]]
                make_face(fv, fp, mat, smooth, ao)

    def add_boulder(
        self,
        center: Vector,
        rx: float,
        ry: float,
        rz: float,
        seed: int,
        mat: str = "plinth_stone",
        *,
        ao: float = 0.86,
        subdivisions: int = 1,
    ) -> None:
        """Add an angular faceted Alpine granite/gneiss riprap boulder (strictly closed 2-manifold)."""
        rng = random.Random(seed)
        tmp = bmesh.new()
        bmesh.ops.create_icosphere(tmp, subdivisions=subdivisions, radius=1.0)
        rot = Matrix.Rotation(rng.uniform(0.0, 2.0 * math.pi), 3, "Y") @ Matrix.Rotation(
            rng.uniform(-0.45, 0.45), 3, "X"
        )
        # Anisotropic facet wobble for crisp angular Swiss riprap look
        vmap: dict[int, bmesh.types.BMVert] = {}
        pmap: dict[int, Vector] = {}
        for tv in tmp.verts:
            p = Vector(tv.co)
            wob = 1.0 + rng.uniform(-0.24, 0.22)
            # Slightly flatten underside so rocks bed naturally into the levee slope
            if p.y < -0.35:
                p.y *= 0.65
            p = Vector((p.x * rx * wob, p.y * ry * wob, p.z * rz * wob))
            p = rot @ p + center
            vmap[tv.index] = self.bm.verts.new(g2b(p))
            pmap[tv.index] = p
        for tf in tmp.faces:
            fverts = [vmap[v.index] for v in tf.verts]
            fpts = [pmap[v.index] for v in tf.verts]
            # Ensure outward orientation relative to boulder center
            c_face = sum(fpts, Vector((0, 0, 0))) / len(fpts)
            nrm = (fpts[1] - fpts[0]).cross(fpts[2] - fpts[0])
            if nrm.dot(c_face - center) < 0.0:
                fverts.reverse()
                fpts.reverse()
                nrm = -nrm
            nrm.normalize()
            face = self.bm.faces.new(fverts)
            face.material_index = self._get_mat_idx(mat)
            face.smooth = False
            t, b = self._face_basis_g(nrm)
            ao_f = max(0.55, min(1.0, ao * (0.86 + 0.18 * nrm.y)))
            for lp, pt in zip(face.loops, fpts):
                lp[self.uv_layer].uv = (pt.dot(t), pt.dot(b))
                lp[self.col_layer] = (1.0, 1.0, ao_f, 1.0)
        tmp.free()

    def _finish_closed_ring(
        self,
        v0: list[bmesh.types.BMVert],
        v1: list[bmesh.types.BMVert],
        p0: list[Vector],
        p1: list[Vector],
        mat: str,
        *,
        cap_mat: str | None = None,
        side_mats: Sequence[str] | None = None,
        ao: float = 0.94,
        smooth: bool = False,
    ) -> None:
        n = len(v0)
        cm = cap_mat or mat
        # Determine ring orientation using Newell's area-weighted polygon normal
        # (exact even for concave or collinear-edge cap polygons!)
        axis = sum(p1, Vector((0, 0, 0))) / n - sum(p0, Vector((0, 0, 0))) / n
        f_n = Vector((0.0, 0.0, 0.0))
        for i in range(n):
            a = p1[i]
            b = p1[(i + 1) % n]
            f_n.x += (a.y - b.y) * (a.z + b.z)
            f_n.y += (a.z - b.z) * (a.x + b.x)
            f_n.z += (a.x - b.x) * (a.y + b.y)
        flip = f_n.dot(axis) < 0.0

        def assign_face(fv: list[bmesh.types.BMVert], fp: list[Vector], mname: str, sm: bool, fao: float) -> None:
            face = self.bm.faces.new(fv)
            face.material_index = self._get_mat_idx(mname)
            face.smooth = sm
            nrm = Vector((0, 0, 0))
            for k in range(1, len(fp) - 1):
                nrm += (fp[k] - fp[0]).cross(fp[k + 1] - fp[0])
            if nrm.length_squared < 1e-16:
                raise ValueError(f"{self.name}: degenerate face on material {mname}")
            nrm.normalize()
            t, b = self._face_basis_g(nrm)
            c = max(0.35, min(1.0, fao))
            for lp, pt in zip(face.loops, fp):
                lp[self.uv_layer].uv = (pt.dot(t), pt.dot(b))
                lp[self.col_layer] = (1.0, 1.0, c, 1.0)

        if flip:
            assign_face(v0, p0, cm, False, ao * 0.85)
            assign_face(list(reversed(v1)), list(reversed(p1)), cm, False, ao * 0.98)
            for i in range(n):
                j = (i + 1) % n
                sm = side_mats[i] if side_mats is not None else mat
                assign_face([v0[j], v0[i], v1[i], v1[j]], [p0[j], p0[i], p1[i], p1[j]], sm, smooth, ao)
        else:
            assign_face(list(reversed(v0)), list(reversed(p0)), cm, False, ao * 0.85)
            assign_face(v1, p1, cm, False, ao * 0.98)
            for i in range(n):
                j = (i + 1) % n
                sm = side_mats[i] if side_mats is not None else mat
                assign_face([v0[i], v0[j], v1[j], v1[i]], [p0[i], p0[j], p1[j], p1[i]], sm, smooth, ao)

    def finish(self) -> tuple[bpy.types.Object, dict]:
        # Strict validation: outward shell volume, 0 degenerates, 0 non-manifold edges!
        self.bm.verts.ensure_lookup_table()
        self.bm.edges.ensure_lookup_table()
        self.bm.faces.ensure_lookup_table()
        self.bm.normal_update()

        degen = 0
        for f in self.bm.faces:
            if f.calc_area() < 1e-8:
                degen += 1
        non_manifold = sum(1 for e in self.bm.edges if len(e.link_faces) != 2)

        # Verify each connected shell has strictly positive signed volume (outward winding)
        visited: set[int] = set()
        inverted_shells = 0
        shell_count = 0
        for f in self.bm.faces:
            if f.index in visited:
                continue
            shell_count += 1
            comp: list[bmesh.types.BMFace] = []
            q: deque[bmesh.types.BMFace] = deque([f])
            visited.add(f.index)
            while q:
                cur = q.popleft()
                comp.append(cur)
                for e in cur.edges:
                    for nf in e.link_faces:
                        if nf.index not in visited:
                            visited.add(nf.index)
                            q.append(nf)
            # Signed volume of closed triangulated fan
            vol6 = 0.0
            for cf in comp:
                vs = [v.co for v in cf.verts]
                v0 = vs[0]
                for i in range(1, len(vs) - 1):
                    vol6 += v0.dot(vs[i].cross(vs[i + 1]))
            if vol6 < 0.0:
                inverted_shells += 1
                # Auto-report failure rather than silently hiding a bug
        if degen > 0 or non_manifold > 0 or inverted_shells > 0:
            raise RuntimeError(
                f"AUDIT FAILED for {self.name}: degen={degen}, "
                f"non_manifold={non_manifold}, inverted_shells={inverted_shells}"
            )

        bmesh.ops.triangulate(self.bm, faces=self.bm.faces[:])
        tris = len(self.bm.faces)
        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for mname in self.mat_names:
            mesh.materials.append(self.materials[mname])

        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.scene.collection.objects.link(obj)

        # Bounds in glTF space
        gpts = [b2g(v.co) for v in mesh.vertices]
        mn = [round(min(p[i] for p in gpts), 3) for i in range(3)]
        mx = [round(max(p[i] for p in gpts), 3) for i in range(3)]
        stats = {
            "name": self.name,
            "tris": tris,
            "shells": shell_count,
            "degen": degen,
            "non_manifold": non_manifold,
            "inverted_shells": inverted_shells,
            "materials": list(self.mat_names),
            "bounds_min_gltf": mn,
            "bounds_max_gltf": mx,
        }
        return obj, stats


# ---------------------------------------------------------------------------
# 1. Tileable Swiss Rhône Riprap Embankment (4.0 m)
# ---------------------------------------------------------------------------
def build_riprap_bank_4m(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """4.0 m tileable levee slope + angular Valais boulder riprap toe.
    Waterline sits at Y=0.0, front river toe at Z=+2.10, crest at Z=-1.60, Y=1.95."""
    sb = SolidBuilder("rhone_riprap_bank_4m", mats)
    # Sloped grassy levee earthen prism (seamless X in [-2.0, +2.0])
    prof = [
        (-0.55, 2.25),
        (-0.55, -2.10),
        (1.95, -2.10),
        (1.95, -0.95),
        (1.30, 0.25),
        (0.55, 1.35),
        (-0.08, 2.15),
    ]
    side_mats = [
        "plinth_stone",
        "plinth_stone",
        "levee_grass",
        "levee_grass",
        "levee_grass",
        "plinth_stone",
        "plinth_stone",
    ]
    sb.add_prism_yz(prof, -2.0, 2.0, "levee_grass", side_mats=side_mats, cap_mat="plinth_stone", ao=0.92)

    # Angular granite/gneiss armor boulders tightly packed along the waterline toe
    # (Authentic dense Valais riprap blanket without pale polka-dot stones.)
    rng = random.Random(4701)
    rows = [
        (1.92, 0.02, 8, 0.36, 0.30, 0.32),
        (1.42, 0.38, 8, 0.38, 0.29, 0.33),
        (0.92, 0.78, 7, 0.37, 0.28, 0.32),
        (0.46, 1.12, 6, 0.35, 0.26, 0.30),
    ]
    seed_i = 100
    for r_idx, (z_base, y_base, count, rx, ry, rz) in enumerate(rows):
        for i in range(count):
            t = (i + 0.5) / count
            x = -1.90 + t * 3.80 + rng.uniform(-0.10, 0.10)
            x = max(-1.74, min(1.74, x))
            z = z_base + rng.uniform(-0.12, 0.12)
            y = y_base + rng.uniform(-0.06, 0.07)
            ao_var = rng.uniform(0.70, 0.98)
            mat = "plinth_stone"
            sb.add_boulder(
                Vector((x, y, z)),
                rx * rng.uniform(0.88, 1.22),
                ry * rng.uniform(0.84, 1.18),
                rz * rng.uniform(0.88, 1.20),
                seed=seed_i,
                mat=mat,
                ao=ao_var,
                subdivisions=1,
            )
            seed_i += 1
    return sb.finish()


# ---------------------------------------------------------------------------
# 2. Tileable Levee Stone Parapet + Green-Grey Steel Guardrail (4.0 m)
#    (Matches left bank of rhone_and_pont_de_chandoline.jpg!)
# ---------------------------------------------------------------------------
def build_embankment_parapet_4m(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("rhone_embankment_parapet_4m", mats)
    # Stone levee retaining wall base (with -0.45m footing skirt)
    sb.add_box(-2.0, 2.0, -0.45, 0.62, -0.22, 0.22, "plinth_stone", ao=0.88)
    # Subtle coursed ashlar relief stone blocks along outer (+Z) face (natural AO variation)
    rng_w = random.Random(4702)
    for row_i, (y0, y1) in enumerate(((0.02, 0.28), (0.31, 0.58))):
        off = 0.25 if row_i % 2 else 0.0
        for bx in (-1.96 + off, -1.16 + off, -0.36 + off, 0.44 + off, 1.24 + off):
            x0 = max(-1.99, bx)
            x1 = min(1.99, bx + 0.72)
            if x1 - x0 > 0.12:
                m = "plinth_stone" if rng_w.random() < 0.55 else "concrete_slab"
                ao_b = rng_w.uniform(0.76, 0.94)
                sb.add_box(x0, x1, y0, y1, 0.221, 0.255, m, ao=ao_b)
    # Chamfered precast concrete coping cap
    cap_prof = [
        (0.62, -0.26),
        (0.71, -0.26),
        (0.73, -0.22),
        (0.73, 0.24),
        (0.70, 0.27),
        (0.62, 0.27),
    ]
    sb.add_prism_yz(cap_prof, -2.0, 2.0, "concrete_slab", ao=0.96)
    # Green-grey painted Swiss steel riverside fence on top (Y=0.73 -> 1.72)
    rail_mat = "railing_green_grey"
    for px in (-1.85, -0.62, 0.62, 1.85):
        # Bolted base flange
        sb.add_box(px - 0.055, px + 0.055, 0.731, 0.748, -0.06, 0.06, "metal_dark", ao=0.84)
        # Vertical square post
        sb.add_box(px - 0.024, px + 0.024, 0.749, 1.70, -0.024, 0.024, rail_mat, ao=0.92)
    # Top continuous flat handrail, mid rail, and lower safety rail
    sb.add_box(-2.0, 2.0, 1.701, 1.742, -0.036, 0.036, rail_mat, ao=0.95)
    sb.add_box(-2.0, 2.0, 1.28, 1.315, -0.018, 0.018, rail_mat, ao=0.92)
    sb.add_box(-2.0, 2.0, 0.90, 0.930, -0.016, 0.016, rail_mat, ao=0.90)
    # Intermediate vertical pickets every 0.31 m (lean 1-box bars)
    for k in range(13):
        bx = -1.92 + k * 0.32
        if min(abs(bx - p) for p in (-1.85, -0.62, 0.62, 1.85)) > 0.11:
            sb.add_box(bx - 0.008, bx + 0.008, 0.932, 1.699, -0.008, 0.008, rail_mat, ao=0.90)
    return sb.finish()


# ---------------------------------------------------------------------------
# 3. Tileable Promenade / Bicycle Barrier Guardrail (4.0 m)
# ---------------------------------------------------------------------------
def build_guardrail_barrier_4m(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("rhone_guardrail_barrier_4m", mats)
    for px in (-1.50, 0.0, 1.50):
        # Concrete collar footing
        sb.add_cylinder((px, -0.10, 0.0), (px, 0.06, 0.0), 0.10, 0.09, segments=8, mat="concrete_slab", ao=0.86, smooth=False)
        # Galvanized steel post
        sb.add_cylinder((px, 0.062, 0.0), (px, 1.06, 0.0), 0.032, 0.032, segments=8, mat="metal_galv", ao=0.94, smooth=True)
        # Subtle dark cap ring
        sb.add_cylinder((px, 1.062, 0.0), (px, 1.095, 0.0), 0.038, 0.034, segments=8, mat="metal_dark", ao=0.88, smooth=False)
    # Rounded top handrail, mid bicycle deflector bar, low horizontal tension rail
    sb.add_cylinder((-2.0, 1.02, 0.042), (2.0, 1.02, 0.042), 0.026, 0.026, segments=8, mat="metal_galv", ao=0.96, smooth=True)
    sb.add_cylinder((-2.0, 0.68, 0.036), (2.0, 0.68, 0.036), 0.018, 0.018, segments=8, mat="metal_dark", ao=0.90, smooth=True)
    sb.add_cylinder((-2.0, 0.34, 0.036), (2.0, 0.34, 0.036), 0.016, 0.016, segments=8, mat="metal_galv", ao=0.88, smooth=True)
    # Stand-off bracket stubs connecting rails to posts
    for px in (-1.50, 0.0, 1.50):
        sb.add_box(px - 0.014, px + 0.014, 1.005, 1.035, 0.008, 0.036, "metal_dark", ao=0.86)
        sb.add_box(px - 0.014, px + 0.014, 0.665, 0.695, 0.008, 0.032, "metal_dark", ao=0.84)
        sb.add_box(px - 0.014, px + 0.014, 0.325, 0.355, 0.008, 0.032, "metal_dark", ao=0.84)
    return sb.finish()


# ---------------------------------------------------------------------------
# 4. Promenade du Rhône Bench (1.80 m)
# ---------------------------------------------------------------------------
def build_promenade_bench(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("rhone_promenade_bench", mats)
    # Two contoured dark cast-steel leg frames
    leg_prof = [
        (0.0, -0.27),
        (0.0, 0.27),
        (0.045, 0.27),
        (0.06, 0.20),
        (0.42, 0.20),
        (0.44, -0.18),
        (0.84, -0.26),
        (0.86, -0.32),
        (0.40, -0.24),
        (0.045, -0.27),
    ]
    for lx in (-0.72, 0.72):
        sb.add_prism_yz(leg_prof, lx - 0.025, lx + 0.025, "metal_dark", ao=0.88)
        # Bolted foot pads
        sb.add_box(lx - 0.055, lx + 0.055, 0.0, 0.016, 0.19, 0.30, "metal_dark", ao=0.80)
        sb.add_box(lx - 0.055, lx + 0.055, 0.0, 0.016, -0.30, -0.19, "metal_dark", ao=0.80)
    # Central under-seat stiffening rail
    sb.add_box(-0.694, 0.694, 0.34, 0.38, -0.02, 0.02, "metal_dark", ao=0.84)
    # 5 warm timber seat slats
    for i in range(5):
        zc = -0.14 + i * 0.088
        sb.add_box(-0.90, 0.90, 0.442, 0.478, zc - 0.036, zc + 0.036, "timber_warm", ao=0.95)
    # 3 slightly angled backrest timber slats
    for i in range(3):
        yc = 0.56 + i * 0.12
        zc = -0.205 - i * 0.024
        sb.add_box(-0.90, 0.90, yc - 0.042, yc + 0.042, zc - 0.018, zc + 0.018, "timber_warm", ao=0.96)
    return sb.finish()


# ---------------------------------------------------------------------------
# 5. Swiss Cylindrical Pole-Mounted Trash Bin
#    (Matches promenade_du_rhone_bus_stop.jpg right edge!)
# ---------------------------------------------------------------------------
def build_trash_bin(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("rhone_trash_bin", mats)
    # Concrete ground pad & mounting post
    sb.add_cylinder((0.0, 0.0, 0.0), (0.0, 0.04, 0.0), 0.14, 0.13, segments=10, mat="concrete_slab", ao=0.88, smooth=False)
    sb.add_cylinder((0.0, 0.042, 0.0), (0.0, 1.04, 0.0), 0.032, 0.032, segments=10, mat="metal_galv", ao=0.92, smooth=True)
    # Bracket collars to bin drum (mounted forward along +Z)
    sb.add_box(-0.022, 0.022, 0.34, 0.38, 0.032, 0.11, "metal_dark", ao=0.84)
    sb.add_box(-0.022, 0.022, 0.72, 0.76, 0.032, 0.11, "metal_dark", ao=0.84)
    # Lower drum body (light pale grey molded housing)
    sb.add_cylinder((0.0, 0.28, 0.27), (0.0, 0.74, 0.27), 0.17, 0.19, segments=12, mat="frame_light", ao=0.95, smooth=True)
    # Bottom dark latch band
    sb.add_cylinder((0.0, 0.24, 0.27), (0.0, 0.278, 0.27), 0.165, 0.17, segments=12, mat="metal_dark", ao=0.82, smooth=True)
    # Mid dark green/grey accent band
    sb.add_cylinder((0.0, 0.62, 0.27), (0.0, 0.66, 0.27), 0.189, 0.191, segments=12, mat="railing_green_grey", ao=0.90, smooth=True)
    # Rounded hooded cap (stepped cylinders forming clean Swiss bin crown)
    sb.add_cylinder((0.0, 0.742, 0.27), (0.0, 0.90, 0.27), 0.192, 0.186, segments=12, mat="frame_light", ao=0.96, smooth=True)
    sb.add_cylinder((0.0, 0.902, 0.27), (0.0, 0.97, 0.27), 0.184, 0.115, segments=12, mat="frame_light", ao=0.98, smooth=True)
    # Recessed dark front aperture plate
    sb.add_box(-0.105, 0.105, 0.745, 0.875, 0.445, 0.468, "metal_dark", ao=0.72)
    return sb.finish()


# ---------------------------------------------------------------------------
# 6. Swiss River Levee Milepost & Marker Sign
#    (Matches right-bank orange marker in rhone_and_passerelle_de_vissigen.jpg)
# ---------------------------------------------------------------------------
def build_milepost_sign(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("rhone_milepost_sign", mats)
    # Chamfered concrete footing
    sb.add_box(-0.12, 0.12, 0.0, 0.10, -0.12, 0.12, "concrete_slab", ao=0.88)
    # Galvanized tubular post (2.15 m tall)
    sb.add_cylinder((0.0, 0.102, 0.0), (0.0, 2.15, 0.0), 0.032, 0.032, segments=10, mat="metal_galv", ao=0.94, smooth=True)
    sb.add_cylinder((0.0, 2.152, 0.0), (0.0, 2.19, 0.0), 0.036, 0.032, segments=10, mat="metal_dark", ao=0.86, smooth=False)
    # Lower white Swiss levee km plaque (clean double-sided plate with metal frame)
    sb.add_box(-0.14, 0.14, 1.38, 1.62, -0.048, -0.033, "frame_light", ao=0.96)
    sb.add_box(-0.14, 0.14, 1.38, 1.62, 0.033, 0.048, "frame_light", ao=0.96)
    sb.add_box(-0.145, 0.145, 1.375, 1.625, -0.032, 0.032, "metal_galv", ao=0.90)
    # Iconic bright orange/red river-levee marker blade at top
    blade_prof = [
        (-0.24, -0.085),
        (0.20, -0.085),
        (0.32, 0.0),
        (0.20, 0.085),
        (-0.24, 0.085),
    ]
    sb.add_prism_xy(
        [(x, y + 1.94) for (x, y) in blade_prof],
        0.034,
        0.056,
        "marker_orange",
        ao=0.96,
    )
    sb.add_box(-0.08, 0.08, 1.88, 2.00, -0.032, 0.032, "metal_dark", ao=0.86)
    return sb.finish()


# ---------------------------------------------------------------------------
# 7. Contemporary Swiss Promenade Lamp Post (4.25 m)
# ---------------------------------------------------------------------------
def build_promenade_lamp(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("rhone_promenade_lamp", mats)
    # Concrete base collar
    sb.add_cylinder((0.0, 0.0, 0.0), (0.0, 0.18, 0.0), 0.16, 0.14, segments=10, mat="concrete_slab", ao=0.88, smooth=False)
    # Dark anthracite tapered shaft
    sb.add_cylinder((0.0, 0.182, 0.0), (0.0, 1.15, 0.0), 0.078, 0.068, segments=10, mat="metal_dark", ao=0.92, smooth=True)
    sb.add_cylinder((0.0, 1.152, 0.0), (0.0, 4.10, 0.0), 0.066, 0.044, segments=10, mat="metal_dark", ao=0.94, smooth=True)
    # Maintenance hatch panel
    sb.add_box(-0.032, 0.032, 0.45, 0.82, 0.068, 0.082, "metal_galv", ao=0.86)
    # Angled cantilevered mast arm toward +Z
    sb.add_cylinder((0.0, 3.96, 0.0), (0.0, 4.24, 0.72), 0.032, 0.024, segments=8, mat="metal_dark", ao=0.92, smooth=True)
    # Sleek flat LED luminaire housing
    sb.add_box(-0.14, 0.14, 4.18, 4.26, 0.56, 1.06, "metal_dark", ao=0.95)
    sb.add_box(-0.10, 0.10, 4.158, 4.179, 0.62, 1.00, "lamp_glow", ao=1.0)
    return sb.finish()


# ---------------------------------------------------------------------------
# 8. Promenade du Rhône Bus Shelter (4.40 m x 1.80 m x 2.50 m)
#    (Direct photo-match to promenade_du_rhone_bus_stop.jpg!)
# ---------------------------------------------------------------------------
def build_bus_shelter_4m(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("rhone_bus_shelter_4m", mats)
    # Poured concrete plinth curb pad (shelter sits cleanly on it)
    sb.add_box(-2.30, 2.30, 0.0, 0.12, -0.98, 0.92, "concrete_slab", ao=0.92)

    # Structural corner & intermediate dark espresso-bronze steel stanchions
    x_posts = [-2.16, -1.08, 0.0, 1.08, 2.16]
    y_bot, y_top = 0.121, 2.18
    for px in x_posts:
        sb.add_box(px - 0.048, px + 0.048, y_bot, y_top, -0.86, -0.764, "shelter_bronze", ao=0.92)
    # Front return stanchions on both left & right sides (partial glass side walls)
    for px in (-2.16, 2.16):
        sb.add_box(px - 0.048, px + 0.048, y_bot, y_top, 0.18, 0.276, "shelter_bronze", ao=0.92)
        # Bottom & top side sill/header rails
        sb.add_box(px - 0.042, px + 0.042, y_bot, 0.20, -0.762, 0.178, "shelter_bronze", ao=0.90)
        sb.add_box(px - 0.042, px + 0.042, 0.56, 0.62, -0.762, 0.178, "shelter_bronze", ao=0.90)
        sb.add_box(px - 0.042, px + 0.042, 2.12, y_top, -0.762, 0.178, "shelter_bronze", ao=0.92)
        # Cream solid lower kick panel (side return)
        sb.add_box(px - 0.022, px + 0.022, 0.201, 0.559, -0.760, 0.176, "shelter_cream", ao=0.94)
        # Side glass pane
        sb.add_box(px - 0.009, px + 0.009, 0.621, 2.119, -0.758, 0.174, "window_glass", ao=0.98)

    # Rear bays: lower cream kick panels + upper architectural glass + slim bronze frames
    for i in range(4):
        x0 = x_posts[i] + 0.050
        x1 = x_posts[i + 1] - 0.050
        # Bottom rail + mid rail separating kick panel & glass
        sb.add_box(x0, x1, y_bot, 0.195, -0.85, -0.774, "shelter_bronze", ao=0.90)
        sb.add_box(x0, x1, 0.56, 0.62, -0.85, -0.774, "shelter_bronze", ao=0.90)
        sb.add_box(x0, x1, 2.12, y_top, -0.85, -0.774, "shelter_bronze", ao=0.92)
        # Lower cream solid panel
        sb.add_box(x0 + 0.004, x1 - 0.004, 0.196, 0.559, -0.825, -0.799, "shelter_cream", ao=0.95)
        # Upper glass panel
        sb.add_box(x0 + 0.004, x1 - 0.004, 0.621, 2.119, -0.820, -0.804, "window_glass", ao=0.98)

    # Framed cream timetable / map board on leftmost rear bay (visible in photo!)
    tx0, tx1 = -2.06, -1.18
    sb.add_box(tx0, tx1, 0.92, 1.72, -0.798, -0.758, "shelter_bronze", ao=0.92)
    sb.add_box(tx0 + 0.045, tx1 - 0.045, 0.965, 1.675, -0.757, -0.742, "shelter_cream", ao=0.98)

    # Subtle interior cantilevered warm timber slat bench along the 3 right bays
    for bx in (-0.98, 0.0, 0.98, 1.98):
        sb.add_box(bx - 0.022, bx + 0.022, 0.44, 0.49, -0.762, -0.34, "shelter_bronze", ao=0.84)
        sb.add_box(bx - 0.022, bx + 0.022, 0.121, 0.44, -0.70, -0.655, "shelter_bronze", ao=0.80)
    for k in range(3):
        zc = -0.66 + k * 0.14
        sb.add_box(-1.02, 2.06, 0.492, 0.528, zc - 0.055, zc + 0.055, "timber_warm", ao=0.96)

    # Signature flat dark-bronze steel roof fascia box enclosing ribbed warm sand roof slats!
    ry0, ry1 = 2.182, 2.48
    # Front, back, left, right perimeter fascia beams
    sb.add_box(-2.26, 2.26, ry0, ry1, 0.68, 0.80, "shelter_bronze", ao=0.94)
    sb.add_box(-2.26, 2.26, ry0, ry1, -0.94, -0.82, "shelter_bronze", ao=0.92)
    sb.add_box(-2.26, -2.14, ry0, ry1, -0.818, 0.678, "shelter_bronze", ao=0.92)
    sb.add_box(2.14, 2.26, ry0, ry1, -0.818, 0.678, "shelter_bronze", ao=0.92)
    # Recessed lower ceiling soffit deck
    sb.add_box(-2.138, 2.138, ry0 + 0.015, ry0 + 0.095, -0.816, 0.676, "shelter_bronze", ao=0.86)
    # 13 warm sand-beige ribbed/barrel roof slats running front-to-back across roof opening!
    n_slats = 13
    for i in range(n_slats):
        xc = -1.94 + i * (3.88 / (n_slats - 1))
        sb.add_cylinder(
            (xc, 2.38, -0.80),
            (xc, 2.38, 0.66),
            0.125,
            0.125,
            segments=8,
            mat="shelter_roof_sand",
            ao=0.96,
            smooth=False,
        )
    return sb.finish()


# ---------------------------------------------------------------------------
# 9. Swiss Bus Stop Totem (`Promenade du Rhône 2`)
#    (Direct photo-match to foreground of promenade_du_rhone_bus_stop.jpg!)
# ---------------------------------------------------------------------------
def build_bus_stop_totem(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("rhone_bus_stop_totem", mats)
    # Concrete base collar
    sb.add_cylinder((0.0, 0.0, 0.0), (0.0, 0.06, 0.0), 0.14, 0.13, segments=10, mat="concrete_slab", ao=0.88, smooth=False)
    # Main tall slender brushed stainless steel tubular pole
    sb.add_cylinder((0.0, 0.062, 0.0), (0.0, 2.74, 0.0), 0.032, 0.032, segments=10, mat="metal_galv", ao=0.95, smooth=True)
    # Inverted-U tubular hoop frame extending right (+X)
    sb.add_cylinder((0.0, 2.74, 0.0), (0.48, 2.74, 0.0), 0.026, 0.026, segments=8, mat="metal_galv", ao=0.95, smooth=True)
    sb.add_cylinder((0.48, 2.74, 0.0), (0.48, 2.02, 0.0), 0.026, 0.026, segments=8, mat="metal_galv", ao=0.94, smooth=True)
    sb.add_cylinder((0.0, 2.02, 0.0), (0.48, 2.02, 0.0), 0.026, 0.026, segments=8, mat="metal_galv", ao=0.94, smooth=True)
    # Crisp white route sign body + Swiss red stop header band
    sb.add_box(0.036, 0.444, 2.06, 2.52, -0.018, 0.018, "frame_light", ao=0.98)
    sb.add_box(0.036, 0.444, 2.522, 2.66, -0.020, 0.020, "swiss_red", ao=0.98)
    # Small blue bus icon square badge on front & back
    sb.add_box(0.056, 0.145, 2.38, 2.47, 0.019, 0.025, "swiss_blue", ao=0.98)
    sb.add_box(0.056, 0.145, 2.38, 2.47, -0.025, -0.019, "swiss_blue", ao=0.98)
    # Mid-height framed steel timetable display box + clamp brackets
    sb.add_box(-0.26, 0.26, 1.02, 1.82, -0.058, -0.036, "metal_galv", ao=0.92)
    sb.add_box(-0.23, 0.23, 1.05, 1.79, -0.035, -0.022, "frame_light", ao=0.98)
    for cy in (1.22, 1.62):
        sb.add_box(-0.048, 0.048, cy - 0.024, cy + 0.024, -0.035, 0.036, "metal_dark", ao=0.86)
    return sb.finish()


# ---------------------------------------------------------------------------
# 10. Swiss Pedestrian Refuge Island Bollard
#     (Matches black-and-yellow striped bollard in promenade_du_rhone_bus_stop.jpg!)
# ---------------------------------------------------------------------------
def build_refuge_bollard(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("rhone_refuge_bollard", mats)
    # Low rounded concrete refuge curb nose pad
    sb.add_cylinder((0.0, 0.0, 0.0), (0.0, 0.14, 0.0), 0.42, 0.38, segments=12, mat="concrete_slab", ao=0.90, smooth=False)
    # Base steel collar
    sb.add_cylinder((0.0, 0.142, 0.0), (0.0, 0.19, 0.0), 0.115, 0.105, segments=12, mat="metal_dark", ao=0.88, smooth=True)
    # Alternating black & yellow Swiss hazard stripes
    stripe_h = 0.115
    y0 = 0.192
    for i in range(6):
        mat = "swiss_yellow" if i % 2 == 0 else "metal_dark"
        sb.add_cylinder((0.0, y0, 0.0), (0.0, y0 + stripe_h - 0.002, 0.0), 0.088, 0.088, segments=12, mat=mat, ao=0.96, smooth=True)
        y0 += stripe_h
    # Rounded top black cap
    sb.add_cylinder((0.0, y0, 0.0), (0.0, y0 + 0.06, 0.0), 0.088, 0.056, segments=12, mat="metal_dark", ao=0.94, smooth=True)
    return sb.finish()


# ---------------------------------------------------------------------------
# 11. Passerelle de Vissigen — Twin Tied-Arch Pedestrian Bridge Detail Kit
#     (Direct photo-match to passerelle_de_vissigen_bridge.jpg & wide river photo!)
#     Span: 54.0 m clear (X in [-27.0, +27.0]), Deck Y = 3.80 m, Arch Crown Y = 13.6 m
# ---------------------------------------------------------------------------
def _make_rect_ring(center: Vector, tang: Vector, up_vec: Vector, hw: float, hh: float) -> list[Vector]:
    right = tang.cross(up_vec).normalized()
    up = right.cross(tang).normalized()
    return [
        center - right * hw - up * hh,
        center + right * hw - up * hh,
        center + right * hw + up * hh,
        center - right * hw + up * hh,
    ]


def build_passerelle_vissigen_detail(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("passerelle_vissigen_detail", mats)
    half_span = 26.5
    deck_y = 3.80
    arch_rise = 9.85
    deck_hw = 2.05

    # Twin riverbank concrete abutment plinths anchoring the arch springings
    for side in (-1.0, 1.0):
        ax = side * 27.6
        sb.add_box(ax - 1.9, ax + 1.9, -0.8, deck_y + 0.10, -3.5, 3.5, "concrete_slab", ao=0.90)
        # Angled thrust block wedges where the inclined arches land
        for zs in (-1.0, 1.0):
            sb.add_box(
                ax - 1.25,
                ax + 1.25,
                deck_y - 0.6,
                deck_y + 0.55,
                zs * 2.55 - 0.55,
                zs * 2.55 + 0.55,
                "stone_trim",
                ao=0.92,
            )

    # Slight deck camber following the gentle arch bridge line
    def deck_center_y(x: float) -> float:
        t = x / half_span
        return deck_y + 0.42 * (1.0 - t * t)

    # Parabolic twin arches tilting gently inward toward the crown (classic Vissigen geometry!)
    def arch_pos(x: float, side_z: float) -> Vector:
        t = x / half_span
        u = 1.0 - t * t
        y = deck_y + 0.15 + arch_rise * u
        z = side_z * (2.68 - 1.08 * u)
        return Vector((x, y, z))

    n_seg = 24
    xs = [-half_span + 2.0 * half_span * i / n_seg for i in range(n_seg + 1)]
    for side_z in (-1.0, 1.0):
        rings: list[list[Vector]] = []
        for i, x in enumerate(xs):
            p = arch_pos(x, side_z)
            if i == 0:
                tang = (arch_pos(xs[1], side_z) - p).normalized()
            elif i == n_seg:
                tang = (p - arch_pos(xs[-2], side_z)).normalized()
            else:
                tang = (arch_pos(xs[i + 1], side_z) - arch_pos(xs[i - 1], side_z)).normalized()
            rings.append(_make_rect_ring(p, tang, Vector((0.0, 1.0, 0.0)), hw=0.22, hh=0.38))
        sb.add_tube_rings(rings, "arch_steel_white", ao=0.96, smooth=False)

    # 4 transverse overhead cylindrical wind-bracing struts linking the twin arches
    for bx in (-13.5, -5.2, 5.2, 13.5):
        p_n = arch_pos(bx, -1.0)
        p_s = arch_pos(bx, 1.0)
        sb.add_cylinder(p_n, p_s, 0.16, 0.16, segments=10, mat="arch_steel_white", ao=0.95, smooth=True)

    # Continuous cambered pedestrian deck (asphalt top + dark corten fascia side girders + pale soffit)
    deck_segs = 16
    dxs = [-half_span - 1.2 + (2.0 * (half_span + 1.2)) * i / deck_segs for i in range(deck_segs + 1)]
    for i in range(deck_segs):
        x0, x1 = dxs[i], dxs[i + 1]
        ym = deck_center_y(0.5 * (x0 + x1))
        sb.add_box(x0 + 0.002, x1 - 0.002, ym - 0.18, ym + 0.12, -deck_hw, deck_hw, "deck_asphalt",
                   face_mats={"-y": "bridge_under_blue", "+z": "bridge_corten", "-z": "bridge_corten"}, ao=0.92)
        # Side fascia girders projecting slightly down
        for side_z in (-1.0, 1.0):
            z0 = side_z * deck_hw - 0.09
            z1 = side_z * deck_hw + 0.09
            sb.add_box(x0 + 0.002, x1 - 0.002, ym - 0.34, ym + 0.14, z0, z1, "bridge_corten", ao=0.90)

    # Slender vertical/inclined steel cable hangers + outrigger transverse steel cross-beams!
    hanger_xs = [-19.5, -15.6, -11.7, -7.8, -3.9, 0.0, 3.9, 7.8, 11.7, 15.6, 19.5]
    for hx in hanger_xs:
        dy = deck_center_y(hx) - 0.42
        # Transverse outrigger cross-beam slung cleanly beneath the deck
        sb.add_box(hx - 0.10, hx + 0.10, dy - 0.12, dy + 0.08, -2.55, 2.55, "arch_steel_white", ao=0.92)
        for side_z in (-1.0, 1.0):
            p_top = arch_pos(hx, side_z) - Vector((0.0, 0.28, 0.0))
            p_bot = Vector((hx, dy + 0.04, side_z * 2.42))
            sb.add_cylinder(p_bot, p_top, 0.032, 0.032, segments=6, mat="metal_galv", ao=0.96, smooth=True)
            # Clevis anchor block at underside of deck beam
            sb.add_box(hx - 0.09, hx + 0.09, dy - 0.15, dy + 0.10, side_z * 2.42 - 0.09, side_z * 2.42 + 0.09, "metal_dark", ao=0.88)

    # Longitudinal under-deck tension tie-plate walkways (iconic blue-lit planes in dusk photo!)
    for side_z in (-1.0, 1.0):
        sb.add_box(-20.0, 20.0, deck_y - 0.48, deck_y - 0.40, side_z * 1.40 - 0.34, side_z * 1.40 + 0.34, "arch_steel_white",
                   face_mats={"-y": "bridge_under_blue"}, ao=0.90)

    # Continuous galvanized vertical-picket railings + warm railing LED accents along both sides
    for side_z in (-1.0, 1.0):
        rz = side_z * (deck_hw - 0.06)
        # Top handrail & bottom curb rail segmented along deck camber
        for i in range(deck_segs):
            x0, x1 = dxs[i], dxs[i + 1]
            y_rail = deck_center_y(0.5 * (x0 + x1)) + 0.12
            sb.add_box(x0 + 0.002, x1 - 0.002, y_rail + 1.02, y_rail + 1.08, rz - 0.038, rz + 0.038, "metal_galv", ao=0.96)
            sb.add_box(x0 + 0.002, x1 - 0.002, y_rail + 0.10, y_rail + 0.15, rz - 0.022, rz + 0.022, "metal_galv", ao=0.92)
        # Rhythmic vertical pickets every 0.55 m (crisp silhouette without excessive tri bloat)
        p_idx = 0
        px = -half_span - 0.8
        while px <= half_span + 0.8:
            y_rail = deck_center_y(px) + 0.12
            thick = 0.028 if p_idx % 4 == 0 else 0.015
            sb.add_box(px - thick, px + thick, y_rail + 0.02, y_rail + 1.018, rz - thick, rz + thick, "metal_galv", ao=0.93)
            # Warm LED handrail light puck every 4.4 m (matches golden glowing dots in dusk photo!)
            if p_idx % 8 == 0:
                sb.add_box(px - 0.04, px + 0.04, y_rail + 0.90, y_rail + 0.99, rz - side_z * 0.06, rz - side_z * 0.01, "lamp_glow", ao=1.0)
            px += 0.55
            p_idx += 1

    return sb.finish()


# ---------------------------------------------------------------------------
# 12. Pont de Chandoline — Twin-Pylon Cable-Stayed Road Bridge Detail Kit
#     (Direct photo-match to rhone_and_pont_de_chandoline.jpg!)
#     Deck span 64 m (X in [-32, +32]), Pylons at X = -19.5 & +19.5, Deck Y = 4.6 m
# ---------------------------------------------------------------------------
def build_pont_chandoline_pylon_detail(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("pont_chandoline_pylon_detail", mats)
    deck_y = 4.60
    deck_hw = 5.20
    pylon_xs = (-19.5, 19.5)

    # Box-girder concrete road deck
    sb.add_box(-32.0, 32.0, deck_y - 0.95, deck_y - 0.02, -deck_hw, deck_hw, "concrete_slab", ao=0.90)
    sb.add_box(-32.0, 32.0, deck_y - 0.019, deck_y + 0.08, -(deck_hw - 0.45), deck_hw - 0.45, "deck_asphalt", ao=0.88)
    # Concrete edge fascia & galvanized highway parapets
    for sz in (-1.0, 1.0):
        sb.add_box(-32.0, 32.0, deck_y + 0.01, deck_y + 0.55, sz * (deck_hw - 0.25) - 0.22, sz * (deck_hw - 0.25) + 0.22, "stone_trim", ao=0.94)
        sb.add_box(-32.0, 32.0, deck_y + 1.02, deck_y + 1.10, sz * (deck_hw - 0.14) - 0.04, sz * (deck_hw - 0.14) + 0.04, "metal_galv", ao=0.95)
        for px in range(-30, 31, 4):
            sb.add_box(px - 0.04, px + 0.04, deck_y + 0.552, deck_y + 1.018, sz * (deck_hw - 0.14) - 0.04, sz * (deck_hw - 0.14) + 0.04, "metal_galv", ao=0.92)

    # Twin tapered concrete pylons + elliptical river piers + blue/white Valais chevron slots!
    for px in pylon_xs:
        # Massive chamfered river pier resting in Rhône channel (Y = -0.60 -> deck_y - 0.95)
        pier_prof = [
            (px - 1.35, -3.20),
            (px + 1.35, -3.20),
            (px + 1.85, 0.0),
            (px + 1.35, 3.20),
            (px - 1.35, 3.20),
            (px - 1.85, 0.0),
        ]
        sb.add_prism_xz(pier_prof, -0.80, deck_y - 0.951, "plinth_stone", ao=0.86)
        # Pier cap collar
        sb.add_box(px - 2.0, px + 2.0, deck_y - 1.35, deck_y - 0.952, -4.4, 4.4, "concrete_slab", ao=0.90)

        # Twin slender vertical tapered concrete legs (front/back edge of deck along Z)
        for sz in (-1.0, 1.0):
            zc = sz * (deck_hw + 0.25)
            # Lower wider shaft -> upper tapered head (rising 21 m above deck!)
            sb.add_box(px - 0.92, px + 0.92, deck_y - 0.95, deck_y + 8.5, zc - 0.62, zc + 0.62, "stone_trim", ao=0.95)
            sb.add_box(px - 0.78, px + 0.78, deck_y + 8.502, deck_y + 19.6, zc - 0.56, zc + 0.56, "stone_trim", ao=0.96)
            # Pylon top cap slab
            sb.add_box(px - 0.86, px + 0.86, deck_y + 19.602, deck_y + 20.10, zc - 0.62, zc + 0.62, "concrete_slab", ao=0.98)

            # Iconic recessed stacked Valais blue-and-white chevron panels proud of BOTH shafts!
            for face_dir in (-1.0, 1.0):
                # Lower shaft ends at ±0.62, upper shaft ends at ±0.56; place full-height proud panel outside ±0.622!
                z_base = zc + face_dir * 0.624
                z_panel = zc + face_dir * 0.652
                z_chev = zc + face_dir * 0.686
                # Full-height crisp white slot backing strip (lower + upper shaft clear!)
                sb.add_box(
                    px - 0.44,
                    px + 0.44,
                    deck_y + 1.8,
                    deck_y + 19.35,
                    min(z_base, z_panel),
                    max(z_base, z_panel),
                    "frame_light",
                    ao=0.98,
                )
                # Blue header badge near crown (distinctive Pont de Chandoline emblem!)
                sb.add_box(
                    px - 0.38,
                    px + 0.38,
                    deck_y + 17.55,
                    deck_y + 19.05,
                    min(z_panel, z_chev),
                    max(z_panel, z_chev),
                    "swiss_blue",
                    ao=0.98,
                )
                # 9 stacked true diagonal V-chevrons (/\) climbing the full white pylon slot!
                z_c0, z_c1 = min(z_panel + face_dir * 0.002, z_chev), max(z_panel + face_dir * 0.002, z_chev)
                for ci in range(9):
                    cy = deck_y + 2.5 + ci * 1.62
                    # Left diagonal arm rising toward center
                    left_chev = [
                        (px - 0.36, cy + 0.02),
                        (px - 0.36, cy + 0.42),
                        (px + 0.00, cy + 0.94),
                        (px + 0.00, cy + 0.54),
                    ]
                    # Right diagonal arm rising toward center
                    right_chev = [
                        (px + 0.00, cy + 0.54),
                        (px + 0.00, cy + 0.94),
                        (px + 0.36, cy + 0.42),
                        (px + 0.36, cy + 0.02),
                    ]
                    sb.add_prism_xy(left_chev, z_c0, z_c1, "swiss_blue", ao=0.97)
                    sb.add_prism_xy(right_chev, z_c0, z_c1, "swiss_blue", ao=0.97)

            # Symmetric harp/fan array of slender stay cables radiating down left & right to deck edge
            for k in range(5):
                y_anchor = deck_y + 11.0 + k * 1.90
                dist = 5.4 + k * 3.1
                for dx_sign in (-1.0, 1.0):
                    tx = px + dx_sign * dist
                    if -31.6 <= tx <= 31.6:
                        p_top = Vector((px + dx_sign * 0.72, y_anchor, zc))
                        p_bot = Vector((tx, deck_y + 0.12, sz * (deck_hw - 0.10)))
                        sb.add_cylinder(p_bot, p_top, 0.045, 0.045, segments=6, mat="metal_galv", ao=0.96, smooth=True)

        # Upper transverse concrete tie beam uniting the twin pylon legs above traffic clearance
        sb.add_box(px - 0.60, px + 0.60, deck_y + 14.5, deck_y + 15.6, -(deck_hw - 0.32), deck_hw - 0.32, "concrete_slab", ao=0.94)

    return sb.finish()


BUILDERS = {
    "rhone_riprap_bank_4m": build_riprap_bank_4m,
    "rhone_embankment_parapet_4m": build_embankment_parapet_4m,
    "rhone_guardrail_barrier_4m": build_guardrail_barrier_4m,
    "rhone_promenade_bench": build_promenade_bench,
    "rhone_trash_bin": build_trash_bin,
    "rhone_milepost_sign": build_milepost_sign,
    "rhone_promenade_lamp": build_promenade_lamp,
    "rhone_bus_shelter_4m": build_bus_shelter_4m,
    "rhone_bus_stop_totem": build_bus_stop_totem,
    "rhone_refuge_bollard": build_refuge_bollard,
    "passerelle_vissigen_detail": build_passerelle_vissigen_detail,
    "pont_chandoline_pylon_detail": build_pont_chandoline_pylon_detail,
}


# ---------------------------------------------------------------------------
# Export & Preview Rendering Helpers
# ---------------------------------------------------------------------------
def reset_scene() -> None:
    bpy.ops.wm.read_factory_settings(use_empty=True)


def export_glb(obj: bpy.types.Object, filepath: Path) -> None:
    bpy.ops.object.select_all(action="DESELECT")
    obj.select_set(True)
    bpy.context.view_layer.objects.active = obj
    filepath.parent.mkdir(parents=True, exist_ok=True)
    bpy.ops.export_scene.gltf(
        filepath=str(filepath),
        export_format="GLB",
        use_selection=True,
        export_yup=True,
        export_apply=True,
        export_texcoords=True,
        export_normals=True,
        export_materials="EXPORT",
        export_attributes=True,
    )


def _make_simple_mat(name: str, srgb: tuple[float, float, float], rough: float = 0.85, metal: float = 0.0, em_srgb=None, em_str=0.0) -> bpy.types.Material:
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    bsdf = mat.node_tree.nodes["Principled BSDF"]
    lin = (srgb_to_linear(srgb[0]), srgb_to_linear(srgb[1]), srgb_to_linear(srgb[2]), 1.0)
    bsdf.inputs["Base Color"].default_value = lin
    bsdf.inputs["Roughness"].default_value = rough
    bsdf.inputs["Metallic"].default_value = metal
    if em_srgb is not None and em_str > 0.0:
        elin = (srgb_to_linear(em_srgb[0]), srgb_to_linear(em_srgb[1]), srgb_to_linear(em_srgb[2]), 1.0)
        bsdf.inputs["Emission Color"].default_value = elin
        bsdf.inputs["Emission Strength"].default_value = em_str
    return mat


def _add_staging_box(name: str, x0: float, x1: float, y0: float, y1: float, z0: float, z1: float, mat: bpy.types.Material) -> bpy.types.Object:
    bm = bmesh.new()
    cx, cy, cz = 0.5 * (x0 + x1), 0.5 * (y0 + y1), 0.5 * (z0 + z1)
    sx, sy, sz = x1 - x0, y1 - y0, z1 - z0
    bmesh.ops.create_cube(bm, size=1.0)
    for v in bm.verts:
        p = Vector((cx + v.co.x * sx, cy + v.co.y * sy, cz + v.co.z * sz))
        v.co = g2b(p)
    mesh = bpy.data.meshes.new(name)
    bm.to_mesh(mesh)
    bm.free()
    mesh.materials.append(mat)
    obj = bpy.data.objects.new(name, mesh)
    bpy.context.scene.collection.objects.link(obj)
    return obj


def _place_instance(mesh: bpy.types.Mesh, loc_g: tuple[float, float, float], yaw_deg: float = 0.0, tag: str = "inst") -> bpy.types.Object:
    obj = bpy.data.objects.new(tag, mesh)
    obj.location = g2b(loc_g)
    obj.rotation_euler = (0.0, 0.0, math.radians(yaw_deg))
    bpy.context.scene.collection.objects.link(obj)
    return obj


def _setup_render_scene(w: int, h: int, sky_srgb: tuple[float, float, float], sky_str: float, sun_energy: float, sun_rot_deg: tuple[float, float, float], sun_col=(1.0, 0.96, 0.90)) -> bpy.types.Object:
    scene = bpy.context.scene
    scene.render.engine = "BLENDER_EEVEE"
    scene.render.resolution_x = w
    scene.render.resolution_y = h
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"
    scene.view_settings.look = "AgX - Medium High Contrast"

    world = bpy.data.worlds.new("World")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes["Background"]
    bg.inputs["Color"].default_value = (srgb_to_linear(sky_srgb[0]), srgb_to_linear(sky_srgb[1]), srgb_to_linear(sky_srgb[2]), 1.0)
    bg.inputs["Strength"].default_value = sky_str

    sun_data = bpy.data.lights.new("Sun", type="SUN")
    sun_data.energy = sun_energy
    sun_data.color = sun_col
    sun_data.angle = math.radians(1.5)
    sun = bpy.data.objects.new("Sun", sun_data)
    scene.collection.objects.link(sun)
    sun.rotation_euler = tuple(math.radians(a) for a in sun_rot_deg)

    cam_data = bpy.data.cameras.new("Cam")
    cam_data.sensor_width = 36.0
    cam_data.clip_start = 0.05
    cam_data.clip_end = 1500.0
    cam = bpy.data.objects.new("Cam", cam_data)
    scene.collection.objects.link(cam)
    scene.camera = cam
    return cam


def _aim_cam_gltf(cam: bpy.types.Object, loc_g: tuple[float, float, float], target_g: tuple[float, float, float], focal_35mm: float) -> None:
    cam.location = g2b(loc_g)
    direction = g2b(target_g) - cam.location
    cam.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
    cam.data.lens = focal_35mm


def _build_all_templates(mats: dict[str, bpy.types.Material]) -> dict[str, bpy.types.Mesh]:
    templates: dict[str, bpy.types.Mesh] = {}
    for name, fn in BUILDERS.items():
        obj, _ = fn(mats)
        templates[name] = obj.data
        bpy.data.objects.remove(obj, do_unlink=True)
    return templates


def _add_stylized_ridge(name: str, z_dist: float, x0: float, x1: float, peak_y: float, mat: bpy.types.Material, seed: int) -> None:
    """Low silhouette mountain/hill backdrop strictly for camera-matched staging framing."""
    rng = random.Random(seed)
    bm = bmesh.new()
    segs = 18
    bot_v = []
    top_v = []
    for i in range(segs + 1):
        t = i / segs
        x = x0 + (x1 - x0) * t
        env = math.sin(math.pi * t) ** 0.75
        y = max(0.0, peak_y * env * (0.65 + 0.35 * math.sin(t * 7.2 + seed) + rng.uniform(-0.1, 0.1)))
        bot_v.append(bm.verts.new(g2b((x, -1.0, z_dist))))
        top_v.append(bm.verts.new(g2b((x, y, z_dist))))
    for i in range(segs):
        bm.faces.new((bot_v[i], bot_v[i + 1], top_v[i + 1], top_v[i]))
    mesh = bpy.data.meshes.new(name)
    bm.to_mesh(mesh)
    bm.free()
    mesh.materials.append(mat)
    obj = bpy.data.objects.new(name, mesh)
    bpy.context.scene.collection.objects.link(obj)


def render_previews(preview_dir: Path) -> None:
    preview_dir.mkdir(parents=True, exist_ok=True)

    # 1. Studio lineup overview of all 10 street & embankment props
    reset_scene()
    mats = ensure_materials()
    tpls = _build_all_templates(mats)
    cam = _setup_render_scene(1600, 900, (0.62, 0.73, 0.88), 0.95, 3.6, (50.0, 0.0, -35.0))
    ground_mat = _make_simple_mat("LineupGround", (0.42, 0.43, 0.44), 0.92)
    _add_staging_box("Ground", -18.0, 18.0, -0.1, 0.0, -10.0, 10.0, ground_mat)

    lineup_row1 = [
        ("rhone_riprap_bank_4m", (-7.0, 0.55, -2.5)),
        ("rhone_embankment_parapet_4m", (-2.2, 0.0, -2.5)),
        ("rhone_guardrail_barrier_4m", (2.6, 0.0, -2.5)),
        ("rhone_bus_shelter_4m", (8.2, 0.0, -2.5)),
    ]
    lineup_row2 = [
        ("rhone_promenade_bench", (-4.8, 0.0, 2.2)),
        ("rhone_trash_bin", (-2.2, 0.0, 2.2)),
        ("rhone_milepost_sign", (-0.6, 0.0, 2.2)),
        ("rhone_promenade_lamp", (1.2, 0.0, 2.2)),
        ("rhone_bus_stop_totem", (3.2, 0.0, 2.2)),
        ("rhone_refuge_bollard", (5.2, 0.0, 2.2)),
    ]
    for idx, (k, pos) in enumerate(lineup_row1 + lineup_row2):
        _place_instance(tpls[k], pos, yaw_deg=0.0, tag=f"prop_{idx}_{k}")
    _aim_cam_gltf(cam, (1.8, 4.5, 17.6), (1.0, 1.35, -0.5), 34.0)
    bpy.context.scene.render.filepath = str(preview_dir / "kit_lineup_overview.png")
    bpy.ops.render.render(write_still=True)

    # 2. Match 1: Passerelle de Vissigen at dusk (1280x853, 24mm)
    reset_scene()
    mats = ensure_materials()
    tpls = _build_all_templates(mats)
    cam = _setup_render_scene(1280, 853, (0.11, 0.17, 0.33), 0.85, 0.45, (60.0, 0.0, -145.0), sun_col=(0.48, 0.62, 0.92))
    water_mat = _make_simple_mat("DuskRhoneWater", (0.04, 0.17, 0.48), 0.44, metal=0.04, em_srgb=(0.05, 0.22, 0.72), em_str=0.45)
    _add_staging_box("Water", -60.0, 60.0, -0.4, 0.0, -90.0, 90.0, water_mat)
    # Place hero Passerelle de Vissigen spanning X across the river
    _place_instance(tpls["passerelle_vissigen_detail"], (0.0, 0.0, 0.0), yaw_deg=0.0, tag="passerelle")
    # Riprap banks flanking far (-X) and near (+X) riverbanks cleanly out of open channel
    for side_x in (-29.0, 29.0):
        yaw = 90.0 if side_x < 0 else -90.0
        for rz in (-16.0, -12.0, -8.0, -4.0, 4.0, 8.0, 12.0, 16.0):
            _place_instance(tpls["rhone_riprap_bank_4m"], (side_x, 0.0, rz), yaw_deg=yaw, tag=f"rr_{side_x}_{rz}")
    # Soft diffuse blue under-bridge floodlights (no giant white rectangle!)
    for bx in (-14.0, -4.0, 6.0):
        bl_data = bpy.data.lights.new(f"BlueFlood_{bx}", type="POINT")
        bl_data.energy = 8500.0
        bl_data.color = (0.08, 0.38, 1.0)
        bl_data.shadow_soft_size = 3.5
        bl_obj = bpy.data.objects.new(f"BlueFlood_{bx}", bl_data)
        bl_obj.location = g2b((bx, 2.3, 0.0))
        bpy.context.scene.collection.objects.link(bl_obj)
    # Warm dusk glow lights along deck railing
    for lx in (-12.0, 0.0, 12.0):
        wl_data = bpy.data.lights.new(f"DeckWarm_{lx}", type="POINT")
        wl_data.energy = 650.0
        wl_data.color = (1.0, 0.72, 0.34)
        wl_data.shadow_soft_size = 0.6
        wl_obj = bpy.data.objects.new(f"DeckWarm_{lx}", wl_data)
        wl_obj.location = g2b((lx, 5.2, 1.8))
        bpy.context.scene.collection.objects.link(wl_obj)
    # Distant dark hill silhouettes hinting at Valère & Tourbillon
    hill_mat = _make_simple_mat("DuskHill", (0.07, 0.09, 0.12), 0.95)
    _add_stylized_ridge("HillValere", -65.0, -80.0, 80.0, 26.0, hill_mat, 11)
    # Match wide 24mm oblique bankside dusk view from passerelle_de_vissigen_bridge.jpg
    _aim_cam_gltf(cam, (31.0, 4.1, 15.2), (-3.5, 6.0, -1.0), 24.0)
    bpy.context.scene.render.filepath = str(preview_dir / "match_passerelle_dusk.png")
    bpy.ops.render.render(write_still=True)

    # 3. Match 2: Rhône & Passerelle de Vissigen daylight (1280x960, 53mm)
    reset_scene()
    mats = ensure_materials()
    tpls = _build_all_templates(mats)
    cam = _setup_render_scene(1280, 960, (0.48, 0.65, 0.88), 1.05, 4.0, (48.0, 0.0, -40.0))
    water_mat = _make_simple_mat("GlacialRhone", (0.44, 0.50, 0.47), 0.24, metal=0.05)
    grass_mat = _make_simple_mat("LeveeTurf", (0.24, 0.38, 0.17), 0.95)
    mtn_mat = _make_simple_mat("SnowAlps", (0.76, 0.80, 0.85), 0.92)
    hill_mat = _make_simple_mat("ValleyHill", (0.24, 0.28, 0.21), 0.95)
    _add_staging_box("Water", -28.0, 28.0, -0.3, 0.0, -180.0, 120.0, water_mat)
    _add_staging_box("BankL", -95.0, -25.8, 0.0, 2.0, -180.0, 120.0, grass_mat)
    _add_staging_box("BankR", 25.8, 95.0, 0.0, 2.0, -180.0, 120.0, grass_mat)
    for z in range(-140, 88, 4):
        _place_instance(tpls["rhone_riprap_bank_4m"], (-24.0, 0.0, float(z)), yaw_deg=90.0, tag=f"rrL_{z}")
        _place_instance(tpls["rhone_riprap_bank_4m"], (24.0, 0.0, float(z)), yaw_deg=-90.0, tag=f"rrR_{z}")
    _place_instance(tpls["passerelle_vissigen_detail"], (0.0, 0.0, -102.0), yaw_deg=0.0, tag="passerelle_far")
    _place_instance(tpls["rhone_milepost_sign"], (26.2, 1.95, 22.0), yaw_deg=0.0, tag="milepost_r")
    _add_stylized_ridge("HillLeft", -190.0, -160.0, 100.0, 42.0, hill_mat, 7)
    _add_stylized_ridge("Alps", -290.0, -200.0, 200.0, 88.0, mtn_mat, 23)
    _aim_cam_gltf(cam, (-1.8, 5.2, 68.0), (0.0, 6.2, -100.0), 53.0)
    bpy.context.scene.render.filepath = str(preview_dir / "match_rhone_passerelle_day.png")
    bpy.ops.render.render(write_still=True)

    # 4. Match 3: Rhône & Pont de Chandoline daylight (1280x960, 53mm)
    reset_scene()
    mats = ensure_materials()
    tpls = _build_all_templates(mats)
    cam = _setup_render_scene(1280, 960, (0.48, 0.65, 0.88), 1.05, 4.0, (50.0, 0.0, 35.0))
    water_mat = _make_simple_mat("GlacialRhone2", (0.43, 0.49, 0.46), 0.22, metal=0.05)
    grass_mat = _make_simple_mat("LeveeTurf2", (0.23, 0.36, 0.16), 0.95)
    mtn_mat = _make_simple_mat("SnowAlps2", (0.78, 0.82, 0.87), 0.92)
    hill_mat = _make_simple_mat("ValleyHill2", (0.21, 0.28, 0.19), 0.95)
    _add_staging_box("Water", -28.0, 28.0, -0.3, 0.0, -190.0, 120.0, water_mat)
    _add_staging_box("BankL", -95.0, -25.8, 0.0, 2.0, -190.0, 120.0, grass_mat)
    _add_staging_box("BankR", 25.8, 95.0, 0.0, 2.0, -190.0, 120.0, grass_mat)
    for z in range(-140, 92, 4):
        _place_instance(tpls["rhone_riprap_bank_4m"], (-24.0, 0.0, float(z)), yaw_deg=90.0, tag=f"rrL_{z}")
        _place_instance(tpls["rhone_riprap_bank_4m"], (24.0, 0.0, float(z)), yaw_deg=-90.0, tag=f"rrR_{z}")
    # Left bank stone parapet + green-grey fence matching photo foreground left!
    for z in range(16, 72, 4):
        _place_instance(tpls["rhone_embankment_parapet_4m"], (-26.0, 1.95, float(z)), yaw_deg=90.0, tag=f"par_{z}")
    _place_instance(tpls["pont_chandoline_pylon_detail"], (0.0, 0.0, -96.0), yaw_deg=0.0, tag="chandoline")
    _add_stylized_ridge("Hill", -200.0, -180.0, 180.0, 52.0, hill_mat, 19)
    _add_stylized_ridge("Alps", -310.0, -220.0, 220.0, 92.0, mtn_mat, 31)
    _aim_cam_gltf(cam, (2.2, 5.4, 72.0), (0.0, 8.2, -96.0), 53.0)
    bpy.context.scene.render.filepath = str(preview_dir / "match_rhone_chandoline_day.png")
    bpy.ops.render.render(write_still=True)

    # 5. Match 4: Elevated Rhône River Embankment overview (1280x1114, 31mm)
    reset_scene()
    mats = ensure_materials()
    tpls = _build_all_templates(mats)
    cam = _setup_render_scene(1280, 1114, (0.56, 0.69, 0.84), 0.95, 3.8, (46.0, 0.0, -28.0))
    water_mat = _make_simple_mat("TurquoiseRhone", (0.31, 0.56, 0.55), 0.24, metal=0.04)
    grass_mat = _make_simple_mat("BankGrass", (0.28, 0.36, 0.19), 0.95)
    asph_mat = _make_simple_mat("RoadAsph", (0.28, 0.28, 0.29), 0.90)
    _add_staging_box("Water", -90.0, 90.0, -0.3, 0.0, -23.5, 23.5, water_mat)
    _add_staging_box("NorthBank", -90.0, 90.0, 0.0, 1.95, 23.6, 58.0, grass_mat)
    _add_staging_box("SouthBank", -90.0, 90.0, 0.0, 1.95, -58.0, -23.6, grass_mat)
    _add_staging_box("NorthRoad", -90.0, 90.0, 1.95, 2.02, 26.0, 34.0, asph_mat)
    _add_staging_box("SouthRoad", -90.0, 90.0, 1.95, 2.02, -36.0, -27.5, asph_mat)
    for x in range(-60, 64, 4):
        _place_instance(tpls["rhone_riprap_bank_4m"], (float(x), 0.0, 22.0), yaw_deg=180.0, tag=f"rrN_{x}")
        _place_instance(tpls["rhone_riprap_bank_4m"], (float(x), 0.0, -22.0), yaw_deg=0.0, tag=f"rrS_{x}")
        _place_instance(tpls["rhone_guardrail_barrier_4m"], (float(x), 1.95, 25.8), yaw_deg=0.0, tag=f"grN_{x}")
    for x in (-24.0, 0.0, 24.0):
        _place_instance(tpls["rhone_promenade_lamp"], (x, 2.02, -27.4), yaw_deg=0.0, tag=f"lamp_{x}")
        _place_instance(tpls["rhone_promenade_bench"], (x + 6.0, 2.02, -26.8), yaw_deg=180.0, tag=f"bench_{x}")
    _place_instance(tpls["rhone_bus_shelter_4m"], (16.0, 2.02, -31.8), yaw_deg=0.0, tag="bus_south")
    _place_instance(tpls["rhone_trash_bin"], (18.8, 2.02, -31.2), yaw_deg=0.0, tag="bin_south")
    _aim_cam_gltf(cam, (0.0, 48.0, 74.0), (0.0, 2.0, -4.0), 31.0)
    bpy.context.scene.render.filepath = str(preview_dir / "match_rhone_embankment_overview.png")
    bpy.ops.render.render(write_still=True)

    # 6. Match 5: Promenade du Rhône Bus Stop street view (1280x680, 24mm)
    reset_scene()
    mats = ensure_materials()
    tpls = _build_all_templates(mats)
    cam = _setup_render_scene(1280, 680, (0.58, 0.70, 0.85), 0.90, 4.4, (44.0, 0.0, -48.0))
    asph_mat = _make_simple_mat("StreetAsph", (0.29, 0.30, 0.31), 0.88)
    walk_mat = _make_simple_mat("Sidewalk", (0.55, 0.54, 0.52), 0.90)
    yel_mat = _make_simple_mat("CrosswalkYel", (0.86, 0.67, 0.08), 0.75)
    hedge_mat = _make_simple_mat("Hedge", (0.14, 0.25, 0.11), 0.95)
    _add_staging_box("Road", -20.0, 20.0, -0.05, 0.0, -6.5, 6.5, asph_mat)
    _add_staging_box("WalkNear", -20.0, 20.0, 0.0, 0.12, 3.6, 8.5, walk_mat)
    _add_staging_box("WalkFar", -20.0, 20.0, 0.0, 0.12, -8.5, -3.6, walk_mat)
    _add_staging_box("Hedge", -16.0, 16.0, 0.12, 1.55, -8.2, -7.2, hedge_mat)
    # Yellow Swiss crosswalk stripes
    for k in range(7):
        zk = -3.0 + k * 1.0
        _add_staging_box(f"Stripe_{k}", 4.8, 7.6, 0.002, 0.012, zk - 0.24, zk + 0.24, yel_mat)
    # Foreground shelter (rear side facing camera, exactly like photo!)
    _place_instance(tpls["rhone_bus_shelter_4m"], (-0.8, 0.12, 4.65), yaw_deg=180.0, tag="shelter_near")
    # Opposite shelter facing the street across the refuge island
    _place_instance(tpls["rhone_bus_shelter_4m"], (4.2, 0.12, -4.65), yaw_deg=0.0, tag="shelter_far")
    # Bus stop totem right next to foreground shelter
    _place_instance(tpls["rhone_bus_stop_totem"], (1.85, 0.12, 3.92), yaw_deg=25.0, tag="totem_near")
    # Trash bin beside opposite shelter (exact match to right side of photo!)
    _place_instance(tpls["rhone_trash_bin"], (6.85, 0.12, -4.2), yaw_deg=0.0, tag="bin_far")
    # Central refuge island bollard
    _place_instance(tpls["rhone_refuge_bollard"], (2.6, 0.0, 0.0), yaw_deg=0.0, tag="refuge_bollard")
    # Promenade bench & lamp on the background sidewalk
    _place_instance(tpls["rhone_promenade_bench"], (-1.5, 0.12, -5.2), yaw_deg=0.0, tag="bench_far")
    _place_instance(tpls["rhone_promenade_lamp"], (8.2, 0.12, -4.8), yaw_deg=0.0, tag="lamp_far")
    _aim_cam_gltf(cam, (2.4, 3.6, 7.8), (1.8, 1.15, -1.2), 24.0)
    bpy.context.scene.render.filepath = str(preview_dir / "match_promenade_bus_stop.png")
    bpy.ops.render.render(write_still=True)


def parse_args(argv: list[str]) -> argparse.Namespace:
    if "--" in argv:
        argv = argv[argv.index("--") + 1 :]
    else:
        argv = []
    p = argparse.ArgumentParser(description="Build Sion Artist Pass A: rhone_embankment")
    p.add_argument("--out-dir", required=True, help="Output directory for exported .glb files")
    p.add_argument("--preview-dir", default="", help="Optional directory for 1:1 geotag match renders")
    return p.parse_args(argv)


def main() -> int:
    args = parse_args(sys.argv)
    out_dir = Path(args.out_dir).resolve()
    preview_dir = Path(args.preview_dir).resolve() if args.preview_dir else None
    out_dir.mkdir(parents=True, exist_ok=True)

    print("=== Building Sion Artist Pass A: rhone_embankment ===")
    stats_list = []
    for name, builder in BUILDERS.items():
        reset_scene()
        mats = ensure_materials()
        obj, stats = builder(mats)
        glb_path = out_dir / f"{name}.glb"
        export_glb(obj, glb_path)
        size_kb = glb_path.stat().st_size / 1024.0
        stats["size_kib"] = round(size_kb, 1)
        stats_list.append(stats)
        print(
            f"  EXPORTED {name}.glb | tris={stats['tris']} | shells={stats['shells']} "
            f"| degen={stats['degen']} | nm={stats['non_manifold']} | inv={stats['inverted_shells']} "
            f"| size={size_kb:.1f} KiB"
        )

    if preview_dir is not None:
        print(f"=== Rendering camera-matched previews to {preview_dir} ===")
        render_previews(preview_dir)
        (preview_dir / "glb_stats.json").write_text(json.dumps(stats_list, indent=2), encoding="utf-8")

    print("=== Done ===")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
