#!/usr/bin/env python3
"""Deterministic procedural botanical branchlet texture generator for Sion trees.

Generates 6 matte, diffuse-lit, glare-free RGBA branchlet sprays with:
  - 2x supersampled anti-aliased silhouettes, veins, petioles, and woody twigs
  - Twigs connected directly to every leaf petiole (zero floating stems)
  - Soft inter-leaf ambient occlusion composited in linear RGB
  - Rich botanical chlorophyll palette calibrated to multiply cleanly with
    trees_catalog.json leaf_tint_linear without chalky grey-blue washout
  - Zero white flash glare (soft linear shoulder well below clipping)
  - 60-72% opaque alpha coverage (alpha >= 128) with crisp breathing margins
  - Iterative RGB edge-dilation into transparent texels to eliminate mip halos
  - Stem base anchored at bottom center (PNG bottom row, Godot UV v = 1)

Default output dimensions preserve the exact aspect ratios of the existing
assets/maps/sion/trees/textures/branchlet_*.png files (512 px long edge) so
existing GLB leaf quads show zero stretching before Cut F3 re-bakes meshes.
Pass --square to emit 512x512 RGBA PNGs when re-baking GLBs.
"""

from __future__ import annotations

import argparse
import math
import os
from dataclasses import dataclass
from pathlib import Path
from typing import Callable, List, Sequence, Tuple

import numpy as np
from PIL import Image, ImageDraw, ImageFilter

REPO_ROOT = Path(__file__).resolve().parents[2]
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "maps" / "sion" / "trees" / "textures"


@dataclass(frozen=True)
class SpeciesConfig:
    filename: str
    width: int
    height: int
    seed: int
    target_lin: Tuple[float, float, float]
    sat_scale: float


# Calibrated linear leaf-blade targets: preserve the ~0.33-0.44 linear luminance
# range of bake_sion_trees.gd while keeping natural chlorophyll chroma (low blue,
# zero chalky grey-mint cast) when multiplied by trees_catalog.json leaf_tint_linear.
SPECIES: List[SpeciesConfig] = [
    SpeciesConfig("branchlet_pine.png", 386, 512, 101, (0.24, 0.43, 0.14), 0.94),
    SpeciesConfig("branchlet_oak.png", 350, 512, 202, (0.32, 0.46, 0.12), 0.96),
    SpeciesConfig("branchlet_broadleaf.png", 328, 512, 303, (0.31, 0.48, 0.12), 0.96),
    SpeciesConfig("branchlet_birch.png", 344, 512, 404, (0.35, 0.49, 0.12), 0.98),
    SpeciesConfig("branchlet_orchard.png", 336, 512, 505, (0.31, 0.47, 0.11), 0.98),
    SpeciesConfig("branchlet_spruce.png", 512, 452, 606, (0.19, 0.37, 0.15), 0.94),
]

SUPERSAMPLE = 2


# ---------------------------------------------------------------------------
# Color & noise helpers (linear-first)
# ---------------------------------------------------------------------------

def srgb_to_lin(c: np.ndarray) -> np.ndarray:
    c = np.clip(c, 0.0, 1.0)
    return np.power(c, 2.2)


def lin_to_srgb(c: np.ndarray) -> np.ndarray:
    c = np.clip(c, 0.0, 1.0)
    return np.power(c, 1.0 / 2.2)


def shift_leaf_color(
    base_lin: Tuple[float, float, float],
    rng: np.random.Generator,
    hue_warm: float = 0.16,
    val_spread: float = 0.22,
    sat_spread: float = 0.12,
) -> np.ndarray:
    r, g, b = base_lin
    warm = float(rng.uniform(-hue_warm, hue_warm))
    val = float(rng.uniform(1.0 - val_spread, 1.0 + val_spread))
    sat = float(rng.uniform(1.0 - sat_spread, 1.0 + sat_spread))
    col = np.array([
        r * (1.0 + warm * 0.95),
        g * (1.0 + warm * 0.14),
        b * (1.0 - warm * 0.65),
    ], dtype=np.float32)
    lum = float(0.2126 * col[0] + 0.7152 * col[1] + 0.0722 * col[2])
    col = lum + (col - lum) * sat
    col = col * val
    return np.clip(col, 0.015, 0.70)


def value_noise_2d(h: int, w: int, grid: int, rng: np.random.Generator) -> np.ndarray:
    gh = max(2, int(round(grid * h / max(w, h))))
    gw = max(2, int(round(grid * w / max(w, h))))
    coarse = rng.random((gh, gw), dtype=np.float32)
    img = Image.fromarray((coarse * 255.0).astype(np.uint8), mode="L")
    img = img.resize((w, h), Image.Resampling.BICUBIC)
    return np.asarray(img, dtype=np.float32) / 255.0


def fbm_noise_2d(h: int, w: int, rng: np.random.Generator, grids: Sequence[int] = (6, 14, 30)) -> np.ndarray:
    out = np.zeros((h, w), dtype=np.float32)
    weights = [0.55, 0.30, 0.15]
    for g, wt in zip(grids, weights):
        out += value_noise_2d(h, w, g, rng) * wt
    out = (out - out.mean()) / max(float(out.std()), 1e-4)
    return np.clip(out * 0.35, -1.0, 1.0)


def sample_polyline(pts: Sequence[Tuple[float, float]], n_steps: int) -> List[Tuple[float, float]]:
    if len(pts) < 2:
        return list(pts)
    arr = np.array(pts, dtype=np.float32)
    segs = np.linalg.norm(arr[1:] - arr[:-1], axis=1)
    cum = np.concatenate([[0.0], np.cumsum(segs)])
    total = float(cum[-1])
    if total < 1e-4:
        return list(pts)
    ts = np.linspace(0.0, total, n_steps)
    xs = np.interp(ts, cum, arr[:, 0])
    ys = np.interp(ts, cum, arr[:, 1])
    for _ in range(2):
        if len(xs) > 3:
            xs[1:-1] = 0.25 * xs[:-2] + 0.5 * xs[1:-1] + 0.25 * xs[2:]
            ys[1:-1] = 0.25 * ys[:-2] + 0.5 * ys[1:-1] + 0.25 * ys[2:]
    return list(zip(xs.tolist(), ys.tolist()))


def eval_polyline(sampled: Sequence[Tuple[float, float]], t: float) -> Tuple[Tuple[float, float], float]:
    """Returns (point, tangent_angle_rad) at normalized arc-length parameter t in [0, 1]."""
    t = max(0.0, min(1.0, t))
    idx_f = t * (len(sampled) - 1)
    i0 = min(len(sampled) - 1, int(math.floor(idx_f)))
    i1 = min(len(sampled) - 1, i0 + 1)
    frac = idx_f - i0
    x = sampled[i0][0] * (1.0 - frac) + sampled[i1][0] * frac
    y = sampled[i0][1] * (1.0 - frac) + sampled[i1][1] * frac
    ia = max(0, i0 - 1)
    ib = min(len(sampled) - 1, i0 + 1)
    ang = math.atan2(sampled[ib][1] - sampled[ia][1], sampled[ib][0] - sampled[ia][0])
    return (x, y), ang


# ---------------------------------------------------------------------------
# Linear canvas with soft inter-leaf ambient occlusion
# ---------------------------------------------------------------------------

