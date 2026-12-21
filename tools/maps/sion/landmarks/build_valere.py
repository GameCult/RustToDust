"""Deterministic Blender 5.3.1 hero landmark builder for Basilique de Valere, Sion.

Builds 6 modular, watertight (open=0, non_manifold=0, doubleSided=false), PBR-textured
glTF 2.0 (.glb) assets matched to swisstopo swissALTI3D/swissBUILDINGS3D coordinates
and reference photography:
  - assets/kits/sion/landmarks/valere/valere_basilica_church.glb
  - assets/kits/sion/landmarks/valere/valere_bell_tower.glb
  - assets/kits/sion/landmarks/valere/valere_curtain_bastion.glb
  - assets/kits/sion/landmarks/valere/valere_gatehouse_portal.glb
  - assets/kits/sion/landmarks/valere/valere_canon_wing.glb
  - assets/kits/sion/landmarks/valere/valere_courtyard_details.glb
  - assets/kits/sion/landmarks/valere/placements.json

Optionally renders a 4-angle hero showcase sheet over the real Valere DTM crag.

Usage:
  blender.exe --background --factory-startup --python tools/maps/sion/landmarks/build_valere.py -- \
      --repo-root F:/aeth-wt/sion-art-castle-valere \
      --out-dir assets/kits/sion/landmarks/valere \
      --showcase <path/to/castle_valere_sheet.png>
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
from mathutils import Matrix, Vector


# ---------------------------------------------------------------------------
# Coordinate Convention (glTF/Godot RHS Y-up -> Blender RHS Z-up)
# ---------------------------------------------------------------------------
# Author in glTF Y-up: +X east, +Y up, +Z south.
# g2b(x, y, z) = (x, -z, y); Blender glTF export_yup=True maps it right back.

def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def rot_y_gltf(v: tuple[float, float, float], yaw_deg: float) -> tuple[float, float, float]:
    """Rotate a point around glTF +Y axis (CCW viewed from +Y: +X -> -Z)."""
    r = math.radians(yaw_deg)
    c, s = math.cos(r), math.sin(r)
    return (v[0] * c + v[2] * s, v[1], -v[0] * s + v[2] * c)


# ---------------------------------------------------------------------------
# Real swisstopo DTM loader (reads assets/maps/sion/heightmap_05m.u16z)
# ---------------------------------------------------------------------------

class SionHeightmap:
    def __init__(self, map_dir: Path, x_range=(20.0, 290.0), z_range=(-310.0, -140.0)):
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
        fx = np.clip((wx - self.x0) / self.step, 0.0, self.crop.shape[1] - 1.0001)
        fz = np.clip((wz - self.z0) / self.step, 0.0, self.crop.shape[0] - 1.0001)
        x0, z0 = int(fx), int(fz)
        tx, tz = fx - x0, fz - z0
        v00 = self.crop[z0, x0]
        v10 = self.crop[z0, x0 + 1]
        v01 = self.crop[z0 + 1, x0]
        v11 = self.crop[z0 + 1, x0 + 1]
        return float((v00 * (1 - tx) + v10 * tx) * (1 - tz) + (v01 * (1 - tx) + v11 * tx) * tz)


# ---------------------------------------------------------------------------
# Procedural Seamless PBR Texture Synthesis (tileable RGB, Roughness, Normal)
# ---------------------------------------------------------------------------

def _tile_fbm(res: int, octaves: int, base_freq: int, seed: int) -> np.ndarray:
    """Periodic tileable FBM noise in [0, 1] using FFT-free cosine lattice interpolation."""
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
    return np.clip(acc / max(norm, 1e-6), 0.0, 1.0)


def _height_to_normal(height: np.ndarray, strength: float = 3.0) -> np.ndarray:
    """Tileable central-difference tangent-space normal map in [0, 1] RGB."""
    dx = (np.roll(height, -1, axis=1) - np.roll(height, 1, axis=1)) * 0.5 * strength
    dy = (np.roll(height, -1, axis=0) - np.roll(height, 1, axis=0)) * 0.5 * strength
    nx = -dx
    ny = dy  # OpenGL tangent-space +Y up
    nz = np.ones_like(height)
    inv_len = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
    rgb = np.stack([nx * inv_len * 0.5 + 0.5, ny * inv_len * 0.5 + 0.5, nz * inv_len * 0.5 + 0.5], axis=-1)
    return np.clip(rgb, 0.0, 1.0).astype(np.float32)


def _make_rubble_maps(res: int, seed: int, warm_tint: float = 0.0) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Authentic Valais irregular metamorphic schist/limestone rubble masonry (organic Voronoi fieldstones)."""
    rng = np.random.default_rng(seed)
    fine_n = _tile_fbm(res, 5, 8, seed + 11)
    med_n = _tile_fbm(res, 4, 4, seed + 23)
    macro_n = _tile_fbm(res, 3, 2, seed + 41)

    y_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[:, None]
    x_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[None, :]
    # Subtle organic edge wobble so stone boundaries feel hand-split
    yw = (y_n + (med_n - 0.5) * 0.024 + (fine_n - 0.5) * 0.010) % 1.0
    xw = (x_n + (med_n - 0.5) * 0.018 + (fine_n - 0.5) * 0.010) % 1.0

    # Anisotropic lattice (more rows than columns -> horizontally bedded Valais schist stones!)
    nx_g, ny_g = 9, 15
    pts_x = (np.arange(nx_g)[None, :] + rng.uniform(0.14, 0.86, (ny_g, nx_g))) / nx_g
    pts_y = (np.arange(ny_g)[:, None] + rng.uniform(0.16, 0.84, (ny_g, nx_g))) / ny_g
    # Scale metric distances so stones are ~1.6:1 wide:tall
    aspect_x = nx_g * 0.72
    aspect_y = ny_g * 1.0

    d1 = np.full((res, res), 1e9, dtype=np.float32)
    d2 = np.full((res, res), 1e9, dtype=np.float32)
    cid = np.zeros((res, res), dtype=np.int32)
    for oy in range(-1, 2):
        for ox in range(-1, 2):
            gx = np.floor(xw * nx_g).astype(np.int32) + ox
            gy = np.floor(yw * ny_g).astype(np.int32) + oy
            gxw = gx % nx_g
            gyw = gy % ny_g
            px = pts_x[gyw, gxw] + (gx - gxw) / nx_g
            py = pts_y[gyw, gxw] + (gy - gyw) / ny_g
            ddx = (xw - px) * aspect_x
            ddy = (yw - py) * aspect_y
            dist = np.sqrt(ddx * ddx + ddy * ddy)
            swap = dist < d1
            d2 = np.where(swap, d1, np.minimum(d2, dist))
            d1 = np.where(swap, dist, d1)
            cid = np.where(swap, gyw * nx_g + gxw, cid)

    edge = d2 - d1
    gap = 0.040 + 0.045 * fine_n
    stone = np.clip((edge - gap) / 0.115, 0.0, 1.0)
    prof = stone * stone * (3.0 - 2.0 * stone)
    mortar = 1.0 - prof

    # Strong stone-to-stone Valais schist variation: cool dark slate, warm ochre-tan, weathered mid-grey, rust flecks
    n_cells = nx_g * ny_g
    lut_v = rng.uniform(-0.10, 0.11, n_cells).astype(np.float32)
    lut_w = rng.uniform(-0.06, 0.07, n_cells).astype(np.float32)
    lut_h = rng.uniform(0.65, 1.00, n_cells).astype(np.float32)
    sv = lut_v[cid]
    sw = lut_w[cid]
    sh = lut_h[cid]

    # Realistic weathered Valere rubble stone tones (rough chipped rock grain, softer mortar contrast)
    base_r = 0.31 + warm_tint * 0.08 + sv + sw * 0.90 + (fine_n - 0.5) * 0.17 + (macro_n - 0.5) * 0.09
    base_g = 0.29 + warm_tint * 0.06 + sv + sw * 0.42 + (fine_n - 0.5) * 0.16 + (macro_n - 0.5) * 0.08
    base_b = 0.26 + warm_tint * 0.03 + sv - sw * 0.28 + (fine_n - 0.5) * 0.14 + (macro_n - 0.5) * 0.07

    # Warm-grey weathered lime mortar (blends naturally with fieldstones instead of stark grid lines)
    mor_r = 0.34 + warm_tint * 0.04 + (fine_n - 0.5) * 0.11
    mor_g = 0.31 + warm_tint * 0.03 + (fine_n - 0.5) * 0.10
    mor_b = 0.27 + warm_tint * 0.02 + (fine_n - 0.5) * 0.09

    lichen = np.clip((_tile_fbm(res, 4, 3, seed + 55) - 0.58) * 3.0, 0.0, 1.0)
    rgb = np.stack([
        base_r * prof + mor_r * mortar,
        base_g * prof + mor_g * mortar,
        base_b * prof + mor_b * mortar,
    ], axis=-1)
    # Soft authentic crevice AO right along stone edges
    crevice_ao = 1.0 - 0.20 * np.clip(mortar * prof * 3.8, 0.0, 1.0)
    rgb *= crevice_ao[..., None]
    # Olive-yellow alpine lichen & dark rainwater grime
    rgb[..., 0] = rgb[..., 0] * (1 - 0.22 * lichen) + 0.22 * (0.22 * lichen)
    rgb[..., 1] = rgb[..., 1] * (1 - 0.22 * lichen) + 0.24 * (0.22 * lichen)
    rgb[..., 2] = rgb[..., 2] * (1 - 0.22 * lichen) + 0.14 * (0.22 * lichen)
    rgb = np.clip(rgb, 0.04, 0.78).astype(np.float32)

    height = prof * sh * 0.58 + fine_n * 0.30 + med_n * 0.12
    rough = np.clip(0.76 + 0.18 * mortar + 0.08 * (1.0 - fine_n), 0.60, 0.98).astype(np.float32)
    normal = _height_to_normal(height, strength=7.2)
    return rgb, rough, normal


def _make_dressed_stone_maps(res: int, seed: int) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Dressed pale warm Valais limestone ashlar for quoins, voussoirs, coping, trim."""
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
    joint = np.clip(1.0 - np.minimum(np.minimum(rl, 1 - rl) / 0.035, np.minimum(cl, 1 - cl) / 0.025), 0.0, 1.0)
    lut = rng.uniform(-0.045, 0.045, 32).astype(np.float32)
    bv = lut[(ri * 5 + ci) % 32]
    # Dressed pale warm Valais limestone ashlar (weathered mid-tone, not blown white)
    rgb = np.stack([
        0.46 + bv + (fine_n - 0.5) * 0.08 + (med_n - 0.5) * 0.05,
        0.43 + bv + (fine_n - 0.5) * 0.08 + (med_n - 0.5) * 0.04,
        0.37 + bv + (fine_n - 0.5) * 0.07 + (med_n - 0.5) * 0.04,
    ], axis=-1)
    rgb *= (1.0 - 0.26 * joint)[..., None]
    rgb = np.clip(rgb, 0.06, 0.78).astype(np.float32)
    height = (1.0 - joint) * 0.6 + fine_n * 0.25 + med_n * 0.15
    rough = np.clip(0.72 + 0.16 * joint + 0.10 * (1.0 - fine_n), 0.55, 0.95).astype(np.float32)
    return rgb, rough, _height_to_normal(height, strength=4.0)


def _make_lauze_roof_maps(res: int, seed: int) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Authentic Valais lauze dark slate/mica-schist overlapping stone roof tiles."""
    rng = np.random.default_rng(seed)
    n_rows = 16
    fine_n = _tile_fbm(res, 5, 10, seed + 3)
    med_n = _tile_fbm(res, 4, 4, seed + 19)
    y_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[:, None]
    x_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[None, :]
    rf = (y_n * n_rows + (fine_n - 0.5) * 0.06) % n_rows
    ri = np.floor(rf).astype(np.int32)
    rl = rf - np.floor(rf)
    n_cols = 10
    row_off = rng.random(n_rows, dtype=np.float32)
    col_shift = np.take(row_off, ri)
    cf = ((x_n + col_shift + (fine_n - 0.5) * 0.01) % 1.0) * n_cols
    ci = np.floor(cf).astype(np.int32)
    cl = cf - np.floor(cf)

    # Tile overlap step: bright leading edge, dark shadow directly under previous row
    lip_shadow = np.clip((0.16 - rl) / 0.16, 0.0, 1.0)
    side_gap = np.clip((0.06 - np.minimum(cl, 1.0 - cl)) / 0.06, 0.0, 1.0)
    lut_v = rng.uniform(-0.07, 0.08, 256).astype(np.float32)
    lut_b = rng.uniform(-0.02, 0.03, 256).astype(np.float32)
    tid = (ri * 29 + ci * 17) % 256
    tv = lut_v[tid]
    tb = lut_b[tid]

    # Deep charcoal slate / dark mica-schist (sharp contrast against pale Valais stone walls!)
    moss = np.clip((med_n - 0.65) * 2.6, 0.0, 1.0) * (0.3 + 0.7 * lip_shadow)
    r = 0.115 + tv * 0.65 + (fine_n - 0.5) * 0.05
    g = 0.120 + tv * 0.65 + (fine_n - 0.5) * 0.05
    b = 0.135 + tv * 0.65 + tb + (fine_n - 0.5) * 0.05
    rgb = np.stack([r, g, b], axis=-1)
    rgb *= (1.0 - 0.56 * lip_shadow - 0.34 * side_gap)[..., None]
    rgb[..., 0] = rgb[..., 0] * (1 - 0.22 * moss) + 0.19 * (0.22 * moss)
    rgb[..., 1] = rgb[..., 1] * (1 - 0.22 * moss) + 0.21 * (0.22 * moss)
    rgb[..., 2] = rgb[..., 2] * (1 - 0.22 * moss) + 0.12 * (0.22 * moss)
    rgb = np.clip(rgb, 0.02, 0.48).astype(np.float32)

    height = rl * 0.68 + (1.0 - side_gap) * 0.20 + fine_n * 0.12
    # Mica-schist catches oblique sunlight nicely
    rough = np.clip(0.52 + 0.28 * lip_shadow + 0.14 * (1.0 - fine_n) + 0.12 * moss, 0.40, 0.92).astype(np.float32)
    return rgb, rough, _height_to_normal(height, strength=8.2)


