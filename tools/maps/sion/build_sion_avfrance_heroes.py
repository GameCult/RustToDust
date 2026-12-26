#!/usr/bin/env python3
"""Deterministic Blender 5.3.1 generator for Avenue de France Hero Landmarks (Sion, Valais):
  1. av_de_france_ca_rotunda.glb — Right Hero (replaces swisstopo bid=1857):
       LiDAR-fitted 3-story curved architectural glass-and-aluminum curtain-wall C&A rotunda
       with dark reflective glazing & subtle monochrome fashion banner, recessed ground-floor
       retail display windows, red-bordered white oval C&A signage, cantilevered curved silver
       roof cornice, trimmed weathered copper-bronze horizontal louvered penthouse drum
       (matching dsm_05m y=21.6m), cream-limestone ashlar wing, lower 2-story west commercial
       gallery (y=14.55m), and LiDAR-matched rear commercial blocks.
  2. av_de_france_left_hero.glb — Peach-Salmon Restaurant Block (replaces swisstopo bid=1927):
       Authentic warm peach-salmon plaster facades, PLAIN blind peach-cream West gable facing
       the two little Valais villas (ZERO mural), dark charcoal/grey horizontal-striped stone
       ground-floor restaurant with terrace railing, 4 upper residential floors with dark
       rectangular steel-railed balconies, mansard/pitched slate roof, and rounded
       barrel-vaulted rooftop dormers (matching avfrance_salmon_1927_streetview.jpg).
  3. av_de_france_mural_1828.glb — Real Pastel Mural Apartment Block (replaces swisstopo bid=1828):
       Placed on bid=1828's exact world parcel behind the two red-shuttered villas. Soft pale
       lavender-grey stucco facades, 4 stacked curved semicircular teal-railed balconies on the
       Avenue de France facade, and the iconic Sion pastel geometric mural painted strictly on
       the blind pitched East gable wall facing the red-shuttered villas (ZERO windows on mural;
       matching avfrance_mural_1828_streetview.jpg & refs/av_de_france.jpg).

Coordinate convention:
  Authored directly in Sion world glTF Y-up meters, shifted by each asset's world anchor
  (ax, ay, az), converted to Blender Z-up via g2b(x, y, z) = (x, -z, y), exported with
  export_yup=True so Godot restores exact world coordinates at yaw_deg=0, scale=1.
  All foundations extend >= 3.0m below minimum surrounding terrain heightmap.

Usage:
  "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
      --background --factory-startup \\
      --python tools/maps/sion/build_sion_avfrance_heroes.py -- \\
      --out-dir assets/kits/sion/landmarks/av_de_france_heroes
"""
from __future__ import annotations

import argparse
import json
import math
import sys
import tempfile
from pathlib import Path
from typing import Sequence

import bmesh
import bpy
import numpy as np
from mathutils import Vector

# World anchors (glTF Y-up meters, yaw_deg=0, scale=1)
CA_ANCHOR = (-445.17, 6.75, 384.89)
LEFT_1927_ANCHOR = (-470.50, 6.00, 417.50)
MURAL_1828_ANCHOR = (-536.50, 4.30, 403.00)

REPLACES_CGA_BIDS = [1857, 1927, 1828]


def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def _save_jpg(arr: np.ndarray, path: Path, quality: int = 86):
    """Save HxWx3 float32 [0..1] array as JPEG with Raw view transform so values stay exact."""
    h, w, c = arr.shape
    flipped = np.flipud(np.clip(arr, 0.0, 1.0))
    rgba = np.ones((h, w, 4), dtype=np.float32)
    rgba[..., :c] = flipped
    img = bpy.data.images.new(name=path.stem, width=w, height=h, alpha=False, float_buffer=False)
    img.colorspace_settings.name = "Non-Color"
    img.pixels.foreach_set(rgba.ravel())
    sc = bpy.context.scene
    prev = (
        sc.render.image_settings.file_format,
        sc.render.image_settings.color_mode,
        sc.render.image_settings.quality,
        sc.view_settings.view_transform,
        sc.view_settings.look,
        sc.view_settings.exposure,
        sc.view_settings.gamma,
    )
    sc.view_settings.view_transform = "Raw"
    sc.view_settings.look = "None"
    sc.view_settings.exposure = 0.0
    sc.view_settings.gamma = 1.0
    sc.render.image_settings.file_format = "JPEG"
    sc.render.image_settings.color_mode = "RGB"
    sc.render.image_settings.quality = quality
    img.save_render(str(path), scene=sc)
    bpy.data.images.remove(img)
    (
        sc.render.image_settings.file_format,
        sc.render.image_settings.color_mode,
        sc.render.image_settings.quality,
        sc.view_settings.view_transform,
        sc.view_settings.look,
        sc.view_settings.exposure,
        sc.view_settings.gamma,
    ) = prev


def _tileable_fbm(res: int, octaves: list[tuple[int, float]], seed: int) -> np.ndarray:
    rng = np.random.default_rng(seed)
    acc = np.zeros((res, res), dtype=np.float32)
    total_w = 0.0
    yy = np.arange(res, dtype=np.float32)
    xx = np.arange(res, dtype=np.float32)
    for freq, amp in octaves:
        grid = rng.random((freq, freq), dtype=np.float32)
        fy = (yy / res) * freq
        fx = (xx / res) * freq
        y0 = np.floor(fy).astype(np.int32) % freq
        x0 = np.floor(fx).astype(np.int32) % freq
        y1 = (y0 + 1) % freq
        x1 = (x0 + 1) % freq
        ty = fy - np.floor(fy)
        tx = fx - np.floor(fx)
        ty = ty * ty * (3.0 - 2.0 * ty)
        tx = tx * tx * (3.0 - 2.0 * tx)
        v00 = grid[y0[:, None], x0[None, :]]
        v10 = grid[y0[:, None], x1[None, :]]
        v01 = grid[y1[:, None], x0[None, :]]
        v11 = grid[y1[:, None], x1[None, :]]
        val = (
            (v00 * (1.0 - tx[None, :]) + v10 * tx[None, :]) * (1.0 - ty[:, None])
            + (v01 * (1.0 - tx[None, :]) + v11 * tx[None, :]) * ty[:, None]
        )
        acc += val * amp
        total_w += amp
    return np.clip(acc / max(total_w, 1e-6), 0.0, 1.0)


def _height_to_normal(height: np.ndarray, strength: float) -> np.ndarray:
    dhdx = (np.roll(height, -1, axis=1) - np.roll(height, 1, axis=1)) * 0.5 * strength
    dhdy = (np.roll(height, -1, axis=0) - np.roll(height, 1, axis=0)) * 0.5 * strength
    nx, ny, nz = -dhdx, dhdy, np.ones_like(height)
    inv = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
    return np.stack([nx * inv * 0.5 + 0.5, ny * inv * 0.5 + 0.5, nz * inv * 0.5 + 0.5], axis=-1)


def _seg_dist(px: np.ndarray, py: np.ndarray, ax: float, ay: float, bx: float, by: float) -> np.ndarray:
    dx, dy = bx - ax, by - ay
    l2 = dx * dx + dy * dy + 1e-12
    t = np.clip(((px - ax) * dx + (py - ay) * dy) / l2, 0.0, 1.0)
    cx = ax + t * dx
    cy = ay + t * dy
    return np.hypot(px - cx, py - cy)


def _poly_mask(px: np.ndarray, py: np.ndarray, pts: list[tuple[float, float]]) -> np.ndarray:
    """Vectorized point-in-polygon mask."""
    inside = np.zeros(px.shape, dtype=bool)
    n = len(pts)
    for i in range(n):
        x1, y1 = pts[i]
        x2, y2 = pts[(i + 1) % n]
        cond = ((y1 > py) != (y2 > py)) & (px < (x2 - x1) * (py - y1) / ((y2 - y1) + 1e-12) + x1)
        inside ^= cond
    return inside


# ---------------------------------------------------------------------------
# Procedural Texture Generators
# ---------------------------------------------------------------------------

def _gen_ca_sign_tex(tex_dir: Path) -> Path:
    """512x320 crisp red-bordered white oval C&A commercial logo (matches refs/av_de_france.jpg)."""
    W, H = 512, 320
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    u = (xx / (W - 1)) * 2.0 - 1.0
    v = 1.0 - (yy / (H - 1)) * 2.0
    us = u - 0.14 * v

    r = np.hypot(u / 0.94, v / 0.88)
    arr = np.full((H, W, 3), 0.93, dtype=np.float32)

    rim_outer = (r <= 1.0) & (r >= 0.85)
    rim_white = (r <= 1.0) & (r >= 0.965)
    sheen = 0.94 + 0.06 * np.clip(v * 0.5 + 0.5, 0.0, 1.0)
    arr *= sheen[..., None]

    red = np.array([0.74, 0.10, 0.13], dtype=np.float32)
    navy = np.array([0.10, 0.19, 0.42], dtype=np.float32)
    white = np.array([0.95, 0.95, 0.94], dtype=np.float32)

    arr[rim_outer] = red
    arr[rim_white] = white

    rc = np.hypot((us + 0.42) / 0.24, v / 0.42)
    ang_c = np.arctan2(v, us + 0.42)
    c_mask = (rc <= 1.0) & (rc >= 0.56) & ~((ang_c > -0.58) & (ang_c < 0.58))

    d_amp1 = np.hypot((us - 0.00) / 0.11, (v - 0.17) / 0.14)
    d_amp2 = np.hypot((us + 0.02) / 0.13, (v + 0.14) / 0.16)
    d_amp_diag = _seg_dist(us, v, -0.05, 0.14, 0.14, -0.26)
    amp_mask = (
        ((d_amp1 <= 1.0) & (d_amp1 >= 0.46))
        | ((d_amp2 <= 1.0) & (d_amp2 >= 0.46))
        | (d_amp_diag < 0.042)
    )

    d_al = _seg_dist(us, v, 0.23, -0.38, 0.43, 0.39)
    d_ar = _seg_dist(us, v, 0.43, 0.39, 0.63, -0.38)
    d_ab = _seg_dist(us, v, 0.31, -0.10, 0.55, -0.10)
    a_mask = (d_al < 0.058) | (d_ar < 0.058) | (d_ab < 0.042)

    letters = (c_mask | amp_mask | a_mask) & (r < 0.82)
    arr[letters] = navy
    arr = np.where((r > 1.0)[..., None], red * 0.72, arr)

    p = tex_dir / "ca_sign_oval.jpg"
    _save_jpg(arr, p, quality=90)
    return p


def _gen_rotunda_glass_tex(tex_dir: Path) -> dict[str, Path]:
    """1024x1024 crisp dark architectural reflective glazing for the curved C&A rotunda:
    deep cool charcoal-blue-green structural glass (roughness ~0.08), subtle per-pane
    reflection variation, crisp dark recessed retail floor slabs, and a subtle desaturated
    monochrome fashion display banner visible behind the central curved panes
    (calibrated to refs/av_de_france.jpg)."""
    W, H = 1024, 1024
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    u = xx / (W - 1)
    v = 1.0 - yy / (H - 1)

    n = _tileable_fbm(512, [(4, 0.35), (14, 0.35), (48, 0.30)], 407)
    n_full = np.repeat(np.repeat(n, 2, axis=0), 2, axis=1)

    base = np.zeros((H, W, 3), dtype=np.float32)
    base[..., 0] = 0.085 + 0.055 * (v ** 1.15) + 0.012 * (n_full - 0.5)
    base[..., 1] = 0.135 + 0.075 * (v ** 1.05) + 0.014 * (n_full - 0.5)
    base[..., 2] = 0.140 + 0.070 * (v ** 1.05) + 0.014 * (n_full - 0.5)

    bay_idx = np.clip((u * 6.0).astype(np.int32), 0, 5)
    bay_jit = np.array([-0.012, 0.008, -0.005, 0.010, 0.004, -0.014], dtype=np.float32)[bay_idx]
    base += bay_jit[..., None]

    # Subtle desaturated monochrome fashion display banner behind the center-right curved panes
    bu = (u - 0.58) / 0.21
    bv = (v - 0.47) / 0.43
    in_banner = (np.abs(bu) < 0.96) & (np.abs(bv) < 0.96)
    edge_soft = np.clip((0.96 - np.abs(bu)) * 18.0, 0.0, 1.0) * np.clip((0.96 - np.abs(bv)) * 18.0, 0.0, 1.0)
    backdrop_luma = 0.62 + 0.09 * np.clip(0.5 + 0.4 * bv, 0.0, 1.0) - 0.08 * (bu * bu)

    head = np.exp(-(((bu - 0.04) / 0.19) ** 2 + ((bv - 0.62) / 0.14) ** 2))
    hair = np.exp(-(((bu - 0.06) / 0.26) ** 2 + ((bv - 0.60) / 0.19) ** 2))
    face_hi = np.exp(-(((bu - 0.03) / 0.11) ** 2 + ((bv - 0.61) / 0.10) ** 2))
    torso = np.exp(-(((bu - 0.02) / 0.32) ** 2 + ((bv - 0.20) / 0.31) ** 2))
    lapel = np.exp(-(((bu - 0.02) / 0.09) ** 2 + ((bv - 0.26) / 0.21) ** 2))
    leg_l = np.exp(-((((bu + 0.16) + 0.18 * (bv + 0.35)) / 0.15) ** 2 + ((bv + 0.35) / 0.38) ** 2))
    leg_r = np.exp(-((((bu - 0.22) - 0.22 * (bv + 0.28)) / 0.16) ** 2 + ((bv + 0.30) / 0.34) ** 2))

    fig_dark = np.clip(0.76 * torso + 0.62 * hair + 0.56 * leg_l + 0.54 * leg_r, 0.0, 0.84)
    fig_light = np.clip(0.36 * face_hi + 0.26 * lapel + 0.20 * head * (1.0 - 0.5 * hair), 0.0, 0.40)
    banner_luma = np.clip(backdrop_luma * (1.0 - 0.72 * fig_dark) + fig_light * 0.28, 0.07, 0.72)

    banner_rgb = np.stack([
        banner_luma * 0.66,
        banner_luma * 0.78,
        banner_luma * 0.75,
    ], axis=-1)
    blend = (in_banner.astype(np.float32) * edge_soft * 0.70)[..., None]
    base = base * (1.0 - blend) + banner_rgb * blend

    for fv in (0.333, 0.667):
        slab = np.exp(-((v - fv) / 0.011) ** 2)
        soffit = np.exp(-((v - (fv - 0.026)) / 0.016) ** 2) * 0.45
        base *= (1.0 - 0.78 * slab - 0.35 * soffit)[..., None]

    for cu in (0.17, 0.34, 0.67, 0.84):
        col_m = np.exp(-((u - cu) / 0.009) ** 2)
        base *= (1.0 - 0.34 * col_m)[..., None]

    diag1 = np.exp(-(((u * 0.85 - v * 0.55 + 0.12) / 0.09) ** 2)) * 0.075
    diag2 = np.exp(-(((u * 0.65 - v * 0.45 - 0.28) / 0.06) ** 2)) * 0.055
    sky_top = np.clip((v - 0.52) / 0.48, 0.0, 1.0) ** 1.4 * 0.065
    refl_tint = np.array([0.78, 0.92, 0.96], dtype=np.float32)
    base += (diag1 + diag2 + sky_top)[..., None] * refl_tint

    overhang_sh = np.clip((1.0 - v) / 0.07, 0.0, 1.0)
    base *= (0.48 + 0.52 * overhang_sh)[..., None]

    for bi in range(1, 6):
        bu_s = bi / 6.0
        seam = np.exp(-((u - bu_s) / 0.0028) ** 2)
        base *= (1.0 - 0.68 * seam)[..., None]

    base = np.clip(base, 0.02, 0.85)
    rough = np.full((H, W, 3), 0.080, dtype=np.float32) + 0.014 * (n_full[..., None] - 0.5)
    nrm = _height_to_normal(n_full * 0.08 + bay_jit * 0.15, strength=0.32)

    pb = tex_dir / "rotunda_glass_base.jpg"
    pr = tex_dir / "rotunda_glass_rough.jpg"
    pn = tex_dir / "rotunda_glass_nrm.jpg"
    _save_jpg(base, pb, quality=90)
    _save_jpg(rough, pr, quality=78)
    _save_jpg(nrm, pn, quality=78)
    return {"base": pb, "rough": pr, "normal": pn}


