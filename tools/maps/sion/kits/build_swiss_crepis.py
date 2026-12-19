"""Procedural Blender generator for Sion modular city Kit 2: swiss_crepis.

Authors 7 closed, outward-wound, metric-UV glTF 2.0 modules for Valais
residential crepis stucco blocks (Clavau & Suburban corridors):
  - swiss_crepis_ground_shop.glb       (2.50 x 3.10 m + 1.20 m sub-sill skirt)
  - swiss_crepis_wall_window_a.glb     (2.50 x 3.10 m, rolled-up store box)
  - swiss_crepis_wall_window_b.glb     (2.50 x 3.10 m, half-lowered store blind)
  - swiss_crepis_wall_balcony.glb      (2.50 x 3.10 m, cantilevered concrete slab)
  - swiss_crepis_wall_solid.glb        (2.50 x 3.10 m, blank crepis bay)
  - swiss_crepis_corner_pilaster.glb   (0.50 x 3.10 x 0.50 m, mitered corner bead)
  - swiss_crepis_cornice_eave.glb      (2.50 x 0.75 m, soffit + fascia + gutter)

Coordinate contract (glTF Y-up exported via export_yup=True):
  +X  right along wall  (X in [-W/2, +W/2], exact seam vertices)
  +Y  up                (Y in [0, H]; ground bay extends down to -1.20)
  +Z  outward street    (outer wall plane Z = 0, back wall Z = -0.45)

Blender authoring frame maps identically to glTF via R_x(-90 deg):
  X_bl = X_gltf,  Y_bl = -Z_gltf (so -Y_bl is outward street, +Y_bl is inward),
  Z_bl = Y_gltf (up).

Usage:
  blender --background --factory-startup \
    --python tools/maps/sion/kits/build_swiss_crepis.py -- \
    --out-dir assets/kits/sion/swiss_crepis \
    [--blend-dir <dir>] [--render-dir <dir>] [--only <piece>]
"""
from __future__ import annotations

import argparse
import math
import os
import sys
from pathlib import Path

import bmesh
import bpy
from mathutils import Matrix, Vector

# ---------------------------------------------------------------------------
# Semantic materials (exact names from sion-brokkr-kits-map.md Section 2.3)
# Colors are linear RGB tuned for authentic warm Swiss Valais crepis preview.
# ---------------------------------------------------------------------------
MATERIAL_SPECS = {
    "wall_primary":     ((0.755, 0.635, 0.525, 1.0), 0.00, 0.87),  # Warm Valais salmon-cream crepis (av_de_france.jpg)
    "shutter_primary":  ((0.095, 0.120, 0.150, 1.0), 0.20, 0.48),  # Anthracite blue-slate Swiss store slats
    "awning_primary":   ((0.390, 0.130, 0.095, 1.0), 0.00, 0.88),  # Terracotta canopy soffit accent
    "stone_trim":       ((0.500, 0.470, 0.425, 1.0), 0.02, 0.82),  # Slim warm Valais limestone sill
    "plinth_stone":     ((0.155, 0.142, 0.128, 1.0), 0.02, 0.90),  # Smooth dark tan-charcoal base plinth
    "concrete_slab":    ((0.285, 0.290, 0.295, 1.0), 0.04, 0.86),  # Poured concrete balcony/curb
    "window_glass":     ((0.020, 0.038, 0.062, 1.0), 0.12, 0.07),  # Dark reflective window glass
    "frame_light":      ((0.790, 0.778, 0.745, 1.0), 0.00, 0.46),  # Off-white casement/soffit
    "metal_dark":       ((0.045, 0.050, 0.058, 1.0), 0.78, 0.36),  # Anthracite steel railing/fascia/box
    "metal_galv":       ((0.390, 0.425, 0.465, 1.0), 0.82, 0.34),  # Galvanized zinc gutter/flashing
    "interior_plaster": ((0.547, 0.500, 0.428, 1.0), 0.00, 0.90),  # Interior back wall
}

BAY_W = 2.50
BAY_H = 3.10
WALL_D = 0.45
REVEAL_D = 0.18
GROUND_SKIRT_H = 1.20
EAVE_H = 0.75
PILASTER_W = 0.50


def get_or_create_material(name: str) -> bpy.types.Material:
    mat = bpy.data.materials.get(name)
    if mat is not None:
        return mat
    rgba, metallic, roughness = MATERIAL_SPECS[name]
    mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    mat.diffuse_color = rgba
    bsdf = next((n for n in mat.node_tree.nodes if n.type == "BSDF_PRINCIPLED"), None)
    if bsdf is not None:
        bsdf.inputs["Base Color"].default_value = rgba
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
    return mat


def _to_bl(x: float, y: float, z: float) -> Vector:
    """Convert glTF spec coordinates (X right, Y up, Z outward) to Blender (X right, Y inward, Z up)."""
    return Vector((x, -z, y))


def _ensure_outward_quad(pts: list[Vector], expected_normal: Vector) -> list[Vector]:
    n = (pts[1] - pts[0]).cross(pts[2] - pts[0])
    if n.length_squared < 1e-18:
        return pts
    if n.dot(expected_normal) < 0.0:
        return [pts[0], pts[3], pts[2], pts[1]]
    return pts


def _face_uv_frame(normal: Vector) -> tuple[Vector, Vector]:
    """Return a right-handed tangent/bitangent pair (T, B) such that (T x B) . N > 0.

    Guarantees positive signed UV area for every planar face (zero mirrored UVs).
    """
    n = normal.normalized()
    # Prefer world +Z (glTF +Y up) as vertical V axis on walls; +X as U on horizontal faces.
    if abs(n.z) < 0.85:
        b = Vector((0.0, 0.0, 1.0))
        b = (b - n * b.dot(n)).normalized()
        t = b.cross(n).normalized()
    else:
        t = Vector((1.0, 0.0, 0.0))
        t = (t - n * t.dot(n)).normalized()
        b = n.cross(t).normalized()
    # Ensure strict right-handedness with respect to n
    if t.cross(b).dot(n) < 0.0:
        t = -t
    return t, b


