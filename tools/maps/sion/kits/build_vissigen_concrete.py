"""Reproducible Blender generator for Sion Kit 3: `vissigen_concrete`.

Photo-matched 1:1 to Route de Vissigen 110, Sion (refs/vissigen_110.jpg):
  - Warm pale Swiss modernist precast/mineral concrete planes with fine hairline
    expansion joints (monolithic aesthetic, zero Lego grid grooves or square nubs).
  - Deeply recessed loggia balconies with sleek vertical-picket steel guardrails
    and slender cantilevered slab edges (left apartment block in vissigen_110.jpg).
  - Crisp dark slate-petrol anodized aluminum window frames, vertical-slat blind
    head-box louver grilles, horizontal ribbon windows (*Bandfenster*) with
    half-lowered *lamellenstoren* Venetian blinds, and piloti ground undercroft
    with recessed glazed lobby (foreground block in vissigen_110.jpg).
  - Standing-seam ribbed blue-slate parapet fascia with thin continuous zinc
    drip coping cap.

Coordinate convention (Blender Z-up -> glTF 2.0 Y-up export):
  Blender +X  -> glTF +X (right along wall, exact seam at X = -W/2, +W/2)
  Blender +Z  -> glTF +Y (up, Z in [0.0, H], ground bay skirt down to -1.20)
  Blender -Y  -> glTF +Z (outward street normal; Z_gltf = 0.0 is Y_bl = 0.0)
  Blender +Y  -> glTF -Z (inward wall thickness; back face at Y_bl = +0.45)

Usage:
  blender --background --factory-startup --python tools/maps/sion/kits/build_vissigen_concrete.py -- \
      --out-dir assets/kits/sion/vissigen_concrete \
      [--preview-dir <dir>] \
      [--blend-dir <dir>]
"""

from __future__ import annotations

import argparse
import math
import sys
from pathlib import Path
from typing import Iterable, Sequence

import bmesh
import bpy
from mathutils import Vector

# ---------------------------------------------------------------------------
# Semantic materials (Section 2.3.3 — exact names required by SionKitLibrary)
# Preview colors calibrated from Route de Vissigen 110 (refs/vissigen_110.jpg).
# ---------------------------------------------------------------------------
SEMANTIC_MATERIALS: dict[str, tuple[tuple[float, float, float, float], float, float]] = {
    # name: ((r, g, b, a) linear, metallic, roughness)
    "wall_primary": ((0.505, 0.478, 0.440, 1.0), 0.01, 0.87),      # Warm pale architectural concrete/render
    "shutter_primary": ((0.095, 0.165, 0.205, 1.0), 0.72, 0.38),   # Swiss blue-slate lamellenstoren & ribbed fascia
    "awning_primary": ((0.220, 0.135, 0.105, 1.0), 0.04, 0.80),    # Muted architectural accent
    "stone_trim": ((0.595, 0.572, 0.535, 1.0), 0.02, 0.84),        # Light precast coping / threshold trim
    "plinth_stone": ((0.108, 0.105, 0.102, 1.0), 0.02, 0.90),      # Dark poured concrete base plinth
    "concrete_slab": ((0.295, 0.288, 0.280, 1.0), 0.03, 0.87),     # Structural precast slab / subtle joint core
    "window_glass": ((0.022, 0.036, 0.052, 1.0), 0.14, 0.06),      # Dark Alpine sky-reflecting glazing
    "frame_light": ((0.640, 0.625, 0.595, 1.0), 0.08, 0.60),       # Light lobby/loggia soffit casing
    "metal_dark": ((0.052, 0.082, 0.102, 1.0), 0.78, 0.35),        # Dark slate-petrol anodized aluminum
    "metal_galv": ((0.490, 0.520, 0.555, 1.0), 0.82, 0.34),        # Brushed zinc coping, drip sill & downpipe
    "interior_plaster": ((0.547, 0.500, 0.428, 1.0), 0.00, 0.90),  # Closed inner back wall (Y_bl = +0.45)
}

WALL_THICK = 0.45
BAY_W = 2.50
BAY_H = 3.10
CORNER_W = 0.50
CORNICE_H = 0.75
GROUND_SKIRT_Z = -1.20
# Tiny constructive offset prevents welded-edge non-manifold artifacts in audit
# and eliminates coplanar z-fighting while staying sub-millimeter/invisible.
TUCK = 0.0015


def ensure_materials() -> dict[str, bpy.types.Material]:
    mats: dict[str, bpy.types.Material] = {}
    for name, (rgba, metallic, roughness) in SEMANTIC_MATERIALS.items():
        mat = bpy.data.materials.get(name)
        if mat is None:
            mat = bpy.data.materials.new(name=name)
        if mat.node_tree is None:
            mat.use_nodes = True
        nt = mat.node_tree
        bsdf = nt.nodes.get("Principled BSDF")
        if bsdf is None:
            nt.nodes.clear()
            bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
            out = nt.nodes.new("ShaderNodeOutputMaterial")
            nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
        bsdf.inputs["Base Color"].default_value = rgba
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        mat.use_backface_culling = True
        mats[name] = mat
    return mats


