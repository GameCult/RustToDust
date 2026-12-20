"""Reproducible Blender generator for Sion Ronquoz Industrial / Stadium Expansion Kit.

Builds 4 watertight, outward-wound 2-manifold architectural detail modules
(LOD0 + closed LOD1) inside assets/kits/sion/ronquoz_expansion/:
  1. ronquoz_industrial_loading_canopy.glb (+ _lod1.glb)
     Steel I-beam cantilevered loading-dock canopy, concrete dock apron & skirt,
     rubber dock bumpers, galvanized dock edge, LED bay light, and yellow-black
     safety bollards.
  2. ronquoz_industrial_roof_hvac.glb (+ _lod1.glb)
     Rooftop industrial HVAC chiller unit with twin condenser fans & louver
     intakes, flanged galvanized ducting, and glazed skylight monitor roof module.
  3. ronquoz_industrial_clerestory_bay.glb (+ _lod1.glb)
     5.0 x 4.0 m insulated metal cladding bay with trapezoidal standing-seam ribs,
     structural girt I-bar, intake louver grille, and steel-mullioned 8-pane
     clerestory ribbon window with solid reflective window_glass over closed
     interior backing (zero unglazed holes).
  4. ronquoz_industrial_office_entry.glb (+ _lod1.glb)
     5.0 x 4.0 m (+ 1.20 m skirt) modern Swiss commercial/warehouse corner office
     entry with anodized steel cantilevered canopy, recessed glazed double-door
     curtain wall, vertical pull bars, and horizontal aluminum louver accent screens.

Coordinate convention (glTF Y-up via export_yup=True):
  +X : right along facade (5.0 m bays span X in [-2.50, +2.50])
  +Y : up (facade bays [0.0, 4.0], ground skirts down to -1.20; roof HVAC seated at Y=0.0)
  +Z : outward street normal (Z=0.0 nominal wall plane, Z=-0.45 closed interior rear face)
Blender authoring frame (right-handed -90 deg about +X):
  (x_g, y_g, z_g) -> (x_g, -z_g, y_g)

Usage:
  blender --background --factory-startup --python tools/maps/sion/kits/build_ronquoz_expansion_kit.py -- \
      --out-dir assets/kits/sion/ronquoz_expansion \
      [--preview-dir <dir>]
"""

from __future__ import annotations

import argparse
import json
import math
import sys
from pathlib import Path
from typing import Sequence

import bmesh
import bpy
from mathutils import Vector

# Shared Ronquoz Industrial 5.0 m x 4.0 m bay datums (matches build_ronquoz_industrial.py)
BAY_W = 5.00
HALF_W = BAY_W * 0.50
BAY_H = 4.00
WALL_BACK_Z = -0.45
GROUND_SKIRT_Y = -1.20
RIB_CENTERS = [-2.25 + i * 0.50 for i in range(10)]

# PBR preview materials (strictly use_backface_culling = True -> doubleSided = false in glTF 2.0)
# Standard Sion semantic names plus `hazard_yellow` / `rubber_black` for dock safety hardware.
MATERIAL_SPECS: dict[str, tuple[tuple[float, float, float], float, float]] = {
    "wall_primary":     ((0.50, 0.54, 0.57), 0.45, 0.50),  # Valais slate-grey corrugated steel
    "shutter_primary":  ((0.11, 0.30, 0.48), 0.42, 0.44),  # Deep SBB industrial blue accent
    "awning_primary":   ((0.20, 0.34, 0.39), 0.35, 0.48),  # Swiss industrial steel-teal fascia
    "stone_trim":       ((0.68, 0.66, 0.62), 0.02, 0.84),  # Light precast concrete / coping trim
    "plinth_stone":     ((0.24, 0.24, 0.23), 0.02, 0.90),  # Dark poured concrete base skirt / curb
    "concrete_slab":    ((0.56, 0.56, 0.54), 0.04, 0.86),  # Raw poured Swiss concrete apron/dado
    "window_glass":     ((0.14, 0.25, 0.34), 0.16, 0.07),  # Reflective Alpine clerestory/entry glass
    "frame_light":      ((0.80, 0.81, 0.79), 0.12, 0.44),  # Light soffit inlay / diffuser panel
    "metal_dark":       ((0.12, 0.14, 0.17), 0.76, 0.38),  # Anodized anthracite steel beams/mullions
    "metal_galv":       ((0.69, 0.73, 0.76), 0.84, 0.32),  # Brushed galvanized ducts/louvers/flashing
    "interior_plaster": ((0.60, 0.59, 0.56), 0.00, 0.90),  # Closed interior wall backing
    "hazard_yellow":    ((0.92, 0.68, 0.05), 0.06, 0.42),  # Swiss industrial safety bollard yellow
    "rubber_black":     ((0.06, 0.06, 0.065), 0.02, 0.86), # Heavy molded dock bumper rubber
}


def srgb_to_linear(c: float) -> float:
    return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4


def g2b(x: float, y: float, z: float) -> Vector:
    return Vector((float(x), -float(z), float(y)))


def ensure_materials() -> dict[str, bpy.types.Material]:
    mats: dict[str, bpy.types.Material] = {}
    for name, (srgb, metal, rough) in MATERIAL_SPECS.items():
        mat = bpy.data.materials.get(name)
        if mat is None:
            mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        bsdf = next((n for n in mat.node_tree.nodes if n.type == "BSDF_PRINCIPLED"), None)
        if bsdf is None:
            mat.node_tree.nodes.clear()
            out = mat.node_tree.nodes.new("ShaderNodeOutputMaterial")
            bsdf = mat.node_tree.nodes.new("ShaderNodeBsdfPrincipled")
            mat.node_tree.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
        lin = (srgb_to_linear(srgb[0]), srgb_to_linear(srgb[1]), srgb_to_linear(srgb[2]), 1.0)
        bsdf.inputs["Base Color"].default_value = lin
        bsdf.inputs["Metallic"].default_value = metal
        bsdf.inputs["Roughness"].default_value = rough
        if name == "window_glass" and "Specular IOR Level" in bsdf.inputs:
            bsdf.inputs["Specular IOR Level"].default_value = 0.90
        mat.diffuse_color = lin
        mat.use_backface_culling = True
        mats[name] = mat
    return mats


