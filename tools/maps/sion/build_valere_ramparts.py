"""Deterministic Blender 5.3.1 hero landmark builder for the Valere & Tourbillon
Hillside Medieval Fortification Curtain Walls, Bastions & Retaining Terraces (Sion, Valais).

Builds 5 modular, watertight (open=0, non_manifold=0, doubleSided=false), PBR-textured
glTF 2.0 (.glb) assets matched directly to swisstopo swissALTI3D 0.5m DTM
(assets/maps/sion/heightmap_05m.u16z) and swissBUILDINGS3D/RCGB v2 footprints:

  - valere_rampart_sw.glb         : Replaces bid=1860 (90m SW medieval curtain wall + SW watch bastion)
  - valere_rampart_ridge_west.glb : Replaces bid=1408, 1066, 1297, 1360, 1713 (Tour des Sorciers link,
                                    central ridge bastion with corbeled bartizan, north cliff curtain wall)
  - valere_rampart_ridge_east.glb : Replaces bid=733, 642, 88 (148m double-tiered ridge curtain wall
                                    with flanking half-round bastion climbing toward Tourbillon)
  - valere_terrace_north.glb      : Replaces bid=1749 (60m multi-tiered retaining wall with blind
                                    relieving arches, buttresses, stone stairs & historic terrace wings)
  - valere_majorie_south_hall.glb : Replaces bid=1280 (fortified episcopal stone hall & terrace plinth)
  - placements.json               : Exact landmark manifest schema for SionCuratedPropsRenderer

Kept untouched (real Old Town / Rue des Chateaux buildings or separate landmarks):
  - bid=17   (Tour des Sorciers — walls join cleanly against its east/SW flanks)
  - bid=1132 (Chapelle Tous-les-Saints — separate landmark)
  - bid=1267, 1444, 1885, 906 (residential/Rue des Chateaux buildings)

Coordinate convention:
  Authored in Sion world glTF Y-up space (+X East, +Y Up, +Z South / -Z North), shifted by
  each module's anchor (ax, ay, az), converted via g2b(x, y, z) = (x, -z, y) for Blender Z-up,
  and exported with export_yup=True so Godot restores exact world positions at yaw_deg=0, scale=1.

Usage:
  blender.exe --background --factory-startup --python tools/maps/sion/build_valere_ramparts.py -- \\
      --repo-root F:/aeth-wt/artist-w1-valere-fortifications \\
      --out-dir assets/kits/sion/landmarks/valere_ramparts \\
      --render-dir <scratch_dir>
"""
from __future__ import annotations

import argparse
import collections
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
# Module Anchors & Replaced swisstopo CGA BIDs
# ---------------------------------------------------------------------------

ANCHORS: dict[str, tuple[float, float, float]] = {
    "valere_rampart_sw":         (-66.0, 62.0, -330.0),
    "valere_rampart_ridge_west": (-6.0,  86.0, -365.0),
    "valere_rampart_ridge_east": (40.0,  88.0, -374.0),
    "valere_terrace_north":      (55.0,  65.0, -349.0),
    "valere_majorie_south_hall": (56.5,  64.5, -320.5),
}

REPLACES_CGA_BIDS = [88, 642, 733, 1066, 1280, 1297, 1360, 1408, 1713, 1749, 1860]
MAX_TOTAL_BYTES = 4 * 1024 * 1024  # Hard <= 4.0 MiB budget
GROUND_EMBED_M = 6.0               # Deep anchor into rocky cliff notches so nothing ever floats


def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


# ---------------------------------------------------------------------------
# Real swisstopo 0.5m DTM loader (RDHM v2 heightmap_05m.u16z)
# ---------------------------------------------------------------------------

class SionHeightmap:
    def __init__(self, map_dir: Path, x_range=(-140.0, 140.0), z_range=(-430.0, -240.0)):
        meta = json.loads((map_dir / "metadata.json").read_text(encoding="utf-8"))
        self.size_m = float(meta["sizeMeters"])
        self.half = self.size_m * 0.5
        self.gres = int(meta["gridRes"])
        self.step = self.size_m / (self.gres - 1)
        hm_bytes = (map_dir / meta["heightmapFile"]).read_bytes()
        magic, ver, gres, min_y, scale, _ = struct.unpack_from("<4sIIffI", hm_bytes, 0)
        assert magic == b"RDHM" and ver == 2 and gres == self.gres
        raw = np.frombuffer(zlib.decompress(hm_bytes[24:]), dtype="<u2").reshape(gres, gres)
        d = (raw.astype(np.int32) >> 1) ^ -(raw.astype(np.int32) & 1)
        col0 = np.cumsum(d[:, 0], dtype=np.int64) & 0xFFFF
        d_rest = d.astype(np.int64)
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
        return float(
            (self.crop[z0, x0] * (1.0 - tx) + self.crop[z0, x0 + 1] * tx) * (1.0 - tz)
            + (self.crop[z0 + 1, x0] * (1.0 - tx) + self.crop[z0 + 1, x0 + 1] * tx) * tz
        )

    def sample_min_seg(self, a: tuple[float, float], b: tuple[float, float], margin: float = 1.2, n: int = 9) -> float:
        dx, dz = b[0] - a[0], b[1] - a[1]
        ln = max(math.hypot(dx, dz), 1e-4)
        nx, nz = -dz / ln, dx / ln
        lo = 1e9
        for i in range(n):
            t = i / max(1, n - 1)
            px, pz = a[0] + dx * t, a[1] + dz * t
            for off in (-margin, 0.0, margin) if margin > 0 else (0.0,):
                lo = min(lo, self.sample(px + nx * off, pz + nz * off))
        return lo

    def sample_min_box(self, pts: Sequence[tuple[float, float]], margin: float = 0.8) -> float:
        xs = [p[0] for p in pts]
        zs = [p[1] for p in pts]
        lo = 1e9
        for wx in np.linspace(min(xs) - margin, max(xs) + margin, 7):
            for wz in np.linspace(min(zs) - margin, max(zs) + margin, 7):
                lo = min(lo, self.sample(float(wx), float(wz)))
        return lo

    def sample_max_poly(self, pts: Sequence[tuple[float, float]]) -> float:
        hi = -1e9
        for px, pz in pts:
            hi = max(hi, self.sample(px, pz))
        return hi


# ---------------------------------------------------------------------------
# Procedural Seamless Valaisan PBR Texture Synthesis (512x512 crisp tileable)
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
        r0 = grid[i0][:, i0] * (1.0 - s[None, :]) + grid[i0][:, i1] * s[None, :]
        r1 = grid[i1][:, i0] * (1.0 - s[None, :]) + grid[i1][:, i1] * s[None, :]
        acc += (r0 * (1.0 - s[:, None]) + r1 * s[:, None]) * amp
        norm += amp
        amp *= 0.5
    return np.clip(acc / max(norm, 1e-6), 0.0, 1.0)


def _height_to_normal(height: np.ndarray, strength: float = 5.0) -> np.ndarray:
    dx = (np.roll(height, -1, axis=1) - np.roll(height, 1, axis=1)) * 0.5 * strength
    dy = (np.roll(height, -1, axis=0) - np.roll(height, 1, axis=0)) * 0.5 * strength
    nx, ny, nz = -dx, dy, np.ones_like(height)
    inv_len = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
    return np.clip(np.stack([nx * inv_len * 0.5 + 0.5, ny * inv_len * 0.5 + 0.5, nz * inv_len * 0.5 + 0.5], axis=-1), 0.0, 1.0).astype(np.float32)


def _make_rubble_maps(res: int, seed: int, warm_tint: float = 0.0, limewash: float = 0.0) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Photoreal Valaisan metamorphic schist/limestone rubble masonry (weathered irregular
    horizontally-bedded fieldstones with recessed warm-grey lime mortar, alpine grime & lichen)."""
    rng = np.random.default_rng(seed)
    micro_n = _tile_fbm(res, 4, 16, seed + 3)
    fine_n = _tile_fbm(res, 5, 8, seed + 11)
    med_n = _tile_fbm(res, 4, 4, seed + 23)
    macro_n = _tile_fbm(res, 3, 2, seed + 41)
    streak_n = _tile_fbm(res, 3, 4, seed + 77)

    y_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[:, None]
    x_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[None, :]
    # Strong organic edge wobble so stones look hand-split and quarried, NEVER geometric Voronoi cells
    yw = (y_n + (med_n - 0.5) * 0.032 + (fine_n - 0.5) * 0.018 + (micro_n - 0.5) * 0.008) % 1.0
    xw = (x_n + (med_n - 0.5) * 0.024 + (fine_n - 0.5) * 0.016 + (micro_n - 0.5) * 0.008) % 1.0

    # Blend two stone scales: dominant horizontally-bedded schist + filler rubble chinking
    def voronoi_layer(nx_g: int, ny_g: int, ly_seed: int, x_scale: float):
        lr = np.random.default_rng(ly_seed)
        pts_x = (np.arange(nx_g)[None, :] + lr.uniform(0.10, 0.90, (ny_g, nx_g))) / nx_g
        pts_y = (np.arange(ny_g)[:, None] + lr.uniform(0.18, 0.82, (ny_g, nx_g))) / ny_g
        ax_s, ay_s = nx_g * x_scale, float(ny_g)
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
                dist = np.sqrt(((xw - px) * ax_s) ** 2 + ((yw - py) * ay_s) ** 2)
                swap = dist < d1
                d2 = np.where(swap, d1, np.minimum(d2, dist))
                d1 = np.where(swap, dist, d1)
                cid = np.where(swap, gyw * nx_g + gxw, cid)
        return d2 - d1, cid

    edge, cid = voronoi_layer(10, 18, seed + 101, 0.62)
    n_cells = 10 * 18

    # Tighter, organically jagged lime-mortar joints (subtle weathered transition, no bright outline grid!)
    gap = 0.024 + 0.036 * fine_n + 0.016 * micro_n
    stone = np.clip((edge - gap) / 0.14, 0.0, 1.0)
    prof = stone * stone * (3.0 - 2.0 * stone)
    mortar = 1.0 - prof

    # Authentic muted Valaisan schist/limestone tonal palette (weathered grey-brown, slate, warm ochre)
    sv = rng.uniform(-0.085, 0.095, n_cells).astype(np.float32)[cid]
    sw = rng.uniform(-0.045, 0.055, n_cells).astype(np.float32)[cid]
    sh = rng.uniform(0.60, 1.00, n_cells).astype(np.float32)[cid]

    grain = (fine_n - 0.5) * 0.16 + (micro_n - 0.5) * 0.11 + (macro_n - 0.5) * 0.12
    br = 0.28 + warm_tint * 0.09 + sv + sw * 0.85 + grain
    bg = 0.26 + warm_tint * 0.07 + sv + sw * 0.42 + grain * 0.94
    bb = 0.22 + warm_tint * 0.04 + sv - sw * 0.24 + grain * 0.86

    # Weathered recessed mortar slightly darker/warmer than pale stones (never bright white outlines!)
    mr = 0.23 + warm_tint * 0.04 + (fine_n - 0.5) * 0.09 + (macro_n - 0.5) * 0.06
    mg = 0.21 + warm_tint * 0.03 + (fine_n - 0.5) * 0.08 + (macro_n - 0.5) * 0.05
    mb = 0.18 + warm_tint * 0.02 + (fine_n - 0.5) * 0.07 + (macro_n - 0.5) * 0.05

    # Soft mortar-smear over stone lips so masonry feels centuries old and repointed
    smear = np.clip((macro_n - 0.54) * 2.1, 0.0, 1.0) * 0.28
    rgb = np.stack([br * prof + mr * mortar, bg * prof + mg * mortar, bb * prof + mb * mortar], axis=-1)
    smear_col = np.stack([mr + 0.04, mg + 0.03, mb + 0.02], axis=-1)
    rgb = rgb * (1.0 - smear[..., None]) + smear_col * smear[..., None]

    # Aged limewash traces (authentic on Valere/Majorie episcopal halls)
    if limewash > 0.0:
        lw_mask = np.clip((macro_n * 0.72 + fine_n * 0.28 - (0.56 - limewash * 0.32)) * 2.5, 0.0, 1.0) * limewash
        lw_col = np.array([0.48, 0.44, 0.37], dtype=np.float32)
        rgb = rgb * (1.0 - lw_mask[..., None]) + lw_col * lw_mask[..., None]

    # Natural vertical rainwater weathering + subtle joint AO + alpine lichen
    crevice_ao = 1.0 - 0.28 * np.clip(mortar * (0.65 + prof * 1.8), 0.0, 1.0)
    rain_grime = 1.0 - 0.18 * np.clip((streak_n - 0.50) * 2.2, 0.0, 1.0) * (1.0 - y_n * 0.40)
    rgb *= (crevice_ao * rain_grime)[..., None]

    lichen = np.clip((_tile_fbm(res, 4, 3, seed + 55) - 0.58) * 3.0, 0.0, 1.0)
    l_col = np.array([0.21, 0.23, 0.13], dtype=np.float32)
    rgb = rgb * (1.0 - 0.22 * lichen[..., None]) + l_col * (0.22 * lichen[..., None])
    rgb = np.clip(rgb, 0.035, 0.74).astype(np.float32)

    height = prof * sh * 0.54 + fine_n * 0.24 + micro_n * 0.14 + med_n * 0.08
    rough = np.clip(0.78 + 0.18 * mortar + 0.07 * (1.0 - fine_n), 0.62, 0.98).astype(np.float32)
    return rgb, rough, _height_to_normal(height, strength=6.6)


def _make_dressed_stone_maps(res: int, seed: int) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Dressed pale warm Valaisan limestone ashlar for quoins, voussoirs, coping & corbels."""
    rng = np.random.default_rng(seed)
    fine_n = _tile_fbm(res, 5, 8, seed + 5)
    med_n = _tile_fbm(res, 3, 4, seed + 17)
    y_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[:, None]
    x_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[None, :]
    rf = (y_n * 6.0) % 6.0
    ri = np.floor(rf).astype(np.int32)
    rl = rf - np.floor(rf)
    cf = ((x_n + (ri % 2) * 0.25) % 1.0) * 3.0
    ci = np.floor(cf).astype(np.int32)
    cl = cf - np.floor(cf)
    joint = np.clip(1.0 - np.minimum(np.minimum(rl, 1.0 - rl) / 0.036, np.minimum(cl, 1.0 - cl) / 0.025), 0.0, 1.0)
    bv = rng.uniform(-0.045, 0.045, 32).astype(np.float32)[(ri * 5 + ci) % 32]
    rgb = np.stack([
        0.47 + bv + (fine_n - 0.5) * 0.09 + (med_n - 0.5) * 0.05,
        0.44 + bv + (fine_n - 0.5) * 0.08 + (med_n - 0.5) * 0.04,
        0.37 + bv + (fine_n - 0.5) * 0.07 + (med_n - 0.5) * 0.04,
    ], axis=-1)
    rgb *= (1.0 - 0.28 * joint)[..., None]
    rgb = np.clip(rgb, 0.06, 0.78).astype(np.float32)
    height = (1.0 - joint) * 0.62 + fine_n * 0.24 + med_n * 0.14
    rough = np.clip(0.70 + 0.18 * joint + 0.10 * (1.0 - fine_n), 0.55, 0.96).astype(np.float32)
    return rgb, rough, _height_to_normal(height, strength=4.5)


