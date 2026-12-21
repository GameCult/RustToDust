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
REPLACES_CGA_BIDS = [1217]
MAX_GLB_BYTES = 4 * 1024 * 1024

PLINTH_BOTTOM_Y = -3.8   # world 32.00 m -> 3.14 m below DTM min 35.14 m
PLINTH_TOP_Y = 1.0       # beveled drip-cap water table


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

    def save_set(name: str, base: np.ndarray, height: np.ndarray, rough: np.ndarray, norm_str: float = 2.6, fmt_base: str = "JPEG", q: int = 86):
        ext_b = ".jpg" if fmt_base == "JPEG" else ".png"
        pb = tex_dir / f"{name}_base{ext_b}"
        pn = tex_dir / f"{name}_norm.jpg"
        pr = tex_dir / f"{name}_rough.jpg"
        _save_image_compact(base, pb, fmt=fmt_base, quality=q, is_data=False)
        _save_image_compact(_height_to_normal(height, norm_str), pn, fmt="JPEG", quality=84, is_data=True)
        r3 = np.repeat(np.clip(rough, 0.05, 0.99)[..., None], 3, axis=-1)
        _save_image_compact(r3, pr, fmt="JPEG", quality=78, is_data=True)
        files[name] = {"base": pb, "norm": pn, "rough": pr}

    # 1. Warm Valaisan grey-ochre coursed limestone ashlar
    S = 512
    rows = 12
    yy = np.arange(S)[:, None] / float(S)
    xx = np.arange(S)[None, :] / float(S)
    ry = yy * rows
    row_i = np.floor(ry).astype(np.int32)
    ry_f = ry - row_i
    # Varying block widths per row (6 blocks)
    cols = 6
    rng = np.random.default_rng(101)
    row_off = rng.random(rows).astype(np.float32)
    cx = (xx + row_off[row_i]) * cols
    col_i = np.floor(cx).astype(np.int32) % cols
    cx_f = cx - np.floor(cx)
    # Per-block tone variation
    blk_hash = rng.random((rows, cols)).astype(np.float32)
    blk_warm = rng.random((rows, cols)).astype(np.float32)
    blk_h = rng.random((rows, cols)).astype(np.float32)
    # Mortar mask (subtle weathered lime joints, realistic Valaisan ashlar)
    n_grain = _fbm(S, S, 16, 4, 11)
    n_macro = _fbm(S, S, 4, 3, 22)
    n_streak = _tileable_value_noise(S, S, 4, 24, 33) * 0.6 + _tileable_value_noise(S, S, 8, 48, 34) * 0.4
    my = np.minimum(ry_f, 1.0 - ry_f)
    mx = np.minimum(cx_f, 1.0 - cx_f)
    j_noise = (n_grain - 0.5) * 0.015
    mortar = np.clip(1.0 - np.minimum((my + j_noise) / 0.038, (mx + j_noise) / 0.022), 0.0, 1.0)
    # Warm limestone base (sunlit grey-buff-ochre Valaisan tone)
    b_tone = 0.54 + 0.09 * (blk_hash[row_i, col_i] - 0.5) + 0.11 * (n_macro - 0.5) + 0.07 * (n_grain - 0.5)
    warmth = blk_warm[row_i, col_i]
    stain = np.clip((n_streak - 0.52) * 0.42, 0.0, 0.16)
    base = np.stack([
        b_tone * (1.06 + 0.04 * warmth) - stain * 0.42,
        b_tone * (1.00 + 0.02 * warmth) - stain * 0.40,
        b_tone * (0.87 - 0.03 * warmth) - stain * 0.32,
    ], axis=-1)
    mortar_col = np.array([0.41, 0.38, 0.33], dtype=np.float32)
    base = base * (1.0 - mortar[..., None] * 0.58) + mortar_col * (mortar[..., None] * 0.58)
    height = (0.58 + 0.16 * blk_h[row_i, col_i] + 0.24 * n_grain) * (1.0 - mortar * 0.52)
    rough = 0.80 + 0.12 * n_grain + 0.06 * mortar - 0.05 * blk_hash[row_i, col_i]
    save_set("limestone_ashlar", base, height, rough, norm_str=2.6, q=85)

    # 2. Dressed pale limestone trim (quoins, buttress caps, tracery, cornices, pilasters)
    n1 = _fbm(S, S, 8, 4, 41)
    n2 = _fbm(S, S, 24, 3, 42)
    chisel = 0.5 + 0.5 * np.sin((xx * 64.0 + n2 * 0.6) * math.pi * 2.0)
    rows_t = 6
    ry_t = yy * rows_t
    ri_t = np.floor(ry_t).astype(np.int32)
    rf_t = ry_t - ri_t
    seam_t = np.clip(1.0 - np.minimum(rf_t, 1.0 - rf_t) / 0.025, 0.0, 1.0)
    tone_t = 0.61 + 0.09 * (n1 - 0.5) + 0.05 * (n2 - 0.5)
    st_t = np.clip((_tileable_value_noise(S, S, 4, 20, 44) - 0.55) * 0.35, 0.0, 0.13)
    base_t = np.stack([
        tone_t * 1.05 - st_t * 0.4,
        tone_t * 1.00 - st_t * 0.38,
        tone_t * 0.88 - st_t * 0.30,
    ], axis=-1) * (1.0 - seam_t[..., None] * 0.35)
    h_t = 0.6 + 0.22 * n2 + 0.06 * chisel - 0.45 * seam_t
    r_t = 0.72 + 0.14 * n1 + 0.08 * seam_t
    save_set("limestone_trim", base_t, h_t, r_t, norm_str=2.2, q=84)

    # 3. Darker weathered schist/limestone rubble plinth
    rows_p = 10
    ry_p = yy * rows_p + (_fbm(S, S, 6, 2, 51) - 0.5) * 0.25
    ri_p = np.floor(ry_p).astype(np.int32) % rows_p
    rf_p = ry_p - np.floor(ry_p)
    rng_p = np.random.default_rng(52)
    poff = rng_p.random(rows_p).astype(np.float32)
    cx_p = (xx + poff[ri_p]) * 7.0 + (_fbm(S, S, 10, 2, 53) - 0.5) * 0.18
    ci_p = np.floor(cx_p).astype(np.int32) % 7
    cf_p = cx_p - np.floor(cx_p)
    p_var = rng_p.random((rows_p, 7)).astype(np.float32)
    mp = np.clip(1.0 - np.minimum(np.minimum(rf_p, 1 - rf_p) / 0.065, np.minimum(cf_p, 1 - cf_p) / 0.055), 0.0, 1.0)
    np_g = _fbm(S, S, 16, 4, 54)
    moss = np.clip((_fbm(S, S, 6, 3, 55) - 0.58) * 1.4, 0.0, 0.32)
    pt = 0.32 + 0.14 * (p_var[ri_p, ci_p] - 0.5) + 0.09 * (np_g - 0.5)
    base_p = np.stack([
        pt * 1.02 * (1 - moss) + 0.18 * moss,
        pt * 0.99 * (1 - moss) + 0.22 * moss,
        pt * 0.93 * (1 - moss) + 0.14 * moss,
    ], axis=-1) * (1.0 - mp[..., None] * 0.55)
    h_p = (0.5 + 0.35 * p_var[ri_p, ci_p] + 0.25 * np_g) * (1.0 - mp * 0.78)
    r_p = 0.85 + 0.10 * np_g + 0.05 * mp
    save_set("plinth_stone", base_p, h_p, r_p, norm_str=4.2, q=84)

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
    # Shingle overlap ramp
    h_s = (0.35 + 0.45 * rf_s + 0.15 * s_var[ri_s, ci_s] + 0.10 * ns_micro) * (1.0 - gap_x * 0.65)
    r_s = 0.48 + 0.18 * ns + 0.14 * (1.0 - s_var[ri_s, ci_s]) + 0.18 * edge_shadow
    save_set("slate_roof", base_s, h_s, r_s, norm_str=3.8, q=86)

    # 5. Authentic weathered terracotta-red brick spire (flèche en briques, post-1403!)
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
    bm_y = np.clip(1.0 - np.minimum(rf_b, 1.0 - rf_b) / 0.12, 0.0, 1.0)
    bm_x = np.clip(1.0 - np.minimum(cf_b, 1.0 - cf_b) / 0.055, 0.0, 1.0)
    bm = np.maximum(bm_y, bm_x)
    br_val = 0.48 + 0.18 * (bv[ri_b, ci_b] - 0.5) + 0.12 * (nb - 0.5)
    soot = np.clip((n_soot - 0.48) * 0.55, 0.0, 0.24)
    br_r = np.clip(br_val * (1.16 + 0.10 * bt_b[ri_b, ci_b]) - soot * 0.55, 0.08, 0.78)
    br_g = np.clip(br_val * (0.58 + 0.10 * bt_b[ri_b, ci_b]) - soot * 0.35, 0.05, 0.52)
    br_b = np.clip(br_val * (0.40 + 0.06 * bt_b[ri_b, ci_b]) - soot * 0.25, 0.04, 0.40)
    brick_col = np.stack([br_r, br_g, br_b], axis=-1)
    bm_col = np.array([0.46, 0.42, 0.36], dtype=np.float32)
    base_b = brick_col * (1.0 - bm[..., None] * 0.72) + bm_col * (bm[..., None] * 0.72)
    h_b = (0.55 + 0.28 * bv[ri_b, ci_b] + 0.18 * nb) * (1.0 - bm * 0.65)
    r_b = 0.78 + 0.14 * nb + 0.08 * bm
    save_set("brick_spire", base_b, h_b, r_b, norm_str=3.5, q=86)

    # 6. Cathedral stained leaded glass (deep sapphire, ruby, amber diamond quarries)
    GW, GH = 256, 512
    gy_g = np.linspace(0.0, 1.0, GH)[:, None]
    gx_g = np.linspace(0.0, 1.0, GW)[None, :]
    d1 = np.abs(((gx_g * 8.0 + gy_g * 14.0) % 1.0) - 0.5)
    d2 = np.abs(((gx_g * 8.0 - gy_g * 14.0) % 1.0) - 0.5)
    lead = np.clip((0.065 - np.minimum(d1, d2)) / 0.03, 0.0, 1.0)
    # Horizontal iron saddle bars
    saddle = np.clip((0.018 - np.abs((gy_g * 6.0 % 1.0) - 0.5)) / 0.008, 0.0, 1.0)
    lead = np.maximum(lead, saddle)
    # Rose / lancet jewel tint pattern
    ng = _fbm(GH, GW, 6, 3, 91)
    medallion = np.sin(gy_g * math.pi * 6.0) * 0.5 + 0.5
    band_r = np.clip(0.32 * medallion + 0.18 * np.exp(-((gx_g - 0.5) / 0.25) ** 2), 0.05, 0.55)
    band_g = np.clip(0.14 + 0.22 * ng + 0.12 * (1.0 - medallion), 0.04, 0.42)
    band_b = np.clip(0.34 + 0.24 * (1.0 - medallion) + 0.10 * ng, 0.08, 0.62)
    # Darken edges like authentic deep-set medieval glass in exterior daylight
    base_g = np.stack([band_r, band_g, band_b], axis=-1) * 0.52 * (1.0 - lead[..., None] * 0.82)
    h_g = 0.45 + 0.45 * lead
    r_g = 0.18 + 0.58 * lead + 0.08 * ng
    save_set("stained_glass", base_g, h_g, r_g, norm_str=3.0, q=86)

    # 7. Weathered dark medieval oak portal doors with iron strap hinges
    OW = 256
    oy = np.linspace(0.0, 1.0, OW)[:, None]
    ox = np.linspace(0.0, 1.0, OW)[None, :]
    n_wood = _fbm(OW, OW, 8, 4, 111)
    grain = 0.5 + 0.5 * np.sin((ox * 42.0 + n_wood * 3.2) * math.pi * 2.0)
    planks = 8
    pf = (ox * planks) % 1.0
    p_gap = np.clip(1.0 - np.minimum(pf, 1.0 - pf) / 0.055, 0.0, 1.0)
    wt = 0.17 + 0.07 * grain + 0.05 * (n_wood - 0.5)
    oak = np.stack([wt * 1.25, wt * 0.78, wt * 0.46], axis=-1) * (1.0 - p_gap[..., None] * 0.75)
    # Forged horizontal iron hinge straps
    strap = (np.abs(oy - 0.22) < 0.03) | (np.abs(oy - 0.52) < 0.03) | (np.abs(oy - 0.80) < 0.03)
    strap_f = strap.astype(np.float32)
    iron = np.array([0.08, 0.08, 0.09], dtype=np.float32)
    base_o = oak * (1.0 - strap_f[..., None]) + iron * strap_f[..., None]
    h_o = (0.45 + 0.15 * grain) * (1.0 - p_gap * 0.7) + 0.35 * strap_f
    r_o = (0.72 + 0.14 * n_wood) * (1.0 - strap_f) + 0.42 * strap_f
    save_set("oak_door", base_o, h_o, r_o, norm_str=3.0, q=84)

    # 8. Clock dial (512x512 crisp dark slate-blue enamel + gilded Roman numerals & chapter ring)
    CW = 512
    cy_c, cx_c = np.mgrid[0:CW, 0:CW].astype(np.float32)
    nx_c = (cx_c / (CW - 1)) * 2.0 - 1.0
    ny_c = 1.0 - (cy_c / (CW - 1)) * 2.0  # +1 top
    rr = np.sqrt(nx_c * nx_c + ny_c * ny_c)
    ang = np.arctan2(nx_c, ny_c)  # 0 at 12 o'clock, clockwise
    dial = np.zeros((CW, CW, 3), dtype=np.float32)
    # Deep enameled midnight-slate face
    n_c = _fbm(CW, CW, 8, 3, 121)
    dial[..., 0] = 0.05 + 0.03 * n_c
    dial[..., 1] = 0.07 + 0.03 * n_c
    dial[..., 2] = 0.12 + 0.04 * n_c
    gold = np.array([0.86, 0.68, 0.24], dtype=np.float32)
    # Outer gilded bezel & chapter rings
    ring_mask = ((rr > 0.88) & (rr < 0.99)) | ((rr > 0.63) & (rr < 0.66)) | ((rr > 0.83) & (rr < 0.86))
    # 12 bold hour ticks + 60 subtle minute ticks
    ang_pos = (ang + math.pi * 2.0) % (math.pi * 2.0)
    h_frac = np.abs(((ang_pos / (math.pi * 2.0)) * 12.0 + 0.5) % 1.0 - 0.5)
    m_frac = np.abs(((ang_pos / (math.pi * 2.0)) * 60.0 + 0.5) % 1.0 - 0.5)
    hour_ticks = (rr > 0.67) & (rr < 0.83) & (h_frac < 0.065)
    # Add double-bar Roman-style accent at XII, III, VI, IX
    card_frac = np.abs(((ang_pos / (math.pi * 2.0)) * 4.0 + 0.5) % 1.0 - 0.5)
    card_ticks = (rr > 0.66) & (rr < 0.835) & (card_frac < 0.045)
    min_ticks = (rr > 0.86) & (rr < 0.89) & (m_frac < 0.11)
    # Inner golden sunburst rays
    ray_f = np.abs(np.cos(ang_pos * 6.0)) ** 6
    sun = (rr < 0.22) & ((rr < 0.08) | (ray_f > 0.65))
    gold_m = (ring_mask | hour_ticks | card_ticks | min_ticks | sun).astype(np.float32)
    dial = dial * (1.0 - gold_m[..., None]) + gold * gold_m[..., None]
    # Slight limestone surround outside radius 0.99
    out_m = (rr > 0.985).astype(np.float32)
    dial = dial * (1.0 - out_m[..., None]) + np.array([0.45, 0.42, 0.37], dtype=np.float32) * out_m[..., None]
    dial_h = 0.4 + 0.5 * gold_m
    dial_r = 0.35 * (1.0 - gold_m) + 0.24 * gold_m
    save_set("clock_dial", dial, dial_h, dial_r, norm_str=1.8, q=90)

    # 9. Painted Trecento Tympanum (Virgin & Child + saints in gold/ultramarine/vermilion/ochre)
    TW, TH = 512, 256
    ty = 1.0 - np.linspace(0.0, 1.0, TH)[:, None]  # 0 bottom, 1 top
    tx = np.linspace(-1.0, 1.0, TW)[None, :]
    n_fr = _fbm(TH, TW, 10, 4, 131)
    # Warm aged gold-ochre plaster ground
    fresco = np.stack([
        0.58 + 0.12 * (n_fr - 0.5),
        0.44 + 0.10 * (n_fr - 0.5),
        0.26 + 0.08 * (n_fr - 0.5),
    ], axis=-1)
    # Deep ultramarine arch mandorla backdrop
    dist_arch = np.sqrt(tx * tx * 0.95 + ty * ty * 0.95)
    mand = (dist_arch < 0.88).astype(np.float32)
    ultra = np.array([0.14, 0.20, 0.38], dtype=np.float32)
    fresco = fresco * (1.0 - mand[..., None] * 0.85) + ultra * (mand[..., None] * 0.85)
    # Golden arch border band
    border = ((dist_arch >= 0.84) & (dist_arch <= 0.93)).astype(np.float32)
    fresco = fresco * (1.0 - border[..., None]) + np.array([0.74, 0.56, 0.22], dtype=np.float32) * border[..., None]
    # Stylized Trecento fresco: central Virgin (vermilion mantle, blue veil, gold halo) & Child + flanking saints
    for cx_fig, sc_fig, robe_col, veil_col in [
        (0.0, 1.0, np.array([0.46, 0.15, 0.13], dtype=np.float32), np.array([0.14, 0.20, 0.36], dtype=np.float32)),
        (-0.46, 0.78, np.array([0.42, 0.30, 0.16], dtype=np.float32), np.array([0.32, 0.22, 0.13], dtype=np.float32)),
        (0.46, 0.78, np.array([0.20, 0.28, 0.22], dtype=np.float32), np.array([0.16, 0.22, 0.18], dtype=np.float32)),
    ]:
        dx_f = (tx - cx_fig) / sc_fig
        # Softened gold halo with thin dark ring
        r_halo = np.sqrt(dx_f * dx_f + (ty - 0.62 * sc_fig) ** 2)
        halo = (r_halo < 0.13).astype(np.float32)
        halo_rim = ((r_halo >= 0.115) & (r_halo < 0.135)).astype(np.float32)
        fresco = fresco * (1.0 - halo[..., None] * 0.88) + np.array([0.78, 0.60, 0.22], dtype=np.float32) * (halo[..., None] * 0.88)
        fresco = fresco * (1.0 - halo_rim[..., None] * 0.55)
        # Tapered shouldered robe / mantle silhouette (curved shoulders instead of box!)
        sh_w = np.clip(0.20 - 0.45 * np.maximum(ty - 0.36 * sc_fig, 0.0) ** 1.2, 0.0, 0.20)
        body = (np.abs(dx_f) < (sh_w + 0.05 * (1.0 - ty))) & (ty < 0.54 * sc_fig) & (ty > 0.02)
        bf = body.astype(np.float32)
        fresco = fresco * (1.0 - bf[..., None]) + robe_col * bf[..., None]
        # Vertical fold shading
        fold = 0.84 + 0.16 * np.cos(dx_f * 36.0)
        fresco = fresco * (1.0 - bf[..., None] + bf[..., None] * fold[..., None])
        # Mantle / hood framing head
        veil = (np.abs(dx_f) < 0.092) & (ty < 0.67 * sc_fig) & (ty > 0.46 * sc_fig)
        vf = veil.astype(np.float32)
        fresco = fresco * (1.0 - vf[..., None]) + veil_col * vf[..., None]
        # Head
        r_head = np.sqrt(dx_f * dx_f + (ty - 0.60 * sc_fig) ** 2)
        hf = (r_head < 0.062).astype(np.float32)
        fresco = fresco * (1.0 - hf[..., None]) + np.array([0.66, 0.52, 0.40], dtype=np.float32) * hf[..., None]
    # Small Christ Child halo & silhouette on Virgin's left arm
    rc_h = np.sqrt((tx - 0.075) ** 2 + (ty - 0.47) ** 2)
    ch_halo = (rc_h < 0.065).astype(np.float32)
    fresco = fresco * (1.0 - ch_halo[..., None] * 0.85) + np.array([0.82, 0.64, 0.24], dtype=np.float32) * (ch_halo[..., None] * 0.85)
    ch_body = ((tx - 0.075) ** 2 / 0.05 ** 2 + (ty - 0.36) ** 2 / 0.09 ** 2 < 1.0).astype(np.float32)
    fresco = fresco * (1.0 - ch_body[..., None]) + np.array([0.68, 0.56, 0.38], dtype=np.float32) * ch_body[..., None]
    ch_head = (rc_h < 0.036).astype(np.float32)
    fresco = fresco * (1.0 - ch_head[..., None]) + np.array([0.70, 0.56, 0.44], dtype=np.float32) * ch_head[..., None]
    # Aged lime-plaster patina & slight darkening
    fresco = np.clip(fresco * (0.82 + 0.22 * n_fr)[..., None], 0.0, 1.0)
    save_set("tympanum_fresco", fresco, 0.5 + 0.3 * n_fr, 0.86 + 0.1 * n_fr, norm_str=1.5, q=88)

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
        nt.links.new(tb.outputs["Color"], bsdf.inputs["Base Color"])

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
        "limestone_ashlar": _make_pbr_mat("cathedral_limestone_ashlar", t["limestone_ashlar"], spec=0.32),
        "limestone_trim": _make_pbr_mat("cathedral_limestone_trim", t["limestone_trim"], spec=0.38),
        "plinth_stone": _make_pbr_mat("cathedral_plinth_stone", t["plinth_stone"], spec=0.25),
        "slate_roof": _make_pbr_mat("cathedral_slate_roof", t["slate_roof"], metallic=0.06, spec=0.52),
        "brick_spire": _make_pbr_mat("cathedral_brick_spire", t["brick_spire"], spec=0.30),
        "stained_glass": _make_pbr_mat("cathedral_stained_glass", t["stained_glass"], metallic=0.10, spec=0.72),
        "oak_door": _make_pbr_mat("cathedral_oak_door", t["oak_door"], spec=0.35),
        "clock_dial": _make_pbr_mat("cathedral_clock_dial", t["clock_dial"], metallic=0.22, spec=0.55),
        "tympanum_fresco": _make_pbr_mat("cathedral_tympanum_fresco", t["tympanum_fresco"], spec=0.25),
        "gilded_metal": _make_pbr_mat("cathedral_gilded_metal", base_col=(0.88, 0.68, 0.22, 1.0), metallic=0.92, roughness=0.26, spec=0.75),
        "dark_bronze": _make_pbr_mat("cathedral_dark_bronze", base_col=(0.14, 0.13, 0.12, 1.0), metallic=0.82, roughness=0.42, spec=0.60),
        "shadow_recess": _make_pbr_mat("cathedral_shadow_recess", base_col=(0.035, 0.032, 0.035, 1.0), metallic=0.0, roughness=0.95, spec=0.0),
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

    def _add_face(self, verts_g: Sequence[Sequence[float]], mat: str, uv_scale: float = 4.0, explicit_uvs: Sequence[tuple[float, float]] | None = None):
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
        return f

    def add_box(self, x0: float, x1: float, y0: float, y1: float, z0: float, z1: float, mat: str, uv_scale: float = 4.0):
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
            self._add_face(q, mat, uv_scale)

    def add_box_rot_y(self, cx: float, cz: float, y0: float, y1: float, sx: float, sz: float, yaw_deg: float, mat: str, uv_scale: float = 4.0):
        r = math.radians(yaw_deg)
        c, s = math.cos(r), math.sin(r)
        hx, hz = sx * 0.5, sz * 0.5
        def pt(lx, y, lz):
            return (cx + lx * c + lz * s, y, cz - lx * s + lz * c)
        b = [pt(-hx, y0, -hz), pt(hx, y0, -hz), pt(hx, y0, hz), pt(-hx, y0, hz)]
        t = [pt(-hx, y1, -hz), pt(hx, y1, -hz), pt(hx, y1, hz), pt(-hx, y1, hz)]
        self._add_face((b[0], b[1], b[2], b[3]), mat, uv_scale)
        self._add_face((t[3], t[2], t[1], t[0]), mat, uv_scale)
        for i in range(4):
            j = (i + 1) % 4
            self._add_face((b[i], t[i], t[j], b[j]), mat, uv_scale)

    def add_prism(self, poly_xz: Sequence[tuple[float, float]], y0: float, y1: float, mat: str, uv_scale: float = 4.0):
        n = len(poly_xz)
        # Ensure CCW in (x, z) where +Y is up -> signed area in (x, -z) > 0
        area = sum((poly_xz[i][0] * (-poly_xz[(i + 1) % n][1]) - poly_xz[(i + 1) % n][0] * (-poly_xz[i][1])) for i in range(n))
        pts = list(poly_xz) if area > 0 else list(reversed(poly_xz))
        bot = [(p[0], y0, p[1]) for p in pts]
        top = [(p[0], y1, p[1]) for p in pts]
        self._add_face(list(reversed(bot)), mat, uv_scale)
        self._add_face(top, mat, uv_scale)
        for i in range(n):
            j = (i + 1) % n
            self._add_face((bot[i], bot[j], top[j], top[i]), mat, uv_scale)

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
            # Sloped drip weathering stone cap at top of each tier
            cap_d = d + 0.14
            cap_w = w + 0.14
            self.add_box_rot_y(base_x + ox * (cap_d * 0.5), base_z + oz * (cap_d * 0.5), yt1 - 0.14, yt1 + 0.12, cap_d, cap_w, yaw, "limestone_trim", 3.0)

    def add_lancet_window(self, cx: float, cz: float, out_dx: float, out_dz: float, y_sill: float, y_head: float, width: float, pointed: bool = True, mullions: int = 1, mat_glass: str = "stained_glass"):
        """Deep recessed Gothic lancet / Romanesque round-arch window with watertight extruded glazing, sill, mullions & tangent-aligned arch voussoirs."""
        ln = max(math.hypot(out_dx, out_dz), 1e-4)
        ox, oz = out_dx / ln, out_dz / ln
        px, pz = -oz, ox
        yaw = math.degrees(math.atan2(-oz, ox))
        h = y_head - y_sill
        hw = width * 0.5
        # Sill projecting outward
        self.add_box_rot_y(cx + ox * 0.24, cz + oz * 0.24, y_sill - 0.24, y_sill + 0.06, 0.60, width + 0.48, yaw, "limestone_trim", 2.5)
        arch_h = min(hw * (1.15 if pointed else 0.95), h * 0.42)
        y_spring = y_head - arch_h
        # Side stone jamb frames projecting +0.28 m for crisp deep recessed reveal!
        jamb_w = 0.26
        for s in (-1.0, 1.0):
            jx = cx + px * s * (hw + jamb_w * 0.46) + ox * 0.14
            jz = cz + pz * s * (hw + jamb_w * 0.46) + oz * 0.14
            self.add_box_rot_y(jx, jz, y_sill, y_spring + 0.06, 0.36, jamb_w, yaw, "limestone_trim", 2.5)
        # Watertight extruded stained-glass / recess slab (guarantees outward normals on ALL faces!)
        segs = 10
        prof = [(-hw, y_sill), (hw, y_sill), (hw, y_spring)]
        for k in range(1, segs):
            t = k / segs
            if pointed:
                if t <= 0.5:
                    u = t * 2.0
                    s_off = hw * (1.0 - u ** 1.35)
                    yh = y_spring + arch_h * math.sin(u * math.pi * 0.5)
                else:
                    u = (t - 0.5) * 2.0
                    s_off = -hw * (u ** 1.35)
                    yh = y_spring + arch_h * math.cos(u * math.pi * 0.5)
            else:
                a = t * math.pi
                s_off = hw * math.cos(a)
                yh = y_spring + arch_h * math.sin(a)
            prof.append((s_off, yh))
        prof.append((-hw, y_spring))
        d_back = 0.01
        d_front = 0.11
        front_pts = [(cx + px * sp + ox * d_front, yp, cz + pz * sp + oz * d_front) for sp, yp in prof]
        back_pts = [(cx + px * sp + ox * d_back, yp, cz + pz * sp + oz * d_back) for sp, yp in prof]
        uvs = [(sp / max(width, 0.1) + 0.5, (yp - y_sill) / max(h, 0.1)) for sp, yp in prof]
        self._add_face(front_pts, mat_glass, 2.0, uvs)
        self._add_face(list(reversed(back_pts)), mat_glass, 2.0, list(reversed(uvs)))
        np_c = len(prof)
        for k in range(np_c):
            kn = (k + 1) % np_c
            self._add_face((back_pts[k], back_pts[kn], front_pts[kn], front_pts[k]), "limestone_trim", 2.0)

        # Smooth tangent-aligned stone arch hood voussoirs (zero stair-stepping!)
        n_arch = len(prof) - 2
        for k in range(2, len(prof) - 1):
            s0, y0_a = prof[k]
            s1, y1_a = prof[k + 1]
            dx_a, dy_a = s1 - s0, y1_a - y0_a
            seg_len = math.hypot(dx_a, dy_a)
            if seg_len < 1e-4:
                continue
            # Outward normal in (s, y) plane of arch
            ns, ny = dy_a / seg_len, -dx_a / seg_len
            if ny < -0.15 and abs(s0 + s1) < hw * 0.5:
                ns, ny = -ns, -ny
            # Ensure outward away from arch spring center (0, y_spring)
            sm, ym = 0.5 * (s0 + s1), 0.5 * (y0_a + y1_a)
            if ns * sm + ny * (ym - y_spring) < 0:
                ns, ny = -ns, -ny
            # Build thick solid voussoir wedge block
            w_th = 0.28
            in_pts = [(s0 - ns * 0.02, y0_a - ny * 0.02), (s1 - ns * 0.02, y1_a - ny * 0.02)]
            out_pts = [(s1 + ns * w_th, y1_a + ny * w_th), (s0 + ns * w_th, y0_a + ny * w_th)]
            # Small overlap along tangent for seamless curve
            ts, ty = dx_a / seg_len * 0.04, dy_a / seg_len * 0.04
            poly_v = [
                (in_pts[0][0] - ts, in_pts[0][1] - ty),
                (in_pts[1][0] + ts, in_pts[1][1] + ty),
                (out_pts[0][0] + ts, out_pts[0][1] + ty),
                (out_pts[1][0] - ts, out_pts[1][1] - ty),
            ]
            fv = [(cx + px * sp + ox * 0.30, yp, cz + pz * sp + oz * 0.30) for sp, yp in poly_v]
            bv = [(cx + px * sp + ox * 0.02, yp, cz + pz * sp + oz * 0.02) for sp, yp in poly_v]
            self._add_face(fv, "limestone_trim", 2.0)
            self._add_face(list(reversed(bv)), "limestone_trim", 2.0)
            for vi in range(4):
                vj = (vi + 1) % 4
                self._add_face((bv[vi], bv[vj], fv[vj], fv[vi]), "limestone_trim", 2.0)

        # Vertical Gothic mullions & crisp transom bar
        for m in range(1, mullions + 1):
            frac = m / (mullions + 1) - 0.5
            mx = cx + px * (frac * width) + ox * 0.16
            mz = cz + pz * (frac * width) + oz * 0.16
            self.add_box_rot_y(mx, mz, y_sill, y_spring + arch_h * 0.68, 0.18, 0.13, yaw, "limestone_trim", 2.0)
        if mullions >= 1 and width >= 1.5:
            self.add_box_rot_y(cx + ox * 0.16, cz + oz * 0.16, y_spring - 0.06, y_spring + 0.08, 0.18, width * 0.96, yaw, "limestone_trim", 2.0)
            # Subtle diamond/oculus tracery ring hint in pointed head
            self.add_box_rot_y(cx + ox * 0.16, cz + oz * 0.16, y_spring + arch_h * 0.32, y_spring + arch_h * 0.60, 0.15, min(width * 0.26, 0.42), yaw, "limestone_trim", 2.0)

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
            dial_f.append((cx + px * dp + ox * 0.30, y_center + dy, cz + pz * dp + oz * 0.30))
            dial_b.append((cx + px * dp + ox * 0.14, y_center + dy, cz + pz * dp + oz * 0.14))
            dial_uvs.append((0.5 + 0.485 * ca, 0.5 + 0.485 * sa))
            rim_in_f.append((cx + px * dp * 0.97 + ox * 0.36, y_center + dy * 0.97, cz + pz * dp * 0.97 + oz * 0.36))
            rim_out_f.append((cx + px * dp * 1.14 + ox * 0.36, y_center + dy * 1.14, cz + pz * dp * 1.14 + oz * 0.36))
            rim_in_b.append((cx + px * dp * 0.97 + ox * 0.04, y_center + dy * 0.97, cz + pz * dp * 0.97 + oz * 0.04))
            rim_out_b.append((cx + px * dp * 1.14 + ox * 0.04, y_center + dy * 1.14, cz + pz * dp * 1.14 + oz * 0.04))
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
            # Separate closed bezel ring around dial (zero shared verts with dial disc!)
            self._add_face((rim_in_f[k], rim_out_f[k], rim_out_f[kn], rim_in_f[kn]), "limestone_trim", 2.0)
            self._add_face((rim_out_f[k], rim_out_b[k], rim_out_b[kn], rim_out_f[kn]), "limestone_trim", 2.0)
            self._add_face((rim_in_b[k], rim_in_f[k], rim_in_f[kn], rim_in_b[kn]), "limestone_trim", 2.0)
            self._add_face((rim_out_b[k], rim_in_b[k], rim_in_b[kn], rim_out_b[kn]), "limestone_trim", 2.0)
        # 3D solid gilded clock hands (showing ~10:10 iconic pose!)
        yaw = math.degrees(math.atan2(-oz, ox))
        for hand_ang_deg, hand_len, hand_w, off_o in [(55.0, radius * 0.72, 0.09, 0.35), (-52.0, radius * 0.50, 0.11, 0.38)]:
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
        self.add_box_rot_y(cx + ox * 0.34, cz + oz * 0.34, y_center - 0.11, y_center + 0.11, 0.14, 0.22, yaw, "gilded_metal", 1.0)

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
        self.add_box(tx0 - 0.34, tx1 + 0.34, pt - 0.22, pt + 0.14, tz0 - 0.34, tz1 + 0.34, "limestone_trim", 3.5)
        # Main tower shaft (y = 1.0 .. 33.4)
        self.add_box(tx0, tx1, pt, 33.4, tz0, tz1, "limestone_ashlar", 4.6)

        # Rusticated corner quoins alternating long-and-short up the tower shaft
        qy = pt
        qi = 0
        while qy < 33.0:
            qh = 0.72
            q_top = min(qy + qh, 33.3)
            lx = 0.92 if (qi % 2 == 0) else 0.58
            lz = 0.58 if (qi % 2 == 0) else 0.92
            for sx in (tx0, tx1):
                for sz in (tz0, tz1):
                    xa = sx - 0.10 if sx == tx0 else sx - lx
                    xb = sx + lx if sx == tx0 else sx + 0.10
                    za = sz - 0.10 if sz == tz0 else sz - lz
                    zb = sz + lz if sz == tz0 else sz + 0.10
                    self.add_box(xa, xb, qy, q_top - 0.04, za, zb, "limestone_trim", 3.0)
            qy += qh
            qi += 1

        # Molded string courses & Lombard blind-arch corbel friezes between stories
        story_ys = [9.2, 16.0, 22.0, 26.2, 33.1]
        for sy in story_ys:
            pad = 0.28 if sy != 33.1 else 0.42
            sh = 0.34 if sy != 33.1 else 0.52
            self.add_box(tx0 - pad, tx1 + pad, sy - 0.12, sy + sh, tz0 - pad, tz1 + pad, "limestone_trim", 3.0)
            # Lombard corbel dentils directly beneath string course
            for i in range(9):
                t_f = (i + 0.5) / 9.0
                # West & East faces
                zc = tz0 + 0.7 + t_f * ((tz1 - tz0) - 1.4)
                self.add_box(tx0 - pad * 0.85, tx0 + 0.05, sy - 0.48, sy - 0.10, zc - 0.14, zc + 0.14, "limestone_trim", 2.0)
                self.add_box(tx1 - 0.05, tx1 + pad * 0.85, sy - 0.48, sy - 0.10, zc - 0.14, zc + 0.14, "limestone_trim", 2.0)
                # North & South faces
                xc = tx0 + 0.7 + t_f * ((tx1 - tx0) - 1.4)
                self.add_box(xc - 0.14, xc + 0.14, sy - 0.48, sy - 0.10, tz0 - pad * 0.85, tz0 + 0.05, "limestone_trim", 2.0)
                self.add_box(xc - 0.14, xc + 0.14, sy - 0.48, sy - 0.10, tz1 - 0.05, tz1 + pad * 0.85, "limestone_trim", 2.0)

        # Lombard vertical pilaster strips (lesenes) on Stories 2 & 3
        for y0_p, y1_p in [(9.5, 15.8), (16.3, 21.8)]:
            for frac in (0.333, 0.667):
                zp = tz0 + frac * (tz1 - tz0)
                xp = tx0 + frac * (tx1 - tx0)
                self.add_box(tx0 - 0.16, tx0 + 0.04, y0_p, y1_p, zp - 0.22, zp + 0.22, "limestone_trim", 3.0)
                self.add_box(tx1 - 0.04, tx1 + 0.16, y0_p, y1_p, zp - 0.22, zp + 0.22, "limestone_trim", 3.0)
                self.add_box(xp - 0.22, xp + 0.22, y0_p, y1_p, tz0 - 0.16, tz0 + 0.04, "limestone_trim", 3.0)
                self.add_box(xp - 0.22, xp + 0.22, y0_p, y1_p, tz1 - 0.04, tz1 + 0.16, "limestone_trim", 3.0)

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

        # Narrow recessed Romanesque slit windows on Stories 2 & 3
        for y0_w, y1_w in [(10.8, 14.3), (17.5, 20.6)]:
            self.add_lancet_window(tx0, tcz, -1, 0, y0_w, y1_w, 1.15, pointed=False, mullions=0, mat_glass="shadow_recess")
            self.add_lancet_window(tcx, tz1, 0, 1, y0_w, y1_w, 1.15, pointed=False, mullions=0, mat_glass="shadow_recess")
            self.add_lancet_window(tcx, tz0, 0, -1, y0_w, y1_w, 1.05, pointed=False, mullions=0, mat_glass="shadow_recess")
        # South face ground window/niche
        self.add_lancet_window(tcx - 1.5, tz1, 0, 1, 3.2, 6.6, 1.25, pointed=False, mullions=0, mat_glass="stained_glass")

        # Story 4: Gilded Clock Dials on all 4 tower faces!
        for cx_d, cz_d, dx_d, dz_d in [
            (tx0, tcz, -1, 0), (tx1, tcz, 1, 0), (tcx, tz0, 0, -1), (tcx, tz1, 0, 1),
        ]:
            self.add_clock_dial(cx_d, cz_d, 24.1, dx_d, dz_d, 1.62)

        # Story 5: Paired Romanesque Bifora Belfry Arcades on ALL 4 faces + bronze bells!
        for cx_b, cz_b, dx_b, dz_b in [
            (tx0, tcz, -1, 0), (tx1, tcz, 1, 0), (tcx, tz0, 0, -1), (tcx, tz1, 0, 1),
        ]:
            px_b, pz_b = -dz_b, dx_b
            yaw_b = math.degrees(math.atan2(-dz_b, dx_b))
            for s in (-1.0, 1.0):
                bx = cx_b + px_b * s * 2.15
                bz = cz_b + pz_b * s * 2.15
                # Deep arched louver recess
                self.add_lancet_window(bx, bz, dx_b, dz_b, 27.6, 31.8, 2.35, pointed=False, mullions=0, mat_glass="shadow_recess")
                # Central bifora Romanesque colonnette & cushion capital (proud of shadow recess!)
                self.add_frustum(bx + dx_b * 0.24, bz + dz_b * 0.24, 27.6, 30.6, 0.14, 0.13, 8, "limestone_trim", 1.5, smooth=True)
                self.add_box_rot_y(bx + dx_b * 0.24, bz + dz_b * 0.24, 30.55, 30.92, 0.34, 0.42, yaw_b, "limestone_trim", 1.5)
                # Dark-bronze bell clearly hung inside the arched belfry opening
                self.add_frustum(bx + dx_b * 0.16, bz + dz_b * 0.16, 28.45, 29.85, 0.42, 0.20, 12, "dark_bronze", 1.5, smooth=True)

        # 4 Corner Stone Gablet Pinnacles framing the spire base
        for sx in (tx0 + 0.72, tx1 - 0.72):
            for sz in (tz0 + 0.72, tz1 - 0.72):
                self.add_box(sx - 0.85, sx + 0.85, 33.1, 35.1, sz - 0.85, sz + 0.85, "limestone_trim", 2.5)
                self.add_frustum(sx, sz, 35.1, 37.3, 1.15, 0.0, 4, "limestone_trim", 2.5, yaw_off_deg=45.0)
                self.add_box(sx - 0.06, sx + 0.06, 37.1, 37.8, sz - 0.06, sz + 0.06, "dark_bronze", 1.0)

        # Dark-slate square-to-octagon collar skirt transitioning into the brick spire
        self.add_frustum(tcx, tcz, 33.4, 35.0, 5.75, 4.15, 8, "slate_roof", 3.2, yaw_off_deg=22.5)

        # Signature Post-1403 Octagonal Terracotta-Brick Spire ("flèche en briques")!
        self.add_frustum(tcx, tcz, 34.4, 46.8, 3.85, 0.26, 8, "brick_spire", 3.0, yaw_off_deg=22.5)
        # Limestone corner rib rolls running up all 8 spire edges
        for k in range(8):
            a = math.radians(22.5 + k * 45.0)
            p_b = (tcx + math.cos(a) * 3.88, 34.4, tcz - math.sin(a) * 3.88)
            p_t = (tcx + math.cos(a) * 0.28, 46.8, tcz - math.sin(a) * 0.28)
            segs_r = 6
            for s_i in range(segs_r):
                t0, t1 = s_i / segs_r, (s_i + 1) / segs_r
                mx = p_b[0] * (1 - 0.5 * (t0 + t1)) + p_t[0] * (0.5 * (t0 + t1))
                mz = p_b[2] * (1 - 0.5 * (t0 + t1)) + p_t[2] * (0.5 * (t0 + t1))
                y0_r = 34.4 + (46.8 - 34.4) * t0
                y1_r = 34.4 + (46.8 - 34.4) * t1
                self.add_box_rot_y(mx, mz, y0_r, y1_r, 0.20, 0.20, 22.5 + k * 45.0, "limestone_trim", 2.0)
        # Stone collar ring band near spire neck
        self.add_frustum(tcx, tcz, 43.2, 43.6, 1.42, 1.32, 8, "limestone_trim", 2.0, yaw_off_deg=22.5)
        self.add_frustum(tcx, tcz, 46.4, 46.9, 0.42, 0.26, 8, "dark_bronze", 1.5, yaw_off_deg=22.5)

        # 4 Cardinal Slate-Capped Spire Lucarne Dormers
        for yaw_l in (0.0, 90.0, 180.0, 270.0):
            rl = math.radians(yaw_l)
            ox_l, oz_l = math.cos(rl), -math.sin(rl)
            lcx, lcz = tcx + ox_l * 3.15, tcz + oz_l * 3.15
            self.add_box_rot_y(lcx, lcz, 35.6, 38.2, 1.5, 1.35, yaw_l, "limestone_trim", 2.0)
            self.add_box_rot_y(lcx + ox_l * 0.62, lcz + oz_l * 0.62, 36.0, 37.6, 0.35, 0.68, yaw_l, "shadow_recess", 1.5)
            # Small pyramidal slate lucarne spirelet
            self.add_frustum(lcx + ox_l * 0.15, lcz + oz_l * 0.15, 38.2, 40.3, 1.02, 0.0, 4, "slate_roof", 2.5, yaw_off_deg=yaw_l + 45.0)

        # Gilded Orb & Cross Finial (reaches y = 49.4 m -> matching swisstopo 48.8 m!)
        self.add_cross_finial(tcx, tcz, 46.75, height=2.05, arm_span=1.18, mat="gilded_metal", with_orb=True)

        # ------------------------------------------------------------------
        # 2. NW ANNEX WING (joined north of bell tower): x in [-34.3, -24.0], z in [-23.0, -5.2]
        # ------------------------------------------------------------------
        nx0, nx1, nz0, nz1 = -34.3, -24.0, -23.0, -5.2
        self.add_box(nx0 - 0.22, nx1 + 0.22, pb, pt, nz0 - 0.22, nz1 + 0.2, "plinth_stone", 4.0)
        self.add_box(nx0, nx1, pt, 10.2, nz0, nz1, "limestone_ashlar", 4.5)
        self.add_box(nx0 - 0.22, nx1 + 0.22, 9.95, 10.35, nz0 - 0.22, nz1 + 0.1, "limestone_trim", 3.0)
        self.add_gable_roof_z(nx0, nx1, nz0, nz1 + 0.2, 10.2, 15.6, 0.42, 0.42, "slate_roof", "limestone_ashlar", "limestone_trim", 3.8, cap_north=True, cap_south=False)
        # NW annex windows & buttresses
        for z_w in (-19.6, -15.2, -10.8):
            self.add_lancet_window(nx0, z_w, -1, 0, 3.0, 7.6, 1.55, pointed=True, mullions=1)
            self.add_lancet_window(nx1, z_w, 1, 0, 3.2, 7.6, 1.45, pointed=True, mullions=1)
        self.add_lancet_window(0.5 * (nx0 + nx1), nz0, 0, -1, 3.6, 8.6, 2.1, pointed=True, mullions=1)
        self.add_stepped_buttress(nx0, nz0 + 0.2, -1, 0, 0.95, pb, 9.2, 1.35, tiers=2)
        self.add_stepped_buttress(nx1, nz0 + 0.2, 1, 0, 0.95, pb, 9.2, 1.35, tiers=2)
        # Small stone chimney on NW wing
        self.add_box(-30.5, -29.5, 12.2, 17.0, -18.5, -17.5, "limestone_ashlar", 3.0)
        self.add_box(-30.65, -29.35, 16.8, 17.2, -18.65, -17.35, "limestone_trim", 2.0)

        # ------------------------------------------------------------------
        # 3. SW OCTAGONAL STAIR TURRET (between tower south wall & south aisle)
        # ------------------------------------------------------------------
        stx, stz = -25.6, 7.3
        self.add_frustum(stx, stz, pb, pt, 2.55, 2.48, 8, "plinth_stone", 3.5, yaw_off_deg=22.5)
        self.add_frustum(stx, stz, pt, 14.2, 2.38, 2.32, 8, "limestone_ashlar", 3.8, yaw_off_deg=22.5)
        self.add_frustum(stx, stz, 13.9, 14.4, 2.56, 2.56, 8, "limestone_trim", 2.5, yaw_off_deg=22.5)
        self.add_frustum(stx, stz, 14.3, 19.6, 2.52, 0.0, 8, "slate_roof", 2.8, yaw_off_deg=22.5)
        self.add_cross_finial(stx, stz, 19.4, 1.15, 0.45, mat="dark_bronze", with_orb=False)
        for ys in (4.5, 8.2, 11.4):
            self.add_lancet_window(stx - 1.65, stz + 1.65, -1, 1, ys, ys + 1.5, 0.55, pointed=False, mullions=0, mat_glass="shadow_recess")

        # ------------------------------------------------------------------
        # 4. 15TH-CENTURY GOTHIC NAVE & SIDE AISLES (4 Bays): x in [-23.9, +1.2]
        # ------------------------------------------------------------------
        nvx0, nvx1 = -23.9, 1.2
        nvz0, nvz1 = -5.3, 5.3
        # Central nave clerestory mass
        self.add_box(nvx0, nvx1, pb, 16.6, nvz0, nvz1, "limestone_ashlar", 4.6)
        self.add_box(nvx0 - 0.1, nvx1 + 0.1, 16.3, 16.85, nvz0 - 0.28, nvz1 + 0.28, "limestone_trim", 3.0)
        # Steep dark grey-blue Valaisan slate nave gable roof (ridge y = 25.0 m)
        self.add_gable_roof_x(nvx0, nvx1, nvz0, nvz1, 16.6, 25.0, 0.48, 0.2, "slate_roof", "limestone_ashlar", "limestone_trim", 4.0, cap_west=True, cap_east=False)

        # North & South Side Aisles
        an_z0, an_z1 = -11.3, -5.3
        as_z0, as_z1 = 5.3, 11.2
        # North aisle
        self.add_box(nvx0 - 0.22, nvx1 + 0.1, pb, pt, an_z0 - 0.24, an_z1, "plinth_stone", 4.0)
        self.add_box(nvx0, nvx1, pt, 9.8, an_z0, an_z1, "limestone_ashlar", 4.4)
        self.add_box(nvx0 - 0.1, nvx1 + 0.1, 9.55, 9.95, an_z0 - 0.24, an_z1, "limestone_trim", 3.0)
        self.add_lean_to_roof_x(nvx0 - 0.1, nvx1 + 0.1, an_z0, an_z1, 9.85, 13.0, "slate_roof", "limestone_trim", 3.8)
        # South aisle
        self.add_box(nvx0 - 0.22, nvx1 + 0.1, pb, pt, as_z0, as_z1 + 0.24, "plinth_stone", 4.0)
        self.add_box(nvx0, nvx1, pt, 9.8, as_z0, as_z1, "limestone_ashlar", 4.4)
        self.add_box(nvx0 - 0.1, nvx1 + 0.1, 9.55, 9.95, as_z0, as_z1 + 0.24, "limestone_trim", 3.0)
        self.add_lean_to_roof_x(nvx0 - 0.1, nvx1 + 0.1, as_z1, as_z0, 9.85, 13.0, "slate_roof", "limestone_trim", 3.8)

        # 4 Gothic Bays along nave & aisles: stepped buttresses + pointed lancet windows + clerestory!
        n_bays = 4
        bay_w = (nvx1 - nvx0) / n_bays
        for b in range(n_bays):
            bx_c = nvx0 + (b + 0.5) * bay_w
            # Aisle Gothic lancet windows (except south Bay 1 which gets secondary Gothic portal!)
            self.add_lancet_window(bx_c, an_z0, 0, -1, 2.8, 8.6, 2.35, pointed=True, mullions=2)
            if b != 1:
                self.add_lancet_window(bx_c, as_z1, 0, 1, 2.8, 8.6, 2.35, pointed=True, mullions=2)
            else:
                # Secondary Gothic South Portal facing Place de la Cathédrale (TRUE U-shaped hollow surround!)
                self.add_box(bx_c - 2.15, bx_c - 1.32, pb, 6.2, as_z1, as_z1 + 0.96, "limestone_trim", 3.0)
                self.add_box(bx_c + 1.32, bx_c + 2.15, pb, 6.2, as_z1, as_z1 + 0.96, "limestone_trim", 3.0)
                self.add_box(bx_c - 2.15, bx_c + 2.15, 5.15, 6.25, as_z1, as_z1 + 0.96, "limestone_trim", 3.0)
                # Studded oak double doors recessed clearly inside portal bay (proud of aisle plinth!)
                self.add_box(bx_c - 1.32, bx_c + 1.32, 0.18, 4.45, as_z1 + 0.02, as_z1 + 0.44, "oak_door", 2.6)
                self.add_box(bx_c - 0.06, bx_c + 0.06, 0.18, 4.45, as_z1 + 0.40, as_z1 + 0.49, "dark_bronze", 1.5)
                self.add_box(bx_c - 1.40, bx_c + 1.40, 4.40, 4.82, as_z1 + 0.02, as_z1 + 0.62, "limestone_trim", 2.0)
                # Solid recessed pointed tympanum shadow panel above lintel
                self.add_box(bx_c - 1.32, bx_c + 1.32, 4.78, 5.20, as_z1 + 0.02, as_z1 + 0.24, "shadow_recess", 1.5)
                # Solid gable hood prism with slate mini roof
                pa, pb_p, pc = (bx_c - 2.28, 6.2, as_z1 + 1.02), (bx_c + 2.28, 6.2, as_z1 + 1.02), (bx_c, 7.65, as_z1 + 1.02)
                qa, qb_p, qc = (bx_c - 2.28, 6.2, as_z1 - 0.05), (bx_c + 2.28, 6.2, as_z1 - 0.05), (bx_c, 7.65, as_z1 - 0.05)
                self._add_face((pa, pb_p, pc), "limestone_trim", 2.5)
                self._add_face((qb_p, qa, qc), "limestone_trim", 2.5)
                self._add_face((qa, pa, pc, qc), "slate_roof", 2.5)
                self._add_face((pc, pb_p, qb_p, qc), "slate_roof", 2.5)
                self._add_face((pb_p, pa, qa, qb_p), "limestone_trim", 2.5)
                self.add_box(bx_c - 2.4, bx_c + 2.4, -0.4, 0.18, as_z1 + 0.90, as_z1 + 1.60, "limestone_trim", 3.0)
            # Clerestory Gothic lancets shining clearly above aisle roofs!
            self.add_lancet_window(bx_c, nvz0, 0, -1, 13.3, 16.0, 1.95, pointed=True, mullions=1)
            self.add_lancet_window(bx_c, nvz1, 0, 1, 13.3, 16.0, 1.95, pointed=True, mullions=1)
        # Stepped buttresses between bays (3 tiers on aisles + slim pilasters on clerestory)
        for b in range(n_bays + 1):
            bx = nvx0 + b * bay_w
            self.add_stepped_buttress(bx, an_z0, 0, -1, 1.08, pb, 9.6, 1.78, tiers=3)
            self.add_stepped_buttress(bx, as_z1, 0, 1, 1.08, pb, 9.6, 1.78, tiers=3)
            if 0 < b < n_bays:
                self.add_box(bx - 0.36, bx + 0.36, 12.8, 16.4, nvz0 - 0.38, nvz0 + 0.05, "limestone_trim", 3.0)
                self.add_box(bx - 0.36, bx + 0.36, 12.8, 16.4, nvz1 - 0.05, nvz1 + 0.38, "limestone_trim", 3.0)

        # ------------------------------------------------------------------
        # 5. CROSSING & TRANSEPT ARMS (Chapelle Saint-André N + Chapelle Sainte-Barbe S)
        # ------------------------------------------------------------------
        trx0, trx1 = 1.2, 17.8
        # Central Crossing Block (matches full nave ridge y = 25.0 m!)
        self.add_box(trx0, trx1, pb, 16.6, nvz0, nvz1, "limestone_ashlar", 4.6)
        self.add_gable_roof_x(trx0 - 0.1, trx1 + 0.1, nvz0, nvz1, 16.6, 25.0, 0.48, 0.0, "slate_roof", "limestone_ashlar", "limestone_trim", 4.0, cap_west=False, cap_east=False)

        # Delicate slender octagonal lead/slate Crossing Flèche (spirelet counterweight!)
        fcx, fcz = 0.5 * (trx0 + trx1), 0.0
        self.add_frustum(fcx, fcz, 24.4, 27.6, 1.42, 1.32, 8, "slate_roof", 2.5, yaw_off_deg=22.5)
        self.add_frustum(fcx, fcz, 27.4, 29.4, 1.15, 1.10, 8, "dark_bronze", 2.0, yaw_off_deg=22.5)
        self.add_frustum(fcx, fcz, 29.2, 34.4, 1.26, 0.10, 8, "slate_roof", 2.5, yaw_off_deg=22.5)
        self.add_cross_finial(fcx, fcz, 34.2, 1.55, 0.72, mat="gilded_metal", with_orb=True)

        # North Transept Arm (Chapelle Saint-André, 1947–48): x in [1.3, 17.8], z in [-23.2, -5.3]
        nt_x0, nt_x1, nt_z0, nt_z1 = 1.3, 17.8, -23.2, -5.3
        self.add_box(nt_x0 - 0.24, nt_x1 + 0.24, pb, pt, nt_z0 - 0.24, nt_z1, "plinth_stone", 4.0)
        self.add_box(nt_x0, nt_x1, pt, 14.2, nt_z0, nt_z1, "limestone_ashlar", 4.6)
        self.add_box(nt_x0 - 0.24, nt_x1 + 0.24, 13.9, 14.4, nt_z0 - 0.24, nt_z1, "limestone_trim", 3.0)
        self.add_gable_roof_z(nt_x0, nt_x1, nt_z0, nt_z1 + 1.0, 14.2, 23.4, 0.45, 0.45, "slate_roof", "limestone_ashlar", "limestone_trim", 4.0, cap_north=True, cap_south=False)
        self.add_cross_finial(0.5 * (nt_x0 + nt_x1), nt_z0 + 0.1, 23.5, 1.35, 0.65, mat="limestone_trim", with_orb=False)
        # Tall triplet of Gothic lancets on North Transept facade
        nt_xm = 0.5 * (nt_x0 + nt_x1)
        self.add_lancet_window(nt_xm, nt_z0, 0, -1, 3.6, 13.0, 2.75, pointed=True, mullions=2)
        self.add_lancet_window(nt_xm - 4.4, nt_z0, 0, -1, 4.2, 11.4, 1.95, pointed=True, mullions=1)
        self.add_lancet_window(nt_xm + 4.4, nt_z0, 0, -1, 4.2, 11.4, 1.95, pointed=True, mullions=1)
        # Side lancets on N transept east & west walls
        for zw in (-18.6, -13.2):
            self.add_lancet_window(nt_x0, zw, -1, 0, 3.8, 11.6, 2.1, pointed=True, mullions=1)
            self.add_lancet_window(nt_x1, zw, 1, 0, 3.8, 11.6, 2.1, pointed=True, mullions=1)
        self.add_stepped_buttress(nt_x0 + 0.3, nt_z0, 0, -1, 1.25, pb, 13.6, 1.85, tiers=3)
        self.add_stepped_buttress(nt_x1 - 0.3, nt_z0, 0, -1, 1.25, pb, 13.6, 1.85, tiers=3)
        self.add_stepped_buttress(nt_x0, nt_z0 + 0.3, -1, 0, 1.15, pb, 13.2, 1.65, tiers=3)
        self.add_stepped_buttress(nt_x1, nt_z0 + 0.3, 1, 0, 1.15, pb, 13.2, 1.65, tiers=3)

        # South Transept Arm (Chapelle Sainte-Barbe) with exact swisstopo chamfered SE corner!
        st_poly = [(1.1, 5.3), (15.9, 5.3), (15.9, 12.8), (11.9, 15.3), (1.1, 15.3)]
        self.add_prism(st_poly, pb, pt, "plinth_stone", 4.0)
        self.add_prism(st_poly, pt, 14.0, "limestone_ashlar", 4.6)
        st_corn = [(0.86, 5.2), (16.14, 5.2), (16.14, 12.92), (12.02, 15.54), (0.86, 15.54)]
        self.add_prism(st_corn, 13.7, 14.2, "limestone_trim", 3.0)
        self.add_gable_roof_z(1.1, 15.9, 4.4, 15.1, 14.0, 22.8, 0.44, 0.44, "slate_roof", "limestone_ashlar", "limestone_trim", 4.0, cap_north=False, cap_south=True)
        self.add_cross_finial(8.5, 15.05, 22.9, 1.25, 0.60, mat="limestone_trim", with_orb=False)
        # Tall south transept Gothic windows + chamfer lancet + buttresses
        self.add_lancet_window(6.5, 15.3, 0, 1, 3.4, 12.6, 2.85, pointed=True, mullions=2)
        self.add_lancet_window(10.6, 15.3, 0, 1, 4.0, 11.2, 1.75, pointed=True, mullions=1)
        self.add_lancet_window(15.9, 9.2, 1, 0, 3.8, 11.4, 2.0, pointed=True, mullions=1)
        self.add_stepped_buttress(1.5, 15.3, 0, 1, 1.2, pb, 13.4, 1.75, tiers=3)
        self.add_stepped_buttress(11.9, 15.3, 0.5, 0.86, 1.15, pb, 13.4, 1.65, tiers=3)
        self.add_stepped_buttress(15.9, 12.8, 0.86, 0.5, 1.15, pb, 13.4, 1.55, tiers=3)

        # ------------------------------------------------------------------
        # 6. EXTENDED CHOIR (2 bays) & 5-SIDED POLYGONAL APSE: x in [17.8, 29.8]
        # ------------------------------------------------------------------
        chx0, chx1 = 17.8, 26.5
        self.add_box(chx0, chx1, pb, pt, nvz0 - 0.24, nvz1 + 0.24, "plinth_stone", 4.0)
        self.add_box(chx0, chx1, pt, 16.5, nvz0, nvz1, "limestone_ashlar", 4.6)
        # Continuous clerestory eave cornice across crossing & choir
        self.add_box(nvx0 - 0.1, chx1 + 0.15, 16.3, 16.85, nvz0 - 0.28, nvz1 + 0.28, "limestone_trim", 3.0)
        self.add_gable_roof_x(chx0 - 0.1, chx1 + 0.05, nvz0, nvz1, 16.5, 25.0, 0.48, 0.0, "slate_roof", "limestone_ashlar", "limestone_trim", 4.0, cap_west=False, cap_east=False)

        for cx_c in (20.2, 24.1):
            self.add_lancet_window(cx_c, nvz0, 0, -1, 3.8, 14.4, 2.25, pointed=True, mullions=2)
            self.add_lancet_window(cx_c, nvz1, 0, 1, 3.8, 14.4, 2.25, pointed=True, mullions=2)
        for bx_c in (22.15, 26.3):
            self.add_stepped_buttress(bx_c, nvz0, 0, -1, 1.15, pb, 15.8, 1.85, tiers=3)
            self.add_stepped_buttress(bx_c, nvz1, 0, 1, 1.15, pb, 15.8, 1.85, tiers=3)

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
        self.add_prism(apse_pts, pt, 16.4, "limestone_ashlar", 4.4)
        # Projecting cornice ring around apse
        corn_pts = [(chx1 + (p[0] - chx1) * 1.07, p[1] * 1.06) for p in apse_pts]
        self.add_prism(corn_pts, 16.1, 16.65, "limestone_trim", 3.0)
        # Faceted dark-slate apse roof rising smoothly into the choir ridge peak (y = 25.0 m)!
        apex = (chx1 + 0.1, 24.95, 0.0)
        roof_base = [(chx1 + (p[0] - chx1) * 1.11, 16.55, p[1] * 1.09) for p in apse_pts]
        for k in range(len(roof_base) - 1):
            p0, p1 = roof_base[k], roof_base[k + 1]
            # Outward winding (apse goes from -Z around +X to +Z)
            self._add_face((p0, apex, p1), "slate_roof", 3.8)
        self.add_cross_finial(chx1 + 0.1, 0.0, 24.85, 1.55, 0.72, mat="gilded_metal", with_orb=True)

        # Tall slender Gothic lancets in every apse facet + stepped corner buttresses!
        for k in range(1, len(apse_pts) - 1):
            p = apse_pts[k]
            dx_o, dz_o = p[0] - chx1, p[1]
            self.add_stepped_buttress(p[0], p[1], dx_o, dz_o, 0.98, pb, 15.6, 1.55, tiers=3)
        for k in range(len(apse_pts) - 1):
            p0, p1 = apse_pts[k], apse_pts[k + 1]
            mx, mz = 0.5 * (p0[0] + p1[0]), 0.5 * (p0[1] + p1[1])
            ex, ez = p1[0] - p0[0], p1[1] - p0[1]
            # Outward normal for sequence going from -Z around +X to +Z
            ox, oz = ez, -ex
            if (mx - chx1) * ox + mz * oz < 0:
                ox, oz = -ox, -oz
            self.add_lancet_window(mx, mz, ox, oz, 3.8, 14.8, 1.85, pointed=True, mullions=1)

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


def main():
    argv = sys.argv
    if "--" in argv:
        argv = argv[argv.index("--") + 1:]
    else:
        argv = []
    ap = argparse.ArgumentParser()
    ap.add_argument("--out-dir", type=Path, required=True)
    ap.add_argument("--render-dir", type=Path, default=None)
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

        _write_placements(args.out_dir, glb_bytes, tri_count)

        if args.render_dir is not None:
            _render_views(args.render_dir)


if __name__ == "__main__":
    main()
