"""Build Kit 4: ronquoz_industrial (Sion Ronquoz industrial & SBB logistics halls).

Generates 7 strictly closed, outward-wound 2-manifold glTF 2.0 (.glb) modular facade pieces
in assets/kits/sion/ronquoz_industrial/ following the Sion Brokkr Modular City Kits spec
(Sections 2.1-2.4) and calibrated against real Sion reference photographs:
  - vissiqen_110.jpg (deep recessed SBB-blue sectional roller doors, dark-mullioned horizontal
    clerestory ribbons, standing-seam vertical metal roofline fascia, razor-clean corner flashing)
  - sion_gare_cff.jpg (SBB Sion station hall dark steel canopy, exposed purlins, galvanized fascia)

Usage (Blender 5.x headless, isolated user dirs recommended):
    blender --background --factory-startup --python tools/maps/sion/kits/build_ronquoz_industrial.py -- \
        --out-dir assets/kits/sion/ronquoz_industrial \
        --preview-dir <scratch_dir>

Coordinate contract (glTF / Godot space, yUp=True):
    +X : right along facade ([-W/2, +W/2] exact seam vertices)
    +Y : up ([0.0, H], ground_shop extends down to -1.20 m)
    +Z : outward street normal (Z=0.0 nominal outer wall plane, Z=-0.45 closed interior wall)
Blender mapping (exact right-handed rotation -90 deg around +X):
    (x_g, y_g, z_g) -> (x_g, -z_g, y_g)
"""

from __future__ import annotations

import argparse
import math
import sys
from pathlib import Path
from typing import Sequence

import bpy
import bmesh
from mathutils import Vector

# ---------------------------------------------------------------------------
# Constants: Industrial 5.0 m x 4.0 m bay grid & shared horizontal datums
# ---------------------------------------------------------------------------
BAY_W = 5.00
BAY_H = 4.00
HALF_W = BAY_W * 0.50
WALL_BACK_Z = -0.45
GROUND_SKIRT_Y = -1.20

CORNER_W = 0.60
CORNER_HALF = CORNER_W * 0.50
CORNER_H = 4.00

EAVE_W = 5.00
EAVE_H = 0.85

DADO_TOP_Y = 1.10
DADO_OUT_Z = 0.024
FLASH_TOP_Y = 1.18
FLASH_OUT_Z = 0.068
GIRT_BOT_Y = 2.54
GIRT_TOP_Y = 2.62
GIRT_OUT_Z = 0.052

CLERESTORY_BOT_Y = 2.62
CLERESTORY_TOP_Y = 3.58
RIB_PITCH = 0.50
RIB_CENTERS = [-2.25 + i * RIB_PITCH for i in range(10)]

# Exact Section 2.3 semantic material names + Swiss Sion industrial preview PBR values
# Calibrated from real Sion photos (vissigen_110.jpg & sion_gare_cff.jpg)
MATERIAL_SPECS: dict[str, tuple[tuple[float, float, float], float, float]] = {
    "wall_primary":     ((0.50, 0.54, 0.57), 0.45, 0.50),  # Valais slate-grey corrugated steel
    "shutter_primary":  ((0.11, 0.30, 0.48), 0.42, 0.44),  # deep SBB industrial blue roller door
    "awning_primary":   ((0.20, 0.34, 0.39), 0.35, 0.48),  # muted Swiss industrial steel-teal fascia
    "stone_trim":       ((0.68, 0.66, 0.62), 0.02, 0.84),  # pale precast/limestone trim
    "plinth_stone":     ((0.25, 0.25, 0.24), 0.02, 0.90),  # dark poured base skirt / curb
    "concrete_slab":    ((0.58, 0.58, 0.56), 0.04, 0.86),  # raw poured Swiss concrete dado
    "window_glass":     ((0.18, 0.28, 0.34), 0.14, 0.10),  # dark reflective frosted clerestory glass
    "frame_light":      ((0.76, 0.76, 0.73), 0.10, 0.52),  # light anodized reveal liner
    "metal_dark":       ((0.13, 0.15, 0.18), 0.72, 0.42),  # anthracite steel I-beam / mullions
    "metal_galv":       ((0.68, 0.72, 0.75), 0.82, 0.34),  # brushed galvanized flashing / gutter
    "interior_plaster": ((0.68, 0.66, 0.62), 0.00, 0.90),  # closed interior hall wall
}


def srgb_to_linear(c: float) -> float:
    return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4


def g2b(x: float, y: float, z: float) -> Vector:
    """Convert glTF (+X right, +Y up, +Z out) to Blender (+X right, +Z up, -Y out)."""
    return Vector((x, -z, y))


def get_or_create_material(name: str) -> bpy.types.Material:
    mat = bpy.data.materials.get(name)
    if mat is not None:
        return mat
    srgb, metal, rough = MATERIAL_SPECS[name]
    mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    bsdf = mat.node_tree.nodes.get("Principled BSDF")
    if bsdf is not None:
        bsdf.inputs["Base Color"].default_value = (
            srgb_to_linear(srgb[0]),
            srgb_to_linear(srgb[1]),
            srgb_to_linear(srgb[2]),
            1.0,
        )
        bsdf.inputs["Metallic"].default_value = metal
        bsdf.inputs["Roughness"].default_value = rough
    mat.use_backface_culling = True
    return mat