def _make_lauze_roof_maps(res: int, seed: int) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Authentic Valais lauze dark mica-schist overlapping slate roof tiles."""
    rng = np.random.default_rng(seed)
    n_rows, n_cols = 16, 10
    fine_n = _tile_fbm(res, 5, 10, seed + 3)
    med_n = _tile_fbm(res, 4, 4, seed + 19)
    y_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[:, None]
    x_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[None, :]
    rf = (y_n * n_rows + (fine_n - 0.5) * 0.06) % n_rows
    ri = np.floor(rf).astype(np.int32)
    rl = rf - np.floor(rf)
    col_shift = np.take(rng.random(n_rows, dtype=np.float32), ri)
    cf = ((x_n + col_shift + (fine_n - 0.5) * 0.01) % 1.0) * n_cols
    ci = np.floor(cf).astype(np.int32)
    cl = cf - np.floor(cf)

    lip_shadow = np.clip((0.17 - rl) / 0.17, 0.0, 1.0)
    side_gap = np.clip((0.06 - np.minimum(cl, 1.0 - cl)) / 0.06, 0.0, 1.0)
    tid = (ri * 29 + ci * 17) % 256
    tv = rng.uniform(-0.07, 0.08, 256).astype(np.float32)[tid]
    tb = rng.uniform(-0.02, 0.03, 256).astype(np.float32)[tid]

    moss = np.clip((med_n - 0.63) * 2.7, 0.0, 1.0) * (0.3 + 0.7 * lip_shadow)
    rgb = np.stack([
        0.125 + tv * 0.65 + (fine_n - 0.5) * 0.05,
        0.130 + tv * 0.65 + (fine_n - 0.5) * 0.05,
        0.145 + tv * 0.65 + tb + (fine_n - 0.5) * 0.05,
    ], axis=-1)
    rgb *= (1.0 - 0.56 * lip_shadow - 0.34 * side_gap)[..., None]
    m_col = np.array([0.20, 0.22, 0.12], dtype=np.float32)
    rgb = rgb * (1.0 - 0.24 * moss[..., None]) + m_col * (0.24 * moss[..., None])
    rgb = np.clip(rgb, 0.02, 0.48).astype(np.float32)
    height = rl * 0.68 + (1.0 - side_gap) * 0.20 + fine_n * 0.12
    rough = np.clip(0.50 + 0.28 * lip_shadow + 0.14 * (1.0 - fine_n) + 0.12 * moss, 0.38, 0.92).astype(np.float32)
    return rgb, rough, _height_to_normal(height, strength=8.4)


def _make_timber_maps(res: int, seed: int) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Aged alpine oak/larch plank timber for gates, shutters, and hoarding brackets."""
    fine_n = _tile_fbm(res, 4, 8, seed + 2)
    streak_n = _tile_fbm(res, 4, 4, seed + 9)
    x_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[None, :]
    grain = np.sin((x_n * 48.0 + streak_n * 3.0) * math.pi * 2.0) * 0.5 + 0.5
    planks = 8
    pf = x_n * planks
    pi = np.floor(pf).astype(np.int32)
    pl = pf - np.floor(pf)
    seam = np.clip((0.048 - np.minimum(pl, 1.0 - pl)) / 0.048, 0.0, 1.0)
    pv = np.random.default_rng(seed).uniform(-0.045, 0.045, planks).astype(np.float32)[pi]
    rgb = np.stack([
        0.24 + pv + (grain - 0.5) * 0.06 + (fine_n - 0.5) * 0.05,
        0.15 + pv * 0.7 + (grain - 0.5) * 0.04 + (fine_n - 0.5) * 0.04,
        0.09 + pv * 0.4 + (grain - 0.5) * 0.03 + (fine_n - 0.5) * 0.03,
    ], axis=-1) * (1.0 - 0.54 * seam)[..., None]
    rgb = np.clip(rgb, 0.03, 0.72).astype(np.float32)
    height = (1.0 - seam) * 0.6 + grain * 0.22 + fine_n * 0.18
    rough = np.clip(0.68 + 0.16 * seam + 0.14 * (1.0 - grain), 0.50, 0.94).astype(np.float32)
    return rgb, rough, _height_to_normal(height, strength=4.6)


def _make_cobble_maps(res: int, seed: int) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Rounded river-stone cobblestones with mossy dark earth joints."""
    rng = np.random.default_rng(seed)
    n = 10
    fine_n = _tile_fbm(res, 4, 8, seed + 13)
    y_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[:, None]
    x_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[None, :]
    pts_x = (np.arange(n)[None, :] + rng.uniform(0.18, 0.82, (n, n))) / n
    pts_y = (np.arange(n)[:, None] + rng.uniform(0.18, 0.82, (n, n))) / n
    d1 = np.full((res, res), 1e9, dtype=np.float32)
    d2 = np.full((res, res), 1e9, dtype=np.float32)
    cid = np.zeros((res, res), dtype=np.int32)
    for oy in range(-1, 2):
        for ox in range(-1, 2):
            gx = np.floor(x_n * n).astype(np.int32) + ox
            gy = np.floor(y_n * n).astype(np.int32) + oy
            gxw, gyw = gx % n, gy % n
            px = pts_x[gyw, gxw] + (gx - gxw) / n
            py = pts_y[gyw, gxw] + (gy - gyw) / n
            dist = np.sqrt((x_n - px) ** 2 + (y_n - py) ** 2) * n
            swap = dist < d1
            d2 = np.where(swap, d1, np.minimum(d2, dist))
            d1 = np.where(swap, dist, d1)
            cid = np.where(swap, gyw * n + gxw, cid)
    edge = d2 - d1
    stone = np.clip((edge - 0.08) / 0.14, 0.0, 1.0)
    dome = stone * stone * (3.0 - 2.0 * stone) * np.clip(1.0 - d1 * 0.55, 0.25, 1.0)
    cv = rng.uniform(-0.10, 0.10, n * n).astype(np.float32)[cid]
    cw = rng.uniform(-0.04, 0.06, n * n).astype(np.float32)[cid]
    sr = 0.39 + cv + cw + (fine_n - 0.5) * 0.08
    sg = 0.37 + cv + cw * 0.5 + (fine_n - 0.5) * 0.08
    sb = 0.33 + cv - cw * 0.4 + (fine_n - 0.5) * 0.07
    jr, jg, jb = 0.19 + fine_n * 0.06, 0.21 + fine_n * 0.08, 0.14 + fine_n * 0.05
    rgb = np.stack([sr * stone + jr * (1.0 - stone), sg * stone + jg * (1.0 - stone), sb * stone + jb * (1.0 - stone)], axis=-1)
    rgb = np.clip(rgb, 0.04, 0.85).astype(np.float32)
    rough = np.clip(0.58 + 0.34 * (1.0 - stone) + 0.10 * fine_n, 0.45, 0.96).astype(np.float32)
    return rgb, rough, _height_to_normal(dome * 0.8 + fine_n * 0.2, strength=6.6)


def _make_cliff_rock_maps(res: int, seed: int) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Valaisan fractured schist crag with dry olive grass (used for render showcase only)."""
    n1 = _tile_fbm(res, 5, 4, seed + 1)
    n2 = _tile_fbm(res, 5, 8, seed + 17)
    n3 = _tile_fbm(res, 3, 2, seed + 31)
    strata = np.sin((np.linspace(0, 1, res, endpoint=False)[:, None] * 14.0 + n1 * 4.5) * math.pi) * 0.5 + 0.5
    moss = np.clip((n3 - 0.50) * 2.8, 0.0, 1.0)
    rgb = np.stack([0.24 + (n2 - 0.5) * 0.12 + strata * 0.07, 0.23 + (n2 - 0.5) * 0.11 + strata * 0.06, 0.19 + (n2 - 0.5) * 0.09 + strata * 0.05], axis=-1)
    gcol = np.array([0.25, 0.29, 0.14], dtype=np.float32)
    rgb = rgb * (1.0 - 0.55 * moss[..., None]) + gcol * (0.55 * moss[..., None])
    rgb = np.clip(rgb, 0.04, 0.78).astype(np.float32)
    rough = np.clip(0.82 + 0.14 * moss, 0.65, 0.98).astype(np.float32)
    return rgb, rough, _height_to_normal(n1 * 0.5 + strata * 0.25 + n2 * 0.25, strength=6.8)


def _make_blender_image(name: str, arr: np.ndarray, colorspace: str) -> bpy.types.Image:
    h, w = arr.shape[:2]
    old = bpy.data.images.get(name)
    if old is not None:
        bpy.data.images.remove(old)
    img = bpy.data.images.new(name=name, width=w, height=h, alpha=False, float_buffer=False)
    img.colorspace_settings.name = colorspace
    rgba = np.ones((h, w, 4), dtype=np.float32)
    if arr.ndim == 2:
        rgba[..., 0] = arr
        rgba[..., 1] = arr
        rgba[..., 2] = arr
    else:
        rgba[..., :3] = arr
    img.pixels.foreach_set(rgba.ravel())
    img.pack()
    return img


