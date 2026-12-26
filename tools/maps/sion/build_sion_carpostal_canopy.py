#!/usr/bin/env python3
"""Deterministic Blender 5.3.1 generator for the Sion CarPostal Bus Terminal Canopy
(Place de la Gare / Av. de France junction, replaces swisstopo bid=2110).

Calibrated against:
  - swisstopo swissBUILDINGS3D 3.0 (city_6_10.rcga bid=2110) exact parallelogram footprint
  - swisstopo swissSURFACE3D 0.5m LiDAR DSM (median roof height = 13.77 m)
  - Mapillary street photos gare_00_121317947453131.jpg (mly_gare_ese) &
    avfrance_w_00_1159654901629257.jpg (mly_gare_wsw)

Architectural features:
  - Clean dark-anthracite metallic architectural fascia with subtle panel seams,
    brushed-aluminum lower drip flashing, and signature angled upper fascia bevel
    reaching y = 13.80 m (matching dsm_05m 13.77 m to ~0.05 m).
  - Warm laminated-timber (glulam) coffered structural soffit beam grid (7 longitudinal
    x 15 transverse beams, y = 11.50..11.96 m) cleanly enclosing the pre-baked RCGA slab
    (12.03..12.17 m) with zero bleed.
  - Recessed warm-white linear LED light strips inside the coffered soffit bays.
  - Crisp non-mirrored CarPostal + Swiss Post horn + Swiss cross fascia signs on the
    North (mly_gare_ese), East (mly_gare_wsw), and West (Av. de France) faces.
  - Dark-anthracite steel structural H-columns + central transit core + suspended
    overhead blue LED bus-bay departure monitors.

Usage:
  "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
      --background --factory-startup \\
      --python tools/maps/sion/build_sion_carpostal_canopy.py -- \\
      --out-dir assets/kits/sion/landmarks/carpostal_canopy
"""
from __future__ import annotations

import argparse
import json
import math
import os
import struct
import sys
import tempfile
from pathlib import Path
from typing import Sequence

import bmesh
import bpy
import numpy as np
from mathutils import Vector

REPO_ROOT = Path(__file__).resolve().parents[3]
CANOPY_ANCHOR = (-343.31, 7.32, 460.66)
REPLACES_CGA_BIDS = [2110]

# Exact bid=2110 parallelogram corners from city_6_10.rcga:
#   NW = (-361.38, 432.11), NE = (-340.60, 437.30)
#   SW = (-345.99, 484.12), SE = (-325.27, 489.11)
# Center = (-343.31, 460.66). Expand outward by +0.32m on all edges to 100% enclose
# pre-baked city_rcga.clod slab even prior to --cga-only consolidation cull.
CENTER_XZ = (-343.31, 460.66)
U_FULL = (20.75, 5.09)     # NW -> NE vector (len ~21.37 m)
V_FULL = (15.36, 51.91)    # NW -> SW vector (len ~54.13 m)
# Slightly expanded full spans (+0.64 m total each way)
U_LEN = math.hypot(*U_FULL)
V_LEN = math.hypot(*V_FULL)
U_SPAN = (U_FULL[0] * (U_LEN + 0.68) / U_LEN, U_FULL[1] * (U_LEN + 0.68) / U_LEN)
V_SPAN = (V_FULL[0] * (V_LEN + 0.68) / V_LEN, V_FULL[1] * (V_LEN + 0.68) / V_LEN)

# Exact RCGA column centers to enclose cleanly
RCGA_CORNER_COLS = [
    (-360.80, 432.67),
    (-340.92, 437.63),
    (-345.67, 483.78),
    (-325.85, 488.56),
]