class ExpansionKitBuilder:
    """Accumulates strictly closed, outward-wound 2-manifold solids in glTF Y-up space.

    Every solid shell has:
      - Signed volume > 0 check (guaranteed outward winding, zero inverted normals).
      - Right-handed metric UVs (1 UV = 1 m) on opaque faces, normalized [0,1]x[0,1] on glass fronts.
      - Per-corner crevice AO stored in COLOR_0 (R=1.0, G=1.0, B=ao, A=1.0).
      - Clean flat normals on hard architectural edges, optional smooth on cylinders.
    """

    def __init__(self, name: str, materials: dict[str, bpy.types.Material]) -> None:
        self.name = name
        self.materials = materials
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        self.col_layer = self.bm.loops.layers.color.new("COLOR_0")
        self.mat_order: list[str] = []
        self.mat_index: dict[str, int] = {}

    def _mat_idx(self, mat_name: str) -> int:
        if mat_name not in self.mat_index:
            self.mat_index[mat_name] = len(self.mat_order)
            self.mat_order.append(mat_name)
        return self.mat_index[mat_name]

    @staticmethod
    def _signed_volume(faces_pts: list[list[Vector]]) -> float:
        vol = 0.0
        for pts in faces_pts:
            p0 = pts[0]
            for i in range(1, len(pts) - 1):
                vol += p0.dot(pts[i].cross(pts[i + 1])) / 6.0
        return vol

    @staticmethod
    def _tangent_frame(n: Vector) -> tuple[Vector, Vector]:
        nn = n.normalized()
        if abs(nn.z) > 0.92:
            t = Vector((1.0, 0.0, 0.0)) if nn.z > 0.0 else Vector((-1.0, 0.0, 0.0))
            b = Vector((0.0, 1.0, 0.0))
        elif abs(nn.x) > 0.92:
            t = Vector((0.0, 0.0, -1.0)) if nn.x > 0.0 else Vector((0.0, 0.0, 1.0))
            b = Vector((0.0, 1.0, 0.0))
        elif abs(nn.y) > 0.92:
            t = Vector((1.0, 0.0, 0.0))
            b = Vector((0.0, 0.0, -1.0)) if nn.y > 0.0 else Vector((0.0, 0.0, 1.0))
        else:
            ref = Vector((0.0, 1.0, 0.0)) if abs(nn.y) < 0.88 else Vector((1.0, 0.0, 0.0))
            t = ref.cross(nn).normalized()
            b = nn.cross(t).normalized()
        if t.cross(b).dot(nn) < 0.0:
            t = -t
        return t, b

    def _assign_face(
        self,
        face: bmesh.types.BMFace,
        pts_g: list[Vector],
        mat_name: str,
        ao: float,
        explicit_uvs: list[tuple[float, float]] | None = None,
        smooth: bool = False,
    ) -> None:
        face.material_index = self._mat_idx(mat_name)
        face.smooth = smooth
        ao_c = max(0.30, min(1.0, ao))
        if explicit_uvs is not None:
            for loop, uv in zip(face.loops, explicit_uvs):
                loop[self.uv_layer].uv = uv
                loop[self.col_layer] = (1.0, 1.0, ao_c, 1.0)
            return
        n = Vector((0.0, 0.0, 0.0))
        p0 = pts_g[0]
        for i in range(1, len(pts_g) - 1):
            n += (pts_g[i] - p0).cross(pts_g[i + 1] - p0)
        if n.length_squared < 1e-16:
            n = Vector((0.0, 0.0, 1.0))
        else:
            n.normalize()
        t, b = self._tangent_frame(n)
        for loop, p in zip(face.loops, pts_g):
            loop[self.uv_layer].uv = (p.dot(t), p.dot(b))
            loop[self.col_layer] = (1.0, 1.0, ao_c, 1.0)

    def add_solid(
        self,
        verts_g: Sequence[Vector],
        faces_idx: Sequence[tuple[int, ...]],
        face_mats: Sequence[str] | str,
        face_aos: Sequence[float] | float = 0.94,
        face_uvs: Sequence[list[tuple[float, float]] | None] | None = None,
        smooth_faces: set[int] | None = None,
    ) -> None:
        vg = list(verts_g)
        f_pts = [[vg[i] for i in f] for f in faces_idx]
        flip = self._signed_volume(f_pts) < 0.0
        bv = [self.bm.verts.new(g2b(p.x, p.y, p.z)) for p in vg]
        for fi, idxs in enumerate(faces_idx):
            mat_name = face_mats[fi] if isinstance(face_mats, (list, tuple)) else face_mats
            ao_val = face_aos[fi] if isinstance(face_aos, (list, tuple)) else face_aos
            uv_list = face_uvs[fi] if face_uvs is not None else None
            if flip:
                idxs = tuple(reversed(idxs))
                if uv_list is not None:
                    uv_list = list(reversed(uv_list))
            pts = [vg[i] for i in idxs]
            f = self.bm.faces.new([bv[i] for i in idxs])
            self._assign_face(f, pts, mat_name, ao_val, explicit_uvs=uv_list,
                              smooth=bool(smooth_faces and fi in smooth_faces))

    def add_box(
        self,
        x0: float, x1: float,
        y0: float, y1: float,
        z0: float, z1: float,
        mat: str,
        *,
        face_mats: dict[str, str] | None = None,
        ao: float = 0.94,
        face_ao: dict[str, float] | None = None,
        front_unit_uv: bool = False,
        top_unit_uv: bool = False,
    ) -> None:
        if x1 <= x0 + 1e-5 or y1 <= y0 + 1e-5 or z1 <= z0 + 1e-5:
            return
        fm = face_mats or {}
        fa = face_ao or {}
        pts = [
            Vector((x0, y0, z0)),  # 0
            Vector((x1, y0, z0)),  # 1
            Vector((x1, y1, z0)),  # 2
            Vector((x0, y1, z0)),  # 3
            Vector((x0, y0, z1)),  # 4
            Vector((x1, y0, z1)),  # 5
            Vector((x1, y1, z1)),  # 6
            Vector((x0, y1, z1)),  # 7
        ]
        quads = [
            ("+z", (4, 5, 6, 7)),
            ("-z", (1, 0, 3, 2)),
            ("+x", (5, 1, 2, 6)),
            ("-x", (0, 4, 7, 3)),
            ("+y", (7, 6, 2, 3)),
            ("-y", (0, 1, 5, 4)),
        ]
        mats = [fm.get(k, mat) for k, _ in quads]
        aos = [fa.get(k, ao * (0.76 if k == "-y" else 1.0)) for k, _ in quads]
        uvs: list[list[tuple[float, float]] | None] = []
        for k, _ in quads:
            if (front_unit_uv and k == "+z") or (top_unit_uv and k == "+y"):
                uvs.append([(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)])
            else:
                uvs.append(None)
        self.add_solid(pts, [q for _, q in quads], mats, aos, face_uvs=uvs)

    def add_glass_pane(
        self,
        x0: float, x1: float,
        y0: float, y1: float,
        z_back: float, z_front: float,
        ao: float = 0.88,
    ) -> None:
        """Closed glass solid with normalized [0,1]x[0,1] UV on +Z front and metal_dark hidden sides."""
        self.add_box(
            x0, x1, y0, y1, z_back, z_front,
            "window_glass",
            face_mats={"-z": "metal_dark", "+x": "metal_dark", "-x": "metal_dark", "+y": "metal_dark", "-y": "metal_dark"},
            ao=0.72,
            face_ao={"+z": ao},
            front_unit_uv=True,
        )

    def add_prism_yz(
        self,
        poly_yz: Sequence[tuple[float, float]],
        x0: float, x1: float,
        mat: str,
        *,
        ao: float = 0.94,
        side_mats: Sequence[str] | None = None,
    ) -> None:
        pts = list(poly_yz)
        n = len(pts)
        area2 = sum(pts[i][0] * pts[(i + 1) % n][1] - pts[(i + 1) % n][0] * pts[i][1] for i in range(n))
        if area2 < 0.0:
            pts.reverse()
        verts = [Vector((x0, y, z)) for y, z in pts] + [Vector((x1, y, z)) for y, z in pts]
        faces: list[tuple[int, ...]] = [
            tuple(reversed(range(n))),      # -X
            tuple(range(n, 2 * n)),         # +X
        ]
        fmats = [mat, mat]
        for i in range(n):
            j = (i + 1) % n
            faces.append((i, j, n + j, n + i))
            fmats.append(side_mats[i] if side_mats is not None else mat)
        self.add_solid(verts, faces, fmats, ao)

    def add_prism_xz(
        self,
        poly_xz: Sequence[tuple[float, float]],
        y0: float, y1: float,
        mat: str,
        *,
        ao: float = 0.94,
        cap_mat: str | None = None,
        smooth_sides: bool = False,
    ) -> None:
        pts = list(poly_xz)
        n = len(pts)
        verts = [Vector((x, y0, z)) for x, z in pts] + [Vector((x, y1, z)) for x, z in pts]
        faces: list[tuple[int, ...]] = [
            tuple(reversed(range(n))),      # -Y
            tuple(range(n, 2 * n)),         # +Y
        ]
        cm = cap_mat or mat
        fmats = [cm, cm]
        smooth_set: set[int] = set()
        for i in range(n):
            j = (i + 1) % n
            fi = len(faces)
            faces.append((i, j, n + j, n + i))
            fmats.append(mat)
            if smooth_sides:
                smooth_set.add(fi)
        self.add_solid(verts, faces, fmats, ao, smooth_faces=smooth_set or None)

    def add_cylinder_y(
        self,
        xc: float, zc: float,
        y0: float, y1: float,
        radius: float,
        sides: int,
        mat: str,
        *,
        ao: float = 0.92,
        smooth: bool = True,
    ) -> None:
        poly = [
            (xc + radius * math.cos(2.0 * math.pi * i / sides),
             zc - radius * math.sin(2.0 * math.pi * i / sides))
            for i in range(sides)
        ]
        self.add_prism_xz(poly, y0, y1, mat, ao=ao, smooth_sides=smooth)

    def add_strut(
        self,
        p0: tuple[float, float, float],
        p1: tuple[float, float, float],
        half_w: float,
        half_h: float,
        mat: str,
        ao: float = 0.90,
    ) -> None:
        a, b = Vector(p0), Vector(p1)
        axis = b - a
        if axis.length < 1e-5:
            return
        d = axis.normalized()
        ref = Vector((1.0, 0.0, 0.0)) if abs(d.x) < 0.85 else Vector((0.0, 1.0, 0.0))
        u = d.cross(ref).normalized() * half_w
        v = u.normalized().cross(d).normalized() * half_h
        ring_a = [a - u - v, a + u - v, a + u + v, a - u + v]
        ring_b = [b - u - v, b + u - v, b + u + v, b - u + v]
        verts = ring_a + ring_b
        faces: list[tuple[int, ...]] = [(0, 3, 2, 1), (4, 5, 6, 7)]
        for i in range(4):
            j = (i + 1) % 4
            faces.append((i, j, 4 + j, 4 + i))
        self.add_solid(verts, faces, mat, ao)

    def add_trapezoid_rib(
        self,
        xc: float,
        y0: float, y1: float,
        z_base: float = -0.008,
        z_top: float = 0.036,
        half_base: float = 0.095,
        half_top: float = 0.048,
        mat: str = "wall_primary",
        ao: float = 0.95,
    ) -> None:
        poly = [
            (xc - half_base, z_base),
            (xc + half_base, z_base),
            (xc + half_top, z_top),
            (xc - half_top, z_top),
        ]
        self.add_prism_xz(poly, y0, y1, mat, ao=ao)

    def add_ibeam_z(
        self,
        xc: float,
        y_bot: float, y_top: float,
        z0: float, z1: float,
        flange_hw: float = 0.10,
        flange_t: float = 0.028,
        web_hw: float = 0.018,
        mat: str = "metal_dark",
        ao: float = 0.88,
    ) -> None:
        self.add_box(xc - flange_hw, xc + flange_hw, y_bot, y_bot + flange_t, z0, z1, mat, ao=ao * 0.90)
        self.add_box(xc - flange_hw, xc + flange_hw, y_top - flange_t, y_top, z0, z1, mat, ao=ao)
        self.add_box(xc - web_hw, xc + web_hw, y_bot + flange_t, y_top - flange_t, z0, z1, mat, ao=ao * 0.78)

    def add_hazard_bollard(self, xc: float, zc: float, y_base: float, height: float = 1.00, r: float = 0.088) -> None:
        """Yellow-black Swiss industrial safety crash bollard with base flange and domed cap."""
        # Bolted steel baseplate
        self.add_box(xc - r - 0.04, xc + r + 0.04, y_base, y_base + 0.028, zc - r - 0.04, zc + r + 0.04, "metal_dark", ao=0.80)
        # Alternating black / yellow bands
        bands = [
            (0.028, 0.24, "rubber_black"),
            (0.24,  0.44, "hazard_yellow"),
            (0.44,  0.60, "rubber_black"),
            (0.60,  0.80, "hazard_yellow"),
            (0.80,  0.94, "rubber_black"),
        ]
        for b0, b1, bmat in bands:
            self.add_cylinder_y(xc, zc, y_base + b0, y_base + min(b1, height - 0.06), r, 10, bmat, ao=0.94)
        # Yellow crown ring & tapered cap
        self.add_cylinder_y(xc, zc, y_base + height - 0.06, y_base + height - 0.02, r * 0.98, 10, "hazard_yellow", ao=0.98)
        self.add_cylinder_y(xc, zc, y_base + height - 0.02, y_base + height, r * 0.78, 10, "metal_dark", ao=0.94)

    def finish(self) -> bpy.types.Object:
        bmesh.ops.triangulate(self.bm, faces=self.bm.faces[:], quad_method="BEAUTY", ngon_method="EAR_CLIP")
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces[:])
        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for mname in self.mat_order:
            mesh.materials.append(self.materials[mname])
        if "COLOR_0" in mesh.color_attributes:
            mesh.color_attributes.active_color = mesh.color_attributes["COLOR_0"]
            mesh.color_attributes.default_color_name = "COLOR_0"
        mesh.update()
        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.scene.collection.objects.link(obj)
        return obj


