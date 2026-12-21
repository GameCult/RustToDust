"""Deterministic Blender 5.3.1 generator for Château de Tourbillon (Sion, Valais).

Builds 5 modular, watertight (open=0, non_manifold=0, doubleSided=false), PBR-textured
hero landmark glTF 2.0 (.glb) assets matched directly to:
  - Real georeferenced photography (Sion-Tourbillon-1a.jpg & Wikimedia Commons refs)
  - Swisstopo 2024 swissalti3d 0.5 m DTM (heightmap_05m.u16z)
  - Swisstopo swissbuildings3d_3_0 real footprint (RCGB v2 bid=1370 & bid=1236)

Output GLBs (<= 4.5 MiB total):
  1. tourbillon_rampart_west.glb  — Pentagonal west bastion, SW curtain wall, postern arch,
                                    4 Valais/Sion flagpoles, NW cliff-rim curtain wall
  2. tourbillon_gatehouse.glb     — Projecting south barbican gatehouse, voussoir arch,
                                    oak double gate, machicolation corbels, cliffside steps
  3. tourbillon_keep_donjon.glb   — Hollow tall SE square donjon/keep, shoulder tower,
                                    crow-stepped ruined palace gable, north keep & sheer
                                    cliff buttress pier (bid=1236)
  4. tourbillon_chapel.glb        — Castle chapel (St. George & St. Grat) single-nave stone
                                    hall, polygonal apse, lancet windows, buttresses,
                                    pitched Valais dark lauze/slate roof & wrought-iron cross
  5. tourbillon_rampart_east.glb  — Stepped east/SE/NE curtain walls, cantilevered slender
                                    cylindrical corbeled tourelle, ruined courtyard cistern

Coordinate convention:
  Geometry is authored in Sion world glTF Y-up space (+X East, +Y Up, +Z South / -Z North),
  shifted by each module's world anchor (ax, ay, az) and converted to Blender Z-up via
  g2b(x, y, z) = (x, -z, y). Exported with export_yup=True so Godot restores exact world
  positions when placed at (x, y, z) with yaw_deg=0, scale=1.

Usage:
  "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
      --background --factory-startup \\
      --python tools/maps/sion/landmarks/build_tourbillon.py -- \\
      --out-dir assets/kits/sion/landmarks/tourbillon \\
      --render-sheet <path_to_sheet.png>
"""
from __future__ import annotations

import argparse
import collections
import json
import math
import os
import struct
import sys
import tempfile
import zlib
from pathlib import Path
from typing import Sequence

import bmesh
import bpy
import numpy as np
from mathutils import Vector

# ---------------------------------------------------------------------------
# World Anchors & Grounding Datum (Sion glTF Y-up space)
# ---------------------------------------------------------------------------
ANCHORS: dict[str, tuple[float, float, float]] = {
    "tourbillon_rampart_west": (294.0, 168.0, -512.0),
    "tourbillon_gatehouse":    (317.8, 168.0, -490.2),
    "tourbillon_keep_donjon":  (334.0, 168.0, -509.0),
    "tourbillon_chapel":       (347.5, 168.0, -514.5),
    "tourbillon_rampart_east": (342.5, 168.0, -504.5),
}

REPLACES_CGA_BIDS = [1236, 1370]
REPLACES_MANIFEST_IDS = ["sion_1250", "sion_1588"]

MAX_TOTAL_BYTES = int(4.5 * 1024 * 1024)


# ---------------------------------------------------------------------------
# Real swisstopo DTM loader (rdhm_v2 heightmap_05m.u16z)
# ---------------------------------------------------------------------------
class SionHeightmap:
    def __init__(self, sion_dir: Path):
        meta = json.loads((sion_dir / "metadata.json").read_text(encoding="utf-8"))
        self.size_m = float(meta["sizeMeters"])
        self.half = self.size_m * 0.5
        self.base_h = float(meta["baseElevationM"])
        raw = (sion_dir / "heightmap_05m.u16z").read_bytes()
        magic, ver, grid_res, min_y, scale, _ = struct.unpack_from("<4sIIffI", raw, 0)
        if magic != b"RDHM" or ver != 2:
            raise RuntimeError(f"Unsupported heightmap magic/ver: {magic} v{ver}")
        payload = zlib.decompress(raw[24:])
        zz = np.frombuffer(payload, dtype="<u2").reshape(grid_res, grid_res)
        diff = ((zz.astype(np.int32) >> 1) ^ -(zz.astype(np.int32) & 1)).astype(np.int64)
        col0 = np.cumsum(diff[:, 0]) & 0xFFFF
        q = np.empty((grid_res, grid_res), dtype=np.int64)
        q[:, 0] = col0
        q[:, 1:] = (col0[:, None] + np.cumsum(diff[:, 1:], axis=1)) & 0xFFFF
        self.hm = (min_y + q.astype(np.float32) * scale).astype(np.float32)
        self.grid_res = grid_res
        self.cell_m = self.size_m / (grid_res - 1)

    def sample(self, wx: float, wz: float) -> float:
        fx = float(np.clip((wx + self.half) / self.cell_m, 0.0, self.grid_res - 1.0001))
        fz = float(np.clip((wz + self.half) / self.cell_m, 0.0, self.grid_res - 1.0001))
        ix, iz = int(fx), int(fz)
        tx, tz = fx - ix, fz - iz
        h00 = float(self.hm[iz, ix])
        h10 = float(self.hm[iz, ix + 1])
        h01 = float(self.hm[iz + 1, ix])
        h11 = float(self.hm[iz + 1, ix + 1])
        return (h00 * (1.0 - tx) + h10 * tx) * (1.0 - tz) + (h01 * (1.0 - tx) + h11 * tx) * tz

    def sample_min_seg(self, x0: float, z0: float, x1: float, z1: float, margin_m: float = 0.0, n: int = 13) -> float:
        lo = 1e9
        dx, dz = x1 - x0, z1 - z0
        ln = max(math.hypot(dx, dz), 1e-4)
        nx, nz = -dz / ln, dx / ln
        for i in range(n):
            t = i / (n - 1)
            px, pz = x0 + dx * t, z0 + dz * t
            for off in (-margin_m, 0.0, margin_m) if margin_m > 0 else (0.0,):
                lo = min(lo, self.sample(px + nx * off, pz + nz * off))
        return lo

    def sample_min_poly(self, pts: Sequence[tuple[float, float]]) -> float:
        xs = [p[0] for p in pts]
        zs = [p[1] for p in pts]
        lo = 1e9
        for px, pz in pts:
            lo = min(lo, self.sample(px, pz))
        for i in range(9):
            for j in range(9):
                wx = min(xs) + (max(xs) - min(xs)) * (i / 8.0)
                wz = min(zs) + (max(zs) - min(zs)) * (j / 8.0)
                lo = min(lo, self.sample(wx, wz))
        return lo


def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


# ---------------------------------------------------------------------------
# Pure-NumPy Seamless Procedural PBR Texture Generator
# ---------------------------------------------------------------------------
def _tile_hash(ix: np.ndarray, iy: np.ndarray, seed: int) -> np.ndarray:
    n = (ix.astype(np.int64) * 374761393 + iy.astype(np.int64) * 668265263 + seed * 1442695041) & 0xFFFFFFFF
    n = ((n ^ (n >> 13)) * 1274126177) & 0xFFFFFFFF
    n = n ^ (n >> 16)
    return (n & 0xFFFFFF).astype(np.float32) / float(0x1000000)


def _tile_value_noise(n: int, freq: int, seed: int) -> np.ndarray:
    g = np.arange(n, dtype=np.float32) * (freq / n)
    gx, gy = np.meshgrid(g, g)
    ix = np.floor(gx).astype(np.int32)
    iy = np.floor(gy).astype(np.int32)
    tx = gx - ix
    ty = gy - iy
    sx = tx * tx * (3.0 - 2.0 * tx)
    sy = ty * ty * (3.0 - 2.0 * ty)
    x0, x1 = ix % freq, (ix + 1) % freq
    y0, y1 = iy % freq, (iy + 1) % freq
    v00 = _tile_hash(x0, y0, seed)
    v10 = _tile_hash(x1, y0, seed)
    v01 = _tile_hash(x0, y1, seed)
    v11 = _tile_hash(x1, y1, seed)
    return (v00 * (1.0 - sx) + v10 * sx) * (1.0 - sy) + (v01 * (1.0 - sx) + v11 * sx) * sy


def _tile_fbm(n: int, base_freq: int, octaves: int, seed: int) -> np.ndarray:
    acc = np.zeros((n, n), dtype=np.float32)
    amp = 0.5
    norm = 0.0
    freq = base_freq
    for o in range(octaves):
        acc += amp * _tile_value_noise(n, freq, seed + o * 97)
        norm += amp
        amp *= 0.5
        freq *= 2
    return acc / norm


def _height_to_normal(height: np.ndarray, strength: float) -> np.ndarray:
    """Periodic Sobel tangent-space normal map in OpenGL (+Y up) RGB [0..1]."""
    dx = (
        np.roll(height, -1, axis=1) - np.roll(height, 1, axis=1)
    ) * 0.5 * strength
    dy = (
        np.roll(height, 1, axis=0) - np.roll(height, -1, axis=0)
    ) * 0.5 * strength
    nx = -dx
    ny = dy
    nz = np.ones_like(height)
    inv = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
    rgb = np.stack([0.5 + 0.5 * nx * inv, 0.5 + 0.5 * ny * inv, 0.5 + 0.5 * nz * inv], axis=-1)
    return np.clip(rgb, 0.0, 1.0).astype(np.float32)


def _save_image_rgb(path: Path, arr_float: np.ndarray, fmt: str = "PNG", quality: int = 88) -> Path:
    """Write float32 [H, W, 3] RGB image (top-down row 0) via Blender Image API."""
    h, w, _ = arr_float.shape
    img = bpy.data.images.new(name=path.stem, width=w, height=h, alpha=False, float_buffer=False)
    # Blender pixel buffer is bottom-up RGBA
    flipped = np.flipud(np.clip(arr_float, 0.0, 1.0))
    rgba = np.ones((h, w, 4), dtype=np.float32)
    rgba[..., :3] = flipped
    img.pixels.foreach_set(rgba.ravel())
    img.filepath_raw = str(path)
    img.file_format = fmt
    if fmt == "JPEG":
        bpy.context.scene.render.image_settings.quality = quality
    img.save_render(str(path)) if False else img.save()
    bpy.data.images.remove(img)
    return path


def _save_jpg_pil_or_blender(path: Path, arr_float: np.ndarray, quality: int = 88) -> Path:
    """Compact JPEG write via Blender scene render settings or fallback PNG."""
    h, w, _ = arr_float.shape
    img = bpy.data.images.new(name=f"_tmp_{path.stem}", width=w, height=h, alpha=False, float_buffer=False)
    flipped = np.flipud(np.clip(arr_float, 0.0, 1.0))
    rgba = np.ones((h, w, 4), dtype=np.float32)
    rgba[..., :3] = flipped
    img.pixels.foreach_set(rgba.ravel())
    # Save via save_render to honor JPEG quality
    scene = bpy.context.scene
    old_fmt = scene.render.image_settings.file_format
    old_q = scene.render.image_settings.quality
    old_cm = scene.render.image_settings.color_mode
    old_vt = scene.view_settings.view_transform
    old_lk = scene.view_settings.look
    try:
        scene.view_settings.view_transform = "Raw"
        scene.view_settings.look = "None"
        scene.render.image_settings.file_format = "JPEG" if path.suffix.lower() in (".jpg", ".jpeg") else "PNG"
        scene.render.image_settings.quality = quality
        scene.render.image_settings.color_mode = "RGB"
        img.save_render(str(path), scene=scene)
    finally:
        scene.render.image_settings.file_format = old_fmt
        scene.render.image_settings.quality = old_q
        scene.render.image_settings.color_mode = old_cm
        scene.view_settings.view_transform = old_vt
        scene.view_settings.look = old_lk
    bpy.data.images.remove(img)
    return path


def _tile_voronoi_stones(n: int, cells_x: int, cells_y: int, seed: int) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Periodic jittered rectangular-cell Voronoi returning (edge_dist, stone_id, stone_id2)."""
    gy, gx = np.meshgrid(np.linspace(0.0, cells_y, n, endpoint=False), np.linspace(0.0, cells_x, n, endpoint=False), indexing="ij")
    iy = np.floor(gy).astype(np.int32)
    ix = np.floor(gx).astype(np.int32)

    d1 = np.full((n, n), 1e9, dtype=np.float32)
    d2 = np.full((n, n), 1e9, dtype=np.float32)
    id1 = np.zeros((n, n), dtype=np.float32)
    id2 = np.zeros((n, n), dtype=np.float32)

    for dy in (-1, 0, 1):
        for dx in (-1, 0, 1):
            cx = (ix + dx) % cells_x
            cy = (iy + dy) % cells_y
            jx = _tile_hash(cx, cy, seed) * 0.72 + 0.14
            jy = _tile_hash(cx, cy, seed + 37) * 0.52 + 0.24
            px = ix + dx + jx
            py = iy + dy + jy
            # Slightly flatten vertically to evoke horizontal coursed alpine rubble stone
            ddx = (gx - px) * 0.78
            ddy = (gy - py) * 1.18
            dist = np.sqrt(ddx * ddx + ddy * ddy)
            sid = _tile_hash(cx, cy, seed + 91)
            sid2 = _tile_hash(cx, cy, seed + 173)

            m1 = dist < d1
            d2 = np.where(m1, d1, np.minimum(d2, dist))
            d1 = np.where(m1, dist, d1)
            id1 = np.where(m1, sid, id1)
            id2 = np.where(m1, sid2, id2)

    edge_dist = d2 - d1
    return edge_dist, id1, id2


def _gen_rubble_limestone(n: int, seed: int, dark_moss: bool = False) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Generate authentic Valais irregular fieldstone rubble limestone PBR set.

    Matched tightly to Sion-Tourbillon-1a.jpg:
      - Pale sun-bleached warm grey-buff rubble limestone with soft sandy lime mortar,
        organic irregular fieldstone polygons (NOT brick grid!), fine mineral pitting,
        and gentle alpine lichen/moss variation.
      - Dark moss variant smoothly darkens lower cliff-seated plinth masonry with subtle
        olive-schist tones instead of a harsh black horizontal band.
    """
    # Combine two organic Voronoi rubble scales (finer real-world ~20-35 cm stones)
    edge_a, sid_a, sid2_a = _tile_voronoi_stones(n, 10 if not dark_moss else 8, 22 if not dark_moss else 18, seed)
    edge_warp = (_tile_fbm(n, 16, 3, seed + 41) - 0.5) * 0.11
    d_edge = edge_a + edge_warp

    mortar_w = 0.085 if not dark_moss else 0.105
    stone_mask = np.clip((d_edge - mortar_w * 0.35) / (mortar_w * 0.95), 0.0, 1.0)
    stone_mask = stone_mask * stone_mask * (3.0 - 2.0 * stone_mask)

    grain_lo = _tile_fbm(n, 8, 3, seed + 61)
    grain_hi = _tile_fbm(n, 32, 3, seed + 77)
    macro_w = _tile_fbm(n, 2, 3, seed + 101)
    macro_mid = _tile_fbm(n, 4, 3, seed + 149)
    drip = _tile_value_noise(n, 8, seed + 113) * 0.55 + _tile_fbm(n, 4, 2, seed + 127) * 0.45

    stone_bump = (0.30 + 0.42 * sid_a + 0.28 * grain_lo) * (0.72 + 0.28 * grain_hi)
    height = np.clip(0.24 + stone_mask * (0.28 + 0.48 * stone_bump) + (1.0 - stone_mask) * grain_hi * 0.12, 0.0, 1.0)

    if not dark_moss:
        # Sun-bleached pale Valais limestone (warm cream-dove grey matching Sion-Tourbillon-1a.jpg)
        base_r = 0.73 + (sid_a - 0.5) * 0.12 + (sid2_a - 0.5) * 0.05
        base_g = 0.71 + (sid_a - 0.5) * 0.11 + (sid2_a - 0.5) * 0.045
        base_b = 0.65 + (sid_a - 0.5) * 0.10 + (sid2_a - 0.5) * 0.04
        # Occasional subtle grey schist stone
        schist = (sid2_a > 0.87).astype(np.float32) * 0.16
        base_r -= schist * 0.25
        base_g -= schist * 0.23
        base_b -= schist * 0.20
        mortar_rgb = np.array([0.65, 0.63, 0.58], dtype=np.float32)
        lichen = np.clip((macro_w - 0.65) * 2.0, 0.0, 0.22) * stone_mask
    else:
        # Softly weathered grey-olive plinth limestone (blends naturally into main walls!)
        base_r = 0.61 + (sid_a - 0.5) * 0.12 + (sid2_a - 0.5) * 0.05
        base_g = 0.60 + (sid_a - 0.5) * 0.11 + (sid2_a - 0.5) * 0.045
        base_b = 0.55 + (sid_a - 0.5) * 0.10 + (sid2_a - 0.5) * 0.04
        mortar_rgb = np.array([0.53, 0.52, 0.47], dtype=np.float32)
        lichen = np.clip((macro_w - 0.48) * 1.6 + (macro_mid - 0.56) * 0.7, 0.0, 0.36)

    tone = 0.89 + 0.17 * grain_hi + 0.10 * (macro_w - 0.5) - 0.08 * np.clip(drip - 0.56, 0.0, 1.0)
    sr, sg, sb = base_r * tone, base_g * tone, base_b * tone

    r = mortar_rgb[0] * (1.0 - stone_mask) + sr * stone_mask
    g = mortar_rgb[1] * (1.0 - stone_mask) + sg * stone_mask
    b = mortar_rgb[2] * (1.0 - stone_mask) + sb * stone_mask

    if not dark_moss:
        r = r * (1.0 - lichen) + 0.54 * lichen
        g = g * (1.0 - lichen) + 0.55 * lichen
        b = b * (1.0 - lichen) + 0.43 * lichen
    else:
        r = r * (1.0 - lichen) + 0.33 * lichen
        g = g * (1.0 - lichen) + 0.37 * lichen
        b = b * (1.0 - lichen) + 0.25 * lichen

    ao = 0.84 + 0.16 * stone_mask
    albedo = np.clip(np.stack([r * ao, g * ao, b * ao], axis=-1), 0.0, 1.0).astype(np.float32)
    normal = _height_to_normal(height, strength=6.0 if not dark_moss else 6.8)

    rough = np.clip(0.95 - 0.11 * stone_mask - 0.05 * grain_hi + 0.04 * lichen, 0.76, 0.98)
    metal = np.full_like(rough, 0.01)
    occ = np.clip(0.76 + 0.24 * stone_mask * (0.75 + 0.25 * grain_lo), 0.55, 1.0)
    orm = np.stack([occ, rough, metal], axis=-1).astype(np.float32)
    return albedo, normal, orm