# Crisp 5x7 bitmap font for CarPostal signage & departure displays
FONT_5X7: dict[str, tuple[str, ...]] = {
    "A": (".###.", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"),
    "B": ("####.", "#...#", "#...#", "####.", "#...#", "#...#", "####."),
    "C": (".####", "#....", "#....", "#....", "#....", "#....", ".####"),
    "D": ("####.", "#...#", "#...#", "#...#", "#...#", "#...#", "####."),
    "E": ("#####", "#....", "#....", "####.", "#....", "#....", "#####"),
    "F": ("#####", "#....", "#....", "####.", "#....", "#....", "#...."),
    "G": (".####", "#....", "#....", "#..##", "#...#", "#...#", ".###."),
    "H": ("#...#", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"),
    "I": (".###.", "..#..", "..#..", "..#..", "..#..", "..#..", ".###."),
    "L": ("#....", "#....", "#....", "#....", "#....", "#....", "#####"),
    "M": ("#...#", "##.##", "#.#.#", "#...#", "#...#", "#...#", "#...#"),
    "N": ("#...#", "##..#", "#.#.#", "#..##", "#...#", "#...#", "#...#"),
    "O": (".###.", "#...#", "#...#", "#...#", "#...#", "#...#", ".###."),
    "P": ("####.", "#...#", "#...#", "####.", "#....", "#....", "#...."),
    "Q": (".###.", "#...#", "#...#", "#...#", "#.#.#", "#..#.", ".##.#"),
    "R": ("####.", "#...#", "#...#", "####.", "#.#..", "#..#.", "#...#"),
    "S": (".####", "#....", "#....", ".###.", "....#", "....#", "####."),
    "T": ("#####", "..#..", "..#..", "..#..", "..#..", "..#..", "..#.."),
    "U": ("#...#", "#...#", "#...#", "#...#", "#...#", "#...#", ".###."),
    "V": ("#...#", "#...#", "#...#", "#...#", ".#.#.", ".#.#.", "..#.."),
    "W": ("#...#", "#...#", "#...#", "#...#", "#.#.#", "##.##", "#...#"),
    "Z": ("#####", "....#", "...#.", "..#..", ".#...", "#....", "#####"),
    "0": (".###.", "#..##", "#.#.#", "#.#.#", "##..#", "#...#", ".###."),
    "1": ("..#..", ".##..", "..#..", "..#..", "..#..", "..#..", ".###."),
    "2": (".###.", "#...#", "....#", "..##.", ".#...", "#....", "#####"),
    "3": ("####.", "....#", "....#", ".###.", "....#", "....#", "####."),
    "4": ("#..#.", "#..#.", "#..#.", "#####", "...#.", "...#.", "...#."),
    "5": ("#####", "#....", "####.", "....#", "....#", "#...#", ".###."),
    "6": (".###.", "#....", "####.", "#...#", "#...#", "#...#", ".###."),
    "7": ("#####", "....#", "...#.", "..#..", ".#...", ".#...", ".#..."),
    "8": (".###.", "#...#", "#...#", ".###.", "#...#", "#...#", ".###."),
    "9": (".###.", "#...#", "#...#", ".####", "....#", "....#", ".###."),
    ":": (".....", ".##..", ".##..", ".....", ".##..", ".##..", "....."),
    "a": (".....", ".....", ".###.", "....#", ".####", "#...#", ".####"),
    "l": (".##..", "..#..", "..#..", "..#..", "..#..", "..#..", ".###."),
    "o": (".....", ".....", ".###.", "#...#", "#...#", "#...#", ".###."),
    "r": (".....", ".....", "#.##.", "##..#", "#....", "#....", "#...."),
    "s": (".....", ".....", ".####", "#....", ".###.", "....#", "####."),
    "t": ("..#..", "..#..", "#####", "..#..", "..#..", "..#..", "...##"),
    " ": (".....", ".....", ".....", ".....", ".....", ".....", "....."),
}


def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def st_to_xz(s: float, t: float) -> tuple[float, float]:
    """Map affine canopy coordinates s in [-0.5, 0.5] (W->E), t in [-0.5, 0.5] (N->S) to world XZ."""
    return (
        CENTER_XZ[0] + s * U_SPAN[0] + t * V_SPAN[0],
        CENTER_XZ[1] + s * U_SPAN[1] + t * V_SPAN[1],
    )


def _save_jpg(arr: np.ndarray, path: Path, quality: int = 86):
    h, w, c = arr.shape
    flipped = np.flipud(np.clip(arr, 0.0, 1.0))
    rgba = np.ones((h, w, 4), dtype=np.float32)
    rgba[..., :c] = flipped
    img = bpy.data.images.new(name=path.stem, width=w, height=h, alpha=False, float_buffer=False)
    img.colorspace_settings.name = "Non-Color"
    img.pixels.foreach_set(rgba.ravel())
    sc = bpy.context.scene
    prev = (
        sc.render.image_settings.file_format,
        sc.render.image_settings.color_mode,
        sc.render.image_settings.quality,
        sc.view_settings.view_transform,
        sc.view_settings.look,
        sc.view_settings.exposure,
        sc.view_settings.gamma,
    )
    sc.view_settings.view_transform = "Raw"
    sc.view_settings.look = "None"
    sc.view_settings.exposure = 0.0
    sc.view_settings.gamma = 1.0
    sc.render.image_settings.file_format = "JPEG"
    sc.render.image_settings.color_mode = "RGB"
    sc.render.image_settings.quality = quality
    img.save_render(str(path), scene=sc)
    bpy.data.images.remove(img)
    (
        sc.render.image_settings.file_format,
        sc.render.image_settings.color_mode,
        sc.render.image_settings.quality,
        sc.view_settings.view_transform,
        sc.view_settings.look,
        sc.view_settings.exposure,
        sc.view_settings.gamma,
    ) = prev


def _tileable_fbm(res: int, octaves: list[tuple[int, float]], seed: int) -> np.ndarray:
    rng = np.random.default_rng(seed)
    acc = np.zeros((res, res), dtype=np.float32)
    total_w = 0.0
    yy = np.arange(res, dtype=np.float32)
    xx = np.arange(res, dtype=np.float32)
    for freq, amp in octaves:
        grid = rng.random((freq, freq), dtype=np.float32)
        fy = (yy / res) * freq
        fx = (xx / res) * freq
        y0 = np.floor(fy).astype(np.int32) % freq
        x0 = np.floor(fx).astype(np.int32) % freq
        y1 = (y0 + 1) % freq
        x1 = (x0 + 1) % freq
        ty = fy - np.floor(fy)
        tx = fx - np.floor(fx)
        ty = ty * ty * (3.0 - 2.0 * ty)
        tx = tx * tx * (3.0 - 2.0 * tx)
        v00 = grid[y0[:, None], x0[None, :]]
        v10 = grid[y0[:, None], x1[None, :]]
        v01 = grid[y1[:, None], x0[None, :]]
        v11 = grid[y1[:, None], x1[None, :]]
        val = (
            (v00 * (1.0 - tx[None, :]) + v10 * tx[None, :]) * (1.0 - ty[:, None])
            + (v01 * (1.0 - tx[None, :]) + v11 * tx[None, :]) * ty[:, None]
        )
        acc += val * amp
        total_w += amp
    return np.clip(acc / max(total_w, 1e-6), 0.0, 1.0)


def _height_to_normal(height: np.ndarray, strength: float) -> np.ndarray:
    dhdx = (np.roll(height, -1, axis=1) - np.roll(height, 1, axis=1)) * 0.5 * strength
    dhdy = (np.roll(height, -1, axis=0) - np.roll(height, 1, axis=0)) * 0.5 * strength
    nx, ny, nz = -dhdx, dhdy, np.ones_like(height)
    inv = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
    return np.stack([nx * inv * 0.5 + 0.5, ny * inv * 0.5 + 0.5, nz * inv * 0.5 + 0.5], axis=-1)


def _draw_text(canvas: np.ndarray, text: str, x0: int, y0: int, scale: int, color: tuple[float, float, float], gap: int = 1) -> int:
    h, w, _ = canvas.shape
    x = x0
    for ch in text:
        glyph = FONT_5X7.get(ch, FONT_5X7.get(ch.upper(), FONT_5X7[" "]))
        for gy, row in enumerate(glyph):
            for gx, bit in enumerate(row):
                if bit == "#":
                    px0 = x + gx * scale
                    py0 = y0 + gy * scale
                    px1 = min(w, px0 + scale)
                    py1 = min(h, py0 + scale)
                    if px0 >= 0 and py0 >= 0 and px1 > px0 and py1 > py0:
                        canvas[py0:py1, px0:px1] = color
        x += (5 + gap) * scale
    return x


def _gen_textures(tex_dir: Path) -> dict[str, dict[str, Path]]:
    # 1. Architectural dark-anthracite composite fascia panels (with clean vertical panel seams)
    res = 256
    n = _tileable_fbm(res, [(4, 0.4), (16, 0.35), (48, 0.25)], 710)
    fascia = np.zeros((res, res, 3), dtype=np.float32)
    fascia[..., 0] = 0.145 + 0.020 * (n - 0.5)
    fascia[..., 1] = 0.160 + 0.020 * (n - 0.5)
    fascia[..., 2] = 0.185 + 0.022 * (n - 0.5)
    h_f = n * 0.3
    # Crisp vertical cassette panel joints (4 panels per tile)
    for px in (0, 64, 128, 192):
        fascia[:, px:px + 2] *= 0.55
        h_f[:, px:px + 2] -= 0.45
    # Subtle horizontal upper/lower shadow reveal
    fascia[0:4, :] *= 0.72
    fascia[-4:, :] *= 0.72
    p_fb = tex_dir / "fascia_base.jpg"
    p_fn = tex_dir / "fascia_nrm.jpg"
    _save_jpg(fascia, p_fb, quality=86)
    _save_jpg(_height_to_normal(h_f, 2.2), p_fn, quality=76)

    # 2. Warm honey-amber glulam structural timber soffit & beams
    nt = _tileable_fbm(res, [(2, 0.35), (8, 0.35), (32, 0.30)], 720)
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)
    grain = 0.5 + 0.5 * np.sin((yy / res) * 28.0 * math.pi + nt * 5.0)
    plank = ((np.arange(res) % 32) < 2).astype(np.float32)
    wood = np.zeros((res, res, 3), dtype=np.float32)
    wood[..., 0] = 0.56 + 0.10 * (grain - 0.5) + 0.05 * (nt - 0.5)
    wood[..., 1] = 0.39 + 0.07 * (grain - 0.5) + 0.04 * (nt - 0.5)
    wood[..., 2] = 0.21 + 0.04 * (grain - 0.5) + 0.03 * (nt - 0.5)
    wood *= (1.0 - 0.28 * plank[:, None, None])
    h_w = grain * 0.35 + nt * 0.25 - plank[:, None] * 0.6
    p_wb = tex_dir / "timber_base.jpg"
    p_wn = tex_dir / "timber_nrm.jpg"
    _save_jpg(wood, p_wb, quality=86)
    _save_jpg(_height_to_normal(h_w, 2.0), p_wn, quality=76)

    # 3. Roof dark-gravel / bituminous membrane
    nr = _tileable_fbm(res, [(6, 0.3), (24, 0.35), (64, 0.35)], 730)
    roof = np.zeros((res, res, 3), dtype=np.float32)
    roof[..., 0] = 0.20 + 0.05 * (nr - 0.5)
    roof[..., 1] = 0.205 + 0.05 * (nr - 0.5)
    roof[..., 2] = 0.215 + 0.05 * (nr - 0.5)
    p_rb = tex_dir / "roof_base.jpg"
    _save_jpg(roof, p_rb, quality=80)

    # 4. Crisp CarPostal illuminated fascia sign (1024 x 160):
    #    Dark anthracite panel + yellow Swiss Post horn emblem + "CarPostal" + red/white Swiss cross
    W, H = 1024, 160
    sign = np.zeros((H, W, 3), dtype=np.float32)
    sign[..., 0] = 0.11
    sign[..., 1] = 0.125
    sign[..., 2] = 0.145
    # Subtle top & bottom metallic trim border
    sign[0:6, :] = (0.26, 0.28, 0.31)
    sign[-6:, :] = (0.26, 0.28, 0.31)

    yellow = (0.96, 0.78, 0.08)
    red = (0.82, 0.11, 0.14)
    white = (0.96, 0.96, 0.95)

    # Swiss Post horn emblem on left (x ~ 115, y ~ 80)
    sy, sx = np.mgrid[0:H, 0:W].astype(np.float32)
    r_loop = np.hypot((sx - 125.0) / 36.0, (sy - 84.0) / 28.0)
    horn_ring = (r_loop <= 1.0) & (r_loop >= 0.62)
    # Horn bell flaring right
    bell = (sx >= 145.0) & (sx <= 198.0) & (np.abs(sy - 72.0) <= 6.0 + 0.35 * (sx - 145.0))
    mouth = (sx >= 78.0) & (sx <= 105.0) & (np.abs(sy - 76.0) <= 5.0)
    sign[horn_ring | bell | mouth] = yellow

    # "CarPostal" bold yellow typography centered
    _draw_text(sign, "CarPostal", 232, 34, scale=13, color=yellow, gap=1)

    # Swiss cross inside red shield on right (x ~ 925..985)
    sign[32:128, 905:995] = red
    sign[44:116, 940:960] = white
    sign[70:90, 916:984] = white

    p_sb = tex_dir / "carpostal_sign.jpg"
    _save_jpg(sign, p_sb, quality=92)

    # 5. Overhead dark-blue LED bus-bay departure monitor (512 x 192)
    DW, DH = 512, 192
    dep = np.zeros((DH, DW, 3), dtype=np.float32)
    dep[..., 0] = 0.05
    dep[..., 1] = 0.11
    dep[..., 2] = 0.24
    dep[0:10, :] = (0.14, 0.16, 0.19)
    dep[-10:, :] = (0.14, 0.16, 0.19)
    dep[:, 0:10] = (0.14, 0.16, 0.19)
    dep[:, -10:] = (0.14, 0.16, 0.19)
    # Amber/white departure rows
    amber = (0.95, 0.78, 0.22)
    _draw_text(dep, "QUAI A  CARPOSTAL", 32, 24, scale=4, color=white, gap=1)
    dep[60:64, 24:488] = (0.28, 0.42, 0.68)
    _draw_text(dep, "351 NENDAZ   14:12", 32, 78, scale=4, color=amber, gap=1)
    _draw_text(dep, "371 ANZERE   14:18", 32, 126, scale=4, color=amber, gap=1)
    p_db = tex_dir / "dep_board.jpg"
    _save_jpg(dep, p_db, quality=88)

    return {
        "fascia": {"base": p_fb, "normal": p_fn},
        "timber": {"base": p_wb, "normal": p_wn},
        "roof": {"base": p_rb},
        "sign": {"base": p_sb},
        "dep": {"base": p_db},
    }


def _make_mat(
    name: str,
    col=(0.5, 0.5, 0.5, 1.0),
    metallic: float = 0.0,
    roughness: float = 0.80,
    tex: dict[str, Path] | None = None,
    emission: tuple[float, float, float] | None = None,
    emission_strength: float = 0.0,
):
    mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    bsdf.inputs["Base Color"].default_value = col
    bsdf.inputs["Metallic"].default_value = metallic
    bsdf.inputs["Roughness"].default_value = roughness
    if emission is not None and emission_strength > 0.0:
        bsdf.inputs["Emission Color"].default_value = (*emission, 1.0)
        bsdf.inputs["Emission Strength"].default_value = emission_strength
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
    if tex:
        if "base" in tex:
            tb = nt.nodes.new("ShaderNodeTexImage")
            tb.image = bpy.data.images.load(str(tex["base"]))
            tb.image.colorspace_settings.name = "sRGB"
            tb.image.pack()
            nt.links.new(tb.outputs["Color"], bsdf.inputs["Base Color"])
        if "normal" in tex:
            tn = nt.nodes.new("ShaderNodeTexImage")
            tn.image = bpy.data.images.load(str(tex["normal"]))
            tn.image.colorspace_settings.name = "Non-Color"
            tn.image.pack()
            nmap = nt.nodes.new("ShaderNodeNormalMap")
            nmap.inputs["Strength"].default_value = 0.70
            nt.links.new(tn.outputs["Color"], nmap.inputs["Color"])
            nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])
    mat.use_backface_culling = True
    return mat


