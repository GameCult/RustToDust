"""Deterministic Blender 5.3.1 hero landmark builder for Sion Old Town Wave 4-A.

Replaces two swisstopo CGA monoliths:
  - bid=615 : Hotel de Ville de Sion (1657-1665 Tuscan-Renaissance Town Hall,
              Rue du Grand-Pont, octagonal belfry & famous astronomical clock)
  - bid=17  : Tour des Sorciers (medieval fortified Valais schist watchtower keep
              on the west ridge of Valere, abutting the west rampart curtain walls)

Outputs:
  - assets/kits/sion/landmarks/hotel_de_ville/hotel_de_ville_sion.glb
  - assets/kits/sion/landmarks/hotel_de_ville/tour_des_sorciers.glb
  - assets/kits/sion/landmarks/hotel_de_ville/placements.json

Combined GLB budget: <= 2.50 MiB (standard glTF 2.0, embedded JPEG PBR maps,
no Draco/meshopt/KTX2, doubleSided=false, export_yup=True).

Usage:
  blender.exe --background --factory-startup \
      --python tools/maps/sion/build_hotel_de_ville_and_sorciers.py -- \
      --repo-root F:/aeth-wt/artist-w4-hotel-de-ville-oldtown \
      --out-dir assets/kits/sion/landmarks/hotel_de_ville \
      --render-dir <scratch_dir>
"""
from __future__ import annotations

import argparse
import json
import math
import struct
import sys
import zlib
from pathlib import Path
from typing import Sequence

import bmesh
import bpy
import numpy as np
from mathutils import Vector


# ---------------------------------------------------------------------------
# Coordinate Convention (glTF/Godot RHS Y-up <-> Blender RHS Z-up)
# ---------------------------------------------------------------------------
# glTF Y-up: +X east, +Y up, +Z south.
# g2b(x, y, z) = (x, -z, y); Blender glTF export_yup=True maps it right back.

def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def v_add(a, b):
    return (a[0] + b[0], a[1] + b[1], a[2] + b[2])


def v_sub(a, b):
    return (a[0] - b[0], a[1] - b[1], a[2] - b[2])


def v_scale(a, s: float):
    return (a[0] * s, a[1] * s, a[2] * s)


def v_cross(a, b):
    return (
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    )


def v_dot(a, b) -> float:
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]


def v_norm(a):
    l = math.sqrt(v_dot(a, a))
    return (a[0] / l, a[1] / l, a[2] / l) if l > 1e-12 else (0.0, 1.0, 0.0)


# ---------------------------------------------------------------------------
# Exact Landmark Placement Origins (sion_gltf_yup_meters)
# ---------------------------------------------------------------------------

HDV_ORIGIN = (-161.41, 37.20, -319.92)       # bid=615 Hotel de Ville de Sion
SORC_ORIGIN = (-31.23, 81.50, -348.46)       # bid=17  Tour des Sorciers


def world_to_local_fn(origin: tuple[float, float, float]):
    ox, oy, oz = origin
    return lambda p: (p[0] - ox, p[1] - oy, p[2] - oz)


# ---------------------------------------------------------------------------
# Real swisstopo DTM loader (for Blender verification renders)
# ---------------------------------------------------------------------------

class SionHeightmap:
    def __init__(self, map_dir: Path, x_range=(-210.0, 20.0), z_range=(-395.0, -275.0)):
        meta = json.loads((map_dir / "metadata.json").read_text(encoding="utf-8"))
        self.half = float(meta["sizeMeters"]) * 0.5
        self.gres = int(meta["gridRes"])
        self.step = float(meta["sizeMeters"]) / (self.gres - 1)
        hm_bytes = (map_dir / meta["heightmapFile"]).read_bytes()
        magic, ver, gres, min_y, scale, _raw_len = struct.unpack_from("<4sIIffI", hm_bytes, 0)
        assert magic == b"RDHM" and ver == 2 and gres == self.gres
        raw = np.frombuffer(zlib.decompress(hm_bytes[24:]), dtype=np.uint16).reshape(gres, gres)
        d = ((raw >> 1).astype(np.int32) ^ -(raw & 1).astype(np.int32))
        col0 = np.cumsum(d[:, 0], dtype=np.int64) & 0xFFFF
        d_rest = d.copy()
        d_rest[:, 0] = col0
        h_u16 = (np.cumsum(d_rest, axis=1, dtype=np.int64) & 0xFFFF).astype(np.uint16)
        full = min_y + h_u16.astype(np.float32) * scale

        ix0 = max(0, int((x_range[0] + self.half) / self.step))
        ix1 = min(self.gres, int((x_range[1] + self.half) / self.step) + 2)
        iz0 = max(0, int((z_range[0] + self.half) / self.step))
        iz1 = min(self.gres, int((z_range[1] + self.half) / self.step) + 2)
        self.crop = full[iz0:iz1, ix0:ix1].copy()
        self.x0 = ix0 * self.step - self.half
        self.z0 = iz0 * self.step - self.half

    def sample(self, wx: float, wz: float) -> float:
        fx = float(np.clip((wx - self.x0) / self.step, 0.0, self.crop.shape[1] - 1.0001))
        fz = float(np.clip((wz - self.z0) / self.step, 0.0, self.crop.shape[0] - 1.0001))
        x0, z0 = int(fx), int(fz)
        tx, tz = fx - x0, fz - z0
        v00 = self.crop[z0, x0]
        v10 = self.crop[z0, x0 + 1]
        v01 = self.crop[z0 + 1, x0]
        v11 = self.crop[z0 + 1, x0 + 1]
        return float((v00 * (1 - tx) + v10 * tx) * (1 - tz) + (v01 * (1 - tx) + v11 * tx) * tz)


# ---------------------------------------------------------------------------
# Pure NumPy Procedural PBR & Hero Graphic Synthesis
# ---------------------------------------------------------------------------

def _tile_fbm(res: int, octaves: int, base_freq: int, seed: int) -> np.ndarray:
    rng = np.random.default_rng(seed)
    acc = np.zeros((res, res), dtype=np.float32)
    amp = 0.5
    norm = 0.0
    for oc in range(octaves):
        freq = max(1, base_freq * (2 ** oc))
        grid = rng.random((freq, freq), dtype=np.float32)
        ys = np.linspace(0.0, freq, res, endpoint=False)
        xs = np.linspace(0.0, freq, res, endpoint=False)
        yi = np.floor(ys).astype(np.int32)
        xi = np.floor(xs).astype(np.int32)
        yf = (ys - yi).astype(np.float32)
        xf = (xs - xi).astype(np.float32)
        yf = yf * yf * (3.0 - 2.0 * yf)
        xf = xf * xf * (3.0 - 2.0 * xf)
        y1 = (yi + 1) % freq
        x1 = (xi + 1) % freq
        v00 = grid[yi[:, None], xi[None, :]]
        v10 = grid[yi[:, None], x1[None, :]]
        v01 = grid[y1[:, None], xi[None, :]]
        v11 = grid[y1[:, None], x1[None, :]]
        layer = (v00 * (1.0 - xf[None, :]) + v10 * xf[None, :]) * (1.0 - yf[:, None]) + \
                (v01 * (1.0 - xf[None, :]) + v11 * xf[None, :]) * yf[:, None]
        acc += layer * amp
        norm += amp
        amp *= 0.5
    return acc / max(norm, 1e-6)


def _height_to_normal(height: np.ndarray, strength: float = 2.0) -> np.ndarray:
    dx = (np.roll(height, -1, axis=1) - np.roll(height, 1, axis=1)) * 0.5 * strength
    dy = (np.roll(height, -1, axis=0) - np.roll(height, 1, axis=0)) * 0.5 * strength
    nx = -dx
    ny = dy
    nz = np.ones_like(height)
    inv = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
    rgb = np.stack([nx * inv * 0.5 + 0.5, ny * inv * 0.5 + 0.5, nz * inv * 0.5 + 0.5], axis=-1)
    return np.clip(rgb, 0.0, 1.0).astype(np.float32)


def _draw_segment(canvas: np.ndarray, mask_out: np.ndarray | None,
                  x0: float, y0: float, x1: float, y1: float,
                  radius: float, color: tuple[float, float, float]):
    res = canvas.shape[0]
    pad = int(math.ceil(radius + 1.5))
    ix0 = max(0, int(math.floor(min(x0, x1))) - pad)
    ix1 = min(res - 1, int(math.ceil(max(x0, x1))) + pad)
    iy0 = max(0, int(math.floor(min(y0, y1))) - pad)
    iy1 = min(res - 1, int(math.ceil(max(y0, y1))) + pad)
    if ix1 < ix0 or iy1 < iy0:
        return
    yy, xx = np.mgrid[iy0:iy1 + 1, ix0:ix1 + 1].astype(np.float32)
    dx, dy = x1 - x0, y1 - y0
    l2 = dx * dx + dy * dy
    if l2 < 1e-6:
        dist = np.hypot(xx - x0, yy - y0)
    else:
        t = np.clip(((xx - x0) * dx + (yy - y0) * dy) / l2, 0.0, 1.0)
        dist = np.hypot(xx - (x0 + t * dx), yy - (y0 + t * dy))
    a = np.clip(radius + 0.5 - dist, 0.0, 1.0)
    col = np.array(color, dtype=np.float32)
    sub = canvas[iy0:iy1 + 1, ix0:ix1 + 1]
    sub += (col[None, None, :] - sub) * a[..., None]
    if mask_out is not None:
        mask_out[iy0:iy1 + 1, ix0:ix1 + 1] = np.maximum(mask_out[iy0:iy1 + 1, ix0:ix1 + 1], a)


def _draw_circle_fill(canvas: np.ndarray, cx: float, cy: float, r: float, color: tuple[float, float, float], alpha: float = 1.0):
    res = canvas.shape[0]
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)
    d = np.hypot(xx - cx, yy - cy)
    a = np.clip(r + 0.6 - d, 0.0, 1.0) * alpha
    col = np.array(color, dtype=np.float32)
    canvas += (col[None, None, :] - canvas) * a[..., None]


def _draw_star(canvas: np.ndarray, cx: float, cy: float, r_out: float, r_in: float,
               color: tuple[float, float, float], points: int = 5, rot: float = -math.pi / 2):
    res = canvas.shape[0]
    pad = int(math.ceil(r_out + 2.0))
    ix0, ix1 = max(0, int(cx - pad)), min(res - 1, int(cx + pad))
    iy0, iy1 = max(0, int(cy - pad)), min(res - 1, int(cy + pad))
    if ix1 < ix0 or iy1 < iy0:
        return
    yy, xx = np.mgrid[iy0:iy1 + 1, ix0:ix1 + 1].astype(np.float32)
    dx, dy = xx - cx, yy - cy
    ang = (np.arctan2(dy, dx) - rot) % (2.0 * math.pi / points)
    half_sec = math.pi / points
    t = np.abs(ang - half_sec) / half_sec
    r_lim = r_in + (r_out - r_in) * t
    d = np.hypot(dx, dy)
    a = np.clip(r_lim + 0.6 - d, 0.0, 1.0)
    col = np.array(color, dtype=np.float32)
    sub = canvas[iy0:iy1 + 1, ix0:ix1 + 1]
    sub += (col[None, None, :] - sub) * a[..., None]


def _draw_roman_glyph(canvas: np.ndarray, ch: str, cx: float, cy: float, h: float,
                      ang_rad: float, thickness: float, color: tuple[float, float, float]):
    """Draw upright or radially-aligned Roman numeral character strokes."""
    w = h * 0.48
    if ch == "I":
        segs = [(0, -0.5, 0, 0.5), (-0.25, -0.5, 0.25, -0.5), (-0.25, 0.5, 0.25, 0.5)]
    elif ch == "V":
        segs = [(-0.42, -0.5, 0, 0.5), (0.42, -0.5, 0, 0.5)]
    elif ch == "X":
        segs = [(-0.42, -0.5, 0.42, 0.5), (0.42, -0.5, -0.42, 0.5)]
    else:
        return
    ca, sa = math.cos(ang_rad), math.sin(ang_rad)
    for x0, y0, x1, y1 in segs:
        px0, py0 = x0 * w, y0 * h
        px1, py1 = x1 * w, y1 * h
        rx0, ry0 = cx + px0 * ca - py0 * sa, cy + px0 * sa + py0 * ca
        rx1, ry1 = cx + px1 * ca - py1 * sa, cy + px1 * sa + py1 * ca
        _draw_segment(canvas, None, rx0, ry0, rx1, ry1, thickness, color)


def _draw_roman_string(canvas: np.ndarray, text: str, cx: float, cy: float, h: float,
                       ang_rad: float, thickness: float, color: tuple[float, float, float]):
    spacing = h * 0.56
    ca, sa = math.cos(ang_rad), math.sin(ang_rad)
    n = len(text)
    for i, ch in enumerate(text):
        off = (i - (n - 1) * 0.5) * spacing
        gx = cx + off * ca
        gy = cy + off * sa
        _draw_roman_glyph(canvas, ch, gx, gy, h, ang_rad, thickness, color)


def _make_limewash_maps(res: int, seed: int, tint=(0.76, 0.69, 0.56)):
    n0 = _tile_fbm(res, 4, 3, seed)
    n1 = _tile_fbm(res, 4, 10, seed + 7)
    n2 = _tile_fbm(res, 3, 24, seed + 19)
    h = 0.45 * n0 + 0.35 * n1 + 0.20 * n2
    base = np.array(tint, dtype=np.float32)
    mottle = 0.89 + 0.18 * (0.65 * n0 + 0.35 * n1)
    # Faint warm-ochre plaster streakiness
    rgb = base[None, None, :] * mottle[..., None]
    warm = (n1 - 0.5) * 0.045
    rgb[..., 0] += warm
    rgb[..., 1] += warm * 0.65
    rgb[..., 2] -= warm * 0.5
    rough = np.clip(0.82 + 0.14 * (n2 - 0.5), 0.72, 0.96).astype(np.float32)
    return np.clip(rgb, 0.0, 1.0).astype(np.float32), rough, _height_to_normal(h, 1.4)


