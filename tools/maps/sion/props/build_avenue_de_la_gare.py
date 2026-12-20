"""Deterministic Blender 5.3.1 generator for Sion Zone 1: Gare de Sion / Place de la Gare.

Generates 5 watertight, closed 2-manifold glTF 2.0 (.glb) props with doubleSided=false,
metric TEXCOORD_0 UVs (1 UV = 1 m), and exact SionCuratedPropsRenderer.cs semantic
material names into:
  assets/kits/sion/props/avenue_de_la_gare/*.glb

Also samples & validates 25-40 grounded placements strictly inside:
  wx=[-280, -20], wz=[310, 520]
against streets_sion.rstr (SIDEWALK / PLAZA decks only), city_*.rcga (zero building
overlaps), and props_sion.rdpr (zero prop stacking), writing:
  assets/kits/sion/props/avenue_de_la_gare/placements.json

Optionally renders a labeled 5-prop Cycles contact sheet PNG (--sheet <path>).

Visual references matched:
  - gare_de_sion_tracks_platforms.jpg   (wx=-230.21, wz=499.54)
  - downtown_sion_carpostal_street.jpg  (wx=-40.02,  wz=330.42)

Usage:
  blender --background --factory-startup --python tools/maps/sion/props/build_avenue_de_la_gare.py -- \
      --out-dir assets/kits/sion/props/avenue_de_la_gare \
      --sheet <contact_sheet.png>
"""
from __future__ import annotations

import argparse
import json
import math
import pathlib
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
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "avenue_de_la_gare"

# Zone 1 strict ownership bounds
ZONE_X_MIN, ZONE_X_MAX = -280.0, -20.0
ZONE_Z_MIN, ZONE_Z_MAX = 310.0, 520.0
MAX_TOTAL_GLB_BYTES = int(2.5 * 1024 * 1024)

# ---------------------------------------------------------------------------
# Exact SionCuratedPropsRenderer.cs semantic PBR material palette
# Format: name -> (sRGB (r, g, b), metallic, roughness, emissive_srgb_or_None, em_strength)
# ---------------------------------------------------------------------------
MATERIAL_SPECS: dict[
    str, tuple[tuple[float, float, float], float, float, tuple[float, float, float] | None, float]
] = {
    "metal_dark":       ((0.18, 0.19, 0.21), 0.72, 0.40, None, 0.0),
    "metal_galv":       ((0.72, 0.75, 0.78), 0.84, 0.30, None, 0.0),
    "cast_iron":        ((0.26, 0.24, 0.23), 0.76, 0.56, None, 0.0),
    "bronze_patina":    ((0.36, 0.20, 0.12), 0.58, 0.62, None, 0.0),  # Rusted weathered I-beam steel
    "window_glass":     ((0.52, 0.68, 0.76), 0.08, 0.08, None, 0.0),
    "display_dark":     ((0.08, 0.10, 0.13), 0.22, 0.18, None, 0.0),
    "timber_warm":      ((0.58, 0.42, 0.26), 0.00, 0.78, None, 0.0),
    "concrete_slab":    ((0.64, 0.62, 0.58), 0.02, 0.86, None, 0.0),
    "plinth_stone":     ((0.46, 0.44, 0.41), 0.02, 0.88, None, 0.0),
    "stone_trim":       ((0.72, 0.69, 0.64), 0.02, 0.84, None, 0.0),
    "swiss_blue":       ((0.07, 0.32, 0.68), 0.06, 0.38, None, 0.0),
    "swiss_red":        ((0.80, 0.11, 0.11), 0.04, 0.38, None, 0.0),
    "swiss_yellow":     ((0.96, 0.78, 0.06), 0.04, 0.36, None, 0.0),
    "transit_yellow":   ((0.95, 0.76, 0.14), 0.08, 0.34, None, 0.0),
    "marker_orange":    ((0.92, 0.34, 0.04), 0.06, 0.38, None, 0.0),
    "reflective_white": ((0.90, 0.90, 0.88), 0.10, 0.28, None, 0.0),
    "frame_light":      ((0.82, 0.81, 0.78), 0.06, 0.46, None, 0.0),
    "lamp_emissive":    ((0.96, 0.90, 0.72), 0.00, 0.24, (1.00, 0.88, 0.64), 1.4),
}


def srgb_to_linear(c: float) -> float:
    return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4


def g2b(p: Sequence[float] | Vector) -> Vector:
    """glTF right-handed Y-up (x, y, z) -> Blender Z-up (x, -z, y)."""
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def make_transform_gltf(
    pos: Sequence[float] = (0.0, 0.0, 0.0),
    rot_xyz_deg: Sequence[float] = (0.0, 0.0, 0.0),
    scale: Sequence[float] = (1.0, 1.0, 1.0),
) -> Matrix:
    """Builds a 4x4 transform matrix in glTF Y-up space."""
    e = Euler(
        (
            math.radians(rot_xyz_deg[0]),
            math.radians(rot_xyz_deg[1]),
            math.radians(rot_xyz_deg[2]),
        ),
        "XYZ",
    )
    m_rot = e.to_matrix().to_4x4()
    m_scl = Matrix.Diagonal((float(scale[0]), float(scale[1]), float(scale[2]), 1.0))
    m_trn = Matrix.Translation(Vector((float(pos[0]), float(pos[1]), float(pos[2]))))
    return m_trn @ m_rot @ m_scl


def ensure_materials() -> dict[str, bpy.types.Material]:
    mats: dict[str, bpy.types.Material] = {}
    for name, (srgb, metal, rough, em_srgb, em_str) in MATERIAL_SPECS.items():
        mat = bpy.data.materials.get(name)
        if mat is None:
            mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        nt = mat.node_tree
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
                bsdf.inputs["Alpha"].default_value = 0.36
            if "Transmission Weight" in bsdf.inputs:
                bsdf.inputs["Transmission Weight"].default_value = 0.55
            if "Specular IOR Level" in bsdf.inputs:
                bsdf.inputs["Specular IOR Level"].default_value = 0.85

        mat.use_backface_culling = True
        mats[name] = mat
    return mats