def _make_pbr_mat(name: str, rgb: np.ndarray, rough: np.ndarray, normal: np.ndarray, metallic: float = 0.0, normal_strength: float = 1.0) -> bpy.types.Material:
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    mat.use_backface_culling = True
    nt = mat.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    bsdf.inputs["Metallic"].default_value = metallic
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])

    # Base color (sRGB)
    bc_tex = nt.nodes.new("ShaderNodeTexImage")
    bc_tex.image = _make_blender_image(f"{name}_bc", rgb, "sRGB")
    nt.links.new(bc_tex.outputs["Color"], bsdf.inputs["Base Color"])

    # Roughness (Non-Color)
    rg_tex = nt.nodes.new("ShaderNodeTexImage")
    rg_tex.image = _make_blender_image(f"{name}_rg", rough, "Non-Color")
    nt.links.new(rg_tex.outputs["Color"], bsdf.inputs["Roughness"])

    # Tangent-space Normal (Non-Color)
    nm_tex = nt.nodes.new("ShaderNodeTexImage")
    nm_tex.image = _make_blender_image(f"{name}_nm", normal, "Non-Color")
    nmap = nt.nodes.new("ShaderNodeNormalMap")
    nmap.inputs["Strength"].default_value = normal_strength
    nt.links.new(nm_tex.outputs["Color"], nmap.inputs["Color"])
    nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])
    return mat


def _make_solid_mat(name: str, color: tuple[float, float, float], rough: float, metallic: float = 0.0) -> bpy.types.Material:
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    mat.use_backface_culling = True
    bsdf = mat.node_tree.nodes.get("Principled BSDF")
    bsdf.inputs["Base Color"].default_value = (*color, 1.0)
    bsdf.inputs["Roughness"].default_value = rough
    bsdf.inputs["Metallic"].default_value = metallic
    return mat


def build_materials() -> dict[str, bpy.types.Material]:
    # 512x512 crisp tileable maps keep total 5-GLB bundle comfortably <= 3.6 MiB!
    R = 512
    mats: dict[str, bpy.types.Material] = {}
    mats["schist_rubble"] = _make_pbr_mat("schist_rubble", *_make_rubble_maps(R, 101, warm_tint=0.05, limewash=0.0), normal_strength=1.15)
    mats["schist_warm"]   = _make_pbr_mat("schist_warm",   *_make_rubble_maps(R, 211, warm_tint=0.35, limewash=0.32), normal_strength=1.05)
    mats["dressed_stone"] = _make_pbr_mat("dressed_stone", *_make_dressed_stone_maps(R, 307), normal_strength=1.0)
    mats["lauze_slate"]   = _make_pbr_mat("lauze_slate",   *_make_lauze_roof_maps(R, 409), normal_strength=1.15)
    mats["weathered_oak"] = _make_pbr_mat("weathered_oak", *_make_timber_maps(256, 503), normal_strength=0.9)
    mats["cobble_path"]   = _make_pbr_mat("cobble_path",   *_make_cobble_maps(256, 607), normal_strength=1.0)
    mats["wrought_iron"]  = _make_solid_mat("wrought_iron", (0.06, 0.06, 0.065), rough=0.45, metallic=0.88)
    mats["window_dark"]   = _make_solid_mat("window_dark", (0.045, 0.06, 0.085), rough=0.22, metallic=0.10)
    mats["cliff_rock"]    = _make_pbr_mat("cliff_rock",    *_make_cliff_rock_maps(512, 811), normal_strength=1.0)
    return mats


# ---------------------------------------------------------------------------
# Watertight Architectural Mesh Builder (world glTF Y-up coords -> local anchor)
# ---------------------------------------------------------------------------

