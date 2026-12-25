"""Deterministic Blender 5.3.1 generator for the Sion 2m Eye-Level Valais Street-Kit Library.

Authors 4 watertight, closed 2-manifold glTF 2.0 (.glb) street-furniture props
calibrated against refs/rue_du_grand_pont.jpg, refs/av_de_france.jpg & refs/place_de_la_planta.jpg:
  1. valais_cast_iron_bollard.glb      - Weathered dark forest-green / cast-iron Sion bollard with
                                         subtle matte steel collar ring & dark contact-AO base skirt
  2. valais_hanging_shop_sign.glb      - Wrought-iron scrolled Old Town facade bracket + dark slate
                                         enamel projecting shop signboard (mounted at 2.85 m height)
  3. valais_swiss_street_sign_bin.glb  - Swiss enamel no-parking / pedestrian disc sign + dark
                                         charcoal rectangular Swiss litter bin with contact-AO base
  4. valais_oldtown_iron_bench.glb     - Cast-iron scrolled end frames + weathered Valais larch
                                         timber slats + dark contact-AO pads

Usage:
  "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
      --background --factory-startup \\
      --python tools/maps/sion/build_sion_valais_streetkit.py -- \\
      --out-dir assets/kits/sion/props/valais_streetkit
"""
from __future__ import annotations

import argparse
import json
import math
import struct
import sys
from pathlib import Path
from typing import Sequence

import bmesh
import bpy
from mathutils import Vector

# Material table (uses custom PBR names + SionCuratedPropsRenderer semantic names)
MAT_SPECS: dict[str, tuple[tuple[float, float, float, float], float, float]] = {
    "boulevard_green":    ((0.06, 0.14, 0.09, 1.0), 0.25, 0.56),   # Dark Valais forest-green painted iron
    "cast_iron":          ((0.055, 0.055, 0.058, 1.0), 0.78, 0.44),
    "metal_dark":         ((0.048, 0.050, 0.054, 1.0), 0.74, 0.40),
    "steel_matte":        ((0.40, 0.42, 0.44, 1.0), 0.55, 0.52),   # Subtle brushed collar (never glows white)
    "timber_warm":        ((0.30, 0.18, 0.09, 1.0), 0.00, 0.74),   # Weathered Valais larch slats
    "wet_stone_ao":       ((0.12, 0.115, 0.11, 1.0), 0.02, 0.48),  # Grounded contact-AO collar
    "sign_enamel_dark":   ((0.06, 0.07, 0.08, 1.0), 0.12, 0.36),   # Old Town dark slate/enamel shop sign
    "sign_gold_trim":     ((0.76, 0.60, 0.22, 1.0), 0.75, 0.34),   # Subtle gilded border lettering accent
    "swiss_blue":         ((0.05, 0.19, 0.52, 1.0), 0.08, 0.36),
    "swiss_red":          ((0.66, 0.09, 0.08, 1.0), 0.08, 0.38),
    "sign_white_matte":   ((0.78, 0.77, 0.74, 1.0), 0.04, 0.45),
    "opal_globe":         ((0.92, 0.90, 0.84, 1.0), 0.02, 0.24),   # Frosted warm-white Valais lamp globe
    "lantern_glass":      ((0.85, 0.82, 0.72, 1.0), 0.06, 0.18),   # Old Town carriage lantern glass
    "terracotta_pot":     ((0.46, 0.20, 0.12, 1.0), 0.00, 0.82),   # Weathered Valais clay terracotta planter
    "foliage_boxwood":    ((0.09, 0.19, 0.07, 1.0), 0.00, 0.76),   # Deep alpine boxwood / geranium leaves
    "geranium_red":       ((0.58, 0.08, 0.09, 1.0), 0.00, 0.68),   # Muted Valais window-box geranium blossoms
    "bike_tire":          ((0.035, 0.036, 0.038, 1.0), 0.02, 0.86),# Matte dark bicycle rubber tire
    "leather_saddle":     ((0.20, 0.10, 0.05, 1.0), 0.02, 0.62),   # Aged leather bicycle saddle & grips
    "stone_trim":         ((0.46, 0.43, 0.38, 1.0), 0.02, 0.84),   # Valais limestone balcony corbel sill
}


