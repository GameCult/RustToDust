"""Deterministic Blender 5.3.1 generator for Cathédrale Notre-Dame de Sion (Notre-Dame du Glarier).

Real-world Sion reference (swisstopo RCGB v2 bid=1217 / manifest sion_1247 + Diocese of Sion):
  - World anchor (glTF Y-up): (-266.94, 35.80, -239.34), yawDeg = +25.37 deg (ENE-WSW nave axis)
  - Exact 64.1 m x 38.6 m footprint matching city_lod2_6_6.glb & bid=1217:
      * 12th-century Romanesque limestone porch-bell tower (clocher-porche) with Lombard pilaster
        strips, blind round-arch corbel friezes, recessed triple-stepped west portal with painted
        Trecento tympanum, 4 gilded clock dials, bifora belfry arcades with bronze bells, 4 corner
        stone gablet pinnacles, and post-1403 octagonal weathered terracotta-brick spire
        ("flèche en briques") with limestone corner ribs, 4 slate-capped lucarnes, and gilded
        orb + cross finial (total height ~49.2 m, matching swisstopo sion_1247 48.8 m!).
      * NW cloister/vestry stone wing joined flush north of the bell tower.
      * SW octagonal stair turret tucked in the re-entrant angle between tower and south aisle.
      * 15th-century late-Gothic 4-bay nave & lower side aisles with 3-tier stepped buttresses,
        recessed pointed-arch mullioned lancet windows with stained leaded glass, clerestory,
        steep dark Valaisan grey-blue slate roofs, and south entrance portal.
      * Crossing with slender octagonal slate/lead ridge flèche, longer north transept arm
        (Chapelle Saint-André), shorter chamfered south transept arm (Chapelle Sainte-Barbe).
      * Extended 2-bay choir & 5-sided polygonal apse with tall lancets & stepped buttresses.
  - Watertight stone plinth extending down to y_local = -3.8 m (3.14 m below min DTM 35.14 m).

Usage:
  "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
      --background --factory-startup \\
      --python tools/maps/sion/build_sion_cathedral.py -- \\
      --out-dir assets/kits/sion/landmarks/cathedral \\
      --render-dir <scratch_dir>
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

# ---------------------------------------------------------------------------
# World Placement & Contract (verified against RCGB bid=1217 / sion_1247)
# ---------------------------------------------------------------------------
ANCHOR_X = -266.94
ANCHOR_Y = 35.80
ANCHOR_Z = -239.34
YAW_DEG = 25.37
REPLACES_CGA_BIDS = [2201, 2223, 2244, 2268, 2286, 2288, 2302, 2313, 2332, 2357]
MAX_GLB_BYTES = 4 * 1024 * 1024

PLINTH_BOTTOM_Y = -3.8   # world 32.00 m -> 3.14 m below DTM min 35.14 m
PLINTH_TOP_Y = 0.42      # subtle low stone base kerb (real Notre-Dame du Glarier plaster meets ground cleanly)


# ---------------------------------------------------------------------------
# Coordinate Helpers: local glTF Y-up (+X East, +Y Up, +Z South) -> Blender Z-up
# ---------------------------------------------------------------------------
def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


# ---------------------------------------------------------------------------
# Fast Vectorized Noise & Procedural PBR Texture Synthesis (NumPy)
# ---------------------------------------------------------------------------
def _tileable_value_noise(h: int, w: int, gy: int, gx: int, seed: int) -> np.ndarray:
    rng = np.random.default_rng(seed)
    grid = rng.random((gy, gx), dtype=np.float32)
    yy = np.linspace(0.0, gy, h, endpoint=False, dtype=np.float32)
    xx = np.linspace(0.0, gx, w, endpoint=False, dtype=np.float32)
    iy = np.floor(yy).astype(np.int32)
    ix = np.floor(xx).astype(np.int32)
    fy = yy - iy
    fx = xx - ix
    # Smoothstep
    sy = fy * fy * (3.0 - 2.0 * fy)
    sx = fx * fx * (3.0 - 2.0 * fx)
    iy1 = (iy + 1) % gy
    ix1 = (ix + 1) % gx
    v00 = grid[iy[:, None], ix[None, :]]
    v10 = grid[iy[:, None], ix1[None, :]]
    v01 = grid[iy1[:, None], ix[None, :]]
    v11 = grid[iy1[:, None], ix1[None, :]]
    top = v00 * (1.0 - sx[None, :]) + v10 * sx[None, :]
    bot = v01 * (1.0 - sx[None, :]) + v11 * sx[None, :]
    return top * (1.0 - sy[:, None]) + bot * sy[:, None]


def _fbm(h: int, w: int, base_freq: int, octaves: int, seed: int) -> np.ndarray:
    out = np.zeros((h, w), dtype=np.float32)
    amp = 0.5
    tot = 0.0
    freq = base_freq
    for o in range(octaves):
        out += amp * _tileable_value_noise(h, w, max(2, freq), max(2, freq), seed + o * 37)
        tot += amp
        amp *= 0.5
        freq *= 2
    return out / max(tot, 1e-6)


def _height_to_normal(height: np.ndarray, strength: float) -> np.ndarray:
    # Wrap-around Sobel-like gradient for seamless tiling
    dx = (np.roll(height, -1, axis=1) - np.roll(height, 1, axis=1)) * strength
    dy = (np.roll(height, -1, axis=0) - np.roll(height, 1, axis=0)) * strength
    nx = -dx
    ny = dy  # OpenGL +Y up (Blender / glTF normal map convention)
    nz = np.ones_like(height)
    inv_len = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
    rgb = np.stack([(nx * inv_len) * 0.5 + 0.5, (ny * inv_len) * 0.5 + 0.5, (nz * inv_len) * 0.5 + 0.5], axis=-1)
    return np.clip(rgb, 0.0, 1.0)


def _save_image_compact(arr: np.ndarray, path: Path, fmt: str = "JPEG", quality: int = 86, is_data: bool = False):
    """Write float32 [H, W, 3] (top-to-bottom) to JPEG or PNG via Blender image API."""
    h, w, c = arr.shape
    assert c in (3, 4)
    # Blender expects bottom-to-top flat RGBA
    flipped = np.flipud(np.clip(arr, 0.0, 1.0))
    rgba = np.ones((h, w, 4), dtype=np.float32)
    rgba[..., :c] = flipped
    img = bpy.data.images.new(name=path.stem, width=w, height=h, alpha=(c == 4), float_buffer=False)
    img.colorspace_settings.name = "Non-Color" if is_data else "sRGB"
    img.pixels.foreach_set(rgba.ravel())
    img.filepath_raw = str(path)
    scene = bpy.context.scene
    prev_fmt = scene.render.image_settings.file_format
    prev_qual = scene.render.image_settings.quality
    scene.render.image_settings.file_format = fmt
    if fmt == "JPEG":
        scene.render.image_settings.quality = quality
        scene.render.image_settings.color_mode = "RGB"
    else:
        scene.render.image_settings.color_mode = "RGBA" if c == 4 else "RGB"
    img.save_render(str(path), scene=scene)
    scene.render.image_settings.file_format = prev_fmt
    scene.render.image_settings.quality = prev_qual
    bpy.data.images.remove(img)


def _generate_textures(tex_dir: Path) -> dict[str, dict[str, Path]]:
    tex_dir.mkdir(parents=True, exist_ok=True)
    files: dict[str, dict[str, Path]] = {}

    def save_set(name: str, base: np.ndarray, height: np.ndarray, rough: np.ndarray, norm_str: float = 2.6, fmt_base: str = "JPEG", q: int = 80, q_norm: int = 70, q_rough: int = 70):
        ext_b = ".jpg" if fmt_base == "JPEG" else ".png"
        pb = tex_dir / f"{name}_base{ext_b}"
        pn = tex_dir / f"{name}_norm.jpg"
        pr = tex_dir / f"{name}_rough.jpg"
        _save_image_compact(base, pb, fmt=fmt_base, quality=q, is_data=False)
        _save_image_compact(_height_to_normal(height, norm_str), pn, fmt="JPEG", quality=q_norm, is_data=True)
        # Downsample roughness to <=256px (glTF packs metallicRoughness as PNG; 256px saves ~900 KiB with zero visual loss!)
        rh, rw = rough.shape
        step_r = max(1, min(rh, rw) // 256)
        r_small = rough[::step_r, ::step_r]
        r3 = np.repeat(np.clip(r_small, 0.05, 0.99)[..., None], 3, axis=-1)
        _save_image_compact(r3, pr, fmt="JPEG", quality=q_rough, is_data=True)
        files[name] = {"base": pb, "norm": pn, "rough": pr}

    # 1. Warm Valaisan grey-ochre coursed limestone ashlar (buttresses, apse, NW annex)
    S = 512
    rows = 12
    yy = np.arange(S)[:, None] / float(S)
    xx = np.arange(S)[None, :] / float(S)
    ry = yy * rows
    row_i = np.floor(ry).astype(np.int32)
    ry_f = ry - row_i
    cols = 6
    rng = np.random.default_rng(101)
    row_off = rng.random(rows).astype(np.float32)
    cx = (xx + row_off[row_i]) * cols
    col_i = np.floor(cx).astype(np.int32) % cols
    cx_f = cx - np.floor(cx)
    blk_hash = rng.random((rows, cols)).astype(np.float32)
    blk_warm = rng.random((rows, cols)).astype(np.float32)
    blk_h = rng.random((rows, cols)).astype(np.float32)
    n_grain = _fbm(S, S, 18, 4, 11)
    n_macro = _fbm(S, S, 4, 3, 22)
    n_streak = _tileable_value_noise(S, S, 3, 24, 33) * 0.55 + _tileable_value_noise(S, S, 6, 52, 34) * 0.45
    n_moss = np.clip((_fbm(S, S, 8, 3, 35) - 0.64) * 1.4, 0.0, 0.22)
    my = np.minimum(ry_f, 1.0 - ry_f)
    mx = np.minimum(cx_f, 1.0 - cx_f)
    j_noise = (n_grain - 0.5) * 0.018
    mortar = np.clip(1.0 - np.minimum((my + j_noise) / 0.044, (mx + j_noise) / 0.028), 0.0, 1.0)
    # Rich stone-course variation + dark rain-runoff streaks + subtle lichen/moss
    b_tone = 0.45 + 0.14 * (blk_hash[row_i, col_i] - 0.5) + 0.12 * (n_macro - 0.5) + 0.08 * (n_grain - 0.5)
    warmth = blk_warm[row_i, col_i]
    stain = np.clip((n_streak - 0.44) * 0.58, 0.0, 0.24)
    base = np.stack([
        b_tone * (1.06 + 0.05 * warmth) - stain * 0.36 - n_moss * 0.10,
        b_tone * (1.00 + 0.02 * warmth) - stain * 0.34 - n_moss * 0.05,
        b_tone * (0.87 - 0.04 * warmth) - stain * 0.28 - n_moss * 0.14,
    ], axis=-1)
    mortar_col = np.array([0.31, 0.29, 0.26], dtype=np.float32)
    base = base * (1.0 - mortar[..., None] * 0.66) + mortar_col * (mortar[..., None] * 0.66)
    height = (0.56 + 0.20 * blk_h[row_i, col_i] + 0.24 * n_grain) * (1.0 - mortar * 0.64)
    rough = 0.85 + 0.10 * n_grain + 0.05 * mortar - 0.04 * blk_hash[row_i, col_i]
    save_set("limestone_ashlar", base, height, rough, norm_str=3.5, q=80, q_norm=74, q_rough=68)

    # 1b. Authentic rough pebbled Valais lime-render (crépis) — 640x640, ZERO airbrushed drywall!
    SP = 640
    yyp = np.arange(SP)[:, None] / float(SP)
    xxp = np.arange(SP)[None, :] / float(SP)
    np_mac = _fbm(SP, SP, 3, 4, 201)
    np_med = _fbm(SP, SP, 10, 4, 202)
    np_trowel = _fbm(SP, SP, 24, 3, 206)
    # High-frequency pebbled lime-grit & mineral pitting (kills smooth drywall!)
    np_pebble = _tileable_value_noise(SP, SP, 72, 72, 203) * 0.55 + _tileable_value_noise(SP, SP, 144, 144, 207) * 0.45
    rng_sp = np.random.default_rng(208)
    micro_grit = rng_sp.normal(0.0, 0.028, (SP, SP)).astype(np.float32)
    # Subtle organic vertical rainwater weathering (soft & localized, NEVER striped barcode!)
    np_str_lo = _tileable_value_noise(SP, SP, 2, 16, 204)
    np_str_hi = _tileable_value_noise(SP, SP, 4, 38, 205)
    np_str_f = _tileable_value_noise(SP, SP, 7, 84, 209)
    pl_stain = np.clip((np_str_lo * 0.52 + np_str_hi * 0.33 + np_str_f * 0.15 - 0.46) * 0.48, 0.0, 0.20)
    # Faint underlying masonry course ghosting & broad cloud-like lime-wash aging blotches
    ghost_row = np.sin(yyp * 14.0 * math.pi * 2.0) * 0.5 + 0.5
    ghost = (ghost_row * 0.020) * (0.4 + 0.6 * np_med)
    lime_blotch = _fbm(SP, SP, 3, 4, 219)
    cool_patch = np.clip((_fbm(SP, SP, 5, 3, 223) - 0.46) * 1.55, 0.0, 0.32)
    # Warm Valais sandy-ochre pebbled lime-render with richer mottled weathering clouds calibrated to cathedral_exterior.jpg!
    warm_mottle = _fbm(SP, SP, 4, 3, 210)
    pl_tone = (
        0.52
        + 0.20 * (np_mac - 0.5)
        + 0.14 * (lime_blotch - 0.5)
        + 0.08 * (np_med - 0.5)
        + 0.06 * (np_pebble - 0.5)
        + micro_grit * 1.15
        - ghost
        - pl_stain * 0.38
    )
    base_pl = np.stack([
        pl_tone * (1.06 + 0.06 * (warm_mottle - 0.5) - 0.09 * cool_patch) - pl_stain * 0.04,
        pl_tone * (1.00 + 0.03 * (warm_mottle - 0.5) - 0.04 * cool_patch) - pl_stain * 0.04,
        pl_tone * (0.85 - 0.05 * (warm_mottle - 0.5) + 0.08 * cool_patch) - pl_stain * 0.02,
    ], axis=-1)
    h_pl = 0.48 + 0.18 * np_med + 0.17 * np_trowel + 0.33 * np_pebble + micro_grit * 1.7 - pl_stain * 0.12
    r_pl = 0.90 + 0.07 * np_pebble + 0.04 * pl_stain - 0.03 * np_trowel
    save_set("weathered_plaster", base_pl, h_pl, r_pl, norm_str=3.9, q=78, q_norm=64, q_rough=64)

    # 1c. Warm weathered Romanesque bell-tower coursed limestone ashlar (512x512, calibrated to cathedral_exterior.jpg!)
    # Real Sion clocher-porche is warm silvery-buff/ochre Valais limestone with blue-grey Alpine lichen variation!
    ST = 512
    yyt = np.arange(ST)[:, None] / float(ST)
    xxt = np.arange(ST)[None, :] / float(ST)
    tr_rows = 16
    tr_cols = 8
    ry_tr = yyt * tr_rows + (_fbm(ST, ST, 6, 2, 211) - 0.5) * 0.14
    ri_tr = np.floor(ry_tr).astype(np.int32) % tr_rows
    rf_tr = ry_tr - np.floor(ry_tr)
    rng_tr = np.random.default_rng(212)
    tr_off = rng_tr.random(tr_rows).astype(np.float32)
    cx_tr = (xxt + tr_off[ri_tr]) * tr_cols
    ci_tr = np.floor(cx_tr).astype(np.int32) % tr_cols
    cf_tr = cx_tr - np.floor(cx_tr)
    tr_var = rng_tr.random((tr_rows, tr_cols)).astype(np.float32)
    tr_wrm = rng_tr.random((tr_rows, tr_cols)).astype(np.float32)
    tr_cool = rng_tr.random((tr_rows, tr_cols)).astype(np.float32)
    nt_g = _fbm(ST, ST, 22, 4, 213)
    nt_m = _fbm(ST, ST, 5, 3, 214)
    nt_s = _tileable_value_noise(ST, ST, 3, 28, 215) * 0.6 + _tileable_value_noise(ST, ST, 6, 60, 216) * 0.4
    nt_lichen = np.clip((_fbm(ST, ST, 9, 3, 217) - 0.58) * 1.7, 0.0, 0.30)
    m_tr = np.clip(1.0 - np.minimum(np.minimum(rf_tr, 1.0 - rf_tr) / 0.052, np.minimum(cf_tr, 1.0 - cf_tr) / 0.036), 0.0, 1.0)
    # Warm weathered grey-buff Valais Romanesque stone (~0.49 mean, varied per block + blue-grey lichen)
    tr_tone = 0.49 + 0.17 * (tr_var[ri_tr, ci_tr] - 0.5) + 0.11 * (nt_m - 0.5) + 0.07 * (nt_g - 0.5)
    tr_st = np.clip((nt_s - 0.45) * 0.46, 0.0, 0.18)
    bg_cool = tr_cool[ri_tr, ci_tr]
    base_tr = np.stack([
        tr_tone * (1.05 + 0.06 * tr_wrm[ri_tr, ci_tr] - 0.08 * bg_cool) - tr_st * 0.36 + nt_lichen * 0.06,
        tr_tone * (1.00 + 0.02 * tr_wrm[ri_tr, ci_tr] - 0.03 * bg_cool) - tr_st * 0.34 + nt_lichen * 0.11,
        tr_tone * (0.87 - 0.04 * tr_wrm[ri_tr, ci_tr] + 0.11 * bg_cool) - tr_st * 0.28 + nt_lichen * 0.14,
    ], axis=-1)
    tr_mort = np.array([0.36, 0.34, 0.31], dtype=np.float32)
    base_tr = base_tr * (1.0 - m_tr[..., None] * 0.64) + tr_mort * (m_tr[..., None] * 0.64)
    h_tr = (0.52 + 0.26 * tr_var[ri_tr, ci_tr] + 0.24 * nt_g) * (1.0 - m_tr * 0.72)
    r_tr = 0.86 + 0.09 * nt_g + 0.05 * m_tr
    save_set("tower_rubble", base_tr, h_tr, r_tr, norm_str=3.8, q=80, q_norm=68, q_rough=66)

    # 2. Weathered dressed Valais limestone trim (cornices, archivolts, tracery, sills — muted, NEVER stark white!)
    n1 = _fbm(S, S, 8, 4, 41)
    n2 = _fbm(S, S, 24, 3, 42)
    chisel = 0.5 + 0.5 * np.sin((xx * 64.0 + n2 * 0.6) * math.pi * 2.0)
    rows_t = 6
    ry_t = yy * rows_t
    ri_t = np.floor(ry_t).astype(np.int32)
    rf_t = ry_t - ri_t
    seam_t = np.clip(1.0 - np.minimum(rf_t, 1.0 - rf_t) / 0.028, 0.0, 1.0)
    tone_t = 0.50 + 0.10 * (n1 - 0.5) + 0.06 * (n2 - 0.5)
    st_t = np.clip((_tileable_value_noise(S, S, 3, 22, 44) - 0.48) * 0.46, 0.0, 0.18)
    base_t = np.stack([
        tone_t * 1.06 - st_t * 0.34,
        tone_t * 1.00 - st_t * 0.32,
        tone_t * 0.86 - st_t * 0.26,
    ], axis=-1) * (1.0 - seam_t[..., None] * 0.38)
    h_t = 0.58 + 0.24 * n2 + 0.07 * chisel - 0.48 * seam_t
    r_t = 0.78 + 0.14 * n1 + 0.08 * seam_t
    save_set("limestone_trim", base_t, h_t, r_t, norm_str=2.6, q=82)

    # 2b. Dedicated weathered Valais corner quoin stone (blends organically into plaster & tower ashlar — NO Tetris white!)
    nq1 = _fbm(S, S, 6, 4, 45)
    nq2 = _fbm(S, S, 20, 3, 46)
    nq_str = _tileable_value_noise(S, S, 3, 20, 47)
    rows_q = 4
    ry_q = yy * rows_q
    ri_q = np.floor(ry_q).astype(np.int32)
    rf_q = ry_q - ri_q
    rng_q = np.random.default_rng(48)
    q_blk = rng_q.random(rows_q).astype(np.float32)
    q_seam = np.clip(1.0 - np.minimum(rf_q, 1.0 - rf_q) / 0.036, 0.0, 1.0)
    q_edge_dirt = np.clip(1.0 - np.minimum(xx, 1.0 - xx) / 0.08, 0.0, 1.0) * 0.12
    q_tone = 0.52 + 0.09 * (q_blk[ri_q] - 0.5) + 0.11 * (nq1 - 0.5) + 0.06 * (nq2 - 0.5) - q_edge_dirt
    q_st = np.clip((nq_str - 0.46) * 0.44, 0.0, 0.17)
    base_q = np.stack([
        q_tone * 1.05 - q_st * 0.32,
        q_tone * 1.00 - q_st * 0.30,
        q_tone * 0.87 - q_st * 0.24,
    ], axis=-1) * (1.0 - q_seam[..., None] * 0.42)
    h_q = 0.56 + 0.24 * nq2 + 0.12 * nq1 - 0.50 * q_seam
    r_q = 0.82 + 0.12 * nq1 + 0.06 * q_seam
    save_set("quoin_stone", base_q, h_q, r_q, norm_str=2.8, q=82)

    # 3. Weathered Valais schist/limestone rubble plinth with basal moss & contact grime
    rows_p = 9
    ry_p = yy * rows_p + (_fbm(S, S, 5, 3, 51) - 0.5) * 0.34
    ri_p = np.floor(ry_p).astype(np.int32) % rows_p
    rf_p = ry_p - np.floor(ry_p)
    rng_p = np.random.default_rng(52)
    poff = rng_p.random(rows_p).astype(np.float32)
    cx_p = (xx + poff[ri_p]) * 6.5 + (_fbm(S, S, 9, 3, 53) - 0.5) * 0.24
    ci_p = np.floor(cx_p).astype(np.int32) % 7
    cf_p = cx_p - np.floor(cx_p)
    p_var = rng_p.random((rows_p, 7)).astype(np.float32)
    p_wrm = rng_p.random((rows_p, 7)).astype(np.float32)
    mp = np.clip(1.0 - np.minimum(np.minimum(rf_p, 1 - rf_p) / 0.072, np.minimum(cf_p, 1 - cf_p) / 0.060), 0.0, 1.0)
    np_g = _fbm(S, S, 18, 4, 54)
    np_mac = _fbm(S, S, 4, 3, 56)
    moss = np.clip((_fbm(S, S, 6, 3, 55) - 0.44) * 1.75, 0.0, 0.48)
    pt = 0.33 + 0.16 * (p_var[ri_p, ci_p] - 0.5) + 0.10 * (np_mac - 0.5) + 0.09 * (np_g - 0.5)
    pw = p_wrm[ri_p, ci_p]
    base_p = np.stack([
        pt * (1.03 + 0.05 * pw) * (1 - moss) + 0.15 * moss,
        pt * (1.00 + 0.02 * pw) * (1 - moss) + 0.20 * moss,
        pt * (0.91 - 0.03 * pw) * (1 - moss) + 0.11 * moss,
    ], axis=-1) * (1.0 - mp[..., None] * 0.64)
    h_p = (0.48 + 0.36 * p_var[ri_p, ci_p] + 0.26 * np_g) * (1.0 - mp * 0.82)
    r_p = 0.88 + 0.08 * np_g + 0.04 * mp
    save_set("plinth_stone", base_p, h_p, r_p, norm_str=4.5, q=80, q_norm=74, q_rough=68)

    # 4. Steep dark Valaisan grey-blue slate roof (ardoise)
    sr = 22
    sc = 14
    ry_s = yy * sr
    ri_s = np.floor(ry_s).astype(np.int32)
    rf_s = ry_s - ri_s
    stag = (ri_s % 2) * 0.5
    cx_s = xx * sc + stag
    ci_s = np.floor(cx_s).astype(np.int32) % sc
    cf_s = cx_s - np.floor(cx_s)
    rng_s = np.random.default_rng(71)
    s_var = rng_s.random((sr, sc)).astype(np.float32)
    s_tint = rng_s.random((sr, sc)).astype(np.float32)
    ns = _fbm(S, S, 12, 4, 72)
    ns_micro = _fbm(S, S, 32, 2, 73)
    gap_y = np.clip(1.0 - rf_s / 0.11, 0.0, 1.0)
    gap_x = np.clip(1.0 - np.minimum(cf_s, 1.0 - cf_s) / 0.045, 0.0, 1.0)
    edge_shadow = np.maximum(gap_y * 0.75, gap_x * 0.55)
    lichen = np.clip((_fbm(S, S, 8, 3, 75) - 0.68) * 1.2, 0.0, 0.18)
    sv = 0.17 + 0.09 * (s_var[ri_s, ci_s] - 0.5) + 0.05 * (ns - 0.5)
    bt = s_tint[ri_s, ci_s]
    base_s = np.stack([
        sv * (0.94 + 0.08 * bt) + lichen * 0.16,
        sv * (0.99 + 0.05 * bt) + lichen * 0.18,
        sv * (1.14 + 0.08 * (1 - bt)) + lichen * 0.10,
    ], axis=-1) * (1.0 - edge_shadow[..., None] * 0.62)
    h_s = (0.35 + 0.45 * rf_s + 0.15 * s_var[ri_s, ci_s] + 0.10 * ns_micro) * (1.0 - gap_x * 0.65)
    r_s = 0.48 + 0.18 * ns + 0.14 * (1.0 - s_var[ri_s, ci_s]) + 0.18 * edge_shadow
    save_set("slate_roof", base_s, h_s, r_s, norm_str=3.8, q=82, q_norm=74, q_rough=68)

    # 5. Muted weathered taupe-stone/aged-brick spire (calibrated to cathedral_exterior.jpg!)
    br = 28
    bc = 12
    ry_b = yy * br
    ri_b = np.floor(ry_b).astype(np.int32)
    rf_b = ry_b - ri_b
    cx_b = xx * bc + (ri_b % 2) * 0.5
    ci_b = np.floor(cx_b).astype(np.int32) % bc
    cf_b = cx_b - np.floor(cx_b)
    rng_b = np.random.default_rng(81)
    bv = rng_b.random((br, bc)).astype(np.float32)
    bt_b = rng_b.random((br, bc)).astype(np.float32)
    nb = _fbm(S, S, 10, 4, 82)
    n_soot = _fbm(S, S, 5, 3, 83)
    bm_y = np.clip(1.0 - np.minimum(rf_b, 1.0 - rf_b) / 0.11, 0.0, 1.0)
    bm_x = np.clip(1.0 - np.minimum(cf_b, 1.0 - cf_b) / 0.05, 0.0, 1.0)
    bm = np.maximum(bm_y, bm_x)
    br_val = 0.44 + 0.10 * (bv[ri_b, ci_b] - 0.5) + 0.10 * (nb - 0.5)
    soot = np.clip((n_soot - 0.42) * 0.50, 0.0, 0.22)
    br_r = np.clip(br_val * (1.03 + 0.05 * bt_b[ri_b, ci_b]) - soot * 0.40, 0.14, 0.58)
    br_g = np.clip(br_val * (0.93 + 0.04 * bt_b[ri_b, ci_b]) - soot * 0.36, 0.13, 0.52)
    br_b = np.clip(br_val * (0.78 + 0.03 * bt_b[ri_b, ci_b]) - soot * 0.30, 0.11, 0.44)
    brick_col = np.stack([br_r, br_g, br_b], axis=-1)
    bm_col = np.array([0.40, 0.38, 0.34], dtype=np.float32)
    base_b = brick_col * (1.0 - bm[..., None] * 0.55) + bm_col * (bm[..., None] * 0.55)
    h_b = (0.55 + 0.24 * bv[ri_b, ci_b] + 0.18 * nb) * (1.0 - bm * 0.55)
    r_b = 0.84 + 0.10 * nb + 0.06 * bm
    save_set("brick_spire", base_b, h_b, r_b, norm_str=3.0, q=82, q_norm=74, q_rough=68)

    # 6. Authentic exterior Gothic irregular leaded stained glass (512x512 — organic warped diamond/figurative leadwork, ZERO uniform black circles!)
    GW, GH = 512, 512
    gy_g = np.linspace(0.0, 1.0, GH)[:, None]
    gx_g = np.linspace(0.0, 1.0, GW)[None, :]
    # Multi-frequency organic hand-blown glass & lead-came warp
    warp_u = (_fbm(GH, GW, 6, 3, 93) - 0.5) * 0.042 + (_fbm(GH, GW, 16, 2, 94) - 0.5) * 0.016
    warp_v = (_fbm(GH, GW, 6, 3, 95) - 0.5) * 0.032 + (_fbm(GH, GW, 16, 2, 96) - 0.5) * 0.014
    wu = gx_g + warp_u
    wv = gy_g + warp_v

    # Fine irregular diamond/lozenge leaded quarry lattice (classic Valais cathedral exterior glass!)
    diag_a = wu * 14.0 + wv * 24.0
    diag_b = wu * 14.0 - wv * 24.0
    da_f = diag_a % 1.0
    db_f = diag_b % 1.0
    da_i = np.floor(diag_a).astype(np.int32)
    db_i = np.floor(diag_b).astype(np.int32)
    lead_da = np.clip((0.042 - np.minimum(da_f, 1.0 - da_f)) / 0.022, 0.0, 1.0)
    lead_db = np.clip((0.042 - np.minimum(db_f, 1.0 - db_f)) / 0.022, 0.0, 1.0)

    # Secondary organic irregular polygonal figurative stained-glass divisions (breaks diamond monotony!)
    rng_g = np.random.default_rng(92)
    # Deterministic per-quarry color & brightness hash
    q_hash = ((da_i.astype(np.int64) * 73856093) ^ (db_i.astype(np.int64) * 19349663)) & 0xFFFF
    pv = ((q_hash * 2654435761) & 0xFFFF).astype(np.float32) / 65535.0
    ph = (((q_hash + 137) * 2246822519) & 0xFFFF).astype(np.float32) / 65535.0

    # Subtle figurative stained-glass color-wash regions (warm muted burgundy, deep cobalt, antique ochre & dusty grisaille)
    fig_macro = _fbm(GH, GW, 3, 4, 97)
    fig_med = _fbm(GH, GW, 7, 3, 98)
    # Fine irregular curved figurative lead seams along fBM isolines (organic stained-glass drapery!)
    fig_seam_1 = np.clip((0.011 - np.abs(((fig_macro * 3.5 + fig_med * 0.9) % 1.0) - 0.5)) / 0.006, 0.0, 1.0)
    # Slender horizontal wrought-iron saddle-bars (barlotières) — delicate & weathered, NOT heavy black grid boxes
    saddle_pos = (gy_g * 11.0 + 0.18) % 1.0
    saddle = np.clip((0.009 - np.abs(saddle_pos - 0.5)) / 0.005, 0.0, 1.0) * 0.82
    lead = np.maximum(np.maximum(lead_da * 0.78, lead_db * 0.78), np.maximum(fig_seam_1 * 0.72, saddle))

    ng = _fbm(GH, GW, 10, 4, 91)
    dust = _fbm(GH, GW, 5, 3, 99)
    # Deep dark reflective exterior leaded cathedral glass (matches refs/cathedral_exterior.jpg: dark smoky jewel panes catching sky reflection behind crisp limestone tracery!)
    is_ruby = ((ph < 0.24) & (fig_macro > 0.42)).astype(np.float32)
    is_blue = (((ph >= 0.24) & (ph < 0.52)) | (fig_macro <= 0.42)).astype(np.float32) * (1.0 - is_ruby)
    is_amber = ((ph >= 0.52) & (ph < 0.72)).astype(np.float32) * (1.0 - is_ruby) * (1.0 - is_blue)
    is_gris = np.clip(1.0 - is_ruby - is_blue - is_amber, 0.0, 1.0)
    # Deep smoky exterior stained-glass undertones (low diffuse albedo so stone mullions & tracery POP!)
    glass_r = (0.062 * is_ruby + 0.016 * is_blue + 0.052 * is_amber + 0.024 * is_gris) * (0.68 + 0.52 * pv) + 0.006 * dust
    glass_g = (0.020 * is_ruby + 0.024 * is_blue + 0.036 * is_amber + 0.026 * is_gris) * (0.68 + 0.52 * pv) + 0.006 * dust
    glass_b = (0.024 * is_ruby + 0.048 * is_blue + 0.018 * is_amber + 0.034 * is_gris) * (0.68 + 0.52 * pv) + 0.008 * dust
    # Deep recess vignette around edges + arch-hood shadow across upper 38%
    edge_v = np.clip(1.0 - 0.44 * (np.abs(gx_g - 0.5) * 2.0) ** 2, 0.42, 1.0)
    arch_hood_sh = np.clip(0.32 + 0.68 * np.clip(gy_g / 0.38, 0.0, 1.0) ** 1.15, 0.32, 1.0)
    base_g = np.stack([glass_r, glass_g, glass_b], axis=-1) * (edge_v * arch_hood_sh)[..., None]
    lead_col = np.array([0.012, 0.012, 0.014], dtype=np.float32)
    base_g = base_g * (1.0 - lead[..., None] * 0.90) + lead_col * (lead[..., None] * 0.90)
    h_g = 0.36 + 0.14 * pv + 0.50 * lead
    # Glossy/reflective hand-blown cathedral glass panes (0.12..0.22) with matte dark lead cames (0.76)
    r_g = (0.13 + 0.09 * dust) * (1.0 - lead) + 0.76 * lead
    save_set("stained_glass", base_g, h_g, r_g, norm_str=2.6, q=78, q_norm=68, q_rough=64)

    # 7. Rich aged dark walnut/oak portal doors (512x512) with crisp forged wrought-iron scrollwork!
    OW = 512
    oy = np.linspace(0.0, 1.0, OW)[:, None]  # 0 top, 1 bottom
    ox = np.linspace(0.0, 1.0, OW)[None, :]
    n_wood = _fbm(OW, OW, 10, 4, 111)
    n_fine = _fbm(OW, OW, 40, 3, 112)
    grain = 0.5 + 0.5 * np.sin((ox * 52.0 + n_wood * 3.8 + n_fine * 0.6) * math.pi * 2.0)
    planks = 8
    pf = (ox * planks) % 1.0
    pi_o = np.floor(ox * planks).astype(np.int32) % planks
    rng_o = np.random.default_rng(113)
    p_shade = rng_o.uniform(0.84, 1.14, planks).astype(np.float32)
    p_gap = np.clip(1.0 - np.minimum(pf, 1.0 - pf) / 0.048, 0.0, 1.0)
    # Center meeting seam between left & right door leaves
    center_gap = np.clip(1.0 - np.abs(ox - 0.50) / 0.016, 0.0, 1.0)
    # Lower weather/rain-splash darkening (bottom 35% of door aged darker)
    splash = 1.0 - 0.28 * np.clip((oy - 0.62) / 0.38, 0.0, 1.0) ** 1.4
    # Rich aged dark walnut/oak tone (deep warm chestnut-walnut, NO flat orange!)
    wt = (0.205 + 0.048 * grain + 0.038 * (n_wood - 0.5)) * p_shade[pi_o] * splash
    oak = np.stack([wt * 1.08, wt * 0.72, wt * 0.42], axis=-1) * (1.0 - np.maximum(p_gap * 0.78, center_gap * 0.88)[..., None])
    # Crisp ornate dark forged wrought-iron hinge straps + C-scrolls + fleur-de-lis finials
    strap_y = (np.abs(oy - 0.24) < 0.0085) | (np.abs(oy - 0.52) < 0.0085) | (np.abs(oy - 0.78) < 0.0085)
    strap = strap_y & (np.abs(ox - 0.50) > 0.032) & (ox > 0.03) & (ox < 0.97)
    scroll = np.zeros((OW, OW), dtype=bool)
    for hy in (0.24, 0.52, 0.78):
        # Twin C-scroll volutes curling above & below each hinge strap
        for hx in (0.18, 0.34, 0.66, 0.82):
            for dy_c in (-0.032, 0.032):
                rr_s = np.sqrt(((ox - hx) * 1.25) ** 2 + ((oy - (hy + dy_c)) * 1.0) ** 2)
                scroll |= (rr_s < 0.034) & (rr_s > 0.021)
        # Fleur-de-lis spear tips near center of each leaf
        for tip_x in (0.42, 0.58):
            rr_t = np.sqrt(((ox - tip_x) * 1.4) ** 2 + ((oy - hy) * 1.0) ** 2)
            scroll |= (rr_t < 0.022)
    # Decorative iron studs along outer edges
    studs = np.zeros((OW, OW), dtype=bool)
    for sy_i in np.linspace(0.12, 0.90, 9):
        for sx_i in (0.06, 0.45, 0.55, 0.94):
            studs |= ((ox - sx_i) ** 2 + (oy - sy_i) ** 2) < 0.008 ** 2
    strap_f = (strap | scroll | studs).astype(np.float32)
    iron = np.array([0.055, 0.052, 0.050], dtype=np.float32)
    base_o = oak * (1.0 - strap_f[..., None]) + iron * strap_f[..., None]
    h_o = (0.42 + 0.14 * grain + 0.06 * n_fine) * (1.0 - np.maximum(p_gap * 0.72, center_gap * 0.85)) + 0.36 * strap_f
    r_o = (0.76 + 0.14 * n_wood) * (1.0 - strap_f) + 0.48 * strap_f
    save_set("oak_door", base_o, h_o, r_o, norm_str=3.4, q=80, q_norm=68, q_rough=64)

    # 8. Clock dial (512x512 authentic aged Sion Venetian-crimson & antique-gold sunburst Roman clock dial!)
    CW = 512
    cy_c, cx_c = np.mgrid[0:CW, 0:CW].astype(np.float32)
    nx_c = (cx_c / (CW - 1)) * 2.0 - 1.0
    ny_c = 1.0 - (cy_c / (CW - 1)) * 2.0  # +1 top
    rr = np.sqrt(nx_c * nx_c + ny_c * ny_c)
    ang = np.arctan2(nx_c, ny_c)  # 0 at 12 o'clock, clockwise
    dial = np.zeros((CW, CW, 3), dtype=np.float32)
    # Deeper aged Venetian crimson-burgundy enamel face (calibrated to cathedral_exterior.jpg!)
    n_c = _fbm(CW, CW, 8, 3, 121)
    dial[..., 0] = 0.39 + 0.06 * (n_c - 0.5)
    dial[..., 1] = 0.085 + 0.025 * (n_c - 0.5)
    dial[..., 2] = 0.068 + 0.020 * (n_c - 0.5)
    # Dark charcoal-black outer chapter ring behind gold Roman numerals
    outer_ring = ((rr > 0.62) & (rr < 0.91)).astype(np.float32)
    dial = dial * (1.0 - outer_ring[..., None] * 0.82) + np.array([0.075, 0.068, 0.064], dtype=np.float32) * (outer_ring[..., None] * 0.82)
    gold = np.array([0.78, 0.60, 0.22], dtype=np.float32)
    # Refined gilded inner & outer chapter rings
    ring_mask = ((rr > 0.90) & (rr < 0.97)) | ((rr > 0.605) & (rr < 0.635)) | ((rr > 0.855) & (rr < 0.875))
    ang_pos = (ang + math.pi * 2.0) % (math.pi * 2.0)
    h_frac = np.abs(((ang_pos / (math.pi * 2.0)) * 12.0 + 0.5) % 1.0 - 0.5)
    m_frac = np.abs(((ang_pos / (math.pi * 2.0)) * 60.0 + 0.5) % 1.0 - 0.5)
    # Crisp hour numeral strokes + double-stroke cardinal hours (XII, III, VI, IX)
    hour_ticks = (rr > 0.655) & (rr < 0.835) & (h_frac < 0.060)
    card_frac = np.abs(((ang_pos / (math.pi * 2.0)) * 4.0 + 0.5) % 1.0 - 0.5)
    card_ticks = (rr > 0.650) & (rr < 0.840) & (card_frac < 0.042)
    min_ticks = (rr > 0.875) & (rr < 0.900) & (m_frac < 0.10)
    # Alternating straight & wavy antique-gold sunburst rays across the crimson center
    ray_straight = np.abs(np.cos(ang_pos * 6.0)) ** 7
    ray_wavy = np.abs(np.cos((ang_pos + 0.08 * np.sin(rr * 18.0)) * 6.0 + math.pi * 0.5)) ** 7
    sun = (rr < 0.57) & ((rr < 0.14) | ((rr < 0.54) & ((ray_straight > 0.55) | (ray_wavy > 0.62))))
    gold_m = (ring_mask | hour_ticks | card_ticks | min_ticks | sun).astype(np.float32)
    dial = dial * (1.0 - gold_m[..., None]) + gold * gold_m[..., None]
    # Dark bronze surround outside radius 0.97
    out_m = (rr > 0.97).astype(np.float32)
    dial = dial * (1.0 - out_m[..., None]) + np.array([0.12, 0.11, 0.10], dtype=np.float32) * out_m[..., None]
    dial_h = 0.4 + 0.48 * gold_m
    dial_r = 0.42 * (1.0 - gold_m) + 0.28 * gold_m
    save_set("clock_dial", dial, dial_h, dial_r, norm_str=1.8, q=82, q_norm=68, q_rough=64)

    # 9. Painted Trecento Tympanum (Virgin & Child + saints in gold/ultramarine/vermilion/ochre)
    TW, TH = 512, 256
    ty = 1.0 - np.linspace(0.0, 1.0, TH)[:, None]  # 0 bottom, 1 top
    tx = np.linspace(-1.0, 1.0, TW)[None, :]
    n_fr = _fbm(TH, TW, 10, 4, 131)
    fresco = np.stack([
        0.58 + 0.12 * (n_fr - 0.5),
        0.44 + 0.10 * (n_fr - 0.5),
        0.26 + 0.08 * (n_fr - 0.5),
    ], axis=-1)
    dist_arch = np.sqrt(tx * tx * 0.95 + ty * ty * 0.95)
    mand = (dist_arch < 0.88).astype(np.float32)
    ultra = np.array([0.14, 0.20, 0.38], dtype=np.float32)
    fresco = fresco * (1.0 - mand[..., None] * 0.85) + ultra * (mand[..., None] * 0.85)
    border = ((dist_arch >= 0.84) & (dist_arch <= 0.93)).astype(np.float32)
    fresco = fresco * (1.0 - border[..., None]) + np.array([0.74, 0.56, 0.22], dtype=np.float32) * border[..., None]
    for cx_fig, sc_fig, robe_col, veil_col in [
        (0.0, 1.0, np.array([0.46, 0.15, 0.13], dtype=np.float32), np.array([0.14, 0.20, 0.36], dtype=np.float32)),
        (-0.46, 0.78, np.array([0.42, 0.30, 0.16], dtype=np.float32), np.array([0.32, 0.22, 0.13], dtype=np.float32)),
        (0.46, 0.78, np.array([0.20, 0.28, 0.22], dtype=np.float32), np.array([0.16, 0.22, 0.18], dtype=np.float32)),
    ]:
        dx_f = (tx - cx_fig) / sc_fig
        r_halo = np.sqrt(dx_f * dx_f + (ty - 0.62 * sc_fig) ** 2)
        halo = (r_halo < 0.13).astype(np.float32)
        halo_rim = ((r_halo >= 0.115) & (r_halo < 0.135)).astype(np.float32)
        fresco = fresco * (1.0 - halo[..., None] * 0.88) + np.array([0.78, 0.60, 0.22], dtype=np.float32) * (halo[..., None] * 0.88)
        fresco = fresco * (1.0 - halo_rim[..., None] * 0.55)
        sh_w = np.clip(0.20 - 0.45 * np.maximum(ty - 0.36 * sc_fig, 0.0) ** 1.2, 0.0, 0.20)
        body = (np.abs(dx_f) < (sh_w + 0.05 * (1.0 - ty))) & (ty < 0.54 * sc_fig) & (ty > 0.02)
        bf = body.astype(np.float32)
        fresco = fresco * (1.0 - bf[..., None]) + robe_col * bf[..., None]
        fold = 0.84 + 0.16 * np.cos(dx_f * 36.0)
        fresco = fresco * (1.0 - bf[..., None] + bf[..., None] * fold[..., None])
        veil = (np.abs(dx_f) < 0.092) & (ty < 0.67 * sc_fig) & (ty > 0.46 * sc_fig)
        vf = veil.astype(np.float32)
        fresco = fresco * (1.0 - vf[..., None]) + veil_col * vf[..., None]
        r_head = np.sqrt(dx_f * dx_f + (ty - 0.60 * sc_fig) ** 2)
        hf = (r_head < 0.062).astype(np.float32)
        fresco = fresco * (1.0 - hf[..., None]) + np.array([0.66, 0.52, 0.40], dtype=np.float32) * hf[..., None]
    rc_h = np.sqrt((tx - 0.075) ** 2 + (ty - 0.47) ** 2)
    ch_halo = (rc_h < 0.065).astype(np.float32)
    fresco = fresco * (1.0 - ch_halo[..., None] * 0.85) + np.array([0.82, 0.64, 0.24], dtype=np.float32) * (ch_halo[..., None] * 0.85)
    ch_body = ((tx - 0.075) ** 2 / 0.05 ** 2 + (ty - 0.36) ** 2 / 0.09 ** 2 < 1.0).astype(np.float32)
    fresco = fresco * (1.0 - ch_body[..., None]) + np.array([0.68, 0.56, 0.38], dtype=np.float32) * ch_body[..., None]
    ch_head = (rc_h < 0.036).astype(np.float32)
    fresco = fresco * (1.0 - ch_head[..., None]) + np.array([0.70, 0.56, 0.44], dtype=np.float32) * ch_head[..., None]
    fresco = np.clip(fresco * (0.82 + 0.22 * n_fr)[..., None], 0.0, 1.0)
    save_set("tympanum_fresco", fresco, 0.5 + 0.3 * n_fr, 0.86 + 0.1 * n_fr, norm_str=1.5, q=78, q_norm=68, q_rough=64)

    # 10. Natural dappled dark mossy Valais parvis lawn with crisp grass-tuft & autumn leaf-litter breakup (256x256, matches Mapillary 1969702140165070!)
    LW = 256
    nl1 = _fbm(LW, LW, 5, 4, 241)
    nl2 = _fbm(LW, LW, 18, 4, 242)
    nl3 = _fbm(LW, LW, 48, 3, 243)
    nl4 = _fbm(LW, LW, 96, 2, 246)
    rng_lw = np.random.default_rng(247)
    blade_speck = rng_lw.uniform(-1.0, 1.0, (LW, LW)).astype(np.float32)
    # Crisp scattered autumn leaf-litter patches & warm dry thatch/soil flecks
    leaf_cluster = _fbm(LW, LW, 12, 3, 244)
    leaf_detail = _fbm(LW, LW, 56, 2, 248)
    leaf_mask = np.clip((leaf_cluster - 0.48) * 3.8, 0.0, 0.85) * np.clip((leaf_detail - 0.44) * 3.6, 0.0, 1.0)
    # Individual bright fallen leaf specks scattered across turf
    leaf_speck = ((leaf_detail > 0.68) & (nl4 > 0.52)).astype(np.float32) * 0.72
    leaf_mask = np.clip(np.maximum(leaf_mask, leaf_speck), 0.0, 0.92)
    soil_mask = np.clip((_fbm(LW, LW, 6, 3, 245) - 0.50) * 2.6, 0.0, 0.52) * np.clip((0.62 - nl3) * 2.5, 0.0, 1.0)
    moss_mask = np.clip((nl1 - 0.52) * 2.8, 0.0, 0.55)
    # Rich Valais turf base with strong blade-scale and clump-scale contrast
    gr_r = 0.072 + 0.052 * (nl1 - 0.5) + 0.044 * (nl2 - 0.5) + 0.032 * (nl3 - 0.5) + 0.022 * (nl4 - 0.5) + 0.012 * blade_speck
    gr_g = 0.138 + 0.072 * (nl1 - 0.5) + 0.058 * (nl2 - 0.5) + 0.042 * (nl3 - 0.5) + 0.028 * (nl4 - 0.5) + 0.016 * blade_speck
    gr_b = 0.038 + 0.024 * (nl1 - 0.5) + 0.020 * (nl2 - 0.5) + 0.014 * (nl3 - 0.5) + 0.008 * blade_speck
    # Deep velvety moss patches
    gr_r = gr_r * (1.0 - moss_mask * 0.35) + 0.048 * (moss_mask * 0.35)
    gr_g = gr_g * (1.0 - moss_mask * 0.35) + 0.102 * (moss_mask * 0.35)
    gr_b = gr_b * (1.0 - moss_mask * 0.35) + 0.026 * (moss_mask * 0.35)
    # Warm russet/ochre fallen leaf litter & dry grass stems
    lf_r = 0.32 + 0.12 * (nl3 - 0.5) + 0.06 * (nl4 - 0.5)
    lf_g = 0.21 + 0.08 * (nl3 - 0.5) + 0.04 * (nl4 - 0.5)
    lf_b = 0.085 + 0.03 * (nl3 - 0.5)
    sl_r, sl_g, sl_b = 0.135 + 0.03 * (nl3 - 0.5), 0.108 + 0.025 * (nl3 - 0.5), 0.068 + 0.015 * (nl3 - 0.5)
    base_l = np.clip(np.stack([
        (gr_r * (1.0 - soil_mask) + sl_r * soil_mask) * (1.0 - leaf_mask) + lf_r * leaf_mask,
        (gr_g * (1.0 - soil_mask) + sl_g * soil_mask) * (1.0 - leaf_mask) + lf_g * leaf_mask,
        (gr_b * (1.0 - soil_mask) + sl_b * soil_mask) * (1.0 - leaf_mask) + lf_b * leaf_mask,
    ], axis=-1), 0.015, 0.95)
    h_l = np.clip(0.28 + 0.28 * nl2 + 0.26 * nl3 + 0.18 * nl4 + 0.12 * leaf_mask + 0.06 * blade_speck, 0.0, 1.0)
    r_l = np.clip(0.92 - 0.11 * leaf_mask - 0.05 * moss_mask + 0.04 * soil_mask + 0.03 * (nl3 - 0.5), 0.76, 0.97).astype(np.float32)
    save_set("parvis_lawn", base_l, h_l, r_l, norm_str=4.2, q=75, q_norm=66, q_rough=58)

    return files


def _make_pbr_mat(name: str, tex_set: dict[str, Path] | None = None, base_col=(0.5, 0.5, 0.5, 1.0), metallic=0.0, roughness=0.75, spec=0.45):
    mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    bsdf.inputs["Base Color"].default_value = base_col
    bsdf.inputs["Metallic"].default_value = metallic
    bsdf.inputs["Roughness"].default_value = roughness
    if "Specular IOR Level" in bsdf.inputs:
        bsdf.inputs["Specular IOR Level"].default_value = spec
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])

    if tex_set is not None:
        tb = nt.nodes.new("ShaderNodeTexImage")
        tb.image = bpy.data.images.load(str(tex_set["base"]))
        tb.image.colorspace_settings.name = "sRGB"
        tb.image.pack()

        vc = nt.nodes.new("ShaderNodeVertexColor")
        vc.layer_name = "Col"
        mix = nt.nodes.new("ShaderNodeMix")
        mix.data_type = "RGBA"
        mix.blend_type = "MULTIPLY"
        mix.inputs["Factor"].default_value = 1.0
        nt.links.new(tb.outputs["Color"], mix.inputs["A"])
        nt.links.new(vc.outputs["Color"], mix.inputs["B"])
        nt.links.new(mix.outputs["Result"], bsdf.inputs["Base Color"])

        tr = nt.nodes.new("ShaderNodeTexImage")
        tr.image = bpy.data.images.load(str(tex_set["rough"]))
        tr.image.colorspace_settings.name = "Non-Color"
        tr.image.pack()
        nt.links.new(tr.outputs["Color"], bsdf.inputs["Roughness"])

        tn = nt.nodes.new("ShaderNodeTexImage")
        tn.image = bpy.data.images.load(str(tex_set["norm"]))
        tn.image.colorspace_settings.name = "Non-Color"
        tn.image.pack()
        nmap = nt.nodes.new("ShaderNodeNormalMap")
        nmap.inputs["Strength"].default_value = 1.0
        nt.links.new(tn.outputs["Color"], nmap.inputs["Color"])
        nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])

    mat.use_backface_culling = True
    return mat


def _build_materials(tex_dir: Path) -> dict[str, bpy.types.Material]:
    t = _generate_textures(tex_dir)
    return {
        "limestone_ashlar": _make_pbr_mat("cathedral_limestone_ashlar", t["limestone_ashlar"], spec=0.22),
        "weathered_plaster": _make_pbr_mat("cathedral_weathered_plaster", t["weathered_plaster"], spec=0.16),
        "tower_rubble": _make_pbr_mat("cathedral_tower_rubble", t["tower_rubble"], spec=0.20),
        "limestone_trim": _make_pbr_mat("cathedral_limestone_trim", t["limestone_trim"], spec=0.22),
        "quoin_stone": _make_pbr_mat("cathedral_quoin_stone", t["quoin_stone"], spec=0.20),
        "plinth_stone": _make_pbr_mat("cathedral_plinth_stone", t["plinth_stone"], spec=0.20),
        "slate_roof": _make_pbr_mat("cathedral_slate_roof", t["slate_roof"], metallic=0.06, spec=0.45),
        "brick_spire": _make_pbr_mat("cathedral_brick_spire", t["brick_spire"], spec=0.22),
        "stained_glass": _make_pbr_mat("cathedral_stained_glass", t["stained_glass"], metallic=0.05, spec=0.62),
        "oak_door": _make_pbr_mat("cathedral_oak_door", t["oak_door"], spec=0.28),
        "clock_dial": _make_pbr_mat("cathedral_clock_dial", t["clock_dial"], metallic=0.20, spec=0.46),
        "tympanum_fresco": _make_pbr_mat("cathedral_tympanum_fresco", t["tympanum_fresco"], spec=0.22),
        "gilded_metal": _make_pbr_mat("cathedral_gilded_metal", base_col=(0.82, 0.62, 0.20, 1.0), metallic=0.88, roughness=0.30, spec=0.68),
        "dark_bronze": _make_pbr_mat("cathedral_dark_bronze", base_col=(0.085, 0.078, 0.072, 1.0), metallic=0.72, roughness=0.48, spec=0.48),
        "rust_iron": _make_pbr_mat("cathedral_rust_iron", base_col=(0.088, 0.038, 0.022, 1.0), metallic=0.38, roughness=0.64, spec=0.36),
        "rust_bleed": _make_pbr_mat("cathedral_rust_bleed", base_col=(0.18, 0.105, 0.065, 1.0), metallic=0.0, roughness=0.94, spec=0.08),
        "parvis_lawn": _make_pbr_mat("cathedral_parvis_lawn", t["parvis_lawn"], spec=0.06),
        "dark_timber": _make_pbr_mat("cathedral_dark_timber", base_col=(0.11, 0.085, 0.062, 1.0), metallic=0.0, roughness=0.86, spec=0.18),
        "shadow_recess": _make_pbr_mat("cathedral_shadow_recess", base_col=(0.020, 0.019, 0.020, 1.0), metallic=0.0, roughness=0.98, spec=0.0),
    }


# ---------------------------------------------------------------------------
# Clean BMesh Architectural Builder (box-projected world-scale UVs)
# ---------------------------------------------------------------------------
class CathedralBuilder:
    def __init__(self, mats: dict[str, bpy.types.Material]):
        self.mats = mats
        self.mat_order = list(mats.keys())
        self.mat_idx = {k: i for i, k in enumerate(self.mat_order)}
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        self.col_layer = self.bm.loops.layers.color.new("Col")

    def _add_face(self, verts_g: Sequence[Sequence[float]], mat: str, uv_scale: float = 4.0, explicit_uvs: Sequence[tuple[float, float]] | None = None, vcol=None):
        bvs = [self.bm.verts.new(g2b(v)) for v in verts_g]
        try:
            f = self.bm.faces.new(bvs)
        except ValueError:
            return None
        f.material_index = self.mat_idx[mat]
        f.smooth = False
        if explicit_uvs is not None:
            for loop, uv in zip(f.loops, explicit_uvs):
                loop[self.uv_layer].uv = uv
        else:
            # Compute geometric normal in glTF space for clean triplanar UV projection
            e1 = Vector(verts_g[1]) - Vector(verts_g[0])
            e2 = Vector(verts_g[2]) - Vector(verts_g[0])
            n = e1.cross(e2)
            ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
            for loop, vg in zip(f.loops, verts_g):
                x, y, z = float(vg[0]), float(vg[1]), float(vg[2])
                if ay >= ax and ay >= az:
                    u, v = x / uv_scale, z / uv_scale
                elif ax >= az:
                    u, v = z / uv_scale, y / uv_scale
                else:
                    u, v = x / uv_scale, y / uv_scale
                loop[self.uv_layer].uv = (u, v)
        if vcol is None:
            for loop in f.loops:
                loop[self.col_layer] = (1.0, 1.0, 1.0, 1.0)
        elif callable(vcol):
            for loop, vg in zip(f.loops, verts_g):
                loop[self.col_layer] = vcol(float(vg[0]), float(vg[1]), float(vg[2]))
        else:
            for loop in f.loops:
                loop[self.col_layer] = vcol
        return f

    def add_box(self, x0: float, x1: float, y0: float, y1: float, z0: float, z1: float, mat: str, uv_scale: float = 4.0, vcol=None):
        # Outward CCW faces in glTF Y-up space
        p = [
            (x0, y0, z0), (x1, y0, z0), (x1, y0, z1), (x0, y0, z1),
            (x0, y1, z0), (x1, y1, z0), (x1, y1, z1), (x0, y1, z1),
        ]
        quads = [
            (p[0], p[1], p[2], p[3]),  # bottom (-Y)
            (p[7], p[6], p[5], p[4]),  # top (+Y)
            (p[0], p[4], p[5], p[1]),  # north (-Z)
            (p[2], p[6], p[7], p[3]),  # south (+Z)
            (p[3], p[7], p[4], p[0]),  # west (-X)
            (p[1], p[5], p[6], p[2]),  # east (+X)
        ]
        for q in quads:
            self._add_face(q, mat, uv_scale, vcol=vcol)

    def add_box_rot_y(self, cx: float, cz: float, y0: float, y1: float, sx: float, sz: float, yaw_deg: float, mat: str, uv_scale: float = 4.0, vcol=None):
        r = math.radians(yaw_deg)
        c, s = math.cos(r), math.sin(r)
        hx, hz = sx * 0.5, sz * 0.5
        def pt(lx, y, lz):
            return (cx + lx * c + lz * s, y, cz - lx * s + lz * c)
        b = [pt(-hx, y0, -hz), pt(hx, y0, -hz), pt(hx, y0, hz), pt(-hx, y0, hz)]
        t = [pt(-hx, y1, -hz), pt(hx, y1, -hz), pt(hx, y1, hz), pt(-hx, y1, hz)]
        self._add_face((b[0], b[1], b[2], b[3]), mat, uv_scale, vcol=vcol)
        self._add_face((t[3], t[2], t[1], t[0]), mat, uv_scale, vcol=vcol)
        for i in range(4):
            j = (i + 1) % 4
            self._add_face((b[i], t[i], t[j], b[j]), mat, uv_scale, vcol=vcol)

    def add_prism(self, poly_xz: Sequence[tuple[float, float]], y0: float, y1: float, mat: str, uv_scale: float = 4.0, vcol=None):
        n = len(poly_xz)
        # Ensure CCW in (x, z) where +Y is up -> signed area in (x, -z) > 0
        area = sum((poly_xz[i][0] * (-poly_xz[(i + 1) % n][1]) - poly_xz[(i + 1) % n][0] * (-poly_xz[i][1])) for i in range(n))
        pts = list(poly_xz) if area > 0 else list(reversed(poly_xz))
        bot = [(p[0], y0, p[1]) for p in pts]
        top = [(p[0], y1, p[1]) for p in pts]
        self._add_face(list(reversed(bot)), mat, uv_scale, vcol=vcol)
        self._add_face(top, mat, uv_scale, vcol=vcol)
        for i in range(n):
            j = (i + 1) % n
            self._add_face((bot[i], bot[j], top[j], top[i]), mat, uv_scale, vcol=vcol)

    def _make_wall_weather_vcol(self, y_base: float, y_top: float, damp_h: float = 1.65, cornice_h: float = 1.25):
        """Vertex-color macro weathering: organic plaster patina variation, rising damp near plinth & rain-drip AO under cornice."""
        def _fn(x: float, y: float, z: float):
            # Subtle multi-frequency organic plaster weathering clouds across wall width & height
            w_var = 0.5 + 0.5 * math.sin(x * 0.72 + z * 0.64) * math.cos(x * 0.31 - z * 0.47)
            cloud = math.sin(x * 0.42 + y * 0.28 + z * 0.35) * math.cos(x * 0.23 - y * 0.36 + z * 0.29)
            r = 0.96 + 0.045 * cloud
            g = 0.955 + 0.042 * cloud
            b = 0.94 + 0.036 * cloud
            # Rising damp & plinth contact AO near ground
            if y < y_base + damp_h:
                t_d = max(0.0, min(1.0, (y - y_base) / max(damp_h, 0.1)))
                ao_d = 0.73 + 0.27 * (t_d ** 0.75)
                r *= ao_d * (0.96 + 0.04 * t_d)
                g *= ao_d * (0.98 + 0.02 * t_d)
                b *= ao_d * (0.92 + 0.08 * t_d)
            # Cornice overhang shadow & rain-runoff band
            if y > y_top - cornice_h:
                t_c = max(0.0, min(1.0, (y_top - y) / max(cornice_h, 0.1)))
                drip = 0.73 + 0.08 * w_var
                ao_c = drip + (1.0 - drip) * (t_c ** 0.85)
                r *= ao_c
                g *= ao_c * (0.99 + 0.01 * t_c)
                b *= ao_c * (0.95 + 0.05 * t_c)
            return (min(1.0, r), min(1.0, g), min(1.0, b), 1.0)
        return _fn

    def add_weathered_wall_box(self, x0: float, x1: float, y0: float, y1: float, z0: float, z1: float, mat: str, uv_scale: float = 4.2, damp_h: float = 1.65, cornice_h: float = 1.25):
        """Wall box subdivided vertically into weathering bands for smooth rising-damp & cornice-drip AO."""
        vcol = self._make_wall_weather_vcol(y0, y1, damp_h, cornice_h)
        ys = [y0]
        for y_cut in (y0 + damp_h, 0.5 * (y0 + y1), y1 - cornice_h):
            if y0 + 0.25 < y_cut < y1 - 0.25:
                ys.append(y_cut)
        ys.append(y1)
        ys = sorted(set(ys))
        for k in range(len(ys) - 1):
            self.add_box(x0, x1, ys[k], ys[k + 1], z0, z1, mat, uv_scale, vcol=vcol)

    def add_weathered_prism(self, poly_xz: Sequence[tuple[float, float]], y0: float, y1: float, mat: str, uv_scale: float = 4.2, damp_h: float = 1.65, cornice_h: float = 1.35):
        """Polygonal wall prism subdivided vertically for smooth rising-damp & cornice-drip AO."""
        vcol = self._make_wall_weather_vcol(y0, y1, damp_h, cornice_h)
        ys = [y0]
        for y_cut in (y0 + damp_h, 0.5 * (y0 + y1), y1 - cornice_h):
            if y0 + 0.25 < y_cut < y1 - 0.25:
                ys.append(y_cut)
        ys.append(y1)
        ys = sorted(set(ys))
        for k in range(len(ys) - 1):
            self.add_prism(poly_xz, ys[k], ys[k + 1], mat, uv_scale, vcol=vcol)

    def add_frustum(self, cx: float, cz: float, y0: float, y1: float, r0: float, r1: float, segs: int, mat: str, uv_scale: float = 4.0, yaw_off_deg: float = 0.0, smooth: bool = False):
        yo = math.radians(yaw_off_deg)
        bot = [(cx + math.cos(yo + 2 * math.pi * k / segs) * r0, y0, cz - math.sin(yo + 2 * math.pi * k / segs) * r0) for k in range(segs)]
        self._add_face(list(reversed(bot)), mat, uv_scale)
        if r1 <= 1e-4:
            apex = (cx, y1, cz)
            for k in range(segs):
                kn = (k + 1) % segs
                u0 = k / segs * (2 * math.pi * r0 / uv_scale)
                u1 = (k + 1) / segs * (2 * math.pi * r0 / uv_scale)
                vh = math.hypot(r0, y1 - y0) / uv_scale
                f = self._add_face((bot[k], bot[kn], apex), mat, uv_scale, [(u0, 0.0), (u1, 0.0), (0.5 * (u0 + u1), vh)])
                if f and smooth:
                    f.smooth = True
        else:
            top = [(cx + math.cos(yo + 2 * math.pi * k / segs) * r1, y1, cz - math.sin(yo + 2 * math.pi * k / segs) * r1) for k in range(segs)]
            self._add_face(top, mat, uv_scale)
            for k in range(segs):
                kn = (k + 1) % segs
                u0 = k / segs * (2 * math.pi * r0 / uv_scale)
                u1 = (k + 1) / segs * (2 * math.pi * r0 / uv_scale)
                vh = math.hypot(r0 - r1, y1 - y0) / uv_scale
                f = self._add_face((bot[k], bot[kn], top[kn], top[k]), mat, uv_scale, [(u0, 0.0), (u1, 0.0), (u1, vh), (u0, vh)])
                if f and smooth:
                    f.smooth = True

    def add_gable_roof_x(self, x0: float, x1: float, z0: float, z1: float, y_eave: float, y_ridge: float, overhang_z: float, overhang_x: float, mat_roof: str, mat_gable: str, mat_trim: str, uv_scale: float = 4.0, cap_west: bool = True, cap_east: bool = True):
        """Gable roof whose ridge runs along X (at midpoint of z0..z1)."""
        zm = 0.5 * (z0 + z1)
        hz = 0.5 * (z1 - z0) + overhang_z
        xr0 = x0 - (overhang_x if cap_west else 0.0)
        xr1 = x1 + (overhang_x if cap_east else 0.0)
        slope_len = math.hypot(hz, y_ridge - y_eave)
        thick = 0.34
        # North & south sloped slabs (solid thick prisms so zero open edges!)
        for side in (-1.0, 1.0):
            ze = zm + side * hz
            dy_t = thick
            p_top_r = [(xr0, y_ridge, zm), (xr1, y_ridge, zm)]
            p_top_e = [(xr0, y_eave - overhang_z * ((y_ridge - y_eave) / max(0.5 * (z1 - z0), 0.1)), ze),
                       (xr1, y_eave - overhang_z * ((y_ridge - y_eave) / max(0.5 * (z1 - z0), 0.1)), ze)]
            p_bot_r = [(xr0, y_ridge - dy_t, zm), (xr1, y_ridge - dy_t, zm)]
            p_bot_e = [(xr0, p_top_e[0][1] - dy_t, ze), (xr1, p_top_e[1][1] - dy_t, ze)]
            # Explicit slope-aligned UVs so slate courses run horizontally along X!
            u0, u1 = xr0 / uv_scale, xr1 / uv_scale
            vs = slope_len / uv_scale
            if side < 0:
                self._add_face((p_top_e[0], p_top_e[1], p_top_r[1], p_top_r[0]), mat_roof, uv_scale, [(u0, 0), (u1, 0), (u1, vs), (u0, vs)])
                self._add_face((p_bot_r[0], p_bot_r[1], p_bot_e[1], p_bot_e[0]), mat_roof, uv_scale)
                self._add_face((p_bot_e[0], p_bot_e[1], p_top_e[1], p_top_e[0]), mat_trim, uv_scale)
                self._add_face((p_top_r[0], p_top_r[1], p_bot_r[1], p_bot_r[0]), mat_roof, uv_scale)
                self._add_face((p_bot_e[0], p_top_e[0], p_top_r[0], p_bot_r[0]), mat_trim, uv_scale)
                self._add_face((p_bot_r[1], p_top_r[1], p_top_e[1], p_bot_e[1]), mat_trim, uv_scale)
            else:
                self._add_face((p_top_r[0], p_top_r[1], p_top_e[1], p_top_e[0]), mat_roof, uv_scale, [(u0, vs), (u1, vs), (u1, 0), (u0, 0)])
                self._add_face((p_bot_e[0], p_bot_e[1], p_bot_r[1], p_bot_r[0]), mat_roof, uv_scale)
                self._add_face((p_top_e[0], p_top_e[1], p_bot_e[1], p_bot_e[0]), mat_trim, uv_scale)
                self._add_face((p_bot_r[0], p_bot_r[1], p_top_r[1], p_top_r[0]), mat_roof, uv_scale)
                self._add_face((p_bot_r[0], p_top_r[0], p_top_e[0], p_bot_e[0]), mat_trim, uv_scale)
                self._add_face((p_bot_e[1], p_top_e[1], p_top_r[1], p_bot_r[1]), mat_trim, uv_scale)
        if cap_west:
            self._add_face(((x0, y_eave, z1), (x0, y_eave, z0), (x0, y_ridge - 0.1, zm)), mat_gable, uv_scale)
            self._add_face(((x0 + 0.36, y_eave, z0), (x0 + 0.36, y_eave, z1), (x0 + 0.36, y_ridge - 0.1, zm)), mat_gable, uv_scale)
        if cap_east:
            self._add_face(((x1, y_eave, z0), (x1, y_eave, z1), (x1, y_ridge - 0.1, zm)), mat_gable, uv_scale)
            self._add_face(((x1 - 0.36, y_eave, z1), (x1 - 0.36, y_eave, z0), (x1 - 0.36, y_ridge - 0.1, zm)), mat_gable, uv_scale)
        # Dark bronze ridge cap
        self.add_box(xr0 - 0.05, xr1 + 0.05, y_ridge - 0.08, y_ridge + 0.24, zm - 0.18, zm + 0.18, "dark_bronze", 2.0)

    def add_gable_roof_z(self, x0: float, x1: float, z0: float, z1: float, y_eave: float, y_ridge: float, overhang_x: float, overhang_z: float, mat_roof: str, mat_gable: str, mat_trim: str, uv_scale: float = 4.0, cap_north: bool = True, cap_south: bool = True):
        """Gable roof whose ridge runs along Z (at midpoint of x0..x1)."""
        xm = 0.5 * (x0 + x1)
        hx = 0.5 * (x1 - x0) + overhang_x
        zr0 = z0 - (overhang_z if cap_north else 0.0)
        zr1 = z1 + (overhang_z if cap_south else 0.0)
        slope_len = math.hypot(hx, y_ridge - y_eave)
        thick = 0.34
        for side in (-1.0, 1.0):
            xe = xm + side * hx
            ye_d = y_eave - overhang_x * ((y_ridge - y_eave) / max(0.5 * (x1 - x0), 0.1))
            p_tr = [(xm, y_ridge, zr0), (xm, y_ridge, zr1)]
            p_te = [(xe, ye_d, zr0), (xe, ye_d, zr1)]
            p_br = [(xm, y_ridge - thick, zr0), (xm, y_ridge - thick, zr1)]
            p_be = [(xe, ye_d - thick, zr0), (xe, ye_d - thick, zr1)]
            u0, u1 = zr0 / uv_scale, zr1 / uv_scale
            vs = slope_len / uv_scale
            if side < 0:
                self._add_face((p_te[1], p_te[0], p_tr[0], p_tr[1]), mat_roof, uv_scale, [(u1, 0), (u0, 0), (u0, vs), (u1, vs)])
                self._add_face((p_br[1], p_br[0], p_be[0], p_be[1]), mat_roof, uv_scale)
                self._add_face((p_be[1], p_be[0], p_te[0], p_te[1]), mat_trim, uv_scale)
                self._add_face((p_tr[1], p_tr[0], p_br[0], p_br[1]), mat_roof, uv_scale)
                self._add_face((p_be[0], p_br[0], p_tr[0], p_te[0]), mat_trim, uv_scale)
                self._add_face((p_br[1], p_be[1], p_te[1], p_tr[1]), mat_trim, uv_scale)
            else:
                self._add_face((p_tr[1], p_tr[0], p_te[0], p_te[1]), mat_roof, uv_scale, [(u1, vs), (u0, vs), (u0, 0), (u1, 0)])
                self._add_face((p_be[1], p_be[0], p_br[0], p_br[1]), mat_roof, uv_scale)
                self._add_face((p_te[1], p_te[0], p_be[0], p_be[1]), mat_trim, uv_scale)
                self._add_face((p_br[1], p_br[0], p_tr[0], p_tr[1]), mat_roof, uv_scale)
                self._add_face((p_br[0], p_be[0], p_te[0], p_tr[0]), mat_trim, uv_scale)
                self._add_face((p_be[1], p_br[1], p_tr[1], p_te[1]), mat_trim, uv_scale)
        if cap_north:
            # Solid thick extruded gable masonry prism (always watertight outward normals!)
            gt = 0.42
            p0, p1, p2 = (x0, y_eave, z0), (x1, y_eave, z0), (xm, y_ridge - 0.1, z0)
            q0, q1, q2 = (x0, y_eave, z0 + gt), (x1, y_eave, z0 + gt), (xm, y_ridge - 0.1, z0 + gt)
            self._add_face((p0, p2, p1), mat_gable, uv_scale)
            self._add_face((q0, q1, q2), mat_gable, uv_scale)
            self._add_face((p0, q0, q2, p2), mat_gable, uv_scale)
            self._add_face((p2, q2, q1, p1), mat_gable, uv_scale)
            self._add_face((p1, q1, q0, p0), mat_gable, uv_scale)
            # Molded coping band on gable triangle
            self._add_box_gable_coping_z(xm, x0, x1, y_eave, y_ridge, z0 - 0.22, z0 + 0.22, mat_trim)
        if cap_south:
            gt = 0.42
            p0, p1, p2 = (x1, y_eave, z1), (x0, y_eave, z1), (xm, y_ridge - 0.1, z1)
            q0, q1, q2 = (x1, y_eave, z1 - gt), (x0, y_eave, z1 - gt), (xm, y_ridge - 0.1, z1 - gt)
            self._add_face((p0, p2, p1), mat_gable, uv_scale)
            self._add_face((q0, q1, q2), mat_gable, uv_scale)
            self._add_face((p0, q0, q2, p2), mat_gable, uv_scale)
            self._add_face((p2, q2, q1, p1), mat_gable, uv_scale)
            self._add_face((p1, q1, q0, p0), mat_gable, uv_scale)
            self._add_box_gable_coping_z(xm, x0, x1, y_eave, y_ridge, z1 - 0.22, z1 + 0.22, mat_trim)
        self.add_box(xm - 0.18, xm + 0.18, y_ridge - 0.08, y_ridge + 0.24, zr0 - 0.05, zr1 + 0.05, "dark_bronze", 2.0)

    def _add_box_gable_coping_z(self, xm: float, x0: float, x1: float, y_eave: float, y_ridge: float, z0: float, z1: float, mat: str):
        for xa in (x0, x1):
            dx, dy = xm - xa, y_ridge - y_eave
            ln = math.hypot(dx, dy)
            nx, ny = -dy / ln * 0.22, dx / ln * 0.22
            if ny < 0:
                nx, ny = -nx, -ny
            p0 = (xa - 0.1, y_eave - 0.05, z0); p1 = (xm, y_ridge + 0.1, z0)
            p2 = (xm + nx, y_ridge + 0.1 + ny, z0); p3 = (xa - 0.1 + nx, y_eave - 0.05 + ny, z0)
            q0 = (p0[0], p0[1], z1); q1 = (p1[0], p1[1], z1); q2 = (p2[0], p2[1], z1); q3 = (p3[0], p3[1], z1)
            self._add_face((p0, p1, p2, p3), mat, 3.0)
            self._add_face((q3, q2, q1, q0), mat, 3.0)
            self._add_face((p0, q0, q1, p1), mat, 3.0)
            self._add_face((p1, q1, q2, p2), mat, 3.0)
            self._add_face((p2, q2, q3, p3), mat, 3.0)
            self._add_face((p3, q3, q0, p0), mat, 3.0)

    def add_lean_to_roof_x(self, x0: float, x1: float, z_low: float, z_high: float, y_low: float, y_high: float, mat_roof: str, mat_trim: str, uv_scale: float = 4.0):
        """Sloped aisle roof running along X, sloping from y_high@z_high down to y_low@z_low."""
        thick = 0.28
        dz = z_low - z_high
        sign = 1.0 if dz > 0 else -1.0
        zl_ov = z_low + sign * 0.45
        y_low_ov = y_low - 0.45 * ((y_high - y_low) / max(abs(dz), 0.1))
        slope_len = math.hypot(abs(zl_ov - z_high), y_high - y_low_ov)
        u0, u1 = x0 / uv_scale, x1 / uv_scale
        vs = slope_len / uv_scale
        t_h0 = (x0, y_high, z_high); t_h1 = (x1, y_high, z_high)
        t_l0 = (x0, y_low_ov, zl_ov); t_l1 = (x1, y_low_ov, zl_ov)
        b_h0 = (x0, y_high - thick, z_high); b_h1 = (x1, y_high - thick, z_high)
        b_l0 = (x0, y_low_ov - thick, zl_ov); b_l1 = (x1, y_low_ov - thick, zl_ov)
        if sign > 0:
            self._add_face((t_h0, t_h1, t_l1, t_l0), mat_roof, uv_scale, [(u0, vs), (u1, vs), (u1, 0), (u0, 0)])
            self._add_face((b_l0, b_l1, b_h1, b_h0), mat_roof, uv_scale)
            self._add_face((t_l0, t_l1, b_l1, b_l0), mat_trim, uv_scale)
            self._add_face((b_h0, b_h1, t_h1, t_h0), mat_roof, uv_scale)
            self._add_face((b_h0, t_h0, t_l0, b_l0), mat_trim, uv_scale)
            self._add_face((b_l1, t_l1, t_h1, b_h1), mat_trim, uv_scale)
        else:
            self._add_face((t_l0, t_l1, t_h1, t_h0), mat_roof, uv_scale, [(u0, 0), (u1, 0), (u1, vs), (u0, vs)])
            self._add_face((b_h0, b_h1, b_l1, b_l0), mat_roof, uv_scale)
            self._add_face((b_l0, b_l1, t_l1, t_l0), mat_trim, uv_scale)
            self._add_face((t_h0, t_h1, b_h1, b_h0), mat_roof, uv_scale)
            self._add_face((b_l0, t_l0, t_h0, b_h0), mat_trim, uv_scale)
            self._add_face((b_h1, t_h1, t_l1, b_l1), mat_trim, uv_scale)

    def add_stepped_buttress(self, base_x: float, base_z: float, out_dx: float, out_dz: float, width: float, y0: float, y_top: float, depth_bot: float, tiers: int = 3):
        """3-tier stepped Gothic masonry buttress with projecting sloped limestone drip caps."""
        ln = max(math.hypot(out_dx, out_dz), 1e-4)
        ox, oz = out_dx / ln, out_dz / ln
        px, pz = -oz, ox  # perpendicular tangent
        yaw = math.degrees(math.atan2(-oz, ox))
        h = y_top - y0
        for t in range(tiers):
            f0 = t / tiers
            f1 = (t + 1) / tiers
            yt0 = y0 + h * f0
            yt1 = y0 + h * f1
            d = depth_bot * (1.0 - 0.24 * t)
            w = width * (1.0 - 0.08 * t)
            cx = base_x + ox * (d * 0.5)
            cz = base_z + oz * (d * 0.5)
            self.add_box_rot_y(cx, cz, yt0, yt1, d, w, yaw, "limestone_ashlar", 3.5)
            # Stepped/sloped drip weathering stone cap at top of each tier (two weathered limestone steps, never a flat raw box)
            cap_d = d + 0.14
            cap_w = w + 0.14
            self.add_box_rot_y(base_x + ox * (cap_d * 0.5), base_z + oz * (cap_d * 0.5), yt1 - 0.14, yt1 + 0.06, cap_d, cap_w, yaw, "limestone_trim", 3.0, vcol=(0.82, 0.81, 0.79, 1.0))
            self.add_box_rot_y(base_x + ox * (cap_d * 0.34), base_z + oz * (cap_d * 0.34), yt1 + 0.06, yt1 + 0.20, cap_d * 0.68, cap_w * 0.90, yaw, "limestone_trim", 3.0, vcol=(0.90, 0.89, 0.86, 1.0))

    def add_lancet_window(self, cx: float, cz: float, out_dx: float, out_dz: float, y_sill: float, y_head: float, width: float, pointed: bool = True, mullions: int = 1, mat_glass: str = "stained_glass", reveal_depth: float = 0.50, hood_mould: bool = False):
        """Deeply recessed Gothic lancet / Romanesque round-arch window with splayed stone reveals, hood-moulding, carved stone tracery & rosette oculus."""
        ln = max(math.hypot(out_dx, out_dz), 1e-4)
        ox, oz = out_dx / ln, out_dz / ln
        px, pz = -oz, ox
        yaw = math.degrees(math.atan2(-oz, ox))
        h = y_head - y_sill
        hw = width * 0.5
        ao_deep = (0.42, 0.41, 0.40, 1.0)
        ao_inner = (0.54, 0.53, 0.51, 1.0)
        ao_mid = (0.78, 0.77, 0.75, 1.0)
        # Weathered projecting stone sill
        self.add_box_rot_y(cx + ox * (reveal_depth * 0.62), cz + oz * (reveal_depth * 0.62), y_sill - 0.26, y_sill + 0.06, reveal_depth + 0.36, width + 0.72, yaw, "limestone_trim", 2.5, vcol=ao_mid)
        arch_h = min(hw * (1.32 if pointed else 0.95), h * 0.42)
        y_spring = y_head - arch_h
        # Three-order deeply stepped splayed stone jambs (outer reveal + mid chamfer + dark shadowed inner splay!)
        jamb_w = 0.28
        for s in (-1.0, 1.0):
            jx = cx + px * s * (hw + jamb_w * 0.62) + ox * (reveal_depth * 0.54)
            jz = cz + pz * s * (hw + jamb_w * 0.62) + oz * (reveal_depth * 0.54)
            self.add_box_rot_y(jx, jz, y_sill, y_spring + 0.06, reveal_depth + 0.06, jamb_w, yaw, "limestone_trim", 2.5, vcol=ao_mid)
            if hood_mould and width >= 1.5:
                jx2 = cx + px * s * (hw + 0.06) + ox * (reveal_depth * 0.34)
                jz2 = cz + pz * s * (hw + 0.06) + oz * (reveal_depth * 0.34)
                self.add_box_rot_y(jx2, jz2, y_sill, y_spring + 0.02, reveal_depth * 0.66, 0.18, yaw, "limestone_trim", 2.5, vcol=ao_inner)
                jx3 = cx + px * s * (hw - 0.01) + ox * (reveal_depth * 0.16)
                jz3 = cz + pz * s * (hw - 0.01) + oz * (reveal_depth * 0.16)
                self.add_box_rot_y(jx3, jz3, y_sill, y_spring, reveal_depth * 0.32, 0.10, yaw, "limestone_trim", 2.5, vcol=ao_deep)
        # Watertight extruded stained-glass / recess slab set deep inside the stone embrasure
        segs = 8
        prof = [(-hw, y_sill), (hw, y_sill), (hw, y_spring)]
        for k in range(1, segs):
            t = k / segs
            if pointed:
                if t <= 0.5:
                    u = t * 2.0
                    s_off = hw * (1.0 - u ** 1.38)
                    yh = y_spring + arch_h * math.sin(u * math.pi * 0.5)
                else:
                    u = (t - 0.5) * 2.0
                    s_off = -hw * (u ** 1.38)
                    yh = y_spring + arch_h * math.cos(u * math.pi * 0.5)
            else:
                a = t * math.pi
                s_off = hw * math.cos(a)
                yh = y_spring + arch_h * math.sin(a)
            prof.append((s_off, yh))
        prof.append((-hw, y_spring))
        d_back = 0.01
        d_front = 0.06
        front_pts = [(cx + px * sp + ox * d_front, yp, cz + pz * sp + oz * d_front) for sp, yp in prof]
        back_pts = [(cx + px * sp + ox * d_back, yp, cz + pz * sp + oz * d_back) for sp, yp in prof]
        uvs = [(sp / max(width, 0.1) + 0.5, (yp - y_sill) / max(h, 0.1)) for sp, yp in prof]
        # Deep vertical arch-hood shadow gradient on stained glass (kills bright white upper arch glare!)
        if mat_glass == "stained_glass":
            def _glass_ao(_x: float, y: float, _z: float):
                # Darker deeply recessed upper pointed arch under hood overhang, muted leaded lower lights
                t_arch = max(0.0, min(1.0, (y - y_spring) / max(arch_h, 0.1)))
                v = 0.80 - 0.44 * (t_arch ** 0.85)
                return (v, v, min(1.0, v * 1.04), 1.0)
            self._add_face(front_pts, mat_glass, 2.0, uvs, vcol=_glass_ao)
        else:
            self._add_face(front_pts, mat_glass, 2.0, uvs)
        self._add_face(list(reversed(back_pts)), mat_glass, 2.0, list(reversed(uvs)))
        np_c = len(prof)
        for k in range(np_c):
            kn = (k + 1) % np_c
            self._add_face((back_pts[k], back_pts[kn], front_pts[kn], front_pts[k]), "limestone_trim", 2.0, vcol=ao_deep)

        # Continuous mitered stone arch hood voussoirs (inner chamfer + outer moulded dripstone label, zero crown wedges!)
        arch_pts = prof[2:]
        m_seg = len(arch_pts) - 1
        seg_normals: list[tuple[float, float]] = []
        for k in range(m_seg):
            s0, y0_a = arch_pts[k]
            s1, y1_a = arch_pts[k + 1]
            dx_a, dy_a = s1 - s0, y1_a - y0_a
            seg_len = max(math.hypot(dx_a, dy_a), 1e-6)
            ns, ny = dy_a / seg_len, -dx_a / seg_len
            sm, ym = 0.5 * (s0 + s1), 0.5 * (y0_a + y1_a)
            if ns * sm + ny * (ym - y_spring) < 0.0:
                ns, ny = -ns, -ny
            seg_normals.append((ns, ny))

        miters: list[tuple[float, float]] = []
        for i in range(len(arch_pts)):
            if i == 0:
                # Seat flush on right springline pier
                miters.append((1.0, 0.0))
            elif i == len(arch_pts) - 1:
                # Seat flush on left springline pier
                miters.append((-1.0, 0.0))
            else:
                n0s, n0y = seg_normals[i - 1]
                n1s, n1y = seg_normals[i]
                bs, by = n0s + n1s, n0y + n1y
                bl = math.hypot(bs, by)
                if bl < 1e-5:
                    miters.append((n0s, n0y))
                else:
                    bs, by = bs / bl, by / bl
                    denom = max(0.58, bs * n0s + by * n0y)
                    miters.append((bs / denom, by / denom))

        w_th = 0.30
        for k in range(m_seg):
            s0, y0_a = arch_pts[k]
            s1, y1_a = arch_pts[k + 1]
            m0s, m0y = miters[k]
            m1s, m1y = miters[k + 1]
            poly_v = [
                (s0 - m0s * 0.02, y0_a - m0y * 0.02),
                (s1 - m1s * 0.02, y1_a - m1y * 0.02),
                (s1 + m1s * w_th, y1_a + m1y * w_th),
                (s0 + m0s * w_th, y0_a + m0y * w_th),
            ]
            fv = [(cx + px * sp + ox * (reveal_depth + 0.02), yp, cz + pz * sp + oz * (reveal_depth + 0.02)) for sp, yp in poly_v]
            bv = [(cx + px * sp + ox * 0.01, yp, cz + pz * sp + oz * 0.01) for sp, yp in poly_v]
            self._add_face(fv, "limestone_trim", 2.0, vcol=ao_mid)
            self._add_face(list(reversed(bv)), "limestone_trim", 2.0, vcol=ao_inner)
            # Emit inner soffit (vi=0) & outer extrados (vi=2) cleanly; cap only springline ends (no internal shared-joint seams!)
            for vi in (0, 2):
                vj = (vi + 1) % 4
                self._add_face((bv[vi], bv[vj], fv[vj], fv[vi]), "limestone_trim", 2.0, vcol=ao_inner if vi == 0 else ao_mid)
            if k == 0:
                self._add_face((bv[3], bv[0], fv[0], fv[3]), "limestone_trim", 2.0, vcol=ao_mid)
            if k == m_seg - 1:
                self._add_face((bv[1], bv[2], fv[2], fv[1]), "limestone_trim", 2.0, vcol=ao_mid)
            # Projecting outer Gothic hood-moulding (dripstone label) with exact shared mitered apex!
            if hood_mould and pointed and width >= 1.4:
                poly_h = [
                    (s0 + m0s * (w_th - 0.02), y0_a + m0y * (w_th - 0.02)),
                    (s1 + m1s * (w_th - 0.02), y1_a + m1y * (w_th - 0.02)),
                    (s1 + m1s * (w_th + 0.13), y1_a + m1y * (w_th + 0.13)),
                    (s0 + m0s * (w_th + 0.13), y0_a + m0y * (w_th + 0.13)),
                ]
                fvh = [(cx + px * sp + ox * (reveal_depth + 0.14), yp, cz + pz * sp + oz * (reveal_depth + 0.14)) for sp, yp in poly_h]
                bvh = [(cx + px * sp + ox * (reveal_depth - 0.04), yp, cz + pz * sp + oz * (reveal_depth - 0.04)) for sp, yp in poly_h]
                self._add_face(fvh, "limestone_trim", 2.0)
                self._add_face(list(reversed(bvh)), "limestone_trim", 2.0, vcol=ao_inner)
                for vi in (0, 2):
                    vj = (vi + 1) % 4
                    self._add_face((bvh[vi], bvh[vj], fvh[vj], fvh[vi]), "limestone_trim", 2.0, vcol=ao_mid)
                if k == 0:
                    self._add_face((bvh[3], bvh[0], fvh[0], fvh[3]), "limestone_trim", 2.0, vcol=ao_mid)
                if k == m_seg - 1:
                    self._add_face((bvh[1], bvh[2], fvh[2], fvh[1]), "limestone_trim", 2.0, vcol=ao_mid)
        if hood_mould and pointed and width >= 1.4:
            # Small carved horizontal label-stops at arch springline (matching cathedral_exterior.jpg!)
            for s in (-1.0, 1.0):
                lx = cx + px * s * (hw + 0.42) + ox * (reveal_depth + 0.05)
                lz = cz + pz * s * (hw + 0.42) + oz * (reveal_depth + 0.05)
                self.add_box_rot_y(lx, lz, y_spring - 0.10, y_spring + 0.06, 0.22, 0.22, yaw, "limestone_trim", 2.0)

        # Authentic carved 3D Gothic stone mullions, pointed trefoil sub-arches & Flamboyant 6-lobed rosette tracery!
        d_trac = min(0.24, reveal_depth * 0.34)
        ao_trac = (0.72, 0.71, 0.68, 1.0)
        ao_trac_side = (0.56, 0.55, 0.52, 1.0)

        def _add_tracery_seg(s0_t: float, y0_t: float, s1_t: float, y1_t: float, bar_w: float = 0.072, bar_d: float = 0.16, overlap: float = 0.015):
            """Continuous tangent-aligned 3D carved limestone tracery bar in the window plane."""
            ds_t, dy_t = s1_t - s0_t, y1_t - y0_t
            seg_l = math.hypot(ds_t, dy_t)
            if seg_l < 1e-4:
                return
            ts_t, ty_t = ds_t / seg_l, dy_t / seg_l
            ns_t, ny_t = -ty_t * (bar_w * 0.5), ts_t * (bar_w * 0.5)
            es_t, ey_t = ts_t * overlap, ty_t * overlap
            poly_t = [
                (s0_t - es_t - ns_t, y0_t - ey_t - ny_t),
                (s1_t + es_t - ns_t, y1_t + ey_t - ny_t),
                (s1_t + es_t + ns_t, y1_t + ey_t + ny_t),
                (s0_t - es_t + ns_t, y0_t - ey_t + ny_t),
            ]
            d_f = d_trac + bar_d * 0.5
            d_b = max(0.055, d_trac - bar_d * 0.5)
            f_pts = [(cx + px * sp + ox * d_f, yp, cz + pz * sp + oz * d_f) for sp, yp in poly_t]
            b_pts = [(cx + px * sp + ox * d_b, yp, cz + pz * sp + oz * d_b) for sp, yp in poly_t]
            self._add_face(f_pts, "limestone_trim", 2.0, vcol=ao_trac)
            self._add_face(list(reversed(b_pts)), "limestone_trim", 2.0, vcol=ao_trac_side)
            for vi in range(4):
                vj = (vi + 1) % 4
                self._add_face((b_pts[vi], b_pts[vj], f_pts[vj], f_pts[vi]), "limestone_trim", 2.0, vcol=ao_trac_side)

        for m in range(1, mullions + 1):
            frac = m / (mullions + 1) - 0.5
            mx = cx + px * (frac * width) + ox * d_trac
            mz = cz + pz * (frac * width) + oz * d_trac
            self.add_box_rot_y(mx, mz, y_sill, y_spring + arch_h * 0.08, 0.16, 0.095, yaw, "limestone_trim", 2.0, vcol=ao_trac)
            # Slender moulded stone transom bar at mid-height only on very tall choir/transept lancets? No — real Sion lancets have clean full-height stone mullions!
        if mullions >= 1 and pointed and width >= 1.4 and hood_mould:
            # 1. Continuous pointed Gothic trefoil sub-arches over each lancet light!
            n_lights = mullions + 1
            light_w = width / n_lights
            for li in range(n_lights):
                lc_s = -hw + (li + 0.5) * light_w
                l_hw = light_w * 0.5
                sub_h = min(l_hw * 1.45, arch_h * 0.44)
                sub_y0 = y_spring - 0.08
                # Left & right pointed sub-arch ribs meeting at a sharp Gothic apex
                sub_pts_l = []
                sub_pts_r = []
                n_sub = 5
                for sk in range(n_sub + 1):
                    u = sk / float(n_sub)
                    s_off = l_hw * (1.0 - u ** 1.35)
                    y_off = sub_y0 + sub_h * math.sin(u * math.pi * 0.5)
                    sub_pts_l.append((lc_s - s_off, y_off))
                    sub_pts_r.append((lc_s + s_off, y_off))
                for sk in range(n_sub):
                    _add_tracery_seg(sub_pts_l[sk][0], sub_pts_l[sk][1], sub_pts_l[sk + 1][0], sub_pts_l[sk + 1][1], bar_w=0.075, bar_d=0.16)
                    _add_tracery_seg(sub_pts_r[sk][0], sub_pts_r[sk][1], sub_pts_r[sk + 1][0], sub_pts_r[sk + 1][1], bar_w=0.075, bar_d=0.16)
                # Subtle Gothic trefoil cusp lobes projecting inward from each pointed sub-arch
                cusp_y = sub_y0 + sub_h * 0.56
                for side_c in (-1.0, 1.0):
                    s_outer = lc_s + side_c * (l_hw * 0.62)
                    s_tip = lc_s + side_c * (l_hw * 0.28)
                    _add_tracery_seg(s_outer, cusp_y + 0.05, s_tip, cusp_y - 0.06, bar_w=0.052, bar_d=0.13)

            # 2. Continuous carved Gothic stone oculus ring + authentic 6-pointed Flamboyant rosette (matches refs/cathedral_exterior.jpg!)
            oc_y = y_spring + arch_h * 0.55
            oc_r = min(width * 0.23, arch_h * 0.26)
            oc_segs = 12
            oc_ring = [(math.cos(2.0 * math.pi * k / oc_segs) * oc_r, oc_y + math.sin(2.0 * math.pi * k / oc_segs) * oc_r) for k in range(oc_segs)]
            for ok in range(oc_segs):
                p0_o = oc_ring[ok]
                p1_o = oc_ring[(ok + 1) % oc_segs]
                _add_tracery_seg(p0_o[0], p0_o[1], p1_o[0], p1_o[1], bar_w=0.074, bar_d=0.16)
            # 6-lobed Flamboyant star-quatrefoil/sexfoil inner petals radiating from center boss to oculus ring
            n_petals = 6
            r_boss = oc_r * 0.22
            for pk in range(n_petals):
                a_mid = 2.0 * math.pi * pk / n_petals + math.pi / 6.0
                a_p = a_mid + math.pi / n_petals * 0.68
                a_m = a_mid - math.pi / n_petals * 0.68
                # Curved/chevron trefoil spoke from inner boss to outer ring
                s_b, y_b = math.cos(a_mid) * r_boss, oc_y + math.sin(a_mid) * r_boss
                s_t, y_t = math.cos(a_mid) * (oc_r * 0.94), oc_y + math.sin(a_mid) * (oc_r * 0.94)
                s_l, y_l = math.cos(a_m) * (oc_r * 0.62), oc_y + math.sin(a_m) * (oc_r * 0.62)
                s_r, y_r = math.cos(a_p) * (oc_r * 0.62), oc_y + math.sin(a_p) * (oc_r * 0.62)
                _add_tracery_seg(s_b, y_b, s_l, y_l, bar_w=0.048, bar_d=0.13)
                _add_tracery_seg(s_l, y_l, s_t, y_t, bar_w=0.048, bar_d=0.13)
                _add_tracery_seg(s_b, y_b, s_r, y_r, bar_w=0.048, bar_d=0.13)
                _add_tracery_seg(s_r, y_r, s_t, y_t, bar_w=0.048, bar_d=0.13)
            # Small carved central rosette boss
            self.add_box_rot_y(cx + ox * d_trac, cz + oz * d_trac, oc_y - r_boss * 0.65, oc_y + r_boss * 0.65, 0.14, r_boss * 1.3, yaw, "limestone_trim", 2.0, vcol=ao_trac)
            # Curved spandrel tie-bars linking oculus to outer pointed arch flanks & apex
            _add_tracery_seg(0.0, oc_y + oc_r * 0.92, 0.0, y_head - 0.12, bar_w=0.060, bar_d=0.14)
            for side_sp in (-1.0, 1.0):
                _add_tracery_seg(side_sp * oc_r * 0.90, oc_y - oc_r * 0.25, side_sp * hw * 0.88, y_spring + arch_h * 0.34, bar_w=0.056, bar_d=0.14)

    def add_romanesque_arcade(self, cx: float, cz: float, out_dx: float, out_dz: float, y_sill: float, y_top: float, n_arches: int, arch_w: float, wall_depth: float = 0.88):
        """TRUE deeply recessed Romanesque bifora/trifora belfry opening: pierced stone piers, deep shadowed arch tunnels, carved colonnettes with cushion capitals, and dark timber belfry beams!"""
        ln = max(math.hypot(out_dx, out_dz), 1e-4)
        ox, oz = out_dx / ln, out_dz / ln
        px, pz = -oz, ox
        yaw = math.degrees(math.atan2(-oz, ox))
        ao_deep = (0.50, 0.49, 0.48, 1.0)
        ao_mid = (0.78, 0.77, 0.75, 1.0)
        col_gap = 0.24
        tot_w = n_arches * arch_w + (n_arches - 1) * col_gap
        hw_tot = tot_w * 0.5
        arch_r = arch_w * 0.5
        y_spring = y_top - arch_r - 0.14
        # Recessed weathered stone sill ledge
        self.add_box_rot_y(cx - ox * (wall_depth * 0.45), cz - oz * (wall_depth * 0.45), y_sill - 0.16, y_sill + 0.04, wall_depth + 0.16, tot_w + 0.48, yaw, "limestone_ashlar", 3.0, vcol=ao_mid)
        # Deep interior shadowed stone soffit & back belfry chamber wall (clean open Romanesque dark archways, NO horizontal grid bars!)
        self.add_box_rot_y(cx - ox * (wall_depth + 0.12), cz - oz * (wall_depth + 0.12), y_sill - 0.10, y_top + 0.15, 0.24, tot_w + 0.60, yaw, "shadow_recess", 2.0)
        # Outer left & right deep masonry jamb reveals (going full wall_depth INTO the tower!)
        for s in (-1.0, 1.0):
            jx = cx + px * s * (hw_tot + 0.14) - ox * (wall_depth * 0.50)
            jz = cz + pz * s * (hw_tot + 0.14) - oz * (wall_depth * 0.50)
            self.add_box_rot_y(jx, jz, y_sill, y_top, wall_depth, 0.28, yaw, "tower_rubble", 3.5, vcol=ao_mid)
        # Individual semicircular Romanesque arches & deep curved stone tunnel soffits!
        segs = 8
        for ai in range(n_arches):
            ac_s = -hw_tot + ai * (arch_w + col_gap) + arch_r
            for k in range(segs):
                a0 = math.pi * k / segs
                a1 = math.pi * (k + 1) / segs
                # Inner curve & outer spandrel top box (closes cleanly to y_top!)
                s_in0 = ac_s + arch_r * math.cos(a0)
                y_in0 = y_spring + arch_r * math.sin(a0)
                s_in1 = ac_s + arch_r * math.cos(a1)
                y_in1 = y_spring + arch_r * math.sin(a1)
                # Outer spandrel edge up to y_top
                s_out0 = ac_s + (arch_r + 0.24) * math.cos(a0)
                y_out0 = min(y_top, y_spring + (arch_r + 0.24) * math.sin(a0))
                s_out1 = ac_s + (arch_r + 0.24) * math.cos(a1)
                y_out1 = min(y_top, y_spring + (arch_r + 0.24) * math.sin(a1))
                # Front arch ring (at tower face d=0) and deep back arch ring (at d=-wall_depth)
                f_quad = [
                    (cx + px * s_in0, y_in0, cz + pz * s_in0),
                    (cx + px * s_in1, y_in1, cz + pz * s_in1),
                    (cx + px * s_out1, y_out1, cz + pz * s_out1),
                    (cx + px * s_out0, y_out0, cz + pz * s_out0),
                ]
                b_quad = [(p[0] - ox * wall_depth, p[1], p[2] - oz * wall_depth) for p in f_quad]
                # Ensure outward normal along (ox, 0, oz)
                e1 = Vector(f_quad[1]) - Vector(f_quad[0])
                e2 = Vector(f_quad[2]) - Vector(f_quad[0])
                nt = e1.cross(e2)
                if nt.x * ox + nt.z * oz < 0:
                    f_quad.reverse(); b_quad.reverse()
                self._add_face(f_quad, "tower_rubble", 3.5)
                self._add_face(list(reversed(b_quad)), "shadow_recess", 2.0)
                # Deep stone arch soffit underside (catches real sky bounce & deep shadow!)
                for vi in range(4):
                    vj = (vi + 1) % 4
                    self._add_face((b_quad[vi], b_quad[vj], f_quad[vj], f_quad[vi]), "limestone_ashlar", 3.0, vcol=ao_deep if vi == 0 else ao_mid)
            # Fill rectangular masonry spandrel corners above the round arch up to y_top
            for side_sp in (-1.0, 1.0):
                sx_sp = ac_s + side_sp * (arch_r * 0.78)
                self.add_box_rot_y(cx + px * sx_sp - ox * (wall_depth * 0.50), cz + pz * sx_sp - oz * (wall_depth * 0.50), y_spring + arch_r * 0.65, y_top, wall_depth, arch_r * 0.52, yaw, "tower_rubble", 3.5)
        # Sculpted Romanesque stone colonnettes (base, octagonal shaft, flared cushion capital & abacus!) between arches
        for ci in range(n_arches - 1):
            col_s = -hw_tot + (ci + 1) * arch_w + (ci + 0.5) * col_gap
            ccx = cx + px * col_s - ox * 0.34
            ccz = cz + pz * col_s - oz * 0.34
            # Moulded plinth base
            self.add_box_rot_y(ccx, ccz, y_sill, y_sill + 0.22, 0.32, 0.28, yaw, "limestone_ashlar", 2.0, vcol=ao_mid)
            # Tapered hexagonal limestone shaft
            self.add_frustum(ccx, ccz, y_sill + 0.20, y_spring - 0.34, 0.135, 0.125, 6, "limestone_ashlar", 2.0, smooth=True)
            # Flared Romanesque cushion capital
            self.add_frustum(ccx, ccz, y_spring - 0.36, y_spring - 0.10, 0.125, 0.19, 6, "limestone_trim", 2.0, smooth=False)
            # Deep carved abacus impost block spanning front-to-back supporting the springing of both arches!
            ab_x = cx + px * col_s - ox * (wall_depth * 0.46)
            ab_z = cz + pz * col_s - oz * (wall_depth * 0.46)
            self.add_box_rot_y(ab_x, ab_z, y_spring - 0.12, y_spring + 0.08, wall_depth * 0.88, col_gap + 0.16, yaw, "limestone_trim", 2.0, vcol=ao_mid)

    def add_iron_tie_cross(self, cx: float, cz: float, y_c: float, out_dx: float, out_dz: float, size: float = 0.92):
        """3D forged-iron Valais Maltese/fleur-de-lis wall tie-rod cross anchor (ancre de tirant) with bold relief & subtle rust-bleed weathering."""
        ln = max(math.hypot(out_dx, out_dz), 1e-4)
        ox, oz = out_dx / ln, out_dz / ln
        px, pz = -oz, ox
        yaw = math.degrees(math.atan2(-oz, ox))
        hs = size * 0.5
        # Subtle weathered oxidized rust-bleed drip streak flush on plaster beneath the anchor
        self.add_box_rot_y(cx + ox * 0.008, cz + oz * 0.008, y_c - hs - 0.58, y_c + 0.04, 0.012, 0.14, yaw, "rust_bleed", 1.0)
        # Contact shadow backing collar against plaster so the forged cross reads with crisp 3D relief
        self.add_box_rot_y(cx + ox * 0.025, cz + oz * 0.025, y_c - hs * 0.72, y_c + hs * 0.72, 0.032, 0.072, yaw, "shadow_recess", 1.0)
        self.add_box_rot_y(cx + ox * 0.025, cz + oz * 0.025, y_c - 0.036, y_c + 0.036, 0.032, size * 0.72, yaw, "shadow_recess", 1.0)
        # Bold forged-iron Maltese vertical & horizontal bars with crisp 3D standoff
        self.add_box_rot_y(cx + ox * 0.082, cz + oz * 0.082, y_c - hs, y_c + hs, 0.095, 0.092, yaw, "rust_iron", 1.0)
        self.add_box_rot_y(cx + ox * 0.082, cz + oz * 0.082, y_c - 0.046, y_c + 0.046, 0.095, size, yaw, "rust_iron", 1.0)
        # Flared Maltese arm collars stepping wider toward each tip
        for dy_m in (-hs * 0.68, hs * 0.68):
            self.add_box_rot_y(cx + ox * 0.085, cz + oz * 0.085, y_c + dy_m - 0.09, y_c + dy_m + 0.09, 0.090, 0.155, yaw, "rust_iron", 1.0)
        for ds_m in (-hs * 0.68, hs * 0.68):
            self.add_box_rot_y(cx + px * ds_m + ox * 0.085, cz + pz * ds_m + oz * 0.085, y_c - 0.078, y_c + 0.078, 0.090, 0.18, yaw, "rust_iron", 1.0)
        # Central forged diamond collar + proud square bolt head boss
        self.add_box_rot_y(cx + ox * 0.108, cz + oz * 0.108, y_c - 0.105, y_c + 0.105, 0.095, 0.21, yaw, "rust_iron", 1.0)
        self.add_box_rot_y(cx + ox * 0.150, cz + oz * 0.150, y_c - 0.062, y_c + 0.062, 0.075, 0.125, yaw, "dark_bronze", 1.0)
        # Bold 3-petal Maltese/fleur-de-lis flared finials on all 4 arms (matching cathedral_exterior.jpg!)
        for dy in (-hs, hs):
            sgn_y = 1.0 if dy > 0 else -1.0
            self.add_box_rot_y(cx + ox * 0.088, cz + oz * 0.088, y_c + dy - 0.052, y_c + dy + 0.052, 0.086, 0.30, yaw, "rust_iron", 1.0)
            self.add_box_rot_y(cx + ox * 0.088, cz + oz * 0.088, y_c + dy + sgn_y * 0.06 - 0.055, y_c + dy + sgn_y * 0.06 + 0.055, 0.080, 0.10, yaw, "rust_iron", 1.0)
            for s_sc in (-0.145, 0.145):
                self.add_box_rot_y(cx + px * s_sc + ox * 0.086, cz + pz * s_sc + oz * 0.086, y_c + dy - 0.115, y_c + dy + 0.115, 0.076, 0.072, yaw, "rust_iron", 1.0)
        for ds in (-hs, hs):
            sgn_s = 1.0 if ds > 0 else -1.0
            self.add_box_rot_y(cx + px * ds + ox * 0.088, cz + pz * ds + oz * 0.088, y_c - 0.15, y_c + 0.15, 0.086, 0.082, yaw, "rust_iron", 1.0)
            self.add_box_rot_y(cx + px * (ds + sgn_s * 0.06) + ox * 0.088, cz + pz * (ds + sgn_s * 0.06) + oz * 0.088, y_c - 0.052, y_c + 0.052, 0.080, 0.11, yaw, "rust_iron", 1.0)
            for s_sc in (-0.145, 0.145):
                self.add_box_rot_y(cx + px * (ds * 0.88) + ox * 0.086, cz + pz * (ds * 0.88) + oz * 0.086, y_c + s_sc - 0.038, y_c + s_sc + 0.038, 0.076, 0.17, yaw, "rust_iron", 1.0)

    def add_pointed_portal(self, cx: float, cz: float, out_dx: float, out_dz: float, y_base: float, height: float, width: float):
        """Deeply recessed Gothic pointed-arch stone doorway with multi-order stepped archivolts, aged walnut/oak double doors & 3D forged wrought-iron hardware."""
        ln = max(math.hypot(out_dx, out_dz), 1e-4)
        ox, oz = out_dx / ln, out_dz / ln
        px, pz = -oz, ox
        yaw = math.degrees(math.atan2(-oz, ox))
        hw = width * 0.5
        ao_mid = (0.78, 0.77, 0.75, 1.0)
        # Weathered limestone threshold step
        self.add_box_rot_y(cx + ox * 0.52, cz + oz * 0.52, y_base - 0.35, y_base + 0.16, 1.12, width + 1.12, yaw, "limestone_trim", 2.5)
        # Inner deeply recessed pointed doorway with aged dark walnut/oak doors (0.78m deep archivolt!)
        self.add_lancet_window(cx, cz, ox, oz, y_base + 0.14, y_base + height, width, pointed=True, mullions=0, mat_glass="oak_door", reveal_depth=0.78, hood_mould=True)
        # Central dark forged-iron astragal meeting seam + 3D wrought-iron hinge straps!
        self.add_box_rot_y(cx + ox * 0.10, cz + oz * 0.10, y_base + 0.14, y_base + height * 0.72, 0.05, 0.068, yaw, "dark_bronze", 1.5)
        door_h = height - 0.14
        for strap_f in (0.22, 0.50, 0.74):
            sy_d = y_base + 0.14 + door_h * strap_f
            if sy_d < y_base + height - hw * 0.95:
                for side_l in (-1.0, 1.0):
                    sx_d = cx + px * (side_l * hw * 0.52) + ox * 0.095
                    sz_d = cz + pz * (side_l * hw * 0.52) + oz * 0.095
                    self.add_box_rot_y(sx_d, sz_d, sy_d - 0.028, sy_d + 0.028, 0.036, hw * 0.78, yaw, "dark_bronze", 1.0)
        # Outer stepped stone archivolt piers flanking the doorway
        arch_h = min(hw * 1.32, height * 0.42)
        y_spring = y_base + height - arch_h
        for s in (-1.0, 1.0):
            self.add_box_rot_y(cx + px * s * (hw + 0.46) + ox * 0.44, cz + pz * s * (hw + 0.46) + oz * 0.44, y_base, y_spring + 0.10, 0.88, 0.30, yaw, "limestone_trim", 2.5, vcol=ao_mid)

    def add_niche_statue(self, cx: float, cz: float, out_dx: float, out_dz: float, y_base: float, height: float = 1.15):
        """Small weathered carved stone saint statue standing on a corbel inside the south portal niche."""
        ln = max(math.hypot(out_dx, out_dz), 1e-4)
        ox, oz = out_dx / ln, out_dz / ln
        yaw = math.degrees(math.atan2(-oz, ox))
        sx, sz = cx + ox * 0.18, cz + oz * 0.18
        # Carved pedestal corbel
        self.add_box_rot_y(sx, sz, y_base, y_base + 0.14, 0.24, 0.32, yaw, "limestone_trim", 1.5)
        # Draped lower robe
        self.add_frustum(sx, sz, y_base + 0.14, y_base + height * 0.68, 0.14, 0.11, 8, "limestone_ashlar", 1.5, smooth=True)
        # Shoulders & mantle
        self.add_frustum(sx, sz, y_base + height * 0.66, y_base + height * 0.82, 0.15, 0.10, 8, "limestone_trim", 1.5, smooth=True)
        # Head
        self.add_frustum(sx, sz, y_base + height * 0.82, y_base + height * 0.98, 0.065, 0.055, 8, "limestone_trim", 1.5, smooth=True)

    def add_cross_finial(self, cx: float, cz: float, y_base: float, height: float, arm_span: float, mat: str = "gilded_metal", with_orb: bool = False):
        if with_orb:
            self.add_frustum(cx, cz, y_base, y_base + 0.26, 0.22, 0.38, 10, mat, 1.0, smooth=True)
            self.add_frustum(cx, cz, y_base + 0.26, y_base + 0.62, 0.38, 0.34, 10, mat, 1.0, smooth=True)
            self.add_frustum(cx, cz, y_base + 0.62, y_base + 0.86, 0.34, 0.14, 10, mat, 1.0, smooth=True)
            ys = y_base + 0.82
        else:
            ys = y_base
        self.add_box(cx - 0.07, cx + 0.07, ys, ys + height, cz - 0.07, cz + 0.07, mat, 1.0)
        ay = ys + height * 0.68
        self.add_box(cx - 0.06, cx + 0.06, ay - 0.07, ay + 0.07, cz - arm_span * 0.5, cz + arm_span * 0.5, mat, 1.0)
        self.add_box(cx - arm_span * 0.42, cx + arm_span * 0.42, ay - 0.06, ay + 0.06, cz - 0.06, cz + 0.06, mat, 1.0)

    def add_clock_dial(self, cx: float, cz: float, y_center: float, out_dx: float, out_dz: float, radius: float):
        ln = max(math.hypot(out_dx, out_dz), 1e-4)
        ox, oz = out_dx / ln, out_dz / ln
        px, pz = -oz, ox
        segs = 24
        # Solid closed dial disc — enforce explicit outward winding matching (ox, 0, oz)
        dial_f = []
        dial_b = []
        dial_uvs = []
        rim_in_f = []
        rim_out_f = []
        rim_in_b = []
        rim_out_b = []
        for k in range(segs):
            a = 2.0 * math.pi * k / segs
            ca, sa = math.cos(a), math.sin(a)
            dp, dy = radius * ca, radius * sa
            dial_f.append((cx + px * dp + ox * 0.19, y_center + dy, cz + pz * dp + oz * 0.19))
            dial_b.append((cx + px * dp + ox * 0.02, y_center + dy, cz + pz * dp + oz * 0.02))
            dial_uvs.append((0.5 + 0.485 * ca, 0.5 + 0.485 * sa))
            rim_in_f.append((cx + px * dp * 0.97 + ox * 0.22, y_center + dy * 0.97, cz + pz * dp * 0.97 + oz * 0.22))
            rim_out_f.append((cx + px * dp * 1.065 + ox * 0.22, y_center + dy * 1.065, cz + pz * dp * 1.065 + oz * 0.22))
            rim_in_b.append((cx + px * dp * 0.97 - ox * 0.02, y_center + dy * 0.97, cz + pz * dp * 0.97 - oz * 0.02))
            rim_out_b.append((cx + px * dp * 1.065 - ox * 0.02, y_center + dy * 1.065, cz + pz * dp * 1.065 - oz * 0.02))
        # Ensure CCW outward normal along (ox, 0, oz) for dial_f!
        e1 = Vector(dial_f[1]) - Vector(dial_f[0])
        e2 = Vector(dial_f[2]) - Vector(dial_f[0])
        n_test = e1.cross(e2)
        if n_test.x * ox + n_test.z * oz < 0:
            dial_f.reverse(); dial_b.reverse(); dial_uvs.reverse()
            rim_in_f.reverse(); rim_out_f.reverse(); rim_in_b.reverse(); rim_out_b.reverse()
        self._add_face(dial_f, "clock_dial", 1.0, dial_uvs)
        self._add_face(list(reversed(dial_b)), "dark_bronze", 1.0)
        for k in range(segs):
            kn = (k + 1) % segs
            self._add_face((dial_b[k], dial_b[kn], dial_f[kn], dial_f[k]), "dark_bronze", 1.0)
            # Slender dark-bronze outer bezel ring (NO chunky bright-white donut!)
            self._add_face((rim_in_f[k], rim_out_f[k], rim_out_f[kn], rim_in_f[kn]), "dark_bronze", 2.0)
            self._add_face((rim_out_f[k], rim_out_b[k], rim_out_b[kn], rim_out_f[kn]), "dark_bronze", 2.0)
            self._add_face((rim_in_b[k], rim_in_f[k], rim_in_f[kn], rim_in_b[kn]), "dark_bronze", 2.0)
            self._add_face((rim_out_b[k], rim_in_b[k], rim_in_b[kn], rim_out_b[kn]), "dark_bronze", 2.0)
        # 3D solid gilded clock hands (showing ~10:10 iconic pose!)
        yaw = math.degrees(math.atan2(-oz, ox))
        for hand_ang_deg, hand_len, hand_w, off_o in [(55.0, radius * 0.72, 0.075, 0.20), (-52.0, radius * 0.50, 0.09, 0.23)]:
            ha = math.radians(hand_ang_deg)
            sp, sy = math.cos(ha) * hand_w * 0.5, -math.sin(ha) * hand_w * 0.5
            dx_h, dz_h = px * math.sin(ha) * hand_len, pz * math.sin(ha) * hand_len
            dy_h = math.cos(ha) * hand_len
            pts_f = [
                (cx + ox * (off_o + 0.03) - px * sp, y_center - sy, cz + oz * (off_o + 0.03) - pz * sp),
                (cx + ox * (off_o + 0.03) + px * sp, y_center + sy, cz + oz * (off_o + 0.03) + pz * sp),
                (cx + dx_h + ox * (off_o + 0.03) + px * sp * 0.45, y_center + dy_h + sy * 0.45, cz + dz_h + oz * (off_o + 0.03) + pz * sp * 0.45),
                (cx + dx_h + ox * (off_o + 0.03) - px * sp * 0.45, y_center + dy_h - sy * 0.45, cz + dz_h + oz * (off_o + 0.03) - pz * sp * 0.45),
            ]
            pts_b = [(p[0] - ox * 0.04, p[1], p[2] - oz * 0.04) for p in pts_f]
            self._add_face(pts_f, "gilded_metal", 1.0)
            self._add_face(list(reversed(pts_b)), "gilded_metal", 1.0)
            for vi in range(4):
                vj = (vi + 1) % 4
                self._add_face((pts_b[vi], pts_b[vj], pts_f[vj], pts_f[vi]), "gilded_metal", 1.0)
        self.add_box_rot_y(cx + ox * 0.20, cz + oz * 0.20, y_center - 0.09, y_center + 0.09, 0.10, 0.18, yaw, "gilded_metal", 1.0)

    def build_cathedral(self):
        pb = PLINTH_BOTTOM_Y
        pt = PLINTH_TOP_Y

        # ------------------------------------------------------------------
        # 1. ROMANESQUE WEST BELL TOWER (CLOCHER-PORCHE): x in [-34.3, -23.9], z in [-5.2, +5.0]
        # ------------------------------------------------------------------
        tx0, tx1, tz0, tz1 = -34.3, -23.9, -5.2, 5.0
        tcx, tcz = 0.5 * (tx0 + tx1), 0.5 * (tz0 + tz1)
        # Solid grounded plinth
        self.add_box(tx0 - 0.28, tx1 + 0.28, pb, pt, tz0 - 0.28, tz1 + 0.28, "plinth_stone", 4.0)
        self.add_box(tx0 - 0.34, tx1 + 0.34, pt - 0.22, pt + 0.14, tz0 - 0.34, tz1 + 0.34, "limestone_ashlar", 3.5)
        # Tower shaft built in solid bands between TRUE pierced Romanesque arcade tiers!
        # Lower solid shaft (with rising damp near plinth)
        self.add_weathered_wall_box(tx0, tx1, pt, 18.2, tz0, tz1, "tower_rubble", 4.0, damp_h=1.8, cornice_h=0.6)
        # Solid masonry bands between the 3 belfry arcade tiers & crown below battlements
        self.add_box(tx0, tx1, 21.2, 22.8, tz0, tz1, "tower_rubble", 4.0)
        self.add_box(tx0, tx1, 25.9, 27.6, tz0, tz1, "tower_rubble", 4.0)
        self.add_box(tx0, tx1, 31.2, 33.4, tz0, tz1, "tower_rubble", 4.0)

        # Pierced arcade band walls: recessed dark belfry core + flanking masonry piers around REAL 0.88m-deep openings!
        w_d = 0.88
        tier_specs = [
            # (y0, y1, n_arches, arch_w, is_clock_tier)
            (18.2, 21.2, 2, 1.06, False),
            (22.8, 25.9, 3, 0.96, False),
            (27.6, 31.2, 3, 0.94, True),
        ]
        for y0_t, y1_t, n_arc, a_w, has_clk in tier_specs:
            # Deep shadowed interior belfry chamber core
            self.add_box(tx0 + w_d, tx1 - w_d, y0_t, y1_t, tz0 + w_d, tz1 - w_d, "shadow_recess", 2.0)
            tot_aw = n_arc * a_w + (n_arc - 1) * 0.24
            hw_a = tot_aw * 0.5
            # Build outer flanking masonry walls around each face's opening + true recessed Romanesque arcade!
            for cx_b, cz_b, dx_b, dz_b in [
                (tx0, tcz, -1, 0), (tx1, tcz, 1, 0), (tcx, tz0, 0, -1), (tcx, tz1, 0, 1),
            ]:
                px_b, pz_b = -dz_b, dx_b
                if has_clk:
                    if dz_b > 0:      # South face: clock toward SE corner (+X = -px_b)
                        clk_off, arc_off = -2.25, +1.55
                    elif dx_b > 0:    # East face: clock toward SE corner (+Z = +pz_b)
                        clk_off, arc_off = +2.25, -1.55
                    elif dz_b < 0:    # North face
                        clk_off, arc_off = +2.25, -1.55
                    else:             # West face
                        clk_off, arc_off = -2.25, +1.55
                else:
                    clk_off, arc_off = 0.0, 0.0
                # Span along this face from -half_face to +half_face
                face_len = (tz1 - tz0) if abs(dx_b) > 0 else (tx1 - tx0)
                hf = face_len * 0.5
                s_open0 = arc_off - hw_a
                s_open1 = arc_off + hw_a
                yaw_b = math.degrees(math.atan2(-dz_b, dx_b))
                # Left & right flanking solid masonry piers (closing flush to tower corners!)
                if s_open0 > -hf + 0.05:
                    w_l = s_open0 - (-hf)
                    sc_l = -hf + w_l * 0.5
                    self.add_box_rot_y(cx_b + px_b * sc_l - dx_b * (w_d * 0.5), cz_b + pz_b * sc_l - dz_b * (w_d * 0.5), y0_t, y1_t, w_d, w_l, yaw_b, "tower_rubble", 4.0)
                if s_open1 < hf - 0.05:
                    w_r = hf - s_open1
                    sc_r = s_open1 + w_r * 0.5
                    self.add_box_rot_y(cx_b + px_b * sc_r - dx_b * (w_d * 0.5), cz_b + pz_b * sc_r - dz_b * (w_d * 0.5), y0_t, y1_t, w_d, w_r, yaw_b, "tower_rubble", 4.0)
                # True deeply recessed multi-arch Romanesque arcade with carved colonnettes & capitals!
                ax = cx_b + px_b * arc_off
                az = cz_b + pz_b * arc_off
                self.add_romanesque_arcade(ax, az, dx_b, dz_b, y0_t, y1_t, n_arc, a_w, wall_depth=w_d)
                # Refined Crimson-Red & Antique-Gold Sunburst Clock Dial on upper belfry tier!
                if has_clk:
                    self.add_clock_dial(cx_b + px_b * clk_off, cz_b + pz_b * clk_off, 29.55, dx_b, dz_b, 1.34)

        # Weathered corner quoins alternating long-and-short up the tower shaft (subtle relief, natural stone tone!)
        rng_tq = np.random.default_rng(301)
        qy = pt
        qi = 0
        while qy < 33.0:
            qh = 0.72
            q_top = min(qy + qh, 33.3)
            lx = 0.88 if (qi % 2 == 0) else 0.56
            lz = 0.56 if (qi % 2 == 0) else 0.88
            for sx in (tx0, tx1):
                for sz in (tz0, tz1):
                    xa = sx - 0.035 if sx == tx0 else sx - lx
                    xb = sx + lx if sx == tx0 else sx + 0.035
                    za = sz - 0.035 if sz == tz0 else sz - lz
                    zb = sz + lz if sz == tz0 else sz + 0.035
                    qv = float(rng_tq.uniform(0.88, 1.04))
                    qw = float(rng_tq.uniform(-0.02, 0.02))
                    self.add_box(xa, xb, qy, q_top - 0.025, za, zb, "quoin_stone", 2.8, vcol=(min(1.0, qv + qw), qv, min(1.0, qv - qw), 1.0))
            qy += qh
            qi += 1

        # Weathered stone string courses & Lombard blind-arch corbel friezes between stories (matching tower masonry!)
        story_ys = [10.0, 17.6, 22.1, 26.8, 33.1]
        for sy in story_ys:
            pad = 0.18 if sy != 33.1 else 0.28
            sh = 0.24 if sy != 33.1 else 0.40
            self.add_box(tx0 - pad, tx1 + pad, sy - 0.08, sy + sh, tz0 - pad, tz1 + pad, "limestone_ashlar", 3.0)
            # Lombard corbel dentils directly beneath string course
            for i in range(11):
                t_f = (i + 0.5) / 11.0
                zc = tz0 + 0.6 + t_f * ((tz1 - tz0) - 1.2)
                self.add_box(tx0 - pad * 0.85, tx0 + 0.04, sy - 0.38, sy - 0.06, zc - 0.11, zc + 0.11, "limestone_ashlar", 2.0)
                self.add_box(tx1 - 0.04, tx1 + pad * 0.85, sy - 0.38, sy - 0.06, zc - 0.11, zc + 0.11, "limestone_ashlar", 2.0)
                xc = tx0 + 0.6 + t_f * ((tx1 - tx0) - 1.2)
                self.add_box(xc - 0.11, xc + 0.11, sy - 0.38, sy - 0.06, tz0 - pad * 0.85, tz0 + 0.04, "limestone_ashlar", 2.0)
                self.add_box(xc - 0.11, xc + 0.11, sy - 0.38, sy - 0.06, tz1 - 0.04, tz1 + pad * 0.85, "limestone_ashlar", 2.0)

        # Subtle Lombard vertical pilaster strips (lesenes) on lower tower stories
        for y0_p, y1_p in [(10.3, 17.4)]:
            for frac in (0.333, 0.667):
                zp = tz0 + frac * (tz1 - tz0)
                xp = tx0 + frac * (tx1 - tx0)
                self.add_box(tx0 - 0.10, tx0 + 0.04, y0_p, y1_p, zp - 0.18, zp + 0.18, "limestone_ashlar", 3.0)
                self.add_box(tx1 - 0.04, tx1 + 0.10, y0_p, y1_p, zp - 0.18, zp + 0.18, "limestone_ashlar", 3.0)
                self.add_box(xp - 0.18, xp + 0.18, y0_p, y1_p, tz0 - 0.10, tz0 + 0.04, "limestone_ashlar", 3.0)
                self.add_box(xp - 0.18, xp + 0.18, y0_p, y1_p, tz1 - 0.04, tz1 + 0.10, "limestone_ashlar", 3.0)

        # Deep Triple-Stepped Romanesque West Portal (Clocher-Porche main entrance facing -X!)
        # Built as a TRUE U-shaped hollow surround so oak doors, colonnettes & Trecento fresco are 100% visible!
        pw_c = tcz
        # Left & right projecting masonry piers framing the recessed porch bay
        self.add_box(tx0 - 0.96, tx0 + 0.06, pb, 8.2, pw_c - 3.40, pw_c - 2.35, "limestone_trim", 3.5)
        self.add_box(tx0 - 0.96, tx0 + 0.06, pb, 8.2, pw_c + 2.35, pw_c + 3.40, "limestone_trim", 3.5)
        # Upper spandrel lintel beam snugly meeting the round portal arch
        self.add_box(tx0 - 0.96, tx0 + 0.06, 7.22, 8.25, pw_c - 3.40, pw_c + 3.40, "limestone_trim", 3.5)
        # Portal low triangular stone pediment cap with dark-slate mini roof
        gt_p = 1.06
        p_a, p_b, p_c = (tx0 - 1.00, 8.20, pw_c - 3.55), (tx0 - 1.00, 8.20, pw_c + 3.55), (tx0 - 1.00, 9.25, pw_c)
        q_a, q_b, q_c = (tx0 + 0.06, 8.20, pw_c - 3.55), (tx0 + 0.06, 8.20, pw_c + 3.55), (tx0 + 0.06, 9.25, pw_c)
        self._add_face((p_a, p_b, p_c), "limestone_trim", 3.0)
        self._add_face((q_b, q_a, q_c), "limestone_trim", 3.0)
        self._add_face((p_a, p_c, q_c, q_a), "slate_roof", 3.0)
        self._add_face((p_c, p_b, q_b, q_c), "slate_roof", 3.0)
        self._add_face((p_b, p_a, q_a, q_b), "limestone_trim", 3.0)
        # 3 stepped archivolt colonnette orders & smooth tangent-aligned voussoirs!
        for order, (rad_w, off_x) in enumerate([(2.32, -0.86), (1.92, -0.60), (1.58, -0.36)]):
            for s in (-1.0, 1.0):
                self.add_frustum(tx0 + off_x, pw_c + s * rad_w, 0.2, 4.95, 0.16, 0.15, 8, "limestone_trim", 2.0, smooth=True)
                self.add_box(tx0 + off_x - 0.20, tx0 + off_x + 0.20, 4.82, 5.18, pw_c + s * rad_w - 0.20, pw_c + s * rad_w + 0.20, "limestone_trim", 1.5)
            segs_a = 14
            for k in range(segs_a):
                a0 = math.pi * k / segs_a
                a1 = math.pi * (k + 1) / segs_a
                # Build thick wedge voussoir around arch
                r_in = rad_w - 0.16
                r_out = rad_w + 0.16
                y_sp = 5.08
                fv = [
                    (tx0 + off_x - 0.14, y_sp + math.sin(a0) * r_in * 0.94, pw_c - math.cos(a0) * r_in),
                    (tx0 + off_x - 0.14, y_sp + math.sin(a1) * r_in * 0.94, pw_c - math.cos(a1) * r_in),
                    (tx0 + off_x - 0.14, y_sp + math.sin(a1) * r_out * 0.94, pw_c - math.cos(a1) * r_out),
                    (tx0 + off_x - 0.14, y_sp + math.sin(a0) * r_out * 0.94, pw_c - math.cos(a0) * r_out),
                ]
                bv = [(p[0] + 0.34, p[1], p[2]) for p in fv]
                self._add_face(fv, "limestone_trim", 2.0)
                self._add_face(list(reversed(bv)), "limestone_trim", 2.0)
                for vi in range(4):
                    vj = (vi + 1) % 4
                    self._add_face((bv[vi], bv[vj], fv[vj], fv[vi]), "limestone_trim", 2.0)
        # Studded medieval oak double doors clearly recessed inside the U-frame (proud of tower plinth!)
        self.add_box(tx0 - 0.38, tx0 + 0.04, 0.18, 4.78, pw_c - 1.56, pw_c + 1.56, "oak_door", 2.8)
        self.add_box(tx0 - 0.43, tx0 - 0.32, 0.18, 4.78, pw_c - 0.06, pw_c + 0.06, "dark_bronze", 1.5)
        # Clean dressed limestone threshold covering the plinth band inside the doorway
        self.add_box(tx0 - 0.92, tx0 + 0.04, -0.35, 0.22, pw_c - 2.38, pw_c + 2.38, "limestone_trim", 3.0)
        self.add_box(tx0 - 0.44, tx0 + 0.04, 4.72, 5.10, pw_c - 1.85, pw_c + 1.85, "limestone_trim", 2.0)
        # Iconic painted Trecento Tympanum (solid thick semicircle slab so ALWAYS outward-facing!)
        tymp_f = []
        tymp_b = []
        tymp_uvs = []
        t_segs = 16
        for k in range(t_segs + 1):
            a = math.pi * k / t_segs
            tymp_f.append((tx0 - 0.38, 5.08 + math.sin(a) * 1.48, pw_c - math.cos(a) * 1.56))
            tymp_b.append((tx0 + 0.04, 5.08 + math.sin(a) * 1.48, pw_c - math.cos(a) * 1.56))
            tymp_uvs.append((0.5 - 0.48 * math.cos(a), 0.05 + 0.90 * math.sin(a)))
        self._add_face(tymp_f, "tympanum_fresco", 1.0, tymp_uvs)
        self._add_face(list(reversed(tymp_b)), "limestone_trim", 2.0)
        for k in range(len(tymp_f)):
            kn = (k + 1) % len(tymp_f)
            self._add_face((tymp_b[k], tymp_b[kn], tymp_f[kn], tymp_f[k]), "limestone_trim", 2.0)
        # Two wide low limestone entrance steps on west parvis
        self.add_box(tx0 - 1.50, tx0 - 0.90, -0.35, 0.20, pw_c - 3.65, pw_c + 3.65, "limestone_trim", 3.0)
        self.add_box(tx0 - 2.10, tx0 - 1.44, -0.55, 0.00, pw_c - 3.95, pw_c + 3.95, "plinth_stone", 3.0)

        # (3-Tier Romanesque Bell-Tower Arcades & Clocks now built as TRUE pierced stone openings above!)

        # Authentic Medieval Square Crenellated Battlements (merlons & embrasures — NO cartoon corner pinnacles!)
        # Parapet base wall
        self.add_box(tx0 - 0.18, tx1 + 0.18, 33.4, 34.15, tz0 - 0.18, tz1 + 0.18, "tower_rubble", 3.5)
        # Merlons along all 4 edges (4 merlons per side, including corners)
        n_merl = 4
        for i in range(n_merl):
            frac = i / (n_merl - 1)
            mx = tx0 + 0.72 + frac * ((tx1 - tx0) - 1.44)
            mz = tz0 + 0.72 + frac * ((tz1 - tz0) - 1.44)
            # South & North merlons
            self.add_box(mx - 0.82, mx + 0.82, 34.15, 35.35, tz1 - 0.62, tz1 + 0.22, "tower_rubble", 3.0)
            self.add_box(mx - 0.86, mx + 0.86, 35.25, 35.48, tz1 - 0.66, tz1 + 0.26, "limestone_trim", 2.5)
            self.add_box(mx - 0.82, mx + 0.82, 34.15, 35.35, tz0 - 0.22, tz0 + 0.62, "tower_rubble", 3.0)
            self.add_box(mx - 0.86, mx + 0.86, 35.25, 35.48, tz0 - 0.26, tz0 + 0.66, "limestone_trim", 2.5)
            # West & East merlons (skip corners already placed)
            if 0 < i < n_merl - 1:
                self.add_box(tx0 - 0.22, tx0 + 0.62, 34.15, 35.35, mz - 0.82, mz + 0.82, "tower_rubble", 3.0)
                self.add_box(tx0 - 0.26, tx0 + 0.66, 35.25, 35.48, mz - 0.86, mz + 0.86, "limestone_trim", 2.5)
                self.add_box(tx1 - 0.62, tx1 + 0.22, 34.15, 35.35, mz - 0.82, mz + 0.82, "tower_rubble", 3.0)
                self.add_box(tx1 - 0.66, tx1 + 0.26, 35.25, 35.48, mz - 0.86, mz + 0.86, "limestone_trim", 2.5)

        # Octagonal Weathered Taupe Stone/Aged-Brick Spire rising cleanly behind the battlements!
        self.add_frustum(tcx, tcz, 33.8, 47.4, 3.85, 0.22, 8, "brick_spire", 3.2, yaw_off_deg=22.5)
        # Subtle recessed arched lucarne slits around the middle of the spire (matching cathedral_exterior.jpg!)
        for k in range(8):
            yaw_l = 22.5 + k * 45.0
            rl = math.radians(yaw_l)
            ox_l, oz_l = math.cos(rl), -math.sin(rl)
            lcx, lcz = tcx + ox_l * 2.15, tcz + oz_l * 2.15
            self.add_box_rot_y(lcx, lcz, 39.2, 41.2, 0.85, 0.72, yaw_l, "brick_spire", 2.5)
            self.add_box_rot_y(lcx + ox_l * 0.34, lcz + oz_l * 0.34, 39.4, 40.8, 0.24, 0.36, yaw_l, "shadow_recess", 1.5)
            self.add_frustum(lcx + ox_l * 0.08, lcz + oz_l * 0.08, 41.2, 42.1, 0.52, 0.0, 4, "brick_spire", 2.5, yaw_off_deg=yaw_l + 45.0)

        # Slender dark-iron Cross Finial (reaches y = 49.4 m -> matching swisstopo 48.8 m!)
        self.add_cross_finial(tcx, tcz, 47.3, height=2.1, arm_span=1.05, mat="dark_bronze", with_orb=False)

        # ------------------------------------------------------------------
        # 2. NW ANNEX WING (joined north of bell tower): x in [-34.3, -24.0], z in [-23.0, -5.2]
        #    DSM-calibrated to real ~9.2m eave / ~11.4m ridge height!
        # ------------------------------------------------------------------
        nx0, nx1, nz0, nz1 = -34.3, -24.0, -23.0, -5.2
        self.add_box(nx0 - 0.22, nx1 + 0.22, pb, pt, nz0 - 0.22, nz1 + 0.2, "plinth_stone", 4.0)
        self.add_box(nx0, nx1, pt, 7.8, nz0, nz1, "limestone_ashlar", 4.5)
        self.add_box(nx0 - 0.22, nx1 + 0.22, 7.6, 7.95, nz0 - 0.22, nz1 + 0.1, "limestone_trim", 3.0)
        self.add_gable_roof_z(nx0, nx1, nz0, nz1 + 0.2, 7.8, 10.6, 0.42, 0.42, "slate_roof", "limestone_ashlar", "limestone_trim", 3.8, cap_north=True, cap_south=False)
        # NW annex windows & buttresses
        for z_w in (-19.6, -15.2, -10.8):
            self.add_lancet_window(nx0, z_w, -1, 0, 2.6, 6.8, 1.55, pointed=True, mullions=1)
            self.add_lancet_window(nx1, z_w, 1, 0, 2.8, 6.8, 1.45, pointed=True, mullions=1)
        self.add_lancet_window(0.5 * (nx0 + nx1), nz0, 0, -1, 3.0, 7.2, 2.1, pointed=True, mullions=1)
        self.add_stepped_buttress(nx0, nz0 + 0.2, -1, 0, 0.95, pb, 7.8, 1.35, tiers=2)
        self.add_stepped_buttress(nx1, nz0 + 0.2, 1, 0, 0.95, pb, 7.8, 1.35, tiers=2)
        # Small stone chimney on NW wing
        self.add_box(-30.5, -29.5, 9.6, 12.6, -18.5, -17.5, "limestone_ashlar", 3.0)
        self.add_box(-30.65, -29.35, 12.4, 12.8, -18.65, -17.35, "limestone_trim", 2.0)

        # ------------------------------------------------------------------
        # 3. SW STAIR TURRET REMOVED (real cathedral_exterior.jpg has clean south aisle meeting tower!)
        # ------------------------------------------------------------------

        # ------------------------------------------------------------------
        # 4. 15TH-CENTURY GOTHIC NAVE & SIDE AISLES (4 Bays): x in [-23.9, +1.2]
        # ------------------------------------------------------------------
        nvx0, nvx1 = -23.9, 1.2
        nvz0, nvz1 = -5.3, 5.3
        # Central nave clerestory mass (weathered pebbled Valais lime-render with cornice rain-drip AO — DSM-calibrated!)
        self.add_weathered_wall_box(nvx0, nvx1, pb, 15.1, nvz0, nvz1, "weathered_plaster", 4.2, damp_h=1.2, cornice_h=1.35)
        self.add_box(nvx0 - 0.1, nvx1 + 0.1, 14.85, 15.30, nvz0 - 0.28, nvz1 + 0.28, "limestone_trim", 3.0)
        # Low-slope dark grey-blue Valaisan slate nave roof (DSM-calibrated to 0.5m swissSURFACE3D!)
        self.add_gable_roof_x(nvx0, nvx1, nvz0, nvz1, 15.1, 19.9, 0.45, 0.2, "slate_roof", "weathered_plaster", "limestone_trim", 4.0, cap_west=True, cap_east=False)

        # North & South Side Aisles (weathered pebbled lime-render bays with rising damp & cornice streaks!)
        an_z0, an_z1 = -11.3, -5.3
        as_z0, as_z1 = 5.3, 11.2
        # North aisle (DSM-calibrated lean-to roof!)
        self.add_box(nvx0 - 0.15, nvx1 + 0.1, pb, pt, an_z0 - 0.16, an_z1, "plinth_stone", 4.0)
        self.add_weathered_wall_box(nvx0, nvx1, pt, 9.7, an_z0, an_z1, "weathered_plaster", 4.2, damp_h=1.65, cornice_h=1.20)
        self.add_box(nvx0 - 0.1, nvx1 + 0.1, 9.45, 9.85, an_z0 - 0.22, an_z1, "limestone_trim", 3.0)
        self.add_lean_to_roof_x(nvx0 - 0.1, nvx1 + 0.1, an_z0, an_z1, 9.75, 12.1, "slate_roof", "limestone_trim", 3.8)
        # South aisle (weathered stepped Valais stone water-table plinth + basal moss/AO grime!)
        def _plinth_moss_vcol(_x: float, y: float, _z: float):
            # Deep mossy-earth contact grime at ground level (y<=0.08) rising into weathered pale-grey Valais limestone!
            t_m = max(0.0, min(1.0, (y + 0.25) / 0.72))
            ao_m = 0.54 + 0.44 * (t_m ** 0.75)
            # Slight mossy green-olive cast near ground contact
            r = ao_m * (0.92 + 0.08 * t_m)
            g = ao_m * (0.98 + 0.02 * t_m)
            b = ao_m * (0.86 + 0.14 * t_m)
            return (min(1.0, r), min(1.0, g), min(1.0, b), 1.0)

        # South aisle plinth: split raised water-table kerb cleanly around South Nave Portal (bx_c=-14.49, width=2.55) so zero tan strip crosses the oak door!
        sp_x = nvx0 + 1.5 * ((nvx1 - nvx0) / 4.0)
        self.add_box(nvx0 - 0.20, nvx1 + 0.15, pb, 0.12, as_z0, as_z1 + 0.26, "plinth_stone", 3.6, vcol=_plinth_moss_vcol)
        for seg_a, seg_b in [(nvx0 - 0.15, sp_x - 1.46), (sp_x + 1.46, nvx1 + 0.10)]:
            self.add_box(seg_a, seg_b, 0.10, pt + 0.06, as_z0, as_z1 + 0.16, "limestone_ashlar", 3.2, vcol=_plinth_moss_vcol)
            self.add_box(seg_a - 0.01, seg_b + 0.01, pt + 0.02, pt + 0.14, as_z0, as_z1 + 0.19, "limestone_trim", 2.8, vcol=(0.82, 0.82, 0.78, 1.0))
        self.add_weathered_wall_box(nvx0, nvx1, pt + 0.06, 9.9, as_z0, as_z1, "weathered_plaster", 4.2, damp_h=1.65, cornice_h=1.20)
        self.add_box(nvx0 - 0.1, nvx1 + 0.1, 9.65, 10.05, as_z0, as_z1 + 0.22, "limestone_trim", 3.0)
        self.add_lean_to_roof_x(nvx0 - 0.1, nvx1 + 0.1, as_z1, as_z0, 9.95, 12.2, "slate_roof", "limestone_trim", 3.8)

        # 4 Gothic Bays along nave & aisles: stepped stone buttresses + deeply recessed lancets + Gothic south portal!
        n_bays = 4
        bay_w = (nvx1 - nvx0) / n_bays
        for b in range(n_bays):
            bx_c = nvx0 + (b + 0.5) * bay_w
            self.add_lancet_window(bx_c, an_z0, 0, -1, 2.8, 8.6, 2.05, pointed=True, mullions=1, reveal_depth=0.52)
            if b != 1:
                self.add_lancet_window(bx_c, as_z1, 0, 1, 2.8, 8.6, 2.05, pointed=True, mullions=1, reveal_depth=0.72, hood_mould=True)
            else:
                # Authentic Gothic Pointed-Arch South Portal + recessed statue niche with carved saint figure above!
                self.add_pointed_portal(bx_c, as_z1, 0, 1, 0.0, 4.9, 2.55)
                self.add_lancet_window(bx_c, as_z1, 0, 1, 5.5, 7.3, 1.05, pointed=True, mullions=0, mat_glass="shadow_recess", reveal_depth=0.38, hood_mould=True)
                self.add_niche_statue(bx_c, as_z1, 0, 1, 5.54, height=1.18)
                # Authentic Covered Wooden Crucifix Shrine mounted on buttress immediately left (west) of south portal!
                sh_x = nvx0 + 1.0 * bay_w
                sh_z = as_z1 + 1.56
                # Low weathered limestone shrine pedestal
                self.add_box(sh_x - 0.52, sh_x + 0.52, pb, 1.02, sh_z - 0.44, sh_z + 0.38, "plinth_stone", 2.5)
                self.add_box(sh_x - 0.58, sh_x + 0.58, 1.00, 1.15, sh_z - 0.48, sh_z + 0.42, "limestone_trim", 2.0)
                # Slender dark weathered timber cross (upright post + crossbar)
                self.add_box(sh_x - 0.09, sh_x + 0.09, 1.12, 5.38, sh_z - 0.06, sh_z + 0.12, "dark_timber", 2.0)
                self.add_box(sh_x - 0.88, sh_x + 0.88, 4.30, 4.50, sh_z - 0.05, sh_z + 0.14, "dark_timber", 2.0)
                # Carved weathered corpus silhouette on cross
                self.add_box(sh_x - 0.12, sh_x + 0.12, 2.88, 4.28, sh_z + 0.11, sh_z + 0.24, "oak_door", 1.5)
                self.add_box(sh_x - 0.68, sh_x + 0.68, 4.16, 4.34, sh_z + 0.11, sh_z + 0.21, "oak_door", 1.5)
                self.add_box(sh_x - 0.11, sh_x + 0.11, 4.34, 4.60, sh_z + 0.12, sh_z + 0.26, "oak_door", 1.5)
                # Crisp pitched dark-slate/shingle gable canopy hood sheltering the crucifix (matching cathedral_exterior.jpg!)
                self.add_box(sh_x - 1.08, sh_x + 1.08, 5.18, 5.30, sh_z - 0.50, sh_z + 0.64, "dark_timber", 2.0)
                self.add_gable_roof_z(
                    sh_x - 1.14, sh_x + 1.14, sh_z - 0.56, sh_z + 0.72,
                    5.26, 6.24, 0.18, 0.16, "slate_roof", "dark_timber", "dark_timber", 2.2,
                    cap_north=True, cap_south=True,
                )
            # Understated small dark-recessed clerestory lunettes (matching cathedral_exterior.jpg!)
            self.add_lancet_window(bx_c, nvz0, 0, -1, 13.0, 14.5, 1.25, pointed=False, mullions=0, mat_glass="shadow_recess", reveal_depth=0.30, hood_mould=False)
            self.add_lancet_window(bx_c, nvz1, 0, 1, 13.0, 14.5, 1.25, pointed=False, mullions=0, mat_glass="shadow_recess", reveal_depth=0.30, hood_mould=False)
        # Stepped dressed-stone buttresses between bays + sloped stone gutter flying-buttress walls & gablet caps (matches cathedral_exterior.jpg!)
        def _add_sloped_buttress_spur(bx_s: float, z_in: float, z_out: float, y_base: float, y_in_top: float, y_out_top: float):
            """Sloped trapezoidal stone flying-buttress wall with overhanging sloped gutter coping cap & outer gablet peak."""
            sgn = 1.0 if z_out > z_in else -1.0
            hw = 0.32
            # 1. Sloped masonry spur wall (trapezoid in YZ extruded along X in [bx_s-hw, bx_s+hw])
            z_a, z_b = min(z_in, z_out), max(z_in, z_out)
            y_a = y_in_top if z_in < z_out else y_out_top
            y_b = y_out_top if z_in < z_out else y_in_top
            x0, x1 = bx_s - hw, bx_s + hw
            p_b0, p_b1 = (x0, y_base, z_a), (x0, y_base, z_b)
            p_t0, p_t1 = (x0, y_a, z_a), (x0, y_b, z_b)
            q_b0, q_b1 = (x1, y_base, z_a), (x1, y_base, z_b)
            q_t0, q_t1 = (x1, y_a, z_a), (x1, y_b, z_b)
            ao_w = (0.84, 0.83, 0.80, 1.0)
            self._add_face((p_b0, p_b1, p_t1, p_t0), "limestone_ashlar", 3.5, vcol=ao_w)
            self._add_face((q_b1, q_b0, q_t0, q_t1), "limestone_ashlar", 3.5, vcol=ao_w)
            self._add_face((p_t0, p_t1, q_t1, q_t0), "limestone_ashlar", 3.5, vcol=ao_w)
            self._add_face((p_b1, p_b0, q_b0, q_b1), "limestone_ashlar", 3.5, vcol=ao_w)
            self._add_face((q_b0, p_b0, p_t0, q_t0), "limestone_ashlar", 3.5, vcol=ao_w)
            self._add_face((p_b1, q_b1, q_t1, p_t1), "limestone_ashlar", 3.5, vcol=ao_w)
            # 2. Projecting sloped stone gutter coping cap running along the exact downward slope!
            cw = hw + 0.11
            ch = 0.22
            z_ca, z_cb = z_a - 0.08, z_b + 0.08
            slope = (y_b - y_a) / max(z_b - z_a, 0.1)
            yc_a = y_a + slope * (z_ca - z_a)
            yc_b = y_b + slope * (z_cb - z_b)
            cx0, cx1 = bx_s - cw, bx_s + cw
            cp_b0, cp_b1 = (cx0, yc_a - 0.06, z_ca), (cx0, yc_b - 0.06, z_cb)
            cp_t0, cp_t1 = (cx0, yc_a + ch, z_ca), (cx0, yc_b + ch, z_cb)
            cq_b0, cq_b1 = (cx1, yc_a - 0.06, z_ca), (cx1, yc_b - 0.06, z_cb)
            cq_t0, cq_t1 = (cx1, yc_a + ch, z_ca), (cx1, yc_b + ch, z_cb)
            ao_c = (0.78, 0.77, 0.74, 1.0)
            self._add_face((cp_b0, cp_b1, cp_t1, cp_t0), "limestone_trim", 2.5, vcol=ao_c)
            self._add_face((cq_b1, cq_b0, cq_t0, cq_t1), "limestone_trim", 2.5, vcol=ao_c)
            self._add_face((cp_t0, cp_t1, cq_t1, cq_t0), "limestone_trim", 2.5, vcol=(0.88, 0.87, 0.84, 1.0))
            self._add_face((cp_b1, cp_b0, cq_b0, cq_b1), "limestone_trim", 2.5, vcol=(0.62, 0.61, 0.59, 1.0))
            self._add_face((cq_b0, cp_b0, cp_t0, cq_t0), "limestone_trim", 2.5, vcol=ao_c)
            self._add_face((cp_b1, cq_b1, cq_t1, cp_t1), "limestone_trim", 2.5, vcol=ao_c)
            # 3. Pointed triangular limestone gablet cap crowning the outer buttress pier (exact match to cathedral_exterior.jpg!)
            gz0 = z_out - sgn * 0.05
            gz1 = z_out + sgn * 0.92
            gza, gzb = min(gz0, gz1), max(gz0, gz1)
            gw = 0.46
            y_gb = y_out_top - 1.35
            y_gp = y_out_top + 0.55
            gx0, gx1 = bx_s - gw, bx_s + gw
            # Pitched gablet prism whose ridge runs along Z
            self._add_face(((gx0, y_gb, gza), (gx1, y_gb, gza), (bx_s, y_gp, gza)), "limestone_trim", 2.5, vcol=ao_c)
            self._add_face(((gx1, y_gb, gzb), (gx0, y_gb, gzb), (bx_s, y_gp, gzb)), "limestone_trim", 2.5, vcol=ao_c)
            self._add_face(((gx0, y_gb, gzb), (gx0, y_gb, gza), (bx_s, y_gp, gza), (bx_s, y_gp, gzb)), "limestone_trim", 2.5, vcol=(0.86, 0.85, 0.82, 1.0))
            self._add_face(((gx1, y_gb, gza), (gx1, y_gb, gzb), (bx_s, y_gp, gzb), (bx_s, y_gp, gza)), "limestone_trim", 2.5, vcol=(0.86, 0.85, 0.82, 1.0))
            self._add_face(((gx0, y_gb, gza), (gx0, y_gb, gzb), (gx1, y_gb, gzb), (gx1, y_gb, gza)), "limestone_trim", 2.5, vcol=(0.62, 0.61, 0.59, 1.0))

        for b in range(n_bays + 1):
            bx = nvx0 + b * bay_w
            self.add_stepped_buttress(bx, an_z0, 0, -1, 1.08, pb, 10.6, 1.72, tiers=3)
            self.add_stepped_buttress(bx, as_z1, 0, 1, 1.08, pb, 10.6, 1.72, tiers=3)
            # Weathered 2-step dressed limestone plinth collar around south aisle buttress toes (matches Mapillary closeup!)
            self.add_box(bx - 0.72, bx + 0.72, pb, 0.24, as_z1 - 0.05, as_z1 + 1.92, "plinth_stone", 3.2, vcol=_plinth_moss_vcol)
            self.add_box(bx - 0.64, bx + 0.64, 0.22, 0.68, as_z1 - 0.05, as_z1 + 1.84, "limestone_ashlar", 3.0, vcol=_plinth_moss_vcol)
            self.add_box(bx - 0.68, bx + 0.68, 0.64, 0.78, as_z1 - 0.05, as_z1 + 1.88, "limestone_trim", 2.5, vcol=(0.80, 0.80, 0.76, 1.0))
            if 0 < b < n_bays:
                _add_sloped_buttress_spur(bx, as_z0, as_z1 + 0.32, 10.2, 13.35, 11.95)
                _add_sloped_buttress_spur(bx, an_z1, an_z0 - 0.32, 10.2, 13.35, 11.95)

        # ------------------------------------------------------------------
        # 5. CROSSING & TRANSEPT ARMS (Chapelle Saint-André N + Chapelle Sainte-Barbe S)
        # ------------------------------------------------------------------
        trx0, trx1 = 1.2, 17.8
        self.add_box(trx0, trx1, pb, 15.1, nvz0, nvz1, "weathered_plaster", 6.0)
        self.add_gable_roof_x(trx0 - 0.1, trx1 + 0.1, nvz0, nvz1, 15.1, 19.9, 0.45, 0.0, "slate_roof", "weathered_plaster", "limestone_trim", 4.0, cap_west=False, cap_east=False)

        # (Crossing Flèche REMOVED: real Cathédrale Notre-Dame du Glarier has a clean uninterrupted nave/choir slate ridge
        #  verified in refs/cathedral_exterior.jpg, refs/valere_majorie.jpg, and Mapillary street-level reference!)

        # North Transept Arm (Chapelle Saint-André): tall inner arm (z in [-13.2, -5.3]) + lower outer north sacristy (z in [-23.2, -13.2]) — DSM-fitted!
        nt_x0, nt_x1, nt_z0, nt_z_mid, nt_z1 = 1.3, 17.8, -23.2, -13.2, -5.3
        # Tall inner north transept arm joining crossing
        self.add_box(nt_x0 - 0.16, nt_x1 + 0.16, pb, pt, nt_z_mid, nt_z1, "plinth_stone", 4.0)
        self.add_box(nt_x0, nt_x1, pt, 14.5, nt_z_mid, nt_z1, "weathered_plaster", 6.0)
        self.add_box(nt_x0 - 0.24, nt_x1 + 0.24, 14.2, 14.65, nt_z_mid - 0.24, nt_z1, "limestone_trim", 3.0)
        self.add_gable_roof_z(nt_x0, nt_x1, nt_z_mid, nt_z1 + 1.0, 14.5, 18.8, 0.45, 0.45, "slate_roof", "weathered_plaster", "limestone_trim", 4.0, cap_north=True, cap_south=False)
        # Lower outer north sacristy/cloister wing (DSM ~8.8m!)
        self.add_box(nt_x0 - 0.16, nt_x1 + 0.16, pb, pt, nt_z0 - 0.16, nt_z_mid, "plinth_stone", 4.0)
        self.add_box(nt_x0, nt_x1, pt, 7.6, nt_z0, nt_z_mid, "weathered_plaster", 6.0)
        self.add_box(nt_x0 - 0.24, nt_x1 + 0.24, 7.4, 7.8, nt_z0 - 0.24, nt_z_mid, "limestone_trim", 3.0)
        self.add_gable_roof_z(nt_x0, nt_x1, nt_z0, nt_z_mid + 0.4, 7.6, 9.6, 0.42, 0.42, "slate_roof", "weathered_plaster", "limestone_trim", 4.0, cap_north=True, cap_south=False)
        nt_xm = 0.5 * (nt_x0 + nt_x1)
        self.add_lancet_window(nt_xm, nt_z0, 0, -1, 2.6, 6.6, 2.15, pointed=True, mullions=2)
        self.add_lancet_window(nt_xm - 4.4, nt_z0, 0, -1, 2.8, 6.4, 1.65, pointed=True, mullions=1)
        self.add_lancet_window(nt_xm + 4.4, nt_z0, 0, -1, 2.8, 6.4, 1.65, pointed=True, mullions=1)
        for zw in (-18.6, -9.6):
            self.add_lancet_window(nt_x0, zw, -1, 0, 2.8, 6.6 if zw < -13.2 else 11.2, 1.75, pointed=True, mullions=1)
            self.add_lancet_window(nt_x1, zw, 1, 0, 2.8, 6.6 if zw < -13.2 else 11.2, 1.75, pointed=True, mullions=1)
        self.add_stepped_buttress(nt_x0 + 0.3, nt_z0, 0, -1, 1.2, pb, 7.2, 1.75, tiers=2)
        self.add_stepped_buttress(nt_x1 - 0.3, nt_z0, 0, -1, 1.2, pb, 7.2, 1.75, tiers=2)

        # South Transept Arm (Chapelle Sainte-Barbe) — AUTHENTIC FLAT CORNICE & SINGLE LANCET!
        # Calibrated directly against cathedral_exterior.jpg & cathedral_exterior_edge_overlay.png:
        # NO towering triangular gable, NO dual giant glass stickers, NO giant front buttresses!
        # Subdivided south face edges so macro plaster weathering clouds vary naturally across the wide facade!
        st_poly = [(1.1, 5.3), (15.9, 5.3), (15.9, 12.8), (11.9, 15.3), (8.3, 15.3), (4.7, 15.3), (1.1, 15.3)]
        # Stepped Valais stone plinth skirt with basal moss/AO grime & weathered chamfered drip ledge — GAPPED cleanly at South Transept Portal (x in [5.12, 7.88]) so ZERO tan strip ever cuts across the oak door!
        st_foot_poly = [(0.92, 5.2), (16.08, 5.2), (16.08, 12.92), (12.02, 15.52), (8.3, 15.52), (4.7, 15.52), (0.92, 15.52)]
        st_kerb_back_poly = [(1.02, 5.25), (15.98, 5.25), (15.98, 12.86), (11.96, 15.26), (1.02, 15.26)]
        self.add_prism(st_foot_poly, pb, 0.10, "plinth_stone", 3.6, vcol=_plinth_moss_vcol)
        self.add_prism(st_kerb_back_poly, 0.08, pt + 0.08, "limestone_ashlar", 3.2, vcol=_plinth_moss_vcol)
        self.add_prism(st_kerb_back_poly, pt + 0.04, pt + 0.15, "limestone_trim", 2.8, vcol=(0.84, 0.84, 0.80, 1.0))
        # Raised front plinth kerb ONLY flanking the doorway (x in [1.02, 5.12] and [7.88, 11.96]) — completely clear across oak door!
        for kx0, kx1 in [(1.02, 5.12), (7.88, 11.96)]:
            self.add_box(kx0, kx1, 0.08, pt + 0.08, 15.24, 15.42, "limestone_ashlar", 3.2, vcol=_plinth_moss_vcol)
            self.add_box(kx0, kx1, pt + 0.04, pt + 0.15, 15.24, 15.44, "limestone_trim", 2.8, vcol=(0.84, 0.84, 0.80, 1.0))
        # Subtle irregular weathered pale Valais limestone kerb-stone breakup blocks along south transept frontage (flanking doorway!)
        rng_pk = np.random.default_rng(407)
        for seg_x0, seg_x1 in [(1.05, 5.05), (7.95, 11.95)]:
            kx = seg_x0
            while kx < seg_x1 - 0.15:
                kw = min(float(rng_pk.uniform(0.74, 1.28)), seg_x1 - kx)
                kh = float(rng_pk.uniform(0.30, 0.40))
                kd = float(rng_pk.uniform(0.14, 0.21))
                kv = float(rng_pk.uniform(0.84, 0.96))
                self.add_box(kx, kx + kw - 0.02, -0.35, kh, 15.26, 15.30 + kd, "limestone_ashlar", 2.8, vcol=(kv * 0.94, kv * 0.96, kv * 0.89, 1.0))
                kx += kw
        self.add_weathered_prism(st_poly, pt + 0.08, 15.6, "weathered_plaster", 4.2, damp_h=1.95, cornice_h=2.15)
        # Bold 4-tier projecting moulded limestone cornice + dark zinc/slate weathering cap at y=14.98..16.00 (matches refs/cathedral_exterior.jpg!)
        st_corn_t1 = [(0.98, 5.2), (16.02, 5.2), (16.02, 12.86), (11.96, 15.42), (0.98, 15.42)]
        st_corn_t2 = [(0.86, 5.15), (16.14, 5.15), (16.14, 12.92), (12.04, 15.58), (0.86, 15.58)]
        st_corn_t3 = [(0.60, 5.05), (16.40, 5.05), (16.40, 13.06), (12.22, 15.86), (0.60, 15.86)]
        st_corn_cap = [(0.54, 5.02), (16.46, 5.02), (16.46, 13.10), (12.26, 15.92), (0.54, 15.92)]
        self.add_prism(st_corn_t1, 14.98, 15.18, "limestone_trim", 3.0, vcol=(0.76, 0.75, 0.72, 1.0))
        self.add_prism(st_corn_t2, 15.18, 15.48, "limestone_trim", 3.0, vcol=(0.64, 0.63, 0.60, 1.0))
        self.add_prism(st_corn_t3, 15.48, 15.86, "limestone_trim", 3.0, vcol=(0.86, 0.85, 0.81, 1.0))
        self.add_prism(st_corn_cap, 15.86, 16.00, "slate_roof", 3.0, vcol=(0.68, 0.68, 0.70, 1.0))

        # Authentic Parvis Green Lawn Beds with Weathered Valais Granite Curb/Edging around the Cypress & South Nave (matches Mapillary 1969702140165070, kills melted mound!)
        def _add_parvis_lawn_bed(x0: float, x1: float, z0: float, z1: float, seed: int):
            rng_lb = np.random.default_rng(seed)
            def _ground_y(z_val: float) -> float:
                # Gentle south parvis grade matching DTM: ~-0.06m at z=13.2 sloping to ~-0.24m at z=22.0
                return -0.05 - 0.020 * max(0.0, z_val - 13.0)
            # Subdivided organic mossy parvis lawn surface (finer 1.6m grid + tighter UV tiling for crisp 6m grass/leaf-litter texture!)
            nx_l = max(5, int((x1 - x0) / 1.6))
            nz_l = max(5, int((z1 - z0) / 1.6))
            xs_l = np.linspace(x0 + 0.14, x1 - 0.14, nx_l + 1)
            zs_l = np.linspace(z0 + 0.14, z1 - 0.14, nz_l + 1)
            pts_g = []
            vcs_g = []
            for iz in range(nz_l + 1):
                row_p = []
                row_c = []
                for ix in range(nx_l + 1):
                    px_v, pz_v = float(xs_l[ix]), float(zs_l[iz])
                    # Slight natural crown in center of bed, dipping cleanly to curb inner rim
                    fx = 1.0 - abs((ix / nx_l) * 2.0 - 1.0)
                    fz = 1.0 - abs((iz / nz_l) * 2.0 - 1.0)
                    crown = 0.052 * (fx * fz) ** 0.55
                    py_v = _ground_y(pz_v) + 0.068 + crown + float(rng_lb.uniform(-0.018, 0.018))
                    edge_ao = 0.68 + 0.32 * min(1.0, min(fx, fz) * 2.0)
                    # Organic dappled leaf-litter / sunlit-turf warmth breakup across bed
                    warm = float(rng_lb.uniform(-0.08, 0.10))
                    tone = float(rng_lb.uniform(0.76, 1.18)) * edge_ao
                    row_p.append((px_v, py_v, pz_v))
                    row_c.append((
                        min(1.0, max(0.2, tone * (0.96 + warm))),
                        min(1.0, max(0.2, tone * (1.03 - 0.25 * max(0.0, warm)))),
                        min(1.0, max(0.2, tone * (0.85 - 0.40 * max(0.0, warm)))),
                        1.0,
                    ))
                pts_g.append(row_p)
                vcs_g.append(row_c)
            for iz in range(nz_l):
                for ix in range(nx_l):
                    # Upward-facing quad (+Y normal in glTF Y-up)
                    p00, p10 = pts_g[iz][ix], pts_g[iz][ix + 1]
                    p11, p01 = pts_g[iz + 1][ix + 1], pts_g[iz + 1][ix]
                    c00, c10 = vcs_g[iz][ix], vcs_g[iz][ix + 1]
                    c11, c01 = vcs_g[iz + 1][ix + 1], vcs_g[iz + 1][ix]
                    self._add_face((p00, p01, p11, p10), "parvis_lawn", 1.25, vcol=tuple((a + b + c + d) * 0.25 for a, b, c, d in zip(c00, c01, c11, c10)))
            # Jointed weathered Valais granite kerbstones framing all 4 sides of the bed (buried to y=-1.3m so ZERO float!)
            kw_b = 0.18
            # Front (south, z=z1) & Back (north, z=z0) kerb runs along X
            for kz in (z0, z1):
                gy = _ground_y(kz)
                kx = x0
                while kx < x1 - 0.05:
                    bl = min(float(rng_lb.uniform(1.65, 2.35)), x1 - kx)
                    kv = float(rng_lb.uniform(0.76, 0.90))
                    self.add_box(kx, kx + bl - 0.015, -1.30, gy + 0.14, kz - kw_b * 0.5, kz + kw_b * 0.5, "limestone_ashlar", 2.6, vcol=(kv * 0.94, kv * 0.95, kv * 0.92, 1.0))
                    kx += bl
            # Left (west, x=x0) & Right (east, x=x1) kerb runs along Z
            for kx_e in (x0, x1):
                kz = z0 + kw_b * 0.5
                while kz < z1 - kw_b * 0.5 - 0.05:
                    bl = min(float(rng_lb.uniform(1.65, 2.35)), z1 - kw_b * 0.5 - kz)
                    gy = _ground_y(kz + 0.5 * bl)
                    kv = float(rng_lb.uniform(0.76, 0.90))
                    self.add_box(kx_e - kw_b * 0.5, kx_e + kw_b * 0.5, -1.30, gy + 0.14, kz, kz + bl - 0.015, "limestone_ashlar", 2.6, vcol=(kv * 0.94, kv * 0.95, kv * 0.92, 1.0))
                    kz += bl

        # East parvis lawn bed framing the cypress at (-0.45, 20.64) + West parvis lawn bed (clean cobbled walkway to South Nave Portal in between!)
        _add_parvis_lawn_bed(-11.4, 1.15, 13.4, 22.1, seed=511)
        _add_parvis_lawn_bed(-23.4, -17.8, 13.4, 20.6, seed=512)
        # Authentic pitched hipped dark-slate roof rising cleanly behind the flat cornice to meet the crossing ridge!
        # Matches refs/valere_majorie.jpg (crisp pitched hipped slate roof from above) while staying tucked behind
        # the flat cornice from street level in refs/cathedral_exterior.jpg (DSM-fitted to 15.9..18.9m)!
        st_eave_ring = [(0.92, 15.96, 5.2), (16.08, 15.96, 5.2), (16.08, 15.96, 12.88), (11.98, 15.96, 15.48), (0.92, 15.96, 15.48)]
        st_ridge_n = (8.4, 19.35, 5.2)
        st_ridge_s = (7.2, 18.85, 11.4)
        # 4 sloped hipped slate facets joining cornice eave cleanly to the ridge crest
        self._add_face((st_eave_ring[0], st_eave_ring[4], st_ridge_s, st_ridge_n), "slate_roof", 3.8)
        self._add_face((st_eave_ring[4], st_eave_ring[3], st_ridge_s), "slate_roof", 3.8)
        self._add_face((st_eave_ring[3], st_eave_ring[2], st_ridge_s), "slate_roof", 3.8)
        self._add_face((st_eave_ring[2], st_eave_ring[1], st_ridge_n, st_ridge_s), "slate_roof", 3.8)
        self._add_face((st_eave_ring[1], st_eave_ring[0], st_ridge_n), "slate_roof", 3.8)
        # Iconic small dark-bronze ball finial (pommeau) centered above the south transept cornice
        self.add_frustum(6.5, 14.5, 16.05, 17.15, 0.06, 0.05, 8, "dark_bronze", 1.0, smooth=True)
        self.add_frustum(6.5, 14.5, 17.05, 17.40, 0.16, 0.22, 10, "dark_bronze", 1.0, smooth=True)
        self.add_frustum(6.5, 14.5, 17.40, 17.70, 0.22, 0.04, 10, "dark_bronze", 1.0, smooth=True)

        # Weathered flush-dressed limestone corner quoins on South Transept SW & SE corners (blended into plaster, NO Tetris white!)
        rng_sq = np.random.default_rng(402)
        qy_st = pt
        qi_st = 0
        while qy_st < 15.4:
            qh = 0.68
            q_top = min(qy_st + qh - 0.02, 15.5)
            lx = 0.84 if (qi_st % 2 == 0) else 0.50
            # Natural block-by-block tonal variation + subtle rising damp near base & cornice shadow near top
            base_damp = 0.82 + 0.18 * min(1.0, max(0.0, (qy_st - pt) / 1.6))
            top_shd = 0.86 + 0.14 * min(1.0, max(0.0, (15.5 - qy_st) / 1.3))
            env_ao = base_damp * top_shd
            qv_l = float(rng_sq.uniform(0.90, 1.04)) * env_ao
            qv_r = float(rng_sq.uniform(0.90, 1.04)) * env_ao
            self.add_box(1.075, 1.1 + lx, qy_st, q_top, 14.72, 15.325, "quoin_stone", 2.8, vcol=(min(1.0, qv_l * 1.01), qv_l, min(1.0, qv_l * 0.96), 1.0))
            self.add_box(11.9 - lx, 11.925, qy_st, q_top, 14.72, 15.325, "quoin_stone", 2.8, vcol=(min(1.0, qv_r * 1.01), qv_r, min(1.0, qv_r * 0.96), 1.0))
            qy_st += qh
            qi_st += 1

        # SINGLE centered deeply recessed 2-light Gothic lancet window with rosette tracery on South Transept (x=6.5)!
        self.add_lancet_window(6.5, 15.3, 0, 1, 4.6, 13.5, 2.15, pointed=True, mullions=1, mat_glass="stained_glass", reveal_depth=0.78, hood_mould=True)
        # Recessed Gothic pointed-arch South Transept Doorway directly beneath the lancet!
        self.add_pointed_portal(6.5, 15.3, 0, 1, 0.0, 3.45, 2.25)
        # Iconic Forged Oxidized-Iron Tie-Rod Crosses (ancres de tirant) flanking the south transept face!
        self.add_iron_tie_cross(1.65, 15.3, 9.6, 0, 1, size=0.98)
        self.add_iron_tie_cross(11.25, 15.3, 9.6, 0, 1, size=0.98)
        # Upper corner horizontal forged oxidized-iron tie-bar straps + pair of carved stone corbel blocks (matching cathedral_exterior.jpg!)
        self.add_box(1.2, 2.35, 14.66, 14.80, 15.29, 15.39, "rust_iron", 1.0)
        self.add_box(10.65, 11.80, 14.66, 14.80, 15.29, 15.39, "rust_iron", 1.0)
        for cx_corb in (2.38, 2.86):
            self.add_box(cx_corb - 0.14, cx_corb + 0.14, 14.48, 14.88, 15.28, 15.62, "limestone_ashlar", 2.0, vcol=(0.82, 0.81, 0.79, 1.0))
        # Side lancet on east wall of south transept
        self.add_lancet_window(15.9, 9.2, 1, 0, 3.8, 11.4, 1.9, pointed=True, mullions=1, reveal_depth=0.50)

        # ------------------------------------------------------------------
        # 6. EXTENDED CHOIR (2 bays) & 5-SIDED POLYGONAL APSE: x in [17.8, 29.8]
        # ------------------------------------------------------------------
        chx0, chx1 = 17.8, 26.5
        self.add_box(chx0, chx1, pb, pt, nvz0 - 0.16, nvz1 + 0.16, "plinth_stone", 4.0)
        self.add_box(chx0, chx1, pt, 15.1, nvz0, nvz1, "weathered_plaster", 6.0)
        # Continuous clerestory eave cornice across crossing & choir
        self.add_box(nvx0 - 0.1, chx1 + 0.15, 14.85, 15.30, nvz0 - 0.28, nvz1 + 0.28, "limestone_trim", 3.0)
        self.add_gable_roof_x(chx0 - 0.1, chx1 + 0.05, nvz0, nvz1, 15.1, 19.9, 0.45, 0.0, "slate_roof", "weathered_plaster", "limestone_trim", 4.0, cap_west=False, cap_east=False)

        for cx_c in (20.2, 24.1):
            self.add_lancet_window(cx_c, nvz0, 0, -1, 3.8, 13.8, 2.25, pointed=True, mullions=2)
            self.add_lancet_window(cx_c, nvz1, 0, 1, 3.8, 13.8, 2.25, pointed=True, mullions=2)
        for bx_c in (22.15, 26.3):
            self.add_stepped_buttress(bx_c, nvz0, 0, -1, 1.15, pb, 14.9, 1.85, tiers=3)
            self.add_stepped_buttress(bx_c, nvz1, 0, 1, 1.15, pb, 14.9, 1.85, tiers=3)

        # 5-sided Polygonal Apse centered near (26.5, 0.0) tapering out to x = 30.2!
        apse_r = 5.3
        apse_pts = [(chx1, -apse_r)]
        # 4 outer facets forming a crisp Gothic polygonal east end
        for ang_deg in (55.0, 18.0, -18.0, -55.0):
            ar = math.radians(ang_deg)
            apse_pts.append((chx1 + math.cos(ar) * 4.4, -math.sin(ar) * apse_r * 0.98))
        apse_pts.append((chx1, apse_r))
        # Ensure exact east closure
        self.add_prism(apse_pts, pb, pt, "plinth_stone", 4.0)
        self.add_prism(apse_pts, pt, 15.3, "limestone_ashlar", 4.4)
        # Projecting cornice ring around apse
        corn_pts = [(chx1 + (p[0] - chx1) * 1.07, p[1] * 1.06) for p in apse_pts]
        self.add_prism(corn_pts, 15.05, 15.55, "limestone_trim", 3.0)
        # Faceted dark-slate apse roof rising smoothly into the choir ridge peak (y = 19.9 m)!
        apex = (chx1 + 0.1, 19.85, 0.0)
        roof_base = [(chx1 + (p[0] - chx1) * 1.11, 15.15, p[1] * 1.09) for p in apse_pts]
        for k in range(len(roof_base) - 1):
            p0, p1 = roof_base[k], roof_base[k + 1]
            self._add_face((p0, apex, p1), "slate_roof", 3.8)
        self.add_cross_finial(chx1 + 0.1, 0.0, 19.75, 1.35, 0.60, mat="dark_bronze", with_orb=True)

        # Tall slender Gothic lancets in every apse facet + stepped corner buttresses!
        for k in range(1, len(apse_pts) - 1):
            p = apse_pts[k]
            dx_o, dz_o = p[0] - chx1, p[1]
            self.add_stepped_buttress(p[0], p[1], dx_o, dz_o, 0.98, pb, 14.7, 1.55, tiers=3)
        for k in range(len(apse_pts) - 1):
            p0, p1 = apse_pts[k], apse_pts[k + 1]
            mx, mz = 0.5 * (p0[0] + p1[0]), 0.5 * (p0[1] + p1[1])
            ex, ez = p1[0] - p0[0], p1[1] - p0[1]
            # Outward normal for sequence going from -Z around +X to +Z
            ox, oz = ez, -ex
            if (mx - chx1) * ox + mz * oz < 0:
                ox, oz = -ox, -oz
            self.add_lancet_window(mx, mz, ox, oz, 3.8, 14.0, 1.85, pointed=True, mullions=1)

    def finalize_object(self, name: str) -> tuple[bpy.types.Object, int]:
        # Weld exact duplicate vertices within 1mm, recalculate outward normals
        bmesh.ops.remove_doubles(self.bm, verts=self.bm.verts, dist=0.001)
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces)
        mesh = bpy.data.meshes.new(name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for mat_key in self.mat_order:
            mesh.materials.append(self.mats[mat_key])
        tri_count = sum(max(len(p.vertices) - 2, 1) for p in mesh.polygons)
        obj = bpy.data.objects.new(name, mesh)
        bpy.context.collection.objects.link(obj)
        return obj, tri_count


# ---------------------------------------------------------------------------
# Blender Verification Render Sheet (4 crisp camera angles)
# ---------------------------------------------------------------------------
def _render_views(render_dir: Path):
    render_dir.mkdir(parents=True, exist_ok=True)
    scene = bpy.context.scene
    scene.render.engine = "BLENDER_EEVEE"
    scene.render.resolution_x = 1280
    scene.render.resolution_y = 860
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"
    scene.view_settings.exposure = 0.15

    # Warm crisp Valais alpine daylight sky!
    world = bpy.data.worlds.new("SionSky")
    scene.world = world
    world.use_nodes = True
    nt = world.node_tree
    bg = nt.nodes.get("Background")
    if bg:
        bg.inputs["Color"].default_value = (0.48, 0.64, 0.86, 1.0)
        bg.inputs["Strength"].default_value = 0.85

    # Ground apron plane at y_local=0 so renders show crisp shadows & grounding!
    bpy.ops.mesh.primitive_plane_add(size=240.0, location=(0.0, 0.0, 0.0))
    ground = bpy.context.active_object
    ground.name = "_preview_ground"
    gmat = bpy.data.materials.new("_preview_gmat")
    gmat.use_nodes = True
    gmat.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.44, 0.42, 0.38, 1.0)
    gmat.node_tree.nodes["Principled BSDF"].inputs["Roughness"].default_value = 0.92
    ground.data.materials.append(gmat)

    # Golden afternoon sun (SW raking light across west tower & south nave!)
    sun_data = bpy.data.lights.new("SionSun", type="SUN")
    sun_data.energy = 3.8
    sun_data.color = (1.0, 0.94, 0.84)
    sun_data.angle = math.radians(1.5)
    sun_obj = bpy.data.objects.new("SionSun", sun_data)
    scene.collection.objects.link(sun_obj)
    sun_obj.rotation_euler = (math.radians(52), math.radians(-18), math.radians(142))

    # Cool sky fill opposite side
    fill_data = bpy.data.lights.new("SkyFill", type="SUN")
    fill_data.energy = 0.85
    fill_data.color = (0.72, 0.84, 1.0)
    fill_obj = bpy.data.objects.new("SkyFill", fill_data)
    scene.collection.objects.link(fill_obj)
    fill_obj.rotation_euler = (math.radians(65), 0.0, math.radians(-45))

    def aim_cam(pos_g: tuple[float, float, float], tgt_g: tuple[float, float, float], lens: float, out_name: str):
        cam_data = bpy.data.cameras.new(out_name)
        cam_data.lens = lens
        cam_data.clip_end = 500.0
        cam_obj = bpy.data.objects.new(out_name, cam_data)
        scene.collection.objects.link(cam_obj)
        p = g2b(pos_g)
        t = g2b(tgt_g)
        cam_obj.location = p
        cam_obj.rotation_euler = (t - p).to_track_quat("-Z", "Y").to_euler()
        scene.camera = cam_obj
        out_p = render_dir / out_name
        scene.render.filepath = str(out_p)
        bpy.ops.render.render(write_still=True)
        bpy.data.objects.remove(cam_obj, do_unlink=True)
        bpy.data.cameras.remove(cam_data)
        print(f"Rendered {out_p}")

    # 1. West Tower & Portal Hero View (full spire tip to parvis steps!)
    aim_cam((-84.0, 18.0, 34.0), (-24.0, 22.5, 0.0), 28.0, "01_west_tower_portal.png")
    # 2. South Nave, Buttresses, Portal & Clock Hero View (full spire tip in frame!)
    aim_cam((-6.0, 18.0, 82.0), (-3.0, 19.5, -2.0), 28.0, "02_south_nave_buttresses.png")
    # 3. East Polygonal Apse & Transept 3/4 View
    aim_cam((66.0, 23.0, -34.0), (10.0, 16.0, -2.0), 30.0, "03_east_apse_transept.png")
    # 4. Aerial Roof 3/4 Overview (matches silhouette check from Valère!)
    aim_cam((-54.0, 56.0, 70.0), (-2.0, 14.5, -3.0), 30.0, "04_aerial_roof_3q.png")
    # 5. West Portal & Painted Trecento Tympanum Close-Up
    aim_cam((-51.0, 5.2, 7.5), (-34.2, 4.8, -0.1), 40.0, "05_west_portal_closeup.png")

    # Cleanup preview helpers before glTF export
    bpy.data.objects.remove(ground, do_unlink=True)
    bpy.data.objects.remove(sun_obj, do_unlink=True)
    bpy.data.objects.remove(fill_obj, do_unlink=True)


def _clear_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)


def _write_placements(out_dir: Path, glb_bytes: int, tri_count: int):
    payload = {
        "landmark": "cathedrale_notre_dame_de_sion",
        "kit": "landmarks/cathedral",
        "coordinate_space": "sion_gltf_yup_meters",
        "reference": "swisstopo swissbuildings3d_3_0 (bid=1217 / sion_1247) + swissalti3d 2024 0.5m DTM + Diocese of Sion",
        "replaces_cga_bids": REPLACES_CGA_BIDS,
        "replaces_manifest_ids": ["sion_1247"],
        "replaces_notes": "Suppress blank swisstopo Civic monolith bid=1217 (Cathedrale Notre-Dame de Sion / Notre-Dame du Glarier). Do NOT suppress bid=1135 (Eglise Saint-Theodule) or bid=1717 (north annex).",
        "total_bytes": glb_bytes,
        "total_tris": tri_count,
        "placements": [
            {
                "kit": "landmarks/cathedral",
                "asset": "cathedral_notre_dame",
                "glb": "cathedral_notre_dame.glb",
                "x": ANCHOR_X,
                "y": ANCHOR_Y,
                "z": ANCHOR_Z,
                "yOffset": 0.0,
                "yaw_deg": YAW_DEG,
                "yawDeg": YAW_DEG,
                "scale": 1.0,
                "alignToSlope": False,
                "cullDistM": 2400.0,
                "shadow": True,
                "note": "Cathedrale Notre-Dame de Sion: 12th-c Romanesque clocher-porche with brick spire (fleche en briques), gilded clocks & west portal, NW annex, SW stair turret, 15th-c Gothic nave/aisles/buttresses, crossing fleche, Saint-Andre/Sainte-Barbe transepts & 5-sided polygonal apse",
            }
        ],
    }
    p = out_dir / "placements.json"
    p.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")
    print(f"Wrote {p}")


def _verify_dsm_residual(glb_path: Path, cache_dir: Path) -> dict[str, float]:
    """Compare exported Cathedral GLB top Y against actual 0.5m swissSURFACE3D Class-6 LiDAR DSM."""
    idx_dir = cache_dir / "swisssurface3d" / "indexed_pts_v1"
    tiles = [idx_dir / "swisssurface3d_2022_2593-1120.npz", idx_dir / "swisssurface3d_2022_2594-1120.npz"]
    tiles = [t for t in tiles if t.exists()]
    if not tiles:
        print(f"[Cathedral DSM Check] Skipping: no indexed LiDAR tiles in {idx_dir}")
        return {}

    X0, X1 = -305.0, -232.0
    Z0, Z1 = -275.0, -206.0
    RES = 0.5
    NX = int(round((X1 - X0) / RES))
    NZ = int(round((Z1 - Z0) / RES))

    c6_list = []
    for t in tiles:
        z = np.load(t)
        arr = z["c6_xyz"]
        m = (arr[:, 0] >= X0) & (arr[:, 0] < X1) & (arr[:, 2] >= Z0) & (arr[:, 2] < Z1) & (arr[:, 1] >= ANCHOR_Y + 4.0)
        if np.any(m):
            c6_list.append(arr[m])
    if not c6_list:
        return {}
    c6 = np.concatenate(c6_list, axis=0)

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

    # Load GLB triangles and apply YAW_DEG (+Y rotation in glTF Y-up) + ANCHOR translation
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
    tris = np.concatenate(all_tris, axis=0)
    # glTF Y-up yaw rotation (matches Godot Basis.Rotated(Vector3.Up, deg2rad(yawDeg))): x' = x*c + z*s, z' = -x*s + z*c
    rad = math.radians(YAW_DEG)
    cy, sy = math.cos(rad), math.sin(rad)
    lx = tris[..., 0]
    ly = tris[..., 1]
    lz = tris[..., 2]
    tris_w = np.stack([lx * cy + lz * sy + ANCHOR_X, ly + ANCHOR_Y, -lx * sy + lz * cy + ANCHOR_Z], axis=-1)

    top_y = np.full((NZ, NX), np.nan, dtype=np.float32)
    for tri in tris_w:
        xs, ys, zs = tri[:, 0], tri[:, 1], tri[:, 2]
        if ys.max() < ANCHOR_Y + 4.0:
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
    if not np.any(valid):
        return {}
    diff = np.abs(top_y[valid] - dsm_c6[valid])
    med = float(np.median(diff))
    p90 = float(np.percentile(diff, 90))
    mean = float(np.mean(diff))
    print(f"[Cathedral DSM Check] cells={int(np.sum(valid))} | median |z_mesh - z_dsm| = {med:.3f} m | p90 = {p90:.3f} m | mean = {mean:.3f} m")
    return {"cells": int(np.sum(valid)), "median_m": med, "p90_m": p90, "mean_m": mean}


def main():
    argv = sys.argv
    if "--" in argv:
        argv = argv[argv.index("--") + 1:]
    else:
        argv = []
    ap = argparse.ArgumentParser()
    ap.add_argument("--out-dir", type=Path, required=True)
    ap.add_argument("--render-dir", type=Path, default=None)
    ap.add_argument("--cache-dir", type=Path, default=Path(os.environ.get("TEMP", "/tmp")) / "sion-cache")
    args = ap.parse_args(argv)

    args.out_dir.mkdir(parents=True, exist_ok=True)
    _clear_scene()

    with tempfile.TemporaryDirectory() as tmp:
        mats = _build_materials(Path(tmp) / "tex")
        builder = CathedralBuilder(mats)
        builder.build_cathedral()
        obj, tri_count = builder.finalize_object("CathedraleNotreDameDeSion")

        # Export compact glTF 2.0 (.glb) BEFORE adding preview helpers
        bpy.ops.object.select_all(action="DESELECT")
        obj.select_set(True)
        bpy.context.view_layer.objects.active = obj
        glb_path = args.out_dir / "cathedral_notre_dame.glb"
        bpy.ops.export_scene.gltf(
            filepath=str(glb_path),
            export_format="GLB",
            use_selection=True,
            export_yup=True,
            export_apply=True,
            export_texcoords=True,
            export_normals=True,
            export_materials="EXPORT",
            export_image_format="AUTO",
        )
        glb_bytes = glb_path.stat().st_size
        print(f"Exported {glb_path}: {glb_bytes:,} bytes ({glb_bytes / 1048576:.2f} MiB), {tri_count:,} tris")
        if glb_bytes > MAX_GLB_BYTES:
            print(f"WARNING: GLB exceeds {MAX_GLB_BYTES / 1048576:.1f} MiB budget!")

        _verify_dsm_residual(glb_path, args.cache_dir)
        _write_placements(args.out_dir, glb_bytes, tri_count)

        if args.render_dir is not None:
            _render_views(args.render_dir)


if __name__ == "__main__":
    main()
