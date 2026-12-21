"""Deterministic Blender 5.3.1 hero landmark builder for Old Town Sion churches.

Replaces two blank swisstopo CGA monoliths caught by City Render Critic 1:
  - bid=107  : Eglise des Jesuites + Ancien College courtyard & Byzantine campanile
  - bid=1135 : Eglise Saint-Theodule (Flamboyant Gothic, 1514-1516)

Outputs:
  - assets/kits/sion/landmarks/oldtown_churches/oldtown_jesuites_church.glb
  - assets/kits/sion/landmarks/oldtown_churches/oldtown_saint_theodule.glb
  - assets/kits/sion/landmarks/oldtown_churches/placements.json

Combined GLB budget: <= 3.0 MiB (standard glTF 2.0, embedded JPEG PBR maps,
no Draco/meshopt/KTX2, doubleSided=false, export_yup=True).

Usage:
  blender.exe --background --factory-startup --python tools/maps/sion/build_oldtown_churches.py -- \
      --repo-root F:/aeth-wt/artist-w2-jesuites-theodule \
      --out-dir assets/kits/sion/landmarks/oldtown_churches \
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
from typing import Callable, Sequence

import bmesh
import bpy
import numpy as np
from mathutils import Vector


# ---------------------------------------------------------------------------
# Coordinate Convention (glTF/Godot RHS Y-up -> Blender RHS Z-up)
# ---------------------------------------------------------------------------
# glTF Y-up: +X east, +Y up, +Z south.
# g2b(x, y, z) = (x, -z, y); Blender glTF export_yup=True maps it right back.

def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def make_local_to_world(cx: float, cz: float, ang_deg: float, handed_right: bool = True):
    """Map local (u, y, v) to glTF (x, y, z) relative to world center (cx, 0, cz).

    ang_deg is CCW angle from +X toward -Z (North).
      +U unit vector in XZ = (cos(ang), -sin(ang))
      +V unit vector in XZ = (sin(ang), cos(ang)) if handed_right else (-sin(ang), -cos(ang))
    Note: WatertightBuilder enforces outward winding by signed volume, so either sign is safe.
    """
    r = math.radians(ang_deg)
    ux, uz = math.cos(r), -math.sin(r)
    if handed_right:
        vx, vz = math.sin(r), math.cos(r)
    else:
        vx, vz = -math.sin(r), -math.cos(r)

    def xform(p: tuple[float, float, float]) -> tuple[float, float, float]:
        u, y, v = p
        return (cx + u * ux + v * vx, y, cz + u * uz + v * vz)

    return xform


def make_local_to_rel(ang_deg: float, handed_right: bool = True):
    """Same as make_local_to_world but centered at (0, 0, 0) for placement-centered GLBs."""
    return make_local_to_world(0.0, 0.0, ang_deg, handed_right=handed_right)


# ---------------------------------------------------------------------------
# Real swisstopo DTM loader (reads assets/maps/sion/heightmap_05m.u16z)
# ---------------------------------------------------------------------------

class SionHeightmap:
    def __init__(self, map_dir: Path, x_range=(-360.0, 0.0), z_range=(-250.0, -95.0)):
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
# Procedural Seamless PBR Texture Synthesis
# ---------------------------------------------------------------------------

def _tile_fbm(res: int, octaves: int, base_freq: int, seed: int) -> np.ndarray:
    rng = np.random.default_rng(seed)
    acc = np.zeros((res, res), dtype=np.float32)
    amp = 0.5
    norm = 0.0
    for o in range(octaves):
        freq = base_freq * (2 ** o)
        grid = rng.random((freq, freq), dtype=np.float32)
        coords = np.linspace(0, freq, res, endpoint=False, dtype=np.float32)
        i0 = np.floor(coords).astype(np.int32) % freq
        i1 = (i0 + 1) % freq
        f = coords - np.floor(coords)
        s = f * f * (3.0 - 2.0 * f)
        r0 = grid[i0][:, i0] * (1 - s[None, :]) + grid[i0][:, i1] * s[None, :]
        r1 = grid[i1][:, i0] * (1 - s[None, :]) + grid[i1][:, i1] * s[None, :]
        layer = r0 * (1 - s[:, None]) + r1 * s[:, None]
        acc += layer * amp
        norm += amp
        amp *= 0.5
    return acc / max(norm, 1e-6)


def _height_to_normal(height: np.ndarray, strength: float = 4.0) -> np.ndarray:
    dx = (np.roll(height, -1, axis=1) - np.roll(height, 1, axis=1)) * 0.5 * strength
    dy = (np.roll(height, -1, axis=0) - np.roll(height, 1, axis=0)) * 0.5 * strength
    nx = -dx
    ny = dy
    nz = np.ones_like(height)
    inv = 1.0 / np.maximum(np.sqrt(nx * nx + ny * ny + nz * nz), 1e-6)
    return np.stack([nx * inv * 0.5 + 0.5, ny * inv * 0.5 + 0.5, nz * inv * 0.5 + 0.5], axis=-1).astype(np.float32)


def _make_rubble_maps(res: int, seed: int, warm_tint: float = 0.0, brightness: float = 1.0):
    """Organic horizontally bedded Valais tuffeau/limestone rubble masonry."""
    rng = np.random.default_rng(seed)
    warp_x = (_tile_fbm(res, 4, 4, seed + 11) - 0.5) * 0.030
    warp_y = (_tile_fbm(res, 4, 4, seed + 23) - 0.5) * 0.022
    fine_n = _tile_fbm(res, 5, 10, seed + 31)
    med_n = _tile_fbm(res, 4, 5, seed + 37)
    macro_n = _tile_fbm(res, 3, 2, seed + 41)

    y_g = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[:, None]
    x_g = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[None, :]
    xw = (x_g + warp_x) % 1.0
    yw = (y_g + warp_y) % 1.0

    nx_g, ny_g = 11, 18
    pts_x = (np.arange(nx_g)[None, :] + rng.uniform(0.16, 0.84, (ny_g, nx_g))) / nx_g
    pts_y = (np.arange(ny_g)[:, None] + rng.uniform(0.18, 0.82, (ny_g, nx_g))) / ny_g
    aspect_x = nx_g * 0.72
    aspect_y = ny_g * 1.0

    d1 = np.full((res, res), 1e9, dtype=np.float32)
    d2 = np.full((res, res), 1e9, dtype=np.float32)
    cid = np.zeros((res, res), dtype=np.int32)
    for oy in range(-1, 2):
        for ox in range(-1, 2):
            gx = np.floor(xw * nx_g).astype(np.int32) + ox
            gy = np.floor(yw * ny_g).astype(np.int32) + oy
            gxw, gyw = gx % nx_g, gy % ny_g
            px = pts_x[gyw, gxw] + (gx - gxw) / nx_g
            py = pts_y[gyw, gxw] + (gy - gyw) / ny_g
            dist = np.sqrt(((xw - px) * aspect_x) ** 2 + ((yw - py) * aspect_y) ** 2)
            swap = dist < d1
            d2 = np.where(swap, d1, np.minimum(d2, dist))
            d1 = np.where(swap, dist, d1)
            cid = np.where(swap, gyw * nx_g + gxw, cid)

    edge = d2 - d1
    gap = 0.018 + 0.028 * fine_n
    stone = np.clip((edge - gap) / 0.095, 0.0, 1.0)
    prof = stone * stone * (3.0 - 2.0 * stone)
    mortar = 1.0 - prof

    n_cells = nx_g * ny_g
    sv = rng.uniform(-0.065, 0.075, n_cells).astype(np.float32)[cid]
    sw = rng.uniform(-0.04, 0.045, n_cells).astype(np.float32)[cid]
    sh = rng.uniform(0.72, 1.00, n_cells).astype(np.float32)[cid]

    base_r = (0.35 + warm_tint * 0.07 + sv + sw * 0.78 + (fine_n - 0.5) * 0.13 + (macro_n - 0.5) * 0.08) * brightness
    base_g = (0.32 + warm_tint * 0.05 + sv + sw * 0.42 + (fine_n - 0.5) * 0.12 + (macro_n - 0.5) * 0.07) * brightness
    base_b = (0.27 + warm_tint * 0.02 + sv - sw * 0.22 + (fine_n - 0.5) * 0.11 + (macro_n - 0.5) * 0.06) * brightness

    mor_r = (0.33 + warm_tint * 0.04 + (fine_n - 0.5) * 0.08) * brightness
    mor_g = (0.30 + warm_tint * 0.03 + (fine_n - 0.5) * 0.07) * brightness
    mor_b = (0.26 + warm_tint * 0.02 + (fine_n - 0.5) * 0.06) * brightness

    lichen = np.clip((_tile_fbm(res, 4, 3, seed + 55) - 0.62) * 2.8, 0.0, 1.0)
    rgb = np.stack([
        base_r * prof + mor_r * mortar,
        base_g * prof + mor_g * mortar,
        base_b * prof + mor_b * mortar,
    ], axis=-1)
    crevice_ao = 1.0 - 0.14 * np.clip(mortar * prof * 3.4, 0.0, 1.0)
    rgb *= crevice_ao[..., None]
    rgb[..., 0] = rgb[..., 0] * (1 - 0.16 * lichen) + 0.23 * (0.16 * lichen)
    rgb[..., 1] = rgb[..., 1] * (1 - 0.16 * lichen) + 0.25 * (0.16 * lichen)
    rgb[..., 2] = rgb[..., 2] * (1 - 0.16 * lichen) + 0.15 * (0.16 * lichen)
    rgb = np.clip(rgb, 0.04, 0.80).astype(np.float32)

    height = prof * sh * 0.58 + fine_n * 0.30 + med_n * 0.12
    rough = np.clip(0.76 + 0.17 * mortar + 0.08 * (1.0 - fine_n), 0.60, 0.98).astype(np.float32)
    return rgb, rough, _height_to_normal(height, strength=6.6)


def _make_dressed_stone_maps(res: int, seed: int, tint=(0.56, 0.52, 0.45)):
    """Pale dressed warm Valais limestone ashlar for quoins, buttress caps, tracery, cornices."""
    rng = np.random.default_rng(seed)
    fine_n = _tile_fbm(res, 5, 8, seed + 5)
    med_n = _tile_fbm(res, 3, 4, seed + 17)
    y_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[:, None]
    x_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[None, :]
    rf = (y_n * 6) % 6
    ri = np.floor(rf).astype(np.int32)
    rl = rf - np.floor(rf)
    cf = ((x_n + (ri % 2) * 0.25) % 1.0) * 3
    ci = np.floor(cf).astype(np.int32)
    cl = cf - np.floor(cf)
    joint = np.clip(1.0 - np.minimum(np.minimum(rl, 1 - rl) / 0.032, np.minimum(cl, 1 - cl) / 0.024), 0.0, 1.0)
    bv = rng.uniform(-0.042, 0.042, 32).astype(np.float32)[(ri * 5 + ci) % 32]
    rgb = np.stack([
        tint[0] + bv + (fine_n - 0.5) * 0.07 + (med_n - 0.5) * 0.04,
        tint[1] + bv + (fine_n - 0.5) * 0.07 + (med_n - 0.5) * 0.04,
        tint[2] + bv + (fine_n - 0.5) * 0.06 + (med_n - 0.5) * 0.03,
    ], axis=-1)
    rgb *= (1.0 - 0.24 * joint)[..., None]
    rgb = np.clip(rgb, 0.08, 0.86).astype(np.float32)
    height = (1.0 - joint) * 0.62 + fine_n * 0.24 + med_n * 0.14
    rough = np.clip(0.68 + 0.16 * joint + 0.10 * (1.0 - fine_n), 0.52, 0.94).astype(np.float32)
    return rgb, rough, _height_to_normal(height, strength=3.8)


def _make_plaster_maps(res: int, seed: int, tint=(0.66, 0.60, 0.50)):
    """Weathered neoclassical cream-ochre lime plaster with subtle rainwater variation."""
    fine_n = _tile_fbm(res, 5, 10, seed + 3)
    med_n = _tile_fbm(res, 4, 4, seed + 13)
    macro_n = _tile_fbm(res, 3, 2, seed + 29)
    # Subtle vertical weathering streaks
    y_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[:, None]
    x_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[None, :]
    streak = _tile_fbm(res, 3, 6, seed + 47)
    streak = 0.5 * streak + 0.5 * np.roll(streak, 12, axis=0)
    var = (macro_n - 0.5) * 0.10 + (med_n - 0.5) * 0.07 + (fine_n - 0.5) * 0.04 - np.clip(streak - 0.55, 0.0, 0.4) * 0.12
    rgb = np.stack([
        tint[0] + var,
        tint[1] + var * 0.94,
        tint[2] + var * 0.84,
    ], axis=-1)
    rgb = np.clip(rgb, 0.10, 0.88).astype(np.float32)
    height = fine_n * 0.5 + med_n * 0.35 + macro_n * 0.15
    rough = np.clip(0.78 + 0.14 * (1.0 - fine_n) + 0.06 * (macro_n - 0.5), 0.62, 0.96).astype(np.float32)
    return rgb, rough, _height_to_normal(height, strength=2.0)


def _make_lauze_roof_maps(res: int, seed: int):
    """Dark charcoal Valais lauze/slate mica-schist overlapping roof shingles."""
    rng = np.random.default_rng(seed)
    n_rows, n_cols = 16, 10
    fine_n = _tile_fbm(res, 5, 10, seed + 3)
    med_n = _tile_fbm(res, 4, 4, seed + 19)
    y_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[:, None]
    x_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[None, :]
    rf = (y_n * n_rows + (fine_n - 0.5) * 0.05) % n_rows
    ri = np.floor(rf).astype(np.int32)
    rl = rf - np.floor(rf)
    col_shift = np.take(rng.random(n_rows, dtype=np.float32), ri)
    cf = ((x_n + col_shift + (fine_n - 0.5) * 0.01) % 1.0) * n_cols
    ci = np.floor(cf).astype(np.int32)
    cl = cf - np.floor(cf)

    lip_shadow = np.clip((0.17 - rl) / 0.17, 0.0, 1.0)
    side_gap = np.clip((0.06 - np.minimum(cl, 1.0 - cl)) / 0.06, 0.0, 1.0)
    tid = (ri * 29 + ci * 17) % 256
    tv = rng.uniform(-0.045, 0.055, 256).astype(np.float32)[tid]
    tb = rng.uniform(-0.015, 0.025, 256).astype(np.float32)[tid]

    moss = np.clip((med_n - 0.68) * 2.5, 0.0, 1.0) * (0.3 + 0.7 * lip_shadow)
    r = 0.075 + tv * 0.55 + (fine_n - 0.5) * 0.035
    g = 0.082 + tv * 0.55 + (fine_n - 0.5) * 0.035
    b = 0.100 + tv * 0.55 + tb + (fine_n - 0.5) * 0.035
    rgb = np.stack([r, g, b], axis=-1)
    rgb *= (1.0 - 0.58 * lip_shadow - 0.34 * side_gap)[..., None]
    rgb[..., 0] = rgb[..., 0] * (1 - 0.20 * moss) + 0.17 * (0.20 * moss)
    rgb[..., 1] = rgb[..., 1] * (1 - 0.20 * moss) + 0.20 * (0.20 * moss)
    rgb[..., 2] = rgb[..., 2] * (1 - 0.20 * moss) + 0.11 * (0.20 * moss)
    rgb = np.clip(rgb, 0.015, 0.36).astype(np.float32)

    height = rl * 0.68 + (1.0 - side_gap) * 0.20 + fine_n * 0.12
    rough = np.clip(0.62 + 0.22 * lip_shadow + 0.10 * (1.0 - fine_n) + 0.10 * moss, 0.54, 0.94).astype(np.float32)
    return rgb, rough, _height_to_normal(height, strength=7.8)


def _make_timber_maps(res: int, seed: int, tint=(0.24, 0.16, 0.10)):
    """Aged alpine oak/larch plank wood for portals, eaves, wooden gallery."""
    fine_n = _tile_fbm(res, 4, 8, seed + 2)
    streak_n = _tile_fbm(res, 4, 4, seed + 9)
    x_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[None, :]
    grain = np.sin((x_n * 42.0 + streak_n * 2.8) * math.pi * 2.0) * 0.5 + 0.5
    planks = 8
    pf = x_n * planks
    pi = np.floor(pf).astype(np.int32)
    pl = pf - np.floor(pf)
    seam = np.clip((0.05 - np.minimum(pl, 1.0 - pl)) / 0.05, 0.0, 1.0)
    rng = np.random.default_rng(seed)
    pv = rng.uniform(-0.04, 0.04, planks).astype(np.float32)[pi]
    shade = 0.82 + 0.22 * grain + (fine_n - 0.5) * 0.14 + pv
    rgb = np.stack([
        tint[0] * shade * (1.0 - 0.55 * seam),
        tint[1] * shade * (1.0 - 0.55 * seam),
        tint[2] * shade * (1.0 - 0.55 * seam),
    ], axis=-1)
    rgb = np.clip(rgb, 0.02, 0.58).astype(np.float32)
    height = (1.0 - seam) * 0.65 + grain * 0.20 + fine_n * 0.15
    rough = np.clip(0.68 + 0.18 * seam + 0.10 * (1.0 - grain), 0.54, 0.94).astype(np.float32)
    return rgb, rough, _height_to_normal(height, strength=4.2)


def _make_stained_glass_maps(res: int, seed: int, gothic: bool = True):
    """Reflective dark leaded church glass (subtle sapphire/amber Gothic panes or clear-slate neoclassical panes)."""
    y_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[:, None]
    x_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[None, :]
    fine_n = _tile_fbm(res, 3, 6, seed + 5)

    if gothic:
        # Diamond leaded cames with muted deep cobalt/amber/ruby stained-glass tint
        u = (x_n * 8.0 + y_n * 10.0) % 1.0
        v = (x_n * 8.0 - y_n * 10.0) % 1.0
        lead = np.clip(1.0 - np.minimum(np.minimum(u, 1 - u), np.minimum(v, 1 - v)) / 0.075, 0.0, 1.0)
        cell = ((np.floor(x_n * 8 + y_n * 10).astype(np.int32) * 7 + np.floor(x_n * 8 - y_n * 10).astype(np.int32) * 13) % 5)
        r = np.where(cell == 0, 0.12, np.where(cell == 1, 0.22, np.where(cell == 2, 0.06, 0.08)))
        g = np.where(cell == 0, 0.13, np.where(cell == 1, 0.15, np.where(cell == 2, 0.10, 0.12)))
        b = np.where(cell == 0, 0.20, np.where(cell == 1, 0.07, np.where(cell == 2, 0.24, 0.18)))
    else:
        # Tall neoclassical rectangular paned sash mullions
        fx = (x_n * 4.0) % 1.0
        fy = (y_n * 6.0) % 1.0
        lead = np.clip(1.0 - np.minimum(np.minimum(fx, 1 - fx) / 0.06, np.minimum(fy, 1 - fy) / 0.05), 0.0, 1.0)
        r = np.full((res, res), 0.06, dtype=np.float32) + (fine_n - 0.5) * 0.03
        g = np.full((res, res), 0.09, dtype=np.float32) + (fine_n - 0.5) * 0.03
        b = np.full((res, res), 0.14, dtype=np.float32) + (fine_n - 0.5) * 0.04

    rgb = np.stack([r, g, b], axis=-1) * (1.0 - 0.78 * lead[..., None]) + np.array([0.04, 0.04, 0.045]) * lead[..., None]
    rgb = np.clip(rgb, 0.01, 0.45).astype(np.float32)
    height = lead * 0.7 + fine_n * 0.15
    rough = np.clip(0.10 + 0.55 * lead + 0.05 * fine_n, 0.08, 0.78).astype(np.float32)
    return rgb, rough, _height_to_normal(height, strength=3.0)


def _make_zinc_dome_maps(res: int, seed: int):
    """Weathered silvery-blue zinc standing-seam cladding for the Jesuites campanile cupola."""
    fine_n = _tile_fbm(res, 4, 8, seed + 1)
    med_n = _tile_fbm(res, 3, 3, seed + 11)
    x_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[None, :]
    seam_f = (x_n * 12.0) % 1.0
    seam = np.clip((0.07 - np.minimum(seam_f, 1.0 - seam_f)) / 0.07, 0.0, 1.0)
    var = (med_n - 0.5) * 0.08 + (fine_n - 0.5) * 0.04
    rgb = np.stack([
        0.58 + var - 0.10 * seam,
        0.62 + var - 0.10 * seam,
        0.66 + var - 0.08 * seam,
    ], axis=-1)
    rgb = np.clip(rgb, 0.18, 0.86).astype(np.float32)
    height = seam * 0.75 + fine_n * 0.15
    rough = np.clip(0.32 + 0.16 * (1.0 - fine_n) + 0.14 * seam, 0.24, 0.65).astype(np.float32)
    return rgb, rough, _height_to_normal(height, strength=3.6)


# ---------------------------------------------------------------------------
# Blender Image & Material Helpers
# ---------------------------------------------------------------------------

def _make_blender_image(name: str, rgb: np.ndarray, colorspace: str) -> bpy.types.Image:
    h, w, c = rgb.shape
    im = bpy.data.images.new(name=name, width=w, height=h, alpha=False, float_buffer=False)
    im.colorspace_settings.name = colorspace
    rgba = np.ones((h, w, 4), dtype=np.float32)
    rgba[..., :3] = np.clip(rgb, 0.0, 1.0)
    im.pixels.foreach_set(rgba[::-1].ravel())
    im.pack()
    return im


def _build_textured_material(name: str, rgb, rough, normal, metallic: float = 0.0, normal_strength: float = 1.0):
    mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    mat.use_backface_culling = True  # exports doubleSided: false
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

    t_nrm = nt.nodes.new("ShaderNodeTexImage")
    t_nrm.image = _make_blender_image(f"{name}_nrm", normal, "Non-Color")
    nrm_node = nt.nodes.new("ShaderNodeNormalMap")
    nrm_node.inputs["Strength"].default_value = normal_strength
    nt.links.new(t_nrm.outputs["Color"], nrm_node.inputs["Color"])
    nt.links.new(nrm_node.outputs["Normal"], bsdf.inputs["Normal"])
    return mat


def _build_flat_material(name: str, rgba, metallic: float, roughness: float):
    mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    mat.use_backface_culling = True
    bsdf = mat.node_tree.nodes["Principled BSDF"]
    bsdf.inputs["Base Color"].default_value = rgba
    bsdf.inputs["Metallic"].default_value = metallic
    bsdf.inputs["Roughness"].default_value = roughness
    return mat


def build_materials_theodule() -> dict[str, bpy.types.Material]:
    print("[churches] Synthesizing PBR maps for Saint-Theodule...")
    mats = {}
    mats["wall_stone"] = _build_textured_material("th_wall_stone", *_make_rubble_maps(256, 101, warm_tint=0.45, brightness=1.06), metallic=0.02, normal_strength=1.15)
    mats["stone_trim"] = _build_textured_material("th_stone_trim", *_make_dressed_stone_maps(192, 111, tint=(0.59, 0.54, 0.46)), metallic=0.02, normal_strength=0.90)
    mats["plinth_schist"] = _build_textured_material("th_plinth_schist", *_make_rubble_maps(192, 121, warm_tint=-0.30, brightness=0.80), metallic=0.02, normal_strength=1.20)
    mats["lauze_roof"] = _build_textured_material("th_lauze_roof", *_make_lauze_roof_maps(256, 131), metallic=0.04, normal_strength=1.20)
    mats["timber_oak"] = _build_textured_material("th_timber_oak", *_make_timber_maps(192, 141, tint=(0.24, 0.16, 0.10)), metallic=0.0, normal_strength=0.90)
    mats["stained_glass"] = _build_textured_material("th_stained_glass", *_make_stained_glass_maps(192, 151, gothic=True), metallic=0.16, normal_strength=0.85)
    mats["metal_dark"] = _build_flat_material("th_metal_dark", (0.045, 0.048, 0.052, 1.0), metallic=0.86, roughness=0.38)
    mats["copper_ridge"] = _build_flat_material("th_copper_ridge", (0.19, 0.25, 0.22, 1.0), metallic=0.72, roughness=0.44)
    mats["gold_finial"] = _build_flat_material("th_gold_finial", (0.78, 0.60, 0.24, 1.0), metallic=0.92, roughness=0.28)
    mats["belfry_dark"] = _build_flat_material("th_belfry_dark", (0.02, 0.02, 0.024, 1.0), metallic=0.0, roughness=0.95)
    return mats


def build_materials_jesuites() -> dict[str, bpy.types.Material]:
    print("[churches] Synthesizing PBR maps for Eglise des Jesuites...")
    mats = {}
    mats["plaster_warm"] = _build_textured_material("je_plaster_warm", *_make_plaster_maps(256, 201, tint=(0.68, 0.61, 0.50)), metallic=0.0, normal_strength=0.65)
    mats["plaster_wing"] = _build_textured_material("je_plaster_wing", *_make_plaster_maps(192, 209, tint=(0.62, 0.56, 0.47)), metallic=0.0, normal_strength=0.65)
    mats["stone_trim"] = _build_textured_material("je_stone_trim", *_make_dressed_stone_maps(192, 211, tint=(0.57, 0.52, 0.45)), metallic=0.02, normal_strength=0.85)
    mats["plinth_stone"] = _build_textured_material("je_plinth_stone", *_make_rubble_maps(192, 221, warm_tint=-0.10, brightness=0.90), metallic=0.02, normal_strength=1.15)
    mats["lauze_roof"] = _build_textured_material("je_lauze_roof", *_make_lauze_roof_maps(256, 231), metallic=0.04, normal_strength=1.18)
    mats["timber_larch"] = _build_textured_material("je_timber_larch", *_make_timber_maps(192, 241, tint=(0.28, 0.18, 0.11)), metallic=0.0, normal_strength=0.90)
    mats["glass_pane"] = _build_textured_material("je_glass_pane", *_make_stained_glass_maps(192, 251, gothic=False), metallic=0.18, normal_strength=0.55)
    mats["zinc_dome"] = _build_textured_material("je_zinc_dome", *_make_zinc_dome_maps(192, 261), metallic=0.78, normal_strength=0.80)
    mats["shutter_slate"] = _build_flat_material("je_shutter_slate", (0.042, 0.088, 0.095, 1.0), metallic=0.0, roughness=0.72)
    mats["clock_face"] = _build_flat_material("je_clock_face", (0.045, 0.055, 0.075, 1.0), metallic=0.18, roughness=0.35)
    mats["gold_finial"] = _build_flat_material("je_gold_finial", (0.80, 0.62, 0.25, 1.0), metallic=0.92, roughness=0.26)
    mats["metal_dark"] = _build_flat_material("je_metal_dark", (0.045, 0.048, 0.052, 1.0), metallic=0.86, roughness=0.38)
    mats["belfry_dark"] = _build_flat_material("je_belfry_dark", (0.02, 0.02, 0.024, 1.0), metallic=0.0, roughness=0.95)
    return mats


# ---------------------------------------------------------------------------
# Closed 2-Manifold Watertight Mesh Builder (glTF Y-up)
# ---------------------------------------------------------------------------

class WatertightBuilder:
    def __init__(self, name: str, mats: dict[str, bpy.types.Material], base_xform: Callable | None = None):
        self.name = name
        self.mats = mats
        self.base_xform = base_xform
        self.mat_order: list[str] = []
        self.mat_map: dict[str, int] = {}
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")

    def _xf(self, p):
        return self.base_xform(p) if self.base_xform is not None else p

    def mat_idx(self, mat_name: str) -> int:
        idx = self.mat_map.get(mat_name)
        if idx is None:
            idx = len(self.mat_order)
            self.mat_order.append(mat_name)
            self.mat_map[mat_name] = idx
        return idx

    def _assign_box_uv(self, face: bmesh.types.BMFace, uv_tile_m: float = 4.0):
        nb = face.normal
        ng = Vector((nb.x, nb.z, -nb.y))
        ax, ay, az = abs(ng.x), abs(ng.y), abs(ng.z)
        inv = 1.0 / max(uv_tile_m, 0.1)
        for loop in face.loops:
            vb = loop.vert.co
            p = Vector((vb.x, vb.z, -vb.y))
            if ay >= ax and ay >= az:
                loop[self.uv_layer].uv = (p.x * inv, p.z * inv)
            elif ax >= az:
                loop[self.uv_layer].uv = (p.z * inv, p.y * inv)
            else:
                loop[self.uv_layer].uv = (p.x * inv, p.y * inv)

    def add_prism(self, verts_local, faces_idx, mat_name: str, uv_tile_m: float = 4.0, apply_base: bool = True, smooth: bool = False):
        mi = self.mat_idx(mat_name)
        pts = [self._xf(v) if apply_base else v for v in verts_local]
        bverts = [self.bm.verts.new(g2b(v)) for v in pts]
        cen = Vector((0.0, 0.0, 0.0))
        for bv in bverts:
            cen += bv.co
        cen /= max(len(bverts), 1)
        vol = 0.0
        for fi in faces_idx:
            a = bverts[fi[0]].co - cen
            for k in range(1, len(fi) - 1):
                b = bverts[fi[k]].co - cen
                c = bverts[fi[k + 1]].co - cen
                vol += a.dot(b.cross(c)) / 6.0
        flip = vol < 0.0
        created = []
        for fi in faces_idx:
            seq = list(reversed(fi)) if flip else fi
            try:
                f = self.bm.faces.new([bverts[i] for i in seq])
                f.material_index = mi
                f.smooth = smooth
                created.append(f)
            except ValueError:
                pass
        if created:
            bmesh.ops.recalc_face_normals(self.bm, faces=created)
            for f in created:
                self._assign_box_uv(f, uv_tile_m)

    def add_box(self, u0, u1, y0, y1, v0, v1, mat_name: str, uv_tile_m: float = 4.0, xform=None):
        ua, ub = (u0, u1) if u0 <= u1 else (u1, u0)
        ya, yb = (y0, y1) if y0 <= y1 else (y1, y0)
        va, vb = (v0, v1) if v0 <= v1 else (v1, v0)
        pts = [
            (ua, ya, va), (ub, ya, va), (ub, ya, vb), (ua, ya, vb),
            (ua, yb, va), (ub, yb, va), (ub, yb, vb), (ua, yb, vb),
        ]
        if xform is not None:
            pts = [xform(p) for p in pts]
        faces = [
            [0, 3, 2, 1], [4, 5, 6, 7],
            [0, 1, 5, 4], [2, 3, 7, 6],
            [1, 2, 6, 5], [3, 0, 4, 7],
        ]
        self.add_prism(pts, faces, mat_name, uv_tile_m)

    def add_poly_extrude(self, poly_uv: list[tuple[float, float]], y0: float, y1: float, mat_name: str, uv_tile_m: float = 4.0):
        """Extrude a 2D (u, v) polygon vertically from y0 to y1 as a closed prism."""
        n = len(poly_uv)
        pts = [(u, y0, v) for u, v in poly_uv] + [(u, y1, v) for u, v in poly_uv]
        faces = [list(range(n - 1, -1, -1)), list(range(n, 2 * n))]
        for i in range(n):
            j = (i + 1) % n
            faces.append([i, j, n + j, n + i])
        self.add_prism(pts, faces, mat_name, uv_tile_m)

    def add_gable_roof(
        self,
        u0: float, u1: float, v0: float, v1: float,
        y_eave: float, y_ridge: float,
        along_u: bool = True,
        overhang: float = 0.55,
        thick: float = 0.30,
        roof_mat: str = "lauze_roof",
        gable_mat: str = "wall_stone",
        trim_mat: str = "stone_trim",
        ridge_mat: str = "metal_dark",
        uv_tile_m: float = 4.0,
        add_gable_ends: bool = True,
        gable_coping: bool = True,
    ):
        """Closed pitched gable roof slab + gable end triangles + optional coping + ridge cap."""
        if along_u:
            vc = 0.5 * (v0 + v1)
            hw = 0.5 * (v1 - v0)
            slope_len = math.hypot(hw, y_ridge - y_eave)
            drop = overhang * (y_ridge - y_eave) / max(hw, 1e-4)
            # Solid roof shell extruded along U from u0-ov to u1+ov
            profile = [
                (v0 - overhang, y_eave - drop),
                (vc, y_ridge),
                (v1 + overhang, y_eave - drop),
                (v1 + overhang, y_eave - drop - thick),
                (vc, y_ridge - thick),
                (v0 - overhang, y_eave - drop - thick),
            ]
            pts = [(u0 - overhang, y, v) for v, y in profile] + [(u1 + overhang, y, v) for v, y in profile]
            n = len(profile)
            faces = [list(range(n - 1, -1, -1)), list(range(n, 2 * n))]
            for i in range(n):
                j = (i + 1) % n
                faces.append([i, j, n + j, n + i])
            self.add_prism(pts, faces, roof_mat, uv_tile_m)

            # Gable end masonry triangles
            if add_gable_ends:
                for ua, ub in [(u0, u0 + 0.55), (u1 - 0.55, u1)]:
                    g_pts = [
                        (ua, y_eave - 0.15, v0), (ua, y_eave - 0.15, v1), (ua, y_ridge - 0.08, vc),
                        (ub, y_eave - 0.15, v0), (ub, y_eave - 0.15, v1), (ub, y_ridge - 0.08, vc),
                    ]
                    g_faces = [[0, 2, 1], [3, 4, 5], [0, 1, 4, 3], [1, 2, 5, 4], [2, 0, 3, 5]]
                    self.add_prism(g_pts, g_faces, gable_mat, uv_tile_m)

            # Stone gable coping verges
            if gable_coping:
                ang = math.degrees(math.atan2(y_ridge - y_eave, hw))
                for u_end in (u0 - overhang * 0.45, u1 + overhang * 0.45):
                    for sgn in (-1.0, 1.0):
                        v_mid = vc + sgn * hw * 0.5
                        y_mid = 0.5 * (y_eave + y_ridge) + 0.12
                        self.add_box(
                            -0.22, 0.22, -0.18, 0.18, -slope_len * 0.54, slope_len * 0.54,
                            trim_mat, 2.5,
                            xform=lambda p, ue=u_end, ym=y_mid, vm=v_mid, sa=sgn * ang: (
                                ue + p[0],
                                ym + p[1] * math.cos(math.radians(sa)) - p[2] * math.sin(math.radians(sa)),
                                vm + p[1] * math.sin(math.radians(sa)) + p[2] * math.cos(math.radians(sa)),
                            ),
                        )

            # Raised ridge cap flashing
            self.add_box(u0 - overhang - 0.04, u1 + overhang + 0.04, y_ridge - 0.06, y_ridge + 0.22, vc - 0.18, vc + 0.18, ridge_mat, 2.5)
        else:
            uc = 0.5 * (u0 + u1)
            hw = 0.5 * (u1 - u0)
            drop = overhang * (y_ridge - y_eave) / max(hw, 1e-4)
            slope_len = math.hypot(hw, y_ridge - y_eave)
            profile = [
                (u0 - overhang, y_eave - drop),
                (uc, y_ridge),
                (u1 + overhang, y_eave - drop),
                (u1 + overhang, y_eave - drop - thick),
                (uc, y_ridge - thick),
                (u0 - overhang, y_eave - drop - thick),
            ]
            pts = [(u, y, v0 - overhang) for u, y in profile] + [(u, y, v1 + overhang) for u, y in profile]
            n = len(profile)
            faces = [list(range(n - 1, -1, -1)), list(range(n, 2 * n))]
            for i in range(n):
                j = (i + 1) % n
                faces.append([i, j, n + j, n + i])
            self.add_prism(pts, faces, roof_mat, uv_tile_m)
            if add_gable_ends:
                for va, vb in [(v0, v0 + 0.55), (v1 - 0.55, v1)]:
                    g_pts = [
                        (u0, y_eave - 0.15, va), (u1, y_eave - 0.15, va), (uc, y_ridge - 0.08, va),
                        (u0, y_eave - 0.15, vb), (u1, y_eave - 0.15, vb), (uc, y_ridge - 0.08, vb),
                    ]
                    g_faces = [[0, 2, 1], [3, 4, 5], [0, 1, 4, 3], [1, 2, 5, 4], [2, 0, 3, 5]]
                    self.add_prism(g_pts, g_faces, gable_mat, uv_tile_m)
            if gable_coping:
                ang = math.degrees(math.atan2(y_ridge - y_eave, hw))
                for v_end in (v0 - overhang * 0.45, v1 + overhang * 0.45):
                    for sgn in (-1.0, 1.0):
                        u_mid = uc + sgn * hw * 0.5
                        y_mid = 0.5 * (y_eave + y_ridge) + 0.12
                        self.add_box(
                            -slope_len * 0.54, slope_len * 0.54, -0.18, 0.18, -0.22, 0.22,
                            trim_mat, 2.5,
                            xform=lambda p, ve=v_end, um=u_mid, ym=y_mid, sa=-sgn * ang: (
                                um + p[0] * math.cos(math.radians(sa)) - p[1] * math.sin(math.radians(sa)),
                                ym + p[0] * math.sin(math.radians(sa)) + p[1] * math.cos(math.radians(sa)),
                                ve + p[2],
                            ),
                        )
            self.add_box(uc - 0.18, uc + 0.18, y_ridge - 0.06, y_ridge + 0.22, v0 - overhang - 0.04, v1 + overhang + 0.04, ridge_mat, 2.5)

    def add_hipped_poly_roof(self, poly_uv: list[tuple[float, float]], apex_uv: tuple[float, float], y_eave: float, y_apex: float, overhang: float, thick: float, mat_name: str, uv_tile_m: float = 4.0):
        """Closed hipped/pyramidal roof cap over a convex polygon."""
        cx, cz = apex_uv
        expanded = []
        for u, v in poly_uv:
            du, dv = u - cx, v - cz
            dl = max(math.hypot(du, dv), 1e-4)
            expanded.append((u + du / dl * overhang, v + dv / dl * overhang))
        n = len(expanded)
        pts = [(u, y_eave - thick, v) for u, v in expanded] + [(u, y_eave, v) for u, v in expanded] + [(cx, y_apex, cz), (cx, y_apex - thick, cz)]
        idx_top = 2 * n
        idx_bot = 2 * n + 1
        faces = []
        for i in range(n):
            j = (i + 1) % n
            faces.append([i, j, n + j, n + i])  # eave rim
            faces.append([n + i, n + j, idx_top])  # top slope
            faces.append([j, i, idx_bot])  # underside
        self.add_prism(pts, faces, mat_name, uv_tile_m)

    def add_cylinder(self, u: float, y0: float, y1: float, v: float, r_bot: float, r_top: float, segs: int, mat_name: str, uv_tile_m: float = 3.0, yaw_off_deg: float = 0.0):
        pts = []
        for k in range(segs):
            a = math.radians(yaw_off_deg) + 2.0 * math.pi * k / segs
            pts.append((u + r_bot * math.cos(a), y0, v + r_bot * math.sin(a)))
        for k in range(segs):
            a = math.radians(yaw_off_deg) + 2.0 * math.pi * k / segs
            pts.append((u + r_top * math.cos(a), y1, v + r_top * math.sin(a)))
        faces = [list(range(segs - 1, -1, -1)), list(range(segs, 2 * segs))]
        for k in range(segs):
            kn = (k + 1) % segs
            faces.append([k, kn, segs + kn, segs + k])
        self.add_prism(pts, faces, mat_name, uv_tile_m)

    def add_lathe(self, u: float, v: float, profile_ry: list[tuple[float, float]], segs: int, mat_name: str, uv_tile_m: float = 2.5, yaw_off_deg: float = 0.0, smooth: bool = False):
        """Closed surface of revolution around vertical axis at (u, *, v) from list of (radius, y)."""
        pts = []
        rings = len(profile_ry)
        for r, y in profile_ry:
            for k in range(segs):
                a = math.radians(yaw_off_deg) + 2.0 * math.pi * k / segs
                pts.append((u + r * math.cos(a), y, v + r * math.sin(a)))
        faces = [list(range(segs - 1, -1, -1)), list(range((rings - 1) * segs, rings * segs))]
        for ri in range(rings - 1):
            b0 = ri * segs
            b1 = (ri + 1) * segs
            for k in range(segs):
                kn = (k + 1) % segs
                faces.append([b0 + k, b0 + kn, b1 + kn, b1 + k])
        self.add_prism(pts, faces, mat_name, uv_tile_m, smooth=smooth)

    def add_cross(self, u: float, y_base: float, v: float, height: float, arm_w: float, thick: float, mat_name: str):
        self.add_box(u - thick, u + thick, y_base, y_base + height, v - thick, v + thick, mat_name, 1.0)
        arm_y = y_base + height * 0.72
        self.add_box(u - arm_w, u + arm_w, arm_y - thick, arm_y + thick, v - thick, v + thick, mat_name, 1.0)

    def add_wall_panel_detail(
        self,
        origin_uv: tuple[float, float],
        normal_uv: tuple[float, float],
        y_bot: float,
        height: float,
        width: float,
        depth: float,
        style: str,
        trim_mat: str,
        glass_mat: str,
        accent_mat: str | None = None,
        add_mullion: bool = True,
        shutters: bool = False,
    ):
        """Place a proud 3D architectural window or portal on a wall facing normal_uv.

        style: 'lancet' | 'round_arch' | 'rect' | 'portal_gothic' | 'portal_neo' | 'louvre' | 'oculus'
        """
        ou, ov = origin_uv
        nu, nv = normal_uv
        nl = max(math.hypot(nu, nv), 1e-6)
        nu, nv = nu / nl, nv / nl
        tu, tv = -nv, nu  # tangent along wall face

        def wxf(p):
            lx, ly, lz = p  # lx along tangent, ly up, lz outward normal
            return (ou + lx * tu + lz * nu, y_bot + ly, ov + lx * tv + lz * nv)

        hw = width * 0.5
        if style == "lancet":
            # Recessed dark stained glass pane + stone sill + splayed jambs + pointed arch head + central mullion
            spring_y = height * 0.70
            # Build 2D lancet arch profile (in local lx, ly)
            arch_pts = [(-hw, 0.0), (hw, 0.0), (hw, spring_y)]
            for k in range(1, 5):
                t = k / 4.0
                ang = t * (math.pi * 0.42)
                arch_pts.append((hw * math.cos(ang), spring_y + (height - spring_y) * math.sin(ang) / math.sin(math.pi * 0.42)))
            arch_pts.append((0.0, height))
            for k in range(3, 0, -1):
                t = k / 4.0
                ang = t * (math.pi * 0.42)
                arch_pts.append((-hw * math.cos(ang), spring_y + (height - spring_y) * math.sin(ang) / math.sin(math.pi * 0.42)))
            arch_pts.append((-hw, spring_y))
            n = len(arch_pts)
            # Outer stone surround
            jamb = 0.22
            outer_pts = []
            for lx, ly in arch_pts:
                s = (hw + jamb) / max(hw, 0.01)
                outer_pts.append((lx * s, max(-0.08, ly * (1.0 + jamb * 0.8 / max(height, 0.1)))))
            # Extrude stone backing surround
            pts = [wxf((x, y, -0.06)) for x, y in outer_pts] + [wxf((x, y, depth)) for x, y in outer_pts]
            faces = [list(range(n - 1, -1, -1)), list(range(n, 2 * n))]
            for i in range(n):
                j = (i + 1) % n
                faces.append([i, j, n + j, n + i])
            self.add_prism(pts, faces, trim_mat, 2.5)
            # Stained glass pane proud inside surround (slightly in front of backing face for clean visibility)
            gpts = [wxf((x * 0.90, y * 0.95 + 0.12, depth - 0.04)) for x, y in arch_pts] + [wxf((x * 0.90, y * 0.95 + 0.12, depth + 0.06)) for x, y in arch_pts]
            self.add_prism(gpts, faces, glass_mat, 1.8)
            # Sloped projecting limestone sill
            self.add_box(-hw - 0.30, hw + 0.30, -0.18, 0.06, -0.05, depth + 0.24, trim_mat, 2.0, xform=wxf)
            if add_mullion and width >= 1.1:
                fork_y = spring_y * 0.90
                self.add_box(-0.06, 0.06, 0.06, fork_y + 0.05, depth - 0.02, depth + 0.13, trim_mat, 1.6, xform=wxf)
                self.add_box(-hw * 0.80, hw * 0.80, spring_y * 0.50 - 0.055, spring_y * 0.50 + 0.055, depth - 0.02, depth + 0.11, trim_mat, 1.6, xform=wxf)
                # Clean Gothic Y-tracery fork emerging directly from mullion top to arch shoulders
                fork_h = (height - fork_y) * 0.72
                for sgn in (-1.0, 1.0):
                    self.add_box(
                        -0.055, 0.055, 0.0, fork_h, depth - 0.02, depth + 0.12, trim_mat, 1.6,
                        xform=lambda p, sg=sgn, fy=fork_y: wxf((p[0] + sg * p[1] * 0.62, fy + p[1], p[2])),
                    )

        elif style == "round_arch" or style == "louvre":
            spring_y = height - hw
            arch_pts = [(-hw, 0.0), (hw, 0.0)]
            for k in range(0, 9):
                a = math.pi * k / 8.0
                arch_pts.append((hw * math.cos(a), spring_y + hw * math.sin(a)))
            n = len(arch_pts)
            jamb = 0.24
            outer_pts = []
            for lx, ly in arch_pts:
                if ly < spring_y:
                    outer_pts.append((lx + (jamb if lx > 0 else -jamb), max(-0.06, ly)))
                else:
                    dx, dy = lx, ly - spring_y
                    dl = max(math.hypot(dx, dy), 1e-4)
                    outer_pts.append((dx * (hw + jamb) / hw, spring_y + dy * (hw + jamb) / hw))
            pts = [wxf((x, y, -0.06)) for x, y in outer_pts] + [wxf((x, y, depth)) for x, y in outer_pts]
            faces = [list(range(n - 1, -1, -1)), list(range(n, 2 * n))]
            for i in range(n):
                j = (i + 1) % n
                faces.append([i, j, n + j, n + i])
            self.add_prism(pts, faces, trim_mat, 2.5)
            # Pane or dark belfry shadow
            gpts = [wxf((x * 0.92, y * 0.95 + 0.08, depth - 0.03)) for x, y in arch_pts] + [wxf((x * 0.92, y * 0.95 + 0.08, depth + 0.06)) for x, y in arch_pts]
            self.add_prism(gpts, faces, glass_mat, 2.2)
            # Sill + keystone
            self.add_box(-hw - 0.30, hw + 0.30, -0.18, 0.06, -0.05, depth + 0.24, trim_mat, 2.0, xform=wxf)
            self.add_box(-0.18, 0.18, height + 0.02, height + 0.42, -0.04, depth + 0.20, trim_mat, 1.5, xform=wxf)
            if style == "louvre" and accent_mat is not None:
                n_slats = max(5, int(height * 2.2))
                for si in range(n_slats):
                    sy = 0.28 + (si / max(1, n_slats - 1)) * (height - hw - 0.12)
                    self.add_box(-hw * 0.88, hw * 0.88, sy - 0.06, sy + 0.06, depth + 0.04, depth + 0.16, accent_mat, 1.5, xform=wxf)
            elif add_mullion:
                self.add_box(-0.045, 0.045, 0.06, height - 0.16, depth + 0.03, depth + 0.11, trim_mat, 1.5, xform=wxf)
                self.add_box(-hw * 0.88, hw * 0.88, spring_y - 0.05, spring_y + 0.05, depth + 0.03, depth + 0.11, trim_mat, 1.5, xform=wxf)

        elif style == "rect":
            # Dressed stone surround frame + dark glass + optional Valais louvered shutters
            j = 0.17
            self.add_box(-hw - j, hw + j, -0.12, height + j, -0.05, depth, trim_mat, 2.5, xform=wxf)
            self.add_box(-hw, hw, 0.06, height - 0.04, depth - 0.02, depth + 0.06, glass_mat, 1.5, xform=wxf)
            self.add_box(-hw - 0.22, hw + 0.22, -0.16, 0.04, -0.04, depth + 0.20, trim_mat, 2.0, xform=wxf)
            # Central mullion bar
            self.add_box(-0.04, 0.04, 0.06, height - 0.04, depth + 0.04, depth + 0.09, trim_mat, 1.2, xform=wxf)
            self.add_box(-hw, hw, height * 0.56 - 0.035, height * 0.56 + 0.035, depth + 0.04, depth + 0.09, trim_mat, 1.2, xform=wxf)
            if shutters and accent_mat is not None:
                sw = width * 0.46
                for sgn in (-1.0, 1.0):
                    sx0 = sgn * (hw + j + 0.04)
                    sx1 = sx0 + sgn * sw
                    self.add_box(sx0, sx1, 0.02, height + 0.04, depth - 0.03, depth + 0.10, accent_mat, 1.5, xform=wxf)

        elif style == "oculus":
            segs = 12
            r_out = hw + 0.26
            pts = []
            for k in range(segs):
                a = 2.0 * math.pi * k / segs
                pts.append(wxf((r_out * math.cos(a), r_out * math.sin(a), -0.05)))
            for k in range(segs):
                a = 2.0 * math.pi * k / segs
                pts.append(wxf((r_out * math.cos(a), r_out * math.sin(a), depth)))
            faces = [list(range(segs - 1, -1, -1)), list(range(segs, 2 * segs))]
            for k in range(segs):
                kn = (k + 1) % segs
                faces.append([k, kn, segs + kn, segs + k])
            self.add_prism(pts, faces, trim_mat, 2.0)
            gpts = []
            for k in range(segs):
                a = 2.0 * math.pi * k / segs
                gpts.append(wxf((hw * math.cos(a), hw * math.sin(a), depth - 0.02)))
            for k in range(segs):
                a = 2.0 * math.pi * k / segs
                gpts.append(wxf((hw * math.cos(a), hw * math.sin(a), depth + 0.08)))
            self.add_prism(gpts, faces, glass_mat, 1.5)
            # Radial stone rose tracery spokes
            for k in range(4):
                a = k * math.pi / 4.0
                ca, sa = math.cos(a), math.sin(a)
                self.add_box(-hw * 0.96, hw * 0.96, -0.045, 0.045, depth + 0.05, depth + 0.13, trim_mat, 1.0,
                             xform=lambda p, ca=ca, sa=sa: wxf((p[0] * ca - p[1] * sa, p[0] * sa + p[1] * ca, p[2])))

        elif style == "clock":
            segs = 20
            r_out = hw + 0.20
            # Gold outer bezel ring
            pts = []
            for k in range(segs):
                a = 2.0 * math.pi * k / segs
                pts.append(wxf((r_out * math.cos(a), r_out * math.sin(a), -0.05)))
            for k in range(segs):
                a = 2.0 * math.pi * k / segs
                pts.append(wxf((r_out * math.cos(a), r_out * math.sin(a), depth)))
            faces = [list(range(segs - 1, -1, -1)), list(range(segs, 2 * segs))]
            for k in range(segs):
                kn = (k + 1) % segs
                faces.append([k, kn, segs + kn, segs + k])
            self.add_prism(pts, faces, trim_mat, 2.0, smooth=True)
            # Dark navy clock dial face
            dpts = []
            for k in range(segs):
                a = 2.0 * math.pi * k / segs
                dpts.append(wxf((hw * math.cos(a), hw * math.sin(a), depth - 0.01)))
            for k in range(segs):
                a = 2.0 * math.pi * k / segs
                dpts.append(wxf((hw * math.cos(a), hw * math.sin(a), depth + 0.07)))
            self.add_prism(dpts, faces, glass_mat, 1.5, smooth=True)
            # 12 subtle gold hour marker pips around rim
            for k in range(12):
                a = math.radians(k * 30.0)
                rx, ry = (hw * 0.82) * math.cos(a), (hw * 0.82) * math.sin(a)
                pip = 0.08 if (k % 3 == 0) else 0.045
                self.add_box(rx - pip, rx + pip, ry - pip, ry + pip, depth + 0.05, depth + 0.11, trim_mat, 1.0, xform=wxf)
            # Classic 10:10 gilded clock hands + center boss
            self.add_box(-0.04, 0.04, 0.0, hw * 0.56, depth + 0.07, depth + 0.13, trim_mat, 1.0,
                         xform=lambda p: wxf((p[0] * math.cos(math.radians(58)) - p[1] * math.sin(math.radians(58)),
                                              p[0] * math.sin(math.radians(58)) + p[1] * math.cos(math.radians(58)), p[2])))
            self.add_box(-0.032, 0.032, 0.0, hw * 0.76, depth + 0.08, depth + 0.14, trim_mat, 1.0,
                         xform=lambda p: wxf((p[0] * math.cos(math.radians(-52)) - p[1] * math.sin(math.radians(-52)),
                                              p[0] * math.sin(math.radians(-52)) + p[1] * math.cos(math.radians(-52)), p[2])))
            self.add_box(-0.09, 0.09, -0.09, 0.09, depth + 0.06, depth + 0.16, trim_mat, 1.0, xform=wxf)

        elif style == "portal_gothic":
            door_mat = accent_mat if accent_mat is not None else "timber_oak"
            def _ogive_arch(ow, oh, sp_frac=0.58):
                sp = oh * sp_frac
                ap = [(-ow, 0.0), (ow, 0.0), (ow, sp)]
                for k in range(1, 6):
                    t = k / 5.0
                    ap.append((ow * (1.0 - t) ** 1.15, sp + (oh - sp) * math.sin(t * math.pi * 0.5)))
                for k in range(4, -1, -1):
                    t = k / 5.0
                    ap.append((-ow * (1.0 - t) ** 1.15, sp + (oh - sp) * math.sin(t * math.pi * 0.5)))
                return ap

            # Outer recessed stone jamb pilasters (hollow-feeling stepped surround instead of a flat slab!)
            outer_ow = hw + 0.68
            outer_oh = height + 0.78
            sp_h = height * 0.58
            for sgn in (-1.0, 1.0):
                # 2 stepped side jamb piers
                self.add_box(sgn * hw, sgn * outer_ow, 0.0, sp_h + 0.15, -0.08, depth + 0.54, trim_mat, 2.0, xform=wxf)
                self.add_box(sgn * (hw + 0.28), sgn * (outer_ow + 0.22), 0.0, sp_h + 0.20, -0.08, depth + 0.68, trim_mat, 2.0, xform=wxf)
                # Impost capital molding at arch springline
                self.add_box(sgn * (hw - 0.06), sgn * (outer_ow + 0.28), sp_h, sp_h + 0.22, -0.06, depth + 0.74, trim_mat, 1.6, xform=wxf)

            # Deep dark recessed tympanum/shadow niche behind pointed arch
            ap_in = _ogive_arch(hw + 0.02, height - 0.05, 0.58)
            ni = len(ap_in)
            fi_n = [list(range(ni - 1, -1, -1)), list(range(ni, 2 * ni))] + [[i, (i + 1) % ni, ni + (i + 1) % ni, ni + i] for i in range(ni)]
            self.add_prism([wxf((x, y, -0.08)) for x, y in ap_in] + [wxf((x, y, depth + 0.16)) for x, y in ap_in], fi_n, "belfry_dark", 2.0)

            # Pointed stone archivolt hood ring segments (true open carved arch framing the recessed oak doors!)
            for ring_r0, ring_r1, rd in [(hw + 0.02, hw + 0.34, depth + 0.52), (hw + 0.32, hw + 0.72, depth + 0.70)]:
                n_seg = 10
                for k in range(n_seg):
                    t0, t1 = k / n_seg, (k + 1) / n_seg
                    def _arch_pt(rad, t):
                        if t <= 0.5:
                            s = t * 2.0
                            return (-rad * (1.0 - s) ** 1.15, sp_h + (outer_oh - sp_h - (hw + 0.72 - rad) * 0.85) * math.sin(s * math.pi * 0.5))
                        else:
                            s = (1.0 - t) * 2.0
                            return (rad * (1.0 - s) ** 1.15, sp_h + (outer_oh - sp_h - (hw + 0.72 - rad) * 0.85) * math.sin(s * math.pi * 0.5))
                    i0, i1 = _arch_pt(ring_r0, t0), _arch_pt(ring_r0, t1)
                    o0, o1 = _arch_pt(ring_r1, t0), _arch_pt(ring_r1, t1)
                    qpts = [
                        wxf((i0[0], i0[1], depth + 0.02)), wxf((o0[0], o0[1], depth + 0.02)),
                        wxf((o1[0], o1[1], depth + 0.02)), wxf((i1[0], i1[1], depth + 0.02)),
                        wxf((i0[0], i0[1], rd)), wxf((o0[0], o0[1], rd)),
                        wxf((o1[0], o1[1], rd)), wxf((i1[0], i1[1], rd)),
                    ]
                    self.add_prism(qpts, [[0, 3, 2, 1], [4, 5, 6, 7], [0, 1, 5, 4], [2, 3, 7, 6], [1, 2, 6, 5], [3, 0, 4, 7]], trim_mat, 1.8)

            # Recessed carved oak double doors + stone lintel transom + gilded cross relief in tympanum
            self.add_box(-hw * 0.96, hw * 0.96, 0.0, sp_h, depth + 0.14, depth + 0.28, door_mat, 2.0, xform=wxf)
            self.add_box(-hw * 1.02, hw * 1.02, sp_h - 0.08, sp_h + 0.18, depth + 0.14, depth + 0.42, trim_mat, 1.8, xform=wxf)
            # Subtle tympanum medallion / carved stone cross
            self.add_box(-0.08, 0.08, sp_h + 0.35, sp_h + 1.15, depth + 0.15, depth + 0.30, trim_mat, 1.2, xform=wxf)
            self.add_box(-0.34, 0.34, sp_h + 0.72, sp_h + 0.88, depth + 0.15, depth + 0.30, trim_mat, 1.2, xform=wxf)
            # Center iron meeting stile & horizontal strap hinges
            self.add_box(-0.05, 0.05, 0.04, sp_h - 0.08, depth + 0.26, depth + 0.34, "metal_dark", 1.0, xform=wxf)
            for hy in (sp_h * 0.24, sp_h * 0.64):
                self.add_box(-hw * 0.88, -0.10, hy - 0.04, hy + 0.04, depth + 0.26, depth + 0.32, "metal_dark", 1.0, xform=wxf)
                self.add_box(0.10, hw * 0.88, hy - 0.04, hy + 0.04, depth + 0.26, depth + 0.32, "metal_dark", 1.0, xform=wxf)
            # Stone entrance steps
            for s in range(3):
                self.add_box(-hw - 0.90 - s * 0.25, hw + 0.90 + s * 0.25, -0.22 * (s + 1), -0.22 * s, 0.0, depth + 0.95 + s * 0.36, trim_mat, 2.0, xform=wxf)

        elif style == "portal_neo":
            door_mat = accent_mat if accent_mat is not None else "timber_larch"
            # Neoclassical dressed limestone pilasters + architrave + projecting dark-slate auvent canopy!
            self.add_box(-hw - 0.65, hw + 0.65, -0.05, height + 0.55, -0.05, depth + 0.32, trim_mat, 2.2, xform=wxf)
            self.add_box(-hw, hw, 0.0, height, depth + 0.26, depth + 0.40, door_mat, 2.0, xform=wxf)
            self.add_box(-0.04, 0.04, 0.0, height, depth + 0.38, depth + 0.45, "metal_dark", 1.0, xform=wxf)
            # Small projecting auvent canopy over entrance (matches Siontourisme description!)
            self.add_box(-hw - 0.95, hw + 0.95, height + 0.48, height + 0.72, 0.0, depth + 1.55, "lauze_roof", 2.0,
                         xform=lambda p: wxf((p[0], p[1] - p[2] * 0.22, p[2])))
            for sgn in (-1.0, 1.0):
                self.add_box(sgn * (hw + 0.58) - 0.10, sgn * (hw + 0.58) + 0.10, height - 0.65, height + 0.48, depth + 0.22, depth + 1.15, "timber_larch", 1.6, xform=wxf)
            for s in range(2):
                self.add_box(-hw - 0.75 - s * 0.25, hw + 0.75 + s * 0.25, -0.22 * (s + 1), -0.22 * s, 0.0, depth + 0.90 + s * 0.36, trim_mat, 2.0, xform=wxf)

    def add_stepped_buttress(self, u: float, v: float, nu: float, nv: float, y_bot: float, y_top: float, width: float = 1.05, proj: float = 1.55, wall_mat: str = "wall_stone", trim_mat: str = "stone_trim"):
        """3-tier stepped late-Gothic buttress with sloped limestone weatherings."""
        nl = max(math.hypot(nu, nv), 1e-6)
        nu, nv = nu / nl, nv / nl
        tu, tv = -nv, nu

        def bxf(p):
            lx, ly, lz = p
            return (u + lx * tu + lz * nu, ly, v + lx * tv + lz * nv)

        tiers = [
            (y_bot, y_bot + (y_top - y_bot) * 0.42, proj, width),
            (y_bot + (y_top - y_bot) * 0.40, y_bot + (y_top - y_bot) * 0.74, proj * 0.74, width * 0.90),
            (y_bot + (y_top - y_bot) * 0.72, y_top, proj * 0.50, width * 0.80),
        ]
        for ya, yb, p_len, w in tiers:
            self.add_box(-w * 0.5, w * 0.5, ya, yb, -0.35, p_len, wall_mat, 3.2, xform=bxf)
            # Dressed limestone chamfered weathering cap
            self.add_box(-w * 0.56, w * 0.56, yb - 0.05, yb + 0.26, -0.35, p_len + 0.14, trim_mat, 2.2, xform=bxf)

    def finalize(self) -> bpy.types.Object:
        bmesh.ops.triangulate(self.bm, faces=self.bm.faces[:])
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces[:])
        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for mn in self.mat_order:
            mesh.materials.append(self.mats[mn])
        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.collection.objects.link(obj)
        tri_count = sum(max(1, len(p.vertices) - 2) for p in mesh.polygons)
        print(f"  [build] {self.name:30s}: {len(mesh.vertices):6d} verts, {tri_count:6d} tris, {len(self.mat_order)} mats")
        return obj


# ---------------------------------------------------------------------------
# LANDMARK 1: Eglise Saint-Theodule (bid=1135) — Flamboyant Gothic (1514-1516)
# ---------------------------------------------------------------------------
# Exact swisstopo center: (-299.7, 0.0, -184.8), rotY = +22.8 deg (WSW -> ENE)
# DTM around footprint: 34.22m .. 35.95m -> solid foundation down to y = 30.8m!

THEODULE_CENTER = (-299.7, 35.0, -184.8)
THEODULE_ANG_DEG = 22.8


def build_saint_theodule(mats: dict[str, bpy.types.Material], world_space: bool = False) -> bpy.types.Object:
    raw_xf = make_local_to_world(THEODULE_CENTER[0], THEODULE_CENTER[2], THEODULE_ANG_DEG, handed_right=True) if world_space else make_local_to_rel(THEODULE_ANG_DEG, handed_right=True)
    y_shift = 0.0 if world_space else -THEODULE_CENTER[1]
    xf = lambda p: (raw_xf(p)[0], raw_xf(p)[1] + y_shift, raw_xf(p)[2])
    b = WatertightBuilder("oldtown_saint_theodule", mats, base_xform=xf)

    Y_FOUND = 30.8     # -3.4m below min DTM 34.22m
    Y_PLINTH = 36.7    # Dressed schist socle top
    Y_SILL_BAND = 41.2 # Horizontal Gothic string course
    Y_EAVE = 49.8      # Main nave & choir eaves (matches swisstopo ~50m)
    Y_RIDGE = 54.4     # Steep alpine slate ridge (matches swisstopo ~54m)
    Y_SIDE_EAVE = 46.2
    Y_SIDE_RIDGE = 49.6

    # Exact local footprint (from decoded city_6_7.rcga bid=1135):
    #   Nave: u in [-19.64, +14.82], v in [-6.06, +5.80]
    #   Polygonal 5-sided choir apse: u in [14.82, 21.40], v in [-5.14, +4.89]
    #   North chapel: u in [-1.35, +6.85], v in [-11.78, -5.10]
    #   South chapel: u in [-1.37, +14.82], v in [+5.80, +11.72]
    #   SW stair turret: u in [-15.83, -13.63], v in [+5.80, +7.96]

    # 1. Main Nave body + plinth + string course + eaves cornice
    b.add_box(-19.6, 14.85, Y_FOUND, Y_PLINTH, -6.05, 5.80, "plinth_schist", 4.0)
    b.add_box(-19.78, 14.95, Y_PLINTH - 0.15, Y_PLINTH + 0.25, -6.22, 5.96, "stone_trim", 3.0)
    b.add_box(-19.6, 14.85, Y_PLINTH, Y_EAVE, -6.05, 5.80, "wall_stone", 5.8)
    b.add_box(-19.76, 14.90, Y_SILL_BAND - 0.16, Y_SILL_BAND + 0.16, -6.20, 5.94, "stone_trim", 3.0)
    b.add_box(-19.82, 14.98, Y_EAVE - 0.42, Y_EAVE + 0.05, -6.26, 6.00, "stone_trim", 3.0)

    # Steep nave pitched dark Valais lauze roof
    b.add_gable_roof(
        -19.6, 14.85, -6.05, 5.80,
        Y_EAVE, Y_RIDGE, along_u=True, overhang=0.65, thick=0.34,
        roof_mat="lauze_roof", gable_mat="wall_stone", trim_mat="stone_trim", ridge_mat="copper_ridge",
        add_gable_ends=True, gable_coping=True,
    )

    # 2. East 5-Sided Polygonal Gothic Choir / Apse
    apse_poly = [
        (14.3, -5.12),
        (18.55, -5.12),
        (21.40, -2.26),
        (21.40, 2.08),
        (18.52, 4.89),
        (14.3, 4.89),
    ]
    b.add_poly_extrude(apse_poly, Y_FOUND, Y_PLINTH, "plinth_schist", 3.8)
    b.add_poly_extrude(apse_poly, Y_PLINTH, Y_EAVE, "wall_stone", 4.2)
    b.add_hipped_poly_roof(apse_poly, (14.85, 0.0), Y_EAVE, Y_RIDGE, overhang=0.62, thick=0.32, mat_name="lauze_roof", uv_tile_m=3.8)
    # Apse string course & cornice collars
    b.add_poly_extrude([(u + (0.16 if u > 15 else 0.0), v + (0.16 if v > 0 else -0.16)) for u, v in apse_poly], Y_PLINTH - 0.12, Y_PLINTH + 0.24, "stone_trim", 3.0)
    b.add_poly_extrude([(u + (0.18 if u > 15 else 0.0), v + (0.18 if v > 0 else -0.18)) for u, v in apse_poly], Y_EAVE - 0.40, Y_EAVE + 0.06, "stone_trim", 3.0)

    # 3. North Side Chapel / Transept Wing
    b.add_box(-1.35, 6.85, Y_FOUND, Y_PLINTH, -11.78, -5.4, "plinth_schist", 3.8)
    b.add_box(-1.50, 7.00, Y_PLINTH - 0.12, Y_PLINTH + 0.22, -11.94, -5.4, "stone_trim", 2.8)
    b.add_box(-1.35, 6.85, Y_PLINTH, Y_SIDE_EAVE, -11.78, -5.4, "wall_stone", 4.2)
    b.add_box(-1.52, 7.02, Y_SIDE_EAVE - 0.36, Y_SIDE_EAVE + 0.04, -11.95, -5.4, "stone_trim", 2.8)
    b.add_gable_roof(
        -1.35, 6.85, -11.78, -4.6,
        Y_SIDE_EAVE, Y_SIDE_RIDGE, along_u=False, overhang=0.52, thick=0.28,
        roof_mat="lauze_roof", gable_mat="wall_stone", trim_mat="stone_trim", ridge_mat="copper_ridge",
    )

    # 4. South Side Wing / Sacristy Chapel
    b.add_box(-1.37, 14.82, Y_FOUND, Y_PLINTH, 5.2, 11.72, "plinth_schist", 3.8)
    b.add_box(-1.52, 14.97, Y_PLINTH - 0.12, Y_PLINTH + 0.22, 5.2, 11.88, "stone_trim", 2.8)
    b.add_box(-1.37, 14.82, Y_PLINTH, Y_SIDE_EAVE, 5.2, 11.72, "wall_stone", 4.2)
    b.add_box(-1.54, 14.99, Y_SIDE_EAVE - 0.36, Y_SIDE_EAVE + 0.04, 5.2, 11.89, "stone_trim", 2.8)
    b.add_gable_roof(
        -1.37, 14.82, 4.4, 11.72,
        Y_SIDE_EAVE, Y_SIDE_RIDGE + 0.8, along_u=False, overhang=0.52, thick=0.28,
        roof_mat="lauze_roof", gable_mat="wall_stone", trim_mat="stone_trim", ridge_mat="copper_ridge",
    )

    # 5. South-West Engaged Stair Turret (tourelle d'escalier — documented historical feature!)
    b.add_box(-15.83, -13.63, Y_FOUND, Y_PLINTH, 5.6, 7.96, "plinth_schist", 3.0)
    b.add_box(-15.83, -13.63, Y_PLINTH, Y_EAVE - 0.6, 5.6, 7.96, "wall_stone", 3.2)
    b.add_box(-16.00, -13.46, Y_EAVE - 0.95, Y_EAVE - 0.50, 5.45, 8.13, "stone_trim", 2.2)
    # Steep pyramidal slate cap & iron finial
    b.add_hipped_poly_roof([(-15.83, 5.6), (-13.63, 5.6), (-13.63, 7.96), (-15.83, 7.96)],
                           (-14.73, 6.78), Y_EAVE - 0.50, Y_EAVE + 2.8, overhang=0.35, thick=0.20, mat_name="lauze_roof", uv_tile_m=2.5)
    b.add_cylinder(-14.73, Y_EAVE + 2.6, Y_EAVE + 3.9, 6.78, 0.05, 0.025, 8, "metal_dark", 1.0)
    # Narrow slit stair windows
    for sy in (40.2, 43.4, 46.4):
        b.add_box(-14.88, -14.58, sy, sy + 1.05, 7.90, 8.08, "belfry_dark", 1.0)

    # 6. Stepped Late-Gothic Buttresses around Nave, Apse & Chapels
    # South nave buttresses
    for bu in (-19.1, -9.8, -4.8):
        b.add_stepped_buttress(bu, 5.80, 0.0, 1.0, Y_FOUND, Y_EAVE - 0.5, width=1.05, proj=1.55)
    # North nave buttresses
    for bu in (-19.1, -13.2, -7.2, 10.6):
        b.add_stepped_buttress(bu, -6.05, 0.0, -1.0, Y_FOUND, Y_EAVE - 0.5, width=1.05, proj=1.55)
    # West facade diagonal/corner buttresses flanking main portal
    b.add_stepped_buttress(-19.6, -5.65, -1.0, -0.35, Y_FOUND, Y_EAVE - 0.8, width=1.10, proj=1.75)
    b.add_stepped_buttress(-19.6, 5.40, -1.0, 0.35, Y_FOUND, Y_EAVE - 0.8, width=1.10, proj=1.75)
    # Apse corner buttresses (radial!)
    for bu, bv, nu, nv in [
        (18.55, -5.12, 0.55, -0.84),
        (21.40, -2.26, 0.88, -0.47),
        (21.40, 2.08, 0.88, 0.47),
        (18.52, 4.89, 0.55, 0.84),
    ]:
        b.add_stepped_buttress(bu, bv, nu, nv, Y_FOUND, Y_EAVE - 0.6, width=0.95, proj=1.65)
    # Side chapel corner buttresses
    for bu, bv, nu, nv in [
        (-1.35, -11.78, -0.6, -0.8), (6.85, -11.78, 0.6, -0.8),
        (-1.37, 11.72, -0.6, 0.8), (14.82, 11.72, 0.6, 0.8),
    ]:
        b.add_stepped_buttress(bu, bv, nu, nv, Y_FOUND, Y_SIDE_EAVE - 0.5, width=0.90, proj=1.20)

    # 7. Flamboyant Gothic Pointed Lancet Windows & Stained Glass
    # Apse tall lancets (5 faces: east, NE, SE, N choir, S choir)
    apse_windows = [
        ((21.40, -0.09), (1.0, 0.0), 1.65, 6.8),
        ((19.97, -3.69), (0.71, -0.71), 1.50, 6.8),
        ((19.96, 3.48), (0.71, 0.71), 1.50, 6.8),
        ((16.68, -5.12), (0.0, -1.0), 1.55, 6.6),
    ]
    for pos, nrm, w, h in apse_windows:
        b.add_wall_panel_detail(pos, nrm, Y_SILL_BAND + 0.15, h, w, 0.24, "lancet", "stone_trim", "stained_glass", add_mullion=True)

    # North nave lancet bays
    for bu in (-16.2, -10.2, -4.3, 12.6):
        b.add_wall_panel_detail((bu, -6.05), (0.0, -1.0), Y_SILL_BAND + 0.15, 6.2, 1.55, 0.22, "lancet", "stone_trim", "stained_glass")
    # South nave lancet bays (west of south chapel)
    for bu in (-17.6, -11.5, -7.2, -3.0):
        b.add_wall_panel_detail((bu, 5.80), (0.0, 1.0), Y_SILL_BAND + 0.15, 6.2, 1.50, 0.22, "lancet", "stone_trim", "stained_glass")
    # North chapel lancet pair + east/west lancets
    for bu in (1.2, 4.3):
        b.add_wall_panel_detail((bu, -11.78), (0.0, -1.0), Y_SILL_BAND - 1.2, 4.9, 1.25, 0.20, "lancet", "stone_trim", "stained_glass")
    b.add_wall_panel_detail((-1.35, -8.8), (-1.0, 0.0), Y_SILL_BAND - 1.0, 4.4, 1.15, 0.20, "lancet", "stone_trim", "stained_glass", add_mullion=False)
    b.add_wall_panel_detail((6.85, -8.8), (1.0, 0.0), Y_SILL_BAND - 1.0, 4.4, 1.15, 0.20, "lancet", "stone_trim", "stained_glass", add_mullion=False)
    # South chapel lancets + sacristy oak side door
    for bu in (3.0, 7.2, 11.4):
        b.add_wall_panel_detail((bu, 11.72), (0.0, 1.0), Y_SILL_BAND - 0.8, 4.8, 1.35, 0.20, "lancet", "stone_trim", "stained_glass")
    b.add_wall_panel_detail((14.82, 8.8), (1.0, 0.0), 35.1, 3.3, 1.55, 0.22, "portal_gothic", "stone_trim", "stained_glass", accent_mat="timber_oak")
    b.add_wall_panel_detail((-1.37, 8.8), (-1.0, 0.0), Y_SILL_BAND - 1.0, 4.2, 1.15, 0.20, "lancet", "stone_trim", "stained_glass", add_mullion=False)

    # 8. Grand West Main Facade: Carved Gothic Portal + Tall West Lancet + Rose Oculus
    b.add_wall_panel_detail((-19.60, -0.13), (-1.0, 0.0), 35.0, 4.9, 2.7, 0.24, "portal_gothic", "stone_trim", "stained_glass", accent_mat="timber_oak")
    b.add_wall_panel_detail((-19.60, -0.13), (-1.0, 0.0), 42.1, 5.8, 2.25, 0.26, "lancet", "stone_trim", "stained_glass", add_mullion=True)
    # Flanking smaller west lancets
    for bv in (-3.6, 3.35):
        b.add_wall_panel_detail((-19.60, bv), (-1.0, 0.0), 41.6, 4.2, 1.05, 0.20, "lancet", "stone_trim", "stained_glass", add_mullion=False)
    # Rose oculus centered in west gable tympanum
    b.add_wall_panel_detail((-19.60, -0.13), (-1.0, 0.0), 51.0, 2.1, 2.05, 0.22, "oculus", "stone_trim", "stained_glass")

    # 9. Choir Ridge Flèche / Bell Turret (clocheton — exact crossing ridge!)
    fu, fv = 6.2, -0.12
    # Flared slate base collar sitting cleanly across ridge
    b.add_cylinder(fu, Y_RIDGE - 1.8, Y_RIDGE + 1.0, fv, 1.65, 1.08, 8, "lauze_roof", 2.0, yaw_off_deg=22.5)
    # Octagonal timber-framed bell lantern with louver arches
    b.add_cylinder(fu, Y_RIDGE + 1.0, Y_RIDGE + 4.3, fv, 0.96, 0.96, 8, "timber_oak", 2.0, yaw_off_deg=22.5)
    for k in range(8):
        a = math.radians(k * 45.0)
        b.add_wall_panel_detail((fu + 0.90 * math.cos(a), fv + 0.90 * math.sin(a)), (math.cos(a), math.sin(a)),
                                Y_RIDGE + 1.45, 2.2, 0.56, 0.08, "louvre", "stone_trim", "belfry_dark", accent_mat="timber_oak")
    # Molding cornice + tall slender octagonal slate spire + gold orb & cross
    b.add_cylinder(fu, Y_RIDGE + 4.25, Y_RIDGE + 4.55, fv, 1.16, 1.12, 8, "copper_ridge", 1.5, yaw_off_deg=22.5)
    b.add_cylinder(fu, Y_RIDGE + 4.55, Y_RIDGE + 10.6, fv, 1.02, 0.07, 8, "lauze_roof", 2.0, yaw_off_deg=22.5)
    b.add_lathe(fu, fv, [(0.06, Y_RIDGE + 10.55), (0.24, Y_RIDGE + 10.75), (0.24, Y_RIDGE + 10.95), (0.06, Y_RIDGE + 11.15)], 8, "gold_finial", 1.0)
    b.add_cross(fu, Y_RIDGE + 11.10, fv, 1.65, 0.58, 0.045, "gold_finial")

    # West gable stone cross & east choir ridge cross
    b.add_cross(-19.65, Y_RIDGE + 0.20, -0.13, 1.55, 0.52, 0.05, "metal_dark")
    b.add_cross(14.85, Y_RIDGE + 0.20, 0.0, 1.35, 0.45, 0.045, "metal_dark")

    return b.finalize()


# ---------------------------------------------------------------------------
# LANDMARK 2: Eglise des Jesuites + Old College Courtyard (bid=107)
# ---------------------------------------------------------------------------
# Exact swisstopo origin: (-67.9, 0.0, -188.0), local +U along SSE (-60 deg), +V across WSW
# DTM drops dramatically from ~59m (north-east uphill) to ~37.7m (south-west street)!

JESUITES_ORIGIN = (-67.9, 55.0, -188.0)
JESUITES_ANG_DEG = -60.0
JESUITES_PLACEMENT = (-55.4, 55.0, -168.2)


def build_jesuites_church(mats: dict[str, bpy.types.Material], world_space: bool = False) -> bpy.types.Object:
    ox = JESUITES_ORIGIN[0] - (0.0 if world_space else JESUITES_PLACEMENT[0])
    oz = JESUITES_ORIGIN[2] - (0.0 if world_space else JESUITES_PLACEMENT[2])
    y_shift = 0.0 if world_space else -JESUITES_PLACEMENT[1]
    raw_xf = make_local_to_world(ox, oz, JESUITES_ANG_DEG, handed_right=True)
    xf = lambda p: (raw_xf(p)[0], raw_xf(p)[1] + y_shift, raw_xf(p)[2])
    b = WatertightBuilder("oldtown_jesuites_church", mats, base_xform=xf)

    # Elevations tuned directly against decoded city_7_7.rcga bid=107 + DTM:
    #   Main NW Church: ridge 72.5m (exact swisstopo!), eaves 66.2m, DTM 52..59m
    #   Tower Campanile: base 54..57m, shaft to 84.8m, Byzantine silvery dome + lantern -> 95.8m!
    #   West L-wing: eaves 60.5m, ridge 63.8m, DTM 46..54m
    #   South wing: eaves 57.6m, ridge 61.6m, DTM 38..53m (foundation plunges to y=34.5m -> -3.2m below min!)

    Y_CHURCH_FOUND = 44.0
    Y_CHURCH_PLINTH = 57.2
    Y_CHURCH_EAVE = 66.4
    Y_CHURCH_RIDGE = 72.5

    # 1. Main Church Nave (Eglise des Jesuites proper, Jean-Joseph Andenmatten 1806-1815)
    #    u in [-15.2, +16.2], v in [-7.65, +7.85] (15.5m wide x 31.4m long)
    b.add_box(-15.2, 16.2, Y_CHURCH_FOUND, Y_CHURCH_PLINTH, -7.65, 7.85, "plinth_stone", 4.2)
    b.add_box(-15.42, 16.42, Y_CHURCH_PLINTH - 0.16, Y_CHURCH_PLINTH + 0.28, -7.88, 8.08, "stone_trim", 3.0)
    b.add_box(-15.2, 16.2, Y_CHURCH_PLINTH, Y_CHURCH_EAVE, -7.65, 7.85, "plaster_warm", 5.0)
    # Neoclassical entablature cornice band + frieze
    b.add_box(-15.48, 16.48, Y_CHURCH_EAVE - 0.72, Y_CHURCH_EAVE - 0.50, -7.94, 8.14, "stone_trim", 3.0)
    b.add_box(-15.62, 16.62, Y_CHURCH_EAVE - 0.36, Y_CHURCH_EAVE + 0.08, -8.08, 8.28, "stone_trim", 3.0)

    # Steep dark Valais slate gable roof + pedimented neoclassical gable ends
    b.add_gable_roof(
        -15.2, 16.2, -7.65, 7.85,
        Y_CHURCH_EAVE, Y_CHURCH_RIDGE, along_u=True, overhang=0.68, thick=0.34,
        roof_mat="lauze_roof", gable_mat="plaster_warm", trim_mat="stone_trim", ridge_mat="metal_dark",
        add_gable_ends=True, gable_coping=True,
    )

    # Slight east sacristy projection (matches swisstopo v28..v31 step)
    b.add_box(1.3, 16.2, Y_CHURCH_FOUND, Y_CHURCH_PLINTH, -10.15, -7.5, "plinth_stone", 4.0)
    b.add_box(1.3, 16.2, Y_CHURCH_PLINTH, Y_CHURCH_EAVE - 3.6, -10.15, -7.5, "plaster_warm", 4.5)
    b.add_box(1.15, 16.38, Y_CHURCH_EAVE - 4.0, Y_CHURCH_EAVE - 3.55, -10.32, -7.5, "stone_trim", 2.8)
    b.add_gable_roof(
        1.3, 16.2, -10.15, -6.2,
        Y_CHURCH_EAVE - 3.6, Y_CHURCH_EAVE - 1.2, along_u=True, overhang=0.45, thick=0.26,
        roof_mat="lauze_roof", gable_mat="plaster_warm", trim_mat="stone_trim", ridge_mat="metal_dark",
    )

    # Rhythmic neoclassical pilasters dividing nave into 4 bays along both sides
    for pu in (-14.8, -7.0, 0.8, 8.6, 15.8):
        # West (WSW) side facing Sion Old Town rooftops!
        b.add_box(pu - 0.36, pu + 0.36, Y_CHURCH_PLINTH, Y_CHURCH_EAVE - 0.50, 7.75, 8.16, "stone_trim", 2.8)
        # East (ENE) side facing hillside
        if pu < 1.0:
            b.add_box(pu - 0.36, pu + 0.36, Y_CHURCH_PLINTH, Y_CHURCH_EAVE - 0.50, -7.96, -7.55, "stone_trim", 2.8)
        else:
            b.add_box(pu - 0.36, pu + 0.36, Y_CHURCH_PLINTH, Y_CHURCH_EAVE - 3.60, -10.42, -10.05, "stone_trim", 2.8)

    # Tall round-arched neoclassical nave windows (West face = highly visible hero facade!)
    for wu in (-10.9, -3.1, 4.7, 12.2):
        b.add_wall_panel_detail((wu, 7.85), (0.0, 1.0), Y_CHURCH_PLINTH + 2.0, 5.2, 2.05, 0.24, "round_arch", "stone_trim", "glass_pane", add_mullion=True)
    # East nave arched windows
    for wu in (-10.9, -3.1):
        b.add_wall_panel_detail((wu, -7.65), (0.0, -1.0), Y_CHURCH_PLINTH + 2.0, 5.2, 2.05, 0.24, "round_arch", "stone_trim", "glass_pane", add_mullion=True)
    for wu in (4.7, 12.2):
        b.add_wall_panel_detail((wu, -10.15), (0.0, -1.0), Y_CHURCH_PLINTH + 1.0, 3.6, 1.60, 0.22, "round_arch", "stone_trim", "glass_pane", add_mullion=True)

    # NW Chancel End Facade: sober arcatures + twin round-arched windows + pediment oculus
    for wv in (-3.6, 3.8):
        b.add_wall_panel_detail((-15.20, wv), (-1.0, 0.0), Y_CHURCH_PLINTH + 2.1, 5.0, 1.95, 0.24, "round_arch", "stone_trim", "glass_pane", add_mullion=True)
    b.add_wall_panel_detail((-15.20, 0.1), (-1.0, 0.0), Y_CHURCH_EAVE + 1.6, 2.0, 2.1, 0.22, "oculus", "stone_trim", "glass_pane")
    b.add_cross(-15.25, Y_CHURCH_RIDGE + 0.18, 0.1, 1.50, 0.50, 0.05, "metal_dark")
    # SE Gable oculus & cross
    b.add_wall_panel_detail((16.20, 0.1), (1.0, 0.0), Y_CHURCH_EAVE + 1.6, 1.9, 1.9, 0.22, "oculus", "stone_trim", "glass_pane")

    # Authentic External Covered Wooden Gallery (galerie en bois linking church west wall to college!)
    # Runs from u = 13.8..21.2 along v = +7.85..+12.8
    gal_y0 = 54.6
    gal_y1 = 58.1
    b.add_box(13.6, 19.6, 46.0, gal_y0, 7.6, 11.4, "plinth_stone", 3.6)
    b.add_box(13.6, 19.6, gal_y0, gal_y1, 7.6, 11.0, "timber_larch", 2.8)
    # Gallery timber arcade posts + dark glass gallery windows + lean-to slate roof
    for gu in (14.4, 16.4, 18.4):
        b.add_box(gu - 0.16, gu + 0.16, gal_y0, gal_y1 + 0.1, 10.90, 11.24, "timber_larch", 2.0)
        b.add_wall_panel_detail((gu + 1.0, 11.0), (0.0, 1.0), gal_y0 + 1.05, 1.75, 1.15, 0.14, "rect", "timber_larch", "glass_pane", add_mullion=True)
    b.add_box(13.3, 19.9, gal_y1 - 0.08, gal_y1 + 0.22, 7.4, 11.65, "lauze_roof", 2.5,
              xform=lambda p: (p[0], p[1] - (p[2] - 7.4) * 0.22, p[2]))

    # 2. Iconic Slender Byzantine-Inspired Campanile Bell Tower (1835)
    #    Centered at exact swisstopo tower X=[-61.03,-55.12], Z=[-173.08,-167.22] -> (-58.07, -170.12)
    #    In local (u, v) for JESUITES_ORIGIN (-67.9, -188.0), ang=-60, handed_right=True:
    #      ux,uz = (0.5, 0.866025), vx,vz = (-0.866025, 0.5)
    #      dx,dz = (9.83, 17.88) -> u = 20.40, v = +0.43
    tu, tv = 20.40, 0.43
    t_hw = 2.68  # 5.36m slender square tower
    Y_T_BASE = 48.0
    Y_T_STAGE1 = 68.2
    Y_T_STAGE2 = 75.6
    Y_T_BELFRY = 84.4

    # Masonry plinth & 3 vertical neoclassical stages
    b.add_box(tu - t_hw - 0.22, tu + t_hw + 0.22, Y_T_BASE, 58.2, tv - t_hw - 0.22, tv + t_hw + 0.22, "plinth_stone", 3.6)
    b.add_box(tu - t_hw, tu + t_hw, 58.2, Y_T_STAGE2, tv - t_hw, tv + t_hw, "plaster_warm", 4.2)
    b.add_box(tu - t_hw + 0.14, tu + t_hw - 0.14, Y_T_STAGE2, Y_T_BELFRY, tv - t_hw + 0.14, tv + t_hw - 0.14, "plaster_warm", 3.8)
    # Dressed limestone corner quoins up the full shaft
    for su in (-1.0, 1.0):
        for sv in (-1.0, 1.0):
            b.add_box(tu + su * (t_hw - 0.36) - 0.18, tu + su * (t_hw - 0.36) + 0.18, 58.2, Y_T_STAGE2,
                      tv + sv * (t_hw - 0.36) - 0.18, tv + sv * (t_hw - 0.36) + 0.18, "stone_trim", 2.6)
    # Horizontal string courses & bold belfry cornice
    for cy, pad, th in [(68.2, 0.28, 0.34), (75.6, 0.38, 0.42), (84.2, 0.56, 0.58)]:
        b.add_box(tu - t_hw - pad, tu + t_hw + pad, cy - th * 0.5, cy + th * 0.5, tv - t_hw - pad, tv + t_hw + pad, "stone_trim", 2.8)

    # 4-sided Tall Arched Louvered Belfry Openings + Clock Dials + Lower Blind Arches
    for nrm in [(1.0, 0.0), (-1.0, 0.0), (0.0, 1.0), (0.0, -1.0)]:
        fu_o = tu + nrm[0] * (t_hw - 0.14)
        fv_o = tv + nrm[1] * (t_hw - 0.14)
        b.add_wall_panel_detail((fu_o, fv_o), nrm, Y_T_STAGE2 + 1.15, 6.2, 2.35, 0.22, "louvre", "stone_trim", "belfry_dark", accent_mat="timber_larch")
        # Circular tower clock dials (dark navy dial + gold rim + 10:10 gilded clock hands!)
        cu_o = tu + nrm[0] * (t_hw + 0.02)
        cv_o = tv + nrm[1] * (t_hw + 0.02)
        b.add_wall_panel_detail((cu_o, cv_o), nrm, 72.1, 2.1, 2.15, 0.16, "clock", "gold_finial", "clock_face")
        # Tall recessed blind-arch panel breaking up lower campanile stage
        b.add_wall_panel_detail((cu_o, cv_o), nrm, 60.5, 6.4, 2.45, 0.12, "round_arch", "stone_trim", "plaster_wing", add_mullion=False)

    # Iconic Byzantine-influenced Silvery Zinc Bulbous Dome + Glazed Octagonal Lantern + Finial Cross!
    b.add_cylinder(tu, Y_T_BELFRY + 0.20, Y_T_BELFRY + 1.25, tv, 2.65, 2.38, 8, "stone_trim", 2.5, yaw_off_deg=22.5)
    dome_profile = [
        (2.42, Y_T_BELFRY + 1.20),
        (2.74, Y_T_BELFRY + 2.35),
        (2.86, Y_T_BELFRY + 3.45),
        (2.58, Y_T_BELFRY + 4.55),
        (1.88, Y_T_BELFRY + 5.55),
        (1.18, Y_T_BELFRY + 6.18),
    ]
    b.add_lathe(tu, tv, dome_profile, 24, "zinc_dome", 3.0, smooth=True)
    # Octagonal cupola lantern (y=90.6..93.2)
    b.add_cylinder(tu, Y_T_BELFRY + 6.15, Y_T_BELFRY + 8.35, tv, 1.16, 1.16, 8, "stone_trim", 2.2, yaw_off_deg=22.5)
    for k in range(8):
        a = math.radians(k * 45.0)
        b.add_wall_panel_detail((tu + 1.12 * math.cos(a), tv + 1.12 * math.sin(a)), (math.cos(a), math.sin(a)),
                                Y_T_BELFRY + 6.45, 1.45, 0.56, 0.08, "round_arch", "stone_trim", "glass_pane", add_mullion=False)
    # Upper mini silver cupola cap + gilded orb + wrought-iron cross (apex ~96.5m)
    cap_profile = [
        (1.30, Y_T_BELFRY + 8.35),
        (1.42, Y_T_BELFRY + 8.85),
        (1.15, Y_T_BELFRY + 9.45),
        (0.56, Y_T_BELFRY + 10.05),
        (0.14, Y_T_BELFRY + 10.35),
    ]
    b.add_lathe(tu, tv, cap_profile, 18, "zinc_dome", 2.0, smooth=True)
    b.add_lathe(tu, tv, [(0.08, Y_T_BELFRY + 10.30), (0.32, Y_T_BELFRY + 10.58), (0.32, Y_T_BELFRY + 10.82), (0.08, Y_T_BELFRY + 11.10)], 12, "gold_finial", 1.0, smooth=True)
    b.add_cross(tu, Y_T_BELFRY + 11.02, tv, 1.95, 0.68, 0.055, "gold_finial")

    # 3. West Courtyard L-Wing (Ancien College wing curving south along west street!)
    #    u in [14.2, 27.6], v in [12.0, 24.4] — DTM ~46..54m
    Y_W_FOUND = 40.0
    Y_W_PLINTH = 51.8
    Y_W_EAVE = 60.6
    Y_W_RIDGE = 64.0
    b.add_box(14.2, 27.6, Y_W_FOUND, Y_W_PLINTH, 12.0, 24.4, "plinth_stone", 4.2)
    b.add_box(14.0, 27.8, Y_W_PLINTH - 0.14, Y_W_PLINTH + 0.24, 11.82, 24.58, "stone_trim", 3.0)
    b.add_box(14.2, 27.6, Y_W_PLINTH, Y_W_EAVE, 12.0, 24.4, "plaster_wing", 4.8)
    b.add_box(14.0, 27.8, Y_W_EAVE - 0.38, Y_W_EAVE + 0.06, 11.82, 24.58, "stone_trim", 2.8)
    b.add_gable_roof(
        14.2, 27.6, 12.0, 24.4,
        Y_W_EAVE, Y_W_RIDGE, along_u=True, overhang=0.58, thick=0.28,
        roof_mat="lauze_roof", gable_mat="plaster_wing", trim_mat="stone_trim", ridge_mat="metal_dark",
    )
    # Shuttered neoclassical windows across 2 upper floors on West street & East courtyard sides
    for fy in (53.2, 56.9):
        for wu in (16.4, 20.8, 25.0):
            b.add_wall_panel_detail((wu, 24.4), (0.0, 1.0), fy, 2.05, 1.28, 0.16, "rect", "stone_trim", "glass_pane", accent_mat="shutter_slate", shutters=True)
            b.add_wall_panel_detail((wu, 12.0), (0.0, -1.0), fy, 2.05, 1.28, 0.16, "rect", "stone_trim", "glass_pane", accent_mat="shutter_slate", shutters=True)
        for wv in (15.4, 19.6):
            b.add_wall_panel_detail((14.2, wv), (-1.0, 0.0), fy, 2.05, 1.28, 0.16, "rect", "stone_trim", "glass_pane", accent_mat="shutter_slate", shutters=True)

    # 4. South-West / South Courtyard Entrance Wing (Rue du Vieux-College facade!)
    #    u in [26.8, 46.2], v in [14.2, 26.8] — downhill DTM drops to ~38m!
    Y_S_FOUND = 34.5   # -3.2m below min DTM 37.7m!
    Y_S_PLINTH = 49.4
    Y_S_EAVE = 58.6
    Y_S_RIDGE = 62.4
    b.add_box(26.8, 46.2, Y_S_FOUND, Y_S_PLINTH, 14.2, 26.8, "plinth_stone", 4.2)
    b.add_box(26.6, 46.4, Y_S_PLINTH - 0.15, Y_S_PLINTH + 0.25, 14.0, 27.0, "stone_trim", 3.0)
    b.add_box(26.8, 46.2, Y_S_PLINTH, Y_S_EAVE, 14.2, 26.8, "plaster_wing", 4.8)
    b.add_box(26.6, 46.4, Y_S_EAVE - 0.40, Y_S_EAVE + 0.06, 14.0, 27.0, "stone_trim", 2.8)
    b.add_gable_roof(
        26.8, 46.2, 14.2, 26.8,
        Y_S_EAVE, Y_S_RIDGE, along_u=True, overhang=0.58, thick=0.28,
        roof_mat="lauze_roof", gable_mat="plaster_wing", trim_mat="stone_trim", ridge_mat="metal_dark",
    )
    # 3 stories of shuttered Valais windows on both street & courtyard faces
    for fy in (50.6, 54.4):
        for wu in (29.8, 34.0, 38.2, 42.6):
            b.add_wall_panel_detail((wu, 26.8), (0.0, 1.0), fy, 2.0, 1.25, 0.16, "rect", "stone_trim", "glass_pane", accent_mat="shutter_slate", shutters=True)
            b.add_wall_panel_detail((wu, 14.2), (0.0, -1.0), fy, 2.0, 1.25, 0.16, "rect", "stone_trim", "glass_pane", accent_mat="shutter_slate", shutters=True)
    # Lower downhill stone terrace blind arcatures facing SW street
    for wu in (31.0, 36.2, 41.4):
        b.add_wall_panel_detail((wu, 26.8), (0.0, 1.0), 44.2, 3.8, 2.4, 0.18, "round_arch", "stone_trim", "belfry_dark", add_mullion=False)

    # 5. South-East Corner Pavilion & Main Entrance Auvent Porch (u in [42.0, 50.4], v in [3.2, 19.6])
    #    Pulled inside bid=107 south boundary (Z <= -131.6) with zero overlap into neighbor bid=250.
    Y_SE_PLINTH = 52.4
    Y_SE_EAVE = 60.2
    Y_SE_RIDGE = 63.8
    b.add_box(42.0, 50.4, Y_S_FOUND, Y_SE_PLINTH, 3.2, 19.6, "plinth_stone", 4.2)
    b.add_box(41.8, 50.6, Y_SE_PLINTH - 0.14, Y_SE_PLINTH + 0.24, 3.0, 19.8, "stone_trim", 3.0)
    b.add_box(42.0, 50.4, Y_SE_PLINTH, Y_SE_EAVE, 3.2, 19.6, "plaster_warm", 4.8)
    b.add_box(41.8, 50.6, Y_SE_EAVE - 0.40, Y_SE_EAVE + 0.06, 3.0, 19.8, "stone_trim", 2.8)
    b.add_gable_roof(
        42.0, 50.4, 3.2, 19.6,
        Y_SE_EAVE, Y_SE_RIDGE, along_u=False, overhang=0.58, thick=0.28,
        roof_mat="lauze_roof", gable_mat="plaster_warm", trim_mat="stone_trim", ridge_mat="metal_dark",
    )
    # Main entrance portal with classic auvent slate canopy (east face, clear of bid=250 & local DTM!)
    b.add_wall_panel_detail((50.4, 15.2), (1.0, 0.0), 53.0, 3.6, 2.25, 0.22, "portal_neo", "stone_trim", "glass_pane", accent_mat="timber_larch")
    for fy in (53.8, 57.0):
        for wv in (6.4, 10.6):
            b.add_wall_panel_detail((50.4, wv), (1.0, 0.0), fy, 2.0, 1.25, 0.16, "rect", "stone_trim", "glass_pane", accent_mat="shutter_slate", shutters=True)
        for wv in (6.4, 10.6, 15.2):
            b.add_wall_panel_detail((42.0, wv), (-1.0, 0.0), fy, 2.0, 1.25, 0.16, "rect", "stone_trim", "glass_pane", accent_mat="shutter_slate", shutters=True)
        for wu in (45.2, 48.2):
            b.add_wall_panel_detail((wu, 19.6), (0.0, 1.0), fy, 2.0, 1.25, 0.16, "rect", "stone_trim", "glass_pane", accent_mat="shutter_slate", shutters=True)
            b.add_wall_panel_detail((wu, 3.2), (0.0, -1.0), fy, 2.0, 1.25, 0.16, "rect", "stone_trim", "glass_pane", accent_mat="shutter_slate", shutters=True)

    # 6. East Courtyard Stone Retaining Parapet Wall (flush with SE pavilion NE corner)
    b.add_box(49.6, 51.4, 42.0, 54.8, -1.5, 3.3, "plinth_stone", 3.6)
    b.add_box(49.4, 51.6, 54.7, 55.1, -1.7, 3.5, "stone_trim", 2.4)
    # Stone courtyard terrace apron beneath college court (grounds all courtyard angles solidly)
    b.add_box(18.0, 44.0, 42.0, 52.8, 2.0, 15.0, "plinth_stone", 4.5)

    return b.finalize()


# ---------------------------------------------------------------------------
# Verification Render Helpers (real DTM ground + daylight Alpine sky)
# ---------------------------------------------------------------------------

def build_dtm_patch(name: str, hm: SionHeightmap, x0: float, x1: float, z0: float, z1: float, res: int = 56):
    bm = bmesh.new()
    xs = np.linspace(x0, x1, res)
    zs = np.linspace(z0, z1, res)
    grid = [[bm.verts.new(g2b((x, hm.sample(x, z), z))) for x in xs] for z in zs]
    for iz in range(res - 1):
        for ix in range(res - 1):
            bm.faces.new([grid[iz][ix], grid[iz][ix + 1], grid[iz + 1][ix + 1], grid[iz + 1][ix]])
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces[:])
    mesh = bpy.data.meshes.new(name)
    bm.to_mesh(mesh)
    bm.free()
    mat = bpy.data.materials.new(f"{name}_mat")
    mat.use_nodes = True
    bsdf = mat.node_tree.nodes["Principled BSDF"]
    bsdf.inputs["Base Color"].default_value = (0.28, 0.27, 0.24, 1.0)
    bsdf.inputs["Roughness"].default_value = 0.92
    mesh.materials.append(mat)
    obj = bpy.data.objects.new(name, mesh)
    bpy.context.collection.objects.link(obj)
    return obj


def setup_scene_lighting_and_cam(scene: bpy.types.Scene):
    scene.render.engine = "CYCLES"
    scene.cycles.device = "CPU"
    scene.cycles.samples = 28
    scene.cycles.use_denoising = True
    scene.render.resolution_x = 1024
    scene.render.resolution_y = 640
    scene.render.resolution_percentage = 100
    scene.view_settings.view_transform = "AgX"
    scene.view_settings.exposure = -2.25

    world = bpy.data.worlds.new("SionDaylight")
    scene.world = world
    world.use_nodes = True
    nt = world.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputWorld")
    bg = nt.nodes.new("ShaderNodeBackground")
    sky = nt.nodes.new("ShaderNodeTexSky")
    sky.sky_type = "MULTIPLE_SCATTERING"
    sky.sun_disc = True
    sky.sun_elevation = math.radians(32.0)
    sky.sun_rotation = math.radians(142.0)  # Crisp SW Alpine afternoon sun lighting west/south facades!
    bg.inputs["Strength"].default_value = 0.70
    nt.links.new(sky.outputs["Color"], bg.inputs["Color"])
    nt.links.new(bg.outputs["Background"], out.inputs["Surface"])

    cam_data = bpy.data.cameras.new("VerifyCam")
    cam_obj = bpy.data.objects.new("VerifyCam", cam_data)
    scene.collection.objects.link(cam_obj)
    scene.camera = cam_obj
    return cam_obj, cam_data


def render_views(render_dir: Path, hm: SionHeightmap, mats_j, mats_t):
    render_dir.mkdir(parents=True, exist_ok=True)

    # Render Jesuites pair (world-space)
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    cam_obj, cam_data = setup_scene_lighting_and_cam(scene)
    mj = build_materials_jesuites()
    build_jesuites_church(mj, world_space=True)
    build_dtm_patch("dtm_jesuites", hm, -115.0, 5.0, -230.0, -105.0, res=60)

    def render_one(filename: str, cam_g, tgt_g, lens: float):
        cam_data.lens = lens
        c, t = g2b(cam_g), g2b(tgt_g)
        cam_obj.location = c
        cam_obj.rotation_euler = (t - c).to_track_quat("-Z", "Y").to_euler()
        out_p = render_dir / filename
        scene.render.filepath = str(out_p)
        bpy.ops.render.render(write_still=True)
        print(f"  [render] {out_p} ({out_p.stat().st_size // 1024} KiB)")

    render_one("jesuites_aerial_34.png", (-132.0, 108.0, -118.0), (-58.0, 62.0, -172.0), 34.0)
    render_one("jesuites_street_closeup.png", (-102.0, 54.0, -126.0), (-60.0, 66.0, -166.0), 26.0)

    # Render Saint-Theodule pair (world-space)
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    cam_obj, cam_data = setup_scene_lighting_and_cam(scene)
    mt = build_materials_theodule()
    build_saint_theodule(mt, world_space=True)
    build_dtm_patch("dtm_theodule", hm, -355.0, -245.0, -235.0, -135.0, res=48)

    render_one("theodule_aerial_34.png", (-254.0, 74.0, -142.0), (-299.0, 45.0, -185.0), 34.0)
    render_one("theodule_street_closeup.png", (-334.0, 41.0, -166.0), (-302.0, 45.0, -182.0), 28.0)


# ---------------------------------------------------------------------------
# Placement Manifest (SionKitTypes.DiscoverReplacedLandmarkBids compatible!)
# ---------------------------------------------------------------------------

def build_placements() -> dict:
    return {
        "landmark": "oldtown_churches",
        "kit": "landmarks/oldtown_churches",
        "coordinate_space": "sion_gltf_yup_meters",
        "replaces_cga_bids": [107, 1135],
        "replaces_notes": (
            "Replaces blank swisstopo CGA monoliths bid=107 (Eglise des Jesuites & Old College "
            "courtyard complex, Rue du Vieux-College) and bid=1135 (Eglise Saint-Theodule, "
            "Flamboyant Gothic 1514-1516, beside Place de la Planta & Cathedrale)."
        ),
        "placements": [
            {
                "kit": "landmarks/oldtown_churches",
                "asset": "oldtown_jesuites_church",
                "glb": "oldtown_jesuites_church.glb",
                "x": -55.4,
                "y": 55.0,
                "z": -168.2,
                "yOffset": 0.0,
                "yaw_deg": 0.0,
                "yawDeg": 0.0,
                "scale": 1.0,
                "alignToSlope": False,
                "cullDistM": 2200.0,
                "shadow": True,
                "note": "Eglise des Jesuites neoclassical nave, Byzantine silvery-domed campanile, wooden gallery & Ancien College courtyard wings (bid=107)",
            },
            {
                "kit": "landmarks/oldtown_churches",
                "asset": "oldtown_saint_theodule",
                "glb": "oldtown_saint_theodule.glb",
                "x": -299.7,
                "y": 35.0,
                "z": -184.8,
                "yOffset": 0.0,
                "yaw_deg": 0.0,
                "yawDeg": 0.0,
                "scale": 1.0,
                "alignToSlope": False,
                "cullDistM": 2200.0,
                "shadow": True,
                "note": "Eglise Saint-Theodule late-Gothic single nave, 5-sided apse, stepped buttresses, lancets, SW stair turret & crossing ridge fleche (bid=1135)",
            },
        ],
    }


def parse_args():
    argv = sys.argv[sys.argv.index("--") + 1 :] if "--" in sys.argv else []
    ap = argparse.ArgumentParser()
    ap.add_argument("--repo-root", default=r"F:\aeth-wt\artist-w2-jesuites-theodule")
    ap.add_argument("--out-dir", default="assets/kits/sion/landmarks/oldtown_churches")
    ap.add_argument("--render-dir", default="")
    ap.add_argument("--skip-export", action="store_true")
    ap.add_argument("--only", default="", help="Optional single asset name to export (e.g. oldtown_jesuites_church)")
    return ap.parse_args(argv)


def main():
    args = parse_args()
    repo_root = Path(args.repo_root)
    out_dir = Path(args.out_dir) if Path(args.out_dir).is_absolute() else repo_root / args.out_dir
    out_dir.mkdir(parents=True, exist_ok=True)
    map_dir = repo_root / "assets" / "maps" / "sion"

    if not args.skip_export:
        total_bytes = 0
        specs = [
            ("oldtown_jesuites_church", build_materials_jesuites, build_jesuites_church),
            ("oldtown_saint_theodule", build_materials_theodule, build_saint_theodule),
        ]
        for name, mat_fn, build_fn in specs:
            glb_path = out_dir / f"{name}.glb"
            if args.only and name != args.only:
                if glb_path.exists():
                    total_bytes += glb_path.stat().st_size
                continue
            bpy.ops.wm.read_factory_settings(use_empty=True)
            mats = mat_fn()
            obj = build_fn(mats, world_space=False)
            bpy.ops.object.select_all(action="DESELECT")
            obj.select_set(True)
            bpy.context.view_layer.objects.active = obj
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
                export_image_quality=78,
            )
            sz = glb_path.stat().st_size
            total_bytes += sz
            print(f"  [export] {glb_path.name:30s}: {sz / 1024:7.1f} KiB ({sz / (1024 * 1024):.2f} MiB)")

        print(f"[churches] TOTAL GLB bundle: {total_bytes / (1024 * 1024):.2f} MiB (limit <= 3.00 MiB)")
        assert total_bytes <= 3.0 * 1024 * 1024, f"Combined GLB bundle exceeded 3.0 MiB ({total_bytes} bytes)"

        pl_path = out_dir / "placements.json"
        pl_path.write_text(json.dumps(build_placements(), indent=2) + "\n", encoding="utf-8")
        print(f"[churches] Wrote {pl_path}")

    if args.render_dir:
        hm = SionHeightmap(map_dir)
        render_views(Path(args.render_dir), hm, None, None)


if __name__ == "__main__":
    main()
