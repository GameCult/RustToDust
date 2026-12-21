"""Deterministic Blender 5.3.1 hero landmark builder for Sion Old Town Wave 5-A.

Replaces two swisstopo CGA monoliths in historic Old Town Sion:
  - bid=3182 : Maison Supersaxo (1505 Valais Renaissance patrician mansion at
               Rue Supersaxo / Rue de Conthey junction)
  - bid=226  : La Grenette (1865-1869 historic covered grain-market & civic
               gallery on Rue du Grand-Pont, architect Emile Vuilloud)

Outputs:
  - assets/kits/sion/landmarks/oldtown_patrician/maison_supersaxo.glb
  - assets/kits/sion/landmarks/oldtown_patrician/la_grenette_sion.glb
  - assets/kits/sion/landmarks/oldtown_patrician/placements.json

Combined GLB budget: <= 2.50 MiB (standard glTF 2.0, embedded JPEG PBR maps,
no Draco/meshopt/KTX2, doubleSided=false, export_yup=True).

Usage:
  blender.exe --background --factory-startup \\
      --python tools/maps/sion/build_oldtown_patrician.py -- \\
      --repo-root F:/aeth-wt/artist-w5-maison-supersaxo \\
      --out-dir assets/kits/sion/landmarks/oldtown_patrician \\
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

SUPERSAXO_ORIGIN = (-201.76, 34.25, -194.43)   # bid=3182 Maison Supersaxo (1505)
GRENETTE_ORIGIN = (-162.64, 34.35, -213.39)    # bid=226  La Grenette (1865)

EXISTING_REPLACED_BIDS = {
    17, 88, 107, 171, 371, 380, 451, 615, 642, 708, 733, 912, 924, 1066,
    1135, 1217, 1236, 1280, 1297, 1360, 1370, 1376, 1408, 1713, 1749, 1842,
    1860, 2326, 2327, 2328,
}


# ---------------------------------------------------------------------------
# Real swisstopo DTM loader (for Blender verification renders)
# ---------------------------------------------------------------------------

class SionHeightmap:
    def __init__(self, map_dir: Path, x_range=(-250.0, -125.0), z_range=(-265.0, -150.0)):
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
    nx, ny, nz = -dx, dy, np.ones_like(height)
    inv = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
    rgb = np.stack([nx * inv * 0.5 + 0.5, ny * inv * 0.5 + 0.5, nz * inv * 0.5 + 0.5], axis=-1)
    return np.clip(rgb, 0.0, 1.0).astype(np.float32)


def _draw_segment(canvas: np.ndarray, x0: float, y0: float, x1: float, y1: float,
                  radius: float, color):
    h, w, _ = canvas.shape
    pad = int(math.ceil(radius + 2.0))
    ix0 = max(0, int(min(x0, x1)) - pad)
    ix1 = min(w, int(max(x0, x1)) + pad + 1)
    iy0 = max(0, int(min(y0, y1)) - pad)
    iy1 = min(h, int(max(y0, y1)) + pad + 1)
    if ix1 <= ix0 or iy1 <= iy0:
        return
    yy, xx = np.mgrid[iy0:iy1, ix0:ix1].astype(np.float32)
    dx, dy = x1 - x0, y1 - y0
    l2 = dx * dx + dy * dy + 1e-9
    t = np.clip(((xx - x0) * dx + (yy - y0) * dy) / l2, 0.0, 1.0)
    px = x0 + t * dx
    py = y0 + t * dy
    dist = np.sqrt((xx - px) ** 2 + (yy - py) ** 2)
    alpha = np.clip(radius + 0.7 - dist, 0.0, 1.0)[..., None]
    col = np.array(color, dtype=np.float32)[None, None, :]
    sub = canvas[iy0:iy1, ix0:ix1]
    canvas[iy0:iy1, ix0:ix1] = sub * (1.0 - alpha) + col * alpha


# Simple crisp vector stroke font for "LA GRENETTE 1865" and "1505" plaques
_GLYPH_STROKES: dict[str, list[tuple[float, float, float, float]]] = {
    "A": [(0.0, 0.0, 0.35, 1.0), (0.35, 1.0, 0.7, 0.0), (0.14, 0.36, 0.56, 0.36)],
    "E": [(0.08, 0.0, 0.08, 1.0), (0.08, 1.0, 0.65, 1.0), (0.08, 0.5, 0.55, 0.5), (0.08, 0.0, 0.65, 0.0)],
    "G": [(0.62, 0.84, 0.44, 1.0), (0.44, 1.0, 0.16, 1.0), (0.16, 1.0, 0.05, 0.5), (0.05, 0.5, 0.16, 0.0),
          (0.16, 0.0, 0.50, 0.0), (0.50, 0.0, 0.62, 0.40), (0.36, 0.40, 0.62, 0.40)],
    "L": [(0.10, 1.0, 0.10, 0.0), (0.10, 0.0, 0.62, 0.0)],
    "N": [(0.08, 0.0, 0.08, 1.0), (0.08, 1.0, 0.60, 0.0), (0.60, 0.0, 0.60, 1.0)],
    "R": [(0.08, 0.0, 0.08, 1.0), (0.08, 1.0, 0.50, 1.0), (0.50, 1.0, 0.62, 0.76), (0.62, 0.76, 0.50, 0.52),
          (0.50, 0.52, 0.08, 0.52), (0.34, 0.52, 0.62, 0.0)],
    "T": [(0.02, 1.0, 0.66, 1.0), (0.34, 1.0, 0.34, 0.0)],
    "0": [(0.18, 0.0, 0.50, 0.0), (0.50, 0.0, 0.62, 0.25), (0.62, 0.25, 0.62, 0.75), (0.62, 0.75, 0.50, 1.0),
          (0.50, 1.0, 0.18, 1.0), (0.18, 1.0, 0.06, 0.75), (0.06, 0.75, 0.06, 0.25), (0.06, 0.25, 0.18, 0.0)],
    "1": [(0.18, 0.80, 0.38, 1.0), (0.38, 1.0, 0.38, 0.0), (0.18, 0.0, 0.58, 0.0)],
    "5": [(0.60, 1.0, 0.12, 1.0), (0.12, 1.0, 0.10, 0.55), (0.10, 0.55, 0.46, 0.55),
          (0.46, 0.55, 0.62, 0.35), (0.62, 0.35, 0.56, 0.08), (0.56, 0.08, 0.34, 0.0), (0.34, 0.0, 0.10, 0.12)],
    "6": [(0.54, 0.92, 0.28, 1.0), (0.28, 1.0, 0.08, 0.72), (0.08, 0.72, 0.08, 0.22), (0.08, 0.22, 0.26, 0.0),
          (0.26, 0.0, 0.50, 0.0), (0.50, 0.0, 0.62, 0.22), (0.62, 0.22, 0.52, 0.48), (0.52, 0.48, 0.10, 0.48)],
    "8": [(0.20, 0.52, 0.48, 0.52), (0.20, 0.52, 0.10, 0.76), (0.10, 0.76, 0.20, 1.0), (0.20, 1.0, 0.48, 1.0),
          (0.48, 1.0, 0.58, 0.76), (0.58, 0.76, 0.48, 0.52), (0.20, 0.52, 0.08, 0.26), (0.08, 0.26, 0.20, 0.0),
          (0.20, 0.0, 0.48, 0.0), (0.48, 0.0, 0.60, 0.26), (0.60, 0.26, 0.48, 0.52)],
    "·": [(0.33, 0.48, 0.35, 0.50)],
    " ": [],
}


def _draw_text(canvas: np.ndarray, text: str, cx: float, cy: float,
               char_h: float, char_adv: float, radius: float, color):
    total_w = max(0.0, (len(text) - 1) * char_adv + char_h * 0.65)
    x_start = cx - total_w * 0.5
    y_bot = cy - char_h * 0.5
    for i, ch in enumerate(text):
        segs = _GLYPH_STROKES.get(ch.upper(), [])
        ox = x_start + i * char_adv
        for x0, y0, x1, y1 in segs:
            _draw_segment(
                canvas,
                ox + x0 * char_h, y_bot + y0 * char_h,
                ox + x1 * char_h, y_bot + y1 * char_h,
                radius, color,
            )


def _make_limewash_maps(res: int, seed: int, tint=(0.80, 0.72, 0.58)):
    n0 = _tile_fbm(res, 4, 3, seed)
    n1 = _tile_fbm(res, 4, 10, seed + 7)
    n2 = _tile_fbm(res, 3, 24, seed + 19)
    h = 0.45 * n0 + 0.35 * n1 + 0.20 * n2
    base = np.array(tint, dtype=np.float32)
    mottle = 0.88 + 0.19 * (0.62 * n0 + 0.38 * n1)
    rgb = base[None, None, :] * mottle[..., None]
    warm = (n1 - 0.5) * 0.048
    rgb[..., 0] += warm
    rgb[..., 1] += warm * 0.62
    rgb[..., 2] -= warm * 0.45
    rough = np.clip(0.83 + 0.13 * (n2 - 0.5), 0.72, 0.96).astype(np.float32)
    return np.clip(rgb, 0.0, 1.0).astype(np.float32), rough, _height_to_normal(h, 1.35)


def _make_dressed_stone_maps(res: int, seed: int, tint=(0.66, 0.62, 0.54), rows: int = 6, cols: int = 3):
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32) / res
    r_idx = np.floor(yy * rows).astype(np.int32)
    ry = yy * rows - r_idx
    stag = (r_idx % 2) * 0.5
    cx = (xx * cols + stag) % cols
    c_idx = np.floor(cx).astype(np.int32)
    rx = cx - c_idx
    mortar = ((ry < 0.048) | (ry > 0.952) | (rx < 0.028) | (rx > 0.972)).astype(np.float32)
    rng = np.random.default_rng(seed)
    bv = rng.uniform(-0.072, 0.072, size=(rows, cols)).astype(np.float32)
    btemp = rng.uniform(-0.016, 0.016, size=(rows, cols)).astype(np.float32)
    grain = _tile_fbm(res, 4, 8, seed + 5)
    fine = _tile_fbm(res, 3, 24, seed + 13)
    block_var = bv[r_idx % rows, c_idx % cols]
    bt_v = btemp[r_idx % rows, c_idx % cols]
    base = np.array(tint, dtype=np.float32)[None, None, :].repeat(res, axis=0).repeat(res, axis=1)
    base[..., 0] += bt_v * 1.1
    base[..., 1] += bt_v * 0.4
    base[..., 2] -= bt_v * 0.85
    base *= (0.91 + 0.17 * grain + block_var)[..., None]
    mcol = np.array([tint[0] * 0.72, tint[1] * 0.71, tint[2] * 0.69], dtype=np.float32)
    rgb = base * (1.0 - mortar[..., None]) + mcol[None, None, :] * mortar[..., None]
    height = (1.0 - mortar * 0.72) * (0.72 + 0.22 * grain + 0.06 * fine)
    rough = np.clip(0.76 + 0.15 * fine + 0.10 * mortar, 0.65, 0.97).astype(np.float32)
    return np.clip(rgb, 0.0, 1.0).astype(np.float32), rough, _height_to_normal(height, 2.2)


def _make_granite_maps(res: int, seed: int, tint=(0.56, 0.55, 0.53)):
    """Fine-speckled Valais granite for La Grenette columns & plinths."""
    g0 = _tile_fbm(res, 4, 6, seed)
    g1 = _tile_fbm(res, 3, 28, seed + 17)
    rng = np.random.default_rng(seed + 31)
    speck = rng.uniform(-0.08, 0.08, size=(res, res)).astype(np.float32)
    base = np.array(tint, dtype=np.float32)[None, None, :]
    rgb = base * (0.88 + 0.16 * g0 + 0.10 * (g1 - 0.5) + speck * 0.45)[..., None]
    # Subtle coursed joints for granite piers
    yy, _ = np.mgrid[0:res, 0:res].astype(np.float32) / res
    ry = (yy * 4.0) % 1.0
    joint = ((ry < 0.025) | (ry > 0.975)).astype(np.float32)
    rgb *= (1.0 - 0.26 * joint[..., None])
    h = (0.65 + 0.25 * g1 + speck * 0.4) * (1.0 - 0.65 * joint)
    rough = np.clip(0.72 + 0.18 * (g1 - 0.5) + 0.12 * joint, 0.56, 0.94).astype(np.float32)
    return np.clip(rgb, 0.0, 1.0).astype(np.float32), rough, _height_to_normal(h, 2.0)


def _make_courtyard_cobble_maps(res: int, seed: int):
    """Historic 15th-century Valais stone courtyard paving."""
    rng = np.random.default_rng(seed)
    rows, cols = 8, 8
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32) / res
    r_idx = np.floor(yy * rows).astype(np.int32)
    ry = yy * rows - r_idx
    cx = (xx * cols + (r_idx % 2) * 0.45) % cols
    c_idx = np.floor(cx).astype(np.int32)
    rx = cx - c_idx
    gap = ((ry < 0.085) | (ry > 0.915) | (rx < 0.075) | (rx > 0.925)).astype(np.float32)
    bv = rng.uniform(-0.08, 0.08, size=(rows, cols)).astype(np.float32)
    grain = _tile_fbm(res, 3, 12, seed + 11)
    base = np.array([0.48, 0.45, 0.40], dtype=np.float32)[None, None, :]
    rgb = base * (0.86 + 0.22 * grain + bv[r_idx % rows, c_idx % cols])[..., None]
    mcol = np.array([0.28, 0.27, 0.24], dtype=np.float32)
    rgb = rgb * (1.0 - gap[..., None]) + mcol[None, None, :] * gap[..., None]
    h = (0.78 + 0.18 * grain) * (1.0 - 0.78 * gap)
    rough = np.clip(0.80 + 0.12 * grain + 0.10 * gap, 0.68, 0.96).astype(np.float32)
    return np.clip(rgb, 0.0, 1.0).astype(np.float32), rough, _height_to_normal(h, 2.5)


def _make_lauze_roof_maps(res: int, seed: int):
    """Dark weathered Valaisan lauze slate shingles with crisp horizontal courses."""
    rng = np.random.default_rng(seed)
    rows, cols = 14, 10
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
    base = np.array([0.22, 0.235, 0.265], dtype=np.float32)[None, None, :]
    shade = (0.85 + 0.26 * grain + bv[r_idx % rows, c_idx % cols]) * (0.86 + 0.22 * ry)
    rgb = base * shade[..., None]
    rgb[..., 0] += warm[r_idx % rows, c_idx % cols] * 0.8
    rgb[..., 2] -= warm[r_idx % rows, c_idx % cols] * 0.6
    mm = np.clip((moss - 0.66) * 1.9, 0.0, 0.22) * (1.0 - gap)
    rgb = rgb * (1.0 - mm[..., None]) + np.array([0.28, 0.30, 0.24], dtype=np.float32)[None, None, :] * mm[..., None]
    rgb *= (1.0 - 0.48 * gap[..., None])
    height = (0.35 + 0.65 * ry) * (1.0 - 0.72 * gap) * (0.82 + 0.18 * grain)
    rough = np.clip(0.56 + 0.24 * (1.0 - ry) + 0.15 * (grain - 0.5), 0.42, 0.88).astype(np.float32)
    return np.clip(rgb, 0.0, 1.0).astype(np.float32), rough, _height_to_normal(height, 2.8)


def _make_timber_maps(res: int, seed: int, tint=(0.28, 0.175, 0.10)):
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
    rough = np.clip(0.73 + 0.16 * (fine - 0.5) + 0.12 * seam, 0.58, 0.95).astype(np.float32)
    return np.clip(rgb, 0.0, 1.0).astype(np.float32), rough, _height_to_normal(height, 2.0)


def _make_oak_door_maps(res: int, seed: int):
    """Dark studded Renaissance oak double doors."""
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32) / res
    grain = _tile_fbm(res, 4, 8, seed)
    planks = 8
    px = (xx * planks) % 1.0
    seam = ((px < 0.05) | (px > 0.95)).astype(np.float32)
    center_gap = (np.abs(xx - 0.5) < 0.022).astype(np.float32)
    base = np.array([0.16, 0.105, 0.068], dtype=np.float32)[None, None, :]
    rgb = base * (0.85 + 0.26 * grain)[..., None] * (1.0 - 0.55 * seam[..., None])
    rgb *= (1.0 - 0.80 * center_gap[..., None])
    # Horizontal iron strap bands & boss studs
    for by in (0.20, 0.52, 0.80):
        band = (np.abs(yy - by) < 0.022).astype(np.float32)
        rgb = rgb * (1.0 - band[..., None]) + np.array([0.07, 0.075, 0.08], dtype=np.float32)[None, None, :] * band[..., None]
    stud_y = np.any([np.abs(yy - by) < 0.014 for by in (0.12, 0.36, 0.66, 0.90)], axis=0)
    stud_x = (np.abs(((xx * 8.0) % 1.0) - 0.5) < 0.09)
    stud = (stud_y & stud_x).astype(np.float32)
    rgb = rgb * (1.0 - stud[..., None]) + np.array([0.22, 0.21, 0.19], dtype=np.float32)[None, None, :] * stud[..., None]
    h = (0.72 + 0.20 * grain) * (1.0 - 0.72 * seam) * (1.0 - 0.90 * center_gap) + 0.22 * stud
    rough = np.clip(0.76 - 0.32 * stud + 0.10 * (grain - 0.5), 0.35, 0.95).astype(np.float32)
    return np.clip(rgb, 0.0, 1.0).astype(np.float32), rough, _height_to_normal(h, 2.5)


def _make_window_glass_maps(res: int, seed: int, panes_x: int = 2, panes_y: int = 3, warm_cafe: bool = False):
    """Dark leaded glass (or warm Grand Cafe interior reflection on ground floor)."""
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32) / res
    n = _tile_fbm(res, 3, 6, seed)
    mx = (xx * panes_x) % 1.0
    my = (yy * panes_y) % 1.0
    mullion = ((mx < 0.068) | (mx > 0.932) | (my < 0.056) | (my > 0.944)).astype(np.float32)
    glass = np.zeros((res, res, 3), dtype=np.float32)
    if warm_cafe:
        glass[..., 0] = 0.26 + 0.16 * (1.0 - yy) + 0.08 * n
        glass[..., 1] = 0.19 + 0.10 * (1.0 - yy) + 0.06 * n
        glass[..., 2] = 0.12 + 0.06 * n
        frame = np.array([0.11, 0.09, 0.075], dtype=np.float32)
    else:
        glass[..., 0] = 0.08 + 0.06 * n + 0.05 * (1.0 - yy)
        glass[..., 1] = 0.11 + 0.06 * n + 0.04 * (1.0 - yy)
        glass[..., 2] = 0.16 + 0.07 * n
        frame = np.array([0.16, 0.14, 0.12], dtype=np.float32)
    rgb = glass * (1.0 - mullion[..., None]) + frame[None, None, :] * mullion[..., None]
    rough = np.clip(0.14 + 0.06 * n + 0.62 * mullion, 0.10, 0.85).astype(np.float32)
    height = 0.25 + 0.70 * mullion
    return np.clip(rgb, 0.0, 1.0).astype(np.float32), rough, _height_to_normal(height, 1.8)


def _make_supersaxo_crest_maps(res: int = 256):
    """Polychrome Supersaxo Renaissance heraldic escutcheon + '1505' tablet."""
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32) / res
    rgb = np.zeros((res, res, 3), dtype=np.float32)
    n = _tile_fbm(res, 3, 8, 505)
    # Carved warm limestone tablet background
    rgb[..., 0] = 0.66 + 0.07 * (n - 0.5)
    rgb[..., 1] = 0.61 + 0.07 * (n - 0.5)
    rgb[..., 2] = 0.52 + 0.06 * (n - 0.5)

    # Molded dark border frame
    edge = np.minimum(np.minimum(xx, 1.0 - xx), np.minimum(yy, 1.0 - yy))
    border = (edge < 0.055)
    rgb[border] = (0.42, 0.37, 0.31)
    inner_line = (edge >= 0.065) & (edge < 0.082)
    rgb[inner_line] = (0.30, 0.26, 0.21)

    # Heraldic shield mask (centered upper 65%)
    sx = (xx - 0.50) / 0.24
    sy = (yy - 0.56) / 0.28
    in_shield = (np.abs(sx) <= 1.0) & (sy <= 1.0) & (
        (sy >= -0.08) | ((np.abs(sx) ** 2.0 + ((sy + 0.08) / 0.92) ** 2.0) <= 1.0)
    )
    # Supersaxo-inspired azure-blue & gold-ochre quartered crest with crimson rock mount
    rgb[in_shield] = (0.12, 0.22, 0.44)
    q_gold = in_shield & (((sx >= 0) & (sy >= 0.08)) | ((sx < 0) & (sy < 0.08)))
    rgb[q_gold] = (0.78, 0.61, 0.20)
    # Stylised crimson/white bend stripe
    band = in_shield & (np.abs(sx + sy * 0.65) < 0.22)
    rgb[band] = (0.64, 0.14, 0.14)
    # Gold shield rim
    rim_out = (np.abs(sx) <= 1.08) & (sy <= 1.06) & (
        (sy >= -0.08) | ((np.abs(sx) ** 2.0 + ((sy + 0.08) / 0.92) ** 2.0) <= 1.16)
    ) & (~in_shield)
    rgb[rim_out] = (0.74, 0.56, 0.18)

    # "1505" inscription cleanly across bottom band (row 0 = bottom in UV!)
    _draw_text(rgb, "1505", cx=res * 0.50, cy=res * 0.17, char_h=res * 0.115,
               char_adv=res * 0.105, radius=res * 0.012, color=(0.18, 0.14, 0.10))

    rough = np.full((res, res), 0.78, dtype=np.float32)
    rough[rim_out] = 0.34
    metal = np.zeros((res, res), dtype=np.float32)
    metal[rim_out] = 0.72
    return np.clip(rgb, 0.0, 1.0).astype(np.float32), rough, metal


def _make_grenette_plaque_maps(w: int = 512, h: int = 128):
    """Crisp carved classical frieze plaque: 'LA GRENETTE · 1865'."""
    n = _tile_fbm(max(w, h), 3, 6, 1865)[:h, :w]
    rgb = np.zeros((h, w, 3), dtype=np.float32)
    rgb[..., 0] = 0.76 + 0.06 * (n - 0.5)
    rgb[..., 1] = 0.71 + 0.06 * (n - 0.5)
    rgb[..., 2] = 0.61 + 0.05 * (n - 0.5)
    yy, xx = np.mgrid[0:h, 0:w].astype(np.float32)
    yy /= h
    xx /= w
    bdr = (yy < 0.09) | (yy > 0.91) | (xx < 0.025) | (xx > 0.975)
    rgb[bdr] = (0.44, 0.40, 0.34)
    in_line = ((yy >= 0.12) & (yy < 0.145)) | ((yy <= 0.88) & (yy > 0.855)) | \
              ((xx >= 0.035) & (xx < 0.042)) | ((xx <= 0.965) & (xx > 0.958))
    rgb[in_line] = (0.28, 0.24, 0.19)
    _draw_text(
        rgb, "LA GRENETTE · 1865",
        cx=w * 0.50, cy=h * 0.50,
        char_h=h * 0.37, char_adv=w * 0.0495,
        radius=max(1.8, h * 0.022),
        color=(0.14, 0.11, 0.09),
    )
    rough = np.full((h, w), 0.78, dtype=np.float32)
    metal = np.zeros((h, w), dtype=np.float32)
    return np.clip(rgb, 0.0, 1.0).astype(np.float32), rough, metal


def _make_blender_image(name: str, rgb: np.ndarray, colorspace: str) -> bpy.types.Image:
    h, w, _ = rgb.shape
    img = bpy.data.images.new(name=name, width=w, height=h, alpha=False, float_buffer=False)
    img.colorspace_settings.name = colorspace
    rgba = np.ones((h, w, 4), dtype=np.float32)
    rgba[..., :3] = np.clip(rgb, 0.0, 1.0)
    # Blender image pixels are row-0 bottom, matching numpy UV row-0 bottom.
    img.pixels.foreach_set(rgba.ravel())
    img.pack()
    return img


def _build_pbr_mat(name: str, rgb, rough, normal=None, metallic: float = 0.0, normal_strength: float = 1.0):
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


def build_materials_supersaxo() -> dict[str, bpy.types.Material]:
    print("[supersaxo] Synthesizing Valais Renaissance PBR & heraldic maps...")
    mats = {}
    mats["limewash"] = _build_pbr_mat("sup_limewash", *_make_limewash_maps(256, 501, (0.83, 0.73, 0.55)), metallic=0.0, normal_strength=0.68)
    mats["limestone"] = _build_pbr_mat("sup_limestone", *_make_dressed_stone_maps(256, 511, (0.69, 0.63, 0.53)), metallic=0.02, normal_strength=0.95)
    mats["plinth"] = _build_pbr_mat("sup_plinth", *_make_dressed_stone_maps(192, 521, (0.45, 0.42, 0.38), rows=8, cols=4), metallic=0.02, normal_strength=1.25)
    mats["courtyard"] = _build_pbr_mat("sup_courtyard", *_make_courtyard_cobble_maps(256, 531), metallic=0.0, normal_strength=1.15)
    mats["lauze_roof"] = _build_pbr_mat("sup_lauze_roof", *_make_lauze_roof_maps(256, 541), metallic=0.04, normal_strength=1.20)
    mats["timber"] = _build_pbr_mat("sup_timber", *_make_timber_maps(256, 551, (0.40, 0.24, 0.13)), metallic=0.0, normal_strength=1.05)
    mats["door_oak"] = _build_pbr_mat("sup_door_oak", *_make_oak_door_maps(256, 561), metallic=0.06, normal_strength=1.10)
    mats["glass"] = _build_pbr_mat("sup_glass", *_make_window_glass_maps(128, 571, 2, 3, False), metallic=0.22, normal_strength=0.70)
    mats["crest"] = _build_graphic_mat("sup_crest", *_make_supersaxo_crest_maps(256))
    mats["shutter"] = _build_flat_mat("sup_shutter", (0.10, 0.145, 0.105, 1.0), metallic=0.0, roughness=0.72)
    mats["iron_dark"] = _build_flat_mat("sup_iron_dark", (0.045, 0.048, 0.052, 1.0), metallic=0.88, roughness=0.38)
    mats["copper"] = _build_flat_mat("sup_copper", (0.20, 0.27, 0.23, 1.0), metallic=0.76, roughness=0.40)
    mats["gold"] = _build_flat_mat("sup_gold", (0.83, 0.64, 0.22, 1.0), metallic=0.94, roughness=0.24)
    mats["void_dark"] = _build_flat_mat("sup_void_dark", (0.025, 0.023, 0.022, 1.0), metallic=0.0, roughness=0.96)
    return mats


def build_materials_grenette() -> dict[str, bpy.types.Material]:
    print("[grenette] Synthesizing 1865 neoclassical limestone & granite PBR maps...")
    mats = {}
    mats["stucco"] = _build_pbr_mat("grn_stucco", *_make_limewash_maps(256, 601, (0.79, 0.74, 0.63)), metallic=0.0, normal_strength=0.55)
    mats["limestone"] = _build_pbr_mat("grn_limestone", *_make_dressed_stone_maps(256, 611, (0.69, 0.65, 0.56)), metallic=0.02, normal_strength=0.90)
    mats["granite"] = _build_pbr_mat("grn_granite", *_make_granite_maps(256, 621, (0.55, 0.54, 0.51)), metallic=0.03, normal_strength=1.05)
    mats["plinth"] = _build_pbr_mat("grn_plinth", *_make_granite_maps(192, 631, (0.41, 0.40, 0.38)), metallic=0.03, normal_strength=1.15)
    mats["lauze_roof"] = _build_pbr_mat("grn_lauze_roof", *_make_lauze_roof_maps(256, 641), metallic=0.04, normal_strength=1.25)
    mats["glass"] = _build_pbr_mat("grn_glass", *_make_window_glass_maps(128, 651, 2, 4, False), metallic=0.22, normal_strength=0.70)
    mats["cafe_glass"] = _build_pbr_mat("grn_cafe_glass", *_make_window_glass_maps(128, 661, 3, 3, True), metallic=0.18, normal_strength=0.65)
    mats["door_oak"] = _build_pbr_mat("grn_door_oak", *_make_oak_door_maps(256, 671), metallic=0.05, normal_strength=1.00)
    mats["plaque"] = _build_graphic_mat("grn_plaque", *_make_grenette_plaque_maps(512, 128))
    mats["iron_dark"] = _build_flat_mat("grn_iron_dark", (0.042, 0.045, 0.050, 1.0), metallic=0.88, roughness=0.38)
    mats["copper"] = _build_flat_mat("grn_copper", (0.20, 0.27, 0.23, 1.0), metallic=0.76, roughness=0.40)
    mats["gold"] = _build_flat_mat("grn_gold", (0.83, 0.64, 0.22, 1.0), metallic=0.94, roughness=0.24)
    mats["gallery_dark"] = _build_flat_mat("grn_gallery_dark", (0.08, 0.072, 0.064, 1.0), metallic=0.0, roughness=0.94)
    mats["timber_dark"] = _build_flat_mat("grn_timber_dark", (0.14, 0.095, 0.062, 1.0), metallic=0.0, roughness=0.76)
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
                              faces: list[list[int]], mat: str, uv_scale: float = 0.25):
        vol6 = 0.0
        for f in faces:
            p0 = verts_w[f[0]]
            for k in range(1, len(f) - 1):
                vol6 += v_dot(p0, v_cross(verts_w[f[k]], verts_w[f[k + 1]]))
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
                  mat: str, uv_scale: float = 0.25):
        n = len(poly_xz)
        verts = [(x, y0, z) for x, z in poly_xz] + [(x, y1, z) for x, z in poly_xz]
        faces = [list(range(n - 1, -1, -1)), list(range(n, 2 * n))]
        for i in range(n):
            j = (i + 1) % n
            faces.append([i, j, n + j, n + i])
        self.add_closed_polyhedron(verts, faces, mat, uv_scale=uv_scale)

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
        u, v, y = v_norm(u_axis), v_norm(v_axis), (0.0, 1.0, 0.0)
        hu, hy, hv = su * 0.5, sy * 0.5, sv * 0.5
        verts = []
        for sgn_y in (-1.0, 1.0):
            for sgn_u, sgn_v in [(-1, -1), (1, -1), (1, 1), (-1, 1)]:
                verts.append(v_add(center, v_add(v_add(v_scale(u, sgn_u * hu), v_scale(y, sgn_y * hy)), v_scale(v, sgn_v * hv))))
        faces = [[3, 2, 1, 0], [4, 5, 6, 7], [0, 1, 5, 4], [1, 2, 6, 5], [2, 3, 7, 6], [3, 0, 4, 7]]
        self.add_closed_polyhedron(verts, faces, mat, uv_scale=uv_scale)

    def add_cylinder(self, cx: float, cz: float, y0: float, y1: float,
                     r0: float, r1: float, segs: int, mat: str,
                     rot_rad: float = 0.0, uv_scale: float = 0.35):
        bot = [(cx + math.cos(rot_rad + 2 * math.pi * i / segs) * r0,
                cz + math.sin(rot_rad + 2 * math.pi * i / segs) * r0) for i in range(segs)]
        top = [(cx + math.cos(rot_rad + 2 * math.pi * i / segs) * r1,
                cz + math.sin(rot_rad + 2 * math.pi * i / segs) * r1) for i in range(segs)]
        self.add_tapered_prism(bot, y0, top, y1, mat, uv_scale=uv_scale)

    def add_oriented_arch_voussoirs(self, center: tuple[float, float, float],
                                    u_axis: tuple[float, float, float],
                                    v_axis: tuple[float, float, float],
                                    r_in: float, r_out: float, depth: float,
                                    segs: int, mat: str, keystone_extra: float = 0.14):
        """True semicircular dressed-stone voussoir arch ring (closed solid segments)."""
        u, v = v_norm(u_axis), v_norm(v_axis)
        mid_i = segs // 2
        for i in range(segs):
            a0 = math.pi * i / segs
            a1 = math.pi * (i + 1) / segs
            ro = r_out + (keystone_extra if i == mid_i else 0.0)
            dp = depth + (0.10 if i == mid_i else 0.0)
            pts_f = []
            pts_b = []
            for ang, rad in [(a0, r_in), (a1, r_in), (a1, ro), (a0, ro)]:
                pu = math.cos(ang) * rad
                py = math.sin(ang) * rad
                p_mid = v_add(center, (u[0] * pu, py, u[2] * pu))
                pts_b.append(v_add(p_mid, v_scale(v, -dp * 0.5)))
                pts_f.append(v_add(p_mid, v_scale(v, +dp * 0.5)))
            verts = pts_b + pts_f
            faces = [[3, 2, 1, 0], [4, 5, 6, 7], [0, 1, 5, 4], [1, 2, 6, 5], [2, 3, 7, 6], [3, 0, 4, 7]]
            self.add_closed_polyhedron(verts, faces, mat, uv_scale=0.45)

    def add_oriented_spandrel(self, center: tuple[float, float, float],
                              u_axis: tuple[float, float, float],
                              v_axis: tuple[float, float, float],
                              half_span: float, r_in: float, y_top_rel: float,
                              depth: float, segs: int, mat: str, uv_scale: float = 0.28):
        """Closed wall spandrel spanning from arch extrados up to horizontal belt course."""
        u, v = v_norm(u_axis), v_norm(v_axis)
        # Left & right spandrel wedges (each a closed prism)
        for side in (-1.0, 1.0):
            # Walk angle from center top (pi/2) to outer springing (0 or pi)
            pts2d = []
            half_s = segs // 2
            for k in range(half_s + 1):
                ang = math.pi * 0.5 - side * (math.pi * 0.5) * (k / half_s)
                pts2d.append((math.cos(ang) * r_in, math.sin(ang) * r_in))
            pts2d.append((side * half_span, 0.0))
            pts2d.append((side * half_span, y_top_rel))
            pts2d.append((0.0, y_top_rel))
            n = len(pts2d)
            verts = []
            for d_off in (-depth * 0.5, +depth * 0.5):
                for pu, py in pts2d:
                    verts.append(v_add(v_add(center, (u[0] * pu, py, u[2] * pu)), v_scale(v, d_off)))
            faces = [list(range(n - 1, -1, -1)), list(range(n, 2 * n))]
            for i in range(n):
                j = (i + 1) % n
                faces.append([i, j, n + j, n + i])
            self.add_closed_polyhedron(verts, faces, mat, uv_scale=uv_scale)

    def add_oriented_hip_roof(self, rect_fn, u0: float, u1: float, v0: float, v1: float,
                              y_eave: float, y_ridge: float, ridge_inset: float,
                              mat: str, uv_scale: float = 0.28):
        """Clean hipped lauze roof aligned with local (u, v) frame."""
        bot = [rect_fn(u0, v0), rect_fn(u1, v0), rect_fn(u1, v1), rect_fn(u0, v1)]
        if (u1 - u0) >= (v1 - v0):
            vc = 0.5 * (v0 + v1)
            r0 = rect_fn(u0 + ridge_inset, vc)
            r1 = rect_fn(u1 - ridge_inset, vc)
            verts = [(p[0], y_eave, p[1]) for p in bot] + [(r0[0], y_ridge, r0[1]), (r1[0], y_ridge, r1[1])]
            faces = [
                [3, 2, 1, 0],  # underside
                [0, 1, 5, 4],  # v0 slope
                [2, 3, 4, 5],  # v1 slope
                [1, 2, 5],     # u1 hip
                [3, 0, 4],     # u0 hip
            ]
        else:
            uc = 0.5 * (u0 + u1)
            r0 = rect_fn(uc, v0 + ridge_inset)
            r1 = rect_fn(uc, v1 - ridge_inset)
            verts = [(p[0], y_eave, p[1]) for p in bot] + [(r0[0], y_ridge, r0[1]), (r1[0], y_ridge, r1[1])]
            faces = [
                [3, 2, 1, 0],
                [1, 2, 5, 4],
                [3, 0, 4, 5],
                [0, 1, 4],
                [2, 3, 5],
            ]
        self.add_closed_polyhedron(verts, faces, mat, uv_scale=uv_scale)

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
        right = v_norm(v_cross(up, n))
        chk = v_dot(v_cross(right, up), n)
        assert chk > 0.999, f"Bad graphic frame on {label}: {chk}"

        hw, hh = w * 0.5, h * 0.5
        p_bl = v_add(center, v_add(v_scale(right, -hw), v_scale(up, -hh)))
        p_br = v_add(center, v_add(v_scale(right, hw), v_scale(up, -hh)))
        p_tr = v_add(center, v_add(v_scale(right, hw), v_scale(up, hh)))
        p_tl = v_add(center, v_add(v_scale(right, -hw), v_scale(up, hh)))

        bverts = [self.bm.verts.new(self._p(p)) for p in (p_bl, p_br, p_tr, p_tl)]
        bf = self.bm.faces.new(bverts)
        bf.material_index = self.mat_idx[mat]
        for loop, uv in zip(bf.loops, [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]):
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
# Architectural Detail Helpers
# ---------------------------------------------------------------------------

def _add_renaissance_window(mb: MeshBuilder, center: tuple[float, float, float],
                            u_axis: tuple[float, float, float], v_axis: tuple[float, float, float],
                            w: float, h: float, mullion: bool = True,
                            grille: bool = False, shutters: bool = False):
    """Recessed 1505 Valais Renaissance stone-mullioned window with carved lintel."""
    u, v = v_norm(u_axis), v_norm(v_axis)
    # Recessed dark leaded glass
    mb.add_oriented_box(v_add(center, v_scale(v, 0.03)), u, v, w, h, 0.05, "glass", uv_scale=0.85)
    # Dressed limestone jambs
    jw = 0.14
    for sgn in (-1.0, 1.0):
        mb.add_oriented_box(v_add(v_add(center, v_scale(u, sgn * (w * 0.5 + jw * 0.5))), v_scale(v, 0.08)),
                            u, v, jw, h + 0.08, 0.18, "limestone")
    # Projecting carved sill & molded hood lintel
    mb.add_oriented_box(v_add(v_add(center, (0, -(h * 0.5 + 0.08), 0)), v_scale(v, 0.12)),
                        u, v, w + 0.42, 0.16, 0.26, "limestone")
    mb.add_oriented_box(v_add(v_add(center, (0, +(h * 0.5 + 0.10), 0)), v_scale(v, 0.11)),
                        u, v, w + 0.40, 0.20, 0.24, "limestone")
    mb.add_oriented_box(v_add(v_add(center, (0, +(h * 0.5 + 0.24), 0)), v_scale(v, 0.14)),
                        u, v, w + 0.54, 0.09, 0.28, "limestone")
    # Cross-shaped limestone mullion & transom (fenetre a meneaux!)
    if mullion:
        mb.add_oriented_box(v_add(center, v_scale(v, 0.075)), u, v, 0.10, h, 0.12, "limestone")
        mb.add_oriented_box(v_add(v_add(center, (0, h * 0.16, 0)), v_scale(v, 0.075)), u, v, w, 0.09, 0.12, "limestone")
    # Wrought-iron security grille on ground-floor openings
    if grille:
        for bi in range(-2, 3):
            mb.add_oriented_box(v_add(v_add(center, v_scale(u, bi * w * 0.18)), v_scale(v, 0.14)),
                                u, v, 0.032, h + 0.02, 0.032, "iron_dark")
        for hy_off in (-h * 0.25, 0.0, h * 0.25):
            mb.add_oriented_box(v_add(v_add(center, (0, hy_off, 0)), v_scale(v, 0.14)),
                                u, v, w + 0.04, 0.032, 0.032, "iron_dark")
    # Timber shutters folded beside select upper bays
    if shutters:
        sw = w * 0.36
        for sgn in (-1.0, 1.0):
            mb.add_oriented_box(
                v_add(v_add(center, v_scale(u, sgn * (w * 0.5 + jw + sw * 0.5 + 0.02))), v_scale(v, 0.06)),
                u, v, sw, h - 0.02, 0.055, "shutter",
            )


def _add_classical_window(mb: MeshBuilder, center: tuple[float, float, float],
                          u_axis: tuple[float, float, float], v_axis: tuple[float, float, float],
                          w: float, h: float, pediment: str = "tri", juliette: bool = True):
    """Tall 1865 neoclassical civic gallery window with crisp pediment & Juliette rail."""
    u, v = v_norm(u_axis), v_norm(v_axis)
    mb.add_oriented_box(v_add(center, v_scale(v, 0.035)), u, v, w, h, 0.06, "glass", uv_scale=0.65)
    jw = 0.15
    for sgn in (-1.0, 1.0):
        mb.add_oriented_box(v_add(v_add(center, v_scale(u, sgn * (w * 0.5 + jw * 0.5))), v_scale(v, 0.07)),
                            u, v, jw, h + 0.08, 0.16, "limestone")
    # Projecting sill on twin carved corbel brackets
    mb.add_oriented_box(v_add(v_add(center, (0, -(h * 0.5 + 0.09), 0)), v_scale(v, 0.13)),
                        u, v, w + 0.48, 0.16, 0.28, "limestone")
    for sgn in (-1.0, 1.0):
        mb.add_oriented_box(v_add(v_add(center, v_scale(u, sgn * (w * 0.40))), (0, -(h * 0.5 + 0.28), 0)),
                            u, v, 0.16, 0.26, 0.22, "limestone")
    # Frieze & entablature hood
    mb.add_oriented_box(v_add(v_add(center, (0, +(h * 0.5 + 0.12), 0)), v_scale(v, 0.10)),
                        u, v, w + 0.42, 0.22, 0.20, "limestone")
    mb.add_oriented_box(v_add(v_add(center, (0, +(h * 0.5 + 0.27), 0)), v_scale(v, 0.14)),
                        u, v, w + 0.62, 0.11, 0.30, "limestone")
    if pediment == "tri":
        for sgn in (-1.0, 1.0):
            p_base = v_add(v_add(center, v_scale(u, sgn * (w * 0.5 + 0.26))), (0, h * 0.5 + 0.31, 0))
            p_apex = v_add(center, (0, h * 0.5 + 0.72, 0))
            vf, vb = v_scale(v, 0.26), v_scale(v, 0.02)
            th = (0.0, 0.11, 0.0)
            pts = [
                v_add(p_base, vb), v_add(p_apex, vb), v_add(v_add(p_apex, th), vb), v_add(v_add(p_base, th), vb),
                v_add(p_base, vf), v_add(p_apex, vf), v_add(v_add(p_apex, th), vf), v_add(v_add(p_base, th), vf),
            ]
            faces = [[3, 2, 1, 0], [4, 5, 6, 7], [0, 1, 5, 4], [1, 2, 6, 5], [2, 3, 7, 6], [3, 0, 4, 7]]
            mb.add_closed_polyhedron(pts, faces, "limestone")
    elif pediment == "seg":
        # Gentle segmented stone arch crown
        segs = 6
        for i in range(segs):
            a0 = -0.85 + 1.70 * (i / segs)
            a1 = -0.85 + 1.70 * ((i + 1) / segs)
            r_x = (w * 0.5 + 0.26) / math.sin(0.85)
            p0 = v_add(v_add(center, v_scale(u, math.sin(a0) * r_x)), (0, h * 0.5 + 0.30 + (math.cos(a0) - math.cos(0.85)) * 1.15, 0))
            p1 = v_add(v_add(center, v_scale(u, math.sin(a1) * r_x)), (0, h * 0.5 + 0.30 + (math.cos(a1) - math.cos(0.85)) * 1.15, 0))
            vf, vb = v_scale(v, 0.25), v_scale(v, 0.02)
            th = (0.0, 0.11, 0.0)
            pts = [
                v_add(p0, vb), v_add(p1, vb), v_add(v_add(p1, th), vb), v_add(v_add(p0, th), vb),
                v_add(p0, vf), v_add(p1, vf), v_add(v_add(p1, th), vf), v_add(v_add(p0, th), vf),
            ]
            faces = [[3, 2, 1, 0], [4, 5, 6, 7], [0, 1, 5, 4], [1, 2, 6, 5], [2, 3, 7, 6], [3, 0, 4, 7]]
            mb.add_closed_polyhedron(pts, faces, "limestone")
    # Wrought-iron Juliette balustrade
    if juliette:
        mb.add_oriented_box(v_add(v_add(center, (0, -(h * 0.5) + 0.72, 0)), v_scale(v, 0.22)),
                            u, v, w + 0.24, 0.045, 0.045, "iron_dark")
        mb.add_oriented_box(v_add(v_add(center, (0, -(h * 0.5) + 0.12, 0)), v_scale(v, 0.22)),
                            u, v, w + 0.24, 0.04, 0.04, "iron_dark")
        for bi in range(-3, 4):
            mb.add_oriented_box(
                v_add(v_add(center, v_scale(u, bi * (w + 0.10) / 6.0)), v_add((0, -(h * 0.5) + 0.42, 0), v_scale(v, 0.22))),
                u, v, 0.028, 0.62, 0.028, "iron_dark",
            )


def _add_corner_quoins(mb: MeshBuilder, cx: float, cz: float, y0: float, y1: float,
                       u_axis: tuple[float, float, float], v_axis: tuple[float, float, float],
                       step_h: float = 0.52, mat: str = "limestone"):
    """Alternating long-and-short dressed ashlar corner quoins."""
    u, v = v_norm(u_axis), v_norm(v_axis)
    y = y0
    idx = 0
    while y + step_h <= y1 + 0.05:
        qh = min(step_h - 0.04, y1 - y)
        if qh < 0.15:
            break
        su = 0.58 if (idx % 2 == 0) else 0.36
        sv = 0.36 if (idx % 2 == 0) else 0.58
        mb.add_oriented_box((cx, y + qh * 0.5, cz), u, v, su, qh, sv, mat, uv_scale=0.55)
        y += step_h
        idx += 1


# ---------------------------------------------------------------------------
# LANDMARK 1: Maison Supersaxo (bid=3182, 1505 Valais Renaissance mansion)
# ---------------------------------------------------------------------------

def build_maison_supersaxo(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    mb = MeshBuilder("maison_supersaxo", mats, SUPERSAXO_ORIGIN)

    # Local frame aligned cleanly with bid=3182's real SE street frontage edge:
    # (-203.21, -183.33) -> (-187.29, -196.10)
    dx, dz = -187.29 - (-203.21), -196.10 - (-183.33)
    ln = math.hypot(dx, dz)
    ux, uz = dx / ln, dz / ln       # +u points NE along SE street front
    vx, vz = -uz, ux
    if vz > 0:
        vx, vz = -vx, -vz           # +v points NW into main residential wing
    u_ax = (ux, 0.0, uz)
    v_ax = (vx, 0.0, vz)
    neg_u = (-ux, 0.0, -uz)
    neg_v = (-vx, 0.0, -vz)

    fcx, fcz = -199.0, -193.0       # Courtyard-centered anchor strictly inside bid=3182

    def pt2(a: float, b: float) -> tuple[float, float]:
        return (fcx + a * ux + b * vx, fcz + a * uz + b * vz)

    def pt3(a: float, y: float, b: float) -> tuple[float, float, float]:
        return (fcx + a * ux + b * vx, y, fcz + a * uz + b * vz)

    def box_uv(u0: float, u1: float, v0: float, v1: float, y0: float, y1: float, mat: str, uv_scale: float = 0.25):
        poly = [pt2(u0, v0), pt2(u1, v0), pt2(u1, v1), pt2(u0, v1)]
        mb.add_prism(poly, y0, y1, mat, uv_scale=uv_scale)

    # Real DTM around bid=3182: 33.36 .. 35.17 m -> base submerged -2.56 m below lowest DTM!
    y_base = 30.80
    y_plinth_top = 36.10
    y_f1_belt = 39.20
    y_f2_belt = 42.65
    y_eave = 46.15
    y_ridge = 50.45

    # Wing bounds (verified 100% inside bid=3182 AABB & 0 collisions vs ALL neighbor AABBs!)
    mu0, mu1, mv0, mv1 = -6.8, 8.2, 0.2, 6.8        # Main 3-story Patrician Wing (15.0 x 6.6 m)
    cu0, cu1, cv0, cv1 = -8.2, -1.0, -4.0, 1.0      # SW Courtyard Return Wing (7.2 x 5.0 m)

    # 1. Submerged Stone Plinth + Full Grounded Courtyard Cobblestone Apron (seals bid=3182 cutout void!)
    apron_poly = [
        (-216.18, -196.36),
        (-209.98, -202.18),
        (-191.60, -205.48),
        (-190.85, -205.14),
        (-189.24, -201.73),
        (-187.34, -196.10),
        (-202.90, -183.58),
        (-203.47, -183.58),
    ]
    mb.add_prism(apron_poly, y_base, 34.40, "courtyard", uv_scale=0.34)
    box_uv(mu0 - 0.12, mu1 + 0.12, mv0 - 0.12, mv1 + 0.12, y_base, y_plinth_top, "plinth", 0.30)
    box_uv(cu0 - 0.12, cu1 + 0.12, cv0 - 0.12, cv1 + 0.12, y_base, y_plinth_top, "plinth", 0.30)
    # Stone-flagged interior courtyard deck (solid down to y_base so zero gaps on slopes)
    box_uv(-1.2, 7.6, -5.6, 0.4, y_base, 34.42, "courtyard", 0.32)

    # 2. Main Limewashed Patrician Wing & Return Courtyard Wing
    box_uv(mu0, mu1, mv0, mv1, y_plinth_top, y_eave, "limewash", 0.22)
    box_uv(cu0, cu1, cv0, cv1, y_plinth_top, y_eave - 0.85, "limewash", 0.22)

    # Molded limestone stringcourses / drip belt courses
    for yb in (y_plinth_top, y_f1_belt, y_f2_belt):
        box_uv(mu0 - 0.10, mu1 + 0.10, mv0 - 0.10, mv1 + 0.10, yb - 0.09, yb + 0.10, "limestone", 0.40)
    for yb in (y_plinth_top, y_f1_belt, y_f2_belt):
        box_uv(cu0 - 0.10, cu1 + 0.10, cv0 - 0.10, cv1 + 0.10, yb - 0.09, yb + 0.10, "limestone", 0.40)

    # Alternating ashlar corner quoins on exposed outer corners (skip turret junction!)
    for uq, vq in [(mu1, mv0), (mu1, mv1), (mu0, mv1)]:
        px, pz = pt2(uq, vq)
        _add_corner_quoins(mb, px, pz, y_plinth_top, y_eave - 0.15, u_ax, v_ax)
    for uq, vq in [(cu0, cv0), (cu0, cv1)]:
        px, pz = pt2(uq, vq)
        _add_corner_quoins(mb, px, pz, y_plinth_top, y_eave - 1.0, u_ax, v_ax)

    # 3. Walled Courtyard Enclosure + Grand Arched Limestone Entry Portal ("1505")
    # SE street-front enclosure wall (v in [-5.6, -4.6]) with grand portal centered at u = 3.2
    # Plinth split cleanly LEFT and RIGHT of portal opening so door_oak runs unburied to the threshold!
    w_top = 39.05
    box_uv(-1.2, 2.02, -5.6, -4.6, y_base, 35.60, "plinth", 0.30)
    box_uv(4.38, 7.6, -5.6, -4.6, y_base, 35.60, "plinth", 0.30)
    box_uv(2.02, 4.38, -5.6, -4.6, y_base, 34.44, "plinth", 0.30)
    box_uv(-1.2, 1.85, -5.55, -4.65, 35.60, w_top, "limewash", 0.24)
    box_uv(4.55, 7.6, -5.55, -4.65, 35.60, w_top, "limewash", 0.24)
    box_uv(1.85, 4.55, -5.55, -4.65, 37.30, w_top, "limewash", 0.24)
    # Stone coping cap along courtyard wall
    box_uv(-1.30, 7.72, -5.68, -4.52, w_top, w_top + 0.26, "limestone", 0.40)
    # NE return courtyard wall tying enclosure neatly back to MainWing
    box_uv(7.0, 7.9, -5.55, 0.35, y_base, 35.60, "plinth", 0.30)
    box_uv(7.05, 7.85, -5.50, 0.30, 35.60, w_top, "limewash", 0.24)
    box_uv(6.95, 8.0, -5.60, 0.40, w_top, w_top + 0.26, "limestone", 0.40)

    # Portal stonework: jambs, voussoirs, keystone, studded oak doors, threshold steps
    pc = pt3(3.2, 34.45, -5.58)
    for sgn in (-1.0, 1.0):
        mb.add_oriented_box(v_add(pt3(3.2 + sgn * 1.38, 35.85, -5.58), (0, 0, 0)),
                            u_ax, neg_v, 0.42, 2.95, 0.42, "limestone", 0.45)
        # Engaged Renaissance pilaster cap
        mb.add_oriented_box(pt3(3.2 + sgn * 1.38, 37.28, -5.64),
                            u_ax, neg_v, 0.54, 0.22, 0.50, "limestone", 0.45)
    # True semicircular voussoir arch ring
    mb.add_oriented_arch_voussoirs(pt3(3.2, 37.28, -5.60), u_ax, neg_v, 1.18, 1.62, 0.44, 11, "limestone", 0.22)
    mb.add_oriented_spandrel(pt3(3.2, 37.28, -5.45), u_ax, neg_v, 1.48, 1.54, 1.72, 0.36, 10, "limewash", 0.26)
    # Studded dark oak double door leaf + dark recessed threshold backing
    mb.add_oriented_box(pt3(3.2, 35.85, -5.32), u_ax, neg_v, 2.40, 2.85, 0.14, "door_oak", 0.42)
    # Top semicircular door tympanum (dark recessed panel)
    mb.add_oriented_arch_voussoirs(pt3(3.2, 37.25, -5.30), u_ax, neg_v, 0.05, 1.22, 0.12, 9, "door_oak", 0.0)
    # Stone threshold steps submerged cleanly down to y_base so portal NEVER floats!
    box_uv(1.55, 4.85, -6.15, -5.45, y_base, 34.44, "plinth", 0.38)
    box_uv(1.75, 4.65, -6.02, -5.52, 34.38, 34.50, "limestone", 0.45)
    # Heraldic Supersaxo escutcheon + "1505" tablet seated CLEANLY ABOVE the coping cap!
    mb.add_oriented_box(pt3(3.2, 40.02, -5.18), u_ax, neg_v, 1.38, 1.46, 0.68, "limestone", 0.45)
    mb.add_oriented_box(pt3(3.2, 39.32, -5.22), u_ax, neg_v, 1.56, 0.18, 0.80, "limestone", 0.45)
    mb.add_graphic_quad("supersaxo_crest_portal", pt3(3.2, 40.06, -5.54), neg_v, 1.08, 1.24, "crest")
    # Small decorative stone pediment over the crest
    for sgn in (-1.0, 1.0):
        p_b = pt3(3.2 + sgn * 0.82, 40.76, -5.22)
        p_a = pt3(3.2, 41.20, -5.22)
        vf, vb = v_scale(neg_v, 0.42), v_scale(neg_v, -0.34)
        th = (0.0, 0.12, 0.0)
        mb.add_closed_polyhedron(
            [v_add(p_b, vb), v_add(p_a, vb), v_add(v_add(p_a, th), vb), v_add(v_add(p_b, th), vb),
             v_add(p_b, vf), v_add(p_a, vf), v_add(v_add(p_a, th), vf), v_add(v_add(p_b, th), vf)],
            [[3, 2, 1, 0], [4, 5, 6, 7], [0, 1, 5, 4], [1, 2, 6, 5], [2, 3, 7, 6], [3, 0, 4, 7]],
            "limestone",
        )

    # 4. Projecting Octagonal Spiral Stair Turret (tourelle d'angle) at Courtyard Junction
    tcx, tcz = pt2(-0.35, -0.15)
    turret_r = 2.02
    y_t_corbel = 46.85
    y_t_eave = 49.05
    y_t_apex = 52.85
    mb.add_cylinder(tcx, tcz, y_base, y_plinth_top + 0.35, turret_r + 0.12, turret_r + 0.08, 8, "plinth", rot_rad=math.pi / 8, uv_scale=0.30)
    mb.add_cylinder(tcx, tcz, y_plinth_top + 0.35, y_t_corbel, turret_r, turret_r, 8, "limewash", rot_rad=math.pi / 8, uv_scale=0.26)
    # Stepped carved stone corbel ring around top of turret
    mb.add_cylinder(tcx, tcz, y_t_corbel, y_t_corbel + 0.24, turret_r + 0.04, turret_r + 0.16, 8, "limestone", rot_rad=math.pi / 8, uv_scale=0.45)
    mb.add_cylinder(tcx, tcz, y_t_corbel + 0.24, y_t_corbel + 0.48, turret_r + 0.16, turret_r + 0.28, 8, "limestone", rot_rad=math.pi / 8, uv_scale=0.45)
    mb.add_cylinder(tcx, tcz, y_t_corbel + 0.48, y_t_eave, turret_r + 0.22, turret_r + 0.22, 8, "limewash", rot_rad=math.pi / 8, uv_scale=0.30)
    mb.add_cylinder(tcx, tcz, y_t_eave - 0.18, y_t_eave + 0.05, turret_r + 0.32, turret_r + 0.38, 8, "limestone", rot_rad=math.pi / 8, uv_scale=0.45)
    # Staggered spiral-stair lancet windows DEAD CENTER on flat octagonal turret faces (face normal = k * 45 deg)
    face_r = turret_r * math.cos(math.pi / 8)
    face_r_top = (turret_r + 0.22) * math.cos(math.pi / 8)
    for ang_deg, wy, rad_use in [(0, 38.0, face_r), (45, 39.8, face_r), (90, 41.6, face_r),
                                  (0, 43.4, face_r), (45, 45.2, face_r), (45, 48.0, face_r_top), (90, 48.0, face_r_top)]:
        ar = math.radians(ang_deg)
        fn = (math.cos(ar), 0.0, math.sin(ar))
        ft = (-math.sin(ar), 0.0, math.cos(ar))
        wc = (tcx + fn[0] * (rad_use - 0.02), wy, tcz + fn[2] * (rad_use - 0.02))
        _add_renaissance_window(mb, wc, ft, fn, 0.56, 1.05, mullion=False, grille=(wy < 39.0), shutters=False)
    # Steep octagonal lauze slate spire + gilded orb & weathervane finial
    spire_base = [(tcx + math.cos(math.pi / 8 + 2 * math.pi * i / 8) * (turret_r + 0.55),
                   tcz + math.sin(math.pi / 8 + 2 * math.pi * i / 8) * (turret_r + 0.55)) for i in range(8)]
    mb.add_pyramid(spire_base, y_t_eave + 0.02, (tcx, y_t_apex, tcz), "lauze_roof", uv_scale=0.35)
    # Finial mast + gilt ball + pennant
    mb.add_cylinder(tcx, tcz, y_t_apex - 0.10, y_t_apex + 1.25, 0.045, 0.022, 6, "iron_dark")
    mb.add_cylinder(tcx, tcz, y_t_apex + 0.38, y_t_apex + 0.62, 0.13, 0.13, 8, "gold")
    mb.add_oriented_box((tcx + 0.25 * ux, y_t_apex + 0.98, tcz + 0.25 * uz), u_ax, v_ax, 0.52, 0.24, 0.025, "gold")

    # 5. Open Carved Valais Larch Timber Gallery / Loggia (courtyard side of MainWing!)
    # Recessed shaded arcade gallery facing SE courtyard (u in [1.9, 7.6], y from f1_belt to f2_belt)
    gal_u0, gal_u1 = 1.95, 7.55
    mb.add_oriented_box(pt3(0.5 * (gal_u0 + gal_u1), y_f1_belt + 0.16, -0.35), u_ax, v_ax,
                        gal_u1 - gal_u0 + 0.20, 0.30, 1.35, "timber", 0.35)
    # Carved larch gallery railing balustrade + knee-braced chamfered posts
    mb.add_oriented_box(pt3(0.5 * (gal_u0 + gal_u1), y_f1_belt + 1.18, -0.88), u_ax, v_ax,
                        gal_u1 - gal_u0 + 0.10, 0.11, 0.14, "timber", 0.45)
    post_us = [gal_u0 + i * (gal_u1 - gal_u0) / 4.0 for i in range(5)]
    for pu in post_us:
        mb.add_oriented_box(pt3(pu, 0.5 * (y_f1_belt + y_f2_belt), -0.88), u_ax, v_ax, 0.18, y_f2_belt - y_f1_belt, 0.18, "timber", 0.45)
        # Diagonal carved timber knee braces
        for sgn in (-1.0, 1.0):
            if (sgn < 0 and pu == post_us[0]) or (sgn > 0 and pu == post_us[-1]):
                continue
            mb.add_oriented_box(pt3(pu + sgn * 0.28, y_f2_belt - 0.32, -0.88), u_ax, v_ax, 0.52, 0.12, 0.12, "timber", 0.50)
    # Balusters between posts
    for bi in range(20):
        bu = gal_u0 + 0.14 + bi * ((gal_u1 - gal_u0 - 0.28) / 19.0)
        mb.add_oriented_box(pt3(bu, y_f1_belt + 0.72, -0.88), u_ax, v_ax, 0.065, 0.88, 0.065, "timber", 0.50)
    # Supporting floor corbels underneath the gallery overhang
    for pu in post_us:
        mb.add_oriented_box(pt3(pu, y_f1_belt - 0.26, -0.45), u_ax, v_ax, 0.20, 0.42, 0.95, "timber", 0.45)
    # Timber fascia beam at gallery ceiling
    mb.add_oriented_box(pt3(0.5 * (gal_u0 + gal_u1), y_f2_belt - 0.10, -0.88), u_ax, v_ax,
                        gal_u1 - gal_u0 + 0.20, 0.24, 0.22, "timber", 0.40)

    # 6. Recessed Renaissance Stone-Mullioned Windows across ALL visible facades
    # Courtyard-facing MainWing front (v = mv0 = 0.2, facing neg_v)
    for uw in (2.8, 4.75, 6.7):
        _add_renaissance_window(mb, pt3(uw, 37.55, mv0), u_ax, neg_v, 1.05, 1.55, mullion=True, grille=True)
        _add_renaissance_window(mb, pt3(uw, 40.85, mv0), u_ax, neg_v, 1.08, 1.80, mullion=True, shutters=False)
        _add_renaissance_window(mb, pt3(uw, 44.30, mv0), u_ax, neg_v, 1.10, 1.75, mullion=True, shutters=True)
    # Rear NW MainWing street facade (v = mv1 = 6.8, facing v_ax)
    for uw in (-4.8, -2.0, 0.8, 3.6, 6.4):
        _add_renaissance_window(mb, pt3(uw, 37.55, mv1), u_ax, v_ax, 1.00, 1.48, mullion=True, grille=True)
        _add_renaissance_window(mb, pt3(uw, 40.90, mv1), u_ax, v_ax, 1.05, 1.72, mullion=True, shutters=(uw in (-2.0, 3.6)))
        _add_renaissance_window(mb, pt3(uw, 44.30, mv1), u_ax, v_ax, 1.05, 1.72, mullion=True, shutters=(uw in (-4.8, 0.8, 6.4)))
    # NE MainWing gable/street end (u = mu1 = 8.2, facing u_ax)
    for vw in (2.0, 4.9):
        _add_renaissance_window(mb, pt3(mu1, 37.55, vw), neg_v, u_ax, 0.98, 1.48, mullion=True, grille=True)
        _add_renaissance_window(mb, pt3(mu1, 40.90, vw), neg_v, u_ax, 1.05, 1.75, mullion=True, shutters=True)
        _add_renaissance_window(mb, pt3(mu1, 44.30, vw), neg_v, u_ax, 1.05, 1.72, mullion=True, shutters=True)
    # SW MainWing end (u = mu0 = -6.8, facing neg_u)
    for vw in (2.5, 4.9):
        _add_renaissance_window(mb, pt3(mu0, 40.90, vw), v_ax, neg_u, 1.02, 1.70, mullion=True, shutters=True)
        _add_renaissance_window(mb, pt3(mu0, 44.30, vw), v_ax, neg_u, 1.02, 1.68, mullion=True)
    # Return Courtyard Wing facades
    for vw in (-2.4, -0.8):
        _add_renaissance_window(mb, pt3(cu0, 40.85, vw), v_ax, neg_u, 0.96, 1.62, mullion=True, shutters=True)
        _add_renaissance_window(mb, pt3(cu0, 44.05, vw), v_ax, neg_u, 0.96, 1.55, mullion=True)
    for uw in (-6.2, -3.2):
        _add_renaissance_window(mb, pt3(uw, 37.55, cv0), u_ax, neg_v, 0.96, 1.45, mullion=True, grille=True)
        _add_renaissance_window(mb, pt3(uw, 40.85, cv0), u_ax, neg_v, 1.00, 1.68, mullion=True, shutters=True)
        _add_renaissance_window(mb, pt3(uw, 44.05, cv0), u_ax, neg_v, 1.00, 1.60, mullion=True)
    _add_renaissance_window(mb, pt3(cu1, 40.85, -2.5), neg_v, u_ax, 0.95, 1.65, mullion=True)

    # 7. Deep Overhanging Valais Lauze Eaves + Exposed Carved Rafter Tails + Roofs
    ov_m = 0.88
    ov_c = 0.78
    # Exposed timber eaves soffit + rafter tails along MainWing
    for ru in np.linspace(mu0 - 0.35, mu1 + 0.35, 14):
        for rv_edge, fn in [(mv0 - ov_m * 0.45, neg_v), (mv1 + ov_m * 0.45, v_ax)]:
            mb.add_oriented_box(pt3(float(ru), y_eave - 0.08, rv_edge), u_ax, fn, 0.14, 0.18, ov_m + 0.10, "timber", 0.50)
    for rv in np.linspace(mv0, mv1, 7):
        for ru_edge, fn in [(mu0 - ov_m * 0.45, neg_u), (mu1 + ov_m * 0.45, u_ax)]:
            mb.add_oriented_box(pt3(ru_edge, y_eave - 0.08, float(rv)), v_ax, fn, 0.14, 0.18, ov_m + 0.10, "timber", 0.50)
    mb.add_oriented_hip_roof(pt2, mu0 - ov_m, mu1 + ov_m, mv0 - ov_m, mv1 + ov_m, y_eave, y_ridge, 3.10, "lauze_roof", 0.28)
    # Return courtyard wing roof (intersecting neatly slightly lower than main ridge)
    mb.add_oriented_hip_roof(pt2, cu0 - ov_c, cu1 + ov_c, cv0 - ov_c, cv1 + 1.25, y_eave - 0.85, y_ridge - 1.20, 2.20, "lauze_roof", 0.28)
    # Copper ridge flashing caps
    mb.add_oriented_box(pt3(0.5 * (mu0 + mu1), y_ridge + 0.07, 0.5 * (mv0 + mv1)), u_ax, v_ax,
                        (mu1 - mu0) + 2 * ov_m - 6.0, 0.18, 0.26, "copper", 0.50)
    # 2 Tall Masonry Chimney Stacks with Stone Caps
    for chu, chv, ch_top in [(4.8, 5.2, 51.30), (-4.6, 5.0, 50.95)]:
        box_uv(chu - 0.45, chu + 0.45, chv - 0.45, chv + 0.45, y_eave + 1.40, ch_top, "limewash", 0.35)
        box_uv(chu - 0.56, chu + 0.56, chv - 0.56, chv + 0.56, ch_top, ch_top + 0.22, "limestone", 0.45)
        box_uv(chu - 0.38, chu + 0.38, chv - 0.38, chv + 0.38, ch_top + 0.22, ch_top + 0.44, "void_dark", 0.45)
    # 2 Hipped lauze dormer windows on MainWing SE & NW slopes
    for du, dv, fn in [(4.6, mv0 + 0.85, neg_v), (-1.8, mv1 - 0.85, v_ax)]:
        dc = pt3(du, y_eave + 1.25, dv)
        mb.add_oriented_box(dc, u_ax, fn, 1.38, 1.35, 1.45, "limewash", 0.35)
        mb.add_oriented_box(v_add(dc, v_scale(fn, 0.72)), u_ax, fn, 0.82, 0.96, 0.08, "glass", 0.80)
        mb.add_oriented_box(v_add(dc, (0, 0.74, 0)), u_ax, fn, 1.66, 0.20, 1.72, "lauze_roof", 0.40)

    return mb.finish()


# ---------------------------------------------------------------------------
# LANDMARK 2: La Grenette (bid=226, 1865 Emile Vuilloud grain-market hall)
# ---------------------------------------------------------------------------

def build_la_grenette(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    mb = MeshBuilder("la_grenette_sion", mats, GRENETTE_ORIGIN)

    # Align strictly with bid=226's Rue du Grand-Pont west frontage edge:
    # (-170.16, -224.78) -> (-168.00, -200.77) (24.1 m long along west side!)
    dx, dz = -168.00 - (-170.16), -200.77 - (-224.78)
    ln = math.hypot(dx, dz)
    sx, sz = dx / ln, dz / ln       # +s points South along Rue du Grand-Pont
    wx, wz = sz, -sx
    if wx > 0:
        wx, wz = -wx, -wz           # +w points West outward onto Rue du Grand-Pont!
    s_ax = (sx, 0.0, sz)
    w_ax = (wx, 0.0, wz)
    e_ax = (-wx, 0.0, -wz)
    n_ax = (-sx, 0.0, -sz)

    # Center anchored cleanly inside bid=226 hull (west wall ~0.45 m inside west edge!)
    cx, cz = -163.55, -213.25

    def pt2(s: float, w: float) -> tuple[float, float]:
        return (cx + s * sx + w * wx, cz + s * sz + w * wz)

    def pt3(s: float, y: float, w: float) -> tuple[float, float, float]:
        return (cx + s * sx + w * wx, y, cz + s * sz + w * wz)

    def box_sw(s0: float, s1: float, w0: float, w1: float, y0: float, y1: float, mat: str, uv_scale: float = 0.25):
        mb.add_prism([pt2(s0, w0), pt2(s1, w0), pt2(s1, w1), pt2(s0, w1)], y0, y1, mat, uv_scale=uv_scale)

    # Real DTM around bid=226: 33.51 .. 35.19 m -> base submerged -2.51 m below lowest DTM!
    y_base = 31.00
    y_plinth_top = 34.45
    y_arc_spring = 37.90
    y_belt = 40.35
    y_frieze_bot = 46.45
    y_cornice_top = 47.65
    y_ridge = 50.85

    # Footprint bounds (21.6 m long x 10.6 m deep -> eaves stay strictly inside bid=226 AABB!)
    s_lo, s_hi = -10.8, 10.8
    w_east, w_west = -5.3, 5.3

    # 1. Submerged Granite Plinth Base & Recessed Market Arcade Core
    # Ground-floor core recessed ~1.30 m behind outer granite arcade piers!
    box_sw(s_lo - 0.14, s_hi + 0.14, w_east - 0.14, w_west + 0.14, y_base, y_plinth_top, "plinth", 0.30)
    # Recessed gallery inner wall (dark shadowed stone vault backing behind the 6 open arches!)
    box_sw(s_lo + 1.25, s_hi - 1.25, w_east + 0.02, w_west - 1.32, y_base, y_belt - 0.10, "gallery_dark", 0.25)
    # Dark stone arcade ceiling soffit slab recessed inside spandrel (NEVER pokes out through facade!)
    box_sw(s_lo + 0.45, s_hi - 0.45, w_east + 0.30, w_west - 0.68, y_belt - 0.35, y_belt - 0.04, "gallery_dark", 0.30)

    # 2. Grand 6-Bay Neoclassical Granite Arcade (West Rue du Grand-Pont Front!)
    n_bays_w = 6
    span_w = (s_hi - s_lo - 0.90) / n_bays_w   # ~3.45 m per bay
    pier_w = 0.72
    r_arch = (span_w - pier_w) * 0.5            # ~1.36 m clear radius

    for i in range(n_bays_w + 1):
        ps = s_lo + 0.45 + i * span_w
        # Sturdy dressed Valais granite pier
        pw_s = 0.88 if i in (0, n_bays_w) else pier_w
        mb.add_oriented_box(pt3(ps, 0.5 * (y_base + y_arc_spring), w_west - 0.38), s_ax, w_ax, pw_s, y_arc_spring - y_base, 0.78, "granite", 0.38)
        # Chamfered plinth collar + Tuscan/Doric impost capital block
        mb.add_oriented_box(pt3(ps, y_plinth_top + 0.14, w_west - 0.38), s_ax, w_ax, pw_s + 0.18, 0.30, 0.96, "plinth", 0.45)
        mb.add_oriented_box(pt3(ps, y_arc_spring - 0.14, w_west - 0.38), s_ax, w_ax, pw_s + 0.22, 0.28, 1.00, "limestone", 0.45)
        mb.add_oriented_box(pt3(ps, y_arc_spring + 0.05, w_west - 0.38), s_ax, w_ax, pw_s + 0.30, 0.12, 1.08, "limestone", 0.45)

    for i in range(n_bays_w):
        bs = s_lo + 0.45 + (i + 0.5) * span_w
        # True semicircular dressed-stone voussoir arch ring + proud keystone
        mb.add_oriented_arch_voussoirs(pt3(bs, y_arc_spring, w_west - 0.36), s_ax, w_ax, r_arch, r_arch + 0.34, 0.72, 11, "limestone", 0.16)
        # Masonry spandrel cleanly filling arch crown up to belt course
        mb.add_oriented_spandrel(pt3(bs, y_arc_spring, w_west - 0.36), s_ax, w_ax, span_w * 0.5, r_arch + 0.30, y_belt - y_arc_spring, 0.68, 10, "limestone", 0.26)
        # Grand Cafe de la Grenette warm timber & glass storefront recessed inside the arcade!
        store_w = span_w - pier_w - 0.10
        mb.add_oriented_box(pt3(bs, 36.45, w_west - 1.32), s_ax, w_ax, store_w, 4.25, 0.12, "cafe_glass", 0.45)
        mb.add_oriented_box(pt3(bs, 37.92, w_west - 1.27), s_ax, w_ax, store_w + 0.08, 0.18, 0.20, "timber_dark", 0.45)
        # Timber wainscot base + mullions + double oak door frame in alternate bays
        mb.add_oriented_box(pt3(bs, y_base * 0.5 + 17.50, w_west - 1.28), s_ax, w_ax, store_w + 0.08, 35.00 - y_base, 0.18, "timber_dark", 0.40)
        if i in (2, 3):
            mb.add_oriented_box(pt3(bs, 35.80, w_west - 1.26), s_ax, w_ax, 1.45, 2.75, 0.16, "door_oak", 0.42)

    # 3. 2-Bay Return Arcades on North & South End Elevations (3/4 street corner richness!)
    for end_s, out_n, in_s in [(s_lo + 0.40, n_ax, +1.0), (s_hi - 0.40, s_ax, -1.0)]:
        span_end = (w_west - w_east - 1.0) / 2.0
        for j in range(3):
            pw = w_east + 0.50 + j * span_end
            if j == 2:
                continue  # west corner pier already placed
            mb.add_oriented_box(pt3(end_s, 0.5 * (y_base + y_arc_spring), pw), w_ax, out_n, 0.78, y_arc_spring - y_base, 0.76, "granite", 0.38)
            mb.add_oriented_box(pt3(end_s, y_arc_spring - 0.12, pw), w_ax, out_n, 0.96, 0.28, 0.94, "limestone", 0.45)
        for j in range(2):
            bw = w_east + 0.50 + (j + 0.5) * span_end
            re = (span_end - 0.76) * 0.5
            mb.add_oriented_arch_voussoirs(pt3(end_s, y_arc_spring, bw), w_ax, out_n, re, re + 0.32, 0.72, 11, "limestone", 0.14)
            mb.add_oriented_spandrel(pt3(end_s, y_arc_spring, bw), w_ax, out_n, span_end * 0.5, re + 0.28, y_belt - y_arc_spring, 0.68, 10, "limestone", 0.26)
            mb.add_oriented_box(pt3(end_s + in_s * 0.90, 36.15, bw), w_ax, out_n, span_end - 0.85, 3.65, 0.12, "cafe_glass", 0.45)

    # Rear East ground floor wall (solid rusticated limestone with subtle service bays)
    box_sw(s_lo, s_hi, w_east, w_east + 0.75, y_base, y_belt, "limestone", 0.25)
    for i in range(n_bays_w):
        bs = s_lo + 0.45 + (i + 0.5) * span_w
        mb.add_oriented_box(pt3(bs, 36.45, w_east - 0.04), s_ax, e_ax, 1.55, 2.55, 0.08, "glass", 0.60)

    # 4. Crisp Molded Belt Course / Entablature Band Above Arcade
    box_sw(s_lo - 0.22, s_hi + 0.22, w_east - 0.22, w_west + 0.22, y_belt - 0.06, y_belt + 0.28, "limestone", 0.38)
    box_sw(s_lo - 0.30, s_hi + 0.30, w_east - 0.30, w_west + 0.30, y_belt + 0.28, y_belt + 0.44, "limestone", 0.42)

    # 5. Upper Civic Gallery Floor (Ferme-Asile Piano Nobile)
    box_sw(s_lo, s_hi, w_east, w_west, y_belt + 0.42, y_frieze_bot, "stucco", 0.22)
    # Alternating dressed ashlar corner quoins on all 4 corners
    for sq, wq in [(s_lo, w_east), (s_hi, w_east), (s_hi, w_west), (s_lo, w_west)]:
        px, pz = pt2(sq, wq)
        _add_corner_quoins(mb, px, pz, y_belt + 0.42, y_frieze_bot - 0.08, s_ax, w_ax)

    # 6 Tall Symmetrical Classical Gallery Windows (West front + East rear)
    for i in range(n_bays_w):
        bs = s_lo + 0.45 + (i + 0.5) * span_w
        ped = "tri" if (i % 2 == 0) else "seg"
        _add_classical_window(mb, pt3(bs, 43.35, w_west), s_ax, w_ax, 1.52, 3.05, pediment=ped, juliette=True)
        _add_classical_window(mb, pt3(bs, 43.35, w_east), s_ax, e_ax, 1.48, 2.90, pediment=ped, juliette=False)
    # 2 Return Classical Windows on North & South end facades
    for end_s, out_n in [(s_lo, n_ax), (s_hi, s_ax)]:
        for bw in (-2.25, 2.25):
            _add_classical_window(mb, pt3(end_s, 43.35, bw), w_ax, out_n, 1.50, 3.00, pediment="tri", juliette=True)

    # 6. Classical Dentil Cornice + "LA GRENETTE · 1865" Frieze Plaque!
    box_sw(s_lo - 0.14, s_hi + 0.14, w_east - 0.14, w_west + 0.14, y_frieze_bot, y_frieze_bot + 0.18, "limestone", 0.45)
    box_sw(s_lo - 0.06, s_hi + 0.06, w_east - 0.06, w_west + 0.06, y_frieze_bot + 0.18, y_frieze_bot + 0.78, "stucco", 0.30)
    # Crisp Dentil Block Course all around all 4 facades!
    dent_y = y_frieze_bot + 0.88
    for ds in np.linspace(s_lo + 0.15, s_hi - 0.15, 36):
        mb.add_oriented_box(pt3(float(ds), dent_y, w_west + 0.18), s_ax, w_ax, 0.24, 0.20, 0.24, "limestone", 0.55)
        mb.add_oriented_box(pt3(float(ds), dent_y, w_east - 0.18), s_ax, e_ax, 0.24, 0.20, 0.24, "limestone", 0.55)
    for dw in np.linspace(w_east + 0.15, w_west - 0.15, 18):
        mb.add_oriented_box(pt3(s_lo - 0.18, dent_y, float(dw)), w_ax, n_ax, 0.24, 0.20, 0.24, "limestone", 0.55)
        mb.add_oriented_box(pt3(s_hi + 0.18, dent_y, float(dw)), w_ax, s_ax, 0.24, 0.20, 0.24, "limestone", 0.55)
    # Projecting classical crown cornice slab
    box_sw(s_lo - 0.42, s_hi + 0.42, w_east - 0.42, w_west + 0.42, y_frieze_bot + 0.96, y_cornice_top, "limestone", 0.40)

    # Carved "LA GRENETTE · 1865" frieze plaque centered on the Rue du Grand-Pont facade!
    mb.add_oriented_box(pt3(0.0, y_belt + 0.80, w_west + 0.12), s_ax, w_ax, 5.20, 0.88, 0.18, "limestone", 0.45)
    mb.add_graphic_quad("la_grenette_plaque_west", pt3(0.0, y_belt + 0.80, w_west + 0.22), w_ax, 4.90, 0.72, "plaque")

    # 7. Steep Hipped Valaisan Lauze Slate Roof + Dormers + Central Clocheton Lantern
    ov = 0.52
    mb.add_oriented_hip_roof(pt2, s_lo - ov, s_hi + ov, w_east - ov, w_west + ov, y_cornice_top, y_ridge, 4.90, "lauze_roof", 0.28)
    # Dark copper ridge flashing cap
    mb.add_oriented_box(pt3(0.0, y_ridge + 0.08, 0.0), s_ax, w_ax, 12.6, 0.18, 0.28, "copper", 0.45)
    # 2 Symmetric Hipped Lauze Dormer Lucarnes on West Rue du Grand-Pont slope
    for ds in (-5.2, 5.2):
        dc = pt3(ds, y_cornice_top + 1.15, w_west - 1.55)
        mb.add_oriented_box(dc, s_ax, w_ax, 1.85, 1.55, 1.85, "stucco", 0.32)
        mb.add_oriented_box(v_add(dc, v_scale(w_ax, 0.93)), s_ax, w_ax, 1.05, 1.08, 0.08, "glass", 0.75)
        mb.add_oriented_box(v_add(dc, (0, 0.84, 0)), s_ax, w_ax, 2.20, 0.22, 2.18, "lauze_roof", 0.38)
    # 2 Tall Masonry Chimney Stacks with Stone Caps
    for cs in (-7.2, 7.2):
        box_sw(cs - 0.48, cs + 0.48, -2.4, -1.45, y_cornice_top + 1.2, 51.60, "stucco", 0.35)
        box_sw(cs - 0.60, cs + 0.60, -2.52, -1.33, 51.60, 51.84, "limestone", 0.45)
    # Iconic Central Quadrangular Lantern / Clocheton with Slate Pyramidal Cap & Weathervane!
    lan_h = 1.65
    box_sw(-1.12, 1.12, -1.12, 1.12, y_ridge - 0.55, y_ridge + lan_h, "limestone", 0.40)
    box_sw(-1.26, 1.26, -1.26, 1.26, y_ridge + lan_h, y_ridge + lan_h + 0.20, "limestone", 0.45)
    # Framed louvered openings on the central clocheton lantern
    for fn, tn in [(w_ax, s_ax), (e_ax, s_ax), (s_ax, w_ax), (n_ax, w_ax)]:
        lc = v_add(pt3(0.0, y_ridge + 0.88, 0.0), v_scale(fn, 1.13))
        mb.add_oriented_box(lc, tn, fn, 0.96, 1.06, 0.08, "gallery_dark", 0.50)
        for slat_y in (-0.32, -0.10, 0.12, 0.34):
            mb.add_oriented_box(v_add(lc, (0.0, slat_y, 0.05 * fn[2]) if abs(fn[2]) > 0.5 else (0.05 * fn[0], slat_y, 0.0)),
                                tn, fn, 0.92, 0.07, 0.08, "timber_dark", 0.50)
    lan_base = [pt2(-1.42, -1.42), pt2(1.42, -1.42), pt2(1.42, 1.42), pt2(-1.42, 1.42)]
    apex = pt3(0.0, y_ridge + lan_h + 1.95, 0.0)
    mb.add_pyramid(lan_base, y_ridge + lan_h + 0.20, apex, "lauze_roof", 0.38)
    mb.add_cylinder(apex[0], apex[2], apex[1] - 0.08, apex[1] + 1.20, 0.045, 0.022, 6, "iron_dark")
    mb.add_cylinder(apex[0], apex[2], apex[1] + 0.35, apex[1] + 0.60, 0.13, 0.13, 8, "gold")
    mb.add_oriented_box(v_add(apex, (0.28 * sx, 0.95, 0.28 * sz)), s_ax, w_ax, 0.56, 0.25, 0.025, "gold")

    return mb.finish()


# ---------------------------------------------------------------------------
# Strict Footprint Containment & Neighbor 3D AABB Clearance Assertion
# ---------------------------------------------------------------------------

def verify_glb_and_neighbors(glb_path: Path, origin: tuple[float, float, float],
                             target_bid: int, map_dir: Path, strict_aabb_zero: bool = True):
    assert target_bid not in EXISTING_REPLACED_BIDS, f"BID {target_bid} collides with existing 30 replaced BIDs!"

    raw = glb_path.read_bytes()
    sz = len(raw)
    magic, ver, length = struct.unpack_from("<4sII", raw, 0)
    assert magic == b"glTF" and ver == 2 and length == sz
    json_len, json_type = struct.unpack_from("<II", raw, 12)
    assert json_type == 0x4E4F534A
    doc = json.loads(raw[20:20 + json_len].decode("utf-8"))
    bin_data = raw[20 + json_len + 8:]

    # 1. Zero Draco/meshopt/KTX2 extensions
    exts = set(doc.get("extensionsUsed", [])) | set(doc.get("extensionsRequired", []))
    forbidden = {"KHR_draco_mesh_compression", "EXT_meshopt_compression", "KHR_texture_basisu"}
    assert not (exts & forbidden), f"Forbidden extensions in {glb_path.name}: {exts & forbidden}"

    # 2. doubleSided == false on ALL materials
    for mat in doc.get("materials", []):
        assert mat.get("doubleSided", False) is False, f"Material {mat.get('name')} has doubleSided=True!"

    # 3. Embedded JPEGs only + blank-albedo guard
    for img in doc.get("images", []):
        assert img.get("mimeType") == "image/jpeg", f"Non-JPEG image: {img.get('mimeType')}"
        assert "bufferView" in img and "uri" not in img
        if img.get("name", "").endswith("_albedo"):
            bvl = doc["bufferViews"][img["bufferView"]]["byteLength"]
            assert bvl > 1500, f"Suspiciously blank albedo JPEG {img.get('name')}: {bvl} B!"

    # 4. Extract world-space vertices & triangle count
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

    # 5. Load buildings_cga.bin + exact RCGA neighbor vertex clouds for tiles (6,6),(7,6),(6,7),(7,7)
    braw = (map_dir / "buildings_cga.bin").read_bytes()
    _, _, bc, _, _, _, _, _, _ = struct.unpack_from("<4sIIIIf32sII", braw, 0)
    body = zlib.decompress(braw[64:])
    target_box = None
    nbrs = []
    for i in range(bc):
        rec = struct.unpack_from("<HBBBBBBII3f3fffQIHH", body, i * 64)
        bid, tx, tz, _, _, _, _, _, _, minx, miny, minz, maxx, maxy, maxz, gy, ry, _, _, _, _ = rec
        if bid == target_bid:
            target_box = (minx, miny, minz, maxx, maxy, maxz)
        else:
            nbrs.append((bid, tx, tz, minx, miny, minz, maxx, maxy, maxz))
    assert target_box is not None
    t_minx, t_miny, t_minz, t_maxx, t_maxy, t_maxz = target_box

    out_x = int(((verts_w[:, 0] < t_minx - 0.01) | (verts_w[:, 0] > t_maxx + 0.01)).sum())
    out_z = int(((verts_w[:, 2] < t_minz - 0.01) | (verts_w[:, 2] > t_maxz + 0.01)).sum())

    rcga_pts: dict[int, np.ndarray] = {}
    for tx in (6, 7):
        for tz in (6, 7):
            p = map_dir / "tiles" / f"city_{tx}_{tz}.rcga"
            if not p.exists():
                continue
            rdata = p.read_bytes()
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

    aabb_hits = []
    real_mesh_hits = []
    min_nbr_dist = 999.0
    closest_nbr = -1
    for bid, tx, tz, minx, miny, minz, maxx, maxy, maxz in nbrs:
        if maxx < t_minx - 6.0 or minx > t_maxx + 6.0 or maxz < t_minz - 6.0 or minz > t_maxz + 6.0:
            continue
        inside = (
            (verts_w[:, 0] > minx) & (verts_w[:, 0] < maxx) &
            (verts_w[:, 1] > miny) & (verts_w[:, 1] < maxy) &
            (verts_w[:, 2] > minz) & (verts_w[:, 2] < maxz)
        )
        c = int(inside.sum())
        if c > 0:
            aabb_hits.append((bid, c))
        np_all = rcga_pts.get(bid)
        if np_all is not None:
            near_n = np_all[
                (np_all[:, 0] > t_minx - 6.0) & (np_all[:, 0] < t_maxx + 6.0) &
                (np_all[:, 2] > t_minz - 6.0) & (np_all[:, 2] < t_maxz + 6.0) &
                (np_all[:, 1] < float(verts_w[:, 1].max()) + 0.5) &
                (np_all[:, 1] > float(verts_w[:, 1].min()) - 0.5)
            ]
            if len(near_n) > 0:
                vy_min, vy_max = float(near_n[:, 1].min()) - 0.5, float(near_n[:, 1].max()) + 0.5
                sub_v = verts_w[(verts_w[:, 1] >= vy_min) & (verts_w[:, 1] <= vy_max)]
                if len(sub_v) > 0:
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

    print(
        f"[verify] {glb_path.name}: {sz / 1024:.1f} KiB, {tris} tris, {len(verts_w)} verts | "
        f"bounds_out=(x:{out_x}, z:{out_z}) | y=[{verts_w[:,1].min():.2f}, {verts_w[:,1].max():.2f}] | "
        f"aabb_hits={aabb_hits} | real_rcga_hits={real_mesh_hits} | min_rcga_d={min_nbr_dist:.2f}m (nbr {closest_nbr})"
    )
    assert out_x == 0 and out_z == 0, f"{glb_path.name} escaped target bid={target_bid} AABB! out_x={out_x} out_z={out_z}"
    assert not real_mesh_hits, f"{glb_path.name} collides with neighbor RCGA geometry: {real_mesh_hits}"
    if strict_aabb_zero:
        assert not aabb_hits, f"{glb_path.name} has vertices inside neighbor 3D AABB: {aabb_hits}"
    return sz, tris, len(verts_w), {
        "aabb_hits": aabb_hits,
        "real_rcga_hits": real_mesh_hits,
        "min_rcga_d": round(min_nbr_dist, 3),
        "closest_nbr": closest_nbr,
        "y_min": round(float(verts_w[:, 1].min()), 2),
        "y_max": round(float(verts_w[:, 1].max()), 2),
    }


# ---------------------------------------------------------------------------
# Blender Verification Render Pass (4 shots: aerial + street close-ups)
# ---------------------------------------------------------------------------

def _look_at(cam_obj: bpy.types.Object, target: tuple[float, float, float]):
    direction = g2b(target) - cam_obj.location
    rot_quat = direction.to_track_quat("-Z", "Y")
    cam_obj.rotation_euler = rot_quat.to_euler()


def _build_terrain_context(map_dir: Path, hm: SionHeightmap, x_range, z_range, mats_cache):
    bm = bmesh.new()
    nx, nz = 24, 24
    xs = np.linspace(x_range[0], x_range[1], nx)
    zs = np.linspace(z_range[0], z_range[1], nz)
    grid = [[bm.verts.new(g2b((float(x), hm.sample(float(x), float(z)), float(z)))) for x in xs] for z in zs]
    for iz in range(nz - 1):
        for ix in range(nx - 1):
            bm.faces.new([grid[iz][ix], grid[iz + 1][ix], grid[iz + 1][ix + 1], grid[iz][ix + 1]])
    mesh = bpy.data.meshes.new("dtm_context")
    bm.to_mesh(mesh)
    bm.free()
    mat = mats_cache.get("dtm")
    if mat is None:
        mat = _build_flat_mat("dtm_cobble", (0.28, 0.255, 0.22, 1.0), metallic=0.0, roughness=0.92)
        mats_cache["dtm"] = mat
    mesh.materials.append(mat)
    obj = bpy.data.objects.new("dtm_context", mesh)
    bpy.context.collection.objects.link(obj)


def _setup_lighting():
    scene = bpy.context.scene
    world = bpy.data.worlds.new("sion_sky")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes["Background"]
    bg.inputs["Color"].default_value = (0.34, 0.48, 0.72, 1.0)
    bg.inputs["Strength"].default_value = 0.90

    # Warm late-afternoon alpine sun from SW illuminating Rue du Grand-Pont & courtyard portal!
    sun_data = bpy.data.lights.new("sun", type="SUN")
    sun_data.energy = 4.2
    sun_data.color = (1.0, 0.93, 0.80)
    sun_obj = bpy.data.objects.new("sun", sun_data)
    scene.collection.objects.link(sun_obj)
    sun_obj.location = g2b((-250.0, 120.0, -160.0))
    _look_at(sun_obj, (-182.0, 38.0, -206.0))

    # Cool alpine sky fill from NE so shadowed arcades & eaves read clearly
    fill_data = bpy.data.lights.new("fill", type="SUN")
    fill_data.energy = 1.05
    fill_data.color = (0.72, 0.84, 1.0)
    fill_obj = bpy.data.objects.new("fill", fill_data)
    scene.collection.objects.link(fill_obj)
    fill_obj.location = g2b((-110.0, 90.0, -270.0))
    _look_at(fill_obj, (-182.0, 38.0, -206.0))


def _load_neighbor_massing(map_dir: Path, exclude_bids: set[int], bbox_xz):
    x0, x1, z0, z1 = bbox_xz
    mat = _build_flat_mat("nbr_mass", (0.46, 0.43, 0.39, 1.0), metallic=0.0, roughness=0.90)
    braw = (map_dir / "buildings_cga.bin").read_bytes()
    _, _, bc, _, _, _, _, _, _ = struct.unpack_from("<4sIIIIf32sII", braw, 0)
    body = zlib.decompress(braw[64:])
    # Load tiles (6,6),(7,6),(6,7),(7,7) actual RCGA geometry for honest context!
    bm = bmesh.new()
    for tx in (6, 7):
        for tz in (6, 7):
            p = map_dir / "tiles" / f"city_{tx}_{tz}.rcga"
            if not p.exists():
                continue
            rdata = p.read_bytes()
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
            for h in rb_hdrs:
                bid, zcnt = h[0], h[1]
                org = np.array(h[3:6], float)
                sc = np.array(h[6:9], float)
                keep = bid not in exclude_bids
                for _ in range(zcnt):
                    rv, ri, cv, ci = shs[sp]
                    sp += 1
                    va = np.frombuffer(rp, "<i2", rv * 8, off).reshape(rv, 8)[:, :3]
                    ia = np.frombuffer(rp, "<u2", ri, off + rv * 16)
                    off += rv * 16 + ri * 2 + cv * 16 + ci * 2
                    if not keep or rv == 0 or ri < 3:
                        continue
                    pts = org + va.astype(float) * sc
                    if pts[:, 0].max() < x0 or pts[:, 0].min() > x1 or pts[:, 2].max() < z0 or pts[:, 2].min() > z1:
                        continue
                    bvs = [bm.verts.new(g2b(p)) for p in pts]
                    for tri in ia.reshape(-1, 3):
                        try:
                            bm.faces.new([bvs[int(tri[0])], bvs[int(tri[1])], bvs[int(tri[2])]])
                        except ValueError:
                            pass
    mesh = bpy.data.meshes.new("nbr_context")
    bm.to_mesh(mesh)
    bm.free()
    mesh.materials.append(mat)
    obj = bpy.data.objects.new("nbr_context", mesh)
    bpy.context.collection.objects.link(obj)


def render_verification_shots(render_dir: Path, map_dir: Path, out_dir: Path):
    render_dir.mkdir(parents=True, exist_ok=True)
    hm = SionHeightmap(map_dir, x_range=(-260.0, -110.0), z_range=(-275.0, -140.0))

    # Build clean Blender verification scene from the ACTUAL EXPORTED .glb files!
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    scene.render.engine = "BLENDER_EEVEE"
    scene.render.resolution_x = 1280
    scene.render.resolution_y = 720
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"

    _setup_lighting()
    mats_cache = {}
    _build_terrain_context(map_dir, hm, (-240.0, -135.0), (-255.0, -165.0), mats_cache)
    _load_neighbor_massing(map_dir, {3182, 226}, (-235.0, -140.0, -245.0, -170.0))

    for glb_name, origin in [("maison_supersaxo.glb", SUPERSAXO_ORIGIN), ("la_grenette_sion.glb", GRENETTE_ORIGIN)]:
        before = set(bpy.data.objects)
        bpy.ops.import_scene.gltf(filepath=str(out_dir / glb_name))
        for obj in set(bpy.data.objects) - before:
            if obj.parent is None:
                obj.location += g2b(origin)

    cam_data = bpy.data.cameras.new("cam")
    cam_data.lens = 35.0
    cam_obj = bpy.data.objects.new("cam", cam_data)
    scene.collection.objects.link(cam_obj)
    scene.camera = cam_obj

    shots = [
        # 1. Maison Supersaxo aerial 3/4 view showing L-wings, courtyard, octagonal stair turret, golden finial & lauze eaves
        ("01_supersaxo_aerial.png", (-170.0, 64.5, -172.0), (-200.5, 42.5, -194.5), 32.0),
        # 2. Maison Supersaxo street close-up showing arched portal, clear "1505" crest, timber gallery & mullioned windows
        ("02_supersaxo_street_closeup.png", (-185.0, 39.2, -181.2), (-198.2, 41.2, -194.8), 28.0),
        # 3. La Grenette aerial 3/4 view along Rue du Grand-Pont showing hipped lauze roof, dormers & clocheton
        ("03_grenette_aerial.png", (-196.0, 64.0, -191.0), (-163.0, 43.2, -213.5), 34.0),
        # 4. La Grenette street close-up showing 6 granite arcades, Grand Cafe recesses, pediments, dentil cornice & plaque
        ("04_grenette_street_closeup.png", (-190.0, 39.4, -203.0), (-167.5, 43.0, -213.5), 26.0),
    ]
    for fname, cam_pos, target, lens in shots:
        cam_data.lens = lens
        cam_obj.location = g2b(cam_pos)
        _look_at(cam_obj, target)
        out_p = render_dir / fname
        scene.render.filepath = str(out_p)
        bpy.ops.render.render(write_still=True)
        print(f"[render] Wrote {out_p}")


# ---------------------------------------------------------------------------
# Placements manifest builder (matches hotel_de_ville/placements.json schema!)
# ---------------------------------------------------------------------------

def build_placements(sup_bytes: int, sup_tris: int, grn_bytes: int, grn_tris: int) -> dict:
    return {
        "landmark": "oldtown_patrician",
        "kit": "landmarks/oldtown_patrician",
        "coordinate_space": "sion_gltf_yup_meters",
        "replaces_cga_bids": [3182, 226],
        "replaces_notes": (
            "Replaces blank swisstopo CGA monoliths bid=3182 (Maison Supersaxo, 1505 Valais Renaissance "
            "patrician mansion at Rue Supersaxo / Rue de Conthey) and bid=226 (La Grenette, 1865-1869 "
            "neoclassical covered grain-market & civic gallery on Rue du Grand-Pont)."
        ),
        "total_bytes": sup_bytes + grn_bytes,
        "total_tris": sup_tris + grn_tris,
        "placements": [
            {
                "kit": "landmarks/oldtown_patrician",
                "asset": "maison_supersaxo",
                "glb": "maison_supersaxo.glb",
                "x": SUPERSAXO_ORIGIN[0],
                "y": SUPERSAXO_ORIGIN[1],
                "z": SUPERSAXO_ORIGIN[2],
                "yOffset": 0.0,
                "yaw_deg": 0.0,
                "yawDeg": 0.0,
                "scale": 1.0,
                "alignToSlope": False,
                "cullDistM": 2200.0,
                "shadow": True,
                "note": (
                    "Maison Supersaxo (bid=3182, 1505): warm ochre-cream limewash over stone plinth "
                    "grounded to y=30.80m, arched limestone courtyard portal with Supersaxo crest & 1505 "
                    "tablet, projecting octagonal spiral stair turret with lauze spire, open larch timber "
                    "loggia gallery, mullioned windows with wrought-iron grilles & deep overhanging lauze eaves"
                ),
            },
            {
                "kit": "landmarks/oldtown_patrician",
                "asset": "la_grenette_sion",
                "glb": "la_grenette_sion.glb",
                "x": GRENETTE_ORIGIN[0],
                "y": GRENETTE_ORIGIN[1],
                "z": GRENETTE_ORIGIN[2],
                "yOffset": 0.0,
                "yaw_deg": 0.0,
                "yawDeg": 0.0,
                "scale": 1.0,
                "alignToSlope": False,
                "cullDistM": 2200.0,
                "shadow": True,
                "note": (
                    "La Grenette (bid=226, 1865-1869): 6-bay neoclassical Valais granite arcade on Rue du "
                    "Grand-Pont grounded to y=31.00m, recessed Grand Cafe storefronts, alternating triangular "
                    "& segmental pedimented civic gallery windows with Juliette railings, dentil cornice, "
                    "LA GRENETTE 1865 frieze plaque, hipped lauze slate roof, dormers & central clocheton"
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
    args = ap.parse_args(argv)

    repo_root = Path(args.repo_root)
    out_dir = Path(args.out_dir) if Path(args.out_dir).is_absolute() else repo_root / args.out_dir
    out_dir.mkdir(parents=True, exist_ok=True)
    map_dir = repo_root / "assets" / "maps" / "sion"

    if not args.skip_export:
        specs = [
            ("maison_supersaxo", 3182, SUPERSAXO_ORIGIN, build_materials_supersaxo, build_maison_supersaxo, True),
            ("la_grenette_sion", 226, GRENETTE_ORIGIN, build_materials_grenette, build_la_grenette, False),
        ]
        results = {}
        for name, bid, origin, mat_fn, build_fn, strict_aabb in specs:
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
            sz, tris, verts, info = verify_glb_and_neighbors(glb_path, origin, bid, map_dir, strict_aabb_zero=strict_aabb)
            results[name] = (sz, tris, verts, info)

        total_bytes = sum(v[0] for v in results.values())
        print(f"[w5-a] TOTAL GLB bundle: {total_bytes / (1024 * 1024):.2f} MiB (limit <= 2.50 MiB)")
        assert total_bytes <= 2.50 * 1024 * 1024, f"Exceeded 2.50 MiB budget: {total_bytes} bytes!"

        pl_path = out_dir / "placements.json"
        pl = build_placements(
            results["maison_supersaxo"][0], results["maison_supersaxo"][1],
            results["la_grenette_sion"][0], results["la_grenette_sion"][1],
        )
        pl_path.write_text(json.dumps(pl, indent=2) + "\n", encoding="utf-8")
        print(f"[w5-a] Wrote {pl_path}")

    if args.render_dir:
        render_verification_shots(Path(args.render_dir), map_dir, out_dir)


if __name__ == "__main__":
    main()