def _gen_copper_louver_tex(tex_dir: Path) -> dict[str, Path]:
    """512x512 matte weathered metallic-copper / dark-bronze architectural louver panels."""
    res = 512
    n_coarse = _tileable_fbm(res, [(4, 0.45), (12, 0.35), (32, 0.20)], 441)
    n_fine = _tileable_fbm(res, [(24, 0.40), (64, 0.35), (128, 0.25)], 442)
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)
    u = xx / res
    v = yy / res

    n_panels = 8
    panel_id = (u * n_panels).astype(np.int32) % n_panels
    rng = np.random.default_rng(443)
    panel_val = rng.uniform(-0.032, 0.032, n_panels).astype(np.float32)[panel_id]
    panel_warm = rng.uniform(-0.018, 0.018, n_panels).astype(np.float32)[panel_id]
    fu = (u * n_panels) % 1.0
    seam = (fu < 0.022) | (fu > 0.978)

    h_brush = 0.5 + 0.5 * np.sin(v * 210.0 + n_fine * 3.0)
    rain = 0.90 + 0.10 * np.sin(u * 48.0 + n_coarse * 5.0)

    base = np.zeros((res, res, 3), dtype=np.float32)
    base[..., 0] = (0.24 + 0.055 * (n_coarse - 0.5) + 0.020 * (h_brush - 0.5) + panel_val + panel_warm) * rain
    base[..., 1] = (0.125 + 0.032 * (n_coarse - 0.5) + 0.012 * (h_brush - 0.5) + panel_val * 0.75) * rain
    base[..., 2] = (0.105 + 0.028 * (n_coarse - 0.5) + 0.010 * (h_brush - 0.5) + panel_val * 0.65) * rain

    base[seam] *= 0.42
    base = np.clip(base, 0.03, 0.55)

    rough_v = np.clip(0.58 + 0.16 * (n_coarse - 0.5) + 0.08 * (n_fine - 0.5) + seam.astype(np.float32) * 0.22, 0.44, 0.85)
    rough = np.repeat(rough_v[..., None], 3, axis=-1)
    h_map = n_fine * 0.28 + h_brush * 0.14 - seam.astype(np.float32) * 0.65
    nrm = _height_to_normal(h_map, strength=2.2)

    pb = tex_dir / "ca_copper_louver_base.jpg"
    pr = tex_dir / "ca_copper_louver_rough.jpg"
    pn = tex_dir / "ca_copper_louver_nrm.jpg"
    _save_jpg(base, pb, quality=86)
    _save_jpg(rough, pr, quality=76)
    _save_jpg(nrm, pn, quality=76)
    return {"base": pb, "rough": pr, "normal": pn}


def _gen_cream_limestone_tex(tex_dir: Path) -> dict[str, Path]:
    """512x512 warm pale Valais cream-limestone ventilated ashlar panels."""
    res = 512
    n = _tileable_fbm(res, [(6, 0.35), (18, 0.35), (48, 0.20), (96, 0.10)], 501)
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)
    col = (xx / (res / 4.0)).astype(np.int32)
    row = (yy / (res / 8.0)).astype(np.int32)
    rng = np.random.default_rng(502)
    panel_jit = rng.uniform(-0.028, 0.028, (8, 4)).astype(np.float32)
    pj = panel_jit[row % 8, col % 4]

    fx = (xx % (res / 4.0)) / (res / 4.0)
    fy = (yy % (res / 8.0)) / (res / 8.0)
    joint = (fx < 0.020) | (fx > 0.980) | (fy < 0.026) | (fy > 0.974)

    base = np.zeros((res, res, 3), dtype=np.float32)
    base[..., 0] = 0.76 + 0.065 * (n - 0.5) + pj
    base[..., 1] = 0.71 + 0.060 * (n - 0.5) + pj
    base[..., 2] = 0.62 + 0.055 * (n - 0.5) + pj
    base[joint] *= 0.72

    h_map = n * 0.35 - joint.astype(np.float32) * 0.50
    pb = tex_dir / "ca_limestone_base.jpg"
    pn = tex_dir / "ca_limestone_nrm.jpg"
    _save_jpg(base, pb, quality=84)
    _save_jpg(_height_to_normal(h_map, 2.4), pn, quality=74)
    return {"base": pb, "normal": pn}


def _gen_striped_stone_tex(tex_dir: Path) -> dict[str, Path]:
    """512x512 dark charcoal / cool grey horizontal-striped stone cladding for bid=1927 ground floor
    (matches avfrance_salmon_1927_streetview.jpg restaurant base)."""
    res = 512
    n = _tileable_fbm(res, [(6, 0.35), (18, 0.35), (56, 0.20), (112, 0.10)], 631)
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)
    v = 1.0 - yy / (res - 1)
    u = xx / (res - 1)

    # 4 alternating bold horizontal stone bands (matches avfrance_salmon_1927_streetview.jpg!)
    band = (v * 6.0).astype(np.int32) % 2
    fv = (v * 6.0) % 1.0
    fu = (u * 3.0 + 0.5 * band) % 1.0
    joint = (fv < 0.045) | (fv > 0.955) | (fu < 0.015) | (fu > 0.985)

    dark_col = np.array([0.13, 0.14, 0.16], dtype=np.float32)
    light_col = np.array([0.54, 0.55, 0.56], dtype=np.float32)
    base = np.where((band == 0)[..., None], dark_col, light_col)
    base = base + 0.055 * (n[..., None] - 0.5)
    base[joint] *= 0.55
    base = np.clip(base, 0.04, 0.72)

    h_map = n * 0.35 - joint.astype(np.float32) * 0.65
    pb = tex_dir / "salmon_striped_stone_base.jpg"
    pn = tex_dir / "salmon_striped_stone_nrm.jpg"
    _save_jpg(base, pb, quality=86)
    _save_jpg(_height_to_normal(h_map, 2.8), pn, quality=76)
    return {"base": pb, "normal": pn}


def _gen_shopfront_tex(tex_dir: Path, with_red_promo: bool = True) -> Path:
    """512x256 ground-floor retail/restaurant display window with warm interior depth."""
    W, H = 512, 256
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    u = xx / (W - 1)
    v = 1.0 - yy / (H - 1)

    base = np.zeros((H, W, 3), dtype=np.float32)
    glow = np.clip(0.32 + 0.52 * v, 0.0, 1.0)
    base[..., 0] = 0.13 + 0.13 * glow
    base[..., 1] = 0.14 + 0.13 * glow
    base[..., 2] = 0.15 + 0.12 * glow

    for mx in (0.28, 0.72):
        bay = (np.abs(u - mx) < 0.10) & (v > 0.22) & (v < 0.78)
        base[bay] += np.array([0.09, 0.08, 0.06], dtype=np.float32)

    if with_red_promo:
        promo = (u > 0.07) & (u < 0.22) & (v > 0.08) & (v < 0.32)
        base[promo] = np.array([0.70, 0.11, 0.13], dtype=np.float32)

    streak = np.exp(-(((u * 0.7 - v * 0.5 - 0.15) / 0.12) ** 2))
    base += np.array([0.09, 0.12, 0.13], dtype=np.float32) * streak[..., None]

    fname = "ca_shopfront_base.jpg" if with_red_promo else "apt_shopfront_base.jpg"
    p = tex_dir / fname
    _save_jpg(base, p, quality=84)
    return p