class MeshBuilder:
    """Accumulates closed, outward-wound 2-manifold solids with exact metric/pane UVs & AO."""

    def __init__(self, name: str):
        self.name = name
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        self.ao_layer = self.bm.loops.layers.float_color.new("Col")
        self.mat_names: list[str] = []
        self._mat_index: dict[str, int] = {}

    def mat_idx(self, name: str) -> int:
        if name not in self._mat_index:
            self._mat_index[name] = len(self.mat_names)
            self.mat_names.append(name)
        return self._mat_index[name]

    def _add_face(
        self,
        verts_bl: list[Vector],
        mat_name: str,
        uvs: list[tuple[float, float]] | None = None,
        ao: float | list[float] = 0.96,
        expected_normal_bl: Vector | None = None,
        uv_scale: float = 1.0,
    ) -> bmesh.types.BMFace:
        if len(verts_bl) >= 3 and expected_normal_bl is not None:
            n = (verts_bl[1] - verts_bl[0]).cross(verts_bl[2] - verts_bl[0])
            if n.dot(expected_normal_bl) < 0.0:
                verts_bl = list(reversed(verts_bl))
                if uvs is not None:
                    uvs = list(reversed(uvs))
                if isinstance(ao, list):
                    ao = list(reversed(ao))

        bm_verts = [self.bm.verts.new(v) for v in verts_bl]
        face = self.bm.faces.new(bm_verts)
        face.material_index = self.mat_idx(mat_name)
        face.smooth = False
        face.normal_update()

        if uvs is None:
            t, b = _face_uv_frame(face.normal)
            uvs = [(v.dot(t) * uv_scale, v.dot(b) * uv_scale) for v in verts_bl]

        # Enforce strictly positive UV winding on every face (zero uvMirroredTriangles)
        signed = 0.0
        for i in range(1, len(uvs) - 1):
            ax, ay = uvs[i][0] - uvs[0][0], uvs[i][1] - uvs[0][1]
            bx, by = uvs[i + 1][0] - uvs[0][0], uvs[i + 1][1] - uvs[0][1]
            signed += ax * by - ay * bx
        if signed < 0.0:
            # Flip U around centroid to preserve V-up while making Jacobian positive
            cu = sum(u for u, _ in uvs) / len(uvs)
            uvs = [(2.0 * cu - u, v) for u, v in uvs]

        aos = ao if isinstance(ao, list) else [ao] * len(verts_bl)
        for loop, uv, a in zip(face.loops, uvs, aos):
            loop[self.uv_layer].uv = uv
            loop[self.ao_layer] = (1.0, 1.0, max(0.0, min(1.0, a)), 1.0)
        return face

    def add_box(
        self,
        x0: float, x1: float,
        y0: float, y1: float,
        z0: float, z1: float,
        mat: str,
        face_mats: dict[str, str] | None = None,
        ao: float = 0.96,
        face_aos: dict[str, float] | None = None,
        skip_faces: set[str] | None = None,
        front_unit_uv: bool = False,
        uv_scale: float = 1.0,
    ) -> None:
        """Add an axis-aligned closed box in glTF coordinates (X right, Y up, Z outward).

        face keys: '+x', '-x', '+y', '-y', '+z', '-z'.
        When front_unit_uv=True, the '+z' face receives normalized [0,1]x[0,1] UV.
        """
        assert x1 > x0 and y1 > y0 and z1 > z0, f"Invalid box bounds: {(x0,x1,y0,y1,z0,z1)}"
        fm = face_mats or {}
        fa = face_aos or {}
        skip = skip_faces or set()

        # 8 corners in Blender space
        p = {}
        for ix, x in ((0, x0), (1, x1)):
            for iy, y in ((0, y0), (1, y1)):
                for iz, z in ((0, z0), (1, z1)):
                    p[(ix, iy, iz)] = _to_bl(x, y, z)

        quads = [
            ("+z", [p[(0, 0, 1)], p[(1, 0, 1)], p[(1, 1, 1)], p[(0, 1, 1)]], Vector((0.0, -1.0, 0.0))),
            ("-z", [p[(1, 0, 0)], p[(0, 0, 0)], p[(0, 1, 0)], p[(1, 1, 0)]], Vector((0.0, 1.0, 0.0))),
            ("+x", [p[(1, 0, 1)], p[(1, 0, 0)], p[(1, 1, 0)], p[(1, 1, 1)]], Vector((1.0, 0.0, 0.0))),
            ("-x", [p[(0, 0, 0)], p[(0, 0, 1)], p[(0, 1, 1)], p[(0, 1, 0)]], Vector((-1.0, 0.0, 0.0))),
            ("+y", [p[(0, 1, 1)], p[(1, 1, 1)], p[(1, 1, 0)], p[(0, 1, 0)]], Vector((0.0, 0.0, 1.0))),
            ("-y", [p[(0, 0, 0)], p[(1, 0, 0)], p[(1, 0, 1)], p[(0, 0, 1)]], Vector((0.0, 0.0, -1.0))),
        ]
        # Weld vertices of this box so it is one clean closed 2-manifold shell
        vert_map: dict[tuple[int, int, int], bmesh.types.BMVert] = {}
        for key, co in p.items():
            vert_map[key] = self.bm.verts.new(co)

        key_quads = [
            ("+z", [(0, 0, 1), (1, 0, 1), (1, 1, 1), (0, 1, 1)], Vector((0.0, -1.0, 0.0))),
            ("-z", [(1, 0, 0), (0, 0, 0), (0, 1, 0), (1, 1, 0)], Vector((0.0, 1.0, 0.0))),
            ("+x", [(1, 0, 1), (1, 0, 0), (1, 1, 0), (1, 1, 1)], Vector((1.0, 0.0, 0.0))),
            ("-x", [(0, 0, 0), (0, 0, 1), (0, 1, 1), (0, 1, 0)], Vector((-1.0, 0.0, 0.0))),
            ("+y", [(0, 1, 1), (1, 1, 1), (1, 1, 0), (0, 1, 0)], Vector((0.0, 0.0, 1.0))),
            ("-y", [(0, 0, 0), (1, 0, 0), (1, 0, 1), (0, 0, 1)], Vector((0.0, 0.0, -1.0))),
        ]
        for fk, keys, n_bl in key_quads:
            if fk in skip:
                continue
            fmat = fm.get(fk, mat)
            fao = fa.get(fk, ao)
            bm_vs = [vert_map[k] for k in keys]
            face = self.bm.faces.new(bm_vs)
            face.material_index = self.mat_idx(fmat)
            face.smooth = False
            face.normal_update()
            if face.normal.dot(n_bl) < 0.0:
                face.normal_flip()
                face.normal_update()
            if fk == "+z" and front_unit_uv:
                # Exact [0,1]x[0,1] per glass pane: bottom-left (0,0), bottom-right (1,0), top-right (1,1), top-left (0,1)
                uvs = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
            else:
                t, b = _face_uv_frame(face.normal)
                uvs = [(lp.vert.co.dot(t) * uv_scale, lp.vert.co.dot(b) * uv_scale) for lp in face.loops]
                signed = 0.0
                for i in range(1, len(uvs) - 1):
                    ax, ay = uvs[i][0] - uvs[0][0], uvs[i][1] - uvs[0][1]
                    bx, by = uvs[i + 1][0] - uvs[0][0], uvs[i + 1][1] - uvs[0][1]
                    signed += ax * by - ay * bx
                if signed < 0.0:
                    cu = sum(u for u, _ in uvs) / len(uvs)
                    uvs = [(2.0 * cu - u, v) for u, v in uvs]
            for lp, uv in zip(face.loops, uvs):
                lp[self.uv_layer].uv = uv
                lp[self.ao_layer] = (1.0, 1.0, max(0.0, min(1.0, fao)), 1.0)

    def add_prism_y(
        self,
        profile_xz: list[tuple[float, float]],
        y0: float, y1: float,
        mat: str,
        ao: float = 0.96,
        side_ao: float | None = None,
        cap_mats: dict[str, str] | None = None,
        uv_scale: float = 1.0,
    ) -> None:
        """Extrude a closed CCW 2D polygon in glTF (X, Z) vertically from y0 to y1."""
        assert len(profile_xz) >= 3 and y1 > y0
        # Ensure CCW in (X, Z) when viewed from +Y? Wait: in right-handed (X, Y, Z),
        # (X right, Z outward) -> Y is cross(Z, X), so CCW in (Z, X) / CW in (X, Z) gives +Y normal.
        # Compute signed area in (X, Z): make positive so bottom normal=-Y, top normal=+Y.
        area2 = sum(
            profile_xz[i][0] * profile_xz[(i + 1) % len(profile_xz)][1]
            - profile_xz[(i + 1) % len(profile_xz)][0] * profile_xz[i][1]
            for i in range(len(profile_xz))
        )
        pts = list(profile_xz)
        if area2 > 0:
            pts.reverse()  # Now CW in (X,Z) -> outward normal on side edges and +Y on top cap

        n = len(pts)
        bot = [self.bm.verts.new(_to_bl(x, y0, z)) for x, z in pts]
        top = [self.bm.verts.new(_to_bl(x, y1, z)) for x, z in pts]
        cm = cap_mats or {}

        def _assign(face, fmat, fao, expected_n):
            face.material_index = self.mat_idx(fmat)
            face.smooth = False
            face.normal_update()
            if face.normal.dot(expected_n) < 0.0:
                face.normal_flip()
                face.normal_update()
            t, b = _face_uv_frame(face.normal)
            uvs = [(lp.vert.co.dot(t) * uv_scale, lp.vert.co.dot(b) * uv_scale) for lp in face.loops]
            signed = 0.0
            for i in range(1, len(uvs) - 1):
                ax, ay = uvs[i][0] - uvs[0][0], uvs[i][1] - uvs[0][1]
                bx, by = uvs[i + 1][0] - uvs[0][0], uvs[i + 1][1] - uvs[0][1]
                signed += ax * by - ay * bx
            if signed < 0.0:
                cu = sum(u for u, _ in uvs) / len(uvs)
                uvs = [(2.0 * cu - u, v) for u, v in uvs]
            for lp, uv in zip(face.loops, uvs):
                lp[self.uv_layer].uv = uv
                lp[self.ao_layer] = (1.0, 1.0, max(0.0, min(1.0, fao)), 1.0)

        # Caps
        f_top = self.bm.faces.new(top)
        _assign(f_top, cm.get("+y", mat), ao, Vector((0.0, 0.0, 1.0)))
        f_bot = self.bm.faces.new(list(reversed(bot)))
        _assign(f_bot, cm.get("-y", mat), ao * 0.92, Vector((0.0, 0.0, -1.0)))

        # Sides
        sao = side_ao if side_ao is not None else ao
        for i in range(n):
            j = (i + 1) % n
            x0, z0 = pts[i]
            x1, z1 = pts[j]
            dx, dz = x1 - x0, z1 - z0
            # Outward normal for (0,0)->(0,1)->(1,1)->(1,0) (area2<0) in (X,Z): (-dz, 0, +dx) in glTF -> (-dz, -dx, 0) in Blender
            n_bl = Vector((-dz, -dx, 0.0)).normalized()
            f_side = self.bm.faces.new([bot[j], bot[i], top[i], top[j]])
            _assign(f_side, mat, sao, n_bl)

    def add_prism_x(
        self,
        profile_yz: list[tuple[float, float]],
        x0: float, x1: float,
        mat: str,
        ao: float = 0.96,
        cap_mats: dict[str, str] | None = None,
        uv_scale: float = 1.0,
    ) -> None:
        """Extrude a closed 2D polygon in glTF (Y, Z) horizontally from x0 to x1."""
        assert len(profile_yz) >= 3 and x1 > x0
        area2 = sum(
            profile_yz[i][0] * profile_yz[(i + 1) % len(profile_yz)][1]
            - profile_yz[(i + 1) % len(profile_yz)][0] * profile_yz[i][1]
            for i in range(len(profile_yz))
        )
        pts = list(profile_yz)
        if area2 < 0:
            pts.reverse()  # CCW in (Y,Z): Y x Z = +X

        n = len(pts)
        left = [self.bm.verts.new(_to_bl(x0, y, z)) for y, z in pts]
        right = [self.bm.verts.new(_to_bl(x1, y, z)) for y, z in pts]
        cm = cap_mats or {}

        def _assign(face, fmat, fao, expected_n):
            face.material_index = self.mat_idx(fmat)
            face.smooth = False
            face.normal_update()
            if face.normal.dot(expected_n) < 0.0:
                face.normal_flip()
                face.normal_update()
            t, b = _face_uv_frame(face.normal)
            uvs = [(lp.vert.co.dot(t) * uv_scale, lp.vert.co.dot(b) * uv_scale) for lp in face.loops]
            signed = 0.0
            for i in range(1, len(uvs) - 1):
                ax, ay = uvs[i][0] - uvs[0][0], uvs[i][1] - uvs[0][1]
                bx, by = uvs[i + 1][0] - uvs[0][0], uvs[i + 1][1] - uvs[0][1]
                signed += ax * by - ay * bx
            if signed < 0.0:
                cu = sum(u for u, _ in uvs) / len(uvs)
                uvs = [(2.0 * cu - u, v) for u, v in uvs]
            for lp, uv in zip(face.loops, uvs):
                lp[self.uv_layer].uv = uv
                lp[self.ao_layer] = (1.0, 1.0, max(0.0, min(1.0, fao)), 1.0)

        f_right = self.bm.faces.new(right)
        _assign(f_right, cm.get("+x", mat), ao, Vector((1.0, 0.0, 0.0)))
        f_left = self.bm.faces.new(list(reversed(left)))
        _assign(f_left, cm.get("-x", mat), ao, Vector((-1.0, 0.0, 0.0)))

        for i in range(n):
            j = (i + 1) % n
            y0, z0 = pts[i]
            y1, z1 = pts[j]
            dy, dz = y1 - y0, z1 - z0
            # Outward normal in glTF (0, +dz, -dy) -> Blender (0, +dy, +dz)
            n_bl = Vector((0.0, dy, dz)).normalized()
            f_side = self.bm.faces.new([left[i], left[j], right[j], right[i]])
            _assign(f_side, mat, ao, n_bl)

    def add_wall_with_opening(
        self,
        w: float,
        y_bot: float,
        y_top: float,
        wall_d: float,
        op_x0: float,
        op_x1: float,
        op_y0: float,
        op_y1: float,
        reveal_d: float,
        front_mat: str = "wall_primary",
        back_mat: str = "interior_plaster",
        reveal_mat: str | None = None,
        lower_band: tuple[float, str] | None = None,
    ) -> None:
        """Build a SINGLE closed 2-manifold wall shell with a recessed rectangular opening.

        Outer plane sits at Z = 0, interior back sits at Z = -wall_d, opening recess
        tunnel goes from Z = 0 to Z = -reveal_d (strictly < wall_d). Zero internal
        z-fighting faces, crisp outward-wound reveal jambs/sill/head.
        """
        rm = reveal_mat or front_mat
        hw = w * 0.5
        assert -hw < op_x0 < op_x1 < hw
        assert y_bot <= op_y0 < op_y1 <= y_top
        assert 0.0 < reveal_d < wall_d

        # Four outer surround slabs around opening, each closed except where flush?
        # Even cleaner: build as a true single manifold mesh by splitting X and Y cleanly
        # into a grid: cols = [-hw, op_x0, op_x1, hw], rows = [y_bot, op_y0, op_y1, y_top]
        # (Wait: if op_y0 == y_bot, skip bottom row!).
        xs = [-hw, op_x0, op_x1, hw]
        ys = [y_bot]
        if op_y0 > y_bot + 1e-6:
            ys.append(op_y0)
        ys.append(op_y1)
        if y_top > op_y1 + 1e-6:
            ys.append(y_top)

        # If lower_band=(band_y, band_mat) lies inside ys, split the row grid there for clean plinth band
        split_y = None
        if lower_band is not None:
            by, bmat = lower_band
            if y_bot + 1e-6 < by < y_top - 1e-6 and all(abs(by - y) > 1e-6 for y in ys):
                ys.append(by)
                ys.sort()
            split_y = (by, bmat)

        # Create vertices on outer plane (z=0), back plane (z=-wall_d), and recess back (z=-reveal_d)
        nx, ny = len(xs), len(ys)
        v_front: dict[tuple[int, int], bmesh.types.BMVert] = {}
        v_back: dict[tuple[int, int], bmesh.types.BMVert] = {}
        v_recess: dict[tuple[int, int], bmesh.types.BMVert] = {}

        def _is_opening_cell(ix: int, iy: int) -> bool:
            cx = 0.5 * (xs[ix] + xs[ix + 1])
            cy = 0.5 * (ys[iy] + ys[iy + 1])
            return op_x0 - 1e-6 <= cx <= op_x1 + 1e-6 and op_y0 - 1e-6 <= cy <= op_y1 + 1e-6

        def _cell_front_mat(iy: int) -> str:
            if split_y is not None:
                by, bmat = split_y
                cy = 0.5 * (ys[iy] + ys[iy + 1])
                if cy < by:
                    return bmat
            return front_mat

        def _get(d, key, x, y, z):
            if key not in d:
                d[key] = self.bm.verts.new(_to_bl(x, y, z))
            return d[key]

        def _emit(verts, fmat, fao, expected_n):
            f = self.bm.faces.new(verts)
            f.material_index = self.mat_idx(fmat)
            f.smooth = False
            f.normal_update()
            if f.normal.dot(expected_n) < 0.0:
                f.normal_flip()
                f.normal_update()
            t, b = _face_uv_frame(f.normal)
            uvs = [(lp.vert.co.dot(t), lp.vert.co.dot(b)) for lp in f.loops]
            signed = 0.0
            for i in range(1, len(uvs) - 1):
                ax, ay = uvs[i][0] - uvs[0][0], uvs[i][1] - uvs[0][1]
                bx, by = uvs[i + 1][0] - uvs[0][0], uvs[i + 1][1] - uvs[0][1]
                signed += ax * by - ay * bx
            if signed < 0.0:
                cu = sum(u for u, _ in uvs) / len(uvs)
                uvs = [(2.0 * cu - u, v) for u, v in uvs]
            for lp, uv in zip(f.loops, uvs):
                lp[self.uv_layer].uv = uv
                lp[self.ao_layer] = (1.0, 1.0, max(0.0, min(1.0, fao)), 1.0)

        for ix in range(nx - 1):
            for iy in range(ny - 1):
                fmat = _cell_front_mat(iy)
                # Back face always emitted (closed interior wall at Z = -wall_d)
                b00 = _get(v_back, (ix, iy), xs[ix], ys[iy], -wall_d)
                b10 = _get(v_back, (ix + 1, iy), xs[ix + 1], ys[iy], -wall_d)
                b11 = _get(v_back, (ix + 1, iy + 1), xs[ix + 1], ys[iy + 1], -wall_d)
                b01 = _get(v_back, (ix, iy + 1), xs[ix], ys[iy + 1], -wall_d)
                _emit([b10, b00, b01, b11], back_mat, 0.90, Vector((0.0, 1.0, 0.0)))

                if _is_opening_cell(ix, iy):
                    r00 = _get(v_recess, (ix, iy), xs[ix], ys[iy], -reveal_d)
                    r10 = _get(v_recess, (ix + 1, iy), xs[ix + 1], ys[iy], -reveal_d)
                    r11 = _get(v_recess, (ix + 1, iy + 1), xs[ix + 1], ys[iy + 1], -reveal_d)
                    r01 = _get(v_recess, (ix, iy + 1), xs[ix], ys[iy + 1], -reveal_d)
                    _emit([r00, r10, r11, r01], rm, 0.50, Vector((0.0, -1.0, 0.0)))
                else:
                    f00 = _get(v_front, (ix, iy), xs[ix], ys[iy], 0.0)
                    f10 = _get(v_front, (ix + 1, iy), xs[ix + 1], ys[iy], 0.0)
                    f11 = _get(v_front, (ix + 1, iy + 1), xs[ix + 1], ys[iy + 1], 0.0)
                    f01 = _get(v_front, (ix, iy + 1), xs[ix], ys[iy + 1], 0.0)
                    _emit([f00, f10, f11, f01], fmat, 0.97, Vector((0.0, -1.0, 0.0)))

        # Reveal jamb/sill/head walls around opening cells
        for ix in range(nx - 1):
            for iy in range(ny - 1):
                if not _is_opening_cell(ix, iy):
                    continue
                # Left jamb (-X neighbor is solid)
                if ix > 0 and not _is_opening_cell(ix - 1, iy):
                    f0 = v_front[(ix, iy)]
                    f1 = v_front[(ix, iy + 1)]
                    r0 = v_recess[(ix, iy)]
                    r1 = v_recess[(ix, iy + 1)]
                    _emit([r0, f0, f1, r1], rm, 0.62, Vector((1.0, 0.0, 0.0)))
                # Right jamb (+X neighbor is solid)
                if ix + 1 < nx - 1 and not _is_opening_cell(ix + 1, iy):
                    f0 = v_front[(ix + 1, iy)]
                    f1 = v_front[(ix + 1, iy + 1)]
                    r0 = v_recess[(ix + 1, iy)]
                    r1 = v_recess[(ix + 1, iy + 1)]
                    _emit([f0, r0, r1, f1], rm, 0.62, Vector((-1.0, 0.0, 0.0)))
                # Bottom sill (-Y neighbor is solid)
                if iy > 0 and not _is_opening_cell(ix, iy - 1):
                    f0 = v_front[(ix, iy)]
                    f1 = v_front[(ix + 1, iy)]
                    r0 = v_recess[(ix, iy)]
                    r1 = v_recess[(ix + 1, iy)]
                    _emit([r0, r1, f1, f0], rm, 0.66, Vector((0.0, 0.0, 1.0)))
                # Top head (+Y neighbor is solid)
                if iy + 1 < ny - 1 and not _is_opening_cell(ix, iy + 1):
                    f0 = v_front[(ix, iy + 1)]
                    f1 = v_front[(ix + 1, iy + 1)]
                    r0 = v_recess[(ix, iy + 1)]
                    r1 = v_recess[(ix + 1, iy + 1)]
                    _emit([f0, f1, r1, r0], rm, 0.56, Vector((0.0, 0.0, -1.0)))

        # Outer perimeter closure (X=-hw, X=+hw, Y=y_bot, Y=y_top)
        for iy in range(ny - 1):
            fmat = _cell_front_mat(iy)
            # Left edge X = -hw
            _emit(
                [v_back[(0, iy)], v_front[(0, iy)], v_front[(0, iy + 1)], v_back[(0, iy + 1)]],
                fmat, 0.90, Vector((-1.0, 0.0, 0.0)),
            )
            # Right edge X = +hw
            _emit(
                [v_front[(nx - 1, iy)], v_back[(nx - 1, iy)], v_back[(nx - 1, iy + 1)], v_front[(nx - 1, iy + 1)]],
                fmat, 0.90, Vector((1.0, 0.0, 0.0)),
            )
        for ix in range(nx - 1):
            # Top edge Y = y_top
            _emit(
                [v_front[(ix, ny - 1)], v_front[(ix + 1, ny - 1)], v_back[(ix + 1, ny - 1)], v_back[(ix, ny - 1)]],
                front_mat, 0.90, Vector((0.0, 0.0, 1.0)),
            )
            # Bottom edge Y = y_bot (connect to v_recess if opening hits y_bot)
            bmat = _cell_front_mat(0)
            if _is_opening_cell(ix, 0):
                _emit(
                    [v_back[(ix, 0)], v_back[(ix + 1, 0)], v_recess[(ix + 1, 0)], v_recess[(ix, 0)]],
                    bmat, 0.85, Vector((0.0, 0.0, -1.0)),
                )
            else:
                _emit(
                    [v_back[(ix, 0)], v_back[(ix + 1, 0)], v_front[(ix + 1, 0)], v_front[(ix, 0)]],
                    bmat, 0.85, Vector((0.0, 0.0, -1.0)),
                )

    def build_object(self) -> bpy.types.Object:
        bmesh.ops.triangulate(self.bm, faces=self.bm.faces[:], quad_method="SHORT_EDGE", ngon_method="BEAUTY")
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces[:])
        self.bm.normal_update()

        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()

        for mname in self.mat_names:
            mesh.materials.append(get_or_create_material(mname))

        mesh.polygons.foreach_set("use_smooth", [False] * len(mesh.polygons))
        # Ensure Col is active color attribute for glTF COLOR_0 export
        if "Col" in mesh.color_attributes:
            mesh.color_attributes.active_color = mesh.color_attributes["Col"]
            mesh.color_attributes.default_color_name = "Col"
        mesh.update()

        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.scene.collection.objects.link(obj)
        return obj