def _make_dressed_stone_maps(res: int, seed: int, tint=(0.64, 0.60, 0.53)):
    rows, cols = 6, 3
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32) / res
    r_idx = np.floor(yy * rows).astype(np.int32)
    ry = yy * rows - r_idx
    stag = (r_idx % 2) * 0.5
    cx = (xx * cols + stag) % cols
    c_idx = np.floor(cx).astype(np.int32)
    rx = cx - c_idx
    mortar = ((ry < 0.048) | (ry > 0.952) | (rx < 0.028) | (rx > 0.972)).astype(np.float32)
    rng = np.random.default_rng(seed)
    bv = rng.uniform(-0.075, 0.075, size=(rows, cols)).astype(np.float32)
    btemp = rng.uniform(-0.016, 0.016, size=(rows, cols)).astype(np.float32)
    grain = _tile_fbm(res, 4, 8, seed + 5)
    fine = _tile_fbm(res, 3, 24, seed + 13)
    block_var = bv[r_idx % rows, c_idx % cols]
    bt_v = btemp[r_idx % rows, c_idx % cols]
    base = np.array(tint, dtype=np.float32)[None, None, :].repeat(res, axis=0).repeat(res, axis=1)
    # Coherent warm/cool stone variation (no pastel RGB rainbow drift)
    base[..., 0] += bt_v * 1.1
    base[..., 1] += bt_v * 0.4
    base[..., 2] -= bt_v * 0.9
    base *= (0.91 + 0.17 * grain + block_var)[..., None]
    mcol = np.array([0.48, 0.45, 0.40], dtype=np.float32)
    rgb = base * (1.0 - mortar[..., None]) + mcol[None, None, :] * mortar[..., None]
    height = (1.0 - mortar * 0.72) * (0.72 + 0.22 * grain + 0.06 * fine)
    rough = np.clip(0.76 + 0.15 * fine + 0.10 * mortar, 0.65, 0.97).astype(np.float32)
    return np.clip(rgb, 0.0, 1.0).astype(np.float32), rough, _height_to_normal(height, 2.2)


def _make_schist_rubble_maps(res: int, seed: int, tint=(0.40, 0.37, 0.34)):
    """Rough-hewn Valais schist/gneiss rubble masonry for Tour des Sorciers."""
    rng = np.random.default_rng(seed)
    n_rows = 12
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32) / res
    warp = (_tile_fbm(res, 3, 4, seed + 3) - 0.5) * 0.030
    yw = (yy + warp) % 1.0
    r_idx = np.floor(yw * n_rows).astype(np.int32) % n_rows
    ry = yw * n_rows - np.floor(yw * n_rows)

    cols_per_row = rng.integers(5, 8, size=n_rows)
    row_shift = rng.random(n_rows).astype(np.float32)
    c_val = cols_per_row[r_idx].astype(np.float32)
    xw = (xx + row_shift[r_idx] + (_tile_fbm(res, 3, 7, seed + 11) - 0.5) * 0.022) % 1.0
    cx = xw * c_val
    c_idx = np.floor(cx).astype(np.int32)
    rx = cx - c_idx

    mortar = ((ry < 0.095) | (ry > 0.905) | (rx < 0.048) | (rx > 0.952)).astype(np.float32)
    h_table = rng.uniform(-0.12, 0.12, size=(n_rows, 8)).astype(np.float32)
    t_table = rng.uniform(-0.018, 0.018, size=(n_rows, 8)).astype(np.float32)
    bv = h_table[r_idx, c_idx % 8]
    bt_w = t_table[r_idx, c_idx % 8]

    grain = _tile_fbm(res, 4, 12, seed + 23)
    lichen = _tile_fbm(res, 3, 5, seed + 37)
    base = np.array(tint, dtype=np.float32)[None, None, :].repeat(res, axis=0).repeat(res, axis=1)
    # Coherent Valais schist/gneiss warm-grey to cool-slate variation (never pastel/rainbow!)
    base[..., 0] += bt_w * 1.15
    base[..., 1] += bt_w * 0.55
    base[..., 2] -= bt_w * 0.85
    base *= (0.80 + 0.36 * grain + bv)[..., None]
    # Sparse pale alpine lichen mottling
    lm = np.clip((lichen - 0.64) * 2.2, 0.0, 0.25) * (1.0 - mortar)
    base = base * (1.0 - lm[..., None]) + np.array([0.46, 0.48, 0.38], dtype=np.float32)[None, None, :] * lm[..., None]
    mcol = np.array([0.50, 0.47, 0.42], dtype=np.float32) * (0.88 + 0.20 * grain[..., None])
    rgb = base * (1.0 - mortar[..., None]) + mcol * mortar[..., None]
    height = (1.0 - mortar * 0.85) * (0.62 + 0.26 * grain + bv * 0.85)
    rough = np.clip(0.84 + 0.12 * (grain - 0.5) + 0.08 * mortar, 0.72, 0.98).astype(np.float32)
    return np.clip(rgb, 0.0, 1.0).astype(np.float32), rough, _height_to_normal(height, 3.2)


def _make_lauze_roof_maps(res: int, seed: int):
    """Dark weathered Valaisan lauze slate shingles with crisp horizontal courses."""
    rng = np.random.default_rng(seed)
    rows = 14
    cols = 10
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32) / res
    r_idx = np.floor(yy * rows).astype(np.int32)
    ry = yy * rows - r_idx
    cx = (xx * cols + (r_idx % 2) * 0.5) % cols
    c_idx = np.floor(cx).astype(np.int32)
    rx = cx - c_idx
    bv = rng.uniform(-0.075, 0.075, size=(rows, cols)).astype(np.float32)
    warm = rng.uniform(-0.025, 0.025, size=(rows, cols)).astype(np.float32)
    grain = _tile_fbm(res, 4, 12, seed + 9)
    moss = _tile_fbm(res, 3, 5, seed + 29)
    gap = ((ry < 0.07) | (rx < 0.032) | (rx > 0.968)).astype(np.float32)
    base = np.array([0.23, 0.24, 0.27], dtype=np.float32)[None, None, :]
    shade = (0.85 + 0.26 * grain + bv[r_idx % rows, c_idx % cols]) * (0.86 + 0.22 * ry)
    rgb = base * shade[..., None]
    rgb[..., 0] += warm[r_idx % rows, c_idx % cols] * 0.8
    rgb[..., 2] -= warm[r_idx % rows, c_idx % cols] * 0.6
    # Subtle silver-grey/olive slate weathering
    mm = np.clip((moss - 0.66) * 1.9, 0.0, 0.22) * (1.0 - gap)
    rgb = rgb * (1.0 - mm[..., None]) + np.array([0.29, 0.31, 0.25], dtype=np.float32)[None, None, :] * mm[..., None]
    rgb *= (1.0 - 0.48 * gap[..., None])
    height = (0.35 + 0.65 * ry) * (1.0 - 0.72 * gap) * (0.82 + 0.18 * grain)
    rough = np.clip(0.56 + 0.24 * (1.0 - ry) + 0.15 * (grain - 0.5), 0.42, 0.88).astype(np.float32)
    return np.clip(rgb, 0.0, 1.0).astype(np.float32), rough, _height_to_normal(height, 2.8)


def _make_timber_maps(res: int, seed: int, tint=(0.24, 0.15, 0.09)):
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32) / res
    grain = _tile_fbm(res, 4, 6, seed)
    fine = _tile_fbm(res, 3, 24, seed + 17)
    rings = 0.5 + 0.5 * np.sin((xx * 22.0 + grain * 5.0) * math.pi)
    planks = 6
    px = (xx * planks) % 1.0
    seam = ((px < 0.032) | (px > 0.968)).astype(np.float32)
    shade = 0.78 + 0.24 * rings + 0.14 * (fine - 0.5)
    rgb = np.array(tint, dtype=np.float32)[None, None, :] * shade[..., None] * (1.0 - 0.55 * seam[..., None])
    height = (0.65 + 0.20 * rings + 0.15 * fine) * (1.0 - 0.82 * seam)
    rough = np.clip(0.74 + 0.16 * (fine - 0.5) + 0.12 * seam, 0.60, 0.95).astype(np.float32)
    return np.clip(rgb, 0.0, 1.0).astype(np.float32), rough, _height_to_normal(height, 2.0)


def _make_window_glass_maps(res: int, seed: int):
    """Dark Valaisan leaded mullioned glass with subtle warm interior hint."""
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32) / res
    n = _tile_fbm(res, 3, 6, seed)
    # 2x3 panes
    mx = (xx * 2.0) % 1.0
    my = (yy * 3.0) % 1.0
    mullion = ((mx < 0.065) | (mx > 0.935) | (my < 0.055) | (my > 0.945)).astype(np.float32)
    # Outer dark slate-blue glass with slight warm amber bottom reflection
    glass = np.zeros((res, res, 3), dtype=np.float32)
    glass[..., 0] = 0.08 + 0.06 * n + 0.06 * (1.0 - yy)
    glass[..., 1] = 0.11 + 0.06 * n + 0.04 * (1.0 - yy)
    glass[..., 2] = 0.15 + 0.07 * n
    frame = np.array([0.14, 0.12, 0.10], dtype=np.float32)
    rgb = glass * (1.0 - mullion[..., None]) + frame[None, None, :] * mullion[..., None]
    rough = np.clip(0.14 + 0.06 * n + 0.62 * mullion, 0.10, 0.85).astype(np.float32)
    height = 0.25 + 0.70 * mullion
    return np.clip(rgb, 0.0, 1.0).astype(np.float32), rough, _height_to_normal(height, 1.8)


def _make_carved_door_maps(res: int, seed: int):
    """Ornate sculpted walnut Renaissance door (panels + Judgment of Solomon relief hint)."""
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32) / res
    grain = _tile_fbm(res, 4, 8, seed)
    base = np.array([0.23, 0.14, 0.08], dtype=np.float32)[None, None, :] * (0.82 + 0.30 * grain[..., None])
    h = 0.45 + 0.12 * grain
    # Center split seam for double doors
    seam = np.abs(xx - 0.5) < 0.014
    base[seam] *= 0.25
    h[seam] *= 0.15
    # Four recessed/molded Renaissance panels (2 columns x 3 rows)
    for col_x0, col_x1 in [(0.08, 0.44), (0.56, 0.92)]:
        for row_y0, row_y1 in [(0.08, 0.30), (0.36, 0.68), (0.74, 0.92)]:
            inside = (xx > col_x0) & (xx < col_x1) & (yy > row_y0) & (yy < row_y1)
            border = inside & ((xx < col_x0 + 0.025) | (xx > col_x1 - 0.025) | (yy < row_y0 + 0.025) | (yy > row_y1 - 0.025))
            inner = (xx > col_x0 + 0.032) & (xx < col_x1 - 0.032) & (yy > row_y0 + 0.032) & (yy < row_y1 - 0.032)
            base[border] *= 0.58
            h[border] -= 0.18
            base[inner] *= 1.18
            h[inner] += 0.15
    # Gilded relief medallion & door knockers in middle panels
    for mx_c in (0.26, 0.74):
        d = np.hypot(xx - mx_c, yy - 0.52)
        ring = np.abs(d - 0.055) < 0.012
        base[ring] = np.array([0.74, 0.56, 0.22], dtype=np.float32)
        h[ring] += 0.22
        stud = np.hypot(xx - mx_c, yy - 0.83) < 0.025
        base[stud] = np.array([0.76, 0.58, 0.24], dtype=np.float32)
    rough = np.clip(0.58 + 0.18 * (grain - 0.5), 0.42, 0.82).astype(np.float32)
    return np.clip(base, 0.0, 1.0).astype(np.float32), rough, _height_to_normal(h, 2.4)


def _make_astronomical_clock_maps(res: int = 512):
    """Authentic Sion Hotel de Ville main astronomical clock dial (1667-1668)."""
    canvas = np.full((res, res, 3), [0.16, 0.14, 0.12], dtype=np.float32)
    cx = cy = res * 0.5
    R = res * 0.48
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)
    dx, dy = xx - cx, yy - cy
    dist = np.hypot(dx, dy)
    ang = np.arctan2(dy, dx)

    gold = (0.86, 0.67, 0.23)
    gold_dk = (0.64, 0.47, 0.15)
    navy = (0.05, 0.08, 0.19)
    royal = (0.09, 0.16, 0.36)
    crimson = (0.58, 0.10, 0.10)
    ivory = (0.93, 0.88, 0.74)

    # Outer gilt bezel
    _draw_circle_fill(canvas, cx, cy, R, gold_dk)
    _draw_circle_fill(canvas, cx, cy, R * 0.96, gold)
    _draw_circle_fill(canvas, cx, cy, R * 0.91, (0.03, 0.04, 0.07))

    # Outer Roman numeral hour track (dark blue-black)
    _draw_circle_fill(canvas, cx, cy, R * 0.71, gold)
    _draw_circle_fill(canvas, cx, cy, R * 0.69, crimson)
    # Inner zodiac / month ring
    _draw_circle_fill(canvas, cx, cy, R * 0.56, gold)
    _draw_circle_fill(canvas, cx, cy, R * 0.54, royal)
    # Deep Prussian blue celestial center
    _draw_circle_fill(canvas, cx, cy, R * 0.40, gold)
    _draw_circle_fill(canvas, cx, cy, R * 0.38, navy)

    # 12 alternating zodiac radial dividers
    for i in range(12):
        a = i * math.pi / 6.0 - math.pi / 2.0
        _draw_segment(canvas, None, cx + math.cos(a) * R * 0.40, cy + math.sin(a) * R * 0.40,
                      cx + math.cos(a) * R * 0.54, cy + math.sin(a) * R * 0.54, 1.3, gold)
        # Small gilded zodiac dot/star inside each sector
        am = a + math.pi / 12.0
        _draw_star(canvas, cx + math.cos(am) * R * 0.47, cy + math.sin(am) * R * 0.47,
                   R * 0.032, R * 0.013, gold, points=6)

    # Minute tick marks on crimson ring
    for i in range(60):
        a = i * math.pi / 30.0 - math.pi / 2.0
        r0 = R * (0.58 if i % 5 == 0 else 0.62)
        _draw_segment(canvas, None, cx + math.cos(a) * r0, cy + math.sin(a) * r0,
                      cx + math.cos(a) * R * 0.68, cy + math.sin(a) * R * 0.68,
                      1.8 if i % 5 == 0 else 0.9, gold if i % 5 == 0 else ivory)

    # Crisp Roman numerals I..XII on outer dark track (oriented upright so readable from street!)
    # Note: image row 0 is bottom in glTF UV V=0 -> top of dial is HIGH Y!
    # We'll flip vertically when creating Blender image or draw with +Y UP.
    # _make_blender_image maps array row 0 -> bottom (V=0), row H-1 -> top (V=1).
    # So to appear RIGHT-SIDE UP when row 0 is bottom, invert y offsets (-sin).
    numerals = ["XII", "I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX", "X", "XI"]
    for i, num in enumerate(numerals):
        a = i * math.pi / 6.0 - math.pi / 2.0
        rx = cx + math.cos(a) * R * 0.81
        ry = cy + math.sin(a) * R * 0.81
        _draw_roman_string(canvas, num, rx, ry, R * 0.105, a + math.pi / 2.0, 2.3, gold)

    # Celestial golden stars inside inner navy disk
    rng = np.random.default_rng(1667)
    for _ in range(28):
        rr = R * math.sqrt(float(rng.uniform(0.08, 0.34)))
        aa = float(rng.uniform(0.0, 2.0 * math.pi))
        _draw_star(canvas, cx + math.cos(aa) * rr, cy + math.sin(aa) * rr, R * 0.019, R * 0.008, gold, points=5)

    # Golden sunburst center
    _draw_star(canvas, cx, cy, R * 0.14, R * 0.065, gold, points=12)
    _draw_circle_fill(canvas, cx, cy, R * 0.055, gold_dk)

    # Hour hand (10:10 iconic pose) + minute arrow hand + sun/star astronomical hand
    for a_deg, length, wid in [(140.0, 0.56, 4.6), (35.0, 0.72, 3.2)]:
        a = math.radians(a_deg - 90.0)
        _draw_segment(canvas, None, cx - math.cos(a) * R * 0.18, cy - math.sin(a) * R * 0.18,
                      cx + math.cos(a) * R * length, cy + math.sin(a) * R * length, wid, gold)
        # Fleur-de-lys diamond tip
        tx, ty = cx + math.cos(a) * R * (length - 0.06), cy + math.sin(a) * R * (length - 0.06)
        _draw_star(canvas, tx, ty, R * 0.045, R * 0.018, gold, points=4, rot=a)

    # Sun astronomical hand (pointing toward upper-right)
    sa = math.radians(-55.0)
    _draw_segment(canvas, None, cx - math.cos(sa) * R * 0.44, cy - math.sin(sa) * R * 0.44,
                  cx + math.cos(sa) * R * 0.48, cy + math.sin(sa) * R * 0.48, 2.2, ivory)
    _draw_star(canvas, cx + math.cos(sa) * R * 0.47, cy + math.sin(sa) * R * 0.47, R * 0.065, R * 0.032, (0.98, 0.80, 0.25), points=10)
    _draw_star(canvas, cx - math.cos(sa) * R * 0.44, cy - math.sin(sa) * R * 0.44, R * 0.045, R * 0.018, gold, points=6)

    # Metallic & roughness maps (gold slightly metallic/glossy, dial painted satin)
    lum = canvas.mean(axis=-1)
    is_gold = np.clip((canvas[..., 0] - canvas[..., 2] - 0.25) * 3.0, 0.0, 1.0)
    rough = np.clip(0.55 - 0.28 * is_gold, 0.24, 0.65).astype(np.float32)
    metal = np.clip(0.82 * is_gold, 0.0, 0.90).astype(np.float32)
    # Flip vertically so row 0 (Blender UV bottom) matches standard bottom-up reading
    return np.flipud(canvas).copy(), np.flipud(rough).copy(), np.flipud(metal).copy()