# ---------------------------------------------------------------------------
# Manifold Solid Builder (strictly outward-wound, metric right-handed UVs)
# ---------------------------------------------------------------------------
class KitMeshBuilder:
    def __init__(self, name: str) -> None:
        self.name = name
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        self.col_layer = self.bm.loops.layers.color.new("COLOR_0")
        self.mat_names: list[str] = []
        self.mat_index: dict[str, int] = {}

    def _mat_idx(self, mat_name: str) -> int:
        if mat_name not in self.mat_index:
            self.mat_index[mat_name] = len(self.mat_names)
            self.mat_names.append(mat_name)
        return self.mat_index[mat_name]

    def _assign_face_uv_and_ao(
        self,
        face: bmesh.types.BMFace,
        pts_g: Sequence[Vector],
        mat_name: str,
        explicit_uvs: Sequence[tuple[float, float]] | None = None,
        ao_values: Sequence[float] | None = None,
    ) -> None:
        """Assign strictly positive-Jacobian (non-mirrored) UVs in glTF space."""
        face.material_index = self._mat_idx(mat_name)
        face.smooth = False
        n_loops = len(face.loops)

        if explicit_uvs is not None:
            for i, loop in enumerate(face.loops):
                loop[self.uv_layer].uv = explicit_uvs[i]
                ao = ao_values[i] if ao_values is not None else 0.96
                loop[self.col_layer] = (ao, ao, ao, 1.0)
            return

        p0 = pts_g[0]
        n = Vector((0.0, 0.0, 0.0))
        for i in range(1, n_loops - 1):
            n += (pts_g[i] - p0).cross(pts_g[i + 1] - p0)
        if n.length_squared < 1e-16:
            raise ValueError(f"{self.name}: degenerate face added with material {mat_name}")
        n.normalize()

        # Exact right-handed basis (t_u x t_v = n) so signed UV area is always > 0
        if abs(n.z) > 0.92:
            t_u = Vector((1.0, 0.0, 0.0)) if n.z > 0.0 else Vector((-1.0, 0.0, 0.0))
            t_v = Vector((0.0, 1.0, 0.0))
        elif abs(n.x) > 0.92:
            t_u = Vector((0.0, 0.0, -1.0)) if n.x > 0.0 else Vector((0.0, 0.0, 1.0))
            t_v = Vector((0.0, 1.0, 0.0))
        elif abs(n.y) > 0.92:
            t_u = Vector((1.0, 0.0, 0.0))
            t_v = Vector((0.0, 0.0, -1.0)) if n.y > 0.0 else Vector((0.0, 0.0, 1.0))
        else:
            up_ref = Vector((0.0, 1.0, 0.0)) if abs(n.y) < 0.9 else Vector((0.0, 0.0, -1.0))
            t_u = up_ref.cross(n).normalized()
            t_v = n.cross(t_u).normalized()

        us = [p.dot(t_u) for p in pts_g]
        vs = [p.dot(t_v) for p in pts_g]
        u0 = math.floor(min(us))
        v0 = math.floor(min(vs))

        for i, loop in enumerate(face.loops):
            loop[self.uv_layer].uv = (us[i] - u0, vs[i] - v0)
            ao = ao_values[i] if ao_values is not None else 0.95
            loop[self.col_layer] = (ao, ao, ao, 1.0)

    def add_face(
        self,
        pts_g: Sequence[tuple[float, float, float] | Vector],
        verts: Sequence[bmesh.types.BMVert],
        mat_name: str,
        explicit_uvs: Sequence[tuple[float, float]] | None = None,
        ao_values: Sequence[float] | None = None,
    ) -> bmesh.types.BMFace:
        gvecs = [Vector(p) for p in pts_g]
        f = self.bm.faces.new(verts)
        self._assign_face_uv_and_ao(f, gvecs, mat_name, explicit_uvs=explicit_uvs, ao_values=ao_values)
        return f

    def add_box(
        self,
        x0: float, x1: float,
        y0: float, y1: float,
        z0: float, z1: float,
        mat: str,
        face_mats: dict[str, str] | None = None,
        ao: float = 0.95,
        face_ao: dict[str, float] | None = None,
        glass_front_uv: bool = False,
    ) -> None:
        if x1 <= x0 + 1e-6 or y1 <= y0 + 1e-6 or z1 <= z0 + 1e-6:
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
        vs = [self.bm.verts.new(g2b(p.x, p.y, p.z)) for p in pts]
        quads = [
            ("front",  (4, 5, 6, 7)),
            ("back",   (1, 0, 3, 2)),
            ("right",  (5, 1, 2, 6)),
            ("left",   (0, 4, 7, 3)),
            ("top",    (7, 6, 2, 3)),
            ("bottom", (0, 1, 5, 4)),
        ]
        for key, idxs in quads:
            m = fm.get(key, mat)
            uvs = ((0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)) if (glass_front_uv and key == "front") else None
            a = fa.get(key, ao)
            self.add_face([pts[i] for i in idxs], [vs[i] for i in idxs], m, explicit_uvs=uvs, ao_values=[a] * 4)

    def add_extruded_xz_profile(
        self,
        profile_xz: Sequence[tuple[float, float]],
        y0: float,
        y1: float,
        mat: str,
        cap_mat: str | None = None,
        ao: float = 0.95,
    ) -> None:
        n = len(profile_xz)
        assert n >= 3
        area2 = 0.0
        for i in range(n):
            ax, az = profile_xz[i][0], -profile_xz[i][1]
            bx, bz = profile_xz[(i + 1) % n][0], -profile_xz[(i + 1) % n][1]
            area2 += ax * bz - bx * az
        prof = list(profile_xz) if area2 > 0 else list(reversed(profile_xz))

        bot_pts = [Vector((p[0], y0, p[1])) for p in prof]
        top_pts = [Vector((p[0], y1, p[1])) for p in prof]
        bot_v = [self.bm.verts.new(g2b(p.x, p.y, p.z)) for p in bot_pts]
        top_v = [self.bm.verts.new(g2b(p.x, p.y, p.z)) for p in top_pts]

        cm = cap_mat or mat
        self.add_face(top_pts, top_v, cm, ao_values=[ao] * n)
        self.add_face(list(reversed(bot_pts)), list(reversed(bot_v)), cm, ao_values=[ao * 0.92] * n)
        for i in range(n):
            j = (i + 1) % n
            self.add_face([bot_pts[i], bot_pts[j], top_pts[j], top_pts[i]],
                          [bot_v[i], bot_v[j], top_v[j], top_v[i]], mat, ao_values=[ao] * 4)

    def add_extruded_yz_profile(
        self,
        profile_yz: Sequence[tuple[float, float]],
        x0: float,
        x1: float,
        mat: str,
        cap_mat: str | None = None,
        ao: float = 0.95,
    ) -> None:
        n = len(profile_yz)
        assert n >= 3
        area2 = 0.0
        for i in range(n):
            ay, az = profile_yz[i]
            by, bz = profile_yz[(i + 1) % n]
            area2 += ay * bz - by * az
        prof = list(profile_yz) if area2 > 0 else list(reversed(profile_yz))

        left_pts = [Vector((x0, p[0], p[1])) for p in prof]
        right_pts = [Vector((x1, p[0], p[1])) for p in prof]
        left_v = [self.bm.verts.new(g2b(p.x, p.y, p.z)) for p in left_pts]
        right_v = [self.bm.verts.new(g2b(p.x, p.y, p.z)) for p in right_pts]

        cm = cap_mat or mat
        self.add_face(right_pts, right_v, cm, ao_values=[ao] * n)
        self.add_face(list(reversed(left_pts)), list(reversed(left_v)), cm, ao_values=[ao] * n)
        for i in range(n):
            j = (i + 1) % n
            self.add_face([left_pts[i], left_pts[j], right_pts[j], right_pts[i]],
                          [left_v[i], left_v[j], right_v[j], right_v[i]], mat, ao_values=[ao] * 4)

    def add_trapezoid_rib(
        self,
        xc: float,
        y0: float,
        y1: float,
        z_base: float = -0.008,
        z_top: float = 0.036,
        half_base: float = 0.095,
        half_top: float = 0.048,
        mat: str = "wall_primary",
        ao: float = 0.96,
    ) -> None:
        prof = [
            (xc - half_base, z_base),
            (xc + half_base, z_base),
            (xc + half_top, z_top),
            (xc - half_top, z_top),
        ]
        self.add_extruded_xz_profile(prof, y0, y1, mat=mat, cap_mat=mat, ao=ao)

    def add_cylinder_y(
        self,
        xc: float,
        zc: float,
        y0: float,
        y1: float,
        radius: float,
        sides: int,
        mat: str,
        ao: float = 0.94,
    ) -> None:
        prof = [
            (xc + radius * math.cos(2.0 * math.pi * i / sides), zc - radius * math.sin(2.0 * math.pi * i / sides))
            for i in range(sides)
        ]
        self.add_extruded_xz_profile(prof, y0, y1, mat=mat, cap_mat=mat, ao=ao)

    def add_drip_flashing(
        self,
        x0: float,
        x1: float,
        y0: float = DADO_TOP_Y,
        y1: float = FLASH_TOP_Y,
        z_back: float = -0.008,
        z_wall: float = DADO_OUT_Z,
        z_lip: float = FLASH_OUT_Z,
        mat: str = "metal_galv",
        ao: float = 0.97,
    ) -> None:
        prof = [
            (y0, z_back),
            (y1, z_back),
            (y1, z_wall + 0.012),
            (y0 + 0.022, z_lip),
            (y0, z_lip),
        ]
        self.add_extruded_yz_profile(prof, x0, x1, mat=mat, ao=ao)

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
        va = [self.bm.verts.new(g2b(p.x, p.y, p.z)) for p in ring_a]
        vb = [self.bm.verts.new(g2b(p.x, p.y, p.z)) for p in ring_b]
        if (ring_b[1] - ring_b[0]).cross(ring_b[2] - ring_b[0]).dot(d) < 0:
            ring_a.reverse(); ring_b.reverse(); va.reverse(); vb.reverse()
        self.add_face(ring_b, vb, mat, ao_values=[ao] * 4)
        self.add_face(list(reversed(ring_a)), list(reversed(va)), mat, ao_values=[ao] * 4)
        for i in range(4):
            j = (i + 1) % 4
            self.add_face([ring_a[i], ring_a[j], ring_b[j], ring_b[i]], [va[i], va[j], vb[j], vb[i]], mat, ao_values=[ao] * 4)

    def add_ribbon_window(
        self,
        x0: float,
        x1: float,
        y0: float,
        y1: float,
        z_wall: float,
        z_glass: float,
        n_panes: int,
        mullion_w: float = 0.065,
        frame_t: float = 0.055,
        include_outer_lip: bool = True,
    ) -> None:
        """Recessed frosted industrial clerestory ribbon matching vissigen_110.jpg dark-mullioned openings."""
        if include_outer_lip:
            self.add_box(x0 - 0.02, x1 + 0.02, y0 - 0.015, y0 + 0.04, z_wall - 0.015, z_wall + 0.075, "metal_galv", ao=0.95)
            self.add_box(x0 - 0.02, x1 + 0.02, y1 - 0.04, y1 + 0.015, z_wall - 0.015, z_wall + 0.055, "metal_dark", ao=0.92)
        else:
            # Compact sill lip only (saves tris on balcony bay while keeping crisp shadow reading)
            self.add_box(x0 - 0.015, x1 + 0.015, y0 - 0.01, y0 + 0.04, z_glass - 0.02, z_wall + 0.068, "metal_galv", ao=0.94)

        # Recessed dark anodized perimeter liner
        self.add_box(x0, x1, y1 - frame_t, y1, z_glass - 0.02, z_wall - 0.008, "metal_dark", ao=0.68)
        self.add_box(x0, x0 + frame_t, y0, y1, z_glass - 0.02, z_wall - 0.008, "metal_dark", ao=0.72)
        self.add_box(x1 - frame_t, x1, y0, y1, z_glass - 0.02, z_wall - 0.008, "metal_dark", ao=0.72)

        ix0, ix1 = x0 + frame_t, x1 - frame_t
        iy0, iy1 = y0 + (0.04 if not include_outer_lip else 0.04), y1 - frame_t
        pane_w = (ix1 - ix0 - mullion_w * (n_panes - 1)) / n_panes

        for i in range(n_panes):
            px0 = ix0 + i * (pane_w + mullion_w)
            px1 = px0 + pane_w
            self.add_box(
                px0, px1, iy0, iy1, z_glass - 0.025, z_glass,
                mat="window_glass",
                face_mats={"back": "metal_dark", "left": "metal_dark", "right": "metal_dark", "top": "metal_dark", "bottom": "metal_dark"},
                ao=0.82, face_ao={"front": 0.90},
                glass_front_uv=True,
            )
            if i < n_panes - 1:
                self.add_box(px1, px1 + mullion_w, iy0 - 0.005, iy1 + 0.005, z_glass - 0.012, z_wall - 0.020, "metal_dark", ao=0.86)

    def add_core_wall_with_recess(
        self,
        openings: Sequence[tuple[float, float, float, float, float]],
        x0: float = -HALF_W,
        x1: float = HALF_W,
        y0: float = 0.0,
        y1: float = BAY_H,
        z_back: float = WALL_BACK_Z,
        z_front: float = 0.0,
        front_mat: str = "wall_primary",
        back_mat: str = "interior_plaster",
        side_mat: str = "wall_primary",
    ) -> None:
        if not openings:
            self.add_box(
                x0, x1, y0, y1, z_back, z_front,
                mat=side_mat, face_mats={"front": front_mat, "back": back_mat}, ao=0.95,
            )
            return

        xs = sorted({x0, x1, *[o[0] for o in openings], *[o[1] for o in openings]})
        ys = sorted({y0, y1, *[o[2] for o in openings], *[o[3] for o in openings]})

        def cell_depth(cx: float, cy: float) -> float | None:
            for ox0, ox1, oy0, oy1, rz in openings:
                if ox0 <= cx <= ox1 and oy0 <= cy <= oy1:
                    return rz
            return None

        for yi in range(len(ys) - 1):
            ya, yb = ys[yi], ys[yi + 1]
            if yb - ya < 1e-5:
                continue
            cy = 0.5 * (ya + yb)
            xi = 0
            while xi < len(xs) - 1:
                xa, xb = xs[xi], xs[xi + 1]
                rz = cell_depth(0.5 * (xa + xb), cy)
                xj = xi + 1
                while xj < len(xs) - 1:
                    if cell_depth(0.5 * (xs[xj] + xs[xj + 1]), cy) == rz:
                        xb = xs[xj + 1]
                        xj += 1
                    else:
                        break
                xi = xj
                if xb - xa < 1e-5:
                    continue
                zf = z_front if rz is None else rz
                if zf <= z_back + 0.01:
                    continue
                self.add_box(
                    xa, xb, ya, yb, z_back, zf,
                    mat=side_mat, face_mats={"front": front_mat, "back": back_mat},
                    ao=0.95 if rz is None else 0.62, face_ao={"back": 0.90},
                )

    def add_dado_and_flashing_strip(self, x0: float, x1: float) -> None:
        """Ground-floor 1.10 m concrete dado + folded galvanized drip flashing."""
        self.add_box(x0, x1, 0.00, 0.12, -0.008, DADO_OUT_Z + 0.010, "plinth_stone", ao=0.86)
        self.add_box(x0, x1, 0.12, DADO_TOP_Y, -0.008, DADO_OUT_Z, "concrete_slab", ao=0.94)
        self.add_drip_flashing(x0, x1, DADO_TOP_Y, FLASH_TOP_Y, -0.008, DADO_OUT_Z, FLASH_OUT_Z, "metal_galv")

    def finalize(self) -> bpy.types.Object:
        bmesh.ops.triangulate(self.bm, faces=self.bm.faces[:], quad_method="BEAUTY", ngon_method="EAR_CLIP")
        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()

        for mname in self.mat_names:
            mesh.materials.append(get_or_create_material(mname))

        if "COLOR_0" in mesh.color_attributes:
            mesh.color_attributes.active_color = mesh.color_attributes["COLOR_0"]

        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.collection.objects.link(obj)
        return obj


