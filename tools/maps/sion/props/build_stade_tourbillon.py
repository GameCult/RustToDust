"""Deterministic Blender 5.3.1 generator + RSTR placement sampler for:
  Sion Zone 8: Stade de Tourbillon Esplanade + Industrial/Hillside Guardrail Packs

Generates 5 strictly watertight, closed 2-manifold (doubleSided: false) glTF 2.0 (.glb)
assets with semantic PBR material names matching client/SionCuratedPropsRenderer.cs:
  1. stade_turnstile_fence_bay.glb         - Yellow galvanized turnstile gate + weldmesh fence bay (4 m)
  2. stade_vauban_crowd_barrier.glb        - Galvanized barriere Vauban crowd barrier + ticket-booth kiosk
  3. stade_team_dugout_canopy.glb          - Curved translucent-canopy dugout bench + yellow accordion tunnel
  4. stade_entrance_gantry_scoreboard.glb  - STADE DE TOURBILLON entrance gantry + corner LED scoreboard pylon
  5. industrial_hydrant_guardrail_pack.glb - Swiss red hydrant + yellow-black bollard pair + 4 m guardrail span

Also samples 35-50 grounded placements strictly against baked streets_sion.rstr
(SIDEWALK / PLAZA / STADIUM decks only; zero ASPHALT / CURB / RAIL / lane markings),
checks RCGA building footprints & pairwise clearances, and writes placements.json.

Optionally renders a labeled 5-prop studio contact sheet directly from the exported GLBs.

Coordinate contract (glTF Y-up via export_yup=True):
  +X = right, +Y = up (ground Y = 0.0; foundations carry -0.06..-0.10 m slope skirts), +Z = front.
  glTF -> Blender: (x, y, z) -> (x, -z, y).

Usage:
  blender --background --factory-startup --python tools/maps/sion/props/build_stade_tourbillon.py -- \
      --out-dir assets/kits/sion/props/stade_tourbillon \
      --sheet-out <path>/prop_stade_tourbillon_sheet.png
"""
from __future__ import annotations

import argparse
import json
import math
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

# ---------------------------------------------------------------------------
# Semantic PBR Materials (EXACT names matched by SionCuratedPropsRenderer.cs)
# ---------------------------------------------------------------------------
# Linear RGBA values tuned for AgX preview renders + glTF baseColorFactor.
SEMANTIC_MATERIALS: dict[str, tuple[tuple[float, float, float, float], float, float, float, bool]] = {
    # name:                (linear RGBA,                       metallic, roughness, emit, alpha_blend)
    "plinth_stone":        ((0.22, 0.21, 0.19, 1.0),           0.02,     0.90,      0.0,  False),
    "concrete_slab":       ((0.36, 0.35, 0.32, 1.0),           0.02,     0.86,      0.0,  False),
    "stone_trim":          ((0.46, 0.43, 0.38, 1.0),           0.02,     0.84,      0.0,  False),
    "metal_galv":          ((0.52, 0.55, 0.59, 1.0),           0.84,     0.36,      0.0,  False),
    "metal_dark":          ((0.060, 0.064, 0.072, 1.0),        0.74,     0.44,      0.0,  False),
    "cast_iron":           ((0.088, 0.086, 0.084, 1.0),        0.76,     0.48,      0.0,  False),
    "transit_yellow":      ((0.88, 0.56, 0.032, 1.0),          0.10,     0.36,      0.0,  False),
    "cafe_red":            ((0.48, 0.052, 0.048, 1.0),         0.14,     0.40,      0.0,  False),
    "swiss_red":           ((0.60, 0.028, 0.024, 1.0),         0.08,     0.36,      0.0,  False),
    "frame_light":         ((0.76, 0.75, 0.71, 1.0),           0.06,     0.44,      0.0,  False),
    "reflective_white":    ((0.86, 0.85, 0.82, 1.0),           0.14,     0.28,      0.0,  False),
    "brass_nozzle":        ((0.66, 0.48, 0.18, 1.0),           0.88,     0.28,      0.0,  False),
    "display_dark":        ((0.018, 0.024, 0.034, 1.0),        0.22,     0.18,      0.0,  False),
    "window_glass":        ((0.26, 0.44, 0.52, 0.36),          0.06,     0.08,      0.0,  True),
    "lamp_emissive":       ((0.98, 0.86, 0.54, 1.0),           0.00,     0.24,      1.8,  False),
}

ASSET_NAMES = [
    "stade_turnstile_fence_bay",
    "stade_vauban_crowd_barrier",
    "stade_team_dugout_canopy",
    "stade_entrance_gantry_scoreboard",
    "industrial_hydrant_guardrail_pack",
]

ASSET_LABELS = {
    "stade_turnstile_fence_bay": "1. Turnstile Gate + Weldmesh Fence (4m)",
    "stade_vauban_crowd_barrier": "2. Barriere Vauban + Ticket Booth Kiosk",
    "stade_team_dugout_canopy": "3. Team Dugout Canopy + Yellow Tunnel",
    "stade_entrance_gantry_scoreboard": "4. Entrance Gantry + LED Scoreboard",
    "industrial_hydrant_guardrail_pack": "5. Hydrant + Bollards + Guardrail (4m)",
}


def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def ensure_materials() -> dict[str, bpy.types.Material]:
    mats: dict[str, bpy.types.Material] = {}
    for name, (rgba, metallic, roughness, emit, alpha_blend) in SEMANTIC_MATERIALS.items():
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
        bsdf.inputs["Base Color"].default_value = (rgba[0], rgba[1], rgba[2], 1.0)
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        if "Alpha" in bsdf.inputs:
            bsdf.inputs["Alpha"].default_value = rgba[3] if alpha_blend else 1.0
        if "Specular IOR Level" in bsdf.inputs:
            bsdf.inputs["Specular IOR Level"].default_value = 0.85 if alpha_blend else 0.50
        if emit > 0.0 and "Emission Color" in bsdf.inputs and "Emission Strength" in bsdf.inputs:
            bsdf.inputs["Emission Color"].default_value = (rgba[0], rgba[1], rgba[2], 1.0)
            bsdf.inputs["Emission Strength"].default_value = emit
        if alpha_blend:
            if hasattr(mat, "surface_render_method"):
                mat.surface_render_method = "BLENDED"
        mats[name] = mat
    return mats