class LinearCanvas:
    def __init__(self, w: int, h: int, seed: int) -> None:
        self.w = w
        self.h = h
        self.rgb = np.zeros((h, w, 3), dtype=np.float32)
        self.alpha = np.zeros((h, w), dtype=np.float32)
        self.is_twig = np.zeros((h, w), dtype=np.float32)
        self.rng = np.random.default_rng(seed)
        self.global_mottle = fbm_noise_2d(h, w, self.rng, (10, 24, 56))
        self.fine_grain = value_noise_2d(h, w, 120, self.rng) - 0.5

    def _apply_ao_under(self, mask_pil: Image.Image, strength: float, radius: float) -> None:
        if strength <= 0.0:
            return
        shadow_pil = mask_pil.filter(ImageFilter.GaussianBlur(radius=radius))
        shadow = (np.asarray(shadow_pil, dtype=np.float32) / 255.0) * self.alpha
        darken = 1.0 - np.clip(shadow * strength, 0.0, 0.58)
        self.rgb *= darken[..., None]

    def composite_layer(
        self,
        layer_rgb: np.ndarray,
        layer_alpha: np.ndarray,
        ao_strength: float = 0.24,
        ao_radius: float = 6.0,
        mark_twig: bool = False,
    ) -> None:
        if ao_strength > 0.0 and layer_alpha.max() > 0.05:
            m_pil = Image.fromarray(np.clip(layer_alpha * 255.0, 0, 255).astype(np.uint8), mode="L")
            self._apply_ao_under(m_pil, ao_strength, ao_radius)

        a_src = np.clip(layer_alpha, 0.0, 1.0)
        a_dst = self.alpha
        a_out = a_src + a_dst * (1.0 - a_src)
        safe = np.maximum(a_out, 1e-6)
        self.rgb = (
            layer_rgb * a_src[..., None]
            + self.rgb * (a_dst * (1.0 - a_src))[..., None]
        ) / safe[..., None]
        if mark_twig:
            self.is_twig = (a_src + self.is_twig * (1.0 - a_src)) / safe
        else:
            self.is_twig = (self.is_twig * (1.0 - a_src)) / safe
        self.alpha = a_out

    def draw_twig(
        self,
        pts: Sequence[Tuple[float, float]],
        r_start: float,
        r_end: float,
        color_lin: Tuple[float, float, float],
        lenticels: bool = False,
        ao_strength: float = 0.16,
    ) -> None:
        w, h = self.w, self.h
        sampled = sample_polyline(pts, max(28, int(len(pts) * 16)))

        mask_img = Image.new("L", (w, h), 0)
        md = ImageDraw.Draw(mask_img)
        shade_img = Image.new("L", (w, h), 128)
        sd = ImageDraw.Draw(shade_img)

        for i in range(len(sampled) - 1):
            t = i / max(1, len(sampled) - 2)
            x0, y0 = sampled[i]
            x1, y1 = sampled[i + 1]
            r = r_start * (1.0 - t) + r_end * t
            width = max(1, int(round(r * 2.0)))
            md.line([(x0, y0), (x1, y1)], fill=255, width=width)
            sd.line([(x0, y0), (x1, y1)], fill=int(np.clip(110 + (1.0 - t) * 24, 78, 175)), width=width)
            if r >= 2.0:
                dx, dy = x1 - x0, y1 - y0
                ln = max(math.hypot(dx, dy), 1e-4)
                nx, ny = -dy / ln, dx / ln
                ox, oy = nx * r * 0.28, ny * r * 0.28
                sd.line([(x0 + ox, y0 + oy), (x1 + ox, y1 + oy)], fill=162, width=max(1, int(r * 0.65)))
                sd.line([(x0 - ox, y0 - oy), (x1 - ox, y1 - oy)], fill=82, width=max(1, int(r * 0.65)))
            md.ellipse([x0 - r, y0 - r, x0 + r, y0 + r], fill=255)

        if lenticels:
            for i in range(4, len(sampled) - 4, max(5, len(sampled) // 13)):
                if self.rng.random() < 0.60:
                    x0, y0 = sampled[i]
                    x1, y1 = sampled[min(len(sampled) - 1, i + 1)]
                    r = r_start * (1.0 - i / len(sampled)) + r_end * (i / len(sampled))
                    dx, dy = x1 - x0, y1 - y0
                    ln = max(math.hypot(dx, dy), 1e-4)
                    nx, ny = -dy / ln, dx / ln
                    span = r * 0.52
                    sd.line(
                        [(x0 - nx * span, y0 - ny * span), (x0 + nx * span, y0 + ny * span)],
                        fill=214,
                        width=max(1, int(r * 0.26)),
                    )

        mask = np.asarray(mask_img, dtype=np.float32) / 255.0
        shade = np.asarray(shade_img, dtype=np.float32) / 128.0
        bark_var = 1.0 + self.global_mottle * 0.16 + self.fine_grain * 0.18
        rgb = np.array(color_lin, dtype=np.float32)[None, None, :] * (shade * bark_var)[..., None]
        self.composite_layer(np.clip(rgb, 0.012, 0.36), mask, ao_strength=ao_strength, ao_radius=3.5, mark_twig=True)

    def draw_attached_leaf(
        self,
        twig_pt: Tuple[float, float],
        angle_rad: float,
        petiole_len: float,
        length: float,
        width: float,
        outline_fn: Callable[[int, np.random.Generator], List[Tuple[float, float]]],
        veins_fn: Callable[[float, float], List[Tuple[List[Tuple[float, float]], float, bool]]],
        color_lin: np.ndarray,
        vein_tint: Tuple[float, float, float],
        depth_shade: float = 1.0,
        ao_strength: float = 0.32,
        ao_radius: float = 8.0,
        petiole_color: Tuple[float, float, float] = (0.14, 0.10, 0.06),
        petiole_width: float = 3.0,
        arch_curl: float = 0.0,
        draw_petiole: bool = True,
    ) -> None:
        """Draws a leaf whose petiole starts strictly at twig_pt (zero floating stems)."""
        tx, ty = twig_pt
        ca, sa = math.cos(angle_rad), math.sin(angle_rad)
        # Leaf blade base sits at end of petiole
        ox = tx + ca * petiole_len
        oy = ty + sa * petiole_len

        def to_world(lx: float, ly: float) -> Tuple[float, float]:
            px = lx * width
            py = ly * length
            if arch_curl != 0.0:
                px += arch_curl * (ly * ly) * length
            return (ox + py * ca - px * sa, oy + py * sa + px * ca)

        if draw_petiole and petiole_len > 1.0:
            p_end = to_world(0.0, 0.07)
            p_mid = (
                (tx + p_end[0]) * 0.5 - sa * petiole_len * 0.08,
                (ty + p_end[1]) * 0.5 + ca * petiole_len * 0.08,
            )
            p_mask = Image.new("L", (self.w, self.h), 0)
            pd = ImageDraw.Draw(p_mask)
            pw = max(2, int(round(petiole_width)))
            pd.line([twig_pt, p_mid, p_end], fill=255, width=pw)
            pm = np.asarray(p_mask, dtype=np.float32) / 255.0
            prgb = np.array(petiole_color, dtype=np.float32)[None, None, :] * (1.0 + self.fine_grain[..., None] * 0.14)
            self.composite_layer(np.clip(prgb, 0.012, 0.34), pm, ao_strength=0.10, ao_radius=2.5, mark_twig=True)

        poly_local = outline_fn(112, self.rng)
        poly_world = [to_world(lx, ly) for (lx, ly) in poly_local]

        xs = [p[0] for p in poly_world]
        ys = [p[1] for p in poly_world]
        pad = 14
        x0 = max(0, int(math.floor(min(xs))) - pad)
        y0 = max(0, int(math.floor(min(ys))) - pad)
        x1 = min(self.w, int(math.ceil(max(xs))) + pad)
        y1 = min(self.h, int(math.ceil(max(ys))) + pad)
        if x1 <= x0 or y1 <= y0:
            return
        bw, bh = x1 - x0, y1 - y0

        poly_box = [(px - x0, py - y0) for (px, py) in poly_world]
        mask_pil = Image.new("L", (bw, bh), 0)
        ImageDraw.Draw(mask_pil).polygon(poly_box, fill=255)
        mask = np.asarray(mask_pil, dtype=np.float32) / 255.0

        yy, xx = np.mgrid[y0:y1, x0:x1].astype(np.float32)
        dx = xx - ox
        dy = yy - oy
        ly_grid = (dx * ca + dy * sa) / max(length, 1.0)
        lx_raw = (-dx * sa + dy * ca)
        if arch_curl != 0.0:
            lx_raw -= arch_curl * np.clip(ly_grid, 0.0, 1.2) ** 2 * length
        lx_grid = lx_raw / max(width, 1.0)

        # Gentle matte V-fold cupping + base-to-tip warmth + organic mottling (zero white glare)
        side_cup = 1.0 - 0.14 * np.clip(np.abs(lx_grid) * 2.0, 0.0, 1.2) ** 1.25
        side_tilt = 1.0 + 0.075 * np.tanh(lx_grid * 5.0)
        base_tip = 0.78 + 0.30 * np.clip(ly_grid, 0.0, 1.0)
        mottle = 1.0 + self.global_mottle[y0:y1, x0:x1] * 0.11 + self.fine_grain[y0:y1, x0:x1] * 0.08
        shade = (side_cup * side_tilt * base_tip * mottle * depth_shade).astype(np.float32)
        rgb = color_lin[None, None, :] * shade[..., None]

        # Subtle warm sunlit tip/edge variation
        tip_warm = np.clip((ly_grid - 0.30) * 0.18, 0.0, 0.12)
        rgb[..., 0] *= (1.0 + tip_warm * 1.0)
        rgb[..., 2] *= (1.0 - tip_warm * 0.55)

        # Midrib + secondary veins with subtle dark trough shading
        vein_pil = Image.new("L", (bw, bh), 0)
        trough_pil = Image.new("L", (bw, bh), 0)
        vd = ImageDraw.Draw(vein_pil)
        td = ImageDraw.Draw(trough_pil)
        for vpts_local, vw, draw_trough in veins_fn(length, width):
            vpts_box = [(to_world(lx, ly)[0] - x0, to_world(lx, ly)[1] - y0) for (lx, ly) in vpts_local]
            if len(vpts_box) < 2:
                continue
            for i in range(len(vpts_box) - 1):
                frac = i / max(1, len(vpts_box) - 1)
                w_cur = max(1, int(round(vw * (1.0 - 0.65 * frac))))
                if draw_trough:
                    td.line([vpts_box[i], vpts_box[i + 1]], fill=200, width=w_cur + 3)
                vd.line([vpts_box[i], vpts_box[i + 1]], fill=int(240 * (1.0 - 0.40 * frac)), width=w_cur)

        trough = np.asarray(trough_pil.filter(ImageFilter.GaussianBlur(radius=2.0)), dtype=np.float32) / 255.0
        vein_a = np.asarray(vein_pil.filter(ImageFilter.GaussianBlur(radius=0.55)), dtype=np.float32) / 255.0
        rgb *= (1.0 - trough * 0.12)[..., None]
        vcol = np.array(vein_tint, dtype=np.float32)[None, None, :] * (0.80 + 0.24 * np.clip(ly_grid, 0.0, 1.0))[..., None] * depth_shade
        rgb = rgb * (1.0 - vein_a[..., None] * 0.78) + vcol * (vein_a[..., None] * 0.78)

        # Gentle matte highlight cap
        rgb = np.clip(rgb, 0.012, 0.64)

        sub_alpha = self.alpha[y0:y1, x0:x1]
        sub_rgb = self.rgb[y0:y1, x0:x1]
        sub_twig = self.is_twig[y0:y1, x0:x1]
        if ao_strength > 0.0:
            sh = np.asarray(mask_pil.filter(ImageFilter.GaussianBlur(radius=ao_radius)), dtype=np.float32) / 255.0
            darken = 1.0 - np.clip(sh * sub_alpha * ao_strength, 0.0, 0.54)
            sub_rgb *= darken[..., None]

        a_out = mask + sub_alpha * (1.0 - mask)
        safe = np.maximum(a_out, 1e-6)
        self.rgb[y0:y1, x0:x1] = (rgb * mask[..., None] + sub_rgb * (sub_alpha * (1.0 - mask))[..., None]) / safe[..., None]
        self.is_twig[y0:y1, x0:x1] = (sub_twig * (1.0 - mask)) / safe
        self.alpha[y0:y1, x0:x1] = a_out

    def draw_needle(
        self,
        origin: Tuple[float, float],
        angle_rad: float,
        length: float,
        half_width: float,
        curve: float,
        color_lin: np.ndarray,
        tip_tint: np.ndarray,
        depth_shade: float = 1.0,
    ) -> None:
        ox, oy = origin
        ca, sa = math.cos(angle_rad), math.sin(angle_rad)
        steps = 8
        left_pts = []
        right_pts = []
        for i in range(steps + 1):
            t = i / steps
            py = t * length
            px = curve * (t * t) * length
            hw = half_width * (1.0 - 0.14 * t) * (1.0 - max(0.0, (t - 0.70) / 0.30) ** 1.4)
            hw = max(hw, 0.32 if t < 0.99 else 0.0)
            slope = 2.0 * curve * t
            nl = math.hypot(1.0, slope)
            nx, ny = 1.0 / nl, -slope / nl
            for sign, dst in ((-1.0, left_pts), (1.0, right_pts)):
                lx = px + sign * nx * hw
                ly = py + sign * ny * hw
                dst.append((ox + ly * ca - lx * sa, oy + ly * sa + lx * ca))
        poly = left_pts + right_pts[::-1]
        xs = [p[0] for p in poly]
        ys = [p[1] for p in poly]
        x0 = max(0, int(math.floor(min(xs))) - 2)
        y0 = max(0, int(math.floor(min(ys))) - 2)
        x1 = min(self.w, int(math.ceil(max(xs))) + 2)
        y1 = min(self.h, int(math.ceil(max(ys))) + 2)
        if x1 <= x0 or y1 <= y0:
            return
        bw, bh = x1 - x0, y1 - y0
        m_pil = Image.new("L", (bw, bh), 0)
        ImageDraw.Draw(m_pil).polygon([(px - x0, py - y0) for (px, py) in poly], fill=255)
        mask = np.asarray(m_pil, dtype=np.float32) / 255.0

        yy, xx = np.mgrid[y0:y1, x0:x1].astype(np.float32)
        t_grid = np.clip(((xx - ox) * ca + (yy - oy) * sa) / max(length, 1.0), 0.0, 1.0)
        grad = (0.68 + 0.38 * t_grid) * depth_shade
        col = color_lin[None, None, :] * (1.0 - t_grid[..., None] * 0.42) + tip_tint[None, None, :] * (t_grid[..., None] * 0.42)
        rgb = np.clip(col * grad[..., None], 0.012, 0.62)

        sub_a = self.alpha[y0:y1, x0:x1]
        sub_rgb = self.rgb[y0:y1, x0:x1]
        sub_twig = self.is_twig[y0:y1, x0:x1]
        a_out = mask + sub_a * (1.0 - mask)
        safe = np.maximum(a_out, 1e-6)
        self.rgb[y0:y1, x0:x1] = (rgb * mask[..., None] + sub_rgb * (sub_a * (1.0 - mask))[..., None]) / safe[..., None]
        self.is_twig[y0:y1, x0:x1] = (sub_twig * (1.0 - mask)) / safe
        self.alpha[y0:y1, x0:x1] = a_out


# ---------------------------------------------------------------------------
# Species-true leaf outlines & vein builders
# ---------------------------------------------------------------------------

def oak_outline(n: int, rng: np.random.Generator) -> List[Tuple[float, float]]:
    """Quercus pubescens (downy oak): obovate blade with smooth rounded wavy lobes."""
    lobes = int(rng.integers(4, 6))
    asym = float(rng.uniform(-0.06, 0.06))
    phase_l = float(rng.uniform(-0.14, 0.14))
    phase_r = float(rng.uniform(-0.14, 0.14))
    left, right = [], []
    for i in range(n + 1):
        t = i / n
        env = math.sin(math.pi * (t ** 0.78)) ** 0.78
        env *= (0.76 + 0.40 * math.exp(-((t - 0.62) / 0.28) ** 2))
        if t < 0.07:
            env *= t / 0.07
        wl_mod = 0.76 + 0.26 * math.sin(lobes * math.pi * 2.0 * (t ** 0.92) - 1.15 + phase_l)
        wr_mod = 0.76 + 0.26 * math.sin(lobes * math.pi * 2.0 * (t ** 0.92) - 1.15 + phase_r)
        blend = math.sin(math.pi * min(1.0, max(0.0, t))) ** 0.50
        wl = 0.50 * env * (1.0 - blend + blend * wl_mod)
        wr = 0.50 * env * (1.0 - blend + blend * wr_mod)
        cx = asym * math.sin(math.pi * t)
        left.append((cx - wl, t))
        right.append((cx + wr, t))
    return left + right[::-1]


def oak_veins(length: float, width: float) -> List[Tuple[List[Tuple[float, float]], float, bool]]:
    veins = [([(0.0, t) for t in np.linspace(0.0, 0.95, 16)], max(2.2, width * 0.025), True)]
    for i in range(5):
        t0 = 0.15 + i * 0.155
        t_tip = min(0.94, t0 + 0.145)
        span = 0.30 + 0.13 * math.sin(math.pi * min(1.0, t0 * 1.1))
        for sign in (-1.0, 1.0):
            veins.append((
                [(0.0, t0), (sign * span * 0.48, t0 + (t_tip - t0) * 0.48), (sign * span * 0.88, t_tip)],
                max(1.4, width * 0.014),
                True,
            ))
    return veins


def plane_outline(n: int, rng: np.random.Generator) -> List[Tuple[float, float]]:
    """Platanus acerifolia (London plane): broad 5-lobed palmate maple-like leaf."""
    hub_y = 0.22
    lobe_angles = [
        (-1.95, 0.29),
        (-1.10, 0.50),
        (0.0, 0.77),
        (1.10, 0.50),
        (1.95, 0.29),
    ]
    jitter = [float(rng.uniform(-0.04, 0.04)) for _ in lobe_angles]
    amp_j = [float(rng.uniform(0.93, 1.07)) for _ in lobe_angles]
    pts = []
    total_pts = n * 2
    for i in range(total_pts):
        ang = -2.48 + (4.96 * i / (total_pts - 1))
        r = 0.21
        for (la, lr), ja, aj in zip(lobe_angles, jitter, amp_j):
            da = abs(ang - (la + ja))
            sharp = 0.33 if abs(la) < 0.2 else 0.38
            r += (lr * aj) * math.exp(-((da / sharp) ** 2.0))
        teeth = 0.028 * math.sin(ang * 13.0) + 0.012 * math.sin(ang * 25.0 + 0.6)
        tooth_mask = max(0.0, 1.0 - max(0.0, abs(ang) - 2.05) / 0.43)
        r += teeth * tooth_mask
        if abs(ang) > 2.08:
            r *= max(0.38, 1.0 - (abs(ang) - 2.08) * 1.15)
        pts.append((r * math.sin(ang) * 0.91, hub_y + r * math.cos(ang)))
    pts.append((0.0, 0.03))
    return pts


def plane_veins(length: float, width: float) -> List[Tuple[List[Tuple[float, float]], float, bool]]:
    hub = (0.0, 0.19)
    veins = []
    for tx, ty, wr, tr in [
        (0.0, 0.94, 0.026, True),
        (-0.39, 0.56, 0.020, True),
        (0.39, 0.56, 0.020, True),
        (-0.27, 0.23, 0.014, False),
        (0.27, 0.23, 0.014, False),
    ]:
        mid = (tx * 0.48, 0.19 + (ty - 0.19) * 0.48)
        veins.append(([hub, mid, (tx, ty)], max(1.6, width * wr), tr))
    for t0 in (0.38, 0.54, 0.70):
        for s in (-1.0, 1.0):
            veins.append(([(0.0, t0), (s * 0.14, t0 + 0.09)], max(1.1, width * 0.009), False))
    return veins


def birch_outline(n: int, rng: np.random.Generator) -> List[Tuple[float, float]]:
    """Betula pendula (silver birch): graceful diamond/deltoid leaf with fine double serration."""
    skew = float(rng.uniform(-0.04, 0.04))
    left, right = [], []
    for i in range(n + 1):
        t = i / n
        if t < 0.28:
            env = (t / 0.28) ** 0.70
        else:
            u = (t - 0.28) / 0.72
            env = (1.0 - u) ** 1.32
        tooth = 0.0
        if 0.08 < t < 0.88:
            tooth = 0.036 * (0.5 + 0.5 * math.sin(t * 36.0)) + 0.015 * math.sin(t * 72.0)
        hw = max(0.0, 0.46 * env + tooth * env)
        cx = skew * math.sin(math.pi * t)
        left.append((cx - hw, t))
        right.append((cx + hw, t))
    return left + right[::-1]


def birch_veins(length: float, width: float) -> List[Tuple[List[Tuple[float, float]], float, bool]]:
    veins = [([(0.0, 0.0), (0.0, 0.94)], max(1.7, width * 0.025), True)]
    for i in range(6):
        t0 = 0.12 + i * 0.125
        t1 = min(0.93, t0 + 0.14)
        span = 0.41 * ((t0 / 0.28) ** 0.70 if t0 < 0.28 else ((1.0 - t0) / 0.72) ** 1.25)
        for s in (-1.0, 1.0):
            veins.append(([(0.0, t0), (s * span * 0.55, (t0 + t1) * 0.5), (s * span * 0.94, t1)], max(1.1, width * 0.012), False))
    return veins


def apple_outline(n: int, rng: np.random.Generator) -> List[Tuple[float, float]]:
    """Malus (apple/apricot orchard): graceful pointed oval/elliptic leaf with fine serration."""
    fat = float(rng.uniform(0.92, 1.06))
    asym = float(rng.uniform(-0.04, 0.04))
    left, right = [], []
    for i in range(n + 1):
        t = i / n
        # True pointed elliptic profile (smoothly rounded widest near t=0.45, tapered tip!)
        env = (math.sin(math.pi * (t ** 0.92)) ** 1.02)
        if t > 0.72:
            env *= 1.0 - 0.18 * ((t - 0.72) / 0.28)
        tooth = 0.018 * math.sin(t * 48.0) * math.sin(math.pi * t)
        hw = max(0.0, 0.48 * fat * env + tooth)
        cx = asym * math.sin(math.pi * t)
        left.append((cx - hw, t))
        right.append((cx + hw, t))
    return left + right[::-1]


def apple_veins(length: float, width: float) -> List[Tuple[List[Tuple[float, float]], float, bool]]:
    veins = [([(0.0, 0.0), (0.0, 0.95)], max(1.9, width * 0.026), True)]
    for i in range(6):
        t0 = 0.13 + i * 0.125
        t1 = min(0.94, t0 + 0.13)
        span = 0.40 * math.sin(math.pi * (t0 ** 0.90)) ** 1.02
        for s in (-1.0, 1.0):
            veins.append((
                [(0.0, t0), (s * span * 0.56, t0 + 0.055), (s * span * 0.92, t1)],
                max(1.1, width * 0.013),
                False,
            ))
    return veins


# ---------------------------------------------------------------------------
# Species branchlet builders (all stem-anchored at bottom center, y = h - 1)
# ---------------------------------------------------------------------------

def build_pine(canvas: LinearCanvas) -> None:
    """Scots pine (Pinus sylvestris): branching woody shoots with dense twin-needle fascicles."""
    w, h = canvas.w, canvas.h
    rng = canvas.rng

    needle_base = (0.23, 0.42, 0.14)
    tip_base = np.array([0.29, 0.48, 0.19], dtype=np.float32)
    wood_col = (0.18, 0.11, 0.06)

    shoots = [
        ([(w * 0.50, h * 1.00), (w * 0.48, h * 0.72), (w * 0.51, h * 0.43), (w * 0.49, h * 0.19)], w * 0.024, w * 0.011, 1.00, 62, 1.00),
        ([(w * 0.49, h * 0.74), (w * 0.34, h * 0.62), (w * 0.21, h * 0.51)], w * 0.017, w * 0.009, 0.95, 46, 0.86),
        ([(w * 0.49, h * 0.70), (w * 0.66, h * 0.59), (w * 0.80, h * 0.48)], w * 0.017, w * 0.009, 0.95, 46, 0.88),
        ([(w * 0.50, h * 0.52), (w * 0.33, h * 0.39), (w * 0.22, h * 0.27)], w * 0.015, w * 0.008, 0.90, 44, 0.96),
        ([(w * 0.51, h * 0.49), (w * 0.68, h * 0.37), (w * 0.79, h * 0.25)], w * 0.015, w * 0.008, 0.90, 44, 0.98),
        ([(w * 0.49, h * 0.84), (w * 0.31, h * 0.80), (w * 0.19, h * 0.74)], w * 0.015, w * 0.008, 0.88, 38, 0.78),
        ([(w * 0.50, h * 0.82), (w * 0.69, h * 0.79), (w * 0.81, h * 0.71)], w * 0.015, w * 0.008, 0.88, 38, 0.80),
        ([(w * 0.49, h * 0.30), (w * 0.38, h * 0.19), (w * 0.31, h * 0.11)], w * 0.012, w * 0.007, 0.82, 32, 1.04),
        ([(w * 0.50, h * 0.29), (w * 0.62, h * 0.18), (w * 0.70, h * 0.11)], w * 0.012, w * 0.007, 0.82, 32, 1.05),
    ]

    for pts, _r0, _r1, nscale, count, dshade in shoots:
        sampled = sample_polyline(pts, count)
        for idx, (px, py) in enumerate(sampled):
            t = idx / max(1, len(sampled) - 1)
            if t < 0.06:
                continue
            _, ang = eval_polyline(sampled, t)
            for side in (-1.0, 1.0):
                spread = rng.uniform(0.45, 1.24) * side
                n_len = h * rng.uniform(0.118, 0.168) * nscale * (1.0 - 0.16 * t)
                ncol = shift_leaf_color(needle_base, rng, hue_warm=0.10, val_spread=0.18, sat_spread=0.12)
                pair_base = (px + rng.uniform(-1.5, 1.5), py + rng.uniform(-1.5, 1.5))
                for twin_off in (-0.085, 0.085):
                    canvas.draw_needle(
                        origin=pair_base,
                        angle_rad=ang + spread + twin_off + rng.uniform(-0.025, 0.025),
                        length=n_len * rng.uniform(0.92, 1.05),
                        half_width=w * rng.uniform(0.0063, 0.0085),
                        curve=rng.uniform(-0.09, 0.09),
                        color_lin=ncol * 0.74,
                        tip_tint=tip_base * 0.86,
                        depth_shade=dshade * 0.82,
                    )

    for pts, r0, r1, _ns, _cnt, _ds in shoots:
        canvas.draw_twig(pts, r0, r1, wood_col, lenticels=False, ao_strength=0.12)

    for pts, _r0, _r1, nscale, count, dshade in shoots:
        sampled = sample_polyline(pts, int(count * 0.96))
        for idx, (px, py) in enumerate(sampled):
            t = idx / max(1, len(sampled) - 1)
            if t < 0.08:
                continue
            _, ang = eval_polyline(sampled, t)
            fan_n = 2 if t < 0.86 else 3
            for k in range(fan_n):
                side = -1.0 if ((idx + k) % 2 == 0) else 1.0
                spread = rng.uniform(-0.68, 0.68) if t > 0.88 else side * rng.uniform(0.22, 0.92)
                n_len = h * rng.uniform(0.108, 0.158) * nscale * (1.0 - 0.13 * t)
                ncol = shift_leaf_color(needle_base, rng, hue_warm=0.11, val_spread=0.20, sat_spread=0.13)
                for twin_off in (-0.072, 0.072):
                    canvas.draw_needle(
                        origin=(px + rng.uniform(-1.2, 1.2), py + rng.uniform(-1.2, 1.2)),
                        angle_rad=ang + spread + twin_off + rng.uniform(-0.02, 0.02),
                        length=n_len * rng.uniform(0.94, 1.05),
                        half_width=w * rng.uniform(0.0064, 0.0086),
                        curve=rng.uniform(-0.08, 0.08),
                        color_lin=ncol * 1.02,
                        tip_tint=tip_base * 1.06,
                        depth_shade=dshade * rng.uniform(0.92, 1.12),
                    )


def build_oak(canvas: LinearCanvas) -> None:
    """Quercus pubescens (downy oak): lobed oak cluster with every petiole anchored to a twig."""
    w, h = canvas.w, canvas.h
    rng = canvas.rng

    leaf_base = (0.31, 0.45, 0.12)
    vein_tint = (0.44, 0.56, 0.22)
    wood_col = (0.15, 0.11, 0.07)

    tw_main = [(w * 0.50, h * 1.00), (w * 0.49, h * 0.76), (w * 0.52, h * 0.50), (w * 0.49, h * 0.24)]
    tw_l1 = [(w * 0.49, h * 0.74), (w * 0.34, h * 0.63), (w * 0.22, h * 0.54)]
    tw_r1 = [(w * 0.50, h * 0.68), (w * 0.66, h * 0.57), (w * 0.78, h * 0.48)]
    tw_l2 = [(w * 0.51, h * 0.48), (w * 0.35, h * 0.36), (w * 0.26, h * 0.27)]
    tw_r2 = [(w * 0.51, h * 0.44), (w * 0.66, h * 0.33), (w * 0.76, h * 0.24)]
    all_twigs = [
        (tw_main, w * 0.028, w * 0.013),
        (tw_l1, w * 0.019, w * 0.009),
        (tw_r1, w * 0.019, w * 0.009),
        (tw_l2, w * 0.016, w * 0.008),
        (tw_r2, w * 0.016, w * 0.008),
    ]
    sampled = [sample_polyline(pts, 24) for pts, _, _ in all_twigs]

    def attach(ti: int, t: float, ang_off: float, ln: float, wd: float, pet: float, ds: float) -> None:
        pt, tang = eval_polyline(sampled[ti], t)
        canvas.draw_attached_leaf(
            twig_pt=pt,
            angle_rad=tang + ang_off + rng.uniform(-0.07, 0.07),
            petiole_len=pet,
            length=ln * rng.uniform(0.96, 1.05),
            width=wd * rng.uniform(0.96, 1.05),
            outline_fn=oak_outline,
            veins_fn=oak_veins,
            color_lin=shift_leaf_color(leaf_base, rng, hue_warm=0.14, val_spread=0.18),
            vein_tint=vein_tint,
            depth_shade=ds,
            ao_strength=0.34,
            ao_radius=8.5,
            petiole_color=wood_col,
            petiole_width=w * 0.013,
            arch_curl=rng.uniform(-0.05, 0.05),
        )

    # Back-layer larger oak leaves
    for ti, t, aoff, ln, wd, pet, ds in [
        (0, 0.16, -1.08, h * 0.31, w * 0.30, h * 0.032, 0.72),
        (0, 0.18, 1.04, h * 0.31, w * 0.30, h * 0.032, 0.74),
        (0, 0.30, -1.32, h * 0.28, w * 0.27, h * 0.026, 0.75),
        (0, 0.32, 1.28, h * 0.28, w * 0.27, h * 0.026, 0.77),
        (1, 0.45, -0.78, h * 0.31, w * 0.30, h * 0.026, 0.78),
        (1, 0.90, -0.25, h * 0.29, w * 0.28, h * 0.024, 0.84),
        (2, 0.48, 0.76, h * 0.31, w * 0.30, h * 0.026, 0.80),
        (2, 0.90, 0.24, h * 0.29, w * 0.28, h * 0.024, 0.86),
        (3, 0.50, -0.68, h * 0.28, w * 0.27, h * 0.024, 0.88),
        (4, 0.50, 0.66, h * 0.28, w * 0.27, h * 0.024, 0.90),
    ]:
        attach(ti, t, aoff, ln, wd, pet, ds)

    for tw, r0, r1 in all_twigs:
        canvas.draw_twig(tw, r0, r1, wood_col, lenticels=True, ao_strength=0.14)

    # Front-layer sunlit oak rosettes strictly attached to twigs
    for ti, t, aoff, ln, wd, pet, ds in [
        (0, 0.34, -0.82, h * 0.28, w * 0.27, h * 0.026, 0.94),
        (0, 0.42, 0.78, h * 0.28, w * 0.27, h * 0.026, 0.96),
        (1, 0.68, 0.52, h * 0.27, w * 0.26, h * 0.022, 0.96),
        (2, 0.66, -0.52, h * 0.27, w * 0.26, h * 0.022, 0.98),
        (0, 0.64, -0.60, h * 0.27, w * 0.26, h * 0.022, 1.02),
        (0, 0.72, 0.56, h * 0.27, w * 0.26, h * 0.022, 1.04),
        (3, 0.86, -0.18, h * 0.25, w * 0.24, h * 0.020, 1.06),
        (4, 0.86, 0.16, h * 0.25, w * 0.24, h * 0.020, 1.08),
        (0, 0.94, 0.00, h * 0.23, w * 0.23, h * 0.016, 1.12),
    ]:
        attach(ti, t, aoff, ln, wd, pet, ds)


def build_broadleaf(canvas: LinearCanvas) -> None:
    """London plane (Platanus acerifolia) / poplar: dense 5-lobed palmate leaf cluster."""
    w, h = canvas.w, canvas.h
    rng = canvas.rng

    leaf_base = (0.30, 0.47, 0.12)
    vein_tint = (0.43, 0.57, 0.22)
    wood_col = (0.16, 0.12, 0.07)

    tw_main = [(w * 0.50, h * 1.00), (w * 0.48, h * 0.72), (w * 0.52, h * 0.45), (w * 0.49, h * 0.24)]
    tw_l = [(w * 0.49, h * 0.68), (w * 0.34, h * 0.57)]
    tw_r = [(w * 0.50, h * 0.62), (w * 0.66, h * 0.51)]
    all_twigs = [
        (tw_main, w * 0.028, w * 0.012),
        (tw_l, w * 0.018, w * 0.009),
        (tw_r, w * 0.018, w * 0.009),
    ]
    sampled = [sample_polyline(pts, 24) for pts, _, _ in all_twigs]

    def attach(ti: int, t: float, ang_off: float, ln: float, wd: float, pet: float, ds: float) -> None:
        pt, tang = eval_polyline(sampled[ti], t)
        canvas.draw_attached_leaf(
            twig_pt=pt,
            angle_rad=tang + ang_off + rng.uniform(-0.08, 0.08),
            petiole_len=pet,
            length=ln * rng.uniform(0.95, 1.04),
            width=wd * rng.uniform(0.95, 1.04),
            outline_fn=plane_outline,
            veins_fn=plane_veins,
            color_lin=shift_leaf_color(leaf_base, rng, hue_warm=0.14, val_spread=0.18),
            vein_tint=vein_tint,
            depth_shade=ds,
            ao_strength=0.36,
            ao_radius=9.0,
            petiole_color=wood_col,
            petiole_width=w * 0.013,
            arch_curl=rng.uniform(-0.03, 0.03),
        )

    for ti, t, aoff, ln, wd, pet, ds in [
        (0, 0.14, -0.84, h * 0.30, w * 0.54, h * 0.032, 0.72),
        (0, 0.18, 0.80, h * 0.30, w * 0.54, h * 0.032, 0.74),
        (0, 0.34, -0.96, h * 0.28, w * 0.51, h * 0.028, 0.79),
        (0, 0.36, 0.94, h * 0.28, w * 0.51, h * 0.028, 0.81),
        (1, 0.82, -0.35, h * 0.30, w * 0.54, h * 0.026, 0.83),
        (2, 0.82, 0.35, h * 0.30, w * 0.54, h * 0.026, 0.85),
        (0, 0.60, -0.74, h * 0.29, w * 0.52, h * 0.028, 0.90),
        (0, 0.65, 0.72, h * 0.29, w * 0.52, h * 0.028, 0.92),
    ]:
        attach(ti, t, aoff, ln, wd, pet, ds)

    for tw, r0, r1 in all_twigs:
        canvas.draw_twig(tw, r0, r1, wood_col, lenticels=False, ao_strength=0.14)

    for ti, t, aoff, ln, wd, pet, ds in [
        (0, 0.38, -0.24, h * 0.28, w * 0.50, h * 0.026, 0.94),
        (0, 0.55, 0.24, h * 0.28, w * 0.50, h * 0.026, 1.00),
        (0, 0.79, -0.48, h * 0.26, w * 0.47, h * 0.022, 1.06),
        (0, 0.81, 0.47, h * 0.26, w * 0.47, h * 0.022, 1.08),
        (0, 0.89, 0.02, h * 0.23, w * 0.43, h * 0.016, 1.12),
    ]:
        attach(ti, t, aoff, ln, wd, pet, ds)


def build_birch(canvas: LinearCanvas) -> None:
    """Silver birch (Betula pendula): delicate diamond leaves attached directly to slender twigs."""
    w, h = canvas.w, canvas.h
    rng = canvas.rng

    leaf_base = (0.34, 0.48, 0.12)
    vein_tint = (0.48, 0.60, 0.22)
    wood_col = (0.16, 0.10, 0.06)

    twigs = [
        ([(w * 0.50, h * 1.00), (w * 0.47, h * 0.72), (w * 0.52, h * 0.42), (w * 0.49, h * 0.16)], w * 0.016, w * 0.006),
        ([(w * 0.48, h * 0.80), (w * 0.33, h * 0.72), (w * 0.20, h * 0.62)], w * 0.011, w * 0.005),
        ([(w * 0.48, h * 0.76), (w * 0.65, h * 0.68), (w * 0.79, h * 0.59)], w * 0.011, w * 0.005),
        ([(w * 0.49, h * 0.58), (w * 0.32, h * 0.48), (w * 0.20, h * 0.37)], w * 0.010, w * 0.005),
        ([(w * 0.51, h * 0.54), (w * 0.67, h * 0.44), (w * 0.79, h * 0.34)], w * 0.010, w * 0.005),
        ([(w * 0.50, h * 0.35), (w * 0.36, h * 0.25), (w * 0.27, h * 0.16)], w * 0.009, w * 0.004),
        ([(w * 0.51, h * 0.33), (w * 0.65, h * 0.23), (w * 0.74, h * 0.15)], w * 0.009, w * 0.004),
    ]
    sampled_twigs = [sample_polyline(pts, 20) for pts, _, _ in twigs]

    def attach_leaves(pass_kind: str) -> None:
        for t_idx, stw in enumerate(sampled_twigs):
            n_leaves = 6 if t_idx == 0 else 5
            slots = np.linspace(0.20, 0.94, n_leaves) if pass_kind == "back" else np.linspace(0.30, 0.98, max(4, n_leaves - 1))
            for s_idx, t in enumerate(slots):
                pt, base_ang = eval_polyline(stw, float(t))
                side = -1.0 if ((t_idx + s_idx + (0 if pass_kind == "back" else 1)) % 2 == 0) else 1.0
                ang = base_ang + (rng.uniform(-0.28, 0.28) if t > 0.90 else side * rng.uniform(0.42, 0.88))
                scale = (1.17 - 0.26 * t) * (1.12 if pass_kind == "back" else 0.98)
                ds = (0.74 + 0.24 * t) if pass_kind == "back" else (0.94 + 0.18 * t)
                canvas.draw_attached_leaf(
                    twig_pt=pt,
                    angle_rad=ang,
                    petiole_len=h * 0.026 * scale,
                    length=h * rng.uniform(0.158, 0.194) * scale,
                    width=w * rng.uniform(0.215, 0.255) * scale,
                    outline_fn=birch_outline,
                    veins_fn=birch_veins,
                    color_lin=shift_leaf_color(leaf_base, rng, hue_warm=0.16, val_spread=0.19),
                    vein_tint=vein_tint,
                    depth_shade=ds,
                    ao_strength=0.28 if pass_kind == "back" else 0.30,
                    ao_radius=6.5,
                    petiole_color=wood_col,
                    petiole_width=w * 0.008,
                    arch_curl=rng.uniform(-0.07, 0.07),
                )

    attach_leaves("back")
    for pts, r0, r1 in twigs:
        canvas.draw_twig(pts, r0, r1, wood_col, lenticels=True, ao_strength=0.12)
    attach_leaves("front")


def build_orchard(canvas: LinearCanvas) -> None:
    """Malus (apple/apricot): full-height leafy sprig of pointed oval leaves attached to stem/spurs."""
    w, h = canvas.w, canvas.h
    rng = canvas.rng

    leaf_base = (0.31, 0.46, 0.11)
    vein_tint = (0.44, 0.58, 0.20)
    wood_col = (0.16, 0.11, 0.06)

    tw_main = [
        (w * 0.50, h * 1.00),
        (w * 0.46, h * 0.78),
        (w * 0.53, h * 0.55),
        (w * 0.47, h * 0.32),
        (w * 0.50, h * 0.13),
    ]
    spurs = [
        [(w * 0.47, h * 0.85), (w * 0.24, h * 0.78)],
        [(w * 0.48, h * 0.73), (w * 0.78, h * 0.65)],
        [(w * 0.52, h * 0.58), (w * 0.22, h * 0.49)],
        [(w * 0.51, h * 0.45), (w * 0.79, h * 0.36)],
        [(w * 0.48, h * 0.31), (w * 0.25, h * 0.22)],
        [(w * 0.49, h * 0.21), (w * 0.75, h * 0.14)],
    ]
    main_s = sample_polyline(tw_main, 32)
    spur_s = [sample_polyline(sp, 10) for sp in spurs]

    def attach_set(pass_kind: str) -> None:
        # Attach along main stem and fruiting spurs so zero leaves float or clip flat!
        n_rows = 11 if pass_kind == "back" else 10
        for r in range(n_rows):
            t = 0.07 + (0.83 * r / max(1, n_rows - 1))
            pt, tang = eval_polyline(main_s, t)
            side = -1.0 if ((r + (0 if pass_kind == "back" else 1)) % 2 == 0) else 1.0
            ang = tang + side * rng.uniform(0.38, 0.82)
            if r >= n_rows - 2:
                ang = tang + side * rng.uniform(0.12, 0.36)
            scale = (1.10 - 0.16 * abs(t - 0.45)) * (1.10 if pass_kind == "back" else 0.96)
            ds = (0.72 + 0.26 * t) if pass_kind == "back" else (0.94 + 0.18 * t)
            canvas.draw_attached_leaf(
                twig_pt=pt,
                angle_rad=ang,
                petiole_len=h * 0.017 * scale,
                length=h * rng.uniform(0.148, 0.178) * scale,
                width=h * rng.uniform(0.142, 0.168) * scale,
                outline_fn=apple_outline,
                veins_fn=apple_veins,
                color_lin=shift_leaf_color(leaf_base, rng, hue_warm=0.14, val_spread=0.18),
                vein_tint=vein_tint,
                depth_shade=ds,
                ao_strength=0.32,
                ao_radius=6.0,
                petiole_color=wood_col,
                petiole_width=h * 0.008,
                arch_curl=rng.uniform(-0.05, 0.05),
            )
        for idx, ss in enumerate(spur_s):
            t_list = (0.55, 0.92) if pass_kind == "back" else (0.82,)
            for t_sp in t_list:
                pt, tang = eval_polyline(ss, t_sp)
                side = -1.0 if idx % 2 == 0 else 1.0
                ang = tang + side * rng.uniform(-0.35, 0.38)
                ds = (0.76 + 0.04 * idx) if pass_kind == "back" else (0.95 + 0.02 * idx)
                sc = 1.02 if pass_kind == "back" else 0.94
                canvas.draw_attached_leaf(
                    twig_pt=pt,
                    angle_rad=ang,
                    petiole_len=h * 0.015 * sc,
                    length=h * rng.uniform(0.132, 0.160) * sc,
                    width=h * rng.uniform(0.122, 0.150) * sc,
                    outline_fn=apple_outline,
                    veins_fn=apple_veins,
                    color_lin=shift_leaf_color(leaf_base, rng, hue_warm=0.15, val_spread=0.18),
                    vein_tint=vein_tint,
                    depth_shade=ds,
                    ao_strength=0.30,
                    ao_radius=5.5,
                    petiole_color=wood_col,
                    petiole_width=h * 0.007,
                    arch_curl=rng.uniform(-0.05, 0.05),
                )

    attach_set("back")
    canvas.draw_twig(tw_main, h * 0.017, h * 0.007, wood_col, lenticels=True, ao_strength=0.14)
    for sp in spurs:
        canvas.draw_twig(sp, h * 0.010, h * 0.005, wood_col, lenticels=False, ao_strength=0.10)
    attach_set("front")


def build_spruce(canvas: LinearCanvas) -> None:
    """Norway spruce (Picea abies): dense crisp alpine needle shoots on warm cinnamon-brown stem."""
    w, h = canvas.w, canvas.h
    rng = canvas.rng

    needle_base = (0.19, 0.37, 0.15)
    tip_tint = np.array([0.26, 0.45, 0.21], dtype=np.float32)
    wood_col = (0.22, 0.13, 0.07)

    shoots = [
        # Main stem
        ([(w * 0.50, h * 1.00), (w * 0.49, h * 0.68), (w * 0.51, h * 0.36), (w * 0.50, h * 0.07)], w * 0.022, w * 0.008, 1.02, 1.00),
        # Lower wide pair + dense sub-forklets
        ([(w * 0.49, h * 0.87), (w * 0.29, h * 0.82), (w * 0.10, h * 0.72)], w * 0.014, w * 0.006, 0.98, 0.82),
        ([(w * 0.50, h * 0.85), (w * 0.70, h * 0.80), (w * 0.90, h * 0.70)], w * 0.014, w * 0.006, 0.98, 0.84),
        ([(w * 0.32, h * 0.81), (w * 0.27, h * 0.64)], w * 0.010, w * 0.005, 0.86, 0.85),
        ([(w * 0.68, h * 0.79), (w * 0.73, h * 0.62)], w * 0.010, w * 0.005, 0.86, 0.87),
        ([(w * 0.21, h * 0.78), (w * 0.16, h * 0.61)], w * 0.009, w * 0.005, 0.80, 0.86),
        ([(w * 0.79, h * 0.76), (w * 0.84, h * 0.59)], w * 0.009, w * 0.005, 0.80, 0.88),
        # Lower-mid pair + forklets
        ([(w * 0.49, h * 0.70), (w * 0.28, h * 0.59), (w * 0.08, h * 0.45)], w * 0.014, w * 0.006, 1.00, 0.88),
        ([(w * 0.50, h * 0.68), (w * 0.72, h * 0.57), (w * 0.92, h * 0.43)], w * 0.014, w * 0.006, 1.00, 0.90),
        ([(w * 0.34, h * 0.61), (w * 0.28, h * 0.42)], w * 0.010, w * 0.005, 0.88, 0.92),
        ([(w * 0.66, h * 0.59), (w * 0.72, h * 0.40)], w * 0.010, w * 0.005, 0.88, 0.94),
        ([(w * 0.21, h * 0.54), (w * 0.16, h * 0.36)], w * 0.009, w * 0.005, 0.82, 0.95),
        ([(w * 0.79, h * 0.52), (w * 0.84, h * 0.34)], w * 0.009, w * 0.005, 0.82, 0.97),
        # Upper-mid pair + forklets
        ([(w * 0.50, h * 0.51), (w * 0.31, h * 0.39), (w * 0.15, h * 0.25)], w * 0.012, w * 0.005, 0.94, 0.96),
        ([(w * 0.51, h * 0.49), (w * 0.70, h * 0.37), (w * 0.85, h * 0.24)], w * 0.012, w * 0.005, 0.94, 0.98),
        ([(w * 0.36, h * 0.42), (w * 0.32, h * 0.22)], w * 0.009, w * 0.005, 0.84, 1.00),
        ([(w * 0.64, h * 0.40), (w * 0.68, h * 0.20)], w * 0.009, w * 0.005, 0.84, 1.02),
        # Upper crown pair
        ([(w * 0.50, h * 0.33), (w * 0.38, h * 0.20), (w * 0.28, h * 0.10)], w * 0.011, w * 0.005, 0.88, 1.05),
        ([(w * 0.51, h * 0.31), (w * 0.63, h * 0.18), (w * 0.73, h * 0.09)], w * 0.011, w * 0.005, 0.88, 1.06),
        # Dense inner whorl fill shoots
        ([(w * 0.49, h * 0.78), (w * 0.37, h * 0.67)], w * 0.009, w * 0.005, 0.86, 0.82),
        ([(w * 0.51, h * 0.76), (w * 0.63, h * 0.65)], w * 0.009, w * 0.005, 0.86, 0.84),
        ([(w * 0.49, h * 0.60), (w * 0.36, h * 0.49)], w * 0.009, w * 0.005, 0.88, 0.92),
        ([(w * 0.51, h * 0.58), (w * 0.64, h * 0.47)], w * 0.009, w * 0.005, 0.88, 0.94),
        ([(w * 0.49, h * 0.43), (w * 0.39, h * 0.32)], w * 0.008, w * 0.004, 0.82, 0.98),
        ([(w * 0.51, h * 0.41), (w * 0.61, h * 0.30)], w * 0.008, w * 0.004, 0.82, 1.00),
        ([(w * 0.49, h * 0.91), (w * 0.38, h * 0.89)], w * 0.009, w * 0.005, 0.80, 0.78),
        ([(w * 0.51, h * 0.90), (w * 0.62, h * 0.88)], w * 0.009, w * 0.005, 0.80, 0.80),
    ]

    def paint_needles(front: bool) -> None:
        for pts, _r0, _r1, nscale, dshade in shoots:
            total_len = sum(math.hypot(pts[i + 1][0] - pts[i][0], pts[i + 1][1] - pts[i][1]) for i in range(len(pts) - 1))
            count = max(18, int(total_len / (h * 0.0095)))
            sampled = sample_polyline(pts, count)
            for idx, (px, py) in enumerate(sampled):
                t = idx / max(1, len(sampled) - 1)
                if t < 0.03:
                    continue
                _, ang = eval_polyline(sampled, t)
                for side in (-1.0, 1.0):
                    sweep = side * rng.uniform(0.54, 1.08 if not front else 0.82) * (1.0 - 0.30 * max(0.0, t - 0.72))
                    n_len = h * rng.uniform(0.076, 0.112) * nscale * (1.0 - 0.22 * max(0.0, t - 0.75))
                    ncol = shift_leaf_color(needle_base, rng, hue_warm=0.08, val_spread=0.16, sat_spread=0.12)
                    canvas.draw_needle(
                        origin=(px, py),
                        angle_rad=ang + sweep,
                        length=n_len,
                        half_width=h * rng.uniform(0.0063, 0.0085),
                        curve=side * rng.uniform(-0.06, 0.04),
                        color_lin=ncol * (0.76 if not front else 1.04),
                        tip_tint=tip_tint * (0.86 if not front else 1.06),
                        depth_shade=dshade * (0.84 if not front else 1.04),
                    )

    paint_needles(front=False)
    for pts, r0, r1, _ns, _ds in shoots:
        canvas.draw_twig(pts, r0, r1, wood_col, lenticels=False, ao_strength=0.12)
    paint_needles(front=True)


BUILDERS: dict[str, Callable[[LinearCanvas], None]] = {
    "branchlet_pine.png": build_pine,
    "branchlet_oak.png": build_oak,
    "branchlet_broadleaf.png": build_broadleaf,
    "branchlet_birch.png": build_birch,
    "branchlet_orchard.png": build_orchard,
    "branchlet_spruce.png": build_spruce,
}


# ---------------------------------------------------------------------------
# Normalization, premultiplied downsample, RGB edge dilation
# ---------------------------------------------------------------------------

def normalize_linear_canvas(
    rgb: np.ndarray,
    alpha: np.ndarray,
    is_twig: np.ndarray,
    target_lin: Tuple[float, float, float],
    sat_scale: float,
) -> np.ndarray:
    """Calibrates leaf-blade linear mean to target RGB while keeping woody twigs grounded."""
    leaf_mask = (alpha >= 0.5) & (is_twig < 0.5)
    if leaf_mask.sum() < 16:
        return np.clip(rgb, 0.0, 0.68)

    mean_rgb = rgb[leaf_mask].mean(axis=0)
    tgt = np.array(target_lin, dtype=np.float32)
    gains = np.clip(tgt / np.maximum(mean_rgb, 0.015), 0.40, 3.0)

    leaf_col = rgb * gains[None, None, :]
    lum = 0.2126 * leaf_col[..., 0] + 0.7152 * leaf_col[..., 1] + 0.0722 * leaf_col[..., 2]
    leaf_col = lum[..., None] + (leaf_col - lum[..., None]) * sat_scale

    mean_lum = float(0.2126 * mean_rgb[0] + 0.7152 * mean_rgb[1] + 0.0722 * mean_rgb[2])
    tgt_lum = float(0.2126 * tgt[0] + 0.7152 * tgt[1] + 0.0722 * tgt[2])
    twig_gain = float(np.clip(tgt_lum / max(mean_lum, 0.02) * 0.85, 0.65, 1.35))
    twig_col = rgb * twig_gain

    out = leaf_col * (1.0 - is_twig[..., None]) + twig_col * is_twig[..., None]
    out = out / (1.0 + np.maximum(out - 0.54, 0.0) * 1.15)
    return np.clip(out, 0.0, 0.66)


def downsample_premultiplied(
    rgb_lin: np.ndarray,
    alpha: np.ndarray,
    out_w: int,
    out_h: int,
) -> Tuple[np.ndarray, np.ndarray]:
    premul = rgb_lin * alpha[..., None]
    channels = []
    for c in range(3):
        im = Image.fromarray(np.clip(premul[..., c], 0.0, 1.0), mode="F").resize((out_w, out_h), Image.Resampling.LANCZOS)
        channels.append(np.asarray(im, dtype=np.float32))
    a_im = Image.fromarray(np.clip(alpha, 0.0, 1.0), mode="F").resize((out_w, out_h), Image.Resampling.LANCZOS)
    a_out = np.clip(np.asarray(a_im, dtype=np.float32), 0.0, 1.0)
    rgb_pm = np.stack(channels, axis=-1)
    rgb_out = np.where(a_out[..., None] > 1e-4, rgb_pm / np.maximum(a_out[..., None], 1e-4), 0.0)
    return np.clip(rgb_out, 0.0, 1.0), a_out


def dilate_rgb_edges(rgb_u8: np.ndarray, alpha_u8: np.ndarray, passes: int = 28) -> np.ndarray:
    rgb = rgb_u8.astype(np.float32)
    valid = (alpha_u8 >= 16).astype(np.float32)
    offsets = [(-1, 0), (1, 0), (0, -1), (0, 1), (-1, -1), (-1, 1), (1, -1), (1, 1)]
    h, w = valid.shape
    for _ in range(passes):
        need = valid < 0.5
        if not need.any():
            break
        sum_rgb = np.zeros_like(rgb)
        sum_w = np.zeros_like(valid)
        padded_rgb = np.pad(rgb * valid[..., None], ((1, 1), (1, 1), (0, 0)), mode="edge")
        padded_w = np.pad(valid, ((1, 1), (1, 1)), mode="edge")
        for dy, dx in offsets:
            wt = 1.0 if (dx == 0 or dy == 0) else 0.7071
            sum_rgb += padded_rgb[1 + dy:1 + dy + h, 1 + dx:1 + dx + w] * wt
            sum_w += padded_w[1 + dy:1 + dy + h, 1 + dx:1 + dx + w] * wt
        fill = need & (sum_w > 1e-4)
        if not fill.any():
            break
        rgb[fill] = sum_rgb[fill] / sum_w[fill, None]
        valid[fill] = 1.0

    still_empty = valid < 0.5
    if still_empty.any():
        opaque = alpha_u8 >= 128
        mean_col = rgb_u8[opaque].mean(axis=0) if opaque.any() else np.array([96, 128, 64], dtype=np.float32)
        rgb[still_empty] = mean_col
    return np.clip(np.round(rgb), 0, 255).astype(np.uint8)


def generate_one(cfg: SpeciesConfig, out_dir: Path, square: bool = False) -> dict:
    out_w = 512 if square else cfg.width
    out_h = 512 if square else cfg.height
    canvas = LinearCanvas(out_w * SUPERSAMPLE, out_h * SUPERSAMPLE, cfg.seed)
    BUILDERS[cfg.filename](canvas)

    rgb_norm = normalize_linear_canvas(canvas.rgb, canvas.alpha, canvas.is_twig, cfg.target_lin, cfg.sat_scale)
    rgb_lin_ds, a_ds = downsample_premultiplied(rgb_norm, canvas.alpha, out_w, out_h)

    rgb_u8 = np.clip(np.round(lin_to_srgb(rgb_lin_ds) * 255.0), 0, 255).astype(np.uint8)
    alpha_u8 = np.clip(np.round(a_ds * 255.0), 0, 255).astype(np.uint8)
    rgb_u8 = dilate_rgb_edges(rgb_u8, alpha_u8, passes=28)

    out_path = out_dir / cfg.filename
    Image.fromarray(np.dstack([rgb_u8, alpha_u8]), mode="RGBA").save(out_path, format="PNG", optimize=True)

    mask = alpha_u8 >= 128
    mean_srgb = (rgb_u8[mask].astype(np.float32) / 255.0).mean(axis=0)
    mean_lin = srgb_to_lin(rgb_u8[mask].astype(np.float32) / 255.0).mean(axis=0)
    max_srgb = float((rgb_u8[mask].astype(np.float32) / 255.0).max())
    tmask = alpha_u8 == 0
    trans_rgb = (rgb_u8[tmask].astype(np.float32) / 255.0).mean(axis=0) if tmask.any() else np.zeros(3)

    return {
        "file": cfg.filename,
        "dims": (out_w, out_h),
        "fill_pct": float(mask.mean() * 100.0),
        "mean_srgb": tuple(round(float(x), 3) for x in mean_srgb),
        "mean_lin": tuple(round(float(x), 3) for x in mean_lin),
        "max_srgb": round(max_srgb, 3),
        "trans_rgb": tuple(round(float(x), 2) for x in trans_rgb),
        "bytes": os.path.getsize(out_path),
    }


def main() -> None:
    parser = argparse.ArgumentParser(description="Generate botanical branchlet RGBA textures for Sion trees.")
    parser.add_argument("--out-dir", type=Path, default=DEFAULT_OUT_DIR)
    parser.add_argument("--square", action="store_true", help="Emit 512x512 square PNGs instead of matching current aspect ratios.")
    args = parser.parse_args()

    args.out_dir.mkdir(parents=True, exist_ok=True)
    for cfg in SPECIES:
        stats = generate_one(cfg, args.out_dir, square=args.square)
        print(
            f"{stats['file']:24s} dims={stats['dims']} fill={stats['fill_pct']:5.1f}% "
            f"mean_srgb={stats['mean_srgb']} mean_lin={stats['mean_lin']} "
            f"max_srgb={stats['max_srgb']:.3f} trans_rgb={stats['trans_rgb']} bytes={stats['bytes']}"
        )


if __name__ == "__main__":
    main()