class RampartBuilder:
    def __init__(self, name: str, anchor: tuple[float, float, float], mats: dict[str, bpy.types.Material]):
        self.name = name
        self.anchor = anchor
        self.mats = mats
        self.bm = bmesh.new()
        self.uv = self.bm.loops.layers.uv.new("UVMap")
        self.mat_list: list[str] = []
        self.mat_idx: dict[str, int] = {}

    def _mi(self, mat_name: str) -> int:
        idx = self.mat_idx.get(mat_name)
        if idx is None:
            idx = len(self.mat_list)
            self.mat_list.append(mat_name)
            self.mat_idx[mat_name] = idx
        return idx

    def _loc(self, wp: tuple[float, float, float]) -> Vector:
        ax, ay, az = self.anchor
        return g2b((wp[0] - ax, wp[1] - ay, wp[2] - az))

    def _assign_box_uv(self, faces: list[bmesh.types.BMFace], scale_m: float):
        inv = 1.0 / max(scale_m, 0.25)
        for f in faces:
            n = f.normal
            ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
            for l in f.loops:
                co = l.vert.co
                if az >= ax and az >= ay:
                    l[self.uv].uv = (co.x * inv, co.y * inv)
                elif ax >= ay:
                    l[self.uv].uv = (co.y * inv, co.z * inv)
                else:
                    l[self.uv].uv = (co.x * inv, co.z * inv)

    def add_prism(self, bot_xz: Sequence[tuple[float, float]], top_xz: Sequence[tuple[float, float]], y_bot: float, y_top: float, mat: str, uv_m: float = 4.2):
        """Closed watertight prism from arbitrary CCW/CW horizontal rings bot_xz -> top_xz."""
        assert len(bot_xz) == len(top_xz) and len(bot_xz) >= 3
        n = len(bot_xz)
        # Ensure CCW winding in (x, -z) == Blender XY so outward normals point cleanly
        signed_area = 0.0
        for i in range(n):
            x0, y0 = bot_xz[i][0], -bot_xz[i][1]
            x1, y1 = bot_xz[(i + 1) % n][0], -bot_xz[(i + 1) % n][1]
            signed_area += x0 * y1 - x1 * y0
        if signed_area < 0:
            bot_xz = list(reversed(bot_xz))
            top_xz = list(reversed(top_xz))

        vb = [self.bm.verts.new(self._loc((x, y_bot, z))) for (x, z) in bot_xz]
        vt = [self.bm.verts.new(self._loc((x, y_top, z))) for (x, z) in top_xz]
        mi = self._mi(mat)
        faces = []
        for i in range(n):
            j = (i + 1) % n
            f = self.bm.faces.new([vb[i], vb[j], vt[j], vt[i]])
            f.material_index = mi
            faces.append(f)
        fb = self.bm.faces.new(list(reversed(vb)))
        fb.material_index = mi
        ft = self.bm.faces.new(vt)
        ft.material_index = mi
        faces.extend([fb, ft])
        self.bm.normal_update()
        self._assign_box_uv(faces, uv_m)

    def add_box_oriented(self, cx: float, cz: float, ux: float, uz: float, length: float, width: float, y0: float, y1: float, mat: str, uv_m: float = 4.0, batter: float = 0.0):
        """Watertight oriented box centered at (cx, cz), length along (ux, uz), width perpendicular."""
        nx, nz = -uz, ux
        hl, hw = length * 0.5, width * 0.5
        hwb, hlb = hw + batter, hl + batter * 0.5
        def ring(l_, w_):
            return [
                (cx - ux * l_ - nx * w_, cz - uz * l_ - nz * w_),
                (cx + ux * l_ - nx * w_, cz + uz * l_ - nz * w_),
                (cx + ux * l_ + nx * w_, cz + uz * l_ + nz * w_),
                (cx - ux * l_ + nx * w_, cz - uz * l_ + nz * w_),
            ]
        self.add_prism(ring(hlb, hwb), ring(hl, hw), y0, y1, mat, uv_m)

    def add_box_aa(self, x0: float, x1: float, y0: float, y1: float, z0: float, z1: float, mat: str, uv_m: float = 4.0):
        self.add_prism([(x0, z0), (x1, z0), (x1, z1), (x0, z1)], [(x0, z0), (x1, z0), (x1, z1), (x0, z1)], y0, y1, mat, uv_m)

    def add_trapezoid_wall(self, a: tuple[float, float], b: tuple[float, float], ya_bot: float, ya_top: float, yb_bot: float, yb_top: float, thick: float, batter_a: float, batter_b: float, mat: str, uv_m: float = 4.4):
        """Sloped watertight curtain wall segment matching arbitrary hillside grade cleanly."""
        dx, dz = b[0] - a[0], b[1] - a[1]
        ln = max(math.hypot(dx, dz), 1e-4)
        ux, uz = dx / ln, dz / ln
        nx, nz = -uz, ux
        ht = thick * 0.5
        # Slight overlap (0.28m) along segment axis so adjacent segments fuse seamlessly at bends
        ov = 0.28
        ax, az = a[0] - ux * ov, a[1] - uz * ov
        bx, bz = b[0] + ux * ov, b[1] + uz * ov

        bot_l_a = (ax + nx * (ht + batter_a), az + nz * (ht + batter_a))
        bot_r_a = (ax - nx * (ht + batter_b), az - nz * (ht + batter_b))
        bot_l_b = (bx + nx * (ht + batter_a), bz + nz * (ht + batter_a))
        bot_r_b = (bx - nx * (ht + batter_b), bz - nz * (ht + batter_b))

        top_l_a = (ax + nx * ht, az + nz * ht)
        top_r_a = (ax - nx * ht, az - nz * ht)
        top_l_b = (bx + nx * ht, bz + nz * ht)
        top_r_b = (bx - nx * ht, bz - nz * ht)

        v = [self.bm.verts.new(self._loc(p)) for p in (
            (bot_r_a[0], ya_bot, bot_r_a[1]),
            (bot_r_b[0], yb_bot, bot_r_b[1]),
            (bot_l_b[0], yb_bot, bot_l_b[1]),
            (bot_l_a[0], ya_bot, bot_l_a[1]),
            (top_r_a[0], ya_top, top_r_a[1]),
            (top_r_b[0], yb_top, top_r_b[1]),
            (top_l_b[0], yb_top, top_l_b[1]),
            (top_l_a[0], ya_top, top_l_a[1]),
        )]
        mi = self._mi(mat)
        # Check winding in Blender space so normals point strictly outward
        quads = [
            [v[0], v[1], v[5], v[4]],  # -n side
            [v[2], v[3], v[7], v[6]],  # +n side
            [v[3], v[0], v[4], v[7]],  # a end
            [v[1], v[2], v[6], v[5]],  # b end
            [v[4], v[5], v[6], v[7]],  # top
            [v[3], v[2], v[1], v[0]],  # bottom
        ]
        faces = []
        for q in quads:
            f = self.bm.faces.new(q)
            f.material_index = mi
            faces.append(f)
        self.bm.normal_update()
        # Ensure UVs use metric scale oriented cleanly along wall axis
        inv = 1.0 / max(uv_m, 0.25)
        for f in faces:
            for l in f.loops:
                # Project world-ish local coordinates along (ux, -uz) for wall faces
                p = l.vert.co
                u_val = (p.x * ux - p.y * uz) * inv
                if abs(f.normal.z) > 0.65:
                    l[self.uv].uv = (u_val, (p.x * nx - p.y * nz) * inv)
                else:
                    l[self.uv].uv = (u_val, p.z * inv)

    def add_cylinder(self, cx: float, y0: float, y1: float, cz: float, r_bot: float, r_top: float, segs: int, mat: str, uv_m: float = 3.2):
        vb, vt = [], []
        for i in range(segs):
            ang = 2.0 * math.pi * i / segs
            ca, sa = math.cos(ang), math.sin(ang)
            vb.append(self.bm.verts.new(self._loc((cx + ca * r_bot, y0, cz + sa * r_bot))))
            vt.append(self.bm.verts.new(self._loc((cx + ca * r_top, y1, cz + sa * r_top))))
        mi = self._mi(mat)
        faces = []
        for i in range(segs):
            j = (i + 1) % segs
            f = self.bm.faces.new([vb[i], vb[j], vt[j], vt[i]])
            f.material_index = mi
            faces.append(f)
        if r_bot > 1e-4:
            fb = self.bm.faces.new(list(reversed(vb)))
            fb.material_index = mi
            faces.append(fb)
        if r_top > 1e-4:
            ft = self.bm.faces.new(vt)
            ft.material_index = mi
            faces.append(ft)
        self.bm.normal_update()
        self._assign_box_uv(faces, uv_m)

    def add_cone(self, cx: float, y0: float, y1: float, cz: float, r_bot: float, segs: int, mat: str, uv_m: float = 2.5):
        vb = [self.bm.verts.new(self._loc((cx + math.cos(2 * math.pi * i / segs) * r_bot, y0, cz + math.sin(2 * math.pi * i / segs) * r_bot))) for i in range(segs)]
        apex = self.bm.verts.new(self._loc((cx, y1, cz)))
        mi = self._mi(mat)
        faces = []
        for i in range(segs):
            j = (i + 1) % segs
            f = self.bm.faces.new([vb[i], vb[j], apex])
            f.material_index = mi
            faces.append(f)
        fb = self.bm.faces.new(list(reversed(vb)))
        fb.material_index = mi
        faces.append(fb)
        self.bm.normal_update()
        self._assign_box_uv(faces, uv_m)

    def add_hipped_roof(self, cx: float, cz: float, ux: float, uz: float, length: float, width: float, y_eave: float, y_ridge: float, ridge_frac: float = 0.52, mat: str = "lauze_slate", uv_m: float = 2.8):
        """Watertight hipped Valaisan lauze roof with overhanging eaves."""
        nx, nz = -uz, ux
        hl, hw = length * 0.5, width * 0.5
        rl = hl * max(0.05, min(0.98, ridge_frac))
        e_pts = [
            (cx - ux * hl - nx * hw, y_eave, cz - uz * hl - nz * hw),
            (cx + ux * hl - nx * hw, y_eave, cz + uz * hl - nz * hw),
            (cx + ux * hl + nx * hw, y_eave, cz + uz * hl + nz * hw),
            (cx - ux * hl + nx * hw, y_eave, cz - uz * hl + nz * hw),
        ]
        r0 = (cx - ux * rl, y_ridge, cz - uz * rl)
        r1 = (cx + ux * rl, y_ridge, cz + uz * rl)
        # Ensure CCW in Blender XY
        if (e_pts[1][0] - e_pts[0][0]) * (-e_pts[3][2] + e_pts[0][2]) - (-e_pts[1][2] + e_pts[0][2]) * (e_pts[3][0] - e_pts[0][0]) < 0:
            e_pts = [e_pts[3], e_pts[2], e_pts[1], e_pts[0]]
        ve = [self.bm.verts.new(self._loc(p)) for p in e_pts]
        vr0 = self.bm.verts.new(self._loc(r0))
        vr1 = self.bm.verts.new(self._loc(r1))
        mi = self._mi(mat)
        faces = [
            self.bm.faces.new([ve[0], ve[1], vr1, vr0]),
            self.bm.faces.new([ve[1], ve[2], vr1]),
            self.bm.faces.new([ve[2], ve[3], vr0, vr1]),
            self.bm.faces.new([ve[3], ve[0], vr0]),
            self.bm.faces.new([ve[3], ve[2], ve[1], ve[0]]),
        ]
        for f in faces:
            f.material_index = mi
        self.bm.normal_update()
        self._assign_box_uv(faces, uv_m)
        # Dressed stone/slate ridge crest cap & subtle timber eaves fascia
        ridge_len = max(0.3, math.hypot(r1[0] - r0[0], r1[2] - r0[2]))
        self.add_box_oriented(cx, cz, ux, uz, ridge_len + 0.28, 0.34, y_ridge - 0.08, y_ridge + 0.16, "dressed_stone", 2.4)
        self.add_box_oriented(cx, cz, ux, uz, length - 0.18, width - 0.18, y_eave - 0.16, y_eave + 0.02, "weathered_oak", 2.4)

    def _add_voussoir_arch(self, cx: float, cz: float, ux: float, uz: float, out_nx: float, out_nz: float, y_spring: float, r_in: float, r_out: float, depth: float, n_v: int = 9, mat: str = "dressed_stone", uv_m: float = 2.6, arch_squash: float = 0.72):
        """True curved radial stone voussoir arch (zero stair-stepping!) in arbitrary vertical wall plane."""
        mi = self._mi(mat)
        faces = []
        for k in range(n_v):
            a0 = math.pi * k / n_v
            a1 = math.pi * (k + 1) / n_v
            # Slight mortar groove gap between adjacent stone blocks (0.015 rad)
            a0 += 0.012
            a1 -= 0.012
            pts_f = [
                (cx + ux * math.cos(a0) * r_in + out_nx * depth, y_spring + math.sin(a0) * r_in * arch_squash, cz + uz * math.cos(a0) * r_in + out_nz * depth),
                (cx + ux * math.cos(a0) * r_out + out_nx * depth, y_spring + math.sin(a0) * r_out * arch_squash, cz + uz * math.cos(a0) * r_out + out_nz * depth),
                (cx + ux * math.cos(a1) * r_out + out_nx * depth, y_spring + math.sin(a1) * r_out * arch_squash, cz + uz * math.cos(a1) * r_out + out_nz * depth),
                (cx + ux * math.cos(a1) * r_in + out_nx * depth, y_spring + math.sin(a1) * r_in * arch_squash, cz + uz * math.cos(a1) * r_in + out_nz * depth),
            ]
            pts_b = [(p[0] - out_nx * (depth + 0.14), p[1], p[2] - out_nz * (depth + 0.14)) for p in pts_f]
            vf = [self.bm.verts.new(self._loc(p)) for p in pts_f]
            vb = [self.bm.verts.new(self._loc(p)) for p in pts_b]
            for q in (
                [vf[0], vf[1], vf[2], vf[3]],
                [vb[3], vb[2], vb[1], vb[0]],
                [vb[0], vb[1], vf[1], vf[0]],
                [vb[1], vb[2], vf[2], vf[1]],
                [vb[2], vb[3], vf[3], vf[2]],
                [vb[3], vb[0], vf[0], vf[3]],
            ):
                f = self.bm.faces.new(q)
                f.material_index = mi
                faces.append(f)
        self.bm.normal_update()
        self._assign_box_uv(faces, uv_m)

    def add_blind_arch(self, cx: float, cz: float, ux: float, uz: float, out_nx: float, out_nz: float, y_spring: float, span: float = 3.2):
        """Shallow projecting Valaisan blind relieving arch built from curved radial limestone voussoirs."""
        r = span * 0.5
        self._add_voussoir_arch(cx, cz, ux, uz, out_nx, out_nz, y_spring, r - 0.34, r + 0.18, depth=0.22, n_v=9, arch_squash=0.68)

    # ------------------------------------------------------------------
    # Architectural Assemblies (reused across all 5 modules)
    # ------------------------------------------------------------------

    def add_curtain_span(
        self,
        a: tuple[float, float],
        b: tuple[float, float],
        hm: SionHeightmap,
        h_above_a: float,
        h_above_b: float,
        thick: float = 1.65,
        out_side: float = 1.0,
        buttress_step: float = 9.0,
        merlon_step: float = 2.9,
        crenelated: bool = True,
        slits: bool = True,
        mat_wall: str = "schist_rubble",
    ):
        """Full medieval Valaisan curtain wall: battered talus base, core wall, buttresses,
        coped wall-walk parapet, merlons, limestone caps & recessed arrow-slits."""
        dx, dz = b[0] - a[0], b[1] - a[1]
        ln = math.hypot(dx, dz)
        if ln < 0.8:
            return
        ux, uz = dx / ln, dz / ln
        nx, nz = -uz * out_side, ux * out_side

        ha = hm.sample(a[0], a[1])
        hb = hm.sample(b[0], b[1])
        min_a = min(ha, hm.sample(a[0] + nx * 1.4, a[1] + nz * 1.4), hm.sample(a[0] - nx * 1.4, a[1] - nz * 1.4))
        min_b = min(hb, hm.sample(b[0] + nx * 1.4, b[1] + nz * 1.4), hm.sample(b[0] - nx * 1.4, b[1] - nz * 1.4))

        ya_bot = min_a - GROUND_EMBED_M
        yb_bot = min_b - GROUND_EMBED_M
        ya_walk = ha + h_above_a
        yb_walk = hb + h_above_b

        # Lower battered talus plinth rising to ~38% of visible wall height
        ya_tal = min(ya_walk - 1.2, max(ha + 1.2, ya_walk - 3.6))
        yb_tal = min(yb_walk - 1.2, max(hb + 1.2, yb_walk - 3.6))
        bat_out = 0.72
        self.add_trapezoid_wall(a, b, ya_bot, ya_tal, yb_bot, yb_tal, thick + 0.12, bat_out if out_side > 0 else 0.25, 0.25 if out_side > 0 else bat_out, mat_wall, 4.4)
        # Main vertical rubble curtain wall body
        self.add_trapezoid_wall(a, b, ya_tal - 0.15, ya_walk, yb_tal - 0.15, yb_walk, thick, 0.08, 0.08, mat_wall, 4.4)
        # Cobble wall-walk deck (chemin de ronde) flush atop main wall
        self.add_trapezoid_wall(a, b, ya_walk - 0.12, ya_walk + 0.12, yb_walk - 0.12, yb_walk + 0.12, thick + 0.08, 0.0, 0.0, "cobble_path", 2.8)
        # Slight projecting dressed-stone string course below parapet
        self.add_trapezoid_wall(a, b, ya_walk - 0.28, ya_walk - 0.02, yb_walk - 0.28, yb_walk - 0.02, thick + 0.30, 0.04, 0.04, "dressed_stone", 3.6)

        # Outer parapet breastwork + alternating merlons with pitched limestone coping
        p_thick = 0.56
        p_off = (thick * 0.5 - p_thick * 0.5)
        pa = (a[0] + nx * p_off, a[1] + nz * p_off)
        pb = (b[0] + nx * p_off, b[1] + nz * p_off)
        if crenelated:
            self.add_trapezoid_wall(pa, pb, ya_walk, ya_walk + 0.95, yb_walk, yb_walk + 0.95, p_thick, 0.0, 0.0, mat_wall, 3.8)
            self.add_trapezoid_wall(pa, pb, ya_walk + 0.92, ya_walk + 1.08, yb_walk + 0.92, yb_walk + 1.08, p_thick + 0.14, 0.0, 0.0, "dressed_stone", 3.2)
            # Merlons stepped along wall gradient
            n_mer = max(1, int(ln / merlon_step))
            m_len = min(1.85, (ln / n_mer) * 0.64)
            for i in range(n_mer):
                t = (i + 0.5) / n_mer
                mx = pa[0] + (pb[0] - pa[0]) * t
                mz = pa[1] + (pb[1] - pa[1]) * t
                my = ya_walk + (yb_walk - ya_walk) * t
                self.add_box_oriented(mx, mz, ux, uz, m_len, p_thick + 0.02, my + 0.95, my + 1.92, mat_wall, 3.5)
                self.add_box_oriented(mx, mz, ux, uz, m_len + 0.14, p_thick + 0.18, my + 1.90, my + 2.10, "dressed_stone", 2.8)
        else:
            self.add_trapezoid_wall(pa, pb, ya_walk, ya_walk + 1.35, yb_walk, yb_walk + 1.35, p_thick, 0.0, 0.0, mat_wall, 3.8)
            self.add_trapezoid_wall(pa, pb, ya_walk + 1.32, ya_walk + 1.54, yb_walk + 1.32, yb_walk + 1.54, p_thick + 0.18, 0.0, 0.0, "dressed_stone", 3.2)

        # Low inner safety parapet along rear edge of wall-walk
        ra = (a[0] - nx * p_off, a[1] - nz * p_off)
        rb = (b[0] - nx * p_off, b[1] - nz * p_off)
        self.add_trapezoid_wall(ra, rb, ya_walk, ya_walk + 0.72, yb_walk, yb_walk + 0.72, 0.36, 0.0, 0.0, mat_wall, 3.6)

        # Projecting tapered stone buttresses along the outer cliff face
        if buttress_step > 0 and ln >= 6.5:
            n_but = max(1, int(ln / buttress_step))
            for i in range(n_but):
                t = (i + 0.5) / n_but
                bx = a[0] + dx * t + nx * (thick * 0.5 + 0.52)
                bz = a[1] + dz * t + nz * (thick * 0.5 + 0.52)
                bh_ground = hm.sample(bx, bz)
                y_base = bh_ground - GROUND_EMBED_M
                y_top = (ya_walk + (yb_walk - ya_walk) * t) - 1.15
                if y_top > bh_ground + 1.8:
                    self.add_box_oriented(bx, bz, ux, uz, 1.35, 1.15, y_base, y_top, mat_wall, 3.8, batter=0.22)
                    # Dressed limestone weathering drip cap on buttress
                    self.add_box_oriented(bx, bz, ux, uz, 1.50, 1.30, y_top - 0.05, y_top + 0.28, "dressed_stone", 2.8)

        # Recessed vertical arrow-loop slits on outer curtain face
        if slits and ln >= 8.0:
            n_sl = max(1, int(ln / 7.2))
            for i in range(n_sl):
                t = (i + 0.32) / n_sl
                if 0.08 < t < 0.92:
                    sx = a[0] + dx * t + nx * (thick * 0.5 + 0.04)
                    sz = a[1] + dz * t + nz * (thick * 0.5 + 0.04)
                    sy = (ya_walk + (yb_walk - ya_walk) * t) - 2.35
                    self.add_box_oriented(sx, sz, ux, uz, 0.58, 0.14, sy - 0.85, sy + 0.85, "dressed_stone", 2.4)
                    self.add_box_oriented(sx + nx * 0.04, sz + nz * 0.04, ux, uz, 0.16, 0.12, sy - 0.65, sy + 0.65, "wrought_iron", 1.0)

    def add_arched_portal(self, cx: float, cz: float, ux: float, uz: float, out_nx: float, out_nz: float, y_sill: float, w_open: float = 2.4, h_open: float = 3.2):
        """Arched Valaisan stone sally-port / vault doorway with voussoirs & oak double door."""
        # Stone jamb pilasters
        for side in (-1.0, 1.0):
            jx = cx + ux * side * (w_open * 0.5 + 0.24) + out_nx * 0.10
            jz = cz + uz * side * (w_open * 0.5 + 0.24) + out_nz * 0.10
            self.add_box_oriented(jx, jz, ux, uz, 0.48, 0.36, y_sill - 0.4, y_sill + h_open * 0.68, "dressed_stone", 2.8)
        # True curved radial voussoir arch ring (9 wedge stones)
        arch_cy = y_sill + h_open * 0.66
        r_in = w_open * 0.5
        self._add_voussoir_arch(cx, cz, ux, uz, out_nx, out_nz, arch_cy, r_in, r_in + 0.48, depth=0.28, n_v=9, arch_squash=0.72)
        # Recessed aged oak door leaf + dark wrought-iron hinge straps
        dx = cx - out_nx * 0.08
        dz = cz - out_nz * 0.08
        self.add_box_oriented(dx, dz, ux, uz, w_open + 0.08, 0.24, y_sill - 0.1, y_sill + h_open * 0.90, "weathered_oak", 2.2)
        for hy in (y_sill + 0.7, y_sill + 1.85):
            self.add_box_oriented(dx + out_nx * 0.14, dz + out_nz * 0.14, ux, uz, w_open * 0.88, 0.06, hy - 0.06, hy + 0.06, "wrought_iron", 1.0)

    def add_window(self, cx: float, cz: float, ux: float, uz: float, out_nx: float, out_nz: float, y_sill: float, w: float = 1.25, h: float = 1.75, shutters: bool = True):
        """Recessed Valaisan stone-surrounded casement window with oak shutters."""
        # Stone sill & lintel
        self.add_box_oriented(cx + out_nx * 0.14, cz + out_nz * 0.14, ux, uz, w + 0.44, 0.28, y_sill - 0.16, y_sill + 0.04, "dressed_stone", 2.4)
        self.add_box_oriented(cx + out_nx * 0.12, cz + out_nz * 0.12, ux, uz, w + 0.44, 0.24, y_sill + h, y_sill + h + 0.24, "dressed_stone", 2.4)
        # Stone side jambs
        for s in (-1.0, 1.0):
            self.add_box_oriented(cx + ux * s * (w * 0.5 + 0.12) + out_nx * 0.08, cz + uz * s * (w * 0.5 + 0.12) + out_nz * 0.08, ux, uz, 0.24, 0.22, y_sill, y_sill + h, "dressed_stone", 2.4)
        # Recessed dark leaded glazing + wooden cross mullion
        self.add_box_oriented(cx + out_nx * 0.02, cz + out_nz * 0.02, ux, uz, w + 0.02, 0.10, y_sill + 0.02, y_sill + h - 0.02, "window_dark", 1.0)
        self.add_box_oriented(cx + out_nx * 0.08, cz + out_nz * 0.08, ux, uz, 0.09, 0.08, y_sill + 0.02, y_sill + h - 0.02, "weathered_oak", 1.0)
        self.add_box_oriented(cx + out_nx * 0.08, cz + out_nz * 0.08, ux, uz, w + 0.02, 0.08, y_sill + h * 0.52, y_sill + h * 0.52 + 0.08, "weathered_oak", 1.0)
        if shutters:
            sw = w * 0.46
            for s in (-1.0, 1.0):
                self.add_box_oriented(cx + ux * s * (w * 0.5 + 0.24 + sw * 0.5) + out_nx * 0.10, cz + uz * s * (w * 0.5 + 0.24 + sw * 0.5) + out_nz * 0.10, ux, uz, sw, 0.08, y_sill + 0.04, y_sill + h - 0.04, "weathered_oak", 1.8)

    def add_quoins(self, cx: float, cz: float, ux: float, uz: float, y0: float, y1: float, step: float = 0.56):
        """Tightly-coursed alternating dressed limestone corner quoins running up masonry corner."""
        nx, nz = -uz, ux
        y = y0
        idx = 0
        while y + 0.28 < y1:
            h = min(step - 0.03, y1 - y)
            if idx % 2 == 0:
                self.add_box_oriented(cx, cz, ux, uz, 0.88, 0.52, y, y + h, "dressed_stone", 2.8)
            else:
                self.add_box_oriented(cx, cz, nx, nz, 0.88, 0.52, y, y + h, "dressed_stone", 2.8)
            y += step
            idx += 1

    def finalize(self) -> tuple[bpy.types.Object, int]:
        bmesh.ops.remove_doubles(self.bm, verts=self.bm.verts, dist=0.002)
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces)
        bmesh.ops.triangulate(self.bm, faces=self.bm.faces)
        tris = len(self.bm.faces)

        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()

        for mn in self.mat_list:
            mesh.materials.append(self.mats[mn])
        for poly in mesh.polygons:
            poly.use_smooth = False

        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.scene.collection.objects.link(obj)
        print(f"  [build] {self.name:28s}: {tris:5d} tris, {len(self.mat_list)} mats")
        return obj, tris