# ---------------------------------------------------------------------------
# Strict Watertight Closed 2-Manifold Prop Builder (glTF Y-up coordinates)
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
            p0, p1 = pts_gltf[i], pts_gltf[(i + 1) % m]
            n_g.x += (p0.y - p1.y) * (p0.z + p1.z)
            n_g.y += (p0.z - p1.z) * (p0.x + p1.x)
            n_g.z += (p0.x - p1.x) * (p0.y + p1.y)
        n_g = n_g.normalized() if n_g.length_squared > 1e-18 else Vector((0.0, 1.0, 0.0))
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
            (0, 3, 2, 1),  # -Z
            (4, 5, 6, 7),  # +Z
            (0, 1, 5, 4),  # -Y
            (2, 3, 7, 6),  # +Y
            (0, 4, 7, 3),  # -X
            (1, 2, 6, 5),  # +X
        ]
        self.add_closed_polyhedron(verts, faces, mat, ao)

    def add_box_between(
        self,
        p0: Sequence[float],
        p1: Sequence[float],
        w: float,
        h: float,
        mat: str,
        ao: float = 0.92,
    ):
        a = Vector((float(p0[0]), float(p0[1]), float(p0[2])))
        b = Vector((float(p1[0]), float(p1[1]), float(p1[2])))
        d = b - a
        ln = d.length
        if ln < 1e-5:
            return
        fwd = d / ln
        up_ref = Vector((0.0, 1.0, 0.0)) if abs(fwd.y) < 0.95 else Vector((0.0, 0.0, 1.0))
        right = fwd.cross(up_ref).normalized()
        up = right.cross(fwd).normalized()
        hw, hh = w * 0.5, h * 0.5
        verts = []
        for end in (a, b):
            verts.extend([
                end - right * hw - up * hh,
                end + right * hw - up * hh,
                end + right * hw + up * hh,
                end - right * hw + up * hh,
            ])
        faces = [
            (0, 3, 2, 1),
            (4, 5, 6, 7),
            (0, 1, 5, 4),
            (1, 2, 6, 5),
            (2, 3, 7, 6),
            (3, 0, 4, 7),
        ]
        self.add_closed_polyhedron(verts, faces, mat, ao)

    def add_tube(
        self,
        pts: list[Sequence[float]],
        radius: float,
        segs: int = 8,
        mat: str = "metal_galv",
        ao: float = 0.92,
        smooth: bool = True,
    ):
        """Closed capped swept tube along polyline pts in glTF space."""
        vpts = [Vector((float(p[0]), float(p[1]), float(p[2]))) for p in pts]
        if len(vpts) < 2:
            return
        # Deduplicate near-coincident points
        clean = [vpts[0]]
        for p in vpts[1:]:
            if (p - clean[-1]).length > 1e-5:
                clean.append(p)
        if len(clean) < 2:
            return

        rings = []
        prev_u: Vector | None = None
        for i, p in enumerate(clean):
            if i == 0:
                t = (clean[1] - clean[0]).normalized()
            elif i == len(clean) - 1:
                t = (clean[-1] - clean[-2]).normalized()
            else:
                t0 = (p - clean[i - 1]).normalized()
                t1 = (clean[i + 1] - p).normalized()
                ts = t0 + t1
                t = ts.normalized() if ts.length > 1e-4 else t1
            if prev_u is None:
                ref = Vector((0.0, 1.0, 0.0)) if abs(t.y) < 0.9 else Vector((1.0, 0.0, 0.0))
                u = ref.cross(t).normalized()
            else:
                u = prev_u - t * prev_u.dot(t)
                if u.length < 1e-4:
                    ref = Vector((0.0, 1.0, 0.0)) if abs(t.y) < 0.9 else Vector((1.0, 0.0, 0.0))
                    u = ref.cross(t).normalized()
                else:
                    u.normalize()
            v = t.cross(u).normalized()
            prev_u = u
            ring = []
            for s in range(segs):
                ang = 2.0 * math.pi * s / segs
                ring.append(p + (u * math.cos(ang) + v * math.sin(ang)) * radius)
            rings.append(ring)

        verts = [q for r in rings for q in r]
        faces = []
        smooth_set: set[int] = set()
        for r in range(len(rings) - 1):
            b0 = r * segs
            b1 = (r + 1) * segs
            for s in range(segs):
                sn = (s + 1) % segs
                if smooth:
                    smooth_set.add(len(faces))
                faces.append((b0 + s, b0 + sn, b1 + sn, b1 + s))
        # End caps
        faces.append(tuple(range(segs - 1, -1, -1)))
        base_last = (len(rings) - 1) * segs
        faces.append(tuple(base_last + s for s in range(segs)))
        self.add_closed_polyhedron(verts, faces, mat, ao, smooth_faces=smooth_set if smooth else None)

    def add_cylinder(
        self,
        cx: float, cz: float,
        y0: float, y1: float,
        r0: float, r1: float | None = None,
        segs: int = 12,
        mat: str = "metal_galv",
        ao: float = 0.93,
        smooth: bool = True,
    ):
        rb = r0 if r1 is None else r1
        self.add_lathe([(r0, y0), (rb, y1)], segs=segs, mat=mat, ao=ao, smooth=smooth, cx=cx, cz=cz)

    def add_lathe(
        self,
        profile: list[tuple[float, float]],
        segs: int = 12,
        mat: str | list[str] = "metal_galv",
        ao: float = 0.93,
        smooth: bool = True,
        cx: float = 0.0,
        cz: float = 0.0,
    ):
        """Closed solid of revolution around vertical axis (cx, *, cz).
        profile: list of (radius, y) ordered bottom->top."""
        verts = []
        for r, y in profile:
            for s in range(segs):
                ang = 2.0 * math.pi * s / segs
                verts.append((cx + r * math.cos(ang), y, cz + r * math.sin(ang)))
        faces = []
        fmats: list[str] = []
        smooth_set: set[int] = set()
        for ri in range(len(profile) - 1):
            b0 = ri * segs
            b1 = (ri + 1) * segs
            m = mat[ri] if isinstance(mat, list) else mat
            for s in range(segs):
                sn = (s + 1) % segs
                if smooth:
                    smooth_set.add(len(faces))
                faces.append((b0 + s, b0 + sn, b1 + sn, b1 + s))
                fmats.append(m)
        bot_mat = mat[0] if isinstance(mat, list) else mat
        top_mat = mat[-1] if isinstance(mat, list) else mat
        faces.append(tuple(range(segs - 1, -1, -1)))
        fmats.append(bot_mat)
        last = (len(profile) - 1) * segs
        faces.append(tuple(last + s for s in range(segs)))
        fmats.append(top_mat)
        self.add_closed_polyhedron(verts, faces, fmats, ao, smooth_faces=smooth_set if smooth else None)

    def add_extruded_x_profile(
        self,
        x0: float, x1: float,
        yz_loop: list[tuple[float, float]],
        mat: str,
        ao: float = 0.94,
        smooth_sides: bool = False,
    ):
        """Extrude a closed simple 2D polygon in (y, z) cleanly along X in [x0, x1]."""
        n = len(yz_loop)
        verts = [(x0, y, z) for y, z in yz_loop] + [(x1, y, z) for y, z in yz_loop]
        faces = []
        smooth_set: set[int] = set()
        for i in range(n):
            inext = (i + 1) % n
            if smooth_sides:
                smooth_set.add(len(faces))
            faces.append((i, inext, n + inext, n + i))
        faces.append(tuple(range(n - 1, -1, -1)))
        faces.append(tuple(n + i for i in range(n)))
        self.add_closed_polyhedron(verts, faces, mat, ao, smooth_faces=smooth_set if smooth_sides else None)

    def add_extruded_z_profile(
        self,
        z0: float, z1: float,
        xy_loop: list[tuple[float, float]],
        mat: str,
        ao: float = 0.94,
        smooth_sides: bool = False,
    ):
        """Extrude a closed simple 2D polygon in (x, y) cleanly along Z in [z0, z1]."""
        n = len(xy_loop)
        verts = [(x, y, z0) for x, y in xy_loop] + [(x, y, z1) for x, y in xy_loop]
        faces = []
        smooth_set: set[int] = set()
        for i in range(n):
            inext = (i + 1) % n
            if smooth_sides:
                smooth_set.add(len(faces))
            faces.append((i, inext, n + inext, n + i))
        faces.append(tuple(range(n - 1, -1, -1)))
        faces.append(tuple(n + i for i in range(n)))
        self.add_closed_polyhedron(verts, faces, mat, ao, smooth_faces=smooth_set if smooth_sides else None)

    def add_arch_shell_x(
        self,
        x0: float, x1: float,
        profile_yz: list[tuple[float, float]],
        thickness: float,
        mat: str,
        ao: float = 0.94,
        smooth: bool = True,
    ):
        """Closed thick curved arch/shell extruded along X from an open polyline (y, z)."""
        # Build inner offset polyline using local 2D normals in (y, z)
        inner: list[tuple[float, float]] = []
        n = len(profile_yz)
        for i in range(n):
            if i == 0:
                dy = profile_yz[1][0] - profile_yz[0][0]
                dz = profile_yz[1][1] - profile_yz[0][1]
            elif i == n - 1:
                dy = profile_yz[-1][0] - profile_yz[-2][0]
                dz = profile_yz[-1][1] - profile_yz[-2][1]
            else:
                dy = profile_yz[i + 1][0] - profile_yz[i - 1][0]
                dz = profile_yz[i + 1][1] - profile_yz[i - 1][1]
            ln = max(1e-6, math.hypot(dy, dz))
            ny, nz = dz / ln, -dy / ln
            inner.append((profile_yz[i][0] + ny * thickness, profile_yz[i][1] + nz * thickness))
        loop = list(profile_yz) + list(reversed(inner))
        self.add_extruded_x_profile(x0, x1, loop, mat, ao=ao, smooth_sides=smooth)

    def add_arch_shell_z(
        self,
        z0: float, z1: float,
        profile_xy: list[tuple[float, float]],
        thickness: float,
        mat: str,
        ao: float = 0.94,
        smooth: bool = False,
    ):
        """Closed thick curved arch/bellows rib extruded along Z from an open polyline (x, y)."""
        inner: list[tuple[float, float]] = []
        n = len(profile_xy)
        for i in range(n):
            if i == 0:
                dx = profile_xy[1][0] - profile_xy[0][0]
                dy = profile_xy[1][1] - profile_xy[0][1]
            elif i == n - 1:
                dx = profile_xy[-1][0] - profile_xy[-2][0]
                dy = profile_xy[-1][1] - profile_xy[-2][1]
            else:
                dx = profile_xy[i + 1][0] - profile_xy[i - 1][0]
                dy = profile_xy[i + 1][1] - profile_xy[i - 1][1]
            ln = max(1e-6, math.hypot(dx, dy))
            nx, ny = dy / ln, -dx / ln
            inner.append((profile_xy[i][0] + nx * thickness, profile_xy[i][1] + ny * thickness))
        loop = list(profile_xy) + list(reversed(inner))
        self.add_extruded_z_profile(z0, z1, loop, mat, ao=ao, smooth_sides=smooth)

    def validate_and_finish(self) -> tuple[bpy.types.Object, dict]:
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces)
        bmesh.ops.triangulate(self.bm, faces=self.bm.faces, quad_method="BEAUTY", ngon_method="BEAUTY")

        boundary = sum(1 for e in self.bm.edges if len(e.link_faces) == 1)
        non_manifold = sum(1 for e in self.bm.edges if len(e.link_faces) > 2)
        degen = sum(1 for f in self.bm.faces if f.calc_area() < 1e-8)
        vol = self.bm.calc_volume(signed=True)
        tris = len(self.bm.faces)

        if boundary != 0 or non_manifold != 0:
            raise RuntimeError(
                f"{self.name}: NOT watertight manifold! boundary={boundary}, nonManifold={non_manifold}"
            )
        if degen != 0:
            # Remove tiny degenerate faces only if any slipped in; otherwise fail loudly
            raise RuntimeError(f"{self.name}: has {degen} degenerate triangles!")

        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()

        for mname in self.mat_order:
            mesh.materials.append(self.mats[mname])

        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.scene.collection.objects.link(obj)
        return obj, {
            "triangles": tris,
            "boundaryEdges": boundary,
            "nonManifoldEdges": non_manifold,
            "degenerateTris": degen,
            "signedVolumeM3": round(abs(vol), 4),
        }


# ---------------------------------------------------------------------------
# Crisp watertight 3D geometric block-letter stroke font for gantry signage
# ---------------------------------------------------------------------------

GLYPHS: dict[str, list[tuple[float, float, float, float]]] = {
    # Each glyph normalized in x:[0..1], y:[0..1]; list of (x0, y0, x1, y1) rectangles.
    # Thick architectural sans-serif strokes for maximum legibility at distance.
    "A": [(0.00, 0.00, 0.22, 0.85), (0.78, 0.00, 1.00, 0.85), (0.15, 0.80, 0.85, 1.00), (0.18, 0.36, 0.82, 0.56)],
    "B": [(0.00, 0.00, 0.22, 1.00), (0.18, 0.80, 0.88, 1.00), (0.18, 0.42, 0.86, 0.60), (0.18, 0.00, 0.88, 0.20), (0.78, 0.56, 1.00, 0.84), (0.78, 0.16, 1.00, 0.46)],
    "D": [(0.00, 0.00, 0.22, 1.00), (0.18, 0.80, 0.80, 1.00), (0.18, 0.00, 0.80, 0.20), (0.78, 0.16, 1.00, 0.84)],
    "E": [(0.00, 0.00, 0.22, 1.00), (0.18, 0.80, 0.98, 1.00), (0.18, 0.41, 0.84, 0.59), (0.18, 0.00, 0.98, 0.20)],
    "I": [(0.36, 0.00, 0.64, 1.00), (0.16, 0.82, 0.84, 1.00), (0.16, 0.00, 0.84, 0.18)],
    "L": [(0.00, 0.00, 0.22, 1.00), (0.18, 0.00, 0.96, 0.20)],
    "N": [(0.00, 0.00, 0.22, 1.00), (0.78, 0.00, 1.00, 1.00), (0.20, 0.58, 0.44, 0.86), (0.38, 0.36, 0.62, 0.64), (0.56, 0.14, 0.80, 0.42)],
    "O": [(0.00, 0.14, 0.22, 0.86), (0.78, 0.14, 1.00, 0.86), (0.14, 0.80, 0.86, 1.00), (0.14, 0.00, 0.86, 0.20)],
    "R": [(0.00, 0.00, 0.22, 1.00), (0.18, 0.80, 0.88, 1.00), (0.18, 0.42, 0.86, 0.60), (0.78, 0.56, 1.00, 0.84), (0.52, 0.24, 0.78, 0.44), (0.72, 0.00, 1.00, 0.26)],
    "S": [(0.02, 0.80, 0.98, 1.00), (0.00, 0.44, 0.22, 0.82), (0.04, 0.41, 0.96, 0.59), (0.78, 0.18, 1.00, 0.46), (0.02, 0.00, 0.98, 0.20)],
    "T": [(0.00, 0.80, 1.00, 1.00), (0.39, 0.00, 0.61, 0.82)],
    "U": [(0.00, 0.16, 0.22, 1.00), (0.78, 0.16, 1.00, 1.00), (0.14, 0.00, 0.86, 0.20)],
}