def _make_timber_maps(res: int, seed: int, brightness: float = 1.0) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Aged alpine oak/larch plank siding for castle gates, eaves, shutters, louvers."""
    fine_n = _tile_fbm(res, 4, 8, seed + 2)
    streak_n = _tile_fbm(res, 4, 4, seed + 9)
    # Stretch noise vertically along plank grain
    x_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[None, :]
    grain = np.sin((x_n * 48.0 + streak_n * 3.0) * math.pi * 2.0) * 0.5 + 0.5
    planks = 8
    pf = x_n * planks
    pi = np.floor(pf).astype(np.int32)
    pl = pf - np.floor(pf)
    seam = np.clip((0.045 - np.minimum(pl, 1.0 - pl)) / 0.045, 0.0, 1.0)
    rng = np.random.default_rng(seed)
    pv = rng.uniform(-0.04, 0.04, planks).astype(np.float32)[pi]

    r = (0.25 + pv + (grain - 0.5) * 0.06 + (fine_n - 0.5) * 0.05) * brightness
    g = (0.16 + pv * 0.7 + (grain - 0.5) * 0.04 + (fine_n - 0.5) * 0.04) * brightness
    b = (0.10 + pv * 0.4 + (grain - 0.5) * 0.03 + (fine_n - 0.5) * 0.03) * brightness
    rgb = np.stack([r, g, b], axis=-1) * (1.0 - 0.52 * seam)[..., None]
    rgb = np.clip(rgb, 0.03, 0.78).astype(np.float32)
    height = (1.0 - seam) * 0.6 + grain * 0.22 + fine_n * 0.18
    rough = np.clip(0.68 + 0.16 * seam + 0.14 * (1.0 - grain), 0.50, 0.94).astype(np.float32)
    return rgb, rough, _height_to_normal(height, strength=4.5)


def _make_cobble_maps(res: int, seed: int) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Valere rounded river-stone cobblestones with mossy dark joints."""
    rng = np.random.default_rng(seed)
    n = 10
    fine_n = _tile_fbm(res, 4, 8, seed + 13)
    y_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[:, None]
    x_n = np.linspace(0, 1, res, endpoint=False, dtype=np.float32)[None, :]
    # Jittered Voronoi cobbles (tileable 3x3 wrap)
    pts_x = (np.arange(n)[None, :] + rng.uniform(0.18, 0.82, (n, n))) / n
    pts_y = (np.arange(n)[:, None] + rng.uniform(0.18, 0.82, (n, n))) / n
    d1 = np.full((res, res), 1e9, dtype=np.float32)
    d2 = np.full((res, res), 1e9, dtype=np.float32)
    cid = np.zeros((res, res), dtype=np.int32)
    for oy in range(-1, 2):
        for ox in range(-1, 2):
            gx = np.floor(x_n * n).astype(np.int32) + ox
            gy = np.floor(y_n * n).astype(np.int32) + oy
            gxw = gx % n
            gyw = gy % n
            px = pts_x[gyw, gxw] + (gx - gxw) / n
            py = pts_y[gyw, gxw] + (gy - gyw) / n
            dist = np.sqrt((x_n - px) ** 2 + (y_n - py) ** 2) * n
            swap1 = dist < d1
            d2 = np.where(swap1, d1, np.minimum(d2, dist))
            d1 = np.where(swap1, dist, d1)
            cid = np.where(swap1, gyw * n + gxw, cid)

    edge = d2 - d1
    stone = np.clip((edge - 0.08) / 0.14, 0.0, 1.0)
    dome = stone * stone * (3.0 - 2.0 * stone) * np.clip(1.0 - d1 * 0.55, 0.25, 1.0)
    lut_v = rng.uniform(-0.10, 0.10, n * n).astype(np.float32)
    lut_w = rng.uniform(-0.04, 0.06, n * n).astype(np.float32)
    cv = lut_v[cid]
    cw = lut_w[cid]
    sr = 0.42 + cv + cw + (fine_n - 0.5) * 0.08
    sg = 0.40 + cv + cw * 0.5 + (fine_n - 0.5) * 0.08
    sb = 0.37 + cv - cw * 0.4 + (fine_n - 0.5) * 0.07
    # Mossy earth joints
    jr, jg, jb = 0.20 + fine_n * 0.06, 0.22 + fine_n * 0.08, 0.15 + fine_n * 0.05
    rgb = np.stack([
        sr * stone + jr * (1 - stone),
        sg * stone + jg * (1 - stone),
        sb * stone + jb * (1 - stone),
    ], axis=-1)
    rgb = np.clip(rgb, 0.04, 0.90).astype(np.float32)
    rough = np.clip(0.58 + 0.34 * (1 - stone) + 0.10 * fine_n, 0.45, 0.96).astype(np.float32)
    return rgb, rough, _height_to_normal(dome * 0.8 + fine_n * 0.2, strength=6.5)


def _make_cliff_rock_maps(res: int, seed: int) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Fractured dark Valais schist rock with olive-gold alpine moss."""
    n1 = _tile_fbm(res, 5, 4, seed + 1)
    n2 = _tile_fbm(res, 5, 8, seed + 17)
    n3 = _tile_fbm(res, 3, 2, seed + 31)
    strata = np.sin((np.linspace(0, 1, res, endpoint=False)[:, None] * 14.0 + n1 * 4.5) * math.pi) * 0.5 + 0.5
    moss = np.clip((n3 - 0.56) * 2.8, 0.0, 1.0)
    r = 0.22 + (n2 - 0.5) * 0.12 + strata * 0.07
    g = 0.21 + (n2 - 0.5) * 0.11 + strata * 0.06
    b = 0.18 + (n2 - 0.5) * 0.09 + strata * 0.05
    rgb = np.stack([r, g, b], axis=-1)
    rgb[..., 0] = rgb[..., 0] * (1 - 0.45 * moss) + 0.24 * (0.45 * moss)
    rgb[..., 1] = rgb[..., 1] * (1 - 0.45 * moss) + 0.27 * (0.45 * moss)
    rgb[..., 2] = rgb[..., 2] * (1 - 0.45 * moss) + 0.14 * (0.45 * moss)
    rgb = np.clip(rgb, 0.04, 0.78).astype(np.float32)
    height = n1 * 0.5 + strata * 0.25 + n2 * 0.25
    rough = np.clip(0.80 + 0.14 * moss + 0.08 * (1.0 - n2), 0.65, 0.98).astype(np.float32)
    return rgb, rough, _height_to_normal(height, strength=7.0)


def _make_plaster_maps(res: int, seed: int, tint: tuple[float, float, float]) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Subtle troweled lime plaster (pale blush-cream window surrounds on Valere canon houses)."""
    f1 = _tile_fbm(res, 4, 6, seed)
    f2 = _tile_fbm(res, 3, 12, seed + 13)
    v = (f1 - 0.5) * 0.06 + (f2 - 0.5) * 0.03
    rgb = np.stack([tint[0] + v, tint[1] + v * 0.9, tint[2] + v * 0.85], axis=-1)
    rgb = np.clip(rgb, 0.05, 0.95).astype(np.float32)
    rough = np.clip(0.82 + 0.10 * (1.0 - f1), 0.72, 0.96).astype(np.float32)
    return rgb, rough, _height_to_normal(f1 * 0.6 + f2 * 0.4, strength=1.8)


def _make_blender_image(name: str, rgb_or_gray: np.ndarray, colorspace: str) -> bpy.types.Image:
    h, w = rgb_or_gray.shape[:2]
    img = bpy.data.images.get(name)
    if img is not None:
        bpy.data.images.remove(img)
    img = bpy.data.images.new(name=name, width=w, height=h, alpha=False, float_buffer=False)
    img.colorspace_settings.name = colorspace
    if rgb_or_gray.ndim == 2:
        rgba = np.ones((h, w, 4), dtype=np.float32)
        rgba[..., 0] = rgb_or_gray
        rgba[..., 1] = rgb_or_gray
        rgba[..., 2] = rgb_or_gray
    else:
        rgba = np.ones((h, w, 4), dtype=np.float32)
        rgba[..., :3] = rgb_or_gray
    img.pixels.foreach_set(rgba.ravel())
    img.pack()
    return img


def _build_textured_material(
    name: str,
    rgb: np.ndarray,
    rough: np.ndarray,
    normal: np.ndarray,
    metallic: float = 0.0,
    normal_strength: float = 1.0,
    uv_scale: float = 1.0,
) -> bpy.types.Material:
    mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    mat.use_backface_culling = True  # exports doubleSided: false
    nt = mat.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])

    # Base color
    im_col = _make_blender_image(f"{name}_albedo", rgb, "sRGB")
    t_col = nt.nodes.new("ShaderNodeTexImage")
    t_col.image = im_col
    nt.links.new(t_col.outputs["Color"], bsdf.inputs["Base Color"])

    # Metallic/Roughness packed RGB for glTF (R=AO 1.0, G=Roughness, B=Metallic)
    orm = np.ones((*rough.shape, 3), dtype=np.float32)
    orm[..., 1] = rough
    orm[..., 2] = metallic
    im_orm = _make_blender_image(f"{name}_orm", orm, "Non-Color")
    t_orm = nt.nodes.new("ShaderNodeTexImage")
    t_orm.image = im_orm
    sep = nt.nodes.new("ShaderNodeSeparateColor")
    nt.links.new(t_orm.outputs["Color"], sep.inputs["Color"])
    nt.links.new(sep.outputs["Green"], bsdf.inputs["Roughness"])
    nt.links.new(sep.outputs["Blue"], bsdf.inputs["Metallic"])

    # Normal map
    im_nrm = _make_blender_image(f"{name}_normal", normal, "Non-Color")
    t_nrm = nt.nodes.new("ShaderNodeTexImage")
    t_nrm.image = im_nrm
    nrm_node = nt.nodes.new("ShaderNodeNormalMap")
    nrm_node.inputs["Strength"].default_value = normal_strength
    nt.links.new(t_nrm.outputs["Color"], nrm_node.inputs["Color"])
    nt.links.new(nrm_node.outputs["Normal"], bsdf.inputs["Normal"])

    if abs(uv_scale - 1.0) > 1e-4:
        uv_n = nt.nodes.new("ShaderNodeTexCoord")
        mp = nt.nodes.new("ShaderNodeMapping")
        mp.inputs["Scale"].default_value = (uv_scale, uv_scale, 1.0)
        nt.links.new(uv_n.outputs["UV"], mp.inputs["Vector"])
        nt.links.new(mp.outputs["Vector"], t_col.inputs["Vector"])
        nt.links.new(mp.outputs["Vector"], t_orm.inputs["Vector"])
        nt.links.new(mp.outputs["Vector"], t_nrm.inputs["Vector"])
    return mat


def _build_flat_pbr_material(name: str, rgba: tuple[float, float, float, float], metallic: float, roughness: float, emission=None, blend: bool = False) -> bpy.types.Material:
    mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    mat.use_backface_culling = True
    bsdf = mat.node_tree.nodes["Principled BSDF"]
    bsdf.inputs["Base Color"].default_value = (rgba[0], rgba[1], rgba[2], 1.0)
    bsdf.inputs["Metallic"].default_value = metallic
    bsdf.inputs["Roughness"].default_value = roughness
    if blend or rgba[3] < 0.999:
        bsdf.inputs["Alpha"].default_value = rgba[3]
        if hasattr(mat, "blend_method"):
            mat.blend_method = "BLEND"
        if hasattr(mat, "surface_render_method"):
            mat.surface_render_method = "BLENDED"
    if emission is not None and "Emission Color" in bsdf.inputs:
        bsdf.inputs["Emission Color"].default_value = (*emission, 1.0)
        bsdf.inputs["Emission Strength"].default_value = 2.2
    return mat