class KitBuilder:
    """Builds strictly closed 2-manifold architectural modules with metric UVs.

    Every added solid is its own closed outward-wound shell with flat normals,
    right-handed metric UVs ((T x B) . N > 0, 1.0 UV = 1.0 m), and per-corner
    crevice AO stored in COLOR_0.b.
    """

    def __init__(self, name: str, materials: dict[str, bpy.types.Material]) -> None:
        self.name = name
        self.materials = materials
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        self.col_layer = self.bm.loops.layers.color.new("COLOR_0")
        self.mat_order: list[str] = []
        self.mat_indices: dict[str, int] = {}

    def mat_idx(self, mat_name: str) -> int:
        if mat_name not in self.mat_indices:
            if mat_name not in self.materials:
                raise KeyError(f"Unknown semantic material: {mat_name}")
            self.mat_indices[mat_name] = len(self.mat_order)
            self.mat_order.append(mat_name)
        return self.mat_indices[mat_name]

    @staticmethod
    def _face_basis(normal: Vector) -> tuple[Vector, Vector]:
        """Right-handed tangent/bitangent with (T x B) . N > 0 and +B upright."""
        n = normal.normalized()
        if abs(n.y) > 0.9:
            t = Vector((1.0 if n.y < 0 else -1.0, 0.0, 0.0))
            b = Vector((0.0, 0.0, 1.0))
        elif abs(n.x) > 0.9:
            t = Vector((0.0, 1.0 if n.x > 0 else -1.0, 0.0))
            b = Vector((0.0, 0.0, 1.0))
        elif abs(n.z) > 0.9:
            t = Vector((1.0, 0.0, 0.0))
            b = Vector((0.0, 1.0 if n.z > 0 else -1.0, 0.0))
        else:
            ref = Vector((0.0, 0.0, 1.0)) if abs(n.z) < 0.9 else Vector((1.0, 0.0, 0.0))
            t = ref.cross(n).normalized()
            b = n.cross(t).normalized()
        if t.cross(b).dot(n) < 0:
            t = -t
        return t, b

    def _assign_face_data(
        self,
        face: bmesh.types.BMFace,
        mat_name: str,
        ao: float = 0.95,
        unit_uv: bool = False,
    ) -> None:
        face.material_index = self.mat_idx(mat_name)
        face.smooth = False
        t, b = self._face_basis(face.normal)
        coords = [(loop.vert.co.dot(t), loop.vert.co.dot(b)) for loop in face.loops]
        if unit_uv:
            us = [c[0] for c in coords]
            vs = [c[1] for c in coords]
            u0, u1 = min(us), max(us)
            v0, v1 = min(vs), max(vs)
            du = max(u1 - u0, 1e-6)
            dv = max(v1 - v0, 1e-6)
            for loop, (u, v) in zip(face.loops, coords):
                loop[self.uv_layer].uv = ((u - u0) / du, (v - v0) / dv)
        else:
            for loop, (u, v) in zip(face.loops, coords):
                loop[self.uv_layer].uv = (u, v)
        col = (1.0, 1.0, max(0.0, min(1.0, ao)), 1.0)
        for loop in face.loops:
            loop[self.col_layer] = col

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
        ao: float = 0.95,
        face_ao: dict[str, float] | None = None,
        unit_uv_faces: Iterable[str] = (),
    ) -> list[bmesh.types.BMFace]:
        if x1 <= x0 + 1e-5 or y1 <= y0 + 1e-5 or z1 <= z0 + 1e-5:
            return []
        v = [
            self.bm.verts.new((x0, y0, z0)),  # 0
            self.bm.verts.new((x1, y0, z0)),  # 1
            self.bm.verts.new((x1, y1, z0)),  # 2
            self.bm.verts.new((x0, y1, z0)),  # 3
            self.bm.verts.new((x0, y0, z1)),  # 4
            self.bm.verts.new((x1, y0, z1)),  # 5
            self.bm.verts.new((x1, y1, z1)),  # 6
            self.bm.verts.new((x0, y1, z1)),  # 7
        ]
        quads = [
            ("-y", (v[0], v[1], v[5], v[4])),
            ("+y", (v[2], v[3], v[7], v[6])),
            ("-x", (v[3], v[0], v[4], v[7])),
            ("+x", (v[1], v[2], v[6], v[5])),
            ("-z", (v[3], v[2], v[1], v[0])),
            ("+z", (v[4], v[5], v[6], v[7])),
        ]
        unit_set = set(unit_uv_faces)
        faces = []
        for key, verts in quads:
            f = self.bm.faces.new(verts)
            f.normal_update()
            fmat = face_mats.get(key, mat) if face_mats else mat
            fao = face_ao.get(key, ao) if face_ao else ao
            self._assign_face_data(f, fmat, ao=fao, unit_uv=(key in unit_set))
            faces.append(f)
        return faces

    def add_prism_xy(
        self,
        poly_xy: Sequence[tuple[float, float]],
        z0: float,
        z1: float,
        mat: str,
        *,
        side_mats: Sequence[str] | None = None,
        top_mat: str | None = None,
        bot_mat: str | None = None,
        ao: float = 0.95,
    ) -> list[bmesh.types.BMFace]:
        pts = list(poly_xy)
        signed_area = sum(
            pts[i][0] * pts[(i + 1) % len(pts)][1] - pts[(i + 1) % len(pts)][0] * pts[i][1]
            for i in range(len(pts))
        )
        if signed_area < 0:
            pts.reverse()
        bot = [self.bm.verts.new((x, y, z0)) for (x, y) in pts]
        top = [self.bm.verts.new((x, y, z1)) for (x, y) in pts]
        faces = []
        ft = self.bm.faces.new(top)
        ft.normal_update()
        self._assign_face_data(ft, top_mat or mat, ao=ao)
        faces.append(ft)
        fb = self.bm.faces.new(list(reversed(bot)))
        fb.normal_update()
        self._assign_face_data(fb, bot_mat or mat, ao=ao * 0.85)
        faces.append(fb)
        n = len(pts)
        for i in range(n):
            j = (i + 1) % n
            fs = self.bm.faces.new((bot[i], bot[j], top[j], top[i]))
            fs.normal_update()
            smat = side_mats[i] if side_mats is not None else mat
            self._assign_face_data(fs, smat, ao=ao)
            faces.append(fs)
        return faces

    def add_prism_yz(
        self,
        poly_yz: Sequence[tuple[float, float]],
        x0: float,
        x1: float,
        mat: str,
        *,
        ao: float = 0.95,
        side_ao: float | None = None,
    ) -> list[bmesh.types.BMFace]:
        pts = list(poly_yz)
        signed_area = sum(
            pts[i][0] * pts[(i + 1) % len(pts)][1] - pts[(i + 1) % len(pts)][0] * pts[i][1]
            for i in range(len(pts))
        )
        if signed_area < 0:
            pts.reverse()
        left = [self.bm.verts.new((x0, y, z)) for (y, z) in pts]
        right = [self.bm.verts.new((x1, y, z)) for (y, z) in pts]
        faces = []
        fr = self.bm.faces.new(right)
        fr.normal_update()
        self._assign_face_data(fr, mat, ao=side_ao if side_ao is not None else ao * 0.92)
        faces.append(fr)
        fl = self.bm.faces.new(list(reversed(left)))
        fl.normal_update()
        self._assign_face_data(fl, mat, ao=side_ao if side_ao is not None else ao * 0.92)
        faces.append(fl)
        n = len(pts)
        for i in range(n):
            j = (i + 1) % n
            fs = self.bm.faces.new((left[i], left[j], right[j], right[i]))
            fs.normal_update()
            self._assign_face_data(fs, mat, ao=ao)
            faces.append(fs)
        return faces

    def add_angled_slat(
        self,
        x0: float,
        x1: float,
        y_center: float,
        z_center: float,
        chord: float,
        thickness: float,
        tilt_deg: float,
        mat: str,
        *,
        ao: float = 0.80,
    ) -> None:
        """Angled Venetian blind (*lamellenstoren*) louver slat.

        tilt_deg > 0 pitches the outward (-Y) edge downward to shed sun & rain.
        """
        ang = math.radians(tilt_deg)
        ca, sa = math.cos(ang), math.sin(ang)
        hc, ht = chord * 0.5, thickness * 0.5
        local = [(-hc, -ht), (-hc, ht), (hc, ht), (hc, -ht)]
        poly_yz = [
            (y_center + ly * ca - lz * sa, z_center + ly * sa + lz * ca)
            for (ly, lz) in local
        ]
        self.add_prism_yz(poly_yz, x0, x1, mat, ao=ao, side_ao=ao * 0.88)

    def add_glass_pane(
        self,
        x0: float,
        x1: float,
        y_front: float,
        z0: float,
        z1: float,
        thick: float = 0.022,
        ao: float = 0.72,
    ) -> None:
        """Closed glass pane solid whose street-facing (-Y) quad has UV [0,1]x[0,1]."""
        self.add_box(
            x0, x1, y_front, y_front + thick, z0, z1,
            "window_glass",
            face_mats={"+y": "interior_plaster"},
            ao=ao,
            unit_uv_faces=("-y",),
        )

    def finish(self) -> bpy.types.Object:
        bmesh.ops.triangulate(self.bm, faces=self.bm.faces[:], quad_method="BEAUTY")
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces[:])
        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for mat_name in self.mat_order:
            mesh.materials.append(self.materials[mat_name])
        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.scene.collection.objects.link(obj)
        return obj


# ---------------------------------------------------------------------------
# Shared structural helper: single clean closed backing wall at Y = +0.45
# guaranteeing 100% pure `interior_plaster` rear face with ZERO bleed-through.
# ---------------------------------------------------------------------------
def _add_interior_back_wall(kb: KitBuilder, x0: float, x1: float, y_front: float, z0: float, z1: float, ao: float = 0.56) -> None:
    kb.add_box(
        x0, x1, y_front, WALL_THICK, z0, z1,
        "concrete_slab",
        face_mats={"+y": "interior_plaster"},
        ao=ao,
        face_ao={"+y": 0.94},
    )


