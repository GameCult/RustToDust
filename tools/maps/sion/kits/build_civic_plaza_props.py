"""Reproducible Blender Python generator for Sion civic plaza & commercial street prop kit.

Authors 12 watertight, closed 2-manifold glTF 2.0 (.glb) props photo-matched against
real geotagged Sion reference photography:
  - Place des Theatres (place_des_theatres_fountain.jpg)
  - Place du Midi (place_du_midi_smartshuttle_plaza.jpg)
  - Rue de Lausanne downtown (rue_de_lausanne_downtown.jpg)
  - Rue de Lausanne / Planta junction (rue_de_lausanne_planta_junction.jpg)

Props generated into --out-dir (default: assets/kits/sion/civic_plaza):
  1. civic_plaza_theatres_fountain.glb    - Octagonal stepped Valais granite plinth + convex bowl + iron spout
  2. civic_plaza_water_jet_basin.glb      - Place du Midi dark bronze square water-jet plinth + 6x6 brass nozzles
  3. civic_plaza_smartshuttle_totem.glb   - CarPostal SmartShuttle yellow/white louvered transit totem
  4. civic_plaza_cafe_set.glb             - Bistro cafe table + 2 red slatted folding chairs
  5. civic_plaza_cafe_parasol.glb         - Octagonal cream-white cafe parasol with weighted stone base
  6. civic_plaza_planter_box.glb          - Tapered cafe planter box with sculpted alpine boxwood shrub
  7. civic_plaza_curved_bench.glb         - Place du Midi curved carved granite civic bench
  8. civic_plaza_crosswalk_bollard.glb    - Swiss anthracite crosswalk bollard with reflective collars
  9. civic_plaza_streetlamp_goblet.glb    - Sion tapered pedestrian goblet/trumpet streetlamp (4.38 m)
 10. civic_plaza_wall_lamp_bracket.glb    - Wall-mounted heritage scrolled iron lantern bracket (Z=0 mount)
 11. civic_plaza_street_bin.glb           - Cylindrical charcoal Swiss waste bin with domed hood & red collar
 12. civic_plaza_market_canopy.glb        - White peaked 3x3 m Rue de Lausanne market pavilion tent

Coordinate contract (glTF Y-up exported via export_yup=True):
  +X = right, +Y = up (ground Y = 0.0; fountain plinths carry a -0.12 m slope skirt), +Z = front/outward.
  Wall-mounted lamp bracket mounts flush against Z = 0.0 and projects into +Z.
  Internal glTF -> Blender transform: (x, y, z) -> (x, -z, y).

Usage:
  blender --background --factory-startup --python tools/maps/sion/kits/build_civic_plaza_props.py -- \
      --out-dir assets/kits/sion/civic_plaza \
      --manifest assets/kits/sion/civic_plaza/manifest.json \
      --preview-dir <preview_dir>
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
from mathutils import Matrix, Vector

# ---------------------------------------------------------------------------
# Semantic PBR Materials
# ---------------------------------------------------------------------------
# Shared material names match build_oldtown_heritage.py / build_swiss_crepis.py
# so the consolidator's shader pipeline recognizes them automatically.
# Additional civic-specific names carry exact sRGB-tuned linear preview colors.
SEMANTIC_MATERIALS: dict[str, tuple[tuple[float, float, float, float], float, float, float]] = {
    # name:                (linear RGBA,                       metallic, roughness, emission_strength)
    "stone_trim":          ((0.36, 0.34, 0.30, 1.0),           0.02,     0.86,      0.0),   # Bush-hammered Valais granite (AgX-tuned)
    "plinth_stone":        ((0.20, 0.19, 0.175, 1.0),          0.02,     0.90,      0.0),   # Darker Valais granite/cobble curb
    "concrete_slab":       ((0.35, 0.34, 0.32, 1.0),           0.03,     0.86,      0.0),   # Honed apron stone / weighted base
    "metal_dark":          ((0.055, 0.056, 0.060, 1.0),        0.78,     0.42,      0.0),   # Anthracite forged iron / luminaire
    "metal_galv":          ((0.46, 0.49, 0.52, 1.0),           0.84,     0.34,      0.0),   # Brushed aluminum / zinc louvers
    "window_glass":        ((0.18, 0.22, 0.26, 1.0),           0.08,     0.14,      0.0),   # Frosted/clear heritage lantern glass
    "frame_light":         ((0.83, 0.82, 0.79, 1.0),           0.00,     0.48,      0.0),   # Crisp Swiss white powder-coat panel
    "awning_primary":      ((0.29, 0.065, 0.060, 1.0),         0.00,     0.84,      0.0),   # Heritage burgundy accent
    # Civic plaza-specific semantic PBR slots:
    "bronze_patina":       ((0.115, 0.088, 0.062, 1.0),        0.72,     0.36,      0.0),   # Place du Midi weathered bronze basin
    "brass_nozzle":        ((0.62, 0.48, 0.22, 1.0),           0.88,     0.28,      0.0),   # Machined brass water-jet nozzles
    "water_dark":          ((0.022, 0.044, 0.056, 1.0),        0.12,     0.05,      0.0),   # Reflective dark alpine fountain water
    "cobble_apron":        ((0.16, 0.155, 0.15, 1.0),          0.02,     0.90,      0.0),   # Inner radial dark-grey cobble apron
    "transit_yellow":      ((0.92, 0.58, 0.02, 1.0),           0.08,     0.32,      0.0),   # Swiss CarPostal / SmartShuttle yellow
    "reflective_white":    ((0.90, 0.90, 0.88, 1.0),           0.15,     0.25,      0.0),   # High-visibility bollard collar
    "canvas_white":        ((0.84, 0.81, 0.75, 1.0),           0.00,     0.86,      0.0),   # Cream-white cafe parasol & tent canvas
    "cafe_red":            ((0.46, 0.055, 0.055, 1.0),         0.12,     0.42,      0.0),   # Rue de Lausanne red bistro chairs
    "bin_bag_red":         ((0.55, 0.04, 0.04, 1.0),           0.00,     0.58,      0.0),   # Red civic waste-bin liner collar
    "planter_body":        ((0.15, 0.145, 0.145, 1.0),         0.08,     0.68,      0.0),   # Dark mineral architectural planter
    "soil_dark":           ((0.09, 0.068, 0.048, 1.0),         0.00,     0.95,      0.0),   # Damp potting soil
    "foliage_shrub":       ((0.095, 0.175, 0.062, 1.0),        0.00,     0.80,      0.0),   # Alpine boxwood foliage
    "foliage_deep":        ((0.055, 0.115, 0.040, 1.0),        0.00,     0.84,      0.0),   # Shaded inner boxwood sprigs
    "lamp_emissive":       ((0.98, 0.91, 0.74, 1.0),           0.00,     0.18,      1.6),   # Warm LED luminaire diffuser cone
    "display_dark":        ((0.025, 0.032, 0.042, 1.0),        0.18,     0.16,      0.0),   # Recessed transit screen bezel
}

TRI_BUDGETS: dict[str, tuple[int, int]] = {
    "civic_plaza_theatres_fountain":   (700, 2400),
    "civic_plaza_water_jet_basin":     (500, 1700),
    "civic_plaza_smartshuttle_totem":  (180, 650),
    "civic_plaza_cafe_set":            (600, 2400),
    "civic_plaza_cafe_parasol":        (280, 950),
    "civic_plaza_planter_box":         (300, 1800),
    "civic_plaza_curved_bench":        (200, 700),
    "civic_plaza_crosswalk_bollard":   (120, 460),
    "civic_plaza_streetlamp_goblet":   (380, 1200),
    "civic_plaza_wall_lamp_bracket":   (420, 1400),
    "civic_plaza_street_bin":          (320, 1100),
    "civic_plaza_market_canopy":       (200, 700),
}


def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def ensure_materials() -> dict[str, bpy.types.Material]:
    mats: dict[str, bpy.types.Material] = {}
    for name, (rgba, metallic, roughness, emit) in SEMANTIC_MATERIALS.items():
        mat = bpy.data.materials.get(name)
        if mat is None:
            mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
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
            if name in ("water_dark", "window_glass"):
                bsdf.inputs["Specular IOR Level"].default_value = 0.88
            else:
                bsdf.inputs["Specular IOR Level"].default_value = 0.50
        if emit > 0.0 and "Emission Color" in bsdf.inputs and "Emission Strength" in bsdf.inputs:
            bsdf.inputs["Emission Color"].default_value = rgba
            bsdf.inputs["Emission Strength"].default_value = emit
        mats[name] = mat
    return mats


# ---------------------------------------------------------------------------
# Watertight Closed 2-Manifold Prop Builder (glTF Y-up coordinates)
# ---------------------------------------------------------------------------

class PropBuilder:
    """Accumulates strictly closed, outward-wound 2-manifold solids in glTF space
    with metric UVs (1 UV = 1 m, right-handed tangent frame) and AO in COLOR_0."""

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
            ref = Vector((0.0, 1.0, 0.0))
            t = ref.cross(n).normalized()
            b = n.cross(t).normalized()
        elif ax >= ay:
            ref = Vector((0.0, 1.0, 0.0))
            t = ref.cross(n).normalized()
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
    ) -> list[bmesh.types.BMFace]:
        vg = [Vector((float(p[0]), float(p[1]), float(p[2]))) for p in verts_g]
        f_pts = [[vg[i] for i in f] for f in faces_idx]
        vol = self._signed_volume(f_pts)
        flip = vol < 0.0

        bverts = [self.bm.verts.new(g2b(p)) for p in vg]
        created: list[bmesh.types.BMFace] = []
        for fi, idxs in enumerate(faces_idx):
            mat_name = face_mats[fi] if isinstance(face_mats, list) else face_mats
            ao_val = face_ao[fi] if isinstance(face_ao, list) else face_ao
            if flip:
                idxs = tuple(reversed(idxs))
            pts = [vg[i] for i in idxs]
            face = self.bm.faces.new([bverts[i] for i in idxs])
            self._apply_metric_uv(face, pts, ao_val, mat_name)
            face.smooth = bool(smooth_faces and fi in smooth_faces)
            created.append(face)
        return created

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
            (4, 5, 6, 7),  # +Z
            (1, 0, 3, 2),  # -Z
            (5, 1, 2, 6),  # +X
            (0, 4, 7, 3),  # -X
            (7, 6, 2, 3),  # +Y
            (0, 1, 5, 4),  # -Y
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
        """Closed chamfered box centered at (cx, y0+hy/2, cz) with full height hy and horizontal bevel ch."""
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
            # 8-point chamfered rectangle CCW viewed from +Y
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
        faces: list[tuple[int, ...]] = []
        # Bottom cap (-Y)
        faces.append(tuple(range(n - 1, -1, -1)))
        # Side rings
        for ri in range(len(rings) - 1):
            b0 = ri * n
            b1 = (ri + 1) * n
            for i in range(n):
                j = (i + 1) % n
                faces.append((b0 + i, b0 + j, b1 + j, b1 + i))
        # Top cap (+Y)
        top = (len(rings) - 1) * n
        faces.append(tuple(range(top, top + n)))
        # Wait: ensure bottom/top orientation matches +vol via signed volume check in add_closed_polyhedron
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
        """Revolved closed 2-manifold solid around vertical Y axis at (cx, cz).
        Every radius in profile_ry must be > 1e-4; pole caps are stitched cleanly."""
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
        # Side quads
        for ri in range(len(profile_ry) - 1):
            rmat = mat[min(ri, len(mat) - 1)] if isinstance(mat, list) else mat
            b0 = ri * segs
            b1 = (ri + 1) * segs
            for i in range(segs):
                j = (i + 1) % segs
                fi = len(faces)
                faces.append((b0 + i, b1 + i, b1 + j, b0 + j))
                fmats.append(rmat)
                if smooth:
                    smooth_set.add(fi)
        # Bottom fan
        bmat = cap_bottom_mat or default_mat
        for i in range(segs):
            j = (i + 1) % segs
            faces.append((b_pole_idx, i, j))
            fmats.append(bmat)
        # Top fan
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
        """Extrude a convex/star-shaped CCW 2D polygon in XZ vertically from y0 to y1."""
        n = len(poly_xz)
        area = sum(
            poly_xz[i][0] * poly_xz[(i + 1) % n][1] - poly_xz[(i + 1) % n][0] * poly_xz[i][1]
            for i in range(n)
        )
        pts = list(poly_xz) if area < 0 else list(reversed(poly_xz))  # CCW looking down +Y in RHS (X, Z)
        verts = [Vector((x, y0, z)) for x, z in pts] + [Vector((x, y1, z)) for x, z in pts]
        if xform is not None:
            verts = [xform @ v for v in verts]
        faces: list[tuple[int, ...]] = []
        fmats: list[str] = []
        smooth_set: set[int] = set()
        # Bottom (-Y)
        faces.append(tuple(range(n - 1, -1, -1)))
        fmats.append(mat_bottom or mat)
        # Top (+Y)
        faces.append(tuple(range(n, 2 * n)))
        fmats.append(mat_top or mat)
        # Sides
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
        """Stitch a closed toroidal/hollow-ring 2-manifold shell through a cyclic list of
        same-length XZ polygon loops at given Y heights (e.g., hollow square/octagonal basin)."""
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
            b0 = ri * n
            b1 = rn * n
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
        """Closed swept tube along 3D glTF polyline using parallel-transport framing."""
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

        # Initial normal perpendicular to tangent[0]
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
                # Re-orthogonalize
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
            b0 = i * segs
            b1 = inext * segs
            for j in range(segs):
                jn = (j + 1) % segs
                fi = len(faces)
                faces.append((b0 + j, b0 + jn, b1 + jn, b1 + j))
                if smooth:
                    smooth_set.add(fi)
        if not closed:
            # Start cap
            faces.append(tuple(range(segs - 1, -1, -1)))
            # End cap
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
        lump: float = 0.14,
        rings: int = 4,
        segs: int = 8,
    ):
        """Low-poly closed watertight ellipsoid/foliage mound or river cobble."""
        cx, cy, cz = center
        verts: list[Vector] = []
        # Bottom pole
        verts.append(Vector((cx, cy - ry, cz)))
        # Intermediate latitude rings
        for ri in range(1, rings):
            theta = math.pi * ri / rings  # 0 (bottom) -> pi (top)
            sy = -math.cos(theta)
            sr = math.sin(theta)
            for si in range(segs):
                phi = 2.0 * math.pi * si / segs
                wob = 1.0 + lump * (
                    math.sin(phi * 3.0 + seed) * math.cos(theta * 2.0 + seed * 0.7) * 0.65
                    + math.cos(phi * 2.0 - seed * 1.3) * 0.35
                )
                vx = cx + rx * sr * math.cos(phi) * wob
                vy = cy + ry * sy * (0.95 + 0.08 * math.sin(phi * 2.0 + seed))
                vz = cz + rz * sr * math.sin(phi) * wob
                verts.append(Vector((vx, vy, vz)))
        # Top pole
        top_idx = len(verts)
        verts.append(Vector((cx, cy + ry, cz)))

        faces: list[tuple[int, ...]] = []
        smooth_set: set[int] = set()
        # Bottom cap
        for si in range(segs):
            sn = (si + 1) % segs
            fi = len(faces)
            faces.append((0, 1 + sn, 1 + si))
            smooth_set.add(fi)
        # Middle bands
        for ri in range(rings - 2):
            b0 = 1 + ri * segs
            b1 = 1 + (ri + 1) * segs
            for si in range(segs):
                sn = (si + 1) % segs
                fi = len(faces)
                faces.append((b0 + si, b0 + sn, b1 + sn, b1 + si))
                smooth_set.add(fi)
        # Top cap
        lb = 1 + (rings - 2) * segs
        for si in range(segs):
            sn = (si + 1) % segs
            fi = len(faces)
            faces.append((top_idx, lb + si, lb + sn))
            smooth_set.add(fi)
        self.add_closed_polyhedron(verts, faces, mat, ao, smooth_set)

    def validate_and_finish(self) -> tuple[bpy.types.Object, dict]:
        # Remove exact duplicate vertices created by helper seams? No — each shell
        # is already welded within its own add_closed_polyhedron call! Keep shells clean.
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces)

        # Verify strict watertight 2-manifoldness & zero degenerates
        boundary_edges = sum(1 for e in self.bm.edges if len(e.link_faces) == 1)
        non_manifold_edges = sum(1 for e in self.bm.edges if len(e.link_faces) > 2)
        zero_area_faces = sum(1 for f in self.bm.faces if f.calc_area() < 1e-8)

        # Triangulate copy for accurate triangle-level degeneracy & signed volume check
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

        # Convert Blender vertex normals cleanly and mark sharp angles where face.smooth is False
        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.scene.collection.objects.link(obj)
        mesh.update()

        if boundary_edges or non_manifold_edges or degen_tris or total_vol <= 0.0:
            raise RuntimeError(
                f"[{self.name}] VALIDATION FAILED: "
                f"boundary={boundary_edges} non_manifold={non_manifold_edges} "
                f"zero_faces={zero_area_faces} degen_tris={degen_tris} signed_vol={total_vol:.6f}"
            )
        report = {
            "boundaryEdges": boundary_edges,
            "nonManifoldEdges": non_manifold_edges,
            "degenerateTris": degen_tris,
            "signedVolumeM3": round(total_vol, 5),
            "triangles": tri_count,
        }
        return obj, report


def _poly_ngon(r: float, n: int, phase: float = math.pi / 8.0) -> list[tuple[float, float]]:
    return [(r * math.cos(phase + 2.0 * math.pi * i / n), r * math.sin(phase + 2.0 * math.pi * i / n)) for i in range(n)]


def _poly_square_chamfer(half: float, ch: float) -> list[tuple[float, float]]:
    """8-point chamfered square centered at origin."""
    h = float(half)
    c = min(float(ch), h * 0.45)
    return [
        (-h + c,  h), ( h - c,  h),
        ( h,  h - c), ( h, -h + c),
        ( h - c, -h), (-h + c, -h),
        (-h, -h + c), (-h,  h - c),
    ]


# ---------------------------------------------------------------------------
# 12 Photo-Matched Sion Civic Plaza & Commercial Street Props
# ---------------------------------------------------------------------------

def build_theatres_fountain(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Place des Theatres: two-stepped octagonal Valais granite curb plinth,
    radial cobble apron, round cast-iron manhole cover, square granite pedestal,
    iconic convex-tapered square Valais granite bowl, dark water, river cobbles,
    and vertical wrought-iron standpipe spout."""
    pb = PropBuilder("civic_plaza_theatres_fountain", mats)

    # Outer octagonal Step 1 (flat-to-flat ~3.88 m -> vertex radius ~2.10 m)
    # Carries -0.12 m foundation skirt so sloped plaza edges never float.
    oct_step1 = _poly_ngon(2.10, 8, math.pi / 8.0)
    oct_step1_top = _poly_ngon(2.07, 8, math.pi / 8.0)
    pb.add_hollow_ring_loft([
        (oct_step1, -0.12),
        (oct_step1,  0.115),
        (oct_step1_top, 0.145),
        (_poly_ngon(1.74, 8, math.pi / 8.0), 0.145),
        (_poly_ngon(1.74, 8, math.pi / 8.0), -0.12),
    ], ["stone_trim", "stone_trim", "stone_trim", "stone_trim", "stone_trim"], ao=0.92)

    # Inner octagonal Step 2 (flat-to-flat ~3.18 m -> vertex radius ~1.72 m), framing cobble apron
    pb.add_hollow_ring_loft([
        (_poly_ngon(1.72, 8, math.pi / 8.0), 0.10),
        (_poly_ngon(1.72, 8, math.pi / 8.0), 0.255),
        (_poly_ngon(1.68, 8, math.pi / 8.0), 0.285),
        (_poly_ngon(1.36, 8, math.pi / 8.0), 0.285),
        (_poly_ngon(1.36, 8, math.pi / 8.0), 0.10),
    ], ["stone_trim", "stone_trim", "stone_trim", "plinth_stone", "stone_trim"], ao=0.93)

    # Radial dark-grey cobblestone apron solid slab filling inside Step 2
    pb.add_prism_y(_poly_ngon(1.39, 8, math.pi / 8.0), -0.10, 0.265, "cobble_apron", ao=0.88)

    # Flush dark cast-iron inspection manhole cover in front (+Z) of pedestal
    pb.add_lathe(
        [(0.235, 0.255), (0.235, 0.278), (0.220, 0.283)],
        segs=16, mat="metal_dark", ao=0.78, smooth=False, cx=0.0, cz=0.82
    )
    # Recessed cast-iron inner lid + subtle cross tread bars
    pb.add_lathe(
        [(0.195, 0.279), (0.195, 0.287)],
        segs=14, mat="bronze_patina", ao=0.74, smooth=False, cx=0.0, cz=0.82
    )
    for k in range(3):
        ang = k * math.pi / 3.0
        xf = Matrix.Translation((0.0, 0.286, 0.82)) @ Matrix.Rotation(ang, 4, "Y")
        pb.add_box(-0.16, 0.0, -0.010, 0.16, 0.008, 0.010, "metal_dark", ao=0.72, xform=xf)

    # Square cut-granite pedestal beneath the curved fountain bowl
    pb.add_chamfer_box(0.0, 0.255, 0.0, 0.34, 0.235, 0.34, 0.025, "stone_trim", ao=0.84)

    # Iconic convex-tapered square Valais granite basin bowl (thick chamfered walls!)
    # Smoothly lofted 7-step exterior convex curve for monolithic carved silhouette.
    bowl_rings = [
        (_poly_square_chamfer(0.31, 0.055), 0.47),
        (_poly_square_chamfer(0.39, 0.068), 0.54),
        (_poly_square_chamfer(0.455, 0.075), 0.63),
        (_poly_square_chamfer(0.505, 0.080), 0.74),
        (_poly_square_chamfer(0.545, 0.084), 0.86),
        (_poly_square_chamfer(0.572, 0.086), 0.99),
        (_poly_square_chamfer(0.580, 0.086), 1.11),
        (_poly_square_chamfer(0.572, 0.085), 1.158),
        (_poly_square_chamfer(0.550, 0.082), 1.175),  # outer chamfered lip
        (_poly_square_chamfer(0.455, 0.055), 1.175),  # inner rim
        (_poly_square_chamfer(0.440, 0.050), 1.155),  # inner wall chamfer
        (_poly_square_chamfer(0.415, 0.045), 0.90),   # inner floor
        (_poly_square_chamfer(0.28, 0.045), 0.47),    # hidden underside bridge back to ring 0
    ]
    pb.add_hollow_ring_loft(bowl_rings, "stone_trim", ao=0.93, smooth_quads=True)
    # Inner dark granite floor plug closing bowl center solidly
    pb.add_chamfer_box(0.0, 0.47, 0.0, 0.30, 0.44, 0.30, 0.04, "plinth_stone", ao=0.72)

    # Dark alpine water surface slab inside basin at y=1.10
    pb.add_prism_y(_poly_square_chamfer(0.442, 0.048), 1.05, 1.10, "water_dark", ao=0.95)

    # Subtle rounded river cobbles resting on rim corners (as in real Place des Theatres photo)
    pb.add_icosphere_cluster((-0.26, 1.165, 0.38), 0.11, 0.055, 0.085, "concrete_slab", ao=0.88, seed=1.1, lump=0.10, rings=4, segs=8)
    pb.add_icosphere_cluster(( 0.25, 1.165, 0.39), 0.12, 0.058, 0.082, "concrete_slab", ao=0.88, seed=2.4, lump=0.12, rings=4, segs=8)
    pb.add_icosphere_cluster((-0.44, 1.185, 0.45), 0.055, 0.032, 0.046, "frame_light", ao=0.94, seed=3.7, lump=0.08, rings=3, segs=7)

    # Vertical wrought-iron standpipe spout centered near back edge (-Z) matching real photo height
    pb.add_lathe(
        [(0.048, 0.96), (0.048, 1.09), (0.032, 1.12), (0.028, 1.30), (0.036, 1.31), (0.036, 1.34), (0.023, 1.358)],
        segs=10, mat="metal_dark", ao=0.88, smooth=True, cx=0.0, cz=-0.34
    )
    # Short angled discharge nozzle pointing forward (+Z) over water
    pb.add_tube(
        [(0.0, 1.31, -0.32), (0.0, 1.305, -0.245), (0.0, 1.28, -0.21)],
        radius=[0.015, 0.013, 0.011], segs=8, mat="metal_dark", ao=0.90, smooth=True
    )

    return pb.validate_and_finish()