# ---------------------------------------------------------------------------
# 1. Loading Dock Canopy
# ---------------------------------------------------------------------------
def build_loading_canopy(mats: dict[str, bpy.types.Material], lod1: bool = False) -> bpy.types.Object:
    name = "ronquoz_industrial_loading_canopy_lod1" if lod1 else "ronquoz_industrial_loading_canopy"
    b = ExpansionKitBuilder(name, mats)

    # Raised concrete loading-dock apron + buried plinth skirt (Y in [-1.20, 1.12])
    apron_z = 1.95
    b.add_box(-HALF_W, HALF_W, GROUND_SKIRT_Y, 0.96, WALL_BACK_Z, apron_z,
              "plinth_stone", face_mats={"-z": "interior_plaster", "+y": "concrete_slab"}, ao=0.84)
    b.add_box(-HALF_W, HALF_W, 0.96, 1.12, WALL_BACK_Z, apron_z + 0.04,
              "concrete_slab", face_mats={"-z": "interior_plaster"}, ao=0.92)
    # Galvanized dock-leveler steel curb angle lip across apron front
    b.add_box(-1.68, 1.68, 1.07, 1.125, apron_z + 0.04, apron_z + 0.075, "metal_galv", ao=0.92)
    if not lod1:
        b.add_box(-1.25, 1.25, 1.12, 1.142, 0.05, apron_z - 0.14, "metal_dark", ao=0.84)
        # Yellow edge hazard strip along both dock flanks
        for sx in (-1.0, 1.0):
            x0, x1 = sorted((sx * 1.68, sx * 2.46))
            b.add_box(x0, x1, 1.08, 1.126, apron_z + 0.04, apron_z + 0.068, "hazard_yellow", ao=0.94)

    # Steel-framed backing bay wall with subtle dock-seal bumper pads framing opening
    # (allows standalone use OR snapping flush against industrial facade)
    door_hw = 1.56
    b.add_box(-HALF_W, -door_hw, 1.12, BAY_H, WALL_BACK_Z, 0.0,
              "wall_primary", face_mats={"-z": "interior_plaster"}, ao=0.94)
    b.add_box(door_hw, HALF_W, 1.12, BAY_H, WALL_BACK_Z, 0.0,
              "wall_primary", face_mats={"-z": "interior_plaster"}, ao=0.94)
    b.add_box(-door_hw, door_hw, 3.40, BAY_H, WALL_BACK_Z, 0.0,
              "wall_primary", face_mats={"-z": "interior_plaster"}, ao=0.94)
    # Closed recessed shutter bay behind dock seal
    b.add_box(-door_hw, door_hw, 1.12, 3.40, WALL_BACK_Z, -0.26,
              "shutter_primary", face_mats={"-z": "interior_plaster"}, ao=0.76)

    if not lod1:
        # Standing-seam cladding ribs flanking the dock seal & lintel
        for xc in RIB_CENTERS:
            if abs(xc) > door_hw + 0.14:
                b.add_trapezoid_rib(xc, 1.12, BAY_H, mat="wall_primary")
            else:
                b.add_trapezoid_rib(xc, 3.55, BAY_H, mat="wall_primary")
        # Horizontal sectional seams on blue SBB roller door
        for i in range(5):
            ry = 1.50 + i * 0.40
            b.add_box(-door_hw + 0.06, door_hw - 0.06, ry - 0.015, ry + 0.015, -0.26, -0.235, "metal_dark", ao=0.72)

    # Padded dark rubber dock seal cushion collar framing loading mouth (Y in [1.12, 3.22])
    b.add_box(-door_hw - 0.18, -door_hw + 0.04, 1.12, 3.26, 0.0, 0.24, "rubber_black", ao=0.78)
    b.add_box(door_hw - 0.04, door_hw + 0.18, 1.12, 3.26, 0.0, 0.24, "rubber_black", ao=0.78)
    b.add_box(-door_hw - 0.18, door_hw + 0.18, 3.10, 3.32, 0.0, 0.26, "rubber_black", ao=0.80)
    # Heavy rubber dock bumpers bolted to concrete dock lip
    for bx in (-2.04, -1.30, 1.30, 2.04):
        b.add_box(bx - 0.13, bx + 0.13, 0.56, 1.06, apron_z + 0.04, apron_z + 0.075, "metal_galv", ao=0.88)
        b.add_box(bx - 0.10, bx + 0.10, 0.60, 1.02, apron_z + 0.075, apron_z + 0.195, "rubber_black", ao=0.76)

    # Cantilevered steel I-beam loading canopy (strictly inside BAY_H=4.00 m! Z in [0.0, 2.65])
    canopy_hw = 2.42
    canopy_z = 2.65
    if lod1:
        b.add_box(-canopy_hw, canopy_hw, 3.32, 3.58, 0.0, canopy_z, "metal_galv", ao=0.92)
        b.add_box(-canopy_hw, canopy_hw, 3.28, 3.46, canopy_z - 0.08, canopy_z + 0.04, "metal_dark", ao=0.84)
    else:
        # Real extruded steel I-beam outriggers + bolted wall gusset plates
        for ix in (-2.18, 0.0, 2.18):
            b.add_box(ix - 0.16, ix + 0.16, 3.24, 3.64, 0.0, 0.032, "metal_galv", ao=0.90)
            b.add_ibeam_z(ix, 3.24, 3.44, 0.032, canopy_z - 0.06, flange_hw=0.095, flange_t=0.026, web_hw=0.018, mat="metal_dark", ao=0.88)
            # Diagonal steel tension tie-rod anchored solidly on the BAY_H=4.00 m wall face
            b.add_box(ix - 0.08, ix + 0.08, 3.79, 3.97, -0.01, 0.042, "metal_galv", ao=0.90)
            b.add_strut((ix, 3.88, 0.03), (ix, 3.44, canopy_z - 0.28), 0.018, 0.018, "metal_dark", ao=0.90)

        # Pitched ribbed galvanized roof canopy deck
        deck_prof = [
            (3.46, 0.0),
            (3.58, 0.0),
            (3.46, canopy_z),
            (3.36, canopy_z),
        ]
        b.add_prism_yz(deck_prof, -canopy_hw, canopy_hw, "metal_galv", ao=0.96)
        # Standing-seam roof deck ribs along Z
        for rx in (-2.10, -1.40, -0.70, 0.0, 0.70, 1.40, 2.10):
            rib_prof = [(3.58, 0.02), (3.615, 0.02), (3.495, canopy_z - 0.03), (3.46, canopy_z - 0.03)]
            b.add_prism_yz(rib_prof, rx - 0.022, rx + 0.022, "metal_dark", ao=0.90)
        # Dark anthracite front fascia box gutter & side drip lips
        b.add_box(-canopy_hw - 0.02, canopy_hw + 0.02, 3.27, 3.49, canopy_z - 0.04, canopy_z + 0.05, "metal_dark", ao=0.90)
        b.add_box(-canopy_hw - 0.02, canopy_hw + 0.02, 3.45, 3.49, canopy_z - 0.05, canopy_z + 0.055, "awning_primary", ao=0.92)
        b.add_box(-canopy_hw - 0.02, -canopy_hw + 0.03, 3.32, 3.56, 0.0, canopy_z - 0.04, "metal_dark", ao=0.88)
        b.add_box(canopy_hw - 0.03, canopy_hw + 0.02, 3.32, 3.56, 0.0, canopy_z - 0.04, "metal_dark", ao=0.88)
        # Recessed soffit linear LED bay light fixture
        b.add_box(-0.90, 0.90, 3.36, 3.43, 1.15, 1.38, "metal_dark", ao=0.78)
        b.add_box(-0.84, 0.84, 3.345, 3.365, 1.19, 1.34, "frame_light", ao=0.98)

    # Paired yellow-black safety bollards protecting apron corners
    for bx in (-2.26, 2.26):
        if lod1:
            b.add_box(bx - 0.09, bx + 0.09, 1.12, 2.10, apron_z - 0.30, apron_z - 0.12, "hazard_yellow", ao=0.92)
        else:
            b.add_hazard_bollard(bx, apron_z - 0.22, 1.12, height=1.00, r=0.088)

    return b.finish()