# ---------------------------------------------------------------------------
# Module Builders (photo-matched 1:1 to Route de Vissigen 110, Sion)
# ---------------------------------------------------------------------------

def build_ground_shop(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """2.5 x 3.1 m + 1.20 m dark concrete plinth skirt (Z in [-1.20, 3.10]).

    Matches the crisp monolithic piloti undercroft, recessed entry bay,
    galvanized mailbox, and clean smooth spandrel of Route de Vissigen 110.
    """
    kb = KitBuilder("vissigen_concrete_ground_shop", mats)
    hw = BAY_W * 0.5  # 1.25
    open_x0, open_x1 = -0.96, 0.96
    open_z0, open_z1 = 0.19, 2.48

    # 1. Dark poured concrete plinth sub-skirt (Z in [-1.20, 0.17])
    # Single clean rear face (+Y) wearing interior_plaster — nothing else touches Y=0.45.
    kb.add_box(-hw, hw, -0.025, WALL_THICK, GROUND_SKIRT_Z, 0.17,
               "plinth_stone", face_mats={"+y": "interior_plaster"}, ao=0.86, face_ao={"-z": 0.60, "+y": 0.94})
    # Continuous subtle galvanized drip flashing separating plinth from upper wall
    kb.add_box(-hw, hw, -0.036, 0.04, 0.17 + TUCK, 0.19, "metal_galv", ao=0.92)

    # 2. Unified closed rear interior core (Z in [0.17, 3.10])
    # Completely owns Y = +0.45 so zero slab/trim colors bleed onto rear interior wall.
    _add_interior_back_wall(kb, -hw, hw, 0.30, 0.17 + TUCK, BAY_H, ao=0.58)

    # 3. Clean monolithic precast piloti piers flanking the deeply recessed lobby
    for sx in (-1.0, 1.0):
        px0, px1 = (-hw, open_x0) if sx < 0 else (open_x1, hw)
        # Hairline outer reveal inset only on top/bottom seams (monolithic crisp look)
        kb.add_box(px0, px1, 0.018, 0.30 - TUCK, open_z0 + TUCK, open_z1 - TUCK, "concrete_slab", ao=0.66)
        ix0 = px0 + (0.008 if sx < 0 else 0.0)
        ix1 = px1 - (0.008 if sx > 0 else 0.0)
        # Crisp slightly chamfered piloti face
        if sx < 0:
            poly = [(ix0, 0.0), (ix1 - 0.022, 0.0), (ix1, 0.022), (ix1, 0.032), (ix0, 0.032)]
        else:
            poly = [(ix0 + 0.022, 0.0), (ix1, 0.0), (ix1, 0.032), (ix0, 0.032), (ix0, 0.022)]
        kb.add_prism_xy(poly, open_z0 + 0.004, open_z1 - 0.004, "wall_primary", ao=0.96)

    # 4. Crisp smooth upper spandrel lintel beam (matches clean white facade in vissigen_110.jpg)
    kb.add_box(-hw, hw, 0.018, 0.30 - TUCK, open_z1, BAY_H, "concrete_slab", ao=0.68)
    kb.add_box(-hw + 0.008, hw - 0.008, 0.0, 0.018 - TUCK, open_z1 + 0.010, BAY_H - 0.008, "wall_primary", ao=0.97)
    # Recessed lobby soffit & crisp slender linear light fixture
    kb.add_box(open_x0 + TUCK, open_x1 - TUCK, 0.034, 0.296, open_z1 - 0.032, open_z1 - TUCK, "frame_light", ao=0.62)
    kb.add_box(-0.48, 0.48, 0.125, 0.185, open_z1 - 0.044, open_z1 - 0.034, "metal_dark", ao=0.72)
    kb.add_box(-0.44, 0.44, 0.135, 0.175, open_z1 - 0.050, open_z1 - 0.045, "frame_light", ao=0.98)

    # Minimalist steel-rimmed lobby entrance lip (subtle sleek overhang matching Swiss piloti)
    kb.add_box(open_x0 + TUCK, open_x1 - TUCK, -0.022, 0.032, open_z1 - 0.034, open_z1 + 0.004, "metal_dark", ao=0.80)

    # Recessed lobby floor threshold slab & galvanized step nosing (stops short of Y=0.45!)
    kb.add_box(open_x0 + TUCK, open_x1 - TUCK, 0.035, 0.296, open_z0 + TUCK, 0.245, "stone_trim", ao=0.72)
    kb.add_box(open_x0 + 0.008, open_x1 - 0.008, 0.018, 0.033, open_z0 + 0.003, 0.247, "metal_galv", ao=0.86)

    # Wall-mounted galvanized mailbox / intercom box on left piloti pier (direct cue from vissigen_110.jpg!)
    kb.add_box(-1.205, -1.035, -0.072, -0.002, 1.24, 1.46, "metal_galv", ao=0.90)
    kb.add_box(-1.192, -1.048, -0.078, -0.073, 1.40, 1.43, "metal_dark", ao=0.76)  # mail slot
    # Small red-accented house number plaque on inner jamb
    kb.add_box(0.99, 1.11, -0.009, -0.001, 2.02, 2.13, "metal_dark", ao=0.84)
    kb.add_box(1.005, 1.095, -0.013, -0.010, 2.035, 2.115, "metal_galv", ao=0.94)

    # 5. Deeply recessed glazed storefront & anodized entry door (glass at Y = 0.268)
    fy0, fy1 = 0.238, 0.292
    # Perimeter dark slate-petrol anodized frame
    kb.add_box(open_x0 + TUCK, open_x1 - TUCK, fy0, fy1, 0.247, 0.305, "metal_dark", ao=0.70)
    kb.add_box(open_x0 + TUCK, open_x1 - TUCK, fy0, fy1, open_z1 - 0.095, open_z1 - 0.035, "metal_dark", ao=0.66)
    kb.add_box(open_x0 + TUCK, open_x0 + 0.052, fy0, fy1, 0.307, open_z1 - 0.097, "metal_dark", ao=0.70)
    kb.add_box(open_x1 - 0.052, open_x1 - TUCK, fy0, fy1, 0.307, open_z1 - 0.097, "metal_dark", ao=0.70)
    # Horizontal transom bar & main vertical mullion
    kb.add_box(open_x0 + 0.054, open_x1 - 0.054, fy0 - 0.004, fy1 - 0.002, 1.98, 2.035, "metal_dark", ao=0.74)
    kb.add_box(-0.042, 0.018, fy0 - 0.006, fy1 - 0.002, 0.307, open_z1 - 0.097, "metal_dark", ao=0.74)

    # Inner glazed entry door leaf stiles (right side)
    kb.add_box(0.022, 0.072, fy0 + 0.005, fy1 - 0.006, 0.309, 1.976, "metal_dark", ao=0.72)
    kb.add_box(0.854, 0.904, fy0 + 0.005, fy1 - 0.006, 0.309, 1.976, "metal_dark", ao=0.72)
    kb.add_box(0.074, 0.852, fy0 + 0.005, fy1 - 0.006, 0.309, 0.425, "metal_dark", ao=0.70)
    kb.add_box(0.074, 0.852, fy0 + 0.005, fy1 - 0.006, 1.920, 1.976, "metal_dark", ao=0.70)
    # Brushed galvanized push-bar handle & kickplate
    kb.add_box(0.115, 0.815, fy0 - 0.052, fy0 - 0.028, 1.015, 1.048, "metal_galv", ao=0.92)
    kb.add_box(0.125, 0.155, fy0 - 0.027, fy0 + 0.003, 1.017, 1.046, "metal_galv", ao=0.84)
    kb.add_box(0.775, 0.805, fy0 - 0.027, fy0 + 0.003, 1.017, 1.046, "metal_galv", ao=0.84)
    kb.add_box(0.080, 0.848, fy0 - 0.003, fy0 + 0.003, 0.315, 0.415, "metal_galv", ao=0.80)

    # Subtle lower louvered ventilation grille panel on left storefront transom band (modernist touch)
    for i in range(4):
        sz = 2.085 + i * 0.072
        kb.add_angled_slat(open_x0 + 0.07, -0.06, 0.222, sz, 0.048, 0.007, 28.0, "shutter_primary", ao=0.74)

    # Four individual glass panes (UV [0,1]x[0,1] per pane)
    kb.add_glass_pane(open_x0 + 0.056, -0.046, 0.268, 0.309, 1.976)
    kb.add_glass_pane(open_x0 + 0.056, -0.046, 0.270, 2.039, open_z1 - 0.099)
    kb.add_glass_pane(0.076, 0.850, 0.270, 0.429, 1.916)
    kb.add_glass_pane(0.022, open_x1 - 0.056, 0.268, 2.039, open_z1 - 0.099)

    return kb.finish()


def build_wall_window_a(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """2.5 x 3.1 m clean monolithic precast concrete bay with deep punched window,
    signature vertical-slatted blind head-box grille (from 2nd floor of vissigen_110.jpg),
    anodized slate-petrol frames & slim projecting drip sill.
    """
    kb = KitBuilder("vissigen_concrete_wall_window_a", mats)
    hw = BAY_W * 0.5  # 1.25
    wx0, wx1 = -0.84, 0.84
    wz0, wz1 = 0.98, 2.46
    grille_z0 = 2.12  # vertical slatted blind-box zone above window head

    # Unified closed interior back wall (owns 100% of Y = +0.45)
    _add_interior_back_wall(kb, -hw, hw, 0.28, 0.0, BAY_H, ao=0.55)

    # Recessed reveal backing slabs around window opening (stop short of Y=0.28!)
    kb.add_box(-hw, hw, 0.018, 0.28 - TUCK, 0.0, wz0, "concrete_slab", ao=0.62)
    kb.add_box(-hw, hw, 0.018, 0.28 - TUCK, wz1, BAY_H, "concrete_slab", ao=0.62)
    kb.add_box(-hw, wx0, 0.018, 0.28 - TUCK, wz0 + TUCK, wz1 - TUCK, "concrete_slab", ao=0.64)
    kb.add_box(wx1, hw, 0.018, 0.28 - TUCK, wz0 + TUCK, wz1 - TUCK, "concrete_slab", ao=0.64)

    # Monolithic smooth outer architectural concrete face (only subtle hairline story seams)
    kb.add_box(-hw + 0.006, hw - 0.006, 0.0, 0.018 - TUCK, 0.008, wz0 - 0.008, "wall_primary", ao=0.97)
    kb.add_box(-hw + 0.006, hw - 0.006, 0.0, 0.018 - TUCK, wz1 + 0.008, BAY_H - 0.008, "wall_primary", ao=0.97)
    kb.add_box(-hw + 0.006, wx0 - 0.004, 0.0, 0.018 - TUCK, wz0 - 0.006, wz1 + 0.006, "wall_primary", ao=0.96)
    kb.add_box(wx1 + 0.004, hw - 0.006, 0.0, 0.018 - TUCK, wz0 - 0.006, wz1 + 0.006, "wall_primary", ao=0.96)

    # Slim projecting galvanized aluminum drip sill
    sill_poly = [
        (-0.056, wz0 - 0.032),
        (-0.056, wz0 - 0.006),
        (0.242, wz0 + 0.020),
        (0.242, wz0 - 0.016),
        (-0.038, wz0 - 0.016),
        (-0.038, wz0 - 0.032),
    ]
    kb.add_prism_yz(sill_poly, wx0 - 0.020, wx1 + 0.020, "metal_galv", ao=0.92, side_ao=0.82)

    # Signature vertical-slatted anodized blind-box grille (vissigen_110.jpg 1st/2nd floors!)
    kb.add_box(wx0 + TUCK, wx1 - TUCK, 0.092, 0.20, grille_z0, wz1 - TUCK, "metal_dark", ao=0.58)
    n_fins = 14
    span_x = (wx1 - wx0) - 0.08
    for i in range(n_fins):
        fx = wx0 + 0.04 + (span_x * i) / (n_fins - 1)
        kb.add_box(fx - 0.009, fx + 0.009, 0.042, 0.090, grille_z0 + 0.004, wz1 - 0.004, "shutter_primary", ao=0.86)
    # Thin anodized horizontal head bar separating louver grille from glass opening
    kb.add_box(wx0 + TUCK, wx1 - TUCK, 0.040, 0.094, grille_z0 - 0.026, grille_z0 - TUCK, "metal_dark", ao=0.72)

    # Slender vertical lamellenstoren guide channels down both reveal jambs
    kb.add_box(wx0 + 0.014, wx0 + 0.038, 0.068, 0.115, wz0 + 0.022, grille_z0 - 0.028, "metal_dark", ao=0.72)
    kb.add_box(wx1 - 0.038, wx1 - 0.014, 0.068, 0.115, wz0 + 0.022, grille_z0 - 0.028, "metal_dark", ao=0.72)

    # Recessed dark slate-petrol anodized asymmetrical 2-pane window frame
    split_x = 0.16
    fy0, fy1 = 0.204, 0.258
    kb.add_box(wx0 + TUCK, wx1 - TUCK, fy0, fy1, wz0 + 0.022, wz0 + 0.072, "metal_dark", ao=0.72)
    kb.add_box(wx0 + TUCK, wx1 - TUCK, fy0, fy1, grille_z0 - 0.056, grille_z0 - 0.006, "metal_dark", ao=0.68)
    kb.add_box(wx0 + TUCK, wx0 + 0.050, fy0, fy1, wz0 + 0.074, grille_z0 - 0.058, "metal_dark", ao=0.70)
    kb.add_box(wx1 - 0.050, wx1 - TUCK, fy0, fy1, wz0 + 0.074, grille_z0 - 0.058, "metal_dark", ao=0.70)
    kb.add_box(split_x - 0.026, split_x + 0.026, fy0 - 0.006, fy1 - 0.002, wz0 + 0.074, grille_z0 - 0.058, "metal_dark", ao=0.74)

    # Operable casement sash on narrower right pane + brushed handle
    kb.add_box(split_x + 0.028, split_x + 0.060, fy0 + 0.005, fy1 - 0.005, wz0 + 0.076, grille_z0 - 0.060, "metal_dark", ao=0.70)
    kb.add_box(wx1 - 0.084, wx1 - 0.052, fy0 + 0.005, fy1 - 0.005, wz0 + 0.076, grille_z0 - 0.060, "metal_dark", ao=0.70)
    kb.add_box(split_x + 0.062, wx1 - 0.086, fy0 + 0.005, fy1 - 0.005, wz0 + 0.076, wz0 + 0.108, "metal_dark", ao=0.70)
    kb.add_box(split_x + 0.062, wx1 - 0.086, fy0 + 0.005, fy1 - 0.005, grille_z0 - 0.092, grille_z0 - 0.060, "metal_dark", ao=0.68)
    kb.add_box(split_x + 0.036, split_x + 0.052, fy0 - 0.024, fy0 + 0.003, 1.44, 1.52, "metal_galv", ao=0.88)

    # Two individual glass panes (UV [0,1]x[0,1] per pane)
    kb.add_glass_pane(wx0 + 0.052, split_x - 0.028, 0.242, wz0 + 0.074, grille_z0 - 0.058)
    kb.add_glass_pane(split_x + 0.062, wx1 - 0.086, 0.242, wz0 + 0.110, grille_z0 - 0.094)

    return kb.finish()


def build_wall_window_b(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """2.5 x 3.1 m Swiss modernist horizontal ribbon window (*Bandfenster*) with
    half-lowered *lamellenstoren* Venetian blinds, clean monolithic concrete
    lintel, and sill/head datums locked 1:1 to `wall_window_a` so mixed facades
    read calmly across every floor (Route de Vissigen 110).
    """
    kb = KitBuilder("vissigen_concrete_wall_window_b", mats)
    hw = BAY_W * 0.5  # 1.25
    wz0, wz1 = 0.98, 2.46  # exact datum lock with wall_window_a!
    head_z0 = 2.26         # sleek recessed dark anodized blind head-box zone

    # Unified closed interior back wall (owns 100% of Y = +0.45)
    _add_interior_back_wall(kb, -hw, hw, 0.28, 0.0, BAY_H, ao=0.55)

    # Structural wall spandrel & lintel backing
    kb.add_box(-hw, hw, 0.018, 0.28 - TUCK, 0.0, wz0, "concrete_slab", ao=0.62)
    kb.add_box(-hw, hw, 0.018, 0.28 - TUCK, wz1, BAY_H, "concrete_slab", ao=0.62)

    # Clean monolithic continuous spandrel & lintel panels (zero polka-dot patch!)
    kb.add_box(-hw, hw, 0.0, 0.018 - TUCK, 0.008, wz0 - 0.008, "wall_primary", ao=0.97)
    kb.add_box(-hw, hw, 0.0, 0.018 - TUCK, wz1 + 0.008, BAY_H - 0.008, "wall_primary", ao=0.97)

    # Continuous projecting galvanized aluminum ribbon drip sill (locks to wall_window_a)
    sill_poly = [
        (-0.056, wz0 - 0.032),
        (-0.056, wz0 - 0.006),
        (0.242, wz0 + 0.020),
        (0.242, wz0 - 0.016),
        (-0.038, wz0 - 0.016),
        (-0.038, wz0 - 0.032),
    ]
    kb.add_prism_yz(sill_poly, -hw, hw, "metal_galv", ao=0.92, side_ao=0.82)

    # Recessed dark anodized blind head-box & subtle vertical louver fins (flush inside reveal!)
    kb.add_box(-hw, hw, 0.088, 0.195, head_z0, wz1 - TUCK, "metal_dark", ao=0.58)
    n_fins = 12
    fin_pitch = BAY_W / n_fins
    for i in range(n_fins):
        fx = -hw + (i + 0.5) * fin_pitch
        kb.add_box(fx - 0.009, fx + 0.009, 0.044, 0.086, head_z0 + 0.004, wz1 - 0.004, "shutter_primary", ao=0.84)
    # Continuous slim dark anodized lintel drip lip framing the ribbon window head
    kb.add_box(-hw, hw, 0.038, 0.090, head_z0 - 0.026, head_z0 - TUCK, "metal_dark", ao=0.72)

    # Slim vertical guide rails (left edge, center mullion, right edge)
    for gx, gw in ((-hw + 0.024, 0.018), (0.0, 0.022), (hw - 0.024, 0.018)):
        kb.add_box(gx - gw, gx + gw, 0.068, 0.120, wz0 + 0.022, head_z0 - 0.028, "metal_dark", ao=0.72)

    # Recessed dark slate-petrol anodized ribbon window frame
    fy0, fy1 = 0.205, 0.258
    kb.add_box(-hw, hw, fy0, fy1, wz0 + 0.022, wz0 + 0.068, "metal_dark", ao=0.70)
    kb.add_box(-hw, hw, fy0, fy1, head_z0 - 0.056, head_z0 - 0.006, "metal_dark", ao=0.66)
    kb.add_box(-hw, -hw + 0.042, fy0, fy1, wz0 + 0.070, head_z0 - 0.058, "metal_dark", ao=0.70)
    kb.add_box(hw - 0.042, hw, fy0, fy1, wz0 + 0.070, head_z0 - 0.058, "metal_dark", ao=0.70)
    kb.add_box(-0.028, 0.028, fy0 - 0.005, fy1 - 0.002, wz0 + 0.070, head_z0 - 0.058, "metal_dark", ao=0.74)

    # Two wide ribbon glass panes (UV [0,1]x[0,1] per pane)
    kb.add_glass_pane(-hw + 0.044, -0.030, 0.242, wz0 + 0.070, head_z0 - 0.058)
    kb.add_glass_pane(0.030, hw - 0.044, 0.242, wz0 + 0.070, head_z0 - 0.058)

    # Half-lowered external *lamellenstoren* Venetian blind slats (asymmetric authentic height:
    # left side drawn ~62% down, right side drawn ~38% down — lived-in Swiss facade rhythm!)
    slat_z_top = head_z0 - 0.088
    configs = [
        (-hw + 0.046, -0.026, 1.48, 10),
        (0.026, hw - 0.046, 1.76, 6),
    ]
    for sx0, sx1, slat_z_bot, n_slats in configs:
        dz = (slat_z_top - slat_z_bot) / max(n_slats - 1, 1)
        for i in range(n_slats):
            sz = slat_z_top - i * dz
            kb.add_angled_slat(sx0, sx1, 0.095, sz, 0.068, 0.008, 30.0, "shutter_primary", ao=0.80)
        kb.add_box(sx0, sx1, 0.072, 0.118, slat_z_bot - 0.042, slat_z_bot - 0.016, "metal_dark", ao=0.76)

    return kb.finish()


def build_wall_balcony(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """2.5 x 3.1 m deep recessed concrete loggia balcony with sleek slender
    cantilevered edge & airy vertical steel-picket guardrail (direct 1:1 cue
    from the left apartment block in vissigen_110.jpg!).
    """
    kb = KitBuilder("vissigen_concrete_wall_balcony", mats)
    hw = BAY_W * 0.5  # 1.25
    lx0, lx1 = -1.00, 1.00  # generous 2.00 m loggia opening
    lz0, lz1 = 0.16, 2.58
    balc_y = -0.52          # sleek modern semi-recessed projection (NO bulky Lego tub!)

    # Unified closed rear interior back wall (owns 100% of Y = +0.45 — ZERO bleed-through!)
    _add_interior_back_wall(kb, -hw, hw, 0.30, 0.0, BAY_H, ao=0.54)

    # 1. Clean monolithic concrete facade frame piers & upper lintel flanking the loggia
    for sx in (-1.0, 1.0):
        px0, px1 = (-hw, lx0) if sx < 0 else (lx1, hw)
        kb.add_box(px0, px1, 0.018, 0.30 - TUCK, lz0 + TUCK, lz1 - TUCK, "concrete_slab", ao=0.66)
        ix0 = px0 + (0.006 if sx < 0 else 0.0)
        ix1 = px1 - (0.006 if sx > 0 else 0.0)
        kb.add_box(ix0, ix1, 0.0, 0.018 - TUCK, lz0 + 0.004, lz1 - 0.004, "wall_primary", ao=0.97)
    # Upper spandrel lintel beam + crisp hairline story seam
    kb.add_box(-hw, hw, 0.018, 0.30 - TUCK, lz1, BAY_H, "concrete_slab", ao=0.64)
    kb.add_box(-hw + 0.006, hw - 0.006, 0.0, 0.018 - TUCK, lz1 + 0.008, BAY_H - 0.008, "wall_primary", ao=0.97)
    # Loggia recessed ceiling soffit & anodized drip lip
    kb.add_box(lx0 + TUCK, lx1 - TUCK, 0.032, 0.296, lz1 - 0.034, lz1 - TUCK, "frame_light", ao=0.62)
    kb.add_box(lx0 + TUCK, lx1 - TUCK, -0.016, 0.030, lz1 - 0.036, lz1 + 0.002, "metal_dark", ao=0.78)

    # 2. Sleek cantilevered precast concrete loggia floor slab (stops at Y=0.296!)
    # Exposed crisp thin drip edge matching the refined balcony slabs in vissigen_110.jpg
    slab_poly = [
        (balc_y, 0.035),
        (balc_y, lz0),
        (0.296, lz0),
        (0.296, 0.0),
        (balc_y + 0.035, 0.0),
        (balc_y + 0.035, 0.035),
    ]
    kb.add_prism_yz(slab_poly, -hw, hw, "concrete_slab", ao=0.88, side_ao=0.84)
    # Crisp light precast nosing band along slab front edge
    kb.add_box(-hw, hw, balc_y - 0.006, balc_y + 0.018, 0.038, lz0 - 0.002, "stone_trim", ao=0.94)
    # Tiny galvanized corner rain scupper spout
    kb.add_box(-hw + 0.18, -hw + 0.225, balc_y - 0.065, balc_y - 0.008, 0.105, 0.138, "metal_galv", ao=0.86)

    # 3. Airy Swiss vertical-picket steel guardrail spanning between subtle side posts
    # (NO heavy chunky concrete parapet tub — clean open sightlines like vissigen_110.jpg!)
    ry = balc_y + 0.048
    rail_x0, rail_x1 = -hw + 0.025, hw - 0.025
    # Crisp dark anodized top handrail + mid-low anchor rail
    kb.add_box(rail_x0, rail_x1, ry - 0.024, ry + 0.024, 1.055, 1.095, "metal_dark", ao=0.92)
    kb.add_box(rail_x0, rail_x1, ry - 0.014, ry + 0.014, 0.235, 0.262, "metal_dark", ao=0.84)
    # Side return rails anchoring back into the facade piers
    for sx in (-1.0, 1.0):
        rx = -hw + 0.040 if sx < 0 else hw - 0.040
        kb.add_box(rx - 0.015, rx + 0.015, ry + 0.026, -0.002, 1.055, 1.092, "metal_dark", ao=0.88)
        kb.add_box(rx - 0.012, rx + 0.012, ry + 0.016, -0.002, 0.235, 0.260, "metal_dark", ao=0.80)
        # Side return intermediate vertical pickets (3 per side)
        for py in (-0.34, -0.22, -0.10):
            kb.add_box(rx - 0.007, rx + 0.007, py - 0.007, py + 0.007, 0.262, 1.053, "metal_galv", ao=0.86)
        # Main corner post down to slab
        kb.add_box(rx - 0.018, rx + 0.018, ry - 0.018, ry + 0.018, lz0 + TUCK, 1.053, "metal_dark", ao=0.86)

    # Center structural post + 14 slender light-galvanized vertical pickets (signature Swiss airy look!)
    kb.add_box(-0.014, 0.014, ry - 0.014, ry + 0.014, lz0 + TUCK, 1.053, "metal_dark", ao=0.86)
    picket_xs = [x for x in (-1.06, -0.92, -0.78, -0.64, -0.50, -0.36, -0.22, -0.11,
                              0.11, 0.22, 0.36, 0.50, 0.64, 0.78, 0.92, 1.06)]
    for bx in picket_xs:
        kb.add_box(bx - 0.007, bx + 0.007, ry - 0.007, ry + 0.007, 0.264, 1.053, "metal_galv", ao=0.88)

    # 4. Recessed floor-to-lintel French balcony door + tall sidelight window (glass at Y = 0.268)
    # Blind head-box tucked inside deep loggia reveal
    kb.add_box(lx0 + TUCK, lx1 - TUCK, 0.085, 0.175, lz1 - 0.16, lz1 - 0.036, "metal_dark", ao=0.60)
    kb.add_angled_slat(lx0 + 0.035, lx1 - 0.035, 0.130, lz1 - 0.185, 0.068, 0.008, 22.0, "shutter_primary", ao=0.72)

    fy0, fy1 = 0.236, 0.292
    div_x = 0.08
    kb.add_box(lx0 + TUCK, lx1 - TUCK, fy0, fy1, lz0 + TUCK, lz0 + 0.056, "metal_dark", ao=0.68)
    kb.add_box(lx0 + TUCK, lx1 - TUCK, fy0, fy1, lz1 - 0.218, lz1 - 0.162, "metal_dark", ao=0.66)
    kb.add_box(lx0 + TUCK, lx0 + 0.052, fy0, fy1, lz0 + 0.058, lz1 - 0.220, "metal_dark", ao=0.68)
    kb.add_box(lx1 - 0.052, lx1 - TUCK, fy0, fy1, lz0 + 0.058, lz1 - 0.220, "metal_dark", ao=0.68)
    kb.add_box(div_x - 0.028, div_x + 0.028, fy0 - 0.005, fy1 - 0.002, lz0 + 0.058, lz1 - 0.220, "metal_dark", ao=0.72)
    # Left sidelight lower opaque kick panel + sill bar
    kb.add_box(lx0 + 0.054, div_x - 0.030, fy0 + 0.012, fy1 - 0.008, lz0 + 0.058, 0.88, "concrete_slab", ao=0.66)
    kb.add_box(lx0 + 0.054, div_x - 0.030, fy0, fy1 - 0.002, 0.882, 0.935, "metal_dark", ao=0.70)
    # Door kick rail & silver lever handle
    kb.add_box(div_x + 0.030, lx1 - 0.054, fy0, fy1 - 0.002, lz0 + 0.058, 0.36, "metal_dark", ao=0.68)
    kb.add_box(lx1 - 0.135, lx1 - 0.075, fy0 - 0.028, fy0 + 0.003, 1.02, 1.07, "metal_galv", ao=0.88)

    # Two individual glass panes (UV [0,1]x[0,1] per pane)
    kb.add_glass_pane(lx0 + 0.054, div_x - 0.030, 0.268, 0.937, lz1 - 0.220)
    kb.add_glass_pane(div_x + 0.030, lx1 - 0.054, 0.268, 0.362, lz1 - 0.220)

    return kb.finish()


def build_wall_solid(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """2.5 x 3.1 m clean monolithic architectural concrete bay with subtle hairline
    vertical & horizontal expansion joints (zero Lego grid grooves or square nubs).
    """
    kb = KitBuilder("vissigen_concrete_wall_solid", mats)
    hw = BAY_W * 0.5  # 1.25

    # Unified closed core sealing joints & owning 100% of Y = +0.45 interior_plaster
    _add_interior_back_wall(kb, -hw, hw, 0.020, 0.0, BAY_H, ao=0.64)

    # 2x2 smooth architectural precast panels with crisp fine 1.6 cm hairline reveals
    x_ranges = [(-hw + 0.008, -0.008), (0.008, hw - 0.008)]
    z_ranges = [(0.008, 1.542), (1.558, BAY_H - 0.008)]
    for x0, x1 in x_ranges:
        for z0, z1 in z_ranges:
            kb.add_box(x0, x1, 0.0, 0.020 - TUCK, z0, z1, "wall_primary", ao=0.97)

    # Subtle recessed drip molding at base of bay (2 cm high, flush architectural datum)
    kb.add_box(-hw, hw, 0.004, 0.018, 0.0, 0.006, "metal_dark", ao=0.72)
    # 4 tiny flush-recessed circular/square galvanized form-tie flush plugs (subtle, NOT protruding!)
    for tx in (-0.63, 0.63):
        for tz in (0.775, 2.325):
            kb.add_box(tx - 0.014, tx + 0.014, -0.002, 0.001, tz - 0.014, tz + 0.014, "stone_trim", ao=0.80)

    return kb.finish()


def build_corner_pilaster(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """0.50 x 3.1 m x 0.50 m crisp chamfered precast corner pilaster with subtle
    shadow-gap reveal and sleek vertical zinc rainwater downpipe bead (inspired by
    the clean right corner of vissigen_110.jpg).

    Strictly bounded inside X in [-0.25, +0.25], Y in [-0.25, +0.25], Z in [0.0, 3.10].
    """
    kb = KitBuilder("vissigen_concrete_corner_pilaster", mats)
    hc = CORNER_W * 0.5  # 0.25
    ch = 0.048           # clean crisp modernist chamfer

    # Recessed shadow-gap core shaft (full height 0..3.10, stays strictly inside ±0.25)
    core_hc = hc - 0.024
    core_poly = [(-core_hc, -core_hc), (core_hc, -core_hc), (core_hc, core_hc), (-core_hc, core_hc)]
    kb.add_prism_xy(core_poly, 0.0, BAY_H, "concrete_slab", ao=0.70)

    # Two smooth chamfered concrete drum tiers (hairline horizontal shadow gap at Z=1.55)
    outer_hc = hc - 0.010  # outer concrete stops at 0.24 so zinc corner bead fits inside 0.25!
    pier_poly = [
        (-outer_hc + ch, -outer_hc),
        (outer_hc - ch, -outer_hc),
        (outer_hc, -outer_hc + ch),
        (outer_hc, outer_hc - ch),
        (outer_hc - ch, outer_hc),
        (-outer_hc + ch, outer_hc),
        (-outer_hc, outer_hc - ch),
        (-outer_hc, -outer_hc + ch),
    ]
    side_mats = [
        "wall_primary", "wall_primary", "wall_primary", "wall_primary",
        "interior_plaster", "wall_primary", "wall_primary", "wall_primary",
    ]
    for z0, z1 in ((0.008, 1.542), (1.558, BAY_H - 0.008)):
        kb.add_prism_xy(pier_poly, z0, z1, "wall_primary", side_mats=side_mats, ao=0.97)

    # Recessed back face trim plate closing exact Y = +0.250 (0.500 x 0.500 exact footprint!)
    kb.add_box(-0.020, 0.020, outer_hc - 0.004, hc, 0.010, BAY_H - 0.010, "interior_plaster", ao=0.92)
    # Sleek slender galvanized corner rainwater downpipe / folded corner bead (all strictly <= 0.25!)
    kb.add_box(-0.020, 0.020, -hc, -outer_hc + 0.004, 0.0, BAY_H, "metal_galv", ao=0.90)
    # 3 subtle mounting collar straps holding the slender corner downpipe (NOT chunky ladder rings!)
    for cz in (0.45, 1.55, 2.65):
        kb.add_box(-0.028, 0.028, -hc + 0.001, -outer_hc + 0.006, cz - 0.014, cz + 0.014, "metal_dark", ao=0.80)
    # Subtle slim vertical shadow fillets along side wall mating faces (within ±0.25)
    kb.add_box(-hc, -outer_hc + 0.004, -0.016, 0.016, 0.010, BAY_H - 0.010, "metal_dark", ao=0.82)
    kb.add_box(outer_hc - 0.004, hc, -0.016, 0.016, 0.010, BAY_H - 0.010, "metal_dark", ao=0.82)

    return kb.finish()


def build_cornice_eave(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """2.5 x 0.75 m standing-seam ribbed blue-slate parapet fascia + continuous thin
    zinc drip coping cap (direct 1:1 cue from the roofline of vissigen_110.jpg!).

    Strictly bounded inside X in [-1.25, +1.25], Z in [0.0, 0.75].
    """
    kb = KitBuilder("vissigen_concrete_cornice_eave", mats)
    hw = BAY_W * 0.5  # 1.25

    # Unified closed rear backing core (owns 100% of Y = +0.45 interior_plaster)
    _add_interior_back_wall(kb, -hw, hw, 0.028, 0.0, 0.62, ao=0.64)

    # Lower crisp dark drip shadow strip at seam with top floor wall
    kb.add_box(-hw, hw, -0.012, 0.026, 0.0, 0.028, "metal_dark", ao=0.76)

    # Standing-seam blue-slate anodized fascia panel (direct cue from vissigen_110.jpg!)
    kb.add_box(-hw, hw, 0.004, 0.026, 0.030, 0.605, "shutter_primary", ao=0.90)
    # 10 clean raised vertical standing-seam ribs evenly spaced across full 2.50 m bay
    n_ribs = 10
    for i in range(n_ribs):
        rx = -hw + 0.125 + (BAY_W - 0.25) * i / (n_ribs - 1)
        kb.add_box(rx - 0.012, rx + 0.012, -0.022, 0.002, 0.032, 0.603, "metal_dark", ao=0.88)

    # Projecting architectural precast coping sill edge beneath folded metal cap
    coping_poly = [
        (-0.115, 0.618),
        (-0.115, 0.688),
        (0.446, 0.668),
        (0.446, 0.606),
        (-0.088, 0.606),
        (-0.088, 0.618),
    ]
    kb.add_prism_yz(coping_poly, -hw, hw, "stone_trim", ao=0.95, side_ao=0.88)

    # Razor-clean continuous thin folded zinc/galvanized parapet coping cap (EXACT Z max = 0.750!)
    cap_poly = [
        (-0.142, 0.692),
        (-0.142, 0.750),
        (WALL_THICK, 0.726),
        (WALL_THICK, 0.672),
        (-0.112, 0.692),
    ]
    kb.add_prism_yz(cap_poly, -hw, hw, "metal_galv", ao=0.94, side_ao=0.88)
    # Clean crisp outer vertical drip apron (dark slate underside lip for contrast)
    kb.add_box(-hw, hw, -0.144, -0.116, 0.660, 0.690, "metal_dark", ao=0.86)

    # Rear roof-turnup parapet backing strip (cleanly finishes rear top edge)
    kb.add_box(-hw, hw, WALL_THICK - 0.028, WALL_THICK, 0.622, 0.670,
               "concrete_slab", face_mats={"+y": "interior_plaster"}, ao=0.86)

    return kb.finish()


BUILDERS = {
    "vissigen_concrete_ground_shop": build_ground_shop,
    "vissigen_concrete_wall_window_a": build_wall_window_a,
    "vissigen_concrete_wall_window_b": build_wall_window_b,
    "vissigen_concrete_wall_balcony": build_wall_balcony,
    "vissigen_concrete_wall_solid": build_wall_solid,
    "vissigen_concrete_corner_pilaster": build_corner_pilaster,
    "vissigen_concrete_cornice_eave": build_cornice_eave,
}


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


def _setup_preview_render(size_x: int = 1280, size_y: int = 960) -> None:
    scene = bpy.context.scene
    scene.render.engine = "BLENDER_EEVEE"
    scene.render.resolution_x = size_x
    scene.render.resolution_y = size_y
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"
    scene.view_settings.look = "AgX - Medium High Contrast"

    world = bpy.data.worlds.new("PreviewWorld")
    scene.world = world
    if world.node_tree is None:
        world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg:
        bg.inputs["Color"].default_value = (0.46, 0.57, 0.72, 1.0)
        bg.inputs["Strength"].default_value = 0.78

    sun_data = bpy.data.lights.new("KeySun", type="SUN")
    sun_data.energy = 3.9
    sun_data.color = (1.0, 0.95, 0.88)
    sun_data.angle = math.radians(1.1)
    sun = bpy.data.objects.new("KeySun", sun_data)
    scene.collection.objects.link(sun)
    sun.rotation_euler = (math.radians(52.0), 0.0, math.radians(-38.0))

    fill_data = bpy.data.lights.new("FillSun", type="SUN")
    fill_data.energy = 0.85
    fill_data.color = (0.74, 0.85, 1.0)
    fill_data.use_shadow = False
    fill = bpy.data.objects.new("FillSun", fill_data)
    scene.collection.objects.link(fill)
    fill.rotation_euler = (math.radians(65.0), 0.0, math.radians(145.0))


def _aim_camera(cam_obj: bpy.types.Object, loc: tuple[float, float, float], target: tuple[float, float, float], lens: float = 42.0) -> None:
    cam_obj.location = Vector(loc)
    direction = Vector(target) - cam_obj.location
    cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
    cam_obj.data.lens = lens
    cam_obj.data.clip_start = 0.05
    cam_obj.data.clip_end = 200.0


def render_facade_preview(preview_dir: Path, blend_dir: Path | None = None) -> None:
    reset_scene()
    mats = ensure_materials()
    preview_dir.mkdir(parents=True, exist_ok=True)

    templates: dict[str, bpy.types.Mesh] = {}
    for name, fn in BUILDERS.items():
        obj = fn(mats)
        templates[name] = obj.data
        bpy.data.objects.remove(obj, do_unlink=True)

    def place(piece: str, x: float, y: float, z: float, rz_deg: float = 0.0, tag: str = "") -> None:
        inst = bpy.data.objects.new(tag or f"{piece}_{x:.1f}_{z:.1f}", templates[piece])
        inst.location = (x, y, z)
        inst.rotation_euler = (0.0, 0.0, math.radians(rz_deg))
        bpy.context.scene.collection.objects.link(inst)

    layout = [
        ("vissigen_concrete_ground_shop", -2.5, 0.0),
        ("vissigen_concrete_wall_solid", 0.0, 0.0),
        ("vissigen_concrete_ground_shop", 2.5, 0.0),
        ("vissigen_concrete_wall_window_a", -2.5, 3.1),
        ("vissigen_concrete_wall_balcony", 0.0, 3.1),
        ("vissigen_concrete_wall_window_b", 2.5, 3.1),
        ("vissigen_concrete_wall_window_b", -2.5, 6.2),
        ("vissigen_concrete_wall_balcony", 0.0, 6.2),
        ("vissigen_concrete_wall_window_a", 2.5, 6.2),
        ("vissigen_concrete_cornice_eave", -2.5, 9.3),
        ("vissigen_concrete_cornice_eave", 0.0, 9.3),
        ("vissigen_concrete_cornice_eave", 2.5, 9.3),
    ]
    for idx, (piece, x, z) in enumerate(layout):
        place(piece, x, 0.0, z, tag=f"bay_{idx:02d}")

    for z in (0.0, 3.1, 6.2):
        place("vissigen_concrete_corner_pilaster", -3.75, 0.225, z, tag=f"corner_L_{z:.1f}")
        place("vissigen_concrete_corner_pilaster", 3.75, 0.225, z, tag=f"corner_R_{z:.1f}")

    bm_g = bmesh.new()
    bmesh.ops.create_grid(bm_g, x_segments=1, y_segments=1, size=24.0)
    mesh_g = bpy.data.meshes.new("PreviewGround")
    bm_g.to_mesh(mesh_g)
    bm_g.free()
    mat_g = bpy.data.materials.new("PreviewGroundMat")
    if mat_g.node_tree is None:
        mat_g.use_nodes = True
    mat_g.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.15, 0.15, 0.16, 1.0)
    mat_g.node_tree.nodes["Principled BSDF"].inputs["Roughness"].default_value = 0.95
    mesh_g.materials.append(mat_g)
    ground_obj = bpy.data.objects.new("PreviewGround", mesh_g)
    ground_obj.location = (0.0, -6.0, 0.0)
    bpy.context.scene.collection.objects.link(ground_obj)

    _setup_preview_render(1280, 960)
    cam_data = bpy.data.cameras.new("PreviewCam")
    cam_obj = bpy.data.objects.new("PreviewCam", cam_data)
    bpy.context.scene.collection.objects.link(cam_obj)
    bpy.context.scene.camera = cam_obj

    if blend_dir is not None:
        blend_dir.mkdir(parents=True, exist_ok=True)
        bpy.ops.wm.save_as_mainfile(filepath=str(blend_dir / "vissigen_concrete_facade_preview.blend"))

    views = [
        ("vissigen_facade_front.png", (0.0, -18.5, 4.8), (0.0, 0.0, 4.7), 40.0),
        ("vissigen_facade_oblique.png", (11.5, -13.0, 5.2), (0.0, 0.0, 4.7), 38.0),
        ("vissigen_facade_closeup.png", (4.8, -6.8, 4.6), (0.8, 0.0, 4.6), 44.0),
        ("vissigen_facade_rear.png", (-7.5, 15.5, 5.5), (0.0, 0.45, 4.6), 36.0),
    ]
    for filename, loc, target, lens in views:
        _aim_camera(cam_obj, loc, target, lens=lens)
        bpy.context.scene.render.filepath = str(preview_dir / filename)
        bpy.ops.render.render(write_still=True)


def parse_args(argv: list[str]) -> argparse.Namespace:
    if "--" in argv:
        argv = argv[argv.index("--") + 1:]
    else:
        argv = []
    p = argparse.ArgumentParser(description="Build Sion Kit 3: vissigen_concrete")
    p.add_argument("--out-dir", required=True, help="Output directory for exported .glb modules")
    p.add_argument("--preview-dir", default="", help="Optional output directory for facade preview PNGs")
    p.add_argument("--blend-dir", default="", help="Optional output directory for .blend files")
    return p.parse_args(argv)


def main() -> int:
    args = parse_args(sys.argv)
    out_dir = Path(args.out_dir).resolve()
    blend_dir = Path(args.blend_dir).resolve() if args.blend_dir else None
    preview_dir = Path(args.preview_dir).resolve() if args.preview_dir else None

    out_dir.mkdir(parents=True, exist_ok=True)
    if blend_dir is not None:
        blend_dir.mkdir(parents=True, exist_ok=True)

    print("=== Building Sion Kit 3: vissigen_concrete (v2, photo-matched to vissigen_110.jpg) ===")
    for name, builder in BUILDERS.items():
        reset_scene()
        mats = ensure_materials()
        obj = builder(mats)
        mesh = obj.data
        mesh.calc_loop_triangles()
        tris = len(mesh.loop_triangles)
        if blend_dir is not None:
            bpy.ops.wm.save_as_mainfile(filepath=str(blend_dir / f"{name}.blend"))
        glb_path = out_dir / f"{name}.glb"
        export_glb(obj, glb_path)
        size_kb = glb_path.stat().st_size / 1024.0
        print(f"  EXPORTED {name}.glb | tris={tris} | size={size_kb:.1f} KiB")

    if preview_dir is not None:
        print(f"=== Rendering facade previews to {preview_dir} ===")
        render_facade_preview(preview_dir, blend_dir=blend_dir)

    print("=== Done ===")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