# ---------------------------------------------------------------------------
# The 7 Ronquoz Industrial Modular Kit Pieces
# ---------------------------------------------------------------------------
def build_ground_shop() -> bpy.types.Object:
    """5.0 x 4.0 m + 1.20 m sub-sill concrete skirt (Y in [-1.20, 4.00]).
    Matches vissigen_110.jpg: deep recessed SBB-blue sectional steel roller loading door +
    clean concrete/galvanized reveal + 1.10 m concrete dado + safety bumper jambs & bollards.
    Budget: 450-750 tris.
    """
    b = KitMeshBuilder("ronquoz_industrial_ground_shop")
    door_x0, door_x1 = -1.78, 1.78
    door_y1 = 3.40
    recess_z = -0.30

    # 1.20 m sub-sill concrete dado skirt for sloped terrain burial (Y in [-1.20, 0.00])
    b.add_box(
        -HALF_W, HALF_W, GROUND_SKIRT_Y, 0.0, WALL_BACK_Z, DADO_OUT_Z,
        mat="plinth_stone", face_mats={"back": "interior_plaster", "top": "concrete_slab"}, ao=0.80,
    )

    # Core structural wall with deep 3.56 m x 3.40 m loading-door opening
    b.add_core_wall_with_recess(
        openings=[(door_x0, door_x1, 0.0, door_y1, recess_z)],
        x0=-HALF_W, x1=HALF_W, y0=0.0, y1=BAY_H,
        z_back=WALL_BACK_Z, z_front=0.0,
    )

    # Flanking 1.10 m concrete dado & galvanized drip flashing
    b.add_dado_and_flashing_strip(-HALF_W, door_x0)
    b.add_dado_and_flashing_strip(door_x1, HALF_W)

    # Concrete threshold apron sill across loading door mouth
    b.add_box(door_x0 - 0.02, door_x1 + 0.02, 0.00, 0.055, recess_z, 0.14, "concrete_slab", ao=0.82)

    # Standing-seam trapezoidal ribs on flanking piers & lintel frieze
    for xc in RIB_CENTERS:
        if xc < door_x0 - 0.10 or xc > door_x1 + 0.10:
            b.add_trapezoid_rib(xc, FLASH_TOP_Y, BAY_H, mat="wall_primary")
        else:
            b.add_trapezoid_rib(xc, door_y1 + 0.14, BAY_H, mat="wall_primary")

    # Clean galvanized steel loading-door jamb trim & recessed roller tracks
    b.add_box(door_x0 - 0.075, door_x0 + 0.03, 0.05, door_y1 + 0.04, -0.008, 0.055, "metal_galv", ao=0.92)
    b.add_box(door_x1 - 0.03, door_x1 + 0.075, 0.05, door_y1 + 0.04, -0.008, 0.055, "metal_galv", ao=0.92)
    b.add_box(door_x0 + 0.01, door_x0 + 0.075, 0.05, door_y1 - 0.02, recess_z + 0.005, recess_z + 0.085, "metal_dark", ao=0.70)
    b.add_box(door_x1 - 0.075, door_x1 - 0.01, 0.05, door_y1 - 0.02, recess_z + 0.005, recess_z + 0.085, "metal_dark", ao=0.70)

    # Deep recessed SBB-blue sectional steel roller loading door (7 horizontal panels + subtle vision strip)
    dx0, dx1 = door_x0 + 0.075, door_x1 - 0.075
    n_panels = 7
    py_start, py_end = 0.085, door_y1 - 0.03
    gap = 0.018
    ph = (py_end - py_start - gap * (n_panels - 1)) / n_panels
    b.add_box(dx0, dx1, 0.05, 0.088, recess_z + 0.005, recess_z + 0.068, "metal_dark", ao=0.66)

    for i in range(n_panels):
        py0 = py_start + i * (ph + gap)
        py1 = py0 + ph
        if i == 4:
            rail_h = 0.085
            b.add_box(dx0, dx1, py0, py0 + rail_h, recess_z, recess_z + 0.060, "shutter_primary", ao=0.80)
            b.add_box(dx0, dx1, py1 - rail_h, py1, recess_z, recess_z + 0.060, "shutter_primary", ao=0.80)
            n_vp = 4
            st_w = 0.14
            vp_w = (dx1 - dx0 - st_w * (n_vp + 1)) / n_vp
            for v in range(n_vp):
                sx0 = dx0 + v * (vp_w + st_w)
                b.add_box(sx0, sx0 + st_w, py0 + rail_h, py1 - rail_h, recess_z, recess_z + 0.060, "shutter_primary", ao=0.80)
                gx0, gx1 = sx0 + st_w, sx0 + st_w + vp_w
                b.add_box(
                    gx0, gx1, py0 + rail_h, py1 - rail_h, recess_z, recess_z + 0.030,
                    mat="window_glass",
                    face_mats={"back": "metal_dark", "left": "metal_dark", "right": "metal_dark", "top": "metal_dark", "bottom": "metal_dark"},
                    ao=0.76, face_ao={"front": 0.88},
                    glass_front_uv=True,
                )
            b.add_box(dx1 - st_w, dx1, py0 + rail_h, py1 - rail_h, recess_z, recess_z + 0.060, "shutter_primary", ao=0.80)
        else:
            b.add_box(dx0, dx1, py0, py1, recess_z, recess_z + 0.060, "shutter_primary", ao=0.80)
            if i == 0:
                b.add_box(-0.26, 0.26, py0 + 0.14, py0 + 0.19, recess_z + 0.060, recess_z + 0.098, "metal_galv", ao=0.88)

    # Clean galvanized steel loading-header drip hood (matches Swiss industrial minimalism, no bright red stripe)
    hood_prof = [
        (door_y1 - 0.02, recess_z + 0.005),
        (door_y1 + 0.15, recess_z + 0.005),
        (door_y1 + 0.15, 0.03),
        (door_y1 + 0.11, 0.20),
        (door_y1 + 0.00, 0.20),
        (door_y1 - 0.02, 0.14),
    ]
    b.add_extruded_yz_profile(hood_prof, door_x0 - 0.10, door_x1 + 0.10, mat="metal_galv", ao=0.95)
    # Subtle dark anthracite rain-lip edge (reads crisply against grey cladding)
    b.add_box(door_x0 - 0.10, door_x1 + 0.10, door_y1 + 0.01, door_y1 + 0.08, 0.198, 0.218, "awning_primary", ao=0.92)

    # Safety bumper jambs & steel crash bollards (compact 6-sided prisms keep tris comfortable inside 450-750)
    for side in (-1.0, 1.0):
        jx_in = side * (door_x1 - 0.01)
        jx_out = side * (door_x1 + 0.16)
        bx0, bx1 = min(jx_in, jx_out), max(jx_in, jx_out)
        b.add_box(bx0, bx1, 0.00, 1.12, DADO_OUT_Z - 0.01, 0.15, "metal_dark", ao=0.86)
        b.add_box(bx0 - 0.01, bx1 + 0.01, 1.12, 1.18, 0.00, 0.165, "metal_galv", ao=0.94)
        b.add_cylinder_y(side * 2.16, 0.28, 0.00, 0.90, radius=0.095, sides=6, mat="metal_dark", ao=0.90)
        b.add_cylinder_y(side * 2.16, 0.28, 0.90, 0.96, radius=0.105, sides=6, mat="metal_galv", ao=0.96)

    return b.finalize()