# ---------------------------------------------------------------------------
# Module 1: valere_rampart_sw.glb — Replaces bid=1860 (90m SW curtain wall)
# ---------------------------------------------------------------------------

def build_rampart_sw(mats: dict[str, bpy.types.Material], hm: SionHeightmap) -> tuple[bpy.types.Object, int]:
    b = RampartBuilder("valere_rampart_sw", ANCHORS["valere_rampart_sw"], mats)

    # Exact centerline extracted from swisstopo bid=1860 (SW bastion -> Tour des Sorciers -> NE bend)
    # Leaves clean clearance around Rue des Chateaux and abuts bid=17 (Tour des Sorciers) at (-30,-357)
    sw_chain = [
        (-95.0, -307.5, 6.2),
        (-86.5, -313.2, 6.4),
        (-77.5, -318.0, 6.8),
        (-68.0, -324.2, 7.2),
        (-60.2, -331.4, 7.4),
        (-52.5, -340.0, 7.2),
        (-45.2, -347.8, 6.9),
        (-38.8, -353.2, 6.5),
        (-31.2, -358.8, 6.2),
        (-28.4, -353.6, 5.8),  # Returns cleanly into Tour des Sorciers (bid=17) south/east flank!
    ]
    for i in range(len(sw_chain) - 1):
        x0, z0, h0 = sw_chain[i]
        x1, z1, h1 = sw_chain[i + 1]
        b.add_curtain_span((x0, z0), (x1, z1), hm, h0, h1, thick=1.70, out_side=-1.0, buttress_step=8.5, crenelated=True, slits=True)

    # SW Corner Watch Bastion (matches exact rectangular SW end of bid=1860: [-108.7..-93.0] x [-311.1..-297.8])
    bx, bz = -100.8, -304.2
    ux, uz = 0.835, -0.550
    b_lo = hm.sample_min_box([(-108.5, -303.0), (-93.2, -306.5), (-106.0, -298.0), (-99.2, -311.0)])
    b_y0 = b_lo - GROUND_EMBED_M
    b_y1 = hm.sample(bx, bz) + 9.2
    b.add_box_oriented(bx, bz, ux, uz, 14.5, 7.6, b_y0, b_y1, "schist_rubble", 4.3, batter=0.55)
    b.add_box_oriented(bx, bz, ux, uz, 15.0, 8.1, b_y1 - 0.35, b_y1 + 0.08, "dressed_stone", 3.2)
    b.add_hipped_roof(bx, bz, ux, uz, 15.8, 9.0, b_y1 + 0.04, b_y1 + 3.6, ridge_frac=0.55, mat="lauze_slate", uv_m=2.7)
    # Stone quoins on all 4 corners of SW watch bastion
    nx, nz = -uz, ux
    for sx in (-7.25, 7.25):
        for sz in (-3.8, 3.8):
            b.add_quoins(bx + ux * sx + nx * sz, bz + uz * sx + nz * sz, ux, uz, b_lo - 0.5, b_y1 - 0.2)
    # Arched sally-port on the SE town-facing side of the bastion wall
    b.add_arched_portal(bx + nx * 3.82, bz + nz * 3.82, ux, uz, nx, nz, hm.sample(bx + nx * 4.2, bz + nz * 4.2) + 0.0, w_open=2.2, h_open=3.0)
    # Embrasure slits high on bastion flanks
    for off_l in (-3.6, 0.0, 3.6):
        b.add_window(bx + ux * off_l - nx * 3.82, bz + uz * off_l - nz * 3.82, ux, uz, -nx, -nz, b_y1 - 3.0, w=0.65, h=1.25, shutters=False)

    # Small projecting halfway buttress watch-pier around (-65.5, -325.0)
    px, pz = -64.4, -324.4
    py_lo = hm.sample(px, pz) - GROUND_EMBED_M
    py_hi = hm.sample(px, pz) + 8.6
    b.add_box_oriented(px, pz, 0.72, -0.69, 4.4, 4.2, py_lo, py_hi, "schist_rubble", 3.8, batter=0.45)
    b.add_box_oriented(px, pz, 0.72, -0.69, 4.8, 4.6, py_hi - 0.22, py_hi + 0.14, "dressed_stone", 2.8)
    b.add_box_oriented(px, pz, 0.72, -0.69, 4.5, 4.3, py_hi + 0.10, py_hi + 1.15, "schist_rubble", 3.2)
    b.add_box_oriented(px, pz, 0.72, -0.69, 4.7, 4.5, py_hi + 1.10, py_hi + 1.32, "dressed_stone", 2.6)

    return b.finalize()


# ---------------------------------------------------------------------------
# Module 2: valere_rampart_ridge_west.glb — bid=1408, 1066, 1297, 1360, 1713
# ---------------------------------------------------------------------------