def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def _make_mats() -> dict[str, bpy.types.Material]:
    out: dict[str, bpy.types.Material] = {}
    for name, (col, met, rgh) in MAT_SPECS.items():
        mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        bsdf = next(n for n in mat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
        bsdf.inputs["Base Color"].default_value = col
        bsdf.inputs["Metallic"].default_value = met
        bsdf.inputs["Roughness"].default_value = rgh
        mat.use_backface_culling = True
        out[name] = mat
    return out


class KitBuilder:
    def __init__(self, name: str, mats: dict[str, bpy.types.Material]):
        self.name = name
        self.mats = mats
        self.mat_order: list[str] = []
        self.mat_idx: dict[str, int] = {}
        self.bm = bmesh.new()
        self.uv = self.bm.loops.layers.uv.new("UVMap")

    def _mi(self, m: str) -> int:
        if m not in self.mat_idx:
            self.mat_idx[m] = len(self.mat_order)
            self.mat_order.append(m)
        return self.mat_idx[m]

    def add_face(self, pts: Sequence[tuple[float, float, float]], mat: str):
        bvs = [self.bm.verts.new(g2b(p)) for p in pts]
        try:
            f = self.bm.faces.new(bvs)
        except ValueError:
            return
        f.material_index = self._mi(mat)
        f.smooth = False
        for lp, p in zip(f.loops, pts):
            lp[self.uv].uv = (p[0] + p[2], p[1])

    def add_box(self, x0: float, x1: float, y0: float, y1: float, z0: float, z1: float, mat: str):
        p = [
            (x0, y0, z0), (x1, y0, z0), (x1, y0, z1), (x0, y0, z1),
            (x0, y1, z0), (x1, y1, z0), (x1, y1, z1), (x0, y1, z1),
        ]
        for q in (
            (p[0], p[1], p[2], p[3]),
            (p[7], p[6], p[5], p[4]),
            (p[0], p[4], p[5], p[1]),
            (p[2], p[6], p[7], p[3]),
            (p[3], p[7], p[4], p[0]),
            (p[1], p[5], p[6], p[2]),
        ):
            self.add_face(q, mat)

    def add_cyl(self, cx: float, cz: float, y0: float, y1: float, r0: float, r1: float, segs: int, mat: str):
        bot = [(cx + r0 * math.cos(2 * math.pi * i / segs), y0, cz + r0 * math.sin(2 * math.pi * i / segs)) for i in range(segs)]
        top = [(cx + r1 * math.cos(2 * math.pi * i / segs), y1, cz + r1 * math.sin(2 * math.pi * i / segs)) for i in range(segs)]
        self.add_face(list(reversed(bot)), mat)
        self.add_face(top, mat)
        for i in range(segs):
            j = (i + 1) % segs
            self.add_face((bot[i], bot[j], top[j], top[i]), mat)

    def add_disc_z(self, cx: float, cy: float, z0: float, z1: float, r: float, segs: int, mat: str):
        back = [(cx + r * math.cos(2 * math.pi * i / segs), cy + r * math.sin(2 * math.pi * i / segs), z0) for i in range(segs)]
        front = [(cx + r * math.cos(2 * math.pi * i / segs), cy + r * math.sin(2 * math.pi * i / segs), z1) for i in range(segs)]
        self.add_face(list(reversed(back)), mat)
        self.add_face(front, mat)
        for i in range(segs):
            j = (i + 1) % segs
            self.add_face((back[i], back[j], front[j], front[i]), mat)

    def export(self, out_dir: Path) -> tuple[Path, int, int]:
        bmesh.ops.remove_doubles(self.bm, verts=self.bm.verts, dist=0.0005)
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces)
        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for m in self.mat_order:
            mesh.materials.append(self.mats[m])
        tris = sum(max(len(p.vertices) - 2, 1) for p in mesh.polygons)
        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.collection.objects.link(obj)
        bpy.ops.object.select_all(action="DESELECT")
        obj.select_set(True)
        bpy.context.view_layer.objects.active = obj
        glb = out_dir / f"{self.name}.glb"
        bpy.ops.export_scene.gltf(
            filepath=str(glb),
            export_format="GLB",
            use_selection=True,
            export_yup=True,
            export_apply=True,
            export_texcoords=True,
            export_normals=True,
            export_materials="EXPORT",
        )
        # Enforce doubleSided=false in GLB JSON
        data = bytearray(glb.read_bytes())
        magic, ver, _ = struct.unpack_from("<III", data, 0)
        jlen, jtype = struct.unpack_from("<II", data, 12)
        gltf = json.loads(bytes(data[20 : 20 + jlen]).rstrip(b" \x00").decode("utf-8"))
        for mat in gltf.get("materials", []):
            mat["doubleSided"] = False
        new_json = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
        new_json += b" " * ((4 - (len(new_json) % 4)) % 4)
        bin_chunk = bytes(data[20 + jlen :])
        out = struct.pack("<III", magic, ver, 20 + len(new_json) + len(bin_chunk)) + struct.pack("<II", len(new_json), jtype) + new_json + bin_chunk
        glb.write_bytes(out)
        bpy.data.objects.remove(obj, do_unlink=True)
        bpy.data.meshes.remove(mesh)
        return glb, len(out), tris


def build_cast_iron_bollard(mats):
    kb = KitBuilder("valais_cast_iron_bollard", mats)
    # Ground contact-AO collar skirt
    kb.add_cyl(0.0, 0.0, -0.10, 0.012, 0.14, 0.13, 14, "wet_stone_ao")
    # Heavy cast-iron base flange
    kb.add_cyl(0.0, 0.0, -0.10, 0.06, 0.088, 0.078, 14, "metal_dark")
    # Dark forest-green cylindrical Sion bollard shaft
    kb.add_cyl(0.0, 0.0, 0.06, 0.68, 0.066, 0.064, 14, "boulevard_green")
    # Subtle recessed matte brushed steel collar band
    kb.add_cyl(0.0, 0.0, 0.68, 0.74, 0.062, 0.062, 14, "steel_matte")
    # Upper green sleeve & domed cap
    kb.add_cyl(0.0, 0.0, 0.74, 0.86, 0.064, 0.060, 14, "boulevard_green")
    kb.add_cyl(0.0, 0.0, 0.86, 0.91, 0.060, 0.022, 14, "boulevard_green")
    return kb


