#!/usr/bin/env python3
"""Deterministic Blender 5.3.1 generator for Château de la Majorie & Vidomnat (Sion, Valais).

Tier 4 Grade A architectural build fitted against:
  - swisstopo swissSURFACE3D 0.5m Class-6/Class-2 LiDAR DSM (bids 2648, 2694, 2727, 2737)
  - refs/valere_majorie.jpg + refs/closeups/majorie_burgenwelt.jpg
  - Wikimedia Commons geotagged photos (Sion-musée-1.jpg, Majorie Castle gate/yard, Entrée du Musée d'art)

World anchor (glTF Y-up): (-124.0, 60.0, -268.0), yawDeg = 0.0 (world-aligned local meters).
Replaces 4 RCGA buildings via `replaces_cga_bids = [2648, 2694, 2727, 2737]`:
  * bid=2694: Main Vidomnat Keep — narrow tall rectangular tower oriented SW-NE (u_k=(0.8829,-0.4695)),
              alternating dressed Valais limestone corner quoins, dual crow-stepped gables capped with dark
              Valais slate coping slabs, steep ardoise roof with zinc ridge cap, gutters, downspouts,
              snow-guard rail, crisp triangular-cheek slate dormer, detailed SW gable-apex stone chimney,
              Gothic/Renaissance stone cross-mullioned SE windows with warm timber casements, authentic
              defensive NE gable slits, and smooth 24-segment D-shaped stair turret with curved zinc eave.
  * bid=2737: Front Gatehouse & True Barrel-Vaulted Loggia — stone-gabled wing with corner quoins,
              T-lintel front slit window, exposed timber purlin ends, true recessed hollow semicircular
              stone voussoir barrel-vault archway with interior steps & oak doorway, shuttered courtyard
              window, and stepped exterior stone staircase descending into the east garden.
  * bid=2727: East Connecting Wing — stepped dark Valais slate roofs with zinc step-flashing, timber eave
              rafters, gutters, chimney, and authentic recessed medieval barred/shuttered openings.
  * bid=2648: Musée d'Art du Valais — L-shaped notched stone wing with corner quoins, transverse-ridge
              NE wing (crow-stepped SE courtyard gable with twin attic oculi, paired timber-mullioned windows,
              recessed multi-level gallery notch, dark-steel museum entrance ramp with balustrades over a
              Valais cobblestone entry apron) stepping down into the longitudinal-ridge SW wing (crow-stepped
              SW gable, flush stone surrounds with wrought-iron lower grilles, crisp cobalt-blue "musée d'art"
              vertical banner on steel standoffs, zinc valley flashing, gutters & downspouts).
  * Foreground: Lush alpine-green left courtyard lawn (with stone curbing, museum flagstone pad & red
              courtyard sculpture bench), crenellated left terrace wall with slate coping, flush round
              corner bastion turret enclosing the green east garden terrace with tall wrought-iron barred
              bastion window, loophole-slit east wall, diagonal slate-capped cliff buttress, and layered
              Valais gneiss/schist bedrock cliff skirts.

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
    ny = dy  # OpenGL +Y up (Blender / glTF normal map convention)
    nz = np.ones_like(height)
    inv_len = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
    rgb = np.stack([(nx * inv_len) * 0.5 + 0.5, (ny * inv_len) * 0.5 + 0.5, (nz * inv_len) * 0.5 + 0.5], axis=-1)
    return np.clip(rgb, 0.0, 1.0)


def _save_image_compact(arr: np.ndarray, path: Path, quality: int = 82, is_data: bool = False):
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
    out: dict[str, dict[str, Path]] = {}

    def save_set(
        key: str,
        base_rgb: np.ndarray,
        height: np.ndarray,
        rough: np.ndarray,
        norm_str: float = 3.6,
        q: int = 78,
        q_norm: int = 68,
        q_rough: int = 64,
        rough_target: int = 128,
    ):
        p_b = tex_dir / f"{key}_base.jpg"
        p_n = tex_dir / f"{key}_norm.jpg"
        p_r = tex_dir / f"{key}_rough.jpg"
        _save_image_compact(base_rgb, p_b, quality=q, is_data=False)
        _save_image_compact(_height_to_normal(height, norm_str), p_n, quality=q_norm, is_data=True)
        # Downsample roughness to <=rough_target px (glTF packs metallicRoughness as PNG)
        rh, rw = rough.shape
        step_r = max(1, min(rh, rw) // rough_target)
        r_small = rough[::step_r, ::step_r]
        r3 = np.repeat(np.clip(r_small, 0.05, 0.99)[..., None], 3, axis=-1)
        _save_image_compact(r3, p_r, quality=q_rough, is_data=True)
        out[key] = {"base": p_b, "norm": p_n, "rough": p_r}

    # 1. Authentic Finely-Coursed Valais Schist & Fieldstone Rubble (512x512 -> ~120 px/m!)
    #    Matches wikimedia_00_28685281.jpg, wikimedia_04_64662459.jpg & majorie_burgenwelt.jpg:
    #    tight horizontal flat Valais schist/limestone slabs, warm buff-taupe mortar, subtle lime-wash
    #    remnant smears, broad tonal aging clouds, and crisp vertical rain runoff!
    S = 512
    yy = np.arange(S)[:, None] / float(S)
    xx = np.arange(S)[None, :] / float(S)

    def make_valais_rubble(
        key: str,
        rows: int,
        cols: int,
        seed_base: int,
        mean_tone: float,
        rgb_mult: tuple[float, float, float],
        mortar_rgb_val: tuple[float, float, float],
        streak_amt: float = 0.12,
        moss_amt: float = 0.08,
        wash_amt: float = 0.34,
        warp_scale: float = 0.56,
        norm_str: float = 4.6,
        q: int = 80,
    ):
        rng = np.random.default_rng(seed_base + 2)
        # Variable course heights mixing thicker fieldstone courses and thin horizontal schist leveling courses
        row_h_weights = rng.uniform(0.55, 1.52, size=rows).astype(np.float32)
        row_h_weights /= row_h_weights.sum()
        row_edges = np.concatenate([[0.0], np.cumsum(row_h_weights)])

        # Gentle dual-scale organic course undulation (keeps horizontal schist lamination readable!)
        warp_y = (
            (_fbm(S, S, 5, 4, seed_base) - 0.5) * (warp_scale / float(rows))
            + (_fbm(S, S, 16, 3, seed_base + 9) - 0.5) * (0.24 / float(rows))
        )
        warp_x = (
            (_fbm(S, S, 6, 4, seed_base + 1) - 0.5) * (warp_scale * 0.72)
            + (_fbm(S, S, 18, 2, seed_base + 10) - 0.5) * 0.22
        )
        yy_w = (yy + warp_y) % 1.0
        ri = np.clip(np.searchsorted(row_edges, yy_w, side="right") - 1, 0, rows - 1).astype(np.int32)
        rf = (yy_w - row_edges[ri]) / np.maximum(row_h_weights[ri], 1e-4)

        row_off = rng.random(rows).astype(np.float32)
        row_scale = rng.uniform(0.72, 1.38, size=rows).astype(np.float32)
        cx = (xx * row_scale[ri] + row_off[ri]) * cols + warp_x
        ci = np.floor(cx).astype(np.int32) % cols
        cf = cx - np.floor(cx)

        blk_val = rng.random((rows, cols)).astype(np.float32)
        blk_wrm = rng.random((rows, cols)).astype(np.float32)
        blk_gry = rng.random((rows, cols)).astype(np.float32)
        blk_h = rng.random((rows, cols)).astype(np.float32)

        n_grain = _fbm(S, S, 36, 4, seed_base + 3)
        n_micro = _tileable_value_noise(S, S, 96, 96, seed_base + 12)
        n_macro = _fbm(S, S, 3, 4, seed_base + 4)
        n_blotch = _fbm(S, S, 7, 3, seed_base + 5)

        j_jit = (n_grain - 0.5) * 0.055
        m_y = np.clip(1.0 - (np.minimum(rf, 1.0 - rf) + j_jit) / 0.155, 0.0, 1.0)
        m_x = np.clip(1.0 - (np.minimum(cf, 1.0 - cf) + j_jit) / 0.095, 0.0, 1.0)
        mortar = np.maximum(m_y, m_x)

        # Weathered pale-buff lime-mortar wash / remnant crépis blotches (iconic Majorie stone patina!)
        lime_wash = np.clip((_fbm(S, S, 4, 3, seed_base + 11) - 0.52) * 1.65, 0.0, wash_amt)
        n_streak_lo = _tileable_value_noise(S, S, 2, 18, seed_base + 6)
        n_streak_hi = _tileable_value_noise(S, S, 5, 42, seed_base + 7)
        streaks = np.clip((n_streak_lo * 0.56 + n_streak_hi * 0.44 - 0.46) * 1.35, 0.0, 1.0) * streak_amt
        lichen = np.clip((_fbm(S, S, 10, 3, seed_base + 8) - 0.58) * 1.7, 0.0, moss_amt)

        tone = (
            mean_tone
            + 0.145 * (blk_val[ri, ci] - 0.5)
            + 0.135 * (n_macro - 0.5)
            + 0.075 * (n_blotch - 0.5)
            + 0.055 * (n_grain - 0.5)
            + 0.025 * (n_micro - 0.5)
            - streaks
        )
        wrm = blk_wrm[ri, ci]
        gry = blk_gry[ri, ci]
        stone_rgb = np.stack([
            tone * (rgb_mult[0] + 0.08 * wrm - 0.06 * gry) + lichen * 0.06,
            tone * (rgb_mult[1] + 0.04 * wrm - 0.03 * gry) + lichen * 0.09,
            tone * (rgb_mult[2] - 0.05 * wrm + 0.07 * gry) + lichen * 0.04,
        ], axis=-1)

        # Soft weathered lime-mortar remnant smear over stones
        wash_rgb = np.array([0.48, 0.45, 0.40], dtype=np.float32) * (0.88 + 0.20 * n_grain[..., None])
        stone_rgb = stone_rgb * (1.0 - lime_wash[..., None] * 0.46) + wash_rgb * (lime_wash[..., None] * 0.46)

        mortar_rgb = np.array(mortar_rgb_val, dtype=np.float32) * (0.82 + 0.24 * n_grain[..., None])
        base_st = stone_rgb * (1.0 - mortar[..., None] * 0.68) + mortar_rgb * (mortar[..., None] * 0.68)
        h_st = (0.44 + 0.34 * blk_h[ri, ci] + 0.22 * n_grain + 0.08 * n_micro) * (1.0 - mortar * 0.84)
        r_st = np.clip(0.87 + 0.07 * n_grain + 0.05 * mortar + streaks * 0.08, 0.80, 0.99)
        save_set(key, base_st, h_st, r_st, norm_str=norm_str, q=q)
        return base_st, h_st, r_st

    # 1a. Musée d'Art Wing: warm sunlit Valais buff-ochre/grey finely-coursed schist rubble
    base_st, h_st, r_st = make_valais_rubble(
        "valais_rubble_musee", rows=36, cols=16, seed_base=101,
        mean_tone=0.45, rgb_mult=(1.07, 1.01, 0.89), mortar_rgb_val=(0.24, 0.24, 0.24),
        streak_amt=0.11, moss_amt=0.06, wash_amt=0.38, warp_scale=0.52, norm_str=4.9, q=78,
    )
    # 1b. Main Vidomnat Keep: sunlit warm limestone-schist fieldstone with cool alpine mortar
    make_valais_rubble(
        "valais_rubble_keep", rows=34, cols=15, seed_base=115,
        mean_tone=0.47, rgb_mult=(1.06, 1.01, 0.90), mortar_rgb_val=(0.25, 0.25, 0.26),
        streak_amt=0.12, moss_amt=0.06, wash_amt=0.36, warp_scale=0.54, norm_str=4.8, q=78,
    )
    # 1c. Stair Turret, Front Gatehouse & East Wing: weathered warm-taupe alpine rubble
    make_valais_rubble(
        "valais_rubble_turret", rows=38, cols=16, seed_base=131,
        mean_tone=0.43, rgb_mult=(1.05, 1.00, 0.90), mortar_rgb_val=(0.22, 0.23, 0.24),
        streak_amt=0.13, moss_amt=0.09, wash_amt=0.40, warp_scale=0.58, norm_str=5.0, q=78,
    )
    # 1d. Garden Terrace Wall & Round Bastion: rougher dry-laid Valais rubble with moss & weather patina
    make_valais_rubble(
        "valais_rubble_rampart", rows=28, cols=13, seed_base=147,
        mean_tone=0.43, rgb_mult=(1.04, 1.00, 0.90), mortar_rgb_val=(0.20, 0.21, 0.23),
        streak_amt=0.15, moss_amt=0.16, wash_amt=0.32, warp_scale=0.66, norm_str=5.2, q=78,
    )

    # 2. Deeper weathered mossy rubble stone for cliff plinths & shaded reveals (512x512)
    S5 = 512
    yy5 = np.arange(S5)[:, None] / float(S5)
    xx5 = np.arange(S5)[None, :] / float(S5)
    base_st5 = base_st[::1, ::1][:S5, :S5]
    h_st5 = h_st[:S5, :S5]
    r_st5 = r_st[:S5, :S5]
    moss = np.clip((_fbm(S5, S5, 5, 3, 121) - 0.42) * 1.55, 0.0, 0.38)
    base_dk = np.stack([
        base_st5[..., 0] * 0.70 * (1.0 - moss) + 0.13 * moss,
        base_st5[..., 1] * 0.70 * (1.0 - moss) + 0.17 * moss,
        base_st5[..., 2] * 0.72 * (1.0 - moss) + 0.10 * moss,
    ], axis=-1)
    r_dk = np.clip(r_st5 + 0.05, 0.86, 0.99)
    save_set("valais_rubble_dark", base_dk, h_st5, r_dk, norm_str=4.6, q=76)

    # 2b. Weathered Valais Alpine Gneiss/Schist Bedrock (512x512, natural geological strata — ZERO dark drawn squiggle lines!)
    nr1 = _fbm(S5, S5, 4, 4, 151)
    nr2 = _fbm(S5, S5, 10, 4, 152)
    nr3 = _fbm(S5, S5, 24, 4, 153)
    nr_fine = _tileable_value_noise(S5, S5, 72, 72, 156)
    # Soft organic alpine schist rock strata & subtle geological shadow crevices (no hard binary crack loops!)
    strata = np.sin((yy5 * 6.0 + xx5 * 1.8 + nr1 * 2.4) * math.pi * 2.0) * 0.5 + 0.5
    ridge_a = 1.0 - np.abs(_fbm(S5, S5, 8, 3, 157) - 0.5) * 2.0
    crevice = np.clip((ridge_a - 0.72) / 0.28, 0.0, 1.0) ** 1.6 * 0.42
    cliff_moss = np.clip((_fbm(S5, S5, 6, 3, 154) - 0.56) * 1.55, 0.0, 0.24)
    ochre_vein = np.clip((_fbm(S5, S5, 5, 3, 155) - 0.48) * 1.35, 0.0, 0.34)
    rk_tone = 0.28 + 0.14 * (nr1 - 0.5) + 0.11 * (nr2 - 0.5) + 0.07 * (strata - 0.5) + 0.06 * (nr3 - 0.5) + 0.03 * (nr_fine - 0.5)
    base_rk = np.stack([
        (rk_tone * (1.03 + 0.12 * ochre_vein) * (1.0 - cliff_moss) + 0.14 * cliff_moss) * (1.0 - crevice),
        (rk_tone * (1.00 + 0.06 * ochre_vein) * (1.0 - cliff_moss) + 0.18 * cliff_moss) * (1.0 - crevice),
        (rk_tone * (0.93 - 0.05 * ochre_vein) * (1.0 - cliff_moss) + 0.10 * cliff_moss) * (1.0 - crevice * 0.88),
    ], axis=-1)
    h_rk = (0.44 + 0.24 * nr2 + 0.18 * strata + 0.16 * nr3 + 0.08 * nr_fine) * (1.0 - crevice * 1.15)
    r_rk = np.clip(0.90 + 0.07 * nr3 + 0.03 * crevice, 0.86, 0.99)
    save_set("valais_cliff_rock", base_rk, h_rk, r_rk, norm_str=5.3, q=78)

    # 3. Muted Weathered Dressed Valais Limestone Trim & Corner Quoins (512x512)
    #    Blends organically with rubble masonry (NO stark bright-white picture frames!)
    n1 = _fbm(S5, S5, 7, 4, 141)
    n2 = _fbm(S5, S5, 24, 3, 142)
    chisel = 0.5 + 0.5 * np.sin((xx5 * 56.0 + n2 * 0.65) * math.pi * 2.0)
    rows_t = 6
    ry_t = yy5 * rows_t
    ri_t = np.floor(ry_t).astype(np.int32)
    rf_t = ry_t - ri_t
    rng_t = np.random.default_rng(144)
    t_blk = rng_t.random(rows_t).astype(np.float32)
    seam_t = np.clip(1.0 - np.minimum(rf_t, 1.0 - rf_t) / 0.034, 0.0, 1.0)
    tone_t = 0.47 + 0.08 * (t_blk[ri_t] - 0.5) + 0.10 * (n1 - 0.5) + 0.05 * (n2 - 0.5)
    st_t = np.clip((_tileable_value_noise(S5, S5, 3, 22, 143) - 0.46) * 0.42, 0.0, 0.16)
    base_t = np.stack([
        tone_t * 1.04 - st_t * 0.28,
        tone_t * 1.00 - st_t * 0.27,
        tone_t * 0.90 - st_t * 0.23,
    ], axis=-1) * (1.0 - seam_t[..., None] * 0.36)
    h_t = 0.55 + 0.22 * n2 + 0.06 * chisel - 0.44 * seam_t
    r_t = 0.85 + 0.10 * n1 + 0.04 * seam_t
    save_set("cut_limestone_trim", base_t, h_t, r_t, norm_str=2.9, q=78)

    # 3b. Weathered Courtyard Plaster-Remnant / Gatehouse Loggia Stone Render (512x512)
    np1 = _fbm(S5, S5, 4, 4, 161)
    np2 = _fbm(S5, S5, 16, 4, 162)
    np_grit = _tileable_value_noise(S5, S5, 84, 84, 163)
    p_st = np.clip((_tileable_value_noise(S5, S5, 3, 26, 164) - 0.46) * 0.48, 0.0, 0.18)
    ptone = 0.48 + 0.14 * (np1 - 0.5) + 0.08 * (np2 - 0.5) + 0.04 * (np_grit - 0.5) - p_st * 0.40
    base_pl = np.stack([ptone * 1.04, ptone * 1.00, ptone * 0.91], axis=-1)
    h_pl = 0.48 + 0.22 * np2 + 0.24 * np_grit - 0.10 * p_st
    r_pl = 0.90 + 0.07 * np_grit
    save_set("weathered_plaster", base_pl, h_pl, r_pl, norm_str=3.2, q=76)

    # 4. Crisp Layered Dark Valais Slate Roof (Ardoise, 640x640)
    #    Finer horizontal slate courses with blue-silver alpine sky sheen & weathered lichen
    sr, sc = 30, 18
    ry_s = yy * sr
    ri_s = np.floor(ry_s).astype(np.int32)
    rf_s = ry_s - ri_s
    cx_s = xx * sc + (ri_s % 2) * 0.5
    ci_s = np.floor(cx_s).astype(np.int32) % sc
    cf_s = cx_s - np.floor(cx_s)
    rng_s = np.random.default_rng(171)
    s_var = rng_s.random((sr, sc)).astype(np.float32)
    s_tint = rng_s.random((sr, sc)).astype(np.float32)
    ns = _fbm(S, S, 10, 4, 172)
    ns_micro = _fbm(S, S, 36, 2, 173)
    gap_y = np.clip(1.0 - rf_s / 0.125, 0.0, 1.0)
    gap_x = np.clip(1.0 - np.minimum(cf_s, 1.0 - cf_s) / 0.052, 0.0, 1.0)
    edge_sh = np.maximum(gap_y * 0.78, gap_x * 0.56)
    dust = np.clip((_fbm(S, S, 5, 3, 174) - 0.54) * 1.15, 0.0, 0.18)
    lichen_s = np.clip((_fbm(S, S, 9, 3, 175) - 0.68) * 1.35, 0.0, 0.14)
    sv = 0.225 + 0.105 * (s_var[ri_s, ci_s] - 0.5) + 0.060 * (ns - 0.5)
    bt = s_tint[ri_s, ci_s]
    base_s = np.stack([
        sv * (0.93 + 0.07 * bt) + dust * 0.17 + lichen_s * 0.15,
        sv * (0.99 + 0.05 * bt) + dust * 0.18 + lichen_s * 0.17,
        sv * (1.16 + 0.08 * (1.0 - bt)) + dust * 0.22 + lichen_s * 0.09,
    ], axis=-1) * (1.0 - edge_sh[..., None] * 0.56)
    h_s = (0.32 + 0.48 * rf_s + 0.14 * s_var[ri_s, ci_s] + 0.09 * ns_micro) * (1.0 - gap_x * 0.68)
    r_s = 0.34 + 0.16 * ns + 0.13 * (1.0 - s_var[ri_s, ci_s]) + 0.18 * edge_sh
    save_set("valais_slate_roof", base_s, h_s, r_s, norm_str=4.2, q=82)

    # 5. Deep Dark Reflective Medieval Paned Window Glass (256x256)
    SG = 256
    gy_g = np.arange(SG)[:, None] / float(SG)
    gx_g = np.arange(SG)[None, :] / float(SG)
    ng = _fbm(SG, SG, 6, 3, 201)
    edge_x = np.clip(np.minimum(gx_g, 1.0 - gx_g) / 0.16, 0.22, 1.0)
    edge_top = np.clip(gy_g / 0.26, 0.18, 1.0)
    recess_ao = edge_x * edge_top
    sky_g = np.clip(1.0 - gy_g * 0.92, 0.08, 0.85)
    munt_x = np.clip(1.0 - np.minimum(np.abs(gx_g - 0.5), np.minimum(gx_g, 1.0 - gx_g)) / 0.032, 0.0, 1.0)
    munt_y = np.maximum(
        np.clip(1.0 - np.abs(gy_g - 0.34) / 0.026, 0.0, 1.0),
        np.clip(1.0 - np.abs(gy_g - 0.67) / 0.026, 0.0, 1.0),
    )
    munt = np.maximum(munt_x, munt_y)
    glass_rgb = np.stack([
        (0.010 + 0.028 * sky_g + 0.008 * ng) * recess_ao,
        (0.014 + 0.035 * sky_g + 0.009 * ng) * recess_ao,
        (0.022 + 0.048 * sky_g + 0.014 * ng) * recess_ao,
    ], axis=-1)
    munt_rgb = np.array([0.11, 0.085, 0.062], dtype=np.float32)  # dark weathered oak inner muntin
    base_g = glass_rgb * (1.0 - munt[..., None]) + munt_rgb * munt[..., None]
    h_g = 0.32 + 0.58 * munt
    r_g = (0.12 + 0.07 * ng) * (1.0 - munt) + 0.82 * munt
    save_set("medieval_window_glass", base_g, h_g, r_g, norm_str=2.2, q=84)

    # 6. Lush Alpine Courtyard Manicured Lawn (512x512 — textured olive-emerald alpine grass with organic breakup!)
    nt1 = _fbm(S5, S5, 4, 4, 231)
    nt2 = _fbm(S5, S5, 18, 4, 232)
    nt3 = _tileable_value_noise(S5, S5, 96, 96, 235)
    mow = 0.5 + 0.5 * np.sin((xx5 * 6.0 + nt1 * 0.55) * math.pi * 2.0)
    clover = np.clip((_fbm(S5, S5, 7, 3, 233) - 0.46) * 1.9, 0.0, 0.44)
    earth_sp = np.clip((_fbm(S5, S5, 5, 3, 234) - 0.62) * 2.1, 0.0, 0.28)
    grass_r = 0.102 + 0.044 * (nt1 - 0.5) + 0.030 * (nt2 - 0.5) + 0.015 * (nt3 - 0.5) + 0.016 * mow + 0.032 * clover
    grass_g = 0.188 + 0.058 * (nt1 - 0.5) + 0.040 * (nt2 - 0.5) + 0.022 * (nt3 - 0.5) + 0.024 * mow + 0.026 * clover
    grass_b = 0.052 + 0.020 * (nt1 - 0.5) + 0.016 * (nt2 - 0.5) + 0.010 * (nt3 - 0.5) + 0.008 * clover
    earth_r, earth_g, earth_b = 0.165, 0.152, 0.098
    base_turf = np.stack([
        grass_r * (1.0 - earth_sp) + earth_r * earth_sp,
        grass_g * (1.0 - earth_sp) + earth_g * earth_sp,
        grass_b * (1.0 - earth_sp) + earth_b * earth_sp,
    ], axis=-1)
    h_turf = 0.40 + 0.28 * nt2 + 0.24 * nt3 + 0.12 * nt1
    r_turf = 0.89 + 0.08 * nt2
    save_set("courtyard_turf", base_turf, h_turf, r_turf, norm_str=3.4, q=80)

    # 6b. Valais Granite/Porphyry Cobblestone & Stone Flag Courtyard Paving (256x256)
    SC = 256
    yyc = np.arange(SC)[:, None] / float(SC)
    xxc = np.arange(SC)[None, :] / float(SC)
    cr, cc = 14, 14
    ry_c = yyc * cr + (_fbm(SC, SC, 6, 2, 241) - 0.5) * 0.22
    ri_c = np.floor(ry_c).astype(np.int32) % cr
    rf_c = ry_c - np.floor(ry_c)
    cx_c = xxc * cc + (ri_c % 2) * 0.5 + (_fbm(SC, SC, 6, 2, 242) - 0.5) * 0.20
    ci_c = np.floor(cx_c).astype(np.int32) % cc
    cf_c = cx_c - np.floor(cx_c)
    rng_c = np.random.default_rng(243)
    c_val = rng_c.random((cr, cc)).astype(np.float32)
    c_wrm = rng_c.random((cr, cc)).astype(np.float32)
    nc = _fbm(SC, SC, 16, 3, 244)
    cg = np.clip(1.0 - np.minimum(np.minimum(rf_c, 1.0 - rf_c) / 0.14, np.minimum(cf_c, 1.0 - cf_c) / 0.14), 0.0, 1.0)
    ct = 0.36 + 0.13 * (c_val[ri_c, ci_c] - 0.5) + 0.06 * (nc - 0.5)
    cw = c_wrm[ri_c, ci_c]
    base_cb = np.stack([
        ct * (1.03 + 0.05 * cw),
        ct * (1.00 + 0.02 * cw),
        ct * (0.94 - 0.04 * cw),
    ], axis=-1) * (1.0 - cg[..., None] * 0.52) + np.array([0.16, 0.16, 0.15], dtype=np.float32) * (cg[..., None] * 0.52)
    h_cb = (0.55 + 0.25 * c_val[ri_c, ci_c] + 0.15 * nc) * (1.0 - cg * 0.80)
    r_cb = 0.80 + 0.12 * nc + 0.06 * cg
    save_set("courtyard_cobble", base_cb, h_cb, r_cb, norm_str=4.0, q=80)

    # 7. Aged Dark Oak Timber (doors & shutters) + Warm Weathered Valais Larch/Oak Timber (window frames & eaves)
    SO = 256
    xo = np.arange(SO)[None, :] / float(SO)
    grain_o = _tileable_value_noise(SO, SO, 3, 42, 261) * 0.6 + _fbm(SO, SO, 16, 3, 262) * 0.4
    plank = np.clip(1.0 - np.minimum((xo * 6.0) % 1.0, 1.0 - ((xo * 6.0) % 1.0)) / 0.05, 0.0, 1.0)
    base_oak = np.stack([
        0.16 + 0.05 * (grain_o - 0.5),
        0.105 + 0.035 * (grain_o - 0.5),
        0.065 + 0.025 * (grain_o - 0.5),
    ], axis=-1) * (1.0 - plank[..., None] * 0.48)
    h_oak = 0.55 + 0.25 * grain_o - 0.45 * plank
    r_oak = 0.78 + 0.14 * grain_o + 0.06 * plank
    save_set("aged_oak", base_oak, h_oak, r_oak, norm_str=2.8, q=80)

    base_wt = np.stack([
        0.28 + 0.06 * (grain_o - 0.5),
        0.19 + 0.04 * (grain_o - 0.5),
        0.115 + 0.03 * (grain_o - 0.5),
    ], axis=-1) * (1.0 - plank[..., None] * 0.22)
    save_set("window_timber", base_wt, h_oak, np.clip(r_oak - 0.08, 0.55, 0.92), norm_str=2.2, q=80)

    # 8. Crisp Cobalt-Blue Vertical "musée d'art" Banner (512x128 — matches valere_majorie.jpg!)
    SB_H, SB_W = 512, 128
    yb = np.arange(SB_H)[:, None] / float(SB_H)
    xb = np.arange(SB_W)[None, :] / float(SB_W)
    nb = _fbm(SB_H, SB_W, 8, 3, 291)
    fold = 0.93 + 0.07 * np.sin(xb * math.pi * 3.0 + yb * 2.0)
    base_bn = np.stack([
        (0.055 + 0.022 * (nb - 0.5)) * fold,
        (0.215 + 0.036 * (nb - 0.5)) * fold,
        (0.535 + 0.048 * (nb - 0.5)) * fold,
    ], axis=-1)
    glyph_mask = np.zeros((SB_H, SB_W), dtype=np.float32)
    glyph_mask[(yb > 0.05) & (yb < 0.072) & (xb > 0.18) & (xb < 0.82)] = 0.82
    glyph_mask[(yb > 0.088) & (yb < 0.102) & (xb > 0.28) & (xb < 0.72)] = 0.58
    glyph_mask[(yb > 0.93) & (yb < 0.95) & (xb > 0.20) & (xb < 0.80)] = 0.78
    glyph_pats = [
        (0.84, 0.044, "M"), (0.775, 0.038, "u"), (0.715, 0.036, "s"), (0.655, 0.038, "e"), (0.595, 0.038, "e"),
        (0.495, 0.040, "d"), (0.435, 0.018, "ap"), (0.375, 0.038, "a"), (0.315, 0.034, "r"), (0.255, 0.036, "t"),
    ]
    for yc, hs, gtype in glyph_pats:
        y0g, y1g = yc - hs * 0.5, yc + hs * 0.5
        in_y = (yb >= y0g) & (yb <= y1g)
        u_g = (xb - 0.28) / 0.44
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
        glyph_mask[in_box & st] = 0.88
    base_bn = base_bn * (1.0 - glyph_mask[..., None]) + np.array([0.88, 0.90, 0.92], dtype=np.float32) * glyph_mask[..., None]
    h_bn = 0.5 + 0.15 * nb
    r_bn = np.full((SB_H, SB_W), 0.84, dtype=np.float32)
    save_set("museum_banner", base_bn, h_bn, r_bn, norm_str=1.0, q=84)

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
        "rubble_rampart": _make_pbr_mat("majorie_rubble_rampart", t["valais_rubble_rampart"], spec=0.16),
        "rubble_dark": _make_pbr_mat("majorie_rubble_dark", t["valais_rubble_dark"], spec=0.15),
        "cliff_rock": _make_pbr_mat("majorie_cliff_rock", t["valais_cliff_rock"], spec=0.12),
        "trim": _make_pbr_mat("majorie_limestone_trim", t["cut_limestone_trim"], spec=0.20),
        "plaster": _make_pbr_mat("majorie_weathered_plaster", t["weathered_plaster"], spec=0.14),
        "slate": _make_pbr_mat("majorie_slate_roof", t["valais_slate_roof"], metallic=0.06, spec=0.64),
        "glass": _make_pbr_mat("majorie_window_glass", t["medieval_window_glass"], metallic=0.06, spec=0.62),
        "turf": _make_pbr_mat("majorie_courtyard_turf", t["courtyard_turf"], spec=0.06),
        "cobble": _make_pbr_mat("majorie_courtyard_cobble", t["courtyard_cobble"], spec=0.18),
        "oak": _make_pbr_mat("majorie_aged_oak", t["aged_oak"], spec=0.24),
        "timber": _make_pbr_mat("majorie_window_timber", t["window_timber"], spec=0.26),
        "banner": _make_pbr_mat("majorie_museum_banner", t["museum_banner"], spec=0.14),
        "zinc": _make_pbr_mat("majorie_weathered_zinc", base_col=(0.24, 0.26, 0.29, 1.0), metallic=0.68, roughness=0.44, spec=0.50),
        "iron": _make_pbr_mat("majorie_forged_iron", base_col=(0.06, 0.065, 0.075, 1.0), metallic=0.45, roughness=0.62, spec=0.35),
        "bench_red": _make_pbr_mat("majorie_courtyard_bench_red", base_col=(0.56, 0.06, 0.055, 1.0), metallic=0.05, roughness=0.36, spec=0.45),
        "shadow": _make_pbr_mat("majorie_shadow_recess", base_col=(0.015, 0.015, 0.018, 1.0), metallic=0.0, roughness=0.98, spec=0.0),
    }


# ---------------------------------------------------------------------------
# Clean BMesh Architectural Builder (world-scale UVs + vertex AO)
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

    def _emit_oriented(
        self,
        pts: Sequence[Sequence[float]],
        ctr: Vector,
        mat_key: str,
        uv_scale: float = 4.2,
        vcol=(1.0, 1.0, 1.0, 1.0),
        vcols=None,
        smooth: bool = False,
        explicit_uvs: Sequence[tuple[float, float]] | None = None,
    ):
        vb = [g2b(p) for p in pts]
        n = (vb[1] - vb[0]).cross(vb[2] - vb[0])
        fc = sum(vb, Vector((0.0, 0.0, 0.0))) / len(vb)
        if n.dot(fc - g2b(ctr)) < 0.0:
            pts = list(reversed(pts))
            if vcols is not None:
                vcols = list(reversed(vcols))
            if explicit_uvs is not None:
                explicit_uvs = list(reversed(explicit_uvs))
        self._add_face(pts, mat_key, uv_scale=uv_scale, vcol=vcol, vcols=vcols, explicit_uvs=explicit_uvs, smooth=smooth)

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

    def add_corner_quoins(
        self,
        cx: float,
        cz: float,
        u_dir: tuple[float, float],
        v_dir: tuple[float, float],
        u_corner: float,
        v_corner: float,
        u_in_sign: float,
        v_in_sign: float,
        y_bot: float,
        y_top: float,
        course_h: float = 0.56,
        long_len: float = 0.62,
        short_len: float = 0.34,
        proud: float = 0.045,
    ):
        """Alternating long-and-short dressed Valais limestone cornerstones (chaînages d'angle)."""
        y = y_bot
        idx = 0
        while y + 0.25 < y_top:
            h = min(course_h - 0.03, y_top - y)
            lu = long_len if (idx % 2 == 0) else short_len
            lv = short_len if (idx % 2 == 0) else long_len
            # Extend slightly outward by `proud` from corner edges and inward along both faces
            if u_in_sign > 0.0:
                ua, ub = u_corner - proud, u_corner + lu
            else:
                ua, ub = u_corner - lu, u_corner + proud
            if v_in_sign > 0.0:
                va, vb = v_corner - proud, v_corner + lv
            else:
                va, vb = v_corner - lv, v_corner + proud
            # Subtle per-course tonal variation for organic stone masonry
            shade = 0.84 + 0.12 * ((idx * 37) % 7) / 6.0
            frac_h = (y - y_bot) / max(y_top - y_bot, 1.0)
            ao = 0.82 + 0.16 * min(1.0, frac_h * 2.0)
            vc_b = (shade * ao * 0.96, shade * ao * 0.94, shade * ao * 0.90, 1.0)
            vc_t = (shade * ao * 1.03, shade * ao * 1.01, shade * ao * 0.96, 1.0)
            self.add_oriented_box(
                cx, cz, y, y + h,
                u_dir, v_dir, ua, ub, va, vb,
                "trim", uv_scale=2.2, vcol_bot=vc_b, vcol_top=vc_t, cap_bottom=True,
            )
            y += course_h
            idx += 1

    def add_pipe_vertical(
        self,
        cx: float,
        cz: float,
        u_dir: tuple[float, float],
        v_dir: tuple[float, float],
        u_pos: float,
        v_pos: float,
        y0: float,
        y1: float,
        radius: float = 0.055,
        mat_key: str = "zinc",
    ):
        """Slender zinc rainwater downspout with discrete wall-mounting collars."""
        px = cx + u_pos * u_dir[0] + v_pos * v_dir[0]
        pz = cz + u_pos * u_dir[1] + v_pos * v_dir[1]
        self.add_oriented_box(
            px, pz, y0, y1, u_dir, v_dir,
            -radius, radius, -radius, radius,
            mat_key, uv_scale=1.5, vcol_bot=(0.62, 0.64, 0.68, 1.0), vcol_top=(0.82, 0.84, 0.88, 1.0),
        )
        y = y0 + 2.2
        while y < y1 - 1.0:
            self.add_oriented_box(
                px, pz, y - 0.05, y + 0.05, u_dir, v_dir,
                -radius * 1.45, radius * 1.45, -radius * 1.45, radius * 1.45,
                "iron", uv_scale=1.0,
            )
            y += 3.2

    def add_eave_gutter_and_rafters(
        self,
        cx: float,
        cz: float,
        y_eave: float,
        u_dir: tuple[float, float],
        v_dir: tuple[float, float],
        u0: float,
        u1: float,
        v_eave: float,
        out_sign: float = 1.0,
        overhang: float = 0.28,
        add_snowguard: bool = True,
        add_rafters: bool = True,
    ):
        """Zinc half-round gutter, dark-iron snow-guard rail, and exposed weathered timber rafter tails."""
        v_lip = v_eave + out_sign * overhang
        # Zinc gutter trough along eave lip
        ga = v_lip + (0.0 if out_sign > 0 else -0.14)
        gb = v_lip + (0.14 if out_sign > 0 else 0.0)
        self.add_oriented_box(
            cx, cz, y_eave - 0.22, y_eave - 0.08,
            u_dir, v_dir, u0, u1, ga, gb,
            "zinc", uv_scale=2.0, vcol_bot=(0.56, 0.58, 0.62, 1.0), vcol_top=(0.82, 0.84, 0.88, 1.0),
            cap_bottom=True,
        )
        # Exposed weathered timber rafter tails under eave soffit
        if add_rafters:
            ra = v_eave - out_sign * 0.06
            rb = v_lip - out_sign * 0.02
            lo_v, hi_v = min(ra, rb), max(ra, rb)
            u_r = u0 + 0.45
            while u_r < u1 - 0.35:
                self.add_oriented_box(
                    cx, cz, y_eave - 0.28, y_eave - 0.14,
                    u_dir, v_dir, u_r - 0.055, u_r + 0.055, lo_v, hi_v,
                    "timber", uv_scale=1.5, vcol_bot=(0.68, 0.65, 0.62, 1.0), vcol_top=(0.86, 0.84, 0.80, 1.0),
                    cap_bottom=True,
                )
                u_r += 0.82
        # Alpine snow-guard rail just above the eave line
        if add_snowguard:
            v_sg = v_eave - out_sign * 0.18
            self.add_oriented_box(
                cx, cz, y_eave + 0.26, y_eave + 0.34,
                u_dir, v_dir, u0 + 0.35, u1 - 0.35, v_sg - 0.03, v_sg + 0.03,
                "iron", uv_scale=1.5,
            )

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
        add_gutters: bool = True,
    ):
        """Pitched Valais slate roof with slope-aligned UVs, zinc ridge cap, rafters, and gutters."""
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
        thick = 0.15

        # Slope-aligned UVs so slate shingle courses run strictly horizontal along the ridge!
        len_u = (eu1 - eu0) / 3.8
        s_len0 = math.hypot(v_ridge - ev0, y_ridge - ye0_ov) / 3.4
        s_len1 = math.hypot(ev1 - v_ridge, y_ridge - ye1_ov) / 3.4

        # -v slope (top + soffit + timber fascia)
        self._emit_oriented(
            [pt(eu0, ye0_ov, ev0), pt(eu1, ye0_ov, ev0), pt(eu1, y_ridge, v_ridge), pt(eu0, y_ridge, v_ridge)],
            ctr, mat_roof, explicit_uvs=[(0.0, 0.0), (len_u, 0.0), (len_u, s_len0), (0.0, s_len0)],
            vcols=[(0.88, 0.89, 0.92, 1.0), (0.88, 0.89, 0.92, 1.0), (1.0, 1.0, 1.0, 1.0), (1.0, 1.0, 1.0, 1.0)],
        )
        self._emit_oriented(
            [pt(eu0, ye0_ov - thick, ev0), pt(eu0, y_ridge - thick, v_ridge), pt(eu1, y_ridge - thick, v_ridge), pt(eu1, ye0_ov - thick, ev0)],
            ctr, "timber", 3.2, (0.58, 0.56, 0.54, 1.0),
        )
        self._emit_oriented(
            [pt(eu0, ye0_ov - thick, ev0), pt(eu1, ye0_ov - thick, ev0), pt(eu1, ye0_ov, ev0), pt(eu0, ye0_ov, ev0)],
            ctr, "timber", 2.8, (0.68, 0.66, 0.64, 1.0),
        )

        # +v slope (top + soffit + timber fascia)
        self._emit_oriented(
            [pt(eu1, ye1_ov, ev1), pt(eu0, ye1_ov, ev1), pt(eu0, y_ridge, v_ridge), pt(eu1, y_ridge, v_ridge)],
            ctr, mat_roof, explicit_uvs=[(0.0, 0.0), (len_u, 0.0), (len_u, s_len1), (0.0, s_len1)],
            vcols=[(0.88, 0.89, 0.92, 1.0), (0.88, 0.89, 0.92, 1.0), (1.0, 1.0, 1.0, 1.0), (1.0, 1.0, 1.0, 1.0)],
        )
        self._emit_oriented(
            [pt(eu1, ye1_ov - thick, ev1), pt(eu1, y_ridge - thick, v_ridge), pt(eu0, y_ridge - thick, v_ridge), pt(eu0, ye1_ov - thick, ev1)],
            ctr, "timber", 3.2, (0.58, 0.56, 0.54, 1.0),
        )
        self._emit_oriented(
            [pt(eu1, ye1_ov - thick, ev1), pt(eu0, ye1_ov - thick, ev1), pt(eu0, ye1_ov, ev1), pt(eu1, ye1_ov, ev1)],
            ctr, "timber", 2.8, (0.68, 0.66, 0.64, 1.0),
        )

        # Gable end walls
        y_min_e = min(y_eave_v0, y_eave_v1)
        if abs(y_eave_v0 - y_eave_v1) < 1e-3:
            if cap_u0:
                self._emit_oriented([pt(u0, y_eave_v0, v0), pt(u0, y_eave_v1, v1), pt(u0, y_ridge, v_ridge)], ctr, mat_gable, 4.4, (0.94, 0.94, 0.93, 1.0))
            if cap_u1:
                self._emit_oriented([pt(u1, y_eave_v1, v1), pt(u1, y_eave_v0, v0), pt(u1, y_ridge, v_ridge)], ctr, mat_gable, 4.4, (0.94, 0.94, 0.93, 1.0))
        else:
            if cap_u0:
                pts0 = [pt(u0, y_min_e, v0), pt(u0, y_min_e, v1)]
                if y_eave_v1 > y_min_e + 1e-3:
                    pts0.append(pt(u0, y_eave_v1, v1))
                pts0.append(pt(u0, y_ridge, v_ridge))
                if y_eave_v0 > y_min_e + 1e-3:
                    pts0.append(pt(u0, y_eave_v0, v0))
                self._emit_oriented(pts0, ctr, mat_gable, 4.4, (0.94, 0.94, 0.93, 1.0))
            if cap_u1:
                pts1 = [pt(u1, y_min_e, v1), pt(u1, y_min_e, v0)]
                if y_eave_v0 > y_min_e + 1e-3:
                    pts1.append(pt(u1, y_eave_v0, v0))
                pts1.append(pt(u1, y_ridge, v_ridge))
                if y_eave_v1 > y_min_e + 1e-3:
                    pts1.append(pt(u1, y_eave_v1, v1))
                self._emit_oriented(pts1, ctr, mat_gable, 4.4, (0.94, 0.94, 0.93, 1.0))

        # Crisp galvanized zinc ridge flashing (replaces chunky beige stone box!)
        if ridge_cap:
            self.add_oriented_box(
                cx, cz, y_ridge - 0.02, y_ridge + 0.11,
                u_dir, v_dir, eu0, eu1, v_ridge - 0.11, v_ridge + 0.11,
                "zinc", uv_scale=2.2, vcol_bot=(0.74, 0.76, 0.80, 1.0), vcol_top=(0.90, 0.92, 0.95, 1.0),
            )

        # Exposed timber purlin ends when roof overhangs gable ends
        if overhang_u > 0.08:
            for pu_face in (u0, u1):
                u_out_a = pu_face - overhang_u if pu_face == u0 else pu_face
                u_out_b = pu_face if pu_face == u0 else pu_face + overhang_u
                for pv_p, py_p in (
                    (v_ridge, y_ridge - 0.24),
                    (0.5 * (v0 + v_ridge), 0.5 * (y_eave_v0 + y_ridge) - 0.20),
                    (0.5 * (v1 + v_ridge), 0.5 * (y_eave_v1 + y_ridge) - 0.20),
                ):
                    self.add_oriented_box(
                        cx, cz, py_p - 0.09, py_p + 0.09,
                        u_dir, v_dir, u_out_a, u_out_b, pv_p - 0.08, pv_p + 0.08,
                        "timber", uv_scale=1.5, cap_bottom=True,
                    )

        if add_gutters and overhang_v >= 0.20:
            self.add_eave_gutter_and_rafters(cx, cz, y_eave_v0, u_dir, v_dir, eu0, eu1, v0, out_sign=-1.0, overhang=overhang_v)
            self.add_eave_gutter_and_rafters(cx, cz, y_eave_v1, u_dir, v_dir, eu0, eu1, v1, out_sign=1.0, overhang=overhang_v)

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
        add_flashing: bool = True,
    ):
        """Rectangular stone volume with a single-pitch Valais slate shed roof, zinc flashing & timber rafters."""
        ux, uz = u_dir
        vx, vz = v_dir

        def pt(u: float, y: float, v: float):
            return (cx + u * ux + v * vx, y, cz + u * uz + v * vz)

        ctr = Vector(pt(0.5 * (u0 + u1), 0.5 * (y_bot + min(y_top_u0, y_top_u1)), 0.5 * (v0 + v1)))
        vc_b = (0.76, 0.75, 0.73, 1.0)
        vc_t = (0.96, 0.95, 0.93, 1.0)
        self._emit_oriented([pt(u0, y_bot, v0), pt(u1, y_bot, v0), pt(u1, y_top_u1, v0), pt(u0, y_top_u0, v0)], ctr, mat_wall, 4.4, vcols=[vc_b, vc_b, vc_t, vc_t])
        self._emit_oriented([pt(u1, y_bot, v1), pt(u0, y_bot, v1), pt(u0, y_top_u0, v1), pt(u1, y_top_u1, v1)], ctr, mat_wall, 4.4, vcols=[vc_b, vc_b, vc_t, vc_t])
        self._emit_oriented([pt(u0, y_bot, v1), pt(u0, y_bot, v0), pt(u0, y_top_u0, v0), pt(u0, y_top_u0, v1)], ctr, mat_wall, 4.4, vcols=[vc_b, vc_b, vc_t, vc_t])
        self._emit_oriented([pt(u1, y_bot, v0), pt(u1, y_bot, v1), pt(u1, y_top_u1, v1), pt(u1, y_top_u1, v0)], ctr, mat_wall, 4.4, vcols=[vc_b, vc_b, vc_t, vc_t])

        span = max(u1 - u0, 0.2)
        slope = (y_top_u1 - y_top_u0) / span
        eu0, eu1 = u0 - overhang * 0.2, u1 + overhang
        ev0, ev1 = v0 - overhang, v1 + overhang
        y0_r = y_top_u0 + slope * (eu0 - u0) + 0.16
        y1_r = y_top_u0 + slope * (eu1 - u0) + 0.16
        th = 0.16

        # Slope-aligned slate UVs (courses run parallel to eave v!)
        len_v = (ev1 - ev0) / 3.8
        s_len = math.hypot(eu1 - eu0, y0_r - y1_r) / 3.4
        self._emit_oriented(
            [pt(eu1, y1_r, ev0), pt(eu1, y1_r, ev1), pt(eu0, y0_r, ev1), pt(eu0, y0_r, ev0)],
            ctr, mat_roof, explicit_uvs=[(0.0, 0.0), (len_v, 0.0), (len_v, s_len), (0.0, s_len)],
        )
        self._emit_oriented([pt(eu1, y1_r - th, ev0), pt(eu1, y1_r - th, ev1), pt(eu1, y1_r, ev1), pt(eu1, y1_r, ev0)], ctr, "timber", 2.8, (0.68, 0.66, 0.64, 1.0))
        self._emit_oriented([pt(eu0, y0_r - th, ev0), pt(eu1, y1_r - th, ev0), pt(eu1, y1_r, ev0), pt(eu0, y0_r, ev0)], ctr, "timber", 2.8, (0.68, 0.66, 0.64, 1.0))
        self._emit_oriented([pt(eu1, y1_r - th, ev1), pt(eu0, y0_r - th, ev1), pt(eu0, y0_r, ev1), pt(eu1, y1_r, ev1)], ctr, "timber", 2.8, (0.68, 0.66, 0.64, 1.0))

        # Zinc gutter along lower eave (eu1) + zinc wall-step flashing at top junction (eu0)
        if add_flashing:
            self.add_oriented_box(
                cx, cz, y1_r - 0.20, y1_r - 0.06,
                u_dir, v_dir, eu1, eu1 + 0.13, ev0, ev1,
                "zinc", uv_scale=2.0, cap_bottom=True,
            )
            self.add_oriented_box(
                cx, cz, y0_r - 0.04, y0_r + 0.18,
                u_dir, v_dir, u0 - 0.08, u0 + 0.14, v0, v1,
                "zinc", uv_scale=2.0,
            )
            # Exposed timber rafter ends under lower eave
            vr = v0 + 0.45
            while vr < v1 - 0.35:
                self.add_oriented_box(
                    cx, cz, y1_r - 0.24, y1_r - 0.11,
                    u_dir, v_dir, u1 - 0.06, eu1 - 0.02, vr - 0.05, vr + 0.05,
                    "timber", uv_scale=1.5, cap_bottom=True,
                )
                vr += 0.85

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
        """Authentic Valais crow-stepped gable (pignon à redents) flush with the outer facade wall
        and capped with thin dark Valais slate coping slabs."""
        if outward_sign >= 0.0:
            ua, ub = u_face - thickness, u_face
        else:
            ua, ub = u_face, u_face + thickness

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
                # Thin dark Valais slate coping slab overhanging each step (matches real photos!)
                self.add_oriented_box(
                    cx, cz, y_step_top, y_step_top + 0.085,
                    u_dir, v_dir, ua - 0.07, ub + 0.07, lo_v - 0.06, hi_v + 0.06,
                    "slate", uv_scale=2.4,
                    vcol_bot=(0.58, 0.60, 0.64, 1.0), vcol_top=(0.86, 0.88, 0.92, 1.0),
                    cap_bottom=True,
                )

        # Apex merlon with slate coping slab
        apex_hw = 0.44
        y_apex = y_ridge + proud_h + 0.20
        y_e_min = min(y_eave_v0, y_eave_v1)
        self.add_oriented_box(
            cx, cz, y_e_min - 0.2, y_apex,
            u_dir, v_dir, ua, ub, v_ridge - apex_hw, v_ridge + apex_hw,
            mat_wall, uv_scale=4.2,
            vcol_bot=(0.84, 0.83, 0.81, 1.0), vcol_top=(0.95, 0.94, 0.91, 1.0),
        )
        self.add_oriented_box(
            cx, cz, y_apex, y_apex + 0.095,
            u_dir, v_dir, ua - 0.08, ub + 0.08, v_ridge - apex_hw - 0.06, v_ridge + apex_hw + 0.06,
            "slate", uv_scale=2.4,
            vcol_bot=(0.58, 0.60, 0.64, 1.0), vcol_top=(0.88, 0.90, 0.94, 1.0),
            cap_bottom=True,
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
        segs: int = 24,
    ):
        """Smooth 24-segment D-shaped medieval stair turret with corbel drip course, curved zinc gutter
        lip, and slope-aligned Valais slate shed roof."""
        ux, uz = u_dir
        vx, vz = v_dir

        def pt(u: float, y: float, v: float):
            return (cx + u * ux + v * vx, y, cz + u * uz + v * vz)

        width_u = u_flat_edge - u_round_edge
        depth_v = v_front - v_attach
        r = min(width_u * 0.48, depth_v * 0.95)
        u_arc_c = u_round_edge + r
        v_arc_c = v_front - r

        poly_uv: list[tuple[float, float]] = [
            (u_flat_edge, v_attach),
            (u_round_edge, v_attach),
        ]
        if v_arc_c > v_attach + 0.15:
            poly_uv.append((u_round_edge, v_arc_c))
        for i in range(segs + 1):
            ang = math.pi - (0.5 * math.pi) * (i / float(segs))
            poly_uv.append((u_arc_c + r * math.cos(ang), v_arc_c + r * math.sin(ang)))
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
            is_curve = (i >= 2 and i < n - 2)
            self._emit_oriented(
                quad, ctr, mat_wall, uv_scale=4.3,
                vcols=[(0.74, 0.73, 0.71, 1.0), (0.74, 0.73, 0.71, 1.0), (0.96, 0.95, 0.93, 1.0), (0.96, 0.95, 0.93, 1.0)],
                smooth=is_curve,
            )

        # Sloped D-shaped Valais slate shed roof + curved zinc drip/gutter fascia lip
        ov = 0.26
        roof_uv = []
        corbel_uv = []
        for up, vp in poly_uv:
            du = up - u_mid
            dv = vp - v_mid
            dlen = math.hypot(du, dv) + 1e-6
            scale_v = 0.0 if abs(vp - v_attach) < 0.05 else ov * (dv / dlen)
            scale_u = ov * (du / dlen)
            roof_uv.append((up + scale_u, vp + scale_v))
            corbel_uv.append((up + scale_u * 0.42, vp + scale_v * 0.42))

        c_top = pt(u_mid, roof_y(v_mid) + 0.16, v_mid)
        for i in range(n):
            j = (i + 1) % n
            u0r, v0r = roof_uv[i]
            u1r, v1r = roof_uv[j]
            p0t = pt(u0r, roof_y(v0r) + 0.16, v0r)
            p1t = pt(u1r, roof_y(v1r) + 0.16, v1r)
            p0b = pt(u0r, roof_y(v0r) - 0.05, v0r)
            p1b = pt(u1r, roof_y(v1r) - 0.05, v1r)
            # Slope-aligned UVs on turret slate roof
            uv_c = (u_mid / 3.4, (v_front - v_mid) / 3.0)
            uv_0 = (u0r / 3.4, (v_front - v0r) / 3.0)
            uv_1 = (u1r / 3.4, (v_front - v1r) / 3.0)
            tri = [c_top, p0t, p1t]
            tuv = [uv_c, uv_0, uv_1]
            vb = [g2b(p) for p in tri]
            if (vb[1] - vb[0]).cross(vb[2] - vb[0]).z < 0.0:
                tri = [c_top, p1t, p0t]
                tuv = [uv_c, uv_1, uv_0]
            self._add_face(tri, "slate", explicit_uvs=tuv)
            # Zinc curved eave gutter/flashing lip around turret rim
            self._emit_oriented([p0b, p1b, p1t, p0t], ctr, "zinc", uv_scale=2.2, vcol=(0.74, 0.76, 0.80, 1.0))
            # Stone corbel collar just beneath eave overhang
            u0c, v0c = corbel_uv[i]
            u1c, v1c = corbel_uv[j]
            self._emit_oriented(
                [pt(u0c, roof_y(v0c) - 0.24, v0c), pt(u1c, roof_y(v1c) - 0.24, v1c),
                 pt(u1c, roof_y(v1c) - 0.05, v1c), pt(u0c, roof_y(v0c) - 0.05, v0c)],
                ctr, "trim", uv_scale=2.6, vcol=(0.72, 0.71, 0.68, 1.0),
            )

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
        reveal: float = 0.38,
        timber_frame: bool = True,
        iron_grille: bool = False,
        shutters: bool = False,
        slit: bool = False,
    ):
        """Authentic Valais recessed medieval/Renaissance window: flush weathered stone surround (NO
        chunky white box!), deep dark reveal cheeks, warm weathered timber casement frames, optional
        stone cross-mullions (fenêtres à meneaux), wrought-iron bars, or timber shutters."""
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
        jamb = 0.11 if slit else 0.135
        # Keep stone surround flush/subtle (0.04..0.06m proud of wall) while recessing glass deep inside!
        # Since wall sits at n=0, build recess box protruding slightly (+0.05m for surround, sill +0.11m)
        # and dark shadowed reveal frame stepping inward to shadow glass plane at n=+0.025m.
        sur_out = 0.055 if not slit else 0.04
        sill_out = 0.115 if not slit else 0.075

        # Subtle projecting weathered Valais stone sill with drip shadow beneath
        self.add_oriented_box(
            wx, wz, y_sill - 0.13, y_sill + 0.02,
            w_dir, n_dir, -hw - jamb - 0.05, hw + jamb + 0.05, -0.02, sill_out,
            "trim", uv_scale=2.2, vcol_bot=(0.54, 0.53, 0.50, 1.0), vcol_top=(0.82, 0.80, 0.77, 1.0),
            cap_bottom=True,
        )
        # Flush weathered dressed-stone jambs (blends with stone wall!)
        for sgn in (-1.0, 1.0):
            ja = sgn * hw if sgn > 0 else sgn * (hw + jamb)
            jb = sgn * (hw + jamb) if sgn > 0 else sgn * hw
            self.add_oriented_box(
                wx, wz, y_sill + 0.02, y_sill + h,
                w_dir, n_dir, ja, jb, -0.02, sur_out,
                "trim", uv_scale=2.4, vcol_bot=(0.68, 0.67, 0.64, 1.0), vcol_top=(0.80, 0.79, 0.76, 1.0),
            )
            # Deep dark inner reveal cheek giving crisp 3D shadow depth
            ia = sgn * (hw - 0.06) if sgn > 0 else sgn * (hw + 0.005)
            ib = sgn * (hw + 0.005) if sgn > 0 else sgn * (hw - 0.06)
            self.add_oriented_box(
                wx, wz, y_sill + 0.02, y_sill + h - 0.01,
                w_dir, n_dir, ia, ib, 0.005, sur_out * 0.88,
                "rubble_dark", uv_scale=2.2, vcol_bot=(0.24, 0.23, 0.22, 1.0), vcol_top=(0.34, 0.33, 0.32, 1.0),
            )

        # Weathered stone lintel header + deep soffit shadow under lintel
        lint_h = 0.17 if not slit else 0.14
        lint_ext = 0.07 if slit else 0.05
        self.add_oriented_box(
            wx, wz, y_sill + h - 0.06, y_sill + h + 0.01,
            w_dir, n_dir, -hw + 0.005, hw - 0.005, 0.005, sur_out * 0.88,
            "shadow", uv_scale=1.5,
        )
        self.add_oriented_box(
            wx, wz, y_sill + h, y_sill + h + lint_h,
            w_dir, n_dir, -hw - jamb - lint_ext, hw + jamb + lint_ext, -0.02, sur_out + 0.015,
            "trim", uv_scale=2.2, vcol_bot=(0.56, 0.55, 0.52, 1.0), vcol_top=(0.78, 0.77, 0.74, 1.0),
            cap_bottom=True,
        )
        if arched:
            # Stepped stone relieving arch hood above ground-level arched windows
            self.add_oriented_box(
                wx, wz, y_sill + h + lint_h, y_sill + h + lint_h + 0.16,
                w_dir, n_dir, -hw * 0.72, hw * 0.72, -0.02, sur_out + 0.02,
                "trim", uv_scale=2.2, vcol_bot=(0.64, 0.63, 0.60, 1.0), vcol_top=(0.78, 0.77, 0.74, 1.0),
            )

        # Dark shadow backing inside opening
        self.add_oriented_box(
            wx, wz, y_sill + 0.01, y_sill + h - 0.01,
            w_dir, n_dir, -hw + 0.005, hw - 0.005, 0.002, 0.016,
            "shadow", uv_scale=1.0,
        )

        # Reflective dark paned medieval glass recessed inside reveal
        def _wpt(su: float, sy: float, sn: float):
            return (wx + su * w_dir[0] + sn * n_dir[0], sy, wz + su * w_dir[1] + sn * n_dir[1])

        g_pts = [
            _wpt(-hw + 0.05, y_sill + 0.03, 0.022),
            _wpt(hw - 0.05, y_sill + 0.03, 0.022),
            _wpt(hw - 0.05, y_sill + h - 0.05, 0.022),
            _wpt(-hw + 0.05, y_sill + h - 0.05, 0.022),
        ]
        g_uvs = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
        g_vcs = [
            (0.86, 0.86, 0.90, 1.0), (0.86, 0.86, 0.90, 1.0),
            (0.44, 0.45, 0.50, 1.0), (0.44, 0.45, 0.50, 1.0),
        ]
        vb_g = [g2b(p) for p in g_pts]
        if (vb_g[1] - vb_g[0]).cross(vb_g[2] - vb_g[0]).dot(g2b((n_dir[0], 0.0, n_dir[1]))) < 0.0:
            g_pts = list(reversed(g_pts))
            g_uvs = list(reversed(g_uvs))
            g_vcs = list(reversed(g_vcs))
        self._add_face(g_pts, "glass", explicit_uvs=g_uvs, vcols=g_vcs)

        # Warm weathered Valais timber inner casement frame (visible in wikimedia_04 & burgenwelt!)
        if timber_frame and not slit:
            ft = 0.048
            # Left/right timber stiles
            for sgn in (-1.0, 1.0):
                ta = sgn * (hw - 0.055 - ft) if sgn > 0 else sgn * (hw - 0.055)
                tb = sgn * (hw - 0.055) if sgn > 0 else sgn * (hw - 0.055 - ft)
                self.add_oriented_box(
                    wx, wz, y_sill + 0.025, y_sill + h - 0.045,
                    w_dir, n_dir, ta, tb, 0.018, 0.046,
                    "timber", uv_scale=1.5, vcol_bot=(0.76, 0.74, 0.70, 1.0), vcol_top=(0.94, 0.92, 0.88, 1.0),
                )
            # Top & bottom timber rails + mid horizontal bar
            for yr in (y_sill + 0.045, y_sill + h * 0.62, y_sill + h - 0.065):
                self.add_oriented_box(
                    wx, wz, yr - 0.022, yr + 0.022,
                    w_dir, n_dir, -hw + 0.06, hw - 0.06, 0.018, 0.046,
                    "timber", uv_scale=1.5,
                )

        # Gothic / Renaissance dressed stone cross-mullion & transom (Keep SE hero windows!)
        if mullion:
            self.add_oriented_box(
                wx, wz, y_sill + 0.02, y_sill + h - 0.02,
                w_dir, n_dir, -0.055, 0.055, 0.020, sur_out * 0.96,
                "trim", uv_scale=2.0, vcol_bot=(0.66, 0.65, 0.62, 1.0), vcol_top=(0.82, 0.80, 0.77, 1.0),
            )
        if transom:
            yt = y_sill + h * 0.62
            self.add_oriented_box(
                wx, wz, yt - 0.052, yt + 0.052,
                w_dir, n_dir, -hw, hw, 0.020, sur_out * 0.96,
                "trim", uv_scale=2.0, vcol_bot=(0.66, 0.65, 0.62, 1.0), vcol_top=(0.82, 0.80, 0.77, 1.0),
            )

        # Forged wrought-iron vertical & horizontal security bars (wikimedia_00 & wikimedia_04!)
        if iron_grille:
            n_bars = max(3, int(round(w / 0.22)))
            for bi in range(1, n_bars):
                bu = -hw + w * (bi / float(n_bars))
                self.add_oriented_box(
                    wx, wz, y_sill + 0.02, y_sill + h - 0.02,
                    w_dir, n_dir, bu - 0.012, bu + 0.012, 0.042, 0.066,
                    "iron", uv_scale=1.0,
                )
            for frac_y in (0.33, 0.67):
                by = y_sill + h * frac_y
                self.add_oriented_box(
                    wx, wz, by - 0.012, by + 0.012,
                    w_dir, n_dir, -hw + 0.02, hw - 0.02, 0.042, 0.066,
                    "iron", uv_scale=1.0,
                )

        # Open medieval timber shutters (volets bois) flanking courtyard/gatehouse windows
        if shutters:
            sh_w = min(0.48, hw * 0.95)
            for sgn in (-1.0, 1.0):
                sa = sgn * (hw + jamb + 0.02) if sgn > 0 else sgn * (hw + jamb + 0.02 + sh_w)
                sb = sgn * (hw + jamb + 0.02 + sh_w) if sgn > 0 else sgn * (hw + jamb + 0.02)
                self.add_oriented_box(
                    wx, wz, y_sill + 0.02, y_sill + h - 0.02,
                    w_dir, n_dir, sa, sb, 0.02, 0.085,
                    "oak", uv_scale=2.0, vcol_bot=(0.74, 0.72, 0.68, 1.0), vcol_top=(0.90, 0.88, 0.84, 1.0),
                )

    def add_round_oculus(
        self,
        cx: float,
        cz: float,
        u_dir: tuple[float, float],
        v_dir: tuple[float, float],
        u_pos: float,
        v_pos: float,
        y_ctr: float,
        radius: float = 0.28,
        out_axis: str = "+v",
        segs: int = 12,
    ):
        """Small recessed circular stone attic oculus (authentic Musée d'Art NE gable detail)."""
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

        def _pt(su: float, sy: float, sn: float):
            return (wx + su * w_dir[0] + sn * n_dir[0], sy, wz + su * w_dir[1] + sn * n_dir[1])

        r_in = radius
        r_out = radius + 0.11
        n_vec = g2b((n_dir[0], 0.0, n_dir[1]))
        c_pt = _pt(0.0, y_ctr, 0.02)
        for i in range(segs):
            a0 = 2.0 * math.pi * i / segs
            a1 = 2.0 * math.pi * (i + 1) / segs
            p0i = _pt(r_in * math.cos(a0), y_ctr + r_in * math.sin(a0), 0.02)
            p1i = _pt(r_in * math.cos(a1), y_ctr + r_in * math.sin(a1), 0.02)
            p0if = _pt(r_in * math.cos(a0), y_ctr + r_in * math.sin(a0), 0.065)
            p1if = _pt(r_in * math.cos(a1), y_ctr + r_in * math.sin(a1), 0.065)
            p0of = _pt(r_out * math.cos(a0), y_ctr + r_out * math.sin(a0), 0.065)
            p1of = _pt(r_out * math.cos(a1), y_ctr + r_out * math.sin(a1), 0.065)
            # Dark interior disc
            tri = [c_pt, p0i, p1i]
            vb = [g2b(p) for p in tri]
            if (vb[1] - vb[0]).cross(vb[2] - vb[0]).dot(n_vec) < 0.0:
                tri = [c_pt, p1i, p0i]
            self._add_face(tri, "shadow", uv_scale=1.0)
            # Outer stone oculus ring
            ring = [p0if, p0of, p1of, p1if]
            vb_r = [g2b(p) for p in ring]
            if (vb_r[1] - vb_r[0]).cross(vb_r[2] - vb_r[0]).dot(n_vec) < 0.0:
                ring = list(reversed(ring))
            self._add_face(ring, "trim", uv_scale=2.0, vcol=(0.76, 0.75, 0.72, 1.0))

    def add_barrel_vaulted_archway(
        self,
        cx: float,
        cz: float,
        u_dir: tuple[float, float],
        v_dir: tuple[float, float],
        u_face: float,
        v_ctr: float,
        y_base: float,
        w: float,
        h: float,
        depth: float = 1.95,
        out_axis: str = "+u",
        segs: int = 16,
    ):
        """True recessed semicircular stone barrel-vaulted Gatehouse archway with radial cut-stone
        voussoir ring, deep shadowed barrel-vault soffit, interior oak doorway, and stepped stone stairs."""
        if out_axis == "+u":
            w_dir, n_dir = (-v_dir[0], -v_dir[1]), u_dir
        elif out_axis == "-u":
            w_dir, n_dir = v_dir, (-u_dir[0], -u_dir[1])
        elif out_axis == "+v":
            w_dir, n_dir = u_dir, v_dir
        else:
            w_dir, n_dir = (-u_dir[0], -u_dir[1]), (-v_dir[0], -v_dir[1])

        wx = cx + u_face * u_dir[0] + v_ctr * v_dir[0]
        wz = cz + u_face * u_dir[1] + v_ctr * v_dir[1]
        hw = 0.5 * w
        r = hw
        y_spring = y_base + max(0.6, h - r)
        ring_w = 0.34
        out_proj = 0.12

        def _pt(su: float, sy: float, sn: float):
            return (wx + su * w_dir[0] + sn * n_dir[0], sy, wz + su * w_dir[1] + sn * n_dir[1])

        n_out = g2b((n_dir[0], 0.0, n_dir[1]))

        # Left & right dressed stone jamb piers framing the vaulted opening
        for sgn in (-1.0, 1.0):
            ja = sgn * hw if sgn > 0 else sgn * (hw + ring_w)
            jb = sgn * (hw + ring_w) if sgn > 0 else sgn * hw
            self.add_oriented_box(
                wx, wz, y_base - 0.5, y_spring + 0.06,
                w_dir, n_dir, ja, jb, -depth * 0.45, out_proj,
                "trim", uv_scale=2.6, vcol_bot=(0.64, 0.63, 0.60, 1.0), vcol_top=(0.82, 0.80, 0.77, 1.0),
            )
            # Impost capital stone at arch springing line (flush inside arch opening, projecting subtly on outer face)
            ia_cap = ja if sgn > 0 else (ja - 0.04)
            ib_cap = (jb + 0.04) if sgn > 0 else jb
            self.add_oriented_box(
                wx, wz, y_spring - 0.14, y_spring + 0.05,
                w_dir, n_dir, ia_cap, ib_cap, -0.06, out_proj + 0.05,
                "trim", uv_scale=2.2, vcol_bot=(0.64, 0.63, 0.60, 1.0), vcol_top=(0.82, 0.80, 0.77, 1.0),
            )

        # True radial cut-stone voussoirs around the semicircular arch + curved shadowed barrel-vault ceiling!
        for i in range(segs):
            a0 = math.pi * i / segs
            a1 = math.pi * (i + 1) / segs
            c0, s0 = math.cos(a0), math.sin(a0)
            c1, s1 = math.cos(a1), math.sin(a1)
            # Front voussoir face (at sn = out_proj)
            p0i = _pt(-c0 * r, y_spring + s0 * r, out_proj)
            p1i = _pt(-c1 * r, y_spring + s1 * r, out_proj)
            p0o = _pt(-c0 * (r + ring_w), y_spring + s0 * (r + ring_w), out_proj)
            p1o = _pt(-c1 * (r + ring_w), y_spring + s1 * (r + ring_w), out_proj)
            # Alternate subtle stone tone per voussoir block!
            vs = 0.72 + 0.14 * ((i * 5) % 3) / 2.0
            v_col = (vs * 1.02, vs * 1.00, vs * 0.96, 1.0)
            q_f = [p0i, p0o, p1o, p1i]
            vb_f = [g2b(p) for p in q_f]
            if (vb_f[1] - vb_f[0]).cross(vb_f[2] - vb_f[0]).dot(n_out) < 0.0:
                q_f = list(reversed(q_f))
            self._add_face(q_f, "trim", uv_scale=2.2, vcol=v_col)

            # Outer extrados lip of voussoir ring
            p0ob = _pt(-c0 * (r + ring_w), y_spring + s0 * (r + ring_w), -0.02)
            p1ob = _pt(-c1 * (r + ring_w), y_spring + s1 * (r + ring_w), -0.02)
            ctr_a = Vector(_pt(0.0, y_spring, 0.0))
            self._emit_oriented([p0ob, p1ob, p1o, p0o], ctr_a, "trim", uv_scale=2.2, vcol=(0.66, 0.65, 0.62, 1.0))

            # Deeply recessed curved barrel-vault soffit (from out_proj back to -depth)
            p0ib = _pt(-c0 * r, y_spring + s0 * r, -depth)
            p1ib = _pt(-c1 * r, y_spring + s1 * r, -depth)
            q_sof = [p0i, p1i, p1ib, p0ib]
            # Face inward toward arch center (0, y_spring, -depth*0.5)
            vb_s = [g2b(p) for p in q_sof]
            n_s = (vb_s[1] - vb_s[0]).cross(vb_s[2] - vb_s[0])
            in_dir = g2b(_pt(0.0, y_spring, -0.5 * depth)) - vb_s[0]
            if n_s.dot(in_dir) < 0.0:
                q_sof = list(reversed(q_sof))
            self._add_face(
                q_sof, "rubble_dark", uv_scale=3.0,
                vcols=[(0.42, 0.41, 0.40, 1.0), (0.42, 0.41, 0.40, 1.0), (0.14, 0.14, 0.15, 1.0), (0.14, 0.14, 0.15, 1.0)],
                smooth=True,
            )

        # Deep shadowed interior recess walls & back wall of the vaulted passage
        # Left & right interior cheek walls
        for sgn in (-1.0, 1.0):
            pts_w = [
                _pt(sgn * hw, y_base, out_proj),
                _pt(sgn * hw, y_base, -depth),
                _pt(sgn * hw, y_spring, -depth),
                _pt(sgn * hw, y_spring, out_proj),
            ]
            vb_w = [g2b(p) for p in pts_w]
            n_w = (vb_w[1] - vb_w[0]).cross(vb_w[2] - vb_w[0])
            if n_w.dot(g2b(_pt(0.0, y_base + 1.0, -0.5 * depth)) - vb_w[0]) < 0.0:
                pts_w = list(reversed(pts_w))
            self._add_face(pts_w, "rubble_dark", uv_scale=3.2, vcol=(0.24, 0.24, 0.25, 1.0))

        # Back wall inside deep vault (dark shadow + arched medieval oak portal door at back)
        back_pts = [
            _pt(-hw, y_base, -depth),
            _pt(hw, y_base, -depth),
            _pt(hw, y_spring + r, -depth),
            _pt(-hw, y_spring + r, -depth),
        ]
        vb_b = [g2b(p) for p in back_pts]
        if (vb_b[1] - vb_b[0]).cross(vb_b[2] - vb_b[0]).dot(n_out) < 0.0:
            back_pts = list(reversed(back_pts))
        self._add_face(back_pts, "shadow", uv_scale=2.0)

        # Interior stone steps descending out of the vaulted loggia toward the courtyard/east garden
        for si in range(5):
            sn_a = -depth + 0.15 + si * 0.42
            sn_b = sn_a + 0.44
            y_st = y_base + (4 - si) * 0.22
            self.add_oriented_box(
                wx, wz, y_base - 0.35, y_st,
                w_dir, n_dir, -hw + 0.04, hw - 0.04, sn_a, sn_b,
                "trim", uv_scale=2.6,
                vcol_bot=(0.30 + 0.06 * si, 0.30 + 0.06 * si, 0.30 + 0.06 * si, 1.0),
                vcol_top=(0.44 + 0.08 * si, 0.43 + 0.08 * si, 0.41 + 0.08 * si, 1.0),
            )

    def add_cylinder_bastion(
        self,
        cx: float,
        cz: float,
        y0: float,
        y1: float,
        r_bot: float,
        r_top: float,
        segs: int = 28,
        mat_key: str = "rubble_rampart",
        uv_scale: float = 4.2,
    ):
        """Authentic round corner bastion flush with the east garden terrace wall: smooth 28-segment
        battered Valais rubble drum, continuous stone parapet rim capped with weathered stone coping,
        and lush alpine green lawn flush inside (NO black slate tub lid!)."""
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

        # Low weathered stone parapet ring flush with curtain wall top (`y1`) enclosing lush green garden lawn!
        r_in = max(0.5, r_top - 0.52)
        y_lawn = y1 - 0.43
        y_par = y1
        y_cop = y1 + 0.09
        r_cop_out = r_top + 0.04
        r_cop_in = r_in - 0.03

        ring_par_in_b = [(cx + r_in * math.cos(2.0 * math.pi * i / segs), y_lawn, cz + r_in * math.sin(2.0 * math.pi * i / segs)) for i in range(segs)]
        ring_par_in_t = [(cx + r_in * math.cos(2.0 * math.pi * i / segs), y_par, cz + r_in * math.sin(2.0 * math.pi * i / segs)) for i in range(segs)]
        ring_cop_out_b = [(cx + r_cop_out * math.cos(2.0 * math.pi * i / segs), y_par, cz + r_cop_out * math.sin(2.0 * math.pi * i / segs)) for i in range(segs)]
        ring_cop_out_t = [(cx + r_cop_out * math.cos(2.0 * math.pi * i / segs), y_cop, cz + r_cop_out * math.sin(2.0 * math.pi * i / segs)) for i in range(segs)]
        ring_cop_in_t = [(cx + r_cop_in * math.cos(2.0 * math.pi * i / segs), y_cop, cz + r_cop_in * math.sin(2.0 * math.pi * i / segs)) for i in range(segs)]

        ctr_par = Vector((cx, 0.5 * (y_lawn + y_par), cz))
        for i in range(segs):
            j = (i + 1) % segs
            # Inner shadowed rubble parapet wall
            q_in = [ring_par_in_b[j], ring_par_in_b[i], ring_par_in_t[i], ring_par_in_t[j]]
            vb_in = [g2b(p) for p in q_in]
            n_in = (vb_in[1] - vb_in[0]).cross(vb_in[2] - vb_in[0])
            if n_in.dot(g2b(ctr_par) - vb_in[0]) < 0.0:
                q_in = list(reversed(q_in))
            self._add_face(q_in, "rubble_dark", uv_scale=3.6, vcol=(0.68, 0.67, 0.65, 1.0), smooth=True)
            # Weathered stone coping ring (matches curtain wall stone coping — NOT black slate!)
            self._emit_oriented(
                [ring_cop_out_b[i], ring_cop_out_b[j], ring_cop_out_t[j], ring_cop_out_t[i]], ctr_par, "trim", uv_scale=2.6,
                vcol=(0.76, 0.75, 0.72, 1.0), smooth=False,
            )
            top_cop = [ring_cop_in_t[i], ring_cop_out_t[i], ring_cop_out_t[j], ring_cop_in_t[j]]
            vb_tc = [g2b(p) for p in top_cop]
            if (vb_tc[1] - vb_tc[0]).cross(vb_tc[2] - vb_tc[0]).z < 0.0:
                top_cop = list(reversed(top_cop))
            self._add_face(top_cop, "trim", uv_scale=2.8, vcol=(0.82, 0.81, 0.78, 1.0))

        # Lush green east-garden lawn continuing cleanly into the round bastion interior!
        c_deck = (cx, y_lawn, cz)
        for i in range(segs):
            j = (i + 1) % segs
            tri = [c_deck, ring_par_in_b[i], ring_par_in_b[j]]
            vb = [g2b(p) for p in tri]
            if (vb[1] - vb[0]).cross(vb[2] - vb[0]).z < 0.0:
                tri = [c_deck, ring_par_in_b[j], ring_par_in_b[i]]
            self._add_face(tri, "turf", uv_scale=4.5, vcols=[(1.0, 1.0, 0.98, 1.0), (0.84, 0.84, 0.80, 1.0), (0.84, 0.84, 0.80, 1.0)])

    def add_chimney(
        self,
        cx: float,
        cz: float,
        y0: float,
        y1: float,
        w: float = 0.95,
        d: float = 0.72,
        u_dir: tuple[float, float] = (1.0, 0.0),
        v_dir: tuple[float, float] = (0.0, 1.0),
        mat_body: str = "rubble_keep",
    ):
        """Detailed Valais medieval chimney with zinc base flashing, stone cornice, dark recessed flue
        crown, and overhanging dark slate rain cap on corner piers."""
        # Zinc base flashing collar
        self.add_oriented_box(cx, cz, y0 - 0.15, y0 + 0.35, u_dir, v_dir, -0.5 * w - 0.07, 0.5 * w + 0.07, -0.5 * d - 0.07, 0.5 * d + 0.07, "zinc", 1.8)
        # Main masonry shaft
        self.add_oriented_box(cx, cz, y0, y1, u_dir, v_dir, -0.5 * w, 0.5 * w, -0.5 * d, 0.5 * d, mat_body, 3.0,
                              vcol_bot=(0.82, 0.81, 0.79, 1.0), vcol_top=(0.94, 0.93, 0.90, 1.0))
        # Dressed stone neck cornice
        self.add_oriented_box(cx, cz, y1, y1 + 0.12, u_dir, v_dir, -0.5 * w - 0.08, 0.5 * w + 0.08, -0.5 * d - 0.08, 0.5 * d + 0.08, "trim", 2.0, cap_bottom=True)
        # Dark recessed flue void + 4 slim stone corner piers supporting the Valais slate rain cap!
        self.add_oriented_box(cx, cz, y1 + 0.12, y1 + 0.34, u_dir, v_dir, -0.5 * w + 0.14, 0.5 * w - 0.14, -0.5 * d + 0.12, 0.5 * d - 0.12, "shadow", 1.0)
        for su in (-1.0, 1.0):
            for sv in (-1.0, 1.0):
                pu = su * (0.5 * w - 0.06)
                pv = sv * (0.5 * d - 0.06)
                self.add_oriented_box(cx, cz, y1 + 0.12, y1 + 0.42, u_dir, v_dir, pu - 0.06, pu + 0.06, pv - 0.06, pv + 0.06, "trim", 1.5)
        # Overhanging Valais slate chimney rain cap
        self.add_oriented_box(cx, cz, y1 + 0.42, y1 + 0.52, u_dir, v_dir, -0.5 * w - 0.14, 0.5 * w + 0.14, -0.5 * d - 0.14, 0.5 * d + 0.14, "slate", 2.0, cap_bottom=True)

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
        slate_coping: bool = False,
        y_top_w1: float | None = None,
    ):
        """Authentic Valais dry-laid rubble terrace wall with optional low crenellations, recessed
        stone-linteled loophole slits, and weathered stone/slate coping."""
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
        yt0 = y_top_w - ANCHOR_Y
        yt1 = (y_top_w1 - ANCHOR_Y) if y_top_w1 is not None else yt0

        # Sloped wall support (for the diagonal cliff buttress wall descending SE from bastion!)
        if abs(yt1 - yt0) > 0.15:
            ux, uz = u_dir
            vx, vz = v_dir

            def wpt(u: float, y: float, v: float):
                return (cx + u * ux + v * vx, y, cz + u * uz + v * vz)

            hl = 0.5 * length + 0.10
            ht = 0.5 * thickness
            ctr = Vector((cx, 0.5 * (yb + min(yt0, yt1)), cz))
            vc_b = (0.60, 0.59, 0.57, 1.0)
            vc_t = (0.92, 0.91, 0.89, 1.0)
            self._emit_oriented([wpt(-hl, yb, -ht), wpt(hl, yb, -ht), wpt(hl, yt1, -ht), wpt(-hl, yt0, -ht)], ctr, "rubble_rampart", 4.3, vcols=[vc_b, vc_b, vc_t, vc_t])
            self._emit_oriented([wpt(hl, yb, ht), wpt(-hl, yb, ht), wpt(-hl, yt0, ht), wpt(hl, yt1, ht)], ctr, "rubble_rampart", 4.3, vcols=[vc_b, vc_b, vc_t, vc_t])
            self._emit_oriented([wpt(-hl, yb, ht), wpt(-hl, yb, -ht), wpt(-hl, yt0, -ht), wpt(-hl, yt0, ht)], ctr, "rubble_rampart", 4.3, vcols=[vc_b, vc_b, vc_t, vc_t])
            self._emit_oriented([wpt(hl, yb, -ht), wpt(hl, yb, ht), wpt(hl, yt1, ht), wpt(hl, yt1, -ht)], ctr, "rubble_rampart", 4.3, vcols=[vc_b, vc_b, vc_t, vc_t])
            # Thin dark Valais slate coping slabs running smoothly down the sloped crest
            htc = ht + 0.08
            self._emit_oriented([wpt(-hl, yt0 + 0.09, -htc), wpt(hl, yt1 + 0.09, -htc), wpt(hl, yt1 + 0.09, htc), wpt(-hl, yt0 + 0.09, htc)], ctr, "slate", 3.2, (0.82, 0.84, 0.88, 1.0))
            self._emit_oriented([wpt(-hl, yt0, -htc), wpt(hl, yt1, -htc), wpt(hl, yt1 + 0.09, -htc), wpt(-hl, yt0 + 0.09, -htc)], ctr, "slate", 2.4, (0.68, 0.70, 0.74, 1.0))
            self._emit_oriented([wpt(hl, yt1, htc), wpt(-hl, yt0, htc), wpt(-hl, yt0 + 0.09, htc), wpt(hl, yt1 + 0.09, htc)], ctr, "slate", 2.4, (0.68, 0.70, 0.74, 1.0))
            # Tall narrow vertical drainage/loophole slits on the diagonal wall (wikimedia_00!)
            if loopholes > 0:
                for i in range(loopholes):
                    t_f = 0.25 + 0.50 * (i / max(1, loopholes - 1)) if loopholes > 1 else 0.42
                    u_l = -0.5 * length + t_f * length
                    y_crest = yt0 + (yt1 - yt0) * t_f
                    self.add_oriented_box(cx, cz, y_crest - 2.6, y_crest - 0.85, u_dir, v_dir, u_l - 0.075, u_l + 0.075, -ht - 0.03, ht + 0.03, "shadow", 1.0)
            return

        yt = yt0
        y_mid = min(yb + 7.5, yt - 1.5)
        self.add_oriented_box(
            cx, cz, yb, y_mid, u_dir, v_dir,
            -0.5 * length - 0.10, 0.5 * length + 0.10, -0.5 * thickness - batter * 0.4, 0.5 * thickness + batter * 0.4,
            "rubble_dark", uv_scale=4.5,
            vcol_bot=(0.56, 0.55, 0.53, 1.0), vcol_top=(0.82, 0.81, 0.79, 1.0),
        )
        self.add_oriented_box(
            cx, cz, y_mid, yt, u_dir, v_dir,
            -0.5 * length - 0.10, 0.5 * length + 0.10, -0.5 * thickness, 0.5 * thickness,
            "rubble_rampart", uv_scale=4.3,
            vcol_bot=(0.82, 0.81, 0.79, 1.0), vcol_top=(0.94, 0.93, 0.91, 1.0),
        )
        cop_mat = "slate" if slate_coping else "trim"
        self.add_oriented_box(
            cx, cz, yt, yt + 0.085, u_dir, v_dir,
            -0.5 * length - 0.10, 0.5 * length + 0.10, -0.5 * thickness - 0.045, 0.5 * thickness + 0.045,
            cop_mat, uv_scale=2.4, vcol_bot=(0.70, 0.70, 0.68, 1.0), vcol_top=(0.84, 0.84, 0.82, 1.0),
            cap_bottom=True,
        )

        if crenellated:
            merlon_w = 0.84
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
                # Thin dark Valais slate coping cap on every merlon!
                self.add_oriented_box(
                    cx, cz, yt + 0.54, yt + 0.615,
                    u_dir, v_dir, ua - 0.045, ub + 0.045, -0.5 * thickness * 0.86, 0.5 * thickness * 0.86,
                    "slate", uv_scale=2.2, vcol_bot=(0.64, 0.66, 0.70, 1.0), vcol_top=(0.86, 0.88, 0.92, 1.0),
                    cap_bottom=True,
                )

        if loopholes > 0:
            for i in range(loopholes):
                u_l = (-0.38 + 0.76 * (i / max(1, loopholes - 1))) * length if loopholes > 1 else 0.0
                # Recessed shadow loophole slit framed by subtle stone lintel & sill
                self.add_oriented_box(
                    cx, cz, yt - 1.38, yt - 0.52,
                    u_dir, v_dir, u_l - 0.11, u_l + 0.11, -0.5 * thickness - 0.03, 0.5 * thickness + 0.03,
                    "shadow", uv_scale=1.0,
                )
                self.add_oriented_box(
                    cx, cz, yt - 0.52, yt - 0.40,
                    u_dir, v_dir, u_l - 0.22, u_l + 0.22, -0.5 * thickness - 0.04, 0.5 * thickness + 0.04,
                    "trim", uv_scale=2.0, vcol_bot=(0.66, 0.65, 0.62, 1.0), vcol_top=(0.80, 0.79, 0.76, 1.0),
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
        vc_ctr = (1.0, 1.0, 0.98, 1.0)
        vc_edg = (0.82, 0.82, 0.78, 1.0)
        for i in range(n):
            j = (i + 1) % n
            tri = [c_top, top_pts[i], top_pts[j]]
            vb = [g2b(p) for p in tri]
            if (vb[1] - vb[0]).cross(vb[2] - vb[0]).z < 0.0:
                tri = [c_top, top_pts[j], top_pts[i]]
            self._add_face(tri, mat_top, uv_scale=4.8, vcols=[vc_ctr, vc_edg, vc_edg])

        ctr = Vector((cx, 0.5 * (yb + yt), cz))
        for i in range(n):
            j = (i + 1) % n
            self._emit_oriented(
                [bot_pts[i], bot_pts[j], top_pts[j], top_pts[i]], ctr, mat_side, uv_scale=4.6,
                vcols=[(0.66, 0.65, 0.64, 1.0), (0.66, 0.65, 0.64, 1.0), (0.88, 0.87, 0.85, 1.0), (0.88, 0.87, 0.85, 1.0)],
            )

    def add_sculpted_cliff_apron(
        self,
        p0_w: tuple[float, float],
        p1_w: tuple[float, float],
        y_top_w: float,
        y_bot_w: float,
        out_dir_hint: tuple[float, float],
        out_reach_top: float = 1.05,
        out_reach_bot: float = 7.4,
        seed: int = 601,
    ):
        """Geologically coherent layered Valais schist/gneiss bedrock cliff outcrop (smooth harmonic
        strata ridges — NO coarse jagged random-spike origami triangles!)."""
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
        phase1 = float(rng.uniform(0.0, math.tau))
        phase2 = float(rng.uniform(0.0, math.tau))
        n_u = max(12, int(length / 0.85))
        n_tiers = 6
        yb = y_bot_w - ANCHOR_Y
        yt = y_top_w - ANCHOR_Y

        grid: list[list[tuple[float, float, float]]] = []
        vcol_grid: list[list[tuple[float, float, float, float]]] = []
        for ti in range(n_tiers + 1):
            row_pts = []
            row_vcs = []
            for ui in range(n_u + 1):
                uf = ui / float(n_u)
                u_pos = -0.30 + uf * (length + 0.60)
                strata_wave = (
                    0.34 * math.sin(uf * math.pi * 3.0 + ti * 0.75 + phase1)
                    + 0.16 * math.cos(uf * math.pi * 7.0 - ti * 1.15 + phase2)
                )
                if ti == 0:
                    v_off = -0.70
                    y_val = yt + 0.12 * strata_wave
                    vc = (0.72, 0.72, 0.70, 1.0)
                elif ti == 1:
                    v_off = out_reach_top + 0.28 * strata_wave
                    y_val = yt - 0.65 + 0.22 * strata_wave
                    vc = (0.82, 0.81, 0.78, 1.0)
                else:
                    t_sub = (ti - 1) / float(n_tiers - 1)
                    # Natural stepped geological strata shelves
                    shelf = 0.28 * math.sin(t_sub * math.pi * 2.5 + phase1 * 0.5)
                    base_reach = out_reach_top + (out_reach_bot - out_reach_top) * (t_sub ** 0.94)
                    v_off = base_reach + (strata_wave + shelf) * (0.55 + 0.45 * math.sin(uf * math.pi))
                    y_val = (yt - 0.75) + (yb - (yt - 0.75)) * (t_sub ** 1.03) + 0.32 * strata_wave
                    ao = 0.82 - 0.30 * t_sub + 0.04 * strata_wave
                    vc = (ao * 0.96, ao * 0.97, ao * 0.95, 1.0)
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
                self._emit_oriented([p00, p10, p11], ctr, "cliff_rock", uv_scale=6.4, vcols=[c00, c10, c11], smooth=True)
                self._emit_oriented([p00, p11, p01], ctr, "cliff_rock", uv_scale=6.4, vcols=[c00, c11, c01], smooth=True)

        # Close left & right side end-caps cleanly into hillside
        for ui_end in (0, n_u):
            for ti in range(n_tiers):
                p_out0 = grid[ti][ui_end]
                p_out1 = grid[ti + 1][ui_end]
                p_in0 = (p_out0[0] - vx * (out_reach_bot + 1.0), p_out0[1], p_out0[2] - vz * (out_reach_bot + 1.0))
                p_in1 = (p_out1[0] - vx * (out_reach_bot + 1.0), p_out1[1], p_out1[2] - vz * (out_reach_bot + 1.0))
                self._emit_oriented([p_in0, p_out0, p_out1, p_in1], ctr, "cliff_rock", uv_scale=6.4, vcol=(0.56, 0.56, 0.54, 1.0))

    def add_cliff_crag_collar(
        self,
        cx: float,
        cz: float,
        y_top_w: float,
        y_bot_w: float,
        r_top: float = 3.15,
        r_bot: float = 7.8,
        segs: int = 24,
        seed: int = 604,
    ):
        """Smoothly stratified circular Valais bedrock crag collar anchoring the round corner bastion."""
        rng = np.random.default_rng(seed)
        phase = float(rng.uniform(0.0, math.tau))
        yb = y_bot_w - ANCHOR_Y
        yt = y_top_w - ANCHOR_Y
        n_tiers = 6
        rings: list[list[tuple[float, float, float]]] = []
        vcs: list[list[tuple[float, float, float, float]]] = []
        for ti in range(n_tiers + 1):
            r_ring = []
            c_ring = []
            for si in range(segs):
                a = 2.0 * math.pi * si / float(segs)
                ca, sa = math.cos(a), math.sin(a)
                wave = 0.28 * math.sin(a * 3.0 + ti * 0.7 + phase) + 0.14 * math.cos(a * 5.0 - ti * 1.1)
                if ti == 0:
                    rad = r_top - 0.55
                    y_val = yt
                    vc = (0.72, 0.72, 0.70, 1.0)
                elif ti == 1:
                    rad = r_top + 0.22 + 0.24 * wave
                    y_val = yt - 0.60 + 0.18 * wave
                    vc = (0.82, 0.81, 0.78, 1.0)
                else:
                    t_sub = (ti - 1) / float(n_tiers - 1)
                    rad = r_top + (r_bot - r_top) * (t_sub ** 0.92) + wave * 0.85
                    y_val = (yt - 0.75) + (yb - (yt - 0.75)) * (t_sub ** 1.04) + 0.30 * wave
                    ao = 0.82 - 0.30 * t_sub + 0.04 * wave
                    vc = (ao * 0.96, ao * 0.97, ao * 0.95, 1.0)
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
                self._emit_oriented([p00, p10, p11], ctr, "cliff_rock", uv_scale=6.4, vcols=[c00, c10, c11], smooth=True)
                self._emit_oriented([p00, p11, p01], ctr, "cliff_rock", uv_scale=6.4, vcols=[c00, c11, c01], smooth=True)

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
        # =====================================================================
        self.add_oriented_box(
            ckx, ckz, -14.0, -0.5, u_k, v_k, -7.75, 6.95, -4.45, 6.35,
            "rubble_dark", uv_scale=4.6,
            vcol_bot=(0.60, 0.59, 0.58, 1.0), vcol_top=(0.86, 0.85, 0.84, 1.0),
        )
        # Tall narrow 5-story keep walls with subtle height AO & eave shadow
        self.add_oriented_box(
            ckx, ckz, -0.5, 4.5, u_k, v_k, -7.6, 6.8, -4.3, 6.2,
            "rubble_keep", uv_scale=4.4,
            vcol_bot=(0.74, 0.73, 0.72, 1.0), vcol_top=(0.94, 0.93, 0.92, 1.0),
        )
        self.add_oriented_box(
            ckx, ckz, 4.5, 21.6, u_k, v_k, -7.6, 6.8, -4.3, 6.2,
            "rubble_keep", uv_scale=4.4,
            vcol_bot=(0.94, 0.93, 0.92, 1.0), vcol_top=(1.0, 0.99, 0.98, 1.0),
        )
        self.add_oriented_box(
            ckx, ckz, 21.6, 23.2, u_k, v_k, -7.6, 6.8, -4.3, 6.2,
            "rubble_keep", uv_scale=4.4,
            vcol_bot=(1.0, 0.99, 0.98, 1.0), vcol_top=(0.82, 0.81, 0.80, 1.0),
        )
        # Alternating dressed Valais limestone corner quoins on all 4 vertical Keep corners!
        self.add_corner_quoins(ckx, ckz, u_k, v_k, -7.6, 6.2, +1.0, -1.0, 0.5, 23.1, course_h=0.58)
        self.add_corner_quoins(ckx, ckz, u_k, v_k, 6.8, 6.2, -1.0, -1.0, 15.0, 23.1, course_h=0.58)
        self.add_corner_quoins(ckx, ckz, u_k, v_k, -7.6, -4.3, +1.0, +1.0, 0.5, 23.1, course_h=0.58)
        self.add_corner_quoins(ckx, ckz, u_k, v_k, 6.8, -4.3, -1.0, +1.0, 15.0, 23.1, course_h=0.58)

        # Steep Valais slate roof with zinc ridge cap, gutters, rafters & snow-guard rail
        self.add_asymmetric_pitched_roof(
            ckx, ckz, 23.2, 23.2, 26.2, 1.0, u_k, v_k, -7.6, 6.8, -4.3, 6.2,
            overhang_v=0.28, overhang_u=0.0, mat_roof="slate", mat_gable="rubble_keep",
            cap_u0=True, cap_u1=True, add_gutters=True,
        )
        # Zinc rainwater downspout running cleanly down Keep SE wall just left of stair turret
        self.add_pipe_vertical(ckx, ckz, u_k, v_k, -0.35, 6.28, 1.0, 23.1, radius=0.055, mat_key="zinc")
        # Crow-stepped gables on BOTH narrow ends with thin dark Valais slate coping slabs
        self.add_crow_stepped_gable(
            ckx, ckz, 23.2, 23.2, 26.2, 1.0, u_k, v_k, u_face=-7.6, v0=-4.3, v1=6.2,
            n_steps=5, thickness=0.58, proud_h=0.72, outward_sign=-1.0, mat_wall="rubble_keep",
        )
        self.add_crow_stepped_gable(
            ckx, ckz, 23.2, 23.2, 26.2, 1.0, u_k, v_k, u_face=6.8, v0=-4.3, v1=6.2,
            n_steps=6, thickness=0.62, proud_h=0.82, outward_sign=1.0, mat_wall="rubble_keep",
        )
        # Prominent stone chimney perched on SW gable apex (detailed with zinc collar + slate rain cap!)
        ch_u, ch_v = -7.35, 1.0
        self.add_chimney(
            ckx + ch_u * u_k[0] + ch_v * v_k[0], ckz + ch_u * u_k[1] + ch_v * v_k[1],
            25.5, 27.65, w=1.08, d=0.84, u_dir=u_k, v_dir=v_k, mat_body="rubble_keep",
        )

        # Crisp dark-slate shed/gabled dormer hatch on Keep SE roof slope (matches majorie_burgenwelt.jpg!)
        self.add_oriented_box(
            ckx, ckz, 23.2, 24.85, u_k, v_k, -2.25, -0.85, 3.1, 4.95,
            "zinc", uv_scale=2.2, vcol_bot=(0.45, 0.47, 0.52, 1.0), vcol_top=(0.64, 0.67, 0.72, 1.0),
        )
        self.add_asymmetric_pitched_roof(
            ckx, ckz, 24.85, 24.85, 25.65, -1.55, v_k, u_k, 2.9, 5.15, -2.25, -0.85,
            overhang_v=0.14, overhang_u=0.12, mat_roof="slate", mat_gable="zinc",
            cap_u0=True, cap_u1=True, ridge_cap=False, add_gutters=False,
        )
        self.add_recessed_window(ckx, ckz, u_k, v_k, -1.55, 4.95, 23.75, 0.72, 0.88, out_axis="+v", timber_frame=True)

        # Keep SE (+v) hero front windows (4 authentic tiers left of stair turret — majorie_burgenwelt.jpg!)
        for wy, ww, wh, mul, trn, grl in [
            (7.1, 1.38, 2.10, True, True, False),
            (11.5, 1.42, 2.15, True, True, False),
            (15.9, 1.42, 2.15, True, True, False),
            (19.9, 0.92, 1.55, False, False, False),
        ]:
            self.add_recessed_window(
                ckx, ckz, u_k, v_k, -4.55, 6.2, wy, ww, wh,
                out_axis="+v", mullion=mul, transom=trn, timber_frame=True, iron_grille=grl,
            )

        # Keep NE (+u) DEFENSIVE GABLE WALL: AUTHENTIC! NO fake 4 large modern windows!
        # Real photos (valere_majorie.jpg, majorie_burgenwelt.jpg, wikimedia_00_28685281.jpg) show an
        # imposing uninterrupted medieval stone wall with ONLY 3 tiny narrow ventilation/arrow slits near
        # the upper gable and one small low barred opening tucked near the east wing junction!
        for wv, wy in [(-0.2, 22.8), (2.2, 22.8), (1.0, 24.6)]:
            self.add_recessed_window(ckx, ckz, u_k, v_k, 6.8, wv, wy, 0.24, 0.72, out_axis="+u", slit=True, timber_frame=False)
        self.add_recessed_window(ckx, ckz, u_k, v_k, 6.8, 3.6, 16.0, 0.76, 0.92, out_axis="+u", iron_grille=True, timber_frame=False)

        # Keep SW (-u) narrow end windows (visible from courtyard/west)
        for wv in (-1.2, 3.2):
            for wy in (7.5, 12.0, 16.5, 20.2):
                self.add_recessed_window(ckx, ckz, u_k, v_k, -7.6, wv, wy, 1.15, 1.80, out_axis="-u", mullion=(wy < 19.0), timber_frame=True)
        # Keep NW (-v) rear windows
        for wu in (-4.2, -0.4, 3.4):
            for wy in (12.0, 16.5, 20.2):
                self.add_recessed_window(ckx, ckz, u_k, v_k, wu, -4.3, wy, 1.25, 1.90, out_axis="-v", mullion=True, timber_frame=True)

        # =====================================================================
        # 1b. SMOOTH 24-SEG D-SHAPED STAIR TURRET (bid=2694-turret)
        #     LiDAR fit: u in [+0.6, +7.2], v in [+6.0, +10.8], roof 82.7m -> 80.4m
        # =====================================================================
        self.add_d_shaped_stair_turret(
            ckx, ckz, u_k, v_k,
            u_round_edge=0.6, u_flat_edge=7.2,
            v_attach=6.0, v_front=10.8,
            y_bot=-6.0, y_roof_hi=22.7, y_roof_lo=20.4,
            mat_wall="rubble_turret", segs=24,
        )
        # Authentic spiral-stair narrow slit windows on curved SW/SE drum + small barred opening on NE flank (wikimedia_00!)
        self.add_recessed_window(ckx, ckz, u_k, v_k, 0.74, 8.2, 9.6, 0.52, 1.05, out_axis="-u", slit=True, timber_frame=False)
        self.add_recessed_window(ckx, ckz, u_k, v_k, 1.45, 10.1, 16.8, 0.56, 1.12, out_axis="+v", slit=True, timber_frame=False)
        self.add_recessed_window(ckx, ckz, u_k, v_k, 7.2, 8.2, 14.3, 0.82, 0.88, out_axis="+u", iron_grille=True, timber_frame=False)

        # =====================================================================
        # 2. EAST CONNECTING WING (bid=2727)
        #    LiDAR fit: u in [+6.8, +16.4], v in [-5.2, +5.8], roof 75.3m -> 73.6m
        #    Lower lean-to: u in [+16.0, +19.0], v in [-2.6, +5.6], roof 71.6m -> 70.7m
        # =====================================================================
        self.add_shed_roof_volume(
            ckx, ckz, y_bot=-10.0, y_top_u0=15.3, y_top_u1=13.6,
            u_dir=u_k, v_dir=v_k, u0=6.8, u1=16.4, v0=-5.2, v1=5.8,
            mat_wall="rubble_turret", mat_roof="slate", overhang=0.25, add_flashing=True,
        )
        self.add_shed_roof_volume(
            ckx, ckz, y_bot=-10.0, y_top_u0=11.6, y_top_u1=10.7,
            u_dir=u_k, v_dir=v_k, u0=16.0, u1=19.0, v0=-2.6, v1=5.6,
            mat_wall="rubble_turret", mat_roof="slate", overhang=0.22, add_flashing=True,
        )
        # Corner quoins on East Wing outer corners
        self.add_corner_quoins(ckx, ckz, u_k, v_k, 16.4, 5.8, -1.0, -1.0, 2.0, 13.4, course_h=0.56)
        self.add_corner_quoins(ckx, ckz, u_k, v_k, 19.0, 5.6, -1.0, -1.0, 2.0, 10.5, course_h=0.56)
        # Authentic smaller medieval windows with timber shutters / wrought-iron grilles (NO oversized modern boxes!)
        self.add_recessed_window(ckx, ckz, u_k, v_k, 19.0, 1.4, 5.6, 0.92, 1.35, out_axis="+u", iron_grille=True, timber_frame=True)
        self.add_recessed_window(ckx, ckz, u_k, v_k, 16.4, -1.6, 10.4, 0.88, 1.25, out_axis="+u", timber_frame=True)
        self.add_recessed_window(ckx, ckz, u_k, v_k, 11.4, 5.8, 8.8, 0.96, 1.38, out_axis="+v", shutters=True, timber_frame=True)
        for wu in (9.8, 13.6):
            self.add_recessed_window(ckx, ckz, u_k, v_k, wu, -5.2, 8.6, 1.05, 1.55, out_axis="-v", mullion=True, timber_frame=True)
        # Small stone chimney rising through the East Wing slate slope
        ech_u, ech_v = 13.8, -1.8
        self.add_chimney(
            ckx + ech_u * u_k[0] + ech_v * v_k[0], ckz + ech_u * u_k[1] + ech_v * v_k[1],
            13.6, 15.3, w=0.76, d=0.62, u_dir=u_k, v_dir=v_k, mat_body="rubble_turret",
        )

        # =====================================================================
        # 3. FRONT GATEHOUSE & TRUE BARREL-VAULTED LOGGIA (bid=2737)
        #    LiDAR fit:
        #    - Connecting vaulted porch/wing: u in [+7.2, +15.6], v in [+5.6, +9.4], 73.9m -> 71.3m
        #    - Front stone-gabled Gatehouse: u in [+7.6, +15.6], v in [+9.2, +13.0], eaves +11.2, ridge +13.1
        # =====================================================================
        self.add_shed_roof_volume(
            ckx, ckz, y_bot=-14.0, y_top_u0=13.9, y_top_u1=11.3,
            u_dir=u_k, v_dir=v_k, u0=7.2, u1=15.6, v0=5.6, v1=9.4,
            mat_wall="plaster", mat_roof="slate", overhang=0.22, add_flashing=True,
        )
        # Shuttered medieval window & dark arched doorway on plastered courtyard wall behind gatehouse arch (majorie_burgenwelt.jpg!)
        self.add_recessed_window(ckx, ckz, u_k, v_k, 15.6, 7.6, 6.2, 0.90, 1.32, out_axis="+u", shutters=True, timber_frame=True)
        self.add_recessed_window(ckx, ckz, u_k, v_k, 15.6, 6.6, 2.2, 0.92, 1.95, out_axis="+u", arched=True, timber_frame=False)
        # Stepped exterior stone staircase & low stone parapet descending from Gatehouse loggia to east garden!
        for sti in range(7):
            su0 = 15.65 + sti * 0.42
            su1 = su0 + 0.44
            y_st = 3.6 - sti * 0.34
            self.add_oriented_box(
                ckx, ckz, 0.4, y_st, u_k, v_k, su0, su1, 6.4, 8.6,
                "trim", uv_scale=2.6, vcol_bot=(0.68, 0.67, 0.64, 1.0), vcol_top=(0.86, 0.85, 0.82, 1.0),
            )
            self.add_oriented_box(
                ckx, ckz, y_st, y_st + 0.78, u_k, v_k, su0, su1, 8.25, 8.65,
                "rubble_turret", uv_scale=3.6, vcol_bot=(0.76, 0.75, 0.72, 1.0), vcol_top=(0.90, 0.89, 0.86, 1.0),
            )

        # Front stone-gabled Gatehouse body with TRUE PHYSICALLY HOLLOW semicircular archway cutout at u=15.6!
        # Arch cutout: v_ctr=10.95, w=2.65 -> v in [9.625, 12.275], y_base=2.10, h=4.45 -> y_spring=5.225, y_crown=6.55, depth=2.10
        v_ac, aw, ay0, ah, adepth = 10.95, 2.65, 2.10, 4.45, 2.10
        v_al, v_ah = v_ac - 0.5 * aw, v_ac + 0.5 * aw
        ay_spr = ay0 + ah - 0.5 * aw
        ay_top = ay0 + ah
        u_vault_back = 15.6 - adepth

        self.add_oriented_box(
            ckx, ckz, -16.0, -4.0, u_k, v_k, 7.45, 15.75, 9.05, 13.15,
            "rubble_dark", uv_scale=4.6,
            vcol_bot=(0.60, 0.59, 0.58, 1.0), vcol_top=(0.86, 0.85, 0.84, 1.0),
        )
        # Solid rear mass behind hollow vault (u in [7.6, u_vault_back])
        self.add_oriented_box(
            ckx, ckz, -4.0, 11.2, u_k, v_k, 7.6, u_vault_back, 9.2, 13.0,
            "rubble_turret", uv_scale=4.2,
            vcol_bot=(0.76, 0.75, 0.73, 1.0), vcol_top=(0.95, 0.94, 0.92, 1.0),
        )
        # Lower foundation below archway floor (u in [u_vault_back, 15.6], y in [-4.0, ay0])
        self.add_oriented_box(
            ckx, ckz, -4.0, ay0, u_k, v_k, u_vault_back, 15.6, 9.2, 13.0,
            "rubble_turret", uv_scale=4.2,
            vcol_bot=(0.76, 0.75, 0.73, 1.0), vcol_top=(0.88, 0.87, 0.85, 1.0),
        )
        # Left & right arch piers flanking the hollow vaulted passage
        self.add_oriented_box(
            ckx, ckz, ay0, 11.2, u_k, v_k, u_vault_back, 15.6, 9.2, v_al,
            "rubble_turret", uv_scale=4.2,
            vcol_bot=(0.82, 0.81, 0.79, 1.0), vcol_top=(0.95, 0.94, 0.92, 1.0),
        )
        self.add_oriented_box(
            ckx, ckz, ay0, 11.2, u_k, v_k, u_vault_back, 15.6, v_ah, 13.0,
            "rubble_turret", uv_scale=4.2,
            vcol_bot=(0.82, 0.81, 0.79, 1.0), vcol_top=(0.95, 0.94, 0.92, 1.0),
        )
        # Upper spandrel masonry above arch crown (y in [ay_top, 11.2])
        self.add_oriented_box(
            ckx, ckz, ay_top, 11.2, u_k, v_k, u_vault_back, 15.6, v_al, v_ah,
            "rubble_turret", uv_scale=4.2,
            vcol_bot=(0.88, 0.87, 0.85, 1.0), vcol_top=(0.95, 0.94, 0.92, 1.0), cap_bottom=True,
        )
        # Curved masonry spandrel triangles on the +u face (u=15.6) closing corners above the semicircular arch!
        def _gpt(u: float, y: float, v: float):
            return (ckx + u * u_k[0] + v * v_k[0], y, ckz + u * u_k[1] + v * v_k[1])

        n_sp = 16
        r_a = 0.5 * aw
        g_ctr = Vector(_gpt(14.5, ay_spr, v_ac))
        for si in range(n_sp):
            a0 = math.pi * si / n_sp
            a1 = math.pi * (si + 1) / n_sp
            v0a = v_ac + math.cos(a0) * r_a
            y0a = ay_spr + math.sin(a0) * r_a
            v1a = v_ac + math.cos(a1) * r_a
            y1a = ay_spr + math.sin(a1) * r_a
            corner_v = v_ah if (si < n_sp // 2) else v_al
            self._emit_oriented(
                [_gpt(15.6, y0a, v0a), _gpt(15.6, y1a, v1a), _gpt(15.6, ay_top, corner_v)],
                g_ctr, "rubble_turret", uv_scale=4.2, vcol=(0.88, 0.87, 0.85, 1.0),
            )
            if si == n_sp // 2 - 1:
                self._emit_oriented(
                    [_gpt(15.6, y1a, v1a), _gpt(15.6, ay_top, v_al), _gpt(15.6, ay_top, v_ah)],
                    g_ctr, "rubble_turret", uv_scale=4.2, vcol=(0.88, 0.87, 0.85, 1.0),
                )

        # Corner quoins on Gatehouse front stone corners
        self.add_corner_quoins(ckx, ckz, u_k, v_k, 7.6, 13.0, +1.0, -1.0, -2.0, 11.1, course_h=0.54)
        self.add_corner_quoins(ckx, ckz, u_k, v_k, 15.6, 13.0, -1.0, -1.0, 0.5, 11.1, course_h=0.54)
        self.add_corner_quoins(ckx, ckz, u_k, v_k, 7.6, 9.2, +1.0, +1.0, 0.5, 11.1, course_h=0.54)

        self.add_asymmetric_pitched_roof(
            ckx, ckz, 11.2, 11.2, 13.1, 11.1, u_k, v_k, 7.6, 15.6, 9.2, 13.0,
            overhang_v=0.28, overhang_u=0.22, mat_roof="slate", mat_gable="rubble_turret",
            cap_u0=True, cap_u1=True, add_gutters=True,
        )
        self.add_pipe_vertical(ckx, ckz, u_k, v_k, 7.72, 13.08, 1.0, 11.0, radius=0.048, mat_key="zinc")

        # Iconic narrow T-lintel medieval slit window on front-left (-u) stone gable of Gatehouse (majorie_burgenwelt.jpg!)
        self.add_recessed_window(ckx, ckz, u_k, v_k, 7.6, 11.1, 7.7, 0.48, 1.48, out_axis="-u", slit=True, timber_frame=False)
        # TRUE recessed hollow semicircular stone barrel-vaulted archway/loggia on right/NE (+u) face!
        self.add_barrel_vaulted_archway(
            ckx, ckz, u_k, v_k, u_face=15.6, v_ctr=v_ac, y_base=ay0, w=aw, h=ah, depth=adepth, out_axis="+u", segs=16,
        )
        # Authentic narrow vertical medieval slit window on Gatehouse SE (+v) face (matching valere_majorie.jpg!)
        self.add_recessed_window(ckx, ckz, u_k, v_k, 11.4, 13.0, 6.2, 0.46, 1.42, out_axis="+v", slit=True, timber_frame=False)

        # =====================================================================
        # 4. MUSÉE D'ART DU VALAIS (bid=2648)
        #    u_m = (0.475, 0.880) (NE -> SW), v_m = (0.880, -0.475) (NW -> SE courtyard)
        # =====================================================================
        cmx, _, cmz = w2l(-136.0, 60.0, -255.0)
        u_m = (0.475, 0.880)
        v_m = (0.880, -0.475)

        # 4a. NE/Mid Transverse-Ridge Wing walls (with courtyard notch!)
        self.add_oriented_box(
            cmx, cmz, -22.0, -5.0, u_m, v_m, -14.95, 1.95, -6.45, 4.05,
            "rubble_dark", uv_scale=4.6,
            vcol_bot=(0.60, 0.59, 0.58, 1.0), vcol_top=(0.86, 0.85, 0.84, 1.0),
        )
        self.add_oriented_box(
            cmx, cmz, -5.0, 9.6, u_m, v_m, -14.8, 1.8, -6.3, 3.9,
            "rubble", uv_scale=4.3,
            vcol_bot=(0.76, 0.75, 0.73, 1.0), vcol_top=(0.98, 0.97, 0.95, 1.0),
        )
        # Projecting NE courtyard gable block (u in [-14.8, -5.8], v in [+3.8, +6.1])
        self.add_oriented_box(
            cmx, cmz, -20.0, -5.0, u_m, v_m, -14.95, -5.75, 3.7, 6.25,
            "rubble_dark", uv_scale=4.6,
            vcol_bot=(0.60, 0.59, 0.58, 1.0), vcol_top=(0.86, 0.85, 0.84, 1.0),
        )
        self.add_oriented_box(
            cmx, cmz, -5.0, 12.3, u_m, v_m, -14.8, -5.8, 3.8, 6.1,
            "rubble", uv_scale=4.3,
            vcol_bot=(0.76, 0.75, 0.73, 1.0), vcol_top=(0.98, 0.97, 0.95, 1.0),
        )
        # Corner quoins on NE courtyard gable block
        self.add_corner_quoins(cmx, cmz, u_m, v_m, -14.8, 6.1, +1.0, -1.0, 0.8, 12.2, course_h=0.54)
        self.add_corner_quoins(cmx, cmz, u_m, v_m, -5.8, 6.1, -1.0, -1.0, 0.8, 12.2, course_h=0.54)

        # Lower notch-side block (u in [-0.4, +1.8], v in [+3.8, +6.1])
        self.add_oriented_box(
            cmx, cmz, -20.0, -5.0, u_m, v_m, -0.4, 1.9, 3.7, 6.25,
            "rubble_dark", uv_scale=4.6,
            vcol_bot=(0.60, 0.59, 0.58, 1.0), vcol_top=(0.86, 0.85, 0.84, 1.0),
        )
        self.add_oriented_box(
            cmx, cmz, -5.0, 9.6, u_m, v_m, -0.4, 1.8, 3.8, 6.1,
            "rubble", uv_scale=4.3,
            vcol_bot=(0.76, 0.75, 0.73, 1.0), vcol_top=(0.96, 0.95, 0.93, 1.0),
        )

        # Recessed multi-level gallery walkway ledges & dark recessed openings inside the courtyard notch (majorie_burgenwelt.jpg!)
        for gy in (4.0, 7.2):
            self.add_oriented_box(
                cmx, cmz, gy - 0.14, gy, u_m, v_m, -5.8, -0.4, 3.9, 5.55,
                "trim", uv_scale=2.4, vcol_bot=(0.56, 0.55, 0.52, 1.0), vcol_top=(0.72, 0.71, 0.68, 1.0), cap_bottom=True,
            )
            # Slender dark-iron gallery balustrade along notch balcony
            self.add_oriented_box(cmx, cmz, gy + 0.88, gy + 0.95, u_m, v_m, -5.8, -0.4, 5.45, 5.52, "iron", 1.0)
            for bu_i in (-5.0, -3.8, -2.6, -1.4):
                self.add_oriented_box(cmx, cmz, gy, gy + 0.90, u_m, v_m, bu_i - 0.025, bu_i + 0.025, 5.45, 5.52, "iron", 1.0)
            self.add_recessed_window(cmx, cmz, u_m, v_m, -3.1, 3.9, gy + 0.10, 1.15, 1.95, out_axis="+v", timber_frame=True)

        # Transverse asymmetric Valais slate roof (ridge along v_m at u=-10.0m)
        self.add_asymmetric_pitched_roof(
            cmx, cmz, y_eave_v0=12.3, y_eave_v1=9.6, y_ridge=15.1, v_ridge=-10.0,
            u_dir=v_m, v_dir=u_m, u0=-6.3, u1=6.1, v0=-14.8, v1=1.8,
            overhang_v=0.28, overhang_u=0.0, mat_roof="slate", mat_gable="rubble",
            cap_u0=True, cap_u1=True, add_gutters=True,
        )
        # Zinc valley/step flashing where NE transverse roof meets SW longitudinal roof
        self.add_oriented_box(
            cmx, cmz, 9.52, 9.72, u_m, v_m, 1.68, 1.96, -6.1, 6.2,
            "zinc", uv_scale=2.0,
        )
        # Crow-stepped gables on SE courtyard-facing end (v=+6.1) & NW rear end (v=-6.3)
        self.add_crow_stepped_gable(
            cmx, cmz, y_eave_v0=12.3, y_eave_v1=12.6, y_ridge=15.1, v_ridge=-10.0,
            u_dir=v_m, v_dir=u_m, u_face=6.1, v0=-14.8, v1=-5.6,
            n_steps=5, thickness=0.54, proud_h=0.68, outward_sign=1.0, mat_wall="rubble",
        )
        self.add_crow_stepped_gable(
            cmx, cmz, y_eave_v0=12.3, y_eave_v1=12.6, y_ridge=15.1, v_ridge=-10.0,
            u_dir=v_m, v_dir=u_m, u_face=-6.3, v0=-14.8, v1=-5.6,
            n_steps=5, thickness=0.52, proud_h=0.62, outward_sign=-1.0, mat_wall="rubble",
        )

        # NE courtyard gable windows: authentic 3 bays x 3 upper tiers + twin round attic oculi + tiny apex slit!
        for wy in (5.0, 8.1, 11.1):
            for wu in (-12.9, -10.2, -7.6):
                self.add_recessed_window(cmx, cmz, u_m, v_m, wu, 6.1, wy, 0.98, 1.48, out_axis="+v", mullion=True, timber_frame=True)
        # Twin round stone attic oculi + small central apex opening (matches majorie_burgenwelt.jpg!)
        self.add_round_oculus(cmx, cmz, u_m, v_m, -11.4, 6.1, 13.25, radius=0.26, out_axis="+v")
        self.add_round_oculus(cmx, cmz, u_m, v_m, -8.8, 6.1, 13.25, radius=0.26, out_axis="+v")
        self.add_recessed_window(cmx, cmz, u_m, v_m, -10.1, 6.1, 14.0, 0.28, 0.65, out_axis="+v", slit=True, timber_frame=False)

        # Courtyard entrance doorway + refined dark-steel museum entrance ramp with slender balustrades!
        self.add_recessed_window(cmx, cmz, u_m, v_m, -9.8, 6.1, 1.55, 1.32, 2.48, out_axis="+v", timber_frame=False)
        # Inclined dark-steel ramp deck (sloping from y=1.55 at doorway v=6.1 down to y=0.85 at v=10.2)
        ux_m, uz_m = u_m
        vx_m, vz_m = v_m

        def mpt(u: float, y: float, v: float):
            return (cmx + u * ux_m + v * vx_m, y, cmz + u * uz_m + v * vz_m)

        r_ctr = Vector(mpt(-9.8, 1.0, 8.1))
        # Ramp top deck
        self._emit_oriented([mpt(-10.55, 1.52, 6.1), mpt(-9.05, 1.52, 6.1), mpt(-9.05, 0.88, 10.2), mpt(-10.55, 0.88, 10.2)], r_ctr, "iron", 2.0, (0.72, 0.75, 0.80, 1.0))
        # Left & right inclined steel parapet balustrades (matching majorie_burgenwelt.jpg!)
        for ru_s in (-10.55, -9.05):
            r_in = ru_s + (0.09 if ru_s < -9.8 else -0.09)
            lo_r, hi_r = min(ru_s, r_in), max(ru_s, r_in)
            for rr_u in (lo_r, hi_r):
                self._emit_oriented(
                    [mpt(rr_u, 1.35, 6.1), mpt(rr_u, 0.76, 10.2), mpt(rr_u, 1.78, 10.2), mpt(rr_u, 2.42, 6.1)],
                    r_ctr, "iron", 2.0, (0.62, 0.65, 0.72, 1.0),
                )
            # Top handrail cap
            self._emit_oriented(
                [mpt(lo_r, 2.42, 6.1), mpt(hi_r, 2.42, 6.1), mpt(hi_r, 1.78, 10.2), mpt(lo_r, 1.78, 10.2)],
                r_ctr, "zinc", 1.5, (0.84, 0.86, 0.90, 1.0),
            )
        # Valais cobblestone/flagstone museum forecourt pad at foot of entrance ramp (raised cleanly above TIN!)
        self.add_oriented_box(
            cmx, cmz, 0.40, 1.42, u_m, v_m, -13.2, -6.2, 6.1, 11.4,
            "cobble", uv_scale=3.2, vcol_bot=(0.76, 0.75, 0.74, 1.0), vcol_top=(0.94, 0.93, 0.91, 1.0),
        )
        # Stone curb border around the cobblestone forecourt pad
        self.add_oriented_box(cmx, cmz, 1.24, 1.48, u_m, v_m, -13.3, -6.1, 11.3, 11.55, "trim", 2.0)
        # Slender courtyard bollard lamp post near ramp foot (visible in majorie_burgenwelt.jpg!)
        self.add_pipe_vertical(cmx, cmz, u_m, v_m, -8.4, 10.6, 1.40, 3.35, radius=0.04, mat_key="iron")
        self.add_oriented_box(cmx, cmz, 3.30, 3.54, u_m, v_m, -8.54, -8.26, 10.46, 10.74, "trim", 1.0)

        # Detailed chimney on NE roof
        self.add_chimney(
            cmx - 10.1 * u_m[0] + 0.5 * v_m[0], cmz - 10.1 * u_m[1] + 0.5 * v_m[1],
            13.6, 16.0, w=0.82, d=0.68, u_dir=u_m, v_dir=v_m, mat_body="rubble",
        )

        # 4b. SW Longitudinal-Ridge Wing (u in [+1.8, +14.2], v in [-6.0, +6.8], eaves +7.2, ridge +10.0)
        self.add_oriented_box(
            cmx, cmz, -24.0, -6.0, u_m, v_m, 1.65, 14.35, -6.15, 6.95,
            "rubble_dark", uv_scale=4.6,
            vcol_bot=(0.58, 0.57, 0.56, 1.0), vcol_top=(0.86, 0.85, 0.84, 1.0),
        )
        self.add_oriented_box(
            cmx, cmz, -6.0, 7.2, u_m, v_m, 1.8, 14.2, -6.0, 6.8,
            "rubble", uv_scale=4.3,
            vcol_bot=(0.74, 0.73, 0.71, 1.0), vcol_top=(0.98, 0.97, 0.95, 1.0),
        )
        # Dressed stone corner quoins on SW gable corners & SE corner
        self.add_corner_quoins(cmx, cmz, u_m, v_m, 14.2, 6.8, -1.0, -1.0, -5.5, 7.1, course_h=0.54)
        self.add_corner_quoins(cmx, cmz, u_m, v_m, 14.2, -6.0, -1.0, +1.0, -5.5, 7.1, course_h=0.54)
        self.add_corner_quoins(cmx, cmz, u_m, v_m, 1.8, 6.8, +1.0, -1.0, -4.0, 7.1, course_h=0.54)

        self.add_asymmetric_pitched_roof(
            cmx, cmz, y_eave_v0=7.2, y_eave_v1=7.2, y_ridge=10.0, v_ridge=0.4,
            u_dir=u_m, v_dir=v_m, u0=1.8, u1=14.2, v0=-6.0, v1=6.8,
            overhang_v=0.30, overhang_u=0.0, mat_roof="slate", mat_gable="rubble",
            cap_u0=True, cap_u1=True, add_gutters=True,
        )
        # Zinc rainwater downspout along SE facade near banner
        self.add_pipe_vertical(cmx, cmz, u_m, v_m, 13.7, 6.88, -4.8, 7.1, radius=0.052, mat_key="zinc")
        # Small stone chimney on SW wing roof (visible in valere_majorie.jpg!)
        self.add_chimney(
            cmx + 9.2 * u_m[0] + 1.4 * v_m[0], cmz + 9.2 * u_m[1] + 1.4 * v_m[1],
            9.3, 10.95, w=0.72, d=0.60, u_dir=u_m, v_dir=v_m, mat_body="rubble",
        )
        # Crow-stepped gable on SW end (u=+14.2) with dark slate coping slabs
        self.add_crow_stepped_gable(
            cmx, cmz, y_eave_v0=7.2, y_eave_v1=7.2, y_ridge=10.0, v_ridge=0.4,
            u_dir=u_m, v_dir=v_m, u_face=14.2, v0=-6.0, v1=6.8,
            n_steps=6, thickness=0.56, proud_h=0.72, outward_sign=1.0, mat_wall="rubble",
        )
        # SW Gable Windows (3 cols x 3 tiers + attic pair — flush stone surrounds, warm timber casements!)
        for wy in (-2.2, 1.2, 4.4):
            for wv in (-3.2, 0.4, 4.0):
                self.add_recessed_window(
                    cmx, cmz, u_m, v_m, 14.2, wv, wy, 1.14, 1.72,
                    out_axis="+u", mullion=(wy > 0.5), timber_frame=True, iron_grille=(wy < 0.0),
                )
        for wv in (-1.4, 2.2):
            self.add_recessed_window(cmx, cmz, u_m, v_m, 14.2, wv, 7.55, 0.88, 1.25, out_axis="+u", timber_frame=True)

        # SE Flank Windows (camera-facing, matching wikimedia_04_64662459.jpg!)
        for wu in (3.6, 6.8, 12.0):
            for wy in (0.8, 4.2):
                self.add_recessed_window(cmx, cmz, u_m, v_m, wu, 6.8, wy, 1.12, 1.68, out_axis="+v", mullion=(wy > 3.0), timber_frame=True)
            self.add_recessed_window(cmx, cmz, u_m, v_m, wu, 6.8, -2.55, 1.16, 1.78, out_axis="+v", arched=True, timber_frame=True, iron_grille=True)
        # NW Rear Flank Windows
        for wu in (4.0, 8.0, 11.8):
            for wy in (1.2, 4.4):
                self.add_recessed_window(cmx, cmz, u_m, v_m, wu, -6.0, wy, 1.10, 1.65, out_axis="-v", timber_frame=True)

        # Vertical cobalt-blue "musée d'art" banner on SE corner with steel standoff brackets!
        self.add_oriented_box(cmx, cmz, -1.8, 4.8, u_m, v_m, 8.85, 9.85, 6.88, 6.94, "iron", uv_scale=2.0)

        def _bpt(u: float, y: float, v: float):
            return (cmx + u * u_m[0] + v * v_m[0], y, cmz + u * u_m[1] + v * v_m[1])

        # Ensure outward-facing normal (+v_m) WITHOUT mirroring banner text left-to-right!
        bn_pts = [_bpt(9.85, -1.8, 6.96), _bpt(8.85, -1.8, 6.96), _bpt(8.85, 4.8, 6.96), _bpt(9.85, 4.8, 6.96)]
        bn_uvs = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
        vb_bn = [g2b(p) for p in bn_pts]
        if (vb_bn[1] - vb_bn[0]).cross(vb_bn[2] - vb_bn[0]).dot(g2b((v_m[0], 0.0, v_m[1]))) < 0.0:
            bn_pts = [bn_pts[1], bn_pts[0], bn_pts[3], bn_pts[2]]
        self._add_face(bn_pts, "banner", explicit_uvs=bn_uvs)
        for by_bar in (4.82, -1.82):
            self.add_oriented_box(cmx, cmz, by_bar - 0.04, by_bar + 0.04, u_m, v_m, 8.76, 9.94, 6.78, 7.02, "iron", 1.0)
            for bu_s in (8.82, 9.88):
                self.add_oriented_box(cmx, cmz, by_bar - 0.03, by_bar + 0.03, u_m, v_m, bu_s - 0.03, bu_s + 0.03, 6.76, 7.00, "iron", 1.0)

        # =====================================================================
        # 5. LUSH GREEN COURTYARDS, CRENELLATED WALL, FLUSH ROUND BASTION & EAST GARDEN
        #    Elevated cleanly above local RSGD/c2 ground TIN (61.1m left, 62.1m east)!
        # =====================================================================
        # 5a. Left Open Alpine-Green Courtyard Lawn (world Y=61.35m, completely clear of TIN!)
        courtyard_poly = [
            (-131.5, -267.0),
            (-128.5, -255.8),
            (-119.5, -260.2),
            (-112.8, -266.8),
            (-116.0, -272.5),
            (-123.5, -275.0),
        ]
        self.add_polygon_slab(courtyard_poly, y_bot_w=43.0, y_top_w=61.35, mat_top="turf", mat_side="rubble_dark")

        # Iconic sculptural red courtyard bench/lounger seated cleanly on the green lawn (valere_majorie.jpg!)
        r_bx, _, r_bz = w2l(-120.8, 61.35, -262.4)
        self.add_oriented_box(r_bx, r_bz, 1.35, 1.88, u_k, v_k, -1.05, 1.05, -0.42, 0.42, "bench_red", 1.0,
                              vcol_bot=(0.76, 0.72, 0.72, 1.0), vcol_top=(1.0, 0.96, 0.96, 1.0))
        self.add_oriented_box(r_bx, r_bz, 1.78, 2.14, u_k, v_k, -1.00, 0.15, -0.38, -0.10, "bench_red", 1.0)

        # Low crenellated grey rubble terrace wall along the LEFT courtyard cliff edge (with dark slate merlon coping!)
        self.add_terrace_wall((-128.8, -255.6), (-119.5, -260.0), y_bot_w=43.0, y_top_w=61.78, thickness=0.82, crenellated=True, batter=0.45)
        self.add_terrace_wall((-119.5, -260.0), (-112.5, -267.2), y_bot_w=43.0, y_top_w=61.78, thickness=0.82, crenellated=True, batter=0.45)

        # 5b. Right/East Lush Green Garden Terrace (world Y=62.25m — cleanly above TIN, flush with round bastion lawn!)
        east_terrace_poly = [
            (-110.4, -269.0),
            (-102.4, -273.0),
            (-99.6, -276.4),
            (-95.8, -285.5),
            (-108.0, -284.5),
            (-110.8, -276.5),
        ]
        self.add_polygon_slab(east_terrace_poly, y_bot_w=43.0, y_top_w=62.25, mat_top="turf", mat_side="rubble_dark")

        # Plain weathered rubble terrace wall from Gatehouse -> Round Bastion (3 recessed stone-linteled loopholes)
        self.add_terrace_wall((-110.2, -268.8), (-102.6, -273.0), y_bot_w=42.0, y_top_w=62.68, thickness=0.85, crenellated=False, batter=0.45, loopholes=3)

        # Smooth 28-segment round corner bastion turret at (-101.0, -274.2), flush at Y=62.68m with green lawn at 62.25m!
        bx, _, bz = w2l(-101.0, 60.0, -274.2)
        self.add_cylinder_bastion(bx, bz, y0=-18.0, y1=2.68, r_bot=3.15, r_top=2.72, segs=28, mat_key="rubble_rampart", uv_scale=4.2)
        # Iconic tall rectangular wrought-iron barred window on SE outer face of round bastion (wikimedia_00 & burgenwelt!)
        b_ang = math.radians(32.0)
        b_n = (math.cos(b_ang), math.sin(b_ang))
        b_w = (-b_n[1], b_n[0])
        self.add_recessed_window(
            bx, bz, b_w, b_n, 0.0, 2.78, -1.65, 0.66, 1.65,
            out_axis="+v", timber_frame=False, iron_grille=True,
        )

        # Plain weathered rubble wall continuing NE from Bastion along east garden edge (4 stone-linteled loopholes)
        self.add_terrace_wall((-99.6, -276.2), (-95.8, -285.5), y_bot_w=42.0, y_top_w=62.68, thickness=0.85, crenellated=False, batter=0.45, loopholes=4)

        # Sloped diagonal cliff buttress wall descending SE from bastion with thin dark slate coping & vertical slits (wikimedia_00!)
        self.add_terrace_wall(
            (-99.6, -273.6), (-93.0, -268.0),
            y_bot_w=42.0, y_top_w=56.8, y_top_w1=52.8,
            thickness=0.72, crenellated=False, batter=0.32, loopholes=2, slate_coping=True,
        )

        # =====================================================================
        # 6. LAYERED VALAIS GNEISS/SCHIST BEDROCK CLIFF-SKIRT APRONS
        #    Full DEM-spike coverage anchoring curtain wall & bastion cleanly into hillside!
        # =====================================================================
        self.add_sculpted_cliff_apron((-132.0, -254.0), (-119.5, -260.0), y_top_w=59.2, y_bot_w=35.5, out_dir_hint=(0.45, 0.89), out_reach_top=1.90, out_reach_bot=9.8, seed=601)
        self.add_sculpted_cliff_apron((-119.5, -260.0), (-112.5, -267.2), y_top_w=58.8, y_bot_w=35.5, out_dir_hint=(0.68, 0.73), out_reach_top=1.85, out_reach_bot=9.6, seed=602)
        self.add_sculpted_cliff_apron((-112.5, -267.2), (-102.6, -273.0), y_top_w=57.6, y_bot_w=35.5, out_dir_hint=(0.52, 0.85), out_reach_top=1.65, out_reach_bot=9.5, seed=603)
        self.add_cliff_crag_collar(bx, bz, y_top_w=57.0, y_bot_w=35.0, r_top=3.35, r_bot=9.8, segs=24, seed=604)
        self.add_sculpted_cliff_apron((-99.8, -273.6), (-93.0, -268.0), y_top_w=54.4, y_bot_w=35.0, out_dir_hint=(0.62, -0.78), out_reach_top=1.45, out_reach_bot=7.8, seed=605)
        self.add_sculpted_cliff_apron((-99.6, -276.2), (-95.8, -285.5), y_top_w=57.2, y_bot_w=35.5, out_dir_hint=(0.92, 0.39), out_reach_top=1.40, out_reach_bot=7.4, seed=606)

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


def verify_dsm_residual(glb_path: Path, cache_dir: Path, max_median_m: float = 0.80) -> dict[str, float]:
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
        verify_dsm_residual(glb_path, args.cache_dir, max_median_m=0.80)

    placements = {
        "landmark": "chateau_de_la_majorie_vidomnat",
        "kit": "landmarks/majorie_vidomnat",
        "coordinate_space": "sion_gltf_yup_meters",
        "reference": "swisstopo swissSURFACE3D 0.5m LiDAR DSM (bids 2648, 2694, 2727, 2737) + refs/closeups/majorie_burgenwelt.jpg + refs/valere_majorie.jpg + Wikimedia Commons",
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
                "note": "Tier 4 Grade A LiDAR-fitted Chateau de la Majorie & Vidomnat: finely-coursed Valais schist rubble with dressed corner quoins, dual slate-coped crow-stepped gables, zinc ridge/gutters/downspouts, 24-seg D-shaped stair turret, hollow barrel-vaulted gatehouse loggia & steps, notched Musee d'Art with gallery walkways, steel ramp, cobblestone forecourt & banner, alpine green courtyards, flush round bastion with barred window, and layered bedrock skirts",
            }
        ],
    }
    placements_path.write_text(json.dumps(placements, indent=2), encoding="utf-8")
    print(f"[Majorie] Wrote {placements_path}")


if __name__ == "__main__":
    main()