def build_materials() -> dict[str, bpy.types.Material]:
    RES = 256
    RES_HERO = 384  # Higher-res organic rubble & lauze tiles; stays well below 4.5 MiB total
    print("[valere] Synthesizing seamless procedural Valais PBR textures...")
    mats: dict[str, bpy.types.Material] = {}
    mats["rubble_stone"] = _build_textured_material("rubble_stone", *_make_rubble_maps(RES_HERO, 101, warm_tint=0.0), metallic=0.02, normal_strength=1.25)
    mats["rubble_stone_alt"] = _build_textured_material("rubble_stone_alt", *_make_rubble_maps(RES_HERO, 202, warm_tint=0.60), metallic=0.02, normal_strength=1.15)
    mats["stone_trim"] = _build_textured_material("stone_trim", *_make_dressed_stone_maps(RES, 303), metallic=0.02, normal_strength=0.90)
    mats["plinth_stone"] = _build_textured_material("plinth_stone", *_make_rubble_maps(RES, 404, warm_tint=-0.35), metallic=0.02, normal_strength=1.25)
    mats["lauze_roof"] = _build_textured_material("lauze_roof", *_make_lauze_roof_maps(RES_HERO, 505), metallic=0.04, normal_strength=1.25)
    mats["timber_dark"] = _build_textured_material("timber_dark", *_make_timber_maps(RES, 606, brightness=0.72), metallic=0.0, normal_strength=0.95)
    mats["timber_warm"] = _build_textured_material("timber_warm", *_make_timber_maps(RES, 707, brightness=1.15), metallic=0.0, normal_strength=0.90)
    mats["cobble_apron"] = _build_textured_material("cobble_apron", *_make_cobble_maps(RES, 808), metallic=0.02, normal_strength=1.20)
    mats["cliff_rock"] = _build_textured_material("cliff_rock", *_make_cliff_rock_maps(RES, 909), metallic=0.01, normal_strength=1.30)
    mats["blush_plaster"] = _build_textured_material("blush_plaster", *_make_plaster_maps(RES, 1111, (0.48, 0.43, 0.39)), metallic=0.0, normal_strength=0.65)
    mats["metal_dark"] = _build_flat_pbr_material("metal_dark", (0.040, 0.042, 0.046, 1.0), metallic=0.86, roughness=0.40)
    mats["belfry_shadow"] = _build_flat_pbr_material("belfry_shadow", (0.015, 0.015, 0.018, 1.0), metallic=0.0, roughness=0.96)
    mats["window_glass"] = _build_flat_pbr_material("window_glass", (0.04, 0.06, 0.09, 0.52), metallic=0.14, roughness=0.08, blend=True)
    mats["lamp_glow"] = _build_flat_pbr_material("lamp_glow", (0.95, 0.78, 0.44, 1.0), metallic=0.0, roughness=0.25, emission=(1.0, 0.74, 0.32))
    mats["water_dark"] = _build_flat_pbr_material("water_dark", (0.04, 0.09, 0.11, 1.0), metallic=0.12, roughness=0.06)
    return mats


# ---------------------------------------------------------------------------
# Closed 2-Manifold Watertight Mesh Builder (glTF Y-up)
# ---------------------------------------------------------------------------