# ---------------------------------------------------------------------------
# Shared architectural helpers for Swiss crepis details
# ---------------------------------------------------------------------------
def _add_sloped_limestone_sill(
    mb: MeshBuilder,
    x0: float, x1: float,
    y_sill: float,
    reveal_d: float,
    proj: float = 0.055,
    thick_front: float = 0.050,
    thick_back: float = 0.066,
) -> None:
    """Slim Valais limestone window sill with rainwater wash and galvanized under-drip edge."""
    y_bot = y_sill - thick_front
    profile = [
        (y_bot, -reveal_d + 0.005),
        (y_bot, proj),
        (y_sill - 0.004, proj),
        (y_sill + (thick_back - thick_front), -reveal_d + 0.005),
    ]
    mb.add_prism_x(profile, x0, x1, "stone_trim", ao=0.92)
    # Razor-slim galvanized rainwater drip flashing tucked right under the outer sill lip
    mb.add_box(x0 + 0.004, x1 - 0.004, y_bot - 0.010, y_bot, proj - 0.018, proj - 0.002, "metal_galv", ao=0.80)


def _add_store_header_box(
    mb: MeshBuilder,
    op_x0: float, op_x1: float,
    op_y1: float,
    box_h: float = 0.105,
    show_retracted_slat: bool = True,
) -> None:
    """Sleek recessed Swiss store roller-shutter box matching Av. de France blocks."""
    # Recessed anthracite casing (sits neatly inside reveal, no chunky white lintel)
    mb.add_box(op_x0 + 0.002, op_x1 - 0.002, op_y1 - box_h, op_y1 - 0.002, -0.155, -0.052, "metal_dark", ao=0.62)
    # Razor-slim galvanized drip flashing right under the top stucco reveal edge
    mb.add_box(op_x0 + 0.002, op_x1 - 0.002, op_y1 - 0.018, op_y1 - 0.002, -0.052, 0.008, "metal_galv", ao=0.80)
    if show_retracted_slat:
        # Subtle retracted bottom edge of the store slats tucked under the casing
        mb.add_box(op_x0 + 0.024, op_x1 - 0.024, op_y1 - box_h - 0.022, op_y1 - box_h, -0.088, -0.058, "shutter_primary", ao=0.68)
        mb.add_box(op_x0 + 0.024, op_x1 - 0.024, op_y1 - box_h - 0.032, op_y1 - box_h - 0.022, -0.090, -0.054, "metal_dark", ao=0.64)