def build_wall_window_a() -> bpy.types.Object:
    """5.0 x 4.0 m: continuous standing-seam corrugated steel cladding (NO clumsy upper-floor concrete dado!)
    + high frosted clerestory ribbon matching vissigen_110.jpg + dark mullions + horizontal girt seams.
    Budget: 350-600 tris.
    """
    b = KitMeshBuilder("ronquoz_industrial_wall_window_a")
    wx0, wx1 = -2.30, 2.30
    recess_z = -0.22

    b.add_core_wall_with_recess(
        openings=[(wx0, wx1, CLERESTORY_BOT_Y, CLERESTORY_TOP_Y, recess_z)],
        x0=-HALF_W, x1=HALF_W, y0=0.0, y1=BAY_H,
        z_back=WALL_BACK_Z, z_front=0.0,
    )

    # Bottom clean steel drip starter rail at floor line (ties seamlessly above ground dado or lower bay)
    b.add_box(-HALF_W, HALF_W, 0.00, 0.08, -0.008, 0.052, "metal_galv", ao=0.94)

    # Crisp horizontal galvanized girt / clerestory sill flashing (projects for grazing shadow line)
    sill_prof = [
        (GIRT_BOT_Y, -0.008),
        (GIRT_TOP_Y + 0.005, -0.008),
        (GIRT_TOP_Y + 0.005, 0.045),
        (GIRT_BOT_Y + 0.025, 0.095),
        (GIRT_BOT_Y, 0.095),
    ]
    b.add_extruded_yz_profile(sill_prof, -HALF_W, HALF_W, mat="metal_galv", ao=0.96)

    # Dark anodized lintel shadow strip above clerestory ribbon
    b.add_box(-HALF_W, HALF_W, CLERESTORY_TOP_Y, CLERESTORY_TOP_Y + 0.075, -0.008, 0.068, "metal_dark", ao=0.92)

    # 10 continuous vertical trapezoidal standing-seam steel ribs below and above clerestory ribbon
    # (directly echoes the vertical ribbed fascia band directly above the top ribbon in vissigen_110.jpg!)
    for xc in RIB_CENTERS:
        b.add_trapezoid_rib(xc, 0.08, GIRT_BOT_Y, mat="wall_primary")
        b.add_trapezoid_rib(xc, CLERESTORY_TOP_Y + 0.075, BAY_H, mat="wall_primary")

    # Recessed 6-pane frosted industrial clerestory window ribbon
    b.add_ribbon_window(
        wx0, wx1, CLERESTORY_BOT_Y, CLERESTORY_TOP_Y,
        z_wall=0.0, z_glass=recess_z + 0.045,
        n_panes=6, mullion_w=0.065, frame_t=0.055,
        include_outer_lip=False,
    )

    return b.finalize()