# ---------------------------------------------------------------------------
# Strict Closed 2-Manifold Prop Builder (glTF Y-up space)
# ---------------------------------------------------------------------------
class SolidBuilder:
    """Accumulates strictly closed, outward-wound 2-manifold solids with metric UVs."""

    def __init__(self, name: str, mats: dict[str, bpy.types.Material]) -> None:
        self.name = name
        self.mats = mats
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        self.mat_names: list[str] = []
        self.mat_map: dict[str, int] = {}

    def mat_idx(self, name: str) -> int:
        if name not in self.mats:
            raise KeyError(f"Unknown material '{name}'")
        if name not in self.mat_map:
            self.mat_map[name] = len(self.mat_names)
            self.mat_names.append(name)
        return self.mat_map[name]

    def _add_face(self, verts: list[bmesh.types.BMVert], mat_idx: int) -> None:
        f = self.bm.faces.new(verts)
        f.material_index = mat_idx
        f.smooth = False

    def _ensure_outward_shell(self, faces: list[bmesh.types.BMFace]) -> None:
        bmesh.ops.recalc_face_normals(self.bm, faces=faces)
        # Signed volume sanity check (relative to shell centroid)
        if not faces:
            return
        verts = {v for f in faces for v in f.verts}
        c = sum((v.co for v in verts), Vector((0.0, 0.0, 0.0))) / max(1, len(verts))
        vol = 0.0
        for f in faces:
            vs = f.verts
            p0 = vs[0].co - c
            for i in range(1, len(vs) - 1):
                p1 = vs[i].co - c
                p2 = vs[i + 1].co - c
                vol += p0.dot(p1.cross(p2)) / 6.0
        if vol < 0.0:
            bmesh.ops.reverse_faces(self.bm, faces=faces)

    def add_box(
        self,
        size: Sequence[float],
        center: Sequence[float] = (0.0, 0.0, 0.0),
        mat: str = "metal_dark",
        xform: Matrix | None = None,
        rot_deg: Sequence[float] = (0.0, 0.0, 0.0),
    ) -> None:
        sx, sy, sz = float(size[0]), float(size[1]), float(size[2])
        hx, hy, hz = sx * 0.5, sy * 0.5, sz * 0.5
        m_local = make_transform_gltf(center, rot_deg)
        m = (xform @ m_local) if xform is not None else m_local

        corners = [
            (-hx, -hy, -hz), (hx, -hy, -hz), (hx, hy, -hz), (-hx, hy, -hz),
            (-hx, -hy,  hz), (hx, -hy,  hz), (hx, hy,  hz), (-hx, hy,  hz),
        ]
        vs = [self.bm.verts.new(g2b(m @ Vector(p))) for p in corners]
        mi = self.mat_idx(mat)
        quads = [
            (0, 3, 2, 1),  # -Z
            (4, 5, 6, 7),  # +Z
            (0, 1, 5, 4),  # -Y
            (2, 3, 7, 6),  # +Y
            (0, 4, 7, 3),  # -X
            (1, 2, 6, 5),  # +X
        ]
        fs = []
        for q in quads:
            f = self.bm.faces.new([vs[i] for i in q])
            f.material_index = mi
            f.smooth = False
            fs.append(f)
        self._ensure_outward_shell(fs)

    def add_cylinder(
        self,
        r_bot: float,
        r_top: float,
        height: float,
        center_base: Sequence[float] = (0.0, 0.0, 0.0),
        segs: int = 16,
        mat: str = "metal_dark",
        axis: str = "Y",
        xform: Matrix | None = None,
        rot_deg: Sequence[float] = (0.0, 0.0, 0.0),
        smooth_sides: bool = True,
    ) -> None:
        """Closed cylinder/frustum starting at center_base and extending +height along axis."""
        m_local = make_transform_gltf(center_base, rot_deg)
        if axis == "X":
            m_local = m_local @ make_transform_gltf(rot_xyz_deg=(0.0, 0.0, -90.0))
        elif axis == "Z":
            m_local = m_local @ make_transform_gltf(rot_xyz_deg=(90.0, 0.0, 0.0))
        m = (xform @ m_local) if xform is not None else m_local

        rb = max(0.002, float(r_bot))
        rt = max(0.002, float(r_top))
        h = float(height)
        bot_vs = []
        top_vs = []
        for i in range(segs):
            a = (2.0 * math.pi * i) / segs
            ca, sa = math.cos(a), math.sin(a)
            bot_vs.append(self.bm.verts.new(g2b(m @ Vector((rb * ca, 0.0, rb * sa)))))
            top_vs.append(self.bm.verts.new(g2b(m @ Vector((rt * ca, h, rt * sa)))))

        mi = self.mat_idx(mat)
        fs = []
        for i in range(segs):
            j = (i + 1) % segs
            f = self.bm.faces.new([bot_vs[i], bot_vs[j], top_vs[j], top_vs[i]])
            f.material_index = mi
            f.smooth = smooth_sides
            fs.append(f)
        f_bot = self.bm.faces.new(list(reversed(bot_vs)))
        f_bot.material_index = mi
        f_bot.smooth = False
        f_top = self.bm.faces.new(top_vs)
        f_top.material_index = mi
        f_top.smooth = False
        fs.extend([f_bot, f_top])
        self._ensure_outward_shell(fs)

    def add_extruded_poly_z(
        self,
        pts_xy: Sequence[tuple[float, float]],
        z0: float,
        z1: float,
        mat: str = "swiss_yellow",
        xform: Matrix | None = None,
    ) -> None:
        """Extrudes a 2D polygon in glTF XY from z0 to z1 as a closed manifold solid."""
        n = len(pts_xy)
        assert n >= 3
        m = xform if xform is not None else Matrix.Identity(4)
        vs0 = [self.bm.verts.new(g2b(m @ Vector((x, y, z0)))) for x, y in pts_xy]
        vs1 = [self.bm.verts.new(g2b(m @ Vector((x, y, z1)))) for x, y in pts_xy]
        mi = self.mat_idx(mat)
        fs = []
        f0 = self.bm.faces.new(list(reversed(vs0)))
        f0.material_index = mi
        f0.smooth = False
        f1 = self.bm.faces.new(vs1)
        f1.material_index = mi
        f1.smooth = False
        fs.extend([f0, f1])
        for i in range(n):
            j = (i + 1) % n
            fsq = self.bm.faces.new([vs0[i], vs0[j], vs1[j], vs1[i]])
            fsq.material_index = mi
            fsq.smooth = False
            fs.append(fsq)
        self._ensure_outward_shell(fs)

    def add_tube_path(
        self,
        points: Sequence[Sequence[float]],
        radius: float,
        segs: int = 12,
        mat: str = "metal_galv",
        xform: Matrix | None = None,
    ) -> None:
        """Closed capped tube swept cleanly along a 3D glTF polyline (miters via RMF)."""
        m = xform if xform is not None else Matrix.Identity(4)
        pts = [Vector((float(p[0]), float(p[1]), float(p[2]))) for p in points]
        n = len(pts)
        assert n >= 2

        tangents: list[Vector] = []
        for i in range(n):
            if i == 0:
                t = pts[1] - pts[0]
            elif i == n - 1:
                t = pts[-1] - pts[-2]
            else:
                t1 = (pts[i] - pts[i - 1]).normalized()
                t2 = (pts[i + 1] - pts[i]).normalized()
                t = t1 + t2
                if t.length < 1e-4:
                    t = t2
            tangents.append(t.normalized())

        # Parallel transport frame (rotation minimizing)
        t0 = tangents[0]
        ref = Vector((0.0, 0.0, 1.0)) if abs(t0.z) < 0.85 else Vector((1.0, 0.0, 0.0))
        normal = t0.cross(ref).normalized()
        rings: list[list[bmesh.types.BMVert]] = []
        for i in range(n):
            t = tangents[i]
            if i > 0:
                rot_axis = tangents[i - 1].cross(t)
                sin_a = rot_axis.length
                cos_a = max(-1.0, min(1.0, tangents[i - 1].dot(t)))
                if sin_a > 1e-5:
                    rot_q = Matrix.Rotation(math.atan2(sin_a, cos_a), 3, rot_axis.normalized())
                    normal = (rot_q @ normal).normalized()
            binorm = t.cross(normal).normalized()
            normal = binorm.cross(t).normalized()
            ring = []
            for j in range(segs):
                ang = (2.0 * math.pi * j) / segs
                p_local = pts[i] + (normal * math.cos(ang) + binorm * math.sin(ang)) * radius
                ring.append(self.bm.verts.new(g2b(m @ p_local)))
            rings.append(ring)

        mi = self.mat_idx(mat)
        fs = []
        for i in range(n - 1):
            r0, r1 = rings[i], rings[i + 1]
            for j in range(segs):
                k = (j + 1) % segs
                f = self.bm.faces.new([r0[j], r0[k], r1[k], r1[j]])
                f.material_index = mi
                f.smooth = True
                fs.append(f)
        f_start = self.bm.faces.new(list(reversed(rings[0])))
        f_start.material_index = mi
        f_start.smooth = False
        f_end = self.bm.faces.new(rings[-1])
        f_end.material_index = mi
        f_end.smooth = False
        fs.extend([f_start, f_end])
        self._ensure_outward_shell(fs)

    def add_seg_box_2d(
        self,
        p0: tuple[float, float],
        p1: tuple[float, float],
        thickness: float,
        z_center: float,
        depth: float,
        mat: str,
        xform: Matrix | None = None,
    ) -> None:
        """Adds a crisp extruded stroke segment in local XY plane (for signage glyphs)."""
        dx, dy = p1[0] - p0[0], p1[1] - p0[1]
        length = math.hypot(dx, dy)
        if length < 1e-4:
            return
        ang = math.degrees(math.atan2(dy, dx))
        cx, cy = (p0[0] + p1[0]) * 0.5, (p0[1] + p1[1]) * 0.5
        self.add_box(
            (length + thickness * 0.55, thickness, depth),
            center=(cx, cy, z_center),
            rot_deg=(0.0, 0.0, ang),
            mat=mat,
            xform=xform,
        )

    def add_glyph_text_xy(
        self,
        text: str,
        cx: float,
        cy: float,
        z_center: float,
        char_h: float,
        char_w: float,
        spacing: float,
        stroke: float,
        depth: float,
        mat: str,
        xform: Matrix | None = None,
    ) -> None:
        """Clean geometric 3D vector font strokes (strictly watertight, immune to missing textures)."""
        # Normalized coordinates in [0..1] x [0..1]
        GLYPHS: dict[str, list[tuple[tuple[float, float], tuple[float, float]]]] = {
            "0": [((0.1,0.0),(0.9,0.0)), ((0.9,0.0),(0.9,1.0)), ((0.9,1.0),(0.1,1.0)), ((0.1,1.0),(0.1,0.0))],
            "1": [((0.5,0.0),(0.5,1.0)), ((0.2,0.8),(0.5,1.0)), ((0.2,0.0),(0.8,0.0))],
            "2": [((0.1,1.0),(0.9,1.0)), ((0.9,1.0),(0.9,0.5)), ((0.9,0.5),(0.1,0.5)), ((0.1,0.5),(0.1,0.0)), ((0.1,0.0),(0.9,0.0))],
            "4": [((0.1,1.0),(0.1,0.45)), ((0.1,0.45),(0.9,0.45)), ((0.75,1.0),(0.75,0.0))],
            "5": [((0.9,1.0),(0.1,1.0)), ((0.1,1.0),(0.1,0.5)), ((0.1,0.5),(0.9,0.5)), ((0.9,0.5),(0.9,0.0)), ((0.9,0.0),(0.1,0.0))],
            "9": [((0.9,0.0),(0.9,1.0)), ((0.9,1.0),(0.1,1.0)), ((0.1,1.0),(0.1,0.5)), ((0.1,0.5),(0.9,0.5)), ((0.1,0.0),(0.9,0.0))],
            "P": [((0.15,0.0),(0.15,1.0)), ((0.15,1.0),(0.85,1.0)), ((0.85,1.0),(0.85,0.5)), ((0.85,0.5),(0.15,0.5))],
            "+": [((0.5,0.18),(0.5,0.82)), ((0.18,0.5),(0.82,0.5))],
            "S": [((0.9,1.0),(0.1,1.0)), ((0.1,1.0),(0.1,0.52)), ((0.1,0.52),(0.9,0.52)), ((0.9,0.52),(0.9,0.0)), ((0.9,0.0),(0.1,0.0))],
            "I": [((0.5,0.0),(0.5,1.0))],
            "O": [((0.12,0.0),(0.88,0.0)), ((0.88,0.0),(0.88,1.0)), ((0.88,1.0),(0.12,1.0)), ((0.12,1.0),(0.12,0.0))],
            "N": [((0.12,0.0),(0.12,1.0)), ((0.12,1.0),(0.88,0.0)), ((0.88,0.0),(0.88,1.0))],
            "M": [((0.05,0.0),(0.05,1.0)), ((0.05,1.0),(0.5,0.35)), ((0.5,0.35),(0.95,1.0)), ((0.95,1.0),(0.95,0.0))],
            " ": [],
        }
        chars = list(text)
        total_w = len(chars) * char_w + max(0, len(chars) - 1) * spacing
        x_start = cx - total_w * 0.5
        y_bot = cy - char_h * 0.5
        for idx, ch in enumerate(chars):
            segs = GLYPHS.get(ch.upper(), [])
            ox = x_start + idx * (char_w + spacing)
            for (ax, ay), (bx, by) in segs:
                self.add_seg_box_2d(
                    (ox + ax * char_w, y_bot + ay * char_h),
                    (ox + bx * char_w, y_bot + by * char_h),
                    stroke,
                    z_center,
                    depth,
                    mat,
                    xform=xform,
                )

    def _apply_metric_box_uvs(self) -> None:
        self.bm.normal_update()
        uv_layer = self.uv_layer
        for f in self.bm.faces:
            n = f.normal
            ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
            for loop in f.loops:
                co = loop.vert.co
                if az >= ax and az >= ay:
                    u, v = co.x, co.y
                elif ax >= ay and ax >= az:
                    u, v = co.y, co.z
                else:
                    u, v = co.x, co.z
                loop[uv_layer].uv = (u, v)

    def finalize_object(self) -> tuple[bpy.types.Object, dict]:
        # Remove any tiny accidental duplicates & ensure manifold normals
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces)
        self._apply_metric_box_uvs()

        non_manifold = sum(1 for e in self.bm.edges if not e.is_manifold)
        boundary = sum(1 for e in self.bm.edges if e.is_boundary)
        zero_area = sum(1 for f in self.bm.faces if f.calc_area() < 1e-8)
        tri_count = sum(max(0, len(f.verts) - 2) for f in self.bm.faces)

        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()

        for mn in self.mat_names:
            mesh.materials.append(self.mats[mn])
        mesh.update()

        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.collection.objects.link(obj)

        xs = [v.co.x for v in mesh.vertices]
        ys = [v.co.y for v in mesh.vertices]
        zs = [v.co.z for v in mesh.vertices]
        stats = {
            "name": self.name,
            "tris": tri_count,
            "verts": len(mesh.vertices),
            "materials": list(self.mat_names),
            "non_manifold_edges": non_manifold,
            "boundary_edges": boundary,
            "zero_area_faces": zero_area,
            "bounds_gltf": {
                "x": [round(min(xs), 3), round(max(xs), 3)],
                "y": [round(min(zs), 3), round(max(zs), 3)],
                "z": [round(-max(ys), 3), round(-min(ys), 3)],
            },
        }
        return obj, stats