def build_rampart_ridge_west(mats: dict[str, bpy.types.Material], hm: SionHeightmap) -> tuple[bpy.types.Object, int]:
    b = RampartBuilder("valere_rampart_ridge_west", ANCHORS["valere_rampart_ridge_west"], mats)

    # Link wall east of Tour des Sorciers (bid=1408 + 1066, abutting bid=17 cleanly at (-26.5, -349.0))
    link_pts = [
        (-26.5, -349.0, 6.2),
        (-22.2, -346.2, 6.4),
        (-18.6, -347.5, 6.2),
        (-13.6, -349.6, 6.0),
        (-13.8, -356.5, 6.8),
        (-11.8, -360.5, 7.6),
    ]
    for i in range(len(link_pts) - 1):
        x0, z0, h0 = link_pts[i]
        x1, z1, h1 = link_pts[i + 1]
        b.add_curtain_span((x0, z0), (x1, z1), hm, h0, h1, thick=1.65, out_side=1.0, buttress_step=7.0, crenelated=True, slits=True)

    # Arched postern gate opening onto the ridge stair path at bid=1408
    b.add_arched_portal(-21.6, -346.0, 0.85, 0.52, -0.52, 0.85, hm.sample(-21.6, -346.0) - 0.1, w_open=1.9, h_open=2.8)

    # Central Ridge Bastion / Watchtower (replaces bid=1297 + 1360 at [-14..-5] x [-366..-358])
    bx, bz = -9.8, -361.8
    ux, uz = 0.84, -0.54
    nx, nz = -uz, ux
    b_lo = hm.sample_min_box([(-14.2, -361.5), (-5.5, -363.5), (-13.5, -366.0), (-7.0, -358.0)])
    b_y0 = b_lo - GROUND_EMBED_M
    b_y1 = hm.sample(bx, bz) + 9.4
    b.add_box_oriented(bx, bz, ux, uz, 9.6, 6.4, b_y0, b_y1, "schist_rubble", 4.1, batter=0.52)
    b.add_quoins(bx + ux * 4.8 + nx * 3.2, bz + uz * 4.8 + nz * 3.2, ux, uz, b_lo, b_y1)
    b.add_quoins(bx - ux * 4.8 + nx * 3.2, bz - uz * 4.8 + nz * 3.2, ux, uz, b_lo, b_y1)
    b.add_quoins(bx + ux * 4.8 - nx * 3.2, bz + uz * 4.8 - nz * 3.2, ux, uz, b_lo, b_y1)
    b.add_quoins(bx - ux * 4.8 - nx * 3.2, bz - uz * 4.8 - nz * 3.2, ux, uz, b_lo, b_y1)

    # Machicolated corbel gallery & projecting parapet atop central bastion
    for side in (-1.0, 1.0):
        for off in np.linspace(-4.0, 4.0, 7):
            cx_ = bx + ux * float(off) + nx * side * 3.35
            cz_ = bz + uz * float(off) + nz * side * 3.35
            b.add_box_oriented(cx_, cz_, ux, uz, 0.42, 0.58, b_y1 - 0.85, b_y1 - 0.05, "dressed_stone", 2.4)
    b.add_box_oriented(bx, bz, ux, uz, 10.4, 7.2, b_y1 - 0.08, b_y1 + 0.25, "dressed_stone", 3.0)
    b.add_box_oriented(bx, bz, ux, uz, 10.1, 6.9, b_y1 + 0.22, b_y1 + 1.45, "schist_rubble", 3.6)
    b.add_box_oriented(bx, bz, ux, uz, 10.35, 7.15, b_y1 + 1.42, b_y1 + 1.66, "dressed_stone", 2.8)
    b.add_box_oriented(bx, bz, ux, uz, 9.1, 5.9, b_y1 + 0.20, b_y1 + 0.42, "cobble_path", 2.5)
    # Corner merlons on bastion
    for sx in (-4.2, 0.0, 4.2):
        for sz in (-3.1, 3.1):
            b.add_box_oriented(bx + ux * sx + nx * sz, bz + uz * sx + nz * sz, ux, uz, 1.75, 0.62, b_y1 + 1.64, b_y1 + 2.42, "schist_rubble", 3.0)
            b.add_box_oriented(bx + ux * sx + nx * sz, bz + uz * sx + nz * sz, ux, uz, 1.90, 0.78, b_y1 + 2.38, b_y1 + 2.58, "dressed_stone", 2.4)

    # Signature cantilevered Valaisan cylindrical corner bartizan (echauguette) with conical lauze spire
    tx, tz = bx - ux * 4.8 - nx * 3.1, bz - uz * 4.8 - nz * 3.1
    b.add_cylinder(tx, b_y1 - 3.0, b_y1 - 1.4, tz, 0.52, 1.45, 10, "dressed_stone", 2.6)
    b.add_cylinder(tx, b_y1 - 1.4, b_y1 + 2.1, tz, 1.42, 1.46, 12, "schist_warm", 3.2)
    b.add_cylinder(tx, b_y1 + 2.05, b_y1 + 2.32, tz, 1.56, 1.56, 12, "dressed_stone", 2.6)
    b.add_cone(tx, b_y1 + 2.28, b_y1 + 5.75, tz, 1.72, 12, "lauze_slate", 2.2)
    b.add_cylinder(tx, b_y1 + 5.65, b_y1 + 6.95, tz, 0.055, 0.035, 6, "wrought_iron", 1.0)
    b.add_box_aa(tx - 0.24, tx + 0.24, b_y1 + 6.55, b_y1 + 6.64, tz - 0.04, tz + 0.04, "wrought_iron", 1.0)

    # Outer north cliff curtain wall (replaces bid=1713: [-15.7,-354.6] -> [-16.1,-362.4] -> [-10.0,-365.8] -> [17.0,-385.6])
    north_pts = [
        (-15.7, -354.6, 5.6),
        (-16.1, -362.4, 6.2),
        (-10.1, -366.0, 6.8),
        (2.8,   -375.5, 6.2),
        (16.9,  -385.7, 5.8),
    ]
    for i in range(len(north_pts) - 1):
        x0, z0, h0 = north_pts[i]
        x1, z1, h1 = north_pts[i + 1]
        b.add_curtain_span((x0, z0), (x1, z1), hm, h0, h1, thick=1.60, out_side=-1.0, buttress_step=7.8, crenelated=True, slits=True)

    # Terminal northern cliff buttress pier at (16.9, -385.7)
    ey = hm.sample(16.9, -385.7)
    b.add_box_oriented(16.9, -385.7, 0.80, -0.59, 3.8, 3.4, ey - GROUND_EMBED_M, ey + 6.8, "schist_rubble", 3.6, batter=0.45)
    b.add_box_oriented(16.9, -385.7, 0.80, -0.59, 4.1, 3.7, ey + 6.75, ey + 7.12, "dressed_stone", 2.8)

    return b.finalize()


# ---------------------------------------------------------------------------
# Module 3: valere_rampart_ridge_east.glb — Replaces bid=733, 642, 88
# ---------------------------------------------------------------------------

def build_rampart_ridge_east(mats: dict[str, bpy.types.Material], hm: SionHeightmap) -> tuple[bpy.types.Object, int]:
    b = RampartBuilder("valere_rampart_ridge_east", ANCHORS["valere_rampart_ridge_east"], mats)

    # Lower inner rampart curtain wall (bid=733)
    lower_pts = [
        (-13.7, -354.1, 5.2),
        (-6.2,  -358.2, 5.5),
        (-1.8,  -362.5, 5.6),
        (5.1,   -363.6, 5.8),
        (10.6,  -364.2, 5.8),
        (20.9,  -366.0, 5.6),
        (29.0,  -365.8, 5.4),
        (32.5,  -365.3, 5.2),
    ]
    for i in range(len(lower_pts) - 1):
        x0, z0, h0 = lower_pts[i]
        x1, z1, h1 = lower_pts[i + 1]
        b.add_curtain_span((x0, z0), (x1, z1), hm, h0, h1, thick=1.45, out_side=1.0, buttress_step=8.2, crenelated=False, slits=True)

    # Sturdy stone end-pier terminating lower wall cleanly into the east hillside rock
    lp_end = lower_pts[-1]
    ly_e = hm.sample(lp_end[0], lp_end[1])
    b.add_box_oriented(lp_end[0], lp_end[1], 0.99, 0.14, 2.8, 2.4, ly_e - GROUND_EMBED_M, ly_e + lp_end[2] + 1.45, "schist_rubble", 3.8, batter=0.35)
    b.add_box_oriented(lp_end[0], lp_end[1], 0.99, 0.14, 3.1, 2.7, ly_e + lp_end[2] + 1.42, ly_e + lp_end[2] + 1.72, "dressed_stone", 2.8)

    # Main upper sinuous ridge curtain wall (bid=642) sweeping 69m NE above terrace_north
    upper_pts = [
        (9.4,  -371.5, 5.8),
        (16.1, -368.0, 6.2),
        (24.1, -372.9, 6.4),
        (27.6, -374.9, 6.6),
        (35.1, -373.2, 6.5),
        (46.5, -367.8, 6.8),
        (59.1, -371.5, 6.6),
        (64.1, -373.4, 6.4),
        (68.9, -376.0, 6.5),
        (72.2, -373.5, 6.4),
        (74.2, -377.3, 6.3),
        (77.6, -379.5, 6.5),
    ]
    for i in range(len(upper_pts) - 1):
        x0, z0, h0 = upper_pts[i]
        x1, z1, h1 = upper_pts[i + 1]
        b.add_curtain_span((x0, z0), (x1, z1), hm, h0, h1, thick=1.70, out_side=1.0, buttress_step=8.0, crenelated=True, slits=True)

    # Midway half-round projecting wall bastion at the salient apex (46.5, -367.8)
    mx, mz = 46.5, -367.6
    my_lo = hm.sample(mx, mz) - GROUND_EMBED_M
    my_hi = hm.sample(mx, mz) + 8.1
    b.add_cylinder(mx, my_lo, my_hi, mz, 3.65, 3.15, 12, "schist_rubble", 4.0)
    b.add_cylinder(mx, my_hi - 0.25, my_hi + 0.08, mz, 3.32, 3.32, 12, "dressed_stone", 3.0)
    b.add_cylinder(mx, my_hi + 0.05, my_hi + 1.25, mz, 3.22, 3.22, 12, "schist_rubble", 3.6)
    b.add_cylinder(mx, my_hi + 1.22, my_hi + 1.44, mz, 3.34, 3.34, 12, "dressed_stone", 2.8)
    b.add_cylinder(mx, my_hi + 0.02, my_hi + 0.22, mz, 2.70, 2.70, 12, "cobble_path", 2.6)

    # Ascending NE Tourbillon approach curtain wall (bid=88: climbing 10m up the steep ridge!)
    ne_pts = [
        (77.6, -379.5, 6.5),
        (79.1, -383.4, 6.6),
        (83.0, -394.0, 6.8),
        (86.2, -404.0, 7.0),
        (88.2, -408.2, 6.4),
    ]
    for i in range(len(ne_pts) - 1):
        x0, z0, h0 = ne_pts[i]
        x1, z1, h1 = ne_pts[i + 1]
        b.add_curtain_span((x0, z0), (x1, z1), hm, h0, h1, thick=1.65, out_side=-1.0, buttress_step=7.5, crenelated=True, slits=True)

    # Strong terminal watch-pier buttress anchoring NE end toward Tourbillon
    ny_lo = hm.sample(87.6, -407.0) - GROUND_EMBED_M
    ny_hi = hm.sample(87.6, -407.0) + 8.6
    b.add_box_oriented(87.6, -407.0, 0.34, -0.94, 4.4, 3.8, ny_lo, ny_hi, "schist_rubble", 3.8, batter=0.45)
    b.add_box_oriented(87.6, -407.0, 0.34, -0.94, 4.8, 4.2, ny_hi - 0.24, ny_hi + 0.14, "dressed_stone", 2.8)
    b.add_hipped_roof(87.6, -407.0, 0.34, -0.94, 5.2, 4.6, ny_hi + 0.10, ny_hi + 2.35, ridge_frac=0.35, mat="lauze_slate", uv_m=2.6)

    return b.finalize()


# ---------------------------------------------------------------------------
# Module 4: valere_terrace_north.glb — Replaces bid=1749 (60m retaining terrace)
# ---------------------------------------------------------------------------