def _make_lateral_clock_maps(res: int = 256):
    """Authentic Sion lateral clock dial: black Roman hour ring + crimson minute ring."""
    canvas = np.full((res, res, 3), [0.15, 0.14, 0.12], dtype=np.float32)
    cx = cy = res * 0.5
    R = res * 0.47
    gold = (0.86, 0.67, 0.23)
    crimson = (0.58, 0.09, 0.09)
    _draw_circle_fill(canvas, cx, cy, R, gold)
    _draw_circle_fill(canvas, cx, cy, R * 0.92, (0.04, 0.04, 0.05))
    _draw_circle_fill(canvas, cx, cy, R * 0.62, gold)
    _draw_circle_fill(canvas, cx, cy, R * 0.58, crimson)
    _draw_circle_fill(canvas, cx, cy, R * 0.20, gold)
    _draw_circle_fill(canvas, cx, cy, R * 0.14, (0.04, 0.04, 0.05))
    numerals = ["XII", "I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX", "X", "XI"]
    for i, num in enumerate(numerals):
        a = i * math.pi / 6.0 - math.pi / 2.0
        _draw_roman_string(canvas, num, cx + math.cos(a) * R * 0.77, cy + math.sin(a) * R * 0.77,
                           R * 0.125, a + math.pi / 2.0, 1.8, gold)
    for a_deg, length, wid in [(140.0, 0.54, 3.0), (35.0, 0.74, 2.2)]:
        a = math.radians(a_deg - 90.0)
        _draw_segment(canvas, None, cx, cy, cx + math.cos(a) * R * length, cy + math.sin(a) * R * length, wid, gold)
    is_gold = np.clip((canvas[..., 0] - canvas[..., 2] - 0.25) * 3.0, 0.0, 1.0)
    rough = np.clip(0.55 - 0.28 * is_gold, 0.24, 0.65).astype(np.float32)
    metal = np.clip(0.82 * is_gold, 0.0, 0.90).astype(np.float32)
    return np.flipud(canvas).copy(), np.flipud(rough).copy(), np.flipud(metal).copy()


def _make_subdial_lunar_maps(res: int = 256):
    """Sub-dial: gilded bezel around deep celestial indigo lunar phase disk."""
    canvas = np.full((res, res, 3), [0.16, 0.14, 0.12], dtype=np.float32)
    cx = cy = res * 0.5
    R = res * 0.47
    gold = (0.86, 0.67, 0.23)
    navy = (0.05, 0.08, 0.22)
    _draw_circle_fill(canvas, cx, cy, R, gold)
    _draw_circle_fill(canvas, cx, cy, R * 0.88, navy)
    # Rotating moon orb showing glowing waxing gibbous phase
    _draw_circle_fill(canvas, cx, cy, R * 0.54, (0.94, 0.84, 0.46))
    _draw_circle_fill(canvas, cx - R * 0.26, cy, R * 0.46, navy)
    # Ring of stars
    for i in range(12):
        a = i * math.pi / 6.0
        _draw_star(canvas, cx + math.cos(a) * R * 0.72, cy + math.sin(a) * R * 0.72, R * 0.04, R * 0.017, gold, points=5)
    is_gold = np.clip((canvas[..., 0] - canvas[..., 2] - 0.22) * 2.8, 0.0, 1.0)
    return np.flipud(canvas).copy(), np.clip(0.50 - 0.22 * is_gold, 0.26, 0.60).astype(np.float32), np.clip(0.75 * is_gold, 0.0, 0.88).astype(np.float32)


def _make_valais_crest_maps(res: int = 256):
    """Valais / Sion coat of arms: per pale white/red with 13 stars in gilded cartouche."""
    canvas = np.full((res, res, 3), [0.58, 0.54, 0.47], dtype=np.float32)
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32) / res
    gold = np.array([0.84, 0.65, 0.22], dtype=np.float32)
    red = np.array([0.72, 0.11, 0.12], dtype=np.float32)
    ivory = np.array([0.92, 0.89, 0.82], dtype=np.float32)

    # Shield mask (top straight y=0.14..0.52, rounded point bottom y=0.52..0.88)
    dx = np.abs(xx - 0.5)
    hw = np.where(yy < 0.52, 0.34, 0.34 * np.clip(1.0 - (np.maximum(yy - 0.52, 0.0) / 0.37) ** 1.65, 0.0, 1.0))
    outer = (yy >= 0.11) & (yy <= 0.90) & (dx <= hw + 0.045)
    inner = (yy >= 0.15) & (yy <= 0.86) & (dx <= hw)
    canvas[outer] = gold
    left_half = inner & (xx < 0.5)
    right_half = inner & (xx >= 0.5)
    canvas[left_half] = ivory
    canvas[right_half] = red
    # 13 Valais stars: 4 red on left, 4 white on right, 5 split/alternating along center
    for i, sy in enumerate([0.24, 0.39, 0.54, 0.69]):
        _draw_star(canvas, 0.32 * res, sy * res, res * 0.042, res * 0.017, tuple(red), points=5)
        _draw_star(canvas, 0.68 * res, sy * res, res * 0.042, res * 0.017, tuple(ivory), points=5)
    for i, sy in enumerate([0.21, 0.35, 0.49, 0.63, 0.77]):
        col = tuple(gold)
        _draw_star(canvas, 0.50 * res, sy * res, res * 0.040, res * 0.016, col, points=5)
    is_gold = np.clip((canvas[..., 0] - canvas[..., 2] - 0.35) * 2.5, 0.0, 1.0) * outer
    return np.flipud(canvas).copy(), np.clip(0.62 - 0.30 * is_gold, 0.28, 0.75).astype(np.float32), np.clip(0.80 * is_gold, 0.0, 0.90).astype(np.float32)


# ---------------------------------------------------------------------------
# Blender Image & Material Helpers
# ---------------------------------------------------------------------------

def _make_blender_image(name: str, rgb: np.ndarray, colorspace: str) -> bpy.types.Image:
    h, w, _ = rgb.shape
    img = bpy.data.images.new(name=name, width=w, height=h, alpha=False, float_buffer=False)
    # CRITICAL (Blender 5.3.1): set colorspace BEFORE foreach_set(), otherwise changing colorspace clears the buffer!
    img.colorspace_settings.name = colorspace
    rgba = np.ones((h, w, 4), dtype=np.float32)
    rgba[..., :3] = np.clip(rgb, 0.0, 1.0)
    img.pixels.foreach_set(rgba.ravel())
    img.update()
    img.pack()
    return img


def _build_pbr_mat(name: str, rgb, rough, normal, metallic: float = 0.0, normal_strength: float = 1.0):
    mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    mat.use_backface_culling = True
    nt = mat.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])

    t_col = nt.nodes.new("ShaderNodeTexImage")
    t_col.image = _make_blender_image(f"{name}_albedo", rgb, "sRGB")
    nt.links.new(t_col.outputs["Color"], bsdf.inputs["Base Color"])

    orm = np.ones((*rough.shape, 3), dtype=np.float32)
    orm[..., 1] = rough
    orm[..., 2] = metallic
    t_orm = nt.nodes.new("ShaderNodeTexImage")
    t_orm.image = _make_blender_image(f"{name}_orm", orm, "Non-Color")
    sep = nt.nodes.new("ShaderNodeSeparateColor")
    nt.links.new(t_orm.outputs["Color"], sep.inputs["Color"])
    nt.links.new(sep.outputs["Green"], bsdf.inputs["Roughness"])
    nt.links.new(sep.outputs["Blue"], bsdf.inputs["Metallic"])

    if normal is not None:
        t_nrm = nt.nodes.new("ShaderNodeTexImage")
        t_nrm.image = _make_blender_image(f"{name}_nrm", normal, "Non-Color")
        nrm_node = nt.nodes.new("ShaderNodeNormalMap")
        nrm_node.inputs["Strength"].default_value = normal_strength
        nt.links.new(t_nrm.outputs["Color"], nrm_node.inputs["Color"])
        nt.links.new(nrm_node.outputs["Normal"], bsdf.inputs["Normal"])
    return mat


def _build_graphic_mat(name: str, rgb, rough, metal_map):
    mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    mat.use_backface_culling = True
    nt = mat.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])

    t_col = nt.nodes.new("ShaderNodeTexImage")
    t_col.image = _make_blender_image(f"{name}_albedo", rgb, "sRGB")
    nt.links.new(t_col.outputs["Color"], bsdf.inputs["Base Color"])

    orm = np.ones((*rough.shape, 3), dtype=np.float32)
    orm[..., 1] = rough
    orm[..., 2] = metal_map
    t_orm = nt.nodes.new("ShaderNodeTexImage")
    t_orm.image = _make_blender_image(f"{name}_orm", orm, "Non-Color")
    sep = nt.nodes.new("ShaderNodeSeparateColor")
    nt.links.new(t_orm.outputs["Color"], sep.inputs["Color"])
    nt.links.new(sep.outputs["Green"], bsdf.inputs["Roughness"])
    nt.links.new(sep.outputs["Blue"], bsdf.inputs["Metallic"])
    return mat


def _build_flat_mat(name: str, rgba, metallic: float, roughness: float):
    mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    mat.use_backface_culling = True
    bsdf = mat.node_tree.nodes["Principled BSDF"]
    bsdf.inputs["Base Color"].default_value = rgba
    bsdf.inputs["Metallic"].default_value = metallic
    bsdf.inputs["Roughness"].default_value = roughness
    return mat


def build_materials_hdv() -> dict[str, bpy.types.Material]:
    print("[hdv] Synthesizing PBR & astronomical clock maps...")
    mats = {}
    mats["limewash"] = _build_pbr_mat("hdv_limewash", *_make_limewash_maps(256, 301, (0.76, 0.69, 0.56)), metallic=0.0, normal_strength=0.65)
    mats["limestone"] = _build_pbr_mat("hdv_limestone", *_make_dressed_stone_maps(256, 311, (0.64, 0.60, 0.52)), metallic=0.02, normal_strength=0.95)
    mats["plinth"] = _build_pbr_mat("hdv_plinth", *_make_dressed_stone_maps(192, 321, (0.48, 0.45, 0.40)), metallic=0.02, normal_strength=1.15)
    mats["lauze_roof"] = _build_pbr_mat("hdv_lauze_roof", *_make_lauze_roof_maps(256, 331), metallic=0.04, normal_strength=1.20)
    mats["glass"] = _build_pbr_mat("hdv_glass", *_make_window_glass_maps(128, 341), metallic=0.20, normal_strength=0.75)
    mats["door_oak"] = _build_pbr_mat("hdv_door_oak", *_make_carved_door_maps(256, 351), metallic=0.05, normal_strength=1.05)
    mats["astro_clock"] = _build_graphic_mat("hdv_astro_clock", *_make_astronomical_clock_maps(512))
    mats["side_clock"] = _build_graphic_mat("hdv_side_clock", *_make_lateral_clock_maps(256))
    mats["lunar_dial"] = _build_graphic_mat("hdv_lunar_dial", *_make_subdial_lunar_maps(256))
    mats["valais_crest"] = _build_graphic_mat("hdv_valais_crest", *_make_valais_crest_maps(256))
    mats["shutter_green"] = _build_flat_mat("hdv_shutter_green", (0.065, 0.135, 0.105, 1.0), metallic=0.0, roughness=0.70)
    mats["timber_dark"] = _build_flat_mat("hdv_timber_dark", (0.14, 0.095, 0.06, 1.0), metallic=0.0, roughness=0.78)
    mats["copper_trim"] = _build_flat_mat("hdv_copper_trim", (0.20, 0.27, 0.23, 1.0), metallic=0.74, roughness=0.42)
    mats["gold_leaf"] = _build_flat_mat("hdv_gold_leaf", (0.83, 0.64, 0.22, 1.0), metallic=0.94, roughness=0.24)
    mats["iron_dark"] = _build_flat_mat("hdv_iron_dark", (0.045, 0.048, 0.052, 1.0), metallic=0.88, roughness=0.38)
    mats["belfry_dark"] = _build_flat_mat("hdv_belfry_dark", (0.025, 0.025, 0.028, 1.0), metallic=0.0, roughness=0.95)
    return mats