# ---------------------------------------------------------------------------
# 5 Photo-Matched Zone 1 Gare de Sion Props
# ---------------------------------------------------------------------------

def build_hiking_fingerpost(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Swiss yellow hiking fingerpost cluster on tall dark pole (Sion 491m + Valais blades)."""
    sb = SolidBuilder("gare_hiking_fingerpost", mats)

    # Concrete & steel base collar with -0.04m skirt
    sb.add_cylinder(0.16, 0.14, 0.10, (0.0, -0.04, 0.0), segs=16, mat="plinth_stone", smooth_sides=False)
    sb.add_cylinder(0.115, 0.115, 0.025, (0.0, 0.06, 0.0), segs=16, mat="metal_dark", smooth_sides=False)
    for k in range(4):
        a = k * math.pi * 0.5 + math.pi * 0.25
        sb.add_cylinder(0.011, 0.011, 0.018, (math.cos(a) * 0.088, 0.082, math.sin(a) * 0.088), segs=6, mat="metal_galv", smooth_sides=False)

    # Tapered dark-steel mast (3.15 m tall)
    sb.add_cylinder(0.052, 0.048, 0.55, (0.0, 0.06, 0.0), segs=16, mat="metal_dark")
    sb.add_cylinder(0.043, 0.040, 2.52, (0.0, 0.60, 0.0), segs=16, mat="metal_dark")
    # Decorative galvanized joint sleeve + finial cap
    sb.add_cylinder(0.050, 0.050, 0.04, (0.0, 0.59, 0.0), segs=16, mat="metal_galv")
    sb.add_cylinder(0.048, 0.048, 0.03, (0.0, 3.12, 0.0), segs=16, mat="metal_galv")
    sb.add_cylinder(0.048, 0.012, 0.045, (0.0, 3.15, 0.0), segs=16, mat="metal_dark")

    # Station elevation header plaque: "SION 491M" at Y=2.92 m
    px, py, pd = 0.44, 0.19, 0.016
    pz_plaque = 0.062
    sb.add_box((px + 0.022, py + 0.022, pd), (0.0, 2.92, pz_plaque), mat="metal_dark")
    sb.add_box((px, py, pd + 0.004), (0.0, 2.92, pz_plaque), mat="swiss_yellow")
    # Bracket back strap wrapping mast
    sb.add_box((0.08, 0.11, 0.07), (0.0, 2.92, 0.022), mat="metal_galv")
    # Front face text (+Z)
    sb.add_glyph_text_xy("SION", 0.0, 2.96, pz_plaque + 0.012, 0.055, 0.040, 0.016, 0.010, 0.005, "metal_dark")
    sb.add_glyph_text_xy("491M", 0.0, 2.88, pz_plaque + 0.012, 0.046, 0.034, 0.014, 0.008, 0.005, "metal_dark")
    # Back face text (-Z, rotated cleanly around plaque center (0, 0, pz_plaque))
    xf_plaque_back = make_transform_gltf((0.0, 0.0, pz_plaque * 2.0), (0.0, 180.0, 0.0))
    sb.add_glyph_text_xy("SION", 0.0, 2.96, pz_plaque + 0.012, 0.055, 0.040, 0.016, 0.010, 0.005, "metal_dark", xform=xf_plaque_back)
    sb.add_glyph_text_xy("491M", 0.0, 2.88, pz_plaque + 0.012, 0.046, 0.034, 0.014, 0.008, 0.005, "metal_dark", xform=xf_plaque_back)

    # 4 radial Valais yellow hiking fingerpost blades (2 alpine red-white-red, 2 valley yellow)
    blades = [
        # (height, yaw_deg, length, is_alpine_rwr)
        (2.62,  16.0, 0.72, True),
        (2.62, 198.0, 0.66, False),
        (2.34,  92.0, 0.68, False),
        (2.34, -74.0, 0.70, True),
    ]
    for bh, yaw_deg, blen, is_rwr in blades:
        xf = make_transform_gltf((0.0, bh, 0.0), (0.0, yaw_deg, 0.0))
        # Galvanized clamp ring on mast
        sb.add_cylinder(0.051, 0.051, 0.068, (0.0, -0.034, 0.0), segs=16, mat="metal_galv", xform=xf)
        # Mounting tang
        sb.add_box((0.08, 0.055, 0.024), (0.065, 0.0, 0.0), mat="metal_galv", xform=xf)

        x0 = 0.065
        x_tip = x0 + blen
        x_sh = x_tip - 0.105
        hh = 0.074
        poly_main = [(x0, -hh), (x_sh, -hh), (x_tip, 0.0), (x_sh, hh), (x0, hh)]
        sb.add_extruded_poly_z(poly_main, -0.008, 0.008, mat="swiss_yellow", xform=xf)

        if is_rwr:
            # Iconic Swiss red-white-red mountain-trail tip stripes
            x_r1 = x_sh - 0.095
            x_w1 = x_sh - 0.035
            poly_r1 = [(x_r1, -hh), (x_w1, -hh), (x_w1, hh), (x_r1, hh)]
            poly_w  = [(x_w1, -hh), (x_sh, -hh), (x_sh, hh), (x_w1, hh)]
            poly_r2 = [(x_sh, -hh), (x_tip, 0.0), (x_sh, hh)]
            sb.add_extruded_poly_z(poly_r1, -0.0095, 0.0095, mat="swiss_red", xform=xf)
            sb.add_extruded_poly_z(poly_w,  -0.0095, 0.0095, mat="reflective_white", xform=xf)
            sb.add_extruded_poly_z(poly_r2, -0.0095, 0.0095, mat="swiss_red", xform=xf)
        else:
            # Dark trim chevron line on valley-trail tip
            sb.add_box((0.012, hh * 1.65, 0.020), (x_sh - 0.02, 0.0, 0.0), mat="metal_dark", xform=xf)

        # Raised crisp destination & duration text bars on BOTH sides
        text_end = x_sh - (0.12 if is_rwr else 0.05)
        span = max(0.22, text_end - x0 - 0.04)
        for z_sgn in (-1.0, 1.0):
            zf = z_sgn * 0.0105
            sb.add_box((span * 0.86, 0.022, 0.005), (x0 + 0.05 + span * 0.43,  0.028, zf), mat="metal_dark", xform=xf)
            sb.add_box((span * 0.56, 0.018, 0.005), (x0 + 0.05 + span * 0.28, -0.004, zf), mat="metal_dark", xform=xf)
            sb.add_box((span * 0.34, 0.015, 0.005), (x0 + 0.05 + span * 0.17, -0.036, zf), mat="metal_dark", xform=xf)
            # Route time marker pill on lower right of text zone
            sb.add_box((0.052, 0.018, 0.005), (text_end - 0.035, -0.034, zf), mat="metal_dark", xform=xf)

    return sb.finalize_object()


def build_sbb_bus_shelter(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Modern Swiss PostAuto/SBB cantilevered dark-steel & glass transit shelter + timetable vitrine + timber bench."""
    sb = SolidBuilder("gare_sbb_bus_shelter", mats)

    # Overall footprint: width 4.2m (X: -2.1..+2.1), depth 1.85m (Z: -0.95..+0.90), height 2.66m
    W = 4.20
    back_z = -0.78
    roof_y = 2.48
    col_xs = [-1.88, 0.0, 1.88]

    # 3 anchored stone plinths + bolted galvanized steel baseplates + stout cantilevered H-columns
    for cx in col_xs:
        sb.add_box((0.30, 0.11, 0.30), (cx, -0.005, back_z), mat="plinth_stone")
        sb.add_box((0.23, 0.022, 0.23), (cx, 0.061, back_z), mat="metal_galv")
        for bx in (-0.08, 0.08):
            for bz in (-0.08, 0.08):
                sb.add_cylinder(0.010, 0.010, 0.016, (cx + bx, 0.072, back_z + bz), segs=6, mat="metal_dark", smooth_sides=False)
        # Main rear steel column + front/rear flange ribs for H-profile readability
        sb.add_box((0.10, roof_y - 0.06, 0.14), (cx, 0.06 + (roof_y - 0.06) * 0.5, back_z), mat="metal_dark")
        sb.add_box((0.145, roof_y - 0.06, 0.024), (cx, 0.06 + (roof_y - 0.06) * 0.5, back_z + 0.072), mat="metal_dark")
        sb.add_box((0.145, roof_y - 0.06, 0.024), (cx, 0.06 + (roof_y - 0.06) * 0.5, back_z - 0.072), mat="metal_dark")

        # Tapered cantilevered roof rib extending forward to +0.86m
        rib_poly = [
            (-0.92, roof_y - 0.02),
            ( 0.88, roof_y - 0.08),
            ( 0.88, roof_y + 0.06),
            (-0.92, roof_y + 0.14),
        ]
        # Build via transform so extrusion runs along X
        xf_rib = make_transform_gltf((cx, 0.0, 0.0), (0.0, -90.0, 0.0))
        sb.add_extruded_poly_z(rib_poly, -0.045, 0.045, mat="metal_dark", xform=xf_rib)

    # Swept cantilevered roof deck + dark steel fascia + light soffit + LED lighting bar
    roof_tilt = 2.0  # slight drainage slope toward rear
    xf_roof = make_transform_gltf((0.0, roof_y + 0.10, -0.02), (-roof_tilt, 0.0, 0.0))
    sb.add_box((W + 0.18, 0.065, 1.98), (0.0, 0.03, 0.0), mat="metal_dark", xform=xf_roof)
    sb.add_box((W + 0.12, 0.032, 1.90), (0.0, -0.015, 0.0), mat="frame_light", xform=xf_roof)
    # Front aluminum drip rail & Swiss PostAuto / SBB header accent band
    sb.add_box((W + 0.22, 0.13, 0.055), (0.0, 0.015, 0.99), mat="metal_dark", xform=xf_roof)
    sb.add_box((W - 0.10, 0.042, 0.016), (0.0, 0.035, 1.022), mat="transit_yellow", xform=xf_roof)
    sb.add_box((0.92, 0.065, 0.020), (-1.45, 0.012, 1.024), mat="swiss_blue", xform=xf_roof)
    # Rear gutter fascia
    sb.add_box((W + 0.22, 0.12, 0.055), (0.0, 0.015, -0.99), mat="metal_dark", xform=xf_roof)
    # Recessed LED soffit diffuser bar
    sb.add_box((W - 0.56, 0.018, 0.095), (0.0, -0.034, 0.18), mat="lamp_emissive", xform=xf_roof)
    sb.add_box((W - 0.50, 0.016, 0.125), (0.0, -0.028, 0.18), mat="metal_galv", xform=xf_roof)

    # Rear glazing bays (2 wide bays between the 3 columns) + spider clamps + horizontal manifestation strip
    for bay_x in (-0.94, 0.94):
        sb.add_box((1.72, 2.08, 0.016), (bay_x, 1.24, back_z), mat="window_glass")
        sb.add_box((1.74, 0.035, 0.048), (bay_x, 0.20, back_z), mat="metal_dark")
        sb.add_box((1.74, 0.035, 0.048), (bay_x, 2.28, back_z), mat="metal_dark")
        # High-visibility frosted safety stripe across glass at eye height
        sb.add_box((1.70, 0.048, 0.020), (bay_x, 1.22, back_z), mat="reflective_white")
        # Stainless spider clamp mounts at corners
        for sx in (-0.74, 0.74):
            for sy in (0.34, 2.12):
                sb.add_cylinder(0.024, 0.024, 0.042, (bay_x + sx, sy, back_z - 0.021), segs=12, mat="metal_galv", axis="Z")

    # Left wind-break side panel (at X=-1.88)
    sb.add_box((0.048, 2.26, 0.048), (-1.88, 1.18, 0.62), mat="metal_dark")
    sb.add_box((0.022, 0.09, 0.09), (-1.88, 0.02, 0.62), mat="plinth_stone")
    sb.add_box((0.044, 0.040, 1.40), (-1.88, 0.20, -0.08), mat="metal_dark")
    sb.add_box((0.044, 0.040, 1.40), (-1.88, 2.28, -0.08), mat="metal_dark")
    sb.add_box((0.016, 2.04, 1.32), (-1.88, 1.24, -0.08), mat="window_glass")
    sb.add_box((0.020, 0.048, 1.30), (-1.88, 1.22, -0.08), mat="reflective_white")

    # Timetable vitrine (mounted on right rear bay at X=+1.02, Z=back_z+0.07)
    vx, vy, vz = 0.96, 1.26, back_z + 0.09
    vw, vh, vd = 1.06, 1.18, 0.095
    sb.add_box((vw + 0.08, vh + 0.08, vd), (vx, vy, vz), mat="metal_dark")
    sb.add_box((vw, vh, 0.03), (vx, vy, vz + 0.034), mat="display_dark")
    # Crisp timetable schedule cards inside vitrine (Swiss yellow PostAuto & white SBB departure sheets)
    for ci, (offx, col_hdr) in enumerate(((-0.27, "transit_yellow"), (0.27, "swiss_red"))):
        sb.add_box((0.46, 0.88, 0.014), (vx + offx, vy - 0.04, vz + 0.052), mat="reflective_white")
        sb.add_box((0.46, 0.13, 0.016), (vx + offx, vy + 0.34, vz + 0.053), mat=col_hdr)
        # Simulated schedule lines
        for row in range(6):
            ry = vy + 0.18 - row * 0.105
            sb.add_box((0.38, 0.020, 0.017), (vx + offx, ry, vz + 0.054), mat="metal_dark")
    # Thin glass cover pane over vitrine
    sb.add_box((vw + 0.01, vh + 0.01, 0.012), (vx, vy, vz + 0.068), mat="window_glass")

    # Integrated cantilevered Swiss larch timber bench (left-center bay, X=-0.92)
    bx0, bz0, by0 = -0.94, back_z + 0.36, 0.455
    bw = 1.56
    # 3 steel cantilever brackets anchored to lower rear beam
    for kx in (-0.60, 0.0, 0.60):
        sb.add_box((0.042, 0.048, 0.46), (bx0 + kx, by0 - 0.035, back_z + 0.25), mat="metal_dark")
        sb.add_box((0.042, 0.34, 0.042), (bx0 + kx, by0 - 0.19, back_z + 0.09), mat="metal_dark", rot_deg=(28.0, 0.0, 0.0))
        # Armrest loop ends on outer brackets
        if abs(kx) > 0.4:
            sb.add_box((0.032, 0.20, 0.032), (bx0 + kx, by0 + 0.10, bz0 - 0.16), mat="metal_dark")
            sb.add_box((0.032, 0.030, 0.38), (bx0 + kx, by0 + 0.19, bz0 + 0.01), mat="metal_dark")
    # 5 warm timber seat slats
    for si in range(5):
        sz = bz0 - 0.17 + si * 0.085
        sb.add_box((bw, 0.034, 0.066), (bx0, by0, sz), mat="timber_warm")
    # 2 gentle backrest slats
    for bi in range(2):
        sb.add_box((bw, 0.072, 0.030), (bx0, by0 + 0.28 + bi * 0.095, back_z + 0.15), mat="timber_warm", rot_deg=(-10.0, 0.0, 0.0))

    return sb.finalize_object()


def build_rail_buffer_and_cabinet(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Photo-matched to gare_de_sion_tracks_platforms.jpg: rusted I-beam/timber rail buffer stop + orange trackside relay cabinet + 92/5 hectometer sign."""
    sb = SolidBuilder("gare_rail_buffer_and_cabinet", mats)

    gauge = 1.435
    rail_x_l, rail_x_r = -gauge * 0.5, gauge * 0.5
    sleeper_h = 0.11
    rail_base_y = sleeper_h

    # Ballast bed / concrete platform-side apron strip (Y: -0.05..+0.06)
    sb.add_box((3.20, 0.11, 2.75), (0.34, 0.005, 0.0), mat="plinth_stone")

    # 4 concrete/timber sleepers seated cleanly into apron
    for sz in (-0.98, -0.34, 0.30, 0.94):
        sb.add_box((2.15, sleeper_h, 0.22), (0.0, sleeper_h * 0.5, sz), mat="concrete_slab")

    # Standard-gauge twin Vignoles rail stubs (web + foot + head) in cast_iron
    rail_len = 2.45
    for rx in (rail_x_l, rail_x_r):
        sb.add_box((0.14, 0.028, rail_len), (rx, rail_base_y + 0.014, 0.0), mat="cast_iron")
        sb.add_box((0.026, 0.095, rail_len), (rx, rail_base_y + 0.075, 0.0), mat="cast_iron")
        sb.add_box((0.068, 0.044, rail_len), (rx, rail_base_y + 0.142, 0.0), mat="metal_galv")

    rail_top_y = rail_base_y + 0.164  # ~0.274m

    # Heavy rusted I-beam A-frame rail buffer stop (bronze_patina = weathered rust steel!)
    buf_z_front = 0.36
    buf_y = rail_top_y + 0.86  # ~1.13m (Swiss buffer center ~1.05m above rail head)
    for rx in (rail_x_l, rail_x_r):
        # Bolted rail clamp shoes
        sb.add_box((0.20, 0.08, 0.34), (rx, rail_top_y + 0.02, -0.78), mat="cast_iron")
        sb.add_box((0.20, 0.08, 0.34), (rx, rail_top_y + 0.02,  0.80), mat="cast_iron")
        # Front angled compression strut (rising from +0.80m back to +0.36m)
        sb.add_box((0.11, 0.96, 0.10), (rx, rail_top_y + 0.44, 0.56), mat="bronze_patina", rot_deg=(24.0, 0.0, 0.0))
        # Rear angled tension strut (rising from -0.78m forward to +0.36m)
        sb.add_box((0.11, 1.44, 0.10), (rx, rail_top_y + 0.44, -0.22), mat="bronze_patina", rot_deg=(-52.0, 0.0, 0.0))
        # Gusset web plates
        sb.add_box((0.045, 0.24, 0.40), (rx, rail_top_y + 0.12, -0.72), mat="bronze_patina")
        sb.add_box((0.045, 0.24, 0.36), (rx, rail_top_y + 0.12,  0.74), mat="bronze_patina")
        # Upper mounting bracket behind timber beam
        sb.add_box((0.16, 0.34, 0.16), (rx, buf_y, buf_z_front - 0.10), mat="cast_iron")
        # Horizontal lower tie beam along rail level
        sb.add_box((0.09, 0.09, 1.62), (rx, rail_top_y + 0.06, 0.0), mat="bronze_patina")

    # Cross X-bracing between left & right A-frames (visible directly in ref photo!)
    sb.add_box((1.58, 0.08, 0.07), (0.0, rail_top_y + 0.46, 0.08), mat="bronze_patina", rot_deg=(0.0, 0.0, 26.0))
    sb.add_box((1.58, 0.08, 0.07), (0.0, rail_top_y + 0.46, 0.08), mat="bronze_patina", rot_deg=(0.0, 0.0, -26.0))
    sb.add_box((1.56, 0.09, 0.09), (0.0, rail_top_y + 0.10, 0.72), mat="bronze_patina")
    sb.add_box((1.56, 0.09, 0.09), (0.0, rail_top_y + 0.10, -0.68), mat="bronze_patina")

    # Heavy weathered timber buffer cross-beam + iron end bands + twin buffer pads
    beam_w = 2.32
    sb.add_box((beam_w, 0.28, 0.20), (0.0, buf_y, buf_z_front + 0.05), mat="timber_warm")
    for ex in (-1.08, 1.08):
        sb.add_box((0.06, 0.30, 0.22), (ex, buf_y, buf_z_front + 0.05), mat="cast_iron")
    for rx in (rail_x_l, rail_x_r):
        sb.add_cylinder(0.11, 0.10, 0.09, (rx, buf_y, buf_z_front + 0.15), segs=12, mat="cast_iron", axis="Z")

    # Trackside orange relay cabinet on slim orange steel post (exact match to ref photo!)
    cx, cz = 1.46, 0.24
    sb.add_cylinder(0.085, 0.085, 0.03, (cx, 0.055, cz), segs=12, mat="metal_dark", smooth_sides=False)
    sb.add_cylinder(0.034, 0.034, 1.38, (cx, 0.06, cz), segs=12, mat="marker_orange")
    # Cabinet body + overhanging rain hood + dark door seam & latch
    sb.add_box((0.36, 0.62, 0.26), (cx, 1.48, cz), mat="marker_orange")
    sb.add_box((0.40, 0.035, 0.31), (cx, 1.805, cz + 0.015), mat="marker_orange")
    sb.add_box((0.30, 0.54, 0.014), (cx, 1.48, cz + 0.132), mat="metal_dark")
    sb.add_box((0.28, 0.52, 0.016), (cx, 1.48, cz + 0.136), mat="marker_orange")
    sb.add_box((0.025, 0.09, 0.026), (cx - 0.09, 1.48, cz + 0.149), mat="metal_dark")
    # Small white warning diamond plaque on cabinet front
    sb.add_box((0.09, 0.09, 0.010), (cx + 0.03, 1.60, cz + 0.148), mat="reflective_white", rot_deg=(0.0, 0.0, 45.0))

    # Crisp Swiss "92 / 5" hectometer sign on slim galvanized post (right beside cabinet!)
    hx, hz = 1.50, 0.74
    sb.add_cylinder(0.065, 0.065, 0.025, (hx, 0.055, hz), segs=10, mat="metal_dark", smooth_sides=False)
    sb.add_cylinder(0.022, 0.022, 0.90, (hx, 0.06, hz), segs=12, mat="metal_galv")
    # Enamel plate: dark frame + white face + divider bar + raised geometric "92" / "5"
    sw, sh = 0.28, 0.33
    sy = 0.88
    sb.add_box((sw + 0.022, sh + 0.022, 0.016), (hx, sy, hz + 0.028), mat="metal_dark")
    sb.add_box((sw, sh, 0.020), (hx, sy, hz + 0.028), mat="reflective_white")
    # Horizontal black divider rule
    sb.add_box((sw - 0.025, 0.012, 0.008), (hx, sy, hz + 0.041), mat="metal_dark")
    sb.add_box((sw - 0.025, 0.012, 0.008), (hx, sy, hz + 0.015), mat="metal_dark")
    # Front face numerals
    sb.add_glyph_text_xy("92", hx, sy + 0.078, hz + 0.042, 0.105, 0.078, 0.026, 0.018, 0.008, "metal_dark")
    sb.add_glyph_text_xy("5",  hx, sy - 0.078, hz + 0.042, 0.105, 0.078, 0.020, 0.018, 0.008, "metal_dark")
    # Back face numerals
    xf_back = make_transform_gltf((hx * 2.0, 0.0, hz * 2.0 + 0.056), (0.0, 180.0, 0.0))
    sb.add_glyph_text_xy("92", hx, sy + 0.078, hz + 0.042, 0.105, 0.078, 0.026, 0.018, 0.008, "metal_dark", xform=xf_back)
    sb.add_glyph_text_xy("5",  hx, sy - 0.078, hz + 0.042, 0.105, 0.078, 0.020, 0.018, 0.008, "metal_dark", xform=xf_back)

    return sb.finalize_object()


def build_level_crossing_and_prail(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Photo-matched to downtown_sion_carpostal_street.jpg: St. Andrew's cross (croix de Saint-André) mast + blue P+Rail signpost."""
    sb = SolidBuilder("gare_level_crossing_and_prail", mats)

    # Left mast: St. Andrew's cross (X = -0.52m)
    lx = -0.52
    sb.add_cylinder(0.14, 0.125, 0.11, (lx, -0.04, 0.0), segs=12, mat="concrete_slab", smooth_sides=False)
    sb.add_cylinder(0.046, 0.044, 2.98, (lx, 0.06, 0.0), segs=16, mat="metal_galv")
    sb.add_cylinder(0.052, 0.020, 0.045, (lx, 3.04, 0.0), segs=12, mat="metal_dark")
    # Classic Swiss red/white warning collar bands near base
    for i, mname in enumerate(("swiss_red", "reflective_white", "swiss_red", "reflective_white")):
        sb.add_cylinder(0.048, 0.048, 0.14, (lx, 0.42 + i * 0.14, 0.0), segs=16, mat=mname)

    # Mounting bracket at cross center
    cy_cross = 2.24
    cz_cross = 0.070
    sb.add_box((0.12, 0.14, 0.085), (lx, cy_cross, 0.024), mat="metal_dark")

    # Twin ±45° St. Andrew's cross blades: crisp white center + raised red outer border + red pointed tips
    blade_len = 1.00
    blade_w = 0.165
    border_t = 0.028
    for ang in (40.0, -40.0):
        xf = make_transform_gltf((lx, cy_cross, cz_cross), (0.0, 0.0, ang))
        # Red outer body
        hl = blade_len * 0.5
        hw = blade_w * 0.5
        tip_in = 0.07
        outer = [
            (-hl, -hw), (hl, -hw),
            (hl - tip_in, 0.0), (hl, hw),
            (-hl, hw), (-hl + tip_in, 0.0),
        ]
        # Build clean V-notched Swiss St. Andrew's cross blade
        sb.add_extruded_poly_z(outer, -0.011, 0.011, mat="swiss_red", xform=xf)
        # Inset white inner blade slightly proud on both front & back
        iw = hw - border_t
        il = hl - 0.042
        it = 0.052
        inner = [
            (-il, -iw), (il, -iw),
            (il - it, 0.0), (il, iw),
            (-il, iw), (-il + it, 0.0),
        ]
        sb.add_extruded_poly_z(inner, -0.0145, 0.0145, mat="reflective_white", xform=xf)

    # Center bolt cap holding the two blades together
    sb.add_cylinder(0.024, 0.024, 0.036, (lx, cy_cross, cz_cross - 0.018), segs=8, mat="metal_dark", axis="Z", smooth_sides=False)

    # Twin hooded railway warning flasher lamps on crossbar above cross
    sb.add_box((0.52, 0.05, 0.05), (lx, 2.86, 0.035), mat="metal_dark")
    for fx in (-0.19, 0.19):
        sb.add_cylinder(0.088, 0.088, 0.08, (lx + fx, 2.86, 0.03), segs=16, mat="metal_dark", axis="Z")
        sb.add_cylinder(0.068, 0.068, 0.022, (lx + fx, 2.86, 0.105), segs=16, mat="swiss_red", axis="Z")
        # Upper sun visor hood
        sb.add_box((0.15, 0.022, 0.085), (lx + fx, 2.942, 0.125), mat="metal_dark", rot_deg=(12.0, 0.0, 0.0))

    # Right mast: Blue Swiss P+Rail signpost (X = +0.58m)
    rx = 0.58
    sb.add_cylinder(0.125, 0.112, 0.10, (rx, -0.04, 0.0), segs=12, mat="concrete_slab", smooth_sides=False)
    sb.add_cylinder(0.034, 0.034, 2.58, (rx, 0.06, 0.0), segs=16, mat="metal_galv")
    sb.add_cylinder(0.038, 0.016, 0.032, (rx, 2.64, 0.0), segs=12, mat="metal_dark")
    sb.add_box((0.10, 0.10, 0.065), (rx, 2.28, 0.018), mat="metal_galv")

    # Square blue P+Rail sign plate with raised white rim & crisp P + train pictogram on BOTH sides
    sw, sh = 0.56, 0.56
    py, pz = 2.28, 0.056
    sb.add_box((sw + 0.028, sh + 0.028, 0.018), (rx, py, pz), mat="reflective_white")
    sb.add_box((sw, sh, 0.022), (rx, py, pz), mat="swiss_blue")

    for z_sgn in (1.0, -1.0):
        xf_s = None if z_sgn > 0 else make_transform_gltf((rx * 2.0, 0.0, pz * 2.0), (0.0, 180.0, 0.0))
        zf = pz + 0.014
        # Upper row: crisp "P+"
        sb.add_glyph_text_xy("P+", rx, py + 0.115, zf, 0.195, 0.140, 0.045, 0.030, 0.008, "reflective_white", xform=xf_s)
        # Lower row: stylized Swiss front-facing train pictogram (classic P+Rail badge!)
        ty = py - 0.115
        sb.add_box((0.20, 0.165, 0.008), (rx, ty + 0.01, zf), mat="reflective_white", xform=xf_s)
        # Dark blue windshield cutout + twin headlights
        sb.add_box((0.145, 0.062, 0.010), (rx, ty + 0.042, zf + 0.001), mat="swiss_blue", xform=xf_s)
        sb.add_cylinder(0.016, 0.016, 0.012, (rx - 0.055, ty - 0.038, zf - 0.003), segs=8, mat="swiss_blue", axis="Z", xform=xf_s)
        sb.add_cylinder(0.016, 0.016, 0.012, (rx + 0.055, ty - 0.038, zf - 0.003), segs=8, mat="swiss_blue", axis="Z", xform=xf_s)
        # Rails angled under train
        sb.add_seg_box_2d((rx - 0.07, ty - 0.075), (rx - 0.125, ty - 0.135), 0.020, zf, 0.008, "reflective_white", xform=xf_s)
        sb.add_seg_box_2d((rx + 0.07, ty - 0.075), (rx + 0.125, ty - 0.135), 0.020, zf, 0.008, "reflective_white", xform=xf_s)

    return sb.finalize_object()


def build_bike_rack_and_bollard(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Swiss stainless U-shaped bike-rack module (4 hoops) + matching anthracite transit plaza bollard."""
    sb = SolidBuilder("gare_bike_rack_and_bollard", mats)

    # Low beveled Valais stone mounting curb strip grounding all 4 hoops cleanly (-0.04m skirt)
    strip_len = 3.12
    sb.add_box((strip_len, 0.09, 0.90), (-0.28, 0.005, 0.0), mat="stone_trim")

    # 4 Swiss stainless inverted-U hoops spaced 0.80m apart (aligned along X, bikes park along Z)
    hoop_xs = [-1.48, -0.68, 0.12, 0.92]
    r_tube = 0.025
    h_top = 0.84
    hz = 0.34
    bend_r = 0.15

    for hx in hoop_xs:
        # Build smooth swept inverted-U path in YZ plane at X=hx
        pts = [(hx, 0.04, -hz), (hx, h_top - bend_r, -hz)]
        # Rear corner bend
        for i in range(1, 6):
            a = math.pi * 0.5 * (i / 6.0)
            pts.append((hx, (h_top - bend_r) + math.sin(a) * bend_r, -(hz - bend_r) - math.cos(a) * bend_r))
        pts.append((hx, h_top, -(hz - bend_r)))
        pts.append((hx, h_top,  (hz - bend_r)))
        # Front corner bend
        for i in range(1, 6):
            a = math.pi * 0.5 * (i / 6.0)
            pts.append((hx, (h_top - bend_r) + math.cos(a) * bend_r, (hz - bend_r) + math.sin(a) * bend_r))
        pts.append((hx, h_top - bend_r, hz))
        pts.append((hx, 0.04, hz))
        sb.add_tube_path(pts, radius=r_tube, segs=12, mat="metal_galv")

        # Lower horizontal anti-theft crossbar
        sb.add_cylinder(0.017, 0.017, hz * 2.0 - 0.02, (hx, 0.34, -hz + 0.01), segs=10, mat="metal_galv", axis="Z")

        # Anchored circular stainless base flanges + dark hex anchor bolts
        for fz in (-hz, hz):
            sb.add_cylinder(0.068, 0.068, 0.018, (hx, 0.05, fz), segs=12, mat="metal_galv", smooth_sides=False)
            for k in range(3):
                ba = k * 2.0 * math.pi / 3.0
                sb.add_cylinder(0.008, 0.008, 0.012, (hx + math.cos(ba) * 0.046, 0.068, fz + math.sin(ba) * 0.046),
                                segs=6, mat="metal_dark", smooth_sides=False)

    # Matching anthracite Swiss transit plaza bollard guarding the +X end of the bike bay
    bx, bz = 1.68, 0.0
    sb.add_cylinder(0.135, 0.125, 0.08, (bx, -0.04, bz), segs=16, mat="plinth_stone", smooth_sides=False)
    sb.add_cylinder(0.095, 0.095, 0.020, (bx, 0.04, bz), segs=16, mat="metal_galv", smooth_sides=False)
    sb.add_cylinder(0.062, 0.056, 0.80, (bx, 0.06, bz), segs=16, mat="metal_dark")
    # Twin crisp high-visibility white reflective collar rings
    sb.add_cylinder(0.0595, 0.059, 0.065, (bx, 0.61, bz), segs=16, mat="reflective_white")
    sb.add_cylinder(0.0585, 0.058, 0.065, (bx, 0.72, bz), segs=16, mat="reflective_white")
    # Chamfered domed crown cap
    sb.add_cylinder(0.056, 0.042, 0.036, (bx, 0.86, bz), segs=16, mat="metal_dark")
    sb.add_cylinder(0.042, 0.012, 0.022, (bx, 0.896, bz), segs=16, mat="metal_dark")

    return sb.finalize_object()


# ---------------------------------------------------------------------------
# Strict RSTR / RCGA / RDPR Placement Sampler inside wx=[-280,-20], wz=[310,520]
# ---------------------------------------------------------------------------
TILE_GRID = 16
TILE_SIZE = 192.0
ARENA_HALF = 1536.0
SURF_SIDEWALK = 2
SURF_CURB = 3
SURF_PLAZA = 4
FEAT_OUTER_SKIRT = 1 << 6
CARRIAGEWAY_FEAT_MASK = (1 << 0) | (1 << 1) | (1 << 2) | (1 << 4) | (1 << 7)

PROP_RADII = {
    "gare_hiking_fingerpost": 0.45,
    "gare_sbb_bus_shelter": 2.15,
    "gare_rail_buffer_and_cabinet": 1.65,
    "gare_level_crossing_and_prail": 0.90,
    "gare_bike_rack_and_bollard": 1.75,
}
PROP_Y_OFFSET = {
    "gare_hiking_fingerpost": -0.01,
    "gare_sbb_bus_shelter": -0.01,
    "gare_rail_buffer_and_cabinet": -0.01,
    "gare_level_crossing_and_prail": -0.01,
    "gare_bike_rack_and_bollard": -0.01,
}


class RstrSampler:
    def __init__(self, path: pathlib.Path) -> None:
        self.raw = path.read_bytes()
        if self.raw[:4] != b"RSTR":
            raise ValueError("Invalid RSTR magic")
        self.entries = [struct.unpack_from("<IIIIIII", self.raw, 40 + i * 28) for i in range(256)]
        self._cache: dict[tuple[int, int], list] = {}

    def _load(self, tx: int, tz: int) -> list:
        k = (tx, tz)
        if k in self._cache:
            return self._cache[k]
        if not (0 <= tx < 16 and 0 <= tz < 16):
            self._cache[k] = []
            return []
        off, clen, ulen, rv, ri, cv, ci = self.entries[tz * 16 + tx]
        if ri < 3:
            self._cache[k] = []
            return []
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
        self._cache[k] = tris
        return tris

    def sample(self, x: float, z: float):
        tx = int(math.floor((x + ARENA_HALF) / TILE_SIZE))
        tz = int(math.floor((z + ARENA_HALF) / TILE_SIZE))
        best = None
        for mnx, mxx, mnz, mxz, v0, v1, v2 in self._load(tx, tz):
            if x < mnx - 0.02 or x > mxx + 0.02 or z < mnz - 0.02 or z > mxz + 0.02:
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


class RcgaSampler:
    def __init__(self, tiles_dir: pathlib.Path) -> None:
        self.tiles_dir = tiles_dir
        self._cache: dict[tuple[int, int], list] = {}

    def _load(self, tx: int, tz: int) -> list:
        k = (tx, tz)
        if k in self._cache:
            return self._cache[k]
        fp = self.tiles_dir / f"city_{tx}_{tz}.rcga"
        if not fp.exists():
            self._cache[k] = []
            return []
        raw = fp.read_bytes()
        _, _, _, _, bcnt, _ = struct.unpack_from("<4sIIIII", raw, 0)
        p = zlib.decompress(raw[24:])
        off = 0
        bldgs = []
        total_slices = 0
        for _ in range(bcnt):
            bid, zcnt, lslot = struct.unpack_from("<HBB", p, off)
            ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", p, off + 4)
            fs = struct.unpack_from("<I", p, off + 28)[0]
            bldgs.append((ox, oy, oz, sx, sy, sz, fs, zcnt))
            total_slices += zcnt
            off += 36
        slices = [struct.unpack_from("<IIII", p, off + i * 16) for i in range(total_slices)]
        off += total_slices * 16
        tris = []
        for ox, oy, oz, sx, sy, sz, fs, zcnt in bldgs:
            for s in range(fs, fs + zcnt):
                rvc, ric, cvc, cic = slices[s]
                verts = []
                for vi in range(rvc):
                    qx, qy, qz = struct.unpack_from("<hhh", p, off + vi * 16)
                    verts.append((ox + qx * sx, oy + qy * sy, oz + qz * sz))
                off += rvc * 16
                if ric >= 3:
                    idxs = struct.unpack_from(f"<{ric}H", p, off)
                    for m in range(0, ric, 3):
                        a, b, c = verts[idxs[m]], verts[idxs[m + 1]], verts[idxs[m + 2]]
                        tris.append((
                            min(a[0], b[0], c[0]), max(a[0], b[0], c[0]),
                            min(a[2], b[2], c[2]), max(a[2], b[2], c[2]),
                            a, b, c,
                        ))
                off += ric * 2 + cvc * 16 + cic * 2
        self._cache[k] = tris
        return tris

    def inside_building(self, x: float, z: float, radius: float) -> bool:
        pad = radius + 2.0
        txs = {
            (int(math.floor((x + ox + ARENA_HALF) / TILE_SIZE)),
             int(math.floor((z + oz + ARENA_HALF) / TILE_SIZE)))
            for ox in (-pad, pad) for oz in (-pad, pad)
        }
        probes = [(x, z), (x + radius * 0.75, z), (x - radius * 0.75, z),
                  (x, z + radius * 0.75), (x, z - radius * 0.75)]
        for tx, tz in txs:
            for mnx, mxx, mnz, mxz, a, b, c in self._load(tx, tz):
                if x + radius < mnx or x - radius > mxx or z + radius < mnz or z - radius > mxz:
                    continue
                v0x, v0z = b[0] - a[0], b[2] - a[2]
                v1x, v1z = c[0] - a[0], c[2] - a[2]
                den = v0x * v1z - v0z * v1x
                if abs(den) <= 1e-4:
                    continue
                for px, pz in probes:
                    dx, dz = px - a[0], pz - a[2]
                    u = (dx * v1z - dz * v1x) / den
                    v = (v0x * dz - v0z * dx) / den
                    if u >= -0.02 and v >= -0.02 and u + v <= 1.02:
                        return True
        return False


def load_rdpr(path: pathlib.Path) -> list[tuple[int, float, float]]:
    raw = path.read_bytes()
    _, _, _, icnt, cbytes = struct.unpack_from("<4sIIII", raw, 0)
    unp = zlib.decompress(raw[24 : 24 + cbytes])
    out = []
    for i in range(icnt):
        k, tx, tz, vf, x, y, z, yaw, sc = struct.unpack_from("<BBBBfffff", unp, i * 24)
        if k != 0:
            out.append((k, x, z))
    return out


def generate_placements(out_path: pathlib.Path) -> list[dict]:
    rstr = RstrSampler(SION_DIR / "streets_sion.rstr")
    rcga = RcgaSampler(SION_DIR / "tiles")
    rdpr = load_rdpr(SION_DIR / "props_sion.rdpr")
    rdpr_zone = [p for p in rdpr if ZONE_X_MIN - 15 <= p[1] <= ZONE_X_MAX + 15 and ZONE_Z_MIN - 15 <= p[2] <= ZONE_Z_MAX + 15]

    def valid_spot(asset: str, x: float, z: float, allowed_surfs: set[int]) -> tuple[bool, float, str, str]:
        if not (ZONE_X_MIN <= x <= ZONE_X_MAX and ZONE_Z_MIN <= z <= ZONE_Z_MAX):
            return False, 0.0, "", "out_of_zone"
        s = rstr.sample(x, z)
        if s is None:
            return False, 0.0, "", "no_deck"
        y, surf, feat = s
        if surf not in allowed_surfs:
            return False, y, "", f"surf_{surf}"
        if feat & CARRIAGEWAY_FEAT_MASK:
            return False, y, "", f"feat_{feat}"
        r = PROP_RADII[asset]
        # Verify ring samples so large shelters / racks never overhang driving lanes or drop off curbs
        check_r = max(0.30, r * 0.60)
        for k in range(8):
            ang = k * math.pi * 0.25
            ps = rstr.sample(x + math.cos(ang) * check_r, z + math.sin(ang) * check_r)
            if ps is None or ps[1] not in allowed_surfs or (ps[2] & CARRIAGEWAY_FEAT_MASK):
                return False, y, "", "ring_edge"
            if abs(ps[0] - y) > 0.28:
                return False, y, "", "steep_step"
        if rcga.inside_building(x, z, r * 0.85):
            return False, y, "", "inside_building"
        for pk, px, pz in rdpr_zone:
            if math.hypot(px - x, pz - z) < r + 1.1:
                return False, y, "", "overlaps_rdpr"
        sname = "PLAZA" if surf == SURF_PLAZA else "SIDEWALK"
        return True, y, sname, "ok"

    # Curated anchor targets organized along real Gare de Sion sub-zones:
    # (asset, target_x, target_z, yaw_deg, search_radius, preferred_surfs)
    PLAZA = {SURF_PLAZA}
    PLAT = {SURF_PLAZA, SURF_SIDEWALK}
    SW = {SURF_SIDEWALK, SURF_PLAZA}

    desired: list[tuple[str, float, float, float, float, set[int]]] = [
        # --- Central SBB Platform Plaza (wide open PLAZA surrounded by rails, ~(-135..-90, 467..485)) ---
        ("gare_sbb_bus_shelter",         -118.0, 476.0,   18.0, 12.0, PLAZA),
        ("gare_sbb_bus_shelter",         -102.0, 472.0,   18.0, 12.0, PLAZA),
        ("gare_hiking_fingerpost",       -128.0, 480.0,   25.0, 10.0, PLAZA),
        ("gare_hiking_fingerpost",        -92.0, 468.0,  -40.0, 10.0, PLAZA),
        ("gare_bike_rack_and_bollard",   -110.0, 475.0,   18.0, 10.0, PLAZA),
        ("gare_rail_buffer_and_cabinet", -136.0, 482.0,  198.0, 12.0, PLAZA),
        ("gare_rail_buffer_and_cabinet",  -96.0, 470.0,   18.0, 12.0, PLAZA),

        # --- East Station Platform / Sidewalk Apron (~(-75..-25, 496..516)) ---
        ("gare_sbb_bus_shelter",          -52.0, 504.0,  180.0, 12.0, PLAT),
        ("gare_rail_buffer_and_cabinet",  -66.0, 506.0,   90.0, 12.0, PLAT),
        ("gare_rail_buffer_and_cabinet",  -32.0, 504.0,  -90.0, 12.0, PLAT),
        ("gare_hiking_fingerpost",        -44.0, 501.0,  135.0, 10.0, PLAT),
        ("gare_bike_rack_and_bollard",    -38.0, 511.0,    0.0, 12.0, PLAT),
        ("gare_level_crossing_and_prail", -58.0, 512.0,  180.0, 12.0, PLAT),
        ("gare_level_crossing_and_prail", -26.0, 498.0,  -90.0, 10.0, PLAT),

        # --- CarPostal / SmartShuttle Street NE (ref photo 2 zone, ~(-86..-26, 315..360)) ---
        ("gare_level_crossing_and_prail", -42.0, 330.0,  135.0, 12.0, SW),
        ("gare_sbb_bus_shelter",          -76.0, 324.0,  160.0, 12.0, SW),
        ("gare_hiking_fingerpost",        -84.0, 322.0,  120.0, 10.0, PLAZA),
        ("gare_bike_rack_and_bollard",    -54.0, 318.0,  160.0, 12.0, SW),
        ("gare_level_crossing_and_prail", -32.0, 344.0,  -45.0, 12.0, SW),
        ("gare_hiking_fingerpost",        -62.0, 336.0,  155.0, 12.0, SW),
        ("gare_bike_rack_and_bollard",    -36.0, 316.0,  162.0, 10.0, SW),

        # --- Station North Forecourt / Avenue Corridor (~(-175..-90, 314..368)) ---
        ("gare_sbb_bus_shelter",         -118.0, 320.0,  165.0, 14.0, SW),
        ("gare_sbb_bus_shelter",         -156.0, 322.0,  165.0, 14.0, SW),
        ("gare_bike_rack_and_bollard",   -102.0, 318.0,  165.0, 12.0, SW),
        ("gare_bike_rack_and_bollard",   -142.0, 318.0,  165.0, 12.0, SW),
        ("gare_hiking_fingerpost",       -132.0, 328.0,  165.0, 12.0, SW),
        ("gare_hiking_fingerpost",       -168.0, 338.0,  150.0, 12.0, SW),
        ("gare_level_crossing_and_prail",-108.0, 344.0,  -15.0, 14.0, SW),
        ("gare_level_crossing_and_prail", -84.0, 346.0,  -20.0, 12.0, SW),

        # --- West Approach along Avenue de la Gare (~(-278..-192, 314..465)) ---
        ("gare_sbb_bus_shelter",         -224.0, 320.0,  168.0, 14.0, SW),
        ("gare_bike_rack_and_bollard",   -206.0, 320.0,  168.0, 14.0, SW),
        ("gare_hiking_fingerpost",       -252.0, 324.0,  160.0, 14.0, SW),
        ("gare_level_crossing_and_prail",-270.0, 324.0,  140.0, 14.0, SW),
        ("gare_level_crossing_and_prail",-246.0, 466.0,  180.0, 16.0, SW),
        ("gare_rail_buffer_and_cabinet", -262.0, 466.0,    0.0, 16.0, SW),
        ("gare_hiking_fingerpost",       -236.0, 468.0,   90.0, 16.0, SW),
    ]

    accepted: list[dict] = []
    skipped = 0

    for asset, tx, tz, yaw, srad, surfs in desired:
        best_pt = None
        # Spiral search outwards from exact anchor target (0.0m, 1.5m, 3.0m, ...)
        r_steps = [0.0] + [1.5 * i for i in range(1, int(srad / 1.5) + 1)]
        for sr in r_steps:
            angles = [0.0] if sr == 0.0 else [k * (2.0 * math.pi / 16.0) for k in range(16)]
            for ang in angles:
                cx = round(tx + math.cos(ang) * sr, 2)
                cz = round(tz + math.sin(ang) * sr, 2)
                ok, y, sname, _ = valid_spot(asset, cx, cz, surfs)
                if not ok:
                    continue
                rad = PROP_RADII[asset]
                coll = False
                for other in accepted:
                    orad = PROP_RADII[other["asset"]]
                    if math.hypot(other["x"] - cx, other["z"] - cz) < (rad + orad + 0.85):
                        coll = True
                        break
                if not coll:
                    best_pt = (cx, cz, y, sname)
                    break
            if best_pt is not None:
                break

        if best_pt is None:
            skipped += 1
            continue

        cx, cz, y, sname = best_pt
        accepted.append({
            "kit": "props/avenue_de_la_gare",
            "asset": asset,
            "group": "avenue_de_la_gare",
            "x": cx,
            "y": round(y, 3),
            "z": cz,
            "surface": sname,
            "yOffset": PROP_Y_OFFSET[asset],
            "yawDeg": round(yaw, 1),
            "scale": 1.0,
            "alignToSlope": False,
            "cullDistM": 260.0,
            "shadow": True,
        })

    doc = {
        "version": 1,
        "zone": "avenue_de_la_gare",
        "bounds": {
            "x": [ZONE_X_MIN, ZONE_X_MAX],
            "z": [ZONE_Z_MIN, ZONE_Z_MAX],
        },
        "notes": (
            "Gare de Sion / Place de la Gare Zone 1 curated props sampled against "
            "streets_sion.rstr SIDEWALK/PLAZA decks with zero building or RDPR overlaps. "
            "Photo-matched to gare_de_sion_tracks_platforms.jpg and downtown_sion_carpostal_street.jpg."
        ),
        "counts": dict(sorted(Counter(p["asset"] for p in accepted).items())),
        "placements": accepted,
    }
    out_path.write_text(json.dumps(doc, indent=2) + "\n", encoding="utf-8")
    print(f"PLACEMENTS: {len(accepted)} accepted ({skipped} skipped) -> {out_path}")
    return accepted


# ---------------------------------------------------------------------------
# GLB Export & Strict doubleSided=false Verification
# ---------------------------------------------------------------------------
def export_glb_verified(obj: bpy.types.Object, out_path: pathlib.Path) -> dict:
    bpy.ops.object.select_all(action="DESELECT")
    obj.select_set(True)
    bpy.context.view_layer.objects.active = obj

    bpy.ops.export_scene.gltf(
        filepath=str(out_path),
        export_format="GLB",
        use_selection=True,
        export_yup=True,
        export_apply=True,
        export_texcoords=True,
        export_normals=True,
        export_materials="EXPORT",
    )

    # Verify GLB JSON chunk directly: doubleSided must be false (absent or False) on every material
    raw = out_path.read_bytes()
    magic, ver, total_len = struct.unpack_from("<III", raw, 0)
    assert magic == 0x46546C67 and ver == 2, f"Invalid GLB header: {out_path}"
    jlen, jtype = struct.unpack_from("<II", raw, 12)
    assert jtype == 0x4E4F534A, f"First chunk not JSON: {out_path}"
    gltf_json = json.loads(raw[20 : 20 + jlen].decode("utf-8"))
    ds_mats = [m.get("name") for m in gltf_json.get("materials", []) if m.get("doubleSided", False)]
    if ds_mats:
        raise RuntimeError(f"{out_path.name} has doubleSided=true materials: {ds_mats}")

    return {
        "file": out_path.name,
        "bytes": len(raw),
        "doubleSided_true": ds_mats,
        "gltf_materials": [m.get("name") for m in gltf_json.get("materials", [])],
    }


# ---------------------------------------------------------------------------
# Labeled 5-Prop Cycles Contact Sheet Renderer
# ---------------------------------------------------------------------------
def render_contact_sheet(objs: list[bpy.types.Object], sheet_path: pathlib.Path) -> None:
    scene = bpy.context.scene
    scene.render.engine = "CYCLES"
    scene.cycles.device = "CPU"
    scene.cycles.samples = 48
    scene.cycles.use_denoising = False
    scene.render.resolution_x = 2200
    scene.render.resolution_y = 720
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"

    # Bright studio alpine daylight world
    world = bpy.data.worlds.new("SheetWorld")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg:
        bg.inputs["Color"].default_value = (0.76, 0.82, 0.90, 1.0)
        bg.inputs["Strength"].default_value = 0.95

    # Sun + soft fill light
    sun_data = bpy.data.lights.new("Sun", type="SUN")
    sun_data.energy = 3.2
    sun_data.angle = math.radians(2.0)
    sun = bpy.data.objects.new("Sun", sun_data)
    sun.rotation_euler = (math.radians(52), math.radians(12), math.radians(-38))
    bpy.context.collection.objects.link(sun)

    fill_data = bpy.data.lights.new("Fill", type="AREA")
    fill_data.energy = 120.0
    fill_data.size = 10.0
    fill = bpy.data.objects.new("Fill", fill_data)
    fill.location = (-8.0, -10.0, 5.5)
    fill.rotation_euler = (math.radians(64), 0.0, math.radians(-32))
    bpy.context.collection.objects.link(fill)

    # Studio neutral ground plane at Z=0
    bpy.ops.mesh.primitive_plane_add(size=60.0, location=(0.0, 0.0, 0.0))
    ground = bpy.context.active_object
    gm = bpy.data.materials.new("sheet_ground")
    gm.use_nodes = True
    gbsdf = gm.node_tree.nodes.get("Principled BSDF")
    gbsdf.inputs["Base Color"].default_value = (0.34, 0.35, 0.36, 1.0)
    gbsdf.inputs["Roughness"].default_value = 0.92
    ground.data.materials.append(gm)

    # Arrange 5 props cleanly along X with generous margins & slight 3/4 turn
    # (x_pos, yaw_deg_bl, scale_vis, label)
    layout = [
        (-8.8,  14.0, 1.00, "1. gare_hiking_fingerpost"),
        (-4.5,  18.0, 0.90, "2. gare_sbb_bus_shelter"),
        ( 0.3,  24.0, 1.00, "3. gare_rail_buffer_and_cabinet"),
        ( 4.5,  16.0, 1.00, "4. gare_level_crossing_and_prail"),
        ( 8.6,  20.0, 0.96, "5. gare_bike_rack_and_bollard"),
    ]

    label_mat = bpy.data.materials.new("label_dark")
    label_mat.use_nodes = True
    lbsdf = label_mat.node_tree.nodes.get("Principled BSDF")
    lbsdf.inputs["Base Color"].default_value = (0.04, 0.04, 0.05, 1.0)
    lbsdf.inputs["Roughness"].default_value = 0.8

    for obj, (xp, yaw_bl, sc, text) in zip(objs, layout):
        obj.location = (xp, 0.0, 0.0)
        obj.rotation_euler = (0.0, 0.0, math.radians(yaw_bl))
        obj.scale = (sc, sc, sc)

        # Crisp 3D floor caption right in front of each prop
        bpy.ops.object.text_add(location=(xp, -2.65, 0.015), rotation=(math.radians(90.0), 0.0, 0.0))
        tobj = bpy.context.active_object
        tobj.data.body = text
        tobj.data.size = 0.25
        tobj.data.align_x = "CENTER"
        tobj.data.extrude = 0.006
        tobj.data.materials.append(label_mat)

    # Wide crisp studio telephoto framing capturing ALL 5 props + full labels
    cam_data = bpy.data.cameras.new("SheetCam")
    cam_data.lens = 40.0
    cam = bpy.data.objects.new("SheetCam", cam_data)
    cam.location = (0.0, -28.0, 3.6)
    direction = Vector((0.0, 0.0, 1.25)) - cam.location
    cam.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
    bpy.context.collection.objects.link(cam)
    scene.camera = cam

    sheet_path.parent.mkdir(parents=True, exist_ok=True)
    scene.render.filepath = str(sheet_path)
    bpy.ops.render.render(write_still=True)
    print(f"SHEET: rendered -> {sheet_path}")


# ---------------------------------------------------------------------------
# Entrypoint
# ---------------------------------------------------------------------------
def parse_args() -> argparse.Namespace:
    argv = sys.argv
    if "--" in argv:
        argv = argv[argv.index("--") + 1 :]
    else:
        argv = []
    ap = argparse.ArgumentParser()
    ap.add_argument("--out-dir", type=pathlib.Path, default=DEFAULT_OUT_DIR)
    ap.add_argument("--sheet", type=pathlib.Path, default=None)
    return ap.parse_args(argv)


def main() -> int:
    args = parse_args()
    out_dir: pathlib.Path = args.out_dir
    out_dir.mkdir(parents=True, exist_ok=True)

    # Clean factory scene
    bpy.ops.wm.read_factory_settings(use_empty=True)
    mats = ensure_materials()

    builders = [
        build_hiking_fingerpost,
        build_sbb_bus_shelter,
        build_rail_buffer_and_cabinet,
        build_level_crossing_and_prail,
        build_bike_rack_and_bollard,
    ]

    objs: list[bpy.types.Object] = []
    total_bytes = 0
    metrics = []
    for fn in builders:
        obj, stats = fn(mats)
        objs.append(obj)
        assert stats["non_manifold_edges"] == 0, f"{stats['name']} has non-manifold edges: {stats['non_manifold_edges']}"
        assert stats["boundary_edges"] == 0, f"{stats['name']} has boundary edges: {stats['boundary_edges']}"
        assert stats["zero_area_faces"] == 0, f"{stats['name']} has zero-area faces: {stats['zero_area_faces']}"
        exp = export_glb_verified(obj, out_dir / f"{stats['name']}.glb")
        total_bytes += exp["bytes"]
        stats.update(exp)
        metrics.append(stats)
        print(
            f"GLB {stats['file']}: {stats['tris']} tris, {stats['bytes']} B, "
            f"nm={stats['non_manifold_edges']}, bnd={stats['boundary_edges']}, "
            f"mats={len(stats['materials'])}, bounds_y={stats['bounds_gltf']['y']}"
        )

    assert total_bytes <= MAX_TOTAL_GLB_BYTES, f"Total GLB size {total_bytes} > {MAX_TOTAL_GLB_BYTES}"
    print(f"TOTAL GLB BYTES: {total_bytes} / {MAX_TOTAL_GLB_BYTES} ({total_bytes / 1024:.1f} KiB)")

    placements = generate_placements(out_dir / "placements.json")
    assert 25 <= len(placements) <= 40, f"Expected 25-40 placements, got {len(placements)}"

    if args.sheet is not None:
        render_contact_sheet(objs, args.sheet)

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