def _add_store_guide_rails(
    mb: MeshBuilder,
    op_x0: float, op_x1: float,
    y0: float, y1: float,
    z_rail_front: float = -0.052,
    z_rail_back: float = -0.088,
    rail_w: float = 0.024,
) -> None:
    """Slim anodized dark-metal vertical roller-shutter guide rails inside reveal jambs."""
    mb.add_box(op_x0 + 0.002, op_x0 + 0.002 + rail_w, y0, y1, z_rail_back, z_rail_front, "metal_dark", ao=0.66)
    mb.add_box(op_x1 - 0.002 - rail_w, op_x1 - 0.002, y0, y1, z_rail_back, z_rail_front, "metal_dark", ao=0.66)


def _add_double_casement(
    mb: MeshBuilder,
    op_x0: float, op_x1: float,
    op_y0: float, op_y1: float,
    z_frame_front: float = -0.116,
    z_frame_back: float = -0.178,
    frame_t: float = 0.052,
    mullion_w: float = 0.058,
    bottom_kick_h: float = 0.0,
    add_handles: bool = False,
) -> None:
    """Crisp off-white double-casement window/door with two individual [0,1]x[0,1] glass panes."""
    cx = 0.5 * (op_x0 + op_x1)
    # Outer frame members (inscribed tightly inside reveal)
    mb.add_box(op_x0 + 0.002, op_x1 - 0.002, op_y0 + 0.002, op_y0 + frame_t, z_frame_back, z_frame_front, "frame_light", ao=0.72)
    mb.add_box(op_x0 + 0.002, op_x1 - 0.002, op_y1 - frame_t, op_y1 - 0.002, z_frame_back, z_frame_front, "frame_light", ao=0.65)
    mb.add_box(op_x0 + 0.002, op_x0 + frame_t, op_y0 + frame_t, op_y1 - frame_t, z_frame_back, z_frame_front, "frame_light", ao=0.68)
    mb.add_box(op_x1 - frame_t, op_x1 - 0.002, op_y0 + frame_t, op_y1 - frame_t, z_frame_back, z_frame_front, "frame_light", ao=0.68)
    # Center vertical mullion (slightly proud of sashes for crisp shadow line)
    mb.add_box(cx - mullion_w * 0.5, cx + mullion_w * 0.5, op_y0 + frame_t, op_y1 - frame_t, z_frame_back, z_frame_front + 0.012, "frame_light", ao=0.76)

    # Inner sash frames & recessed glass panes (left & right)
    sash_t = 0.034
    z_sash_f = z_frame_front - 0.016
    z_sash_b = z_frame_back + 0.004
    glass_z0 = -0.174
    glass_z1 = -0.156

    for leaf_i, (sx0, sx1) in enumerate(((op_x0 + frame_t, cx - mullion_w * 0.5), (cx + mullion_w * 0.5, op_x1 - frame_t))):
        gy0 = op_y0 + frame_t + (bottom_kick_h if bottom_kick_h > 0 else sash_t)
        gy1 = op_y1 - frame_t - sash_t
        gx0 = sx0 + sash_t
        gx1 = sx1 - sash_t
        if bottom_kick_h > 0:
            mb.add_box(sx0, sx1, op_y0 + frame_t, op_y0 + frame_t + bottom_kick_h, z_sash_b, z_sash_f, "frame_light", ao=0.74)
        else:
            mb.add_box(sx0, sx1, op_y0 + frame_t, gy0, z_sash_b, z_sash_f, "frame_light", ao=0.74)
        mb.add_box(sx0, sx1, gy1, op_y1 - frame_t, z_sash_b, z_sash_f, "frame_light", ao=0.68)
        mb.add_box(sx0, gx0, gy0, gy1, z_sash_b, z_sash_f, "frame_light", ao=0.70)
        mb.add_box(gx1, sx1, gy0, gy1, z_sash_b, z_sash_f, "frame_light", ao=0.70)

        # Individual window_glass pane with exact normalized [0,1]x[0,1] UV on +Z face
        mb.add_box(gx0, gx1, gy0, gy1, glass_z0, glass_z1, "window_glass", ao=0.62, front_unit_uv=True)

        if add_handles:
            # Subtle bottom weatherbar drip nose on each casement sash
            mb.add_box(sx0 + 0.008, sx1 - 0.008, op_y0 + frame_t + 0.006, op_y0 + frame_t + 0.022, z_sash_f, z_sash_f + 0.012, "metal_galv", ao=0.80)
            # Subtle casement lever handle on right leaf (inside glass line)
            if leaf_i == 1:
                hy = 0.5 * (gy0 + gy1) - 0.08
                mb.add_box(sx0 + 0.008, sx0 + 0.026, hy - 0.032, hy + 0.032, z_sash_f, z_sash_f + 0.010, "metal_dark", ao=0.78)
                mb.add_box(sx0 + 0.012, sx0 + 0.022, hy - 0.068, hy + 0.006, z_sash_f + 0.010, z_sash_f + 0.022, "metal_dark", ao=0.84)