# ---------------------------------------------------------------------------
# 2. Rooftop HVAC Chiller + Ducting + Skylight Monitor
# ---------------------------------------------------------------------------
def build_roof_hvac(mats: dict[str, bpy.types.Material], lod1: bool = False) -> bpy.types.Object:
    name = "ronquoz_industrial_roof_hvac_lod1" if lod1 else "ronquoz_industrial_roof_hvac"
    b = ExpansionKitBuilder(name, mats)

    # Base watertight equipment roof pad (Y in [0.0, 0.18])
    b.add_box(-2.45, 2.45, 0.0, 0.18, -1.75, 1.75, "plinth_stone", ao=0.86)
    b.add_box(-2.48, 2.48, 0.18, 0.23, -1.78, 1.78, "metal_galv", ao=0.94)

    # ---- LEFT HALF: Industrial HVAC Chiller Unit (X in [-2.20, +0.10], Z in [-0.95, +0.95]) ----
    cx0, cx1 = -2.18, 0.02
    cz0, cz1 = -0.92, 0.92
    # Vibration isolation steel I-rails under chiller
    for rz in (-0.72, 0.72):
        b.add_box(cx0 + 0.06, cx1 - 0.06, 0.23, 0.36, rz - 0.08, rz + 0.08, "metal_dark", ao=0.82)

    # Main galvanized chiller cabinet housing
    b.add_box(cx0, cx1, 0.36, 1.62, cz0, cz1, "metal_galv", ao=0.94)
    # Dark anodized top cap rim & corner frame posts
    b.add_box(cx0 - 0.02, cx1 + 0.02, 1.56, 1.68, cz0 - 0.02, cz1 + 0.02, "metal_dark", ao=0.90)

    if lod1:
        b.add_box(-1.82, -1.26, 1.68, 1.92, -0.32, 0.32, "metal_dark", ao=0.88)
        b.add_box(-0.92, -0.36, 1.68, 1.92, -0.32, 0.32, "metal_dark", ao=0.88)
    else:
        # Condenser louver intake grilles on front (+Z) & rear (-Z) faces (non-coplanar proud slats!)
        for side_z, out_sign in ((cz1, 1.0), (cz0 - 0.02, -1.0)):
            slat_z0 = cz1 + 0.021 if out_sign > 0 else cz0 - 0.055
            slat_z1 = cz1 + 0.055 if out_sign > 0 else cz0 - 0.021
            for bay_x0, bay_x1 in ((-2.04, -1.16), (-1.00, -0.22)):
                b.add_box(bay_x0, bay_x1, 0.56, 1.42, side_z, side_z + 0.02, "metal_dark", ao=0.60)
                for k in range(6):
                    ly = 0.64 + k * 0.13
                    b.add_box(bay_x0 + 0.02, bay_x1 - 0.02, ly, ly + 0.042, slat_z0, slat_z1, "wall_primary", ao=0.84)
        # Side electrical control cabinet & hazard decal strip on -X face
        b.add_box(cx0 - 0.06, cx0, 0.54, 1.38, -0.36, 0.36, "metal_dark", ao=0.86)
        b.add_box(cx0 - 0.075, cx0 - 0.06, 1.18, 1.28, -0.28, 0.28, "hazard_yellow", ao=0.95)
        # Twin top-mounted condenser fan shrouds + motor hubs + safety cross bars
        for fx in (-1.56, -0.60):
            b.add_cylinder_y(fx, 0.0, 1.68, 1.90, 0.42, 14, "metal_dark", ao=0.90)
            b.add_cylinder_y(fx, 0.0, 1.90, 1.95, 0.45, 14, "metal_galv", ao=0.96)
            b.add_cylinder_y(fx, 0.0, 1.90, 1.97, 0.12, 10, "metal_dark", ao=0.85)
            b.add_box(fx - 0.40, fx + 0.40, 1.94, 1.965, -0.022, 0.022, "metal_galv", ao=0.92)
            b.add_box(fx - 0.022, fx + 0.022, 1.94, 1.965, -0.40, 0.40, "metal_galv", ao=0.92)

    # ---- Galvanized Rectangular Supply/Return Ducting ----
    # Main horizontal supply duct exiting +X end of chiller -> riser elbow -> roof boot
    b.add_box(cx1, 0.72, 0.96, 1.44, -0.32, 0.32, "metal_galv", ao=0.95)
    b.add_box(0.46, 0.88, 0.23, 1.46, -0.34, 0.34, "metal_galv", ao=0.94)
    if not lod1:
        # Bolted duct flange collars
        for fx in (0.14, 0.44):
            b.add_box(fx - 0.025, fx + 0.025, 0.92, 1.48, -0.36, 0.36, "metal_dark", ao=0.86)
        b.add_box(0.43, 0.91, 0.62, 0.67, -0.37, 0.37, "metal_dark", ao=0.86)
        b.add_box(0.43, 0.91, 1.06, 1.11, -0.37, 0.37, "metal_dark", ao=0.86)
        # Secondary circular exhaust duct curving down behind chiller
        b.add_box(-0.78, -0.46, 0.92, 1.24, cz0 - 0.48, cz0, "metal_galv", ao=0.92)
        b.add_cylinder_y(-0.62, cz0 - 0.32, 0.23, 1.26, 0.17, 10, "metal_galv", ao=0.94)
        b.add_cylinder_y(-0.62, cz0 - 0.32, 0.23, 0.34, 0.24, 10, "metal_dark", ao=0.86)
        # Pipe support gantry post under horizontal duct
        b.add_box(0.28, 0.34, 0.23, 0.96, -0.28, -0.22, "metal_dark", ao=0.82)
        b.add_box(0.28, 0.34, 0.23, 0.96, 0.22, 0.28, "metal_dark", ao=0.82)

    # ---- RIGHT HALF: Pitched Glazed Skylight Monitor Roof Module (X in [1.02, 2.34], Z in [-1.35, +1.35]) ----
    sx0, sx1 = 1.02, 2.34
    sz0, sz1 = -1.36, 1.36
    # Raised watertight curb box (dark steel frame + closed interior floor)
    b.add_box(sx0, sx1, 0.23, 0.56, sz0, sz1, "metal_dark", ao=0.84)
    b.add_box(sx0 + 0.04, sx1 - 0.04, 0.56, 0.62, sz0 + 0.04, sz1 - 0.04, "metal_galv", ao=0.92)
    # Watertight pitched roof monitor gable core (dark interior cavity underneath glass!)
    peak_y = 1.18
    mid_x = 0.5 * (sx0 + sx1)
    core_pts = [
        Vector((sx0 + 0.06, 0.62, sz0 + 0.06)),
        Vector((sx1 - 0.06, 0.62, sz0 + 0.06)),
        Vector((mid_x,      peak_y - 0.04, sz0 + 0.06)),
        Vector((sx0 + 0.06, 0.62, sz1 - 0.06)),
        Vector((sx1 - 0.06, 0.62, sz1 - 0.06)),
        Vector((mid_x,      peak_y - 0.04, sz1 - 0.06)),
    ]
    core_faces = [(0, 2, 1), (3, 4, 5), (0, 1, 4, 3), (0, 3, 5, 2), (1, 2, 5, 4)]
    b.add_solid(core_pts, core_faces, ["metal_dark", "metal_dark", "metal_dark", "window_glass", "window_glass"], 0.88)

    if not lod1:
        # Crisp extruded steel glazing mullions spanning both pitched skylight slopes
        for mz in (-1.30, -0.65, 0.0, 0.65, 1.30):
            b.add_strut((sx0 + 0.04, 0.63, mz), (mid_x, peak_y - 0.01, mz), 0.026, 0.026, "metal_dark", ao=0.92)
            b.add_strut((sx1 - 0.04, 0.63, mz), (mid_x, peak_y - 0.01, mz), 0.026, 0.026, "metal_dark", ao=0.92)
        # Galvanized ridge flashing cap & end gable trim plates
        b.add_box(mid_x - 0.065, mid_x + 0.065, peak_y - 0.04, peak_y + 0.04, sz0 + 0.02, sz1 - 0.02, "metal_galv", ao=0.98)

    return b.finish()