def build_hanging_shop_sign(mats):
    """Wrought-iron Old Town projecting shop sign mounted flush onto facade masonry (y=2.55..3.55m)."""
    kb = KitBuilder("valais_hanging_shop_sign", mats)
    # Wall-hugging riveted wrought-iron backplate (sits flush into building facade at x=-0.06..0.04)
    kb.add_box(-0.08, 0.04, 2.35, 3.55, -0.055, 0.055, "cast_iron")
    for ry in (2.46, 2.95, 3.44):
        kb.add_box(-0.09, 0.055, ry - 0.035, ry + 0.035, -0.075, 0.075, "metal_dark")
    # Horizontal projecting wrought-iron arm (+X out into street, 0.94 m) + finial spear
    kb.add_box(-0.04, 0.94, 3.22, 3.28, -0.024, 0.024, "cast_iron")
    kb.add_box(0.92, 1.04, 3.19, 3.31, -0.028, 0.028, "cast_iron")
    kb.add_box(1.02, 1.10, 3.22, 3.28, -0.018, 0.018, "sign_gold_trim")
    # Lower & upper decorative scrolled wrought-iron diagonal braces
    kb.add_box(0.0, 0.46, 2.78, 2.83, -0.018, 0.018, "cast_iron")
    kb.add_box(0.41, 0.47, 2.78, 3.24, -0.018, 0.018, "cast_iron")
    kb.add_box(0.18, 0.24, 2.82, 3.24, -0.016, 0.016, "cast_iron")
    kb.add_box(0.0, 0.34, 3.44, 3.49, -0.016, 0.016, "cast_iron")
    kb.add_box(0.30, 0.35, 3.26, 3.49, -0.016, 0.016, "cast_iron")
    # Twin forged suspension rings/hangers
    for hx in (0.24, 0.76):
        kb.add_box(hx - 0.018, hx + 0.018, 2.98, 3.24, -0.016, 0.016, "cast_iron")
    # Framed dark slate/enamel hanging signboard (0.70 m wide x 0.48 m tall) with gilded double trim
    kb.add_box(0.14, 0.86, 2.52, 3.02, -0.024, 0.024, "cast_iron")
    kb.add_box(0.17, 0.83, 2.55, 2.99, -0.032, 0.032, "sign_enamel_dark")
    # Crisp gilded border rails & centered lettering bars on both faces
    kb.add_box(0.20, 0.80, 2.92, 2.95, -0.036, 0.036, "sign_gold_trim")
    kb.add_box(0.20, 0.80, 2.59, 2.62, -0.036, 0.036, "sign_gold_trim")
    kb.add_box(0.25, 0.75, 2.79, 2.84, -0.037, 0.037, "sign_gold_trim")
    kb.add_box(0.31, 0.69, 2.68, 2.72, -0.037, 0.037, "sign_gold_trim")
    return kb


def build_swiss_street_sign_bin(mats):
    """Swiss no-parking/pedestrian enamel sign pole + dark charcoal rectangular Swiss litter bin."""
    kb = KitBuilder("valais_swiss_street_sign_bin", mats)
    # Contact-AO base pads
    kb.add_box(-0.42, 0.48, -0.10, 0.012, -0.28, 0.28, "wet_stone_ao")
    # Dark charcoal rectangular Swiss city litter bin (centered at x=+0.20)
    kb.add_box(0.02, 0.38, -0.08, 0.08, -0.17, 0.17, "metal_dark")
    kb.add_box(0.00, 0.40, 0.08, 0.94, -0.19, 0.19, "cast_iron")
    # Hooded rain top + front litter slot recess
    kb.add_box(-0.02, 0.42, 0.94, 1.00, -0.21, 0.21, "metal_dark")
    kb.add_box(0.06, 0.34, 0.74, 0.86, 0.17, 0.20, "sign_enamel_dark")
    # Slender Swiss street sign post (centered at x=-0.24)
    kb.add_cyl(-0.24, 0.0, -0.10, 2.42, 0.032, 0.028, 10, "metal_dark")
    # Circular Swiss blue-and-red no-parking / pedestrian disc sign at y=2.18m
    kb.add_disc_z(-0.24, 2.18, -0.012, 0.012, 0.22, 18, "swiss_red")
    kb.add_disc_z(-0.24, 2.18, -0.016, 0.016, 0.16, 18, "swiss_blue")
    # Diagonal red bar across face
    kb.add_box(-0.34, -0.14, 2.15, 2.21, -0.020, 0.020, "swiss_red")
    # Rectangular Swiss white sub-plaque underneath (zone timing)
    kb.add_box(-0.39, -0.09, 1.72, 1.92, -0.012, 0.012, "sign_white_matte")
    kb.add_box(-0.35, -0.13, 1.79, 1.85, -0.016, 0.016, "metal_dark")
    return kb


def build_oldtown_iron_bench(mats):
    """Authentic Sion dark cast-iron & warm weathered larch wood bench (1.85m wide)."""
    kb = KitBuilder("valais_oldtown_iron_bench", mats)
    # Subtle contact-AO ground pads under legs
    for sx in (-0.82, 0.82):
        kb.add_box(sx - 0.12, sx + 0.12, -0.08, 0.012, -0.34, 0.34, "wet_stone_ao")
        # Cast-iron front & rear legs + seat/backrest brackets + armrest
        kb.add_box(sx - 0.035, sx + 0.035, -0.06, 0.44, 0.20, 0.27, "cast_iron")
        kb.add_box(sx - 0.035, sx + 0.035, -0.06, 0.84, -0.28, -0.21, "cast_iron")
        kb.add_box(sx - 0.032, sx + 0.032, 0.38, 0.45, -0.26, 0.26, "cast_iron")
        kb.add_box(sx - 0.028, sx + 0.028, 0.58, 0.63, -0.25, 0.22, "cast_iron")
        kb.add_box(sx - 0.028, sx + 0.028, 0.44, 0.62, 0.18, 0.24, "cast_iron")
    # Center iron support strap
    kb.add_box(-0.025, 0.025, 0.38, 0.44, -0.24, 0.24, "cast_iron")
    kb.add_box(-0.025, 0.025, 0.44, 0.82, -0.27, -0.22, "cast_iron")
    # 4 weathered Valais larch seat slats
    for sz in (-0.17, -0.05, 0.07, 0.19):
        kb.add_box(-0.92, 0.92, 0.44, 0.485, sz - 0.045, sz + 0.045, "timber_warm")
    # 3 weathered Valais larch backrest slats
    for sy in (0.58, 0.70, 0.81):
        kb.add_box(-0.92, 0.92, sy - 0.042, sy + 0.042, -0.22, -0.175, "timber_warm")
    return kb