class WatertightBuilder:
    def __init__(self, name: str, mats: dict[str, bpy.types.Material]):
        self.name = name
        self.mats = mats
        self.mat_order: list[str] = []
        self.mat_map: dict[str, int] = {}
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")

    def mat_idx(self, mat_name: str) -> int:
        idx = self.mat_map.get(mat_name)
        if idx is None:
            idx = len(self.mat_order)
            self.mat_order.append(mat_name)
            self.mat_map[mat_name] = idx
        return idx

    def _assign_box_uv(self, face: bmesh.types.BMFace, uv_tile_m: float = 4.0):
        # Compute normal in glTF Y-up from Blender Z-up: (x, y, z) -> (x, z, -y)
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

    def add_prism(self, verts_gltf: list[tuple[float, float, float]], faces_idx: list[list[int]], mat_name: str, uv_tile_m: float = 4.0):
        """Add a closed convex/manifold shell, automatically enforcing outward winding."""
        mi = self.mat_idx(mat_name)
        bverts = [self.bm.verts.new(g2b(v)) for v in verts_gltf]
        # Compute signed volume (tetrahedra to centroid)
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
                created.append(f)
            except ValueError:
                pass
        if created:
            bmesh.ops.recalc_face_normals(self.bm, faces=created)
            for f in created:
                self._assign_box_uv(f, uv_tile_m)

    def add_box(self, x0, x1, y0, y1, z0, z1, mat_name: str, uv_tile_m: float = 4.0, xform=None):
        """Axis-aligned box in glTF coords, optionally transformed by fn(x,y,z)->(x,y,z)."""
        xa, xb = (x0, x1) if x0 <= x1 else (x1, x0)
        ya, yb = (y0, y1) if y0 <= y1 else (y1, y0)
        za, zb = (z0, z1) if z0 <= z1 else (z1, z0)
        pts = [
            (xa, ya, za), (xb, ya, za), (xb, ya, zb), (xa, ya, zb),
            (xa, yb, za), (xb, yb, za), (xb, yb, zb), (xa, yb, zb),
        ]
        if xform is not None:
            pts = [xform(p) for p in pts]
        faces = [
            [0, 3, 2, 1], [4, 5, 6, 7],
            [0, 1, 5, 4], [2, 3, 7, 6],
            [1, 2, 6, 5], [3, 0, 4, 7],
        ]
        self.add_prism(pts, faces, mat_name, uv_tile_m)

    def add_box_rot(self, cx, cy, cz, sx, sy, sz, yaw_deg: float, mat_name: str, uv_tile_m: float = 4.0, pitch_deg: float = 0.0):
        hx, hy, hz = sx * 0.5, sy * 0.5, sz * 0.5
        rp, ry = math.radians(pitch_deg), math.radians(yaw_deg)
        cp, sp = math.cos(rp), math.sin(rp)
        cyw, syw = math.cos(ry), math.sin(ry)
        def xf(p):
            x, y, z = p
            # pitch around local X
            y1, z1 = y * cp - z * sp, y * sp + z * cp
            # yaw around +Y
            x2, z2 = x * cyw + z1 * syw, -x * syw + z1 * cyw
            return (cx + x2, cy + y1, cz + z2)
        self.add_box(-hx, hx, -hy, hy, -hz, hz, mat_name, uv_tile_m, xform=xf)

    def add_cylinder(self, cx, y0, y1, cz, r_bot: float, r_top: float, segs: int, mat_name: str, uv_tile_m: float = 4.0, yaw_off_deg: float = 0.0, arc_span: tuple[float, float] | None = None):
        """Closed cylinder/frustum/polygon prism. If arc_span given, creates a closed wedge/apse sector."""
        if arc_span is None:
            pts = []
            for k in range(segs):
                a = math.radians(yaw_off_deg) + 2.0 * math.pi * k / segs
                pts.append((cx + math.cos(a) * r_bot, y0, cz + math.sin(a) * r_bot))
            for k in range(segs):
                a = math.radians(yaw_off_deg) + 2.0 * math.pi * k / segs
                pts.append((cx + math.cos(a) * r_top, y1, cz + math.sin(a) * r_top))
            faces = [list(range(segs - 1, -1, -1)), list(range(segs, 2 * segs))]
            for k in range(segs):
                kn = (k + 1) % segs
                faces.append([k, kn, segs + kn, segs + k])
            self.add_prism(pts, faces, mat_name, uv_tile_m)
        else:
            a0, a1 = math.radians(arc_span[0]), math.radians(arc_span[1])
            pts = [(cx, y0, cz)]
            for k in range(segs + 1):
                a = a0 + (a1 - a0) * k / segs
                pts.append((cx + math.cos(a) * r_bot, y0, cz + math.sin(a) * r_bot))
            top_c = len(pts)
            pts.append((cx, y1, cz))
            for k in range(segs + 1):
                a = a0 + (a1 - a0) * k / segs
                pts.append((cx + math.cos(a) * r_top, y1, cz + math.sin(a) * r_top))
            faces = []
            for k in range(segs):
                faces.append([0, k + 2, k + 1])
                faces.append([top_c, top_c + k + 1, top_c + k + 2])
                faces.append([k + 1, k + 2, top_c + k + 2, top_c + k + 1])
            faces.append([0, 1, top_c + 1, top_c])
            faces.append([0, top_c, top_c + segs + 1, segs + 1])
            self.add_prism(pts, faces, mat_name, uv_tile_m)

    def add_pyramid(self, cx, cz, hx, hz, y0, y_apex, mat_name: str, uv_tile_m: float = 3.0):
        pts = [
            (cx - hx, y0, cz - hz), (cx + hx, y0, cz - hz),
            (cx + hx, y0, cz + hz), (cx - hx, y0, cz + hz),
            (cx, y_apex, cz),
        ]
        faces = [
            [0, 3, 2, 1],
            [0, 1, 4], [1, 2, 4], [2, 3, 4], [3, 0, 4],
        ]
        self.add_prism(pts, faces, mat_name, uv_tile_m)

    def add_gable_roof(self, x0, x1, z0, z1, y_eave, y_ridge, thick: float, mat_name: str, uv_tile_m: float = 3.0, along_x: bool = True):
        """Closed thick pitched gable roof slab (zero thin single-sided faces!)."""
        if along_x:
            zc = 0.5 * (z0 + z1)
            pts = [
                (x0, y_eave, z0), (x1, y_eave, z0), (x1, y_ridge, zc), (x0, y_ridge, zc),
                (x0, y_eave - thick, z0), (x1, y_eave - thick, z0), (x1, y_ridge - thick, zc), (x0, y_ridge - thick, zc),
            ]
            faces = [[0, 1, 2, 3], [4, 7, 6, 5], [0, 4, 5, 1], [1, 5, 6, 2], [2, 6, 7, 3], [3, 7, 4, 0]]
            self.add_prism(pts, faces, mat_name, uv_tile_m)
            pts2 = [
                (x0, y_ridge, zc), (x1, y_ridge, zc), (x1, y_eave, z1), (x0, y_eave, z1),
                (x0, y_ridge - thick, zc), (x1, y_ridge - thick, zc), (x1, y_eave - thick, z1), (x0, y_eave - thick, z1),
            ]
            self.add_prism(pts2, faces, mat_name, uv_tile_m)
        else:
            xc = 0.5 * (x0 + x1)
            pts = [
                (x0, y_eave, z0), (xc, y_ridge, z0), (xc, y_ridge, z1), (x0, y_eave, z1),
                (x0, y_eave - thick, z0), (xc, y_ridge - thick, z0), (xc, y_ridge - thick, z1), (x0, y_eave - thick, z1),
            ]
            faces = [[0, 1, 2, 3], [4, 7, 6, 5], [0, 4, 5, 1], [1, 5, 6, 2], [2, 6, 7, 3], [3, 7, 4, 0]]
            self.add_prism(pts, faces, mat_name, uv_tile_m)
            pts2 = [
                (xc, y_ridge, z0), (x1, y_eave, z0), (x1, y_eave, z1), (xc, y_ridge, z1),
                (xc, y_ridge - thick, z0), (x1, y_eave - thick, z0), (x1, y_eave - thick, z1), (xc, y_ridge - thick, z1),
            ]
            self.add_prism(pts2, faces, mat_name, uv_tile_m)

    def add_gable_triangle(self, x_pos: float, z0: float, z1: float, y_base: float, y_peak: float, thick: float, mat_name: str, uv_tile_m: float = 4.0, normal_x_pos: bool = True):
        zc = 0.5 * (z0 + z1)
        xa, xb = (x_pos - thick, x_pos) if normal_x_pos else (x_pos, x_pos + thick)
        pts = [
            (xa, y_base, z0), (xa, y_base, z1), (xa, y_peak, zc),
            (xb, y_base, z0), (xb, y_base, z1), (xb, y_peak, zc),
        ]
        faces = [[0, 1, 2], [3, 5, 4], [0, 3, 4, 1], [1, 4, 5, 2], [2, 5, 3, 0]]
        self.add_prism(pts, faces, mat_name, uv_tile_m)

    def add_wall_seg(self, p0: tuple[float, float], p1: tuple[float, float], y0: float, y1: float, thick: float, mat_name: str, uv_tile_m: float = 4.2, coping: bool = False, merlons: bool = False):
        """Closed wall segment between 2D (x, z) points with optional coping & crenellated merlons."""
        dx, dz = p1[0] - p0[0], p1[1] - p0[1]
        length = math.hypot(dx, dz)
        if length < 0.2:
            return
        nx, nz = -dz / length * (thick * 0.5), dx / length * (thick * 0.5)
        pts = [
            (p0[0] + nx, y0, p0[1] + nz), (p1[0] + nx, y0, p1[1] + nz),
            (p1[0] - nx, y0, p1[1] - nz), (p0[0] - nx, y0, p0[1] - nz),
            (p0[0] + nx, y1, p0[1] + nz), (p1[0] + nx, y1, p1[1] + nz),
            (p1[0] - nx, y1, p1[1] - nz), (p0[0] - nx, y1, p0[1] - nz),
        ]
        faces = [[0, 3, 2, 1], [4, 5, 6, 7], [0, 1, 5, 4], [2, 3, 7, 6], [1, 2, 6, 5], [3, 0, 4, 7]]
        self.add_prism(pts, faces, mat_name, uv_tile_m)
        cx, cz = 0.5 * (p0[0] + p1[0]), 0.5 * (p0[1] + p1[1])
        yaw_deg = math.degrees(math.atan2(-dz, dx))
        if coping:
            self.add_box_rot(cx, y1 + 0.14, cz, length + 0.08, 0.28, thick + 0.22, yaw_deg, "stone_trim", 2.5)
        if merlons:
            # Battlement merlons spaced cleanly ~2.6m pitch, 1.45m wide x 1.35m high
            step = 2.65
            count = max(1, int(length // step))
            if count >= 1:
                for i in range(count):
                    t = (i + 0.5) / count
                    mx = p0[0] + dx * t
                    mz = p0[1] + dz * t
                    mw = min(1.55, (length / count) * 0.58)
                    mh = 1.35
                    self.add_box_rot(mx, y1 + mh * 0.5, mz, mw, mh, thick * 0.96, yaw_deg, mat_name, 3.6)
                    self.add_box_rot(mx, y1 + mh + 0.11, mz, mw + 0.16, 0.22, thick * 0.96 + 0.18, yaw_deg, "stone_trim", 2.2)

    def add_arched_window(self, cx, cy, cz, w, h, depth, yaw_deg: float, glass_mat="window_glass", frame_mat="stone_trim", blush_surround: bool = False):
        """Deeply recessed Valais limestone embrasure with dark interior backing, stone sill, lintel & mullions."""
        # Dark recessed interior backing cavity (prevents bright white cutout look from any angle)
        bx, by, bz = rot_y_gltf((0, 0, depth * 0.14), yaw_deg)
        self.add_box_rot(cx + bx, cy + by, cz + bz, w * 0.96, h * 0.96, 0.10, yaw_deg, "belfry_shadow", 1.0)
        # Translucent untextured glass pane recessed inside stone reveal
        gx, gy, gz = rot_y_gltf((0, 0, depth * 0.34), yaw_deg)
        self.add_box_rot(cx + gx, cy + gy, cz + gz, w * 0.94, h * 0.94, 0.06, yaw_deg, glass_mat, 1.0)
        if blush_surround:
            # Chamfered dark-timber mullion/transom recessed cleanly inside stone reveal
            mx, my, mz = rot_y_gltf((0, 0, depth * 0.42), yaw_deg)
            self.add_box_rot(cx + mx, cy + my, cz + mz, 0.09, h * 0.96, 0.07, yaw_deg, "timber_dark", 1.5)
            self.add_box_rot(cx + mx, cy + my + h * 0.12, cz + mz, w * 0.96, 0.08, 0.07, yaw_deg, "timber_dark", 1.5)
            # Weathered limestone jambs projecting proud for real shadow depth
            for sgn in (-1.0, 1.0):
                jx, jy, jz = rot_y_gltf((sgn * (w * 0.5 + 0.13), 0, depth * 0.62), yaw_deg)
                self.add_box_rot(cx + jx, cy + jy, cz + jz, 0.26, h + 0.04, depth * 0.98, yaw_deg, frame_mat, 2.2)
            # Projecting sloped stone sill with drip ledge
            sx, sy, sz = rot_y_gltf((0, -h * 0.5 - 0.11, depth * 0.78), yaw_deg)
            self.add_box_rot(cx + sx, cy + sy, cz + sz, w + 0.64, 0.22, depth * 1.32, yaw_deg, frame_mat, 2.0)
            # Heavy dressed limestone lintel hood + keystone block
            lx, ly, lz = rot_y_gltf((0, h * 0.5 + 0.14, depth * 0.72), yaw_deg)
            self.add_box_rot(cx + lx, cy + ly, cz + lz, w + 0.56, 0.28, depth * 1.18, yaw_deg, frame_mat, 2.0)
            kx, ky, kz = rot_y_gltf((0, h * 0.5 + 0.20, depth * 0.80), yaw_deg)
            self.add_box_rot(cx + kx, cy + ky, cz + kz, 0.24, 0.36, depth * 1.18, yaw_deg, frame_mat, 2.0)
            # Recessed timber corbel/shutter brackets under sill for medieval Valais character
            for sgn in (-1.0, 1.0):
                cx_s, cy_s, cz_s = rot_y_gltf((sgn * (w * 0.42), -h * 0.5 - 0.28, depth * 0.56), yaw_deg)
                self.add_box_rot(cx + cx_s, cy + cy_s, cz + cz_s, 0.18, 0.18, depth * 0.86, yaw_deg, "stone_trim", 2.0)
        else:
            # Stone surround jambs + sill + arched lintel + recessed dark glass
            for sgn in (-1.0, 1.0):
                jx, jy, jz = rot_y_gltf((sgn * (w * 0.5 + 0.12), 0, depth * 0.56), yaw_deg)
                self.add_box_rot(cx + jx, cy + jy, cz + jz, 0.24, h, depth * 0.96, yaw_deg, frame_mat, 2.2)
            sx, sy, sz = rot_y_gltf((0, -h * 0.5 - 0.10, depth * 0.72), yaw_deg)
            self.add_box_rot(cx + sx, cy + sy, cz + sz, w + 0.58, 0.20, depth * 1.28, yaw_deg, frame_mat, 2.0)
            ax, ay, az = rot_y_gltf((0, h * 0.5 + 0.14, depth * 0.62), yaw_deg)
            self.add_box_rot(cx + ax, cy + ay, cz + az, w + 0.44, 0.28, depth * 1.08, yaw_deg, frame_mat, 2.0)
            ax2, ay2, az2 = rot_y_gltf((0, h * 0.5 + 0.36, depth * 0.56), yaw_deg)
            self.add_box_rot(cx + ax2, cy + ay2, cz + az2, w * 0.72, 0.22, depth * 0.96, yaw_deg, frame_mat, 2.0)

    def add_crag_boulder(self, cx, cy, cz, rx, ry, rz, seed: int, mat_name: str = "cliff_rock"):
        """Faceted mossy schist outcrop boulder (closed manifold icosphere)."""
        rng = np.random.default_rng(seed)
        tmp = bmesh.new()
        bmesh.ops.create_icosphere(tmp, subdivisions=2, radius=1.0)
        for v in tmp.verts:
            d = rng.uniform(0.76, 1.18)
            v.co = g2b((cx + v.co.x * rx * d, cy + v.co.y * ry * d * 0.85, cz + v.co.z * rz * d))
        # Copy into main bm
        mi = self.mat_idx(mat_name)
        vmap = {v: self.bm.verts.new(v.co) for v in tmp.verts}
        created = []
        for f in tmp.faces:
            try:
                nf = self.bm.faces.new([vmap[v] for v in f.verts])
                nf.material_index = mi
                created.append(nf)
            except ValueError:
                pass
        tmp.free()
        if created:
            bmesh.ops.recalc_face_normals(self.bm, faces=created)
            for f in created:
                self._assign_box_uv(f, 3.8)

    def finalize_and_verify(self) -> bpy.types.Object:
        bmesh.ops.triangulate(self.bm, faces=self.bm.faces)
        # Do NOT remove_doubles across separate closed shells: touching boxes/slabs would
        # weld into shared internal edges (non_manifold > 0). Each prism is authored watertight.
        self.bm.edges.ensure_lookup_table()
        self.bm.faces.ensure_lookup_table()
        open_edges = sum(1 for e in self.bm.edges if len(e.link_faces) == 1)
        non_man = sum(1 for e in self.bm.edges if len(e.link_faces) > 2)
        deg_tris = sum(1 for f in self.bm.faces if f.calc_area() < 1e-8)
        n_tris = len(self.bm.faces)
        print(f"  [verify] {self.name:28s}: tris={n_tris:5d}, open={open_edges}, non_manifold={non_man}, deg={deg_tris}")
        assert open_edges == 0 and non_man == 0, f"{self.name} not watertight! open={open_edges}, nm={non_man}"

        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for mn in self.mat_order:
            mesh.materials.append(self.mats[mn])
        for poly in mesh.polygons:
            poly.use_smooth = False
        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.scene.collection.objects.link(obj)
        return obj


# ---------------------------------------------------------------------------
# 1. Basilique de Valere Church + Octagonal Choir Lantern + South Bastion
#    Anchor: (144.0, 131.0, -216.5), yaw_deg = +27.5
# ---------------------------------------------------------------------------

def build_basilica_church(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    b = WatertightBuilder("valere_basilica_church", mats)

    # Deep rubble cliff foundation plinth (-20m to +1m) seats rock-solidly into Valere crag
    b.add_box(-21.5, 19.5, -20.0, 1.5, -7.8, 8.8, "plinth_stone", 4.5)
    # Stepped rock buttress terrace beneath east apse & south wall
    b.add_cylinder(15.5, -20.0, 3.0, 0.2, 8.4, 7.6, 12, "plinth_stone", 4.5)
    b.add_box(-22.5, 18.0, -20.0, 5.2, 5.8, 10.6, "rubble_stone", 4.4)

    # Main 3-aisled Romanesque-Gothic Nave (local x in [-20, +13.5], z in [-6.8, +6.8])
    b.add_box(-20.0, 13.5, 0.5, 14.5, -5.2, 5.2, "rubble_stone", 4.2)  # Clerestory central nave (top Y=145.5m)
    b.add_box(-20.0, 13.5, 0.5, 9.4, -7.4, -5.0, "rubble_stone", 4.0)  # North side aisle
    b.add_box(-20.0, 13.5, 0.5, 9.4, 5.0, 7.4, "rubble_stone", 4.0)    # South side aisle

    # West gable wall (facing Sion courtyard)
    b.add_gable_triangle(-20.0, -5.2, 5.2, 14.5, 21.8, 0.9, "rubble_stone", 4.0, normal_x_pos=True)
    # Main steep pitched Valais lauze slate nave roof (ridge Y = 152.8m matching swisstopo 152-154!)
    b.add_gable_roof(-21.1, 14.2, -5.9, 5.9, 14.3, 21.9, 0.55, "lauze_roof", 3.2, along_x=True)
    # Roof ridge cresting stones
    b.add_box(-21.1, 14.2, 21.75, 22.15, -0.32, 0.32, "stone_trim", 2.0)

    # Side-aisle dark lauze lean-to roofs
    for sgn in (-1.0, 1.0):
        za, zb = (5.0, 8.0) if sgn > 0 else (-8.0, -5.0)
        ya, yb = (10.6, 8.9)
        pts = [
            (-20.4, ya, sgn * 5.0), (13.6, ya, sgn * 5.0),
            (13.6, yb, sgn * 8.1), (-20.4, yb, sgn * 8.1),
            (-20.4, ya - 0.38, sgn * 5.0), (13.6, ya - 0.38, sgn * 5.0),
            (13.6, yb - 0.38, sgn * 8.1), (-20.4, yb - 0.38, sgn * 8.1),
        ]
        faces = [[0, 1, 2, 3], [4, 7, 6, 5], [0, 4, 5, 1], [1, 5, 6, 2], [2, 6, 7, 3], [3, 7, 4, 0]]
        b.add_prism(pts, faces, "lauze_roof", 3.0)

    # Exposed timber rafter tails under nave eaves
    for xi in np.arange(-19.5, 13.8, 1.65):
        for sgn in (-1.0, 1.0):
            b.add_box(xi - 0.10, xi + 0.10, 13.95, 14.32, sgn * 5.15, sgn * 5.85, "timber_dark", 1.8)

    # Romanesque projecting buttresses + arched clerestory lancets along both sides
    for xi in np.linspace(-16.5, 10.5, 5):
        for sgn in (-1.0, 1.0):
            # Buttress pier
            b.add_box(xi - 0.55, xi + 0.55, 0.5, 9.2, sgn * 7.2, sgn * 8.15, "stone_trim", 3.2)
            # Sloped cap
            b.add_box(xi - 0.60, xi + 0.60, 9.1, 9.45, sgn * 7.15, sgn * 8.22, "stone_trim", 2.0)
            # Clerestory arched lancet window between buttresses
            if xi < 10.0:
                wx = xi + 3.35
                b.add_arched_window(wx, 12.1, sgn * 5.25, 1.05, 2.35, 0.32, 0.0 if sgn > 0 else 180.0)
                # Lower aisle slit window
                b.add_arched_window(wx, 6.2, sgn * 7.45, 0.72, 1.65, 0.28, 0.0 if sgn > 0 else 180.0)

    # West entrance portal (recessed round limestone arch + oak double door + rose oculus)
    b.add_box(-20.65, -19.8, 1.0, 6.2, -2.5, 2.5, "stone_trim", 2.6)
    b.add_box(-20.52, -19.95, 1.0, 4.9, -1.55, 1.55, "timber_dark", 2.2)
    b.add_box(-20.68, -20.50, 2.9, 3.05, -1.5, 1.5, "metal_dark", 1.0)
    b.add_arched_window(-20.12, 10.4, 0.0, 1.6, 3.0, 0.38, -90.0, glass_mat="belfry_shadow")
    # Circular stone rose oculus on west gable with dark glass & cross tracery
    b.add_box(-20.32, -19.95, 15.2, 18.0, -1.4, 1.4, "stone_trim", 2.0)
    b.add_box(-20.38, -20.12, 15.6, 17.6, -1.0, 1.0, "belfry_shadow", 1.0)
    b.add_box(-20.42, -20.22, 16.52, 16.68, -1.0, 1.0, "stone_trim", 1.5)
    b.add_box(-20.42, -20.22, 15.6, 17.6, -0.08, 0.08, "stone_trim", 1.5)

    # ---- ICONIC EAST END (matches basilique_de_valere_daylight.jpg!) ----
    # Semicircular Romanesque Stone Apse drum at local x=+14.0, z=0.0
    b.add_cylinder(13.8, -1.0, 13.8, 0.0, 5.45, 5.45, 16, "rubble_stone", 4.0)
    # Apse stone cornice + Lombard corbel band
    b.add_cylinder(13.8, 13.65, 14.15, 0.0, 5.75, 5.75, 16, "stone_trim", 2.6)
    for k in range(16):
        ang = 2.0 * math.pi * k / 16.0
        cx_c = 13.8 + math.cos(ang) * 5.62
        cz_c = math.sin(ang) * 5.62
        b.add_box_rot(cx_c, 13.45, cz_c, 0.36, 0.42, 0.36, math.degrees(-ang), "stone_trim", 1.8)
    # Conical low stone/lauze apse skirt cap under octagonal tower
    b.add_cylinder(13.8, 14.15, 15.75, 0.0, 5.82, 4.95, 16, "lauze_roof", 2.8)
    # Apse lower radiating buttresses + lancet windows
    for deg in (-65, -25, 25, 65):
        ar = math.radians(deg)
        bx, bz = 13.8 + math.cos(ar) * 5.4, math.sin(ar) * 5.4
        b.add_arched_window(bx, 10.6, bz, 0.85, 2.5, 0.34, 90.0 - deg)
    for deg in (-45, 0, 45):
        ar = math.radians(deg)
        bx, bz = 13.8 + math.cos(ar) * 5.8, math.sin(ar) * 5.8
        b.add_box_rot(bx, 4.2, bz, 1.3, 9.6, 0.95, -deg, "stone_trim", 3.2)

    # ICONIC OCTAGONAL CRENELLATED CHOIR TOWER / LANTERN (crowns the apse!)
    oct_x, oct_z, oct_r = 13.4, 0.0, 5.05
    b.add_cylinder(oct_x, 14.2, 23.0, oct_z, oct_r, oct_r * 0.98, 8, "rubble_stone_alt", 3.8, yaw_off_deg=22.5)
    # Dressed stringcourse band around octagon
    b.add_cylinder(oct_x, 18.0, 18.35, oct_z, oct_r + 0.16, oct_r + 0.16, 8, "stone_trim", 2.4, yaw_off_deg=22.5)
    # Recessed roof slab inside octagon parapet
    b.add_cylinder(oct_x, 22.8, 23.45, oct_z, oct_r * 0.84, oct_r * 0.84, 8, "lauze_roof", 2.6, yaw_off_deg=22.5)
    # Crown merlons + lancet windows on all 8 faces of the octagonal tower!
    for k in range(8):
        ang_deg = 22.5 + k * 45.0
        # Face midpoint normal at ang_deg + 22.5
        fn_deg = ang_deg + 22.5
        fr = math.radians(fn_deg)
        dist = oct_r * math.cos(math.radians(22.5))
        fx = oct_x + math.cos(fr) * dist
        fz = oct_z + math.sin(fr) * dist
        yaw_f = 90.0 - fn_deg
        # Lancet window on upper face
        b.add_arched_window(fx, 19.9, fz, 0.82, 2.25, 0.30, yaw_f)
        # Crenellation merlon centered on face + corner merlon
        mx = oct_x + math.cos(fr) * (dist - 0.32)
        mz = oct_z + math.sin(fr) * (dist - 0.32)
        b.add_box_rot(mx, 23.85, mz, 1.55, 1.75, 0.72, yaw_f, "rubble_stone_alt", 3.0)
        b.add_box_rot(mx, 24.80, mz, 1.68, 0.22, 0.84, yaw_f, "stone_trim", 2.0)

    # Fortified Crenellated South-East Bastion Wing flanking the apse (LEFT side of reference photo!)
    b.add_box(8.5, 15.8, -14.0, 15.2, 5.2, 10.6, "rubble_stone", 4.0)
    b.add_wall_seg((8.5, 10.4), (15.8, 10.4), 15.0, 15.3, 0.88, "rubble_stone", 3.6, merlons=True)
    b.add_wall_seg((15.5, 10.4), (15.5, 4.8), 15.0, 16.5, 0.92, "rubble_stone", 3.6, merlons=True)
    # Corner tall crenellated bastion pier (iconic left silhouette in daylight photo!)
    b.add_box(13.2, 16.4, 15.0, 21.6, 7.6, 10.8, "rubble_stone", 3.8)
    for ox, oz in ((13.7, 10.3), (15.9, 10.3), (15.9, 8.1)):
        b.add_box(ox - 0.55, ox + 0.55, 21.5, 23.1, oz - 0.55, oz + 0.55, "rubble_stone", 3.0)
        b.add_box(ox - 0.62, ox + 0.62, 23.1, 23.32, oz - 0.62, oz + 0.62, "stone_trim", 2.0)
    # Arrow slits on fortified south wing (matte dark cavities)
    for y_s in (11.5, 16.5, 19.2):
        b.add_box(16.35, 16.55, y_s, y_s + 1.15, 9.0, 9.28, "belfry_shadow", 1.0)
    b.add_box(14.5, 15.1, 17.8, 19.2, 10.75, 10.95, "belfry_shadow", 1.0)

    # Corner stone quoins on fortified south wing
    for yq in np.arange(5.0, 21.0, 1.4):
        b.add_box(15.95, 16.48, yq, yq + 0.68, 10.25, 10.88, "stone_trim", 2.2)

    return b.finalize_and_verify()


# ---------------------------------------------------------------------------
# 2. Square Romanesque Bell Tower (Befroi / Donjon) + Cross Weathervane
#    Anchor: (154.0, 132.5, -229.0), yaw_deg = +27.5
# ---------------------------------------------------------------------------

def build_bell_tower(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    b = WatertightBuilder("valere_bell_tower", mats)
    hw = 5.15  # 10.3m x 10.3m massive square donjon

    # Deep foundation skirt (-20m to 0m) seats solidly into north ridge rock
    b.add_box(-hw - 0.3, hw + 0.3, -20.0, 1.2, -hw - 0.3, hw + 0.3, "plinth_stone", 4.6)
    # Main tower masonry shaft (eaves at local y = +25.4 => world Y = 157.9m!)
    b.add_box(-hw, hw, 0.8, 25.4, -hw, hw, "rubble_stone", 4.2)

    # Dressed limestone corner quoins running up the entire shaft
    for yq in np.arange(2.0, 24.8, 1.35):
        ql = 0.72 if int(yq) % 2 == 0 else 0.48
        for sx in (-1.0, 1.0):
            for sz in (-1.0, 1.0):
                b.add_box(
                    sx * hw - (ql if sx > 0 else 0.06), sx * hw + (0.06 if sx > 0 else ql),
                    yq, yq + 0.66,
                    sz * hw - (0.48 if sz > 0 else 0.06), sz * hw + (0.06 if sz > 0 else 0.48),
                    "stone_trim", 2.4,
                )

    # Horizontal Romanesque stringcourses
    for ys in (11.2, 16.4, 21.8):
        b.add_box(-hw - 0.22, hw + 0.22, ys, ys + 0.36, -hw - 0.22, hw + 0.22, "stone_trim", 2.6)

    # All 4 faces: Twin arched bifora belfry openings inside blind Lombard arches + 4 dark vent slits!
    for face_idx in range(4):
        yaw = face_idx * 90.0
        # Pair of recessed twin-arched bifora belfry openings (y = 17.6..21.0)
        for pair_sgn in (-1.0, 1.0):
            px, _, pz = rot_y_gltf((pair_sgn * 2.15, 0.0, hw + 0.08), yaw)
            # Outer Lombard round-arched hood (multi-segment stone voussoirs)
            b.add_box_rot(px, 21.18, pz, 2.95, 0.30, 0.36, yaw, "stone_trim", 2.0)
            b.add_box_rot(px, 21.48, pz, 2.25, 0.24, 0.34, yaw, "stone_trim", 2.0)
            b.add_box_rot(px, 21.70, pz, 1.45, 0.20, 0.32, yaw, "stone_trim", 2.0)
            # Deep dark shadow backing (NOT shiny glass!)
            b.add_box_rot(px, 19.1, pz, 2.55, 3.65, 0.22, yaw, "belfry_shadow", 1.0)
            # Central colonnette dividing twin openings + capital
            mx, _, mz = rot_y_gltf((pair_sgn * 2.15, 0.0, hw + 0.16), yaw)
            b.add_box_rot(mx, 19.0, mz, 0.28, 3.40, 0.30, yaw, "stone_trim", 1.8)
            b.add_box_rot(mx, 20.68, mz, 0.44, 0.24, 0.36, yaw, "stone_trim", 1.8)
            # Outer jamb pilasters
            for j_sgn in (-1.0, 1.0):
                jx, _, jz = rot_y_gltf((pair_sgn * 2.15 + j_sgn * 1.32, 0.0, hw + 0.16), yaw)
                b.add_box_rot(jx, 19.1, jz, 0.30, 3.70, 0.30, yaw, "stone_trim", 1.8)
            # Horizontal dark-recessed wooden louver slats (deeper shadow contrast matching photo!)
            for yl in (18.0, 18.65, 19.3, 19.95, 20.48):
                b.add_box_rot(mx, yl, mz, 2.38, 0.11, 0.08, yaw, "belfry_shadow", 1.5)
            # Sill ledge
            b.add_box_rot(mx, 17.22, mz, 3.05, 0.26, 0.42, yaw, "stone_trim", 2.0)

        # Signature top row of 4 dark rectangular vent openings right under the eaves (y = 23.0..24.1!)
        for v_i in range(4):
            vx_l = -3.3 + v_i * 2.2
            vx, _, vz = rot_y_gltf((vx_l, 0.0, hw + 0.06), yaw)
            b.add_box_rot(vx, 23.55, vz, 1.22, 1.04, 0.24, yaw, "belfry_shadow", 1.0)

        # Lower narrow defensive arrow slits
        for ys in (7.5, 13.5):
            sx, _, sz = rot_y_gltf((0.0, 0.0, hw + 0.08), yaw)
            b.add_box_rot(sx, ys, sz, 0.38, 1.48, 0.22, yaw, "belfry_shadow", 1.0)
            b.add_box_rot(sx, ys, sz, 0.68, 1.65, 0.12, yaw, "stone_trim", 2.0)

    # Dark overhanging timber eaves cornice
    b.add_box(-hw - 0.68, hw + 0.68, 25.25, 25.65, -hw - 0.68, hw + 0.68, "timber_dark", 2.8)
    # Low-pitched pyramidal dark Valais lauze slate hipped roof (apex Y = 162.4m!)
    b.add_pyramid(0.0, 0.0, hw + 0.85, hw + 0.85, 25.55, 29.85, "lauze_roof", 3.0)
    # Lead/stone hip finial cap
    b.add_cylinder(0.0, 29.65, 30.25, 0.0, 0.55, 0.18, 8, "metal_dark", 1.5)

    # Ornate wrought-iron cross + weathervane finial (matches reference photo skyline!)
    b.add_cylinder(0.0, 30.15, 34.4, 0.0, 0.10, 0.06, 8, "metal_dark", 1.2)
    b.add_box(-1.15, 1.15, 32.85, 33.03, -0.06, 0.06, "metal_dark", 1.2)
    # Crossbar fleur/scroll tips
    for sx in (-1.20, 1.20):
        b.add_box(sx - 0.10, sx + 0.10, 32.72, 33.16, -0.08, 0.08, "metal_dark", 1.0)
    b.add_cylinder(0.0, 31.35, 31.85, 0.0, 0.28, 0.28, 8, "metal_dark", 1.0)  # orb
    b.add_box(0.05, 0.85, 33.75, 34.08, -0.03, 0.03, "metal_dark", 1.0)  # weathervane pennant

    return b.finalize_and_verify()


# ---------------------------------------------------------------------------
# 3. Complete Outer Crenellated Curtain Wall & Bastions + East Watchtower
#    Anchor: (118.0, 122.0, -214.0), yaw_deg = 0.0 (world-aligned local offset!)
# ---------------------------------------------------------------------------

def build_curtain_bastion(mats: dict[str, bpy.types.Material], hm: SionHeightmap) -> bpy.types.Object:
    AX, AY, AZ = 118.0, 122.0, -214.0
    b = WatertightBuilder("valere_curtain_bastion", mats)

    def loc(wx: float, wy: float, wz: float) -> tuple[float, float, float]:
        return (wx - AX, wy - AY, wz - AZ)

    def curtain_run(pts_xz: list[tuple[float, float]], wall_h: float = 6.2, thick: float = 1.65, merlons: bool = True, skirt: float = 14.0):
        for i in range(len(pts_xz) - 1):
            p0, p1 = pts_xz[i], pts_xz[i + 1]
            g0, g1 = hm.sample(*p0), hm.sample(*p1)
            # Step top gracefully to follow ridge contours
            y_top = max(g0, g1) + wall_h
            y_bot = min(g0, g1) - skirt
            b.add_wall_seg(
                (p0[0] - AX, p0[1] - AZ), (p1[0] - AX, p1[1] - AZ),
                y_bot - AY, y_top - AY, thick, "rubble_stone", 4.5,
                coping=not merlons, merlons=merlons,
            )
            # Courtyard wall-walk ledge on inner edge + chamfered stone corbels / timber machicolation brackets
            b.add_wall_seg(
                (p0[0] - AX, p0[1] - AZ), (p1[0] - AX, p1[1] - AZ),
                y_top - AY - 2.3, y_top - AY - 1.55, thick + 0.95, "plinth_stone", 4.0,
            )
            seg_len = math.hypot(p1[0] - p0[0], p1[1] - p0[1])
            yaw = math.degrees(math.atan2(-(p1[1] - p0[1]), p1[0] - p0[0]))
            dx_n, dz_n = (p1[0] - p0[0]) / max(seg_len, 1e-4), (p1[1] - p0[1]) / max(seg_len, 1e-4)
            # Continuous dressed stone coping ledge along outer face under merlons
            mx_c = 0.5 * (p0[0] + p1[0]) - AX
            mz_c = 0.5 * (p0[1] + p1[1]) - AZ
            b.add_box_rot(mx_c, y_top - AY - 0.14, mz_c, seg_len + 0.12, 0.28, thick + 0.34, yaw, "stone_trim", 2.6)
            # Chamfered stone corbels + weathered timber machicolation brackets under the parapet overhang
            n_corb = max(2, int(seg_len // 2.4))
            for ci in range(n_corb):
                t_c = (ci + 0.5) / n_corb
                cx_w = p0[0] + (p1[0] - p0[0]) * t_c - AX
                cz_w = p0[1] + (p1[1] - p0[1]) * t_c - AZ
                b.add_box_rot(cx_w, y_top - AY - 0.52, cz_w, 0.34, 0.50, thick + 0.48, yaw, "stone_trim", 2.0)
                b.add_box_rot(cx_w, y_top - AY - 0.86, cz_w, 0.26, 0.28, thick + 0.28, yaw, "timber_dark", 1.8)
            # Occasional exterior buttress spur gripping cliff rock with sloped weather-cap
            if seg_len > 9.0:
                b.add_box_rot(mx_c, (y_bot + y_top) * 0.5 - AY - 2.2, mz_c, 1.55, (y_top - y_bot) - 3.6, thick + 1.32, yaw, "plinth_stone", 4.0)
                b.add_box_rot(mx_c, y_top - AY - 4.0, mz_c, 1.68, 0.32, thick + 1.44, yaw, "stone_trim", 2.2)
            # Recessed arrow-slit embrasure on exterior face of tall wall segments
            if seg_len > 7.5 and (y_top - max(g0, g1)) > 4.6:
                nx_o, nz_o = -dz_n, dx_n
                for sgn_s in (-1.0, 1.0):
                    sx_w = mx_c + nx_o * sgn_s * (thick * 0.5 + 0.03)
                    sz_w = mz_c + nz_o * sgn_s * (thick * 0.5 + 0.03)
                    slit_y = y_top - AY - 2.95
                    b.add_box_rot(sx_w, slit_y, sz_w, 0.24, 1.15, 0.14, yaw, "belfry_shadow", 1.0)
                    for j_off in (-0.22, 0.22):
                        jx = sx_w + dx_n * j_off
                        jz = sz_w + dz_n * j_off
                        b.add_box_rot(jx, slit_y, jz, 0.20, 1.32, 0.22, yaw, "stone_trim", 2.0)
                    b.add_box_rot(sx_w, slit_y - 0.68, sz_w, 0.68, 0.18, 0.28, yaw, "stone_trim", 2.0)
                    b.add_box_rot(sx_w, slit_y + 0.68, sz_w, 0.68, 0.20, 0.26, yaw, "stone_trim", 2.0)

    # South sheer cliff curtain wall (SW bastion -> below basilica -> east apse)
    curtain_run([
        (81.5, -198.5), (95.5, -187.5), (112.0, -181.5),
        (132.0, -186.0), (150.0, -195.5), (163.5, -209.5), (168.5, -221.0),
    ], wall_h=6.8, thick=1.75, merlons=True, skirt=16.0)

    # West bastion loop overlooking Sion city (geotag_basilique_de_valere at 95.66, -198.52!)
    west_loop = [
        (81.5, -198.5), (65.0, -206.5), (47.5, -214.0),
        (46.5, -226.5), (63.5, -239.5), (84.0, -251.5),
    ]
    curtain_run(west_loop, wall_h=5.8, thick=1.60, merlons=True, skirt=18.0)

    # Solid dressed-stone junction piers at every bend of the west bastion loop (closes wall seams cleanly!)
    for px, pz in west_loop[1:-1]:
        py = hm.sample(px, pz)
        r_pier = 1.65 if (abs(px - 63.5) < 1.0) else 1.38
        b.add_box(px - AX - r_pier, px - AX + r_pier, py - 18.0 - AY, py + 6.45 - AY, pz - AZ - r_pier, pz - AZ + r_pier, "rubble_stone", 3.6)
        b.add_box(px - AX - (r_pier + 0.22), px - AX + (r_pier + 0.22), py - 18.0 - AY, py - 1.2 - AY, pz - AZ - (r_pier + 0.22), pz - AZ + (r_pier + 0.22), "plinth_stone", 4.0)
        b.add_box(px - AX - (r_pier + 0.16), px - AX + (r_pier + 0.16), py + 6.32 - AY, py + 6.62 - AY, pz - AZ - (r_pier + 0.16), pz - AZ + (r_pier + 0.16), "stone_trim", 2.2)
        b.add_box(px - AX - (r_pier + 0.10), px - AX + (r_pier + 0.10), py - 1.25 - AY, py - 0.95 - AY, pz - AZ - (r_pier + 0.10), pz - AZ + (r_pier + 0.10), "stone_trim", 2.4)

    # North ridge wall connecting west bastion -> north canon cliff -> gatehouse approach
    curtain_run([
        (84.0, -251.5), (108.0, -258.5), (138.0, -264.0), (164.0, -261.0), (171.0, -255.0),
    ], wall_h=5.6, thick=1.55, merlons=True, skirt=15.0)

    # Iconic LOWER EAST CURTAIN WALL descending to the East Watchtower (seen in basilique_de_valere_daylight.jpg!)
    curtain_run([
        (161.0, -226.5), (168.5, -232.0), (176.5, -238.5), (180.5, -241.5),
    ], wall_h=5.8, thick=1.60, merlons=True, skirt=15.0)

    # North-East return wall from East Watchtower toward gatehouse portal (leaves gate opening clear)
    curtain_run([
        (181.5, -243.0), (179.0, -246.5),
    ], wall_h=5.0, thick=1.55, merlons=True, skirt=14.0)

    # ---- STANDALONE SQUARE CRENELLATED EAST WATCHTOWER (right foreground of daylight photo!) ----
    tx, tz = 182.2, -241.5
    ty = hm.sample(tx, tz)
    b.add_box(tx - AX - 3.6, tx - AX + 3.6, ty - 16.0 - AY, ty + 10.6 - AY, tz - AZ - 3.6, tz - AZ + 3.6, "rubble_stone", 4.0)
    # Recessed floor deck inside battlements
    b.add_box(tx - AX - 2.9, tx - AX + 2.9, ty + 10.4 - AY, ty + 10.9 - AY, tz - AZ - 2.9, tz - AZ + 2.9, "cobble_apron", 3.5)
    # Tall dramatic merlons with embrasures on all 4 sides
    for side in range(4):
        yaw = side * 90.0
        for mo in (-2.4, 0.0, 2.4):
            ox, _, oz = rot_y_gltf((mo, 0.0, 3.15), yaw)
            b.add_box_rot(tx - AX + ox, ty + 11.75 - AY, tz - AZ + oz, 1.48, 2.15, 0.92, yaw, "rubble_stone", 3.4)
            b.add_box_rot(tx - AX + ox, ty + 12.92 - AY, tz - AZ + oz, 1.60, 0.22, 1.04, yaw, "stone_trim", 2.0)
        # Embrasure arrow slit window on outer face (matte dark cavity)
        sx, _, sz = rot_y_gltf((0.0, 0.0, 3.64), yaw)
        b.add_box_rot(tx - AX + sx, ty + 6.4 - AY, tz - AZ + sz, 0.55, 1.35, 0.20, yaw, "belfry_shadow", 1.0)
        # Shuttered dark opening on east side matching reference photo!
        if side == 1:
            b.add_box_rot(tx - AX + sx, ty + 5.8 - AY, tz - AZ + sz, 1.25, 1.45, 0.22, yaw, "timber_dark", 1.8)

    # Corner overlook SW bastion platform near geotag_basilique_de_valere (95.7, -198.5)
    bx, bz = 92.0, -189.5
    by = hm.sample(bx, bz)
    b.add_box(bx - AX - 4.4, bx - AX + 4.4, by - 16.0 - AY, by + 5.8 - AY, bz - AZ - 4.4, bz - AZ + 4.4, "rubble_stone", 4.2)
    b.add_box(bx - AX - 4.6, bx - AX + 4.6, by + 5.75 - AY, by + 6.08 - AY, bz - AZ - 4.6, bz - AZ + 4.6, "stone_trim", 2.8)

    # West point bastion tower (far west tip of Valere ridge at 48, -220)
    wx_t, wz_t = 48.0, -220.0
    wy_t = hm.sample(wx_t, wz_t)
    b.add_cylinder(wx_t - AX, wy_t - 18.0 - AY, wy_t + 8.5 - AY, wz_t - AZ, 5.2, 4.85, 8, "rubble_stone", 4.2)
    for k in range(8):
        ar = math.radians(k * 45.0)
        b.add_box_rot(wx_t - AX + math.cos(ar) * 4.35, wy_t + 9.45 - AY, wz_t - AZ + math.sin(ar) * 4.35, 1.55, 1.85, 0.90, 90.0 - k * 45.0, "rubble_stone", 3.2)

    return b.finalize_and_verify()


# ---------------------------------------------------------------------------
# 4. Fortified Arched Gatehouse Portal + Hanging Lantern + Cobble Steps
#    Anchor: (174.5, 117.3, -249.1), yaw_deg = -60.0 (arch faces ENE ramp!)
# ---------------------------------------------------------------------------

def build_gatehouse_portal(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    b = WatertightBuilder("valere_gatehouse_portal", mats)

    # Deep foundation & stepped cobblestone walkway climbing toward -Z (into courtyard)
    b.add_box(-6.8, 6.8, -12.0, 0.15, -5.5, 5.5, "plinth_stone", 4.2)
    for i in range(12):
        z0 = 5.2 - i * 0.85
        z1 = z0 - 0.88
        yt = i * 0.22
        b.add_box(-2.45, 2.45, -0.4, yt, z1, z0, "cobble_apron", 2.8)
        b.add_box(-2.55, 2.55, yt - 0.16, yt + 0.04, z0 - 0.22, z0 + 0.02, "stone_trim", 2.2)

    # Thick limestone flanking gate piers leaving clear 3.4m x 4.6m arched passage
    b.add_box(-6.5, -1.75, -10.0, 7.6, -1.45, 1.45, "rubble_stone_alt", 3.8)
    b.add_box(1.75, 6.5, -10.0, 7.6, -1.45, 1.45, "rubble_stone_alt", 3.8)
    # Upper spandrel & crenellated parapet wall spanning above the arch
    b.add_box(-1.85, 1.85, 4.75, 7.6, -1.45, 1.45, "rubble_stone_alt", 3.6)

    # Semicircular limestone voussoir arch ring (13 wedged blocks!)
    n_v = 13
    r_in, r_out = 1.72, 2.38
    y_spring = 3.15
    for k in range(n_v):
        a0 = math.pi * k / n_v
        a1 = math.pi * (k + 1) / n_v
        # Raised keystone!
        ro = r_out + (0.18 if k == n_v // 2 else 0.0)
        pts = []
        for zz in (-1.56, 1.56):
            pts.extend([
                (math.cos(a0) * r_in, y_spring + math.sin(a0) * r_in, zz),
                (math.cos(a1) * r_in, y_spring + math.sin(a1) * r_in, zz),
                (math.cos(a1) * ro, y_spring + math.sin(a1) * ro, zz),
                (math.cos(a0) * ro, y_spring + math.sin(a0) * ro, zz),
            ])
        faces = [[0, 1, 2, 3], [4, 7, 6, 5], [0, 4, 5, 1], [1, 5, 6, 2], [2, 6, 7, 3], [3, 7, 4, 0]]
        b.add_prism(pts, faces, "stone_trim", 2.2)

    # Merlons + slit embrasure on top (matches valere_cobblestone_walkway.jpg!)
    for mx in (-5.0, -2.5, 0.0, 2.5, 5.0):
        if mx == 0.0:
            # Central merlon split by narrow arrow slit!
            b.add_box(-0.98, -0.14, 7.6, 9.25, -1.2, 1.2, "rubble_stone", 3.2)
            b.add_box(0.14, 0.98, 7.6, 9.25, -1.2, 1.2, "rubble_stone", 3.2)
            b.add_box(-1.08, 1.08, 9.25, 9.52, -1.32, 1.32, "stone_trim", 2.0)
        else:
            b.add_box(mx - 0.85, mx + 0.85, 7.6, 9.25, -1.2, 1.2, "rubble_stone", 3.2)
            b.add_box(mx - 0.95, mx + 0.95, 9.25, 9.52, -1.32, 1.32, "stone_trim", 2.0)

    # Heavy aged oak double gate leaves swung open inside the tunnel reveal!
    for sgn in (-1.0, 1.0):
        b.add_box_rot(sgn * 1.48, 2.35, -0.55, 0.16, 3.85, 1.52, sgn * -18.0, "timber_dark", 2.0)
        # Forged iron strap hinges
        for yh in (1.25, 3.25):
            b.add_box_rot(sgn * 1.39, yh, -0.55, 0.22, 0.14, 1.15, sgn * -18.0, "metal_dark", 1.2)

    # Hanging wrought-iron hexagonal lantern suspended right beneath the keystone!
    b.add_cylinder(0.0, 4.18, 4.92, 0.25, 0.035, 0.035, 6, "metal_dark", 1.0)
    b.add_cylinder(0.0, 3.98, 4.20, 0.25, 0.28, 0.08, 6, "metal_dark", 1.0)  # hood
    b.add_cylinder(0.0, 3.52, 3.98, 0.25, 0.18, 0.23, 6, "lamp_glow", 1.0)   # frosted warm lantern glass
    b.add_cylinder(0.0, 3.38, 3.52, 0.25, 0.08, 0.20, 6, "metal_dark", 1.0)  # bottom cup
    for k in range(6):
        ar = math.radians(k * 60.0)
        b.add_cylinder(math.cos(ar) * 0.22, 3.52, 3.98, 0.25 + math.sin(ar) * 0.22, 0.022, 0.022, 4, "metal_dark", 1.0)

    # Flanking low mossy rubble ramp retaining curbs
    for sgn in (-1.0, 1.0):
        b.add_box(sgn * 2.5 - 0.55, sgn * 2.5 + 0.55, -2.0, 2.2, 1.45, 5.4, "rubble_stone", 3.4)
        b.add_box(sgn * 2.5 - 0.62, sgn * 2.5 + 0.62, 2.2, 2.42, 1.45, 5.45, "stone_trim", 2.4)

    return b.finalize_and_verify()


# ---------------------------------------------------------------------------
# 5. Canon House / Valais History Museum Wing (reusable modular hero!)
#    Matches valere_cobblestone_walkway.jpg: rubble limestone, blush-cream
#    plastered window surrounds, arched oak cellar doors, deep timber eaves!
# ---------------------------------------------------------------------------

def build_canon_wing(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    b = WatertightBuilder("valere_canon_wing", mats)
    hx, hz = 10.6, 4.9  # 21.2m x 9.8m wing

    # Deep battered craggy foundation skirt (-15.5m to 0.85m) + chamfered watertable molding course
    b.add_box(-hx - 0.55, hx + 0.55, -15.5, -1.8, -hz - 0.55, hz + 0.55, "plinth_stone", 4.5)
    b.add_box(-hx - 0.32, hx + 0.32, -2.0, 0.72, -hz - 0.32, hz + 0.32, "plinth_stone", 4.2)
    b.add_box(-hx - 0.44, hx + 0.44, 0.62, 0.94, -hz - 0.44, hz + 0.44, "stone_trim", 2.6)
    # Corner masonry buttress spurs gripping steep crag rock
    for sx in (-1.0, 1.0):
        for sz in (-1.0, 1.0):
            bx0 = sx * (hx + 0.05)
            bz0 = sz * (hz + 0.05)
            b.add_box(bx0 - 0.75, bx0 + 0.75, -15.5, 0.62, bz0 - 0.75, bz0 + 0.75, "plinth_stone", 3.8)
            b.add_box(bx0 - 0.85, bx0 + 0.85, 0.56, 0.86, bz0 - 0.85, bz0 + 0.85, "stone_trim", 2.2)
    # Main rubble-limestone house mass (eave y = +9.8m)
    b.add_box(-hx, hx, 0.4, 9.8, -hz, hz, "rubble_stone_alt", 4.0)
    # Dressed corner quoins
    for yq in np.arange(1.0, 9.3, 1.25):
        for sx in (-1.0, 1.0):
            for sz in (-1.0, 1.0):
                b.add_box(
                    sx * hx - (0.55 if sx > 0 else 0.05), sx * hx + (0.05 if sx > 0 else 0.55),
                    yq, yq + 0.62,
                    sz * hz - (0.45 if sz > 0 else 0.05), sz * hz + (0.05 if sz > 0 else 0.45),
                    "stone_trim", 2.2,
                )

    # End gables + steep overhanging dark Valais lauze slate gable roof
    b.add_gable_triangle(-hx, -hz, hz, 9.8, 14.2, 0.6, "rubble_stone_alt", 4.0, normal_x_pos=True)
    b.add_gable_triangle(hx, -hz, hz, 9.8, 14.2, 0.6, "rubble_stone_alt", 4.0, normal_x_pos=False)
    b.add_gable_roof(-hx - 0.95, hx + 0.95, -hz - 1.15, hz + 1.15, 9.3, 14.35, 0.42, "lauze_roof", 3.0, along_x=True)
    # Ridge stone cap + deep dark timber wall-plate beams, stone corbels & dense exposed rafter tails
    b.add_box(-hx - 0.95, hx + 0.95, 14.2, 14.52, -0.26, 0.26, "stone_trim", 2.0)
    for sgn in (-1.0, 1.0):
        b.add_box(-hx - 0.65, hx + 0.65, 9.05, 9.36, sgn * (hz + 0.02), sgn * (hz + 0.28), "timber_dark", 2.0)
        b.add_box(-hx - 0.92, hx + 0.92, 8.98, 9.38, sgn * (hz + 0.95), sgn * (hz + 1.14), "timber_dark", 2.0)
    for xi in np.arange(-hx - 0.4, hx + 0.5, 0.88):
        for sgn in (-1.0, 1.0):
            b.add_box(xi - 0.09, xi + 0.09, 8.95, 9.38, sgn * (hz + 0.02), sgn * (hz + 1.08), "timber_dark", 1.8)
    for xi in np.arange(-hx + 0.8, hx - 0.4, 2.25):
        for sgn in (-1.0, 1.0):
            b.add_box(xi - 0.14, xi + 0.14, 8.58, 9.06, sgn * (hz + 0.02), sgn * (hz + 0.42), "stone_trim", 1.8)

    # Stone chimney stacks with slate rain caps
    for cx in (-5.2, 6.4):
        b.add_box(cx - 0.65, cx + 0.65, 11.8, 15.65, -0.85, 0.45, "rubble_stone", 3.0)
        b.add_box(cx - 0.78, cx + 0.78, 15.65, 15.92, -0.98, 0.58, "stone_trim", 2.0)

    # Pale blush-cream plastered window surrounds (exact Valere canon house signature!)
    for sgn in (-1.0, 1.0):
        yaw = 0.0 if sgn > 0 else 180.0
        for row_y, wh in ((4.2, 1.65), (7.35, 1.48)):
            for wx in (-7.4, -3.7, 0.0, 3.7, 7.4):
                b.add_arched_window(wx, row_y, sgn * (hz + 0.08), 1.25, wh, 0.26, yaw, blush_surround=True)
        # Recessed arched oak cellar/entry doors on ground floor with projecting threshold & stone lintel
        for dx in (-5.5, 5.5):
            # Dark reveal backing
            b.add_box(dx - 0.78, dx + 0.78, 0.88, 2.66, sgn * hz - 0.04, sgn * (hz + 0.12), "belfry_shadow", 1.0)
            # Recessed timber door leaf
            b.add_box(dx - 0.68, dx + 0.68, 0.92, 2.54, sgn * hz - 0.02, sgn * (hz + 0.18), "timber_warm", 2.0)
            # Projecting stone jambs, threshold sill & heavy lintel hood
            for js in (-1.0, 1.0):
                b.add_box(dx + js * 0.84 - 0.14, dx + js * 0.84 + 0.14, 0.84, 2.74, sgn * hz - 0.05, sgn * (hz + 0.34), "stone_trim", 2.0)
            b.add_box(dx - 1.08, dx + 1.08, 0.72, 0.94, sgn * hz - 0.05, sgn * (hz + 0.52), "stone_trim", 2.2)
            b.add_box(dx - 1.06, dx + 1.06, 2.68, 2.98, sgn * hz - 0.05, sgn * (hz + 0.42), "stone_trim", 2.2)
        # Dark zinc vertical downspout at corner
        b.add_cylinder(hx - 0.45, 0.4, 9.3, sgn * (hz + 0.16), 0.065, 0.065, 8, "metal_dark", 1.2)

    # End gable windows
    for sx in (-1.0, 1.0):
        b.add_arched_window(sx * (hx + 0.08), 6.2, 0.0, 1.25, 1.65, 0.26, 90.0 if sx > 0 else -90.0, blush_surround=True)
        b.add_arched_window(sx * (hx + 0.08), 11.2, 0.0, 0.95, 1.25, 0.24, 90.0 if sx > 0 else -90.0, blush_surround=True)

    return b.finalize_and_verify()


# ---------------------------------------------------------------------------
# 6. Courtyard Details: Terrace Paving, Retaining Walls, Fountain, Benches,
#    Lanterns, Crag Outcrop Boulders
#    Anchor: (132.0, 127.5, -228.0), yaw_deg = +27.5
# ---------------------------------------------------------------------------

def build_courtyard_details(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    b = WatertightBuilder("valere_courtyard_details", mats)

    # Stepped cobblestone courtyard terrace deck linking gatehouse -> basilica west door
    b.add_box(-16.0, 16.0, -3.5, 0.12, -5.5, 5.5, "cobble_apron", 3.2)
    b.add_box(-16.0, 16.0, 0.0, 0.30, 5.3, 5.9, "stone_trim", 2.5)
    # Courtyard low dry-stone retaining parapet (replaces rough bid=380 & bid=171 boxes!)
    b.add_wall_seg((-14.5, -5.2), (10.5, -5.2), -5.0, 1.55, 0.95, "rubble_stone", 3.4, coping=True)
    b.add_wall_seg((-15.0, 5.4), (-2.0, 5.4), -4.5, 1.25, 0.85, "rubble_stone", 3.4, coping=True)

    # Carved octagonal Valais limestone courtyard fountain / cistern
    fx, fz = -4.5, -0.4
    b.add_cylinder(fx, 0.05, 0.95, fz, 1.75, 1.65, 8, "stone_trim", 2.2)
    b.add_cylinder(fx, 0.82, 0.98, fz, 1.38, 1.38, 8, "water_dark", 1.5)
    # Central stone pillar & iron spout
    b.add_cylinder(fx, 0.10, 2.35, fz, 0.34, 0.24, 8, "stone_trim", 1.8)
    b.add_box(fx + 0.18, fx + 0.72, 1.68, 1.78, fz - 0.06, fz + 0.06, "metal_dark", 1.0)
    b.add_cylinder(fx, 2.35, 2.75, fz, 0.38, 0.10, 8, "stone_trim", 1.4)

    # Weathered larch courtyard benches
    for bx, bz, byaw in ((2.5, -3.5, 0.0), (8.2, -3.5, 0.0), (-9.8, 3.8, 180.0)):
        b.add_box_rot(bx, 0.56, bz, 2.2, 0.10, 0.52, byaw, "timber_warm", 1.8)
        for sx in (-0.85, 0.85):
            b.add_box_rot(bx + sx, 0.30, bz, 0.18, 0.50, 0.44, byaw, "stone_trim", 1.4)

    # Wrought-iron courtyard lantern standards
    for lx, lz in ((-12.0, -3.8), (0.2, 4.0), (13.0, -3.8)):
        b.add_cylinder(lx, 0.0, 0.55, lz, 0.22, 0.16, 6, "stone_trim", 1.4)
        b.add_cylinder(lx, 0.55, 3.35, lz, 0.075, 0.055, 8, "metal_dark", 1.0)
        b.add_cylinder(lx, 3.35, 3.82, lz, 0.18, 0.22, 6, "lamp_glow", 1.0)
        b.add_cylinder(lx, 3.82, 4.05, lz, 0.30, 0.06, 6, "metal_dark", 1.0)

    # Moss-capped Valais schist crag boulders anchoring east edge / cliff flanks
    b.add_crag_boulder(22.0, -4.5, 11.5, 5.2, 3.8, 4.0, 11)
    b.add_crag_boulder(28.5, -6.2, 8.2, 4.4, 3.2, 3.6, 22)
    b.add_crag_boulder(18.0, -5.8, -11.5, 4.8, 3.4, 3.8, 33)

    return b.finalize_and_verify()


# ---------------------------------------------------------------------------
# Placement Manifest (SionCuratedPropsRenderer + Wave 2 Integrator metadata)
# ---------------------------------------------------------------------------

def build_placements() -> dict:
    return {
        "landmark": "basilique_de_valere",
        "kit": "landmarks/valere",
        "coordinate_space": "sion_gltf_yup_meters",
        "replaces_cga_bids": [451, 1842, 380, 171],
        "replaces_notes": (
            "Suppress rough swisstopo polygons bid=451 (Basilique de Valere fortress complex), "
            "bid=1842 (courtyard canon house), bid=380 and bid=171 (inner courtyard walls). "
            "Do NOT suppress bid=1132 (Chapelle Tous-les-Saints, separate landmark north below ridge)."
        ),
        "placements": [
            {
                "kit": "landmarks/valere",
                "asset": "valere_basilica_church",
                "glb": "valere_basilica_church.glb",
                "x": 144.0, "y": 131.0, "z": -216.5,
                "yOffset": 0.0, "yaw_deg": 27.5, "yawDeg": 27.5, "scale": 1.0,
                "alignToSlope": False, "cullDistM": 2200.0, "shadow": True,
                "note": "Basilique de Valere nave, Romanesque apse, octagonal crenellated choir tower, south bastion wing",
            },
            {
                "kit": "landmarks/valere",
                "asset": "valere_bell_tower",
                "glb": "valere_bell_tower.glb",
                "x": 154.0, "y": 132.5, "z": -229.0,
                "yOffset": 0.0, "yaw_deg": 27.5, "yawDeg": 27.5, "scale": 1.0,
                "alignToSlope": False, "cullDistM": 2400.0, "shadow": True,
                "note": "Square Romanesque befroi/donjon with twin bifora arches, 4 eaves vents, lauze pyramid spire & iron cross",
            },
            {
                "kit": "landmarks/valere",
                "asset": "valere_curtain_bastion",
                "glb": "valere_curtain_bastion.glb",
                "x": 118.0, "y": 122.0, "z": -214.0,
                "yOffset": 0.0, "yaw_deg": 0.0, "yawDeg": 0.0, "scale": 1.0,
                "alignToSlope": False, "cullDistM": 2200.0, "shadow": True,
                "note": "Perimeter crenellated limestone curtain walls, SW overlook bastion, west round tower, east square watchtower",
            },
            {
                "kit": "landmarks/valere",
                "asset": "valere_gatehouse_portal",
                "glb": "valere_gatehouse_portal.glb",
                "x": 174.5, "y": 117.3, "z": -249.1,
                "yOffset": 0.0, "yaw_deg": 112.0, "yawDeg": 112.0, "scale": 1.0,
                "alignToSlope": False, "cullDistM": 1500.0, "shadow": True,
                "note": "Arched fortified gatehouse over cobblestone walkway ramp with hanging iron lantern & oak gates",
            },
            {
                "kit": "landmarks/valere",
                "asset": "valere_canon_wing",
                "glb": "valere_canon_wing.glb",
                "x": 101.0, "y": 125.0, "z": -213.5,
                "yOffset": 0.0, "yaw_deg": 27.5, "yawDeg": 27.5, "scale": 1.0,
                "alignToSlope": False, "cullDistM": 1800.0, "shadow": True,
                "note": "West canon house / Valais History Museum main wing",
            },
            {
                "kit": "landmarks/valere",
                "asset": "valere_canon_wing",
                "glb": "valere_canon_wing.glb",
                "x": 106.5, "y": 121.0, "z": -231.0,
                "yOffset": 0.0, "yaw_deg": 117.5, "yawDeg": 117.5, "scale": 0.85,
                "alignToSlope": False, "cullDistM": 1800.0, "shadow": True,
                "note": "West canon house north L-wing",
            },
            {
                "kit": "landmarks/valere",
                "asset": "valere_canon_wing",
                "glb": "valere_canon_wing.glb",
                "x": 144.0, "y": 118.5, "z": -257.5,
                "yOffset": 0.0, "yaw_deg": 14.0, "yawDeg": 14.0, "scale": 0.90,
                "alignToSlope": False, "cullDistM": 1800.0, "shadow": True,
                "note": "North-east canon wing framing cobblestone ramp above gatehouse",
            },
            {
                "kit": "landmarks/valere",
                "asset": "valere_canon_wing",
                "glb": "valere_canon_wing.glb",
                "x": 79.0, "y": 114.5, "z": -237.5,
                "yOffset": 0.0, "yaw_deg": 28.0, "yawDeg": 28.0, "scale": 0.92,
                "alignToSlope": False, "cullDistM": 1800.0, "shadow": True,
                "note": "North-west canon wing along cliff ridge",
            },
            {
                "kit": "landmarks/valere",
                "asset": "valere_canon_wing",
                "glb": "valere_canon_wing.glb",
                "x": 136.6, "y": 127.0, "z": -231.9,
                "yOffset": 0.0, "yaw_deg": 27.5, "yawDeg": 27.5, "scale": 0.48,
                "alignToSlope": False, "cullDistM": 1500.0, "shadow": True,
                "note": "Inner courtyard canon annex replacing bid=1842",
            },
            {
                "kit": "landmarks/valere",
                "asset": "valere_courtyard_details",
                "glb": "valere_courtyard_details.glb",
                "x": 132.0, "y": 127.5, "z": -226.5,
                "yOffset": 0.0, "yaw_deg": 27.5, "yawDeg": 27.5, "scale": 1.0,
                "alignToSlope": False, "cullDistM": 1400.0, "shadow": True,
                "note": "Courtyard cobble terrace, retaining parapets (replaces bid=380/171), stone fountain, benches, lanterns, schist crags",
            },
        ],
    }


# ---------------------------------------------------------------------------
# 4-Angle Hero Showcase Render over REAL Valere DTM Crag
# ---------------------------------------------------------------------------

def render_showcase(out_path: Path, objects_by_name: dict[str, bpy.types.Object], placements: dict, hm: SionHeightmap, mats: dict[str, bpy.types.Material]):
    print(f"[valere] Rendering 4-angle showcase over real DTM to {out_path}...")
    scene = bpy.context.scene
    scene.render.engine = "BLENDER_EEVEE"
    scene.render.resolution_x = 960
    scene.render.resolution_y = 540
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"
    scene.view_settings.exposure = -1.65

    # Hide template originals
    for obj in objects_by_name.values():
        obj.hide_render = True
        obj.hide_viewport = True

    # Build terrain crag mesh centered around (118, 0, -214) using step=2m
    TX0, TX1, TZ0, TZ1 = 10.0, 290.0, -310.0, -135.0
    xs = np.arange(TX0, TX1 + 0.1, 2.5)
    zs = np.arange(TZ0, TZ1 + 0.1, 2.5)
    t_bm = bmesh.new()
    uv_l = t_bm.loops.layers.uv.new("UVMap")
    vgrid = []
    for wz in zs:
        row = []
        for wx in xs:
            wy = hm.sample(float(wx), float(wz))
            row.append(t_bm.verts.new(g2b((wx, wy, wz))))
        vgrid.append(row)
    for iz in range(len(zs) - 1):
        for ix in range(len(xs) - 1):
            # Flip winding so terrain surface normals point +Z (up) in Blender!
            f = t_bm.faces.new([vgrid[iz][ix], vgrid[iz + 1][ix], vgrid[iz + 1][ix + 1], vgrid[iz][ix + 1]])
            for l in f.loops:
                l[uv_l].uv = (l.vert.co.x / 18.0, l.vert.co.y / 18.0)
    t_mesh = bpy.data.meshes.new("valere_terrain_crag")
    t_bm.to_mesh(t_mesh)
    t_bm.free()
    # Also make `east_hero` terrain rock match Valere's warm limestone/olive scrub
    t_mesh.materials.append(mats["cliff_rock"])
    for p in t_mesh.polygons:
        p.use_smooth = True
    t_obj = bpy.data.objects.new("valere_terrain_crag", t_mesh)
    scene.collection.objects.link(t_obj)

    # Instance every placement in exact world coordinates
    for i, pl in enumerate(placements["placements"]):
        src = objects_by_name[pl["asset"]]
        inst = src.copy()
        inst.data = src.data
        inst.name = f"inst_{i}_{pl['asset']}"
        inst.hide_render = False
        inst.hide_viewport = False
        inst.location = g2b((pl["x"], pl["y"], pl["z"]))
        inst.rotation_euler = (0.0, 0.0, math.radians(pl["yaw_deg"]))
        sc = float(pl["scale"])
        inst.scale = (sc, sc, sc)
        scene.collection.objects.link(inst)

    # Crisp late-morning Valais sky + directional sun
    world = bpy.data.worlds.new("ValereSky")
    scene.world = world
    world.use_nodes = True
    wnt = world.node_tree
    wnt.nodes.clear()
    wout = wnt.nodes.new("ShaderNodeOutputWorld")
    bg = wnt.nodes.new("ShaderNodeBackground")
    sky = wnt.nodes.new("ShaderNodeTexSky")
    sky.sky_type = "MULTIPLE_SCATTERING"
    sky.sun_disc = True
    sky.sun_elevation = math.radians(31.0)
    sky.sun_rotation = math.radians(128.0)
    bg.inputs["Strength"].default_value = 0.65
    wnt.links.new(sky.outputs["Color"], bg.inputs["Color"])
    wnt.links.new(bg.outputs["Background"], wout.inputs["Surface"])

    # Camera helper
    cam_data = bpy.data.cameras.new("ShowcaseCam")
    cam_obj = bpy.data.objects.new("ShowcaseCam", cam_data)
    scene.collection.objects.link(cam_obj)
    scene.camera = cam_obj

    def look_at(cam_g, tgt_g, lens_mm=34.0):
        cam_data.lens = lens_mm
        c = g2b(cam_g)
        t = g2b(tgt_g)
        cam_obj.location = c
        direction = t - c
        cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()

    # 4 views:
    # 0: Aerial drone overview (from SE high)
    # 1: Iconic East/SE daylight photo angle (matching basilique_de_valere_daylight.jpg!)
    # 2: Courtyard & Gatehouse close-up (matching valere_cobblestone_walkway.jpg!)
    # 3: SW Skyline from above Sion city (matching geotag direction)
    views = [
        ("aerial", (215.0, 215.0, -110.0), (125.0, 132.0, -220.0), 28.0),
        ("east_hero", (245.0, 128.0, -234.0), (158.0, 144.0, -227.0), 38.0),
        ("gatehouse", (188.0, 122.0, -255.0), (170.0, 122.0, -247.0), 32.0),
        ("sw_skyline", (35.0, 142.0, -140.0), (138.0, 142.0, -222.0), 34.0),
    ]

    tmp_dir = out_path.parent
    tmp_dir.mkdir(parents=True, exist_ok=True)
    panels = []
    for tag, cpos, tgt, lens in views:
        look_at(cpos, tgt, lens)
        pf = tmp_dir / f"_tmp_valere_{tag}.png"
        scene.render.filepath = str(pf)
        bpy.ops.render.render(write_still=True)
        im = bpy.data.images.load(str(pf))
        w, h = im.size
        arr = np.empty(w * h * 4, dtype=np.float32)
        im.pixels.foreach_get(arr)
        bpy.data.images.remove(im)
        panels.append(arr.reshape(h, w, 4)[::-1, :, :3])  # flip bottom-up to top-down
        pf.unlink(missing_ok=True)

    # Compose 2x2 showcase sheet with clean 6px dark divider
    div = np.full((panels[0].shape[0], 6, 3), 0.08, dtype=np.float32)
    top = np.concatenate([panels[0], div, panels[1]], axis=1)
    bot = np.concatenate([panels[2], div, panels[3]], axis=1)
    hdiv = np.full((6, top.shape[1], 3), 0.08, dtype=np.float32)
    sheet = np.concatenate([top, hdiv, bot], axis=0)
    sh_u8 = np.clip(sheet * 255.0, 0, 255).astype(np.uint8)

    # Pure stdlib PNG write
    H, W, _ = sh_u8.shape
    raw = b"".join(b"\x00" + sh_u8[y].tobytes() for y in range(H))
    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)
    ihdr = struct.pack(">IIBBBBB", W, H, 8, 2, 0, 0, 0)
    out_path.write_bytes(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) + chunk(b"IDAT", zlib.compress(raw, 6)) + chunk(b"IEND", b""))
    print(f"[valere] Wrote 2x2 showcase sheet {W}x{H} -> {out_path} ({out_path.stat().st_size // 1024} KiB)")


def parse_args():
    argv = sys.argv
    if "--" in argv:
        argv = argv[argv.index("--") + 1 :]
    else:
        argv = []
    ap = argparse.ArgumentParser()
    ap.add_argument("--repo-root", default=r"F:\aeth-wt\sion-art-castle-valere")
    ap.add_argument("--out-dir", default="assets/kits/sion/landmarks/valere")
    ap.add_argument("--showcase", default="")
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
        "valere_basilica_church": lambda: build_basilica_church(mats),
        "valere_bell_tower": lambda: build_bell_tower(mats),
        "valere_curtain_bastion": lambda: build_curtain_bastion(mats, hm),
        "valere_gatehouse_portal": lambda: build_gatehouse_portal(mats),
        "valere_canon_wing": lambda: build_canon_wing(mats),
        "valere_courtyard_details": lambda: build_courtyard_details(mats),
    }

    objs = {}
    total_bytes = 0
    for name, fn in builders.items():
        obj = fn()
        objs[name] = obj
        # Export ONLY this object to GLB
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
            export_image_quality=80,
        )
        sz = glb_path.stat().st_size
        total_bytes += sz
        print(f"  [export] {glb_path.name:32s}: {sz / 1024:7.1f} KiB")

    print(f"[valere] TOTAL GLB bundle: {total_bytes / (1024 * 1024):.2f} MiB (limit <= 4.50 MiB)")
    assert total_bytes <= 4.5 * 1024 * 1024, f"GLB bundle exceeded 4.5 MiB! ({total_bytes})"

    placements = build_placements()
    pl_path = out_dir / "placements.json"
    pl_path.write_text(json.dumps(placements, indent=2) + "\n", encoding="utf-8")
    print(f"[valere] Wrote {pl_path}")

    if args.showcase:
        render_showcase(Path(args.showcase), objs, placements, hm, mats)


if __name__ == "__main__":
    main()