def build_wall_window_b() -> bpy.types.Object:
    """5.0 x 4.0 m: continuous corrugated steel cladding + full-height structural steel I-pilaster
    + recessed industrial intake vent louver with angled rain blades + conduit.
    Budget: 350-600 tris.
    """
    b = KitMeshBuilder("ronquoz_industrial_wall_window_b")
    vx0, vx1 = 0.56, 2.04
    vy0, vy1 = 2.66, 3.54
    recess_z = -0.20

    b.add_core_wall_with_recess(
        openings=[(vx0, vx1, vy0, vy1, recess_z)],
        x0=-HALF_W, x1=HALF_W, y0=0.0, y1=BAY_H,
        z_back=WALL_BACK_Z, z_front=0.0,
    )

    # Floor-line galvanized starter flashing + horizontal girt seam matching window_a
    b.add_box(-HALF_W, HALF_W, 0.00, 0.08, -0.008, 0.052, "metal_galv", ao=0.94)
    b.add_box(-HALF_W, HALF_W, GIRT_BOT_Y, GIRT_TOP_Y, -0.008, GIRT_OUT_Z, "metal_galv", ao=0.95)

    # Full-height structural steel I-pilaster at X=0.0 (SBB station steel flange aesthetic from sion_gare_cff.jpg)
    b.add_box(-0.15, 0.15, 0.08, BAY_H, -0.008, 0.045, "metal_dark", ao=0.86)
    b.add_box(-0.026, 0.026, 0.08, BAY_H, 0.045, 0.145, "metal_dark", ao=0.72)
    b.add_box(-0.15, 0.15, 0.08, BAY_H, 0.145, 0.175, "metal_dark", ao=0.94)
    # Bolted galvanized baseplate & top capital stiffener
    b.add_box(-0.20, 0.20, 0.00, 0.12, -0.008, 0.205, "metal_galv", ao=0.95)
    b.add_box(-0.18, 0.18, BAY_H - 0.10, BAY_H, -0.008, 0.192, "metal_galv", ao=0.96)
    b.add_box(-0.16, 0.16, GIRT_BOT_Y - 0.01, GIRT_TOP_Y + 0.01, 0.04, 0.15, "metal_galv", ao=0.90)

    # 10 trapezoidal ribs matching 0.50 m grid
    for xc in RIB_CENTERS:
        if abs(xc) < 0.30:
            continue
        b.add_trapezoid_rib(xc, 0.08, GIRT_BOT_Y, mat="wall_primary")
        if vx0 - 0.14 < xc < vx1 + 0.14:
            b.add_trapezoid_rib(xc, vy1 + 0.06, BAY_H, mat="wall_primary")
        else:
            b.add_trapezoid_rib(xc, GIRT_TOP_Y, BAY_H, mat="wall_primary")

    # Recessed industrial intake vent louver (dark plenum + flanged frame + weather hood + 7 tilted blades)
    b.add_box(vx0, vx1, vy0, vy1, recess_z, recess_z + 0.025, "metal_dark", ao=0.52)
    fw = 0.055
    b.add_box(vx0 - 0.02, vx1 + 0.02, vy0 - 0.01, vy0 + fw, recess_z, 0.075, "metal_galv", ao=0.94)
    b.add_box(vx0 - 0.02, vx0 + fw, vy0 + fw, vy1 - fw, recess_z, 0.058, "metal_galv", ao=0.92)
    b.add_box(vx1 - fw, vx1 + 0.02, vy0 + fw, vy1 - fw, recess_z, 0.058, "metal_galv", ao=0.92)
    hood_prof = [
        (vy1 - 0.04, recess_z),
        (vy1 + 0.07, recess_z),
        (vy1 + 0.07, 0.03),
        (vy1 - 0.01, 0.145),
        (vy1 - 0.04, 0.145),
    ]
    b.add_extruded_yz_profile(hood_prof, vx0 - 0.035, vx1 + 0.035, mat="metal_galv", ao=0.96)

    n_blades = 7
    by_start, by_end = vy0 + fw + 0.03, vy1 - fw - 0.02
    pitch = (by_end - by_start) / n_blades
    for i in range(n_blades):
        cy = by_start + (i + 0.5) * pitch
        blade_prof = [
            (cy + 0.032, recess_z + 0.035),
            (cy + 0.046, recess_z + 0.035),
            (cy - 0.018, 0.048),
            (cy - 0.032, 0.048),
        ]
        b.add_extruded_yz_profile(blade_prof, vx0 + fw + 0.005, vx1 - fw - 0.005, mat="metal_dark", ao=0.78)

    # Secondary galvanized electrical junction box & conduit drop on left flank
    b.add_box(-1.82, -1.52, 1.48, 1.92, -0.008, 0.11, "metal_galv", ao=0.94)
    b.add_box(-1.70, -1.64, 1.92, 3.30, 0.01, 0.065, "metal_dark", ao=0.88)
    b.add_box(-1.79, -1.55, 1.54, 1.86, 0.108, 0.125, "metal_dark", ao=0.85)

    return b.finalize()