def _gen_mural_1828_tex(tex_dir: Path) -> dict[str, Path]:
    """1024x1024 iconic Sion Avenue de France pastel geometric blind-gable mural for bid=1828!
    Calibrated directly to avfrance_mural_1828_streetview.jpg & refs/av_de_france.jpg:
      u = 0.0 (SE / back left in camera) .. 1.0 (NE / Avenue de France corner right in camera)
      v = 0.0 (ground y=4.30m)           .. 1.0 (gable peak y=24.85m, eave at v=0.820)
    """
    W, H = 1024, 1024
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    u = xx / (W - 1)
    v = 1.0 - yy / (H - 1)

    n_broad = _tileable_fbm(512, [(5, 0.50), (14, 0.50)], 601)
    n_broad = np.repeat(np.repeat(n_broad, 2, axis=0), 2, axis=1)
    n_stucco = _tileable_fbm(1024, [(28, 0.30), (72, 0.32), (160, 0.24), (320, 0.14)], 603)
    n_grit = _tileable_fbm(1024, [(192, 0.55), (384, 0.45)], 605)

    uj = u + (n_stucco - 0.5) * 0.0022
    vj = v + (n_grit - 0.5) * 0.0022

    # Authentic Valais mineral-paint pastel palette (matched to avfrance_mural_1828_streetview.jpg)
    col_sky = np.array([0.59, 0.73, 0.83], dtype=np.float32)      # sky-blue upper triangle
    col_sage = np.array([0.74, 0.78, 0.64], dtype=np.float32)     # warm sage/olive-cream right vertical panel
    col_peach = np.array([0.83, 0.73, 0.74], dtype=np.float32)    # soft peach-pink center panel
    col_lilac = np.array([0.70, 0.67, 0.77], dtype=np.float32)    # soft lilac/lavender lower-left
    col_pale = np.array([0.83, 0.82, 0.85], dtype=np.float32)     # pale lavender-grey outer strips
    col_pale_blue = np.array([0.74, 0.80, 0.82], dtype=np.float32)  # pale blue-grey lower wedge
    col_terra = np.array([0.66, 0.41, 0.32], dtype=np.float32)    # terracotta angled chevron ribbons

    # Base: pale lavender-grey stucco
    arr = np.broadcast_to(col_pale, (H, W, 3)).copy()

    # Center soft peach-pink vertical region (u ~ 0.43..0.63)
    peach_poly = [(0.43, 0.00), (0.63, 0.00), (0.63, 0.69), (0.43, 0.64)]
    arr[_poly_mask(uj, vj, peach_poly)] = col_peach

    # Pale blue-grey lower-center triangle wedge (visible right above the hedges in streetview!)
    wedge_poly = [(0.43, 0.00), (0.66, 0.00), (0.61, 0.18), (0.43, 0.25)]
    arr[_poly_mask(uj, vj, wedge_poly)] = col_pale_blue

    # Lower-left lilac/lavender polygon (u ~ 0.22..0.43, below left terracotta ribbon)
    lilac_poly = [(0.22, 0.00), (0.43, 0.00), (0.43, 0.55), (0.22, 0.70)]
    arr[_poly_mask(uj, vj, lilac_poly)] = col_lilac

    # Right tall warm sage/olive-cream vertical panel (u ~ 0.61..0.89, slanted top!)
    sage_poly = [(0.61, 0.00), (0.89, 0.00), (0.89, 0.83), (0.61, 0.67)]
    arr[_poly_mask(uj, vj, sage_poly)] = col_sage

    # Far-right narrow lavender-pink border strip along Avenue de France corner (u > 0.89)
    arr[uj > 0.89] = np.array([0.82, 0.77, 0.83], dtype=np.float32)

    # Sky-blue upper gable triangle/pentagon filling the entire peak
    sky_poly = [
        (0.00, 0.82), (0.14, 0.79), (0.35, 0.63), (0.31, 0.59),
        (0.61, 0.62), (0.61, 0.68), (0.56, 0.71), (0.89, 0.86),
        (1.00, 0.82), (1.00, 1.00), (0.00, 1.00),
    ]
    arr[_poly_mask(uj, vj, sky_poly)] = col_sky

    # Crisp terracotta angled chevron ribbons (exact match to avfrance_mural_1828_streetview.jpg!)
    # 1. Left angled ribbon descending from upper-left eave into center-left with stepped notch
    arr[_poly_mask(uj, vj, [(0.12, 0.79), (0.35, 0.63), (0.31, 0.59), (0.12, 0.72)])] = col_terra
    arr[_poly_mask(uj, vj, [(0.26, 0.63), (0.35, 0.63), (0.53, 0.51), (0.44, 0.51)])] = col_terra
    # 2. Right angled boomerang/chevron ribbon topping the sage/olive panel
    arr[_poly_mask(uj, vj, [(0.55, 0.72), (0.89, 0.87), (0.89, 0.82), (0.61, 0.67)])] = col_terra
    arr[_poly_mask(uj, vj, [(0.55, 0.72), (0.61, 0.67), (0.61, 0.60), (0.57, 0.65)])] = col_terra

    # Soften vector edges slightly so shapes read as painted alpine render
    for _ in range(2):
        arr = (
            arr
            + np.roll(arr, 1, axis=0) + np.roll(arr, -1, axis=0)
            + np.roll(arr, 1, axis=1) + np.roll(arr, -1, axis=1)
        ) * 0.2

    plaster_tone = np.array([0.79, 0.78, 0.77], dtype=np.float32)
    arr = arr * 0.92 + plaster_tone * 0.08

    stucco_mod = 1.0 + 0.065 * (n_broad - 0.5) + 0.075 * (n_stucco - 0.5) + 0.040 * (n_grit - 0.5)
    v_gable_top = np.where(u <= 0.50, 0.82 + 0.18 * (u / 0.50), 1.0 - 0.18 * ((u - 0.50) / 0.50))
    dist_from_eave = np.clip(v_gable_top - v, 0.0, 1.0)
    eave_stain = 1.0 - 0.11 * np.exp(-dist_from_eave / 0.04) * (0.65 + 0.35 * n_broad)
    rain_streaks = 0.955 + 0.045 * np.sin(u * 54.0 + n_broad * 6.0) * (0.55 + 0.45 * np.exp(-dist_from_eave / 0.25))

    mortar_line = np.zeros((H, W), dtype=np.float32)
    for mv in (0.24, 0.46, 0.68):
        mortar_line += np.exp(-(((v - mv) + (n_broad - 0.5) * 0.004) / 0.0018) ** 2) * 0.045

    base_ao = np.clip(0.80 + 0.20 * (v / 0.14), 0.80, 1.0)
    arr = np.clip(
        arr * stucco_mod[..., None] * rain_streaks[..., None] * eave_stain[..., None] * base_ao[..., None] * (1.0 - mortar_line)[..., None],
        0.0, 1.0,
    )

    rough_v = np.clip(0.88 + 0.08 * (n_stucco - 0.5) + 0.04 * (n_broad - 0.5), 0.80, 0.96)
    rough = np.repeat(rough_v[..., None], 3, axis=-1)
    h_map = n_broad * 0.25 + n_stucco * 0.50 + n_grit * 0.25 - mortar_line * 0.8

    pb = tex_dir / "mural_1828_base.jpg"
    pr = tex_dir / "mural_1828_rough.jpg"
    pn = tex_dir / "mural_1828_nrm.jpg"
    _save_jpg(arr, pb, quality=88)
    _save_jpg(rough, pr, quality=76)
    _save_jpg(_height_to_normal(h_map, 2.6), pn, quality=78)
    return {"base": pb, "rough": pr, "normal": pn}


def _gen_plaster_tex(tex_dir: Path, name: str, rgb: tuple[float, float, float], seed: int) -> dict[str, Path]:
    res = 256
    n = _tileable_fbm(res, [(4, 0.35), (14, 0.35), (40, 0.20), (80, 0.10)], seed)
    base = np.zeros((res, res, 3), dtype=np.float32)
    for c in range(3):
        base[..., c] = rgb[c] + 0.05 * (n - 0.5)
    pb = tex_dir / f"{name}_base.jpg"
    pn = tex_dir / f"{name}_nrm.jpg"
    _save_jpg(base, pb, quality=84)
    _save_jpg(_height_to_normal(n, 1.8), pn, quality=74)
    return {"base": pb, "normal": pn}


def _gen_apt_window_tex(tex_dir: Path) -> Path:
    """256x256 Swiss apartment reflective glazing with cool Valais sky tint, top shutter box & soft curtains."""
    res = 256
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)
    u = xx / (res - 1)
    v = 1.0 - yy / (res - 1)

    base = np.zeros((res, res, 3), dtype=np.float32)
    sky = np.clip(0.22 + 0.78 * v, 0.0, 1.0)
    base[..., 0] = 0.12 + 0.16 * sky
    base[..., 1] = 0.16 + 0.19 * sky
    base[..., 2] = 0.20 + 0.22 * sky

    curtain = (u < 0.24) | (u > 0.76)
    base[curtain] = base[curtain] * 0.65 + np.array([0.44, 0.43, 0.41], dtype=np.float32) * 0.35

    shutter = v > 0.82
    slat = 0.82 + 0.18 * np.sin(v * 180.0)
    base[shutter] = np.array([0.30, 0.31, 0.33], dtype=np.float32) * slat[shutter, None]

    mull = np.abs(u - 0.5) < 0.025
    base[mull] = np.array([0.22, 0.23, 0.25], dtype=np.float32)

    p = tex_dir / "apt_window_glass.jpg"
    _save_jpg(base, p, quality=84)
    return p


def _make_mat(name: str, col=(0.5, 0.5, 0.5, 1.0), metallic=0.0, roughness=0.80, tex: dict[str, Path] | None = None):
    mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    bsdf.inputs["Base Color"].default_value = col
    bsdf.inputs["Metallic"].default_value = metallic
    bsdf.inputs["Roughness"].default_value = roughness
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
    if tex:
        if "base" in tex:
            tb = nt.nodes.new("ShaderNodeTexImage")
            tb.image = bpy.data.images.load(str(tex["base"]))
            tb.image.colorspace_settings.name = "sRGB"
            tb.image.pack()
            nt.links.new(tb.outputs["Color"], bsdf.inputs["Base Color"])
        if "rough" in tex:
            tr = nt.nodes.new("ShaderNodeTexImage")
            tr.image = bpy.data.images.load(str(tex["rough"]))
            tr.image.colorspace_settings.name = "Non-Color"
            tr.image.pack()
            nt.links.new(tr.outputs["Color"], bsdf.inputs["Roughness"])
        if "normal" in tex:
            tn = nt.nodes.new("ShaderNodeTexImage")
            tn.image = bpy.data.images.load(str(tex["normal"]))
            tn.image.colorspace_settings.name = "Non-Color"
            tn.image.pack()
            nmap = nt.nodes.new("ShaderNodeNormalMap")
            nmap.inputs["Strength"].default_value = 0.75
            nt.links.new(tn.outputs["Color"], nmap.inputs["Color"])
            nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])
    mat.use_backface_culling = True
    return mat


# ---------------------------------------------------------------------------
# World-Space Mesh Builder Helper
# ---------------------------------------------------------------------------