# ---------------------------------------------------------------------------
# Module 1: swiss_crepis_wall_solid  (2.50 x 3.10 m, target 80–180 tris)
# ---------------------------------------------------------------------------
def build_wall_solid() -> bpy.types.Object:
    mb = MeshBuilder("swiss_crepis_wall_solid")
    hw = BAY_W * 0.5
    # Main continuous smooth crepis bay (zero heavy floor stripes, matching av_de_france.jpg)
    mb.add_box(
        -hw, hw, 0.0, BAY_H, -WALL_D, 0.0,
        mat="wall_primary",
        face_mats={"-z": "interior_plaster"},
        ao=0.97,
        face_aos={"-z": 0.90},
    )
    # Razor-subtle stucco expansion-joint reveal strips (flush 4 mm relief, architectural calm)
    mb.add_box(-hw, hw, 0.0, 0.022, 0.0, 0.004, "wall_primary", ao=0.88)
    mb.add_box(-hw, hw, 3.078, 3.10, 0.0, 0.004, "wall_primary", ao=0.88)
    mb.add_box(-hw, -hw + 0.028, 0.022, 3.078, 0.0, 0.004, "wall_primary", ao=0.92)
    mb.add_box(hw - 0.028, hw, 0.022, 3.078, 0.0, 0.004, "wall_primary", ao=0.92)
    # Subtle sill/head datum control-joint bands (very shallow 4 mm stucco tooling)
    mb.add_box(-hw + 0.028, hw - 0.028, 0.835, 0.847, 0.0, 0.003, "wall_primary", ao=0.91)
    mb.add_box(-hw + 0.028, hw - 0.028, 2.375, 2.387, 0.0, 0.003, "wall_primary", ao=0.91)
    # Slim galvanized weep/control trim at lower base edge matching solid bay rhythm
    mb.add_box(-hw, hw, 0.022, 0.032, 0.0, 0.006, "stone_trim", ao=0.90)
    return mb.build_object()


# ---------------------------------------------------------------------------
# Module 2: swiss_crepis_wall_window_a  (2.50 x 3.10 m, target 350–600 tris)
# Crisp 18 cm stucco reveal, slim limestone sill, open double casement,
# sleek recessed dark Swiss store roller-shutter box & slim side guide rails.
# ---------------------------------------------------------------------------
def build_wall_window_a() -> bpy.types.Object:
    mb = MeshBuilder("swiss_crepis_wall_window_a")
    op_x0, op_x1 = -0.62, 0.62   # 1.24 m wide — sleeker Av. de France vertical ratio
    op_y0, op_y1 = 0.84, 2.38    # 1.54 m tall opening

    mb.add_wall_with_opening(
        BAY_W, 0.0, BAY_H, WALL_D,
        op_x0, op_x1, op_y0, op_y1, REVEAL_D,
        front_mat="wall_primary", back_mat="interior_plaster", reveal_mat="wall_primary",
    )
    # Slim Valais limestone sill (no heavy lintel, minimal side overhang!)
    _add_sloped_limestone_sill(mb, op_x0 - 0.030, op_x1 + 0.030, op_y0 + 0.004, REVEAL_D, proj=0.055)
    # Sleek recessed anthracite store housing box + drip flashing + retracted slat lip
    _add_store_header_box(mb, op_x0, op_x1, op_y1, box_h=0.105, show_retracted_slat=True)
    # Slim side guide rails inside jambs
    _add_store_guide_rails(mb, op_x0, op_x1, op_y0 + 0.006, op_y1 - 0.105)
    # Double casement window with subtle weatherbar & espagnolette handle
    _add_double_casement(mb, op_x0, op_x1, op_y0, op_y1 - 0.105, add_handles=True)
    return mb.build_object()


# ---------------------------------------------------------------------------
# Module 3: swiss_crepis_wall_window_b  (2.50 x 3.10 m, target 350–600 tris)
# Alternate window with half-lowered anthracite Swiss store horizontal slats.
# ---------------------------------------------------------------------------
def build_wall_window_b() -> bpy.types.Object:
    mb = MeshBuilder("swiss_crepis_wall_window_b")
    op_x0, op_x1 = -0.62, 0.62
    op_y0, op_y1 = 0.84, 2.38

    mb.add_wall_with_opening(
        BAY_W, 0.0, BAY_H, WALL_D,
        op_x0, op_x1, op_y0, op_y1, REVEAL_D,
        front_mat="wall_primary", back_mat="interior_plaster", reveal_mat="wall_primary",
    )
    _add_sloped_limestone_sill(mb, op_x0 - 0.030, op_x1 + 0.030, op_y0 + 0.004, REVEAL_D, proj=0.055)
    _add_store_header_box(mb, op_x0, op_x1, op_y1, box_h=0.105, show_retracted_slat=False)
    _add_store_guide_rails(mb, op_x0, op_x1, op_y0 + 0.006, op_y1 - 0.105)
    _add_double_casement(mb, op_x0, op_x1, op_y0, op_y1 - 0.105, add_handles=False)

    # Half-lowered anthracite Swiss store roller blind: 11 crisp angled horizontal slats
    slat_x0 = op_x0 + 0.024
    slat_x1 = op_x1 - 0.024
    blind_top = op_y1 - 0.108
    blind_bot = 1.48  # ~58% lowered — matches dark horizontal stores on av_de_france.jpg
    n_slats = 11
    step = (blind_top - blind_bot) / n_slats
    for i in range(n_slats):
        sy1 = blind_top - i * step
        sy0 = sy1 - step * 0.80  # crisp 20% air/shadow gap between slats
        prof = [
            (sy0, -0.054),
            (sy0, -0.072),
            (sy1, -0.084),
            (sy1, -0.066),
        ]
        mb.add_prism_x(prof, slat_x0, slat_x1, "shutter_primary", ao=0.72 - 0.01 * i)

    # Weighted bottom termination rail (lame finale) in dark metal
    mb.add_box(slat_x0 - 0.002, slat_x1 + 0.002, blind_bot - 0.028, blind_bot, -0.088, -0.048, "metal_dark", ao=0.64)
    return mb.build_object()


