#!/usr/bin/env python3
"""Deterministic Blender 5.3.1 generator for Château de la Majorie & Vidomnat (Sion, Valais).

LiDAR-fitted architectural rebuild against:
  - swisstopo swissSURFACE3D 0.5m Class-6/Class-2 LiDAR DSM (bids 2648, 2694, 2727, 2737)
  - refs/closeups/majorie_burgenwelt.jpg + refs/valere_majorie.jpg

World anchor (glTF Y-up): (-124.0, 60.0, -268.0), yawDeg = 0.0 (world-aligned local meters).
Replaces 4 RCGA buildings via `replaces_cga_bids = [2648, 2694, 2727, 2737]`:
  * bid=2694: Main Vidomnat Keep — narrow tall rectangular tower oriented SW-NE (u_k=(0.8829,-0.4695)),
              crow-stepped gables on BOTH narrow ends, steep Valais slate roof with small SE gabled
              dormer, and tall D-shaped/cylindrical stair turret tucked against its SE front face with
              sloped D-shaped slate shed roof.
  * bid=2737: Front Gatehouse & Vaulted Loggia — lower stone-gabled wing projecting forward (SE)
              from the keep/turret with narrow slit gable window and semicircular vaulted stone
              courtyard archway/loggia opening to the NE/right.
  * bid=2727: East Connecting Wing — stepped dark slate roof descending from the keep's NE wall
              into the east garden terrace.
  * bid=2648: Musée d'Art du Valais — L-shaped/notched medieval stone wing with transverse-ridge
              NE wing (crow-stepped gable facing the SE courtyard, asymmetric long SW roof slope,
              recessed courtyard entrance notch & ramp) stepping down into the longitudinal-ridge SW
              wing (crow-stepped SW gable + vertical cobalt-blue "Musée d'art" banner).
  * Foreground: Low stepped rough dry-laid grey Valais rubble garden terrace wall (low crenellations
              only on the left courtyard stretch; plain weathered rubble wall + small round corner
              bastion turret on the right) framing the open grassy courtyards.

Usage:
  "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
      --background --factory-startup \\
      --python tools/maps/sion/build_sion_majorie.py -- \\
      --out-dir assets/kits/sion/landmarks/majorie_vidomnat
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
# World Placement & Contract (verified against heightmap_05m.u16z & swissSURFACE3D)
# ---------------------------------------------------------------------------
ANCHOR_X = -124.0
ANCHOR_Y = 60.0
ANCHOR_Z = -268.0
YAW_DEG = 0.0
REPLACES_CGA_BIDS = [2648, 2694, 2727, 2737]
MAX_GLB_BYTES = int(3.5 * 1024 * 1024)


def w2l(wx: float, wy: float, wz: float) -> tuple[float, float, float]:
    """World glTF Y-up meters -> landmark-local glTF Y-up meters."""
    return (wx - ANCHOR_X, wy - ANCHOR_Y, wz - ANCHOR_Z)


def g2b(p: Sequence[float]) -> Vector:
    """Landmark-local glTF Y-up (+X East, +Y Up, +Z South) -> Blender Z-up."""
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
    dx = (np.roll(height, -1, axis=1) - np.roll(height, 1, axis=1)) * strength
    dy = (np.roll(height, -1, axis=0) - np.roll(height, 1, axis=0)) * strength
    nx = -dx
    ny = dy
    nz = np.ones_like(height)
    inv_len = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
    rgb = np.stack([(nx * inv_len) * 0.5 + 0.5, (ny * inv_len) * 0.5 + 0.5, (nz * inv_len) * 0.5 + 0.5], axis=-1)
    return np.clip(rgb, 0.0, 1.0)


def _save_image_compact(arr: np.ndarray, path: Path, quality: int = 84, is_data: bool = False):
    h, w, c = arr.shape
    assert c in (3, 4)
    if c == 3:
        rgba = np.concatenate([arr, np.ones((h, w, 1), dtype=np.float32)], axis=-1)
    else:
        rgba = arr
    rgba = np.clip(rgba, 0.0, 1.0)
    rgba_flip = np.ascontiguousarray(np.flip(rgba, axis=0), dtype=np.float32)
    img = bpy.data.images.new(name=path.stem, width=w, height=h, alpha=False, float_buffer=False)
    img.colorspace_settings.name = "Non-Color" if is_data else "sRGB"
    img.pixels.foreach_set(rgba_flip.ravel())
    scene = bpy.context.scene
    scene.render.image_settings.file_format = "JPEG"
    scene.render.image_settings.color_mode = "RGB"
    scene.render.image_settings.quality = quality
    img.save_render(str(path), scene=scene)
    bpy.data.images.remove(img)


def _generate_textures(tex_dir: Path) -> dict[str, dict[str, Path]]:
    tex_dir.mkdir(parents=True, exist_ok=True)
    S = 512
    yy = np.arange(S)[:, None] / float(S)
    xx = np.arange(S)[None, :] / float(S)

    out: dict[str, dict[str, Path]] = {}

    def save_set(key: str, base_rgb: np.ndarray, height: np.ndarray, rough: np.ndarray, norm_str: float = 3.6, q: int = 84):
        p_b = tex_dir / f"{key}_base.jpg"
        p_n = tex_dir / f"{key}_norm.jpg"
        p_r = tex_dir / f"{key}_rough.jpg"
        _save_image_compact(base_rgb, p_b, quality=q, is_data=False)
        _save_image_compact(_height_to_normal(height, norm_str), p_n, quality=78, is_data=True)
        r3 = np.repeat(np.clip(rough, 0.05, 0.99)[..., None], 3, axis=-1)
        _save_image_compact(r3, p_r, quality=74, is_data=True)
        out[key] = {"base": p_b, "norm": p_n, "rough": p_r}

    # 1. Rough Dry-Laid Valais Rubble Fieldstone (warm sunlit Valais limestone warmth vs cool mortar shadow!)
    #    Non-uniform variable course heights + strong dual-scale organic stone warp + weathered lime-wash patches
    #    completely kills repetitive block tiling!
    def make_valais_rubble(
        key: str,
        rows: int,
        cols: int,
        seed_base: int,
        mean_tone: float,
        rgb_mult: tuple[float, float, float],
        mortar_rgb_val: tuple[float, float, float],
        streak_amt: float = 0.12,
        moss_amt: float = 0.09,
        warp_scale: float = 0.72,
        norm_str: float = 4.8,
        q: int = 82,
    ):
        rng = np.random.default_rng(seed_base + 2)
        # Non-uniform variable course heights (mix of tall fieldstone bands & thin schist leveling courses!)
        row_h_weights = rng.uniform(0.62, 1.48, size=rows).astype(np.float32)
        row_h_weights /= row_h_weights.sum()
        row_edges = np.concatenate([[0.0], np.cumsum(row_h_weights)])
        # Strong dual-scale organic warp breaks horizontal alignment into rough dry-laid Valais rubble!
        warp_y = (_fbm(S, S, 5, 4, seed_base) - 0.5) * (warp_scale / float(rows)) + (_fbm(S, S, 14, 3, seed_base + 9) - 0.5) * (0.28 / float(rows))
        warp_x = (_fbm(S, S, 6, 4, seed_base + 1) - 0.5) * (warp_scale * 0.95) + (_fbm(S, S, 16, 2, seed_base + 10) - 0.5) * 0.26
        yy_w = (yy + warp_y) % 1.0
        ri = np.clip(np.searchsorted(row_edges, yy_w, side="right") - 1, 0, rows - 1).astype(np.int32)
        rf = (yy_w - row_edges[ri]) / np.maximum(row_h_weights[ri], 1e-4)

        row_off = rng.random(rows).astype(np.float32)
        row_scale = rng.uniform(0.65, 1.45, size=rows).astype(np.float32)
        cx = (xx * row_scale[ri] + row_off[ri]) * cols + warp_x
        ci = np.floor(cx).astype(np.int32) % cols
        cf = cx - np.floor(cx)

        blk_val = rng.random((rows, cols)).astype(np.float32)
        blk_wrm = rng.random((rows, cols)).astype(np.float32)
        blk_gry = rng.random((rows, cols)).astype(np.float32)

        # Irregular deep dry-laid crevices + occasional chinking fractures
        n_grain = _fbm(S, S, 32, 4, seed_base + 3)
        n_macro = _fbm(S, S, 3, 4, seed_base + 4)
        n_blotch = _fbm(S, S, 8, 3, seed_base + 5)
        j_jit = (n_grain - 0.5) * 0.045
        m_y = np.clip(1.0 - (np.minimum(rf, 1.0 - rf) + j_jit) / 0.15, 0.0, 1.0)
        m_x = np.clip(1.0 - (np.minimum(cf, 1.0 - cf) + j_jit) / 0.11, 0.0, 1.0)
        mortar = np.maximum(m_y, m_x)

        # Subtle weathered lime-mortar wash patches (authentic Majorie plaster-remnant blotches!)
        lime_wash = np.clip((_fbm(S, S, 4, 3, seed_base + 11) - 0.56) * 1.45, 0.0, 0.34)
        n_streak_lo = _tileable_value_noise(S, S, 2, 14, seed_base + 6)
        n_streak_hi = _tileable_value_noise(S, S, 4, 34, seed_base + 7)
        streaks = np.clip((n_streak_lo * 0.58 + n_streak_hi * 0.42 - 0.46) * 1.35, 0.0, 1.0) * streak_amt
        lichen = np.clip((_fbm(S, S, 10, 3, seed_base + 8) - 0.56) * 1.6, 0.0, moss_amt)

        tone = (
            mean_tone
            + 0.17 * (blk_val[ri, ci] - 0.5)
            + 0.12 * (n_macro - 0.5)
            + 0.08 * (n_blotch - 0.5)
            + 0.06 * (n_grain - 0.5)
            - streaks
        )
        wrm = blk_wrm[ri, ci]
        gry = blk_gry[ri, ci]
        # Warm sunlit Valais limestone warmth (golden-buff ochre stones mixed with alpine silver-grey schist)
        stone_rgb = np.stack([
            tone * (rgb_mult[0] + 0.09 * wrm - 0.06 * gry) + lichen * 0.07,
            tone * (rgb_mult[1] + 0.04 * wrm - 0.03 * gry) + lichen * 0.09,
            tone * (rgb_mult[2] - 0.05 * wrm + 0.06 * gry) + lichen * 0.04,
        ], axis=-1)
        # Blend subtle warm-buff weathered lime-mortar wash patches across irregular rubble
        wash_rgb = np.array([0.46, 0.43, 0.38], dtype=np.float32) * (0.90 + 0.18 * n_grain[..., None])
        stone_rgb = stone_rgb * (1.0 - lime_wash[..., None] * 0.42) + wash_rgb * (lime_wash[..., None] * 0.42)
        # Cool slate-blue-grey recessed mortar shadow contrasting against warm sunlit limestone faces!
        mortar_rgb = np.array(mortar_rgb_val, dtype=np.float32) * (0.82 + 0.22 * n_grain[..., None])
        base_st = stone_rgb * (1.0 - mortar[..., None] * 0.72) + mortar_rgb * (mortar[..., None] * 0.72)
        h_st = (0.46 + 0.38 * blk_val[ri, ci] + 0.24 * n_grain) * (1.0 - mortar * 0.86)
        r_st = np.clip(0.88 + 0.07 * n_grain + 0.05 * mortar + streaks * 0.10, 0.80, 0.99)
        save_set(key, base_st, h_st, r_st, norm_str=norm_str, q=q)
        return base_st, h_st, r_st

    # 1a. Musée d'Art Wing: warm sunlit buff-ochre Valais rubble limestone vs cool mortar shadow
    base_st, h_st, r_st = make_valais_rubble(
        "valais_rubble_musee", rows=22, cols=12, seed_base=101,
        mean_tone=0.44, rgb_mult=(1.07, 1.01, 0.89), mortar_rgb_val=(0.21, 0.23, 0.26),
        streak_amt=0.11, moss_amt=0.08, warp_scale=0.78, norm_str=4.8, q=82,
    )
    # 1b. Main Vidomnat Keep: slightly lighter warm sunlit limestone fieldstone vs cool slate-grey mortar
    make_valais_rubble(
        "valais_rubble_keep", rows=20, cols=11, seed_base=115,
        mean_tone=0.46, rgb_mult=(1.06, 1.01, 0.91), mortar_rgb_val=(0.22, 0.24, 0.27),
        streak_amt=0.12, moss_amt=0.07, warp_scale=0.76, norm_str=4.7, q=82,
    )
    # 1c. Stair Turret, Front Gatehouse & East Wing: warm-taupe alpine rubble with cool shadowed crevices
    make_valais_rubble(
        "valais_rubble_turret", rows=24, cols=13, seed_base=131,
        mean_tone=0.42, rgb_mult=(1.05, 1.00, 0.91), mortar_rgb_val=(0.20, 0.22, 0.25),
        streak_amt=0.13, moss_amt=0.10, warp_scale=0.82, norm_str=4.9, q=82,
    )
    # 1d. Low Stepped Garden Terrace Wall & Bastion: coarse dry-laid Valais rubble with moss & rain streaks
    make_valais_rubble(
        "valais_rubble_rampart", rows=18, cols=10, seed_base=147,
        mean_tone=0.42, rgb_mult=(1.04, 1.00, 0.90), mortar_rgb_val=(0.19, 0.21, 0.24),
        streak_amt=0.16, moss_amt=0.18, warp_scale=0.88, norm_str=5.2, q=82,
    )

    # 2. Deeper weathered rubble stone for cliff plinths & retaining skirts
    moss = np.clip((_fbm(S, S, 5, 3, 121) - 0.44) * 1.50, 0.0, 0.36)
    base_dk = np.stack([
        base_st[..., 0] * 0.72 * (1.0 - moss) + 0.14 * moss,
        base_st[..., 1] * 0.72 * (1.0 - moss) + 0.17 * moss,
        base_st[..., 2] * 0.74 * (1.0 - moss) + 0.11 * moss,
    ], axis=-1)
    r_dk = np.clip(r_st + 0.05, 0.86, 0.99)
    save_set("valais_rubble_dark", base_dk, h_st, r_dk, norm_str=4.8, q=80)

    # 2b. Sculpted Valais Alpine Bedrock Cliff Rock (for rocky cliff-skirt transitions under curtain wall & bastion!)
    nr1 = _fbm(S, S, 4, 4, 151)
    nr2 = _fbm(S, S, 12, 4, 152)
    nr3 = _fbm(S, S, 28, 3, 153)
    # Diagonal alpine gneiss/schist geological strata & deep fractured rock crevices
    strata = np.sin((yy * 9.0 + xx * 3.5 + nr1 * 2.8) * math.pi * 2.0) * 0.5 + 0.5
    crack_a = np.clip((0.065 - np.abs(((yy * 5.0 + xx * 2.2 + nr2 * 1.4) % 1.0) - 0.5)) / 0.045, 0.0, 1.0)
    crack_b = np.clip((0.055 - np.abs(((xx * 6.0 - yy * 3.0 + nr2 * 1.6) % 1.0) - 0.5)) / 0.040, 0.0, 1.0)
    cracks = np.maximum(crack_a, crack_b * 0.85)
    cliff_moss = np.clip((_fbm(S, S, 6, 3, 154) - 0.48) * 1.65, 0.0, 0.42)
    ochre_vein = np.clip((_fbm(S, S, 5, 3, 155) - 0.52) * 1.45, 0.0, 0.35)
    rk_tone = 0.26 + 0.14 * (nr1 - 0.5) + 0.10 * (nr2 - 0.5) + 0.07 * (strata - 0.5) + 0.05 * (nr3 - 0.5)
    base_rk = np.stack([
        (rk_tone * (1.03 + 0.16 * ochre_vein) * (1.0 - cliff_moss) + 0.14 * cliff_moss) * (1.0 - cracks * 0.58),
        (rk_tone * (0.99 + 0.08 * ochre_vein) * (1.0 - cliff_moss) + 0.19 * cliff_moss) * (1.0 - cracks * 0.56),
        (rk_tone * (0.91 - 0.06 * ochre_vein) * (1.0 - cliff_moss) + 0.10 * cliff_moss) * (1.0 - cracks * 0.50),
    ], axis=-1)
    h_rk = (0.45 + 0.25 * nr2 + 0.18 * strata + 0.18 * nr3) * (1.0 - cracks * 0.82)
    r_rk = np.clip(0.90 + 0.07 * nr3 + 0.03 * cracks, 0.86, 0.99)
    save_set("valais_cliff_rock", base_rk, h_rk, r_rk, norm_str=5.4, q=82)

    # 3. Weathered grey-taupe dressed Valais limestone trim (subtle, matches majorie_burgenwelt.jpg!)
    n1 = _fbm(S, S, 8, 4, 141)
    n2 = _fbm(S, S, 24, 3, 142)
    rows_t = 6
    ry_t = yy * rows_t
    rf_t = ry_t - np.floor(ry_t)
    seam_t = np.clip(1.0 - np.minimum(rf_t, 1.0 - rf_t) / 0.032, 0.0, 1.0)
    tone_t = 0.46 + 0.08 * (n1 - 0.5) + 0.05 * (n2 - 0.5)
    st_t = np.clip((_tileable_value_noise(S, S, 3, 22, 143) - 0.48) * 0.36, 0.0, 0.14)
    base_t = np.stack([
        tone_t * 1.00 - st_t * 0.26,
        tone_t * 0.99 - st_t * 0.25,
        tone_t * 0.95 - st_t * 0.22,
    ], axis=-1) * (1.0 - seam_t[..., None] * 0.32)
    h_t = 0.56 + 0.22 * n2 - 0.42 * seam_t
    r_t = 0.84 + 0.10 * n1 + 0.05 * seam_t
    save_set("cut_limestone_trim", base_t, h_t, r_t, norm_str=2.6, q=82)

    # 4. Dark weathered Valais slate roof (ardoise)
    sr, sc = 22, 14
    ry_s = yy * sr
    ri_s = np.floor(ry_s).astype(np.int32)
    rf_s = ry_s - ri_s
    cx_s = xx * sc + (ri_s % 2) * 0.5
    ci_s = np.floor(cx_s).astype(np.int32) % sc
    cf_s = cx_s - np.floor(cx_s)
    rng_s = np.random.default_rng(171)
    s_var = rng_s.random((sr, sc)).astype(np.float32)
    s_tint = rng_s.random((sr, sc)).astype(np.float32)
    ns = _fbm(S, S, 12, 4, 172)
    ns_micro = _fbm(S, S, 32, 2, 173)
    gap_y = np.clip(1.0 - rf_s / 0.11, 0.0, 1.0)
    gap_x = np.clip(1.0 - np.minimum(cf_s, 1.0 - cf_s) / 0.045, 0.0, 1.0)
    edge_sh = np.maximum(gap_y * 0.72, gap_x * 0.52)
    dust = np.clip((_fbm(S, S, 6, 3, 174) - 0.56) * 1.15, 0.0, 0.18)
    sv = 0.20 + 0.09 * (s_var[ri_s, ci_s] - 0.5) + 0.05 * (ns - 0.5)
    bt = s_tint[ri_s, ci_s]
    base_s = np.stack([
        sv * (0.95 + 0.06 * bt) + dust * 0.18,
        sv * (1.00 + 0.04 * bt) + dust * 0.19,
        sv * (1.12 + 0.08 * (1.0 - bt)) + dust * 0.21,
    ], axis=-1) * (1.0 - edge_sh[..., None] * 0.56)
    h_s = (0.35 + 0.45 * rf_s + 0.15 * s_var[ri_s, ci_s] + 0.10 * ns_micro) * (1.0 - gap_x * 0.65)
    r_s = 0.46 + 0.16 * ns + 0.14 * (1.0 - s_var[ri_s, ci_s]) + 0.16 * edge_sh
    save_set("valais_slate_roof", base_s, h_s, r_s, norm_str=3.8, q=84)

    # 5. Deep dark reflective recessed medieval paned window glass
    SG = 256
    gy_g = np.arange(SG)[:, None] / float(SG)
    gx_g = np.arange(SG)[None, :] / float(SG)
    ng = _fbm(SG, SG, 6, 3, 201)
    edge_x = np.clip(np.minimum(gx_g, 1.0 - gx_g) / 0.18, 0.24, 1.0)
    edge_top = np.clip(gy_g / 0.28, 0.20, 1.0)
    recess_ao = edge_x * edge_top
    sky_g = np.clip(1.0 - gy_g * 0.92, 0.08, 0.80)
    munt_x = np.clip(1.0 - np.minimum(np.abs(gx_g - 0.5), np.minimum(gx_g, 1.0 - gx_g)) / 0.036, 0.0, 1.0)
    munt_y = np.maximum(
        np.clip(1.0 - np.abs(gy_g - 0.34) / 0.028, 0.0, 1.0),
        np.clip(1.0 - np.abs(gy_g - 0.67) / 0.028, 0.0, 1.0),
    )
    munt = np.maximum(munt_x, munt_y)
    glass_rgb = np.stack([
        (0.012 + 0.024 * sky_g + 0.009 * ng) * recess_ao,
        (0.015 + 0.029 * sky_g + 0.010 * ng) * recess_ao,
        (0.022 + 0.040 * sky_g + 0.014 * ng) * recess_ao,
    ], axis=-1)
    munt_rgb = np.array([0.085, 0.080, 0.074], dtype=np.float32)
    base_g = glass_rgb * (1.0 - munt[..., None]) + munt_rgb * munt[..., None]
    h_g = 0.32 + 0.58 * munt
    r_g = (0.16 + 0.07 * ng) * (1.0 - munt) + 0.86 * munt
    save_set("medieval_window_glass", base_g, h_g, r_g, norm_str=2.2, q=86)

    # 6. Weathered Valais alpine courtyard meadow & gravel-edge turf (muted autumn-olive breakup, NO flat green cloth drape!)
    ST = 256
    nt1 = _fbm(ST, ST, 5, 4, 231)
    nt2 = _fbm(ST, ST, 22, 4, 232)
    dry_earth = np.clip((_fbm(ST, ST, 4, 3, 233) - 0.46) * 1.85, 0.0, 0.52)
    pebble = np.clip((_fbm(ST, ST, 18, 3, 234) - 0.56) * 2.2, 0.0, 0.35)
    grass_r = 0.132 + 0.046 * (nt1 - 0.5) + 0.032 * (nt2 - 0.5)
    grass_g = 0.178 + 0.048 * (nt1 - 0.5) + 0.034 * (nt2 - 0.5)
    grass_b = 0.078 + 0.022 * (nt1 - 0.5) + 0.018 * (nt2 - 0.5)
    earth_r = 0.192 + 0.042 * (nt2 - 0.5)
    earth_g = 0.172 + 0.036 * (nt2 - 0.5)
    earth_b = 0.118 + 0.024 * (nt2 - 0.5)
    base_turf = np.stack([
        (grass_r * (1.0 - dry_earth) + earth_r * dry_earth) * (1.0 - 0.14 * pebble) + 0.22 * pebble * 0.25,
        (grass_g * (1.0 - dry_earth) + earth_g * dry_earth) * (1.0 - 0.14 * pebble) + 0.21 * pebble * 0.25,
        (grass_b * (1.0 - dry_earth) + earth_b * dry_earth) * (1.0 - 0.14 * pebble) + 0.19 * pebble * 0.25,
    ], axis=-1)
    h_turf = 0.42 + 0.36 * nt2 + 0.22 * nt1
    r_turf = 0.91 + 0.07 * nt2
    save_set("courtyard_turf", base_turf, h_turf, r_turf, norm_str=2.8, q=82)

    # 7. Aged oak timber for medieval doors
    SO = 256
    xo = np.arange(SO)[None, :] / float(SO)
    grain_o = _tileable_value_noise(SO, SO, 3, 42, 261) * 0.6 + _fbm(SO, SO, 16, 3, 262) * 0.4
    plank = np.clip(1.0 - np.minimum((xo * 6.0) % 1.0, 1.0 - ((xo * 6.0) % 1.0)) / 0.05, 0.0, 1.0)
    base_oak = np.stack([
        0.19 + 0.06 * (grain_o - 0.5),
        0.13 + 0.04 * (grain_o - 0.5),
        0.08 + 0.03 * (grain_o - 0.5),
    ], axis=-1) * (1.0 - plank[..., None] * 0.45)
    h_oak = 0.55 + 0.25 * grain_o - 0.45 * plank
    r_oak = 0.78 + 0.14 * grain_o + 0.06 * plank
    save_set("aged_oak", base_oak, h_oak, r_oak, norm_str=2.8, q=82)

    # 8. Cobalt-blue vertical "Musée d'art" banner with crisp vertical white typography
    SB_H, SB_W = 512, 128
    yb = np.arange(SB_H)[:, None] / float(SB_H)
    xb = np.arange(SB_W)[None, :] / float(SB_W)
    nb = _fbm(SB_H, SB_W, 8, 3, 291)
    fold = 0.94 + 0.06 * np.sin(xb * math.pi * 3.0)
    base_bn = np.stack([
        (0.065 + 0.025 * (nb - 0.5)) * fold,
        (0.225 + 0.040 * (nb - 0.5)) * fold,
        (0.515 + 0.050 * (nb - 0.5)) * fold,
    ], axis=-1)
    glyph_mask = np.zeros((SB_H, SB_W), dtype=np.float32)
    glyph_mask[(yb > 0.05) & (yb < 0.075) & (xb > 0.20) & (xb < 0.80)] = 0.78
    glyph_mask[(yb > 0.09) & (yb < 0.105) & (xb > 0.30) & (xb < 0.70)] = 0.55
    glyph_mask[(yb > 0.93) & (yb < 0.95) & (xb > 0.22) & (xb < 0.78)] = 0.72
    glyph_pats = [
        (0.84, 0.042, "M"), (0.78, 0.036, "u"), (0.72, 0.034, "s"), (0.66, 0.036, "e"), (0.60, 0.036, "e"),
        (0.50, 0.038, "d"), (0.44, 0.016, "ap"), (0.38, 0.036, "a"), (0.32, 0.032, "r"), (0.26, 0.034, "t"),
    ]
    for yc, hs, gtype in glyph_pats:
        y0g, y1g = yc - hs * 0.5, yc + hs * 0.5
        in_y = (yb >= y0g) & (yb <= y1g)
        u_g = (xb - 0.30) / 0.42
        v_g = (yb - y0g) / max(hs, 1e-4)
        in_box = in_y & (u_g >= 0.0) & (u_g <= 1.0)
        if gtype == "M":
            st = (v_g < 0.22) | (v_g > 0.78) | ((u_g < 0.28) & (v_g > 0.22)) | ((np.abs(v_g - 0.50) < 0.12) & (u_g < 0.65))
        elif gtype == "u":
            st = (v_g < 0.22) | (v_g > 0.78) | (u_g > 0.74)
        elif gtype == "s":
            st = (u_g < 0.24) | (u_g > 0.76) | (np.abs(u_g - 0.50) < 0.14) | ((v_g < 0.24) & (u_g > 0.45)) | ((v_g > 0.76) & (u_g < 0.55))
        elif gtype == "e":
            st = (u_g < 0.24) | (u_g > 0.76) | (np.abs(u_g - 0.50) < 0.14) | (v_g > 0.76)
        elif gtype == "d":
            st = (u_g > 0.74) | (v_g < 0.24) | (v_g > 0.76) | ((u_g < 0.26) & (v_g > 0.24))
        elif gtype == "ap":
            st = (u_g < 0.34) & (v_g > 0.30) & (v_g < 0.70)
        elif gtype == "a":
            st = (u_g < 0.24) | (u_g > 0.74) | (np.abs(u_g - 0.50) < 0.14) | (v_g < 0.24) | (v_g > 0.76)
        elif gtype == "r":
            st = (v_g > 0.74) | ((u_g < 0.26) & (v_g > 0.30))
        else:
            st = (np.abs(v_g - 0.50) < 0.14) | ((u_g > 0.22) & (u_g < 0.44))
        glyph_mask[in_box & st] = 0.84
    base_bn = base_bn * (1.0 - glyph_mask[..., None]) + np.array([0.86, 0.88, 0.90], dtype=np.float32) * glyph_mask[..., None]
    h_bn = 0.5 + 0.15 * nb
    r_bn = np.full((SB_H, SB_W), 0.86, dtype=np.float32)
    save_set("museum_banner", base_bn, h_bn, r_bn, norm_str=1.0, q=86)

    return out


def _make_pbr_mat(
    name: str,
    tex_set: dict[str, Path] | None = None,
    base_col=(0.5, 0.5, 0.5, 1.0),
    metallic: float = 0.0,
    roughness: float = 0.75,
    spec: float = 0.42,
) -> bpy.types.Material:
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
        "rubble": _make_pbr_mat("majorie_rubble_musee", t["valais_rubble_musee"], spec=0.18),
        "rubble_keep": _make_pbr_mat("majorie_rubble_keep", t["valais_rubble_keep"], spec=0.20),
        "rubble_turret": _make_pbr_mat("majorie_rubble_turret", t["valais_rubble_turret"], spec=0.18),
        "rubble_rampart": _make_pbr_mat("majorie_rubble_rampart", t["valais_rubble_rampart"], spec=0.15),
        "rubble_dark": _make_pbr_mat("majorie_rubble_dark", t["valais_rubble_dark"], spec=0.15),
        "cliff_rock": _make_pbr_mat("majorie_cliff_rock", t["valais_cliff_rock"], spec=0.12),
        "trim": _make_pbr_mat("majorie_limestone_trim", t["cut_limestone_trim"], spec=0.20),
        "slate": _make_pbr_mat("majorie_slate_roof", t["valais_slate_roof"], metallic=0.06, spec=0.48),
        "glass": _make_pbr_mat("majorie_window_glass", t["medieval_window_glass"], metallic=0.06, spec=0.55),
        "turf": _make_pbr_mat("majorie_courtyard_turf", t["courtyard_turf"], spec=0.06),
        "oak": _make_pbr_mat("majorie_aged_oak", t["aged_oak"], spec=0.24),
        "banner": _make_pbr_mat("majorie_museum_banner", t["museum_banner"], spec=0.14),
        "iron": _make_pbr_mat("majorie_forged_iron", base_col=(0.08, 0.09, 0.11, 1.0), metallic=0.35, roughness=0.68, spec=0.32),
        "shadow": _make_pbr_mat("majorie_shadow_recess", base_col=(0.018, 0.018, 0.020, 1.0), metallic=0.0, roughness=0.98, spec=0.0),
    }


# ---------------------------------------------------------------------------
# Clean BMesh Architectural Builder (box-projected world-scale UVs + vertex AO)
# ---------------------------------------------------------------------------
class MajorieBuilder:
    def __init__(self, mats: dict[str, bpy.types.Material]):
        self.mats = mats
        self.mat_keys = list(mats.keys())
        self.mat_idx = {k: i for i, k in enumerate(self.mat_keys)}
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        self.col_layer = self.bm.loops.layers.color.new("Col")

    def _add_face(
        self,
        pts_gltf: Sequence[Sequence[float]],
        mat_key: str,
        uv_scale: float = 4.0,
        vcol: tuple[float, float, float, float] = (1.0, 1.0, 1.0, 1.0),
        vcols: Sequence[tuple[float, float, float, float]] | None = None,
        explicit_uvs: Sequence[tuple[float, float]] | None = None,
        smooth: bool = False,
    ):
        verts = [self.bm.verts.new(g2b(p)) for p in pts_gltf]
        try:
            f = self.bm.faces.new(verts)
        except ValueError:
            return None
        f.material_index = self.mat_idx[mat_key]
        f.smooth = smooth

        if explicit_uvs is not None:
            for i, lp in enumerate(f.loops):
                lp[self.uv_layer].uv = explicit_uvs[i]
                lp[self.col_layer] = vcols[i] if vcols is not None else vcol
            return f

        p0, p1, p2 = Vector(pts_gltf[0]), Vector(pts_gltf[1]), Vector(pts_gltf[2])
        n = (p1 - p0).cross(p2 - p0)
        ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
        inv = 1.0 / max(uv_scale, 1e-4)
        for i, lp in enumerate(f.loops):
            p = pts_gltf[i]
            if ay >= ax and ay >= az:
                u, v = p[0] * inv, p[2] * inv
            elif ax >= az:
                u, v = p[2] * inv, p[1] * inv
            else:
                u, v = p[0] * inv, p[1] * inv
            lp[self.uv_layer].uv = (u, v)
            lp[self.col_layer] = vcols[i] if vcols is not None else vcol
        return f

    def _emit_oriented(self, pts: Sequence[Sequence[float]], ctr: Vector, mat_key: str, uv_scale: float = 4.2,
                       vcol=(1.0, 1.0, 1.0, 1.0), vcols=None, smooth: bool = False):
        vb = [g2b(p) for p in pts]
        n = (vb[1] - vb[0]).cross(vb[2] - vb[0])
        fc = sum(vb, Vector((0.0, 0.0, 0.0))) / len(vb)
        if n.dot(fc - g2b(ctr)) < 0.0:
            pts = list(reversed(pts))
            if vcols is not None:
                vcols = list(reversed(vcols))
        self._add_face(pts, mat_key, uv_scale=uv_scale, vcol=vcol, vcols=vcols, smooth=smooth)

    def add_oriented_box(
        self,
        cx: float,
        cz: float,
        y0: float,
        y1: float,
        u_dir: tuple[float, float],
        v_dir: tuple[float, float],
        u0: float,
        u1: float,
        v0: float,
        v1: float,
        mat_key: str,
        uv_scale: float = 4.5,
        vcol_bot: tuple[float, float, float, float] = (1.0, 1.0, 1.0, 1.0),
        vcol_top: tuple[float, float, float, float] = (1.0, 1.0, 1.0, 1.0),
        cap_bottom: bool = False,
    ):
        ux, uz = u_dir
        vx, vz = v_dir

        def pt(u: float, y: float, v: float):
            return (cx + u * ux + v * vx, y, cz + u * uz + v * vz)

        c000 = pt(u0, y0, v0)
        c100 = pt(u1, y0, v0)
        c101 = pt(u1, y0, v1)
        c001 = pt(u0, y0, v1)
        c010 = pt(u0, y1, v0)
        c110 = pt(u1, y1, v0)
        c111 = pt(u1, y1, v1)
        c011 = pt(u0, y1, v1)
        ctr = Vector(pt(0.5 * (u0 + u1), 0.5 * (y0 + y1), 0.5 * (v0 + v1)))

        faces = [
            ([c000, c100, c110, c010], [vcol_bot, vcol_bot, vcol_top, vcol_top]),
            ([c101, c001, c011, c111], [vcol_bot, vcol_bot, vcol_top, vcol_top]),
            ([c001, c000, c010, c011], [vcol_bot, vcol_bot, vcol_top, vcol_top]),
            ([c100, c101, c111, c110], [vcol_bot, vcol_bot, vcol_top, vcol_top]),
            ([c010, c110, c111, c011], [vcol_top, vcol_top, vcol_top, vcol_top]),
        ]
        if cap_bottom:
            faces.append(([c001, c101, c100, c000], [vcol_bot, vcol_bot, vcol_bot, vcol_bot]))

        for pts, vcs in faces:
            self._emit_oriented(pts, ctr, mat_key, uv_scale=uv_scale, vcols=vcs)

    def add_asymmetric_pitched_roof(
        self,
        cx: float,
        cz: float,
        y_eave_v0: float,
        y_eave_v1: float,
        y_ridge: float,
        v_ridge: float,
        u_dir: tuple[float, float],
        v_dir: tuple[float, float],
        u0: float,
        u1: float,
        v0: float,
        v1: float,
        overhang_v: float = 0.30,
        overhang_u: float = 0.0,
        mat_roof: str = "slate",
        mat_gable: str = "rubble",
        cap_u0: bool = True,
        cap_u1: bool = True,
        ridge_cap: bool = True,
    ):
        """Pitched roof with ridge along u_dir at arbitrary v_ridge and independent eave heights."""
        ux, uz = u_dir
        vx, vz = v_dir

        def pt(u: float, y: float, v: float):
            return (cx + u * ux + v * vx, y, cz + u * uz + v * vz)

        span0 = max(v_ridge - v0, 0.2)
        span1 = max(v1 - v_ridge, 0.2)
        ye0_ov = y_eave_v0 - overhang_v * (y_ridge - y_eave_v0) / span0
        ye1_ov = y_eave_v1 - overhang_v * (y_ridge - y_eave_v1) / span1

        eu0 = u0 - overhang_u
        eu1 = u1 + overhang_u
        ev0 = v0 - overhang_v
        ev1 = v1 + overhang_v
        ctr = Vector(pt(0.5 * (u0 + u1), min(y_eave_v0, y_eave_v1) + 0.25 * (y_ridge - min(y_eave_v0, y_eave_v1)), v_ridge))
        thick = 0.16

        # -v slope (top + soffit + fascia)
        self._emit_oriented([pt(eu0, ye0_ov, ev0), pt(eu1, ye0_ov, ev0), pt(eu1, y_ridge, v_ridge), pt(eu0, y_ridge, v_ridge)], ctr, mat_roof, 4.0)
        self._emit_oriented([pt(eu0, ye0_ov - thick, ev0), pt(eu0, y_ridge - thick, v_ridge), pt(eu1, y_ridge - thick, v_ridge), pt(eu1, ye0_ov - thick, ev0)], ctr, mat_roof, 4.0, (0.65, 0.65, 0.65, 1.0))
        self._emit_oriented([pt(eu0, ye0_ov - thick, ev0), pt(eu1, ye0_ov - thick, ev0), pt(eu1, ye0_ov, ev0), pt(eu0, ye0_ov, ev0)], ctr, mat_roof, 3.0, (0.72, 0.72, 0.72, 1.0))

        # +v slope (top + soffit + fascia)
        self._emit_oriented([pt(eu1, ye1_ov, ev1), pt(eu0, ye1_ov, ev1), pt(eu0, y_ridge, v_ridge), pt(eu1, y_ridge, v_ridge)], ctr, mat_roof, 4.0)
        self._emit_oriented([pt(eu1, ye1_ov - thick, ev1), pt(eu1, y_ridge - thick, v_ridge), pt(eu0, y_ridge - thick, v_ridge), pt(eu0, ye1_ov - thick, ev1)], ctr, mat_roof, 4.0, (0.65, 0.65, 0.65, 1.0))
        self._emit_oriented([pt(eu1, ye1_ov - thick, ev1), pt(eu0, ye1_ov - thick, ev1), pt(eu0, ye1_ov, ev1), pt(eu1, ye1_ov, ev1)], ctr, mat_roof, 3.0, (0.72, 0.72, 0.72, 1.0))

        # Gable end walls (clean 3-vert triangle when eaves match, 4/5-vert when asymmetric)
        y_min_e = min(y_eave_v0, y_eave_v1)
        if abs(y_eave_v0 - y_eave_v1) < 1e-3:
            if cap_u0:
                self._emit_oriented([pt(u0, y_eave_v0, v0), pt(u0, y_eave_v1, v1), pt(u0, y_ridge, v_ridge)], ctr, mat_gable, 4.5, (0.94, 0.94, 0.93, 1.0))
            if cap_u1:
                self._emit_oriented([pt(u1, y_eave_v1, v1), pt(u1, y_eave_v0, v0), pt(u1, y_ridge, v_ridge)], ctr, mat_gable, 4.5, (0.94, 0.94, 0.93, 1.0))
        else:
            if cap_u0:
                pts0 = [pt(u0, y_min_e, v0), pt(u0, y_min_e, v1)]
                if y_eave_v1 > y_min_e + 1e-3:
                    pts0.append(pt(u0, y_eave_v1, v1))
                pts0.append(pt(u0, y_ridge, v_ridge))
                if y_eave_v0 > y_min_e + 1e-3:
                    pts0.append(pt(u0, y_eave_v0, v0))
                self._emit_oriented(pts0, ctr, mat_gable, 4.5, (0.94, 0.94, 0.93, 1.0))
            if cap_u1:
                pts1 = [pt(u1, y_min_e, v1), pt(u1, y_min_e, v0)]
                if y_eave_v0 > y_min_e + 1e-3:
                    pts1.append(pt(u1, y_eave_v0, v0))
                pts1.append(pt(u1, y_ridge, v_ridge))
                if y_eave_v1 > y_min_e + 1e-3:
                    pts1.append(pt(u1, y_eave_v1, v1))
                self._emit_oriented(pts1, ctr, mat_gable, 4.5, (0.94, 0.94, 0.93, 1.0))

        if ridge_cap:
            self.add_oriented_box(
                cx, cz, y_ridge - 0.04, y_ridge + 0.14,
                u_dir, v_dir, eu0, eu1, v_ridge - 0.13, v_ridge + 0.13,
                "trim", uv_scale=2.5, vcol_bot=(0.72, 0.72, 0.70, 1.0), vcol_top=(0.82, 0.81, 0.78, 1.0),
            )

    def add_shed_roof_volume(
        self,
        cx: float,
        cz: float,
        y_bot: float,
        y_top_u0: float,
        y_top_u1: float,
        u_dir: tuple[float, float],
        v_dir: tuple[float, float],
        u0: float,
        u1: float,
        v0: float,
        v1: float,
        mat_wall: str = "rubble_turret",
        mat_roof: str = "slate",
        overhang: float = 0.25,
    ):
        """Rectangular stone volume with a single-pitch shed roof sloping along u from y_top_u0 to y_top_u1."""
        ux, uz = u_dir
        vx, vz = v_dir

        def pt(u: float, y: float, v: float):
            return (cx + u * ux + v * vx, y, cz + u * uz + v * vz)

        ctr = Vector(pt(0.5 * (u0 + u1), 0.5 * (y_bot + min(y_top_u0, y_top_u1)), 0.5 * (v0 + v1)))
        # 4 sloped walls
        vc_b = (0.76, 0.75, 0.73, 1.0)
        vc_t = (0.96, 0.95, 0.93, 1.0)
        self._emit_oriented([pt(u0, y_bot, v0), pt(u1, y_bot, v0), pt(u1, y_top_u1, v0), pt(u0, y_top_u0, v0)], ctr, mat_wall, 4.4, vcols=[vc_b, vc_b, vc_t, vc_t])
        self._emit_oriented([pt(u1, y_bot, v1), pt(u0, y_bot, v1), pt(u0, y_top_u0, v1), pt(u1, y_top_u1, v1)], ctr, mat_wall, 4.4, vcols=[vc_b, vc_b, vc_t, vc_t])
        self._emit_oriented([pt(u0, y_bot, v1), pt(u0, y_bot, v0), pt(u0, y_top_u0, v0), pt(u0, y_top_u0, v1)], ctr, mat_wall, 4.4, vcols=[vc_b, vc_b, vc_t, vc_t])
        self._emit_oriented([pt(u1, y_bot, v0), pt(u1, y_bot, v1), pt(u1, y_top_u1, v1), pt(u1, y_top_u1, v0)], ctr, mat_wall, 4.4, vcols=[vc_b, vc_b, vc_t, vc_t])

        # Sloped slate slab with slight overhang
        span = max(u1 - u0, 0.2)
        slope = (y_top_u1 - y_top_u0) / span
        eu0, eu1 = u0 - overhang * 0.5, u1 + overhang
        ev0, ev1 = v0 - overhang, v1 + overhang
        y0_r = y_top_u0 + slope * (eu0 - u0) + 0.16
        y1_r = y_top_u0 + slope * (eu1 - u0) + 0.16
        th = 0.18
        self._emit_oriented([pt(eu0, y0_r, ev0), pt(eu1, y1_r, ev0), pt(eu1, y1_r, ev1), pt(eu0, y0_r, ev1)], ctr, mat_roof, 4.0)
        self._emit_oriented([pt(eu1, y1_r - th, ev0), pt(eu1, y1_r - th, ev1), pt(eu1, y1_r, ev1), pt(eu1, y1_r, ev0)], ctr, mat_roof, 3.0, (0.72, 0.72, 0.72, 1.0))
        self._emit_oriented([pt(eu0, y0_r - th, ev0), pt(eu1, y1_r - th, ev0), pt(eu1, y1_r, ev0), pt(eu0, y0_r, ev0)], ctr, mat_roof, 3.0, (0.72, 0.72, 0.72, 1.0))
        self._emit_oriented([pt(eu1, y1_r - th, ev1), pt(eu0, y0_r - th, ev1), pt(eu0, y0_r, ev1), pt(eu1, y1_r, ev1)], ctr, mat_roof, 3.0, (0.72, 0.72, 0.72, 1.0))

    def add_crow_stepped_gable(
        self,
        cx: float,
        cz: float,
        y_eave_v0: float,
        y_eave_v1: float,
        y_ridge: float,
        v_ridge: float,
        u_dir: tuple[float, float],
        v_dir: tuple[float, float],
        u_face: float,
        v0: float,
        v1: float,
        n_steps: int = 5,
        thickness: float = 0.56,
        proud_h: float = 0.72,
        outward_sign: float = 1.0,
        mat_wall: str = "rubble_keep",
    ):
        """Authentic Valais crow-stepped gable (pignon à redents) supporting symmetric or asymmetric ridges."""
        if outward_sign >= 0.0:
            ua, ub = u_face - thickness * 0.65, u_face + thickness * 0.35
        else:
            ua, ub = u_face - thickness * 0.35, u_face + thickness * 0.65

        # Left side (v0 -> v_ridge) and right side (v_ridge -> v1)
        for side_v0, side_v1, y_e in ((v0, v_ridge, y_eave_v0), (v1, v_ridge, y_eave_v1)):
            span = abs(side_v1 - side_v0)
            sgn = 1.0 if side_v1 > side_v0 else -1.0
            step_w = span / float(n_steps + 0.5)
            for i in range(n_steps):
                frac_hi = (i + 1) / float(n_steps + 0.5)
                y_step_top = y_e + (y_ridge - y_e) * frac_hi + proud_h
                va = side_v0 + sgn * i * step_w
                vb = side_v0 + sgn * (i + 1) * step_w
                lo_v, hi_v = min(va, vb), max(va, vb)
                self.add_oriented_box(
                    cx, cz, y_e - 0.35, y_step_top,
                    u_dir, v_dir, ua, ub, lo_v - 0.02, hi_v + 0.02,
                    mat_wall, uv_scale=4.2,
                    vcol_bot=(0.82, 0.81, 0.79, 1.0), vcol_top=(0.94, 0.93, 0.90, 1.0),
                )
                self.add_oriented_box(
                    cx, cz, y_step_top, y_step_top + 0.12,
                    u_dir, v_dir, ua - 0.05, ub + 0.05, lo_v - 0.04, hi_v + 0.04,
                    "trim", uv_scale=2.2,
                    vcol_bot=(0.80, 0.79, 0.76, 1.0), vcol_top=(0.90, 0.89, 0.86, 1.0),
                )

        # Apex merlon
        apex_hw = 0.42
        y_apex = y_ridge + proud_h + 0.20
        y_e_min = min(y_eave_v0, y_eave_v1)
        self.add_oriented_box(
            cx, cz, y_e_min - 0.2, y_apex,
            u_dir, v_dir, ua, ub, v_ridge - apex_hw, v_ridge + apex_hw,
            mat_wall, uv_scale=4.2,
            vcol_bot=(0.84, 0.83, 0.81, 1.0), vcol_top=(0.95, 0.94, 0.91, 1.0),
        )
        self.add_oriented_box(
            cx, cz, y_apex, y_apex + 0.14,
            u_dir, v_dir, ua - 0.06, ub + 0.06, v_ridge - apex_hw - 0.05, v_ridge + apex_hw + 0.05,
            "trim", uv_scale=2.2,
            vcol_bot=(0.84, 0.83, 0.80, 1.0), vcol_top=(0.94, 0.93, 0.90, 1.0),
        )

    def add_d_shaped_stair_turret(
        self,
        cx: float,
        cz: float,
        u_dir: tuple[float, float],
        v_dir: tuple[float, float],
        u_round_edge: float,
        u_flat_edge: float,
        v_attach: float,
        v_front: float,
        y_bot: float,
        y_roof_hi: float,
        y_roof_lo: float,
        mat_wall: str = "rubble_turret",
        segs: int = 12,
    ):
        """Authentic D-shaped medieval stair turret of Vidomnat Keep (rounded on -u/+v, flat on +u,
        sloped D-shaped Valais slate shed roof descending along +v from y_roof_hi to y_roof_lo)."""
        ux, uz = u_dir
        vx, vz = v_dir

        def pt(u: float, y: float, v: float):
            return (cx + u * ux + v * vx, y, cz + u * uz + v * vz)

        # Build 2D D-shaped perimeter in (u, v):
        # Back wall at v = v_attach from u_flat_edge -> u_round_edge
        # Semicircular/D arc from (u_round_edge, v_attach) bulging to (u_round_edge, v_front) and curving to (u_flat_edge, v_front)
        # Let's make a clean D-shape matching majorie_burgenwelt.jpg:
        # Rounded cylinder center on the left/SW side (u_c = u_round_edge + r, v_c = v_attach + r_v)
        # extending straight to u_flat_edge on the NE side!
        width_u = u_flat_edge - u_round_edge
        depth_v = v_front - v_attach
        r = min(width_u * 0.48, depth_v * 0.95)
        u_arc_c = u_round_edge + r
        v_arc_c = v_front - r

        poly_uv: list[tuple[float, float]] = [
            (u_flat_edge, v_attach),
            (u_round_edge, v_attach),
        ]
        # Straight short leg on -u from v_attach to v_arc_c (if depth_v > r)
        if v_arc_c > v_attach + 0.15:
            poly_uv.append((u_round_edge, v_arc_c))
        # Quarter-circle + front curve from angle pi (left) -> pi/2 (front) -> 0.15*pi (meeting flat NE wall)
        for i in range(segs + 1):
            ang = math.pi - (0.5 * math.pi) * (i / float(segs))
            poly_uv.append((u_arc_c + r * math.cos(ang), v_arc_c + r * math.sin(ang)))
        # Front straight segment to NE corner (with subtle bevel)
        poly_uv.append((u_flat_edge, v_front - 0.15))

        def roof_y(v: float) -> float:
            t = max(0.0, min(1.0, (v - v_attach) / max(depth_v, 0.2)))
            return y_roof_hi + (y_roof_lo - y_roof_hi) * t

        u_mid = 0.5 * (u_round_edge + u_flat_edge)
        v_mid = 0.5 * (v_attach + v_front)
        ctr = Vector(pt(u_mid, 0.5 * (y_bot + y_roof_lo), v_mid))

        n = len(poly_uv)
        for i in range(n):
            j = (i + 1) % n
            u0p, v0p = poly_uv[i]
            u1p, v1p = poly_uv[j]
            quad = [
                pt(u0p, y_bot, v0p),
                pt(u1p, y_bot, v1p),
                pt(u1p, roof_y(v1p), v1p),
                pt(u0p, roof_y(v0p), v0p),
            ]
            # Smooth shading on the curved segments
            is_curve = (i >= 2 and i < n - 2)
            self._emit_oriented(
                quad, ctr, mat_wall, uv_scale=4.3,
                vcols=[(0.74, 0.73, 0.71, 1.0), (0.74, 0.73, 0.71, 1.0), (0.96, 0.95, 0.93, 1.0), (0.96, 0.95, 0.93, 1.0)],
                smooth=is_curve,
            )

        # Sloped D-shaped Valais slate shed roof cap (with 0.24m eave overhang)
        ov = 0.24
        roof_uv = []
        for up, vp in poly_uv:
            du = up - u_mid
            dv = vp - v_mid
            dlen = math.hypot(du, dv) + 1e-6
            # Don't overhang back into the Keep wall
            scale_v = 0.0 if abs(vp - v_attach) < 0.05 else ov * (dv / dlen)
            scale_u = ov * (du / dlen)
            roof_uv.append((up + scale_u, vp + scale_v))

        c_top = pt(u_mid, roof_y(v_mid) + 0.16, v_mid)
        for i in range(n):
            j = (i + 1) % n
            u0r, v0r = roof_uv[i]
            u1r, v1r = roof_uv[j]
            p0t = pt(u0r, roof_y(v0r) + 0.16, v0r)
            p1t = pt(u1r, roof_y(v1r) + 0.16, v1r)
            p0b = pt(u0r, roof_y(v0r) - 0.04, v0r)
            p1b = pt(u1r, roof_y(v1r) - 0.04, v1r)
            tri = [c_top, p0t, p1t]
            vb = [g2b(p) for p in tri]
            if (vb[1] - vb[0]).cross(vb[2] - vb[0]).z < 0.0:
                tri = [c_top, p1t, p0t]
            self._add_face(tri, "slate", uv_scale=3.8)
            self._emit_oriented([p0b, p1b, p1t, p0t], ctr, "slate", uv_scale=3.0, vcol=(0.70, 0.70, 0.72, 1.0))

    def add_recessed_window(
        self,
        cx: float,
        cz: float,
        u_dir: tuple[float, float],
        v_dir: tuple[float, float],
        u_pos: float,
        v_pos: float,
        y_sill: float,
        w: float,
        h: float,
        out_axis: str = "+v",
        mullion: bool = False,
        transom: bool = False,
        arched: bool = False,
        reveal: float = 0.34,
    ):
        if out_axis == "+v":
            w_dir, n_dir = u_dir, v_dir
        elif out_axis == "-v":
            w_dir, n_dir = (-u_dir[0], -u_dir[1]), (-v_dir[0], -v_dir[1])
        elif out_axis == "+u":
            w_dir, n_dir = (-v_dir[0], -v_dir[1]), u_dir
        else:
            w_dir, n_dir = v_dir, (-u_dir[0], -u_dir[1])

        wx = cx + u_pos * u_dir[0] + v_pos * v_dir[0]
        wz = cz + u_pos * u_dir[1] + v_pos * v_dir[1]
        hw = 0.5 * w
        jamb = 0.14
        rev_d = max(reveal, 0.34)

        # Bold projecting chamfered stone sill with deep drip shadow underneath
        self.add_oriented_box(
            wx, wz, y_sill - 0.16, y_sill + 0.03,
            w_dir, n_dir, -hw - jamb - 0.08, hw + jamb + 0.08, -0.04, rev_d + 0.14,
            "trim", uv_scale=2.2, vcol_bot=(0.54, 0.53, 0.51, 1.0), vcol_top=(0.82, 0.81, 0.78, 1.0),
        )
        # Outer dressed-stone jamb surrounds + deeply shadowed inner carved stone reveals
        for sgn in (-1.0, 1.0):
            ja = sgn * hw if sgn > 0 else sgn * (hw + jamb)
            jb = sgn * (hw + jamb) if sgn > 0 else sgn * hw
            self.add_oriented_box(
                wx, wz, y_sill + 0.02, y_sill + h,
                w_dir, n_dir, ja, jb, -0.02, rev_d * 0.92,
                "trim", uv_scale=2.4, vcol_bot=(0.66, 0.65, 0.63, 1.0), vcol_top=(0.80, 0.79, 0.77, 1.0),
            )
            # Dark inner carved reveal cheek stepping back into the window opening
            ia = sgn * (hw - 0.06) if sgn > 0 else sgn * (hw + 0.01)
            ib = sgn * (hw + 0.01) if sgn > 0 else sgn * (hw - 0.06)
            self.add_oriented_box(
                wx, wz, y_sill + 0.02, y_sill + h - 0.02,
                w_dir, n_dir, ia, ib, 0.02, rev_d * 0.72,
                "rubble_dark", uv_scale=2.2, vcol_bot=(0.34, 0.33, 0.32, 1.0), vcol_top=(0.44, 0.43, 0.42, 1.0),
            )
        # Deeply shadowed inner lintel soffit + proud dressed stone header lintel
        self.add_oriented_box(
            wx, wz, y_sill + h - 0.08, y_sill + h + 0.01,
            w_dir, n_dir, -hw + 0.01, hw - 0.01, 0.02, rev_d * 0.78,
            "rubble_dark", uv_scale=2.0, vcol_bot=(0.24, 0.23, 0.23, 1.0), vcol_top=(0.36, 0.35, 0.34, 1.0),
        )
        self.add_oriented_box(
            wx, wz, y_sill + h, y_sill + h + 0.20,
            w_dir, n_dir, -hw - jamb - 0.05, hw + jamb + 0.05, -0.02, rev_d + 0.05,
            "trim", uv_scale=2.2, vcol_bot=(0.56, 0.55, 0.53, 1.0), vcol_top=(0.78, 0.77, 0.75, 1.0),
        )
        if arched:
            self.add_oriented_box(
                wx, wz, y_sill + h + 0.20, y_sill + h + 0.38,
                w_dir, n_dir, -hw * 0.75, hw * 0.75, -0.02, rev_d + 0.06,
                "trim", uv_scale=2.2,
            )

        self.add_oriented_box(
            wx, wz, y_sill + 0.01, y_sill + h - 0.01,
            w_dir, n_dir, -hw + 0.005, hw - 0.005, 0.01, 0.05,
            "shadow", uv_scale=1.0,
        )

        def _wpt(su: float, sy: float, sn: float):
            return (wx + su * w_dir[0] + sn * n_dir[0], sy, wz + su * w_dir[1] + sn * n_dir[1])

        g_pts = [
            _wpt(-hw + 0.05, y_sill + 0.03, 0.065),
            _wpt(hw - 0.05, y_sill + 0.03, 0.065),
            _wpt(hw - 0.05, y_sill + h - 0.06, 0.065),
            _wpt(-hw + 0.05, y_sill + h - 0.06, 0.065),
        ]
        g_uvs = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
        g_vcs = [
            (0.84, 0.84, 0.86, 1.0), (0.84, 0.84, 0.86, 1.0),
            (0.46, 0.46, 0.50, 1.0), (0.46, 0.46, 0.50, 1.0),
        ]
        vb_g = [g2b(p) for p in g_pts]
        if (vb_g[1] - vb_g[0]).cross(vb_g[2] - vb_g[0]).dot(g2b((n_dir[0], 0.0, n_dir[1]))) < 0.0:
            g_pts = list(reversed(g_pts))
            g_uvs = list(reversed(g_uvs))
            g_vcs = list(reversed(g_vcs))
        self._add_face(g_pts, "glass", explicit_uvs=g_uvs, vcols=g_vcs)

        if mullion:
            self.add_oriented_box(
                wx, wz, y_sill + 0.02, y_sill + h - 0.02,
                w_dir, n_dir, -0.065, 0.065, 0.06, rev_d * 0.68,
                "trim", uv_scale=2.0, vcol_bot=(0.64, 0.63, 0.61, 1.0), vcol_top=(0.80, 0.79, 0.76, 1.0),
            )
        if transom:
            yt = y_sill + h * 0.60
            self.add_oriented_box(
                wx, wz, yt - 0.055, yt + 0.055,
                w_dir, n_dir, -hw, hw, 0.06, rev_d * 0.68,
                "trim", uv_scale=2.0, vcol_bot=(0.64, 0.63, 0.61, 1.0), vcol_top=(0.80, 0.79, 0.76, 1.0),
            )

    def add_arched_portal(
        self,
        cx: float,
        cz: float,
        u_dir: tuple[float, float],
        v_dir: tuple[float, float],
        u_pos: float,
        v_pos: float,
        y_base: float,
        w: float,
        h: float,
        out_axis: str = "+v",
        depth: float = 0.70,
        has_oak_door: bool = True,
    ):
        if out_axis == "+v":
            w_dir, n_dir = u_dir, v_dir
        elif out_axis == "-v":
            w_dir, n_dir = (-u_dir[0], -u_dir[1]), (-v_dir[0], -v_dir[1])
        elif out_axis == "+u":
            w_dir, n_dir = (-v_dir[0], -v_dir[1]), u_dir
        else:
            w_dir, n_dir = v_dir, (-u_dir[0], -u_dir[1])

        wx = cx + u_pos * u_dir[0] + v_pos * v_dir[0]
        wz = cz + u_pos * u_dir[1] + v_pos * v_dir[1]
        hw = 0.5 * w
        r = hw
        y_spring = y_base + max(0.5, h - r)
        jamb_w = 0.24

        for sgn in (-1.0, 1.0):
            ja = sgn * hw if sgn > 0 else sgn * (hw + jamb_w)
            jb = sgn * (hw + jamb_w) if sgn > 0 else sgn * hw
            self.add_oriented_box(
                wx, wz, y_base - 0.3, y_spring + 0.05,
                w_dir, n_dir, ja, jb, -0.05, depth * 0.45,
                "rubble_turret", uv_scale=3.2, vcol_bot=(0.66, 0.65, 0.64, 1.0), vcol_top=(0.80, 0.79, 0.78, 1.0),
            )

        segs = 12
        for i in range(segs):
            a0 = math.pi * i / segs
            a1 = math.pi * (i + 1) / segs
            am = 0.5 * (a0 + a1)
            ca, sa = math.cos(am), math.sin(am)
            seg_len = (a1 - a0) * (r + jamb_w * 0.5) * 1.15
            px_w = -ca * (r + jamb_w * 0.5)
            py_w = y_spring + sa * (r + jamb_w * 0.5)
            self.add_oriented_box(
                wx, wz, py_w - 0.16, py_w + 0.16,
                w_dir, n_dir, px_w - seg_len * 0.52, px_w + seg_len * 0.52, -0.04, depth * 0.48,
                "rubble_turret", uv_scale=3.0,
                vcol_bot=(0.68, 0.67, 0.65, 1.0), vcol_top=(0.82, 0.81, 0.79, 1.0),
            )

        back_mat = "oak" if has_oak_door else "shadow"
        self.add_oriented_box(
            wx, wz, y_base - 0.1, y_spring + r * 0.88,
            w_dir, n_dir, -hw + 0.02, hw - 0.02, 0.02, 0.12,
            back_mat, uv_scale=2.6, vcol_bot=(0.68, 0.66, 0.64, 1.0), vcol_top=(0.84, 0.82, 0.80, 1.0),
        )

    def add_cylinder_bastion(
        self,
        cx: float,
        cz: float,
        y0: float,
        y1: float,
        r_bot: float,
        r_top: float,
        segs: int = 16,
        mat_key: str = "rubble_rampart",
        uv_scale: float = 4.4,
    ):
        rings_b = []
        rings_t = []
        for i in range(segs):
            a = 2.0 * math.pi * i / segs
            ca, sa = math.cos(a), math.sin(a)
            rings_b.append((cx + r_bot * ca, y0, cz + r_bot * sa))
            rings_t.append((cx + r_top * ca, y1, cz + r_top * sa))

        ctr = Vector((cx, 0.5 * (y0 + y1), cz))
        for i in range(segs):
            j = (i + 1) % segs
            self._emit_oriented(
                [rings_b[i], rings_b[j], rings_t[j], rings_t[i]], ctr, mat_key, uv_scale=uv_scale,
                vcols=[(0.66, 0.65, 0.63, 1.0), (0.66, 0.65, 0.63, 1.0), (0.94, 0.93, 0.91, 1.0), (0.94, 0.93, 0.91, 1.0)],
                smooth=True,
            )
        # Replace flat olive-green turf cap with authentic weathered rubble-stone parapet rim + recessed Valais slate/stone deck!
        r_in = max(0.5, r_top - 0.44)
        y_deck = y1 - 0.10
        y_par = y1 + 0.54
        y_cop = y1 + 0.64
        r_cop_out = r_top + 0.06
        r_cop_in = r_in - 0.04

        ring_par_out_b = [(cx + r_top * math.cos(2.0 * math.pi * i / segs), y_deck, cz + r_top * math.sin(2.0 * math.pi * i / segs)) for i in range(segs)]
        ring_par_out_t = [(cx + r_top * math.cos(2.0 * math.pi * i / segs), y_par, cz + r_top * math.sin(2.0 * math.pi * i / segs)) for i in range(segs)]
        ring_par_in_b = [(cx + r_in * math.cos(2.0 * math.pi * i / segs), y_deck, cz + r_in * math.sin(2.0 * math.pi * i / segs)) for i in range(segs)]
        ring_par_in_t = [(cx + r_in * math.cos(2.0 * math.pi * i / segs), y_par, cz + r_in * math.sin(2.0 * math.pi * i / segs)) for i in range(segs)]
        ring_cop_out_b = [(cx + r_cop_out * math.cos(2.0 * math.pi * i / segs), y_par, cz + r_cop_out * math.sin(2.0 * math.pi * i / segs)) for i in range(segs)]
        ring_cop_out_t = [(cx + r_cop_out * math.cos(2.0 * math.pi * i / segs), y_cop, cz + r_cop_out * math.sin(2.0 * math.pi * i / segs)) for i in range(segs)]
        ring_cop_in_b = [(cx + r_cop_in * math.cos(2.0 * math.pi * i / segs), y_par, cz + r_cop_in * math.sin(2.0 * math.pi * i / segs)) for i in range(segs)]
        ring_cop_in_t = [(cx + r_cop_in * math.cos(2.0 * math.pi * i / segs), y_cop, cz + r_cop_in * math.sin(2.0 * math.pi * i / segs)) for i in range(segs)]

        ctr_par = Vector((cx, 0.5 * (y_deck + y_par), cz))
        for i in range(segs):
            j = (i + 1) % segs
            # Outer weathered rubble parapet wall
            self._emit_oriented(
                [ring_par_out_b[i], ring_par_out_b[j], ring_par_out_t[j], ring_par_out_t[i]], ctr_par, mat_key, uv_scale=3.8,
                vcols=[(0.82, 0.81, 0.79, 1.0), (0.82, 0.81, 0.79, 1.0), (0.94, 0.93, 0.91, 1.0), (0.94, 0.93, 0.91, 1.0)],
                smooth=True,
            )
            # Inner shadowed rubble parapet wall (faces inward toward ctr_par)
            q_in = [ring_par_in_b[j], ring_par_in_b[i], ring_par_in_t[i], ring_par_in_t[j]]
            vb_in = [g2b(p) for p in q_in]
            n_in = (vb_in[1] - vb_in[0]).cross(vb_in[2] - vb_in[0])
            if n_in.dot(g2b(ctr_par) - vb_in[0]) < 0.0:
                q_in = list(reversed(q_in))
            self._add_face(q_in, "rubble_dark", uv_scale=3.6, vcol=(0.64, 0.63, 0.61, 1.0), smooth=True)
            # Weathered dark-slate/limestone coping cap ring on top of parapet
            self._emit_oriented(
                [ring_cop_out_b[i], ring_cop_out_b[j], ring_cop_out_t[j], ring_cop_out_t[i]], ctr_par, "slate", uv_scale=2.8,
                vcol=(0.76, 0.75, 0.74, 1.0), smooth=False,
            )
            top_cop = [ring_cop_in_t[i], ring_cop_out_t[i], ring_cop_out_t[j], ring_cop_in_t[j]]
            vb_tc = [g2b(p) for p in top_cop]
            if (vb_tc[1] - vb_tc[0]).cross(vb_tc[2] - vb_tc[0]).z < 0.0:
                top_cop = list(reversed(top_cop))
            self._add_face(top_cop, "slate", uv_scale=3.0, vcol=(0.82, 0.81, 0.80, 1.0))

        # Recessed weathered Valais slate/stone interior bastion deck
        c_deck = (cx, y_deck, cz)
        for i in range(segs):
            j = (i + 1) % segs
            tri = [c_deck, ring_par_in_b[i], ring_par_in_b[j]]
            vb = [g2b(p) for p in tri]
            if (vb[1] - vb[0]).cross(vb[2] - vb[0]).z < 0.0:
                tri = [c_deck, ring_par_in_b[j], ring_par_in_b[i]]
            self._add_face(tri, "slate", uv_scale=3.4, vcols=[(0.74, 0.73, 0.71, 1.0), (0.56, 0.55, 0.54, 1.0), (0.56, 0.55, 0.54, 1.0)])

    def add_chimney(self, cx: float, cz: float, y0: float, y1: float, w: float = 0.95, d: float = 0.72):
        self.add_oriented_box(cx, cz, y0, y1, (1.0, 0.0), (0.0, 1.0), -0.5 * w, 0.5 * w, -0.5 * d, 0.5 * d, "rubble_keep", 3.0)
        self.add_oriented_box(cx, cz, y1, y1 + 0.14, (1.0, 0.0), (0.0, 1.0), -0.5 * w - 0.08, 0.5 * w + 0.08, -0.5 * d - 0.08, 0.5 * d + 0.08, "trim", 2.0)

    def add_terrace_wall(
        self,
        p0_w: tuple[float, float],
        p1_w: tuple[float, float],
        y_bot_w: float,
        y_top_w: float,
        thickness: float = 0.85,
        crenellated: bool = False,
        batter: float = 0.45,
        loopholes: int = 0,
    ):
        """Low rough dry-laid Valais rubble garden terrace wall with optional small merlons or wall slits."""
        x0, z0 = p0_w[0] - ANCHOR_X, p0_w[1] - ANCHOR_Z
        x1, z1 = p1_w[0] - ANCHOR_X, p1_w[1] - ANCHOR_Z
        dx, dz = x1 - x0, z1 - z0
        length = math.hypot(dx, dz)
        if length < 0.2:
            return
        u_dir = (dx / length, dz / length)
        v_dir = (-dz / length, dx / length)
        cx, cz = 0.5 * (x0 + x1), 0.5 * (z0 + z1)
        yb = y_bot_w - ANCHOR_Y
        yt = y_top_w - ANCHOR_Y
        y_mid = min(yb + 7.5, yt - 1.5)

        self.add_oriented_box(
            cx, cz, yb, y_mid, u_dir, v_dir,
            -0.5 * length - 0.10, 0.5 * length + 0.10, -0.5 * thickness - batter * 0.4, 0.5 * thickness + batter * 0.4,
            "rubble_dark", uv_scale=4.6,
            vcol_bot=(0.56, 0.55, 0.53, 1.0), vcol_top=(0.82, 0.81, 0.79, 1.0),
        )
        self.add_oriented_box(
            cx, cz, y_mid, yt, u_dir, v_dir,
            -0.5 * length - 0.10, 0.5 * length + 0.10, -0.5 * thickness, 0.5 * thickness,
            "rubble_rampart", uv_scale=4.4,
            vcol_bot=(0.82, 0.81, 0.79, 1.0), vcol_top=(0.94, 0.93, 0.91, 1.0),
        )
        # Subtle weathered stone cap along top
        self.add_oriented_box(
            cx, cz, yt, yt + 0.08, u_dir, v_dir,
            -0.5 * length - 0.10, 0.5 * length + 0.10, -0.5 * thickness - 0.04, 0.5 * thickness + 0.04,
            "trim", uv_scale=2.4, vcol_bot=(0.76, 0.75, 0.73, 1.0), vcol_top=(0.86, 0.85, 0.83, 1.0),
        )

        if crenellated:
            # Low, authentic Valais garden-terrace crenellations (~0.52m high, matching majorie_burgenwelt.jpg!)
            merlon_w = 0.82
            gap_w = 0.62
            pitch = merlon_w + gap_w
            n_m = max(2, int(length / pitch))
            span = (n_m - 1) * pitch + merlon_w
            u_start = -0.5 * span
            for i in range(n_m):
                ua = u_start + i * pitch
                ub = ua + merlon_w
                self.add_oriented_box(
                    cx, cz, yt + 0.06, yt + 0.54,
                    u_dir, v_dir, ua, ub, -0.5 * thickness * 0.78, 0.5 * thickness * 0.78,
                    "rubble_rampart", uv_scale=3.8,
                    vcol_bot=(0.84, 0.83, 0.81, 1.0), vcol_top=(0.94, 0.93, 0.91, 1.0),
                )
                self.add_oriented_box(
                    cx, cz, yt + 0.54, yt + 0.62,
                    u_dir, v_dir, ua - 0.03, ub + 0.03, -0.5 * thickness * 0.84, 0.5 * thickness * 0.84,
                    "trim", uv_scale=2.2,
                )

        if loopholes > 0:
            for i in range(loopholes):
                u_l = (-0.38 + 0.76 * (i / max(1, loopholes - 1))) * length if loopholes > 1 else 0.0
                self.add_oriented_box(
                    cx, cz, yt - 1.35, yt - 0.55,
                    u_dir, v_dir, u_l - 0.11, u_l + 0.11, -0.5 * thickness - 0.04, 0.5 * thickness + 0.04,
                    "shadow", uv_scale=1.0,
                )

    def add_polygon_slab(self, pts_world_xz: Sequence[tuple[float, float]], y_bot_w: float, y_top_w: float, mat_top: str, mat_side: str = "rubble_dark"):
        pts_l = [(x - ANCHOR_X, z - ANCHOR_Z) for x, z in pts_world_xz]
        yb = y_bot_w - ANCHOR_Y
        yt = y_top_w - ANCHOR_Y
        n = len(pts_l)
        area = 0.0
        for i in range(n):
            j = (i + 1) % n
            area += pts_l[i][0] * pts_l[j][1] - pts_l[j][0] * pts_l[i][1]
        if area > 0.0:
            pts_l = list(reversed(pts_l))

        top_pts = [(x, yt, z) for x, z in pts_l]
        bot_pts = [(x, yb, z) for x, z in pts_l]
        cx = sum(x for x, _ in pts_l) / n
        cz = sum(z for _, z in pts_l) / n
        c_top = (cx, yt, cz)
        vc_ctr = (0.96, 0.96, 0.92, 1.0)
        vc_edg = (0.74, 0.74, 0.70, 1.0)
        for i in range(n):
            j = (i + 1) % n
            tri = [c_top, top_pts[i], top_pts[j]]
            vb = [g2b(p) for p in tri]
            if (vb[1] - vb[0]).cross(vb[2] - vb[0]).z < 0.0:
                tri = [c_top, top_pts[j], top_pts[i]]
            self._add_face(tri, mat_top, uv_scale=5.0, vcols=[vc_ctr, vc_edg, vc_edg])

        ctr = Vector((cx, 0.5 * (yb + yt), cz))
        for i in range(n):
            j = (i + 1) % n
            self._emit_oriented(
                [bot_pts[i], bot_pts[j], top_pts[j], top_pts[i]], ctr, mat_side, uv_scale=4.8,
                vcols=[(0.66, 0.65, 0.64, 1.0), (0.66, 0.65, 0.64, 1.0), (0.88, 0.87, 0.85, 1.0), (0.88, 0.87, 0.85, 1.0)],
            )

    def build_ensemble(self):
        # Shared orthogonal basis for Keep + Turret + East Wing + Front Gatehouse (verified against 0.5m LiDAR DSM!)
        # u_k runs SW -> NE; v_k runs NW -> SE (toward Valere camera)
        ang_k = math.radians(-28.0)
        u_k = (math.cos(ang_k), math.sin(ang_k))   # (0.8829, -0.4695)
        v_k = (-u_k[1], u_k[0])                    # (0.4695,  0.8829)
        ckx, _, ckz = w2l(-124.0, 60.0, -279.0)

        # =====================================================================
        # 1. MAIN VIDOMNAT KEEP (bid=2694)
        #    LiDAR fit: u in [-7.6, +6.8] (L=14.4m), v in [-4.3, +6.2] (W=10.5m)
        #    Eaves: 83.2m (local +23.2m), Ridge: 86.2m (local +26.2m) at v=+1.0
        #    Crow-stepped gables on BOTH narrow ends (u=-7.6 SW left & u=+6.8 NE right)
        # =====================================================================
        # Deep cliff-seated plinth (world 46.0..59.5 -> local -14.0..-0.5)
        self.add_oriented_box(
            ckx, ckz, -14.0, -0.5, u_k, v_k, -7.75, 6.95, -4.45, 6.35,
            "rubble_dark", uv_scale=4.8,
            vcol_bot=(0.62, 0.61, 0.60, 1.0), vcol_top=(0.86, 0.85, 0.84, 1.0),
        )
        # Tall narrow 5-story keep walls (world 59.5..83.2 -> local -0.5..+23.2)
        self.add_oriented_box(
            ckx, ckz, -0.5, 4.5, u_k, v_k, -7.6, 6.8, -4.3, 6.2,
            "rubble_keep", uv_scale=4.6,
            vcol_bot=(0.74, 0.73, 0.72, 1.0), vcol_top=(0.94, 0.93, 0.92, 1.0),
        )
        self.add_oriented_box(
            ckx, ckz, 4.5, 21.6, u_k, v_k, -7.6, 6.8, -4.3, 6.2,
            "rubble_keep", uv_scale=4.6,
            vcol_bot=(0.94, 0.93, 0.92, 1.0), vcol_top=(1.0, 0.99, 0.98, 1.0),
        )
        self.add_oriented_box(
            ckx, ckz, 21.6, 23.2, u_k, v_k, -7.6, 6.8, -4.3, 6.2,
            "rubble_keep", uv_scale=4.6,
            vcol_bot=(1.0, 0.99, 0.98, 1.0), vcol_top=(0.84, 0.83, 0.82, 1.0),
        )
        # Steep Valais slate roof running between the two crow-stepped gables
        self.add_asymmetric_pitched_roof(
            ckx, ckz, 23.2, 23.2, 26.2, 1.0, u_k, v_k, -7.6, 6.8, -4.3, 6.2,
            overhang_v=0.28, overhang_u=0.0, mat_roof="slate", mat_gable="rubble_keep",
            cap_u0=True, cap_u1=True,
        )
        # Crow-stepped gables on BOTH narrow ends (matching majorie_burgenwelt.jpg!)
        self.add_crow_stepped_gable(
            ckx, ckz, 23.2, 23.2, 26.2, 1.0, u_k, v_k, u_face=-7.6, v0=-4.3, v1=6.2,
            n_steps=5, thickness=0.58, proud_h=0.72, outward_sign=-1.0, mat_wall="rubble_keep",
        )
        self.add_crow_stepped_gable(
            ckx, ckz, 23.2, 23.2, 26.2, 1.0, u_k, v_k, u_face=6.8, v0=-4.3, v1=6.2,
            n_steps=6, thickness=0.62, proud_h=0.82, outward_sign=1.0, mat_wall="rubble_keep",
        )
        # Prominent rectangular chimney perched on the SW (left) crow-stepped gable apex (visible in majorie_burgenwelt.jpg!)
        ch_u, ch_v = -7.35, 1.0
        self.add_chimney(ckx + ch_u * u_k[0] + ch_v * v_k[0], ckz + ch_u * u_k[1] + ch_v * v_k[1], 25.5, 28.1, 1.05, 0.82)

        # Small gabled slate dormer on the SE (+v) roof slope (visible in majorie_burgenwelt.jpg!)
        self.add_oriented_box(
            ckx, ckz, 23.2, 25.1, u_k, v_k, -2.5, -0.7, 3.0, 5.2,
            "rubble_keep", uv_scale=3.5, vcol_bot=(0.84, 0.83, 0.82, 1.0), vcol_top=(0.94, 0.93, 0.92, 1.0),
        )
        self.add_asymmetric_pitched_roof(
            ckx, ckz, 25.1, 25.1, 25.95, -1.6, v_k, u_k, 2.8, 5.4, -2.5, -0.7,
            overhang_v=0.16, overhang_u=0.15, mat_roof="slate", mat_gable="rubble_keep",
            cap_u0=True, cap_u1=True, ridge_cap=False,
        )
        self.add_recessed_window(ckx, ckz, u_k, v_k, -1.6, 5.2, 23.8, 0.85, 1.05, out_axis="+v", reveal=0.22)

        # Keep SE (+v) front windows (left of stair turret, u in [-6.0, -1.8]: 4 tiers matching majorie_burgenwelt.jpg!)
        for wy, ww, wh, mul, trn in [
            (7.2, 1.40, 2.15, True, True),
            (11.6, 1.40, 2.15, True, True),
            (16.0, 1.40, 2.15, True, True),
            (20.0, 1.05, 1.65, False, False),
        ]:
            self.add_recessed_window(
                ckx, ckz, u_k, v_k, -4.6, 6.2, wy, ww, wh,
                out_axis="+v", mullion=mul, transom=trn, reveal=0.40,
            )
        # Keep NE (+u) upper flank windows above the East Connecting Wing roof (carved reveals visible in Valere oblique views!)
        for wv in (-1.2, 2.8):
            self.add_recessed_window(ckx, ckz, u_k, v_k, 6.8, wv, 17.4, 1.15, 1.75, out_axis="+u", mullion=True, reveal=0.38)
            self.add_recessed_window(ckx, ckz, u_k, v_k, 6.8, wv, 20.6, 0.95, 1.45, out_axis="+u", reveal=0.34)
        # Keep SW (-u) narrow end windows (visible from left/courtyard)
        for wv in (-1.2, 3.2):
            for wy in (7.5, 12.0, 16.5, 20.2):
                self.add_recessed_window(ckx, ckz, u_k, v_k, -7.6, wv, wy, 1.20, 1.85, out_axis="-u", mullion=(wy < 19.0), reveal=0.36)
        # Keep NW (-v) rear windows
        for wu in (-4.2, -0.4, 3.4):
            for wy in (12.0, 16.5, 20.2):
                self.add_recessed_window(ckx, ckz, u_k, v_k, wu, -4.3, wy, 1.30, 1.95, out_axis="-v", mullion=True, reveal=0.36)

        # =====================================================================
        # 1b. TALL D-SHAPED / CYLINDRICAL STAIR TURRET (bid=2694-turret)
        #     LiDAR fit: u in [+0.6, +7.2], v in [+6.0, +10.8]
        #     Sloped D-shaped Valais slate shed roof descending from 83.2m (+23.2) at v=6.0
        #     down to 80.7m (+20.7) at v=10.8!
        #     Tucked against Keep SE wall on its west-of-gatehouse side (left-center in Burgenwelt view!).
        # =====================================================================
        self.add_d_shaped_stair_turret(
            ckx, ckz, u_k, v_k,
            u_round_edge=0.6, u_flat_edge=7.2,
            v_attach=6.0, v_front=10.8,
            y_bot=-6.0, y_roof_hi=22.7, y_roof_lo=20.4,
            mat_wall="rubble_turret", segs=12,
        )
        # Staggered spiral-stair slit windows on rounded SW/SE face of stair turret
        for sy, su, sv, ax in [
            (9.5, 0.72, 8.2, "-u"),
            (14.0, 1.25, 9.8, "+v"),
            (18.2, 0.72, 8.6, "-u"),
        ]:
            self.add_recessed_window(ckx, ckz, u_k, v_k, su, sv, sy, 0.62, 1.15, out_axis=ax, reveal=0.26)

        # =====================================================================
        # 2. EAST CONNECTING WING (bid=2727)
        #    LiDAR fit in (u_k, v_k) frame at (-124, -279):
        #    Main block: u in [+6.8, +16.4], v in [-5.2, +5.8], roof sloping from 75.3m (+15.3)
        #                against the Keep NE wall down to 73.6m (+13.6) at u=+16.4
        #    Lower east lean-to: u in [+16.0, +19.0], v in [-2.6, +5.6], roof 71.5m (+11.5) -> 70.6m (+10.6)
        # =====================================================================
        self.add_shed_roof_volume(
            ckx, ckz, y_bot=-10.0, y_top_u0=15.3, y_top_u1=13.6,
            u_dir=u_k, v_dir=v_k, u0=6.8, u1=16.4, v0=-5.2, v1=5.8,
            mat_wall="rubble_turret", mat_roof="slate", overhang=0.24,
        )
        self.add_shed_roof_volume(
            ckx, ckz, y_bot=-10.0, y_top_u0=11.6, y_top_u1=10.7,
            u_dir=u_k, v_dir=v_k, u0=16.0, u1=19.0, v0=-2.6, v1=5.6,
            mat_wall="rubble_turret", mat_roof="slate", overhang=0.22,
        )
        # East wing windows on NE (+u), SE (+v) & NW (-v) flanks (carved recessed medieval reveals & sills!)
        for wv in (-1.8, 2.0):
            self.add_recessed_window(ckx, ckz, u_k, v_k, 19.0, wv, 5.4, 1.15, 1.70, out_axis="+u", mullion=True, reveal=0.38)
            self.add_recessed_window(ckx, ckz, u_k, v_k, 16.4, wv, 11.4, 1.10, 1.55, out_axis="+u", mullion=True, reveal=0.36)
        for wu in (9.6, 13.4):
            self.add_recessed_window(ckx, ckz, u_k, v_k, wu, 5.8, 9.6, 1.15, 1.65, out_axis="+v", mullion=True, reveal=0.38)
            self.add_recessed_window(ckx, ckz, u_k, v_k, wu, -5.2, 8.5, 1.20, 1.75, out_axis="-v", mullion=True, reveal=0.36)

        # =====================================================================
        # 3. FRONT GATEHOUSE & VAULTED LOGGIA (bid=2737)
        #    LiDAR fit in (u_k, v_k) frame at (-124, -279):
        #    - Connecting vaulted porch/wing: u in [+7.2, +15.6], v in [+5.6, +9.4],
        #      sloping along +u from 74.0m (+14.0) at u=+7.2 down to 71.2m (+11.2) at u=+15.6
        #    - Front stone-gabled Gatehouse: u in [+7.6, +15.6], v in [+9.2, +13.0],
        #      gable ridge along u_k at v=+11.1, eaves 71.2m (+11.2), ridge 73.1m (+13.1),
        #      narrow slit window on front-left (-u) stone gable, and semicircular vaulted
        #      courtyard gateway/loggia opening on right/NE (+u) face!
        # =====================================================================
        # Connecting roof/porch between Keep/East Wing and Front Gatehouse
        self.add_shed_roof_volume(
            ckx, ckz, y_bot=-14.0, y_top_u0=13.9, y_top_u1=11.3,
            u_dir=u_k, v_dir=v_k, u0=7.2, u1=15.6, v0=5.6, v1=9.4,
            mat_wall="rubble_turret", mat_roof="slate", overhang=0.22,
        )
        # Front stone-gabled Gatehouse body (buried plinth + weathered rubble walls)
        self.add_oriented_box(
            ckx, ckz, -16.0, -4.0, u_k, v_k, 7.45, 15.75, 9.05, 13.15,
            "rubble_dark", uv_scale=4.8,
            vcol_bot=(0.62, 0.61, 0.60, 1.0), vcol_top=(0.86, 0.85, 0.84, 1.0),
        )
        self.add_oriented_box(
            ckx, ckz, -4.0, 11.2, u_k, v_k, 7.6, 15.6, 9.2, 13.0,
            "rubble_turret", uv_scale=4.3,
            vcol_bot=(0.76, 0.75, 0.73, 1.0), vcol_top=(0.95, 0.94, 0.92, 1.0),
        )
        self.add_asymmetric_pitched_roof(
            ckx, ckz, 11.2, 11.2, 13.1, 11.1, u_k, v_k, 7.6, 15.6, 9.2, 13.0,
            overhang_v=0.28, overhang_u=0.18, mat_roof="slate", mat_gable="rubble_turret",
            cap_u0=True, cap_u1=True,
        )
        # Narrow medieval slit window on the front-left (-u) stone gable of Gatehouse (iconic detail in majorie_burgenwelt.jpg!)
        self.add_recessed_window(ckx, ckz, u_k, v_k, 7.6, 11.1, 7.6, 0.58, 1.55, out_axis="-u", reveal=0.32)
        # Large deeply recessed vaulted stone archway/loggia on right/NE (+u) face of Gatehouse!
        self.add_arched_portal(ckx, ckz, u_k, v_k, 15.6, 10.6, 2.2, 3.2, 4.4, out_axis="+u", depth=0.75, has_oak_door=False)
        # Small courtyard-side window on Gatehouse SE (+v) face
        self.add_recessed_window(ckx, ckz, u_k, v_k, 11.6, 13.0, 5.2, 1.05, 1.55, out_axis="+v", reveal=0.34)

        # =====================================================================
        # 4. MUSÉE D'ART DU VALAIS (bid=2648)
        #    LiDAR fit in (u_m, v_m) frame at (-136.0, -255.0):
        #    u_m = (0.475, 0.880) (NE -> SW), v_m = (0.880, -0.475) (NW -> SE toward courtyard)
        #    - Section A (NE/Mid Transverse-Ridge Wing):
        #        u in [-14.8, +1.8], v in [-6.3, +6.1], ridge runs along v_m at u = -10.0m!
        #        Ridge Y = 75.1m (+15.1), short NE eave at u=-14.8 (72.3m / +12.3),
        #        long asymmetric SW eave at u=+1.8 (69.6m / +9.6)!
        #        Crow-stepped gable on SE courtyard-facing end (v=+6.1, u in [-14.8, -5.8])!
        #        Courtyard entrance notch at u in [-6.2, -0.2], v in [+3.8, +6.1] with ramp & door!
        #    - Section B (SW Longitudinal-Ridge Wing):
        #        u in [+1.8, +14.2], v in [-6.0, +6.8], ridge runs along u_m at v = +0.4m!
        #        Ridge Y = 70.0m (+10.0), eaves Y = 67.2m (+7.2)!
        #        Crow-stepped gable on SW end (u=+14.2) + vertical blue "Musée d'art" banner!
        # =====================================================================
        cmx, _, cmz = w2l(-136.0, 60.0, -255.0)
        u_m = (0.475, 0.880)
        v_m = (0.880, -0.475)

        # 4a. NE/Mid Transverse-Ridge Wing walls (with courtyard notch!)
        # Main block behind notch (u in [-14.8, +1.8], v in [-6.3, +3.9])
        self.add_oriented_box(
            cmx, cmz, -22.0, -5.0, u_m, v_m, -14.95, 1.95, -6.45, 4.05,
            "rubble_dark", uv_scale=4.8,
            vcol_bot=(0.62, 0.61, 0.60, 1.0), vcol_top=(0.86, 0.85, 0.84, 1.0),
        )
        self.add_oriented_box(
            cmx, cmz, -5.0, 9.6, u_m, v_m, -14.8, 1.8, -6.3, 3.9,
            "rubble", uv_scale=4.5,
            vcol_bot=(0.76, 0.75, 0.73, 1.0), vcol_top=(0.98, 0.97, 0.95, 1.0),
        )
        # Projecting NE courtyard gable block (u in [-14.8, -5.8], v in [+3.8, +6.1]) — forms the iconic notch!
        self.add_oriented_box(
            cmx, cmz, -20.0, -5.0, u_m, v_m, -14.95, -5.75, 3.7, 6.25,
            "rubble_dark", uv_scale=4.8,
            vcol_bot=(0.62, 0.61, 0.60, 1.0), vcol_top=(0.86, 0.85, 0.84, 1.0),
        )
        self.add_oriented_box(
            cmx, cmz, -5.0, 12.3, u_m, v_m, -14.8, -5.8, 3.8, 6.1,
            "rubble", uv_scale=4.5,
            vcol_bot=(0.76, 0.75, 0.73, 1.0), vcol_top=(0.98, 0.97, 0.95, 1.0),
        )
        # Upper sloped wall under the long SW roof slope (u in [-5.8, +1.8], v in [+3.8, +6.1], lower than notch)
        self.add_oriented_box(
            cmx, cmz, -20.0, -5.0, u_m, v_m, -0.4, 1.9, 3.7, 6.25,
            "rubble_dark", uv_scale=4.8,
            vcol_bot=(0.62, 0.61, 0.60, 1.0), vcol_top=(0.86, 0.85, 0.84, 1.0),
        )
        self.add_oriented_box(
            cmx, cmz, -5.0, 9.6, u_m, v_m, -0.4, 1.8, 3.8, 6.1,
            "rubble", uv_scale=4.5,
            vcol_bot=(0.76, 0.75, 0.73, 1.0), vcol_top=(0.96, 0.95, 0.93, 1.0),
        )
        # Transverse asymmetric slate roof! Ridge runs along v_m (from v=-6.3 to v=+6.1) at u=-10.0m!
        self.add_asymmetric_pitched_roof(
            cmx, cmz, y_eave_v0=12.3, y_eave_v1=9.6, y_ridge=15.1, v_ridge=-10.0,
            u_dir=v_m, v_dir=u_m, u0=-6.3, u1=6.1, v0=-14.8, v1=1.8,
            overhang_v=0.28, overhang_u=0.0, mat_roof="slate", mat_gable="rubble",
            cap_u0=True, cap_u1=True,
        )
        # Crow-stepped gable on SE courtyard-facing end (v=+6.1, spanning u in [-14.8, -5.6]) — matches majorie_burgenwelt.jpg!
        self.add_crow_stepped_gable(
            cmx, cmz, y_eave_v0=12.3, y_eave_v1=12.6, y_ridge=15.1, v_ridge=-10.0,
            u_dir=v_m, v_dir=u_m, u_face=6.1, v0=-14.8, v1=-5.6,
            n_steps=5, thickness=0.54, proud_h=0.68, outward_sign=1.0, mat_wall="rubble",
        )
        # Also subtle crow-stepped gable on opposite NW end (v=-6.3)
        self.add_crow_stepped_gable(
            cmx, cmz, y_eave_v0=12.3, y_eave_v1=12.6, y_ridge=15.1, v_ridge=-10.0,
            u_dir=v_m, v_dir=u_m, u_face=-6.3, v0=-14.8, v1=-5.6,
            n_steps=5, thickness=0.52, proud_h=0.62, outward_sign=-1.0, mat_wall="rubble",
        )

        # NE courtyard gable windows (3 cols x 3 upper tiers + ground entrance doorway + dark iron ramp!)
        for wy in (5.0, 8.2, 11.2):
            for wu in (-13.0, -10.2, -7.6):
                self.add_recessed_window(cmx, cmz, u_m, v_m, wu, 6.1, wy, 1.05, 1.55, out_axis="+v", mullion=True, reveal=0.32)
        # Courtyard entrance door & sloped dark metal museum entrance ramp (visible in majorie_burgenwelt.jpg!)
        self.add_recessed_window(cmx, cmz, u_m, v_m, -9.8, 6.1, 1.4, 1.35, 2.55, out_axis="+v", reveal=0.45)
        self.add_oriented_box(
            cmx, cmz, 0.8, 1.6, u_m, v_m, -10.5, -9.1, 6.1, 9.6,
            "iron", uv_scale=2.0, vcol_bot=(0.65, 0.68, 0.74, 1.0), vcol_top=(0.82, 0.85, 0.90, 1.0),
        )
        # Small chimney on NE roof
        self.add_chimney(cmx - 10.2 * u_m[0] + 0.5 * v_m[0], cmz - 10.2 * u_m[1] + 0.5 * v_m[1], 13.5, 16.4, 0.82, 0.68)

        # 4b. SW Longitudinal-Ridge Wing (u in [+1.8, +14.2], v in [-6.0, +6.8])
        #     LiDAR fit: eaves Y=67.2m (+7.2), ridge Y=70.0m (+10.0) at v=+0.4m!
        self.add_oriented_box(
            cmx, cmz, -24.0, -6.0, u_m, v_m, 1.65, 14.35, -6.15, 6.95,
            "rubble_dark", uv_scale=4.8,
            vcol_bot=(0.60, 0.59, 0.58, 1.0), vcol_top=(0.86, 0.85, 0.84, 1.0),
        )
        self.add_oriented_box(
            cmx, cmz, -6.0, 7.2, u_m, v_m, 1.8, 14.2, -6.0, 6.8,
            "rubble", uv_scale=4.5,
            vcol_bot=(0.74, 0.73, 0.71, 1.0), vcol_top=(0.98, 0.97, 0.95, 1.0),
        )
        self.add_asymmetric_pitched_roof(
            cmx, cmz, y_eave_v0=7.2, y_eave_v1=7.2, y_ridge=10.0, v_ridge=0.4,
            u_dir=u_m, v_dir=v_m, u0=1.8, u1=14.2, v0=-6.0, v1=6.8,
            overhang_v=0.30, overhang_u=0.0, mat_roof="slate", mat_gable="rubble",
            cap_u0=True, cap_u1=True,
        )
        # Crow-stepped gable on SW end (u=+14.2, visible in valere_majorie.jpg!)
        self.add_crow_stepped_gable(
            cmx, cmz, y_eave_v0=7.2, y_eave_v1=7.2, y_ridge=10.0, v_ridge=0.4,
            u_dir=u_m, v_dir=v_m, u_face=14.2, v0=-6.0, v1=6.8,
            n_steps=6, thickness=0.56, proud_h=0.72, outward_sign=1.0, mat_wall="rubble",
        )
        # SW Gable Windows (3 cols x 3 tiers + attic pair)
        for wy in (-2.2, 1.2, 4.4):
            for wv in (-3.2, 0.4, 4.0):
                self.add_recessed_window(cmx, cmz, u_m, v_m, 14.2, wv, wy, 1.20, 1.80, out_axis="+u", mullion=(wy > 0.5), reveal=0.34)
        for wv in (-1.4, 2.2):
            self.add_recessed_window(cmx, cmz, u_m, v_m, 14.2, wv, 7.6, 0.95, 1.35, out_axis="+u", reveal=0.30)

        # SE Flank Windows (camera-facing)
        for wu in (3.6, 6.8, 12.0):
            for wy in (0.8, 4.2):
                self.add_recessed_window(cmx, cmz, u_m, v_m, wu, 6.8, wy, 1.18, 1.75, out_axis="+v", mullion=(wy > 3.0), reveal=0.34)
            self.add_recessed_window(cmx, cmz, u_m, v_m, wu, 6.8, -2.6, 1.22, 1.85, out_axis="+v", arched=True, reveal=0.36)
        # NW Rear Flank Windows
        for wu in (4.0, 8.0, 11.8):
            for wy in (1.2, 4.4):
                self.add_recessed_window(cmx, cmz, u_m, v_m, wu, -6.0, wy, 1.15, 1.70, out_axis="-v", reveal=0.32)

        # Vertical cobalt-blue "Musée d'art" banner on SE corner (matching majorie_burgenwelt.jpg & valere_majorie.jpg!)
        self.add_oriented_box(cmx, cmz, -1.8, 4.8, u_m, v_m, 8.85, 9.85, 6.84, 6.92, "iron", uv_scale=2.0)

        def _bpt(u: float, y: float, v: float):
            return (cmx + u * u_m[0] + v * v_m[0], y, cmz + u * u_m[1] + v * v_m[1])

        bn_pts = [_bpt(8.85, -1.8, 6.94), _bpt(9.85, -1.8, 6.94), _bpt(9.85, 4.8, 6.94), _bpt(8.85, 4.8, 6.94)]
        bn_uvs = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
        vb_bn = [g2b(p) for p in bn_pts]
        if (vb_bn[1] - vb_bn[0]).cross(vb_bn[2] - vb_bn[0]).dot(g2b((v_m[0], 0.0, v_m[1]))) < 0.0:
            bn_pts = list(reversed(bn_pts))
            bn_uvs = list(reversed(bn_uvs))
        self._add_face(bn_pts, "banner", explicit_uvs=bn_uvs)
        self.add_oriented_box(cmx, cmz, 4.76, 4.86, u_m, v_m, 8.78, 9.92, 6.78, 7.00, "iron", 1.0)
        self.add_oriented_box(cmx, cmz, -1.86, -1.76, u_m, v_m, 8.78, 9.92, 6.78, 7.00, "iron", 1.0)

        # =====================================================================
        # 5. OPEN GRASSY COURTYARDS & LOW STEPPED RUBBLE TERRACE WALL + BASTION
        #    LiDAR fit: Left courtyard lawn at Y=60.8m (+0.8), low wall parapet 61.55m
        #    with small ~0.55m crenellations ONLY on the left courtyard stretch!
        #    Right east garden at Y=59.2m (-0.8) with plain weathered rubble wall +
        #    small round corner bastion turret at (-101.2, -274.2)!
        # =====================================================================
        # 5a. Left Open Grassy Courtyard (world Y=60.8m)
        courtyard_poly = [
            (-131.5, -267.0),
            (-128.5, -255.8),
            (-119.5, -260.2),
            (-112.8, -266.8),
            (-122.0, -273.0),
        ]
        self.add_polygon_slab(courtyard_poly, y_bot_w=43.0, y_top_w=60.8, mat_top="turf", mat_side="rubble_dark")

        # Low crenellated grey rubble garden terrace wall along the LEFT courtyard cliff edge ONLY
        self.add_terrace_wall((-128.8, -255.6), (-119.5, -260.0), y_bot_w=43.0, y_top_w=61.55, thickness=0.82, crenellated=True, batter=0.45)
        self.add_terrace_wall((-119.5, -260.0), (-112.5, -267.2), y_bot_w=43.0, y_top_w=61.55, thickness=0.82, crenellated=True, batter=0.45)

        # 5b. Right/East Grassy Garden Terrace (world Y=60.9m, tucked cleanly inside curtain wall & bastion — kills sharp cliff lawn drape!)
        east_terrace_poly = [
            (-109.5, -269.5),
            (-102.6, -273.2),
            (-99.6, -276.4),
            (-96.4, -285.0),
            (-106.5, -283.5),
        ]
        self.add_polygon_slab(east_terrace_poly, y_bot_w=43.0, y_top_w=60.9, mat_top="turf", mat_side="rubble_dark")

        # Plain weathered rubble terrace wall from Gatehouse -> Round Bastion (NO crenellations, with 3 small wall slits)
        self.add_terrace_wall((-110.2, -268.8), (-102.6, -273.0), y_bot_w=42.0, y_top_w=62.1, thickness=0.85, crenellated=False, batter=0.45, loopholes=3)

        # Small round corner bastion turret at (-101.0, -274.2), top Y=62.2m (local +2.2)
        bx, _, bz = w2l(-101.0, 60.0, -274.2)
        self.add_cylinder_bastion(bx, bz, y0=-18.0, y1=2.15, r_bot=3.1, r_top=2.7, segs=16, mat_key="rubble_rampart", uv_scale=4.4)
        # Flush-seated lower bastion foot postern doorway tucked cleanly inside cylinder curve & grounded into rock corner
        u_bf, v_bf = (0.0, 1.0), (1.0, 0.0)
        hw_bf, jamb_bf = 0.28, 0.09
        y0_bf, y1_bf = -3.20, -1.86
        # Deeply buried stone threshold plinth seating doorway flush into bedrock crag collar (zero floating corner!)
        self.add_oriented_box(
            bx, bz, -4.60, y0_bf + 0.04, u_bf, v_bf,
            -hw_bf - jamb_bf, hw_bf + jamb_bf, 2.25, 2.75,
            "rubble_dark", uv_scale=2.4, vcol_bot=(0.48, 0.47, 0.45, 1.0), vcol_top=(0.72, 0.71, 0.69, 1.0),
        )
        # Recessed dark oak postern door panel + shadowed reveal
        self.add_oriented_box(
            bx, bz, y0_bf + 0.03, y1_bf - 0.02, u_bf, v_bf,
            -hw_bf, hw_bf, 2.52, 2.64,
            "oak", uv_scale=1.6, vcol_bot=(0.46, 0.45, 0.44, 1.0), vcol_top=(0.56, 0.55, 0.53, 1.0),
        )
        # Flush stone jambs & lintel tucked inside cylinder outer curve (r_edge <= 2.75m < r_cyl=2.78..2.81m)
        for sgn_bf in (-1.0, 1.0):
            ja_bf = sgn_bf * hw_bf if sgn_bf > 0 else sgn_bf * (hw_bf + jamb_bf)
            jb_bf = sgn_bf * (hw_bf + jamb_bf) if sgn_bf > 0 else sgn_bf * hw_bf
            self.add_oriented_box(
                bx, bz, y0_bf + 0.02, y1_bf, u_bf, v_bf,
                ja_bf, jb_bf, 2.42, 2.74,
                "trim", uv_scale=2.4, vcol_bot=(0.60, 0.59, 0.57, 1.0), vcol_top=(0.76, 0.75, 0.73, 1.0),
            )
        self.add_oriented_box(
            bx, bz, y1_bf - 0.02, y1_bf + 0.14, u_bf, v_bf,
            -hw_bf - jamb_bf, hw_bf + jamb_bf, 2.42, 2.74,
            "trim", uv_scale=2.4, vcol_bot=(0.56, 0.55, 0.53, 1.0), vcol_top=(0.74, 0.73, 0.71, 1.0),
        )

        # Plain weathered rubble wall continuing NE from Bastion along east garden edge
        self.add_terrace_wall((-99.6, -276.2), (-95.8, -285.5), y_bot_w=42.0, y_top_w=62.2, thickness=0.85, crenellated=False, batter=0.45, loopholes=4)

        # Low diagonal descending cliff buttress wall on the right foreground of bastion (matching majorie_burgenwelt.jpg!)
        self.add_terrace_wall((-99.8, -273.6), (-93.2, -268.2), y_bot_w=42.0, y_top_w=54.5, thickness=0.72, crenellated=False, batter=0.35)

        # =====================================================================
        # 6. SCULPTED VALAIS BEDROCK CLIFF-SKIRT APRONS UNDER CURTAIN WALL & BASTION
        #    Swallows all jagged pale DEM terrain pyramid spikes poking out below
        #    the curtain wall, gatehouse toe, and round corner bastion!
        # =====================================================================
        self.add_sculpted_cliff_apron((-132.0, -254.0), (-119.5, -260.0), y_top_w=59.0, y_bot_w=37.5, out_dir_hint=(0.45, 0.89), out_reach_top=1.85, out_reach_bot=9.2, seed=601)
        self.add_sculpted_cliff_apron((-119.5, -260.0), (-112.5, -267.2), y_top_w=58.6, y_bot_w=37.5, out_dir_hint=(0.68, 0.73), out_reach_top=1.80, out_reach_bot=9.0, seed=602)
        self.add_sculpted_cliff_apron((-112.5, -267.2), (-102.6, -273.0), y_top_w=57.2, y_bot_w=37.5, out_dir_hint=(0.52, 0.85), out_reach_top=1.55, out_reach_bot=8.6, seed=603)
        # Sculpted bedrock crag collar anchoring the round corner bastion turret into Valais rock
        self.add_cliff_crag_collar(bx, bz, y_top_w=56.6, y_bot_w=37.0, r_top=3.25, r_bot=9.2, segs=16, seed=604)
        # East cliff rock apron beneath right bastion wall & diagonal cliff buttress
        self.add_sculpted_cliff_apron((-99.8, -273.6), (-93.2, -268.2), y_top_w=54.2, y_bot_w=37.0, out_dir_hint=(0.62, -0.78), out_reach_top=1.35, out_reach_bot=7.2, seed=605)
        self.add_sculpted_cliff_apron((-99.6, -276.2), (-95.8, -285.5), y_top_w=56.8, y_bot_w=37.5, out_dir_hint=(0.92, 0.39), out_reach_top=1.30, out_reach_bot=6.8, seed=606)

    def add_sculpted_cliff_apron(
        self,
        p0_w: tuple[float, float],
        p1_w: tuple[float, float],
        y_top_w: float,
        y_bot_w: float,
        out_dir_hint: tuple[float, float],
        out_reach_top: float = 1.2,
        out_reach_bot: float = 6.8,
        seed: int = 601,
    ):
        """Multi-tiered organic faceted Valais alpine bedrock outcrop skirt sloping down from curtain wall toe."""
        x0, z0 = p0_w[0] - ANCHOR_X, p0_w[1] - ANCHOR_Z
        x1, z1 = p1_w[0] - ANCHOR_X, p1_w[1] - ANCHOR_Z
        dx, dz = x1 - x0, z1 - z0
        length = math.hypot(dx, dz)
        if length < 0.3:
            return
        u_dir = (dx / length, dz / length)
        v_dir = (-dz / length, dx / length)
        if v_dir[0] * out_dir_hint[0] + v_dir[1] * out_dir_hint[1] < 0.0:
            v_dir = (-v_dir[0], -v_dir[1])
        ux, uz = u_dir
        vx, vz = v_dir

        rng = np.random.default_rng(seed)
        n_u = max(6, int(length / 1.45))
        n_tiers = 4
        yb = y_bot_w - ANCHOR_Y
        yt = y_top_w - ANCHOR_Y

        # Build organic displaced bedrock grid: (n_tiers + 1) rows x (n_u + 1) columns
        # Row 0 tucked behind the wall (-0.6m) at y_top; subsequent rows step out & down like natural Valais rock strata!
        grid: list[list[tuple[float, float, float]]] = []
        vcol_grid: list[list[tuple[float, float, float, float]]] = []
        for ti in range(n_tiers + 1):
            frac = ti / float(n_tiers)
            row_pts = []
            row_vcs = []
            for ui in range(n_u + 1):
                uf = ui / float(n_u)
                u_pos = -0.35 + uf * (length + 0.70)
                if ti == 0:
                    # Tucked cleanly inside/behind masonry wall toe so zero gap can ever open!
                    v_off = -0.65
                    y_val = yt + float(rng.uniform(-0.35, 0.25))
                    vc = (0.76, 0.74, 0.70, 1.0)
                elif ti == 1:
                    # Upper rock ledge jutting out directly below the masonry wall base
                    v_off = out_reach_top + float(rng.uniform(-0.25, 0.55))
                    y_val = yt - 0.55 - float(rng.uniform(0.0, 0.75))
                    vc = (0.86, 0.84, 0.79, 1.0)
                else:
                    # Stepped diagonal Valais bedrock crag ledges descending down the cliff
                    t_sub = (ti - 1) / float(n_tiers - 1)
                    base_reach = out_reach_top + (out_reach_bot - out_reach_top) * (t_sub ** 0.92)
                    crag_bump = float(rng.uniform(-0.65, 0.95)) * (0.6 + 0.5 * math.sin(uf * math.pi))
                    v_off = base_reach + crag_bump
                    y_val = (yt - 0.8) + (yb - (yt - 0.8)) * (t_sub ** 1.05) + float(rng.uniform(-0.65, 0.65))
                    ao = 0.84 - 0.30 * t_sub + float(rng.uniform(-0.05, 0.05))
                    vc = (ao * 0.99, ao * 0.98, ao * 0.94, 1.0)
                px = x0 + u_pos * ux + v_off * vx
                pz = z0 + u_pos * uz + v_off * vz
                row_pts.append((px, y_val, pz))
                row_vcs.append(vc)
            grid.append(row_pts)
            vcol_grid.append(row_vcs)

        ctr = Vector((0.5 * (x0 + x1) - 2.0 * vx, yb - 4.0, 0.5 * (z0 + z1) - 2.0 * vz))
        for ti in range(n_tiers):
            for ui in range(n_u):
                p00 = grid[ti][ui]
                p10 = grid[ti][ui + 1]
                p11 = grid[ti + 1][ui + 1]
                p01 = grid[ti + 1][ui]
                c00 = vcol_grid[ti][ui]
                c10 = vcol_grid[ti][ui + 1]
                c11 = vcol_grid[ti + 1][ui + 1]
                c01 = vcol_grid[ti + 1][ui]
                # Emit as crisp faceted rock triangles (organic geological planes!)
                self._emit_oriented([p00, p10, p11], ctr, "cliff_rock", uv_scale=5.2, vcols=[c00, c10, c11], smooth=False)
                self._emit_oriented([p00, p11, p01], ctr, "cliff_rock", uv_scale=5.2, vcols=[c00, c11, c01], smooth=False)

        # Close left & right side end-caps back into the cliff so zero open edges show from oblique angles!
        for ui_end in (0, n_u):
            for ti in range(n_tiers):
                p_out0 = grid[ti][ui_end]
                p_out1 = grid[ti + 1][ui_end]
                p_in0 = (p_out0[0] - vx * (out_reach_bot + 1.2), p_out0[1], p_out0[2] - vz * (out_reach_bot + 1.2))
                p_in1 = (p_out1[0] - vx * (out_reach_bot + 1.2), p_out1[1], p_out1[2] - vz * (out_reach_bot + 1.2))
                self._emit_oriented([p_in0, p_out0, p_out1, p_in1], ctr, "cliff_rock", uv_scale=5.2, vcol=(0.62, 0.61, 0.58, 1.0))

    def add_cliff_crag_collar(
        self,
        cx: float,
        cz: float,
        y_top_w: float,
        y_bot_w: float,
        r_top: float = 3.1,
        r_bot: float = 7.2,
        segs: int = 14,
        seed: int = 604,
    ):
        """Sculpted circular/polygonal stepped Valais bedrock crag collar anchoring the round corner bastion."""
        rng = np.random.default_rng(seed)
        yb = y_bot_w - ANCHOR_Y
        yt = y_top_w - ANCHOR_Y
        n_tiers = 4
        rings: list[list[tuple[float, float, float]]] = []
        vcs: list[list[tuple[float, float, float, float]]] = []
        for ti in range(n_tiers + 1):
            frac = ti / float(n_tiers)
            r_ring = []
            c_ring = []
            for si in range(segs):
                a = 2.0 * math.pi * si / float(segs)
                ca, sa = math.cos(a), math.sin(a)
                if ti == 0:
                    rad = r_top - 0.55
                    y_val = yt
                    vc = (0.76, 0.74, 0.70, 1.0)
                elif ti == 1:
                    rad = r_top + float(rng.uniform(0.15, 0.75))
                    y_val = yt - float(rng.uniform(0.35, 1.05))
                    vc = (0.86, 0.84, 0.79, 1.0)
                else:
                    t_sub = (ti - 1) / float(n_tiers - 1)
                    rad = r_top + (r_bot - r_top) * (t_sub ** 0.90) + float(rng.uniform(-0.55, 0.85))
                    y_val = (yt - 0.8) + (yb - (yt - 0.8)) * (t_sub ** 1.05) + float(rng.uniform(-0.60, 0.60))
                    ao = 0.84 - 0.30 * t_sub + float(rng.uniform(-0.05, 0.05))
                    vc = (ao * 0.99, ao * 0.98, ao * 0.94, 1.0)
                r_ring.append((cx + rad * ca, y_val, cz + rad * sa))
                c_ring.append(vc)
            rings.append(r_ring)
            vcs.append(c_ring)

        ctr = Vector((cx, yb - 4.0, cz))
        for ti in range(n_tiers):
            for si in range(segs):
                sj = (si + 1) % segs
                p00, p10 = rings[ti][si], rings[ti][sj]
                p11, p01 = rings[ti + 1][sj], rings[ti + 1][si]
                c00, c10 = vcs[ti][si], vcs[ti][sj]
                c11, c01 = vcs[ti + 1][sj], vcs[ti + 1][si]
                self._emit_oriented([p00, p10, p11], ctr, "cliff_rock", uv_scale=5.2, vcols=[c00, c10, c11], smooth=False)
                self._emit_oriented([p00, p11, p01], ctr, "cliff_rock", uv_scale=5.2, vcols=[c00, c11, c01], smooth=False)

    def finalize_object(self, name: str = "ChateauMajorieVidomnat") -> tuple[bpy.types.Object, int]:
        bmesh.ops.triangulate(self.bm, faces=self.bm.faces[:])
        tri_count = len(self.bm.faces)
        mesh = bpy.data.meshes.new(name + "Mesh")
        self.bm.to_mesh(mesh)
        self.bm.free()

        for k in self.mat_keys:
            mesh.materials.append(self.mats[k])

        obj = bpy.data.objects.new(name, mesh)
        bpy.context.scene.collection.objects.link(obj)
        return obj, tri_count


def audit_glb(glb_path: Path) -> None:
    data = glb_path.read_bytes()
    if len(data) > MAX_GLB_BYTES:
        raise RuntimeError(f"GLB size {len(data):,} exceeds budget {MAX_GLB_BYTES:,}")
    magic, ver, total_len = struct.unpack_from("<4sII", data, 0)
    assert magic == b"glTF" and ver == 2 and total_len == len(data)
    jlen, jtype = struct.unpack_from("<II", data, 12)
    assert jtype == 0x4E4F534A
    gltf = json.loads(data[20:20 + jlen].decode("utf-8"))
    forbidden = {"KHR_draco_mesh_compression", "EXT_meshopt_compression", "KHR_texture_basisu"}
    used = set(gltf.get("extensionsUsed", [])) | set(gltf.get("extensionsRequired", []))
    if used & forbidden:
        raise RuntimeError(f"Forbidden glTF extensions: {used & forbidden}")
    for m in gltf.get("materials", []):
        if m.get("doubleSided", False):
            raise RuntimeError(f"Material {m.get('name')} has doubleSided=true")


def verify_dsm_residual(glb_path: Path, cache_dir: Path, max_median_m: float = 1.0) -> dict[str, float]:
    """Sample actual 0.5m swissSURFACE3D Class-6 LiDAR DSM over the Majorie/Vidomnat footprints
    and compare against the top Y of the generated GLB mesh."""
    idx_dir = cache_dir / "swisssurface3d" / "indexed_pts_v1"
    tiles = [idx_dir / "swisssurface3d_2022_2594-1120.npz", idx_dir / "swisssurface3d_2022_2593-1120.npz"]
    tiles = [t for t in tiles if t.exists()]
    if not tiles:
        print(f"[Majorie DSM Check] Skipping: no indexed LiDAR tiles in {idx_dir}")
        return {}

    X0, X1 = -154.0, -102.0
    Z0, Z1 = -293.0, -240.0
    RES = 0.5
    NX = int(round((X1 - X0) / RES))
    NZ = int(round((Z1 - Z0) / RES))

    c6_list = []
    for t in tiles:
        z = np.load(t)
        arr = z["c6_xyz"]
        m = (arr[:, 0] >= X0) & (arr[:, 0] < X1) & (arr[:, 2] >= Z0) & (arr[:, 2] < Z1) & (arr[:, 1] >= 62.0)
        if np.any(m):
            c6_list.append(arr[m])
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

    # Load GLB triangles and rasterize top Y on the same 0.5m grid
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
    tris_w = np.concatenate(all_tris, axis=0) + np.array([ANCHOR_X, ANCHOR_Y, ANCHOR_Z], dtype=np.float32)

    top_y = np.full((NZ, NX), np.nan, dtype=np.float32)
    for tri in tris_w:
        xs, ys, zs = tri[:, 0], tri[:, 1], tri[:, 2]
        if ys.max() < 62.0:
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
    print(f"[Majorie DSM Check] cells={int(np.sum(valid))}/{int(np.sum(~np.isnan(dsm_c6)))} ({cov*100:.1f}% cov) | "
          f"median |z_mesh - z_dsm| = {med:.3f} m | p90 = {p90:.3f} m | mean = {mean:.3f} m")
    if med > max_median_m:
        raise RuntimeError(f"DSM median residual {med:.3f}m exceeds {max_median_m:.2f}m target!")
    return {"cells": int(np.sum(valid)), "coverage": cov, "median_m": med, "p90_m": p90, "mean_m": mean}


def main():
    argv = sys.argv
    if "--" in argv:
        argv = argv[argv.index("--") + 1:]
    else:
        argv = []

    ap = argparse.ArgumentParser()
    ap.add_argument("--out-dir", type=Path, required=True)
    ap.add_argument("--cache-dir", type=Path, default=Path(os.environ.get("TEMP", "/tmp")) / "sion-cache")
    ap.add_argument("--skip-dsm-check", action="store_true")
    args = ap.parse_args(argv)

    bpy.ops.wm.read_factory_settings(use_empty=True)

    out_dir = args.out_dir.resolve()
    out_dir.mkdir(parents=True, exist_ok=True)
    glb_path = out_dir / "majorie_vidomnat.glb"
    placements_path = out_dir / "placements.json"

    with tempfile.TemporaryDirectory(prefix="sion_majorie_tex_") as td:
        mats = _build_materials(Path(td))
        builder = MajorieBuilder(mats)
        builder.build_ensemble()
        obj, tri_count = builder.finalize_object()

        bpy.ops.object.select_all(action="DESELECT")
        obj.select_set(True)
        bpy.context.view_layer.objects.active = obj

        bpy.ops.export_scene.gltf(
            filepath=str(glb_path),
            export_format="GLB",
            use_selection=True,
            export_yup=True,
            export_apply=True,
            export_normals=True,
            export_texcoords=True,
            export_materials="EXPORT",
            export_image_format="AUTO",
            export_draco_mesh_compression_enable=False,
        )

    audit_glb(glb_path)
    total_bytes = glb_path.stat().st_size
    print(f"[Majorie] Exported {glb_path.name}: {total_bytes:,} bytes, {tri_count:,} tris")

    if not args.skip_dsm_check:
        verify_dsm_residual(glb_path, args.cache_dir, max_median_m=1.0)

    placements = {
        "landmark": "chateau_de_la_majorie_vidomnat",
        "kit": "landmarks/majorie_vidomnat",
        "coordinate_space": "sion_gltf_yup_meters",
        "reference": "swisstopo swissSURFACE3D 0.5m LiDAR DSM (bids 2648, 2694, 2727, 2737) + refs/closeups/majorie_burgenwelt.jpg + refs/valere_majorie.jpg",
        "replaces_cga_bids": REPLACES_CGA_BIDS,
        "replaces_notes": "Suppress RCGA Majorie/Vidomnat keeps (2648 Musee d'Art wing, 2694 Main Keep, 2727 East Wing, 2737 Front Gatehouse).",
        "total_bytes": total_bytes,
        "total_tris": tri_count,
        "placements": [
            {
                "kit": "landmarks/majorie_vidomnat",
                "asset": "majorie_vidomnat",
                "glb": "majorie_vidomnat.glb",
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
                "note": "LiDAR-fitted Chateau de la Majorie & Vidomnat: narrow SW-NE keep with dual crow-stepped gables & SE D-shaped stair turret, vaulted gatehouse loggia, east wing, L-shaped notched Musee d'Art with courtyard crow-stepped gable & banner, low stepped grey rubble terrace wall & east bastion",
            }
        ],
    }
    placements_path.write_text(json.dumps(placements, indent=2), encoding="utf-8")
    print(f"[Majorie] Wrote {placements_path}")


if __name__ == "__main__":
    main()