def build_wall_balcony() -> bpy.types.Object:
    """5.0 x 4.0 m: exterior steel service catwalk + recessed fire-exit steel door + galvanized rain canopy
    & safety railing + right-flank clerestory pair. Cleanly tuned inside 550-850 tris!
    """
    b = KitMeshBuilder("ronquoz_industrial_wall_balcony")
    dx0, dx1 = -1.28, -0.14
    dy0, dy1 = 0.16, 2.34
    wx0, wx1 = 0.62, 2.26
    recess_d = -0.22
    recess_w = -0.22

    # Core wall with recessed fire-exit door + right clerestory window pair
    b.add_core_wall_with_recess(
        openings=[
            (dx0, dx1, dy0, dy1, recess_d),
            (wx0, wx1, CLERESTORY_BOT_Y, CLERESTORY_TOP_Y, recess_w),
        ],
        x0=-HALF_W, x1=HALF_W, y0=0.0, y1=BAY_H,
        z_back=WALL_BACK_Z, z_front=0.0,
    )

    # Floor-line galvanized starter rail & horizontal girt seam matching window_a/window_b
    b.add_box(-HALF_W, HALF_W, GIRT_BOT_Y, GIRT_TOP_Y, -0.008, GIRT_OUT_Z, "metal_galv", ao=0.95)

    # Trapezoidal cladding ribs aligned to 0.50 m grid (keep clean & skip ribs hidden inside door/canopy)
    for xc in RIB_CENTERS:
        if dx0 - 0.10 <= xc <= dx1 + 0.10:
            # Header rib above canopy only
            b.add_trapezoid_rib(xc, 2.75, BAY_H, mat="wall_primary")
        elif wx0 - 0.10 < xc < wx1 + 0.10:
            b.add_trapezoid_rib(xc, 0.08, GIRT_BOT_Y, mat="wall_primary")
            b.add_trapezoid_rib(xc, CLERESTORY_TOP_Y + 0.075, BAY_H, mat="wall_primary")
        else:
            b.add_trapezoid_rib(xc, 0.08, BAY_H, mat="wall_primary")

    # Right-flank clerestory window pair (matching dark lintel drip strip aligns 1:1 with wall_window_a)
    b.add_box(wx0 - 0.02, wx1 + 0.02, CLERESTORY_TOP_Y, CLERESTORY_TOP_Y + 0.075, -0.008, 0.068, "metal_dark", ao=0.92)
    b.add_ribbon_window(
        wx0, wx1, CLERESTORY_BOT_Y, CLERESTORY_TOP_Y,
        z_wall=0.0, z_glass=recess_w + 0.045,
        n_panes=2, mullion_w=0.065, frame_t=0.050,
        include_outer_lip=False,
    )

    # Recessed fire-exit steel door frame + threshold + deep SBB-blue steel leaf with vision lite
    b.add_box(dx0 - 0.03, dx0 + 0.05, dy0, dy1 + 0.04, recess_d, 0.040, "metal_dark", ao=0.82)
    b.add_box(dx1 - 0.05, dx1 + 0.03, dy0, dy1 + 0.04, recess_d, 0.040, "metal_dark", ao=0.82)
    b.add_box(dx0 - 0.03, dx1 + 0.03, dy1 - 0.05, dy1 + 0.04, recess_d, 0.040, "metal_dark", ao=0.82)
    b.add_box(dx0 - 0.03, dx1 + 0.03, dy0 - 0.02, dy0 + 0.04, recess_d, 0.060, "metal_galv", ao=0.88)

    lx0, lx1 = dx0 + 0.05, dx1 - 0.05
    ly0, ly1 = dy0 + 0.04, dy1 - 0.05
    gx0, gx1 = lx0 + 0.24, lx1 - 0.24
    gy0, gy1 = 1.48, 1.98
    b.add_box(lx0, lx1, ly0, gy0, recess_d, recess_d + 0.055, "shutter_primary", ao=0.78)
    b.add_box(lx0, lx1, gy1, ly1, recess_d, recess_d + 0.055, "shutter_primary", ao=0.78)
    b.add_box(lx0, gx0, gy0, gy1, recess_d, recess_d + 0.055, "shutter_primary", ao=0.78)
    b.add_box(gx1, lx1, gy0, gy1, recess_d, recess_d + 0.055, "shutter_primary", ao=0.78)
    b.add_box(
        gx0, gx1, gy0, gy1, recess_d, recess_d + 0.028,
        mat="window_glass",
        face_mats={"back": "metal_dark", "left": "metal_dark", "right": "metal_dark", "top": "metal_dark", "bottom": "metal_dark"},
        ao=0.78, face_ao={"front": 0.90},
        glass_front_uv=True,
    )
    # Galvanized horizontal panic push-bar (single crisp offset bar)
    b.add_box(lx0 + 0.08, lx1 - 0.08, 1.04, 1.09, recess_d + 0.055, recess_d + 0.115, "metal_galv", ao=0.92)

    # Exterior cantilevered steel service catwalk (strictly Y >= 0.00!)
    cx0, cx1 = -2.26, 2.26
    cz_out = 0.95
    # Unified structural steel deck box (dark steel underside/fascia + galvanized top grating deck!)
    b.add_box(
        cx0, cx1, 0.00, 0.16, 0.00, cz_out,
        mat="metal_dark",
        face_mats={"top": "metal_galv"},
        ao=0.86, face_ao={"top": 0.96, "bottom": 0.65},
    )
    # Galvanized front safety kickplate toe-board
    b.add_box(cx0, cx1, 0.16, 0.30, cz_out - 0.035, cz_out, "metal_galv", ao=0.94)

    # Safety railing (4 front stanchion posts + top handrail + mid knee-rail + side returns)
    for px in (-2.22, -0.74, 0.74, 2.22):
        b.add_box(px - 0.025, px + 0.025, 0.16, 1.24, cz_out - 0.055, cz_out - 0.005, "metal_dark", ao=0.94)
    b.add_box(cx0, cx1, 1.20, 1.255, cz_out - 0.064, cz_out, "metal_dark", ao=0.96)
    b.add_box(cx0, cx1, 0.72, 0.76, cz_out - 0.052, cz_out - 0.012, "metal_dark", ao=0.92)
    for sx0, sx1 in ((cx0, cx0 + 0.05), (cx1 - 0.05, cx1)):
        b.add_box(sx0, sx1, 1.20, 1.255, -0.008, cz_out - 0.064, "metal_dark", ao=0.94)
        b.add_box(sx0, sx1, 0.72, 0.76, -0.008, cz_out - 0.052, "metal_dark", ao=0.90)

    # Sloped galvanized steel rain canopy + muted steel-teal fascia + 2 tension tie-rods
    kx0, kx1 = dx0 - 0.34, dx1 + 0.34
    canopy_prof = [
        (2.58, -0.008),
        (2.68, -0.008),
        (2.54, 0.94),
        (2.47, 0.94),
        (2.47, 0.89),
    ]
    b.add_extruded_yz_profile(canopy_prof, kx0, kx1, mat="metal_galv", ao=0.96)
    b.add_box(kx0, kx1, 2.465, 2.555, 0.938, 0.965, "awning_primary", ao=0.94)
    for rx in (kx0 + 0.14, kx1 - 0.14):
        b.add_strut((rx, 3.22, 0.01), (rx, 2.54, 0.84), half_w=0.016, half_h=0.016, mat="metal_dark", ao=0.92)

    return b.finalize()