# ---------------------------------------------------------------------------
# 3. Glazed Steel-Mullioned Industrial Clerestory Ribbon-Window Bay
# ---------------------------------------------------------------------------
def build_clerestory_bay(mats: dict[str, bpy.types.Material], lod1: bool = False) -> bpy.types.Object:
    name = "ronquoz_industrial_clerestory_bay_lod1" if lod1 else "ronquoz_industrial_clerestory_bay"
    b = ExpansionKitBuilder(name, mats)

    wx0, wx1 = -2.32, 2.32
    wy0, wy1 = 2.16, 3.60
    recess_z = -0.24

    # Single watertight backing core (Y in [0, 4.0], Z in [-0.45, 0.0]) with deep window recess
    b.add_box(-HALF_W, HALF_W, 0.0, wy0, WALL_BACK_Z, 0.0,
              "wall_primary", face_mats={"-z": "interior_plaster"}, ao=0.95)
    b.add_box(-HALF_W, HALF_W, wy1, BAY_H, WALL_BACK_Z, 0.0,
              "wall_primary", face_mats={"-z": "interior_plaster"}, ao=0.95)
    b.add_box(-HALF_W, wx0, wy0, wy1, WALL_BACK_Z, 0.0,
              "wall_primary", face_mats={"-z": "interior_plaster"}, ao=0.94)
    b.add_box(wx1, HALF_W, wy0, wy1, WALL_BACK_Z, 0.0,
              "wall_primary", face_mats={"-z": "interior_plaster"}, ao=0.94)
    # Closed backing wall behind glass (owns interior_plaster rear & dark cavity inside!)
    b.add_box(wx0, wx1, wy0, wy1, WALL_BACK_Z, recess_z,
              "metal_dark", face_mats={"-z": "interior_plaster"}, ao=0.58)

    # Bottom starter drip flashing & sloped window sill + anodized lintel hood
    b.add_box(-HALF_W, HALF_W, 0.0, 0.08, -0.008, 0.055, "metal_galv", ao=0.94)
    b.add_box(-HALF_W, HALF_W, wy0 - 0.09, wy0, -0.008, 0.095, "metal_galv", ao=0.96)
    b.add_box(-HALF_W, HALF_W, wy1, wy1 + 0.08, -0.008, 0.082, "metal_dark", ao=0.92)

    if lod1:
        b.add_glass_pane(wx0 + 0.04, wx1 - 0.04, wy0 + 0.04, wy1 - 0.04, recess_z + 0.04, recess_z + 0.075, ao=0.88)
        b.add_box(-HALF_W, HALF_W, 1.02, 1.12, 0.0, 0.06, "metal_dark", ao=0.88)
    else:
        # Insulated metal cladding ribs below & above clerestory ribbon
        for xc in RIB_CENTERS:
            b.add_trapezoid_rib(xc, 0.08, wy0 - 0.09, mat="wall_primary")
            b.add_trapezoid_rib(xc, wy1 + 0.08, BAY_H, mat="wall_primary")
        # Mid-height structural steel girt I-channel across cladding
        b.add_box(-HALF_W, HALF_W, 1.02, 1.10, -0.008, 0.068, "metal_dark", ao=0.88)
        b.add_box(-HALF_W, HALF_W, 1.10, 1.14, -0.008, 0.078, "metal_galv", ao=0.94)
        # Subtle insulated sandwich-panel horizontal shadow joint at Y = 0.54 & 1.62 (split around louver box!)
        lx0, lx1, ly0, ly1 = -1.78, -0.68, 1.30, 1.84
        b.add_box(-HALF_W, HALF_W, 0.528, 0.552, 0.036, 0.044, "metal_dark", ao=0.82)
        b.add_box(-HALF_W, lx0 - 0.01, 1.608, 1.632, 0.036, 0.044, "metal_dark", ao=0.82)
        b.add_box(lx1 + 0.01, HALF_W, 1.608, 1.632, 0.036, 0.044, "metal_dark", ao=0.82)

        # Recessed steel-mullioned clerestory perimeter frame
        ft = 0.055
        b.add_box(wx0, wx1, wy0, wy0 + ft, recess_z, -0.01, "metal_dark", ao=0.72)
        b.add_box(wx0, wx1, wy1 - ft, wy1, recess_z, -0.01, "metal_dark", ao=0.70)
        b.add_box(wx0, wx0 + ft, wy0 + ft, wy1 - ft, recess_z, -0.01, "metal_dark", ao=0.72)
        b.add_box(wx1 - ft, wx1, wy0 + ft, wy1 - ft, recess_z, -0.01, "metal_dark", ao=0.72)

        # Horizontal transom bar separating lower daylight band from upper hopper row
        trans_y = 3.06
        ix0, ix1 = wx0 + ft, wx1 - ft
        b.add_box(ix0, ix1, trans_y - 0.026, trans_y + 0.026, recess_z + 0.04, -0.02, "metal_dark", ao=0.84)

        # 8-pane steel-mullioned ribbon glazing (each pane closed solid with UV [0,1]x[0,1])
        n_panes = 8
        mw = 0.052
        pw = (ix1 - ix0 - mw * (n_panes - 1)) / n_panes
        for i in range(n_panes):
            px0 = ix0 + i * (pw + mw)
            px1 = px0 + pw
            b.add_glass_pane(px0, px1, wy0 + ft, trans_y - 0.026, recess_z + 0.025, recess_z + 0.060, ao=0.90)
            b.add_glass_pane(px0, px1, trans_y + 0.026, wy1 - ft, recess_z + 0.025, recess_z + 0.060, ao=0.92)
            if i < n_panes - 1:
                b.add_box(px1, px1 + mw, wy0 + ft, wy1 - ft, recess_z + 0.02, -0.018, "metal_dark", ao=0.86)

        # Lower accent ventilation louver box flush under left side of ribbon
        b.add_box(lx0, lx1, ly0, ly1, 0.0, 0.065, "metal_dark", ao=0.66)
        b.add_box(lx0 - 0.02, lx1 + 0.02, ly1, ly1 + 0.035, 0.0, 0.095, "metal_galv", ao=0.94)
        for k in range(5):
            by = ly0 + 0.07 + k * 0.088
            b.add_box(lx0 + 0.03, lx1 - 0.03, by, by + 0.032, 0.065, 0.092, "metal_galv", ao=0.88)

    return b.finish()