class WorldBuilder:
    def __init__(self, anchor: tuple[float, float, float], mats: dict[str, bpy.types.Material]):
        self.ax, self.ay, self.az = anchor
        self.mats = mats
        self.mat_order = list(mats.keys())
        self.mat_idx = {k: i for i, k in enumerate(self.mat_order)}
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")

    def _to_local_b(self, p: Sequence[float]) -> Vector:
        return g2b((p[0] - self.ax, p[1] - self.ay, p[2] - self.az))

    def add_face(self, verts_w: Sequence[Sequence[float]], mat: str, uvs=None, smooth: bool = False):
        bvs = [self.bm.verts.new(self._to_local_b(v)) for v in verts_w]
        try:
            f = self.bm.faces.new(bvs)
        except ValueError:
            return None
        f.material_index = self.mat_idx[mat]
        f.smooth = smooth
        if uvs is not None:
            for lp, uv in zip(f.loops, uvs):
                lp[self.uv_layer].uv = uv
        else:
            v0 = np.array(verts_w[0], dtype=float)
            v1 = np.array(verts_w[1], dtype=float)
            v2 = np.array(verts_w[-1], dtype=float)
            n = np.cross(v1 - v0, v2 - v0)
            if abs(n[1]) > max(abs(n[0]), abs(n[2])):
                for lp, v in zip(f.loops, verts_w):
                    lp[self.uv_layer].uv = (v[0] * 0.16, v[2] * 0.16)
            elif abs(n[0]) > abs(n[2]):
                for lp, v in zip(f.loops, verts_w):
                    lp[self.uv_layer].uv = (v[2] * 0.16, v[1] * 0.16)
            else:
                for lp, v in zip(f.loops, verts_w):
                    lp[self.uv_layer].uv = (v[0] * 0.16, v[1] * 0.16)
        return f

    def add_oriented_box(
        self,
        origin_xz: tuple[float, float],
        u_dir: tuple[float, float],
        v_dir: tuple[float, float],
        u0: float, u1: float,
        y0: float, y1: float,
        v0: float, v1: float,
        mat: str,
        uv_scale: float = 0.20,
    ):
        ox, oz = origin_xz
        ux, uz = u_dir
        vx, vz = v_dir
        cross_y = ux * vz - uz * vx
        if cross_y < 0:
            v0, v1 = -v1, -v0
            vx, vz = -vx, -vz

        def pt(u, y, v):
            return (ox + u * ux + v * vx, y, oz + u * uz + v * vz)

        b00 = pt(u0, y0, v0); b10 = pt(u1, y0, v0); b11 = pt(u1, y0, v1); b01 = pt(u0, y0, v1)
        t00 = pt(u0, y1, v0); t10 = pt(u1, y1, v0); t11 = pt(u1, y1, v1); t01 = pt(u0, y1, v1)

        du = abs(u1 - u0) * uv_scale
        dv = abs(v1 - v0) * uv_scale
        dy = abs(y1 - y0) * uv_scale
        self.add_face([b01, b11, t11, t01], mat, [(0, 0), (du, 0), (du, dy), (0, dy)])
        self.add_face([b10, b00, t00, t10], mat, [(0, 0), (du, 0), (du, dy), (0, dy)])
        self.add_face([b11, b10, t10, t11], mat, [(0, 0), (dv, 0), (dv, dy), (0, dy)])
        self.add_face([b00, b01, t01, t00], mat, [(0, 0), (dv, 0), (dv, dy), (0, dy)])
        self.add_face([t01, t11, t10, t00], mat, [(0, 0), (du, 0), (du, dv), (0, dv)])
        self.add_face([b00, b10, b11, b01], mat, [(0, 0), (du, 0), (du, dv), (0, dv)])

    def add_extruded_poly(
        self,
        poly_xz: list[tuple[float, float]],
        y0: float,
        y1: float,
        wall_mat: str,
        roof_mat: str,
        uv_scale: float = 0.16,
        bottom_mat: str | None = None,
    ):
        area2 = 0.0
        n = len(poly_xz)
        for i in range(n):
            x0, z0 = poly_xz[i]
            x1, z1 = poly_xz[(i + 1) % n]
            area2 += x0 * (-z1) - x1 * (-z0)
        pts = list(poly_xz) if area2 > 0 else list(reversed(poly_xz))

        for i in range(n):
            x0, z0 = pts[i]
            x1, z1 = pts[(i + 1) % n]
            seg_len = math.hypot(x1 - x0, z1 - z0)
            if seg_len < 1e-4:
                continue
            du = seg_len * uv_scale
            dy = (y1 - y0) * uv_scale
            self.add_face(
                [(x0, y0, z0), (x1, y0, z1), (x1, y1, z1), (x0, y1, z0)],
                wall_mat,
                [(0, 0), (du, 0), (du, dy), (0, dy)],
            )
        self.add_face([(x, y1, z) for x, z in pts], roof_mat)
        self.add_face([(x, y0, z) for x, z in reversed(pts)], bottom_mat or roof_mat)

    def add_cyl_arc_wall(
        self,
        cx: float,
        cz: float,
        radius: float,
        ang0: float,
        ang1: float,
        y0: float,
        y1: float,
        segs: int,
        mat: str,
        u_range: tuple[float, float] = (0.0, 1.0),
        v_range: tuple[float, float] = (0.0, 1.0),
        smooth: bool = True,
        thickness: float = 0.0,
        cap_mat: str | None = None,
        bottom_mat: str | None = None,
    ):
        da = (ang1 - ang0) / segs
        step_dir = -1 if da < 0 else 1
        for i in range(segs):
            a0 = ang0 + da * i
            a1 = ang0 + da * (i + 1)
            t0 = i / segs
            t1 = (i + 1) / segs
            u0 = u_range[0] + (u_range[1] - u_range[0]) * t0
            u1 = u_range[0] + (u_range[1] - u_range[0]) * t1
            v0, v1 = v_range

            p00 = (cx + radius * math.cos(a0), y0, cz + radius * math.sin(a0))
            p10 = (cx + radius * math.cos(a1), y0, cz + radius * math.sin(a1))
            p11 = (cx + radius * math.cos(a1), y1, cz + radius * math.sin(a1))
            p01 = (cx + radius * math.cos(a0), y1, cz + radius * math.sin(a0))

            if step_dir < 0:
                self.add_face([p00, p10, p11, p01], mat, [(u0, v0), (u1, v0), (u1, v1), (u0, v1)], smooth=smooth)
            else:
                self.add_face([p10, p00, p01, p11], mat, [(u1, v0), (u0, v0), (u0, v1), (u1, v1)], smooth=smooth)

            if thickness > 0.0:
                ri = radius - thickness
                q00 = (cx + ri * math.cos(a0), y0, cz + ri * math.sin(a0))
                q10 = (cx + ri * math.cos(a1), y0, cz + ri * math.sin(a1))
                q11 = (cx + ri * math.cos(a1), y1, cz + ri * math.sin(a1))
                q01 = (cx + ri * math.cos(a0), y1, cz + ri * math.sin(a0))
                cm = cap_mat or mat
                bm_mat = bottom_mat or cm
                if step_dir < 0:
                    self.add_face([p01, p11, q11, q01], cm)
                    self.add_face([q00, q10, p10, p00], bm_mat)
                    self.add_face([q10, q00, q01, q11], cm, smooth=smooth)
                else:
                    self.add_face([p11, p01, q01, q11], cm)
                    self.add_face([q10, q00, p00, p10], bm_mat)
                    self.add_face([q00, q10, q11, q01], cm, smooth=smooth)

    def add_barrel_dormer(
        self,
        origin_xz: tuple[float, float],
        u_dir: tuple[float, float],
        out_dir: tuple[float, float],
        u_center: float,
        y_base: float,
        width: float,
        arch_r: float,
        depth_back: float,
        depth_front: float,
        hood_mat: str,
        frame_mat: str,
        glass_mat: str,
        segs: int = 10,
    ):
        """Rounded barrel-vaulted zinc rooftop dormer (matches avfrance_salmon_1927_streetview.jpg)."""
        ox, oz = origin_xz
        ux, uz = u_dir
        vx, vz = out_dir

        def pt(du: float, y: float, dv: float):
            u = u_center + du
            return (ox + u * ux + dv * vx, y, oz + u * uz + dv * vz)

        hw = width * 0.5
        wall_h = 0.55
        # Cheek walls (vertical base below arch springline)
        self.add_oriented_box(origin_xz, u_dir, out_dir, u_center - hw, u_center + hw, y_base - 0.35, y_base + wall_h, -depth_back, depth_front, hood_mat)

        # Semicircular barrel vault roof from angle 0..pi
        y_spr = y_base + wall_h
        front_arc = []
        back_arc = []
        for i in range(segs + 1):
            a = math.pi * (i / segs)
            du = hw * math.cos(a)
            dy = arch_r * math.sin(a)
            front_arc.append(pt(du, y_spr + dy, depth_front + 0.08))
            back_arc.append(pt(du, y_spr + dy, -depth_back))

        # Check winding for outward-facing hood segments
        cross_y = ux * vz - uz * vx
        for i in range(segs):
            if cross_y >= 0:
                self.add_face([front_arc[i], front_arc[i + 1], back_arc[i + 1], back_arc[i]], hood_mat, smooth=True)
            else:
                self.add_face([front_arc[i + 1], front_arc[i], back_arc[i], back_arc[i + 1]], hood_mat, smooth=True)

        # Front tympanum & rear cap
        f_poly = list(front_arc) + [pt(-hw, y_spr, depth_front + 0.08), pt(hw, y_spr, depth_front + 0.08)]
        b_poly = list(reversed(back_arc)) + [pt(hw, y_spr, -depth_back), pt(-hw, y_spr, -depth_back)]
        if cross_y >= 0:
            self.add_face(f_poly, frame_mat)
            self.add_face(b_poly, hood_mat)
        else:
            self.add_face(list(reversed(f_poly)), frame_mat)
            self.add_face(list(reversed(b_poly)), hood_mat)

        # Recessed dormer window pane on front face
        self.add_oriented_box(
            origin_xz, u_dir, out_dir,
            u_center - hw * 0.68, u_center + hw * 0.68,
            y_base + 0.05, y_spr + arch_r * 0.55,
            depth_front - 0.04, depth_front + 0.11,
            glass_mat,
        )

    def add_semicircular_balcony(
        self,
        origin_xz: tuple[float, float],
        u_dir: tuple[float, float],
        out_dir: tuple[float, float],
        u_center: float,
        y_floor: float,
        radius: float,
        slab_mat: str,
        rail_mat: str,
        frame_mat: str,
        glass_mat: str,
        segs: int = 12,
    ):
        """Curved semicircular concrete balcony with teal-green steel railing (bid=1828)."""
        ox, oz = origin_xz
        ux, uz = u_dir
        vx, vz = out_dir
        cx = ox + u_center * ux
        cz = oz + u_center * uz

        # Outward angle in XZ plane: atan2(vz, vx)
        a_out = math.atan2(vz, vx)
        # Semicircle spans [a_out - pi/2, a_out + pi/2]
        ang0 = a_out - math.pi * 0.5
        ang1 = a_out + math.pi * 0.5

        # Concrete floor slab (solid extruded semicircle, 0.20m thick, anchored slightly into wall)
        slab_pts = [
            (cx + radius * math.cos(ang0) - 0.15 * vx, cz + radius * math.sin(ang0) - 0.15 * vz),
        ]
        for i in range(segs + 1):
            a = ang0 + (ang1 - ang0) * (i / segs)
            slab_pts.append((cx + radius * math.cos(a), cz + radius * math.sin(a)))
        slab_pts.append(
            (cx + radius * math.cos(ang1) - 0.15 * vx, cz + radius * math.sin(ang1) - 0.15 * vz),
        )
        self.add_extruded_poly(slab_pts, y_floor - 0.20, y_floor, slab_mat, slab_mat, uv_scale=0.30)

        # Curved teal-green steel railing: top handrail, mid rail, lower rail
        r_rail = radius - 0.06
        for ry, rh in ((y_floor + 0.94, 0.06), (y_floor + 0.52, 0.045), (y_floor + 0.12, 0.045)):
            self.add_cyl_arc_wall(
                cx, cz, r_rail, ang1, ang0, ry, ry + rh, segs,
                rail_mat, smooth=True, thickness=0.05, cap_mat=rail_mat, bottom_mat=rail_mat,
            )

        # Vertical teal railing balusters around the semicircular arc
        for bi in range(segs + 1):
            a = ang0 + (ang1 - ang0) * (bi / segs)
            ca, sa = math.cos(a), math.sin(a)
            px = cx + (r_rail - 0.025) * ca
            pz = cz + (r_rail - 0.025) * sa
            self.add_oriented_box(
                (px, pz), (-sa, ca), (ca, sa),
                -0.024, 0.024, y_floor, y_floor + 0.98, -0.024, 0.024, rail_mat,
            )

        # Balcony French door recessed in facade behind the curved balcony
        self.add_oriented_box(
            origin_xz, u_dir, out_dir,
            u_center - 0.92, u_center + 0.92,
            y_floor, y_floor + 2.25, -0.08, 0.08, frame_mat,
        )
        self.add_oriented_box(
            origin_xz, u_dir, out_dir,
            u_center - 0.82, u_center + 0.82,
            y_floor + 0.06, y_floor + 2.18, -0.04, 0.10, glass_mat,
        )

    def finalize(self, name: str):
        bmesh.ops.remove_doubles(self.bm, verts=self.bm.verts, dist=0.001)
        mesh = bpy.data.meshes.new(name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for k in self.mat_order:
            mesh.materials.append(self.mats[k])
        tri_count = sum(max(len(p.vertices) - 2, 1) for p in mesh.polygons)
        obj = bpy.data.objects.new(name, mesh)
        bpy.context.collection.objects.link(obj)
        return obj, tri_count


def _export_glb(obj, out_glb: Path) -> int:
    bpy.ops.object.select_all(action="DESELECT")
    obj.select_set(True)
    bpy.context.view_layer.objects.active = obj
    bpy.ops.export_scene.gltf(
        filepath=str(out_glb),
        export_format="GLB",
        use_selection=True,
        export_yup=True,
        export_apply=True,
        export_texcoords=True,
        export_normals=True,
        export_materials="EXPORT",
        export_image_format="JPEG",
        export_jpeg_quality=84,
    )
    return out_glb.stat().st_size


# ---------------------------------------------------------------------------
# Hero 1: Right C&A Curved-Glass Rotunda & Commercial Complex (replaces bid=1857)
# ---------------------------------------------------------------------------

def build_ca_rotunda(tex_dir: Path, out_glb: Path) -> tuple[int, int]:
    bpy.ops.wm.read_factory_settings(use_empty=True)

    t_glass = _gen_rotunda_glass_tex(tex_dir)
    t_copper = _gen_copper_louver_tex(tex_dir)
    t_stone = _gen_cream_limestone_tex(tex_dir)
    t_sign = _gen_ca_sign_tex(tex_dir)
    t_shop = _gen_shopfront_tex(tex_dir, with_red_promo=True)
    t_white = _gen_plaster_tex(tex_dir, "ca_west_plaster", (0.81, 0.80, 0.77), 510)
    t_win = _gen_apt_window_tex(tex_dir)

    mats = {
        "rotunda_glass": _make_mat("ca_rotunda_glass", metallic=0.36, roughness=0.080, tex=t_glass),
        "cream_limestone": _make_mat("ca_cream_limestone", roughness=0.80, tex=t_stone),
        "west_plaster": _make_mat("ca_west_plaster", roughness=0.84, tex=t_white),
        "ca_sign": _make_mat("ca_sign_oval", roughness=0.26, tex={"base": t_sign}),
        "shopfront": _make_mat("ca_shopfront", metallic=0.14, roughness=0.14, tex={"base": t_shop}),
        "apt_glass": _make_mat("ca_wing_glass", metallic=0.22, roughness=0.10, tex={"base": t_win}),
        "silver_alum": _make_mat("ca_silver_alum", col=(0.64, 0.66, 0.68, 1.0), metallic=0.72, roughness=0.30),
        "dark_alum": _make_mat("ca_dark_alum", col=(0.13, 0.14, 0.16, 1.0), metallic=0.55, roughness=0.38),
        "copper_louver": _make_mat("ca_copper_louver", metallic=0.58, roughness=0.58, tex=t_copper),
        "drum_recess": _make_mat("ca_drum_recess", col=(0.055, 0.042, 0.040, 1.0), metallic=0.20, roughness=0.88),
        "fascia_grey": _make_mat("ca_fascia_grey", col=(0.74, 0.74, 0.72, 1.0), metallic=0.08, roughness=0.60),
        "dark_plinth": _make_mat("ca_dark_plinth", col=(0.22, 0.22, 0.21, 1.0), metallic=0.0, roughness=0.86),
        "flat_roof": _make_mat("ca_flat_roof", col=(0.32, 0.32, 0.31, 1.0), metallic=0.0, roughness=0.88),
        "sign_rim": _make_mat("ca_sign_rim", col=(0.72, 0.10, 0.13, 1.0), metallic=0.15, roughness=0.35),
    }

    b = WorldBuilder(CA_ANCHOR, mats)

    s_dx, s_dz = -596.68 - (-445.17), 350.25 - 384.89
    s_len = math.hypot(s_dx, s_dz)
    s_ux, s_uz = s_dx / s_len, s_dz / s_len
    s_out = (s_uz, -s_ux)  # outward SSW toward Avenue de France

    # 1. LIDAR-FITTED 3-STORY CURVED-GLASS C&A ROTUNDA AT THE SE CORNER!
    # Real 0.5m LiDAR DSM over SE rotunda: cornice ~19.0m, copper louvered penthouse drum top = 21.57m!
    rot_cx, rot_cz = -449.20, 379.55
    rot_r = 5.85
    ang0 = 1.42
    ang1 = -0.68
    segs = 28

    y_buried = 1.50
    y_fascia_bot = 9.55
    y_glass_bot = 10.35
    y_glass_top = 18.50
    y_cornice_top = 19.08
    y_drum_top = 21.62   # Trimmed from 28.50m -> 21.62m! Matches dsm_05m (21.57m) & encloses RCGA (21.49m)

    # Ground-floor dark granite base plinth & recessed retail shopfront glazing
    b.add_cyl_arc_wall(rot_cx, rot_cz, rot_r - 0.15, ang0, ang1, y_buried, 6.90, segs, "dark_plinth", smooth=True)
    b.add_cyl_arc_wall(rot_cx, rot_cz, rot_r - 0.35, ang0, ang1, 6.85, y_fascia_bot, segs, "shopfront", (0.0, 2.0), (0.0, 1.0), smooth=True)
    for i in range(9):
        a = ang0 + (ang1 - ang0) * (i / 8.0)
        ca, sa = math.cos(a), math.sin(a)
        b.add_oriented_box(
            (rot_cx + (rot_r - 0.30) * ca, rot_cz + (rot_r - 0.30) * sa),
            (-sa, ca), (ca, sa),
            -0.06, 0.06, 6.60, y_fascia_bot + 0.05, -0.06, 0.08, "dark_alum",
        )
    # Smooth pale warm-grey ground-floor fascia band wrapping the rotunda
    b.add_cyl_arc_wall(rot_cx, rot_cz, rot_r - 0.02, ang0, ang1, y_fascia_bot, y_glass_bot, segs, "fascia_grey", smooth=True, thickness=0.45, cap_mat="silver_alum", bottom_mat="dark_alum")

    # Sweeping 3-story curved architectural glass curtain wall (10.35m -> 18.50m)
    b.add_cyl_arc_wall(rot_cx, rot_cz, rot_r, ang0, ang1, y_glass_bot, y_glass_top, segs, "rotunda_glass", (0.0, 1.0), (0.0, 1.0), smooth=True)

    # Crisp 3D protruding brushed-aluminum vertical curtain-wall mullions (7 ribs)
    for mi in range(7):
        a = ang0 + (ang1 - ang0) * (mi / 6.0)
        ca, sa = math.cos(a), math.sin(a)
        b.add_oriented_box(
            (rot_cx + rot_r * ca, rot_cz + rot_r * sa),
            (-sa, ca), (ca, sa),
            -0.055, 0.055, y_glass_bot, y_glass_top, -0.04, 0.10, "silver_alum",
        )
    # Crisp 3D horizontal aluminum transoms
    for ty in (y_glass_bot, 13.07, 15.78, y_glass_top - 0.08):
        b.add_cyl_arc_wall(rot_cx, rot_cz, rot_r + 0.08, ang0, ang1, ty - 0.05, ty + 0.05, segs, "silver_alum", smooth=True, thickness=0.14, cap_mat="silver_alum", bottom_mat="dark_alum")

    # Sweeping cantilevered curved silver-grey roof cornice / eyebrow with dark shadowed soffit underside
    b.add_cyl_arc_wall(rot_cx, rot_cz, rot_r + 0.78, ang0 + 0.06, ang1 - 0.06, y_glass_top, y_cornice_top, segs, "silver_alum", smooth=True, thickness=1.05, cap_mat="fascia_grey", bottom_mat="dark_alum")
    rot_cap_pts = [(rot_cx, rot_cz)] + [
        (rot_cx + (rot_r + 0.74) * math.cos(ang0 + (ang1 - ang0) * (i / segs)),
         rot_cz + (rot_r + 0.74) * math.sin(ang0 + (ang1 - ang0) * (i / segs)))
        for i in range(segs + 1)
    ]
    b.add_extruded_poly(rot_cap_pts, y_cornice_top - 0.20, y_cornice_top, "silver_alum", "flat_roof", bottom_mat="dark_alum")

    # Sleek, LiDAR-proportioned curved weathered copper-bronze horizontal louvered penthouse drum (2.54m tall!)
    drum_r = rot_r - 0.30
    b.add_cyl_arc_wall(rot_cx, rot_cz, drum_r - 0.22, ang0 + 0.05, ang1 - 0.05, y_cornice_top, y_drum_top, segs, "drum_recess", smooth=True)
    for vi in range(9):
        va = (ang0 + 0.03) + ((ang1 - 0.03) - (ang0 + 0.03)) * (vi / 8.0)
        ca, sa = math.cos(va), math.sin(va)
        b.add_oriented_box(
            (rot_cx + (drum_r - 0.05) * ca, rot_cz + (drum_r - 0.05) * sa),
            (-sa, ca), (ca, sa),
            -0.05, 0.05, y_cornice_top, y_drum_top - 0.14, -0.16, 0.09, "drum_recess",
        )
    for li in range(7):
        ly = y_cornice_top + 0.20 + li * 0.34
        v0 = (li * 0.12) % 1.0
        v1 = v0 + 0.09
        u_shift = (li % 3) * 0.06
        b.add_cyl_arc_wall(
            rot_cx, rot_cz, drum_r + 0.10, ang0 + 0.05, ang1 - 0.05, ly, ly + 0.13, segs,
            "copper_louver", u_range=(u_shift, 2.0 + u_shift), v_range=(v0, v1),
            smooth=True, thickness=0.24, cap_mat="copper_louver", bottom_mat="drum_recess",
        )
    drum_cap_pts = [(rot_cx, rot_cz)] + [
        (rot_cx + drum_r * math.cos(ang0 + (ang1 - ang0) * (i / segs)),
         rot_cz + drum_r * math.sin(ang0 + (ang1 - ang0) * (i / segs)))
        for i in range(segs + 1)
    ]
    b.add_extruded_poly(drum_cap_pts, y_drum_top - 0.16, y_drum_top, "copper_louver", "flat_roof")

    # 2. RED-BORDERED WHITE OVAL C&A SIGNAGE MOUNTED ON THE CURVED GLASS ROTUNDA
    def add_ca_oval_sign(px: float, py: float, pz: float, nx: float, nz: float, rx: float, ry: float, depth: float = 0.20):
        tx, tz = nz, -nx
        nseg = 24
        front_ring, back_ring, f_uvs = [], [], []
        for i in range(nseg):
            a = 2.0 * math.pi * i / nseg
            cu, sv = math.cos(a), math.sin(a)
            front_ring.append((px + cu * rx * tx + nx * depth, py + sv * ry, pz + cu * rx * tz + nz * depth))
            back_ring.append((px + cu * rx * tx, py + sv * ry, pz + cu * rx * tz))
            f_uvs.append((0.5 + 0.5 * cu, 0.5 + 0.5 * sv))
        b.add_face(front_ring, "ca_sign", f_uvs)
        b.add_face(list(reversed(back_ring)), "sign_rim")
        for i in range(nseg):
            j = (i + 1) % nseg
            b.add_face([back_ring[i], back_ring[j], front_ring[j], front_ring[i]], "sign_rim")

    a_sign = 0.22
    sx_u = rot_cx + (rot_r + 0.12) * math.cos(a_sign)
    sz_u = rot_cz + (rot_r + 0.12) * math.sin(a_sign)
    add_ca_oval_sign(sx_u, 17.20, sz_u, math.cos(a_sign), math.sin(a_sign), rx=1.18, ry=0.74, depth=0.18)

    a_gf = 0.42
    sx_g = rot_cx + (rot_r + 0.04) * math.cos(a_gf)
    sz_g = rot_cz + (rot_r + 0.04) * math.sin(a_gf)
    add_ca_oval_sign(sx_g, 9.95, sz_g, math.cos(a_gf), math.sin(a_gf), rx=0.46, ry=0.29, depth=0.09)

    # 3. CREAM-LIMESTONE HERO WING ALONG AVENUE DE FRANCE (South) & EAST FACADE (LiDAR y=21.6m)
    limestone_front = [
        (-448.60, 385.10),
        (-471.50, 379.85),
        (-473.80, 367.20),
        (-452.50, 367.20),
        (-445.50, 375.50),
    ]
    b.add_extruded_poly(limestone_front, y_buried, y_drum_top, "cream_limestone", "flat_roof", uv_scale=0.14)
    # Rear limestone step-up matching LiDAR DSM 25.8m (z=355..367)
    limestone_mid = [
        (-455.50, 367.20),
        (-474.50, 367.20),
        (-475.80, 355.50),
        (-455.50, 355.50),
    ]
    b.add_extruded_poly(limestone_mid, y_buried, 25.80, "cream_limestone", "flat_roof", uv_scale=0.14)
    # Projecting silver-grey cornice band along limestone front
    b.add_extruded_poly(
        [
            (-448.35, 385.65), (-471.95, 380.35), (-473.95, 367.10),
            (-452.40, 367.10), (-445.15, 375.60),
        ],
        y_glass_top, y_cornice_top, "silver_alum", "flat_roof", bottom_mat="dark_alum",
    )
    b.add_oriented_box(
        (-448.60, 385.10), (s_ux, s_uz), s_out,
        0.0, 23.4, y_buried, 7.10, -0.35, 0.14, "dark_plinth",
    )
    # Narrow vertical recessed architectural slit windows on cream-limestone South facade
    for wu in (4.5, 8.2, 11.9, 15.6, 19.3):
        for wy in (10.9, 13.6, 16.3):
            b.add_oriented_box(
                (-448.60, 385.10), (s_ux, s_uz), s_out,
                wu - 0.34, wu + 0.34, wy, wy + 1.95, -0.15, 0.08, "dark_alum",
            )
            b.add_oriented_box(
                (-448.60, 385.10), (s_ux, s_uz), s_out,
                wu - 0.25, wu + 0.25, wy + 0.08, wy + 1.87, -0.10, 0.095, "apt_glass",
            )
    for wu in (5.0, 11.0, 17.0):
        b.add_oriented_box(
            (-448.60, 385.10), (s_ux, s_uz), s_out,
            wu - 2.1, wu + 2.1, 6.95, 9.50, -0.12, 0.12, "shopfront",
        )
        b.add_oriented_box(
            (-448.60, 385.10), (s_ux, s_uz), s_out,
            wu - 2.2, wu + 2.2, 9.50, 9.80, -0.15, 0.25, "dark_alum",
        )

    # 4. LOWER 2-STORY PALE OFF-WHITE WEST COMMERCIAL GALLERY (LiDAR y=14.44m -> 14.55m)
    west_gallery_poly = [
        (-470.50, 379.50),
        (-596.80, 350.30),
        (-606.10, 324.80),
        (-601.50, 308.00),
        (-474.50, 340.50),
    ]
    b.add_extruded_poly(west_gallery_poly, -1.5, 14.55, "west_plaster", "flat_roof", uv_scale=0.14)
    b.add_oriented_box(
        (-470.50, 379.50), (s_ux, s_uz), s_out,
        0.0, 129.0, 14.30, 14.78, -0.45, 0.18, "silver_alum",
    )
    b.add_oriented_box(
        (-470.50, 379.50), (s_ux, s_uz), s_out,
        2.0, 26.0, 9.55, 10.05, -0.30, 3.40, "dark_alum",
    )
    add_ca_oval_sign(-475.50, 13.30, 380.10, 0.97, 0.22, rx=0.95, ry=0.58, depth=0.16)
    for wi in range(10):
        wu = 5.0 + wi * 11.5
        b.add_oriented_box(
            (-470.50, 379.50), (s_ux, s_uz), s_out,
            wu - 4.2, wu + 4.2, 6.00, 9.35, -0.10, 0.12, "shopfront",
        )
        b.add_oriented_box(
            (-470.50, 379.50), (s_ux, s_uz), s_out,
            wu - 4.2, wu + 4.2, 11.00, 13.30, -0.10, 0.12, "apt_glass",
        )

    # 5. REAR NORTH COMMERCIAL BLOCKS (LiDAR-matched step heights for <=0.5m DSM residual!)
    rear_block_1 = [
        (-458.50, 355.80), (-494.50, 358.00), (-494.50, 291.00), (-468.50, 289.50),
    ]
    b.add_extruded_poly(rear_block_1, 2.0, 29.50, "cream_limestone", "flat_roof", uv_scale=0.12)
    rear_block_2_low = [
        (-494.00, 344.00), (-596.00, 320.00), (-596.00, 294.00), (-494.00, 291.00),
    ]
    b.add_extruded_poly(rear_block_2_low, 1.0, 14.50, "west_plaster", "flat_roof", uv_scale=0.12)
    rear_block_2_tower = [
        (-496.00, 330.00), (-560.00, 315.00), (-558.00, 295.00), (-495.00, 292.00),
    ]
    b.add_extruded_poly(rear_block_2_tower, 14.40, 28.60, "west_plaster", "flat_roof", uv_scale=0.12)

    obj, tris = b.finalize("AvDeFrance_CA_Rotunda")
    return _export_glb(obj, out_glb), tris


# ---------------------------------------------------------------------------
# Hero 2: Peach-Salmon Restaurant Block (replaces bid=1927 — ZERO MURAL!)
# ---------------------------------------------------------------------------

def build_salmon_1927(tex_dir: Path, out_glb: Path) -> tuple[int, int]:
    bpy.ops.wm.read_factory_settings(use_empty=True)

    t_salmon = _gen_plaster_tex(tex_dir, "salmon_1927_plaster", (0.85, 0.67, 0.59), 610)
    t_gable = _gen_plaster_tex(tex_dir, "salmon_1927_gable", (0.87, 0.77, 0.69), 614)
    t_stripe = _gen_striped_stone_tex(tex_dir)
    t_win = _gen_apt_window_tex(tex_dir)
    t_shop = _gen_shopfront_tex(tex_dir, with_red_promo=False)

    mats = {
        "salmon_plaster": _make_mat("s1927_salmon_plaster", roughness=0.85, tex=t_salmon),
        "reveal_plaster": _make_mat("s1927_reveal_plaster", col=(0.74, 0.58, 0.50, 1.0), roughness=0.88),
        "blind_gable": _make_mat("s1927_blind_gable", roughness=0.86, tex=t_gable),
        "striped_stone": _make_mat("s1927_striped_stone", roughness=0.78, tex=t_stripe),
        "apt_glass": _make_mat("s1927_apt_glass", metallic=0.22, roughness=0.10, tex={"base": t_win}),
        "shopfront": _make_mat("s1927_shopfront", metallic=0.14, roughness=0.14, tex={"base": t_shop}),
        "window_frame": _make_mat("s1927_window_frame", col=(0.86, 0.85, 0.82, 1.0), metallic=0.05, roughness=0.45),
        "shutter_box": _make_mat("s1927_shutter_box", col=(0.14, 0.15, 0.17, 1.0), metallic=0.35, roughness=0.50),
        "dark_iron": _make_mat("s1927_dark_iron", col=(0.11, 0.12, 0.14, 1.0), metallic=0.65, roughness=0.38),
        "terrace_red": _make_mat("s1927_terrace_red", col=(0.48, 0.14, 0.14, 1.0), metallic=0.35, roughness=0.45),
        "concrete_slab": _make_mat("s1927_concrete_slab", col=(0.64, 0.63, 0.61, 1.0), metallic=0.0, roughness=0.80),
        "dark_plinth": _make_mat("s1927_dark_plinth", col=(0.20, 0.21, 0.22, 1.0), metallic=0.0, roughness=0.86),
        "slate_roof": _make_mat("s1927_slate_roof", col=(0.20, 0.22, 0.25, 1.0), metallic=0.05, roughness=0.72),
        "zinc_hood": _make_mat("s1927_zinc_hood", col=(0.35, 0.37, 0.40, 1.0), metallic=0.55, roughness=0.40),
    }

    b = WorldBuilder(LEFT_1927_ANCHOR, mats)

    def add_swiss_window(
        origin_xz: tuple[float, float],
        u_dir: tuple[float, float],
        out_dir: tuple[float, float],
        u_center: float,
        y_sill: float,
        width: float = 1.28,
        height: float = 1.48,
        double_casement: bool = True,
    ):
        """Authentic 3D Swiss recessed window reveal: projecting stone sill, deep surround jambs/lintel,
        upper roller-shutter box, recessed off-white casement frame + center mullion, and recessed dark glazing."""
        hw = width * 0.5
        y_top = y_sill + height
        # Projecting bevelled stone/concrete sill (wider than opening)
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center - hw - 0.10, u_center + hw + 0.10, y_sill - 0.10, y_sill + 0.01, -0.04, 0.21, "concrete_slab")
        # Deep plastered reveal jambs (left & right) + lintel head projecting +0.14m to cast real 3D reveal shadows
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center - hw - 0.09, u_center - hw, y_sill, y_top + 0.09, -0.04, 0.14, "reveal_plaster")
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center + hw, u_center + hw + 0.09, y_sill, y_top + 0.09, -0.04, 0.14, "reveal_plaster")
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center - hw - 0.09, u_center + hw + 0.09, y_top, y_top + 0.10, -0.04, 0.15, "reveal_plaster")
        # Dark roller-shutter box (caisson de store) tucked under lintel
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center - hw, u_center + hw, y_top - 0.20, y_top, -0.02, 0.10, "shutter_box")
        # Recessed off-white Swiss casement frame (outer rails + center mullion)
        y_gl_top = y_top - 0.20
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center - hw, u_center - hw + 0.075, y_sill, y_gl_top, -0.02, 0.075, "window_frame")
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center + hw - 0.075, u_center + hw, y_sill, y_gl_top, -0.02, 0.075, "window_frame")
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center - hw, u_center + hw, y_sill, y_sill + 0.075, -0.02, 0.075, "window_frame")
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center - hw, u_center + hw, y_gl_top - 0.070, y_gl_top, -0.02, 0.075, "window_frame")
        if double_casement:
            b.add_oriented_box(origin_xz, u_dir, out_dir, u_center - 0.035, u_center + 0.035, y_sill + 0.05, y_gl_top - 0.05, -0.01, 0.075, "window_frame")
        # Deeply recessed reflective glazing sitting BEHIND the white casement frame (+0.02..+0.04)
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center - hw + 0.05, u_center + hw - 0.05, y_sill + 0.05, y_gl_top - 0.05, -0.02, 0.040, "apt_glass")

    def add_balcony_door(
        origin_xz: tuple[float, float],
        u_dir: tuple[float, float],
        out_dir: tuple[float, float],
        u_center: float,
        y_floor: float,
        width: float = 2.40,
        height: float = 2.26,
    ):
        """Recessed Swiss balcony French door with white casement frames, center mullion & upper shutter box."""
        hw = width * 0.5
        y_top = y_floor + height
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center - hw - 0.08, u_center - hw, y_floor, y_top + 0.08, -0.04, 0.13, "reveal_plaster")
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center + hw, u_center + hw + 0.08, y_floor, y_top + 0.08, -0.04, 0.13, "reveal_plaster")
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center - hw - 0.08, u_center + hw + 0.08, y_top, y_top + 0.09, -0.04, 0.14, "reveal_plaster")
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center - hw, u_center + hw, y_top - 0.22, y_top, -0.02, 0.095, "shutter_box")
        y_gl_top = y_top - 0.22
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center - hw, u_center - hw + 0.08, y_floor, y_gl_top, -0.02, 0.075, "window_frame")
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center + hw - 0.08, u_center + hw, y_floor, y_gl_top, -0.02, 0.075, "window_frame")
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center - hw, u_center + hw, y_floor, y_floor + 0.08, -0.02, 0.075, "window_frame")
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center - hw, u_center + hw, y_gl_top - 0.07, y_gl_top, -0.02, 0.075, "window_frame")
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center - 0.04, u_center + 0.04, y_floor + 0.05, y_gl_top - 0.05, -0.01, 0.075, "window_frame")
        b.add_oriented_box(origin_xz, u_dir, out_dir, u_center - hw + 0.06, u_center + hw - 0.06, y_floor + 0.06, y_gl_top - 0.05, -0.02, 0.040, "apt_glass")

    # Exact swisstopo bid=1927 corners (clean parcel boundary, ZERO overlap with neighbor villa bid=1893!)
    p_sw = (-477.05, 428.75)
    p_se = (-458.40, 421.25)
    p_ne = (-461.95, 412.40)
    p_nw = (-483.90, 407.25)

    y_buried = 1.50
    y_gf_top = 10.15
    y_eave = 22.35
    y_ridge = 26.05

    # Ridge line running W->E across the mansard/gable roof (tightened to LiDAR DSM!)
    t_w = 0.48
    p_w_pk = (p_nw[0] + t_w * (p_sw[0] - p_nw[0]), p_nw[1] + t_w * (p_sw[1] - p_nw[1]))
    # Inner mansard crest points (inset ~3.2m from N/S/E eaves for tight <=0.4m LiDAR DSM fit!)
    p_nw_top = (p_nw[0] * 0.65 + p_w_pk[0] * 0.35, p_nw[1] * 0.65 + p_w_pk[1] * 0.35)
    p_sw_top = (p_sw[0] * 0.65 + p_w_pk[0] * 0.35, p_sw[1] * 0.65 + p_w_pk[1] * 0.35)
    p_ne_top = (-467.20, 415.40)
    p_se_top = (-465.60, 419.60)

    # 1. MAIN WATERTIGHT WALLS (split into ground-floor striped stone + upper peach-salmon plaster!)
    # A) North Avenue de France Facade (NE -> NW, street-facing restaurant & balconies!)
    n_dx, n_dz = p_nw[0] - p_ne[0], p_nw[1] - p_ne[1]
    n_len = math.hypot(n_dx, n_dz)
    n_ux, n_uz = n_dx / n_len, n_dz / n_len
    n_out = (-n_uz, n_ux)
    if n_out[1] > 0:
        n_out = (-n_out[0], -n_out[1])  # points NNW toward Avenue de France

    b.add_face(
        [(p_ne[0], y_buried, p_ne[1]), (p_nw[0], y_buried, p_nw[1]), (p_nw[0], y_gf_top, p_nw[1]), (p_ne[0], y_gf_top, p_ne[1])],
        "striped_stone", [(0, 0), (5.5, 0), (5.5, 1.0), (0, 1.0)],
    )
    b.add_face(
        [(p_ne[0], y_gf_top, p_ne[1]), (p_nw[0], y_gf_top, p_nw[1]), (p_nw[0], y_eave, p_nw[1]), (p_ne[0], y_eave, p_ne[1])],
        "salmon_plaster", [(0, 0), (4.5, 0), (4.5, 2.5), (0, 2.5)],
    )

    # B) East Intersection Facade (SE -> NE, seen on far left of refs/av_de_france.jpg!)
    e_dx, e_dz = p_ne[0] - p_se[0], p_ne[1] - p_se[1]
    e_len = math.hypot(e_dx, e_dz)
    e_ux, e_uz = e_dx / e_len, e_dz / e_len
    e_out = (-e_uz, e_ux)
    if e_out[0] < 0:
        e_out = (-e_out[0], -e_out[1])  # points ENE toward intersection/camera

    b.add_face(
        [(p_se[0], y_buried, p_se[1]), (p_ne[0], y_buried, p_ne[1]), (p_ne[0], y_gf_top, p_ne[1]), (p_se[0], y_gf_top, p_se[1])],
        "striped_stone", [(0, 0), (2.5, 0), (2.5, 1.0), (0, 1.0)],
    )
    b.add_face(
        [(p_se[0], y_gf_top, p_se[1]), (p_ne[0], y_gf_top, p_ne[1]), (p_ne[0], y_eave, p_ne[1]), (p_se[0], y_eave, p_se[1])],
        "salmon_plaster", [(0, 0), (2.2, 0), (2.2, 2.5), (0, 2.5)],
    )

    # C) South Rear / Flank Facade (SW -> SE, visible at x~0-12% in av_de_france.png & mly_gare_wsw.png!)
    s_dx, s_dz = p_se[0] - p_sw[0], p_se[1] - p_sw[1]
    s_len = math.hypot(s_dx, s_dz)
    s_ux, s_uz = s_dx / s_len, s_dz / s_len
    s_out = (-s_uz, s_ux)
    if s_out[1] < 0:
        s_out = (-s_out[0], -s_out[1])

    b.add_face(
        [(p_sw[0], y_buried, p_sw[1]), (p_se[0], y_buried, p_se[1]), (p_se[0], y_gf_top, p_se[1]), (p_sw[0], y_gf_top, p_sw[1])],
        "striped_stone", [(0, 0), (5.0, 0), (5.0, 1.0), (0, 1.0)],
    )
    b.add_face(
        [(p_sw[0], y_gf_top, p_sw[1]), (p_se[0], y_gf_top, p_se[1]), (p_se[0], y_eave, p_se[1]), (p_sw[0], y_eave, p_sw[1])],
        "salmon_plaster", [(0, 0), (4.2, 0), (4.2, 2.5), (0, 2.5)],
    )

    # D) PLAIN BLIND WEST GABLE WALL (NW -> SW, facing the two little Valais villas — ZERO MURAL!)
    b.add_face(
        [(p_nw[0], y_buried, p_nw[1]), (p_sw[0], y_buried, p_sw[1]), (p_sw[0], y_eave, p_sw[1]), (p_nw[0], y_eave, p_nw[1])],
        "blind_gable", [(0, 0), (4.2, 0), (4.2, 4.0), (0, 4.0)],
    )
    # Upper mansard/gable trapezoid on West blind wall rising from y_eave to y_ridge
    b.add_face(
        [(p_nw[0], y_eave, p_nw[1]), (p_sw[0], y_eave, p_sw[1]), (p_sw_top[0], y_ridge, p_sw_top[1]), (p_nw_top[0], y_ridge, p_nw_top[1])],
        "blind_gable", [(0, 0), (4.2, 0), (3.4, 0.8), (0.8, 0.8)],
    )

    # E) STEEP MANSARD / HIPPED SLATE ROOF + FLAT TOP DECK (watertight, +Y normals!)
    # North slope (NE -> NW -> NW_top -> NE_top)
    b.add_face(
        [(p_ne[0], y_eave, p_ne[1]), (p_nw[0], y_eave, p_nw[1]), (p_nw_top[0], y_ridge, p_nw_top[1]), (p_ne_top[0], y_ridge, p_ne_top[1])],
        "slate_roof",
    )
    # East slope (SE -> NE -> NE_top -> SE_top)
    b.add_face(
        [(p_se[0], y_eave, p_se[1]), (p_ne[0], y_eave, p_ne[1]), (p_ne_top[0], y_ridge, p_ne_top[1]), (p_se_top[0], y_ridge, p_se_top[1])],
        "slate_roof",
    )
    # South slope (SW -> SE -> SE_top -> SW_top)
    b.add_face(
        [(p_sw[0], y_eave, p_sw[1]), (p_se[0], y_eave, p_se[1]), (p_se_top[0], y_ridge, p_se_top[1]), (p_sw_top[0], y_ridge, p_sw_top[1])],
        "slate_roof",
    )
    # Top flat roof deck (+Y up)
    b.add_face(
        [(p_ne_top[0], y_ridge, p_ne_top[1]), (p_nw_top[0], y_ridge, p_nw_top[1]), (p_sw_top[0], y_ridge, p_sw_top[1]), (p_se_top[0], y_ridge, p_se_top[1])],
        "slate_roof",
    )
    # Bottom cap
    b.add_face(
        [(p_sw[0], y_buried, p_sw[1]), (p_nw[0], y_buried, p_nw[1]), (p_ne[0], y_buried, p_ne[1]), (p_se[0], y_buried, p_se[1])],
        "dark_plinth",
    )

    # Clean zinc coping along the West blind gable rake
    wg_dx, wg_dz = p_sw[0] - p_nw[0], p_sw[1] - p_nw[1]
    wg_l = math.hypot(wg_dx, wg_dz)
    wg_nx, wg_nz = -wg_dz / wg_l, wg_dx / wg_l
    if wg_nx > 0:
        wg_nx, wg_nz = -wg_nx, -wg_nz  # outward West toward villas
    for (pa, ya), (pb, yb) in [
        ((p_nw, y_eave), (p_nw_top, y_ridge)),
        ((p_nw_top, y_ridge), (p_sw_top, y_ridge)),
        ((p_sw_top, y_ridge), (p_sw, y_eave)),
    ]:
        c0 = (pa[0] + wg_nx * 0.12, ya + 0.12, pa[1] + wg_nz * 0.12)
        c1 = (pb[0] + wg_nx * 0.12, yb + 0.12, pb[1] + wg_nz * 0.12)
        c2 = (pb[0] - wg_nx * 0.16, yb + 0.12, pb[1] - wg_nz * 0.16)
        c3 = (pa[0] - wg_nx * 0.16, ya + 0.12, pa[1] - wg_nz * 0.16)
        d0 = (c0[0], ya - 0.10, c0[2])
        d1 = (c1[0], yb - 0.10, c1[2])
        b.add_face([d0, d1, c1, c0], "zinc_hood")
        b.add_face([c0, c1, c2, c3], "zinc_hood")

    # 2. NORTH AVENUE DE FRANCE FACADE ARTICULATION (matches avfrance_salmon_1927_streetview.jpg!)
    # Dark cantilevered restaurant fascia band above striped ground floor
    b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, -0.10, n_len + 0.10, y_gf_top - 0.10, y_gf_top + 0.25, -0.15, 0.55, "dark_iron")
    # Recessed ground-floor restaurant windows across the dark-striped stone base
    for gu in (3.2, 7.6, 12.0, 16.4, 20.0):
        b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, gu - 1.55, gu + 1.55, 6.45, 9.45, -0.10, 0.10, "dark_iron")
        b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, gu - 1.42, gu + 1.42, 6.55, 9.35, -0.06, 0.12, "shopfront")
    # Low dark-red restaurant sidewalk terrace railing along Avenue de France
    b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, 1.0, n_len - 1.5, 6.80, 6.86, 1.35, 1.41, "terrace_red")
    for pi in range(13):
        pu = 1.0 + (n_len - 2.5) * (pi / 12.0)
        b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, pu - 0.02, pu + 0.02, 5.40, 6.85, 1.36, 1.40, "terrace_red")

    # 4 upper residential floors: windows + stacked dark rectangular balconies!
    story_ys = [10.6, 13.5, 16.4, 19.3]
    for si, sy in enumerate(story_ys):
        # Right-center stack of 3 dark rectangular balconies on floors 2..4 (u=14.8, matches streetview!)
        if si >= 1:
            for bu, bw in ((14.6, 3.8),):
                b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, bu - bw * 0.5, bu + bw * 0.5, sy - 0.18, sy, -0.15, 1.15, "concrete_slab")
                b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, bu - bw * 0.5, bu + bw * 0.5, sy + 0.94, sy + 1.00, 1.07, 1.13, "dark_iron")
                b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, bu - bw * 0.5, bu + bw * 0.5, sy + 0.08, sy + 0.14, 1.07, 1.13, "dark_iron")
                for side_u in (bu - bw * 0.5, bu + bw * 0.5):
                    b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, side_u - 0.03, side_u + 0.03, sy + 0.94, sy + 1.00, 0.0, 1.13, "dark_iron")
                    b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, side_u - 0.03, side_u + 0.03, sy, sy + 1.00, 1.07, 1.13, "dark_iron")
                for pi in range(13):
                    pu = (bu - bw * 0.5) + bw * (pi / 12.0)
                    b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, pu - 0.015, pu + 0.015, sy + 0.08, sy + 0.96, 1.08, 1.12, "dark_iron")
                add_balcony_door(p_ne, (n_ux, n_uz), n_out, bu, sy, width=2.60, height=2.26)
        else:
            # Ground-above-restaurant large window under balcony stack
            add_swiss_window(p_ne, (n_ux, n_uz), n_out, 14.6, sy + 0.78, width=2.90, height=1.52, double_casement=True)

        # Regular Swiss apartment window columns across the peach-salmon North facade
        for wu in (2.4, 5.2, 8.0, 10.8, 19.6):
            add_swiss_window(p_ne, (n_ux, n_uz), n_out, wu, sy + 0.88, width=1.24, height=1.42, double_casement=True)

    # Rooftop parapet cornice & 4 ROUNDED BARREL-VAULTED ROOFTOP DORMERS along North edge!
    b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, -0.14, n_len + 0.14, y_eave - 0.22, y_eave + 0.14, -0.15, 0.30, "concrete_slab")
    b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, -0.16, n_len + 0.16, y_eave + 0.10, y_eave + 0.18, -0.15, 0.34, "zinc_hood")
    for du in (4.2, 9.2, 14.2, 19.2):
        b.add_barrel_dormer(
            p_ne, (n_ux, n_uz), n_out,
            u_center=du, y_base=y_eave + 0.05, width=2.10, arch_r=1.05,
            depth_back=2.10, depth_front=0.18,
            hood_mat="zinc_hood", frame_mat="dark_iron", glass_mat="apt_glass", segs=10,
        )

    # 3. EAST INTERSECTION FACADE ARTICULATION (SE -> NE, seen on far left of av_de_france.jpg!)
    b.add_oriented_box(p_se, (e_ux, e_uz), e_out, -0.10, e_len + 0.10, y_gf_top - 0.10, y_gf_top + 0.25, -0.15, 0.55, "dark_iron")
    for gu in (2.6, 6.8):
        b.add_oriented_box(p_se, (e_ux, e_uz), e_out, gu - 1.5, gu + 1.5, 6.95, 9.45, -0.10, 0.12, "dark_iron")
        b.add_oriented_box(p_se, (e_ux, e_uz), e_out, gu - 1.38, gu + 1.38, 7.05, 9.35, -0.06, 0.08, "shopfront")

    for sy in story_ys:
        # Stacked dark rectangular balcony on East facade (matches far left of refs/av_de_france.jpg!)
        bu, bw = 6.2, 3.4
        b.add_oriented_box(p_se, (e_ux, e_uz), e_out, bu - bw * 0.5, bu + bw * 0.5, sy - 0.18, sy, -0.15, 1.15, "concrete_slab")
        b.add_oriented_box(p_se, (e_ux, e_uz), e_out, bu - bw * 0.5, bu + bw * 0.5, sy + 0.94, sy + 1.00, 1.07, 1.13, "dark_iron")
        b.add_oriented_box(p_se, (e_ux, e_uz), e_out, bu - bw * 0.5, bu + bw * 0.5, sy + 0.08, sy + 0.14, 1.07, 1.13, "dark_iron")
        for side_u in (bu - bw * 0.5, bu + bw * 0.5):
            b.add_oriented_box(p_se, (e_ux, e_uz), e_out, side_u - 0.03, side_u + 0.03, sy + 0.94, sy + 1.00, 0.0, 1.13, "dark_iron")
            b.add_oriented_box(p_se, (e_ux, e_uz), e_out, side_u - 0.03, side_u + 0.03, sy, sy + 1.00, 1.07, 1.13, "dark_iron")
        for pi in range(11):
            pu = (bu - bw * 0.5) + bw * (pi / 10.0)
            b.add_oriented_box(p_se, (e_ux, e_uz), e_out, pu - 0.015, pu + 0.015, sy + 0.08, sy + 0.96, 1.08, 1.12, "dark_iron")
        add_balcony_door(p_se, (e_ux, e_uz), e_out, bu, sy, width=2.24, height=2.26)
        # Flanking recessed Swiss window on SE side (no flat blue rectangle!)
        add_swiss_window(p_se, (e_ux, e_uz), e_out, 2.2, sy + 0.88, width=1.28, height=1.42, double_casement=True)

    # East rooftop cornice + parapet iron railing + rounded barrel-vaulted dormer (matches top-left of av_de_france.jpg!)
    b.add_oriented_box(p_se, (e_ux, e_uz), e_out, -0.14, e_len + 0.14, y_eave - 0.22, y_eave + 0.14, -0.15, 0.30, "concrete_slab")
    b.add_oriented_box(p_se, (e_ux, e_uz), e_out, -0.16, e_len + 0.16, y_eave + 0.10, y_eave + 0.18, -0.15, 0.34, "zinc_hood")
    b.add_oriented_box(p_se, (e_ux, e_uz), e_out, 0.1, e_len - 0.1, y_eave + 0.85, y_eave + 0.91, -0.04, 0.04, "dark_iron")
    for pi in range(10):
        pu = 0.2 + (e_len - 0.4) * (pi / 9.0)
        b.add_oriented_box(p_se, (e_ux, e_uz), e_out, pu - 0.018, pu + 0.018, y_eave, y_eave + 0.88, -0.03, 0.03, "dark_iron")
    b.add_barrel_dormer(
        p_se, (e_ux, e_uz), e_out,
        u_center=3.4, y_base=y_eave + 0.05, width=2.00, arch_r=1.00,
        depth_back=2.10, depth_front=0.15,
        hood_mat="zinc_hood", frame_mat="dark_iron", glass_mat="apt_glass", segs=10,
    )

    # 4. SOUTH FLANK ARTICULATION (SW -> SE, visible at x~0-12% in av_de_france.png & mly_gare_wsw.png!)
    # Wrap dark cantilevered restaurant fascia band around SE corner onto South flank
    b.add_oriented_box(p_sw, (s_ux, s_uz), s_out, -0.10, s_len + 0.10, y_gf_top - 0.10, y_gf_top + 0.25, -0.15, 0.50, "dark_iron")
    # Ground-floor recessed commercial bays on the striped-stone base
    for gu in (4.5, 9.8, 15.1):
        b.add_oriented_box(p_sw, (s_ux, s_uz), s_out, gu - 1.55, gu + 1.55, 6.85, 9.45, -0.10, 0.12, "dark_iron")
        b.add_oriented_box(p_sw, (s_ux, s_uz), s_out, gu - 1.42, gu + 1.42, 6.95, 9.35, -0.06, 0.08, "shopfront")
    # 4 upper residential floors x 4 authentic recessed Swiss window columns (frames, sills, shutter boxes, reveals)
    for sy in story_ys:
        for wu in (3.2, 7.4, 11.6, 15.8):
            add_swiss_window(p_sw, (s_ux, s_uz), s_out, wu, sy + 0.88, width=1.34, height=1.44, double_casement=True)
    # Projecting concrete roof cornice + dark zinc eave drip trim + parapet rail wrapping South eave
    b.add_oriented_box(p_sw, (s_ux, s_uz), s_out, -0.14, s_len + 0.14, y_eave - 0.22, y_eave + 0.14, -0.15, 0.30, "concrete_slab")
    b.add_oriented_box(p_sw, (s_ux, s_uz), s_out, -0.16, s_len + 0.16, y_eave + 0.10, y_eave + 0.18, -0.15, 0.34, "zinc_hood")
    b.add_oriented_box(p_sw, (s_ux, s_uz), s_out, 0.2, s_len - 0.2, y_eave + 0.85, y_eave + 0.91, -0.04, 0.04, "dark_iron")
    for pi in range(15):
        pu = 0.2 + (s_len - 0.4) * (pi / 14.0)
        b.add_oriented_box(p_sw, (s_ux, s_uz), s_out, pu - 0.018, pu + 0.018, y_eave, y_eave + 0.88, -0.03, 0.03, "dark_iron")

    obj, tris = b.finalize("AvDeFrance_Salmon_1927")
    return _export_glb(obj, out_glb), tris