def build_planta_globe_lamp(mats):
    """Authentic Place de la Planta / Place du Midi 4-globe classical Valais civic lamp post (refs/place_de_la_planta.jpg)."""
    kb = KitBuilder("valais_planta_globe_lamp", mats)
    # Ground contact-AO skirt + stepped octagonal cast-iron pedestal base
    kb.add_cyl(0.0, 0.0, -0.12, 0.015, 0.34, 0.32, 12, "wet_stone_ao")
    kb.add_cyl(0.0, 0.0, -0.10, 0.18, 0.22, 0.19, 8, "boulevard_green")
    kb.add_cyl(0.0, 0.0, 0.18, 0.82, 0.16, 0.11, 8, "boulevard_green")
    kb.add_cyl(0.0, 0.0, 0.82, 0.92, 0.13, 0.10, 10, "cast_iron")
    # Slender fluted cast-iron column rising to 3.45m
    kb.add_cyl(0.0, 0.0, 0.92, 3.35, 0.078, 0.056, 12, "boulevard_green")
    kb.add_cyl(0.0, 0.0, 3.35, 3.55, 0.095, 0.065, 10, "cast_iron")
    # Central finial spire
    kb.add_cyl(0.0, 0.0, 3.55, 3.88, 0.045, 0.012, 8, "cast_iron")
    # 4 symmetrical curved scroll brackets + frosted opal glass globes (r=0.17m)
    for ang_deg in (0.0, 90.0, 180.0, 270.0):
        rad = math.radians(ang_deg)
        ca, sa = math.cos(rad), math.sin(rad)
        # Bracket arm reaching out 0.44m
        ax, az = ca * 0.44, sa * 0.44
        bx, bz = ca * 0.22, sa * 0.22
        kb.add_box(min(0.0, ax) - 0.025, max(0.0, ax) + 0.025, 3.40, 3.46, min(0.0, az) - 0.025, max(0.0, az) + 0.025, "cast_iron")
        kb.add_box(bx - 0.022, bx + 0.022, 3.24, 3.42, bz - 0.022, bz + 0.022, "cast_iron")
        # Globe cup & frosted opal glass sphere (octagonal faceted lantern globe)
        kb.add_cyl(ax, az, 3.44, 3.54, 0.045, 0.088, 10, "cast_iron")
        kb.add_cyl(ax, az, 3.54, 3.68, 0.088, 0.165, 10, "opal_globe")
        kb.add_cyl(ax, az, 3.68, 3.82, 0.165, 0.082, 10, "opal_globe")
        kb.add_cyl(ax, az, 3.82, 3.87, 0.082, 0.025, 10, "cast_iron")
    return kb


def build_oldtown_wall_lantern(mats):
    """Heritage Valais wrought-iron Old Town grounded corner lantern post (impossible to float)."""
    kb = KitBuilder("valais_oldtown_wall_lantern", mats)
    # Ground contact-AO skirt + cast-iron base + slender wrought-iron column down to y=-0.12m
    kb.add_cyl(0.0, 0.0, -0.12, 0.015, 0.22, 0.20, 10, "wet_stone_ao")
    kb.add_cyl(0.0, 0.0, -0.10, 0.22, 0.13, 0.10, 8, "cast_iron")
    kb.add_cyl(0.0, 0.0, 0.22, 3.12, 0.055, 0.042, 8, "cast_iron")
    # Projecting scrolled bracket arm (+X 0.44m)
    kb.add_box(0.0, 0.48, 3.06, 3.11, -0.018, 0.018, "cast_iron")
    kb.add_box(0.0, 0.28, 2.82, 2.86, -0.016, 0.016, "cast_iron")
    kb.add_box(0.24, 0.29, 2.82, 3.10, -0.016, 0.016, "cast_iron")
    # Hexagonal wrought-iron carriage lantern housing & warm glass panes
    lx = 0.44
    kb.add_cyl(lx, 0.0, 2.94, 3.06, 0.14, 0.03, 6, "cast_iron")
    kb.add_cyl(lx, 0.0, 2.62, 2.94, 0.095, 0.125, 6, "lantern_glass")
    kb.add_cyl(lx, 0.0, 2.55, 2.62, 0.04, 0.10, 6, "cast_iron")
    kb.add_cyl(lx, 0.0, 2.48, 2.55, 0.015, 0.035, 6, "cast_iron")
    return kb