# ---------------------------------------------------------------------------
# 4. Modern Swiss Commercial / Warehouse Corner Office Entry
# ---------------------------------------------------------------------------
def build_office_entry(mats: dict[str, bpy.types.Material], lod1: bool = False) -> bpy.types.Object:
    name = "ronquoz_industrial_office_entry_lod1" if lod1 else "ronquoz_industrial_office_entry"
    b = ExpansionKitBuilder(name, mats)

    ox0, ox1 = -1.56, 1.56
    oy0, oy1 = 0.06, 2.90
    recess_z = -0.32

    # Sub-sill dark concrete skirt + entry landing step (Y in [-1.20, 0.0])
    b.add_box(-HALF_W, HALF_W, GROUND_SKIRT_Y, 0.0, WALL_BACK_Z, 0.04,
              "plinth_stone", face_mats={"-z": "interior_plaster", "+y": "concrete_slab"}, ao=0.84)
    b.add_box(-1.82, 1.82, -0.06, 0.06, 0.0, 0.92, "stone_trim", ao=0.90)

    # Smooth architectural precast concrete flanking piers & upper fascia header
    b.add_box(-HALF_W, ox0, 0.0, BAY_H, WALL_BACK_Z, 0.0,
              "concrete_slab", face_mats={"-z": "interior_plaster"}, ao=0.94)
    b.add_box(ox1, HALF_W, 0.0, BAY_H, WALL_BACK_Z, 0.0,
              "concrete_slab", face_mats={"-z": "interior_plaster"}, ao=0.94)
    b.add_box(ox0, ox1, oy1, BAY_H, WALL_BACK_Z, 0.0,
              "concrete_slab", face_mats={"-z": "interior_plaster"}, ao=0.94)
    # Closed backing wall behind recessed curtain-wall vestibule
    b.add_box(ox0, ox1, 0.0, oy1, WALL_BACK_Z, recess_z,
              "interior_plaster", face_mats={"-z": "interior_plaster"}, ao=0.58)

    # Recessed anodized steel vestibule frame & glazed double entry doors
    ft = 0.058
    trans_y = 2.26
    if lod1:
        b.add_glass_pane(ox0 + 0.05, ox1 - 0.05, oy0 + 0.05, oy1 - 0.05, recess_z + 0.04, recess_z + 0.08, ao=0.88)
        b.add_box(-2.22, 2.22, 2.94, 3.16, 0.0, 1.65, "metal_dark", ao=0.88)
        b.add_box(-2.36, -1.66, 0.72, 3.82, 0.02, 0.14, "metal_galv", ao=0.92)
        b.add_box(1.66, 2.36, 0.72, 3.82, 0.02, 0.14, "metal_galv", ao=0.92)
    else:
        # Outer curtain-wall reveal trim
        b.add_box(ox0, ox1, oy0, oy0 + ft, recess_z, -0.02, "metal_dark", ao=0.72)
        b.add_box(ox0, ox1, oy1 - ft, oy1, recess_z, -0.02, "metal_dark", ao=0.70)
        b.add_box(ox0, ox0 + ft, oy0 + ft, oy1 - ft, recess_z, -0.02, "metal_dark", ao=0.72)
        b.add_box(ox1 - ft, ox1, oy0 + ft, oy1 - ft, recess_z, -0.02, "metal_dark", ao=0.72)
        # Main transom bar + flanking door mullions
        b.add_box(ox0 + ft, ox1 - ft, trans_y - 0.032, trans_y + 0.032, recess_z + 0.02, -0.03, "metal_dark", ao=0.82)
        for mx in (-0.84, 0.0, 0.84):
            hw_m = 0.026 if mx == 0.0 else 0.034
            b.add_box(mx - hw_m, mx + hw_m, oy0 + ft, oy1 - ft, recess_z + 0.02, -0.03, "metal_dark", ao=0.84)

        # Double door bottom anodized kickplates
        b.add_box(-0.806, -0.026, oy0 + ft, 0.34, recess_z + 0.03, -0.05, "metal_galv", ao=0.86)
        b.add_box(0.026, 0.806, oy0 + ft, 0.34, recess_z + 0.03, -0.05, "metal_galv", ao=0.86)
        # Brushed vertical stainless pull-bar handles on double doors
        for hx in (-0.11, 0.11):
            b.add_box(hx - 0.014, hx + 0.014, 0.82, 1.56, -0.005, 0.025, "metal_galv", ao=0.94)
            b.add_box(hx - 0.012, hx + 0.012, 0.86, 0.89, -0.05, -0.005, "metal_galv", ao=0.86)
            b.add_box(hx - 0.012, hx + 0.012, 1.49, 1.52, -0.05, -0.005, "metal_galv", ao=0.86)

        # Individual reflective glass panes (doors, sidelights, transoms) — UV [0,1]x[0,1]
        z_gb, z_gf = recess_z + 0.035, recess_z + 0.072
        # Lower sidelights
        b.add_glass_pane(ox0 + ft, -0.874, oy0 + ft, trans_y - 0.032, z_gb, z_gf)
        b.add_glass_pane(0.874, ox1 - ft, oy0 + ft, trans_y - 0.032, z_gb, z_gf)
        # Double door glazing
        b.add_glass_pane(-0.806, -0.026, 0.34, trans_y - 0.032, z_gb, z_gf)
        b.add_glass_pane(0.026, 0.806, 0.34, trans_y - 0.032, z_gb, z_gf)
        # Transom glazing row (4 panes)
        b.add_glass_pane(ox0 + ft, -0.874, trans_y + 0.032, oy1 - ft, z_gb, z_gf)
        b.add_glass_pane(-0.806, -0.026, trans_y + 0.032, oy1 - ft, z_gb, z_gf)
        b.add_glass_pane(0.026, 0.806, trans_y + 0.032, oy1 - ft, z_gb, z_gf)
        b.add_glass_pane(0.874, ox1 - ft, trans_y + 0.032, oy1 - ft, z_gb, z_gf)

        # Cantilevered anodized steel entry canopy (Z in [0.0, 1.65], Y in [2.94, 3.16])
        can_hw = 2.24
        can_z = 1.65
        b.add_box(-can_hw, can_hw, 2.94, 3.14, 0.0, can_z, "metal_dark", ao=0.90)
        b.add_box(-can_hw + 0.08, can_hw - 0.08, 2.922, 2.94, 0.08, can_z - 0.08, "frame_light", ao=0.94)
        # Galvanized perimeter drip fascia & rear wall flashing
        b.add_box(-can_hw - 0.02, can_hw + 0.02, 3.11, 3.18, can_z - 0.03, can_z + 0.03, "metal_galv", ao=0.96)
        b.add_box(-can_hw - 0.02, can_hw + 0.02, 3.14, 3.22, 0.0, 0.06, "metal_galv", ao=0.94)
        # Subtle SBB-teal Swiss architectural accent band along canopy front edge
        b.add_box(-can_hw + 0.02, can_hw - 0.02, 2.98, 3.07, can_z, can_z + 0.022, "awning_primary", ao=0.94)
        # Twin recessed downlights on canopy soffit
        for lx in (-0.95, 0.95):
            b.add_box(lx - 0.24, lx + 0.24, 2.912, 2.922, 0.72, 0.92, "frame_light", ao=0.98)
        # Twin stainless diagonal tension rods clear of side louver screens (anchored beside top brise-soleil)
        for rx in (-1.68, 1.68):
            b.add_box(rx - 0.05, rx + 0.05, 3.68, 3.82, 0.0, 0.035, "metal_galv", ao=0.92)
            b.add_strut((rx, 3.75, 0.025), (rx, 3.14, can_z - 0.24), 0.015, 0.015, "metal_galv", ao=0.94)

        # Horizontal aluminum louver accent screens flanking entry (clean gap for intercom plaque!)
        for sx0, sx1 in ((-2.42, -1.86), (1.86, 2.42)):
            b.add_box(sx0, sx0 + 0.04, 0.68, 3.82, 0.0, 0.14, "metal_dark", ao=0.88)
            b.add_box(sx1 - 0.04, sx1, 0.68, 3.82, 0.0, 0.14, "metal_dark", ao=0.88)
            for k in range(14):
                ly = 0.78 + k * 0.215
                b.add_box(sx0 + 0.04, sx1 - 0.04, ly, ly + 0.042, 0.04, 0.15, "metal_galv", ao=0.94)
        # Upper horizontal louver fascia accent bridging above canopy (Y in [3.26, 3.82])
        b.add_box(-1.58, 1.58, 3.26, 3.82, 0.0, 0.055, "metal_dark", ao=0.72)
        for k in range(4):
            ly = 3.31 + k * 0.13
            b.add_box(-1.56, 1.56, ly, ly + 0.038, 0.055, 0.135, "metal_galv", ao=0.94)

        # Wall-mounted Swiss brushed aluminum intercom / street-number plaque (unobstructed on left cheek!)
        b.add_box(-1.80, -1.62, 1.24, 1.58, 0.0, 0.038, "metal_dark", ao=0.84)
        b.add_box(-1.775, -1.645, 1.32, 1.54, 0.038, 0.046, "metal_galv", ao=0.94)

    return b.finish()