# ---------------------------------------------------------------------------
# Module 4: swiss_crepis_wall_balcony  (2.50 x 3.10 m, target 550–850 tris)
# Tall balcony door + cantilevered 0.95 m concrete slab with dark metal edge
# fascia + slim anthracite steel picket railing (matching av_de_france.jpg).
# ---------------------------------------------------------------------------
def build_wall_balcony() -> bpy.types.Object:
    mb = MeshBuilder("swiss_crepis_wall_balcony")
    op_x0, op_x1 = -0.62, 0.62
    op_y0, op_y1 = 0.14, 2.38

    mb.add_wall_with_opening(
        BAY_W, 0.0, BAY_H, WALL_D,
        op_x0, op_x1, op_y0, op_y1, REVEAL_D,
        front_mat="wall_primary", back_mat="interior_plaster", reveal_mat="wall_primary",
    )
    # Threshold sill flush onto cantilevered concrete slab
    mb.add_box(op_x0 - 0.02, op_x1 + 0.02, 0.135, 0.175, -REVEAL_D + 0.004, 0.032, "stone_trim", ao=0.80)
    # Sleek recessed store box & side rails
    _add_store_header_box(mb, op_x0, op_x1, op_y1, box_h=0.105, show_retracted_slat=True)
    _add_store_guide_rails(mb, op_x0, op_x1, 0.175, op_y1 - 0.105)
    # Tall French balcony double door with insulated bottom kick panel
    _add_double_casement(mb, op_x0, op_x1, 0.175, op_y1 - 0.105, bottom_kick_h=0.28, add_handles=False)
    # Door lever handle on right leaf
    mb.add_box(0.052, 0.138, 1.04, 1.066, -0.116, -0.082, "metal_dark", ao=0.82)

    # Cantilevered Swiss concrete balcony slab (0.95 m projection, sleek 0.14 m thickness)
    slab_w = 2.34
    sx0, sx1 = -slab_w * 0.5, slab_w * 0.5
    slab_d = 0.95
    slab_prof = [
        (0.00, 0.00),
        (0.014, slab_d),
        (0.14, slab_d),
        (0.14, 0.00),
    ]
    mb.add_prism_x(slab_prof, sx0, sx1, "concrete_slab", ao=0.92)
    # Clean dark-metal perimeter drip fascia band matching far-left av_de_france.jpg balconies
    mb.add_box(sx0 - 0.010, sx1 + 0.010, 0.082, 0.152, slab_d - 0.016, slab_d + 0.014, "metal_dark", ao=0.86)
    mb.add_box(sx0 - 0.012, sx0 + 0.012, 0.082, 0.152, 0.00, slab_d - 0.016, "metal_dark", ao=0.86)
    mb.add_box(sx1 - 0.012, sx1 + 0.012, 0.082, 0.152, 0.00, slab_d - 0.016, "metal_dark", ao=0.86)

    # Slim anthracite steel picket railing (SIA norm height ~1.02 m above slab top: Y=0.14..1.16)
    rx0, rx1 = sx0 + 0.055, sx1 - 0.055
    rz_f = slab_d - 0.055
    y_bot_rail = 0.245
    y_top_rail = 1.075
    y_handrail = 1.158

    mb.add_box(rx0 - 0.018, rx1 + 0.018, y_handrail - 0.020, y_handrail + 0.010, rz_f - 0.022, rz_f + 0.022, "metal_dark", ao=0.96)
    mb.add_box(rx0 + 0.014, rx1 - 0.014, y_top_rail - 0.013, y_top_rail + 0.013, rz_f - 0.013, rz_f + 0.013, "metal_dark", ao=0.93)
    mb.add_box(rx0 + 0.014, rx1 - 0.014, y_bot_rail - 0.013, y_bot_rail + 0.013, rz_f - 0.013, rz_f + 0.013, "metal_dark", ao=0.90)

    for rx in (rx0, rx1):
        mb.add_box(rx - 0.020, rx + 0.020, y_handrail - 0.020, y_handrail + 0.010, 0.0, rz_f - 0.022, "metal_dark", ao=0.94)
        mb.add_box(rx - 0.012, rx + 0.012, y_top_rail - 0.013, y_top_rail + 0.013, 0.0, rz_f - 0.013, "metal_dark", ao=0.90)
        mb.add_box(rx - 0.012, rx + 0.012, y_bot_rail - 0.013, y_bot_rail + 0.013, 0.0, rz_f - 0.013, "metal_dark", ao=0.88)

    post_h = y_handrail - 0.020
    for px in (rx0, rx1):
        mb.add_box(px - 0.017, px + 0.017, 0.14, post_h, rz_f - 0.017, rz_f + 0.017, "metal_dark", ao=0.92)
        mb.add_box(px - 0.017, px + 0.017, 0.14, post_h, 0.0, 0.034, "metal_dark", ao=0.84)

    n_front = 11
    for i in range(n_front):
        t = (i + 1) / (n_front + 1)
        px = rx0 + t * (rx1 - rx0)
        mb.add_box(px - 0.0085, px + 0.0085, y_bot_rail + 0.013, y_top_rail - 0.013, rz_f - 0.0085, rz_f + 0.0085, "metal_dark", ao=0.92)

    n_side = 4
    for rx in (rx0, rx1):
        for i in range(n_side):
            t = (i + 1) / (n_side + 1)
            pz = 0.034 + t * (rz_f - 0.051)
            mb.add_box(rx - 0.0085, rx + 0.0085, y_bot_rail + 0.013, y_top_rail - 0.013, pz - 0.0085, pz + 0.0085, "metal_dark", ao=0.90)

    return mb.build_object()


# ---------------------------------------------------------------------------
# Module 5: swiss_crepis_ground_shop  (2.50 x 3.10 m + 1.20 m skirt, 450–750 tris)
# Residential entry alcove + glazed door + transom + sleek flat dark canopy
# (recessed warm soffit insert) + basement lightwells + 1.20 m plinth skirt.
# ---------------------------------------------------------------------------
def build_ground_shop() -> bpy.types.Object:
    mb = MeshBuilder("swiss_crepis_ground_shop")
    hw = BAY_W * 0.5
    op_x0, op_x1 = -0.72, 0.72   # 1.44 m wide recessed residential entry
    op_y0, op_y1 = 0.0, 2.38
    entry_d = 0.28               # deeper entrance alcove than upper windows

    # Main wall from Y=-1.20 to Y=3.10 with sleek plinth_stone band up to Y=0.34
    mb.add_wall_with_opening(
        BAY_W, -GROUND_SKIRT_H, BAY_H, WALL_D,
        op_x0, op_x1, op_y0, op_y1, entry_d,
        front_mat="wall_primary", back_mat="interior_plaster", reveal_mat="concrete_slab",
        lower_band=(0.34, "plinth_stone"),
    )
    # Slim limestone water-table cap flanking the entry at Y=0.34
    mb.add_prism_x(
        [(0.320, 0.0), (0.320, 0.032), (0.352, 0.032), (0.378, 0.0)],
        -hw, op_x0, "stone_trim", ao=0.92,
    )
    mb.add_prism_x(
        [(0.320, 0.0), (0.320, 0.032), (0.352, 0.032), (0.378, 0.0)],
        op_x1, hw, "stone_trim", ao=0.92,
    )
    # Limestone entry threshold step & low landing apron
    mb.add_box(op_x0 - 0.14, op_x1 + 0.14, -0.14, 0.0, 0.0, 0.28, "stone_trim", ao=0.86)
    mb.add_box(op_x0, op_x1, -0.02, 0.06, -entry_d + 0.004, 0.04, "stone_trim", ao=0.80)

    # Glazed residential entry door + sidelight + transom window inside alcove
    z_f = -0.215
    z_b = -0.275
    ft = 0.055
    div_x = 0.24
    trans_y = 1.98

    mb.add_box(op_x0 + 0.003, op_x1 - 0.003, 0.06, 0.06 + ft, z_b, z_f, "frame_light", ao=0.68)
    mb.add_box(op_x0 + 0.003, op_x1 - 0.003, op_y1 - ft, op_y1 - 0.003, z_b, z_f, "frame_light", ao=0.60)
    mb.add_box(op_x0 + 0.003, op_x0 + ft, 0.06 + ft, op_y1 - ft, z_b, z_f, "frame_light", ao=0.62)
    mb.add_box(op_x1 - ft, op_x1 - 0.003, 0.06 + ft, op_y1 - ft, z_b, z_f, "frame_light", ao=0.62)
    mb.add_box(op_x0 + ft, op_x1 - ft, trans_y - 0.032, trans_y + 0.032, z_b, z_f + 0.01, "frame_light", ao=0.68)
    mb.add_box(div_x - 0.03, div_x + 0.03, 0.06 + ft, trans_y - 0.032, z_b, z_f + 0.01, "frame_light", ao=0.70)

    gz0, gz1 = -0.272, -0.254
    mb.add_box(op_x0 + ft, op_x1 - ft, trans_y + 0.032, op_y1 - ft, gz0, gz1, "window_glass", ao=0.58, front_unit_uv=True)
    # Main door leaf
    mb.add_box(op_x0 + ft, div_x - 0.03, 0.06 + ft, 0.42, z_b, z_f - 0.012, "metal_dark", ao=0.70)
    d_x0, d_x1 = op_x0 + ft + 0.065, div_x - 0.095
    d_y0, d_y1 = 0.42, trans_y - 0.115
    mb.add_box(op_x0 + ft, d_x0, 0.42, trans_y - 0.032, z_b, z_f - 0.012, "frame_light", ao=0.70)
    mb.add_box(d_x1, div_x - 0.03, 0.42, trans_y - 0.032, z_b, z_f - 0.012, "frame_light", ao=0.70)
    mb.add_box(d_x0, d_x1, d_y1, trans_y - 0.032, z_b, z_f - 0.012, "frame_light", ao=0.66)
    mb.add_box(d_x0, d_x1, d_y0, d_y1, gz0, gz1, "window_glass", ao=0.56, front_unit_uv=True)
    # Stainless steel vertical pull bar
    mb.add_box(div_x - 0.115, div_x - 0.088, 0.88, 1.38, z_f + 0.015, z_f + 0.042, "metal_galv", ao=0.88)
    mb.add_box(div_x - 0.112, div_x - 0.091, 0.92, 0.945, z_f - 0.012, z_f + 0.015, "metal_galv", ao=0.78)
    mb.add_box(div_x - 0.112, div_x - 0.091, 1.315, 1.34, z_f - 0.012, z_f + 0.015, "metal_galv", ao=0.78)

    # Sidelight mailbox panel + upper glazing
    mb.add_box(div_x + 0.03, op_x1 - ft, 0.06 + ft, 0.92, z_b, z_f - 0.010, "metal_galv", ao=0.74)
    for my in (0.36, 0.56, 0.76):
        mb.add_box(div_x + 0.055, op_x1 - ft - 0.025, my, my + 0.014, z_f - 0.010, z_f + 0.004, "metal_dark", ao=0.72)
    mb.add_box(div_x + 0.03, op_x1 - ft, 0.92, trans_y - 0.032, gz0, gz1, "window_glass", ao=0.58, front_unit_uv=True)

    # Sleek modern flat Swiss entry canopy (auvent) matching av_de_france.jpg dark fascia
    cx0, cx1 = -0.96, 0.96
    canopy_d = 0.86
    canopy_prof = [
        (2.47, 0.0),
        (2.44, canopy_d),
        (2.55, canopy_d),
        (2.59, 0.0),
    ]
    mb.add_prism_x(canopy_prof, cx0, cx1, "metal_dark", ao=0.90)
    # Recessed terracotta soffit accent panel tucked cleanly INSIDE the canopy frame
    mb.add_box(cx0 + 0.06, cx1 - 0.06, 2.428, 2.445, 0.04, canopy_d - 0.05, "awning_primary", ao=0.80)
    # Crisp galvanized front rainwater drip flashing lip
    mb.add_box(cx0 - 0.008, cx1 + 0.008, 2.525, 2.562, canopy_d - 0.012, canopy_d + 0.018, "metal_galv", ao=0.90)
    # Slim steel diagonal tension rods anchoring canopy to wall
    for tx in (cx0 + 0.09, cx1 - 0.09):
        mb.add_box(tx - 0.016, tx + 0.016, 2.53, 2.59, canopy_d - 0.14, canopy_d - 0.10, "metal_dark", ao=0.86)
        mb.add_box(tx - 0.016, tx + 0.016, 2.86, 2.93, 0.0, 0.038, "metal_dark", ao=0.84)
        bar_prof = [(2.55, canopy_d - 0.12), (2.575, canopy_d - 0.10), (2.905, 0.02), (2.88, 0.0)]
        mb.add_prism_x(bar_prof, tx - 0.010, tx + 0.010, "metal_dark", ao=0.86)

    # Recessed basement lightwell curb & steel grate in lower skirt (Y in [-0.82, -0.32])
    for lx0, lx1 in ((-1.08, -0.34), (0.34, 1.08)):
        mb.add_box(lx0, lx1, -0.82, -0.32, 0.0, 0.055, "concrete_slab", ao=0.84)
        mb.add_box(lx0 + 0.04, lx1 - 0.04, -0.76, -0.38, 0.055, 0.068, "metal_dark", ao=0.60)
        for i in range(3):
            gy = -0.70 + i * 0.13
            mb.add_box(lx0 + 0.04, lx1 - 0.04, gy, gy + 0.022, 0.068, 0.082, "metal_galv", ao=0.82)

    return mb.build_object()