def build_wall_solid() -> bpy.types.Object:
    """5.0 x 4.0 m: blank corrugated steel bay with 1.10 m concrete dado & galvanized drip flashing.
    Budget: 80-180 tris (exact: 172 tris).
    """
    b = KitMeshBuilder("ronquoz_industrial_wall_solid")
    b.add_core_wall_with_recess(
        openings=[], x0=-HALF_W, x1=HALF_W, y0=0.0, y1=BAY_H,
        z_back=WALL_BACK_Z, z_front=0.0,
    )
    b.add_box(-HALF_W, HALF_W, 0.00, DADO_TOP_Y, -0.008, DADO_OUT_Z, "concrete_slab", ao=0.93)
    b.add_drip_flashing(-HALF_W, HALF_W, DADO_TOP_Y, FLASH_TOP_Y, -0.008, DADO_OUT_Z, FLASH_OUT_Z, "metal_galv")
    b.add_box(-HALF_W, HALF_W, GIRT_BOT_Y, GIRT_TOP_Y, -0.008, GIRT_OUT_Z, "metal_galv", ao=0.95)
    for xc in RIB_CENTERS:
        b.add_trapezoid_rib(xc, FLASH_TOP_Y, BAY_H, mat="wall_primary")

    return b.finalize()


def build_corner_pilaster() -> bpy.types.Object:
    """0.60 x 4.0 m: sleek folded galvanized steel corner flashing trim + concrete dado corner guard
    matching the razor-clean corner zinc trim of vissigen_110.jpg!
    Symmetric around corner vertex (X, Z in [-0.30, +0.30], Y in [0.00, 4.00]).
    Budget: 120-260 tris (exact: ~180 tris!).
    """
    b = KitMeshBuilder("ronquoz_industrial_corner_pilaster")
    c_in = 0.268

    # Lower concrete dado corner pier + upper wall_primary shaft
    b.add_box(-c_in, c_in, 0.00, DADO_TOP_Y, -c_in, c_in, "concrete_slab", ao=0.93)
    b.add_box(-c_in, c_in, DADO_TOP_Y, CORNER_H, -c_in, c_in, "wall_primary", ao=0.95)

    # Dark base collar (exact ±0.30 bounds)
    b.add_box(-CORNER_HALF, CORNER_HALF, 0.00, 0.14, -CORNER_HALF, CORNER_HALF, "plinth_stone", ao=0.84)

    # Continuous drip flashing wrap collar matching ground bay dado (Y=1.10..1.18)
    b.add_box(-CORNER_HALF, CORNER_HALF, DADO_TOP_Y, FLASH_TOP_Y, -CORNER_HALF, CORNER_HALF, "metal_galv", ao=0.96)

    # Clean top galvanized coping collar
    b.add_box(-CORNER_HALF, CORNER_HALF, CORNER_H - 0.10, CORNER_H, -CORNER_HALF, CORNER_HALF, "metal_galv", ao=0.97)

    # 4 sleek full-height corner angle guards (dark steel dado guard below 1.10, folded zinc flashing above!)
    # Single compact L-chamfer strip per corner reads crisp without looking like a cage!
    arm = 0.075
    for sx in (-1.0, 1.0):
        for sz in (-1.0, 1.0):
            xa, xb = sorted((sx * CORNER_HALF, sx * (CORNER_HALF - arm)))
            za, zb = sorted((sz * CORNER_HALF, sz * (CORNER_HALF - arm)))
            # Lower dark steel concrete corner guard
            b.add_box(xa, xb, 0.14, DADO_TOP_Y, za, zb, "metal_dark", ao=0.90)
            # Upper folded galvanized steel corner flashing strip
            b.add_box(xa, xb, FLASH_TOP_Y, CORNER_H - 0.10, za, zb, "metal_galv", ao=0.98)

    # Subtle mid-height galvanized tie band echoing girt seam
    b.add_box(-0.285, 0.285, GIRT_BOT_Y, GIRT_TOP_Y, -0.285, 0.285, "metal_galv", ao=0.95)

    return b.finalize()


def build_cornice_eave() -> bpy.types.Object:
    """5.0 x 0.85 m: galvanized box-gutter parapet coping + standing-seam vertical fascia ribs
    (directly echoing vissigen_110.jpg roofline fascia & sion_gare_cff.jpg station canopy!).
    Exact X in [-2.50, +2.50], Y in [0.00, +0.85], Z back at -0.45, overhang to +0.44.
    Budget: 140-300 tris.
    """
    b = KitMeshBuilder("ronquoz_industrial_cornice_eave")

    # Lower parapet backing wall (exact Z=0.00 front, Z=-0.45 interior_plaster rear)
    b.add_box(
        -HALF_W, HALF_W, 0.00, 0.56, WALL_BACK_Z, 0.00,
        mat="wall_primary", face_mats={"back": "interior_plaster"}, ao=0.94,
    )

    # 8 tight vertical standing-seam steel fascia ribs matching vissigen_110.jpg roofline band!
    for i in range(8):
        xc = -2.1875 + i * 0.625
        b.add_trapezoid_rib(xc, 0.00, 0.42, z_base=-0.008, z_top=0.040, half_base=0.085, half_top=0.042, mat="awning_primary")

    # Cantilevered galvanized steel box-gutter eave built from 3 convex closed solids
    # (real hollow U-channel visible from above/oblique; zero concave cap triangulation artifacts!)
    # 1) Bottom soffit / gutter floor slab (dark underside, galvanized trough floor)
    b.add_box(
        -HALF_W, HALF_W, 0.42, 0.55, -0.02, 0.41,
        mat="metal_galv", face_mats={"bottom": "metal_dark"}, ao=0.92, face_ao={"bottom": 0.62},
    )
    # 2) Outer front fascia wall (creates crisp gutter trough lip & drip edge out to Z=+0.44)
    b.add_box(-HALF_W, HALF_W, 0.55, 0.72, 0.35, 0.41, "metal_galv", ao=0.97)
    # 3) Inner rear gutter wall backing against parapet
    b.add_box(-HALF_W, HALF_W, 0.55, 0.74, -0.02, 0.14, "metal_galv", ao=0.95)

    # 3 exposed steel outrigger purlin brackets underneath eave (sion_gare_cff.jpg canopy!)
    for bx in (-1.65, 0.00, 1.65):
        br_prof = [
            (0.14, 0.00),
            (0.41, 0.00),
            (0.41, 0.37),
            (0.32, 0.37),
        ]
        b.add_extruded_yz_profile(br_prof, bx - 0.045, bx + 0.045, mat="metal_dark", ao=0.78)

    # Concrete parapet backing + overhanging folded galvanized parapet coping cap (Y=0.77..0.85)
    b.add_box(
        -HALF_W, HALF_W, 0.56, 0.77, WALL_BACK_Z, 0.04,
        mat="concrete_slab", face_mats={"back": "interior_plaster"}, ao=0.94,
    )
    b.add_box(-HALF_W, HALF_W, 0.77, EAVE_H, WALL_BACK_Z, 0.11, "metal_galv", ao=0.97)
    b.add_box(-HALF_W, HALF_W, 0.70, 0.755, 0.34, 0.44, "metal_galv", ao=0.98)

    # Standing-seam coping cleats along roof parapet edge
    for xc in (-2.00, -1.00, 0.00, 1.00, 2.00):
        b.add_box(xc - 0.025, xc + 0.025, 0.77, 0.848, -0.44, 0.105, "metal_dark", ao=0.92)

    return b.finalize()