# ---------------------------------------------------------------------------
# Hero 3: Real Pastel Mural Apartment Block (replaces bid=1828!)
# ---------------------------------------------------------------------------

def build_mural_1828(tex_dir: Path, out_glb: Path) -> tuple[int, int]:
    bpy.ops.wm.read_factory_settings(use_empty=True)

    t_mural = _gen_mural_1828_tex(tex_dir)
    t_lav = _gen_plaster_tex(tex_dir, "mural_1828_lavender", (0.78, 0.76, 0.81), 621)
    t_win = _gen_apt_window_tex(tex_dir)
    t_shop = _gen_shopfront_tex(tex_dir, with_red_promo=False)

    mats = {
        "mural_gable": _make_mat("m1828_mural_gable", roughness=0.88, tex=t_mural),
        "lavender_plaster": _make_mat("m1828_lavender_plaster", roughness=0.86, tex=t_lav),
        "apt_glass": _make_mat("m1828_apt_glass", metallic=0.22, roughness=0.10, tex={"base": t_win}),
        "shopfront": _make_mat("m1828_shopfront", metallic=0.14, roughness=0.14, tex={"base": t_shop}),
        "dark_iron": _make_mat("m1828_dark_iron", col=(0.12, 0.16, 0.15, 1.0), metallic=0.55, roughness=0.40),
        "teal_rail": _make_mat("m1828_teal_rail", col=(0.14, 0.44, 0.40, 1.0), metallic=0.35, roughness=0.38),
        "concrete_slab": _make_mat("m1828_concrete_slab", col=(0.66, 0.65, 0.64, 1.0), metallic=0.0, roughness=0.82),
        "dark_plinth": _make_mat("m1828_dark_plinth", col=(0.24, 0.24, 0.26, 1.0), metallic=0.0, roughness=0.88),
        "slate_roof": _make_mat("m1828_slate_roof", col=(0.20, 0.22, 0.25, 1.0), metallic=0.05, roughness=0.72),
        "zinc_flash": _make_mat("m1828_zinc_flash", col=(0.30, 0.33, 0.36, 1.0), metallic=0.60, roughness=0.38),
    }

    b = WorldBuilder(MURAL_1828_ANCHOR, mats)

    # Exact swisstopo bid=1828 parcel (+0.18m outward enclosure margin over RCGA bid=1828, 0 bleed!)
    p_ne = (-528.28, 396.67)
    p_se = (-523.06, 413.34)
    p_nw = (-545.95, 392.21)
    p_sw = (-549.88, 407.03)

    p_e_pk = (0.5 * (p_se[0] + p_ne[0]), 0.5 * (p_se[1] + p_ne[1]))
    p_w_pk = (0.5 * (p_sw[0] + p_nw[0]), 0.5 * (p_sw[1] + p_nw[1]))

    y_buried = -1.80
    y_ground = 4.30
    y_eave = 21.15
    y_ridge = 24.85

    # 1. BLIND PITCHED EAST GABLE WALL (SE -> NE, facing the red-shuttered villas!) — ICONIC PASTEL MURAL!
    # Map v=0.0 at y_ground (4.30m) and v=1.0 at y_ridge (24.85m), with buried skirt below y_ground.
    v_eave = (y_eave - y_ground) / (y_ridge - y_ground)
    # Buried foundation skirt under mural
    b.add_face(
        [(p_se[0], y_buried, p_se[1]), (p_ne[0], y_buried, p_ne[1]), (p_ne[0], y_ground, p_ne[1]), (p_se[0], y_ground, p_se[1])],
        "dark_plinth",
    )
    # Main mural wall quad (y_ground -> y_eave)
    b.add_face(
        [(p_se[0], y_ground, p_se[1]), (p_ne[0], y_ground, p_ne[1]), (p_ne[0], y_eave, p_ne[1]), (p_se[0], y_eave, p_se[1])],
        "mural_gable",
        [(0.0, 0.0), (1.0, 0.0), (1.0, v_eave), (0.0, v_eave)],
    )
    # Upper pitched mural gable triangle (y_eave -> y_ridge peak)
    b.add_face(
        [(p_se[0], y_eave, p_se[1]), (p_ne[0], y_eave, p_ne[1]), (p_e_pk[0], y_ridge, p_e_pk[1])],
        "mural_gable",
        [(0.0, v_eave), (1.0, v_eave), (0.5, 1.0)],
    )

    # 2. SOFT PALE LAVENDER-GREY STUCCO FACADES (North Avenue de France, South, West gable)
    # North Avenue de France facade (NE -> NW)
    b.add_face(
        [(p_ne[0], y_buried, p_ne[1]), (p_nw[0], y_buried, p_nw[1]), (p_nw[0], y_eave, p_nw[1]), (p_ne[0], y_eave, p_ne[1])],
        "lavender_plaster", [(0, 0), (4.0, 0), (4.0, 4.0), (0, 4.0)],
    )
    # South rear facade (SW -> SE)
    b.add_face(
        [(p_sw[0], y_buried, p_sw[1]), (p_se[0], y_buried, p_se[1]), (p_se[0], y_eave, p_se[1]), (p_sw[0], y_eave, p_sw[1])],
        "lavender_plaster", [(0, 0), (4.5, 0), (4.5, 4.0), (0, 4.0)],
    )
    # West gable wall (NW -> SW)
    b.add_face(
        [(p_nw[0], y_buried, p_nw[1]), (p_sw[0], y_buried, p_sw[1]), (p_sw[0], y_eave, p_sw[1]), (p_nw[0], y_eave, p_nw[1])],
        "lavender_plaster", [(0, 0), (3.5, 0), (3.5, 4.0), (0, 4.0)],
    )
    b.add_face(
        [(p_nw[0], y_eave, p_nw[1]), (p_sw[0], y_eave, p_sw[1]), (p_w_pk[0], y_ridge, p_w_pk[1])],
        "lavender_plaster", [(0, 0), (3.5, 0), (1.75, 0.9)],
    )

    # 3. CLEAN SYMMETRIC PITCHED DARK-SLATE ROOF (+Y UP normals!)
    # North roof slope (NE -> NW -> W_pk -> E_pk)
    b.add_face(
        [(p_ne[0], y_eave, p_ne[1]), (p_nw[0], y_eave, p_nw[1]), (p_w_pk[0], y_ridge, p_w_pk[1]), (p_e_pk[0], y_ridge, p_e_pk[1])],
        "slate_roof",
    )
    # South roof slope (SW -> SE -> E_pk -> W_pk)
    b.add_face(
        [(p_sw[0], y_eave, p_sw[1]), (p_se[0], y_eave, p_se[1]), (p_e_pk[0], y_ridge, p_e_pk[1]), (p_w_pk[0], y_ridge, p_w_pk[1])],
        "slate_roof",
    )
    # Bottom cap
    b.add_face(
        [(p_sw[0], y_buried, p_sw[1]), (p_nw[0], y_buried, p_nw[1]), (p_ne[0], y_buried, p_ne[1]), (p_se[0], y_buried, p_se[1])],
        "dark_plinth",
    )

    # Crisp dark zinc gable-verge flashing along the East mural gable roofline
    eg_dx, eg_dz = p_ne[0] - p_se[0], p_ne[1] - p_se[1]
    eg_l = math.hypot(eg_dx, eg_dz)
    eg_nx, eg_nz = -eg_dz / eg_l, eg_dx / eg_l
    if eg_nx < 0:
        eg_nx, eg_nz = -eg_nx, -eg_nz  # outward ENE toward villas & camera
    for (pa, ya), (pb, yb) in [
        ((p_se, y_eave), (p_e_pk, y_ridge)),
        ((p_e_pk, y_ridge), (p_ne, y_eave)),
    ]:
        c0 = (pa[0] + eg_nx * 0.14, ya + 0.14, pa[1] + eg_nz * 0.14)
        c1 = (pb[0] + eg_nx * 0.14, yb + 0.14, pb[1] + eg_nz * 0.14)
        c2 = (pb[0] - eg_nx * 0.18, yb + 0.14, pb[1] - eg_nz * 0.18)
        c3 = (pa[0] - eg_nx * 0.18, ya + 0.14, pa[1] - eg_nz * 0.18)
        d0 = (c0[0], ya - 0.12, c0[2])
        d1 = (c1[0], yb - 0.12, c1[2])
        b.add_face([d0, d1, c1, c0], "zinc_flash")
        b.add_face([c0, c1, c2, c3], "zinc_flash")

    # Small dark roof vent chimneys along the ridge (matching refs/av_de_france.jpg!)
    for vt in (0.14, 0.45):
        vx = p_e_pk[0] + vt * (p_w_pk[0] - p_e_pk[0])
        vz = p_e_pk[1] + vt * (p_w_pk[1] - p_e_pk[1])
        b.add_oriented_box((vx, vz), (1.0, 0.0), (0.0, 1.0), -0.14, 0.14, y_ridge - 0.4, y_ridge + 0.72, -0.14, 0.14, "dark_iron")

    # 4. NORTH AVENUE DE FRANCE FACADE: CURVED SEMICIRCULAR TEAL-RAILED BALCONIES!
    n_dx, n_dz = p_nw[0] - p_ne[0], p_nw[1] - p_ne[1]
    n_len = math.hypot(n_dx, n_dz)
    n_ux, n_uz = n_dx / n_len, n_dz / n_len
    n_out = (-n_uz, n_ux)
    if n_out[1] > 0:
        n_out = (-n_out[0], -n_out[1])  # outward NNW onto Avenue de France

    # Ground floor plinth & recessed dark entry/garage bays
    b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, 0.0, n_len, y_buried, 4.55, -0.25, 0.12, "dark_plinth")
    for gu in (4.8, 10.6, 15.6):
        b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, gu - 2.1, gu + 2.1, 4.45, 7.25, -0.12, 0.10, "dark_plinth")
        b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, gu - 1.9, gu + 1.9, 4.55, 7.15, -0.06, 0.12, "shopfront")

    # 4 stacked upper residential floors (y = 8.1, 11.1, 14.1, 17.1)
    for sy in (8.1, 11.1, 14.1, 17.1):
        # Iconic curved semicircular teal-railed balcony column (u=4.8m from mural corner, matches streetview!)
        b.add_semicircular_balcony(
            p_ne, (n_ux, n_uz), n_out,
            u_center=4.8, y_floor=sy, radius=1.62,
            slab_mat="concrete_slab", rail_mat="teal_rail",
            frame_mat="dark_iron", glass_mat="apt_glass", segs=12,
        )
        # Flanking dark-framed rectangular windows (u=1.8m near mural corner + u=8.6, 11.6, 14.6, 16.8m)
        for wu in (1.8, 8.6, 11.8, 15.0):
            b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, wu - 0.72, wu + 0.72, sy + 0.80, sy + 0.90, -0.05, 0.16, "concrete_slab")
            b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, wu - 0.65, wu + 0.65, sy + 0.90, sy + 2.25, -0.08, 0.08, "dark_iron")
            b.add_oriented_box(p_ne, (n_ux, n_uz), n_out, wu - 0.57, wu + 0.57, sy + 0.96, sy + 2.18, -0.04, 0.10, "apt_glass")

    obj, tris = b.finalize("AvDeFrance_Mural_1828")
    return _export_glb(obj, out_glb), tris