def build_water_jet_basin(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Place du Midi foreground: raised dark weathered-bronze square water-jet fountain plinth
    surrounded by a low dark trough curb, side access hatch panel, and 6x6 flush brass nozzles."""
    pb = PropBuilder("civic_plaza_water_jet_basin", mats)

    # Outer dark granite basin curb surround (with -0.10 m ground skirt)
    outer_sq = _poly_square_chamfer(1.48, 0.03)
    inner_sq = _poly_square_chamfer(1.33, 0.025)
    pb.add_hollow_ring_loft([
        (outer_sq, -0.10),
        (outer_sq,  0.075),
        (_poly_square_chamfer(1.465, 0.03), 0.095),
        (_poly_square_chamfer(1.345, 0.025), 0.095),
        (inner_sq,  0.075),
        (inner_sq, -0.10),
    ], "plinth_stone", ao=0.90)

    # Dark shallow catch-basin water surrounding the raised bronze block
    pb.add_box(-1.35, -0.05, -1.35, 1.35, 0.045, 1.35, "water_dark", ao=0.88)

    # Main raised weathered bronze monolith plinth (2.40 x 2.40 x 0.48 m) with crisp bevel
    pb.add_chamfer_box(0.0, 0.0, 0.0, 1.20, 0.48, 1.20, 0.018, "bronze_patina", ao=0.94)

    # Thin dark wet weathered-bronze film recessed slightly inside top rim
    pb.add_box(-1.14, 0.465, -1.14, 1.14, 0.483, 1.14, "bronze_patina", ao=0.72)

    # Side bronze access hatch panel on front-right (+Z face), as visible in Place du Midi photo
    pb.add_box(0.58, 0.08, 1.196, 1.04, 0.40, 1.210, "bronze_patina", ao=0.82)
    pb.add_box(0.60, 0.10, 1.206, 1.02, 0.38, 1.216, "metal_dark", ao=0.86)

    # 6x6 grid of machined flush brass nozzle rings across the bronze deck
    for ix in range(6):
        nx = -0.82 + ix * (1.64 / 5.0)
        for iz in range(6):
            nz = -0.82 + iz * (1.64 / 5.0)
            pb.add_lathe(
                [(0.022, 0.478), (0.022, 0.491), (0.014, 0.494)],
                segs=6, mat="brass_nozzle", ao=0.96, smooth=False, cx=nx, cz=nz
            )

    return pb.validate_and_finish()


def build_smartshuttle_totem(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Place du Midi: Swiss CarPostal SmartShuttle transit stop monolith totem."""
    pb = PropBuilder("civic_plaza_smartshuttle_totem", mats)

    # Heavy dark charcoal steel ground base plate + slight anchor skirt
    pb.add_chamfer_box(0.0, -0.02, 0.0, 0.37, 0.10, 0.13, 0.012, "metal_dark", ao=0.82)

    # Structural side aluminum rails framing the full height (2.06 m)
    for sx in (-0.335, 0.335):
        pb.add_chamfer_box(sx, 0.07, 0.0, 0.022, 1.97, 0.095, 0.008, "metal_galv", ao=0.90)

    # Lower white aluminum cabinet (y=0.08..0.98)
    pb.add_chamfer_box(0.0, 0.08, 0.0, 0.325, 0.90, 0.088, 0.010, "frame_light", ao=0.95)

    # Crisp horizontal anthracite louver vent bars on front & back of lower cabinet
    for i in range(6):
        ly = 0.24 + i * 0.082
        pb.add_box(-0.24, ly, 0.082, 0.24, ly + 0.026, 0.098, "metal_dark", ao=0.86)
        pb.add_box(-0.24, ly, -0.098, 0.24, ly + 0.026, -0.082, "metal_dark", ao=0.86)

    # Upper CarPostal golden-yellow transit sign housing (y=0.98..2.05)
    pb.add_chamfer_box(0.0, 0.98, 0.0, 0.325, 1.07, 0.092, 0.018, "transit_yellow", ao=0.97)

    # Recessed dark info/display band & white horizontal accent strip on front/back
    for sz in (1.0, -1.0):
        z0, z1 = (0.086, 0.100) if sz > 0 else (-0.100, -0.086)
        # White top header stripe ("SmartShuttle" placard area)
        pb.add_box(-0.27, 1.72, z0, 0.27, 1.92, z1, "frame_light", ao=0.98)
        # Stylized shuttle silhouette pill bar
        pb.add_box(-0.18, 1.40, z0, 0.14, 1.56, z1 + (0.004 if sz > 0 else -0.004), "frame_light", ao=0.98)
        # Dark glass timetable bezel mid-band
        pb.add_box(-0.24, 1.06, z0, 0.24, 1.24, z1, "display_dark", ao=0.92)

    # Thin aluminum rain cap crown
    pb.add_chamfer_box(0.0, 2.04, 0.0, 0.355, 0.035, 0.105, 0.008, "metal_galv", ao=0.96)

    return pb.validate_and_finish()


def build_cafe_set(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Sion outdoor bistro table + 2 red slatted folding chairs (matching Place du Midi & Rue de Lausanne)."""
    pb = PropBuilder("civic_plaza_cafe_set", mats)

    # Central bistro table (0.72 m diam, 0.74 m high)
    pb.add_lathe(
        [(0.032, 0.04), (0.028, 0.70), (0.095, 0.705), (0.095, 0.722)],
        segs=10, mat="metal_dark", ao=0.88, smooth=True
    )
    # 4-spoke weighted cast-iron base feet
    for i in range(4):
        ang = math.pi * 0.25 + i * math.pi * 0.5
        xf = Matrix.Rotation(ang, 4, "Y")
        pb.add_box(0.0, 0.012, -0.022, 0.28, 0.048, 0.022, "metal_dark", ao=0.82, xform=xf)
        pb.add_box(0.24, 0.0, -0.026, 0.295, 0.020, 0.026, "metal_dark", ao=0.76, xform=xf)
    # Round beveled tabletop (stone/white laminate with metal edge ring)
    pb.add_lathe(
        [(0.365, 0.716), (0.365, 0.742), (0.356, 0.750)],
        segs=20, mat=["metal_galv", "frame_light"], ao=0.96, smooth=True, cap_top_mat="frame_light"
    )

    # Helper for one Swiss red slatted folding bistro chair centered at local (0, 0, 0) facing +Z
    def add_bistro_chair(cx: float, cz: float, yaw: float):
        xf = Matrix.Translation((cx, 0.0, cz)) @ Matrix.Rotation(yaw, 4, "Y")
        # 2 continuous X-crossed tubular leg pairs (left and right)
        for sx in (-0.19, 0.19):
            p_front_bot = xf @ Vector((sx, 0.0, 0.20))
            p_back_top = xf @ Vector((sx, 0.80, -0.22))
            pb.add_tube([p_front_bot, p_back_top], radius=0.011, segs=6, mat="metal_dark", ao=0.86, smooth=False)
            p_back_bot = xf @ Vector((sx, 0.0, -0.20))
            p_seat_front = xf @ Vector((sx, 0.45, 0.19))
            pb.add_tube([p_back_bot, p_seat_front], radius=0.011, segs=6, mat="metal_dark", ao=0.86, smooth=False)
        # Seat cross-braces
        for bz in (-0.14, 0.16):
            p0 = xf @ Vector((-0.19, 0.445, bz))
            p1 = xf @ Vector(( 0.19, 0.445, bz))
            pb.add_tube([p0, p1], radius=0.009, segs=6, mat="metal_dark", ao=0.84, smooth=False)
        # 4 red lacquered seat slats
        for i in range(4):
            sz = -0.14 + i * 0.092
            pb.add_box(-0.185, 0.452, sz - 0.032, 0.185, 0.468, sz + 0.032, "cafe_red", ao=0.95, xform=xf)
        # 2 red curved backrest slats
        for sy, sz in ((0.64, -0.145), (0.76, -0.200)):
            bxf = xf @ Matrix.Translation((0.0, sy, sz)) @ Matrix.Rotation(math.radians(-22.0), 4, "X")
            pb.add_box(-0.185, -0.045, -0.010, 0.185, 0.045, 0.010, "cafe_red", ao=0.96, xform=bxf)

    add_bistro_chair(-0.60, 0.06, math.radians(82.0))
    add_bistro_chair( 0.60, -0.05, math.radians(-98.0))

    return pb.validate_and_finish()


def build_cafe_parasol(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Place du Midi: cream-white octagonal sidewalk cafe parasol with weighted stone base."""
    pb = PropBuilder("civic_plaza_cafe_parasol", mats)

    # Heavy beveled concrete/granite umbrella stand base
    pb.add_chamfer_box(0.0, 0.0, 0.0, 0.27, 0.085, 0.27, 0.02, "plinth_stone", ao=0.86)
    pb.add_lathe(
        [(0.065, 0.08), (0.046, 0.10), (0.036, 0.34), (0.042, 0.35)],
        segs=10, mat="metal_dark", ao=0.88, smooth=True
    )
    # Central anodized aluminum mast
    pb.add_lathe(
        [(0.026, 0.32), (0.025, 2.58), (0.038, 2.66), (0.012, 2.75)],
        segs=10, mat="metal_galv", ao=0.92, smooth=True
    )

    # Closed octagonal cream-white canvas canopy shell (3.0 m diameter span)
    r_out = 1.52
    r_in = 1.48
    eave_y = 2.08
    peak_y = 2.62
    valance_y = 1.94
    oct_out = _poly_ngon(r_out, 8, math.pi / 8.0)
    oct_in = _poly_ngon(r_in, 8, math.pi / 8.0)
    oct_top_o = _poly_ngon(0.055, 8, math.pi / 8.0)
    oct_top_i = _poly_ngon(0.040, 8, math.pi / 8.0)
    pb.add_hollow_ring_loft([
        (oct_top_o, peak_y + 0.02),
        (oct_out,   eave_y + 0.02),
        (oct_out,   valance_y),
        (oct_in,    valance_y),
        (oct_in,    eave_y - 0.01),
        (oct_top_i, peak_y - 0.02),
    ], "canvas_white", ao=0.95, smooth_quads=False)

    # 8 structural diagonal support ribs beneath the canopy
    for i in range(8):
        ang = math.pi / 8.0 + 2.0 * math.pi * i / 8.0
        p_hub = (0.04 * math.cos(ang), 1.96, 0.04 * math.sin(ang))
        p_mid = (0.86 * math.cos(ang), 2.29, 0.86 * math.sin(ang))
        pb.add_tube([p_hub, p_mid], radius=0.011, segs=5, mat="metal_galv", ao=0.82, smooth=False)

    return pb.validate_and_finish()


def build_planter_box(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Sion cafe architectural planter box with tapered body, chamfered rim, soil bed,
    and sculpted multi-cluster alpine boxwood shrub."""
    pb = PropBuilder("civic_plaza_planter_box", mats)

    # 4 recessed corner drainage feet
    for sx in (-0.36, 0.36):
        for sz in (-0.16, 0.16):
            pb.add_box(sx - 0.055, 0.0, sz - 0.045, sx + 0.055, 0.045, sz + 0.045, "metal_dark", ao=0.75)

    # Tapered hollow planter box walls with top lip collar
    def rect_poly(hx: float, hz: float) -> list[tuple[float, float]]:
        return [(-hx, hz), (hx, hz), (hx, -hz), (-hx, -hz)]

    pb.add_hollow_ring_loft([
        (rect_poly(0.42, 0.20), 0.040),
        (rect_poly(0.47, 0.235), 0.43),
        (rect_poly(0.495, 0.255), 0.445),
        (rect_poly(0.495, 0.255), 0.505),
        (rect_poly(0.425, 0.195), 0.505),
        (rect_poly(0.410, 0.185), 0.41),
        (rect_poly(0.39, 0.17), 0.040),
    ], "planter_body", ao=0.92)

    # Solid bottom floor + dark damp potting soil bed at y=0.45
    pb.add_box(-0.415, 0.04, -0.19, 0.415, 0.45, 0.19, "soil_dark", ao=0.80)

    # Sculpted alpine boxwood shrub: layered irregular sprig tufts (two olive tones,
    # crisp low-poly organic silhouette instead of smooth round spheres!)
    def add_tuft(cx, cy, cz, rx, ry, rz, mat_n, seed, lump=0.28):
        pb.add_icosphere_cluster((cx, cy, cz), rx, ry, rz, mat_n, ao=0.88, seed=seed, lump=lump, rings=3, segs=7)

    # Shaded inner crown base
    add_tuft(-0.24, 0.56, -0.02, 0.16, 0.13, 0.14, "foliage_deep", 0.4, 0.24)
    add_tuft( 0.00, 0.58,  0.01, 0.18, 0.15, 0.15, "foliage_deep", 1.7, 0.26)
    add_tuft( 0.24, 0.55,  0.00, 0.15, 0.13, 0.13, "foliage_deep", 2.9, 0.24)
    # Varied outer sunlit foliage tufts & upright shoots
    tufts = [
        (-0.31, 0.63,  0.06, 0.11, 0.12, 0.10, "foliage_shrub", 3.5),
        (-0.20, 0.70, -0.06, 0.12, 0.14, 0.11, "foliage_shrub", 4.2),
        (-0.14, 0.62,  0.11, 0.10, 0.10, 0.09, "foliage_shrub", 5.1),
        (-0.04, 0.76, -0.01, 0.13, 0.16, 0.11, "foliage_shrub", 6.0),
        ( 0.06, 0.71,  0.08, 0.11, 0.13, 0.10, "foliage_shrub", 7.3),
        ( 0.09, 0.67, -0.09, 0.12, 0.12, 0.10, "foliage_shrub", 8.1),
        ( 0.22, 0.69,  0.04, 0.12, 0.13, 0.10, "foliage_shrub", 9.4),
        ( 0.30, 0.61, -0.05, 0.11, 0.11, 0.09, "foliage_shrub", 10.2),
        ( 0.18, 0.59,  0.12, 0.09, 0.10, 0.08, "foliage_shrub", 11.7),
    ]
    for cx, cy, cz, rx, ry, rz, mn, seed in tufts:
        add_tuft(cx, cy, cz, rx, ry, rz, mn, seed, 0.30)

    return pb.validate_and_finish()


def build_curved_bench(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Place du Midi curved carved Valais granite civic bench (2.40 m chord, 0.45 m seat height)
    with 2 recessed stone pedestal legs and 2 forged dark-iron armrest dividers."""
    pb = PropBuilder("civic_plaza_curved_bench", mats)

    # Arc geometry: gentle curve centered far behind bench at (0, -R)
    r_mid = 4.20
    half_ang = math.radians(16.5)  # ~2.39 m arc length
    segs = 10
    r_in = r_mid - 0.24
    r_out = r_mid + 0.24

    def arc_pt(r: float, ang: float) -> tuple[float, float]:
        return (r * math.sin(ang), r * math.cos(ang) - r_mid)

    # Monolithic beveled stone seat slab (y = 0.34..0.46 m) as one closed swept solid
    ring_prof = [
        (r_in + 0.015, 0.34),
        (r_out - 0.015, 0.34),
        (r_out, 0.36),
        (r_out, 0.44),
        (r_out - 0.02, 0.46),
        (r_in + 0.02, 0.46),
        (r_in, 0.44),
        (r_in, 0.36),
    ]
    verts: list[Vector] = []
    p_cnt = len(ring_prof)
    for si in range(segs + 1):
        ang = -half_ang + (2.0 * half_ang * si) / segs
        for r, y in ring_prof:
            x, z = arc_pt(r, ang)
            verts.append(Vector((x, y, z)))
    faces: list[tuple[int, ...]] = []
    for si in range(segs):
        b0 = si * p_cnt
        b1 = (si + 1) * p_cnt
        for pi in range(p_cnt):
            pn = (pi + 1) % p_cnt
            faces.append((b0 + pi, b1 + pi, b1 + pn, b0 + pn))
    # End caps
    faces.append(tuple(range(p_cnt - 1, -1, -1)))
    ec = segs * p_cnt
    faces.append(tuple(range(ec, ec + p_cnt)))
    pb.add_closed_polyhedron(verts, faces, "stone_trim", face_ao=0.93)

    # 2 recessed bush-hammered granite pedestal legs aligned radially along the arc
    for ang_deg in (-10.8, 10.8):
        ang = math.radians(ang_deg)
        lx, lz = arc_pt(r_mid, ang)
        xf = Matrix.Translation((lx, 0.0, lz)) @ Matrix.Rotation(ang, 4, "Y")
        pb.add_chamfer_box(0.0, -0.02, 0.0, 0.14, 0.37, 0.18, 0.015, "plinth_stone", ao=0.82, xform=xf)

    # 2 slim forged dark-iron armrest / anti-skate dividers
    for ang_deg in (-6.2, 6.2):
        ang = math.radians(ang_deg)
        pts = []
        for s_r, s_y in ((r_in + 0.06, 0.45), (r_in + 0.06, 0.54), (r_mid, 0.555), (r_out - 0.06, 0.54), (r_out - 0.06, 0.45)):
            px, pz = arc_pt(s_r, ang)
            pts.append((px, s_y, pz))
        pb.add_tube(pts, radius=0.014, segs=6, mat="metal_dark", ao=0.90, smooth=False)

    return pb.validate_and_finish()


def build_crosswalk_bollard(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Swiss civic crosswalk bollard (0.90 m high): flanged base collar, tapered anthracite steel
    shaft, dual crisp white reflective bands, domed cap."""
    pb = PropBuilder("civic_plaza_crosswalk_bollard", mats)

    profile = [
        (0.088, -0.03),
        (0.088,  0.025),
        (0.068,  0.055),
        (0.062,  0.075),
        (0.057,  0.60),
        (0.059,  0.605),  # band 1 lower lip
        (0.059,  0.665),  # band 1 top
        (0.056,  0.670),  # gap
        (0.056,  0.715),
        (0.058,  0.720),  # band 2 lower lip
        (0.058,  0.780),  # band 2 top
        (0.054,  0.785),
        (0.054,  0.865),
        (0.044,  0.892),
        (0.022,  0.908),
    ]
    mat_list = [
        "metal_dark",       # base skirt
        "metal_dark",       # flange bevel
        "metal_dark",       # collar
        "metal_dark",       # shaft
        "metal_dark",       # band1 lip
        "reflective_white", # band1
        "metal_dark",       # band1 top
        "metal_dark",       # gap
        "metal_dark",       # band2 lip
        "reflective_white", # band2
        "metal_dark",       # band2 top
        "metal_dark",       # top neck
        "metal_dark",       # dome 1
        "metal_dark",       # dome 2
    ]
    pb.add_lathe(profile, segs=12, mat=mat_list, ao=0.94, smooth=True)
    return pb.validate_and_finish()


def build_streetlamp_goblet(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Sion pedestrian goblet/trumpet streetlamp (exact silhouette in BOTH Rue de Lausanne photos):
    4.38 m tall tapered anthracite shaft + flared perforated goblet luminaire head + warm diffuser cone."""
    pb = PropBuilder("civic_plaza_streetlamp_goblet", mats)

    # Flared base plinth collar + smooth tapered conical shaft up to neck y=3.74
    shaft_prof = [
        (0.115, -0.04),
        (0.115,  0.04),
        (0.098,  0.10),
        (0.088,  0.80),
        (0.072,  1.90),
        (0.052,  3.10),
        (0.039,  3.74),
        (0.044,  3.78),
    ]
    pb.add_lathe(shaft_prof, segs=12, mat="metal_dark", ao=0.92, smooth=True)

    # Lower goblet diffuser cone (warm LED glow inside flared cage, visible through louvers!)
    pb.add_lathe(
        [(0.042, 3.79), (0.078, 3.98), (0.128, 4.18), (0.145, 4.29), (0.08, 4.30)],
        segs=12, mat="lamp_emissive", ao=1.0, smooth=True
    )

    # Flared trumpet/goblet crown rim ring (open cage effect using 8 vertical ribs + top cap)
    crown_rings = [
        (_poly_ngon(0.172, 12, 0.0), 4.28),
        (_poly_ngon(0.184, 12, 0.0), 4.33),
        (_poly_ngon(0.168, 12, 0.0), 4.38),
        (_poly_ngon(0.140, 12, 0.0), 4.38),
        (_poly_ngon(0.132, 12, 0.0), 4.31),
        (_poly_ngon(0.144, 12, 0.0), 4.28),
    ]
    pb.add_hollow_ring_loft(crown_rings, "metal_dark", ao=0.94, smooth_quads=True)
    # Dark saucer cap lid closing top of luminaire head
    pb.add_lathe(
        [(0.142, 4.34), (0.142, 4.378), (0.095, 4.405), (0.025, 4.415)],
        segs=12, mat="metal_dark", ao=0.95, smooth=True
    )

    # Mid louver rings giving the iconic perforated goblet silhouette from Rue de Lausanne photos
    for ry, rr in ((3.94, 0.098), (4.07, 0.132), (4.19, 0.159)):
        pb.add_hollow_ring_loft([
            (_poly_ngon(rr, 12, 0.0), ry - 0.012),
            (_poly_ngon(rr, 12, 0.0), ry + 0.012),
            (_poly_ngon(rr - 0.016, 12, 0.0), ry + 0.012),
            (_poly_ngon(rr - 0.016, 12, 0.0), ry - 0.012),
        ], "metal_dark", ao=0.90, smooth_quads=True)

    # 6 slender vertical flared goblet ribs connecting neck to crown ring
    for i in range(6):
        ang = 2.0 * math.pi * i / 6.0
        pts = [
            (0.042 * math.cos(ang), 3.77, 0.042 * math.sin(ang)),
            (0.088 * math.cos(ang), 3.94, 0.088 * math.sin(ang)),
            (0.128 * math.cos(ang), 4.11, 0.128 * math.sin(ang)),
            (0.168 * math.cos(ang), 4.31, 0.168 * math.sin(ang)),
        ]
        pb.add_tube(pts, radius=0.0085, segs=5, mat="metal_dark", ao=0.92, smooth=False)

    return pb.validate_and_finish()


def build_wall_lamp_bracket(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Wall-mounted Valais heritage streetlamp bracket.
    Backplate sits flush on Z=0.0 (facing +Z outward from building wall)."""
    pb = PropBuilder("civic_plaza_wall_lamp_bracket", mats)

    # Forged iron wall backplate (chamfered vertical escutcheon centered at Y=0.0, Z=0.0..0.025)
    pb.add_chamfer_box(0.0, -0.22, 0.015, 0.068, 0.48, 0.015, 0.010, "metal_dark", ao=0.84)
    # Decorative top & bottom mounting bosses
    for by in (-0.17, 0.21):
        pb.add_chamfer_box(0.0, by - 0.02, 0.028, 0.048, 0.04, 0.010, 0.006, "metal_dark", ao=0.88)

    # Main projecting horizontal cantilevered arm (+Z out to 0.72 m)
    pb.add_tube(
        [(0.0, 0.14, 0.02), (0.0, 0.14, 0.36), (0.0, 0.14, 0.68), (0.0, 0.08, 0.72)],
        radius=[0.018, 0.016, 0.015, 0.013], segs=6, mat="metal_dark", ao=0.90, smooth=False
    )
    # Graceful S-scroll forged tension brace from lower plate to arm
    pb.add_tube(
        [(0.0, -0.14, 0.025), (0.0, -0.12, 0.16), (0.0, -0.01, 0.28), (0.0, 0.09, 0.40), (0.0, 0.135, 0.56)],
        radius=0.011, segs=6, mat="metal_dark", ao=0.88, smooth=True
    )
    # Upper decorative reverse scroll
    pb.add_tube(
        [(0.0, 0.22, 0.025), (0.0, 0.26, 0.15), (0.0, 0.20, 0.28), (0.0, 0.145, 0.38)],
        radius=0.009, segs=6, mat="metal_dark", ao=0.88, smooth=True
    )

    # Suspended hexagonal heritage Valais lantern centered at (0.0, -0.14, 0.72)
    lz = 0.72
    # Hanging neck & stepped pagoda cap
    pb.add_lathe(
        [(0.022, 0.09), (0.028, 0.05), (0.048, 0.025), (0.145, -0.03), (0.215, -0.07), (0.215, -0.09), (0.175, -0.095)],
        segs=6, mat="metal_dark", ao=0.94, smooth=False, angle_offset=math.pi / 6.0, cx=0.0, cz=lz
    )
    # Inner warm glowing glass core
    pb.add_lathe(
        [(0.095, -0.34), (0.142, -0.105)],
        segs=6, mat="lamp_emissive", ao=1.0, smooth=False, angle_offset=math.pi / 6.0, cx=0.0, cz=lz
    )
    # 6 angled corner iron mullions framing the glass panes
    for i in range(6):
        ang = math.pi / 6.0 + 2.0 * math.pi * i / 6.0
        p0 = (0.105 * math.cos(ang), -0.355, lz + 0.105 * math.sin(ang))
        p1 = (0.165 * math.cos(ang), -0.088, lz + 0.165 * math.sin(ang))
        pb.add_tube([p0, p1], radius=0.009, segs=4, mat="metal_dark", ao=0.90, smooth=False)
    # Lower rim collar + finial drip cone
    pb.add_lathe(
        [(0.012, -0.45), (0.045, -0.39), (0.118, -0.365), (0.118, -0.342)],
        segs=6, mat="metal_dark", ao=0.88, smooth=False, angle_offset=math.pi / 6.0, cx=0.0, cz=lz
    )

    return pb.validate_and_finish()


def build_street_bin(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Place des Theatres background: cylindrical charcoal Swiss civic waste bin
    with vertical ribs, red trash-bag collar peek, twin curved arch struts, and domed hood."""
    pb = PropBuilder("civic_plaza_street_bin", mats)

    # Pedestal ring + cylindrical charcoal steel bin drum (0.38 m diam, 0.78 m high)
    pb.add_lathe(
        [(0.175, -0.02), (0.175, 0.05), (0.155, 0.08), (0.192, 0.10), (0.192, 0.64), (0.198, 0.65), (0.198, 0.695), (0.192, 0.70), (0.192, 0.73)],
        segs=14, mat=["metal_dark", "metal_dark", "metal_dark", "metal_dark", "bin_bag_red", "bin_bag_red", "metal_dark", "metal_dark"],
        ao=0.90, smooth=True
    )
    # Vertical structural ribs giving the textured slatted Swiss bin silhouette
    for i in range(8):
        ang = 2.0 * math.pi * i / 8.0
        p0 = (0.195 * math.cos(ang), 0.11, 0.195 * math.sin(ang))
        p1 = (0.195 * math.cos(ang), 0.63, 0.195 * math.sin(ang))
        pb.add_tube([p0, p1], radius=0.010, segs=4, mat="metal_dark", ao=0.84, smooth=False)

    # Twin curved hoop arch supporting domed rain hood cap (1.03 m total height)
    arch_pts = []
    for k in range(9):
        t = math.pi * k / 8.0
        arch_pts.append((0.195 * math.cos(t), 0.69 + 0.30 * math.sin(t), 0.0))
    pb.add_tube(arch_pts, radius=0.014, segs=6, mat="metal_dark", ao=0.94, smooth=True)

    # Domed circular rain hood cap
    pb.add_lathe(
        [(0.205, 0.91), (0.215, 0.925), (0.185, 0.975), (0.115, 1.015), (0.035, 1.03)],
        segs=14, mat="metal_dark", ao=0.96, smooth=True
    )

    return pb.validate_and_finish()


def build_market_canopy(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    """Rue de Lausanne: white peaked 3x3 m pop-up market pavilion tent."""
    pb = PropBuilder("civic_plaza_market_canopy", mats)

    hw = 1.50
    eave_y = 2.15
    peak_y = 3.05

    # 4 corner aluminum telescopic legs + dark steel weighted footplates
    for sx in (-1.0, 1.0):
        for sz in (-1.0, 1.0):
            lx = sx * (hw - 0.05)
            lz = sz * (hw - 0.05)
            pb.add_box(lx - 0.075, 0.0, lz - 0.075, lx + 0.075, 0.025, lz + 0.075, "metal_dark", ao=0.78)
            pb.add_box(lx - 0.022, 0.02, lz - 0.022, lx + 0.022, eave_y, lz + 0.022, "metal_galv", ao=0.90)

    # Perimeter aluminum eave rails & interior diagonal scissor cross-bracing
    e_off = hw - 0.05
    rail_y = eave_y - 0.17
    for a, b in [
        ((-e_off, rail_y,  e_off), ( e_off, rail_y,  e_off)),
        (( e_off, rail_y,  e_off), ( e_off, rail_y, -e_off)),
        (( e_off, rail_y, -e_off), (-e_off, rail_y, -e_off)),
        ((-e_off, rail_y, -e_off), (-e_off, rail_y,  e_off)),
    ]:
        pb.add_tube([a, b], radius=0.016, segs=4, mat="metal_galv", ao=0.86, smooth=False)
    for sx in (-1.0, 1.0):
        for sz in (-1.0, 1.0):
            pb.add_tube(
                [(sx * e_off, eave_y - 0.28, sz * e_off), (0.0, peak_y - 0.12, 0.0)],
                radius=0.013, segs=4, mat="metal_galv", ao=0.82, smooth=False
            )

    # Taut pyramidal canvas roof with 0.24 m vertical valance skirt (hollow closed shell)
    def sq(r: float) -> list[tuple[float, float]]:
        return [(-r, r), (r, r), (r, -r), (-r, -r)]

    pb.add_hollow_ring_loft([
        (sq(0.06), peak_y + 0.03),
        (sq(hw),   eave_y + 0.02),
        (sq(hw),   eave_y - 0.24),
        (sq(hw - 0.03), eave_y - 0.24),
        (sq(hw - 0.04), eave_y - 0.01),
        (sq(0.04), peak_y - 0.03),
    ], "canvas_white", ao=0.95, smooth_quads=False)

    # Small peak cap finial
    pb.add_lathe(
        [(0.065, peak_y - 0.01), (0.045, peak_y + 0.06), (0.015, peak_y + 0.12)],
        segs=8, mat="metal_galv", ao=0.96, smooth=False
    )

    return pb.validate_and_finish()


# ---------------------------------------------------------------------------
# Export + Asset Sheet Preview Renderer
# ---------------------------------------------------------------------------

BUILDERS = [
    build_theatres_fountain,
    build_water_jet_basin,
    build_smartshuttle_totem,
    build_cafe_set,
    build_cafe_parasol,
    build_planter_box,
    build_curved_bench,
    build_crosswalk_bollard,
    build_streetlamp_goblet,
    build_wall_lamp_bracket,
    build_street_bin,
    build_market_canopy,
]


def clear_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)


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

    mesh = obj.data
    xs = [v.co.x for v in mesh.vertices]
    ys = [v.co.z for v in mesh.vertices]    # glTF Y = Blender Z
    zs = [-v.co.y for v in mesh.vertices]   # glTF Z = -Blender Y
    lo, hi = TRI_BUDGETS[obj.name]
    tris = val_report["triangles"]
    status = "OK" if lo <= tris <= hi else "OUT_OF_BUDGET"
    return {
        "name": obj.name,
        "glb": str(out_path),
        "bytes": out_path.stat().st_size,
        "triangles": tris,
        "budget": [lo, hi],
        "budgetStatus": status,
        "boundaryEdges": val_report["boundaryEdges"],
        "nonManifoldEdges": val_report["nonManifoldEdges"],
        "degenerateTris": val_report["degenerateTris"],
        "signedVolumeM3": val_report["signedVolumeM3"],
        "materials": [m.name for m in mesh.materials if m],
        "gltfBoundsMin": [round(min(xs), 4), round(min(ys), 4), round(min(zs), 4)],
        "gltfBoundsMax": [round(max(xs), 4), round(max(ys), 4), round(max(zs), 4)],
        "gltfExtent": [round(max(xs) - min(xs), 4), round(max(ys) - min(ys), 4), round(max(zs) - min(zs), 4)],
    }


def setup_preview_lighting(scene: bpy.types.Scene, width: int = 1440, height: int = 900):
    scene.render.engine = "BLENDER_EEVEE"
    scene.render.resolution_x = width
    scene.render.resolution_y = height
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"

    world = bpy.data.worlds.new("PlazaKitPreviewWorld")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg:
        bg.inputs["Color"].default_value = (0.55, 0.65, 0.80, 1.0)
        bg.inputs["Strength"].default_value = 0.78

    sun = bpy.data.lights.new("SunKey", type="SUN")
    sun.energy = 4.2
    sun.color = (1.0, 0.94, 0.84)
    sun.angle = math.radians(1.6)
    so = bpy.data.objects.new("SunKey", sun)
    scene.collection.objects.link(so)
    so.rotation_euler = (math.radians(52.0), math.radians(10.0), math.radians(-38.0))

    fill = bpy.data.lights.new("SkyFill", type="SUN")
    fill.energy = 1.0
    fill.color = (0.72, 0.84, 1.0)
    fill.angle = math.radians(20.0)
    fo = bpy.data.objects.new("SkyFill", fill)
    scene.collection.objects.link(fo)
    fo.rotation_euler = (math.radians(65.0), 0.0, math.radians(145.0))


def aim_camera(cam_obj: bpy.types.Object, loc: Vector, tgt: Vector, lens: float = 38.0):
    cam_obj.location = loc
    cam_obj.rotation_euler = (tgt - loc).to_track_quat("-Z", "Y").to_euler()
    cam_obj.data.type = "PERSP"
    cam_obj.data.lens = lens
    cam_obj.data.clip_start = 0.1
    cam_obj.data.clip_end = 200.0


def render_kit_lineup(glb_paths: dict[str, Path], preview_dir: Path):
    """Render an assembled studio lineup sheet + hero closeups directly from the exported .glb files."""
    preview_dir.mkdir(parents=True, exist_ok=True)
    clear_scene()
    scene = bpy.context.scene
    setup_preview_lighting(scene, 1440, 900)

    def place(name: str, gx: float, gy: float, gz: float, yaw_deg: float = 0.0):
        before = set(bpy.data.objects)
        bpy.ops.import_scene.gltf(filepath=str(glb_paths[name]))
        for o in bpy.data.objects:
            if o not in before and o.type == "MESH":
                o.location = g2b((gx, gy, gz))
                o.rotation_euler = (0.0, 0.0, math.radians(yaw_deg))

    # Row 0 (front hero civic furniture)
    place("civic_plaza_theatres_fountain", -3.4, 0.0, 0.0, 18.0)
    place("civic_plaza_water_jet_basin", 0.6, 0.0, 0.0, 22.0)
    place("civic_plaza_curved_bench", 4.1, 0.0, 0.2, -16.0)
    place("civic_plaza_smartshuttle_totem", 6.2, 0.0, 0.0, 12.0)
    place("civic_plaza_crosswalk_bollard", 7.3, 0.0, 0.2, 0.0)
    place("civic_plaza_street_bin", -0.9, 0.0, 2.2, 15.0)
    place("civic_plaza_planter_box", 1.8, 0.0, 2.1, -8.0)
    place("civic_plaza_cafe_set", 3.5, 0.0, 2.2, 20.0)

    # Row 1 (tall canopies & street lighting behind)
    place("civic_plaza_cafe_parasol", -2.2, 0.0, -3.2, 0.0)
    place("civic_plaza_market_canopy", 2.0, 0.0, -3.8, 6.0)
    place("civic_plaza_streetlamp_goblet", 5.2, 0.0, -2.2, 0.0)
    # Wall lamp mounted on a subtle test stone pier
    place("civic_plaza_wall_lamp_bracket", 6.4, 2.4, -2.2, 0.0)
    bpy.ops.mesh.primitive_cube_add(size=1.0, location=g2b((6.4, 1.5, -2.42)))
    pier = bpy.context.active_object
    pier.scale = (0.45, 0.45, 3.0)
    pmat = bpy.data.materials.new("PierStone")
    pmat.use_nodes = True
    bsdf = next(n for n in pmat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
    bsdf.inputs["Base Color"].default_value = (0.48, 0.44, 0.39, 1.0)
    pier.data.materials.append(pmat)

    # Cobble reference ground plane at Y=0.0
    bpy.ops.mesh.primitive_plane_add(size=36.0, location=g2b((1.8, 0.0, 0.0)))
    g = bpy.context.active_object
    gmat = bpy.data.materials.new("PlazaCobblePreview")
    gmat.use_nodes = True
    bsdf = next(n for n in gmat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
    bsdf.inputs["Base Color"].default_value = (0.20, 0.19, 0.18, 1.0)
    bsdf.inputs["Roughness"].default_value = 0.88
    g.data.materials.append(gmat)

    cam_data = bpy.data.cameras.new("LineupCam")
    cam_obj = bpy.data.objects.new("LineupCam", cam_data)
    scene.collection.objects.link(cam_obj)
    scene.camera = cam_obj

    views = [
        ("civic_plaza_lineup.png",           g2b((2.2, 3.4, 11.8)),   g2b((1.6, 1.1, -0.4)), 34.0),
        ("civic_plaza_fountain_closeup.png", g2b((-1.0, 1.75, 4.1)),  g2b((-3.4, 0.80, 0.0)), 44.0),
        ("civic_plaza_midiprop_closeup.png", g2b((5.6, 1.85, 5.2)),   g2b((3.4, 0.95, 0.8)), 42.0),
    ]
    for fname, loc, tgt, lens in views:
        aim_camera(cam_obj, loc, tgt, lens=lens)
        out = preview_dir / fname
        scene.render.filepath = str(out)
        bpy.ops.render.render(write_still=True)
        print(f"[RENDER] {out}", flush=True)


def parse_args() -> argparse.Namespace:
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    ap = argparse.ArgumentParser(description="Build Sion civic plaza & commercial street prop kit")
    ap.add_argument("--out-dir", default="assets/kits/sion/civic_plaza")
    ap.add_argument("--manifest", default="")
    ap.add_argument("--preview-dir", default="")
    return ap.parse_args(argv)


def main():
    args = parse_args()
    out_dir = Path(args.out_dir).resolve()
    stats = []
    glb_paths: dict[str, Path] = {}
    for fn in BUILDERS:
        clear_scene()
        mats = ensure_materials()
        obj, vrep = fn(mats)
        out_path = out_dir / f"{obj.name}.glb"
        info = export_prop(obj, vrep, out_path)
        stats.append(info)
        glb_paths[obj.name] = out_path
        lo, hi = info["budget"]
        print(
            f"[BUILD] {info['name']}: {info['triangles']} tris (budget {lo}-{hi} {info['budgetStatus']}), "
            f"vol={info['signedVolumeM3']}m3, extent={info['gltfExtent']}, bytes={info['bytes']}",
            flush=True,
        )
    if args.manifest:
        mpath = Path(args.manifest).resolve()
        mpath.parent.mkdir(parents=True, exist_ok=True)
        mpath.write_text(json.dumps(stats, indent=2), encoding="utf-8")
        print(f"[MANIFEST] {mpath}", flush=True)
    if args.preview_dir:
        render_kit_lineup(glb_paths, Path(args.preview_dir).resolve())
    total_tris = sum(s["triangles"] for s in stats)
    total_bytes = sum(s["bytes"] for s in stats)
    print(f"[DONE] Built {len(stats)} watertight civic plaza props ({total_tris} total tris, {total_bytes} bytes) in {out_dir}", flush=True)


if __name__ == "__main__":
    main()