class CanopyBuilder:
    def __init__(self, anchor: tuple[float, float, float], mats: dict):
        self.anchor = anchor
        self.mats = mats
        self.mat_order = list(mats.keys())
        self.mat_idx = {k: i for i, k in enumerate(self.mat_order)}
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")

    def _to_local(self, pt: tuple[float, float, float]) -> Vector:
        return g2b((pt[0] - self.anchor[0], pt[1] - self.anchor[1], pt[2] - self.anchor[2]))

    def add_quad(
        self,
        pts: list[tuple[float, float, float]],
        mat_key: str,
        uvs: list[tuple[float, float]] | None = None,
        expected_out_world: tuple[float, float, float] | None = None,
    ):
        verts = [self.bm.verts.new(self._to_local(p)) for p in pts]
        face = self.bm.faces.new(verts)
        face.material_index = self.mat_idx[mat_key]
        if expected_out_world is not None:
            face.normal_update()
            exp_b = g2b(expected_out_world).normalized()
            if face.normal.dot(exp_b) < 0.0:
                bmesh.ops.reverse_faces(self.bm, faces=[face])
                face.normal_update()
                if uvs is not None:
                    # Preserve UV pairing with reversed vertex order
                    uvs = list(reversed(uvs))
        if uvs is not None:
            for loop, uv in zip(face.loops, uvs):
                loop[self.uv_layer].uv = uv
        else:
            # Planar box UV in meters
            for loop in face.loops:
                co = loop.vert.co
                n = face.normal
                if abs(n.z) > 0.7:
                    loop[self.uv_layer].uv = (co.x * 0.25, co.y * 0.25)
                elif abs(n.x) > abs(n.y):
                    loop[self.uv_layer].uv = (co.y * 0.25, co.z * 0.25)
                else:
                    loop[self.uv_layer].uv = (co.x * 0.25, co.z * 0.25)
        return face

    def add_st_prism(
        self,
        s0: float, s1: float,
        t0: float, t1: float,
        y0: float, y1: float,
        side_mat: str,
        top_mat: str | None = None,
        bot_mat: str | None = None,
        skip_top: bool = False,
        skip_bot: bool = False,
    ):
        """Watertight affine-parallelogram prism in (s, t, y) coordinates."""
        top_m = top_mat or side_mat
        bot_m = bot_mat or side_mat
        p00 = st_to_xz(s0, t0)
        p10 = st_to_xz(s1, t0)
        p11 = st_to_xz(s1, t1)
        p01 = st_to_xz(s0, t1)
        cx, cz = st_to_xz(0.5 * (s0 + s1), 0.5 * (t0 + t1))

        # 4 side walls
        edges = [(p00, p10), (p10, p11), (p11, p01), (p01, p00)]
        for pa, pb in edges:
            mx, mz = 0.5 * (pa[0] + pb[0]), 0.5 * (pa[1] + pb[1])
            out = (mx - cx, 0.0, mz - cz)
            self.add_quad(
                [(pa[0], y0, pa[1]), (pb[0], y0, pb[1]), (pb[0], y1, pb[1]), (pa[0], y1, pa[1])],
                side_mat,
                expected_out_world=out,
            )
        if not skip_top:
            self.add_quad(
                [(p00[0], y1, p00[1]), (p01[0], y1, p01[1]), (p11[0], y1, p11[1]), (p10[0], y1, p10[1])],
                top_m,
                expected_out_world=(0.0, 1.0, 0.0),
            )
        if not skip_bot:
            self.add_quad(
                [(p00[0], y0, p00[1]), (p10[0], y0, p10[1]), (p11[0], y0, p11[1]), (p01[0], y0, p01[1])],
                bot_m,
                expected_out_world=(0.0, -1.0, 0.0),
            )

    def add_world_box(
        self,
        cx: float, cz: float,
        hx: float, hz: float,
        y0: float, y1: float,
        mat_key: str,
        yaw_rad: float = 0.0,
    ):
        ca, sa = math.cos(yaw_rad), math.sin(yaw_rad)
        corners = []
        for lx, lz in ((-hx, -hz), (hx, -hz), (hx, hz), (-hx, hz)):
            wx = cx + lx * ca - lz * sa
            wz = cz + lx * sa + lz * ca
            corners.append((wx, wz))
        for i in range(4):
            pa, pb = corners[i], corners[(i + 1) % 4]
            mx, mz = 0.5 * (pa[0] + pb[0]), 0.5 * (pa[1] + pb[1])
            self.add_quad(
                [(pa[0], y0, pa[1]), (pb[0], y0, pb[1]), (pb[0], y1, pb[1]), (pa[0], y1, pa[1])],
                mat_key,
                expected_out_world=(mx - cx, 0.0, mz - cz),
            )
        self.add_quad(
            [(corners[0][0], y1, corners[0][1]), (corners[3][0], y1, corners[3][1]),
             (corners[2][0], y1, corners[2][1]), (corners[1][0], y1, corners[1][1])],
            mat_key,
            expected_out_world=(0.0, 1.0, 0.0),
        )
        self.add_quad(
            [(corners[0][0], y0, corners[0][1]), (corners[1][0], y0, corners[1][1]),
             (corners[2][0], y0, corners[2][1]), (corners[3][0], y0, corners[3][1])],
            mat_key,
            expected_out_world=(0.0, -1.0, 0.0),
        )

    def add_sign_panel(
        self,
        p_left: tuple[float, float],
        p_right: tuple[float, float],
        y0: float,
        y1: float,
        out_dir_xz: tuple[float, float],
        mat_key: str,
        frame_mat: str,
        offset_m: float = 0.06,
        thickness_m: float = 0.08,
    ):
        """Add a proud non-mirrored sign box where p_left -> p_right reads left-to-right when viewed from out_dir_xz."""
        ox, oz = out_dir_xz
        ol = math.hypot(ox, oz)
        ox, oz = ox / ol, oz / ol
        # Front face vertices at offset_m + thickness_m
        fl = (p_left[0] + ox * (offset_m + thickness_m), p_left[1] + oz * (offset_m + thickness_m))
        fr = (p_right[0] + ox * (offset_m + thickness_m), p_right[1] + oz * (offset_m + thickness_m))
        bl = (p_left[0] + ox * offset_m, p_left[1] + oz * offset_m)
        br = (p_right[0] + ox * offset_m, p_right[1] + oz * offset_m)

        # Front graphic face: strictly non-mirrored U=0 on viewer-left, U=1 on viewer-right, V=0 bottom, V=1 top
        verts = [
            self.bm.verts.new(self._to_local((fl[0], y0, fl[1]))),
            self.bm.verts.new(self._to_local((fr[0], y0, fr[1]))),
            self.bm.verts.new(self._to_local((fr[0], y1, fr[1]))),
            self.bm.verts.new(self._to_local((fl[0], y1, fl[1]))),
        ]
        face = self.bm.faces.new(verts)
        face.material_index = self.mat_idx[mat_key]
        face.normal_update()
        exp_b = g2b((ox, 0.0, oz)).normalized()
        if face.normal.dot(exp_b) < 0.0:
            # Swap p_left/p_right? No — caller must pass viewer-left to viewer-right!
            raise RuntimeError(f"Sign normal inverted (dot={face.normal.dot(exp_b):.3f}); swap p_left/p_right!")
        for loop, uv in zip(face.loops, [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]):
            loop[self.uv_layer].uv = uv

        # Back & 4 rim faces
        self.add_quad([(br[0], y0, br[1]), (bl[0], y0, bl[1]), (bl[0], y1, bl[1]), (br[0], y1, br[1])], frame_mat, expected_out_world=(-ox, 0.0, -oz))
        self.add_quad([(bl[0], y1, bl[1]), (fl[0], y1, fl[1]), (fr[0], y1, fr[1]), (br[0], y1, br[1])], frame_mat, expected_out_world=(0.0, 1.0, 0.0))
        self.add_quad([(bl[0], y0, bl[1]), (br[0], y0, br[1]), (fr[0], y0, fr[1]), (fl[0], y0, fl[1])], frame_mat, expected_out_world=(0.0, -1.0, 0.0))
        dx, dz = p_right[0] - p_left[0], p_right[1] - p_left[1]
        self.add_quad([(bl[0], y0, bl[1]), (fl[0], y0, fl[1]), (fl[0], y1, fl[1]), (bl[0], y1, bl[1])], frame_mat, expected_out_world=(-dx, 0.0, -dz))
        self.add_quad([(fr[0], y0, fr[1]), (br[0], y0, br[1]), (br[0], y1, br[1]), (fr[0], y1, fr[1])], frame_mat, expected_out_world=(dx, 0.0, dz))

    def finalize(self, name: str):
        bmesh.ops.remove_doubles(self.bm, verts=self.bm.verts, dist=0.001)
        mesh = bpy.data.meshes.new(name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for k in self.mat_order:
            mesh.materials.append(self.mats[k])
        tri_count = sum(max(len(p.vertices) - 2, 1) for p in mesh.polygons)
        obj = bpy.data.objects.new(name, mesh)
        bpy.context.collection.objects.link(obj)
        return obj, tri_count


def audit_glb(glb_path: Path) -> dict:
    data = glb_path.read_bytes()
    jlen, _ = struct.unpack_from("<II", data, 12)
    gltf = json.loads(data[20:20 + jlen].decode("utf-8"))
    for mat in gltf.get("materials", []):
        if mat.get("doubleSided", False):
            raise RuntimeError(f"Material {mat.get('name')} has doubleSided=true!")
    return {"bytes": len(data), "materials": len(gltf.get("materials", []))}


def verify_dsm_residual(glb_path: Path, anchor: tuple[float, float, float], cache_dir: Path, max_median_m: float = 0.80) -> dict:
    idx_dir = cache_dir / "swisssurface3d" / "indexed_pts_v1"
    tile = idx_dir / "swisssurface3d_2022_2593-1119.npz"
    if not tile.exists():
        raise RuntimeError(f"Missing LiDAR tile: {tile}")

    X0, X1 = -362.5, -324.5
    Z0, Z1 = 431.0, 490.5
    RES = 0.5
    NX = int(round((X1 - X0) / RES))
    NZ = int(round((Z1 - Z0) / RES))

    arr = np.load(tile)["c6_xyz"]
    m = (arr[:, 0] >= X0) & (arr[:, 0] < X1) & (arr[:, 2] >= Z0) & (arr[:, 2] < Z1) & (arr[:, 1] >= 10.5) & (arr[:, 1] <= 16.0)
    c6 = arr[m]

    dsm_c6 = np.full((NZ, NX), np.nan, dtype=np.float32)
    ix = np.clip(((c6[:, 0] - X0) / RES).astype(np.int32), 0, NX - 1)
    iz = np.clip(((c6[:, 2] - Z0) / RES).astype(np.int32), 0, NZ - 1)
    cell = iz * NX + ix
    order = np.argsort(cell)
    cell_s = cell[order]
    y_s = c6[order, 1]
    uniq, idx, cnt = np.unique(cell_s, return_index=True, return_counts=True)
    for u, i0, c in zip(uniq, idx, cnt):
        if c >= 2:
            dsm_c6[u // NX, u % NX] = float(np.percentile(y_s[i0:i0 + c], 90))

    data = glb_path.read_bytes()
    jlen, _ = struct.unpack_from("<II", data, 12)
    gltf = json.loads(data[20:20 + jlen].decode("utf-8"))
    bin_data = data[20 + jlen + 8:]
    all_tris = []
    for mesh in gltf.get("meshes", []):
        for prim in mesh.get("primitives", []):
            pos_acc = gltf["accessors"][prim["attributes"]["POSITION"]]
            bv = gltf["bufferViews"][pos_acc["bufferView"]]
            off = bv.get("byteOffset", 0) + pos_acc.get("byteOffset", 0)
            verts = np.frombuffer(bin_data, dtype="<f4", count=pos_acc["count"] * 3, offset=off).reshape(-1, 3)
            if "indices" in prim:
                idx_acc = gltf["accessors"][prim["indices"]]
                ibv = gltf["bufferViews"][idx_acc["bufferView"]]
                ioff = ibv.get("byteOffset", 0) + idx_acc.get("byteOffset", 0)
                dt = {5121: "<u1", 5123: "<u2", 5125: "<u4"}[idx_acc["componentType"]]
                inds = np.frombuffer(bin_data, dtype=dt, count=idx_acc["count"], offset=ioff).reshape(-1, 3)
                all_tris.append(verts[inds])
            else:
                all_tris.append(verts.reshape(-1, 3, 3))
    tris_w = np.concatenate(all_tris, axis=0) + np.array(anchor, dtype=np.float32)

    top_y = np.full((NZ, NX), np.nan, dtype=np.float32)
    for tri in tris_w:
        xs, ys, zs = tri[:, 0], tri[:, 1], tri[:, 2]
        if ys.max() < 11.0:
            continue
        ix0 = max(0, int(math.floor((xs.min() - X0) / RES)))
        ix1 = min(NX - 1, int(math.ceil((xs.max() - X0) / RES)))
        iz0 = max(0, int(math.floor((zs.min() - Z0) / RES)))
        iz1 = min(NZ - 1, int(math.ceil((zs.max() - Z0) / RES)))
        if ix1 < ix0 or iz1 < iz0:
            continue
        x0t, z0t, y0t = xs[0], zs[0], ys[0]
        dx1, dz1, dy1 = xs[1] - x0t, zs[1] - z0t, ys[1] - y0t
        dx2, dz2, dy2 = xs[2] - x0t, zs[2] - z0t, ys[2] - y0t
        det = dx1 * dz2 - dz1 * dx2
        if abs(det) < 1e-6:
            continue
        inv_det = 1.0 / det
        gx = X0 + (np.arange(ix0, ix1 + 1) + 0.5) * RES
        gz = Z0 + (np.arange(iz0, iz1 + 1) + 0.5) * RES
        XX, ZZ = np.meshgrid(gx, gz)
        rx, rz = XX - x0t, ZZ - z0t
        u = (rx * dz2 - rz * dx2) * inv_det
        v = (dx1 * rz - dz1 * rx) * inv_det
        inside = (u >= -1e-4) & (v >= -1e-4) & (u + v <= 1.0 + 1e-4)
        if np.any(inside):
            yh = y0t + u[inside] * dy1 + v[inside] * dy2
            sub = top_y[iz0:iz1 + 1, ix0:ix1 + 1]
            cur = sub[inside]
            sub[inside] = np.where(np.isnan(cur), yh, np.maximum(cur, yh))

    valid = ~np.isnan(dsm_c6) & ~np.isnan(top_y)
    diff = np.abs(top_y[valid] - dsm_c6[valid])
    med = float(np.median(diff))
    p90 = float(np.percentile(diff, 90))
    mean = float(np.mean(diff))
    cov = float(np.sum(valid)) / max(1, int(np.sum(~np.isnan(dsm_c6))))
    print(
        f"[CarPostal Canopy DSM Check] cells={int(np.sum(valid))}/{int(np.sum(~np.isnan(dsm_c6)))} "
        f"({cov * 100:.1f}% cov) | median |z_mesh - z_dsm| = {med:.3f} m | p90 = {p90:.3f} m | mean = {mean:.3f} m"
    )
    if med > max_median_m:
        raise RuntimeError(f"DSM median residual {med:.3f}m exceeds {max_median_m:.2f}m target!")
    return {"cells": int(np.sum(valid)), "coverage": cov, "median_m": med, "p90_m": p90, "mean_m": mean}


def build_canopy(out_dir: Path, cache_dir: Path, skip_dsm: bool = False) -> None:
    out_dir.mkdir(parents=True, exist_ok=True)
    bpy.ops.wm.read_factory_settings(use_empty=True)

    with tempfile.TemporaryDirectory(prefix="sion_carpostal_") as td:
        tex = _gen_textures(Path(td))
        mats = {
            "fascia": _make_mat("cp_anthracite_fascia", metallic=0.42, roughness=0.44, tex=tex["fascia"]),
            "drip_trim": _make_mat("cp_drip_trim", col=(0.56, 0.58, 0.61, 1.0), metallic=0.72, roughness=0.30),
            "timber_soffit": _make_mat("cp_timber_soffit", metallic=0.0, roughness=0.62, tex=tex["timber"]),
            "timber_beam": _make_mat("cp_timber_beam", col=(0.50, 0.34, 0.18, 1.0), metallic=0.0, roughness=0.58, tex=tex["timber"]),
            "led_strip": _make_mat(
                "cp_led_strip",
                col=(0.98, 0.94, 0.82, 1.0),
                metallic=0.0,
                roughness=0.18,
                emission=(1.0, 0.93, 0.78),
                emission_strength=2.2,
            ),
            "led_housing": _make_mat("cp_led_housing", col=(0.14, 0.15, 0.17, 1.0), metallic=0.55, roughness=0.40),
            "dark_steel": _make_mat("cp_dark_steel", col=(0.12, 0.135, 0.155, 1.0), metallic=0.62, roughness=0.38),
            "col_plinth": _make_mat("cp_col_plinth", col=(0.30, 0.31, 0.32, 1.0), metallic=0.0, roughness=0.84),
            "kiosk_glass": _make_mat("cp_kiosk_glass", col=(0.10, 0.16, 0.20, 1.0), metallic=0.25, roughness=0.10),
            "roof_deck": _make_mat("cp_roof_deck", metallic=0.0, roughness=0.88, tex=tex["roof"]),
            "cp_sign": _make_mat(
                "cp_carpostal_sign",
                metallic=0.14,
                roughness=0.34,
                tex=tex["sign"],
            ),
            "dep_board": _make_mat("cp_dep_board", metallic=0.05, roughness=0.25, tex=tex["dep"]),
        }

        b = CanopyBuilder(CANOPY_ANCHOR, mats)

        # Elevations calibrated to dsm_05m (13.77 m) and RCGA enclosure (slab 12.03..12.17 m)
        y_soffit_beam_bot = 11.48   # Deep glulam beam bottoms
        y_soffit_deck = 11.94       # Recessed warm timber coffer ceiling (cleanly below 12.03m RCGA slab!)
        y_fascia_bot = 11.46        # Outer fascia bottom edge
        y_fascia_bevel = 13.18      # Start of signature sloped upper fascia bevel
        y_roof_top = 13.80          # Top roof deck matching dsm_05m 13.77 m!

        # 1. MAIN CANOPY ROOF & CLEAN DARK ARCHITECTURAL FASCIA
        # Lower vertical fascia volume (y_soffit_deck -> y_fascia_bevel)
        b.add_st_prism(-0.50, 0.50, -0.50, 0.50, y_soffit_deck, y_fascia_bevel, "fascia", "roof_deck", "timber_soffit")

        # Perimeter fascia skirt dropping from y_soffit_deck down to y_fascia_bot (frames the coffered soffit cleanly!)
        skirt_s = 0.022  # ~0.48 m thick perimeter fascia box
        skirt_t = 0.010  # ~0.55 m thick along N/S edges
        b.add_st_prism(-0.50, 0.50, -0.50, -0.50 + skirt_t, y_fascia_bot, y_soffit_deck, "fascia", "fascia", "dark_steel")
        b.add_st_prism(-0.50, 0.50, 0.50 - skirt_t, 0.50, y_fascia_bot, y_soffit_deck, "fascia", "fascia", "dark_steel")
        b.add_st_prism(-0.50, -0.50 + skirt_s, -0.50 + skirt_t, 0.50 - skirt_t, y_fascia_bot, y_soffit_deck, "fascia", "fascia", "dark_steel")
        b.add_st_prism(0.50 - skirt_s, 0.50, -0.50 + skirt_t, 0.50 - skirt_t, y_fascia_bot, y_soffit_deck, "fascia", "fascia", "dark_steel")

        # Brushed-aluminum lower drip flashing strip around outer perimeter
        b.add_st_prism(-0.503, 0.503, -0.502, -0.496, y_fascia_bot - 0.02, y_fascia_bot + 0.09, "drip_trim")
        b.add_st_prism(-0.503, 0.503, 0.496, 0.502, y_fascia_bot - 0.02, y_fascia_bot + 0.09, "drip_trim")
        b.add_st_prism(-0.503, -0.496, -0.502, 0.502, y_fascia_bot - 0.02, y_fascia_bot + 0.09, "drip_trim")
        b.add_st_prism(0.496, 0.503, -0.502, 0.502, y_fascia_bot - 0.02, y_fascia_bot + 0.09, "drip_trim")

        # Signature sloped upper fascia bevel (y_fascia_bevel -> y_roof_top, tapering inward ~0.45 m)
        inset_s = 0.020
        inset_t = 0.0085
        bot_ring = [st_to_xz(-0.50, -0.50), st_to_xz(0.50, -0.50), st_to_xz(0.50, 0.50), st_to_xz(-0.50, 0.50)]
        top_ring = [
            st_to_xz(-0.50 + inset_s, -0.50 + inset_t),
            st_to_xz(0.50 - inset_s, -0.50 + inset_t),
            st_to_xz(0.50 - inset_s, 0.50 - inset_t),
            st_to_xz(-0.50 + inset_s, 0.50 - inset_t),
        ]
        for i in range(4):
            j = (i + 1) % 4
            pa, pb = bot_ring[i], bot_ring[j]
            ta, tb = top_ring[i], top_ring[j]
            mx, mz = 0.5 * (pa[0] + pb[0]), 0.5 * (pa[1] + pb[1])
            b.add_quad(
                [(pa[0], y_fascia_bevel, pa[1]), (pb[0], y_fascia_bevel, pb[1]),
                 (tb[0], y_roof_top, tb[1]), (ta[0], y_roof_top, ta[1])],
                "fascia",
                expected_out_world=(mx - CENTER_XZ[0], 0.45, mz - CENTER_XZ[1]),
            )
        # Top roof membrane cap (+Y up)
        b.add_quad(
            [(top_ring[0][0], y_roof_top, top_ring[0][1]), (top_ring[3][0], y_roof_top, top_ring[3][1]),
             (top_ring[2][0], y_roof_top, top_ring[2][1]), (top_ring[1][0], y_roof_top, top_ring[1][1])],
            "roof_deck",
            expected_out_world=(0.0, 1.0, 0.0),
        )
        # Subtle mid-fascia aluminum reveal line at bevel crease
        b.add_st_prism(-0.502, 0.502, -0.501, -0.497, y_fascia_bevel - 0.04, y_fascia_bevel + 0.03, "drip_trim")
        b.add_st_prism(-0.502, 0.502, 0.497, 0.501, y_fascia_bevel - 0.04, y_fascia_bevel + 0.03, "drip_trim")
        b.add_st_prism(-0.502, -0.497, -0.501, 0.501, y_fascia_bevel - 0.04, y_fascia_bevel + 0.03, "drip_trim")
        b.add_st_prism(0.497, 0.502, -0.501, 0.501, y_fascia_bevel - 0.04, y_fascia_bevel + 0.03, "drip_trim")

        # 2. STRUCTURAL GLULAM TIMBER COFFERED SOFFIT BEAM GRID (y = 11.48..11.94 m)
        # 7 longitudinal primary glulam girders running along the 54.9 m terminal length
        n_long = 7
        long_half_s = 0.0072  # ~0.31 m beam width
        long_s_vals = [(-0.46 + i * (0.92 / (n_long - 1))) for i in range(n_long)]
        for sc in long_s_vals:
            b.add_st_prism(
                sc - long_half_s, sc + long_half_s,
                -0.492, 0.492,
                y_soffit_beam_bot, y_soffit_deck + 0.01,
                "timber_beam", skip_top=True,
            )

        # 15 transverse glulam cross-beams spanning the 22.0 m width (forming warm architectural coffers!)
        n_trans = 15
        trans_half_t = 0.0028  # ~0.30 m beam width
        trans_t_vals = [(-0.465 + i * (0.93 / (n_trans - 1))) for i in range(n_trans)]
        for tc in trans_t_vals:
            b.add_st_prism(
                -0.482, 0.482,
                tc - trans_half_t, tc + trans_half_t,
                y_soffit_beam_bot + 0.04, y_soffit_deck + 0.01,
                "timber_beam", skip_top=True,
            )

        # 3. RECESSED WARM-WHITE LINEAR LED LIGHT STRIPS INSIDE THE COFFERED BAYS
        # Centered inside 3 continuous bay lanes between longitudinal girders (s_mid of bays 1, 3, 5)
        led_lanes_s = [
            0.5 * (long_s_vals[0] + long_s_vals[1]),
            0.5 * (long_s_vals[2] + long_s_vals[3]),
            0.5 * (long_s_vals[3] + long_s_vals[4]),
            0.5 * (long_s_vals[5] + long_s_vals[6]),
        ]
        for ls in led_lanes_s:
            for ti in range(n_trans - 1):
                ta = trans_t_vals[ti] + trans_half_t + 0.008
                tb = trans_t_vals[ti + 1] - trans_half_t - 0.008
                # Slim dark-aluminum recessed channel housing
                b.add_st_prism(
                    ls - 0.0065, ls + 0.0065,
                    ta, tb,
                    y_soffit_deck - 0.07, y_soffit_deck + 0.01,
                    "led_housing", skip_top=True,
                )
                # Warm-white illuminated LED diffuser bar
                b.add_st_prism(
                    ls - 0.0042, ls + 0.0042,
                    ta + 0.003, tb - 0.003,
                    y_soffit_deck - 0.09, y_soffit_deck - 0.06,
                    "led_strip", skip_top=True,
                )

        # 4. ICONIC ILLUMINATED "CarPostal" FASCIA SIGNAGE (NON-MIRRORED UVs!)
        # A) North fascia (t = -0.50, facing NNW toward mly_gare_ese & Av. de France)
        #    When looking South at North fascia, viewer-LEFT is East (higher s), viewer-RIGHT is West (lower s)
        n_edge = (U_SPAN[0], U_SPAN[1])
        n_out = (n_edge[1], -n_edge[0])
        if n_out[1] > 0:
            n_out = (-n_out[0], -n_out[1])  # points North (-Z)
        b.add_sign_panel(
            st_to_xz(0.24, -0.50), st_to_xz(-0.24, -0.50),
            y_fascia_bot + 0.36, y_fascia_bevel - 0.24,
            n_out, "cp_sign", "dark_steel",
        )
        # B) East fascia (s = +0.50, facing ENE toward mly_gare_wsw & Place de la Gare!)
        #    Positioned cleanly near North corner (t=-0.30..-0.47) so full "CarPostal +" reads unoccluded in mly_gare_wsw!
        e_edge = (V_SPAN[0], V_SPAN[1])
        e_out = (e_edge[1], -e_edge[0])
        if e_out[0] < 0:
            e_out = (-e_out[0], -e_out[1])  # points East (+X)
        b.add_sign_panel(
            st_to_xz(0.50, -0.29), st_to_xz(0.50, -0.47),
            y_fascia_bot + 0.36, y_fascia_bevel - 0.24,
            e_out, "cp_sign", "dark_steel",
        )
        # C) West fascia (s = -0.50, facing WSW toward Av. de France!)
        w_out = (-e_out[0], -e_out[1])
        b.add_sign_panel(
            st_to_xz(-0.50, -0.47), st_to_xz(-0.50, -0.29),
            y_fascia_bot + 0.36, y_fascia_bevel - 0.24,
            w_out, "cp_sign", "dark_steel",
        )

        # 5. STRUCTURAL DARK-STEEL COLUMNS (ENCLOSING ALL 4 RCGA CORNER POSTS + INTERIOR BAY COLUMNS)
        canopy_yaw = math.atan2(U_SPAN[1], U_SPAN[0])
        y_col_buried = 4.50
        y_col_plinth_top = 7.85
        for cx, cz in RCGA_CORNER_COLS:
            # Concrete bumper plinth + chamfered dark-steel structural H-column + capital plate
            b.add_world_box(cx, cz, 0.48, 0.48, y_col_buried, y_col_plinth_top, "col_plinth", canopy_yaw)
            b.add_world_box(cx, cz, 0.44, 0.44, y_col_plinth_top, y_soffit_deck + 0.05, "dark_steel", canopy_yaw)
            b.add_world_box(cx, cz, 0.56, 0.56, y_soffit_beam_bot - 0.06, y_soffit_deck + 0.02, "dark_steel", canopy_yaw)

        # Interior bus-platform island columns (2 rows x 3 pairs along central bays)
        for s_col in (-0.28, 0.28):
            for t_col in (-0.24, 0.0, 0.24):
                cx, cz = st_to_xz(s_col, t_col)
                b.add_world_box(cx, cz, 0.30, 0.30, y_col_buried, y_col_plinth_top, "col_plinth", canopy_yaw)
                b.add_world_box(cx, cz, 0.22, 0.22, y_col_plinth_top, y_soffit_deck + 0.04, "dark_steel", canopy_yaw)
                b.add_world_box(cx, cz, 0.34, 0.34, y_soffit_beam_bot - 0.05, y_soffit_deck + 0.02, "dark_steel", canopy_yaw)

        # Enclose central RCGA service pillar at (-343.32, 460.66) as a clean glazed transit-info core
        b.add_world_box(-343.32, 460.66, 1.38, 1.38, y_col_buried, 8.20, "col_plinth", canopy_yaw)
        b.add_world_box(-343.32, 460.66, 1.32, 1.32, 8.20, 11.40, "kiosk_glass", canopy_yaw)
        b.add_world_box(-343.32, 460.66, 1.42, 1.42, 11.40, y_soffit_deck + 0.05, "dark_steel", canopy_yaw)

        # 6. SUSPENDED OVERHEAD DARK-BLUE LED DEPARTURE DISPLAY MONITORS UNDER NORTH BAYS
        for ds in (-0.22, 0.16):
            for dt in (-0.38, -0.18):
                # Hanger rods from soffit down to display box
                for rs in (ds - 0.045, ds + 0.045):
                    rx, rz = st_to_xz(rs, dt)
                    b.add_world_box(rx, rz, 0.025, 0.025, 10.75, y_soffit_deck, "dark_steel", canopy_yaw)
                # Double-sided departure screen (North face + South face)
                b.add_sign_panel(
                    st_to_xz(ds + 0.065, dt), st_to_xz(ds - 0.065, dt),
                    10.10, 10.78, n_out, "dep_board", "dark_steel", offset_m=0.0, thickness_m=0.10,
                )
                b.add_sign_panel(
                    st_to_xz(ds - 0.065, dt), st_to_xz(ds + 0.065, dt),
                    10.10, 10.78, (-n_out[0], -n_out[1]), "dep_board", "dark_steel", offset_m=0.0, thickness_m=0.10,
                )

        obj, tris = b.finalize("SionCarPostalCanopy")
        bpy.ops.object.select_all(action="DESELECT")
        obj.select_set(True)
        bpy.context.view_layer.objects.active = obj
        glb_path = out_dir / "carpostal_canopy.glb"
        bpy.ops.export_scene.gltf(
            filepath=str(glb_path),
            export_format="GLB",
            use_selection=True,
            export_yup=True,
            export_apply=True,
            export_normals=True,
            export_texcoords=True,
            export_materials="EXPORT",
            export_image_format="JPEG",
            export_jpeg_quality=84,
            export_draco_mesh_compression_enable=False,
        )
        stat = audit_glb(glb_path)
        print(f"[CarPostal Canopy] Exported {glb_path.name}: {stat['bytes']:,} bytes, {tris:,} tris")

        dsm_stats = {}
        if not skip_dsm:
            dsm_stats = verify_dsm_residual(glb_path, CANOPY_ANCHOR, cache_dir, max_median_m=0.80)

        placements = {
            "version": 1,
            "landmark": "sion_carpostal_canopy",
            "kit": "landmarks/carpostal_canopy",
            "coordinate_space": "sion_gltf_yup_meters",
            "reference": "swisstopo swissSURFACE3D 0.5m LiDAR DSM (bid=2110) + Mapillary gare_00_121317947453131.jpg & avfrance_w_00_1159654901629257.jpg",
            "replaces_cga_bids": REPLACES_CGA_BIDS,
            "replaces_notes": "Suppress RCGA bid=2110 (flat charcoal cantilevered canopy slab) to replace with the architectural CarPostal terminal canopy (beveled anthracite fascia, coffered glulam timber soffit beams, recessed LED strips, CarPostal signage, steel H-columns & departure displays).",
            "dsm_05m_audit": dsm_stats,
            "total_bytes": stat["bytes"],
            "total_tris": tris,
            "placements": [
                {
                    "kit": "landmarks/carpostal_canopy",
                    "asset": "carpostal_canopy",
                    "glb": "carpostal_canopy.glb",
                    "x": CANOPY_ANCHOR[0],
                    "y": CANOPY_ANCHOR[1],
                    "z": CANOPY_ANCHOR[2],
                    "yOffset": 0.0,
                    "yaw_deg": 0.0,
                    "yawDeg": 0.0,
                    "scale": 1.0,
                    "alignToSlope": False,
                    "cullDistM": 2200.0,
                    "shadow": True,
                    "note": "Sion CarPostal bus terminal canopy (replaces bid=2110; encloses pre-baked RCGA slab cleanly)",
                }
            ],
        }
        (out_dir / "placements.json").write_text(json.dumps(placements, indent=2), encoding="utf-8")
        print(f"[CarPostal Canopy] Wrote {out_dir / 'placements.json'}")


def main():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    ap = argparse.ArgumentParser(description="Build Sion CarPostal Bus Terminal Canopy (replaces bid=2110).")
    ap.add_argument("--out-dir", type=Path, default=REPO_ROOT / "assets" / "kits" / "sion" / "landmarks" / "carpostal_canopy")
    ap.add_argument("--cache-dir", type=Path, default=Path(os.environ.get("TEMP", "/tmp")) / "sion-cache")
    ap.add_argument("--skip-dsm-check", action="store_true")
    args = ap.parse_args(argv)
    build_canopy(args.out_dir, args.cache_dir, skip_dsm=args.skip_dsm_check)


if __name__ == "__main__":
    main()