def main():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    ap = argparse.ArgumentParser()
    ap.add_argument("--out-dir", type=Path, required=True)
    args = ap.parse_args(argv)
    args.out_dir.mkdir(parents=True, exist_ok=True)

    with tempfile.TemporaryDirectory() as tmp:
        tmp_path = Path(tmp)
        ca_glb = args.out_dir / "av_de_france_ca_rotunda.glb"
        left_glb = args.out_dir / "av_de_france_left_hero.glb"
        mural_glb = args.out_dir / "av_de_france_mural_1828.glb"

        ca_bytes, ca_tris = build_ca_rotunda(tmp_path, ca_glb)
        left_bytes, left_tris = build_salmon_1927(tmp_path, left_glb)
        mural_bytes, mural_tris = build_mural_1828(tmp_path, mural_glb)

    total_bytes = ca_bytes + left_bytes + mural_bytes
    total_tris = ca_tris + left_tris + mural_tris
    print(f"Exported {ca_glb.name}: {ca_bytes:,} bytes, {ca_tris:,} tris")
    print(f"Exported {left_glb.name}: {left_bytes:,} bytes, {left_tris:,} tris")
    print(f"Exported {mural_glb.name}: {mural_bytes:,} bytes, {mural_tris:,} tris")
    print(f"Total: {total_bytes:,} bytes, {total_tris:,} tris")

    payload = {
        "version": 1,
        "landmark": "Avenue de France Hero Landmarks (C&A Rotunda bid=1857 + Salmon Block bid=1927 + Pastel Mural Block bid=1828)",
        "kit": "landmarks/av_de_france_heroes",
        "coordinate_space": "sion_gltf_yup_meters",
        "reference": "swisstopo swissBUILDINGS3D 3.0 (bid=1857, bid=1927, bid=1828) + dsm_05m + refs/av_de_france.jpg + closeups",
        "replaces_cga_bids": REPLACES_CGA_BIDS,
        "replaces_notes": "Suppress swisstopo bid=1857 (C&A rotunda), bid=1927 (peach-salmon restaurant block with plain west gable & barrel dormers), and bid=1828 (lavender-grey apartment block with iconic pastel geometric mural & semicircular teal balconies).",
        "total_bytes": total_bytes,
        "total_tris": total_tris,
        "placements": [
            {
                "kit": "landmarks/av_de_france_heroes",
                "asset": "av_de_france_ca_rotunda",
                "glb": "av_de_france_ca_rotunda.glb",
                "x": CA_ANCHOR[0],
                "y": CA_ANCHOR[1],
                "z": CA_ANCHOR[2],
                "yOffset": 0.0,
                "yaw_deg": 0.0,
                "yawDeg": 0.0,
                "scale": 1.0,
                "alignToSlope": False,
                "cullDistM": 2000.0,
                "shadow": True,
                "note": "LiDAR-fitted C&A 3-story curved architectural glass rotunda, cream-limestone ashlar wing, red-bordered white oval C&A signage, trimmed copper-louvered penthouse drum & west commercial gallery (replaces bid=1857)",
            },
            {
                "kit": "landmarks/av_de_france_heroes",
                "asset": "av_de_france_left_hero",
                "glb": "av_de_france_left_hero.glb",
                "x": LEFT_1927_ANCHOR[0],
                "y": LEFT_1927_ANCHOR[1],
                "z": LEFT_1927_ANCHOR[2],
                "yOffset": 0.0,
                "yaw_deg": 0.0,
                "yawDeg": 0.0,
                "scale": 1.0,
                "alignToSlope": False,
                "cullDistM": 2000.0,
                "shadow": True,
                "note": "Peach-salmon restaurant block with dark horizontal-striped stone ground floor, 4 upper floors with dark rectangular balconies, plain blind peach-cream west gable (ZERO mural), and rounded barrel-vaulted rooftop dormers (replaces bid=1927)",
            },
            {
                "kit": "landmarks/av_de_france_heroes",
                "asset": "av_de_france_mural_1828",
                "glb": "av_de_france_mural_1828.glb",
                "x": MURAL_1828_ANCHOR[0],
                "y": MURAL_1828_ANCHOR[1],
                "z": MURAL_1828_ANCHOR[2],
                "yOffset": 0.0,
                "yaw_deg": 0.0,
                "yawDeg": 0.0,
                "scale": 1.0,
                "alignToSlope": False,
                "cullDistM": 2000.0,
                "shadow": True,
                "note": "Lavender-grey stucco apartment block behind the red-shuttered Valais villas with 4 stacked curved semicircular teal-railed balconies and the iconic Sion pastel geometric mural exclusively on the blind East gable wall (replaces bid=1828)",
            },
        ],
    }
    (args.out_dir / "placements.json").write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
