"""Deterministic Blender 5.3.1 generator for Sion Brokkr Kit 5: `modern_commercial`.

Photo-matched to real Sion modern commercial architecture:
  - Av. de France C&A corner (avenue_de_france_intersection.jpg):
      anodized aluminum curtain wall, horizontal sun-louver blades, deep glazing.
  - Av. du Midi Manor junction (avenue_du_midi_manor_junction.jpg):
      square-tiled warm-white precast concrete cladding, cantilevered sloped
      glass-and-steel entrance canopy, chamfered open corner loggia, rooftop
      perimeter safety guardrail & setback mechanical penthouse.
  - Rue du Parc tower (rue_du_parc_apartment_tower.jpg):
      curved cantilevered concrete balcony fronts with crisp metal top railings.

Coordinate contract (glTF 2.0 Y-up exported via export_yup=True):
  +X  right along wall  (2.50 m bay: X in [-1.25, +1.25])
  +Y  up                (3.10 m story: Y in [0.0, 3.10]; ground skirt down to -1.20)
  +Z  outward street    (outer wall plane Z = 0.0; closed back wall Z = -0.45)

Blender authoring space maps identically via R_x(-90 deg):
  X_bl = X_gltf,  Y_bl = -Z_gltf (-Y_bl outward, +Y_bl inward),  Z_bl = Y_gltf (up).

Exports 6 LOD0 + 6 LOD1 strictly closed, outward-wound 2-manifold GLBs
(open_edges=0, non_manifold=0, doubleSided=False) with metric right-handed UVs
(1.0 UV = 1.0 m; normalized [0,1]x[0,1] on street-facing window_glass quads)
and crevice AO in COLOR_0.b.

Usage:
  blender --background --factory-startup \
    --python tools/maps/sion/kits/build_modern_commercial_kit.py -- \
    --out-dir assets/kits/sion/modern_commercial \
    [--sheet-path <path/to/kit_modern_commercial_sheet.png>]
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
# Semantic materials (exact names from RustToDust.Core.SionKitCatalog)
# Preview linear colors calibrated from Manor, Av. de France & Rue du Parc.
# ---------------------------------------------------------------------------
SEMANTIC_MATERIALS: dict[str, tuple[tuple[float, float, float, float], float, float]] = {
    # name: ((r, g, b, a) linear, metallic, roughness)
    "wall_primary":     ((0.690, 0.662, 0.618, 1.0), 0.01, 0.80),  # Warm-white Swiss precast concrete tiles (Manor)
    "shutter_primary":  ((0.125, 0.145, 0.168, 1.0), 0.72, 0.36),  # Anodized dark-slate sun-louver blades / blinds
    "awning_primary":   ((0.365, 0.195, 0.215, 1.0), 0.04, 0.72),  # Muted dusty-rose architectural trim accent (Manor)
    "stone_trim":       ((0.575, 0.548, 0.502, 1.0), 0.02, 0.82),  # Dressed Valais limestone / pale precast trim
    "plinth_stone":     ((0.135, 0.132, 0.128, 1.0), 0.03, 0.88),  # Dark dressed stone kickplate plinth
    "concrete_slab":    ((0.360, 0.352, 0.338, 1.0), 0.03, 0.86),  # Poured concrete slabs, curved aprons, joint cores
    "window_glass":     ((0.022, 0.042, 0.068, 1.0), 0.16, 0.06),  # Dark Alpine sky-reflecting glazing (opaque solid!)
    "frame_light":      ((0.690, 0.680, 0.652, 1.0), 0.08, 0.54),  # Light soffits, recessed ceilings & light bars
    "metal_dark":       ((0.055, 0.064, 0.076, 1.0), 0.82, 0.33),  # Dark anodized aluminum mullions, canopy steel, rails
    "metal_galv":       ((0.540, 0.568, 0.600, 1.0), 0.85, 0.30),  # Brushed aluminum sills, copings, drip caps, handles
    "interior_plaster": ((0.547, 0.500, 0.428, 1.0), 0.00, 0.90),  # Closed interior back wall (Z_gltf = -0.45)
}

BAY_W = 2.50
BAY_H = 3.10
WALL_THICK = 0.45      # Y_bl in [0.0, +0.45] -> Z_gltf in [-0.45, 0.0]
GROUND_SKIRT_Z = -1.20
PARAPET_H = 0.75
TUCK = 0.0018          # Sub-2mm constructive seam tuck preventing welded non-manifold edges & z-fighting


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
        mat.diffuse_color = rgba
        mat.use_backface_culling = True
        mats[name] = mat
    return mats


class KitBuilder:
    """Accumulates strictly closed, outward-wound 2-manifold solids in Blender space.

    Blender coords: X right, -Y outward street, +Y inward back wall, +Z up.
    Every solid shell has flat normals, right-handed metric UVs (or [0,1]x[0,1]
    on designated window_glass faces), and per-loop crevice AO in COLOR_0.b.
    """

    def __init__(self, name: str, materials: dict[str, bpy.types.Material]) -> None:
        self.name = name
        self.materials = materials
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        self.col_layer = self.bm.loops.layers.float_color.new("Col")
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
        if t.cross(b).dot(n) < 0.0:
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
            du = max(max(us) - min(us), 1e-6)
            dv = max(max(vs) - min(vs), 1e-6)
            u0, v0 = min(us), min(vs)
            uvs = [((u - u0) / du, (v - v0) / dv) for (u, v) in coords]
        else:
            uvs = coords

        # Guarantee positive UV winding (zero mirrored UVs)
        signed = 0.0
        for i in range(1, len(uvs) - 1):
            ax, ay = uvs[i][0] - uvs[0][0], uvs[i][1] - uvs[0][1]
            bx, by = uvs[i + 1][0] - uvs[0][0], uvs[i + 1][1] - uvs[0][1]
            signed += ax * by - ay * bx
        if signed < 0.0:
            cu = sum(u for u, _ in uvs) / len(uvs)
            uvs = [(2.0 * cu - u, v) for (u, v) in uvs]

        col = (1.0, 1.0, max(0.0, min(1.0, ao)), 1.0)
        for loop, uv in zip(face.loops, uvs):
            loop[self.uv_layer].uv = uv
            loop[self.col_layer] = col

    def add_box(
        self,
        x0: float, x1: float,
        y0: float, y1: float,
        z0: float, z1: float,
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
        z0: float, z1: float,
        mat: str,
        *,
        side_mats: Sequence[str] | None = None,
        top_mat: str | None = None,
        bot_mat: str | None = None,
        ao: float = 0.95,
        side_ao: float | None = None,
        unit_uv_sides: Iterable[int] = (),
    ) -> list[bmesh.types.BMFace]:
        pts = list(poly_xy)
        area2 = sum(
            pts[i][0] * pts[(i + 1) % len(pts)][1] - pts[(i + 1) % len(pts)][0] * pts[i][1]
            for i in range(len(pts))
        )
        if area2 < 0.0:
            pts.reverse()
            if side_mats is not None:
                side_mats = list(reversed(side_mats))
        bot = [self.bm.verts.new((x, y, z0)) for (x, y) in pts]
        top = [self.bm.verts.new((x, y, z1)) for (x, y) in pts]
        faces = []
        ft = self.bm.faces.new(top)
        ft.normal_update()
        self._assign_face_data(ft, top_mat or mat, ao=ao)
        faces.append(ft)
        fb = self.bm.faces.new(list(reversed(bot)))
        fb.normal_update()
        self._assign_face_data(fb, bot_mat or mat, ao=ao * 0.84)
        faces.append(fb)
        n = len(pts)
        u_set = set(unit_uv_sides)
        sao = side_ao if side_ao is not None else ao
        for i in range(n):
            j = (i + 1) % n
            fs = self.bm.faces.new((bot[i], bot[j], top[j], top[i]))
            fs.normal_update()
            smat = side_mats[i] if side_mats is not None else mat
            self._assign_face_data(fs, smat, ao=sao, unit_uv=(i in u_set))
            faces.append(fs)
        return faces

    def add_prism_yz(
        self,
        poly_yz: Sequence[tuple[float, float]],
        x0: float, x1: float,
        mat: str,
        *,
        ao: float = 0.95,
        side_ao: float | None = None,
        top_mat: str | None = None,
    ) -> list[bmesh.types.BMFace]:
        pts = list(poly_yz)
        area2 = sum(
            pts[i][0] * pts[(i + 1) % len(pts)][1] - pts[(i + 1) % len(pts)][0] * pts[i][1]
            for i in range(len(pts))
        )
        if area2 < 0.0:
            pts.reverse()
        left = [self.bm.verts.new((x0, y, z)) for (y, z) in pts]
        right = [self.bm.verts.new((x1, y, z)) for (y, z) in pts]
        faces = []
        sao = side_ao if side_ao is not None else ao * 0.90
        fr = self.bm.faces.new(right)
        fr.normal_update()
        self._assign_face_data(fr, mat, ao=sao)
        faces.append(fr)
        fl = self.bm.faces.new(list(reversed(left)))
        fl.normal_update()
        self._assign_face_data(fl, mat, ao=sao)
        faces.append(fl)
        n = len(pts)
        for i in range(n):
            j = (i + 1) % n
            fs = self.bm.faces.new((left[i], left[j], right[j], right[i]))
            fs.normal_update()
            fmat = top_mat if (top_mat is not None and fs.normal.z > 0.5) else mat
            self._assign_face_data(fs, fmat, ao=ao)
            faces.append(fs)
        return faces

    def add_oriented_beam(
        self,
        p0: Vector,
        p1: Vector,
        half_w: float,
        half_h: float,
        mat: str,
        *,
        ao: float = 0.88,
    ) -> None:
        """Closed rectangular prism oriented cleanly from p0 to p1."""
        d = p1 - p0
        if d.length < 1e-5:
            return
        fwd = d.normalized()
        up_ref = Vector((0.0, 0.0, 1.0)) if abs(fwd.z) < 0.92 else Vector((1.0, 0.0, 0.0))
        right = fwd.cross(up_ref).normalized()
        up = right.cross(fwd).normalized()
        offsets = [
            -right * half_w - up * half_h,
             right * half_w - up * half_h,
             right * half_w + up * half_h,
            -right * half_w + up * half_h,
        ]
        v0 = [self.bm.verts.new(p0 + o) for o in offsets]
        v1 = [self.bm.verts.new(p1 + o) for o in offsets]
        quads = [
            (v0[3], v0[2], v0[1], v0[0]),
            (v1[0], v1[1], v1[2], v1[3]),
            (v0[0], v0[1], v1[1], v1[0]),
            (v0[1], v0[2], v1[2], v1[1]),
            (v0[2], v0[3], v1[3], v1[2]),
            (v0[3], v0[0], v1[0], v1[3]),
        ]
        for q in quads:
            f = self.bm.faces.new(q)
            f.normal_update()
            self._assign_face_data(f, mat, ao=ao)

    def add_angled_slat(
        self,
        x0: float, x1: float,
        y_center: float, z_center: float,
        chord: float, thickness: float,
        tilt_deg: float, mat: str,
        *,
        ao: float = 0.80,
    ) -> None:
        """Horizontal louver blade; tilt_deg > 0 pitches outward (-Y) edge downward."""
        ang = math.radians(tilt_deg)
        ca, sa = math.cos(ang), math.sin(ang)
        hc, ht = chord * 0.5, thickness * 0.5
        local = [(-hc, -ht), (-hc, ht), (hc, ht), (hc, -ht)]
        poly_yz = [
            (y_center + ly * ca - lz * sa, z_center + ly * sa + lz * ca)
            for (ly, lz) in local
        ]
        self.add_prism_yz(poly_yz, x0, x1, mat, ao=ao, side_ao=ao * 0.88)

    def add_cylinder_z(
        self,
        cx: float, cy: float,
        z0: float, z1: float,
        radius: float,
        segments: int,
        mat: str,
        *,
        ao: float = 0.88,
    ) -> None:
        pts = [
            (cx + radius * math.cos(2.0 * math.pi * i / segments),
             cy + radius * math.sin(2.0 * math.pi * i / segments))
            for i in range(segments)
        ]
        self.add_prism_xy(pts, z0, z1, mat, ao=ao)

    def add_glass_pane(
        self,
        x0: float, x1: float,
        y_front: float,
        z0: float, z1: float,
        thick: float = 0.024,
        ao: float = 0.72,
    ) -> None:
        """Closed opaque dark-reflective glass solid with unit [0,1]x[0,1] UV on -Y street face."""
        self.add_box(
            x0, x1, y_front, y_front + thick, z0, z1,
            "window_glass",
            face_mats={"+y": "interior_plaster"},
            ao=ao,
            unit_uv_faces=("-y",),
        )

    def add_tiled_panel_grid(
        self,
        x0: float, x1: float,
        z0: float, z1: float,
        y_front: float = 0.0,
        depth: float = 0.022,
        tile_w: float = 0.625,
        tile_h: float = 0.620,
        gap: float = 0.014,
        mat: str = "wall_primary",
        ao: float = 0.96,
    ) -> None:
        """Manor-style square-tiled Swiss precast concrete cladding grid."""
        nx = max(1, round((x1 - x0) / tile_w))
        nz = max(1, round((z1 - z0) / tile_h))
        dx = (x1 - x0) / nx
        dz = (z1 - z0) / nz
        hg = gap * 0.5
        for ix in range(nx):
            tx0 = x0 + ix * dx + hg
            tx1 = x0 + (ix + 1) * dx - hg
            for iz in range(nz):
                tz0 = z0 + iz * dz + hg
                tz1 = z0 + (iz + 1) * dz - hg
                # Slight deterministic subtle AO variation across precast tiles
                tile_ao = ao - 0.025 * (((ix * 7 + iz * 13) % 5) / 4.0)
                self.add_box(tx0, tx1, y_front, y_front + depth, tz0, tz1, mat, ao=tile_ao)

    def finish(self) -> bpy.types.Object:
        bmesh.ops.triangulate(self.bm, faces=self.bm.faces[:], quad_method="BEAUTY")
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces[:])
        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for mat_name in self.mat_order:
            mesh.materials.append(self.materials[mat_name])
        if "Col" in mesh.color_attributes:
            mesh.color_attributes.active_color = mesh.color_attributes["Col"]
            mesh.color_attributes.default_color_name = "Col"
        mesh.polygons.foreach_set("use_smooth", [False] * len(mesh.polygons))
        mesh.update()
        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.scene.collection.objects.link(obj)
        return obj


def _add_interior_back_wall(
    kb: KitBuilder,
    x0: float, x1: float,
    y_front: float,
    z0: float, z1: float,
    ao: float = 0.58,
) -> None:
    """Closed core owning 100% of Y_bl = +0.45 interior_plaster rear face."""
    kb.add_box(
        x0, x1, y_front, WALL_THICK, z0, z1,
        "concrete_slab",
        face_mats={"+y": "interior_plaster"},
        ao=ao,
        face_ao={"+y": 0.94},
    )


# ---------------------------------------------------------------------------
# LOD0 Module Builders (6 watertight modern_commercial pieces)
# ---------------------------------------------------------------------------

def build_ground_arcade_glass(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """1. Ground arcade commercial shopfront + sloped glass-and-steel canopy.

    Matches Manor & Av. de la Gare commercial plinths:
      - Dressed dark Alpine stone kickplate skirt extending down to Z=-1.20 m
      - Square-tiled warm-white precast flanking piers & spandrel
      - Deeply recessed dark-reflective shopfront glazing backed by solid dark core
      - Anodized dark aluminum mullions, double entry door, brushed push bar
      - Cantilevered sloped glass-and-steel entrance canopy with outriggers & tie-rods
    """
    kb = KitBuilder("modern_commercial_ground_arcade_glass", mats)
    hw = BAY_W * 0.5  # 1.25
    op_x0, op_x1 = -1.00, 1.00
    op_z0, op_z1 = 0.24, 2.58

    # 1. Dressed dark stone plinth skirt (Z in [-1.20, 0.22])
    kb.add_box(
        -hw, hw, -0.028, WALL_THICK, GROUND_SKIRT_Z, 0.22,
        "plinth_stone", face_mats={"+y": "interior_plaster"},
        ao=0.86, face_ao={"-z": 0.58, "+y": 0.94},
    )
    # Brushed aluminum drip flashing separating plinth from facade
    kb.add_box(-hw, hw, -0.038, 0.04, 0.22 + TUCK, 0.24, "metal_galv", ao=0.92)

    # 2. Closed solid interior back wall behind storefront (guarantees ZERO holes!)
    _add_interior_back_wall(kb, -hw, hw, 0.295, 0.22 + TUCK, BAY_H, ao=0.56)

    # 3. Flanking recessed reveal piers + Manor square-tiled precast facing
    for sx in (-1.0, 1.0):
        px0, px1 = (-hw, op_x0) if sx < 0 else (op_x1, hw)
        kb.add_box(px0, px1, 0.024, 0.295 - TUCK, op_z0 + TUCK, op_z1 - TUCK, "concrete_slab", ao=0.66)
        # Subtle stacked precast stone blocks along narrow 25cm piers
        for iz in range(4):
            tz0 = op_z0 + iz * ((op_z1 - op_z0) / 4.0) + 0.008
            tz1 = op_z0 + (iz + 1) * ((op_z1 - op_z0) / 4.0) - 0.008
            kb.add_box(px0 + 0.007, px1 - 0.007, 0.0, 0.024 - TUCK, tz0, tz1, "wall_primary", ao=0.95)
        # Chamfered dressed stone jamb trim
        jx0, jx1 = (op_x0 - 0.018, op_x0 + 0.028) if sx < 0 else (op_x1 - 0.028, op_x1 + 0.018)
        kb.add_box(jx0, jx1, 0.012, 0.250, op_z0 + 0.004, op_z1 - 0.004, "stone_trim", ao=0.80)

    # 4. Upper precast spandrel beam (Z in [2.58, 3.10]) with recessed commercial sign-band & tile piers
    kb.add_box(-hw, hw, 0.024, 0.295 - TUCK, op_z1, BAY_H, "concrete_slab", ao=0.68)
    kb.add_tiled_panel_grid(-hw, hw, op_z1, BAY_H, y_front=0.0, depth=0.022, tile_w=0.625, tile_h=0.52, gap=0.014)
    # Subtle commercial horizontal fascia sign-band directly above canopy (Av. de la Gare / Manor style)
    kb.add_box(-1.14, 1.14, -0.022, -0.002, 2.75, 2.97, "metal_dark", ao=0.80)
    kb.add_box(-1.14, 1.14, -0.026, -0.023, 2.742, 2.754, "metal_galv", ao=0.92)
    kb.add_box(-1.14, 1.14, -0.026, -0.023, 2.966, 2.978, "metal_galv", ao=0.92)

    # Recessed entry soffit liner + flush linear LED ceiling fixture
    kb.add_box(op_x0 + 0.030, op_x1 - 0.030, 0.030, 0.293, op_z1 - 0.032, op_z1 - TUCK, "frame_light", ao=0.68)
    kb.add_box(-0.56, 0.56, 0.115, 0.175, op_z1 - 0.044, op_z1 - 0.034, "metal_dark", ao=0.72)
    kb.add_box(-0.52, 0.52, 0.125, 0.165, op_z1 - 0.050, op_z1 - 0.045, "frame_light", ao=0.98)

    # Recessed stone threshold slab + brushed step nosing
    kb.add_box(op_x0 + 0.030, op_x1 - 0.030, 0.035, 0.293, op_z0 + TUCK, 0.278, "stone_trim", ao=0.76)
    kb.add_box(op_x0 + 0.030, op_x1 - 0.030, 0.016, 0.033, op_z0 + 0.004, 0.280, "metal_galv", ao=0.88)

    # 5. Recessed dark-anodized aluminum shopfront mullions & entry door
    fy0, fy1 = 0.232, 0.290
    split_x = -0.10
    trans_z = 2.08
    # Outer perimeter aluminum frame
    kb.add_box(op_x0 + 0.030, op_x1 - 0.030, fy0, fy1, 0.280, 0.340, "metal_dark", ao=0.70)
    kb.add_box(op_x0 + 0.030, op_x1 - 0.030, fy0, fy1, op_z1 - 0.088, op_z1 - 0.034, "metal_dark", ao=0.66)
    kb.add_box(op_x0 + 0.030, op_x0 + 0.086, fy0, fy1, 0.342, op_z1 - 0.090, "metal_dark", ao=0.70)
    kb.add_box(op_x1 - 0.086, op_x1 - 0.030, fy0, fy1, 0.342, op_z1 - 0.090, "metal_dark", ao=0.70)
    # Transom bar & primary vertical mullion
    kb.add_box(op_x0 + 0.088, op_x1 - 0.088, fy0 - 0.008, fy1 - 0.002, trans_z, trans_z + 0.058, "metal_dark", ao=0.74)
    kb.add_box(split_x - 0.030, split_x + 0.030, fy0 - 0.008, fy1 - 0.002, 0.342, op_z1 - 0.090, "metal_dark", ao=0.76)

    # Commercial glazed entry door leaf (right side) + brushed stainless push bar & kickplate
    dx0, dx1 = split_x + 0.034, op_x1 - 0.090
    kb.add_box(dx0, dx0 + 0.052, fy0 + 0.006, fy1 - 0.006, 0.344, trans_z - 0.004, "metal_dark", ao=0.72)
    kb.add_box(dx1 - 0.052, dx1, fy0 + 0.006, fy1 - 0.006, 0.344, trans_z - 0.004, "metal_dark", ao=0.72)
    kb.add_box(dx0 + 0.054, dx1 - 0.054, fy0 + 0.006, fy1 - 0.006, 0.344, 0.48, "metal_dark", ao=0.70)
    kb.add_box(dx0 + 0.054, dx1 - 0.054, fy0 + 0.006, fy1 - 0.006, trans_z - 0.062, trans_z - 0.004, "metal_dark", ao=0.70)
    # Brushed kickplate & horizontal push-bar
    kb.add_box(dx0 + 0.058, dx1 - 0.058, fy0 - 0.002, fy0 + 0.005, 0.350, 0.470, "metal_galv", ao=0.82)
    kb.add_box(dx0 + 0.090, dx1 - 0.090, fy0 - 0.054, fy0 - 0.030, 1.04, 1.074, "metal_galv", ao=0.92)
    kb.add_box(dx0 + 0.100, dx0 + 0.128, fy0 - 0.029, fy0 + 0.004, 1.042, 1.072, "metal_galv", ao=0.84)
    kb.add_box(dx1 - 0.128, dx1 - 0.100, fy0 - 0.029, fy0 + 0.004, 1.042, 1.072, "metal_galv", ao=0.84)

    # Dark anodized solid backer behind glass panes (extra belt-and-suspenders opacity)
    kb.add_box(op_x0 + 0.088, op_x1 - 0.088, 0.289, 0.294, 0.342, op_z1 - 0.090, "metal_dark", ao=0.45)

    # 4 opaque reflective shopfront glass panes (unit [0,1] UV per pane for interior mapping)
    kb.add_glass_pane(op_x0 + 0.090, split_x - 0.032, 0.262, 0.344, trans_z - 0.002)
    kb.add_glass_pane(op_x0 + 0.090, split_x - 0.032, 0.262, trans_z + 0.060, op_z1 - 0.092)
    kb.add_glass_pane(dx0 + 0.056, dx1 - 0.056, 0.264, 0.484, trans_z - 0.064)
    kb.add_glass_pane(split_x + 0.032, op_x1 - 0.090, 0.262, trans_z + 0.060, op_z1 - 0.092)

    # 6. Cantilevered sloped glass-and-dark-steel commercial entrance canopy (Manor style!)
    cy_in, cy_out = -0.004, -1.06
    cz_in, cz_out = 2.66, 2.38
    cx0, cx1 = -1.16, 1.16
    # Dark steel wall ledger channel
    kb.add_box(cx0, cx1, -0.048, -0.002, cz_in - 0.055, cz_in + 0.045, "metal_dark", ao=0.80)
    # 3 sloped steel outrigger rafters + tapered under-brackets
    for rx in (-1.04, 0.0, 1.04):
        rafter_yz = [
            (cy_in, cz_in - 0.055),
            (cy_out, cz_out - 0.032),
            (cy_out, cz_out + 0.012),
            (cy_in, cz_in + 0.020),
        ]
        kb.add_prism_yz(rafter_yz, rx - 0.026, rx + 0.026, "metal_dark", ao=0.86)
        # Diagonal tension tie-rod up to spandrel anchor plate (outer two + center)
        kb.add_box(rx - 0.042, rx + 0.042, -0.024, -0.002, 2.94, 3.03, "metal_dark", ao=0.88)
        kb.add_oriented_beam(
            Vector((rx, -0.016, 2.985)),
            Vector((rx, cy_out + 0.14, cz_out + 0.040)),
            0.011, 0.011, "metal_galv", ao=0.90,
        )
    # 3 transverse steel purlins supporting glazing
    for t in (0.18, 0.54, 0.90):
        py = cy_in + (cy_out - cy_in) * t
        pz = cz_in + (cz_out - cz_in) * t
        kb.add_box(cx0 + 0.015, cx1 - 0.015, py - 0.020, py + 0.020, pz - 0.032, pz - 0.004, "metal_dark", ao=0.82)
    # Sloped laminated canopy glass slab (closed thin prism so zero backface holes from below!)
    glass_yz = [
        (cy_in, cz_in + 0.022),
        (cy_out - 0.015, cz_out + 0.014),
        (cy_out - 0.015, cz_out + 0.036),
        (cy_in, cz_in + 0.044),
    ]
    kb.add_prism_yz(glass_yz, cx0 + 0.012, cx1 - 0.012, "window_glass", ao=0.84)
    # Outer brushed aluminum drip gutter fascia & side glazing end-caps
    gutter_yz = [
        (cy_out - 0.056, cz_out - 0.042),
        (cy_out - 0.056, cz_out + 0.042),
        (cy_out - 0.016, cz_out + 0.042),
        (cy_out - 0.016, cz_out - 0.042),
    ]
    kb.add_prism_yz(gutter_yz, cx0 - 0.012, cx1 + 0.012, "metal_galv", ao=0.92)
    for ex in (cx0 - 0.004, cx1 - 0.020):
        cap_yz = [
            (cy_in, cz_in - 0.008),
            (cy_out - 0.016, cz_out - 0.006),
            (cy_out - 0.016, cz_out + 0.044),
            (cy_in, cz_in + 0.048),
        ]
        kb.add_prism_yz(cap_yz, ex, ex + 0.024, "metal_dark", ao=0.86)

    # Subtle facade downpipe/conduit accent plate on right pier (real street texture)
    kb.add_box(1.06, 1.19, -0.018, -0.002, 1.62, 1.76, "metal_dark", ao=0.84)
    kb.add_box(1.078, 1.172, -0.022, -0.019, 1.638, 1.742, "metal_galv", ao=0.94)

    return kb.finish()


def build_wall_curtain_glass(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """2. Aluminum-mullioned Swiss curtain wall with horizontal sun-louvers & spandrel glass.

    Matches Av. de France C&A facade:
      - Crisp 3-bay vertical anodized aluminum curtain-wall grid with projecting nose fins
      - Lower opaque spandrel glass band backed by dark slab core
      - Full-height dark-reflective Alpine vision glazing (unit [0,1] UVs per pane)
      - Cantilevered upper horizontal sun-louver blades (brise-soleil) on steel outriggers
    """
    kb = KitBuilder("modern_commercial_wall_curtain_glass", mats)
    hw = BAY_W * 0.5  # 1.25
    spandrel_top = 0.84
    louver_bot = 2.24
    louver_top = 2.92

    # 1. Closed structural interior back wall
    _add_interior_back_wall(kb, -hw, hw, 0.22, 0.0, BAY_H, ao=0.56)
    # Dark architectural shadow backing directly behind glazing/spandrel
    kb.add_box(-hw, hw, 0.145, 0.22 - TUCK, 0.0, BAY_H, "metal_dark", ao=0.48)

    # 2. Spandrel dark architectural glass band (Z in [0.02, 0.84]) + slab datum reveal
    kb.add_box(-hw, hw, 0.028, 0.145 - TUCK, 0.0, spandrel_top, "metal_dark", ao=0.54)
    # Slight inset dark spandrel panels in 3 bays matching vertical mullions
    mullion_xs = [-1.218, -0.406, 0.406, 1.218]
    for i in range(3):
        bx0 = mullion_xs[i] + 0.036
        bx1 = mullion_xs[i + 1] - 0.036
        kb.add_box(bx0, bx1, 0.048, 0.082, 0.06, spandrel_top - 0.04, "metal_dark", ao=0.60)
        # Subtle recessed spandrel dark-reflective glass skin
        kb.add_glass_pane(bx0 + 0.008, bx1 - 0.008, 0.024, 0.068, spandrel_top - 0.048, thick=0.022, ao=0.52)
        # Vision glazing pane (full clear span up to louver head)
        kb.add_glass_pane(bx0, bx1, 0.095, spandrel_top + 0.058, louver_bot - 0.030, thick=0.024, ao=0.72)
        # Upper transom glass behind louver blades
        kb.add_glass_pane(bx0, bx1, 0.095, louver_bot + 0.030, louver_top - 0.026, thick=0.024, ao=0.64)
        # Thin upper opaque header fascia strip
        kb.add_box(bx0, bx1, 0.052, 0.142, louver_top + 0.028, BAY_H - 0.022, "wall_primary", ao=0.92)

    # 3. Horizontal pressure-plate transoms + brushed aluminum highlight lips
    for tz, th in ((0.0, 0.058), (spandrel_top, 0.056), (louver_bot - 0.028, 0.056), (louver_top - 0.026, 0.052), (BAY_H - 0.036, 0.036)):
        kb.add_box(-hw, hw, 0.012, 0.140, tz, tz + th, "metal_dark", ao=0.78)
        kb.add_box(-hw, hw, -0.008, 0.010, tz + 0.008, tz + th - 0.008, "metal_galv", ao=0.92)

    # 4. Crisp 4 vertical anodized curtain-wall mullion cap fins
    for mx in mullion_xs:
        kb.add_box(mx - 0.032, mx + 0.032, 0.004, 0.140, 0.0, BAY_H, "metal_dark", ao=0.80)
        # Projecting architectural curtain-wall nose fin
        kb.add_box(mx - 0.020, mx + 0.020, -0.068, 0.002, 0.006, BAY_H - 0.006, "metal_dark", ao=0.86)
        kb.add_box(mx - 0.010, mx + 0.010, -0.076, -0.069, 0.012, BAY_H - 0.012, "metal_galv", ao=0.94)

    # 5. Horizontal sun-louver brise-soleil rack (Av. de France signature!)
    out_y = -0.26
    # 4 slender outrigger arm brackets aligned to vertical mullions
    for mx in mullion_xs:
        arm_yz = [
            (-0.070, louver_bot - 0.010),
            (out_y, louver_bot + 0.012),
            (out_y, louver_top + 0.010),
            (-0.070, louver_top + 0.010),
        ]
        # Top and bottom tie bars (open skeletal rack, NOT a solid cheek slab!)
        kb.add_box(mx - 0.014, mx + 0.014, out_y - 0.012, -0.070, louver_bot - 0.002, louver_bot + 0.024, "metal_dark", ao=0.86)
        kb.add_box(mx - 0.014, mx + 0.014, out_y - 0.012, -0.070, louver_top - 0.018, louver_top + 0.008, "metal_dark", ao=0.86)
        kb.add_box(mx - 0.012, mx + 0.012, out_y - 0.010, out_y + 0.014, louver_bot + 0.026, louver_top - 0.020, "metal_dark", ao=0.86)
        _ = arm_yz

    # 5 crisp angled horizontal airfoil louver blades across full bay
    n_blades = 5
    for i in range(n_blades):
        bz = louver_bot + 0.065 + i * ((louver_top - louver_bot - 0.130) / (n_blades - 1))
        kb.add_angled_slat(-hw + 0.015, hw - 0.015, -0.175, bz, 0.145, 0.018, 26.0, "shutter_primary", ao=0.84)
        # Tiny brushed aluminum front leading-edge lip on each louver blade
        kb.add_box(-hw + 0.020, hw - 0.020, -0.244, -0.232, bz - 0.040, bz - 0.024, "metal_galv", ao=0.92)

    return kb.finish()


def build_wall_precast_grid(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """3. Square-tiled warm-white Swiss precast concrete panel bay (Manor Sion!).

    Features:
      - Authentic 4 x 5 square-tiled precast cladding grid with recessed 14mm shadow seams
      - Deeply recessed twin-pane window with dressed limestone perimeter surround
      - Brushed sloped aluminum drip sill + concealed blind head-box
      - Partially lowered horizontal Venetian blinds (lamellenstoren)
    """
    kb = KitBuilder("modern_commercial_wall_precast_grid", mats)
    hw = BAY_W * 0.5  # 1.25
    wx0, wx1 = -0.84, 0.84
    wz0, wz1 = 0.90, 2.48
    head_z0 = 2.26

    # 1. Closed structural interior back wall
    _add_interior_back_wall(kb, -hw, hw, 0.28, 0.0, BAY_H, ao=0.56)

    # 2. Recessed concrete reveal core surrounding window opening
    kb.add_box(-hw, hw, 0.022, 0.28 - TUCK, 0.0, wz0, "concrete_slab", ao=0.62)
    kb.add_box(-hw, hw, 0.022, 0.28 - TUCK, wz1, BAY_H, "concrete_slab", ao=0.62)
    kb.add_box(-hw, wx0, 0.022, 0.28 - TUCK, wz0 + TUCK, wz1 - TUCK, "concrete_slab", ao=0.64)
    kb.add_box(wx1, hw, 0.022, 0.28 - TUCK, wz0 + TUCK, wz1 - TUCK, "concrete_slab", ao=0.64)

    # 3. Signature Manor 0.625 m x 0.62 m square-tiled precast panel facade
    kb.add_tiled_panel_grid(-hw, hw, 0.0, wz0, y_front=0.0, depth=0.020, tile_w=0.625, tile_h=0.45, gap=0.014)
    kb.add_tiled_panel_grid(-hw, hw, wz1, BAY_H, y_front=0.0, depth=0.020, tile_w=0.625, tile_h=0.62, gap=0.014)
    kb.add_tiled_panel_grid(-hw, wx0, wz0, wz1, y_front=0.0, depth=0.020, tile_w=0.41, tile_h=0.526, gap=0.014)
    kb.add_tiled_panel_grid(wx1, hw, wz0, wz1, y_front=0.0, depth=0.020, tile_w=0.41, tile_h=0.526, gap=0.014)

    # 4. Crisp projecting stone_trim window frame surround (inspired by Manor's proud frames)
    fw = 0.056
    kb.add_box(wx0 - fw, wx0 + 0.014, -0.036, 0.210, wz0 - 0.018, wz1 + 0.036, "stone_trim", ao=0.88)
    kb.add_box(wx1 - 0.014, wx1 + fw, -0.036, 0.210, wz0 - 0.018, wz1 + 0.036, "stone_trim", ao=0.88)
    kb.add_box(wx0 - fw, wx1 + fw, -0.044, 0.210, wz1 + 0.002, wz1 + 0.068, "stone_trim", ao=0.86)

    # Sloped projecting brushed aluminum drip sill
    sill_yz = [
        (-0.072, wz0 - 0.036),
        (-0.072, wz0 - 0.004),
        (0.242, wz0 + 0.026),
        (0.242, wz0 - 0.018),
        (-0.050, wz0 - 0.018),
        (-0.050, wz0 - 0.036),
    ]
    kb.add_prism_yz(sill_yz, wx0 - fw - 0.012, wx1 + fw + 0.012, "metal_galv", ao=0.92, side_ao=0.82)

    # 5. Recessed blind head-box & side guide channels
    kb.add_box(wx0 + 0.016, wx1 - 0.016, 0.062, 0.190, head_z0, wz1 - 0.002, "metal_dark", ao=0.60)
    kb.add_box(wx0 + 0.016, wx1 - 0.016, 0.038, 0.060, head_z0 - 0.024, head_z0 + 0.002, "metal_galv", ao=0.86)
    kb.add_box(wx0 + 0.018, wx0 + 0.040, 0.066, 0.112, wz0 + 0.028, head_z0 - 0.026, "metal_dark", ao=0.72)
    kb.add_box(wx1 - 0.040, wx1 - 0.018, 0.066, 0.112, wz0 + 0.028, head_z0 - 0.026, "metal_dark", ao=0.72)

    # 6. Dark anodized asymmetrical twin casement frame + operable sash
    fy0, fy1 = 0.205, 0.262
    split_x = 0.08
    kb.add_box(wx0 + 0.016, wx1 - 0.016, fy0, fy1, wz0 + 0.028, wz0 + 0.076, "metal_dark", ao=0.72)
    kb.add_box(wx0 + 0.016, wx1 - 0.016, fy0, fy1, head_z0 - 0.056, head_z0 - 0.006, "metal_dark", ao=0.68)
    kb.add_box(wx0 + 0.016, wx0 + 0.064, fy0, fy1, wz0 + 0.078, head_z0 - 0.058, "metal_dark", ao=0.70)
    kb.add_box(wx1 - 0.064, wx1 - 0.016, fy0, fy1, wz0 + 0.078, head_z0 - 0.058, "metal_dark", ao=0.70)
    kb.add_box(split_x - 0.026, split_x + 0.026, fy0 - 0.006, fy1 - 0.002, wz0 + 0.078, head_z0 - 0.058, "metal_dark", ao=0.74)

    # Right sash frame + brushed handle
    kb.add_box(split_x + 0.028, split_x + 0.058, fy0 + 0.006, fy1 - 0.006, wz0 + 0.080, head_z0 - 0.060, "metal_dark", ao=0.70)
    kb.add_box(wx1 - 0.096, wx1 - 0.066, fy0 + 0.006, fy1 - 0.006, wz0 + 0.080, head_z0 - 0.060, "metal_dark", ao=0.70)
    kb.add_box(split_x + 0.060, wx1 - 0.098, fy0 + 0.006, fy1 - 0.006, wz0 + 0.080, wz0 + 0.112, "metal_dark", ao=0.70)
    kb.add_box(split_x + 0.060, wx1 - 0.098, fy0 + 0.006, fy1 - 0.006, head_z0 - 0.092, head_z0 - 0.060, "metal_dark", ao=0.68)
    kb.add_box(split_x + 0.036, split_x + 0.050, fy0 - 0.024, fy0 + 0.004, 1.40, 1.49, "metal_galv", ao=0.88)

    # Two opaque reflective glass panes (unit [0,1] UV per pane)
    kb.add_glass_pane(wx0 + 0.066, split_x - 0.028, 0.244, wz0 + 0.078, head_z0 - 0.058)
    kb.add_glass_pane(split_x + 0.060, wx1 - 0.098, 0.244, wz0 + 0.114, head_z0 - 0.094)

    # 7. Half-lowered lamellenstoren Venetian blinds (clean Manor horizontal shadow rhythm!)
    n_slats = 6
    z_top_s, z_bot_s = head_z0 - 0.090, 1.76
    dz = (z_top_s - z_bot_s) / (n_slats - 1)
    for i in range(n_slats):
        kb.add_angled_slat(wx0 + 0.044, wx1 - 0.044, 0.092, z_top_s - i * dz, 0.058, 0.009, 26.0, "shutter_primary", ao=0.80)
    kb.add_box(wx0 + 0.044, wx1 - 0.044, 0.070, 0.114, z_bot_s - 0.040, z_bot_s - 0.016, "metal_dark", ao=0.76)

    return kb.finish()


def build_wall_balcony_curved(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """4. Curved cantilevered precast concrete balcony bay + recessed French door.

    Inspired directly by Rue du Parc apartment tower & Av. de France balconies:
      - Square-tiled precast concrete wall matching wall_precast_grid
      - Sculpted curved cantilevered concrete slab bowing smoothly out to 0.90 m
      - Curved concrete parapet apron with pale precast coping cap
      - Curved dark anodized top handrail + vertical galvanized balusters
      - Deeply recessed French glass door & sidelight with blind head-box
    """
    kb = KitBuilder("modern_commercial_wall_balcony_curved", mats)
    hw = BAY_W * 0.5  # 1.25
    lx0, lx1 = -0.94, 0.94
    lz0, lz1 = 0.18, 2.52
    n_seg = 14

    def arc_y(x: float, y_edge: float, y_apex: float) -> float:
        """Smooth circular-like cosine/parabolic bow across X in [-hw, +hw]."""
        t = x / hw
        return y_edge + (y_apex - y_edge) * (1.0 - t * t)

    # 1. Closed structural interior back wall
    _add_interior_back_wall(kb, -hw, hw, 0.30, 0.0, BAY_H, ao=0.55)

    # 2. Flanking square-tiled precast piers & upper lintel beam
    for sx in (-1.0, 1.0):
        px0, px1 = (-hw, lx0) if sx < 0 else (lx1, hw)
        kb.add_box(px0, px1, 0.022, 0.30 - TUCK, lz0 + TUCK, lz1 - TUCK, "concrete_slab", ao=0.66)
        kb.add_tiled_panel_grid(px0, px1, lz0, lz1, y_front=0.0, depth=0.020, tile_w=0.31, tile_h=0.585, gap=0.012)
    kb.add_box(-hw, hw, 0.022, 0.30 - TUCK, lz1, BAY_H, "concrete_slab", ao=0.64)
    kb.add_tiled_panel_grid(-hw, hw, lz1, BAY_H, y_front=0.0, depth=0.020, tile_w=0.625, tile_h=0.58, gap=0.014)
    # Recessed balcony soffit + dark aluminum drip nose
    kb.add_box(lx0 + TUCK, lx1 - TUCK, 0.032, 0.296, lz1 - 0.032, lz1 - TUCK, "frame_light", ao=0.66)
    kb.add_box(lx0 + TUCK, lx1 - TUCK, -0.014, 0.030, lz1 - 0.034, lz1 + 0.002, "metal_dark", ao=0.80)

    # 3. Curved cantilevered precast concrete balcony floor slab (bowing out to Z_gltf = +0.90 m!)
    xs = [-hw + (BAY_W * i) / n_seg for i in range(n_seg + 1)]
    slab_poly: list[tuple[float, float]] = [(hw, 0.296), (-hw, 0.296)]
    for x in xs:
        slab_poly.append((x, arc_y(x, -0.44, -0.90)))
    kb.add_prism_xy(slab_poly, 0.0, lz0, "concrete_slab", ao=0.88, side_ao=0.86)

    # 4. Sculpted curved concrete parapet front band (Rue du Parc iconic solid curve!)
    apron_thick = 0.115
    apron_poly: list[tuple[float, float]] = []
    for x in xs:
        apron_poly.append((x, arc_y(x, -0.44, -0.90) - 0.004))
    for x in reversed(xs):
        apron_poly.append((x, arc_y(x, -0.44, -0.90) + apron_thick))
    kb.add_prism_xy(apron_poly, lz0 + TUCK, 0.68, "concrete_slab", ao=0.92, side_ao=0.90)

    # Pale precast stone coping strip crowning the curved apron + recessed dark drip groove
    groove_poly: list[tuple[float, float]] = []
    for x in xs:
        groove_poly.append((x, arc_y(x, -0.44, -0.90) - 0.001))
    for x in reversed(xs):
        groove_poly.append((x, arc_y(x, -0.44, -0.90) + apron_thick - 0.004))
    kb.add_prism_xy(groove_poly, 0.658, 0.680, "metal_dark", ao=0.74)

    cope_poly: list[tuple[float, float]] = []
    for x in xs:
        cope_poly.append((x, arc_y(x, -0.44, -0.90) - 0.016))
    for x in reversed(xs):
        cope_poly.append((x, arc_y(x, -0.44, -0.90) + apron_thick + 0.010))
    kb.add_prism_xy(cope_poly, 0.680 + TUCK, 0.725, "stone_trim", ao=0.95)

    # 5. Curved dark anodized steel top handrail + vertical balusters anchored along arc
    # Inset end X slightly by 0.018 so bay strictly stays within [-1.250, +1.250]
    rail_y_off = apron_thick * 0.5
    rail_z = 1.07
    xs_r = [max(-hw + 0.024, min(hw - 0.024, x)) for x in xs]
    for i in range(n_seg):
        x_a, x_b = xs_r[i], xs_r[i + 1]
        p_a = Vector((x_a, arc_y(x_a, -0.44, -0.90) + rail_y_off, rail_z))
        p_b = Vector((x_b, arc_y(x_b, -0.44, -0.90) + rail_y_off, rail_z))
        kb.add_oriented_beam(p_a, p_b, 0.024, 0.020, "metal_dark", ao=0.92)
        pm_a = Vector((p_a.x, p_a.y, 0.89))
        pm_b = Vector((p_b.x, p_b.y, 0.89))
        kb.add_oriented_beam(pm_a, pm_b, 0.008, 0.008, "metal_galv", ao=0.88)

    # Vertical balusters along the arc (heavier posts at ends & center)
    for i, x in enumerate(xs_r):
        by = arc_y(x, -0.44, -0.90) + rail_y_off
        if i in (0, n_seg // 2, n_seg):
            kb.add_box(x - 0.018, x + 0.018, by - 0.018, by + 0.018, 0.726, rail_z - 0.018, "metal_dark", ao=0.88)
        else:
            kb.add_box(x - 0.008, x + 0.008, by - 0.008, by + 0.008, 0.726, rail_z - 0.018, "metal_galv", ao=0.90)

    # Side return rails + privacy side apron stubs returning cleanly to facade piers
    for sx in (-1.0, 1.0):
        rx = -hw + 0.048 if sx < 0 else hw - 0.048
        y_end = -0.44 + rail_y_off
        kb.add_box(rx - 0.020, rx + 0.020, y_end, -0.002, rail_z - 0.020, rail_z + 0.020, "metal_dark", ao=0.88)
        kb.add_box(rx - 0.010, rx + 0.010, y_end, -0.002, 0.88, 0.90, "metal_galv", ao=0.86)
        kb.add_box(rx - 0.050, rx + 0.050, -0.44, -0.002, lz0 + TUCK, 0.68, "concrete_slab", ao=0.86)
        kb.add_box(rx - 0.056, rx + 0.056, -0.44, -0.002, 0.68 + TUCK, 0.725, "stone_trim", ao=0.92)

    # 6. Recessed floor-to-lintel French glass door + tall sidelight window
    kb.add_box(lx0 + TUCK, lx1 - TUCK, 0.078, 0.185, lz1 - 0.155, lz1 - 0.034, "metal_dark", ao=0.60)
    kb.add_angled_slat(lx0 + 0.035, lx1 - 0.035, 0.125, lz1 - 0.185, 0.068, 0.008, 24.0, "shutter_primary", ao=0.74)

    fy0, fy1 = 0.236, 0.292
    div_x = 0.06
    kb.add_box(lx0 + TUCK, lx1 - TUCK, fy0, fy1, lz0 + TUCK, lz0 + 0.058, "metal_dark", ao=0.68)
    kb.add_box(lx0 + TUCK, lx1 - TUCK, fy0, fy1, lz1 - 0.215, lz1 - 0.158, "metal_dark", ao=0.66)
    kb.add_box(lx0 + TUCK, lx0 + 0.052, fy0, fy1, lz0 + 0.060, lz1 - 0.217, "metal_dark", ao=0.68)
    kb.add_box(lx1 - 0.052, lx1 - TUCK, fy0, fy1, lz0 + 0.060, lz1 - 0.217, "metal_dark", ao=0.68)
    kb.add_box(div_x - 0.028, div_x + 0.028, fy0 - 0.005, fy1 - 0.002, lz0 + 0.060, lz1 - 0.217, "metal_dark", ao=0.74)
    # Sidelight opaque lower panel + door kick rail & brushed handle
    kb.add_box(lx0 + 0.054, div_x - 0.030, fy0 + 0.012, fy1 - 0.008, lz0 + 0.060, 0.88, "concrete_slab", ao=0.66)
    kb.add_box(lx0 + 0.054, div_x - 0.030, fy0, fy1 - 0.002, 0.882, 0.935, "metal_dark", ao=0.70)
    kb.add_box(div_x + 0.030, lx1 - 0.054, fy0, fy1 - 0.002, lz0 + 0.060, 0.36, "metal_dark", ao=0.68)
    kb.add_box(lx1 - 0.140, lx1 - 0.072, fy0 - 0.030, fy0 + 0.003, 1.02, 1.06, "metal_galv", ao=0.90)

    kb.add_glass_pane(lx0 + 0.054, div_x - 0.030, 0.268, 0.937, lz1 - 0.217)
    kb.add_glass_pane(div_x + 0.030, lx1 - 0.054, 0.268, 0.362, lz1 - 0.217)

    return kb.finish()


def build_corner_chamfer_loggia(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """5. Chamfered / open corner loggia bay (Manor & Av. de France corners!).

    2.50 m x 3.10 m corner bay with 0.45 m wall returns on BOTH flanks:
      - Heavy square-tiled warm-white precast framing piers flanking a deep
        open corner loggia cutout
      - Bold 45-degree chamfered corner lintel & floor slab
      - Angled interior glazed French loggia door + mullions + solid backing
      - Sleek diagonal metal safety guardrail spanning the chamfered opening
    """
    kb = KitBuilder("modern_commercial_corner_chamfer_loggia", mats)
    hw = BAY_W * 0.5  # 1.25
    # Deep corner loggia lies on the +X / -Y (right-front glTF +X/+Z) side
    floor_top = 0.20
    lintel_bot = 2.60

    # 1. Solid outer corner floor slab & top lintel slab with bold 45-deg chamfer
    # Footprint in Blender XY (X right, -Y front street, +Y back inside building)
    ch = 0.88  # generous architectural corner chamfer across (+X, -Y)
    slab_xy = [
        (-hw, -0.002),
        (hw - ch, -0.002),
        (hw, ch - 0.002),
        (hw, 1.18),
        (-hw, 1.18),
    ]
    kb.add_prism_xy(slab_xy, 0.0, floor_top, "concrete_slab", ao=0.84)
    # Pale precast nosing strip along outer chamfered floor edge
    nosing_xy = [
        (-hw, -0.022),
        (hw - ch, -0.022),
        (hw + 0.020, ch - 0.002),
        (hw, ch + 0.022),
        (hw - ch - 0.012, 0.004),
        (-hw, 0.004),
    ]
    kb.add_prism_xy(nosing_xy, 0.04, floor_top + 0.004, "stone_trim", ao=0.92)

    # Upper structural header beam (matches chamfered corner opening silhouette!)
    kb.add_prism_xy(slab_xy, lintel_bot, BAY_H, "concrete_slab", ao=0.72)
    # White soffit liner underside inside loggia + dark drip rim
    soffit_xy = [
        (-hw + 0.42, 0.04),
        (hw - ch - 0.04, 0.04),
        (hw - 0.04, ch + 0.04),
        (hw - 0.04, 0.90),
        (-hw + 0.42, 0.90),
    ]
    kb.add_prism_xy(soffit_xy, lintel_bot - 0.028, lintel_bot - TUCK, "frame_light", ao=0.68)

    # Square-tiled precast fascia along BOTH exposed outer walls of the upper lintel
    kb.add_tiled_panel_grid(-hw, hw - ch - 0.01, lintel_bot, BAY_H, y_front=-0.022, depth=0.020, tile_w=0.41, tile_h=0.50, gap=0.014)
    # Diagonal chamfer fascia cladding panel (cleanly inset inside chamfer footprint)
    kb.add_oriented_beam(
        Vector((hw - ch + 0.008, -0.002, 0.5 * (lintel_bot + BAY_H))),
        Vector((hw - 0.008, ch - 0.008, 0.5 * (lintel_bot + BAY_H))),
        0.012, 0.5 * (BAY_H - lintel_bot) - 0.012, "wall_primary", ao=0.95,
    )
    # Dark architectural drip trim along underside of chamfer opening
    kb.add_oriented_beam(
        Vector((hw - ch + 0.006, 0.010, lintel_bot - 0.012)),
        Vector((hw - 0.010, ch - 0.006, lintel_bot - 0.012)),
        0.018, 0.014, "metal_dark", ao=0.78,
    )

    # 2. Heavy left precast framing pier (X in [-1.25, -0.80]) + right return pier (Y in [0.82, 1.18])
    kb.add_box(-hw, -0.80, 0.0, 1.18, floor_top + TUCK, lintel_bot - TUCK,
               "concrete_slab", face_mats={"+y": "interior_plaster"}, ao=0.72, face_ao={"+y": 0.92})
    kb.add_tiled_panel_grid(-hw, -0.80, floor_top, lintel_bot, y_front=-0.022, depth=0.020, tile_w=0.44, tile_h=0.60, gap=0.014)
    # Right-side return pier flanking the chamfer opening
    kb.add_box(hw - 0.36, hw, ch - 0.002, 1.18, floor_top + TUCK, lintel_bot - TUCK,
               "concrete_slab", face_mats={"+y": "interior_plaster"}, ao=0.72, face_ao={"+y": 0.92})
    kb.add_tiled_panel_grid(hw - 0.36, hw, floor_top, lintel_bot, y_front=ch - 0.022, depth=0.020, tile_w=0.35, tile_h=0.60, gap=0.014)
    # Side wall precast tile return on +X edge (single clean set, strictly <= 1.250 outer plane!)
    for iz in range(4):
        tz0 = floor_top + iz * 0.60 + 0.007
        tz1 = floor_top + (iz + 1) * 0.60 - 0.007
        kb.add_box(hw - 0.018, hw + 0.002, ch + 0.006, 1.17, tz0, tz1, "wall_primary", ao=0.93)
    kb.add_box(hw - 0.018, hw + 0.002, ch + 0.006, 1.17, lintel_bot + 0.01, BAY_H - 0.01, "wall_primary", ao=0.93)

    # 3. Closed solid rear interior core wall behind recessed loggia (tucked away from pier edges -> ZERO nm!)
    kb.add_box(-0.80 + TUCK, hw - 0.36 - TUCK, 0.86, 1.18, floor_top + TUCK, lintel_bot - TUCK,
               "concrete_slab", face_mats={"+y": "interior_plaster"}, ao=0.58, face_ao={"+y": 0.94})

    # 4. Recessed interior glazed French door + fixed sidelight inside the loggia!
    fy0, fy1 = 0.78, 0.855
    gx0, gx1 = -0.79, hw - 0.37
    mid_x = 0.12
    kb.add_box(gx0, gx1, fy0, fy1, floor_top + TUCK, floor_top + 0.060, "metal_dark", ao=0.68)
    kb.add_box(gx0, gx1, fy0, fy1, lintel_bot - 0.095, lintel_bot - 0.032, "metal_dark", ao=0.66)
    kb.add_box(gx0, gx0 + 0.052, fy0, fy1, floor_top + 0.062, lintel_bot - 0.097, "metal_dark", ao=0.68)
    kb.add_box(gx1 - 0.052, gx1, fy0, fy1, floor_top + 0.062, lintel_bot - 0.097, "metal_dark", ao=0.68)
    kb.add_box(mid_x - 0.028, mid_x + 0.028, fy0 - 0.006, fy1 - 0.002, floor_top + 0.062, lintel_bot - 0.097, "metal_dark", ao=0.72)
    # Brushed lever handle on interior loggia door
    kb.add_box(mid_x + 0.038, mid_x + 0.105, fy0 - 0.030, fy0 + 0.002, 1.04, 1.075, "metal_galv", ao=0.88)
    # Two dark-reflective opaque panes (unit [0,1] UV)
    kb.add_glass_pane(gx0 + 0.054, mid_x - 0.030, 0.818, floor_top + 0.062, lintel_bot - 0.097)
    kb.add_glass_pane(mid_x + 0.030, gx1 - 0.054, 0.818, floor_top + 0.062, lintel_bot - 0.097)

    # Flush recessed loggia ceiling linear light fixture
    kb.add_box(-0.28, 0.36, 0.42, 0.50, lintel_bot - 0.042, lintel_bot - 0.030, "metal_dark", ao=0.72)
    kb.add_box(-0.24, 0.32, 0.435, 0.485, lintel_bot - 0.048, lintel_bot - 0.043, "frame_light", ao=0.98)

    # 5. Bold wrap-around + chamfered dark-metal safety guardrail across open loggia
    rail_z = 1.06
    p_left = Vector((-0.80, 0.055, rail_z))
    p_ch0 = Vector((hw - ch - 0.02, 0.055, rail_z))
    p_ch1 = Vector((hw - 0.055, ch - 0.02, rail_z))
    # Front horizontal segment
    kb.add_oriented_beam(p_left, p_ch0, 0.024, 0.020, "metal_dark", ao=0.90)
    # Chamfered diagonal segment
    kb.add_oriented_beam(p_ch0, p_ch1, 0.024, 0.020, "metal_dark", ao=0.92)
    # 3 slim horizontal mid-rails (modern Manor loggia look!)
    for mz in (0.40, 0.62, 0.84):
        kb.add_oriented_beam(Vector((p_left.x, p_left.y, mz)), Vector((p_ch0.x, p_ch0.y, mz)), 0.010, 0.009, "metal_galv", ao=0.84)
        kb.add_oriented_beam(Vector((p_ch0.x, p_ch0.y, mz)), Vector((p_ch1.x, p_ch1.y, mz)), 0.010, 0.009, "metal_galv", ao=0.86)
    # Sturdy vertical stanchion posts resting on floor slab
    for sx, sy in ((-0.74, 0.055), (-0.18, 0.055), (p_ch0.x, p_ch0.y), (0.80, 0.42), (p_ch1.x, p_ch1.y)):
        kb.add_box(sx - 0.018, sx + 0.018, sy - 0.018, sy + 0.018, floor_top + TUCK, rail_z - 0.018, "metal_dark", ao=0.86)

    # Low concrete weather curb under loggia guardrail (stops rain runoff)
    curb_xy = [
        (-0.80, 0.012),
        (hw - ch - 0.01, 0.012),
        (hw - 0.012, ch - 0.01),
        (hw - 0.095, ch + 0.02),
        (hw - ch - 0.04, 0.098),
        (-0.80, 0.098),
    ]
    kb.add_prism_xy(curb_xy, floor_top + TUCK, floor_top + 0.11, "concrete_slab", ao=0.86)

    return kb.finish()


def build_roof_parapet_louver(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """6. Flat louvered roof parapet coping + compact rooftop HVAC/elevator penthouse.

    Matches Manor Sion & Av. de France rooflines:
      - Full 2.50 m louvered parapet crown locking to 0.75 m cornice datum
      - Continuous folded brushed aluminum parapet coping cap + outer drip apron
      - Perimeter brushed stainless rooftop safety guardrail (Manor style!)
      - Compact setback louvered HVAC/elevator penthouse seated solidly on roof slab
    """
    kb = KitBuilder("modern_commercial_roof_parapet_louver", mats)
    hw = BAY_W * 0.5  # 1.25

    # 1. Closed rear parapet core backing (owns Y_bl = +0.45 interior_plaster)
    _add_interior_back_wall(kb, -hw, hw, 0.042, 0.0, 0.66, ao=0.64)

    # 2. Lower precast base fascia locking 1:1 to wall_precast_grid below
    kb.add_box(-hw, hw, 0.002, 0.042 - TUCK, 0.0, 0.24, "concrete_slab", ao=0.74)
    kb.add_tiled_panel_grid(-hw, hw, 0.0, 0.24, y_front=-0.012, depth=0.016, tile_w=0.625, tile_h=0.24, gap=0.012)
    # Dark aluminum drip reveal line
    kb.add_box(-hw, hw, -0.028, 0.040, 0.24 + TUCK, 0.268, "metal_dark", ao=0.78)

    # 3. Full-width horizontal louvered roof parapet screen (Z in [0.27, 0.66])
    kb.add_box(-hw, hw, 0.020, 0.040, 0.270, 0.658, "metal_dark", ao=0.56)
    for fx in (-1.21, -0.41, 0.41, 1.21):
        kb.add_box(fx - 0.020, fx + 0.020, -0.056, 0.018, 0.270, 0.658, "metal_dark", ao=0.84)
    # 5 crisp angled horizontal louver blades
    n_blades = 5
    for i in range(n_blades):
        bz = 0.312 + i * ((0.622 - 0.312) / (n_blades - 1))
        kb.add_angled_slat(-hw + 0.020, hw - 0.020, -0.024, bz, 0.078, 0.012, 26.0, "shutter_primary", ao=0.84)

    # 4. Folded brushed aluminum parapet coping cap (EXACT Z max = 0.750 datum!)
    coping_yz = [
        (-0.145, 0.678),
        (-0.145, 0.750),
        (WALL_THICK, 0.722),
        (WALL_THICK, 0.660 + TUCK),
        (-0.118, 0.678),
    ]
    kb.add_prism_yz(coping_yz, -hw, hw, "metal_galv", ao=0.94, side_ao=0.88)
    kb.add_box(-hw, hw, -0.148, -0.118, 0.648, 0.676, "metal_dark", ao=0.84)

    # 5. Perimeter rooftop stainless safety guardrail (direct cue from Manor!)
    ry = 0.34
    kb.add_box(-hw + 0.02, hw - 0.02, ry - 0.018, ry + 0.018, 1.135, 1.170, "metal_galv", ao=0.94)
    kb.add_box(-hw + 0.02, hw - 0.02, ry - 0.010, ry + 0.010, 0.94, 0.962, "metal_galv", ao=0.90)
    for px in (-1.05, 0.0, 1.05):
        kb.add_box(px - 0.016, px + 0.016, ry - 0.016, ry + 0.016, 0.725, 1.133, "metal_dark", ao=0.86)

    # 6. Solid flat roof deck slab supporting compact rooftop HVAC/elevator penthouse
    # (Anchored cleanly down to Z=0.0 so ZERO floating geometry!)
    kb.add_box(-hw, hw, WALL_THICK + TUCK, 1.44, 0.0, 0.62, "concrete_slab", ao=0.78)
    # Compact penthouse housing box (X in [-0.66, +0.66], Y_bl in [0.58, 1.36], Z in [0.62, 1.48])
    px0, px1 = -0.66, 0.66
    py0, py1 = 0.58, 1.36
    pz0, pz1 = 0.62 + TUCK, 1.48
    kb.add_box(px0, px1, py0, py1, pz0, pz1, "wall_primary", ao=0.92)
    # Penthouse overhanging aluminum drip roof cap
    kb.add_box(px0 - 0.045, px1 + 0.045, py0 - 0.045, py1 + 0.045, pz1 + TUCK, pz1 + 0.055, "metal_galv", ao=0.94)
    kb.add_box(px0 - 0.048, px1 + 0.048, py0 - 0.048, py1 + 0.048, pz1 - 0.025, pz1, "metal_dark", ao=0.84)
    # Recessed front louvered HVAC intake grille (5 angled slats)
    kb.add_box(-0.48, 0.48, py0 - 0.024, py0 - 0.002, 0.80, 1.32, "metal_dark", ao=0.64)
    for i in range(5):
        sz = 0.855 + i * ((1.265 - 0.855) / 4.0)
        kb.add_angled_slat(-0.45, 0.45, py0 - 0.036, sz, 0.068, 0.010, 28.0, "shutter_primary", ao=0.82)
    # Side maintenance access panel & brushed handle
    kb.add_box(px1 + TUCK, px1 + 0.016, py0 + 0.16, py1 - 0.16, pz0 + 0.06, pz1 - 0.12, "metal_dark", ao=0.82)
    kb.add_box(px1 + 0.018, px1 + 0.032, py0 + 0.22, py0 + 0.26, 0.98, 1.06, "metal_galv", ao=0.90)
    # Cylindrical rooftop exhaust hood vent sitting cleanly on top of penthouse cap
    kb.add_cylinder_z(0.28, 0.98, pz1 + 0.056, pz1 + 0.22, 0.135, 10, "metal_galv", ao=0.90)
    kb.add_cylinder_z(0.28, 0.98, pz1 + 0.221, pz1 + 0.265, 0.180, 10, "metal_dark", ao=0.86)

    return kb.finish()


# ---------------------------------------------------------------------------
# Dedicated crisp LOD1 Proxy Builders (exact bounds, solid silhouettes, < 80 tris)
# ---------------------------------------------------------------------------

def build_ground_arcade_glass_lod1(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    kb = KitBuilder("modern_commercial_ground_arcade_glass_lod1", mats)
    hw = BAY_W * 0.5
    kb.add_box(-hw, hw, -0.028, WALL_THICK, GROUND_SKIRT_Z, 0.24, "plinth_stone", face_mats={"+y": "interior_plaster"}, ao=0.82)
    kb.add_box(-hw, hw, 0.0, WALL_THICK, 0.24 + TUCK, BAY_H, "wall_primary", face_mats={"+y": "interior_plaster"}, ao=0.94)
    kb.add_glass_pane(-1.00, 1.00, -0.018, 0.28, 2.52, thick=0.016, ao=0.68)
    # Sloped canopy silhouette prism
    canopy_yz = [(0.0, 2.66), (-1.06, 2.38), (-1.06, 2.45), (0.0, 2.71)]
    kb.add_prism_yz(canopy_yz, -1.16, 1.16, "metal_dark", top_mat="window_glass", ao=0.86)
    return kb.finish()


def build_wall_curtain_glass_lod1(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    kb = KitBuilder("modern_commercial_wall_curtain_glass_lod1", mats)
    hw = BAY_W * 0.5
    kb.add_box(-hw, hw, 0.04, WALL_THICK, 0.0, BAY_H, "metal_dark", face_mats={"+y": "interior_plaster"}, ao=0.86)
    kb.add_glass_pane(-hw + 0.04, hw - 0.04, 0.012, 0.08, 2.90, thick=0.026, ao=0.70)
    # Horizontal sun-louver band silhouette
    kb.add_box(-hw, hw, -0.26, 0.010, 2.24, 2.92, "shutter_primary", ao=0.84)
    # Vertical mullion edge accents
    for mx in (-1.22, 1.22):
        kb.add_box(mx - 0.03, mx + 0.03, -0.05, 0.038, 0.0, BAY_H, "metal_dark", ao=0.84)
    return kb.finish()


def build_wall_precast_grid_lod1(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    kb = KitBuilder("modern_commercial_wall_precast_grid_lod1", mats)
    hw = BAY_W * 0.5
    kb.add_box(-hw, hw, 0.0, WALL_THICK, 0.0, BAY_H, "wall_primary", face_mats={"+y": "interior_plaster"}, ao=0.94)
    kb.add_glass_pane(-0.84, 0.84, -0.020, 0.90, 2.48, thick=0.018, ao=0.68)
    kb.add_box(-0.90, 0.90, -0.072, -0.002, 0.86, 0.90, "metal_galv", ao=0.88)
    kb.add_box(-0.84, 0.84, -0.040, -0.002, 1.72, 2.26, "shutter_primary", ao=0.78)
    return kb.finish()


def build_wall_balcony_curved_lod1(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    kb = KitBuilder("modern_commercial_wall_balcony_curved_lod1", mats)
    hw = BAY_W * 0.5
    kb.add_box(-hw, hw, 0.0, WALL_THICK, 0.0, BAY_H, "wall_primary", face_mats={"+y": "interior_plaster"}, ao=0.94)
    kb.add_glass_pane(-0.94, 0.94, -0.020, 0.22, 2.48, thick=0.018, ao=0.68)
    # 6-segment curved balcony apron slab
    xs = [-hw + (BAY_W * i) / 6 for i in range(7)]
    poly = [(hw, -0.002), (-hw, -0.002)] + [(x, -0.44 - 0.46 * (1.0 - (x / hw) ** 2)) for x in xs]
    kb.add_prism_xy(poly, 0.0, 0.72, "concrete_slab", top_mat="stone_trim", ao=0.90)
    # Simplified top rail curve (inset within [-1.250, +1.250])
    xs_r = [max(-hw + 0.026, min(hw - 0.026, x)) for x in xs]
    for i in range(6):
        xa, xb = xs_r[i], xs_r[i + 1]
        ya = -0.44 - 0.46 * (1.0 - (xa / hw) ** 2) + 0.05
        yb = -0.44 - 0.46 * (1.0 - (xb / hw) ** 2) + 0.05
        kb.add_oriented_beam(Vector((xa, ya, 1.07)), Vector((xb, yb, 1.07)), 0.026, 0.024, "metal_dark", ao=0.88)
    return kb.finish()


def build_corner_chamfer_loggia_lod1(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    kb = KitBuilder("modern_commercial_corner_chamfer_loggia_lod1", mats)
    hw = BAY_W * 0.5
    ch = 0.88
    slab_xy = [(-hw, 0.0), (hw - ch, 0.0), (hw, ch), (hw, 1.18), (-hw, 1.18)]
    kb.add_prism_xy(slab_xy, 0.0, 0.20, "concrete_slab", ao=0.84)
    kb.add_prism_xy(slab_xy, 2.60, BAY_H, "wall_primary", ao=0.92)
    kb.add_box(-hw, -0.80, 0.0, 1.18, 0.20 + TUCK, 2.60 - TUCK, "wall_primary", face_mats={"+y": "interior_plaster"}, ao=0.92)
    kb.add_box(hw - 0.36, hw, ch, 1.18, 0.20 + TUCK, 2.60 - TUCK, "wall_primary", face_mats={"+y": "interior_plaster"}, ao=0.92)
    kb.add_box(-0.80 + TUCK, hw - 0.36 - TUCK, 0.84, 1.18, 0.20 + TUCK, 2.60 - TUCK, "wall_primary", face_mats={"+y": "interior_plaster"}, ao=0.72)
    kb.add_glass_pane(-0.78, hw - 0.38, 0.818, 0.24, 2.52, thick=0.020, ao=0.68)
    kb.add_oriented_beam(Vector((-0.80, 0.055, 1.06)), Vector((hw - ch, 0.055, 1.06)), 0.028, 0.028, "metal_dark", ao=0.88)
    kb.add_oriented_beam(Vector((hw - ch, 0.055, 1.06)), Vector((hw - 0.055, ch, 1.06)), 0.028, 0.028, "metal_dark", ao=0.88)
    return kb.finish()


def build_roof_parapet_louver_lod1(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    kb = KitBuilder("modern_commercial_roof_parapet_louver_lod1", mats)
    hw = BAY_W * 0.5
    kb.add_box(-hw, hw, -0.02, WALL_THICK, 0.0, 0.66, "shutter_primary", face_mats={"+y": "interior_plaster"}, ao=0.84)
    kb.add_box(-hw, hw, -0.145, WALL_THICK, 0.66 + TUCK, 0.75, "metal_galv", ao=0.94)
    kb.add_box(-hw, hw, WALL_THICK + TUCK, 1.44, 0.0, 0.62, "concrete_slab", ao=0.78)
    kb.add_box(-0.66, 0.66, 0.58, 1.36, 0.62 + TUCK, 1.52, "wall_primary", face_mats={"+z": "metal_galv"}, ao=0.92)
    return kb.finish()


BUILDERS = [
    ("modern_commercial_ground_arcade_glass", build_ground_arcade_glass, build_ground_arcade_glass_lod1),
    ("modern_commercial_wall_curtain_glass",  build_wall_curtain_glass,  build_wall_curtain_glass_lod1),
    ("modern_commercial_wall_precast_grid",   build_wall_precast_grid,   build_wall_precast_grid_lod1),
    ("modern_commercial_wall_balcony_curved", build_wall_balcony_curved, build_wall_balcony_curved_lod1),
    ("modern_commercial_corner_chamfer_loggia", build_corner_chamfer_loggia, build_corner_chamfer_loggia_lod1),
    ("modern_commercial_roof_parapet_louver", build_roof_parapet_louver, build_roof_parapet_louver_lod1),
]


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
        export_vertex_color="ACTIVE",
    )


def _setup_render(width: int, height: int) -> None:
    scene = bpy.context.scene
    scene.render.engine = "BLENDER_EEVEE"
    scene.render.resolution_x = width
    scene.render.resolution_y = height
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"
    scene.view_settings.look = "AgX - Medium High Contrast"

    world = bpy.data.worlds.new("StudioWorld")
    scene.world = world
    if world.node_tree is None:
        world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg:
        bg.inputs["Color"].default_value = (0.48, 0.58, 0.72, 1.0)
        bg.inputs["Strength"].default_value = 0.85

    key = bpy.data.lights.new("KeySun", type="SUN")
    key.energy = 4.2
    key.color = (1.0, 0.95, 0.88)
    key.angle = math.radians(1.5)
    ko = bpy.data.objects.new("KeySun", key)
    scene.collection.objects.link(ko)
    ko.rotation_euler = (math.radians(52.0), 0.0, math.radians(-38.0))

    fill = bpy.data.lights.new("FillSun", type="SUN")
    fill.energy = 1.05
    fill.color = (0.76, 0.86, 1.0)
    fill.use_shadow = False
    fo = bpy.data.objects.new("FillSun", fill)
    scene.collection.objects.link(fo)
    fo.rotation_euler = (math.radians(66.0), 0.0, math.radians(135.0))


def _aim_camera(cam_obj: bpy.types.Object, loc: Vector, target: Vector, lens: float = 42.0) -> None:
    cam_obj.location = loc
    cam_obj.rotation_euler = (target - loc).to_track_quat("-Z", "Y").to_euler()
    cam_obj.data.lens = lens
    cam_obj.data.clip_start = 0.05
    cam_obj.data.clip_end = 150.0


def render_contact_sheet(sheet_path: Path) -> None:
    """Render 2-row x 6-column contact sheet: Row 1 = Front elevation, Row 2 = 3/4 oblique."""
    tmp_dir = sheet_path.parent / "_mc_panels"
    tmp_dir.mkdir(parents=True, exist_ok=True)
    reset_scene()
    mats = ensure_materials()
    _setup_render(512, 512)

    cam_data = bpy.data.cameras.new("Cam")
    cam = bpy.data.objects.new("Cam", cam_data)
    bpy.context.scene.collection.objects.link(cam)
    bpy.context.scene.camera = cam

    # Subtle neutral floor reference plane inside each shot (below lowest point)
    bm_g = bmesh.new()
    bmesh.ops.create_grid(bm_g, x_segments=1, y_segments=1, size=20.0)
    mg = bpy.data.meshes.new("StudioFloor")
    bm_g.to_mesh(mg)
    bm_g.free()
    mat_g = bpy.data.materials.new("StudioFloorMat")
    if mat_g.node_tree is None:
        mat_g.use_nodes = True
    bsdf_g = mat_g.node_tree.nodes["Principled BSDF"]
    bsdf_g.inputs["Base Color"].default_value = (0.24, 0.25, 0.27, 1.0)
    bsdf_g.inputs["Roughness"].default_value = 0.92
    mg.materials.append(mat_g)
    floor = bpy.data.objects.new("StudioFloor", mg)
    bpy.context.scene.collection.objects.link(floor)

    panel_paths: list[tuple[str, Path, Path]] = []
    for name, lod0_fn, _ in BUILDERS:
        obj = lod0_fn(mats)
        xs = [v.co.x for v in obj.data.vertices]
        ys = [v.co.y for v in obj.data.vertices]
        zs = [v.co.z for v in obj.data.vertices]
        cx = 0.5 * (min(xs) + max(xs))
        cy = 0.5 * (min(ys) + max(ys))
        cz = 0.5 * (min(zs) + max(zs))
        span = max(max(xs) - min(xs), max(ys) - min(ys), max(zs) - min(zs))
        floor.location = (0.0, 0.0, min(zs) - 0.005)
        target = Vector((cx, cy, cz))
        dist = max(4.2, span * 1.95)

        front_p = tmp_dir / f"{name}_front.png"
        _aim_camera(cam, target + Vector((0.0, -dist * 1.08, 0.22)), target, lens=44.0)
        bpy.context.scene.render.filepath = str(front_p)
        bpy.ops.render.render(write_still=True)

        oblique_p = tmp_dir / f"{name}_34.png"
        # Show corner from open chamfered (+X, -Y) side and penthouse from slightly elevated angle
        if "roof_parapet" in name:
            off = Vector((dist * 0.72, -dist * 0.85, dist * 0.52))
        elif "corner_chamfer" in name:
            off = Vector((dist * 0.82, -dist * 0.82, dist * 0.28))
        else:
            off = Vector((dist * 0.68, -dist * 0.90, dist * 0.30))
        _aim_camera(cam, target + off, target, lens=44.0)
        bpy.context.scene.render.filepath = str(oblique_p)
        bpy.ops.render.render(write_still=True)

        panel_paths.append((name, front_p, oblique_p))
        bpy.data.objects.remove(obj, do_unlink=True)

    # Assemble single crisp contact sheet via Blender image buffer (no external PIL required!)
    pw, ph = 512, 512
    cols = len(panel_paths)
    rows = 2
    out_w, out_h = pw * cols, ph * rows
    sheet = bpy.data.images.new("ContactSheet", width=out_w, height=out_h, alpha=False)
    buf = [0.12] * (out_w * out_h * 4)
    for col_i, (_, front_p, oblique_p) in enumerate(panel_paths):
        for row_i, p_path in enumerate((oblique_p, front_p)):  # Blender Y=0 is bottom row (row 0 = 3/4, row 1 = Front)
            img = bpy.data.images.load(str(p_path))
            px = list(img.pixels)
            y_base = row_i * ph
            x_base = col_i * pw
            for y in range(ph):
                src_off = y * pw * 4
                dst_off = ((y_base + y) * out_w + x_base) * 4
                buf[dst_off:dst_off + pw * 4] = px[src_off:src_off + pw * 4]
            bpy.data.images.remove(img)
    sheet.pixels.foreach_set(buf)
    sheet_path.parent.mkdir(parents=True, exist_ok=True)
    sheet.filepath_raw = str(sheet_path)
    sheet.file_format = "PNG"
    sheet.save()
    bpy.data.images.remove(sheet)
    print(f"SAVED contact sheet: {sheet_path} ({out_w}x{out_h})")


def parse_args(argv: list[str]) -> argparse.Namespace:
    if "--" in argv:
        argv = argv[argv.index("--") + 1:]
    else:
        argv = []
    p = argparse.ArgumentParser(description="Build Sion Kit 5: modern_commercial")
    p.add_argument("--out-dir", required=True, help="Output dir for GLBs")
    p.add_argument("--sheet-path", default="", help="Optional contact sheet PNG path")
    return p.parse_args(argv)


def main() -> int:
    args = parse_args(sys.argv)
    out_dir = Path(args.out_dir).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    total_bytes = 0
    print("=== Building Sion Kit 5: modern_commercial (6 LOD0 + 6 LOD1) ===")
    for name, lod0_fn, lod1_fn in BUILDERS:
        for suffix, fn in (("", lod0_fn), ("_lod1", lod1_fn)):
            reset_scene()
            mats = ensure_materials()
            obj = fn(mats)
            obj.data.calc_loop_triangles()
            tris = len(obj.data.loop_triangles)
            glb_path = out_dir / f"{name}{suffix}.glb"
            export_glb(obj, glb_path)
            sz = glb_path.stat().st_size
            total_bytes += sz
            print(f"  EXPORTED {glb_path.name:48s} | tris={tris:4d} | size={sz / 1024.0:6.1f} KiB")

    print(f"TOTAL: 12 GLBs | {total_bytes / 1024.0:.1f} KiB ({total_bytes / (1024.0 * 1024.0):.3f} MiB)")

    if args.sheet_path:
        render_contact_sheet(Path(args.sheet_path).resolve())

    print("=== Done ===")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