BUILDERS = [
    ("ronquoz_industrial_loading_canopy", build_loading_canopy),
    ("ronquoz_industrial_roof_hvac", build_roof_hvac),
    ("ronquoz_industrial_clerestory_bay", build_clerestory_bay),
    ("ronquoz_industrial_office_entry", build_office_entry),
]


def clear_scene() -> None:
    bpy.ops.wm.read_factory_settings(use_empty=True)


def export_glb(obj: bpy.types.Object, filepath: Path) -> dict:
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
        export_normals=True,
        export_texcoords=True,
        export_materials="EXPORT",
        export_attributes=True,
        export_all_vertex_colors=True,
        export_active_vertex_color_when_no_material=True,
    )
    mesh = obj.data
    mesh.calc_loop_triangles()
    xs = [v.co.x for v in mesh.vertices]
    ys = [v.co.z for v in mesh.vertices]
    zs = [-v.co.y for v in mesh.vertices]
    return {
        "name": obj.name,
        "glb": filepath.name,
        "bytes": filepath.stat().st_size,
        "triangles": len(mesh.loop_triangles),
        "materials": [m.name for m in mesh.materials if m],
        "extent_xyz_m": [round(max(xs) - min(xs), 3), round(max(ys) - min(ys), 3), round(max(zs) - min(zs), 3)],
    }