# ---------------------------------------------------------------------------
# Module 6: swiss_crepis_corner_pilaster (0.50 x 3.10 x 0.50 m, 120–260 tris)
# Centered on corner vertex (X, Z in [-0.25, +0.25], Y in [0, 3.10]).
# Clean CONTINUOUS crepis stucco corner with sharp arris beads (no dark bands!).
# ---------------------------------------------------------------------------
def build_corner_pilaster() -> bpy.types.Object:
    mb = MeshBuilder("swiss_crepis_corner_pilaster")
    hp = PILASTER_W * 0.5  # 0.25
    ch = 0.028             # crisp modern Swiss plaster corner chamfer

    oct_prof = [
        (-hp + ch, -hp), (hp - ch, -hp),
        (hp, -hp + ch),  (hp, hp - ch),
        (hp - ch, hp),   (-hp + ch, hp),
        (-hp, hp - ch),  (-hp, -hp + ch),
    ]
    # Continuous warm stucco shaft cleanly bounded between thin cap plates (zero coplanar overlap)
    mb.add_prism_y(oct_prof, 0.022, BAY_H - 0.022, "wall_primary", ao=0.96, cap_mats={"+y": "stone_trim", "-y": "stone_trim"})

    # Razor-subtle vertical galvanized stucco arris corner beads between cap plates
    b = 0.012
    for sx in (-1.0, 1.0):
        for sz in (-1.0, 1.0):
            cx = sx * (hp - ch * 0.48)
            cz = sz * (hp - ch * 0.48)
            mb.add_box(cx - b, cx + b, 0.022, BAY_H - 0.022, cz - b, cz + b, "metal_galv", ao=0.90)

    # Flush subtle corner-cap stone trim plates (thin 0.022 m matching solid bay seam line)
    mb.add_prism_y(oct_prof, 0.0, 0.022, "stone_trim", ao=0.90)
    mb.add_prism_y(oct_prof, BAY_H - 0.022, BAY_H, "stone_trim", ao=0.90)

    # Subtle vertical plaster reveal shadow bead on each cardinal edge
    for sx in (-1.0, 1.0):
        mb.add_box(sx * hp - (0.008 if sx > 0 else 0.0), sx * hp + (0.0 if sx > 0 else 0.008), 0.022, BAY_H - 0.022, -0.006, 0.006, "stone_trim", ao=0.86)
    for sz in (-1.0, 1.0):
        mb.add_box(-0.006, 0.006, 0.022, BAY_H - 0.022, sz * hp - (0.008 if sz > 0 else 0.0), sz * hp + (0.0 if sz > 0 else 0.008), "stone_trim", ao=0.86)

    return mb.build_object()


# ---------------------------------------------------------------------------
# Module 7: swiss_crepis_cornice_eave (2.50 x 0.75 m, target 140–300 tris)
# Projecting residential eave soffit + dark fascia + half-round galvanized gutter.
# ---------------------------------------------------------------------------
def build_cornice_eave() -> bpy.types.Object:
    mb = MeshBuilder("swiss_crepis_cornice_eave")
    hw = BAY_W * 0.5

    mb.add_box(
        -hw, hw, 0.0, EAVE_H, -WALL_D, 0.0,
        mat="wall_primary",
        face_mats={"-z": "interior_plaster"},
        ao=0.94,
        face_aos={"-z": 0.90},
    )
    # Sleek frieze shadow flashing at wall-soffit junction
    mb.add_box(-hw, hw, 0.275, 0.30, 0.0, 0.020, "metal_galv", ao=0.84)

    # Clean projecting residential eave soffit (avant-toit) projecting +0.58 m outward
    soffit_prof = [
        (0.30, 0.0),
        (0.45, 0.58),
        (0.58, 0.58),
        (0.75, 0.0),
    ]
    mb.add_prism_x(soffit_prof, -hw, hw, "frame_light", ao=0.86)

    # Dark powder-coated metal fascia board along outer eaves edge
    fascia_prof = [
        (0.43, 0.58),
        (0.43, 0.618),
        (0.72, 0.618),
        (0.75, 0.58),
    ]
    mb.add_prism_x(fascia_prof, -hw, hw, "metal_dark", ao=0.92)

    # Real 3D half-round galvanized zinc gutter hanging at front of fascia
    gy_c = 0.555
    gz_c = 0.678
    gr = 0.056
    gutter_prof = [(gy_c + 0.032, gz_c - gr), (gy_c + 0.032, gz_c + gr)]
    for k in range(1, 6):
        ang = math.pi * (k / 6.0)
        gy = gy_c - gr * math.sin(ang) * 0.92
        gz = gz_c + gr * math.cos(ang)
        gutter_prof.append((gy, gz))
    mb.add_prism_x(gutter_prof, -hw, hw, "metal_galv", ao=0.94)

    for bx in (-0.85, 0.0, 0.85):
        mb.add_box(bx - 0.014, bx + 0.014, 0.475, 0.545, 0.618, 0.688, "metal_dark", ao=0.82)

    for rx in (-0.9375, -0.3125, 0.3125, 0.9375):
        rib_prof = [(0.285, 0.02), (0.435, 0.56), (0.455, 0.56), (0.305, 0.02)]
        mb.add_prism_x(rib_prof, rx - 0.018, rx + 0.018, "frame_light", ao=0.80)

    return mb.build_object()