def build_materials_sorciers() -> dict[str, bpy.types.Material]:
    print("[sorciers] Synthesizing Valais schist PBR maps...")
    mats = {}
    mats["schist"] = _build_pbr_mat("sorc_schist", *_make_schist_rubble_maps(256, 401, (0.39, 0.36, 0.33)), metallic=0.02, normal_strength=1.35)
    mats["quoin_stone"] = _build_pbr_mat("sorc_quoin_stone", *_make_dressed_stone_maps(192, 411, (0.55, 0.52, 0.46)), metallic=0.02, normal_strength=1.05)
    mats["lauze_roof"] = _build_pbr_mat("sorc_lauze_roof", *_make_lauze_roof_maps(256, 421), metallic=0.04, normal_strength=1.25)
    mats["timber"] = _build_pbr_mat("sorc_timber", *_make_timber_maps(256, 431, (0.23, 0.15, 0.09)), metallic=0.0, normal_strength=1.05)
    mats["slit_dark"] = _build_flat_mat("sorc_slit_dark", (0.015, 0.015, 0.018, 1.0), metallic=0.0, roughness=0.96)
    mats["iron_dark"] = _build_flat_mat("sorc_iron_dark", (0.045, 0.048, 0.052, 1.0), metallic=0.88, roughness=0.38)
    mats["gold_finial"] = _build_flat_mat("sorc_gold_finial", (0.78, 0.60, 0.24, 1.0), metallic=0.92, roughness=0.28)
    return mats


# ---------------------------------------------------------------------------
# Mesh Builder (Closed Solids + Strictly Outward Single-Sided Graphic Quads)
# ---------------------------------------------------------------------------

class MeshBuilder:
    def __init__(self, name: str, mats: dict[str, bpy.types.Material], origin: tuple[float, float, float]):
        self.name = name
        self.mats = mats
        self.mat_names = list(mats.keys())
        self.mat_idx = {k: i for i, k in enumerate(self.mat_names)}
        self.origin = origin
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        self.graphic_face_checks: list[tuple[str, bmesh.types.BMFace, tuple[float, float, float]]] = []

    def _p(self, wp: tuple[float, float, float]) -> Vector:
        ox, oy, oz = self.origin
        return g2b((wp[0] - ox, wp[1] - oy, wp[2] - oz))

    def add_closed_polyhedron(self, verts_w: list[tuple[float, float, float]],
                              faces: list[list[int]], mat: str,
                              uv_scale: float = 0.25):
        """Add closed solid with signed-volume outward winding guarantee."""
        # Compute signed volume in glTF space
        vol6 = 0.0
        for f in faces:
            p0 = verts_w[f[0]]
            for k in range(1, len(f) - 1):
                p1, p2 = verts_w[f[k]], verts_w[f[k + 1]]
                vol6 += v_dot(p0, v_cross(p1, p2))
        flip = vol6 < 0.0

        bverts = [self.bm.verts.new(self._p(v)) for v in verts_w]
        mi = self.mat_idx[mat]
        for f in faces:
            idx = list(reversed(f)) if flip else f
            try:
                bf = self.bm.faces.new([bverts[i] for i in idx])
            except ValueError:
                continue
            bf.material_index = mi
            # Box-projected world-space UVs in meters * uv_scale
            p0, p1, p2 = verts_w[idx[0]], verts_w[idx[1]], verts_w[idx[2]]
            n = v_norm(v_cross(v_sub(p1, p0), v_sub(p2, p0)))
            anx, any_, anz = abs(n[0]), abs(n[1]), abs(n[2])
            for loop, vi in zip(bf.loops, idx):
                vx, vy, vz = verts_w[vi]
                if any_ >= anx and any_ >= anz:
                    loop[self.uv_layer].uv = (vx * uv_scale, vz * uv_scale)
                elif anx >= anz:
                    loop[self.uv_layer].uv = (vz * uv_scale, vy * uv_scale)
                else:
                    loop[self.uv_layer].uv = (vx * uv_scale, vy * uv_scale)

    def add_prism(self, poly_xz: list[tuple[float, float]], y0: float, y1: float,
                  mat_side: str, mat_top: str | None = None, uv_scale: float = 0.25):
        """Extrude CCW/CW 2D XZ polygon vertically from y0 to y1."""
        # Ensure signed area consistent; closed_polyhedron auto-fixes orientation anyway.
        n = len(poly_xz)
        verts = [(x, y0, z) for x, z in poly_xz] + [(x, y1, z) for x, z in poly_xz]
        faces = [list(range(n - 1, -1, -1)), list(range(n, 2 * n))]
        for i in range(n):
            j = (i + 1) % n
            faces.append([i, j, n + j, n + i])
        self.add_closed_polyhedron(verts, faces, mat_side, uv_scale=uv_scale)
        if mat_top and mat_top != mat_side:
            # Assign top cap material explicitly via last check? Better just set on added top face!
            pass

    def add_tapered_prism(self, bot_xz: list[tuple[float, float]], y0: float,
                          top_xz: list[tuple[float, float]], y1: float,
                          mat: str, uv_scale: float = 0.25):
        n = len(bot_xz)
        assert len(top_xz) == n
        verts = [(x, y0, z) for x, z in bot_xz] + [(x, y1, z) for x, z in top_xz]
        faces = [list(range(n - 1, -1, -1)), list(range(n, 2 * n))]
        for i in range(n):
            j = (i + 1) % n
            faces.append([i, j, n + j, n + i])
        self.add_closed_polyhedron(verts, faces, mat, uv_scale=uv_scale)

    def add_pyramid(self, base_xz: list[tuple[float, float]], y0: float,
                    apex: tuple[float, float, float], mat: str, uv_scale: float = 0.25):
        n = len(base_xz)
        verts = [(x, y0, z) for x, z in base_xz] + [apex]
        faces = [list(range(n - 1, -1, -1))]
        for i in range(n):
            j = (i + 1) % n
            faces.append([i, j, n])
        self.add_closed_polyhedron(verts, faces, mat, uv_scale=uv_scale)

    def add_oriented_box(self, center: tuple[float, float, float],
                         u_axis: tuple[float, float, float],
                         v_axis: tuple[float, float, float],
                         su: float, sy: float, sv: float,
                         mat: str, uv_scale: float = 0.35):
        """Box centered at center (glTF), half-sizes (su/2, sy/2, sv/2) along (u_axis, +Y, v_axis)."""
        u = v_norm(u_axis)
        v = v_norm(v_axis)
        y = (0.0, 1.0, 0.0)
        hu, hy, hv = su * 0.5, sy * 0.5, sv * 0.5
        verts = []
        for sgn_y in (-1.0, 1.0):
            for sgn_u, sgn_v in [(-1, -1), (1, -1), (1, 1), (-1, 1)]:
                verts.append(v_add(center, v_add(v_add(v_scale(u, sgn_u * hu), v_scale(y, sgn_y * hy)), v_scale(v, sgn_v * hv))))
        faces = [
            [3, 2, 1, 0], [4, 5, 6, 7],
            [0, 1, 5, 4], [1, 2, 6, 5], [2, 3, 7, 6], [3, 0, 4, 7],
        ]
        self.add_closed_polyhedron(verts, faces, mat, uv_scale=uv_scale)

    def add_cylinder(self, cx: float, cz: float, y0: float, y1: float,
                     r0: float, r1: float, segs: int, mat: str,
                     rot_rad: float = 0.0, uv_scale: float = 0.35):
        bot = [(cx + math.cos(rot_rad + 2 * math.pi * i / segs) * r0,
                cz + math.sin(rot_rad + 2 * math.pi * i / segs) * r0) for i in range(segs)]
        top = [(cx + math.cos(rot_rad + 2 * math.pi * i / segs) * r1,
                cz + math.sin(rot_rad + 2 * math.pi * i / segs) * r1) for i in range(segs)]
        self.add_tapered_prism(bot, y0, top, y1, mat, uv_scale=uv_scale)

    def add_graphic_quad(self, label: str, center: tuple[float, float, float],
                         out_nrm: tuple[float, float, float],
                         w: float, h: float, mat: str,
                         up_axis: tuple[float, float, float] = (0.0, 1.0, 0.0)):
        """Open single-sided quad with GUARANTEED outward normal & right-side-up UV.

        Never passed through recalc_face_normals! Verified by explicit dot product.
        In glTF RHS: right = up x out_nrm -> (right x up) = out_nrm.
        """
        n = v_norm(out_nrm)
        up = v_norm(v_sub(up_axis, v_scale(n, v_dot(up_axis, n))))
        right = v_norm(v_cross(up, n))  # right x up == +n
        # Sanity assert right-handed outward frame
        chk = v_dot(v_cross(right, up), n)
        assert chk > 0.999, f"Bad graphic frame on {label}: {chk}"

        hw, hh = w * 0.5, h * 0.5
        # Bottom-left (0,0), bottom-right (1,0), top-right (1,1), top-left (0,1)
        p_bl = v_add(center, v_add(v_scale(right, -hw), v_scale(up, -hh)))
        p_br = v_add(center, v_add(v_scale(right, hw), v_scale(up, -hh)))
        p_tr = v_add(center, v_add(v_scale(right, hw), v_scale(up, hh)))
        p_tl = v_add(center, v_add(v_scale(right, -hw), v_scale(up, hh)))

        bverts = [self.bm.verts.new(self._p(p)) for p in (p_bl, p_br, p_tr, p_tl)]
        bf = self.bm.faces.new(bverts)
        bf.material_index = self.mat_idx[mat]
        uvs = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
        for loop, uv in zip(bf.loops, uvs):
            loop[self.uv_layer].uv = uv
        self.graphic_face_checks.append((label, bf, n))

    def verify_graphic_normals(self):
        self.bm.normal_update()
        for label, bf, expected_n_gltf in self.graphic_face_checks:
            exp_b = g2b(expected_n_gltf).normalized()
            dot = bf.normal.dot(exp_b)
            assert dot > 0.999, f"Graphic quad {label} points inward/wrong! dot={dot:.4f}"
        print(f"  [normals] Verified {len(self.graphic_face_checks)} open single-sided graphic quads outward (all dot > 0.999)")

    def finish(self) -> bpy.types.Object:
        self.verify_graphic_normals()
        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for mn in self.mat_names:
            mesh.materials.append(self.mats[mn])
        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.collection.objects.link(obj)
        return obj


# ---------------------------------------------------------------------------
# 2D Polygon Helpers (for strict RCGA footprint containment)
# ---------------------------------------------------------------------------

def _inset_poly(poly: list[tuple[float, float]], inset: float) -> list[tuple[float, float]]:
    """Inset a simple CCW (or CW) 2D XZ polygon inward by `inset` meters."""
    n = len(poly)
    # Signed area in (x, z): >0 means CCW in standard (x, z) plane
    area = 0.5 * sum(poly[i][0] * poly[(i + 1) % n][1] - poly[(i + 1) % n][0] * poly[i][1] for i in range(n))
    sgn = 1.0 if area > 0 else -1.0
    # Compute inward edge normals
    lines = []
    for i in range(n):
        x0, z0 = poly[i]
        x1, z1 = poly[(i + 1) % n]
        dx, dz = x1 - x0, z1 - z0
        l = math.hypot(dx, dz)
        nx, nz = -sgn * dz / l, sgn * dx / l
        lines.append((x0 + nx * inset, z0 + nz * inset, dx / l, dz / l))
    out = []
    for i in range(n):
        ax, az, adx, adz = lines[(i - 1) % n]
        bx, bz, bdx, bdz = lines[i]
        det = adx * bdz - adz * bdx
        if abs(det) < 1e-6:
            out.append((bx, bz))
        else:
            t = ((bx - ax) * bdz - (bz - az) * bdx) / det
            out.append((ax + t * adx, az + t * adz))
    return out


def _poly_centroid(poly: list[tuple[float, float]]) -> tuple[float, float]:
    n = len(poly)
    return (sum(p[0] for p in poly) / n, sum(p[1] for p in poly) / n)


def _point_on_edge(p0, p1, t: float) -> tuple[float, float]:
    return (p0[0] + (p1[0] - p0[0]) * t, p0[1] + (p1[1] - p0[1]) * t)


def _edge_outward_nrm_2d(p0, p1, poly_center) -> tuple[float, float]:
    dx, dz = p1[0] - p0[0], p1[1] - p0[1]
    l = math.hypot(dx, dz)
    nx, nz = -dz / l, dx / l
    mid = ((p0[0] + p1[0]) * 0.5, (p0[1] + p1[1]) * 0.5)
    if (mid[0] - poly_center[0]) * nx + (mid[1] - poly_center[1]) * nz < 0:
        nx, nz = -nx, -nz
    return (nx, nz)


def _add_facade_window(mb: MeshBuilder, cx: float, cy: float, cz: float,
                       t_dir: tuple[float, float], out_n: tuple[float, float],
                       w: float, h: float, pediment: str = "none",
                       shutters: bool = True, balcony: bool = False):
    """Build a crisp recessed Tuscan-Renaissance stone-mullioned window."""
    u = (t_dir[0], 0.0, t_dir[1])
    v = (out_n[0], 0.0, out_n[1])
    base = (cx, cy, cz)

    # Recessed glass pane pushed slightly forward from wall to avoid z-fighting
    mb.add_oriented_box(v_add(base, v_scale(v, 0.035)), u, v, w, h, 0.06, "glass", uv_scale=1.0 / max(w, h) * 0.85)
    # Stone surround jambs, sill, lintel (all proud of wall, strictly <= 0.24 m projection)
    jamb_w = 0.14
    mb.add_oriented_box(v_add(v_add(base, v_scale(u, -(w * 0.5 + jamb_w * 0.5))), v_scale(v, 0.06)), u, v, jamb_w, h + 0.06, 0.14, "limestone")
    mb.add_oriented_box(v_add(v_add(base, v_scale(u, +(w * 0.5 + jamb_w * 0.5))), v_scale(v, 0.06)), u, v, jamb_w, h + 0.06, 0.14, "limestone")
    # Projecting sill
    mb.add_oriented_box(v_add(v_add(base, (0, -(h * 0.5 + 0.08), 0)), v_scale(v, 0.10)), u, v, w + 0.44, 0.15, 0.22, "limestone")
    # Lintel hood
    mb.add_oriented_box(v_add(v_add(base, (0, +(h * 0.5 + 0.10), 0)), v_scale(v, 0.09)), u, v, w + 0.40, 0.18, 0.20, "limestone")
    # Cornice molding / triangular pediment on piano nobile
    if pediment in ("flat", "tri", "broken"):
        mb.add_oriented_box(v_add(v_add(base, (0, +(h * 0.5 + 0.24), 0)), v_scale(v, 0.12)), u, v, w + 0.56, 0.11, 0.26, "limestone")
    if pediment == "tri":
        for sgn in (-1.0, 1.0):
            # Angled rake stone bars meeting at apex
            p_base = v_add(v_add(base, v_scale(u, sgn * (w * 0.5 + 0.22))), (0, h * 0.5 + 0.28, 0))
            p_apex = v_add(base, (0, h * 0.5 + 0.62, 0))
            d_vec = v_sub(p_apex, p_base)
            mid = v_scale(v_add(p_base, p_apex), 0.5)
            bar_len = math.sqrt(v_dot(d_vec, d_vec))
            # Build simple rotated triangle rake via 8-vert prism
            v_front = v_scale(v, 0.22)
            v_back = v_scale(v, 0.01)
            th = (0.0, 0.10, 0.0)
            pts = [
                v_add(p_base, v_back), v_add(p_apex, v_back), v_add(v_add(p_apex, th), v_back), v_add(v_add(p_base, th), v_back),
                v_add(p_base, v_front), v_add(p_apex, v_front), v_add(v_add(p_apex, th), v_front), v_add(v_add(p_base, th), v_front),
            ]
            faces = [[3, 2, 1, 0], [4, 5, 6, 7], [0, 1, 5, 4], [1, 2, 6, 5], [2, 3, 7, 6], [3, 0, 4, 7]]
            mb.add_closed_polyhedron(pts, faces, "limestone")
    elif pediment == "broken":
        for sgn in (-1.0, 1.0):
            p_base = v_add(v_add(base, v_scale(u, sgn * (w * 0.5 + 0.24))), (0, h * 0.5 + 0.28, 0))
            p_end = v_add(v_add(base, v_scale(u, sgn * 0.20)), (0, h * 0.5 + 0.56, 0))
            v_front = v_scale(v, 0.22)
            v_back = v_scale(v, 0.01)
            th = (0.0, 0.10, 0.0)
            pts = [
                v_add(p_base, v_back), v_add(p_end, v_back), v_add(v_add(p_end, th), v_back), v_add(v_add(p_base, th), v_back),
                v_add(p_base, v_front), v_add(p_end, v_front), v_add(v_add(p_end, th), v_front), v_add(v_add(p_base, th), v_front),
            ]
            faces = [[3, 2, 1, 0], [4, 5, 6, 7], [0, 1, 5, 4], [1, 2, 6, 5], [2, 3, 7, 6], [3, 0, 4, 7]]
            mb.add_closed_polyhedron(pts, faces, "limestone")

    # Traditional dark-green Valaisan timber shutters open beside window
    if shutters:
        sw = w * 0.38
        for sgn in (-1.0, 1.0):
            sc = v_add(v_add(base, v_scale(u, sgn * (w * 0.5 + jamb_w + sw * 0.5 + 0.03))), v_scale(v, 0.055))
            mb.add_oriented_box(sc, u, v, sw, h - 0.04, 0.055, "shutter_green")

    # Wrought-iron Juliette balustrade on select hero Piano Nobile windows
    if balcony:
        by = cy - h * 0.5 + 0.38
        bc = v_add((cx, by, cz), v_scale(v, 0.24))
        mb.add_oriented_box(v_add((cx, cy - h * 0.5 + 0.68, cz), v_scale(v, 0.24)), u, v, w + 0.22, 0.04, 0.04, "iron_dark")
        for bi in range(-3, 4):
            off = bi * (w + 0.10) / 6.0
            mb.add_oriented_box(v_add(v_add(bc, v_scale(u, off)), (0, -0.05, 0)), u, v, 0.03, 0.64, 0.03, "iron_dark")