def build_terrace_north(mats: dict[str, bpy.types.Material], hm: SionHeightmap) -> tuple[bpy.types.Object, int]:
    b = RampartBuilder("valere_terrace_north", ANCHORS["valere_terrace_north"], mats)

    # Front battered retaining wall hugging north side of Rue des Chateaux (exact swisstopo bid=1749 front line)
    front_pts = [
        (28.8, -337.6),
        (46.2, -340.6),
        (63.2, -343.6),
        (69.8, -345.8),
        (76.6, -347.7),
        (85.6, -348.4),
    ]
    for i in range(len(front_pts) - 1):
        a, c = front_pts[i], front_pts[i + 1]
        dx, dz = c[0] - a[0], c[1] - a[1]
        ln = math.hypot(dx, dz)
        ux, uz = dx / ln, dz / ln
        # Outward normal points SOUTH toward Rue des Chateaux (+Z)
        nx, nz = -uz, ux
        if nz < 0:
            nx, nz = -nx, -nz
        ha, hc = hm.sample(a[0], a[1]), hm.sample(c[0], c[1])
        ya_bot, yc_bot = ha - GROUND_EMBED_M, hc - GROUND_EMBED_M
        ya_top = ha + 6.4 if i < 2 else (ha + 6.8 if i == 2 else ha + 5.8)
        yc_top = hc + 6.4 if i < 2 else (hc + 6.8 if i == 2 else hc + 5.8)

        # Heavy battered stone retaining wall + limestone coping + low stone parapet
        b.add_trapezoid_wall(a, c, ya_bot, ya_top, yc_bot, yc_top, 2.2, 0.55 if (ux * nz - uz * nx) < 0 else 0.15, 0.55 if (ux * nz - uz * nx) > 0 else 0.15, "schist_rubble", 4.4)
        b.add_trapezoid_wall(a, c, ya_top - 0.18, ya_top + 0.14, yc_top - 0.18, yc_top + 0.14, 2.45, 0.0, 0.0, "dressed_stone", 3.2)
        pa = (a[0] + nx * 0.72, a[1] + nz * 0.72)
        pc = (c[0] + nx * 0.72, c[1] + nz * 0.72)
        b.add_trapezoid_wall(pa, pc, ya_top + 0.10, ya_top + 1.15, yc_top + 0.10, yc_top + 1.15, 0.55, 0.0, 0.0, "schist_rubble", 3.6)
        b.add_trapezoid_wall(pa, pc, ya_top + 1.12, ya_top + 1.32, yc_top + 1.12, yc_top + 1.32, 0.72, 0.0, 0.0, "dressed_stone", 2.8)

        # Tapered buttress piers strictly below limestone coping band (zero z-fight/overlap!)
        n_bays = max(1, int(ln / 5.6))
        for k in range(n_bays):
            t = (k + 0.5) / n_bays
            bx = a[0] + dx * t + nx * 1.15
            bz = a[1] + dz * t + nz * 1.15
            by = hm.sample(bx, bz)
            b_top = ya_top + (yc_top - ya_top) * t
            # Right-edge pier per bay (and left-edge pier only at i==0, k==0 to avoid double piers at corners)
            if i == 0 and k == 0:
                px0, pz0 = a[0] + ux * 0.65 + nx * 1.42, a[1] + uz * 0.65 + nz * 1.42
                py0 = hm.sample(px0, pz0)
                b.add_box_oriented(px0, pz0, ux, uz, 1.0, 1.0, py0 - GROUND_EMBED_M, ya_top - 0.55, "schist_rubble", 4.0, batter=0.25)
                b.add_box_oriented(px0, pz0, ux, uz, 1.18, 1.18, ya_top - 0.58, ya_top - 0.24, "dressed_stone", 2.8)
            t_end = (k + 1.0) / n_bays
            px1, pz1 = a[0] + dx * t_end + nx * 1.42, a[1] + dz * t_end + nz * 1.42
            py1 = hm.sample(px1, pz1)
            bt1 = ya_top + (yc_top - ya_top) * t_end
            b.add_box_oriented(px1, pz1, ux, uz, 1.0, 1.0, py1 - GROUND_EMBED_M, bt1 - 0.55, "schist_rubble", 4.0, batter=0.25)
            b.add_box_oriented(px1, pz1, ux, uz, 1.18, 1.18, bt1 - 0.58, bt1 - 0.24, "dressed_stone", 2.8)
            # Arched portals on main bays, authentic blind voussoir relieving arches on flanking bays
            if i == 1 and k == 1:
                b.add_arched_portal(bx, bz, ux, uz, nx, nz, by - 0.1, w_open=2.6, h_open=3.6)
            elif i == 2 and k == 0:
                b.add_arched_portal(bx, bz, ux, uz, nx, nz, by - 0.1, w_open=2.1, h_open=3.1)
            else:
                b.add_blind_arch(bx, bz, ux, uz, nx, nz, max(by + 2.2, b_top - 2.35), span=min(3.3, ln / n_bays - 1.5))

    # Stepped cobble upper terrace decks matching hillside contour cleanly (zero floating corners!)
    deck_w = [(28.8, -338.1), (46.0, -341.0), (44.8, -349.6), (27.2, -347.5)]
    dw_lo = hm.sample_min_box(deck_w) - GROUND_EMBED_M
    b.add_prism(deck_w, deck_w, dw_lo, 69.8, "schist_rubble", 4.6)
    b.add_prism(deck_w, deck_w, 69.75, 70.10, "cobble_path", 3.2)

    deck_e = [(45.8, -341.0), (62.8, -344.2), (61.5, -352.0), (44.6, -349.6)]
    de_lo = hm.sample_min_box(deck_e) - GROUND_EMBED_M
    b.add_prism(deck_e, deck_e, de_lo, 71.8, "schist_rubble", 4.6)
    b.add_prism(deck_e, deck_e, 71.75, 72.10, "cobble_path", 3.2)

    # East terrace stone wing (exact east block of bid=1749: [64.8..84.8] x [-358.8..-348.2])
    ux, uz = 0.985, 0.172
    nx, nz = -uz, ux
    w1_x, w1_z = 74.5, -353.5
    w1_lo = hm.sample_min_box([(65.0, -357.5), (84.2, -358.6), (85.2, -348.5), (69.5, -347.2)]) - GROUND_EMBED_M
    w1_y0, w1_y1 = w1_lo, 81.2
    b.add_box_oriented(w1_x, w1_z, ux, uz, 17.5, 9.6, w1_y0, w1_y1, "schist_warm", 4.2, batter=0.22)
    b.add_hipped_roof(w1_x, w1_z, ux, uz, 19.0, 11.1, w1_y1 - 0.15, w1_y1 + 3.8, ridge_frac=0.58, mat="lauze_slate", uv_m=2.7)
    for sx in (-8.7, 8.7):
        for sz in (-4.8, 4.8):
            b.add_quoins(w1_x + ux * sx + nx * sz, w1_z + uz * sx + nz * sz, ux, uz, 71.5, w1_y1)
    # Recessed shuttered windows facing Rue des Chateaux (south)
    for off in (-5.2, -1.7, 1.8, 5.2):
        b.add_window(w1_x + ux * off + nx * 4.82, w1_z + uz * off + nz * 4.82, ux, uz, nx, nz, 76.8, w=1.25, h=1.80, shutters=True)
    # Masonry chimney
    b.add_box_oriented(w1_x + ux * 4.5, w1_z + uz * 4.5, ux, uz, 1.05, 0.85, w1_y1 + 1.5, w1_y1 + 4.9, "schist_rubble", 3.2)
    b.add_box_oriented(w1_x + ux * 4.5, w1_z + uz * 4.5, ux, uz, 1.25, 1.05, w1_y1 + 4.85, w1_y1 + 5.10, "dressed_stone", 2.6)

    # Mid terrace stone wing (exact mid block of bid=1749: [48..62.9] x [-351.9..-341.0])
    w2_x, w2_z = 55.6, -347.2
    w2_lo = hm.sample_min_box([(48.0, -342.0), (62.5, -344.0), (61.5, -352.0), (47.5, -347.5)]) - GROUND_EMBED_M
    w2_y1 = 79.4
    b.add_box_oriented(w2_x, w2_z, ux, uz, 13.6, 7.6, w2_lo, w2_y1, "schist_warm", 4.2, batter=0.18)
    b.add_hipped_roof(w2_x, w2_z, ux, uz, 15.0, 9.0, w2_y1 - 0.15, w2_y1 + 3.2, ridge_frac=0.55, mat="lauze_slate", uv_m=2.7)
    for off in (-3.8, 0.0, 3.8):
        b.add_window(w2_x + ux * off + nx * 3.82, w2_z + uz * off + nz * 3.82, ux, uz, nx, nz, 75.2, w=1.18, h=1.68, shutters=True)
    # Stone chimney
    b.add_box_oriented(w2_x - ux * 3.6, w2_z - uz * 3.6, ux, uz, 0.95, 0.78, w2_y1 + 1.2, w2_y1 + 4.2, "schist_rubble", 3.2)
    b.add_box_oriented(w2_x - ux * 3.6, w2_z - uz * 3.6, ux, uz, 1.15, 0.95, w2_y1 + 4.15, w2_y1 + 4.38, "dressed_stone", 2.6)

    # West return retaining parapet wrapping cleanly into hillside (replaces protruding stub!)
    w3_pts = [(27.2, -348.2), (28.8, -337.6), (27.4, -337.4), (25.8, -348.0)]
    w3_lo = hm.sample_min_box(w3_pts) - GROUND_EMBED_M
    b.add_prism(w3_pts, w3_pts, w3_lo, 71.2, "schist_rubble", 4.2)
    b.add_prism(w3_pts, w3_pts, 71.15, 71.40, "dressed_stone", 3.0)
    b.add_curtain_span((26.8, -347.8), (27.4, -354.5), hm, 3.8, 3.4, thick=1.30, out_side=-1.0, buttress_step=0.0, crenelated=False, slits=False)

    # Exterior stone stairs stepping up onto the cobble terrace at X=38..46
    for s in range(10):
        t = s / 9.0
        sx = 34.0 + t * 9.5
        sz = -341.0 - t * 2.4
        sy = 66.2 + t * 5.8
        b.add_box_oriented(sx, sz, ux, uz, 1.15, 2.2, sy - 2.4, sy, "dressed_stone", 2.8)

    return b.finalize()


# ---------------------------------------------------------------------------
# Module 5: valere_majorie_south_hall.glb — Replaces bid=1280 (south hall)
# ---------------------------------------------------------------------------

def build_majorie_south_hall(mats: dict[str, bpy.types.Material], hm: SionHeightmap) -> tuple[bpy.types.Object, int]:
    b = RampartBuilder("valere_majorie_south_hall", ANCHORS["valere_majorie_south_hall"], mats)

    # Exact swisstopo bid=1280 rectangle: (42.4,-323.1), (47.3,-309.6), (66.8,-315.5), (65.7,-331.5)/(70.5,-318.1)
    cx, cz = 56.4, -320.6
    # Axis along long E-W facade facing Rue des Chateaux
    dx, dz = 23.3, 8.4
    ln = math.hypot(dx, dz)
    ux, uz = dx / ln, dz / ln
    nx, nz = -uz, ux
    if nz < 0:
        nx, nz = -nx, -nz  # +n points SOUTH toward Valere cliff gully; -n points NORTH toward Rue des Chateaux

    L, W = 24.4, 14.4
    hm_lo = hm.sample_min_box([(42.4, -323.1), (47.3, -309.6), (70.5, -318.1), (65.7, -331.5)])
    y_bot = hm_lo - GROUND_EMBED_M
    y_plinth = hm_lo + 4.4
    y_eave = 78.2
    y_ridge = 83.4

    # Heavy battered stone plinth / foundation terrace overlooking steep south slope
    b.add_box_oriented(cx, cz, ux, uz, L + 0.6, W + 0.6, y_bot, y_plinth, "schist_rubble", 4.4, batter=0.55)
    # Dressed limestone water-table belt course
    b.add_box_oriented(cx, cz, ux, uz, L + 0.9, W + 0.9, y_plinth - 0.12, y_plinth + 0.24, "dressed_stone", 3.2)
    # Main medieval-Renaissance stone hall body (warm weathered Valaisan rubble & limewash)
    b.add_box_oriented(cx, cz, ux, uz, L, W, y_plinth + 0.15, y_eave, "schist_warm", 4.2)
    # Dressed cornice stone band under eaves
    b.add_box_oriented(cx, cz, ux, uz, L + 0.55, W + 0.55, y_eave - 0.35, y_eave + 0.06, "dressed_stone", 3.0)

    # Steep hipped Valaisan lauze slate roof
    b.add_hipped_roof(cx, cz, ux, uz, L + 2.2, W + 2.2, y_eave - 0.05, y_ridge, ridge_frac=0.56, mat="lauze_slate", uv_m=2.7)

    # Corner limestone quoins on all 4 corners
    for sx in (-L * 0.5, L * 0.5):
        for sz in (-W * 0.5, W * 0.5):
            b.add_quoins(cx + ux * sx + nx * sz, cz + uz * sx + nz * sz, ux, uz, hm_lo - 0.2, y_eave - 0.35)

    # Tapered buttresses reinforcing steep south cliff plinth — tucked cleanly BELOW window sill row!
    for off in (-8.2, 0.0, 8.2):
        bx_ = cx + ux * off + nx * (W * 0.5 + 0.65)
        bz_ = cz + uz * off + nz * (W * 0.5 + 0.65)
        by_ = hm.sample(bx_, bz_)
        b.add_box_oriented(bx_, bz_, ux, uz, 1.35, 1.25, by_ - GROUND_EMBED_M, y_plinth + 0.92, "schist_rubble", 4.0, batter=0.25)
        b.add_box_oriented(bx_, bz_, ux, uz, 1.52, 1.40, y_plinth + 0.88, y_plinth + 1.18, "dressed_stone", 2.8)

    # Grand arched carriage vault portals on north facade (facing Rue des Chateaux)
    for off in (-6.5, 6.5):
        b.add_arched_portal(cx + ux * off - nx * (W * 0.5 + 0.05), cz + uz * off - nz * (W * 0.5 + 0.05), ux, uz, -nx, -nz, hm_lo + 0.1, w_open=2.8, h_open=3.6)

    # Two stories of deeply recessed shuttered stone windows on BOTH long facades
    for side in (-1.0, 1.0):
        fnx, fnz = nx * side, nz * side
        for y_row in (y_plinth + 1.4, y_plinth + 5.1):
            for off in (-8.4, -4.2, 0.0, 4.2, 8.4):
                b.add_window(cx + ux * off + fnx * (W * 0.5 + 0.02), cz + uz * off + fnz * (W * 0.5 + 0.02), ux, uz, fnx, fnz, y_row, w=1.32, h=1.95, shutters=True)
        # Smaller upper gable/attic shuttered windows on short E/W walls
        for s_end in (-1.0, 1.0):
            ex = cx + ux * s_end * (L * 0.5 + 0.02)
            ez = cz + uz * s_end * (L * 0.5 + 0.02)
            for y_row in (y_plinth + 1.4, y_plinth + 5.1):
                for wo in (-3.2, 3.2):
                    b.add_window(ex + nx * wo, ez + nz * wo, nx, nz, ux * s_end, uz * s_end, y_row, w=1.22, h=1.80, shutters=True)

    # Twin gabled stone roof dormers (lucarnes) overlooking Rue des Chateaux
    for off in (-5.2, 5.2):
        dx_ = cx + ux * off - nx * (W * 0.34)
        dz_ = cz + uz * off - nz * (W * 0.34)
        b.add_box_oriented(dx_, dz_, ux, uz, 2.5, 2.8, y_eave + 0.35, y_eave + 2.65, "schist_warm", 3.6)
        b.add_hipped_roof(dx_, dz_, ux, uz, 2.9, 3.3, y_eave + 2.60, y_eave + 3.75, ridge_frac=0.32, mat="lauze_slate", uv_m=2.2)
        b.add_window(dx_ - nx * 1.42, dz_ - nz * 1.42, ux, uz, -nx, -nz, y_eave + 0.95, w=0.98, h=1.32, shutters=False)

    # Two tall Valaisan masonry chimneys straddling ridge
    for off in (-6.8, 6.8):
        chx, chz = cx + ux * off, cz + uz * off
        b.add_box_oriented(chx, chz, ux, uz, 1.15, 0.95, y_ridge - 1.2, y_ridge + 2.15, "schist_rubble", 3.2)
        b.add_box_oriented(chx, chz, ux, uz, 1.38, 1.18, y_ridge + 2.10, y_ridge + 2.38, "dressed_stone", 2.5)

    return b.finalize()