BUILDERS = {
    "ground_shop": build_ground_shop,
    "wall_window_a": build_wall_window_a,
    "wall_window_b": build_wall_window_b,
    "wall_balcony": build_wall_balcony,
    "wall_solid": build_wall_solid,
    "corner_pilaster": build_corner_pilaster,
    "cornice_eave": build_cornice_eave,
}


def clear_scene() -> None:
    bpy.ops.wm.read_factory_settings(use_empty=True)


def export_glb(obj: bpy.types.Object, filepath: Path) -> None:
    bpy.ops.object.select_all(action="DESELECT")
    obj.select_set(True)
    bpy.context.view_layer.objects.active = obj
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


def build_and_render_assembly(out_dir: Path, render_dir: Path) -> None:
    """Assemble a 3x2 Swiss Crepis facade test wall (+ corner pilaster & eaves) and render inspection PNGs."""
    render_dir.mkdir(parents=True, exist_ok=True)
    clear_scene()

    # Load all 7 GLBs fresh so we visually verify the EXACT exported binaries!
    templates: dict[str, bpy.types.Object] = {}
    for key in BUILDERS:
        glb = out_dir / f"swiss_crepis_{key}.glb"
        before = set(bpy.data.objects)
        bpy.ops.import_scene.gltf(filepath=str(glb))
        imported = [o for o in (set(bpy.data.objects) - before) if o.type == "MESH"]
        if not imported:
            raise RuntimeError(f"No mesh imported from {glb}")
        templates[key] = imported[0]
        templates[key].hide_render = True
        templates[key].hide_viewport = True

    def place(key: str, x: float, y_gltf: float, z_gltf: float, rot_z_bl: float = 0.0, tag: str = ""):
        dup = templates[key].copy()
        dup.data = templates[key].data
        dup.name = f"{key}_{tag}"
        dup.hide_render = False
        dup.hide_viewport = False
        dup.location = _to_bl(x, y_gltf, z_gltf)
        dup.rotation_euler = (0.0, 0.0, rot_z_bl)
        bpy.context.scene.collection.objects.link(dup)
        return dup

    # Ground row (Y = 0): solid | ground_shop | solid
    place("wall_solid", -2.50, 0.0, 0.0, tag="g0")
    place("ground_shop", 0.00, 0.0, 0.0, tag="g1")
    place("wall_solid", 2.50, 0.0, 0.0, tag="g2")
    # 1st floor (Y = 3.10): window_a | balcony | window_b
    place("wall_window_a", -2.50, 3.10, 0.0, tag="f1_0")
    place("wall_balcony", 0.00, 3.10, 0.0, tag="f1_1")
    place("wall_window_b", 2.50, 3.10, 0.0, tag="f1_2")
    # 2nd floor (Y = 6.20): window_b | window_a | window_a
    place("wall_window_b", -2.50, 6.20, 0.0, tag="f2_0")
    place("wall_window_a", 0.00, 6.20, 0.0, tag="f2_1")
    place("wall_window_a", 2.50, 6.20, 0.0, tag="f2_2")
    # Cornice eaves along top (Y = 9.30)
    place("cornice_eave", -2.50, 9.30, 0.0, tag="e0")
    place("cornice_eave", 0.00, 9.30, 0.0, tag="e1")
    place("cornice_eave", 2.50, 9.30, 0.0, tag="e2")
    # Corner pilasters flanking left/right edges (X = ±3.75, outer face at Z = 0 -> center Z = -0.25)
    for row_i, ry in enumerate((0.0, 3.10, 6.20)):
        place("corner_pilaster", -3.75, ry, -0.25, tag=f"pl_{row_i}")
        place("corner_pilaster", 3.75, ry, -0.25, tag=f"pr_{row_i}")

    # Subtle matte ground reference strip to reveal ground_shop 1.20 m skirt burial line at Y=-0.45
    # (showing both skirt above grade & sloped drop readability)
    bpy.ops.mesh.primitive_plane_add(size=18.0, location=_to_bl(0.0, -0.14, 2.5))
    ground = bpy.context.active_object
    ground.name = "GroundRef"
    gmat = bpy.data.materials.new("ground_ref")
    gmat.use_nodes = True
    bsdf = next(n for n in gmat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
    bsdf.inputs["Base Color"].default_value = (0.19, 0.19, 0.18, 1.0)
    bsdf.inputs["Roughness"].default_value = 0.92
    ground.data.materials.append(gmat)

    # Warm Valais alpine daylight rig
    scene = bpy.context.scene
    scene.world = bpy.data.worlds.new("ValaisSky")
    scene.world.use_nodes = True
    bg = next(n for n in scene.world.node_tree.nodes if n.type == "BACKGROUND")
    bg.inputs["Color"].default_value = (0.58, 0.68, 0.85, 1.0)
    bg.inputs["Strength"].default_value = 0.75

    sun_data = bpy.data.lights.new("SunKey", type="SUN")
    sun_data.energy = 3.8
    sun_data.color = (1.0, 0.95, 0.86)
    sun_data.angle = math.radians(1.5)
    sun_obj = bpy.data.objects.new("SunKey", sun_data)
    scene.collection.objects.link(sun_obj)
    # Raking oblique sun from front-left-above to carve reveal shadows & slats clearly
    sun_obj.rotation_euler = (math.radians(52.0), math.radians(0.0), math.radians(-42.0))

    fill_data = bpy.data.lights.new("SunBack", type="SUN")
    fill_data.energy = 1.4
    fill_data.color = (0.85, 0.90, 1.0)
    fill_obj = bpy.data.objects.new("SunBack", fill_data)
    scene.collection.objects.link(fill_obj)
    fill_obj.rotation_euler = (math.radians(60.0), 0.0, math.radians(145.0))

    cam_data = bpy.data.cameras.new("Cam")
    cam_data.lens = 42.0
    cam_obj = bpy.data.objects.new("Cam", cam_data)
    scene.collection.objects.link(cam_obj)
    scene.camera = cam_obj

    scene.render.engine = "BLENDER_EEVEE"
    scene.render.resolution_x = 1280
    scene.render.resolution_y = 960
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"

    def aim(loc_gltf: tuple[float, float, float], tgt_gltf: tuple[float, float, float], filename: str, lens: float = 40.0):
        cam_data.lens = lens
        loc = _to_bl(*loc_gltf)
        tgt = _to_bl(*tgt_gltf)
        cam_obj.location = loc
        direction = (tgt - loc).normalized()
        cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
        scene.render.filepath = str(render_dir / filename)
        bpy.ops.render.render(write_still=True)

    # 1. Straight-on front elevation (full height incl. cornice_eave + gutter)
    aim((0.0, 5.0, 18.8), (0.0, 4.95, 0.0), "assembly_front.png", lens=40.0)
    # 2. 3/4 oblique grazing light (shows reveal depth, store slats, balcony cantilever, eave gutter)
    aim((11.6, 4.2, 13.0), (0.0, 4.9, 0.0), "assembly_oblique.png", lens=38.0)
    # 3. Close-up on balcony + window_b store slats + ground_shop entry canopy
    aim((4.2, 2.8, 5.2), (0.6, 3.3, 0.0), "assembly_closeup.png", lens=42.0)
    # 4. Eave close-up (soffit, dark fascia, half-round galvanized gutter & brackets)
    aim((3.2, 8.2, 4.4), (0.0, 9.7, 0.35), "assembly_eave_closeup.png", lens=42.0)
    # Also save a crisp ground_shop skirt-exposed closeup to verify lightwells & burial skirt
    ground.location = _to_bl(0.0, -0.78, 2.5)
    aim((-2.4, 0.9, 5.4), (0.0, 0.7, 0.0), "assembly_ground_skirt.png", lens=40.0)
    # 4. Rear interior wall view (confirms watertight closed interior_plaster backing)
    ground.hide_render = True
    aim((-6.0, 4.2, -13.0), (0.0, 4.2, -0.45), "assembly_rear.png", lens=40.0)


def main() -> int:
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    parser = argparse.ArgumentParser()
    parser.add_argument("--out-dir", required=True)
    parser.add_argument("--blend-dir", default="")
    parser.add_argument("--render-dir", default="")
    parser.add_argument("--only", default="")
    args = parser.parse_args(argv)

    out_dir = Path(args.out_dir).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)
    blend_dir = Path(args.blend_dir).resolve() if args.blend_dir else None
    if blend_dir:
        blend_dir.mkdir(parents=True, exist_ok=True)

    keys = [k for k in BUILDERS if (not args.only or k == args.only)]
    if not keys:
        raise SystemExit(f"Unknown --only piece: {args.only}")

    for key in keys:
        clear_scene()
        obj = BUILDERS[key]()
        glb_path = out_dir / f"swiss_crepis_{key}.glb"
        export_glb(obj, glb_path)
        if blend_dir:
            bpy.ops.wm.save_as_mainfile(filepath=str(blend_dir / f"swiss_crepis_{key}.blend"))
        print(f"BUILT {glb_path.name} polys={len(obj.data.polygons)} verts={len(obj.data.vertices)}", flush=True)

    if args.render_dir:
        build_and_render_assembly(out_dir, Path(args.render_dir).resolve())
        print(f"RENDERED assembly to {args.render_dir}", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