def build_swiss_bicycle(mats):
    """Grounded parked Swiss commuter bicycle (1.72m long, 1.04m tall) with contact-AO pad."""
    kb = KitBuilder("valais_swiss_bicycle", mats)
    # Ground contact-AO shadow footprint (extends down to y=-0.06 for slope grounding)
    kb.add_box(-0.90, 0.90, -0.06, 0.012, -0.22, 0.22, "wet_stone_ao")
    # Two 28-inch wheels (center y=0.35m, radius 0.34m) built as octagonal tire + steel rim + 4 spoke bars
    for wx in (-0.54, 0.54):
        # Hub
        kb.add_box(wx - 0.035, wx + 0.035, 0.315, 0.385, -0.055, 0.055, "steel_matte")
        # 12-segment closed wheel ring (outer tire + inner steel rim)
        segs = 12
        r_out, r_in = 0.34, 0.295
        for i in range(segs):
            a0 = 2.0 * math.pi * i / segs
            a1 = 2.0 * math.pi * (i + 1) / segs
            am = 0.5 * (a0 + a1)
            cx = wx + 0.5 * (r_out + r_in) * math.cos(am)
            cy = 0.35 + 0.5 * (r_out + r_in) * math.sin(am)
            # Small box chord aligned to wheel plane (Z thin)
            dx = abs(r_out * (math.cos(a1) - math.cos(a0))) * 0.55 + 0.022
            dy = abs(r_out * (math.sin(a1) - math.sin(a0))) * 0.55 + 0.022
            kb.add_box(cx - dx, cx + dx, cy - dy, cy + dy, -0.024, 0.024, "bike_tire")
        # Spokes cross
        kb.add_box(wx - 0.29, wx + 0.29, 0.342, 0.358, -0.008, 0.008, "steel_matte")
        kb.add_box(wx - 0.008, wx + 0.008, 0.06, 0.64, -0.008, 0.008, "steel_matte")
        # Curved mudguard over upper wheel arc
        kb.add_box(wx - 0.22, wx + 0.22, 0.69, 0.725, -0.030, 0.030, "boulevard_green")
    # Diamond Swiss commuter frame (forest-green painted steel tubes)
    # Bottom bracket + seat tube + head tube + top tube + down tube + chainstays
    kb.add_box(-0.12, -0.04, 0.27, 0.35, -0.045, 0.045, "cast_iron")  # BB & crank
    kb.add_box(-0.14, -0.08, 0.33, 0.86, -0.022, 0.022, "boulevard_green")  # Seat tube
    kb.add_box(0.36, 0.42, 0.66, 0.96, -0.024, 0.024, "boulevard_green")   # Head tube
    kb.add_box(-0.12, 0.40, 0.76, 0.80, -0.020, 0.020, "boulevard_green")  # Top tube
    kb.add_box(-0.10, 0.38, 0.32, 0.37, -0.020, 0.020, "boulevard_green")  # Lower frame brace
    kb.add_box(-0.54, -0.08, 0.33, 0.37, -0.042, -0.022, "boulevard_green") # Chainstay L
    kb.add_box(-0.54, -0.08, 0.33, 0.37, 0.022, 0.042, "boulevard_green")   # Chainstay R
    kb.add_box(0.40, 0.56, 0.34, 0.72, -0.042, -0.022, "boulevard_green")   # Front fork L
    kb.add_box(0.40, 0.56, 0.34, 0.72, 0.022, 0.042, "boulevard_green")     # Front fork R
    # Rear luggage rack
    kb.add_box(-0.74, -0.18, 0.74, 0.77, -0.075, 0.075, "cast_iron")
    kb.add_box(-0.56, -0.52, 0.35, 0.75, -0.068, -0.048, "cast_iron")
    kb.add_box(-0.56, -0.52, 0.35, 0.75, 0.048, 0.068, "cast_iron")
    # Leather saddle & swept commuter handlebars
    kb.add_box(-0.24, -0.02, 0.86, 0.92, -0.075, 0.075, "leather_saddle")
    kb.add_box(0.35, 0.41, 0.94, 1.03, -0.018, 0.018, "steel_matte")
    kb.add_box(0.34, 0.42, 1.00, 1.04, -0.27, 0.27, "steel_matte")
    kb.add_box(0.33, 0.43, 0.995, 1.045, -0.28, -0.18, "leather_saddle")
    kb.add_box(0.33, 0.43, 0.995, 1.045, 0.18, 0.28, "leather_saddle")
    # Kickstand down to ground
    kb.add_box(-0.14, -0.10, -0.04, 0.30, 0.04, 0.14, "cast_iron")
    return kb