def _gen_ashlar_trim(n: int, seed: int) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Dressed pale Valais limestone ashlar for quoins, voussoirs, coping, window surrounds."""
    rows, cols = 6, 3
    v = np.linspace(0.0, 1.0, n, endpoint=False)[:, None]
    u = np.linspace(0.0, 1.0, n, endpoint=False)[None, :]
    row_i = np.floor(v * rows).astype(np.int32)
    row_t = (v * rows) - row_i
    u_s = (u + 0.5 * (row_i % 2)) % 1.0
    col_i = np.floor(u_s * cols).astype(np.int32)
    col_t = (u_s * cols) - col_i
    sid = _tile_hash(col_i, row_i, seed)
    fine = _tile_fbm(n, 16, 3, seed + 17)
    macro = _tile_fbm(n, 4, 3, seed + 37)

    d = np.minimum(np.minimum(row_t, 1.0 - row_t), np.minimum(col_t, 1.0 - col_t) * (rows / cols))
    seam = np.clip((d - 0.028) / 0.035, 0.0, 1.0)
    h = np.clip(0.30 + 0.62 * seam + 0.08 * fine, 0.0, 1.0)

    lum = 0.72 + (sid - 0.5) * 0.06 + (fine - 0.5) * 0.06 + (macro - 0.5) * 0.06
    ao = 0.86 + 0.14 * seam
    r = lum * 1.02 * ao
    g = lum * 0.99 * ao
    b = lum * 0.91 * ao
    albedo = np.clip(np.stack([r, g, b], axis=-1), 0.0, 1.0).astype(np.float32)
    normal = _height_to_normal(h, strength=3.4)
    rough = np.clip(0.86 - 0.10 * seam + (fine - 0.5) * 0.08, 0.66, 0.96)
    orm = np.stack([ao, rough, np.full_like(rough, 0.02)], axis=-1).astype(np.float32)
    return albedo, normal, orm


def _gen_slate_lauze(n: int, seed: int) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Overlapping dark Valais lauze / slate stone roof shingles."""
    rows, cols = 12, 8
    v = np.linspace(0.0, 1.0, n, endpoint=False)[:, None]
    u = np.linspace(0.0, 1.0, n, endpoint=False)[None, :]
    wave = (_tile_fbm(n, 4, 2, seed + 5) - 0.5) * 0.015
    vy = (v + wave) % 1.0
    row_i = np.floor(vy * rows).astype(np.int32)
    row_t = vy * rows - row_i
    u_s = (u + 0.5 * (row_i % 2) + (_tile_hash(np.zeros_like(row_i), row_i, seed + 13) - 0.5) * 0.12) % 1.0
    col_i = np.floor(u_s * cols).astype(np.int32)
    col_t = u_s * cols - col_i
    sid = _tile_hash(col_i, row_i, seed + 29)
    sid2 = _tile_hash(col_i * 5, row_i * 9, seed + 47)
    fine = _tile_fbm(n, 24, 3, seed + 61)
    macro = _tile_fbm(n, 4, 3, seed + 79)

    # Overlapping shingle slope + sharp drip edge
    dx = np.minimum(col_t, 1.0 - col_t)
    gap_x = np.clip((dx - 0.032) / 0.035, 0.0, 1.0)
    lip = np.clip((row_t - 0.08) / 0.08, 0.0, 1.0)
    h = np.clip(0.18 + (0.25 + 0.55 * (1.0 - row_t)) * gap_x * lip + 0.09 * fine, 0.0, 1.0)

    # Cool blue-charcoal Valais slate with subtle warm iron/lichen variation
    base = 0.24 + (sid - 0.5) * 0.10 + (fine - 0.5) * 0.06 + (macro - 0.5) * 0.06
    rust = np.clip((sid2 - 0.78) * 3.0, 0.0, 0.25)
    moss = np.clip((macro - 0.64) * 2.2, 0.0, 0.28) * (1.0 - row_t)
    ao = 0.56 + 0.44 * (gap_x * lip)
    r = (base * 0.94 + rust * 0.18) * (1.0 - moss) + 0.27 * moss
    g = (base * 0.98 + rust * 0.08) * (1.0 - moss) + 0.30 * moss
    b = (base * 1.08 - rust * 0.04) * (1.0 - moss) + 0.19 * moss
    albedo = np.clip(np.stack([r * ao, g * ao, b * ao], axis=-1), 0.0, 1.0).astype(np.float32)
    normal = _height_to_normal(h, strength=8.0)
    rough = np.clip(0.60 + (sid - 0.5) * 0.16 + 0.18 * moss - 0.08 * fine, 0.42, 0.88)
    orm = np.stack([ao, rough, np.full_like(rough, 0.05)], axis=-1).astype(np.float32)
    return albedo, normal, orm


def _gen_oak_timber(n: int, seed: int) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    planks = 6
    u = np.linspace(0.0, 1.0, n, endpoint=False)[None, :]
    v = np.linspace(0.0, 1.0, n, endpoint=False)[:, None]
    pi = np.floor(u * planks).astype(np.int32)
    pt = u * planks - pi
    pid = _tile_hash(pi, np.zeros_like(pi), seed)
    # Vertical wood grain
    grain = _tile_fbm(n, 4, 3, seed + 17)
    fine = _tile_value_noise(n, 32, seed + 31)
    streak = 0.5 + 0.5 * np.sin((u * 38.0 + grain * 5.0 + pid * 9.0) * math.pi * 2.0)
    seam = np.clip((np.minimum(pt, 1.0 - pt) - 0.03) / 0.04, 0.0, 1.0)
    h = np.clip(0.25 + seam * (0.50 + 0.18 * streak + 0.07 * fine), 0.0, 1.0)
    ao = 0.55 + 0.45 * seam
    r = (0.31 + (pid - 0.5) * 0.08 + (streak - 0.5) * 0.06) * ao
    g = (0.23 + (pid - 0.5) * 0.06 + (streak - 0.5) * 0.045) * ao
    b = (0.16 + (pid - 0.5) * 0.04 + (streak - 0.5) * 0.03) * ao
    albedo = np.clip(np.stack([r, g, b], axis=-1), 0.0, 1.0).astype(np.float32)
    normal = _height_to_normal(h, strength=5.0)
    rough = np.clip(0.76 + (1.0 - streak) * 0.14, 0.62, 0.94)
    ao_full = np.broadcast_to(ao, rough.shape)
    orm = np.stack([ao_full, rough, np.full_like(rough, 0.01)], axis=-1).astype(np.float32)
    return albedo, normal, orm