BUILDERS = {
    "ronquoz_industrial_ground_shop": build_ground_shop,
    "ronquoz_industrial_wall_window_a": build_wall_window_a,
    "ronquoz_industrial_wall_window_b": build_wall_window_b,
    "ronquoz_industrial_wall_balcony": build_wall_balcony,
    "ronquoz_industrial_wall_solid": build_wall_solid,
    "ronquoz_industrial_corner_pilaster": build_corner_pilaster,
    "ronquoz_industrial_cornice_eave": build_cornice_eave,
}


def clear_scene() -> None:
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
        export_normals=True,
        export_texcoords=True,
        export_materials="EXPORT",
        export_vertex_color="ACTIVE",
    )


def render_assembled_preview(preview_dir: Path, out_dir: Path) -> None:
    """Assemble a 3x2 Ronquoz Industrial facade wall + corner pilasters + cornice eaves
    and render front, 3/4 oblique grazing-light, close-up detail, and rear views.
    """
    clear_scene()
    preview_dir.mkdir(parents=True, exist_ok=True)

    imported_templates: dict[str, bpy.types.Object] = {}
    for name in BUILDERS:
        glb_path = out_dir / f"{name}.glb"
        bpy.ops.import_scene.gltf(filepath=str(glb_path))
        obj = bpy.context.selected_objects[0]
        obj.name = f"tpl_{name}"
        imported_templates[name] = obj
        bpy.ops.object.select_all(action="DESELECT")

    def place(name: str, x: float, y: float, z: float = 0.0) -> bpy.types.Object:
        src = imported_templates[name]
        dup = src.copy()
        dup.data = src.data
        dup.location = g2b(x, y, z)
        bpy.context.collection.objects.link(dup)
        return dup

    xs = [-5.0, 0.0, 5.0]
    place("ronquoz_industrial_ground_shop", xs[0], 0.0)
    place("ronquoz_industrial_wall_solid", xs[1], 0.0)
    place("ronquoz_industrial_ground_shop", xs[2], 0.0)

    place("ronquoz_industrial_wall_window_a", xs[0], BAY_H)
    place("ronquoz_industrial_wall_balcony", xs[1], BAY_H)
    place("ronquoz_industrial_wall_window_b", xs[2], BAY_H)

    for x in xs:
        place("ronquoz_industrial_cornice_eave", x, BAY_H * 2.0)

    for ry in (0.0, BAY_H):
        place("ronquoz_industrial_corner_pilaster", -7.50, ry)
        place("ronquoz_industrial_corner_pilaster", 7.50, ry)

    for src in imported_templates.values():
        bpy.data.objects.remove(src, do_unlink=True)

    bpy.ops.mesh.primitive_plane_add(size=40.0, location=g2b(0.0, -0.005, 0.0))
    ground = bpy.context.active_object
    gmat = bpy.data.materials.new("preview_ground")
    gmat.use_nodes = True
    bsdf = gmat.node_tree.nodes.get("Principled BSDF")
    if bsdf:
        bsdf.inputs["Base Color"].default_value = (0.14, 0.14, 0.13, 1.0)
        bsdf.inputs["Roughness"].default_value = 0.92
    ground.data.materials.append(gmat)

    scene = bpy.context.scene
    world = bpy.data.worlds.new("RonquozWorld")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg:
        bg.inputs["Color"].default_value = (0.48, 0.56, 0.68, 1.0)
        bg.inputs["Strength"].default_value = 0.85

    sun_data = bpy.data.lights.new("SunKey", type="SUN")
    sun_data.energy = 3.8
    sun_data.color = (1.0, 0.95, 0.86)
    sun_data.angle = math.radians(1.5)
    sun_obj = bpy.data.objects.new("SunKey", sun_data)
    bpy.context.collection.objects.link(sun_obj)
    sun_obj.rotation_euler = (math.radians(52), math.radians(8), math.radians(-58))

    fill_data = bpy.data.lights.new("SunFill", type="SUN")
    fill_data.energy = 1.4
    fill_data.color = (0.78, 0.86, 1.0)
    fill_obj = bpy.data.objects.new("SunFill", fill_data)
    bpy.context.collection.objects.link(fill_obj)
    fill_obj.rotation_euler = (math.radians(55), 0.0, math.radians(150))

    scene.render.engine = "BLENDER_EEVEE"
    scene.render.image_settings.file_format = "PNG"
    scene.render.resolution_x = 1280
    scene.render.resolution_y = 800
    scene.view_settings.view_transform = "AgX"

    cam_data = bpy.data.cameras.new("PreviewCam")
    cam_obj = bpy.data.objects.new("PreviewCam", cam_data)
    bpy.context.collection.objects.link(cam_obj)
    scene.camera = cam_obj

    def aim_and_render(
        filename: str,
        pos_g: tuple[float, float, float],
        target_g: tuple[float, float, float],
        lens: float = 38.0,
        ortho_scale: float | None = None,
    ) -> None:
        p = g2b(*pos_g)
        t = g2b(*target_g)
        cam_obj.location = p
        cam_obj.rotation_euler = (t - p).normalized().to_track_quat("-Z", "Y").to_euler()
        if ortho_scale is not None:
            cam_data.type = "ORTHO"
            cam_data.ortho_scale = ortho_scale
        else:
            cam_data.type = "PERSP"
            cam_data.lens = lens
        cam_data.clip_start = 0.05
        cam_data.clip_end = 200.0
        scene.render.filepath = str(preview_dir / filename)
        bpy.ops.render.render(write_still=True)

    aim_and_render("ronquoz_facade_front.png", (0.0, 4.15, 22.0), (0.0, 4.15, 0.0), ortho_scale=17.2)
    aim_and_render("ronquoz_facade_oblique_left.png", (-14.5, 5.2, 13.5), (0.0, 4.0, 0.0), lens=36.0)
    aim_and_render("ronquoz_facade_oblique_right.png", (13.0, 4.6, 12.0), (1.0, 3.8, 0.0), lens=36.0)
    aim_and_render("ronquoz_closeup_catwalk_door.png", (-5.2, 4.4, 8.2), (-0.8, 3.8, 0.0), lens=42.0)
    aim_and_render("ronquoz_facade_rear.png", (-10.0, 5.5, -16.0), (0.0, 4.0, 0.0), lens=36.0)

    bpy.ops.wm.save_as_mainfile(filepath=str(preview_dir / "ronquoz_assembled_3x2.blend"))


def parse_args() -> argparse.Namespace:
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--out-dir", required=True, help="Output directory for .glb files")
    parser.add_argument("--preview-dir", default="", help="Optional scratch dir for renders & .blend assembly")
    return parser.parse_args(argv)


def main() -> int:
    args = parse_args()
    out_dir = Path(args.out_dir).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    for name, builder in BUILDERS.items():
        clear_scene()
        obj = builder()
        mesh = obj.data
        tri_count = sum(max(0, len(p.vertices) - 2) for p in mesh.polygons)
        out_path = out_dir / f"{name}.glb"
        export_glb(obj, out_path)
        print(f"BUILT {name}: tris={tri_count} mats={[m.name for m in mesh.materials]} -> {out_path}", flush=True)

    if args.preview_dir:
        render_assembled_preview(Path(args.preview_dir).resolve(), out_dir)
        print(f"RENDERED previews -> {Path(args.preview_dir).resolve()}", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