# ---------------------------------------------------------------------------
# Placement Manifest
# ---------------------------------------------------------------------------

def build_placements(total_bytes: int, total_tris: int) -> dict:
    notes = {
        "valere_rampart_sw":         "90m SW medieval curtain wall, SW rectangular watch bastion, buttresses, arched sally-port (replaces bid=1860)",
        "valere_rampart_ridge_west": "Tour des Sorciers east link wall, central ridge bastion w/ corbeled bartizan, north cliff curtain wall (replaces bid=1408,1066,1297,1360,1713)",
        "valere_rampart_ridge_east": "148m double-tiered ridge curtain wall, half-round bastion, ascending Tourbillon approach wall (replaces bid=733,642,88)",
        "valere_terrace_north":      "60m battered Rue des Chateaux retaining wall w/ blind arches, stone stairs & historic terrace wings (replaces bid=1749)",
        "valere_majorie_south_hall": "Fortified Valaisan episcopal stone hall overlooking south gully w/ carriage arches, lauze hipped roof & dormers (replaces bid=1280)",
    }
    pls = []
    for name, (ax, ay, az) in ANCHORS.items():
        pls.append({
            "kit": "landmarks/valere_ramparts",
            "asset": name,
            "glb": f"{name}.glb",
            "x": ax,
            "y": ay,
            "z": az,
            "yOffset": 0.0,
            "yaw_deg": 0.0,
            "yawDeg": 0.0,
            "scale": 1.0,
            "alignToSlope": False,
            "cullDistM": 2400.0,
            "shadow": True,
            "note": notes[name],
        })
    return {
        "version": 1,
        "landmark": "Valere & Tourbillon Hillside Fortification Ramparts & Terraces (Sion, Valais)",
        "kit": "landmarks/valere_ramparts",
        "coordinate_space": "sion_gltf_yup_meters",
        "reference": "swisstopo swissALTI3D 0.5m DTM + swissBUILDINGS3D RCGB v2 + Rue des Chateaux / Tour des Sorciers / Valere-Tourbillon ramparts",
        "replaces_cga_bids": REPLACES_CGA_BIDS,
        "replaces_notes": (
            "Replaces genuine medieval fortification curtain walls, bastions, hillside retaining terraces, "
            "and fortified episcopal terrace hall (bid=1860, 1749, 1280 misclassified/dressed as residential/blank; "
            "plus mz=5 hero rampart segments bid=88, 642, 733, 1066, 1297, 1360, 1408, 1713). "
            "Leaves Tour des Sorciers (bid=17), Chapelle Tous-les-Saints (bid=1132), and Rue des Chateaux houses (bid=1267, 1444, 1885, 906) untouched."
        ),
        "total_bytes": total_bytes,
        "total_tris": total_tris,
        "placements": pls,
    }


# ---------------------------------------------------------------------------
# Multi-Angle Blender EEVEE Inspection Renders over Real Sion DTM Crag
# ---------------------------------------------------------------------------

def render_inspections(render_dir: Path, objs: dict[str, bpy.types.Object], hm: SionHeightmap, mats: dict[str, bpy.types.Material]):
    render_dir.mkdir(parents=True, exist_ok=True)
    scene = bpy.context.scene
    scene.render.engine = "BLENDER_EEVEE"
    scene.render.resolution_x = 1280
    scene.render.resolution_y = 720
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"
    scene.view_settings.exposure = -1.6

    # Position all modules at their exact world anchors
    for name, obj in objs.items():
        obj.location = g2b(ANCHORS[name])
        obj.rotation_euler = (0.0, 0.0, 0.0)
        obj.hide_render = False

    # Build real DTM terrain mesh covering X in [-135, 115], Z in [-425, -280]
    xs = np.arange(-135.0, 116.0, 2.5)
    zs = np.arange(-425.0, -279.0, 2.5)
    t_bm = bmesh.new()
    uv_l = t_bm.loops.layers.uv.new("UVMap")
    vgrid = [[t_bm.verts.new(g2b((float(wx), hm.sample(float(wx), float(wz)), float(wz)))) for wx in xs] for wz in zs]
    for iz in range(len(zs) - 1):
        for ix in range(len(xs) - 1):
            f = t_bm.faces.new([vgrid[iz][ix], vgrid[iz + 1][ix], vgrid[iz + 1][ix + 1], vgrid[iz][ix + 1]])
            for l in f.loops:
                l[uv_l].uv = (l.vert.co.x / 18.0, l.vert.co.y / 18.0)
    t_mesh = bpy.data.meshes.new("dtm_terrain")
    t_bm.to_mesh(t_mesh)
    t_bm.free()
    t_mesh.materials.append(mats["cliff_rock"])
    for p in t_mesh.polygons:
        p.use_smooth = True
    t_obj = bpy.data.objects.new("dtm_terrain", t_mesh)
    scene.collection.objects.link(t_obj)

    # Subtle dark stone ghost placeholder for Tour des Sorciers (bid=17) so wall abutment is verifiable
    g_bm = bmesh.new()
    bmesh.ops.create_cube(g_bm, size=1.0)
    for v in g_bm.verts:
        v.co.x *= 9.2
        v.co.y *= 9.2
        v.co.z = (v.co.z + 0.5) * 16.5
    g_mesh = bpy.data.meshes.new("ghost_tour_des_sorciers")
    g_bm.to_mesh(g_mesh)
    g_bm.free()
    g_mesh.materials.append(_make_solid_mat("ghost_tour", (0.20, 0.19, 0.18), rough=0.92))
    g_obj = bpy.data.objects.new("ghost_tour_des_sorciers", g_mesh)
    g_obj.location = g2b((-31.2, 80.5, -348.5))
    g_obj.rotation_euler = (0.0, 0.0, math.radians(-30.0))
    scene.collection.objects.link(g_obj)

    # Late-morning crisp Alpine sky + sun
    world = bpy.data.worlds.new("SionSky")
    scene.world = world
    world.use_nodes = True
    wnt = world.node_tree
    wnt.nodes.clear()
    wout = wnt.nodes.new("ShaderNodeOutputWorld")
    bg = wnt.nodes.new("ShaderNodeBackground")
    sky = wnt.nodes.new("ShaderNodeTexSky")
    sky.sky_type = "MULTIPLE_SCATTERING"
    sky.sun_disc = True
    sky.sun_elevation = math.radians(32.0)
    sky.sun_rotation = math.radians(135.0)
    bg.inputs["Strength"].default_value = 0.65
    wnt.links.new(sky.outputs["Color"], bg.inputs["Color"])
    wnt.links.new(bg.outputs["Background"], wout.inputs["Surface"])

    cam_data = bpy.data.cameras.new("InspectCam")
    cam_obj = bpy.data.objects.new("InspectCam", cam_data)
    scene.collection.objects.link(cam_obj)
    scene.camera = cam_obj

    def shoot(fname: str, pos_g: tuple[float, float, float], tgt_g: tuple[float, float, float], lens: float = 34.0):
        cam_data.lens = lens
        c, t = g2b(pos_g), g2b(tgt_g)
        cam_obj.location = c
        cam_obj.rotation_euler = (t - c).to_track_quat("-Z", "Y").to_euler()
        out_f = render_dir / fname
        scene.render.filepath = str(out_f)
        bpy.ops.render.render(write_still=True)
        print(f"  [render] {out_f}")

    # 4 crisp verification angles covering entire rampart complex + clean close-up masonry/arches/bastion
    shoot("01_aerial_34.png",          (-5.0,  158.0, -238.0), (16.0,  78.0, -354.0), 30.0)
    shoot("02_rue_des_chateaux.png",   (36.0,  71.5,  -328.0), (62.0,  72.5, -346.0), 28.0)
    shoot("03_closeup_bastion.png",    (14.0,  100.0, -335.0), (-9.0,  94.0, -362.0), 38.0)
    shoot("04_hillside_profile.png",   (112.0, 108.0, -268.0), (22.0,  79.0, -356.0), 34.0)


# ---------------------------------------------------------------------------
# Entrypoint
# ---------------------------------------------------------------------------

def parse_args():
    argv = sys.argv
    argv = argv[argv.index("--") + 1 :] if "--" in argv else []
    ap = argparse.ArgumentParser()
    ap.add_argument("--repo-root", default=r"F:\aeth-wt\artist-w1-valere-fortifications")
    ap.add_argument("--out-dir", default="assets/kits/sion/landmarks/valere_ramparts")
    ap.add_argument("--render-dir", default="")
    return ap.parse_args(argv)


def main():
    args = parse_args()
    repo_root = Path(args.repo_root)
    out_dir = repo_root / args.out_dir if not Path(args.out_dir).is_absolute() else Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    map_dir = repo_root / "assets" / "maps" / "sion"

    bpy.ops.wm.read_factory_settings(use_empty=True)
    hm = SionHeightmap(map_dir)
    mats = build_materials()

    builders = {
        "valere_rampart_sw":         lambda: build_rampart_sw(mats, hm),
        "valere_rampart_ridge_west": lambda: build_rampart_ridge_west(mats, hm),
        "valere_rampart_ridge_east": lambda: build_rampart_ridge_east(mats, hm),
        "valere_terrace_north":      lambda: build_terrace_north(mats, hm),
        "valere_majorie_south_hall": lambda: build_majorie_south_hall(mats, hm),
    }

    objs: dict[str, bpy.types.Object] = {}
    total_bytes = 0
    total_tris = 0
    for name, fn in builders.items():
        obj, tris = fn()
        objs[name] = obj
        total_tris += tris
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
            export_image_quality=78,
        )
        sz = glb_path.stat().st_size
        total_bytes += sz
        print(f"  [export] {glb_path.name:32s}: {sz / 1024:7.1f} KiB ({tris:5d} tris)")

    print(f"[valere_ramparts] TOTAL: {total_bytes / (1024 * 1024):.2f} MiB, {total_tris} tris (limit <= 4.00 MiB)")
    assert total_bytes <= MAX_TOTAL_BYTES, f"GLB bundle exceeded 4.0 MiB budget! ({total_bytes} bytes)"

    pl_path = out_dir / "placements.json"
    pl_path.write_text(json.dumps(build_placements(total_bytes, total_tris), indent=2) + "\n", encoding="utf-8")
    print(f"[valere_ramparts] Wrote {pl_path}")

    if args.render_dir:
        render_inspections(Path(args.render_dir), objs, hm, mats)


if __name__ == "__main__":
    main()