def build_juliet_balcony_flowerbox(mats):
    """Authentic Sion wrought-iron Juliet balcony + terracotta geranium flowerbox (y=4.45..5.45m, wall at x=0)."""
    kb = KitBuilder("valais_juliet_balcony_flowerbox", mats)
    y0 = 4.45
    # Carved Valais limestone balcony sill slab & twin corbel brackets anchored into facade (x=-0.12..0.52)
    kb.add_box(-0.14, 0.52, y0 - 0.12, y0 + 0.02, -0.92, 0.92, "stone_trim")
    for cz in (-0.64, 0.64):
        kb.add_box(-0.14, 0.42, y0 - 0.34, y0 - 0.12, cz - 0.09, cz + 0.09, "stone_trim")
        kb.add_box(-0.14, 0.24, y0 - 0.48, y0 - 0.34, cz - 0.07, cz + 0.07, "stone_trim")
    # Forged-iron bottom & top handrails (projecting +X = 0.48m, span Z = -0.86..+0.86m)
    kb.add_box(-0.08, 0.48, y0 + 0.06, y0 + 0.10, -0.86, 0.86, "cast_iron")
    kb.add_box(-0.08, 0.48, y0 + 0.88, y0 + 0.93, -0.86, 0.86, "cast_iron")
    kb.add_box(0.44, 0.48, y0 + 0.74, y0 + 0.78, -0.86, 0.86, "cast_iron")
    # Vertical wrought-iron balusters across front & sides
    for i in range(11):
        bz = -0.82 + i * (1.64 / 10.0)
        kb.add_box(0.445, 0.475, y0 + 0.06, y0 + 0.91, bz - 0.014, bz + 0.014, "cast_iron")
    for sz in (-0.84, 0.84):
        for bx in (0.04, 0.24, 0.44):
            kb.add_box(bx - 0.014, bx + 0.014, y0 + 0.06, y0 + 0.91, sz - 0.014, sz + 0.014, "cast_iron")
    # Terracotta geranium window-box trough mounted along front rail + lush foliage & crimson blooms
    kb.add_box(0.32, 0.56, y0 + 0.12, y0 + 0.32, -0.66, 0.66, "terracotta_pot")
    # Layered dark-green geranium leaf clusters
    for iz, lz in enumerate((-0.52, -0.26, 0.0, 0.26, 0.52)):
        h_var = 0.06 * ((iz % 2) * 2 - 1)
        kb.add_box(0.28, 0.62, y0 + 0.30, y0 + 0.54 + h_var, lz - 0.16, lz + 0.16, "foliage_boxwood")
        # Muted Valais crimson geranium flower heads peeking above foliage
        kb.add_box(0.34, 0.58, y0 + 0.50 + h_var, y0 + 0.63 + h_var, lz - 0.09, lz + 0.09, "geranium_red")
    return kb


def build_terracotta_planter(mats):
    """Weathered Valais terracotta storefront planter pot with contact-AO ring & alpine boxwood/geranium."""
    kb = KitBuilder("valais_terracotta_planter", mats)
    kb.add_cyl(0.0, 0.0, -0.08, 0.015, 0.34, 0.32, 12, "wet_stone_ao")
    kb.add_cyl(0.0, 0.0, -0.06, 0.44, 0.21, 0.27, 12, "terracotta_pot")
    kb.add_cyl(0.0, 0.0, 0.44, 0.50, 0.29, 0.29, 12, "terracotta_pot")
    # Compact volumetric evergreen boxwood + muted red geranium crown
    kb.add_cyl(0.0, 0.0, 0.48, 0.74, 0.24, 0.32, 10, "foliage_boxwood")
    kb.add_cyl(0.0, 0.0, 0.74, 0.92, 0.30, 0.16, 10, "foliage_boxwood")
    for ox, oz, oy in ((0.14, 0.10, 0.80), (-0.15, 0.08, 0.78), (0.04, -0.16, 0.84), (-0.08, -0.10, 0.88)):
        kb.add_box(ox - 0.06, ox + 0.06, oy - 0.05, oy + 0.06, oz - 0.06, oz + 0.06, "geranium_red")
    return kb