def setup_render(scene: bpy.types.Scene, w: int = 1280, h: int = 800) -> bpy.types.Object:
    scene.render.engine = "BLENDER_EEVEE"
    scene.render.resolution_x = w
    scene.render.resolution_y = h
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"

    world = bpy.data.worlds.new("ExpansionSky")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg:
        bg.inputs["Color"].default_value = (0.50, 0.62, 0.78, 1.0)
        bg.inputs["Strength"].default_value = 0.85

    sun = bpy.data.lights.new("SunKey", type="SUN")
    sun.energy = 3.9
    sun.color = (1.0, 0.95, 0.86)
    sun.angle = math.radians(1.4)
    so = bpy.data.objects.new("SunKey", sun)
    scene.collection.objects.link(so)
    so.rotation_euler = (math.radians(52.0), math.radians(6.0), math.radians(-42.0))

    fill = bpy.data.lights.new("SkyFill", type="SUN")
    fill.energy = 1.25
    fill.color = (0.76, 0.85, 1.0)
    fo = bpy.data.objects.new("SkyFill", fill)
    scene.collection.objects.link(fo)
    fo.rotation_euler = (math.radians(64.0), 0.0, math.radians(140.0))

    cd = bpy.data.cameras.new("Cam")
    co = bpy.data.objects.new("Cam", cd)
    scene.collection.objects.link(co)
    scene.camera = co
    return co


def render_previews(out_dir: Path, preview_dir: Path) -> None:
    preview_dir.mkdir(parents=True, exist_ok=True)
    clear_scene()
    cam = setup_render(bpy.context.scene, 1280, 720)

    def aim(pos_g: tuple[float, float, float], tgt_g: tuple[float, float, float], lens: float, out_name: str) -> None:
        p = g2b(*pos_g)
        t = g2b(*tgt_g)
        cam.location = p
        cam.rotation_euler = (t - p).normalized().to_track_quat("-Z", "Y").to_euler()
        cam.data.lens = lens
        cam.data.clip_start = 0.05
        cam.data.clip_end = 200.0
        bpy.context.scene.render.filepath = str(preview_dir / out_name)
        bpy.ops.render.render(write_still=True)

    # Render each of the 4 expansion GLBs directly from the exported binaries
    views = {
        "ronquoz_industrial_loading_canopy": ((5.4, 3.6, 7.6), (0.0, 2.3, 0.8), 36.0, 0.0),
        "ronquoz_industrial_roof_hvac":      ((5.2, 3.8, 5.8), (0.0, 0.9, 0.0), 38.0, 0.0),
        "ronquoz_industrial_clerestory_bay": ((4.8, 2.8, 6.8), (0.0, 2.2, 0.0), 38.0, 0.0),
        "ronquoz_industrial_office_entry":   ((5.0, 2.8, 7.4), (0.0, 2.0, 0.2), 36.0, 0.0),
    }
    for stem, (pos, tgt, lens, gy) in views.items():
        clear_scene()
        cam = setup_render(bpy.context.scene, 960, 540)
        bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{stem}.glb"))
        bpy.ops.mesh.primitive_plane_add(size=24.0, location=g2b(0.0, gy, 0.0))
        g = bpy.context.active_object
        gm = bpy.data.materials.new("ground")
        gm.use_nodes = True
        gm.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.16, 0.16, 0.16, 1.0)
        gm.node_tree.nodes["Principled BSDF"].inputs["Roughness"].default_value = 0.92
        g.data.materials.append(gm)
        aim(pos, tgt, lens, f"{stem}.png")


def main() -> int:
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    parser = argparse.ArgumentParser(description="Build Sion Ronquoz Industrial expansion detail kit.")
    parser.add_argument("--out-dir", default="assets/kits/sion/ronquoz_expansion")
    parser.add_argument("--preview-dir", default="")
    args = parser.parse_args(argv)

    out_dir = Path(args.out_dir).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)
    results = []
    for stem, builder in BUILDERS:
        for is_lod1 in (False, True):
            clear_scene()
            mats = ensure_materials()
            obj = builder(mats, lod1=is_lod1)
            suffix = "_lod1" if is_lod1 else ""
            info = export_glb(obj, out_dir / f"{stem}{suffix}.glb")
            results.append(info)
            print(f"[BUILD] {info['glb']:46s} tris={info['triangles']:4d} size={info['bytes']:6d} B extent={info['extent_xyz_m']}", flush=True)

    if args.preview_dir:
        render_previews(out_dir, Path(args.preview_dir).resolve())

    manifest = out_dir / "manifest.json"
    manifest.write_text(json.dumps({"kit": "ronquoz_expansion", "assets": results}, indent=2), encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