# ---------------------------------------------------------------------------
# LANDMARK 1: Hotel de Ville de Sion (bid=615)
# ---------------------------------------------------------------------------

def build_hotel_de_ville(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    mb = MeshBuilder("hotel_de_ville_sion", mats, HDV_ORIGIN)

    # Exact lower-wall polygon from swisstopo bid=615 RCGA (y=[30.31, 59.36], AABB x=[-173.08,-149.74], z=[-331.63,-308.22])
    # Ordered CCW in (x, z): N -> W (Rue du Grand-Pont!) -> SW chamfer -> S -> E
    raw_poly = [
        (-155.99, -330.91),   # NE corner
        (-161.43, -331.38),   # N mid
        (-171.98, -328.89),   # NW corner
        (-173.08, -310.58),   # SW corner (Rue du Grand-Pont west front: 18.34m!)
        (-171.19, -308.48),   # SW chamfer corner
        (-162.18, -308.92),   # S mid
        (-149.74, -313.92),   # SE corner
        (-151.63, -323.02),   # E mid
    ]
    # Inset main masonry walls by 0.62 m so ALL cornices, Corinthian columns, broken pediment,
    # sills, and hipped roof eaves stay STRICTLY inside bid=615's exact RCGA footprint!
    wall_poly = _inset_poly(raw_poly, 0.62)
    eave_poly = _inset_poly(raw_poly, 0.14)   # generous Valaisan eaves overhang still inside bid=615!
    plinth_poly = _inset_poly(raw_poly, 0.48) # stone plinth slightly proud of limewash
    ctr = _poly_centroid(wall_poly)

    # Elevations (glTF Y, meters)
    y_base = 30.00      # grounded cleanly below swisstopo gy=30.32 & street 37.04
    y_plinth = 40.65    # ground-floor dressed limestone rusticated plinth top (~3.5m above west street)
    y_f1_top = 44.55    # Piano Nobile top string course
    y_f2_top = 48.20    # 2nd floor top string course
    y_eave = 51.60      # Main cornice & roof eaves (~14.4m above west street)
    y_ridge = 55.65     # Steep Valaisan lauze hipped roof ridge

    # 1. Grounded dressed-stone base & rusticated ground-floor plinth
    mb.add_prism(plinth_poly, y_base, y_plinth, "plinth", uv_scale=0.22)
    # Main limewash Renaissance facade body
    mb.add_prism(wall_poly, y_plinth, y_eave, "limewash", uv_scale=0.18)

    # 2. Horizontal limestone belt courses & dentiled eaves cornice
    course_poly = _inset_poly(raw_poly, 0.45)
    mb.add_prism(course_poly, y_plinth - 0.10, y_plinth + 0.16, "limestone", uv_scale=0.28)
    mb.add_prism(course_poly, y_f1_top - 0.08, y_f1_top + 0.12, "limestone", uv_scale=0.28)
    mb.add_prism(course_poly, y_f2_top - 0.07, y_f2_top + 0.10, "limestone", uv_scale=0.28)
    # Stepped classical eaves cornice
    mb.add_prism(_inset_poly(raw_poly, 0.40), y_eave - 0.55, y_eave - 0.28, "limestone", uv_scale=0.28)
    mb.add_prism(_inset_poly(raw_poly, 0.24), y_eave - 0.28, y_eave + 0.04, "limestone", uv_scale=0.28)
    mb.add_prism(eave_poly, y_eave + 0.04, y_eave + 0.18, "copper_trim", uv_scale=0.28)

    # 3. Rusticated corner limestone quoins at every corner
    for i, (cx, cz) in enumerate(wall_poly):
        prev_p = wall_poly[(i - 1) % len(wall_poly)]
        next_p = wall_poly[(i + 1) % len(wall_poly)]
        t_dir = (next_p[0] - prev_p[0], next_p[1] - prev_p[1])
        tl = math.hypot(*t_dir)
        u = (t_dir[0] / tl, 0.0, t_dir[1] / tl)
        v = (-t_dir[1] / tl, 0.0, t_dir[0] / tl)
        # Alternating long-short rusticated ashlar blocks up corner
        y_q = y_plinth + 0.25
        toggle = False
        while y_q < y_eave - 0.65:
            q_len = 0.88 if toggle else 0.58
            mb.add_oriented_box((cx, y_q + 0.22, cz), u, v, q_len, 0.42, 0.66, "limestone")
            y_q += 0.48
            toggle = not toggle

    # 4. Steep Valaisan lauze hipped roof (slight concave bellcast skirt -> flat central crown)
    mid_roof_poly = _inset_poly(raw_poly, 2.35)
    top_roof_poly = _inset_poly(raw_poly, 6.20)
    mb.add_tapered_prism(eave_poly, y_eave + 0.12, mid_roof_poly, y_eave + 2.05, "lauze_roof", uv_scale=0.28)
    mb.add_tapered_prism(mid_roof_poly, y_eave + 2.05, top_roof_poly, y_ridge, "lauze_roof", uv_scale=0.28)
    # Copper crest rail around top plateau
    mb.add_prism(_inset_poly(top_roof_poly, -0.06), y_ridge - 0.02, y_ridge + 0.16, "copper_trim")

    # 5. Facade Windows & Hero Portals across all walls!
    n_w = len(wall_poly)
    for i in range(n_w):
        p0 = wall_poly[i]
        p1 = wall_poly[(i + 1) % n_w]
        edge_len = math.hypot(p1[0] - p0[0], p1[1] - p0[1])
        if edge_len < 3.5:
            continue
        t_dir = ((p1[0] - p0[0]) / edge_len, (p1[1] - p0[1]) / edge_len)
        out_n = _edge_outward_nrm_2d(p0, p1, ctr)

        is_west_main = (i == 2)   # Rue du Grand-Pont principal Renaissance facade! (~18.3m)
        is_north_sec = (i == 1)   # Secondary North facade (Justice doorway)
        if edge_len > 14.0:
            ts = [0.16, 0.33, 0.50, 0.67, 0.84]
        elif edge_len > 9.0:
            ts = [0.22, 0.50, 0.78]
        elif edge_len > 6.5:
            ts = [0.30, 0.70]
        else:
            ts = [0.50]

        for bi, t in enumerate(ts):
            wx, wz = _point_on_edge(p0, p1, t)
            is_center = (is_west_main and bi == 2) or (is_north_sec and len(ts) == 3 and bi == 1)

            # Piano Nobile (1st upper floor: tallest hero windows with pediments!)
            ped = "broken" if is_center else ("tri" if bi % 2 == 0 else "flat")
            mb_balcony = is_west_main and bi in (1, 2, 3)
            _add_facade_window(mb, wx, 42.55, wz, t_dir, out_n, 1.32, 2.25,
                               pediment=ped if (is_west_main or edge_len > 8.0) else "flat",
                               shutters=not is_center, balcony=mb_balcony)
            # 2nd Floor
            _add_facade_window(mb, wx, 46.32, wz, t_dir, out_n, 1.24, 1.90,
                               pediment="flat", shutters=True, balcony=False)
            # 3rd Floor / Attic mezzanine (smaller square Renaissance windows)
            _add_facade_window(mb, wx, 49.68, wz, t_dir, out_n, 1.10, 1.25,
                               pediment="none", shutters=True, balcony=False)

            # Ground floor windows sit on plinth_poly (+0.14m proud of wall_poly! skip bay where portal lives)
            if is_center and is_west_main:
                continue
            if is_north_sec and abs(t - 0.50) < 0.15:
                continue
            _add_facade_window(mb, wx + out_n[0] * 0.14, 39.25, wz + out_n[1] * 0.14, t_dir, out_n, 1.18, 1.55,
                               pediment="none", shutters=False, balcony=False)

        # 6. Dormer windows (lucarnes) rising from steep lauze roof on main facades
        if edge_len > 7.5:
            d_ts = [0.28, 0.72] if edge_len > 12.0 else [0.50]
            ep0, ep1 = eave_poly[i], eave_poly[(i + 1) % n_w]
            for dt in d_ts:
                dx, dz = _point_on_edge(ep0, ep1, dt)
                # Push dormer inward onto roof slope
                dcx = dx - out_n[0] * 1.45
                dcz = dz - out_n[1] * 1.45
                u = (t_dir[0], 0.0, t_dir[1])
                v = (out_n[0], 0.0, out_n[1])
                mb.add_oriented_box((dcx, y_eave + 1.45, dcz), u, v, 1.38, 1.72, 1.55, "limestone")
                mb.add_oriented_box(v_add((dcx, y_eave + 1.40, dcz), v_scale(v, 0.79)), u, v, 0.86, 1.12, 0.06, "glass")
                # Steep mini slate gable cap on dormer
                mb.add_oriented_box((dcx, y_eave + 2.40, dcz), u, v, 1.62, 0.24, 1.82, "lauze_roof")
                mb.add_oriented_box((dcx, y_eave + 2.66, dcz), u, v, 1.10, 0.36, 1.68, "lauze_roof")
                mb.add_oriented_box((dcx, y_eave + 2.94, dcz), u, v, 0.42, 0.26, 1.52, "copper_trim")

        # 7. GRAND RENAISSANCE WEST PORTAL (Rue du Grand-Pont: Judgment of Solomon + Corinthian columns + broken pediment + Valais crest!)
        if is_west_main:
            px, pz = _point_on_edge(p0, p1, 0.50)
            u = (t_dir[0], 0.0, t_dir[1])
            v = (out_n[0], 0.0, out_n[1])
            y_st = 37.18

            # Grounded limestone entrance steps + flanking cheek walls descending to -2.0 m below door sill
            # (strictly inside bid=615 RCGA AABB & clear of neighbor bid=1178)
            y_sill = y_st + 0.43
            y_step_bot = y_sill - 2.00
            y_step_top = y_sill + 0.04
            n_steps = 11
            step_h = (y_step_top - y_step_bot) / n_steps
            for si in range(n_steps):
                # si=0 is lowest step (widest projection 0.96m), si=n_steps-1 is top sill threshold (0.36m)
                sd = 0.96 - si * 0.06
                sy = y_step_bot + (si + 0.5) * step_h
                mb.add_oriented_box(v_add((px, sy, pz), v_scale(v, sd * 0.5)), u, v, 2.58, step_h, sd, "limestone")
            # Stepped dressed-limestone cheek walls under the Corinthian column pedestals
            for sgn in (-1.0, 1.0):
                cw_xz = v_add((px, 0.0, pz), v_scale(u, sgn * 1.52))
                # Upper cheek pier supporting column pedestal down to mid-flight
                mb.add_oriented_box(v_add((cw_xz[0], 0.5 * (y_step_top + (y_sill - 0.95)), cw_xz[2]), v_scale(v, 0.32)), u, v, 0.54, (y_step_top - (y_sill - 0.95)), 0.64, "limestone")
                # Lower cheek wall descending to -2.0m below sill
                mb.add_oriented_box(v_add((cw_xz[0], 0.5 * ((y_sill - 0.95) + y_step_bot), cw_xz[2]), v_scale(v, 0.49)), u, v, 0.54, ((y_sill - 0.95) - y_step_bot) + 0.08, 0.98, "limestone")

            # Carved walnut double doors proud of plinth_poly (+0.14m outward from wall_poly)!
            door_c = v_add((px, y_st + 1.88, pz), v_scale(v, 0.21))
            mb.add_oriented_box(door_c, u, v, 2.15, 2.90, 0.10, "door_oak", uv_scale=0.35)
            # Surround jamb pilasters & lintel inscription tablet
            for sgn in (-1.0, 1.0):
                mb.add_oriented_box(v_add(v_add((px, y_st + 1.92, pz), v_scale(u, sgn * 1.24)), v_scale(v, 0.24)), u, v, 0.34, 3.05, 0.26, "limestone")
            mb.add_oriented_box(v_add((px, y_st + 3.58, pz), v_scale(v, 0.26)), u, v, 3.15, 0.42, 0.30, "limestone")

            # Paired fluted Corinthian columns on pedestals flanking the portal!
            for sgn in (-1.0, 1.0):
                col_xz = v_add((px, 0.0, pz), v_add(v_scale(u, sgn * 1.56), v_scale(v, 0.32)))
                # Tall plinth pedestal
                mb.add_oriented_box((col_xz[0], y_st + 0.82, col_xz[2]), u, v, 0.58, 0.88, 0.50, "limestone")
                # Column shaft (12-sided fluted look)
                mb.add_cylinder(col_xz[0], col_xz[2], y_st + 1.26, y_st + 3.60, 0.22, 0.19, 12, "limestone")
                # Gilded/carved Corinthian capital
                mb.add_cylinder(col_xz[0], col_xz[2], y_st + 3.56, y_st + 3.84, 0.20, 0.28, 12, "gold_leaf")
                mb.add_oriented_box((col_xz[0], y_st + 3.90, col_xz[2]), u, v, 0.62, 0.16, 0.56, "limestone")

            # Entablature beam over columns
            mb.add_oriented_box(v_add((px, y_st + 4.18, pz), v_scale(v, 0.28)), u, v, 4.10, 0.42, 0.52, "limestone")
            mb.add_oriented_box(v_add((px, y_st + 4.46, pz), v_scale(v, 0.32)), u, v, 4.35, 0.16, 0.60, "limestone")

            # Famous Sion BROKEN TRIANGULAR PEDIMENT crowning the portal
            for sgn in (-1.0, 1.0):
                p_b = v_add(v_add((px, y_st + 4.54, pz), v_scale(u, sgn * 2.02)), v_scale(v, 0.26))
                p_e = v_add(v_add((px, y_st + 5.26, pz), v_scale(u, sgn * 0.62)), v_scale(v, 0.26))
                vf = v_scale(v, 0.26)
                vb = v_scale(v, -0.22)
                th = (0.0, 0.24, 0.0)
                pts = [
                    v_add(p_b, vb), v_add(p_e, vb), v_add(v_add(p_e, th), vb), v_add(v_add(p_b, th), vb),
                    v_add(p_b, vf), v_add(p_e, vf), v_add(v_add(p_e, th), vf), v_add(v_add(p_b, th), vf),
                ]
                faces = [[3, 2, 1, 0], [4, 5, 6, 7], [0, 1, 5, 4], [1, 2, 6, 5], [2, 3, 7, 6], [3, 0, 4, 7]]
                mb.add_closed_polyhedron(pts, faces, "limestone")

            # Ornate Valais/Sion Heraldic Crest mounted in the broken pediment gap! (OUTWARD single-sided quad!)
            crest_backing = v_add((px, y_st + 5.05, pz), v_scale(v, 0.22))
            mb.add_oriented_box(crest_backing, u, v, 1.04, 1.24, 0.14, "gold_leaf")
            mb.add_graphic_quad(
                "hdv_valais_crest_west",
                v_add((px, y_st + 5.05, pz), v_scale(v, 0.305)),
                v, 0.94, 1.14, "valais_crest",
            )

        # Secondary North Portal (Justice doorway, proud of plinth_poly +0.14m!)
        if is_north_sec:
            px, pz = _point_on_edge(p0, p1, 0.50)
            u = (t_dir[0], 0.0, t_dir[1])
            v = (out_n[0], 0.0, out_n[1])
            y_st = 38.20
            mb.add_oriented_box(v_add((px, y_st + 1.45, pz), v_scale(v, 0.21)), u, v, 1.68, 2.55, 0.10, "door_oak")
            mb.add_oriented_box(v_add((px, y_st + 2.86, pz), v_scale(v, 0.24)), u, v, 2.38, 0.34, 0.24, "limestone")
            mb.add_oriented_box(v_add((px, y_st + 3.16, pz), v_scale(v, 0.28)), u, v, 2.65, 0.16, 0.32, "limestone")

    # 8. Tall dressed limestone chimneys on east/south roof slopes
    for ch_pos in [(-154.6, -316.8), (-157.8, -327.0)]:
        mb.add_oriented_box((ch_pos[0], y_ridge - 0.10, ch_pos[1]), (1, 0, 0), (0, 0, 1), 0.95, 2.75, 0.95, "limestone")
        mb.add_oriented_box((ch_pos[0], y_ridge + 1.32, ch_pos[1]), (1, 0, 0), (0, 0, 1), 1.18, 0.18, 1.18, "limestone")
        mb.add_oriented_box((ch_pos[0], y_ridge + 1.54, ch_pos[1]), (1, 0, 0), (0, 0, 1), 0.82, 0.28, 0.82, "copper_trim")

    # 9. ICONIC CLOCK / BELFRY TOWER (with Astronomical Clock + Octagonal Belfry + Cupola + Gilded Weathervane!)
    # Aligned with Rue du Grand-Pont west facade! Compute west facade frame:
    wp0, wp1 = wall_poly[2], wall_poly[3]
    wt = v_norm((wp1[0] - wp0[0], 0.0, wp1[1] - wp0[1]))
    wn = _edge_outward_nrm_2d(wp0, wp1, ctr)
    w_out = (wn[0], 0.0, wn[1])  # ~West (-X) facing Rue du Grand-Pont!
    # Tower center pushed slightly toward Rue du Grand-Pont center, strictly inside roof hull!
    w_mid = _point_on_edge(wp0, wp1, 0.50)
    tx = w_mid[0] - wn[0] * 5.60
    tz = w_mid[1] - wn[1] * 5.60
    # Lower square dressed-stone & limewash clock chamber (5.0 x 5.0 m)
    y_tbase = y_eave + 0.50
    y_tclock_bot = y_ridge - 0.30
    y_tclock_top = 59.80
    tw = 4.90
    mb.add_oriented_box((tx, (y_tbase + y_tclock_top) * 0.5, tz), wt, w_out, tw, y_tclock_top - y_tbase, tw, "limewash")
    # Dressed limestone corner pilasters & cornice molding on clock chamber
    for su in (-1.0, 1.0):
        for sv in (-1.0, 1.0):
            pc = v_add((tx, (y_tclock_bot + y_tclock_top) * 0.5, tz),
                       v_add(v_scale(wt, su * (tw * 0.5 - 0.14)), v_scale(w_out, sv * (tw * 0.5 - 0.14))))
            mb.add_oriented_box(pc, wt, w_out, 0.44, y_tclock_top - y_tclock_bot, 0.44, "limestone")
    mb.add_oriented_box((tx, y_tclock_top + 0.12, tz), wt, w_out, tw + 0.55, 0.28, tw + 0.55, "limestone")
    mb.add_oriented_box((tx, y_tclock_top + 0.34, tz), wt, w_out, tw + 0.72, 0.16, tw + 0.72, "copper_trim")

    # PRINCIPAL ASTRONOMICAL CLOCK DIAL facing WEST (Rue du Grand-Pont)!
    # Single-sided outward graphic quad!
    face_dist = tw * 0.5 + 0.08
    mb.add_oriented_box(v_add((tx, 57.95, tz), v_scale(w_out, face_dist - 0.03)), wt, w_out, 2.55, 2.55, 0.06, "gold_leaf")
    mb.add_graphic_quad(
        "hdv_astro_clock_west",
        v_add((tx, 57.95, tz), v_scale(w_out, face_dist + 0.015)),
        w_out, 2.38, 2.38, "astro_clock",
    )
    # Twin lower astronomical sub-dials (planetary wheel + lunar phase orb!) beneath main clock!
    for side_sgn, label_s in [(-1.0, "hdv_lunar_subdial_left"), (1.0, "hdv_lunar_subdial_right")]:
        sc = v_add(v_add((tx, 56.18, tz), v_scale(wt, side_sgn * 0.85)), v_scale(w_out, face_dist + 0.015))
        mb.add_oriented_box(v_sub(sc, v_scale(w_out, 0.045)), wt, w_out, 0.94, 0.94, 0.06, "gold_leaf")
        mb.add_graphic_quad(label_s, sc, w_out, 0.84, 0.84, "lunar_dial")

    # Classic Black & Crimson 12-hour Lateral Clock Dials on North, South, and East tower faces!
    for label_d, dir_v in [
        ("hdv_side_clock_east", v_scale(w_out, -1.0)),
        ("hdv_side_clock_north", v_scale(wt, -1.0)),
        ("hdv_side_clock_south", wt),
    ]:
        dc = v_add((tx, 57.95, tz), v_scale(dir_v, face_dist + 0.015))
        du = v_norm(v_cross((0, 1, 0), dir_v))
        mb.add_oriented_box(v_sub(dc, v_scale(dir_v, 0.045)), du, dir_v, 2.15, 2.15, 0.06, "gold_leaf")
        mb.add_graphic_quad(label_d, dc, dir_v, 2.00, 2.00, "side_clock")

    # OCTAGONAL STONE & TIMBER BELFRY STAGE (signature skyline silhouette!)
    y_oct_bot = y_tclock_top + 0.40
    y_oct_top = 62.95
    mb.add_cylinder(tx, tz, y_oct_bot, y_oct_bot + 0.55, 2.42, 2.30, 8, "limestone", rot_rad=math.pi / 8.0)
    # Recessed dark bell chamber core
    mb.add_cylinder(tx, tz, y_oct_bot + 0.55, y_oct_top - 0.35, 1.55, 1.55, 8, "belfry_dark", rot_rad=math.pi / 8.0)
    # 8 limestone corner piers creating arched bell openings around octagon
    for oi in range(8):
        oa = oi * math.pi / 4.0 + math.pi / 8.0
        px_o = tx + math.cos(oa) * 1.98
        pz_o = tz + math.sin(oa) * 1.98
        ou = (-math.sin(oa), 0.0, math.cos(oa))
        ov = (math.cos(oa), 0.0, math.sin(oa))
        mb.add_oriented_box((px_o, (y_oct_bot + 0.55 + y_oct_top - 0.35) * 0.5, pz_o), ou, ov, 0.46, y_oct_top - y_oct_bot - 0.90, 0.46, "limestone")
    # Small bronze bell visible inside opening
    mb.add_cylinder(tx, tz, y_oct_bot + 1.00, y_oct_bot + 2.05, 0.85, 0.42, 10, "gold_leaf")
    # Octagonal projecting eaves cornice
    mb.add_cylinder(tx, tz, y_oct_top - 0.35, y_oct_top + 0.05, 2.26, 2.44, 8, "limestone", rot_rad=math.pi / 8.0)

    # Steep Octagonal Lauze Bell-Cast Cupola Spire!
    mb.add_cylinder(tx, tz, y_oct_top + 0.02, y_oct_top + 1.35, 2.52, 1.48, 8, "lauze_roof", rot_rad=math.pi / 8.0, uv_scale=0.35)
    mb.add_cylinder(tx, tz, y_oct_top + 1.35, y_oct_top + 3.05, 1.48, 0.48, 8, "lauze_roof", rot_rad=math.pi / 8.0, uv_scale=0.35)
    mb.add_cylinder(tx, tz, y_oct_top + 3.05, y_oct_top + 4.15, 0.48, 0.08, 8, "copper_trim", rot_rad=math.pi / 8.0)
    # Gilded Orb Finial & Wrought-Iron Weathervane
    y_fin = y_oct_top + 4.15
    mb.add_cylinder(tx, tz, y_fin, y_fin + 0.46, 0.24, 0.24, 10, "gold_leaf")
    mb.add_cylinder(tx, tz, y_fin + 0.44, y_fin + 1.65, 0.04, 0.03, 6, "iron_dark")
    # Weathervane banner flag pointing east-west
    mb.add_oriented_box((tx + 0.34, y_fin + 1.30, tz), (1, 0, 0), (0, 0, 1), 0.72, 0.36, 0.03, "gold_leaf")
    mb.add_oriented_box((tx - 0.22, y_fin + 1.30, tz), (1, 0, 0), (0, 0, 1), 0.34, 0.05, 0.03, "gold_leaf")

    return mb.finish()


# ---------------------------------------------------------------------------
# LANDMARK 2: Tour des Sorciers (bid=17)
# ---------------------------------------------------------------------------

def build_tour_des_sorciers(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    mb = MeshBuilder("tour_des_sorciers", mats, SORC_ORIGIN)

    # Exact swisstopo bid=17 orientation & footprint:
    #   MRR base/mid: 11.15m x 4.62m @ 31.38deg CCW from +X to -Z, center (-32.17, -348.56)
    #   MRR top:      11.99m x 5.46m @ 31.38deg
    # Keep shaft & eaves STRICTLY inside bid=17's exact AABB X=[-36.40,-26.06], Z=[-353.58,-343.35]
    # and clear of bid=1408 (east curtain wall) & bid=1860 (north retaining wall)!
    cx, cz = -31.23, -348.46
    ang = math.radians(31.38)
    ux, uz = math.cos(ang), -math.sin(ang)   # long axis along Valere west ridge
    vx, vz = math.sin(ang), math.cos(ang)    # short axis perpendicular to ridge
    u_ax = (ux, 0.0, uz)
    v_ax = (vx, 0.0, vz)

    def rect_xz(half_u: float, half_v: float, cu: float = 0.0, cv: float = 0.0) -> list[tuple[float, float]]:
        pts = []
        for su, sv in [(-1, -1), (1, -1), (1, 1), (-1, 1)]:
            uu = cu + su * half_u
            vv = cv + sv * half_v
            pts.append((cx + uu * ux + vv * vx, cz + uu * uz + vv * vz))
        return pts

    # Elevations (glTF Y, meters)
    # Grounded cleanly to y=69.5m (-8.6m to -13.9m below steep ridge DTM 78.1..83.4m, well below swisstopo gy=70.46m!)
    y_base = 69.50
    y_batter_top = 84.50     # battered Valais schist base rises flush past highest ridge rock (~83.4m)
    y_corbel_bot = 91.50     # start of stepped stone machicolation corbels
    y_hoard_bot = 92.15      # cantilevered timber-and-stone hoarding floor
    y_eave = 93.85           # steep lauze pyramidal/hipped roof eave
    y_ridge = 97.40          # peak matching swisstopo ry=96.71m + ridge finial!

    # Strictly inside bid=17 exact AABB (max |x - cx| = 5.16m, max |z - cz| = 5.11m):
    # At 31.38 deg, half_u=4.48, half_v=2.28 -> max |dx| = 4.48*0.854+2.28*0.521 = 5.01m <= 5.16m!
    #                                         max |dz| = 4.48*0.521+2.28*0.854 = 4.28m <= 5.11m!
    base_poly = rect_xz(4.12, 1.92)
    shaft_poly = rect_xz(3.86, 1.74)
    hoard_poly = rect_xz(4.30, 2.12)   # cantilevered +0.44m machicolated hoarding
    eave_poly = rect_xz(4.48, 2.28)    # overhanging dark lauze slate eaves

    # 1. Massive battered Valais schist stone base (grounded deep into ridge!)
    mb.add_tapered_prism(base_poly, y_base, shaft_poly, y_batter_top, "schist", uv_scale=0.22)
    # Thin horizontal stone string course / glacis capping the batter
    mb.add_prism(rect_xz(3.98, 1.84), y_batter_top - 0.14, y_batter_top + 0.18, "quoin_stone", uv_scale=0.28)

    # 2. Vertical rough-hewn schist keep shaft
    mb.add_prism(shaft_poly, y_batter_top + 0.10, y_corbel_bot + 0.12, "schist", uv_scale=0.22)

    # 3. Heavy rusticated dressed-stone corner quoins on all 4 vertical edges
    for su in (-1.0, 1.0):
        for sv in (-1.0, 1.0):
            qc_x = cx + su * 3.82 * ux + sv * 1.70 * vx
            qc_z = cz + su * 3.82 * uz + sv * 1.70 * vz
            yq = y_batter_top + 0.30
            tog = False
            while yq < y_corbel_bot - 0.40:
                ql = 0.72 if tog else 0.48
                mb.add_oriented_box((qc_x, yq + 0.22, qc_z), u_ax, v_ax, ql, 0.44, 0.56 if not tog else 0.44, "quoin_stone")
                yq += 0.50
                tog = not tog

    # 4. Deep recessed medieval arrow slits (meurtrieres) on all 4 facades
    def add_arrow_slit(u_pos: float, v_pos: float, y_c: float, face_u, face_v, slit_h: float = 1.65):
        sc = (cx + u_pos * ux + v_pos * vx, y_c, cz + u_pos * uz + v_pos * vz)
        mb.add_oriented_box(v_add(sc, v_scale(face_v, 0.05)), face_u, face_v, 0.52, slit_h + 0.36, 0.14, "quoin_stone")
        mb.add_oriented_box(v_add(sc, v_scale(face_v, 0.10)), face_u, face_v, 0.14, slit_h, 0.06, "slit_dark")
        mb.add_oriented_box(v_add(sc, v_scale(face_v, 0.10)), face_u, face_v, 0.32, 0.11, 0.06, "slit_dark")

    # Long faces (N-W & S-E flanks facing town and ridge drop)
    for sv in (-1.0, 1.0):
        fn = v_scale(v_ax, sv)
        for u_off in (-2.25, 0.0, 2.25):
            add_arrow_slit(u_off, sv * 1.74, 86.7, u_ax, fn, 1.55)
            add_arrow_slit(u_off, sv * 1.74, 89.8, u_ax, fn, 1.35)
    # Narrow end faces (SW ridge & NE rampart abutment)
    for su in (-1.0, 1.0):
        fn = v_scale(u_ax, su)
        add_arrow_slit(su * 3.86, 0.0, 88.2, v_ax, fn, 1.60)
        if su > 0:
            dc = (cx + 3.87 * ux, 84.95, cz + 3.87 * uz)
            mb.add_oriented_box(v_add(dc, v_scale(u_ax, 0.06)), v_ax, u_ax, 1.25, 2.15, 0.16, "quoin_stone")
            mb.add_oriented_box(v_add(dc, v_scale(u_ax, 0.12)), v_ax, u_ax, 0.88, 1.85, 0.06, "timber")

    # 5. Stepped Carved Stone Machicolation Corbels (all 4 sides!)
    for sv in (-1.0, 1.0):
        fn = v_scale(v_ax, sv)
        for i in range(7):
            u_off = -3.00 + i * 1.00
            for step_i, (sy, depth) in enumerate([(91.55, 0.24), (91.78, 0.40), (92.01, 0.52)]):
                cc = (cx + u_off * ux + sv * (1.74 + depth * 0.42) * vx, sy,
                      cz + u_off * uz + sv * (1.74 + depth * 0.42) * vz)
                mb.add_oriented_box(cc, u_ax, fn, 0.26, 0.23, depth, "quoin_stone")
    for su in (-1.0, 1.0):
        fn = v_scale(u_ax, su)
        for i in range(4):
            v_off = -1.20 + i * 0.80
            for step_i, (sy, depth) in enumerate([(91.55, 0.24), (91.78, 0.40), (92.01, 0.52)]):
                cc = (cx + su * (3.86 + depth * 0.42) * ux + v_off * vx, sy,
                      cz + su * (3.86 + depth * 0.42) * uz + v_off * vz)
                mb.add_oriented_box(cc, v_ax, fn, 0.26, 0.23, depth, "quoin_stone")

    # 6. Cantilevered Timber-and-Stone Machicolated Hoarding (hourdage)
    mb.add_prism(hoard_poly, y_hoard_bot - 0.08, y_hoard_bot + 0.50, "schist", uv_scale=0.30)
    mb.add_prism(rect_xz(4.32, 2.14), y_hoard_bot + 0.50, y_hoard_bot + 0.68, "timber", uv_scale=0.40)
    mb.add_prism(rect_xz(4.24, 2.06), y_hoard_bot + 0.68, y_eave - 0.22, "timber", uv_scale=0.32)
    mb.add_prism(rect_xz(4.32, 2.14), y_eave - 0.22, y_eave + 0.02, "timber", uv_scale=0.40)
    for sv in (-1.0, 1.0):
        fn = v_scale(v_ax, sv)
        for u_off in (-2.7, -1.35, 0.0, 1.35, 2.7):
            lc = (cx + u_off * ux + sv * 2.10 * vx, y_hoard_bot + 1.12,
                  cz + u_off * uz + sv * 2.10 * vz)
            mb.add_oriented_box(lc, u_ax, fn, 0.68, 0.52, 0.12, "slit_dark")
            bc = (cx + u_off * ux + sv * 1.92 * vx, y_hoard_bot - 0.35,
                  cz + u_off * uz + sv * 1.92 * vz)
            mb.add_oriented_box(bc, u_ax, fn, 0.18, 0.78, 0.34, "timber")
    for su in (-1.0, 1.0):
        fn = v_scale(u_ax, su)
        for v_off in (-0.88, 0.88):
            lc = (cx + su * 4.28 * ux + v_off * vx, y_hoard_bot + 1.12,
                  cz + su * 4.28 * uz + v_off * vz)
            mb.add_oriented_box(lc, v_ax, fn, 0.62, 0.52, 0.12, "slit_dark")

    # 7. Steep Dark Valaisan Lauze Hipped-Pyramidal Roof + Finials
    ridge_poly = rect_xz(1.85, 0.12)
    mb.add_tapered_prism(eave_poly, y_eave - 0.04, ridge_poly, y_ridge, "lauze_roof", uv_scale=0.30)
    mb.add_oriented_box((cx, y_ridge + 0.08, cz), u_ax, v_ax, 3.84, 0.22, 0.30, "iron_dark")
    for sv in (-1.0, 1.0):
        fn = v_scale(v_ax, sv)
        dc = (cx + sv * 1.25 * vx, y_eave + 1.45, cz + sv * 1.25 * vz)
        mb.add_oriented_box(dc, u_ax, fn, 1.02, 0.92, 0.92, "timber")
        mb.add_oriented_box(v_add(dc, v_scale(fn, 0.47)), u_ax, fn, 0.58, 0.54, 0.06, "slit_dark")
        mb.add_oriented_box(v_add(dc, (0, 0.54, 0)), u_ax, fn, 1.18, 0.18, 1.10, "lauze_roof")
    for su in (-1.0, 1.0):
        fx = cx + su * 1.85 * ux
        fz = cz + su * 1.85 * uz
        mb.add_cylinder(fx, fz, y_ridge + 0.08, y_ridge + 1.18, 0.045, 0.025, 6, "iron_dark")
        mb.add_cylinder(fx, fz, y_ridge + 0.55, y_ridge + 0.78, 0.11, 0.11, 8, "gold_finial")
        if su > 0:
            mb.add_oriented_box((fx + 0.26 * ux, y_ridge + 0.98, fz + 0.26 * uz), u_ax, v_ax, 0.56, 0.28, 0.03, "iron_dark")

    return mb.finish()


# ---------------------------------------------------------------------------
# Strict Footprint Containment & Neighbor 3D AABB Clearance Assertion
# ---------------------------------------------------------------------------

def verify_glb_and_neighbors(glb_path: Path, origin: tuple[float, float, float],
                             target_bid: int, map_dir: Path, max_bytes: int | None = None):
    raw = glb_path.read_bytes()
    sz = len(raw)
    magic, ver, length = struct.unpack_from("<4sII", raw, 0)
    assert magic == b"glTF" and ver == 2 and length == sz
    json_len, json_type = struct.unpack_from("<II", raw, 12)
    assert json_type == 0x4E4F534A
    doc = json.loads(raw[20:20 + json_len].decode("utf-8"))
    bin_off = 20 + json_len + 8
    bin_data = raw[bin_off:]

    # 1. Zero Draco/meshopt/KTX2 extensions
    exts = set(doc.get("extensionsUsed", [])) | set(doc.get("extensionsRequired", []))
    forbidden = {"KHR_draco_mesh_compression", "EXT_meshopt_compression", "KHR_texture_basisu"}
    assert not (exts & forbidden), f"Forbidden extensions in {glb_path.name}: {exts & forbidden}"

    # 2. Verify doubleSided == false on ALL materials
    for mat in doc.get("materials", []):
        assert mat.get("doubleSided", False) is False, f"Material {mat.get('name')} has doubleSided=True!"

    # 3. Verify embedded JPEG images only (and guard against blank solid-black textures!)
    for img in doc.get("images", []):
        assert img.get("mimeType") == "image/jpeg", f"Non-JPEG image in {glb_path.name}: {img.get('mimeType')}"
        assert "bufferView" in img and "uri" not in img, f"Non-embedded image in {glb_path.name}"
        if img.get("name", "").endswith("_albedo"):
            bvl = doc["bufferViews"][img["bufferView"]]["byteLength"]
            assert bvl > 1800, f"Suspiciously blank albedo JPEG {img.get('name')}: {bvl} bytes!"

    # 4. Extract ALL world-space vertices & triangle count
    tris = 0
    all_verts = []
    for mesh in doc.get("meshes", []):
        for prim in mesh.get("primitives", []):
            acc_i = doc["accessors"][prim["indices"]]
            tris += acc_i["count"] // 3
            acc_p = doc["accessors"][prim["attributes"]["POSITION"]]
            bv = doc["bufferViews"][acc_p["bufferView"]]
            start = bv.get("byteOffset", 0) + acc_p.get("byteOffset", 0)
            arr = np.frombuffer(bin_data, dtype="<f4", count=acc_p["count"] * 3, offset=start).reshape(-1, 3)
            all_verts.append(arr + np.array(origin, dtype=np.float32)[None, :])
    verts_w = np.vstack(all_verts)

    # 5. Load buildings_cga.bin + exact city_7_6.rcga neighbor polygons
    braw = (map_dir / "buildings_cga.bin").read_bytes()
    _, _, bc, zc, _, _, _, _, _ = struct.unpack_from("<4sIIIIf32sII", braw, 0)
    body = zlib.decompress(braw[64:])
    target_box = None
    nbrs = []
    for i in range(bc):
        rec = struct.unpack_from("<HBBBBBBII3f3fffQIHH", body, i * 64)
        bid, tx, tz, _, _, _, _, _, _, minx, miny, minz, maxx, maxy, maxz, gy, ry, _, noff, nlen, _ = rec
        if bid == target_bid:
            target_box = (minx, miny, minz, maxx, maxy, maxz)
        else:
            nbrs.append((bid, tx, tz, minx, miny, minz, maxx, maxy, maxz))
    assert target_box is not None

    # Check horizontal footprint containment inside target_bid's exact AABB
    t_minx, t_miny, t_minz, t_maxx, t_maxy, t_maxz = target_box
    out_x = int(((verts_w[:, 0] < t_minx - 0.01) | (verts_w[:, 0] > t_maxx + 0.01)).sum())
    out_z = int(((verts_w[:, 2] < t_minz - 0.01) | (verts_w[:, 2] > t_maxz + 0.01)).sum())

    # Decode city_7_6.rcga exact triangles/vertices for every close neighbor
    rdata = (map_dir / "tiles" / "city_7_6.rcga").read_bytes()
    _, _, _, _, rb_cnt, _ = struct.unpack_from("<4sIiiII", rdata, 0)
    rp = zlib.decompress(rdata[24:])
    off = 0
    rb_hdrs = []
    ts = 0
    for _ in range(rb_cnt):
        h = struct.unpack_from("<HBB3f3fII", rp, off)
        off += 36
        rb_hdrs.append(h)
        ts += h[1]
    shs = [struct.unpack_from("<4I", rp, off + 16 * k) for k in range(ts)]
    off += 16 * ts
    sp = 0
    rcga_pts: dict[int, np.ndarray] = {}
    for h in rb_hdrs:
        bid, zcnt = h[0], h[1]
        org = np.array(h[3:6], float)
        sc = np.array(h[6:9], float)
        pts = []
        for _ in range(zcnt):
            rv, ri, cv, ci = shs[sp]
            sp += 1
            va = np.frombuffer(rp, "<i2", rv * 8, off).reshape(rv, 8)[:, :3]
            off += rv * 16 + ri * 2 + cv * 16 + ci * 2
            if rv > 0:
                pts.append(org + va.astype(float) * sc)
        if pts:
            rcga_pts[bid] = np.vstack(pts)

    # Check exact 3D neighbor clearance:
    # (a) Strict 3D AABB check for every non-enclosing neighbor (neighbors whose AABB doesn't contain target centroid)
    # (b) Nearest-vertex real 3D RCGA clearance check for EVERY neighbor whose AABB overlaps target AABB!
    tcx, tcz = 0.5 * (t_minx + t_maxx), 0.5 * (t_minz + t_maxz)
    aabb_hits = []
    min_nbr_dist = 999.0
    closest_nbr = -1
    real_mesh_hits = []
    for bid, tx, tz, minx, miny, minz, maxx, maxy, maxz in nbrs:
        if maxx < t_minx - 6.0 or minx > t_maxx + 6.0 or maxz < t_minz - 6.0 or minz > t_maxz + 6.0:
            continue
        # Does neighbor's AABB overlap our actual mesh?
        inside = (
            (verts_w[:, 0] > minx) & (verts_w[:, 0] < maxx) &
            (verts_w[:, 1] > miny) & (verts_w[:, 1] < maxy) &
            (verts_w[:, 2] > minz) & (verts_w[:, 2] < maxz)
        )
        c = int(inside.sum())
        if c > 0:
            # Diagonal block / concave cliff check against neighbor's REAL RCGA vertex cloud!
            np_all = rcga_pts.get(bid)
            if np_all is not None:
                near_n = np_all[
                    (np_all[:, 0] > t_minx - 3.0) & (np_all[:, 0] < t_maxx + 3.0) &
                    (np_all[:, 2] > t_minz - 3.0) & (np_all[:, 2] < t_maxz + 3.0) &
                    (np_all[:, 1] < float(verts_w[:, 1].max()) + 0.5) &
                    (np_all[:, 1] > float(verts_w[:, 1].min()) - 0.5)
                ]
                if len(near_n) > 0:
                    # Compute exact XZ min distance from our vertices in overlapping Y range to neighbor's real vertices
                    vy_min, vy_max = float(near_n[:, 1].min()) - 0.5, float(near_n[:, 1].max()) + 0.5
                    sub_v = verts_w[(verts_w[:, 1] >= vy_min) & (verts_w[:, 1] <= vy_max)]
                    if len(sub_v) > 0:
                        # Block-chunked distance to keep memory tiny
                        d_min = 999.0
                        for i0 in range(0, len(sub_v), 512):
                            chunk = sub_v[i0:i0 + 512]
                            dx = chunk[:, None, 0] - near_n[None, :, 0]
                            dz = chunk[:, None, 2] - near_n[None, :, 2]
                            dd = float(np.sqrt(dx * dx + dz * dz).min())
                            if dd < d_min:
                                d_min = dd
                        if d_min < 0.25:
                            real_mesh_hits.append((bid, round(d_min, 3)))
                        if d_min < min_nbr_dist:
                            min_nbr_dist = d_min
                            closest_nbr = bid
                else:
                    # No real neighbor verts within 3m! Pure diagonal AABB overhang!
                    pass
            else:
                aabb_hits.append((bid, c))
        else:
            # Also track clearance to closest non-overlapping neighbor via RCGA verts
            np_all = rcga_pts.get(bid)
            if np_all is not None:
                near_n = np_all[
                    (np_all[:, 0] > t_minx - 6.0) & (np_all[:, 0] < t_maxx + 6.0) &
                    (np_all[:, 2] > t_minz - 6.0) & (np_all[:, 2] < t_maxz + 6.0)
                ]
                if len(near_n) > 0:
                    d_min = 999.0
                    for i0 in range(0, len(verts_w), 1024):
                        chunk = verts_w[i0:i0 + 1024]
                        dx = chunk[:, None, 0] - near_n[None, :, 0]
                        dz = chunk[:, None, 2] - near_n[None, :, 2]
                        dd = float(np.sqrt(dx * dx + dz * dz).min())
                        if dd < d_min:
                            d_min = dd
                    if d_min < min_nbr_dist:
                        min_nbr_dist = d_min
                        closest_nbr = bid

    print(
        f"  [audit] {glb_path.name:26s}: {sz/1024:6.1f} KiB | {tris:5d} tris | "
        f"verts={len(verts_w):5d} | X=[{verts_w[:,0].min():.2f},{verts_w[:,0].max():.2f}] "
        f"Y=[{verts_w[:,1].min():.2f},{verts_w[:,1].max():.2f}] "
        f"Z=[{verts_w[:,2].min():.2f},{verts_w[:,2].max():.2f}] | "
        f"out_target_xz=({out_x},{out_z}) | min_nbr_xz={min_nbr_dist:.2f}m (bid={closest_nbr}) | "
        f"real_mesh_hits={real_mesh_hits} | aabb_hits={aabb_hits}"
    )
    assert out_x == 0 and out_z == 0, f"{glb_path.name} exceeded bid={target_bid} RCGA XZ AABB! ({out_x}, {out_z})"
    assert not aabb_hits, f"{glb_path.name} collided with non-RCGA neighbor AABBs: {aabb_hits}"
    assert not real_mesh_hits, f"{glb_path.name} encroached <0.25m on neighbor RCGA mesh: {real_mesh_hits}"
    if max_bytes is not None:
        assert sz <= max_bytes, f"{glb_path.name} exceeded byte budget: {sz} > {max_bytes}"
    return sz, tris, len(verts_w), (min_nbr_dist, closest_nbr)


# ---------------------------------------------------------------------------
# Blender Verification Render Suite (4 shots: Aerial + Street Close-ups)
# ---------------------------------------------------------------------------

def _setup_sun_and_world(scene: bpy.types.Scene):
    scene.render.engine = "CYCLES"
    scene.cycles.device = "CPU"
    scene.cycles.samples = 48
    scene.cycles.use_denoising = False
    scene.render.resolution_x = 1280
    scene.render.resolution_y = 720
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"
    scene.view_settings.exposure = 0.25

    world = bpy.data.worlds.new("SionSky")
    scene.world = world
    world.use_nodes = True
    nt = world.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputWorld")
    bg = nt.nodes.new("ShaderNodeBackground")
    sky = nt.nodes.new("ShaderNodeTexSky")
    sky.sky_type = "HOSEK_WILKIE"
    sky.sun_elevation = math.radians(32.0)
    sky.sun_rotation = math.radians(235.0)  # golden afternoon sun hitting West facade!
    sky.turbidity = 2.4
    bg.inputs["Strength"].default_value = 0.85
    nt.links.new(sky.outputs["Color"], bg.inputs["Color"])
    nt.links.new(bg.outputs["Background"], out.inputs["Surface"])

    sun = bpy.data.lights.new("Sun", type="SUN")
    sun.energy = 3.8
    sun.angle = math.radians(1.5)
    sun_obj = bpy.data.objects.new("Sun", sun)
    # Shine golden late-afternoon sun from WSW onto the principal Rue du Grand-Pont facade and ridge!
    sun_obj.rotation_euler = (math.radians(52.0), 0.0, math.radians(-68.0))
    bpy.context.collection.objects.link(sun_obj)


def _add_terrain_patch(hm: SionHeightmap, origin: tuple[float, float, float], span: float = 38.0, res: int = 36):
    ox, oy, oz = origin
    bm = bmesh.new()
    verts = []
    for iz in range(res):
        wz = oz - span + 2.0 * span * iz / (res - 1)
        row = []
        for ix in range(res):
            wx = ox - span + 2.0 * span * ix / (res - 1)
            wy = hm.sample(wx, wz)
            row.append(bm.verts.new(g2b((wx - ox, wy - oy, wz - oz))))
        verts.append(row)
    for iz in range(res - 1):
        for ix in range(res - 1):
            bm.faces.new([verts[iz][ix], verts[iz][ix + 1], verts[iz + 1][ix + 1], verts[iz + 1][ix]])
    mesh = bpy.data.meshes.new("TerrainPatch")
    bm.to_mesh(mesh)
    bm.free()
    mat = _build_flat_mat("terrain_mat", (0.36, 0.34, 0.30, 1.0), metallic=0.0, roughness=0.92)
    mesh.materials.append(mat)
    obj = bpy.data.objects.new("TerrainPatch", mesh)
    bpy.context.collection.objects.link(obj)
    return obj


def _look_at(cam_obj: bpy.types.Object, pos_gltf, tgt_gltf, origin, lens_mm: float = 32.0):
    ox, oy, oz = origin
    p = g2b((pos_gltf[0] - ox, pos_gltf[1] - oy, pos_gltf[2] - oz))
    t = g2b((tgt_gltf[0] - ox, tgt_gltf[1] - oy, tgt_gltf[2] - oz))
    cam_obj.location = p
    direction = t - p
    cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
    cam_obj.data.lens = lens_mm
    cam_obj.data.clip_end = 500.0


def render_verification_shots(render_dir: Path, map_dir: Path, out_dir: Path):
    render_dir.mkdir(parents=True, exist_ok=True)
    hm = SionHeightmap(map_dir)

    # Render Hôtel de Ville (2 shots: aerial 3/4 + street close-up of Renaissance portal & astro clock!)
    bpy.ops.wm.read_factory_settings(use_empty=True)
    _setup_sun_and_world(bpy.context.scene)
    bpy.ops.import_scene.gltf(filepath=str(out_dir / "hotel_de_ville_sion.glb"))
    _add_terrain_patch(hm, HDV_ORIGIN, span=40.0, res=32)
    cam_data = bpy.data.cameras.new("Cam")
    cam = bpy.data.objects.new("Cam", cam_data)
    bpy.context.collection.objects.link(cam)
    bpy.context.scene.camera = cam

    _look_at(cam, (-208.0, 74.0, -346.0), (-162.5, 51.5, -320.0), HDV_ORIGIN, lens_mm=30.0)
    bpy.context.scene.render.filepath = str(render_dir / "hdv_aerial.png")
    bpy.ops.render.render(write_still=True)

    _look_at(cam, (-209.0, 48.0, -322.5), (-169.5, 52.0, -319.8), HDV_ORIGIN, lens_mm=22.0)
    bpy.context.scene.render.filepath = str(render_dir / "hdv_street_closeup.png")
    bpy.ops.render.render(write_still=True)

    # Render Tour des Sorciers (2 shots: aerial ridge 3/4 + close-up of battered schist & hoarding!)
    bpy.ops.wm.read_factory_settings(use_empty=True)
    _setup_sun_and_world(bpy.context.scene)
    bpy.ops.import_scene.gltf(filepath=str(out_dir / "tour_des_sorciers.glb"))
    _add_terrain_patch(hm, SORC_ORIGIN, span=32.0, res=36)
    cam_data = bpy.data.cameras.new("Cam")
    cam = bpy.data.objects.new("Cam", cam_data)
    bpy.context.collection.objects.link(cam)
    bpy.context.scene.camera = cam

    _look_at(cam, (-58.0, 104.0, -371.0), (-31.2, 88.2, -348.5), SORC_ORIGIN, lens_mm=29.0)
    bpy.context.scene.render.filepath = str(render_dir / "sorciers_aerial.png")
    bpy.ops.render.render(write_still=True)

    _look_at(cam, (-48.5, 88.0, -329.5), (-31.2, 90.2, -348.5), SORC_ORIGIN, lens_mm=26.0)
    bpy.context.scene.render.filepath = str(render_dir / "sorciers_closeup.png")
    bpy.ops.render.render(write_still=True)
    print(f"[render] Wrote 4 verification renders to {render_dir}")


# ---------------------------------------------------------------------------
# Placements JSON Builder
# ---------------------------------------------------------------------------

def build_placements(hdv_sz: int, hdv_tris: int, sorc_sz: int, sorc_tris: int) -> dict:
    return {
        "landmark": "hotel_de_ville_and_tour_des_sorciers",
        "kit": "landmarks/hotel_de_ville",
        "coordinate_space": "sion_gltf_yup_meters",
        "replaces_cga_bids": [
            615,
            17,
        ],
        "replaces_notes": (
            "Replaces blank swisstopo CGA monoliths bid=615 (Hotel de Ville de Sion, 1657-1665 "
            "Renaissance Town Hall on Rue du Grand-Pont) and bid=17 (Tour des Sorciers, medieval "
            "fortified watchtower on the west ridge of Valere)."
        ),
        "total_bytes": int(hdv_sz + sorc_sz),
        "total_tris": int(hdv_tris + sorc_tris),
        "placements": [
            {
                "kit": "landmarks/hotel_de_ville",
                "asset": "hotel_de_ville_sion",
                "glb": "hotel_de_ville_sion.glb",
                "x": HDV_ORIGIN[0],
                "y": HDV_ORIGIN[1],
                "z": HDV_ORIGIN[2],
                "yOffset": 0.0,
                "yaw_deg": 0.0,
                "yawDeg": 0.0,
                "scale": 1.0,
                "alignToSlope": False,
                "cullDistM": 2200.0,
                "shadow": True,
                "note": (
                    "Hotel de Ville de Sion (bid=615): 1657-1665 Tuscan-Renaissance facade, "
                    "Corinthian west portal with broken pediment & Valais arms, recessed mullioned "
                    "windows & green shutters, steep lauze hipped roof with dormers, octagonal "
                    "belfry clock tower with astronomical clock, lunar sub-dials & gilded weathervane"
                ),
            },
            {
                "kit": "landmarks/hotel_de_ville",
                "asset": "tour_des_sorciers",
                "glb": "tour_des_sorciers.glb",
                "x": SORC_ORIGIN[0],
                "y": SORC_ORIGIN[1],
                "z": SORC_ORIGIN[2],
                "yOffset": 0.0,
                "yaw_deg": 0.0,
                "yawDeg": 0.0,
                "scale": 1.0,
                "alignToSlope": False,
                "cullDistM": 2200.0,
                "shadow": True,
                "note": (
                    "Tour des Sorciers (bid=17): medieval fortified Valais schist watchtower keep "
                    "on the west ridge of Valere, battered base grounded to y=69.5m, deep arrow slits, "
                    "stepped stone machicolation corbels, cantilevered timber hoarding & steep lauze roof"
                ),
            },
        ],
    }


def main():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    ap = argparse.ArgumentParser()
    ap.add_argument("--repo-root", required=True)
    ap.add_argument("--out-dir", required=True)
    ap.add_argument("--render-dir", default="")
    ap.add_argument("--skip-export", action="store_true")
    ap.add_argument("--target", choices=("all", "hdv", "sorciers"), default="all")
    args = ap.parse_args(argv)

    repo_root = Path(args.repo_root)
    out_dir = Path(args.out_dir) if Path(args.out_dir).is_absolute() else repo_root / args.out_dir
    out_dir.mkdir(parents=True, exist_ok=True)
    map_dir = repo_root / "assets" / "maps" / "sion"

    if not args.skip_export:
        all_specs = [
            ("hotel_de_ville_sion", 615, HDV_ORIGIN, build_materials_hdv, build_hotel_de_ville),
            ("tour_des_sorciers", 17, SORC_ORIGIN, build_materials_sorciers, build_tour_des_sorciers),
        ]
        specs = [
            s for s in all_specs
            if args.target == "all"
            or (args.target == "hdv" and s[0] == "hotel_de_ville_sion")
            or (args.target == "sorciers" and s[0] == "tour_des_sorciers")
        ]
        results = {}
        for name, bid, origin, mat_fn, build_fn in specs:
            bpy.ops.wm.read_factory_settings(use_empty=True)
            mats = mat_fn()
            obj = build_fn(mats)
            bpy.ops.object.select_all(action="DESELECT")
            obj.select_set(True)
            bpy.context.view_layer.objects.active = obj
            glb_path = out_dir / f"{name}.glb"
            bpy.ops.export_scene.gltf(
                filepath=str(glb_path),
                export_format="GLB",
                use_selection=True,
                export_yup=True,
                export_apply=True,
                export_texcoords=True,
                export_normals=True,
                export_materials="EXPORT",
                export_image_format="JPEG",
                export_image_quality=76,
            )
            sz, tris, verts, _ = verify_glb_and_neighbors(glb_path, origin, bid, map_dir)
            results[name] = (sz, tris, verts)

        if args.target == "all":
            total_bytes = sum(v[0] for v in results.values())
            print(f"[w4-a] TOTAL GLB bundle: {total_bytes / (1024 * 1024):.2f} MiB (limit <= 2.50 MiB)")
            assert total_bytes <= 2.50 * 1024 * 1024, f"Exceeded 2.50 MiB budget: {total_bytes} bytes!"

            pl_path = out_dir / "placements.json"
            pl = build_placements(
                results["hotel_de_ville_sion"][0], results["hotel_de_ville_sion"][1],
                results["tour_des_sorciers"][0], results["tour_des_sorciers"][1],
            )
            pl_path.write_text(json.dumps(pl, indent=2) + "\n", encoding="utf-8")
            print(f"[w4-a] Wrote {pl_path}")

    if args.render_dir:
        render_verification_shots(Path(args.render_dir), map_dir, out_dir)


if __name__ == "__main__":
    main()