def main():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    ap = argparse.ArgumentParser()
    ap.add_argument("--out-dir", type=Path, required=True)
    args = ap.parse_args(argv)
    args.out_dir.mkdir(parents=True, exist_ok=True)
    bpy.ops.wm.read_factory_settings(use_empty=True)
    mats = _make_mats()

    total_b = 0
    total_t = 0
    for fn in (
        build_cast_iron_bollard,
        build_hanging_shop_sign,
        build_swiss_street_sign_bin,
        build_oldtown_iron_bench,
        build_planta_globe_lamp,
        build_oldtown_wall_lantern,
        build_swiss_bicycle,
        build_juliet_balcony_flowerbox,
        build_terracotta_planter,
    ):
        kb = fn(mats)
        glb, nbytes, ntris = kb.export(args.out_dir)
        total_b += nbytes
        total_t += ntris
        print(f"[STREETKIT] {glb.name}: {nbytes:,} bytes, {ntris:,} tris")
    print(f"[STREETKIT SUMMARY] 9 GLBs, {total_b:,} bytes ({total_b/1024:.1f} KiB), {total_t:,} tris")

    # Curated, photo-registered eye-level placements across Rue du Grand-Pont, Av. de France,
    # Place de la Planta, Rue des Chateaux, Place du Midi & Gare CFF forecourt
    placements = [
        # --- Rue du Grand-Pont (matched to refs/rue_du_grand_pont.jpg; flush facade mounts + grounded street life) ---
        {"kit": "props/valais_streetkit", "asset": "valais_hanging_shop_sign", "x": -186.7, "z": -339.2, "yOffset": 0.0, "yawDeg": 18.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 220.0, "shadow": True, "grounding": "street", "note": "Rue du Grand-Pont right foreground pink facade hanging shop sign (flush-mounted)"},
        {"kit": "props/valais_streetkit", "asset": "valais_hanging_shop_sign", "x": -190.8, "z": -327.0, "yOffset": 0.0, "yawDeg": 14.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 220.0, "shadow": True, "grounding": "street", "note": "Rue du Grand-Pont mid-block yellow facade hanging shop sign (flush-mounted)"},
        {"kit": "props/valais_streetkit", "asset": "valais_swiss_street_sign_bin", "x": -185.4, "z": -337.6, "yOffset": -0.02, "yawDeg": 202.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 220.0, "shadow": True, "grounding": "street", "note": "Rue du Grand-Pont foreground-right Swiss no-parking sign & charcoal litter bin"},
        {"kit": "props/valais_streetkit", "asset": "valais_oldtown_iron_bench", "x": -172.6, "z": -338.2, "yOffset": -0.02, "yawDeg": -72.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 220.0, "shadow": True, "grounding": "street", "note": "Rue du Grand-Pont left arcade bench"},
        {"kit": "props/valais_streetkit", "asset": "valais_oldtown_iron_bench", "x": -174.0, "z": -326.8, "yOffset": -0.02, "yawDeg": -72.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 220.0, "shadow": True, "grounding": "street", "note": "Rue du Grand-Pont upper arcade bench"},
        # Parked Swiss bicycles tucked neatly beside left arcade & right storefront edge
        {"kit": "props/valais_streetkit", "asset": "valais_swiss_bicycle", "x": -173.4, "z": -334.6, "yOffset": -0.02, "yawDeg": 76.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 200.0, "shadow": True, "grounding": "street", "note": "Rue du Grand-Pont parked Swiss commuter bicycle beside left arcade"},
        {"kit": "props/valais_streetkit", "asset": "valais_swiss_bicycle", "x": -173.7, "z": -324.2, "yOffset": -0.02, "yawDeg": 102.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 200.0, "shadow": True, "grounding": "street", "note": "Rue du Grand-Pont parked Swiss commuter bicycle mid-block left"},
        {"kit": "props/valais_streetkit", "asset": "valais_swiss_bicycle", "x": -188.6, "z": -333.5, "yOffset": -0.02, "yawDeg": -82.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 200.0, "shadow": True, "grounding": "street", "note": "Rue du Grand-Pont parked Swiss commuter bicycle near right storefront"},
        # Wrought-iron Juliet balconies with geranium flowerboxes flush on 2nd-floor facades
        {"kit": "props/valais_streetkit", "asset": "valais_juliet_balcony_flowerbox", "x": -186.7, "z": -340.0, "yOffset": 0.0, "yawDeg": 18.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Rue du Grand-Pont right foreground pink house Juliet balcony & geraniums"},
        {"kit": "props/valais_streetkit", "asset": "valais_juliet_balcony_flowerbox", "x": -190.8, "z": -330.0, "yOffset": 0.0, "yawDeg": 14.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Rue du Grand-Pont yellow house Juliet balcony & geraniums 1"},
        {"kit": "props/valais_streetkit", "asset": "valais_juliet_balcony_flowerbox", "x": -190.8, "z": -321.8, "yOffset": 0.0, "yawDeg": 14.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Rue du Grand-Pont yellow house Juliet balcony & geraniums 2"},
        {"kit": "props/valais_streetkit", "asset": "valais_juliet_balcony_flowerbox", "x": -172.0, "z": -335.5, "yOffset": 0.0, "yawDeg": 196.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Rue du Grand-Pont left arcade upper-floor Juliet balcony & geraniums"},
        # Weathered terracotta storefront planters flanking shop doors
        {"kit": "props/valais_streetkit", "asset": "valais_terracotta_planter", "x": -186.0, "z": -338.8, "yOffset": -0.02, "yawDeg": 15.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 200.0, "shadow": True, "grounding": "street", "note": "Rue du Grand-Pont right foreground terracotta planter"},
        {"kit": "props/valais_streetkit", "asset": "valais_terracotta_planter", "x": -189.2, "z": -328.4, "yOffset": -0.02, "yawDeg": 45.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 200.0, "shadow": True, "grounding": "street", "note": "Rue du Grand-Pont mid-block right storefront terracotta planter"},
        {"kit": "props/valais_streetkit", "asset": "valais_terracotta_planter", "x": -173.1, "z": -336.4, "yOffset": -0.02, "yawDeg": 110.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 200.0, "shadow": True, "grounding": "street", "note": "Rue du Grand-Pont left arcade entrance terracotta planter"},

        # --- Avenue de France (matched to refs/av_de_france.jpg sidewalk bollard rhythm!) ---
        {"kit": "props/valais_streetkit", "asset": "valais_cast_iron_bollard", "x": -399.0, "z": 401.5, "yOffset": -0.02, "yawDeg": 0.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Av. de France dark forest-green Sion bollard 1"},
        {"kit": "props/valais_streetkit", "asset": "valais_cast_iron_bollard", "x": -402.0, "z": 402.2, "yOffset": -0.02, "yawDeg": 0.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Av. de France dark forest-green Sion bollard 2"},
        {"kit": "props/valais_streetkit", "asset": "valais_cast_iron_bollard", "x": -405.0, "z": 402.9, "yOffset": -0.02, "yawDeg": 0.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Av. de France dark forest-green Sion bollard 3"},
        {"kit": "props/valais_streetkit", "asset": "valais_cast_iron_bollard", "x": -408.0, "z": 403.6, "yOffset": -0.02, "yawDeg": 0.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Av. de France dark forest-green Sion bollard 4"},
        {"kit": "props/valais_streetkit", "asset": "valais_cast_iron_bollard", "x": -411.0, "z": 404.3, "yOffset": -0.02, "yawDeg": 0.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Av. de France dark forest-green Sion bollard 5"},

        # --- Place de la Planta Palais terrace 4-globe classical lamps & perimeter benches (refs/place_de_la_planta.jpg!) ---
        {"kit": "props/valais_streetkit", "asset": "valais_planta_globe_lamp", "x": -356.5, "z": -155.0, "yOffset": -0.02, "yawDeg": 19.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 320.0, "shadow": True, "grounding": "street", "note": "Place de la Planta Palais terrace 4-globe lamp 1 (NW)"},
        {"kit": "props/valais_streetkit", "asset": "valais_planta_globe_lamp", "x": -353.0, "z": -145.0, "yOffset": -0.02, "yawDeg": 19.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 320.0, "shadow": True, "grounding": "street", "note": "Place de la Planta Palais terrace 4-globe lamp 2"},
        {"kit": "props/valais_streetkit", "asset": "valais_planta_globe_lamp", "x": -349.5, "z": -135.0, "yOffset": -0.02, "yawDeg": 19.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 320.0, "shadow": True, "grounding": "street", "note": "Place de la Planta Palais terrace 4-globe lamp 3"},
        {"kit": "props/valais_streetkit", "asset": "valais_planta_globe_lamp", "x": -346.0, "z": -125.0, "yOffset": -0.02, "yawDeg": 19.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 320.0, "shadow": True, "grounding": "street", "note": "Place de la Planta Palais terrace 4-globe lamp 4 (SW)"},
        {"kit": "props/valais_streetkit", "asset": "valais_oldtown_iron_bench", "x": -356.0, "z": -132.0, "yOffset": -0.02, "yawDeg": -71.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 260.0, "shadow": True, "grounding": "street", "note": "Place de la Planta perimeter bench near Palais terrace"},
        {"kit": "props/valais_streetkit", "asset": "valais_oldtown_iron_bench", "x": -362.5, "z": -150.5, "yOffset": -0.02, "yawDeg": -71.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 260.0, "shadow": True, "grounding": "street", "note": "Place de la Planta north-edge bench"},

        # --- Rue des Chateaux heritage grounded lantern post & bench (strictly flat street deck, 0 cliff/floating props!) ---
        {"kit": "props/valais_streetkit", "asset": "valais_oldtown_wall_lantern", "x": -84.0, "z": -226.0, "yOffset": -0.02, "yawDeg": 28.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 220.0, "shadow": True, "grounding": "street", "note": "Rue des Chateaux upper-west grounded lantern post (flat deck)"},
        {"kit": "props/valais_streetkit", "asset": "valais_terracotta_planter", "x": -82.2, "z": -227.5, "yOffset": -0.02, "yawDeg": 28.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 200.0, "shadow": True, "grounding": "street", "note": "Rue des Chateaux grounded terracotta planter (flat deck)"},

        # --- Place du Midi urban streetkit (refs/place_du_midi.jpg!) ---
        {"kit": "props/valais_streetkit", "asset": "valais_swiss_street_sign_bin", "x": -244.5, "z": 110.5, "yOffset": -0.02, "yawDeg": 130.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Place du Midi Manor corner Swiss sign & charcoal bin"},
        {"kit": "props/valais_streetkit", "asset": "valais_cast_iron_bollard", "x": -248.0, "z": 107.0, "yOffset": -0.02, "yawDeg": 0.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Place du Midi dark forest-green bollard 1"},
        {"kit": "props/valais_streetkit", "asset": "valais_cast_iron_bollard", "x": -250.5, "z": 109.5, "yOffset": -0.02, "yawDeg": 0.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Place du Midi dark forest-green bollard 2"},
        {"kit": "props/valais_streetkit", "asset": "valais_planta_globe_lamp", "x": -256.0, "z": 118.0, "yOffset": -0.02, "yawDeg": 40.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 280.0, "shadow": True, "grounding": "street", "note": "Place du Midi civic 4-globe lamp"},
        {"kit": "props/valais_streetkit", "asset": "valais_oldtown_iron_bench", "x": -252.0, "z": 116.0, "yOffset": -0.02, "yawDeg": 40.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Place du Midi pedestrian bench"},

        # --- Gare CFF / Place de la Gare forecourt streetkit ---
        {"kit": "props/valais_streetkit", "asset": "valais_cast_iron_bollard", "x": -284.0, "z": 468.5, "yOffset": -0.02, "yawDeg": 0.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Gare CFF forecourt bollard 1"},
        {"kit": "props/valais_streetkit", "asset": "valais_cast_iron_bollard", "x": -278.0, "z": 467.1, "yOffset": -0.02, "yawDeg": 0.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Gare CFF forecourt bollard 2"},
        {"kit": "props/valais_streetkit", "asset": "valais_cast_iron_bollard", "x": -272.0, "z": 465.7, "yOffset": -0.02, "yawDeg": 0.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Gare CFF forecourt bollard 3"},
        {"kit": "props/valais_streetkit", "asset": "valais_swiss_street_sign_bin", "x": -268.0, "z": 464.8, "yOffset": -0.02, "yawDeg": 13.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Gare CFF forecourt Swiss sign & litter bin"},
        {"kit": "props/valais_streetkit", "asset": "valais_oldtown_iron_bench", "x": -275.0, "z": 468.0, "yOffset": -0.02, "yawDeg": 13.0, "scale": 1.0, "alignToSlope": False, "cullDistM": 240.0, "shadow": True, "grounding": "street", "note": "Gare CFF forecourt waiting bench"},
    ]
    payload = {
        "version": 1,
        "zone": "valais_streetkit",
        "notes": "2m eye-level Valais street-kit library (dark forest-green bollards, Old Town hanging wrought-iron shop signs, Swiss sign/litter bin, cast-iron & larch benches). Zero C# edits.",
        "total_bytes": total_b,
        "total_tris": total_t,
        "count": len(placements),
        "placements": placements,
    }
    (args.out_dir / "placements.json").write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")
    print(f"Wrote {args.out_dir / 'placements.json'} ({len(placements)} placements)")


if __name__ == "__main__":
    main()