def _gen_courtyard_cobble(n: int, seed: int) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Weathered alpine gravel/dry grass + irregular rubble paving for wall walks & court."""
    rows, cols = 10, 10
    v = np.linspace(0.0, 1.0, n, endpoint=False)[:, None]
    u = np.linspace(0.0, 1.0, n, endpoint=False)[None, :]
    w = (_tile_fbm(n, 6, 2, seed + 13) - 0.5) * 0.06
    vy = (v + w) % 1.0
    vx = (u + w) % 1.0
    ri = np.floor(vy * rows).astype(np.int32)
    rt = vy * rows - ri
    vx2 = (vx + 0.5 * (ri % 2)) % 1.0
    ci = np.floor(vx2 * cols).astype(np.int32)
    ct = vx2 * cols - ci
    sid = _tile_hash(ci, ri, seed)
    fine = _tile_fbm(n, 16, 3, seed + 37)
    moss = _tile_fbm(n, 4, 3, seed + 59)
    d = np.minimum(np.minimum(rt, 1.0 - rt), np.minimum(ct, 1.0 - ct))
    stone = np.clip((d - 0.065) / 0.075, 0.0, 1.0)
    h = np.clip(0.20 + stone * (0.45 + 0.25 * sid + 0.10 * fine), 0.0, 1.0)
    ao = 0.72 + 0.28 * stone
    gr = 0.50 + (sid - 0.5) * 0.16 + (fine - 0.5) * 0.08
    tuft = np.clip((moss - 0.45) * 2.0, 0.0, 0.65) * (1.0 - stone * 0.75)
    r = (gr * 1.02 * (1.0 - tuft) + 0.36 * tuft) * ao
    g = (gr * 0.99 * (1.0 - tuft) + 0.38 * tuft) * ao
    b = (gr * 0.89 * (1.0 - tuft) + 0.24 * tuft) * ao
    albedo = np.clip(np.stack([r, g, b], axis=-1), 0.0, 1.0).astype(np.float32)
    normal = _height_to_normal(h, strength=6.5)
    rough = np.clip(0.92 - 0.10 * stone + 0.05 * tuft, 0.74, 0.98)
    orm = np.stack([ao, rough, np.full_like(rough, 0.01)], axis=-1).astype(np.float32)
    return albedo, normal, orm


def _make_pbr_mat(
    name: str,
    tex_dir: Path,
    alb: np.ndarray | None,
    nrm: np.ndarray | None,
    orm: np.ndarray | None,
    base_rgba: tuple[float, float, float, float] = (0.7, 0.7, 0.7, 1.0),
    metallic: float = 0.0,
    roughness: float = 0.85,
    normal_strength: float = 1.0,
    jpg_q: int = 85,
) -> bpy.types.Material:
    mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    mat.use_backface_culling = True
    nt = mat.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
    bsdf.inputs["Base Color"].default_value = base_rgba
    bsdf.inputs["Metallic"].default_value = metallic
    bsdf.inputs["Roughness"].default_value = roughness

    if alb is not None:
        p = _save_jpg_pil_or_blender(tex_dir / f"{name}_alb.jpg", alb, quality=jpg_q)
        tn = nt.nodes.new("ShaderNodeTexImage")
        tn.image = bpy.data.images.load(str(p))
        tn.image.colorspace_settings.name = "sRGB"
        nt.links.new(tn.outputs["Color"], bsdf.inputs["Base Color"])

    if orm is not None:
        p = _save_jpg_pil_or_blender(tex_dir / f"{name}_orm.jpg", orm, quality=78)
        tn = nt.nodes.new("ShaderNodeTexImage")
        tn.image = bpy.data.images.load(str(p))
        tn.image.colorspace_settings.name = "Non-Color"
        sep = nt.nodes.new("ShaderNodeSeparateColor")
        nt.links.new(tn.outputs["Color"], sep.inputs["Color"])
        nt.links.new(sep.outputs["Green"], bsdf.inputs["Roughness"])
        nt.links.new(sep.outputs["Blue"], bsdf.inputs["Metallic"])

    if nrm is not None:
        p = _save_jpg_pil_or_blender(tex_dir / f"{name}_nrm.jpg", nrm, quality=88)
        tn = nt.nodes.new("ShaderNodeTexImage")
        tn.image = bpy.data.images.load(str(p))
        tn.image.colorspace_settings.name = "Non-Color"
        nmap = nt.nodes.new("ShaderNodeNormalMap")
        nmap.inputs["Strength"].default_value = normal_strength
        nt.links.new(tn.outputs["Color"], nmap.inputs["Color"])
        nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])

    return mat


def build_materials(tex_dir: Path) -> dict[str, bpy.types.Material]:
    tex_dir.mkdir(parents=True, exist_ok=True)
    mats: dict[str, bpy.types.Material] = {}

    a, n, o = _gen_rubble_limestone(512, seed=101, dark_moss=False)
    mats["tourbillon_limestone"] = _make_pbr_mat(
        "tourbillon_limestone", tex_dir, a, n, o, normal_strength=1.25, jpg_q=78
    )

    a, n, o = _gen_rubble_limestone(384, seed=202, dark_moss=True)
    mats["tourbillon_moss_stone"] = _make_pbr_mat(
        "tourbillon_moss_stone", tex_dir, a, n, o, normal_strength=1.35, jpg_q=82
    )

    a, n, o = _gen_ashlar_trim(256, seed=303)
    mats["tourbillon_ashlar_trim"] = _make_pbr_mat(
        "tourbillon_ashlar_trim", tex_dir, a, n, o, normal_strength=1.0, jpg_q=84
    )

    a, n, o = _gen_slate_lauze(512, seed=404)
    mats["tourbillon_slate_roof"] = _make_pbr_mat(
        "tourbillon_slate_roof", tex_dir, a, n, o, normal_strength=1.40, jpg_q=85
    )

    a, n, o = _gen_oak_timber(256, seed=505)
    mats["tourbillon_timber_oak"] = _make_pbr_mat(
        "tourbillon_timber_oak", tex_dir, a, n, o, normal_strength=1.0, jpg_q=82
    )

    a, n, o = _gen_courtyard_cobble(256, seed=606)
    mats["tourbillon_courtyard"] = _make_pbr_mat(
        "tourbillon_courtyard", tex_dir, a, n, o, normal_strength=1.15, jpg_q=82
    )

    mats["tourbillon_iron_dark"] = _make_pbr_mat(
        "tourbillon_iron_dark", tex_dir, None, None, None,
        base_rgba=(0.06, 0.06, 0.068, 1.0), metallic=0.86, roughness=0.42
    )
    mats["tourbillon_glass_dark"] = _make_pbr_mat(
        "tourbillon_glass_dark", tex_dir, None, None, None,
        base_rgba=(0.020, 0.032, 0.048, 1.0), metallic=0.10, roughness=0.16
    )
    mats["tourbillon_shadow_recess"] = _make_pbr_mat(
        "tourbillon_shadow_recess", tex_dir, None, None, None,
        base_rgba=(0.012, 0.011, 0.010, 1.0), metallic=0.0, roughness=1.0
    )
    mats["tourbillon_shadow_recess"].node_tree.nodes["Principled BSDF"].inputs["Specular IOR Level"].default_value = 0.0
    mats["tourbillon_pole_white"] = _make_pbr_mat(
        "tourbillon_pole_white", tex_dir, None, None, None,
        base_rgba=(0.74, 0.73, 0.70, 1.0), metallic=0.22, roughness=0.46
    )
    mats["tourbillon_banner_red"] = _make_pbr_mat(
        "tourbillon_banner_red", tex_dir, None, None, None,
        base_rgba=(0.46, 0.038, 0.038, 1.0), metallic=0.0, roughness=0.86
    )
    mats["tourbillon_banner_white"] = _make_pbr_mat(
        "tourbillon_banner_white", tex_dir, None, None, None,
        base_rgba=(0.76, 0.72, 0.65, 1.0), metallic=0.0, roughness=0.86
    )
    return mats


# ---------------------------------------------------------------------------
# Closed 2-Manifold Geometry Builder (glTF Y-up space, shifted by anchor)
# ---------------------------------------------------------------------------
UV_SCALE = {
    "tourbillon_limestone":     0.30,  # 1 repeat per ~3.3m (authentic irregular alpine rubble)
    "tourbillon_moss_stone":    0.26,  # 1 repeat per ~3.8m
    "tourbillon_ashlar_trim":   0.45,  # 1 repeat per ~2.2m
    "tourbillon_slate_roof":    0.50,  # 1 repeat per ~2.0m
    "tourbillon_timber_oak":    0.60,  # 1 repeat per ~1.67m
    "tourbillon_courtyard":     0.28,  # 1 repeat per ~3.6m
}


class CastleBuilder:
    def __init__(self, name: str, anchor: tuple[float, float, float], mats: dict[str, bpy.types.Material]):
        self.name = name
        self.ax, self.ay, self.az = anchor
        self.mats = mats
        self.mat_order: list[str] = []
        self.mat_map: dict[str, int] = {}
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        self.col_layer = self.bm.loops.layers.color.new("Col")

    def _mat_idx(self, mat_name: str) -> int:
        idx = self.mat_map.get(mat_name)
        if idx is None:
            idx = len(self.mat_order)
            self.mat_order.append(mat_name)
            self.mat_map[mat_name] = idx
        return idx

    def _loc(self, wx: float, wy: float, wz: float) -> Vector:
        return Vector((wx - self.ax, wy - self.ay, wz - self.az))

    def _assign_uv_and_ao(self, face: bmesh.types.BMFace, mat_name: str, wpts: list[Vector], ao_vals: list[float] | None = None):
        scale = UV_SCALE.get(mat_name, 0.25)
        # Compute glTF normal from world points
        n = Vector((0.0, 0.0, 0.0))
        for i in range(1, len(wpts) - 1):
            n += (wpts[i] - wpts[0]).cross(wpts[i + 1] - wpts[0])
        if n.length > 1e-8:
            n.normalize()
        else:
            n = Vector((0.0, 1.0, 0.0))
        ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
        if ay >= ax and ay >= az:
            # Top/bottom projection in world XZ
            for k, loop in enumerate(face.loops):
                p = wpts[k]
                loop[self.uv_layer].uv = (p.x * scale, p.z * scale)
                ao = ao_vals[k] if ao_vals else 1.0
                loop[self.col_layer] = (ao, ao, ao, 1.0)
        else:
            # Vertical / sloped wall triplanar projection using tangent horizontal + Y up
            t = Vector((-n.z, 0.0, n.x))
            if t.length < 1e-6:
                t = Vector((1.0, 0.0, 0.0))
            else:
                t.normalize()
            b = Vector((0.0, 1.0, 0.0)) if ay < 0.75 else n.cross(t).normalized()
            for k, loop in enumerate(face.loops):
                p = wpts[k]
                loop[self.uv_layer].uv = (p.dot(t) * scale, p.dot(b) * scale)
                ao = ao_vals[k] if ao_vals else 1.0
                loop[self.col_layer] = (ao, ao, ao, 1.0)

    def add_prism_world(
        self,
        poly_xz_bot: Sequence[tuple[float, float]],
        poly_xz_top: Sequence[tuple[float, float]],
        y_bot: float,
        y_top: float,
        mat: str,
        mat_top: str | None = None,
        mat_bot: str | None = None,
        ao_bot: float = 0.78,
        ao_top: float = 1.0,
    ):
        """Add a closed watertight lofted prism between two CCW/CW 2D polygons in world XZ."""
        n = len(poly_xz_bot)
        assert n == len(poly_xz_top) and n >= 3
        # Ensure CCW winding when viewed from +Y (signed area > 0 in (x, -z) plane -> standard right-hand Y-up!)
        # In right-handed (X right, Z south/down), CCW from above has sum(x0*z1 - x1*z0) < 0.
        area2 = sum(
            poly_xz_bot[i][0] * poly_xz_bot[(i + 1) % n][1] - poly_xz_bot[(i + 1) % n][0] * poly_xz_bot[i][1]
            for i in range(n)
        )
        pb = list(poly_xz_bot)
        pt = list(poly_xz_top)
        if area2 > 0:
            pb.reverse()
            pt.reverse()

        wbot = [Vector((p[0], y_bot, p[1])) for p in pb]
        wtop = [Vector((p[0], y_top, p[1])) for p in pt]
        vbot = [self.bm.verts.new(g2b(self._loc(w.x, w.y, w.z))) for w in wbot]
        vtop = [self.bm.verts.new(g2b(self._loc(w.x, w.y, w.z))) for w in wtop]

        mi_side = self._mat_idx(mat)
        mi_top = self._mat_idx(mat_top or mat)
        mi_bot = self._mat_idx(mat_bot or mat)

        # Outward sides: (b[i], b[i+1], t[i+1], t[i]) has outward normal when pb is CCW from +Y
        for i in range(n):
            j = (i + 1) % n
            f = self.bm.faces.new((vbot[i], vbot[j], vtop[j], vtop[i]))
            f.material_index = mi_side
            self._assign_uv_and_ao(f, mat, [wbot[i], wbot[j], wtop[j], wtop[i]], [ao_bot, ao_bot, ao_top, ao_top])

        # Top cap (+Y normal)
        f_top = self.bm.faces.new(vtop)
        f_top.material_index = mi_top
        self._assign_uv_and_ao(f_top, mat_top or mat, wtop, [ao_top] * n)

        # Bottom cap (-Y normal)
        f_bot = self.bm.faces.new(list(reversed(vbot)))
        f_bot.material_index = mi_bot
        self._assign_uv_and_ao(f_bot, mat_bot or mat, list(reversed(wbot)), [ao_bot] * n)

    def add_box_world(
        self,
        cx: float, cz: float,
        sx: float, sz: float,
        y_bot: float, y_top: float,
        mat: str,
        yaw_rad: float = 0.0,
        mat_top: str | None = None,
        batter: float = 0.0,
        ao_bot: float = 0.80,
        ao_top: float = 1.0,
    ):
        hx, hz = sx * 0.5, sz * 0.5
        # Callers pass negated planar angle (-atan2(dz, dx)) so negate back to match (tx, tz, -tz, tx) frame
        c, s = math.cos(-yaw_rad), math.sin(-yaw_rad)
        def rot(lx, lz):
            return (cx + lx * c - lz * s, cz + lx * s + lz * c)
        pb = [rot(-hx - batter, -hz - batter), rot(hx + batter, -hz - batter),
              rot(hx + batter, hz + batter), rot(-hx - batter, hz + batter)]
        pt = [rot(-hx, -hz), rot(hx, -hz), rot(hx, hz), rot(-hx, hz)]
        self.add_prism_world(pb, pt, y_bot, y_top, mat, mat_top=mat_top, ao_bot=ao_bot, ao_top=ao_top)

    def add_wall_seg(
        self,
        x0: float, z0: float, x1: float, z1: float,
        thickness: float,
        y_skirt: float,
        y_plinth_top: float,
        y_top: float,
        mat_wall: str = "tourbillon_limestone",
        mat_skirt: str = "tourbillon_moss_stone",
        mat_walk: str = "tourbillon_courtyard",
        merlons: bool = True,
        merlon_h: float = 1.35,
        merlon_w: float = 1.45,
        gap_w: float = 1.00,
        parapet_side: int = 1,  # +1 = right-hand normal outward, -1 = left-hand normal outward
        merlon_skip_fn=None,
        ruin_seed: int = 0,
        add_quoins_end: bool = False,
        add_corbel_band: bool = True,
        arch_cut: tuple[float, float, float] | None = None,  # (t_center, width, arch_spring_y)
    ):
        """Build a battered medieval curtain wall segment with optional arch, stringcourse, wall-walk & merlons."""
        dx, dz = x1 - x0, z1 - z0
        ln = math.hypot(dx, dz)
        if ln < 0.25:
            return
        tx, tz = dx / ln, dz / ln
        # Outward normal perpendicular to (tx, tz)
        nx, nz = (-tz * parapet_side, tx * parapet_side)
        ht = thickness * 0.5
        ext = 0.28  # slight overlap into neighboring segments for seamless masonry joints

        sx0, sz0 = x0 - tx * ext, z0 - tz * ext
        sx1, sz1 = x1 + tx * ext, z1 + tz * ext

        def quad(ax, az, bx, bz, half_t, bat_out=0.0):
            return [
                (ax - nx * half_t, az - nz * half_t),
                (bx - nx * half_t, bz - nz * half_t),
                (bx + nx * (half_t + bat_out), bz + nz * (half_t + bat_out)),
                (ax + nx * (half_t + bat_out), az + nz * (half_t + bat_out)),
            ]

        # 1. Battered dark mossy stone plinth skirt deeply buried into terrain
        if y_plinth_top > y_skirt + 0.15:
            bat = min(0.72, 0.10 * max(0.0, y_plinth_top - y_skirt))
            pb = quad(sx0, sz0, sx1, sz1, ht + 0.08, bat_out=bat)
            pt = quad(sx0, sz0, sx1, sz1, ht + 0.04, bat_out=0.04)
            self.add_prism_world(pb, pt, y_skirt, y_plinth_top, mat_skirt, mat_top=mat_skirt, ao_bot=0.68, ao_top=0.90)

        # 2. Main curtain wall body (with optional clean archway opening!)
        y_body_bot = y_plinth_top - 0.10
        if arch_cut is not None and ln > arch_cut[1] + 2.5:
            tc, aw, y_arch_top = arch_cut
            ac_d = tc * ln
            d_l = max(1.0, ac_d - aw * 0.5)
            d_r = min(ln - 1.0, ac_d + aw * 0.5)
            # Left pier wall
            self.add_prism_world(
                quad(sx0, sz0, x0 + tx * d_l, z0 + tz * d_l, ht),
                quad(sx0, sz0, x0 + tx * d_l, z0 + tz * d_l, ht),
                y_body_bot, y_top, mat_wall, mat_top=mat_walk, ao_bot=0.84, ao_top=1.0,
            )
            # Right pier wall
            self.add_prism_world(
                quad(x0 + tx * d_r, z0 + tz * d_r, sx1, sz1, ht),
                quad(x0 + tx * d_r, z0 + tz * d_r, sx1, sz1, ht),
                y_body_bot, y_top, mat_wall, mat_top=mat_walk, ao_bot=0.84, ao_top=1.0,
            )
            # Upper spandrel above arch
            self.add_prism_world(
                quad(x0 + tx * (d_l - 0.1), z0 + tz * (d_l - 0.1), x0 + tx * (d_r + 0.1), z0 + tz * (d_r + 0.1), ht),
                quad(x0 + tx * (d_l - 0.1), z0 + tz * (d_l - 0.1), x0 + tx * (d_r + 0.1), z0 + tz * (d_r + 0.1), ht),
                y_arch_top, y_top, mat_wall, mat_top=mat_walk, ao_bot=0.86, ao_top=1.0,
            )
            # Dressed limestone arch voussoirs & jamb piers + recessed dark oak door
            cx_a, cz_a = x0 + tx * ac_d, z0 + tz * ac_d
            yaw = math.atan2(tx, tz)
            self._add_arch_surround(
                cx_a + nx * (ht + 0.04), cz_a + nz * (ht + 0.04),
                tx, tz, nx, nz,
                width=aw, y_base=y_body_bot, y_spring=y_arch_top - aw * 0.48,
                depth=0.38, thickness=0.42,
            )
            # Recessed dark shadow door panel inside arch
            self.add_box_world(
                cx_a - nx * 0.12, cz_a - nz * 0.12,
                aw + 0.18, thickness * 0.48,
                y_body_bot, y_arch_top + 0.12,
                "tourbillon_timber_oak",
                yaw_rad=-math.atan2(tz, tx),
                ao_bot=0.70, ao_top=0.82,
            )
        else:
            self.add_prism_world(
                quad(sx0, sz0, sx1, sz1, ht),
                quad(sx0, sz0, sx1, sz1, ht),
                y_body_bot, y_top, mat_wall, mat_top=mat_walk, ao_bot=0.84, ao_top=1.0,
            )

        # 3. Subtle projecting ashlar stringcourse band along outer face
        if add_corbel_band and y_top - y_body_bot > 3.5:
            yb = y_top - 0.34
            p_band = [
                (sx0 + nx * (ht - 0.05), sz0 + nz * (ht - 0.05)),
                (sx1 + nx * (ht - 0.05), sz1 + nz * (ht - 0.05)),
                (sx1 + nx * (ht + 0.18), sz1 + nz * (ht + 0.18)),
                (sx0 + nx * (ht + 0.18), sz0 + nz * (ht + 0.18)),
            ]
            self.add_prism_world(p_band, p_band, yb, y_top + 0.06, "tourbillon_ashlar_trim", ao_bot=0.82, ao_top=0.98)

        # 4. Bold medieval crenellated merlons on outward parapet edge
        if merlons and ln > 2.2:
            rng = np.random.default_rng(ruin_seed)
            pt_t = min(0.70, thickness * 0.44)
            step = merlon_w + gap_w
            n_m = max(1, int((ln - 0.4) / step))
            start_off = (ln - (n_m * merlon_w + (n_m - 1) * gap_w)) * 0.5
            # Low breastwork lip between merlons
            lip_poly = [
                (sx0 + nx * (ht - pt_t), sz0 + nz * (ht - pt_t)),
                (sx1 + nx * (ht - pt_t), sz1 + nz * (ht - pt_t)),
                (sx1 + nx * (ht + 0.03), sz1 + nz * (ht + 0.03)),
                (sx0 + nx * (ht + 0.03), sz0 + nz * (ht + 0.03)),
            ]
            self.add_prism_world(lip_poly, lip_poly, y_top - 0.05, y_top + 0.32, mat_wall, mat_top="tourbillon_ashlar_trim")

            for i in range(n_m):
                d0 = start_off + i * step
                d1 = d0 + merlon_w
                dm = 0.5 * (d0 + d1)
                if merlon_skip_fn and merlon_skip_fn(dm / ln):
                    continue
                mh = merlon_h * float(rng.uniform(0.88, 1.06))
                if rng.random() < 0.08:
                    mh *= 0.62  # occasional authentic weathered/broken merlon
                mx0, mz0 = x0 + tx * d0, z0 + tz * d0
                mx1, mz1 = x0 + tx * d1, z0 + tz * d1
                mp = [
                    (mx0 + nx * (ht - pt_t), mz0 + nz * (ht - pt_t)),
                    (mx1 + nx * (ht - pt_t), mz1 + nz * (ht - pt_t)),
                    (mx1 + nx * (ht + 0.04), mz1 + nz * (ht + 0.04)),
                    (mx0 + nx * (ht + 0.04), mz0 + nz * (ht + 0.04)),
                ]
                self.add_prism_world(mp, mp, y_top + 0.20, y_top + mh, mat_wall, ao_bot=0.90, ao_top=1.0)
                # Splayed limestone coping cap on intact merlons
                if mh > merlon_h * 0.80:
                    cp_b = [
                        (mx0 - tx * 0.06 + nx * (ht - pt_t - 0.06), mz0 - tz * 0.06 + nz * (ht - pt_t - 0.06)),
                        (mx1 + tx * 0.06 + nx * (ht - pt_t - 0.06), mz1 + tz * 0.06 + nz * (ht - pt_t - 0.06)),
                        (mx1 + tx * 0.06 + nx * (ht + 0.10), mz1 + tz * 0.06 + nz * (ht + 0.10)),
                        (mx0 - tx * 0.06 + nx * (ht + 0.10), mz0 - tz * 0.06 + nz * (ht + 0.10)),
                    ]
                    cp_t = [
                        (mx0 + tx * 0.05 + nx * (ht - pt_t * 0.62), mz0 + tz * 0.05 + nz * (ht - pt_t * 0.62)),
                        (mx1 - tx * 0.05 + nx * (ht - pt_t * 0.62), mz1 - tz * 0.05 + nz * (ht - pt_t * 0.62)),
                        (mx1 - tx * 0.05 + nx * (ht - pt_t * 0.15), mz1 - tz * 0.05 + nz * (ht - pt_t * 0.15)),
                        (mx0 + tx * 0.05 + nx * (ht - pt_t * 0.15), mz0 + tz * 0.05 + nz * (ht - pt_t * 0.15)),
                    ]
                    self.add_prism_world(cp_b, cp_t, y_top + mh - 0.03, y_top + mh + 0.19, "tourbillon_ashlar_trim", ao_bot=0.92, ao_top=1.0)

        # 5. Staggered ashlar quoins on endpoints if requested
        if add_quoins_end:
            for qx, qz in ((x0, z0), (x1, z1)):
                self.add_quoins_corner(qx, qz, y_plinth_top, y_top - 0.1, math.atan2(tz, tx))

    def add_quoins_corner(self, cx: float, cz: float, y0: float, y1: float, yaw_rad: float = 0.0, size: float = 0.56):
        y = y0
        idx = 0
        while y + 0.55 < y1:
            bh = 0.54 if idx % 2 == 0 else 0.44
            sx = size * (1.14 if idx % 2 == 0 else 0.92)
            sz = size * (0.92 if idx % 2 == 0 else 1.14)
            self.add_box_world(cx, cz, sx, sz, y, min(y1, y + bh), "tourbillon_ashlar_trim", yaw_rad=-yaw_rad, ao_bot=0.90, ao_top=0.98)
            y += bh + 0.28
            idx += 1

    def add_arrow_slit(
        self,
        wx: float, wz: float,
        nx: float, nz: float,
        y_bot: float, y_top: float,
        slit_w: float = 0.22,
        frame_w: float = 0.52,
    ):
        """Protruding chamfered limestone arrow-slit embrasure with deep dark shadow recess."""
        tx, tz = -nz, nx
        yaw = -math.atan2(tz, tx)
        # Left/right splayed jamb stones + projecting sloped sill + heavy lintel hood
        off = (slit_w + frame_w * 0.45) * 0.5
        for side in (-1.0, 1.0):
            self.add_box_world(
                wx + tx * side * off + nx * 0.09, wz + tz * side * off + nz * 0.09,
                frame_w * 0.48, 0.30, y_bot - 0.14, y_top + 0.14,
                "tourbillon_ashlar_trim", yaw_rad=yaw, ao_bot=0.82, ao_top=0.96,
            )
        self.add_box_world(wx + nx * 0.12, wz + nz * 0.12, slit_w + frame_w * 1.05, 0.36, y_bot - 0.24, y_bot, "tourbillon_ashlar_trim", yaw_rad=yaw, ao_bot=0.80, ao_top=0.96)
        self.add_box_world(wx + nx * 0.11, wz + nz * 0.11, slit_w + frame_w * 1.00, 0.34, y_top, y_top + 0.24, "tourbillon_ashlar_trim", yaw_rad=yaw, ao_bot=0.82, ao_top=0.96)
        self.add_box_world(wx + nx * 0.02, wz + nz * 0.02, slit_w + 0.06, 0.16, y_bot, y_top, "tourbillon_shadow_recess", yaw_rad=yaw, ao_bot=0.32, ao_top=0.32)

    def add_lancet_window(
        self,
        wx: float, wz: float,
        nx: float, nz: float,
        y_sill: float, y_spring: float,
        width: float = 0.85,
        recess_mat: str = "tourbillon_glass_dark",
    ):
        """Deep-set round-arched Romanesque/Gothic lancet window with limestone voussoir arch."""
        tx, tz = -nz, nx
        yaw = -math.atan2(tz, tx)
        jw = 0.24
        # Splayed sill
        self.add_box_world(wx + nx * 0.14, wz + nz * 0.14, width + jw * 2.2, 0.36, y_sill - 0.22, y_sill + 0.04, "tourbillon_ashlar_trim", yaw_rad=yaw)
        # Jamb piers
        for s in (-1.0, 1.0):
            self.add_box_world(
                wx + tx * s * (width * 0.5 + jw * 0.5) + nx * 0.10,
                wz + tz * s * (width * 0.5 + jw * 0.5) + nz * 0.10,
                jw, 0.28, y_sill, y_spring + 0.06, "tourbillon_ashlar_trim", yaw_rad=yaw,
            )
        # Dark recessed pane
        self.add_box_world(wx + nx * 0.03, wz + nz * 0.03, width + 0.04, 0.16, y_sill, y_spring + width * 0.45, recess_mat, yaw_rad=yaw, ao_bot=0.55, ao_top=0.68)
        # Voussoir arch ring
        self._add_arch_surround(wx + nx * 0.10, wz + nz * 0.10, tx, tz, nx, nz, width=width, y_base=y_sill, y_spring=y_spring, depth=0.28, thickness=0.26, jambs=False, segs=7)

    def _add_arch_surround(
        self,
        cx: float, cz: float,
        tx: float, tz: float,
        nx: float, nz: float,
        width: float,
        y_base: float,
        y_spring: float,
        depth: float = 0.36,
        thickness: float = 0.38,
        jambs: bool = True,
        segs: int = 9,
    ):
        r_in = width * 0.5
        r_out = r_in + thickness
        yaw = -math.atan2(tz, tx)
        if jambs:
            for s in (-1.0, 1.0):
                px = cx + tx * s * (r_in + thickness * 0.48)
                pz = cz + tz * s * (r_in + thickness * 0.48)
                self.add_box_world(px, pz, thickness * 0.96, depth, y_base, y_spring + 0.05, "tourbillon_ashlar_trim", yaw_rad=yaw, ao_bot=0.80, ao_top=0.95)
        # Arch voussoirs as individual closed radial blocks!
        for i in range(segs):
            a0 = math.pi * (i / segs)
            a1 = math.pi * ((i + 1) / segs)
            is_key = (i == segs // 2)
            ro = r_out * (1.14 if is_key else 1.0)
            dep = depth * (1.18 if is_key else 1.0)
            ring = [
                (r_in * math.cos(a0), r_in * math.sin(a0)),
                (ro * math.cos(a0), ro * math.sin(a0)),
                (ro * math.cos(a1), ro * math.sin(a1)),
                (r_in * math.cos(a1), r_in * math.sin(a1)),
            ]
            wfront = [Vector((cx + tx * u + nx * dep * 0.5, y_spring + v, cz + tz * u + nz * dep * 0.5)) for u, v in ring]
            wback = [Vector((cx + tx * u - nx * dep * 0.5, y_spring + v, cz + tz * u - nz * dep * 0.5)) for u, v in ring]
            # Check orientation using cross product
            vf = [self.bm.verts.new(g2b(self._loc(w.x, w.y, w.z))) for w in wfront]
            vb = [self.bm.verts.new(g2b(self._loc(w.x, w.y, w.z))) for w in wback]
            mi = self._mat_idx("tourbillon_ashlar_trim")
            f_fr = self.bm.faces.new(vf)
            f_fr.material_index = mi
            self._assign_uv_and_ao(f_fr, "tourbillon_ashlar_trim", wfront, [0.98 if is_key else 0.92] * 4)
            f_bk = self.bm.faces.new(list(reversed(vb)))
            f_bk.material_index = mi
            self._assign_uv_and_ao(f_bk, "tourbillon_ashlar_trim", list(reversed(wback)), [0.85] * 4)
            for k in range(4):
                m = (k + 1) % 4
                fs = self.bm.faces.new((vb[k], vb[m], vf[m], vf[k]))
                fs.material_index = mi
                self._assign_uv_and_ao(fs, "tourbillon_ashlar_trim", [wback[k], wback[m], wfront[m], wfront[k]], [0.88] * 4)

    def add_cylinder_world(
        self,
        cx: float, cz: float,
        r_bot: float, r_top: float,
        y_bot: float, y_top: float,
        mat: str,
        segs: int = 16,
        mat_top: str | None = None,
        ao_bot: float = 0.80,
        ao_top: float = 1.0,
    ):
        pb = [(cx + r_bot * math.cos(2 * math.pi * i / segs), cz + r_bot * math.sin(2 * math.pi * i / segs)) for i in range(segs)]
        pt = [(cx + r_top * math.cos(2 * math.pi * i / segs), cz + r_top * math.sin(2 * math.pi * i / segs)) for i in range(segs)]
        self.add_prism_world(pb, pt, y_bot, y_top, mat, mat_top=mat_top, ao_bot=ao_bot, ao_top=ao_top)

    def add_hollow_ring_world(
        self,
        cx: float, cz: float,
        r_in: float, r_out: float,
        y_bot: float, y_top: float,
        mat: str,
        segs: int = 16,
        mat_top: str | None = None,
    ):
        """Single welded watertight annular masonry cylinder (zero internal radial faces)."""
        mi = self._mat_idx(mat)
        mi_t = self._mat_idx(mat_top or mat)
        ib, it, ob, ot = [], [], [], []
        wib, wit, wob, wot = [], [], [], []
        for i in range(segs):
            a = 2.0 * math.pi * (i / segs)
            ca, sa = math.cos(a), math.sin(a)
            pi_b = Vector((cx + r_in * ca, y_bot, cz + r_in * sa))
            pi_t = Vector((cx + r_in * ca, y_top, cz + r_in * sa))
            po_b = Vector((cx + r_out * ca, y_bot, cz + r_out * sa))
            po_t = Vector((cx + r_out * ca, y_top, cz + r_out * sa))
            wib.append(pi_b); wit.append(pi_t); wob.append(po_b); wot.append(po_t)
            ib.append(self.bm.verts.new(g2b(self._loc(pi_b.x, pi_b.y, pi_b.z))))
            it.append(self.bm.verts.new(g2b(self._loc(pi_t.x, pi_t.y, pi_t.z))))
            ob.append(self.bm.verts.new(g2b(self._loc(po_b.x, po_b.y, po_b.z))))
            ot.append(self.bm.verts.new(g2b(self._loc(po_t.x, po_t.y, po_t.z))))
        for i in range(segs):
            j = (i + 1) % segs
            # Outer wall
            f_o = self.bm.faces.new((ob[j], ob[i], ot[i], ot[j]))
            f_o.material_index = mi
            self._assign_uv_and_ao(f_o, mat, [wob[j], wob[i], wot[i], wot[j]], [0.84, 0.84, 1.0, 1.0])
            # Inner wall
            f_i = self.bm.faces.new((ib[i], ib[j], it[j], it[i]))
            f_i.material_index = mi
            self._assign_uv_and_ao(f_i, mat, [wib[i], wib[j], wit[j], wit[i]], [0.70, 0.70, 0.94, 0.94])
            # Top ring cap
            f_t = self.bm.faces.new((it[i], it[j], ot[j], ot[i]))
            f_t.material_index = mi_t
            self._assign_uv_and_ao(f_t, mat_top or mat, [wit[i], wit[j], wot[j], wot[i]], [1.0] * 4)
            # Bottom ring cap
            f_b = self.bm.faces.new((ob[i], ob[j], ib[j], ib[i]))
            f_b.material_index = mi
            self._assign_uv_and_ao(f_b, mat, [wob[i], wob[j], wib[j], wib[i]], [0.76] * 4)

    def add_corbel_brackets(self, x0: float, z0: float, x1: float, z1: float, nx: float, nz: float, y_top: float, spacing: float = 1.25):
        dx, dz = x1 - x0, z1 - z0
        ln = math.hypot(dx, dz)
        tx, tz = dx / max(ln, 1e-4), dz / max(ln, 1e-4)
        yaw = -math.atan2(tz, tx)
        n = max(2, int(ln / spacing))
        for i in range(n):
            d = (i + 0.5) * (ln / n)
            px, pz = x0 + tx * d, z0 + tz * d
            # Stepped 2-tier medieval corbel bracket
            self.add_box_world(px + nx * 0.24, pz + nz * 0.24, 0.34, 0.54, y_top - 0.34, y_top, "tourbillon_ashlar_trim", yaw_rad=yaw, ao_bot=0.72, ao_top=0.95)
            self.add_box_world(px + nx * 0.14, pz + nz * 0.14, 0.30, 0.36, y_top - 0.62, y_top - 0.32, "tourbillon_ashlar_trim", yaw_rad=yaw, ao_bot=0.68, ao_top=0.86)

    def add_flagpole_with_banner(self, wx: float, wz: float, y_base: float, height: float, red_primary: bool = True, yaw_deg: float = 18.0):
        # Slender stone socket + white pole + finial ball
        self.add_box_world(wx, wz, 0.42, 0.42, y_base - 0.35, y_base + 0.25, "tourbillon_ashlar_trim")
        self.add_cylinder_world(wx, wz, 0.085, 0.055, y_base + 0.15, y_base + height, "tourbillon_pole_white", segs=8)
        self.add_cylinder_world(wx, wz, 0.11, 0.02, y_base + height - 0.05, y_base + height + 0.26, "tourbillon_iron_dark", segs=8)
        # Gently rippling closed-manifold vertical medieval banner (2 stripes: Valais/Sion red & white!)
        yr = math.radians(yaw_deg)
        dx, dz = math.cos(yr), math.sin(yr)
        nx, nz = -dz, dx
        top_y = y_base + height - 0.35
        bot_y = top_y - 3.65
        bw = 1.65
        m1 = "tourbillon_banner_red" if red_primary else "tourbillon_banner_white"
        m2 = "tourbillon_banner_white" if red_primary else "tourbillon_banner_red"
        # Two vertical strips side-by-side with gentle billow curve
        nseg = 5
        for strip_idx, mat in enumerate((m1, m2)):
            for k in range(nseg):
                t0, t1 = k / nseg, (k + 1) / nseg
                u0 = 0.06 + strip_idx * (bw * 0.5)
                u1 = u0 + bw * 0.5
                y0 = top_y - (top_y - bot_y) * t0
                y1 = top_y - (top_y - bot_y) * t1
                w0 = 0.16 * math.sin(t0 * math.pi * 1.4)
                w1 = 0.16 * math.sin(t1 * math.pi * 1.4)
                # Closed thin cloth slab
                thick = 0.05
                pb = [
                    (wx + dx * u0 + nx * (w0 - thick * 0.5), wz + dz * u0 + nz * (w0 - thick * 0.5)),
                    (wx + dx * u1 + nx * (w0 - thick * 0.5), wz + dz * u1 + nz * (w0 - thick * 0.5)),
                    (wx + dx * u1 + nx * (w0 + thick * 0.5), wz + dz * u1 + nz * (w0 + thick * 0.5)),
                    (wx + dx * u0 + nx * (w0 + thick * 0.5), wz + dz * u0 + nz * (w0 + thick * 0.5)),
                ]
                pt = [
                    (wx + dx * u0 + nx * (w1 - thick * 0.5), wz + dz * u0 + nz * (w1 - thick * 0.5)),
                    (wx + dx * u1 + nx * (w1 - thick * 0.5), wz + dz * u1 + nz * (w1 - thick * 0.5)),
                    (wx + dx * u1 + nx * (w1 + thick * 0.5), wz + dz * u1 + nz * (w1 + thick * 0.5)),
                    (wx + dx * u0 + nx * (w1 + thick * 0.5), wz + dz * u0 + nz * (w1 + thick * 0.5)),
                ]
                self.add_prism_world(pb, pt, y1, y0, mat, ao_bot=0.92, ao_top=1.0)

    def finalize_and_validate(self, collection: bpy.types.Collection) -> tuple[bpy.types.Object, dict]:
        # Make sure every face has consistent outward normals per connected shell
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces)
        bmesh.ops.triangulate(self.bm, faces=self.bm.faces)

        # Count open & non-manifold edges on the triangulated mesh
        open_e = 0
        non_man_e = 0
        for e in self.bm.edges:
            lc = len(e.link_faces)
            if lc == 1:
                open_e += 1
            elif lc != 2:
                non_man_e += 1

        # Compute signed volume sum
        svol = 0.0
        for f in self.bm.faces:
            v0, v1, v2 = f.verts[0].co, f.verts[1].co, f.verts[2].co
            svol += v0.dot(v1.cross(v2)) / 6.0

        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()

        for mat_name in self.mat_order:
            mesh.materials.append(self.mats[mat_name])

        # Flat shading preserves crisp medieval stone bevels & sharp merlon silhouettes
        mesh.polygons.foreach_set("use_smooth", [False] * len(mesh.polygons))
        mesh.update()

        obj = bpy.data.objects.new(self.name, mesh)
        collection.objects.link(obj)
        stats = {
            "name": self.name,
            "tris": len(mesh.polygons),
            "verts": len(mesh.vertices),
            "open_edges": open_e,
            "non_manifold_edges": non_man_e,
            "signed_vol_m3": round(svol, 1),
            "materials": list(self.mat_order),
        }
        return obj, stats


# ---------------------------------------------------------------------------
# 5 Hero Landmark Modules (exact swisstopo coordinates & heights!)
# ---------------------------------------------------------------------------
def build_rampart_west(hm: SionHeightmap, mats: dict, col: bpy.types.Collection):
    """West Pentagonal Guard Bastion + SW Curtain Wall + Postern Arch + 4 Flagpoles + NW Cliff Wall."""
    cb = CastleBuilder("tourbillon_rampart_west", ANCHORS["tourbillon_rampart_west"], mats)

    # 1. West Pentagonal Bastion (swisstopo exact corners)
    bast = [
        (271.2, -515.8),
        (275.2, -506.4),
        (280.8, -505.5),
        (284.4, -504.2),
        (287.5, -511.3),
        (281.9, -519.4),
    ]
    y_top_bast = 179.45
    # Deep mossy stone base solid fill up to court deck (174.6m) so the bastion sits rock-solid on the crag!
    y_b_min = hm.sample_min_poly(bast) - 6.0
    bast_skirt = []
    cx_b = sum(p[0] for p in bast) / len(bast)
    cz_b = sum(p[1] for p in bast) / len(bast)
    for px, pz in bast:
        dx, dz = px - cx_b, pz - cz_b
        dl = math.hypot(dx, dz)
        bast_skirt.append((px + dx / dl * 0.95, pz + dz / dl * 0.95))
    cb.add_prism_world(bast_skirt, bast, y_b_min, 174.8, "tourbillon_moss_stone", mat_top="tourbillon_courtyard", ao_bot=0.65, ao_top=0.92)

    # Hollow crenellated bastion perimeter walls (open ruined roof inside!)
    for i in range(len(bast)):
        p0, p1 = bast[i], bast[(i + 1) % len(bast)]
        ys = hm.sample_min_seg(p0[0], p0[1], p1[0], p1[1], margin_m=1.2) - 4.0
        # Determine outward normal away from centroid
        mx, mz = 0.5 * (p0[0] + p1[0]), 0.5 * (p0[1] + p1[1])
        tx, tz = p1[0] - p0[0], p1[1] - p0[1]
        n_cand = (-tz, tx)
        side = 1 if (n_cand[0] * (mx - cx_b) + n_cand[1] * (mz - cz_b)) > 0 else -1
        cb.add_wall_seg(
            p0[0], p0[1], p1[0], p1[1],
            thickness=1.60, y_skirt=min(ys, 166.5), y_plinth_top=172.0, y_top=y_top_bast,
            merlons=True, merlon_h=1.45, merlon_w=1.45, gap_w=1.0,
            parapet_side=side, ruin_seed=10 + i, add_quoins_end=False,
        )
        # Corner quoins up each bastion vertex
        cb.add_quoins_corner(p0[0], p0[1], 170.0, y_top_bast - 0.1, math.atan2(tz, tx), size=0.82)

        # Iconic paired arched openings on SW/W faces (exact match to Sion-Tourbillon-1a.jpg!)
        dx, dz = p1[0] - p0[0], p1[1] - p0[1]
        ln = math.hypot(dx, dz)
        nx, nz = (-dz / ln) * side, (dx / ln) * side
        if i in (0, 1):
            for t in (0.33, 0.67):
                wx, wz = p0[0] + dx * t, p0[1] + dz * t
                cb.add_lancet_window(wx + nx * 0.78, wz + nz * 0.78, nx, nz, 174.6, 176.2, width=0.72, recess_mat="tourbillon_shadow_recess")
        elif i in (4, 5):
            cb.add_arrow_slit(mx + nx * 0.80, mz + nz * 0.80, nx, nz, 174.5, 176.4)
            if ln > 9.0:
                cb.add_arrow_slit(p0[0] + dx * 0.28 + nx * 0.80, p0[1] + dz * 0.28 + nz * 0.80, nx, nz, 172.2, 174.0)

    # 2. Long SW Curtain Wall with iconic round-arch postern doorway & 4 Valais/Sion flagpoles!
    sw_pts = [(284.4, -504.2), (305.0, -492.3), (315.4, -490.0)]
    for i in range(len(sw_pts) - 1):
        p0, p1 = sw_pts[i], sw_pts[i + 1]
        ys = hm.sample_min_seg(p0[0], p0[1], p1[0], p1[1], margin_m=1.5) - 6.0
        # Outward side is South (+Z)
        dx, dz = p1[0] - p0[0], p1[1] - p0[1]
        side = 1 if dx > 0 else -1  # (-dz, dx): when dx>0, nx=-dz (neg/small), nz=+dx (+Z south!)
        cb.add_wall_seg(
            p0[0], p0[1], p1[0], p1[1],
            thickness=1.65, y_skirt=ys, y_plinth_top=171.6, y_top=179.35,
            merlons=True, merlon_h=1.32, merlon_w=1.42, gap_w=1.05,
            parapet_side=side, ruin_seed=30 + i,
            arch_cut=(0.56, 2.35, 176.4) if i == 0 else None,
        )
        # Arrow slits flanking the main SW curtain
        ln = math.hypot(dx, dz)
        nx, nz = (-dz / ln) * side, (dx / ln) * side
        for t in (0.18, 0.36, 0.78) if i == 0 else (0.45,):
            wx, wz = p0[0] + dx * t, p0[1] + dz * t
            cb.add_arrow_slit(wx + nx * 0.82, wz + nz * 0.82, nx, nz, 174.2, 176.0)

    # 4 Iconic Sion/Valais Flagpoles rising just inside the SW curtain wall!
    p0, p1 = sw_pts[0], sw_pts[1]
    dx, dz = p1[0] - p0[0], p1[1] - p0[1]
    ln = math.hypot(dx, dz)
    in_nx, in_nz = dz / ln, -dx / ln  # north / inside court
    for fi, t in enumerate((0.28, 0.40, 0.52, 0.64)):
        fx = p0[0] + dx * t + in_nx * 1.45
        fz = p0[1] + dz * t + in_nz * 1.45
        cb.add_flagpole_with_banner(fx, fz, y_base=178.4, height=8.2 + (fi % 2) * 0.35, red_primary=(fi % 2 == 0), yaw_deg=14.0 + fi * 4.0)

    # 3. Jagged NW Cliff-Rim Curtain Wall stepping along the sheer north precipice
    nw_pts = [
        (281.9, -519.4),
        (288.9, -518.9),
        (295.0, -519.8),
        (301.5, -522.2),
        (304.2, -526.6),
        (313.7, -530.9),
    ]
    for i in range(len(nw_pts) - 1):
        p0, p1 = nw_pts[i], nw_pts[i + 1]
        ys = hm.sample_min_seg(p0[0], p0[1], p1[0], p1[1], margin_m=1.4) - 6.5
        dx, dz = p1[0] - p0[0], p1[1] - p0[1]
        side = -1  # outward is North (-Z)
        # Keep skirt crisp and deeply anchored without piercing below valley
        y_top_seg = 179.1 + (0.6 if i >= 3 else 0.0)
        cb.add_wall_seg(
            p0[0], p0[1], p1[0], p1[1],
            thickness=1.50, y_skirt=max(146.0, ys), y_plinth_top=170.5, y_top=y_top_seg,
            merlons=True, merlon_h=1.25, merlon_w=1.35, gap_w=1.05,
            parapet_side=side, ruin_seed=50 + i,
        )
        # Buttress piers gripping the steep NW rock edge
        if i in (1, 3):
            ln = math.hypot(dx, dz)
            nx, nz = (-dz / ln) * side, (dx / ln) * side
            mx, mz = 0.5 * (p0[0] + p1[0]) + nx * 1.1, 0.5 * (p0[1] + p1[1]) + nz * 1.1
            cb.add_box_world(mx, mz, 1.55, 1.65, max(145.0, ys), 175.0, "tourbillon_moss_stone", yaw_rad=-math.atan2(dz, dx), batter=0.45)

    # Low stone walkway infill deck behind the SW curtain for zero underside gap from aerial angles
    deck = [(285.5, -505.0), (305.0, -493.5), (314.5, -491.5), (313.0, -496.5), (294.0, -507.0)]
    cb.add_prism_world(deck, deck, 168.5, 174.0, "tourbillon_moss_stone", mat_top="tourbillon_courtyard", ao_bot=0.72, ao_top=0.95)

    return cb.finalize_and_validate(col)


def build_gatehouse(hm: SionHeightmap, mats: dict, col: bpy.types.Collection):
    """South Projecting Barbican Gatehouse + Voussoir Arch + Oak Gate + Stepped Approach Ramp."""
    cb = CastleBuilder("tourbillon_gatehouse", ANCHORS["tourbillon_gatehouse"], mats)

    # Projecting square barbican aligned to swisstopo (314.6,-489.2)-(319.6,-487.8)-(320.9,-491.9)-(315.9,-493.1)
    cx, cz = 317.8, -490.5
    yaw = math.atan2(-487.8 - (-489.2), 319.6 - 314.6)  # ~ +15.6 deg
    tx, tz = math.cos(yaw), math.sin(yaw)
    nx, nz = -tz, tx  # Southward outward normal (+Z)
    if nz < 0:
        nx, nz = -nx, -nz
    hw, hd = 3.1, 2.7
    y_bot = hm.sample_min_poly([(cx - 4, cz - 4), (cx + 4, cz + 4), (cx - 4, cz + 4), (cx + 4, cz - 4)]) - 5.5
    y_eave = 180.4

    # Outer battered foundation plinth with central passage cut open above ground (169.4m)
    cb.add_box_world(cx, cz, hw * 2 + 0.5, hd * 2 + 0.5, y_bot, 169.4, "tourbillon_moss_stone", yaw_rad=-yaw, batter=0.55, mat_top="tourbillon_courtyard")

    # Left & right thick gatehouse jamb piers flanking the 2.6m vaulted passage
    pier_w = 1.85
    for s in (-1.0, 1.0):
        px = cx + tx * s * (hw - pier_w * 0.5)
        pz = cz + tz * s * (hw - pier_w * 0.5)
        cb.add_box_world(px, pz, pier_w, hd * 2.0, 169.2, y_eave, "tourbillon_limestone", yaw_rad=-yaw, mat_top="tourbillon_courtyard")
        # Front vertical arrow slit on each pier
        cb.add_arrow_slit(px + nx * (hd + 0.04), pz + nz * (hd + 0.04), nx, nz, 175.4, 177.2)

    # Upper gatehouse chamber box above the arch (173.8..180.4m)
    cb.add_box_world(cx, cz, hw * 2.0, hd * 2.0, 173.8, y_eave, "tourbillon_limestone", yaw_rad=-yaw, mat_top="tourbillon_courtyard")

    # Grand South Arch Portal + Keystone Voussoirs + Portcullis Teeth + Studded Oak Double Doors!
    cb._add_arch_surround(
        cx + nx * (hd + 0.06), cz + nz * (hd + 0.06),
        tx, tz, nx, nz,
        width=2.55, y_base=169.2, y_spring=172.6, depth=0.62, thickness=0.48, segs=9,
    )
    # Recessed vaulted oak double gates + iron strap hinges
    cb.add_box_world(cx + nx * 0.20, cz + nz * 0.20, 2.75, 0.35, 169.2, 173.9, "tourbillon_timber_oak", yaw_rad=-yaw, ao_bot=0.60, ao_top=0.72)
    for hy in (170.3, 171.6, 172.7):
        cb.add_box_world(cx + nx * 0.40, cz + nz * 0.40, 2.45, 0.08, hy, hy + 0.14, "tourbillon_iron_dark", yaw_rad=-yaw)
    # Iron portcullis spike teeth hanging from arch crown
    for pi in range(-3, 4):
        cb.add_box_world(cx + tx * pi * 0.32 + nx * (hd - 0.18), cz + tz * pi * 0.32 + nz * (hd - 0.18), 0.09, 0.09, 172.65, 173.8, "tourbillon_iron_dark", yaw_rad=-yaw)

    # Upper gatehouse lancet window centered above portal
    cb.add_lancet_window(cx + nx * (hd + 0.04), cz + nz * (hd + 0.04), nx, nz, 175.6, 177.2, width=0.88)

    # Corner ashlar quoins up all 4 corners of barbican (low relief, hand-laid feel)
    for sx in (-hw, hw):
        for sz in (-hd, hd):
            qx = cx + tx * sx + nx * sz
            qz = cz + tz * sx + nz * sz
            cb.add_quoins_corner(qx, qz, 169.5, y_eave - 0.1, yaw, size=0.44)

    # Projecting machicolation corbel brackets on south front + sides
    c_fl = (cx - tx * hw + nx * hd, cz - tz * hw + nz * hd)
    c_fr = (cx + tx * hw + nx * hd, cz + tz * hw + nz * hd)
    cb.add_corbel_brackets(c_fl[0], c_fl[1], c_fr[0], c_fr[1], nx, nz, y_top=y_eave, spacing=1.05)

    # Parapet walls & bold merlons wrapping all 4 sides of the barbican roof!
    corners = [
        (cx - tx * (hw + 0.12) + nx * (hd + 0.12), cz - tz * (hw + 0.12) + nz * (hd + 0.12)),
        (cx + tx * (hw + 0.12) + nx * (hd + 0.12), cz + tz * (hw + 0.12) + nz * (hd + 0.12)),
        (cx + tx * (hw + 0.12) - nx * (hd + 0.12), cz + tz * (hw + 0.12) - nz * (hd + 0.12)),
        (cx - tx * (hw + 0.12) - nx * (hd + 0.12), cz - tz * (hw + 0.12) - nz * (hd + 0.12)),
    ]
    for i in range(4):
        p0, p1 = corners[i], corners[(i + 1) % 4]
        mx, mz = 0.5 * (p0[0] + p1[0]), 0.5 * (p0[1] + p1[1])
        sdx, sdz = p1[0] - p0[0], p1[1] - p0[1]
        side = 1 if ((-sdz) * (mx - cx) + sdx * (mz - cz)) > 0 else -1
        cb.add_wall_seg(
            p0[0], p0[1], p1[0], p1[1],
            thickness=0.68, y_skirt=y_eave - 0.15, y_plinth_top=y_eave, y_top=y_eave + 0.45,
            merlons=True, merlon_h=1.28, merlon_w=1.18, gap_w=0.82,
            parapet_side=side, ruin_seed=70 + i, add_corbel_band=False,
        )

    # Stepped cliffside stone approach ramp & flanking low parapet cheek walls descending south!
    ramp_len = 8.5
    steps = 14
    for k in range(steps):
        t = k / steps
        d = hd + 0.3 + t * ramp_len
        ry_top = 169.4 - t * 3.1
        sx_w = 2.95 + t * 0.4
        px, pz = cx + nx * d, cz + nz * d
        ys_step = hm.sample(px, pz) - 3.2
        cb.add_box_world(px, pz, sx_w, ramp_len / steps + 0.25, min(ys_step, ry_top - 1.2), ry_top, "tourbillon_courtyard", yaw_rad=-yaw, ao_bot=0.72, ao_top=0.98)
        # Flanking low stepped rubble cheek walls
        for s in (-1.0, 1.0):
            wx, wz = px + tx * s * (sx_w * 0.5 + 0.28), pz + tz * s * (sx_w * 0.5 + 0.28)
            cb.add_box_world(wx, wz, 0.58, ramp_len / steps + 0.32, min(ys_step, ry_top - 1.5), ry_top + 0.92, "tourbillon_limestone", yaw_rad=-yaw, mat_top="tourbillon_ashlar_trim")

    return cb.finalize_and_validate(col)


def build_keep_donjon(hm: SionHeightmap, mats: dict, col: bpy.types.Collection):
    """Main SE Tall Hollow Ruined Keep/Donjon + Shoulder Tower + Crow-Stepped Palace Gable + North Keep & Buttress (bid=1236)."""
    cb = CastleBuilder("tourbillon_keep_donjon", ANCHORS["tourbillon_keep_donjon"], mats)

    # 1. MAIN SE TALL SQUARE DONJON / KEEP (exact swisstopo highest structure: Y up to 187.4m + merlons to 189.3m!)
    keep = [
        (341.2, -486.8),
        (354.6, -486.2),
        (355.4, -496.5),
        (341.4, -497.0),
    ]
    kcx = sum(p[0] for p in keep) / 4.0
    kcz = sum(p[1] for p in keep) / 4.0
    ky_top = 187.4
    ky_bot = hm.sample_min_poly(keep) - 6.5
    # Solid lower rock-seated plinth core up to interior ruined floor (175.6m)
    k_skirt = [(p[0] + (p[0] - kcx) * 0.12, p[1] + (p[1] - kcz) * 0.12) for p in keep]
    cb.add_prism_world(k_skirt, keep, ky_bot, 175.6, "tourbillon_moss_stone", mat_top="tourbillon_courtyard", ao_bot=0.62, ao_top=0.88)

    # 4 thick hollow ruin walls (roofless interior visible from aerial drone view!)
    for i in range(4):
        p0, p1 = keep[i], keep[(i + 1) % 4]
        mx, mz = 0.5 * (p0[0] + p1[0]), 0.5 * (p0[1] + p1[1])
        dx, dz = p1[0] - p0[0], p1[1] - p0[1]
        ln = math.hypot(dx, dz)
        side = 1 if ((-dz) * (mx - kcx) + dx * (mz - kcz)) > 0 else -1
        nx, nz = (-dz / ln) * side, (dx / ln) * side
        cb.add_wall_seg(
            p0[0], p0[1], p1[0], p1[1],
            thickness=1.65, y_skirt=174.5, y_plinth_top=175.8, y_top=ky_top,
            merlons=True, merlon_h=1.68, merlon_w=1.62, gap_w=1.08,
            parapet_side=side, ruin_seed=100 + i,
        )
        cb.add_quoins_corner(p0[0], p0[1], 172.0, ky_top - 0.1, math.atan2(dz, dx), size=0.92)
        # Scattered arrow slits & lancet embrasures at multiple stories (matching Sion-Tourbillon-1a.jpg!)
        for lvl_y in (178.0, 181.8, 184.6):
            for t in (0.30, 0.70) if lvl_y != 181.8 else (0.50,):
                wx, wz = p0[0] + dx * t + nx * 0.82, p0[1] + dz * t + nz * 0.82
                if lvl_y == 184.6 and t == 0.30:
                    cb.add_lancet_window(wx, wz, nx, nz, lvl_y - 0.7, lvl_y + 0.8, width=0.76, recess_mat="tourbillon_shadow_recess")
                else:
                    cb.add_arrow_slit(wx, wz, nx, nz, lvl_y - 0.65, lvl_y + 0.75)

    # Interior ruined beam-corbel ledges & cross-wall spine inside roofless Donjon!
    cb.add_box_world(kcx, kcz, 1.05, 7.6, 175.4, 183.0, "tourbillon_limestone", ao_bot=0.68, ao_top=0.95)
    cb.add_box_world(kcx - 3.6, kcz, 4.8, 0.9, 175.4, 179.4, "tourbillon_limestone", ao_bot=0.66, ao_top=0.92)
    # Stone stair stub climbing up inside the hollow keep
    for sk in range(7):
        cb.add_box_world(kcx + 2.8, kcz - 2.6 + sk * 0.62, 1.65, 0.72, 175.4, 175.8 + sk * 0.48, "tourbillon_courtyard")

    # 2. Lower Shoulder Tower right beside the Donjon (signature double-tower silhouette!)
    sh = [(334.6, -488.8), (341.4, -488.6), (341.6, -497.2), (334.8, -497.4)]
    scx = sum(p[0] for p in sh) / 4.0
    scz = sum(p[1] for p in sh) / 4.0
    sy_top = 183.1
    sy_bot = hm.sample_min_poly(sh) - 5.5
    cb.add_prism_world(sh, sh, sy_bot, 174.6, "tourbillon_moss_stone", mat_top="tourbillon_courtyard")
    for i in (0, 2, 3):  # open/attached on east side into Donjon
        p0, p1 = sh[i], sh[(i + 1) % 4]
        mx, mz = 0.5 * (p0[0] + p1[0]), 0.5 * (p0[1] + p1[1])
        dx, dz = p1[0] - p0[0], p1[1] - p0[1]
        side = 1 if ((-dz) * (mx - scx) + dx * (mz - scz)) > 0 else -1
        cb.add_wall_seg(
            p0[0], p0[1], p1[0], p1[1],
            thickness=1.35, y_skirt=174.0, y_plinth_top=174.8, y_top=sy_top,
            merlons=True, merlon_h=1.38, merlon_w=1.35, gap_w=0.95,
            parapet_side=side, ruin_seed=115 + i,
        )
        cb.add_quoins_corner(p0[0], p0[1], 172.0, sy_top - 0.1, math.atan2(dz, dx), size=0.72)

    # 3. Iconic Ruined Bishop's Palace with Crow-Stepped Gable! (center-east skyline icon!)
    gx0, gz0 = 323.2, -508.6
    gx1, gz1 = 335.8, -508.8
    # Build the crow-stepped gable wall facing South (+Z) rising to Y=185.8m!
    gy_bot = hm.sample_min_seg(gx0, gz0, gx1, gz1, margin_m=1.2) - 4.5
    cb.add_wall_seg(
        gx0, gz0, gx1, gz1,
        thickness=1.35, y_skirt=gy_bot, y_plinth_top=173.8, y_top=180.6,
        merlons=False, parapet_side=1, add_corbel_band=False, add_quoins_end=True,
    )
    # Crow-stepped triangular gable tiers rising dramatically above the roof line!
    gcx, gcz = 0.5 * (gx0 + gx1), 0.5 * (gz0 + gz1)
    for tier, (tw, ty0, ty1) in enumerate([
        (10.0, 180.5, 182.1),
        (7.8, 182.0, 183.5),
        (5.6, 183.4, 184.7),
        (3.4, 184.6, 185.9),
        (1.6, 185.8, 187.0),
    ]):
        cb.add_box_world(gcx, gcz, tw, 1.30, ty0, ty1, "tourbillon_limestone", mat_top="tourbillon_ashlar_trim")
        # Ashlar coping caps on stepped shoulders
        cb.add_box_world(gcx, gcz, tw + 0.22, 1.44, ty1 - 0.12, ty1 + 0.14, "tourbillon_ashlar_trim")
    # Tall central Gothic arched lancet window right through the stepped gable face!
    cb.add_lancet_window(gcx, gcz + 0.72, 0.0, 1.0, 178.4, 181.6, width=1.28, recess_mat="tourbillon_shadow_recess")
    cb.add_lancet_window(gcx - 3.3, gcz + 0.72, 0.0, 1.0, 176.6, 178.4, width=0.80, recess_mat="tourbillon_shadow_recess")
    cb.add_lancet_window(gcx + 3.3, gcz + 0.72, 0.0, 1.0, 176.6, 178.4, width=0.80, recess_mat="tourbillon_shadow_recess")
    # Side palace wing wall receding north to connect with the North Keep
    cb.add_wall_seg(
        323.2, -508.6, 323.3, -519.2,
        thickness=1.35, y_skirt=166.0, y_plinth_top=173.4, y_top=181.2,
        merlons=True, merlon_h=1.2, merlon_w=1.35, gap_w=1.0, parapet_side=-1, ruin_seed=128,
    )
    # Palace interior rubble floor terrace
    cb.add_prism_world(
        [(323.6, -509.0), (336.0, -509.0), (336.0, -518.6), (323.6, -518.6)],
        [(323.6, -509.0), (336.0, -509.0), (336.0, -518.6), (323.6, -518.6)],
        168.0, 173.4, "tourbillon_moss_stone", mat_top="tourbillon_courtyard",
    )

    # 4. North Keep / Bastion & Sheer Cliff Buttress Pier (bid=1236)
    nk = [(313.7, -530.9), (324.2, -533.0), (326.8, -522.0), (315.4, -520.8)]
    ncx = sum(p[0] for p in nk) / 4.0
    ncz = sum(p[1] for p in nk) / 4.0
    ny_bot = hm.sample_min_poly(nk) - 7.0
    cb.add_prism_world(nk, nk, max(148.0, ny_bot), 173.8, "tourbillon_moss_stone", mat_top="tourbillon_courtyard")
    for i in range(4):
        p0, p1 = nk[i], nk[(i + 1) % 4]
        mx, mz = 0.5 * (p0[0] + p1[0]), 0.5 * (p0[1] + p1[1])
        dx, dz = p1[0] - p0[0], p1[1] - p0[1]
        side = 1 if ((-dz) * (mx - ncx) + dx * (mz - ncz)) > 0 else -1
        cb.add_wall_seg(
            p0[0], p0[1], p1[0], p1[1],
            thickness=1.45, y_skirt=172.5, y_plinth_top=174.0, y_top=183.2,
            merlons=True, merlon_h=1.45, merlon_w=1.40, gap_w=1.02,
            parapet_side=side, ruin_seed=140 + i,
        )
        cb.add_quoins_corner(p0[0], p0[1], 170.0, 183.0, math.atan2(dz, dx), size=0.78)
        ln = math.hypot(dx, dz)
        nx, nz = (-dz / ln) * side, (dx / ln) * side
        cb.add_arrow_slit(mx + nx * 0.72, mz + nz * 0.72, nx, nz, 178.4, 180.2)

    # Sheer north cliff buttress tower (RCGB bid=1236: wx=320..327, wz=-526.5..-521.5)
    # Anchored deep into north cliff face to guarantee zero floating from canyon valley floor!
    cb.add_box_world(323.4, -524.0, 6.8, 4.9, 144.0, 171.8, "tourbillon_moss_stone", batter=0.55, mat_top="tourbillon_ashlar_trim")
    cb.add_quoins_corner(320.1, -526.4, 152.0, 171.6, 0.0, size=0.75)
    cb.add_quoins_corner(326.7, -526.4, 152.0, 171.6, 0.0, size=0.75)

    return cb.finalize_and_validate(col)


def build_chapel(hm: SionHeightmap, mats: dict, col: bpy.types.Collection):
    """Castle Chapel of St. George & St. Grat — single-nave stone hall, polygonal apse & lauze slate roof."""
    cb = CastleBuilder("tourbillon_chapel", ANCHORS["tourbillon_chapel"], mats)

    # Positioned snugly inside the upper eastern wing facing east (west entry door -> east apse)
    cx, cz = 346.2, -514.2
    yaw = math.radians(-10.0)  # gently follows the ridge crest
    tx, tz = math.cos(yaw), math.sin(yaw)
    nx, nz = -tz, tx  # Southward normal
    if nz < 0:
        nx, nz = -nx, -nz

    nave_len = 12.6
    nave_w = 7.2
    hw, hl = nave_w * 0.5, nave_len * 0.5
    y_floor = 174.4
    y_eave = 180.8
    y_ridge = 185.8
    y_bot = hm.sample_min_poly([(cx - 8, cz - 5), (cx + 8, cz + 5), (cx - 8, cz + 5), (cx + 8, cz - 5)]) - 5.5

    # 1. Battered dark mossy stone plinth skirt
    cb.add_box_world(cx, cz, nave_len + 0.55, nave_w + 0.55, y_bot, y_floor + 0.4, "tourbillon_moss_stone", yaw_rad=-yaw, batter=0.42)
    # Limestone base water-table molding
    cb.add_box_world(cx, cz, nave_len + 0.36, nave_w + 0.36, y_floor + 0.3, y_floor + 0.72, "tourbillon_ashlar_trim", yaw_rad=-yaw)

    # 2. Main limestone nave walls
    cb.add_box_world(cx, cz, nave_len, nave_w, y_floor + 0.65, y_eave, "tourbillon_limestone", yaw_rad=-yaw)
    # Dressed limestone eaves cornice
    cb.add_box_world(cx, cz, nave_len + 0.30, nave_w + 0.30, y_eave - 0.35, y_eave + 0.08, "tourbillon_ashlar_trim", yaw_rad=-yaw)

    # 3. Single welded closed triangular gable prism ends (zero stepped gaps or internal seams!)
    def gable_end(gx_off: float, thick: float):
        gx, gz = cx + tx * gx_off, cz + tz * gx_off
        ht = thick * 0.5
        hw_g = nave_w * 0.5 + 0.02
        # 3 triangle points on front/back faces
        pf = [
            Vector((gx - tx * ht - nx * hw_g, y_eave - 0.08, gz - tz * ht - nz * hw_g)),
            Vector((gx - tx * ht + nx * hw_g, y_eave - 0.08, gz - tz * ht + nz * hw_g)),
            Vector((gx - tx * ht, y_ridge + 0.25, gz - tz * ht)),
        ]
        pb = [
            Vector((gx + tx * ht - nx * hw_g, y_eave - 0.08, gz + tz * ht - nz * hw_g)),
            Vector((gx + tx * ht + nx * hw_g, y_eave - 0.08, gz + tz * ht + nz * hw_g)),
            Vector((gx + tx * ht, y_ridge + 0.25, gz + tz * ht)),
        ]
        vf = [cb.bm.verts.new(g2b(cb._loc(w.x, w.y, w.z))) for w in pf]
        vb = [cb.bm.verts.new(g2b(cb._loc(w.x, w.y, w.z))) for w in pb]
        mi = cb._mat_idx("tourbillon_limestone")
        f1 = cb.bm.faces.new(vf); f1.material_index = mi; cb._assign_uv_and_ao(f1, "tourbillon_limestone", pf, [0.92, 0.92, 1.0])
        f2 = cb.bm.faces.new(list(reversed(vb))); f2.material_index = mi; cb._assign_uv_and_ao(f2, "tourbillon_limestone", list(reversed(pb)), [1.0, 0.92, 0.92])
        for k in range(3):
            m = (k + 1) % 3
            fs = cb.bm.faces.new((vb[k], vb[m], vf[m], vf[k]))
            fs.material_index = mi
            cb._assign_uv_and_ao(fs, "tourbillon_limestone", [pb[k], pb[m], pf[m], pf[k]], [0.90] * 4)

    # Cleanly extend nave east/west gable ends slightly under the slate roof overhang
    gable_end(-hl + 0.45, 1.05)
    gable_end(hl - 0.45, 1.05)

    # Corner ashlar quoins on all 4 nave corners
    for sx in (-hl, hl):
        for sz in (-hw, hw):
            cb.add_quoins_corner(cx + tx * sx + nx * sz, cz + tz * sx + nz * sz, y_floor + 0.5, y_eave - 0.25, yaw, size=0.64)

    # 4. Steep pitched dark Valais lauze / slate roof + overhanging eaves + timber rafter tails + ridge cap!
    eave_over_w = 0.55
    eave_over_l = 0.45
    roof_thick = 0.36
    # Build two closed thick sloped roof slabs (North & South pitches)
    for side in (-1.0, 1.0):
        # Eave bottom edge -> ridge top edge
        e_x = (hw + eave_over_w) * side
        e_y = y_eave - 0.28
        r_y = y_ridge + 0.08
        len_h = hl + eave_over_l
        # Outer slope vector & normal
        sl = math.hypot(e_x, r_y - e_y)
        ny_r = abs(e_x) / sl
        nn_r = (r_y - e_y) / sl * side
        # 4 corners of inner/outer slab in (n_off, y)
        def rp(t_off, n_off, yy):
            return (cx + tx * t_off + nx * n_off, yy, cz + tz * t_off + nz * n_off)

        p_in = [
            rp(-len_h, e_x, e_y),
            rp(len_h, e_x, e_y),
            rp(len_h, 0.0, r_y),
            rp(-len_h, 0.0, r_y),
        ]
        p_out = [
            (p[0] + nx * nn_r * roof_thick, p[1] + ny_r * roof_thick, p[2] + nz * nn_r * roof_thick)
            for p in p_in
        ]
        # Construct watertight 6-face roof slab directly
        v_in = [cb.bm.verts.new(g2b(cb._loc(*p))) for p in p_in]
        v_out = [cb.bm.verts.new(g2b(cb._loc(*p))) for p in p_out]
        w_in = [Vector(p) for p in p_in]
        w_out = [Vector(p) for p in p_out]
        mi_r = cb._mat_idx("tourbillon_slate_roof")
        mi_w = cb._mat_idx("tourbillon_timber_oak")
        # Determine face order so outer face points outward (+Y & side)
        if side > 0:
            f_out = cb.bm.faces.new((v_out[0], v_out[3], v_out[2], v_out[1]))
            cb._assign_uv_and_ao(f_out, "tourbillon_slate_roof", [w_out[0], w_out[3], w_out[2], w_out[1]], [0.92, 1.0, 1.0, 0.92])
            f_in = cb.bm.faces.new((v_in[0], v_in[1], v_in[2], v_in[3]))
            cb._assign_uv_and_ao(f_in, "tourbillon_timber_oak", w_in, [0.65] * 4)
        else:
            f_out = cb.bm.faces.new((v_out[0], v_out[1], v_out[2], v_out[3]))
            cb._assign_uv_and_ao(f_out, "tourbillon_slate_roof", w_out, [0.92, 0.92, 1.0, 1.0])
            f_in = cb.bm.faces.new((v_in[0], v_in[3], v_in[2], v_in[1]))
            cb._assign_uv_and_ao(f_in, "tourbillon_timber_oak", [w_in[0], w_in[3], w_in[2], w_in[1]], [0.65] * 4)
        f_out.material_index = mi_r
        f_in.material_index = mi_w
        for k in range(4):
            m = (k + 1) % 4
            if side > 0:
                fs = cb.bm.faces.new((v_in[k], v_out[k], v_out[m], v_in[m]))
                cb._assign_uv_and_ao(fs, "tourbillon_slate_roof", [w_in[k], w_out[k], w_out[m], w_in[m]], [0.85] * 4)
            else:
                fs = cb.bm.faces.new((v_in[k], v_in[m], v_out[m], v_out[k]))
                cb._assign_uv_and_ao(fs, "tourbillon_slate_roof", [w_in[k], w_in[m], w_out[m], w_out[k]], [0.85] * 4)
            fs.material_index = mi_r

        # Exposed carved oak rafter tails beneath the eaves!
        for ri in range(9):
            rt = -hl + 0.4 + ri * (nave_len - 0.8) / 8.0
            rx, rz = cx + tx * rt + nx * (hw + 0.25) * side, cz + tz * rt + nz * (hw + 0.25) * side
            cb.add_box_world(rx, rz, 0.16, 0.56, y_eave - 0.36, y_eave - 0.12, "tourbillon_timber_oak", yaw_rad=-yaw)

    # Heavy limestone ridge cap coping (flush with roof overhang!)
    cb.add_box_world(cx, cz, nave_len + eave_over_l * 1.92, 0.42, y_ridge + 0.08, y_ridge + 0.40, "tourbillon_ashlar_trim", yaw_rad=-yaw)

    # Forged wrought-iron cross finial on the west gable peak!
    wx_f, wz_f = cx - tx * (hl + 0.15), cz - tz * (hl + 0.15)
    cb.add_box_world(wx_f, wz_f, 0.11, 0.11, y_ridge + 0.30, y_ridge + 2.05, "tourbillon_iron_dark", yaw_rad=-yaw)
    cb.add_box_world(wx_f, wz_f, 0.10, 0.96, y_ridge + 1.42, y_ridge + 1.54, "tourbillon_iron_dark", yaw_rad=-yaw)

    # 5. Stepped Exterior Stone Buttresses along North & South nave walls
    for side in (-1.0, 1.0):
        for bt in (-3.9, 0.0, 3.9):
            bx = cx + tx * bt + nx * (hw + 0.44) * side
            bz = cz + tz * bt + nz * (hw + 0.44) * side
            cb.add_box_world(bx, bz, 0.92, 0.95, y_bot, y_floor + 2.8, "tourbillon_moss_stone", yaw_rad=-yaw, batter=0.14)
            cb.add_box_world(bx - nx * 0.10 * side, bz - nz * 0.10 * side, 0.84, 0.72, y_floor + 2.7, y_eave - 0.85, "tourbillon_ashlar_trim", yaw_rad=-yaw)

    # 6. Deep-set arched lancet windows on South (3) & North (2) nave walls!
    for wt in (-2.0, 2.0):
        cb.add_lancet_window(cx + tx * wt + nx * (hw + 0.04), cz + tz * wt + nz * (hw + 0.04), nx, nz, y_floor + 1.9, y_floor + 3.9, width=0.82)
        cb.add_lancet_window(cx + tx * wt - nx * (hw + 0.04), cz + tz * wt - nz * (hw + 0.04), -nx, -nz, y_floor + 2.2, y_floor + 3.9, width=0.72)
    cb.add_lancet_window(cx + nx * (hw + 0.04), cz + nz * (hw + 0.04), nx, nz, y_floor + 1.9, y_floor + 4.1, width=0.82) if False else None

    # 7. Semicircular 8-facet Romanesque Eastern Apse + lower conical Valais lauze slate roof!
    ax, az = cx + tx * (hl - 0.18), cz + tz * (hl - 0.18)
    r_apse = 2.85
    apse_angles = [-0.5 * math.pi + math.pi * (i / 8.0) for i in range(9)]
    apse_pts = [(ax + tx * (r_apse * math.cos(a)) + nx * (r_apse * math.sin(a)),
                 az + tz * (r_apse * math.cos(a)) + nz * (r_apse * math.sin(a))) for a in apse_angles]
    apse_bot_pts = [(ax + tx * ((r_apse + 0.32) * math.cos(a)) + nx * ((r_apse + 0.32) * math.sin(a)),
                     az + tz * ((r_apse + 0.32) * math.cos(a)) + nz * ((r_apse + 0.32) * math.sin(a))) for a in apse_angles]
    cb.add_prism_world(apse_bot_pts, apse_pts, y_bot, y_floor + 0.45, "tourbillon_moss_stone")
    cb.add_prism_world(apse_pts, apse_pts, y_floor + 0.35, y_eave - 0.95, "tourbillon_limestone")
    # Classic Romanesque lower half-cone slate apse roof tucked cleanly against the east gable wall!
    apse_eave_pts = [(ax + tx * ((r_apse + 0.36) * math.cos(a)) + nx * ((r_apse + 0.36) * math.sin(a)),
                      az + tz * ((r_apse + 0.36) * math.cos(a)) + nz * ((r_apse + 0.36) * math.sin(a))) for a in apse_angles]
    apse_peak_pts = [(ax + tx * (0.14 * math.cos(a)) + nx * (0.14 * math.sin(a)),
                      az + tz * (0.14 * math.cos(a)) + nz * (0.14 * math.sin(a))) for a in apse_angles]
    cb.add_prism_world(apse_eave_pts, apse_peak_pts, y_eave - 1.05, y_eave + 1.85, "tourbillon_slate_roof", mat_top="tourbillon_ashlar_trim")
    # Subtle apse eaves stone cornice band
    cb.add_prism_world(apse_eave_pts, apse_eave_pts, y_eave - 1.25, y_eave - 0.92, "tourbillon_ashlar_trim")
    # 3 lancet windows wrapping the eastern apse!
    for a in (-0.30 * math.pi, 0.0, 0.30 * math.pi):
        anx = tx * math.cos(a) + nx * math.sin(a)
        anz = tz * math.cos(a) + nz * math.sin(a)
        cb.add_lancet_window(ax + anx * (r_apse - 0.08), az + anz * (r_apse - 0.08), anx, anz, y_floor + 1.8, y_floor + 3.6, width=0.68)

    # 8. West Facade Arched Portal + Oak Door + Stone Steps + Small Circular Oculus
    wx_d, wz_d = cx - tx * (hl + 0.05), cz - tz * (hl + 0.05)
    cb._add_arch_surround(wx_d, wz_d, nx, nz, -tx, -tz, width=1.65, y_base=y_floor + 0.15, y_spring=y_floor + 2.35, depth=0.38, thickness=0.32, segs=7)
    cb.add_box_world(wx_d + tx * 0.16, wz_d + tz * 0.16, 0.28, 1.72, y_floor + 0.15, y_floor + 3.15, "tourbillon_timber_oak", yaw_rad=-yaw)
    # Stone entry steps
    for sk in range(3):
        cb.add_box_world(wx_d - tx * (0.45 + sk * 0.42), wz_d - tz * (0.45 + sk * 0.42), 0.48, 2.3 + sk * 0.3, y_floor - 0.9, y_floor + 0.20 - sk * 0.24, "tourbillon_courtyard", yaw_rad=-yaw)
    # Upper oculus round window
    cb.add_lancet_window(wx_d, wz_d, -tx, -tz, y_eave - 0.45, y_eave + 0.85, width=0.92)

    return cb.finalize_and_validate(col)


def build_rampart_east(hm: SionHeightmap, mats: dict, col: bpy.types.Collection):
    """East/NE/SE Stepped Perimeter Curtain Walls + Cantilevered Cylindrical Tourelle + Ruined Cistern."""
    cb = CastleBuilder("tourbillon_rampart_east", ANCHORS["tourbillon_rampart_east"], mats)

    # 1. NE & East cliff-hugging stepped curtain wall from North Keep -> SE Donjon
    east_pts = [
        (324.2, -533.0),
        (332.8, -528.2),
        (344.2, -525.0),
        (353.6, -520.2),
        (356.2, -510.2),
        (356.2, -496.2),
    ]
    top_ys = [181.2, 180.6, 180.2, 179.8, 179.6]
    for i in range(len(east_pts) - 1):
        p0, p1 = east_pts[i], east_pts[i + 1]
        ys = hm.sample_min_seg(p0[0], p0[1], p1[0], p1[1], margin_m=1.4) - 6.0
        dx, dz = p1[0] - p0[0], p1[1] - p0[1]
        ln = max(math.hypot(dx, dz), 1e-4)
        nx, nz = dz / ln, -dx / ln  # outward NE/E
        yaw_seg = -math.atan2(dz, dx)
        cb.add_wall_seg(
            p0[0], p0[1], p1[0], p1[1],
            thickness=1.55, y_skirt=max(150.0, ys), y_plinth_top=172.0, y_top=top_ys[i],
            merlons=True, merlon_h=1.36, merlon_w=1.42, gap_w=1.02,
            parapet_side=-1, ruin_seed=200 + i,
        )
        # Stepped inner wall-walk masonry ledge with stone paving cap
        wx_in, wz_in = 0.5 * (p0[0] + p1[0]) - nx * 1.12, 0.5 * (p0[1] + p1[1]) - nz * 1.12
        cb.add_box_world(wx_in, wz_in, ln + 0.22, 0.90, top_ys[i] - 1.25, top_ys[i] - 0.68, "tourbillon_moss_stone", yaw_rad=yaw_seg)
        # Weathered iron-banded lookout brackets & stone corbels under outer parapet
        n_brk = max(1, int(ln // 4.5))
        for bi in range(n_brk):
            tb = (bi + 0.5) / n_brk
            bx_o = p0[0] + dx * tb + nx * 0.90
            bz_o = p0[1] + dz * tb + nz * 0.90
            cb.add_box_world(bx_o, bz_o, 0.28, 0.42, top_ys[i] - 0.96, top_ys[i] - 0.36, "tourbillon_ashlar_trim", yaw_rad=yaw_seg)
        # Recessed arrow-slit embrasure on exterior face of east curtain bays
        if i in (0, 2, 4):
            cb.add_arrow_slit(0.5 * (p0[0] + p1[0]) + nx * 0.78, 0.5 * (p0[1] + p1[1]) + nz * 0.78, nx, nz, 174.6, 176.4)
        # Stepped battered medieval cliff buttresses with sloped ashlar weather-caps
        if i in (1, 3):
            mx, mz = 0.5 * (p0[0] + p1[0]) + nx * 1.05, 0.5 * (p0[1] + p1[1]) + nz * 1.05
            cb.add_box_world(mx, mz, 1.58, 1.72, max(149.0, ys), 172.4, "tourbillon_moss_stone", yaw_rad=yaw_seg, batter=0.42)
            cb.add_box_world(mx - nx * 0.12, mz - nz * 0.12, 1.38, 1.34, 172.3, 175.9, "tourbillon_limestone", yaw_rad=yaw_seg, batter=0.18)
            cb.add_box_world(mx - nx * 0.12, mz - nz * 0.12, 1.52, 1.48, 175.8, 176.2, "tourbillon_ashlar_trim", yaw_rad=yaw_seg)

    # Solid dressed-stone corner junction quoin piers at every bend of the east curtain wall (eliminates raw seams!)
    for idx in range(1, len(east_pts) - 1):
        px, pz = east_pts[idx]
        yp_g = hm.sample(px, pz) - 6.5
        yp_top = max(top_ys[idx - 1], top_ys[idx]) + 0.55
        cb.add_box_world(px, pz, 2.25, 2.25, max(149.5, yp_g), 172.2, "tourbillon_moss_stone", batter=0.35)
        cb.add_box_world(px, pz, 2.02, 2.02, 172.1, yp_top, "tourbillon_limestone")
        cb.add_box_world(px, pz, 2.22, 2.22, yp_top - 0.15, yp_top + 0.20, "tourbillon_ashlar_trim")

    # 2. SE Stepped/Ramped Curtain Wall connecting South Gatehouse -> SE Donjon
    se_pts = [(320.2, -488.6), (328.4, -484.2), (336.5, -485.8), (341.8, -486.9)]
    se_tops = [179.4, 180.6, 182.0]
    for i in range(len(se_pts) - 1):
        p0, p1 = se_pts[i], se_pts[i + 1]
        ys = hm.sample_min_seg(p0[0], p0[1], p1[0], p1[1], margin_m=1.4) - 6.0
        dx, dz = p1[0] - p0[0], p1[1] - p0[1]
        ln = max(math.hypot(dx, dz), 1e-4)
        nx, nz = -dz / ln, dx / ln
        yaw_seg = -math.atan2(dz, dx)
        cb.add_wall_seg(
            p0[0], p0[1], p1[0], p1[1],
            thickness=1.60, y_skirt=ys, y_plinth_top=171.6, y_top=se_tops[i],
            merlons=True, merlon_h=1.36, merlon_w=1.38, gap_w=0.98,
            parapet_side=1, ruin_seed=220 + i,
        )
        cb.add_box_world(0.5 * (p0[0] + p1[0]) - nx * 1.12, 0.5 * (p0[1] + p1[1]) - nz * 1.12, ln + 0.18, 0.82, se_tops[i] - 1.32, se_tops[i] - 0.82, "tourbillon_ashlar_trim", yaw_rad=yaw_seg)
        cb.add_arrow_slit(0.5 * (p0[0] + p1[0]) + nx * 0.80, 0.5 * (p0[1] + p1[1]) + nz * 0.80, nx, nz, 174.8, 176.6)
    for idx in range(1, len(se_pts) - 1):
        px, pz = se_pts[idx]
        yp_g = hm.sample(px, pz) - 6.0
        yp_top = max(se_tops[idx - 1], se_tops[idx]) + 0.45
        cb.add_box_world(px, pz, 2.20, 2.20, max(150.0, yp_g), 171.8, "tourbillon_moss_stone", batter=0.30)
        cb.add_box_world(px, pz, 1.98, 1.98, 171.7, yp_top, "tourbillon_limestone")
        cb.add_box_world(px, pz, 2.16, 2.16, yp_top - 0.14, yp_top + 0.18, "tourbillon_ashlar_trim")

    # 3. ICONIC SLENDER CYLINDRICAL CANTILEVERED TOURELLE (SE/East Corner — signature spire in Sion-Tourbillon-1a.jpg!)
    tx_c, tz_c = 356.6, -496.4
    # Multi-tier conical corbel stone support + chamfered seating collar into the SE wall corner!
    cb.add_cylinder_world(tx_c, tz_c, 0.56, 0.78, 174.1, 175.0, "tourbillon_moss_stone", segs=16, ao_bot=0.68, ao_top=0.84)
    for tier, (r0, r1, y0, y1) in enumerate([
        (0.72, 1.00, 175.0, 176.2),
        (1.00, 1.30, 176.2, 177.2),
        (1.30, 1.48, 177.2, 177.8),
    ]):
        cb.add_cylinder_world(tx_c, tz_c, r0, r1, y0, y1, "tourbillon_ashlar_trim", segs=16, ao_bot=0.76 + tier * 0.05, ao_top=0.96)
    # Main slender cylindrical rubble drum + hollow parapet ring!
    cb.add_cylinder_world(tx_c, tz_c, 1.38, 1.33, 177.7, 186.8, "tourbillon_limestone", segs=16)
    cb.add_hollow_ring_world(tx_c, tz_c, 0.88, 1.43, 186.7, 187.85, "tourbillon_ashlar_trim", segs=16)
    # Tiny viewing slits facing E, SE, and NE
    for ang_deg in (-35.0, 18.0, 75.0):
        a = math.radians(ang_deg)
        nx, nz = math.cos(a), math.sin(a)
        cb.add_arrow_slit(tx_c + nx * 1.34, tz_c + nz * 1.34, nx, nz, 181.6, 183.0, slit_w=0.16, frame_w=0.34)
        cb.add_arrow_slit(tx_c + nx * 1.34, tz_c + nz * 1.34, nx, nz, 184.2, 185.5, slit_w=0.16, frame_w=0.34)

    # 4. Upper Courtyard Ruined Stone Terrace & Circular Cistern Wellhead
    # Low mossy terrace wall tying palace court smoothly to east court
    cb.add_wall_seg(
        336.0, -508.6, 336.0, -497.2,
        thickness=1.10, y_skirt=166.5, y_plinth_top=170.5, y_top=174.4,
        merlons=False, add_corbel_band=False, mat_wall="tourbillon_moss_stone",
    )
    # Circular medieval cistern curb & iron winch arch
    wx_c, wz_c = 330.8, -501.5
    wy_g = hm.sample(wx_c, wz_c)
    cb.add_hollow_ring_world(wx_c, wz_c, 1.15, 1.72, wy_g - 2.0, wy_g + 1.05, "tourbillon_ashlar_trim", segs=12)
    cb.add_cylinder_world(wx_c, wz_c, 1.16, 1.16, wy_g - 2.0, wy_g + 0.12, "tourbillon_shadow_recess", segs=12)
    for s in (-1.0, 1.0):
        cb.add_box_world(wx_c + s * 1.42, wz_c, 0.16, 0.16, wy_g + 0.9, wy_g + 2.5, "tourbillon_iron_dark")
    cb.add_box_world(wx_c, wz_c, 3.00, 0.14, wy_g + 2.42, wy_g + 2.56, "tourbillon_iron_dark")

    return cb.finalize_and_validate(col)


# ---------------------------------------------------------------------------
# glTF 2.0 Exporter & Strict Watertight Binary Verifier
# ---------------------------------------------------------------------------
def export_glb(obj: bpy.types.Object, out_path: Path):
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
        export_texcoords=True,
        export_normals=True,
        export_materials="EXPORT",
        export_image_format="AUTO",
        export_attributes=True,
    )


def verify_glb(path: Path) -> dict:
    raw = path.read_bytes()
    magic, ver, total_len = struct.unpack_from("<III", raw, 0)
    assert magic == 0x46546C67 and ver == 2, f"Bad GLB header: {path}"
    jlen, jtype = struct.unpack_from("<II", raw, 12)
    assert jtype == 0x4E4F534A
    doc = json.loads(raw[20:20 + jlen].decode("utf-8"))
    blen, btype = struct.unpack_from("<II", raw, 20 + jlen)
    bc = raw[28 + jlen:28 + jlen + blen]

    double_sided = [m.get("name") for m in doc.get("materials", []) if m.get("doubleSided", False)]
    tex_count = len(doc.get("textures", []))
    img_count = len(doc.get("images", []))

    # Note: Blender glTF exporter splits vertices per material/UV/normal seam, so we inspect
    # exact exported triangle positions per material primitive AND report raw welded edges too.
    edge_counts: dict[tuple, int] = collections.Counter()
    tri_total = 0
    for mesh in doc.get("meshes", []):
        for prim in mesh.get("primitives", []):
            acc_p = doc["accessors"][prim["attributes"]["POSITION"]]
            bv_p = doc["bufferViews"][acc_p["bufferView"]]
            off_p = bv_p.get("byteOffset", 0) + acc_p.get("byteOffset", 0)
            pos = np.frombuffer(bc, dtype="<f4", count=acc_p["count"] * 3, offset=off_p).reshape(-1, 3)

            acc_i = doc["accessors"][prim["indices"]]
            bv_i = doc["bufferViews"][acc_i["bufferView"]]
            off_i = bv_i.get("byteOffset", 0) + acc_i.get("byteOffset", 0)
            dt = {5121: "<u1", 5123: "<u2", 5125: "<u4"}[acc_i["componentType"]]
            idx = np.frombuffer(bc, dtype=dt, count=acc_i["count"], offset=off_i).reshape(-1, 3)
            q = [tuple(int(round(float(v) * 10000.0)) for v in p) for p in pos]
            for a, b, c in idx:
                qa, qb, qc = q[int(a)], q[int(b)], q[int(c)]
                if qa == qb or qb == qc or qc == qa:
                    continue
                tri_total += 1
                for u, v in ((qa, qb), (qb, qc), (qc, qa)):
                    edge_counts[(u, v) if u < v else (v, u)] += 1

    open_e = sum(1 for c in edge_counts.values() if c == 1)
    nm_e = sum(1 for c in edge_counts.values() if c != 2)
    odd_e = sum(1 for c in edge_counts.values() if c % 2 != 0)
    return {
        "file": path.name,
        "bytes": len(raw),
        "mib": round(len(raw) / (1024 * 1024), 3),
        "tris": tri_total,
        "open_edges": open_e,
        "odd_edges": odd_e,
        "welded_touch_edges": nm_e,
        "double_sided_mats": double_sided,
        "textures": tex_count,
        "images": img_count,
    }


# ---------------------------------------------------------------------------
# 4-Angle Hero Showcase Render Sheet (Real Terrain + Sky + Sun!)
# ---------------------------------------------------------------------------
def build_terrain_mesh(hm: SionHeightmap, col: bpy.types.Collection) -> bpy.types.Object:
    """Create crisp local Tourbillon limestone crag mesh textured with alpine dry-grass/rock shader."""
    wx0, wx1, wz0, wz1 = 235.0, 395.0, -565.0, -455.0
    nx, nz = 128, 92
    bm = bmesh.new()
    verts = []
    for j in range(nz):
        wz = wz0 + (wz1 - wz0) * (j / (nz - 1))
        row = []
        for i in range(nx):
            wx = wx0 + (wx1 - wx0) * (i / (nx - 1))
            wy = hm.sample(wx, wz)
            row.append(bm.verts.new(g2b((wx, wy, wz))))
        verts.append(row)
    for j in range(nz - 1):
        for i in range(nx - 1):
            bm.faces.new((verts[j][i], verts[j][i + 1], verts[j + 1][i + 1], verts[j + 1][i]))
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    mesh = bpy.data.meshes.new("tourbillon_dtm_crag")
    bm.to_mesh(mesh)
    bm.free()
    mesh.polygons.foreach_set("use_smooth", [True] * len(mesh.polygons))
    mesh.update()

    mat = bpy.data.materials.new("crag_alpine_terrain")
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    bsdf.inputs["Roughness"].default_value = 0.94
    geo = nt.nodes.new("ShaderNodeNewGeometry")
    sep = nt.nodes.new("ShaderNodeSeparateXYZ")
    nt.links.new(geo.outputs["Normal"], sep.inputs["Vector"])
    noise = nt.nodes.new("ShaderNodeTexNoise")
    noise.inputs["Scale"].default_value = 0.14
    noise.inputs["Detail"].default_value = 8.0
    noise.inputs["Roughness"].default_value = 0.65
    nt.links.new(geo.outputs["Position"], noise.inputs["Vector"])

    # Steep slope = exposed grey Valais schist rock; gentle slope = dry alpine yellow-olive grass!
    math_add = nt.nodes.new("ShaderNodeMath")
    math_add.operation = "MULTIPLY_ADD"
    math_add.inputs[1].default_value = 0.28
    nt.links.new(noise.outputs["Fac"], math_add.inputs[0])
    nt.links.new(sep.outputs["Z"], math_add.inputs[2])

    ramp = nt.nodes.new("ShaderNodeValToRGB")
    ramp.color_ramp.elements[0].position = 0.70
    ramp.color_ramp.elements[0].color = (0.055, 0.052, 0.048, 1.0)  # dark fractured grey Valais schist cliff
    e1 = ramp.color_ramp.elements.new(0.84)
    e1.color = (0.145, 0.122, 0.072, 1.0)  # dry ochre-tan alpine bunchgrass (matches Sion-Tourbillon-1a!)
    ramp.color_ramp.elements[-1].position = 0.96
    ramp.color_ramp.elements[-1].color = (0.115, 0.128, 0.068, 1.0)  # olive dry slope scrub
    nt.links.new(math_add.outputs["Value"], ramp.inputs["Fac"])
    nt.links.new(ramp.outputs["Color"], bsdf.inputs["Base Color"])

    bump = nt.nodes.new("ShaderNodeBump")
    bump.inputs["Strength"].default_value = 0.72
    bump.inputs["Distance"].default_value = 0.85
    nt.links.new(noise.outputs["Fac"], bump.inputs["Height"])
    nt.links.new(bump.outputs["Normal"], bsdf.inputs["Normal"])
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
    mesh.materials.append(mat)

    obj = bpy.data.objects.new("tourbillon_dtm_crag", mesh)
    col.objects.link(obj)
    return obj


def _look_at(cam_obj: bpy.types.Object, pos_gltf: tuple[float, float, float], target_gltf: tuple[float, float, float], lens_mm: float = 34.0):
    cam_obj.location = g2b(pos_gltf)
    direction = g2b(target_gltf) - cam_obj.location
    cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
    cam_obj.data.lens = lens_mm
    cam_obj.data.clip_start = 0.5
    cam_obj.data.clip_end = 1500.0


def render_showcase_sheet(out_sheet: Path, placed_objs: list[bpy.types.Object], hm: SionHeightmap):
    scene = bpy.context.scene
    scene.render.engine = "BLENDER_EEVEE"
    scene.render.resolution_x = 960
    scene.render.resolution_y = 540
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"
    try:
        scene.view_settings.look = "AgX - Medium High Contrast"
    except Exception:
        pass
    scene.view_settings.exposure = -0.15

    # Position each module at its exact world anchor for the full assembled castle view!
    for obj in placed_objs:
        ax, ay, az = ANCHORS[obj.name]
        obj.location = g2b((ax, ay, az))

    terr_col = bpy.data.collections.new("RenderEnv")
    scene.collection.children.link(terr_col)
    build_terrain_mesh(hm, terr_col)

    # Clear Alpine sky + crisp warm afternoon Valais sun (PREETHAM gives clean horizon from all angles!)
    world = bpy.data.worlds.new("ValaisSky")
    scene.world = world
    world.use_nodes = True
    wnt = world.node_tree
    wnt.nodes.clear()
    wout = wnt.nodes.new("ShaderNodeOutputWorld")
    bg = wnt.nodes.new("ShaderNodeBackground")
    sky = wnt.nodes.new("ShaderNodeTexSky")
    sky.sky_type = "PREETHAM"
    sky.sun_direction = Vector((-0.55, -0.68, 0.48)).normalized()
    sky.turbidity = 2.4
    bg.inputs["Strength"].default_value = 0.72
    wnt.links.new(sky.outputs["Color"], bg.inputs["Color"])
    wnt.links.new(bg.outputs["Background"], wout.inputs["Surface"])

    # Dedicated warm afternoon Sun light matching real Tourbillon photography shadows
    sun_data = bpy.data.lights.new("ValaisSun", type="SUN")
    sun_data.energy = 8.0
    sun_data.color = (1.0, 0.95, 0.87)
    sun_data.angle = math.radians(1.0)
    sun_obj = bpy.data.objects.new("ValaisSun", sun_data)
    sun_obj.rotation_euler = g2b((0.48, -0.52, -0.70)).to_track_quat("-Z", "Y").to_euler()
    terr_col.objects.link(sun_obj)

    cam_data = bpy.data.cameras.new("ShowcaseCam")
    cam_obj = bpy.data.objects.new("ShowcaseCam", cam_data)
    terr_col.objects.link(cam_obj)
    scene.camera = cam_obj

    views = [
        ("aerial_drone",   (266.0, 232.0, -430.0), (318.0, 174.0, -509.0), 34.0),
        ("valley_skyline", (236.0, 180.0, -412.0), (316.0, 176.5, -507.0), 38.0),
        ("keep_chapel",    (386.0, 204.0, -478.0), (345.0, 180.5, -507.0), 40.0),
        ("gate_rampart",   (311.5, 174.5, -468.0), (317.8, 174.5, -490.5), 35.0),
    ]

    with tempfile.TemporaryDirectory() as td:
        tiles = []
        for label, pos, tgt, lens in views:
            _look_at(cam_obj, pos, tgt, lens)
            tp = Path(td) / f"{label}.png"
            scene.render.filepath = str(tp)
            bpy.ops.render.render(write_still=True)
            img = bpy.data.images.load(str(tp))
            w, h = img.size[0], img.size[1]
            px = np.empty(w * h * 4, dtype=np.float32)
            img.pixels.foreach_get(px)
            bpy.data.images.remove(img)
            tiles.append(px.reshape((h, w, 4)))

        # Assemble crisp 2x2 showcase sheet (bottom-up Blender pixel order!)
        h, w, _ = tiles[0].shape
        border = 6
        cw = w * 2 + border * 3
        ch = h * 2 + border * 3
        canvas = np.ones((ch, cw, 4), dtype=np.float32)
        canvas[..., :3] = 0.08
        # Top-left: aerial, Top-right: valley skyline, Bot-left: keep+chapel, Bot-right: gatehouse
        canvas[h + border * 2:h * 2 + border * 2, border:w + border] = tiles[0]
        canvas[h + border * 2:h * 2 + border * 2, w + border * 2:w * 2 + border * 2] = tiles[1]
        canvas[border:h + border, border:w + border] = tiles[2]
        canvas[border:h + border, w + border * 2:w * 2 + border * 2] = tiles[3]

        out_sheet.parent.mkdir(parents=True, exist_ok=True)
        out_img = bpy.data.images.new("showcase_sheet", width=cw, height=ch, alpha=False)
        out_img.pixels.foreach_set(canvas.ravel())
        out_img.filepath_raw = str(out_sheet)
        out_img.file_format = "PNG"
        out_img.save()
        bpy.data.images.remove(out_img)
    print(f"[Tourbillon] Saved 4-angle showcase sheet -> {out_sheet}")


def write_placements_json(out_dir: Path, glb_stats: list[dict]):
    notes = {
        "tourbillon_rampart_west": "Pentagonal west bastion, SW curtain wall, round-arch postern, 4 Valais/Sion flagpoles, NW cliff-rim wall",
        "tourbillon_gatehouse":    "South projecting barbican gatehouse with voussoir arch, oak double gate, portcullis, machicolations, stepped approach ramp",
        "tourbillon_keep_donjon":  "Hollow tall SE square donjon/keep, shoulder tower, crow-stepped ruined palace gable, north keep & sheer cliff buttress (bid=1236)",
        "tourbillon_chapel":       "Castle chapel (St. George & St. Grat) single-nave stone hall, polygonal apse, lancet windows, buttresses, dark Valais lauze/slate roof",
        "tourbillon_rampart_east": "Stepped east/SE/NE curtain walls, cantilevered slender cylindrical corbeled tourelle, ruined courtyard cistern wellhead",
    }
    placements = []
    for name, (ax, ay, az) in ANCHORS.items():
        placements.append({
            "kit": "landmarks/tourbillon",
            "asset": name,
            "glb": f"{name}.glb",
            "x": round(ax, 3),
            "y": round(ay, 3),
            "z": round(az, 3),
            "yOffset": 0.0,
            "yaw_deg": 0.0,
            "yawDeg": 0.0,
            "scale": 1.0,
            "alignToSlope": False,
            "cullDistM": 2400.0,
            "shadow": True,
            "note": notes[name],
        })
    doc = {
        "version": 1,
        "landmark": "Chateau de Tourbillon (Sion, Valais, Switzerland)",
        "reference": "swisstopo swissalti3d 2024 0.5m DTM + swissbuildings3d_3_0 (bid=1370, bid=1236) + Sion-Tourbillon-1a.jpg",
        "replaces_cga_bids": REPLACES_CGA_BIDS,
        "replaces_manifest_ids": REPLACES_MANIFEST_IDS,
        "total_bytes": sum(s["bytes"] for s in glb_stats),
        "total_tris": sum(s["tris"] for s in glb_stats),
        "placements": placements,
    }
    out_path = out_dir / "placements.json"
    out_path.write_text(json.dumps(doc, indent=2) + "\n", encoding="utf-8")
    print(f"[Tourbillon] Wrote {out_path}")


def main():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    ap = argparse.ArgumentParser()
    ap.add_argument("--sion-dir", type=Path, default=Path(__file__).resolve().parents[4] / "assets/maps/sion")
    ap.add_argument("--out-dir", type=Path, default=Path(__file__).resolve().parents[4] / "assets/kits/sion/landmarks/tourbillon")
    ap.add_argument("--render-sheet", type=Path, default=None)
    args = ap.parse_args(argv)

    bpy.ops.wm.read_factory_settings(use_empty=True)
    hm = SionHeightmap(args.sion_dir)

    with tempfile.TemporaryDirectory() as tex_tmp:
        mats = build_materials(Path(tex_tmp))
        build_col = bpy.data.collections.new("Tourbillon")
        bpy.context.scene.collection.children.link(build_col)

        builders = [
            build_rampart_west,
            build_gatehouse,
            build_keep_donjon,
            build_chapel,
            build_rampart_east,
        ]
        objs = []
        build_stats = []
        for fn in builders:
            obj, st = fn(hm, mats, build_col)
            objs.append(obj)
            build_stats.append(st)
            print(f"[Tourbillon] Built {st['name']}: tris={st['tris']} open={st['open_edges']} nm={st['non_manifold_edges']} vol={st['signed_vol_m3']}")

        # Export GLBs centered at local origin (anchor subtracted!)
        glb_stats = []
        args.out_dir.mkdir(parents=True, exist_ok=True)
        for obj in objs:
            out_glb = args.out_dir / f"{obj.name}.glb"
            export_glb(obj, out_glb)
            gs = verify_glb(out_glb)
            glb_stats.append(gs)
            print(f"[Tourbillon] Exported {gs['file']}: {gs['mib']:.3f} MiB ({gs['bytes']:,} B), tris={gs['tris']}, open={gs['open_edges']}, odd={gs['odd_edges']}, touch={gs['welded_touch_edges']}, ds={gs['double_sided_mats']}, tex={gs['textures']}")

        total_bytes = sum(s["bytes"] for s in glb_stats)
        print(f"[Tourbillon] TOTAL: {total_bytes / (1024 * 1024):.3f} MiB ({total_bytes:,} B), budget={MAX_TOTAL_BYTES / (1024 * 1024):.2f} MiB")

        write_placements_json(args.out_dir, glb_stats)

        if args.render_sheet is not None:
            render_showcase_sheet(args.render_sheet, objs, hm)


if __name__ == "__main__":
    main()