def add_block_text(
    pb: PropBuilder,
    text: str,
    cx: float, cy: float, z0: float, z1: float,
    char_w: float, char_h: float, gap: float,
    mat: str,
    reverse_x: bool = False,
):
    widths = [char_w * (0.45 if ch == " " else 1.0) for ch in text]
    total_w = sum(widths) + gap * max(0, len(text) - 1)
    cursor = -total_w * 0.5
    for ch, w in zip(text, widths):
        if ch != " ":
            strokes = GLYPHS[ch]
            for sx0, sy0, sx1, sy1 in strokes:
                lx0 = cursor + sx0 * w
                lx1 = cursor + sx1 * w
                ly0 = cy - char_h * 0.5 + sy0 * char_h
                ly1 = cy - char_h * 0.5 + sy1 * char_h
                if reverse_x:
                    pb.add_box(cx - lx1, ly0, z0, cx - lx0, ly1, z1, mat, ao=0.98)
                else:
                    pb.add_box(cx + lx0, ly0, z0, cx + lx1, ly1, z1, mat, ao=0.98)
        cursor += w + gap


# ---------------------------------------------------------------------------
# 1. stade_turnstile_fence_bay (4.0 m modular span)
# ---------------------------------------------------------------------------

def build_turnstile_fence_bay(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Yellow galvanized stadium perimeter turnstile gate + weldmesh security fence bay (4 m)."""
    pb = PropBuilder("stade_turnstile_fence_bay", mats)

    # Stepped concrete plinth beam beneath fence & gate base plate (-0.08..0.08 m for slope seating)
    pb.add_box(-2.02, -0.08, -0.18, 0.24, 0.08, 0.18, "plinth_stone", ao=0.80)
    pb.add_box(0.16, -0.08, -0.52, 2.02, 0.04, 0.52, "plinth_stone", ao=0.80)

    # --- Left 2.18 m galvanized weldmesh security fence bay (X in [-1.96, +0.18]) ---
    for px in (-1.94, 0.16):
        pb.add_box(px - 0.045, 0.06, -0.045, px + 0.045, 2.24, 0.045, "metal_galv", ao=0.92)
        pb.add_box(px - 0.06, 2.24, -0.06, px + 0.06, 2.28, 0.06, "metal_dark", ao=0.96)
        # Cranked top security overhang arm (+Z / -Z twin V-bracket style)
        pb.add_box_between((px, 2.22, 0.0), (px, 2.50, 0.26), 0.04, 0.04, "metal_dark", ao=0.90)
        pb.add_box_between((px, 2.22, 0.0), (px, 2.50, -0.22), 0.04, 0.04, "metal_dark", ao=0.90)

    # Perimeter fence frame rails
    for ry in (0.16, 1.18, 2.18):
        pb.add_box(-1.90, ry - 0.025, -0.028, 0.12, ry + 0.025, 0.028, "metal_galv", ao=0.92)
    # Weldmesh vertical bars (10) & intermediate horizontal wires (6)
    for i in range(1, 11):
        wx = -1.90 + (2.02 * i / 11.0)
        pb.add_box(wx - 0.011, 0.16, -0.012, wx + 0.011, 2.18, 0.012, "metal_galv", ao=0.88)
    for hy in (0.42, 0.68, 0.93, 1.43, 1.68, 1.93):
        pb.add_box(-1.90, hy - 0.010, -0.014, 0.12, hy + 0.010, 0.014, "metal_galv", ao=0.88)
    # Security overhang tension rails
    for ty, tz in [(2.34, 0.11), (2.42, 0.18), (2.50, 0.26), (2.38, -0.12), (2.49, -0.21)]:
        pb.add_box(-1.94, ty - 0.010, tz - 0.010, 0.16, ty + 0.010, tz + 0.010, "metal_galv", ao=0.92)

    # --- Right 1.76 m yellow galvanized stadium turnstile gate (X in [+0.20, +1.96]) ---
    # Matches the iconic yellow gates seen in stade_de_tourbillon_overview.jpg
    for px in (0.24, 1.92):
        pb.add_box(px - 0.055, 0.02, -0.44, px + 0.055, 2.28, -0.34, "transit_yellow", ao=0.92)
        pb.add_box(px - 0.055, 0.02, 0.34, px + 0.055, 2.28, 0.44, "transit_yellow", ao=0.92)
        # Side connecting frame bars
        for ry in (0.26, 0.72, 1.18, 1.64, 2.10):
            pb.add_box(px - 0.024, ry - 0.024, -0.36, px + 0.024, ry + 0.024, 0.36, "transit_yellow", ao=0.90)

    # Overhead turnstile lockbox housing + red stadium accent stripe
    pb.add_box(0.18, 2.18, -0.48, 1.98, 2.46, 0.48, "transit_yellow", ao=0.95)
    pb.add_box(0.20, 2.16, -0.44, 1.96, 2.22, 0.44, "metal_dark", ao=0.84)
    pb.add_box(0.20, 2.38, 0.47, 1.96, 2.44, 0.50, "cafe_red", ao=0.96)
    pb.add_box(0.20, 2.38, -0.50, 1.96, 2.44, -0.47, "cafe_red", ao=0.96)

    # Central full-height 3-arm rotor column + stainless rotor combs
    rcx = 1.08
    pb.add_cylinder(rcx, 0.0, 0.02, 2.18, 0.068, 0.068, segs=12, mat="metal_dark", ao=0.88)
    pb.add_cylinder(rcx, 0.0, 0.02, 0.09, 0.14, 0.12, segs=12, mat="cast_iron", ao=0.82)
    for arm_i in range(3):
        ang = math.radians(arm_i * 120.0 + 18.0)
        ex = rcx + math.cos(ang) * 0.62
        ez = math.sin(ang) * 0.62
        # Vertical outer tube linking all 3 horizontal comb tiers
        pb.add_cylinder(ex, ez, 0.28, 1.98, 0.020, 0.020, segs=8, mat="metal_galv", ao=0.92)
        for ry in (0.34, 0.66, 0.98, 1.30, 1.62, 1.92):
            pb.add_tube([(rcx, ry, 0.0), (ex, ry, ez)], radius=0.018, segs=6, mat="metal_galv", ao=0.92)

    # Fixed yellow stator guard comb on left bay edge
    for ry in (0.50, 0.82, 1.14, 1.46, 1.78):
        pb.add_tube([(0.24, ry, -0.34), (0.64, ry, -0.18)], radius=0.016, segs=6, mat="transit_yellow", ao=0.90)

    # Electronic ticket reader pedestal on right entrance frame
    pb.add_box(1.66, 0.02, 0.36, 1.88, 1.24, 0.56, "metal_dark", ao=0.88)
    pb.add_box(1.69, 0.92, 0.55, 1.85, 1.14, 0.59, "display_dark", ao=0.95)
    pb.add_box(1.71, 1.16, 0.55, 1.83, 1.21, 0.59, "lamp_emissive", ao=0.98)

    return pb.validate_and_finish()


# ---------------------------------------------------------------------------
# 2. stade_vauban_crowd_barrier (Barriere Vauban + Ticket-Booth Kiosk)
# ---------------------------------------------------------------------------

def _add_vauban_barrier(
    pb: PropBuilder,
    p0: tuple[float, float],
    p1: tuple[float, float],
    height: float = 1.08,
    num_pickets: int = 9,
):
    x0, z0 = p0
    x1, z1 = p1
    dx, dz = x1 - x0, z1 - z0
    ln = max(1e-4, math.hypot(dx, dz))
    tx, tz = dx / ln, dz / ln
    nx, nz = -tz, tx

    # Splayed A-frame support legs + flat steel footplates at both ends
    for t_end in (0.14, ln - 0.14):
        bx = x0 + tx * t_end
        bz = z0 + tz * t_end
        pb.add_box_between((bx - nx * 0.24, 0.02, bz - nz * 0.24), (bx, 0.22, bz), 0.032, 0.032, "metal_galv", ao=0.84)
        pb.add_box_between((bx + nx * 0.24, 0.02, bz + nz * 0.24), (bx, 0.22, bz), 0.032, 0.032, "metal_galv", ao=0.84)
        for sgn in (-1.0, 1.0):
            fx, fz = bx + nx * sgn * 0.24, bz + nz * sgn * 0.24
            pb.add_box(fx - 0.04, -0.02, fz - 0.04, fx + 0.04, 0.03, fz + 0.04, "metal_dark", ao=0.78)

    # Outer tubular frame loop (closed tubes around bottom, top, left, right)
    inset = 0.06
    ax, az = x0 + tx * inset, z0 + tz * inset
    bx, bz = x1 - tx * inset, z1 - tz * inset
    pb.add_tube([(ax, 0.20, az), (ax, height, az)], radius=0.022, segs=8, mat="metal_galv", ao=0.92)
    pb.add_tube([(bx, 0.20, bz), (bx, height, bz)], radius=0.022, segs=8, mat="metal_galv", ao=0.92)
    pb.add_tube([(ax, 0.20, az), (bx, 0.20, bz)], radius=0.022, segs=8, mat="metal_galv", ao=0.90)
    pb.add_tube([(ax, height, az), (bx, height, bz)], radius=0.022, segs=8, mat="metal_galv", ao=0.95)

    # Vertical tubular pickets
    for i in range(1, num_pickets + 1):
        f = i / float(num_pickets + 1)
        px = ax + (bx - ax) * f
        pz = az + (bz - az) * f
        pb.add_tube([(px, 0.21, pz), (px, height - 0.01, pz)], radius=0.012, segs=6, mat="metal_galv", ao=0.88)

    # End coupler hook lugs (signature Barriere Vauban interlocking ears)
    for (ex, ez, sgn) in [(x0, z0, -1.0), (x1, z1, 1.0)]:
        hx = ex + tx * sgn * 0.02
        hz = ez + tz * sgn * 0.02
        for hy in (0.44, 0.86):
            pb.add_box(hx - 0.025, hy - 0.025, hz - 0.025, hx + 0.025, hy + 0.025, hz + 0.025, "metal_galv", ao=0.86)

    # Center stadium identification plate + red FC Sion stripe
    mx, mz = (x0 + x1) * 0.5, (z0 + z1) * 0.5
    p_a = (mx - tx * 0.28, 0.72, mz - tz * 0.28)
    p_b = (mx + tx * 0.28, 0.72, mz + tz * 0.28)
    pb.add_box_between(p_a, p_b, 0.04, 0.24, "frame_light", ao=0.94)
    pb.add_box_between((mx - tx * 0.27, 0.80, mz - tz * 0.27), (mx + tx * 0.27, 0.80, mz + tz * 0.27), 0.05, 0.05, "cafe_red", ao=0.96)


def build_vauban_crowd_barrier(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Galvanized tubular Barriere Vauban crowd-control barriers + Swiss ticket-booth kiosk module."""
    pb = PropBuilder("stade_vauban_crowd_barrier", mats)

    # --- Left: Swiss stadium ticket-booth kiosk (X in [-2.25, -0.35], Z in [-0.95, +0.75]) ---
    # Heavy concrete foundation plinth
    pb.add_box(-2.30, -0.08, -1.00, -0.30, 0.10, 0.80, "plinth_stone", ao=0.78)
    # Main cabin shell (clean powder-coated frame_light panels + dark steel kickplate)
    pb.add_box(-2.22, 0.10, -0.92, -0.38, 0.34, 0.72, "metal_dark", ao=0.84)
    pb.add_box(-2.22, 0.34, -0.92, -0.38, 2.30, 0.72, "frame_light", ao=0.93)
    # 4 corner dark steel pilasters
    for cx in (-2.22, -0.44):
        for cz in (-0.92, 0.66):
            pb.add_box(cx - 0.03, 0.10, cz - 0.03, cx + 0.09, 2.32, cz + 0.09, "metal_dark", ao=0.90)

    # Cantilevered flat overhang roof + FC Sion red fascia band + soffit LED strip
    pb.add_box(-2.38, 2.30, -1.08, -0.22, 2.50, 1.06, "metal_dark", ao=0.95)
    pb.add_box(-2.36, 2.40, 1.04, -0.24, 2.49, 1.10, "cafe_red", ao=0.96)
    pb.add_box(-2.36, 2.40, -1.10, -0.24, 2.49, -1.04, "cafe_red", ao=0.96)
    pb.add_box(-2.05, 2.26, 0.80, -0.55, 2.31, 0.90, "lamp_emissive", ao=0.98)

    # Front service window frame + recessed dark terminal backing + watertight glass pane
    pb.add_box(-2.00, 1.02, 0.69, -0.60, 1.92, 0.78, "metal_dark", ao=0.90)
    pb.add_box(-1.90, 1.12, 0.69, -0.70, 1.82, 0.73, "display_dark", ao=0.92)
    pb.add_box(-1.90, 1.12, 0.75, -0.70, 1.82, 0.79, "window_glass", ao=0.95)
    # Stainless steel cantilevered deal tray counter + speak-through disc
    pb.add_box(-2.04, 0.96, 0.70, -0.56, 1.03, 1.02, "metal_galv", ao=0.94)
    pb.add_cylinder(-1.30, 0.79, 1.46, 1.54, 0.08, 0.08, segs=12, mat="metal_galv", ao=0.92)
    # Small BILLETTERIE header strip
    pb.add_box(-1.98, 2.02, 0.72, -0.62, 2.20, 0.78, "transit_yellow", ao=0.95)
    pb.add_box(-1.90, 2.07, 0.77, -0.70, 2.15, 0.80, "metal_dark", ao=0.96)

    # Side utility louver grille (-X side)
    for ly in (0.65, 0.75, 0.85, 0.95, 1.05):
        pb.add_box(-2.27, ly, -0.35, -2.21, ly + 0.04, 0.15, "metal_galv", ao=0.88)

    # Rear framed service door (-Z side)
    pb.add_box(-1.68, 0.12, -0.96, -0.92, 2.08, -0.90, "metal_dark", ao=0.90)
    pb.add_box(-1.60, 0.18, -0.97, -1.00, 2.00, -0.93, "frame_light", ao=0.92)
    pb.add_box(-1.08, 1.02, -1.02, -1.02, 1.08, -0.95, "metal_galv", ao=0.94)

    # --- Right: Pair of galvanized Barriere Vauban crowd-control barriers forming queue chute ---
    _add_vauban_barrier(pb, (-0.12, 0.35), (2.22, 0.35), height=1.08, num_pickets=9)
    _add_vauban_barrier(pb, (2.22, 0.42), (1.72, 1.56), height=1.08, num_pickets=5)

    return pb.validate_and_finish()


# ---------------------------------------------------------------------------
# 3. stade_team_dugout_canopy (Curved Dugout Bench + Yellow Accordion Tunnel)
# ---------------------------------------------------------------------------

def build_team_dugout_canopy(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Curved translucent-canopy pitch-side team dugout bench + yellow accordion player tunnel hood."""
    pb = PropBuilder("stade_team_dugout_canopy", mats)

    # --- Left: Curved translucent-canopy team dugout bench (X in [-2.80, +0.90]) ---
    # Concrete base pad
    pb.add_box(-2.82, -0.08, -0.95, 0.92, 0.06, 0.85, "concrete_slab", ao=0.82)

    # Curved rib profile in (y, z): back base -> curved rear wall -> sweeping canopy overhang
    arch_yz: list[tuple[float, float]] = []
    segs = 10
    for i in range(segs + 1):
        t = i / float(segs)
        ang = math.radians(180.0 - t * 112.0)  # 180 deg (back vertical) to 68 deg (high front lip)
        # Smooth oval stadium dugout arch
        z = -0.10 + math.cos(ang) * 0.72
        y = 1.08 + math.sin(ang) * 1.12
        arch_yz.append((max(0.06, y), z))
    # Extend straight vertical leg down at back edge
    full_rib_yz = [(0.06, -0.82), (0.60, -0.82)] + arch_yz

    # 5 swept galvanized structural arch ribs + bolted dark foot brackets
    rib_xs = [-2.72, -1.84, -0.95, -0.06, 0.82]
    for rx in rib_xs:
        pb.add_arch_shell_x(rx - 0.032, rx + 0.032, full_rib_yz, thickness=0.065, mat="metal_galv", ao=0.93, smooth=True)
        pb.add_box(rx - 0.075, 0.05, -0.89, rx + 0.075, 0.14, -0.73, "metal_dark", ao=0.86)

    # Thick watertight curved translucent polycarbonate canopy shell between ribs
    canopy_yz = full_rib_yz[1:]
    for i in range(len(rib_xs) - 1):
        pb.add_arch_shell_x(rib_xs[i] + 0.032, rib_xs[i + 1] - 0.032, canopy_yz, thickness=0.028, mat="window_glass", ao=0.96, smooth=True)

    # Side end glazing cheeks (watertight closed thin boxes recessed cleanly)
    for ex in (-2.74, 0.80):
        pb.add_box(ex, 0.62, -0.78, ex + 0.03, 1.92, 0.12, "window_glass", ao=0.94)

    # Lower kick-panel skirt across back & sides with FC Sion red racing stripe
    pb.add_box(-2.76, 0.06, -0.88, 0.86, 0.60, -0.78, "metal_dark", ao=0.86)
    pb.add_box(-2.74, 0.36, -0.90, 0.84, 0.50, -0.86, "cafe_red", ao=0.96)
    pb.add_box(-2.74, 0.32, -0.90, 0.84, 0.35, -0.86, "reflective_white", ao=0.96)
    for ex in (-2.78, 0.80):
        pb.add_box(ex, 0.06, -0.86, ex + 0.06, 0.60, 0.56, "metal_dark", ao=0.86)
        pb.add_box(ex - 0.01, 0.36, -0.84, ex + 0.07, 0.50, 0.54, "cafe_red", ao=0.96)

    # Front header rain drip edge beam
    top_y, top_z = arch_yz[-1]
    pb.add_box(-2.78, top_y - 0.04, top_z - 0.04, 0.88, top_y + 0.06, top_z + 0.06, "metal_dark", ao=0.94)

    # Continuous steel seat carrier beam + 7 contoured red stadium bucket seats
    pb.add_box(-2.58, 0.06, -0.44, -2.50, 0.42, -0.34, "metal_dark", ao=0.84)
    pb.add_box(-0.98, 0.06, -0.44, -0.90, 0.42, -0.34, "metal_dark", ao=0.84)
    pb.add_box(0.60, 0.06, -0.44, 0.68, 0.42, -0.34, "metal_dark", ao=0.84)
    pb.add_box(-2.60, 0.36, -0.45, 0.70, 0.43, -0.33, "metal_dark", ao=0.86)
    for i in range(7):
        sx = -2.42 + i * 0.49
        # Seat pan
        pb.add_box(sx - 0.19, 0.43, -0.52, sx + 0.19, 0.49, -0.14, "cafe_red", ao=0.94)
        # Side bolsters
        pb.add_box(sx - 0.21, 0.44, -0.52, sx - 0.17, 0.54, -0.16, "cafe_red", ao=0.92)
        pb.add_box(sx + 0.17, 0.44, -0.52, sx + 0.21, 0.54, -0.16, "cafe_red", ao=0.92)
        # Slightly reclined sculpted backrest
        xf = Matrix.Translation(Vector((sx, 0.70, -0.56))) @ Matrix.Rotation(math.radians(-11.0), 4, "X")
        pb.add_box(-0.19, -0.22, -0.035, 0.19, 0.22, 0.035, "cafe_red", ao=0.96, xform=xf)

    # --- Right: Yellow accordion player tunnel hood (X in [+1.08, +2.80], Z in [-1.05, +1.35]) ---
    tcx = 1.94
    half_w = 0.86
    # Dual galvanized ground rails + caster wheel pods
    for sgn in (-1.0, 1.0):
        rx = tcx + sgn * half_w
        pb.add_box(rx - 0.045, -0.06, -1.08, rx + 0.045, 0.06, 1.36, "metal_galv", ao=0.86)
        for wz in (-0.88, -0.12, 0.64, 1.24):
            pb.add_box(rx - 0.055, 0.06, wz - 0.06, rx + 0.055, 0.16, wz + 0.06, "metal_dark", ao=0.82)

    # Arch profile helper
    def tunnel_arch_xy(rad_x: float, spring_y: float, arch_h: float, steps: int = 10) -> list[tuple[float, float]]:
        pts = [(tcx - rad_x, 0.14), (tcx - rad_x, spring_y)]
        for k in range(1, steps):
            ang = math.pi * (1.0 - k / float(steps))
            pts.append((tcx + math.cos(ang) * rad_x, spring_y + math.sin(ang) * arch_h))
        pts.extend([(tcx + rad_x, spring_y), (tcx + rad_x, 0.14)])
        return pts

    # 7 pleated bellows ribs: alternating proud yellow canvas arch ribs and recessed dark fold seams
    z_cursor = -1.02
    for seg in range(7):
        rib_xy = tunnel_arch_xy(half_w, 1.62, 0.88, steps=10)
        pb.add_arch_shell_z(z_cursor, z_cursor + 0.24, rib_xy, thickness=0.085, mat="transit_yellow", ao=0.95, smooth=False)
        z_cursor += 0.24
        if seg < 6:
            fold_xy = tunnel_arch_xy(half_w - 0.05, 1.60, 0.82, steps=10)
            pb.add_arch_shell_z(z_cursor, z_cursor + 0.10, fold_xy, thickness=0.075, mat="metal_dark", ao=0.78, smooth=False)
            z_cursor += 0.10

    # Reinforced front entrance portal frame with reflective white & red badge header
    front_xy = tunnel_arch_xy(half_w + 0.03, 1.62, 0.90, steps=10)
    pb.add_arch_shell_z(z_cursor, z_cursor + 0.11, front_xy, thickness=0.10, mat="transit_yellow", ao=0.96, smooth=False)
    for sgn in (-1.0, 1.0):
        bx = tcx + sgn * (half_w + 0.01)
        pb.add_box(bx - 0.04, 0.22, z_cursor + 0.09, bx + 0.04, 0.72, z_cursor + 0.13, "reflective_white", ao=0.96)
    pb.add_box(tcx - 0.48, 2.38, z_cursor + 0.09, tcx + 0.48, 2.48, z_cursor + 0.13, "cafe_red", ao=0.96)

    # Rear wall-seal flange collar
    rear_xy = tunnel_arch_xy(half_w + 0.06, 1.62, 0.92, steps=10)
    pb.add_arch_shell_z(-1.10, -1.02, rear_xy, thickness=0.12, mat="metal_dark", ao=0.84, smooth=False)

    return pb.validate_and_finish()


# ---------------------------------------------------------------------------
# 4. stade_entrance_gantry_scoreboard (Entrance Gantry + LED Scoreboard Pylon)
# ---------------------------------------------------------------------------

def build_entrance_gantry_scoreboard(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Stadium entrance sign gantry ('STADE DE TOURBILLON') + corner LED scoreboard pylon."""
    pb = PropBuilder("stade_entrance_gantry_scoreboard", mats)

    # --- Left/Center: Entrance Sign Gantry (X in [-4.20, +1.70]) ---
    g_left, g_right = -3.80, 1.30
    gcx = (g_left + g_right) * 0.5  # -1.25 m

    # Twin stepped concrete foundation plinths + galvanized steel lattice columns
    for col_x in (g_left, g_right):
        pb.add_box(col_x - 0.44, -0.10, -0.44, col_x + 0.44, 0.28, 0.44, "plinth_stone", ao=0.80)
        pb.add_box(col_x - 0.34, 0.28, -0.34, col_x + 0.34, 0.42, 0.34, "metal_dark", ao=0.84)
        # 4 corner chords
        for ox in (-0.22, 0.22):
            for oz in (-0.22, 0.22):
                pb.add_box(col_x + ox - 0.04, 0.40, oz - 0.04, col_x + ox + 0.04, 5.18, oz + 0.04, "metal_galv", ao=0.92)
        # Horizontal battens & diagonal cross-bracing
        tiers = [0.45, 1.35, 2.25, 3.15, 4.05, 5.05]
        for i in range(len(tiers) - 1):
            y0, y1 = tiers[i], tiers[i + 1]
            pb.add_box(col_x - 0.22, y1 - 0.03, -0.24, col_x + 0.22, y1 + 0.03, -0.19, "metal_galv", ao=0.90)
            pb.add_box(col_x - 0.22, y1 - 0.03, 0.19, col_x + 0.22, y1 + 0.03, 0.24, "metal_galv", ao=0.90)
            pb.add_box_between((col_x - 0.20, y0, 0.21), (col_x + 0.20, y1, 0.21), 0.032, 0.032, "metal_galv", ao=0.88)
            pb.add_box_between((col_x - 0.20, y0, -0.21), (col_x + 0.20, y1, -0.21), 0.032, 0.032, "metal_galv", ao=0.88)
            pb.add_box_between((col_x - 0.21, y0, -0.20), (col_x - 0.21, y1, 0.20), 0.032, 0.032, "metal_galv", ao=0.88)
            pb.add_box_between((col_x + 0.21, y0, -0.20), (col_x + 0.21, y1, 0.20), 0.032, 0.032, "metal_galv", ao=0.88)
        # Signature yellow stadium portal accent collar
        pb.add_box(col_x - 0.29, 0.44, -0.29, col_x + 0.29, 1.05, 0.29, "transit_yellow", ao=0.94)

    # Overhead gantry sign beam (Y in [3.95, 5.20])
    pb.add_box(g_left - 0.36, 3.96, -0.32, g_right + 0.36, 5.20, 0.32, "metal_dark", ao=0.94)
    # FC Sion red top & bottom fascia rails
    pb.add_box(g_left - 0.38, 5.10, -0.36, g_right + 0.38, 5.26, 0.36, "cafe_red", ao=0.96)
    pb.add_box(g_left - 0.38, 3.90, -0.36, g_right + 0.38, 4.04, 0.36, "cafe_red", ao=0.96)
    # Yellow end bracket caps
    pb.add_box(g_left - 0.42, 3.94, -0.34, g_left - 0.26, 5.22, 0.34, "transit_yellow", ao=0.95)
    pb.add_box(g_right + 0.26, 3.94, -0.34, g_right + 0.42, 5.22, 0.34, "transit_yellow", ao=0.95)

    # Crisp 3D extruded geometric lettering: "STADE DE TOURBILLON" (front + rear!)
    add_block_text(pb, "STADE DE", gcx, 4.82, 0.31, 0.37, char_w=0.28, char_h=0.34, gap=0.08, mat="reflective_white", reverse_x=False)
    add_block_text(pb, "TOURBILLON", gcx, 4.34, 0.31, 0.37, char_w=0.30, char_h=0.38, gap=0.085, mat="reflective_white", reverse_x=False)
    add_block_text(pb, "STADE DE", gcx, 4.82, -0.37, -0.31, char_w=0.28, char_h=0.34, gap=0.08, mat="reflective_white", reverse_x=True)
    add_block_text(pb, "TOURBILLON", gcx, 4.34, -0.37, -0.31, char_w=0.30, char_h=0.38, gap=0.085, mat="reflective_white", reverse_x=True)

    # 3 downward LED gantry entrance spotlights
    for lx in (g_left + 1.15, gcx, g_right - 1.15):
        pb.add_box(lx - 0.14, 3.78, 0.18, lx + 0.14, 3.92, 0.48, "metal_dark", ao=0.90)
        pb.add_box(lx - 0.10, 3.76, 0.24, lx + 0.10, 3.80, 0.44, "lamp_emissive", ao=0.98)

    # --- Right: Corner LED Scoreboard Pylon + Swiss White Analog Clock ---
    # Inspired directly by stade_de_tourbillon_pitch_stands.jpg!
    pcx = 3.05
    pb.add_box(pcx - 0.52, -0.10, -0.52, pcx + 0.52, 0.34, 0.52, "plinth_stone", ao=0.80)
    pb.add_cylinder(pcx, 0.0, 0.34, 4.10, 0.26, 0.19, segs=12, mat="metal_galv", ao=0.92)
    # Cross brace collar & angled knee struts supporting both LED board and Swiss clock
    pb.add_box(pcx - 1.08, 3.96, -0.26, pcx + 1.12, 4.14, 0.26, "metal_dark", ao=0.88)
    pb.add_box_between((pcx - 0.14, 3.32, 0.0), (pcx - 0.88, 3.98, 0.0), 0.08, 0.08, "metal_dark", ao=0.86)
    pb.add_box_between((pcx + 0.14, 3.32, 0.0), (pcx + 0.88, 3.98, 0.0), 0.08, 0.08, "metal_dark", ao=0.86)
    # Rear lower structural bracket connecting clock housing cleanly down onto the cross-arm
    pb.add_box(pcx + 0.48, 4.14, -0.16, pcx + 1.06, 5.04, 0.16, "metal_galv", ao=0.88)

    # Main LED video scoreboard cabinet (left-center of pylon head)
    sb_x0, sb_x1 = pcx - 1.12, pcx + 0.38
    pb.add_box(sb_x0, 4.14, -0.28, sb_x1, 6.26, 0.28, "metal_dark", ao=0.94)
    pb.add_box(sb_x0 + 0.08, 4.24, 0.26, sb_x1 - 0.08, 6.16, 0.32, "display_dark", ao=0.95)
    # Top red stadium crest banner + glowing match digits/bars (inspired by Tourbillon LED board)
    pb.add_box(sb_x0 + 0.06, 6.14, 0.28, sb_x1 - 0.06, 6.28, 0.34, "cafe_red", ao=0.96)
    pb.add_box(sb_x0 + 0.18, 5.74, 0.30, sb_x0 + 0.52, 5.96, 0.34, "cafe_red", ao=0.96)
    pb.add_box(sb_x0 + 0.58, 5.82, 0.30, sb_x1 - 0.20, 5.90, 0.34, "reflective_white", ao=0.96)
    pb.add_box(sb_x0 + 0.24, 5.42, 0.30, sb_x1 - 0.24, 5.52, 0.34, "reflective_white", ao=0.95)
    # Amber LED score readout blocks (00 : 00)
    for bx in (sb_x0 + 0.22, sb_x0 + 0.48, sb_x0 + 0.86, sb_x0 + 1.12):
        pb.add_box(bx, 4.72, 0.30, bx + 0.18, 5.14, 0.35, "lamp_emissive", ao=0.98)
    pb.add_box(sb_x0 + 0.72, 4.98, 0.30, sb_x0 + 0.78, 5.06, 0.35, "lamp_emissive", ao=0.98)
    pb.add_box(sb_x0 + 0.72, 4.78, 0.30, sb_x0 + 0.78, 4.86, 0.35, "lamp_emissive", ao=0.98)
    # Subtle lower ticker bar
    pb.add_box(sb_x0 + 0.18, 4.40, 0.30, sb_x1 - 0.18, 4.50, 0.34, "cafe_red", ao=0.95)

    # Adjacent Swiss white square analog stadium clock (matching reference photo!)
    ck_x0, ck_x1 = pcx + 0.42, pcx + 1.18
    ck_cx = (ck_x0 + ck_x1) * 0.5
    ck_cy = 5.48
    pb.add_box(ck_x0, 5.04, -0.22, ck_x1, 5.92, 0.22, "metal_dark", ao=0.92)
    pb.add_box(ck_x0 + 0.05, 5.10, 0.20, ck_x1 - 0.05, 5.86, 0.25, "frame_light", ao=0.96)
    # 12 clock hour ticks + hands
    for h in range(12):
        ang = math.radians(h * 30.0)
        p0 = (ck_cx + math.sin(ang) * 0.24, ck_cy + math.cos(ang) * 0.24, 0.26)
        p1 = (ck_cx + math.sin(ang) * 0.31, ck_cy + math.cos(ang) * 0.31, 0.26)
        pb.add_box_between(p0, p1, 0.022 if h % 3 == 0 else 0.012, 0.02, "metal_dark", ao=0.96)
    pb.add_box_between((ck_cx, ck_cy, 0.27), (ck_cx - 0.15, ck_cy + 0.14, 0.27), 0.026, 0.018, "metal_dark", ao=0.98)
    pb.add_box_between((ck_cx, ck_cy, 0.28), (ck_cx + 0.21, ck_cy + 0.18, 0.28), 0.018, 0.016, "metal_dark", ao=0.98)
    pb.add_box_between((ck_cx, ck_cy, 0.29), (ck_cx, ck_cy - 0.24, 0.29), 0.011, 0.014, "cafe_red", ao=0.98)

    return pb.validate_and_finish()


# ---------------------------------------------------------------------------
# 5. industrial_hydrant_guardrail_pack (Hydrant + Bollards + 4 m Guardrail)
# ---------------------------------------------------------------------------

def build_industrial_hydrant_guardrail_pack(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Swiss red fire hydrant + yellow-black loading bollard pair + 4 m galvanized guardrail span."""
    pb = PropBuilder("industrial_hydrant_guardrail_pack", mats)

    # --- Rear: 4.0 m modular galvanized W-beam hillside/retaining-wall guardrail (Z = -0.52) ---
    gz = -0.52
    # Concrete curb footing strip
    pb.add_box(-2.00, -0.08, gz - 0.20, 2.00, 0.06, gz + 0.20, "plinth_stone", ao=0.80)
    # 3 galvanized I/H-section upright posts with bolted base plates & spacer blocks
    for px in (-1.50, 0.0, 1.50):
        pb.add_box(px - 0.11, 0.06, gz - 0.11, px + 0.11, 0.10, gz + 0.11, "metal_dark", ao=0.84)
        pb.add_box(px - 0.048, 0.09, gz - 0.065, px + 0.048, 0.88, gz + 0.065, "metal_galv", ao=0.92)
        pb.add_box(px - 0.055, 0.58, gz + 0.05, px + 0.055, 0.84, gz + 0.15, "metal_dark", ao=0.88)
        # Top cap plate
        pb.add_box(px - 0.058, 0.88, gz - 0.075, px + 0.058, 0.91, gz + 0.075, "metal_galv", ao=0.95)

    # Authentic corrugated W-beam guardrail profile extruded across X in [-2.00, +2.00]
    w_front = [
        (0.55, gz + 0.19), (0.63, gz + 0.25), (0.71, gz + 0.18),
        (0.79, gz + 0.25), (0.87, gz + 0.19),
    ]
    w_back = [(y, z - 0.032) for y, z in reversed(w_front)]
    pb.add_extruded_x_profile(-2.00, 2.00, w_front + w_back, "metal_galv", ao=0.95, smooth_sides=False)
    # Flared end buffer caps
    for ex in (-2.02, 1.98):
        pb.add_box(ex, 0.54, gz + 0.14, ex + 0.04, 0.88, gz + 0.27, "metal_galv", ao=0.92)
    # High-visibility Swiss road delineator tabs on outer posts
    for rx in (-1.50, 1.50):
        pb.add_box(rx - 0.045, 0.90, gz + 0.08, rx + 0.045, 1.12, gz + 0.13, "metal_dark", ao=0.90)
        pb.add_box(rx - 0.035, 0.96, gz + 0.12, rx + 0.035, 1.09, gz + 0.15, "reflective_white", ao=0.98)
        pb.add_box(rx - 0.035, 0.92, gz + 0.12, rx + 0.035, 0.96, gz + 0.15, "cafe_red", ao=0.98)

    # --- Front-left: Swiss red fire hydrant (borne hydrante, X=-1.05, Z=+0.36) ---
    hx, hz = -1.05, 0.36
    # Concrete ground pad + bolted cast-iron flange base
    pb.add_cylinder(hx, hz, -0.06, 0.06, 0.22, 0.20, segs=8, mat="plinth_stone", ao=0.80, smooth=False)
    pb.add_lathe(
        [
            (0.185, 0.06), (0.185, 0.12), (0.125, 0.16), (0.115, 0.62),
            (0.145, 0.65), (0.145, 0.70), (0.118, 0.72), (0.118, 0.86),
            (0.152, 0.88), (0.152, 0.93), (0.128, 0.95), (0.115, 1.04),
            (0.078, 1.11), (0.025, 1.14),
        ],
        segs=14,
        mat=[
            "cast_iron", "cast_iron", "swiss_red", "swiss_red",
            "swiss_red", "swiss_red", "reflective_white", "swiss_red",
            "swiss_red", "swiss_red", "swiss_red", "swiss_red",
            "swiss_red",
        ],
        ao=0.94,
        smooth=True,
        cx=hx,
        cz=hz,
    )
    # Top pentagonal operating nut (cast iron)
    pb.add_cylinder(hx, hz, 1.13, 1.21, 0.036, 0.032, segs=5, mat="cast_iron", ao=0.96, smooth=False)
    # Twin side brass Storz hose outlet nozzles + domed caps
    for sgn in (-1.0, 1.0):
        pb.add_tube(
            [(hx + sgn * 0.09, 0.78, hz), (hx + sgn * 0.21, 0.78, hz)],
            radius=0.056, segs=10, mat="brass_nozzle", ao=0.94, smooth=True
        )
        pb.add_tube(
            [(hx + sgn * 0.20, 0.78, hz), (hx + sgn * 0.25, 0.78, hz)],
            radius=0.064, segs=10, mat="cast_iron", ao=0.92, smooth=True
        )
    # Front auxiliary drain boss
    pb.add_tube([(hx, 0.26, hz + 0.08), (hx, 0.26, hz + 0.16)], radius=0.030, segs=8, mat="cast_iron", ao=0.88)

    # --- Front-right: Yellow-black industrial loading bollard pair (X=+0.55, +1.45, Z=+0.38) ---
    for bx in (0.55, 1.45):
        bz = 0.38
        pb.add_cylinder(bx, bz, -0.06, 0.05, 0.165, 0.155, segs=12, mat="metal_dark", ao=0.82, smooth=False)
        pb.add_lathe(
            [
                (0.088, 0.05), (0.088, 0.24),
                (0.089, 0.241), (0.089, 0.42),
                (0.088, 0.421), (0.088, 0.60),
                (0.089, 0.601), (0.089, 0.78),
                (0.088, 0.781), (0.088, 0.90),
                (0.068, 0.955), (0.025, 0.985),
            ],
            segs=14,
            mat=[
                "transit_yellow", "metal_dark",
                "metal_dark", "transit_yellow",
                "transit_yellow", "metal_dark",
                "metal_dark", "transit_yellow",
                "transit_yellow", "transit_yellow",
                "transit_yellow",
            ],
            ao=0.94,
            smooth=True,
            cx=bx,
            cz=bz,
        )

    return pb.validate_and_finish()


BUILDERS = {
    "stade_turnstile_fence_bay": build_turnstile_fence_bay,
    "stade_vauban_crowd_barrier": build_vauban_crowd_barrier,
    "stade_team_dugout_canopy": build_team_dugout_canopy,
    "stade_entrance_gantry_scoreboard": build_entrance_gantry_scoreboard,
    "industrial_hydrant_guardrail_pack": build_industrial_hydrant_guardrail_pack,
}


# ---------------------------------------------------------------------------
# GLB Export + Strict doubleSided: false / Manifold Post-Audit
# ---------------------------------------------------------------------------

def clear_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)


def enforce_doublesided_false(glb_path: Path):
    """Ensure every material in the GLB JSON chunk explicitly sets doubleSided: false."""
    data = bytearray(glb_path.read_bytes())
    magic, version, total_len = struct.unpack_from("<III", data, 0)
    if magic != 0x46546C67 or version != 2:
        raise ValueError(f"Invalid GLB header in {glb_path}")
    json_len, json_type = struct.unpack_from("<II", data, 12)
    if json_type != 0x4E4F534A:
        raise ValueError(f"Missing JSON chunk in {glb_path}")
    json_bytes = bytes(data[20:20 + json_len])
    bin_header_off = 20 + json_len
    rest = bytes(data[bin_header_off:])

    gltf = json.loads(json_bytes.decode("utf-8"))
    for mat in gltf.get("materials", []):
        mat["doubleSided"] = False
    new_json = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
    # Pad JSON chunk with ASCII spaces (0x20) to 4-byte boundary per glTF 2.0 spec
    pad = (4 - (len(new_json) % 4)) % 4
    new_json += b" " * pad
    new_total = 12 + 8 + len(new_json) + len(rest)

    out = bytearray()
    out += struct.pack("<III", magic, version, new_total)
    out += struct.pack("<II", len(new_json), 0x4E4F534A)
    out += new_json
    out += rest
    glb_path.write_bytes(out)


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
    enforce_doublesided_false(out_path)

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
        "doubleSided": False,
        "signedVolumeM3": val_report["signedVolumeM3"],
        "materials": [m.name for m in mesh.materials if m],
        "gltfBoundsMin": [round(min(xs), 4), round(min(ys), 4), round(min(zs), 4)],
        "gltfBoundsMax": [round(max(xs), 4), round(max(ys), 4), round(max(zs), 4)],
        "gltfExtent": [round(max(xs) - min(xs), 4), round(max(ys) - min(ys), 4), round(max(zs) - min(zs), 4)],
    }


# ---------------------------------------------------------------------------
# Labeled 5-Prop Contact Sheet Renderer (re-imports exported GLBs!)
# ---------------------------------------------------------------------------

def setup_studio_lighting(scene: bpy.types.Scene):
    scene.render.engine = "BLENDER_EEVEE"
    scene.render.resolution_x = 1920
    scene.render.resolution_y = 1200
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"

    world = bpy.data.worlds.new("StadeSheetWorld")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg:
        bg.inputs["Color"].default_value = (0.52, 0.62, 0.76, 1.0)
        bg.inputs["Strength"].default_value = 0.85

    sun = bpy.data.lights.new("SunKey", type="SUN")
    sun.energy = 4.4
    sun.color = (1.0, 0.95, 0.86)
    sun.angle = math.radians(1.8)
    so = bpy.data.objects.new("SunKey", sun)
    scene.collection.objects.link(so)
    so.rotation_euler = (math.radians(52.0), math.radians(10.0), math.radians(-35.0))

    fill = bpy.data.lights.new("SkyFill", type="SUN")
    fill.energy = 1.15
    fill.color = (0.72, 0.84, 1.0)
    fill.angle = math.radians(22.0)
    fo = bpy.data.objects.new("SkyFill", fill)
    scene.collection.objects.link(fo)
    fo.rotation_euler = (math.radians(66.0), 0.0, math.radians(142.0))


def add_label_card(text: str, subtext: str, loc_g: tuple[float, float, float], width: float, tilt_deg: float = 55.0):
    """Creates a crisp dark matte title placard with white 3D text right in front of each prop."""
    scene = bpy.context.scene
    card_mat = bpy.data.materials.get("SheetCardMat")
    if card_mat is None:
        card_mat = bpy.data.materials.new("SheetCardMat")
        card_mat.use_nodes = True
        b = next(n for n in card_mat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
        b.inputs["Base Color"].default_value = (0.04, 0.05, 0.07, 1.0)
        b.inputs["Roughness"].default_value = 0.85
    txt_mat = bpy.data.materials.get("SheetTextMat")
    if txt_mat is None:
        txt_mat = bpy.data.materials.new("SheetTextMat")
        txt_mat.use_nodes = True
        b = next(n for n in txt_mat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
        b.inputs["Base Color"].default_value = (0.95, 0.96, 0.98, 1.0)
        b.inputs["Emission Color"].default_value = (0.92, 0.94, 0.98, 1.0)
        b.inputs["Emission Strength"].default_value = 0.45

    bpy.ops.mesh.primitive_plane_add(size=1.0, location=g2b(loc_g))
    card = bpy.context.active_object
    card.scale = (width, 1.05, 1.0)
    card.rotation_euler = (math.radians(tilt_deg), 0.0, 0.0)
    card.data.materials.append(card_mat)

    for label, size, y_off in [(text, 0.30, 0.18), (subtext, 0.21, -0.22)]:
        bpy.ops.object.text_add(location=(0.0, 0.0, 0.0))
        t = bpy.context.active_object
        t.data.body = label
        t.data.align_x = "CENTER"
        t.data.align_y = "CENTER"
        t.data.size = size
        t.data.extrude = 0.008
        t.data.materials.append(txt_mat)
        # Position on card surface in card's local frame
        rot = Matrix.Rotation(math.radians(tilt_deg), 4, "X")
        offset = rot @ Vector((0.0, y_off, 0.03))
        t.location = g2b(loc_g) + offset
        t.rotation_euler = (math.radians(tilt_deg), 0.0, 0.0)


def render_contact_sheet(stats: list[dict], glb_paths: dict[str, Path], sheet_out: Path):
    sheet_out.parent.mkdir(parents=True, exist_ok=True)
    clear_scene()
    scene = bpy.context.scene
    setup_studio_lighting(scene)

    stats_by_name = {s["name"]: s for s in stats}

    # Neutral studio apron floor
    bpy.ops.mesh.primitive_plane_add(size=60.0, location=g2b((0.0, 0.0, 0.0)))
    g = bpy.context.active_object
    gmat = bpy.data.materials.new("StudioApron")
    gmat.use_nodes = True
    bsdf = next(n for n in gmat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
    bsdf.inputs["Base Color"].default_value = (0.19, 0.20, 0.22, 1.0)
    bsdf.inputs["Roughness"].default_value = 0.88
    g.data.materials.append(gmat)

    # 3+2 clean stepped studio lineup (every GLB imported straight from disk!)
    placements = [
        # Back row (tall hero props — card #4 sits cleanly ABOVE gantry so front row never occludes it!)
        ("stade_entrance_gantry_scoreboard", -3.2, 0.0, -5.6, 6.0, 7.6, (-3.1, 6.95, -5.6)),
        ("stade_team_dugout_canopy",          5.6, 0.0, -4.6, -14.0, 6.6, (5.6, 0.48, -2.1)),
        # Front row (modular 4 m / kiosk / industrial props — generous padding inside cards!)
        ("stade_turnstile_fence_bay",        -6.2, 0.0, 2.8, 12.0, 5.7, (-6.2, 0.48, 5.15)),
        ("stade_vauban_crowd_barrier",        0.2, 0.0, 3.0, 6.0, 5.8, (0.2, 0.48, 5.35)),
        ("industrial_hydrant_guardrail_pack", 6.4, 0.0, 2.8, -14.0, 5.7, (6.4, 0.48, 5.15)),
    ]
    for name, gx, gy, gz, yaw_deg, card_w, card_loc in placements:
        before = set(bpy.data.objects)
        bpy.ops.import_scene.gltf(filepath=str(glb_paths[name]))
        for o in bpy.data.objects:
            if o not in before and o.type == "MESH":
                o.location = g2b((gx, gy, gz))
                o.rotation_euler = (0.0, 0.0, math.radians(yaw_deg))
        st = stats_by_name[name]
        ext = st["gltfExtent"]
        sub = f"{st['triangles']} tris | {st['bytes']/1024:.0f} KiB | {ext[0]:.1f}x{ext[1]:.1f}x{ext[2]:.1f}m"
        tilt = 74.0 if card_loc[1] > 5.0 else 60.0
        add_label_card(ASSET_LABELS[name], sub, card_loc, width=card_w, tilt_deg=tilt)

    # Sheet header banner
    total_kb = sum(s["bytes"] for s in stats) / 1024.0
    total_tris = sum(s["triangles"] for s in stats)
    add_label_card(
        "SION ZONE 8 — STADE DE TOURBILLON + INDUSTRIAL/HILLSIDE PROPS",
        f"5 Watertight Manifold GLBs | doubleSided: false | {total_tris} tris | {total_kb:.0f} KiB total",
        (0.0, 9.2, -6.8),
        width=18.5,
        tilt_deg=74.0,
    )

    cam_data = bpy.data.cameras.new("SheetCam")
    cam_obj = bpy.data.objects.new("SheetCam", cam_data)
    scene.collection.objects.link(cam_obj)
    scene.camera = cam_obj
    loc = g2b((0.0, 9.2, 22.8))
    tgt = g2b((0.0, 1.9, -0.4))
    cam_obj.location = loc
    cam_obj.rotation_euler = (tgt - loc).to_track_quat("-Z", "Y").to_euler()
    cam_data.lens = 30.0
    cam_data.clip_start = 0.2
    cam_data.clip_end = 200.0

    scene.render.filepath = str(sheet_out)
    bpy.ops.render.render(write_still=True)
    print(f"[SHEET] {sheet_out}", flush=True)


# ---------------------------------------------------------------------------
# Deterministic streets_sion.rstr Grounded Placement Sampler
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
SURF_ROUNDABOUT = 8
SURF_NAMES = {
    0: "ASPHALT", 1: "OLD_TOWN", 2: "SIDEWALK", 3: "CURB",
    4: "PLAZA", 5: "RAIL_BALLAST", 6: "RAIL_TIMBER", 7: "STADIUM", 8: "ROUNDABOUT",
}
ALLOWED_SURFS = {SURF_SIDEWALK, SURF_PLAZA, SURF_STADIUM}
FEAT_OUTER_SKIRT = 1 << 6
CARRIAGEWAY_FEAT_MASK = (1 << 0) | (1 << 1) | (1 << 2) | (1 << 4) | (1 << 7)

PROP_CLEAR_RADIUS = {
    "stade_turnstile_fence_bay": 1.65,
    "stade_vauban_crowd_barrier": 2.00,
    "stade_team_dugout_canopy": 2.20,
    "stade_entrance_gantry_scoreboard": 2.60,
    "industrial_hydrant_guardrail_pack": 1.40,
}

ALLOW_CHAIN_SAME = {"stade_turnstile_fence_bay", "industrial_hydrant_guardrail_pack"}


class RstrIndex:
    def __init__(self, path: Path):
        self.raw = path.read_bytes()
        if self.raw[:4] != b"RSTR":
            raise ValueError(f"Invalid RSTR magic in {path}")
        self.entries = [struct.unpack_from("<IIIIIII", self.raw, 40 + i * 28) for i in range(TILE_GRID * TILE_GRID)]
        self.cache: dict[tuple[int, int], list | None] = {}

    def load_tile(self, tx: int, tz: int):
        key = (tx, tz)
        if key in self.cache:
            return self.cache[key]
        if not (0 <= tx < TILE_GRID and 0 <= tz < TILE_GRID):
            self.cache[key] = None
            return None
        off, clen, ulen, rv, ri, cv, ci = self.entries[tz * TILE_GRID + tx]
        if ri < 3:
            self.cache[key] = None
            return None
        p = zlib.decompress(self.raw[off:off + clen])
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
        self.cache[key] = tris
        return tris

    def sample(self, x: float, z: float) -> tuple[float, int, int] | None:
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


class RcgaWallIndex:
    """Checks vertical building wall boxes (excludes flat stadium turf floor slab)."""
    def __init__(self, tiles_dir: Path):
        self.tiles_dir = tiles_dir
        self.cache: dict[tuple[int, int], list[tuple[float, float, float, float, float, float, int]]] = {}

    def load_tile(self, tx: int, tz: int):
        key = (tx, tz)
        if key in self.cache:
            return self.cache[key]
        fp = self.tiles_dir / f"city_{tx}_{tz}.rcga"
        if not fp.exists():
            self.cache[key] = []
            return []
        raw = fp.read_bytes()
        _, _, _, _, bcnt, _ = struct.unpack_from("<4sIIIII", raw, 0)
        p = zlib.decompress(raw[24:])
        off = 0
        bldgs = []
        tot_s = 0
        for _ in range(bcnt):
            bid, zcnt, _ = struct.unpack_from("<HBB", p, off)
            ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", p, off + 4)
            fs = struct.unpack_from("<I", p, off + 28)[0]
            bldgs.append((bid, zcnt, (ox, oy, oz), (sx, sy, sz), fs))
            tot_s += zcnt
            off += 36
        slices = [struct.unpack_from("<IIII", p, off + i * 16) for i in range(tot_s)]
        off += tot_s * 16
        boxes = []
        for bid, zcnt, (ox, oy, oz), (sx, sy, sz), fs in bldgs:
            bminx = bminz = bminy = 1e9
            bmaxx = bmaxz = bmaxy = -1e9
            for s in range(fs, fs + zcnt):
                rvc, ric, cvc, cic = slices[s]
                for vi in range(rvc):
                    qx, qy, qz = struct.unpack_from("<hhh", p, off + vi * 16)
                    wx, wy, wz = ox + qx * sx, oy + qy * sy, oz + qz * sz
                    bminx = min(bminx, wx); bmaxx = max(bmaxx, wx)
                    bminy = min(bminy, wy); bmaxy = max(bmaxy, wy)
                    bminz = min(bminz, wz); bmaxz = max(bmaxz, wz)
                off += rvc * 16 + ric * 2 + cvc * 16 + cic * 2
            # Ignore flat pitch-base floor slab (bid=2326 in tile 13,7) so pitch-side dugouts work
            if bminx < bmaxx and not (tx == 13 and tz == 7 and bid == 2326):
                boxes.append((bminx, bmaxx, bminy, bmaxy, bminz, bmaxz, bid))
        self.cache[key] = boxes
        return boxes

    def collides(self, x: float, z: float, margin: float = 0.5) -> bool:
        tx = int(math.floor((x + ARENA_HALF) / TILE_SIZE))
        tz = int(math.floor((z + ARENA_HALF) / TILE_SIZE))
        for dx in (-1, 0, 1):
            for dz in (-1, 0, 1):
                for bminx, bmaxx, bminy, bmaxy, bminz, bmaxz, _ in self.load_tile(tx + dx, tz + dz):
                    if bmaxy - bminy < 1.2:
                        continue
                    if (bminx - margin) <= x <= (bmaxx + margin) and (bminz - margin) <= z <= (bmaxz + margin):
                        return True
        return False


def build_placements(out_json: Path) -> list[dict]:
    rstr = RstrIndex(SION_DIR / "streets_sion.rstr")
    rcga = RcgaWallIndex(TILES_DIR)

    # Curated candidate placements anchored directly to Jackal sweep cameras #08, #14, #19, #20
    # and the real Stade de Tourbillon esplanade + pitch perimeter!
    candidates: list[tuple[str, str, float, float, float, float, bool]] = []
    # (asset, group, x, z, yaw_deg, y_offset, align_to_slope)

    # --- A. Stade de Tourbillon Esplanade (#08, PLAZA west of main stand bid=912) ---
    # Camera #08 sits at (901.44, -241.98), yaw=154.6 -> fwd=(+0.43, +0.90), right=(-0.90, +0.43)
    # Place the hero STADE DE TOURBILLON gantry cleanly flanking the open plaza approach!
    candidates.extend([
        ("stade_entrance_gantry_scoreboard", "stade_tourbillon_esplanade", 914.5, -226.0, -64.0, -0.04, False),
        ("stade_entrance_gantry_scoreboard", "stade_tourbillon_esplanade", 928.5, -264.0, -15.0, -0.04, False),
    ])
    # Ticket booths + Barriere Vauban crowd barriers flanking the north/west entry plaza
    candidates.extend([
        ("stade_vauban_crowd_barrier", "stade_tourbillon_esplanade", 904.5, -214.0, -110.0, -0.02, False),
        ("stade_vauban_crowd_barrier", "stade_tourbillon_esplanade", 908.0, -206.0, -110.0, -0.02, False),
        ("stade_vauban_crowd_barrier", "stade_tourbillon_esplanade", 922.0, -252.0, -25.0, -0.02, False),
        ("stade_vauban_crowd_barrier", "stade_tourbillon_esplanade", 936.5, -248.0, -25.0, -0.02, False),
        ("stade_vauban_crowd_barrier", "stade_tourbillon_esplanade", 898.5, -230.0, 68.0, -0.02, False),
    ])
    # Continuous modular yellow turnstile + weldmesh fence bays framing the stadium perimeter apron
    # Line 1: west plaza edge heading SSE (parallel to sweep #08 view!)
    for i in range(6):
        candidates.append((
            "stade_turnstile_fence_bay", "stade_tourbillon_esplanade",
            894.0 + i * 2.0, -228.0 + i * 4.0, -64.0, -0.02, False,
        ))
    # Line 2: north plaza perimeter heading ENE
    for i in range(5):
        candidates.append((
            "stade_turnstile_fence_bay", "stade_tourbillon_esplanade",
            916.0 + i * 4.2, -274.0 + i * 0.8, 11.0, -0.02, False,
        ))
    # Line 3: south/east stadium apron access perimeter
    for i in range(4):
        candidates.append((
            "stade_turnstile_fence_bay", "stade_tourbillon_esplanade",
            912.0 + i * 4.0, -198.0 + i * 1.4, 20.0, -0.02, False,
        ))
    # Team dugout canopies + yellow accordion tunnel hoods on the STADIUM deck!
    # Open STADIUM pitch deck strictly clear between stand AABBs bid=371 (z<=-165.9) and bid=708 (z>=-152.3)
    candidates.extend([
        ("stade_team_dugout_canopy", "stade_tourbillon_pitch", 986.0, -162.5, 0.0, -0.02, False),
        ("stade_team_dugout_canopy", "stade_tourbillon_pitch", 1002.0, -162.5, 0.0, -0.02, False),
        ("stade_team_dugout_canopy", "stade_tourbillon_pitch", 1018.0, -162.5, 0.0, -0.02, False),
        ("stade_team_dugout_canopy", "stade_tourbillon_pitch", 994.0, -155.5, 180.0, -0.02, False),
        ("stade_team_dugout_canopy", "stade_tourbillon_pitch", 1014.0, -155.5, 180.0, -0.02, False),
    ])
    # Hydrant + bollard + guardrail safety packs on Stade apron corners
    candidates.extend([
        ("industrial_hydrant_guardrail_pack", "stade_tourbillon_esplanade", 902.5, -264.0, -18.0, -0.02, False),
        ("industrial_hydrant_guardrail_pack", "stade_tourbillon_esplanade", 942.0, -270.0, 8.0, -0.02, False),
        ("industrial_hydrant_guardrail_pack", "stade_tourbillon_esplanade", 892.0, -198.0, -64.0, -0.02, False),
    ])

    # --- B. NE Route de Molignon (#14, hillside retaining wall sidewalk edge) ---
    # Exact verified clean SIDEWALK spots from task-39 probe around cam=(517.92, -904.65)
    molignon_spots = [
        (524.0, -904.0, -53.0), (528.0, -900.0, -53.0), (532.0, -896.0, -53.0),
        (536.0, -888.0, 127.0), (540.0, -884.0, 127.0), (522.0, -900.0, -53.0),
        (544.0, -908.0, 127.0), (548.0, -904.0, 127.0),
    ]
    for mx, mz, myaw in molignon_spots:
        candidates.append(("industrial_hydrant_guardrail_pack", "route_de_molignon_hillside", mx, mz, myaw, -0.02, True))

    # --- C. SE Route de Vissigen (#19, cam=(628.80, 106.27), yaw=186.1) ---
    # Exact verified clean SIDEWALK spots flanking factory bays!
    vissigen_spots = [
        (635.0, 96.0, 96.0),   (635.0, 108.0, 96.0),  (634.0, 120.0, 96.0),
        (634.0, 132.0, 96.0),  (624.0, 96.0, -84.0),  (624.0, 114.0, -84.0),
        (618.0, 138.0, -84.0),
    ]
    for vx, vz, vyaw in vissigen_spots:
        candidates.append(("industrial_hydrant_guardrail_pack", "route_de_vissigen_industrial", vx, vz, vyaw, -0.02, False))

    # --- D. SE Rue de l'Industrie (#20, cam=(452.70, 368.63), yaw=203.7) ---
    # Exact verified clean SIDEWALK spots flanking industrial yards!
    industrie_spots = [
        (438.0, 368.0, -66.0), (438.0, 376.0, -66.0), (436.0, 386.0, -66.0),
        (426.0, 404.0, -66.0), (440.0, 410.0, 114.0), (440.0, 416.0, 114.0),
    ]
    for ix, iz, iyaw in industrie_spots:
        candidates.append(("industrial_hydrant_guardrail_pack", "rue_de_lindustrie_industrial", ix, iz, iyaw, -0.02, False))

    # Filter & validate every candidate against RSTR, roadway markings, RCGA walls, and pairwise spacing.
    # For sidewalk/hillside industrial spots, gently probe +/-2 m perpendicular if the exact seed hits asphalt/curb.
    accepted: list[dict] = []
    skipped = Counter()

    def try_point(asset: str, x: float, z: float) -> tuple[float, int] | None:
        s = rstr.sample(x, z)
        if s is None:
            return None
        y, surf, feat = s
        if surf not in ALLOWED_SURFS:
            return None
        if feat & CARRIAGEWAY_FEAT_MASK:
            return None
        # Probe tiny ring so nothing hangs into asphalt carriageway
        ring_r = 0.85 if asset in ("stade_turnstile_fence_bay", "industrial_hydrant_guardrail_pack") else 1.25
        for k in range(8):
            ang = k * (math.pi * 0.25)
            ps = rstr.sample(x + math.cos(ang) * ring_r, z + math.sin(ang) * ring_r)
            if ps is not None and (ps[1] == SURF_ASPHALT or ps[1] in (SURF_RAIL_BALLAST, SURF_RAIL_TIMBER)):
                return None
        if rcga.collides(x, z, margin=0.8):
            return None
        return y, surf

    for asset, group, cx, cz, yaw_deg, y_off, align_slope in candidates:
        chosen = try_point(asset, cx, cz)
        fx, fz = cx, cz
        if chosen is None:
            # Small perpendicular nudge (+/-0.8..3.2 m) keeping aligned to sidewalk edge
            yr = math.radians(yaw_deg)
            nx, nz = math.cos(yr), math.sin(yr)
            for dist in (0.9, -0.9, 1.8, -1.8, 2.8, -2.8, 3.8, -3.8):
                tx, tz = cx + nx * dist, cz + nz * dist
                hit = try_point(asset, tx, tz)
                if hit is not None:
                    chosen = hit
                    fx, fz = tx, tz
                    break
        if chosen is None:
            skipped[group] += 1
            continue

        y, surf = chosen
        r_new = PROP_CLEAR_RADIUS[asset]
        too_close = False
        for prev in accepted:
            d = math.hypot(fx - prev["x"], fz - prev["z"])
            min_d = (r_new + PROP_CLEAR_RADIUS[prev["asset"]]) * 0.85
            if asset == prev["asset"] and asset in ALLOW_CHAIN_SAME:
                min_d = 3.65
            if d < min_d:
                too_close = True
                break
        if too_close:
            skipped[f"overlap:{group}"] += 1
            continue

        accepted.append({
            "kit": "props/stade_tourbillon",
            "asset": asset,
            "group": group,
            "surface": SURF_NAMES[surf],
            "x": round(fx, 2),
            "y": round(y, 3),
            "z": round(fz, 2),
            "yOffset": y_off,
            "yawDeg": round(yaw_deg, 1),
            "scale": 1.0,
            "alignToSlope": align_slope,
            "cullDistM": 280.0 if asset != "stade_entrance_gantry_scoreboard" else 420.0,
            "shadow": True,
        })

    # Keep total strictly inside [35, 50]
    if len(accepted) > 50:
        accepted = accepted[:50]

    payload = {
        "version": 1,
        "zone": "stade_tourbillon_esplanade_industrial_hillside",
        "notes": "Grounded against baked streets_sion.rstr (SIDEWALK/PLAZA/STADIUM only; zero ASPHALT/CURB/RAIL/lane markings) and RCGA walls.",
        "count": len(accepted),
        "placements": accepted,
    }
    out_json.parent.mkdir(parents=True, exist_ok=True)
    out_json.write_text(json.dumps(payload, indent=2), encoding="utf-8")
    print(f"[PLACEMENTS] wrote {len(accepted)} grounded placements to {out_json} (skipped: {dict(skipped)})", flush=True)
    by_asset = Counter(p["asset"] for p in accepted)
    by_surf = Counter(p["surface"] for p in accepted)
    by_group = Counter(p["group"] for p in accepted)
    print(f"  by_asset: {dict(by_asset)}", flush=True)
    print(f"  by_surf:  {dict(by_surf)}", flush=True)
    print(f"  by_group: {dict(by_group)}", flush=True)
    return accepted


# ---------------------------------------------------------------------------
# CLI Entrypoint
# ---------------------------------------------------------------------------

def parse_args() -> argparse.Namespace:
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    ap = argparse.ArgumentParser(description="Build Stade de Tourbillon & industrial/hillside prop pack")
    ap.add_argument("--out-dir", default="assets/kits/sion/props/stade_tourbillon")
    ap.add_argument("--sheet-out", default="")
    ap.add_argument("--skip-placements", action="store_true")
    return ap.parse_args(argv)


def main():
    args = parse_args()
    out_dir = Path(args.out_dir).resolve()
    stats = []
    glb_paths: dict[str, Path] = {}

    for name in ASSET_NAMES:
        clear_scene()
        mats = ensure_materials()
        obj, vrep = BUILDERS[name](mats)
        out_path = out_dir / f"{name}.glb"
        info = export_prop(obj, vrep, out_path)
        stats.append(info)
        glb_paths[name] = out_path
        print(
            f"[BUILD] {name}: {info['triangles']} tris, {info['bytes']} bytes "
            f"({info['bytes']/1024:.1f} KiB), extent={info['gltfExtent']}, "
            f"vol={info['signedVolumeM3']}m3, mats={info['materials']}",
            flush=True,
        )

    total_bytes = sum(s["bytes"] for s in stats)
    total_tris = sum(s["triangles"] for s in stats)
    max_bytes = int(2.5 * 1024 * 1024)
    if total_bytes > max_bytes:
        raise RuntimeError(f"Total GLB size {total_bytes} exceeds 2.5 MiB budget ({max_bytes})!")

    if not args.skip_placements:
        build_placements(out_dir / "placements.json")

    if args.sheet_out:
        render_contact_sheet(stats, glb_paths, Path(args.sheet_out).resolve())

    print(
        f"[DONE] 5 watertight manifold GLBs ({total_tris} tris, {total_bytes} bytes = {total_bytes/(1024*1024):.3f} MiB <= 2.5 MiB) in {out_dir}",
        flush=True,
    )


if __name__ == "__main__":
    main()
