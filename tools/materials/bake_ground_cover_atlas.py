#!/usr/bin/env python3
"""
Deterministic botanical GroundCover atlas baker for RustToDust (Cut 19a-2).

Generates a 4x2 grid (1024x1024, each cell 256x512) of Valais alpine tussock
fans and branchlet woody shrubs under assets/materials/ground_cover/:
  - foliage_atlas_albedo.png : RGBA8 sRGB (alpha cutout + dilated RGB border)
  - foliage_atlas_normal.png : RGB8 tangent-space normal (+X right, +Y up/tip, +Z out)
  - foliage_atlas_ormt.png   : RGBA8 linear (R=AO, G=Roughness, B=WoodVsLeaf, A=Subsurface)
  - manifest.json            : Typed 8-layer metadata contract

Layer layout (col, row) with V=0 top (tips) and V=1 bottom (roots/stems):
  0 (0,0): Valais Meadow Tussock Fan A (fescue/oatgrass blades + seed panicles)
  1 (1,0): Valais Meadow Tussock Fan B (denser broad clump + dry culms)
  2 (2,0): Valais Rocky Steppe Bunchgrass A (stiff Festuca valesiaca needles)
  3 (3,0): Valais Rocky Steppe Bunchgrass B (dry Stipa / straw cushion)
  4 (0,1): Woody Cliff & Embankment Scrub A (forked bark twigs + scale-leaf sprays)
  5 (1,1): Woody Cliff & Embankment Scrub B (gnarled Juniperus/barberry scrub)
  6 (2,1): Woodland Understory Fern / Hazel Branchlet (serrated leaves + pinnae)
  7 (3,1): Clavau Terraced Grapevine Cane & Leaf Cluster (woody cane + 5-lobed leaves)
"""

from __future__ import annotations

import argparse
import json
import math
import os
from pathlib import Path
from typing import Sequence

import numpy as np
from PIL import Image

SHEET_W = 1024
SHEET_H = 1024
COLS = 4
ROWS = 2
TILE_W = SHEET_W // COLS   # 256
TILE_H = SHEET_H // ROWS   # 512
SUPERSAMPLE = 2            # Render each cell at 512x1024 then box-downsample
SS_W = TILE_W * SUPERSAMPLE
SS_H = TILE_H * SUPERSAMPLE

MAX_TOTAL_BYTES = 4 * 1024 * 1024  # 4 MiB disk budget

LAYERS = [
    {"index": 0, "col": 0, "row": 0, "slug": "meadow_tussock_a", "kind": "tussock", "description": "Valais meadow fescue/oatgrass tussock fan A"},
    {"index": 1, "col": 1, "row": 0, "slug": "meadow_tussock_b", "kind": "tussock", "description": "Valais meadow broad tussock fan B with dry culms"},
    {"index": 2, "col": 2, "row": 0, "slug": "steppe_bunchgrass_a", "kind": "tussock", "description": "Valais rocky steppe Festuca bunchgrass A"},
    {"index": 3, "col": 3, "row": 0, "slug": "steppe_bunchgrass_b", "kind": "tussock", "description": "Valais rocky steppe dry straw bunchgrass B"},
    {"index": 4, "col": 0, "row": 1, "slug": "woody_cliff_scrub_a", "kind": "shrub", "description": "Valais woody cliff & embankment scrub A (forked twigs + leaf clusters)"},
    {"index": 5, "col": 1, "row": 1, "slug": "woody_cliff_scrub_b", "kind": "shrub", "description": "Valais woody cliff & embankment scrub B (gnarled branchlets)"},
    {"index": 6, "col": 2, "row": 1, "slug": "woodland_fern_hazel", "kind": "shrub", "description": "Woodland understory fern & serrated hazel branchlet"},
    {"index": 7, "col": 3, "row": 1, "slug": "clavau_grapevine", "kind": "shrub", "description": "Clavau terraced grapevine woody cane & 5-lobed leaf cluster"},
]


class CellCanvas:
    """High-res supersampled painter canvas for one 256x512 botanical sprite."""

    def __init__(self, width: int = SS_W, height: int = SS_H) -> None:
        self.w = width
        self.h = height
        self.rgb = np.zeros((height, width, 3), dtype=np.float32)
        self.alpha = np.zeros((height, width), dtype=np.float32)
        self.normal = np.zeros((height, width, 3), dtype=np.float32)
        self.normal[..., 2] = 1.0
        # ORMT: R=AO, G=Roughness, B=WoodVsLeaf, A=Subsurface
        self.ormt = np.zeros((height, width, 4), dtype=np.float32)
        self.ormt[..., 0] = 0.75
        self.ormt[..., 1] = 0.68
        self.ormt[..., 2] = 1.0
        self.ormt[..., 3] = 0.60

    def _blend_region(
        self,
        y0: int,
        y1: int,
        x0: int,
        x1: int,
        cov: np.ndarray,
        rgb: np.ndarray,
        norm: np.ndarray,
        ormt: np.ndarray,
        shadow_under: float = 0.16,
    ) -> None:
        """Over-composites a primitive with soft anti-aliased edge and subtle contact AO onto existing background."""
        if y1 <= y0 or x1 <= x0:
            return
        cov = np.clip(cov, 0.0, 1.0)
        if not np.any(cov > 1e-4):
            return

        # Subtle darkening on underlying leaves/blades for 3D depth separation
        if shadow_under > 0.0:
            ao_slice = self.ormt[y0:y1, x0:x1, 0]
            ao_slice *= (1.0 - cov * shadow_under * self.alpha[y0:y1, x0:x1])

        dst_a = self.alpha[y0:y1, x0:x1]
        out_a = cov + dst_a * (1.0 - cov)
        safe_a = np.maximum(out_a, 1e-5)

        w_src = cov[..., None]
        w_dst = (dst_a * (1.0 - cov))[..., None]
        inv_a = (1.0 / safe_a)[..., None]

        # Premultiplied-style color blend, then un-premultiply so RGB stays crisp
        self.rgb[y0:y1, x0:x1] = (rgb * w_src + self.rgb[y0:y1, x0:x1] * w_dst) * inv_a
        blended_n = norm * w_src + self.normal[y0:y1, x0:x1] * w_dst
        n_len = np.maximum(np.linalg.norm(blended_n, axis=-1, keepdims=True), 1e-5)
        self.normal[y0:y1, x0:x1] = blended_n / n_len
        self.ormt[y0:y1, x0:x1] = (ormt * w_src + self.ormt[y0:y1, x0:x1] * w_dst) * inv_a
        self.alpha[y0:y1, x0:x1] = out_a

    def draw_cubic_ribbon(
        self,
        p0: tuple[float, float],
        p1: tuple[float, float],
        p2: tuple[float, float],
        p3: tuple[float, float],
        w_base: float,
        w_tip: float,
        col_base: tuple[float, float, float],
        col_tip: tuple[float, float, float],
        ao_base: float,
        ao_tip: float,
        rough: float,
        wood_vs_leaf: float,
        sss: float,
        midrib_strength: float = 0.38,
        vein_freq: float = 5.0,
        taper_power: float = 1.25,
        bulge: float = 0.12,
        is_bark: bool = False,
        rng: np.random.Generator | None = None,
    ) -> None:
        """Draws a high-precision curved tapered grass blade or woody stem with analytical midrib/bark normals."""
        samples = 72
        ts = np.linspace(0.0, 1.0, samples, dtype=np.float32)
        omt = 1.0 - ts
        sx = (omt**3) * p0[0] + 3 * (omt**2) * ts * p1[0] + 3 * omt * (ts**2) * p2[0] + (ts**3) * p3[0]
        sy = (omt**3) * p0[1] + 3 * (omt**2) * ts * p1[1] + 3 * omt * (ts**2) * p2[1] + (ts**3) * p3[1]

        # Compute bounding box padded by max half-width + AA margin
        max_hw = max(w_base, w_tip) * (1.0 + bulge) * 0.5 + 4.0
        x0 = max(0, int(math.floor(float(sx.min()) - max_hw)))
        x1 = min(self.w, int(math.ceil(float(sx.max()) + max_hw)) + 1)
        y0 = max(0, int(math.floor(float(sy.min()) - max_hw)))
        y1 = min(self.h, int(math.ceil(float(sy.max()) + max_hw)) + 1)
        if x1 <= x0 or y1 <= y0:
            return

        # Segment tangents
        dx = np.diff(sx)
        dy = np.diff(sy)
        seg_len2 = np.maximum(dx * dx + dy * dy, 1e-6)
        seg_len = np.sqrt(seg_len2)
        tx_seg = dx / seg_len
        ty_seg = dy / seg_len
        # Right-hand perpendicular in image coords (+x right, +y down -> right of upward-going tangent (-ty, tx))
        rx_seg = -ty_seg
        ry_seg = tx_seg

        gx = np.arange(x0, x1, dtype=np.float32)[None, :]
        gy = np.arange(y0, y1, dtype=np.float32)[:, None]

        # Find nearest point on polyline (vectorized over bounding box in chunks if large)
        h_box, w_box = y1 - y0, x1 - x0
        best_d2 = np.full((h_box, w_box), 1e12, dtype=np.float32)
        best_t = np.zeros((h_box, w_box), dtype=np.float32)
        best_u_signed = np.zeros((h_box, w_box), dtype=np.float32)
        best_rx = np.zeros((h_box, w_box), dtype=np.float32)
        best_ry = np.zeros((h_box, w_box), dtype=np.float32)

        for i in range(samples - 1):
            ax, ay = sx[i], sy[i]
            vx = gx - ax
            vy = gy - ay
            proj = np.clip((vx * dx[i] + vy * dy[i]) / seg_len2[i], 0.0, 1.0)
            cx = ax + proj * dx[i]
            cy = ay + proj * dy[i]
            px = gx - cx
            py = gy - cy
            d2 = px * px + py * py
            closer = d2 < best_d2
            if np.any(closer):
                best_d2 = np.where(closer, d2, best_d2)
                t_val = ts[i] + proj * (ts[i + 1] - ts[i])
                best_t = np.where(closer, t_val, best_t)
                signed = px * rx_seg[i] + py * ry_seg[i]
                best_u_signed = np.where(closer, signed, best_u_signed)
                best_rx = np.where(closer, rx_seg[i], best_rx)
                best_ry = np.where(closer, ry_seg[i], best_ry)

        dist = np.sqrt(best_d2)
        # Taper profile: smooth gentle bulge near lower third, razor taper to tip
        t_clamped = np.clip(best_t, 0.0, 1.0)
        if is_bark:
            half_w = 0.5 * (w_base * (1.0 - t_clamped) ** 0.75 + w_tip * (t_clamped ** 0.75))
            # Subtle organic knotty bark wobble
            half_w *= (1.0 + 0.08 * np.sin(t_clamped * 23.0))
        else:
            taper = np.power(np.maximum(1.0 - np.power(t_clamped, taper_power), 0.0), 0.78)
            swelling = 1.0 + bulge * np.sin(np.minimum(t_clamped * 2.2, 1.0) * math.pi)
            half_w = 0.5 * (w_tip + (w_base - w_tip) * taper) * swelling

        # Anti-aliased coverage (1.25 px smooth edge at 2x SS)
        aa = 1.25
        cov = np.clip((half_w - dist) / aa + 0.5, 0.0, 1.0)
        # Clean rounded-off tip cap at t==1
        cov *= np.where(t_clamped >= 0.999, np.clip((half_w * 0.65 - dist) / aa + 0.5, 0.0, 1.0), 1.0)
        if not np.any(cov > 1e-4):
            return

        u_norm = np.clip(best_u_signed / np.maximum(half_w, 0.5), -1.0, 1.0)

        # Shading & color along blade/stem
        c0 = np.array(col_base, dtype=np.float32)
        c1 = np.array(col_tip, dtype=np.float32)
        rgb = c0[None, None, :] * (1.0 - t_clamped[..., None]) + c1[None, None, :] * t_clamped[..., None]

        if is_bark:
            # Cylindrical bark normal + longitudinal bark ridge noise
            grain = np.sin(u_norm * 9.0 + t_clamped * 34.0) * 0.5 + np.sin(u_norm * 19.0 - t_clamped * 57.0) * 0.3
            rgb *= (1.0 - 0.24 * (u_norm * u_norm) + 0.06 * grain)[..., None]
            n_across = u_norm * 0.76 + grain * 0.08
            n_along = 0.05 * np.cos(t_clamped * 31.0)
        else:
            # Grass blade V-fold midrib + fine parallel chlorophyll veins
            vein = np.sin(u_norm * math.pi * vein_freq) * 0.035
            midrib_hi = np.exp(-((u_norm * 4.5) ** 2)) * 0.08
            edge_darken = 1.0 - 0.10 * (u_norm * u_norm)
            rgb *= np.clip(edge_darken + vein + midrib_hi, 0.75, 1.18)[..., None]
            # V-fold midrib normal across width (+right along best_rx, -best_ry in +Y-up tangent space)
            vfold = np.tanh(u_norm * 3.5) * midrib_strength + u_norm * 0.22 + vein * 1.4
            n_across = vfold
            # Gentle upward/forward arch tilt toward tip
            n_along = 0.16 * (1.0 - 1.5 * t_clamped)

        # Convert (n_across, n_along) in image-aligned tangent frame to (+X right, +Y up, +Z out)
        # Image-right vector is (best_rx, best_ry) where +Y_image is DOWN -> +Y_up is (-best_ry)
        # Along-tip vector is (-best_ry, best_rx) wait: tangent = (tx, ty) = (best_ry, -best_rx)
        tx = best_ry
        ty = -best_rx
        nx = n_across * best_rx + n_along * tx
        ny_img = n_across * best_ry + n_along * ty
        ny_up = -ny_img
        nz = np.sqrt(np.maximum(0.22, 1.0 - np.clip(nx * nx + ny_up * ny_up, 0.0, 0.88)))
        norm = np.stack([nx, ny_up, nz], axis=-1)
        norm /= np.maximum(np.linalg.norm(norm, axis=-1, keepdims=True), 1e-5)

        ao = ao_base * (1.0 - t_clamped) + ao_tip * t_clamped
        if not is_bark:
            ao *= (1.0 - 0.08 * np.abs(u_norm))
        else:
            ao *= (1.0 - 0.20 * (u_norm * u_norm))
        rough_arr = np.full_like(ao, rough)
        wvl_arr = np.full_like(ao, wood_vs_leaf)
        sss_arr = np.full_like(ao, sss * (0.45 + 0.55 * t_clamped) if not is_bark else 0.0)
        ormt = np.stack([np.clip(ao, 0.15, 1.0), rough_arr, wvl_arr, np.clip(sss_arr, 0.0, 1.0)], axis=-1)

        self._blend_region(y0, y1, x0, x1, cov, np.clip(rgb, 0.0, 1.0), norm, ormt, shadow_under=0.14)

    def draw_leaf(
        self,
        cx: float,
        cy: float,
        angle_rad: float,
        length: float,
        width: float,
        col_base: tuple[float, float, float],
        col_tip: tuple[float, float, float],
        ao: float,
        rough: float = 0.58,
        sss: float = 0.72,
        serration: float = 0.0,
        lobes: int = 0,
        tilt_z: float = 0.0,
    ) -> None:
        """Draws a botanical leaf (elliptical, serrated hazel, or 5-lobed grapevine) with vein normals."""
        pad = max(length, width) * 1.15 + 4.0
        x0 = max(0, int(math.floor(cx - pad)))
        x1 = min(self.w, int(math.ceil(cx + pad)) + 1)
        y0 = max(0, int(math.floor(cy - pad)))
        y1 = min(self.h, int(math.ceil(cy + pad)) + 1)
        if x1 <= x0 or y1 <= y0:
            return

        gx = np.arange(x0, x1, dtype=np.float32)[None, :] - cx
        gy = np.arange(y0, y1, dtype=np.float32)[:, None] - cy

        # Local frame: +u along leaf axis (angle_rad), +v across leaf
        ca = math.cos(angle_rad)
        sa = math.sin(angle_rad)
        lu = gx * ca + gy * sa          # 0 at petiole base, +length at tip (or centered for palmate)
        lv = -gx * sa + gy * ca

        if lobes >= 5:
            # 5-lobed sharp-pointed palmate grapevine leaf (Vitis vinifera)
            uc = lu - length * 0.44
            r = np.sqrt(uc * uc + lv * lv)
            theta = np.arctan2(lv, uc)  # 0 toward terminal lobe, +/-pi toward petiole sinus
            # Sharp triangular palmate lobes at 0, +/-0.92 rad, +/-1.78 rad with distinct sinuses
            lobe_env = (
                0.56
                + 0.44 * np.exp(-((theta / 0.34) ** 2))
                + 0.36 * np.exp(-(((np.abs(theta) - 0.92) / 0.30) ** 2))
                + 0.24 * np.exp(-(((np.abs(theta) - 1.78) / 0.28) ** 2))
                - 0.48 * np.exp(-(((math.pi - np.abs(theta)) / 0.42) ** 2))
            )
            teeth = 1.0 + 0.065 * np.sin(theta * 21.0) * (1.0 - np.exp(-(((math.pi - np.abs(theta)) / 0.55) ** 2)))
            rad_limit = (length * 0.54) * lobe_env * teeth
            sdf = rad_limit - r
            cov = np.clip(sdf / 1.3 + 0.5, 0.0, 1.0)
            if not np.any(cov > 1e-4):
                return
            t_along = np.clip(r / np.maximum(rad_limit, 1.0), 0.0, 1.0)
            # Radial palmate veins along the 5 lobe axes
            v0 = np.exp(-((np.abs(theta) * 9.0) ** 2))
            v1 = np.exp(-((np.abs(np.abs(theta) - 0.96) * 9.0) ** 2))
            v2 = np.exp(-((np.abs(np.abs(theta) - 1.88) * 9.0) ** 2))
            vein_mask = np.maximum(v0, np.maximum(v1, v2)) * (1.0 - 0.5 * t_along)
            n_u = (uc / np.maximum(r, 2.0)) * 0.32 * t_along + tilt_z * 0.2
            n_v = (lv / np.maximum(r, 2.0)) * 0.32 * t_along
        else:
            # Pointed ovate / elliptical / serrated leaf from lu in [0, length]
            t_along = np.clip(lu / max(length, 1.0), 0.0, 1.0)
            # Ovate width profile: wider at 38% length, pointed apex
            profile = np.sin(np.power(t_along, 0.78) * math.pi)
            if serration > 0.0:
                teeth = 1.0 + serration * np.sin(t_along * 26.0) * np.sin(t_along * math.pi)
                profile = profile * teeth
            half_w = 0.5 * width * profile
            inside_len = (lu >= -1.0) & (lu <= length + 1.0)
            sdf_w = half_w - np.abs(lv)
            sdf_l = np.minimum(lu, length - lu)
            sdf = np.minimum(sdf_w, sdf_l * 1.4)
            cov = np.where(inside_len, np.clip(sdf / 1.2 + 0.5, 0.0, 1.0), 0.0)
            if not np.any(cov > 1e-4):
                return
            u_lat = np.clip(lv / np.maximum(half_w, 0.5), -1.0, 1.0)
            # Pinnate central midrib + angled lateral veins
            midrib = np.exp(-((u_lat * 5.0) ** 2)) * (1.0 - 0.4 * t_along)
            lat_vein = np.power(0.5 + 0.5 * np.sin((t_along * 18.0 - np.abs(u_lat) * 4.5) * math.pi), 6.0) * 0.45
            vein_mask = np.maximum(midrib, lat_vein)
            n_u = (0.28 * (0.45 - t_along)) + tilt_z * 0.25
            n_v = np.tanh(u_lat * 2.8) * 0.38 + (lat_vein - 0.2) * np.sign(u_lat) * 0.12

        c0 = np.array(col_base, dtype=np.float32)
        c1 = np.array(col_tip, dtype=np.float32)
        rgb = c0[None, None, :] * (1.0 - t_along[..., None]) + c1[None, None, :] * t_along[..., None]
        # Brighter pale veins + slight margin warmth
        rgb = np.clip(rgb * (0.94 + 0.14 * vein_mask[..., None]), 0.0, 1.0)

        nx = n_u * ca - n_v * sa
        ny_img = n_u * sa + n_v * ca
        ny_up = -ny_img
        nz = np.sqrt(np.maximum(0.28, 1.0 - np.clip(nx * nx + ny_up * ny_up, 0.0, 0.85)))
        norm = np.stack([nx, ny_up, nz], axis=-1)
        norm /= np.maximum(np.linalg.norm(norm, axis=-1, keepdims=True), 1e-5)

        ao_arr = np.full(cov.shape, ao, dtype=np.float32) * (0.92 + 0.08 * t_along)
        rough_arr = np.full(cov.shape, rough, dtype=np.float32)
        wvl_arr = np.ones(cov.shape, dtype=np.float32)
        sss_arr = np.clip(np.full(cov.shape, sss, dtype=np.float32) * (0.80 + 0.20 * t_along - 0.25 * vein_mask), 0.15, 1.0)
        ormt = np.stack([np.clip(ao_arr, 0.2, 1.0), rough_arr, wvl_arr, sss_arr], axis=-1)

        self._blend_region(y0, y1, x0, x1, cov, rgb, norm, ormt, shadow_under=0.18)

    def draw_seed_panicle(
        self,
        tip_x: float,
        tip_y: float,
        dir_x: float,
        dir_y: float,
        length: float,
        rng: np.random.Generator,
    ) -> None:
        """Draws a delicate nodding oatgrass / fescue seed panicle at the tip of a dry culm."""
        angle = math.atan2(dir_y, dir_x)
        # Main rachis stalk
        ex = tip_x + dir_x * length
        ey = tip_y + dir_y * length
        self.draw_cubic_ribbon(
            (tip_x, tip_y),
            (tip_x + dir_x * length * 0.4, tip_y + dir_y * length * 0.35),
            (tip_x + dir_x * length * 0.75, tip_y + dir_y * length * 0.72 + 8.0),
            (ex, ey + 14.0),
            w_base=3.0,
            w_tip=1.4,
            col_base=(0.76, 0.69, 0.42),
            col_tip=(0.88, 0.80, 0.52),
            ao_base=0.86,
            ao_tip=0.98,
            rough=0.78,
            wood_vs_leaf=0.58,
            sss=0.68,
            midrib_strength=0.18,
            rng=rng,
        )
        # Nodding spikelets on both sides
        for k in range(7):
            frac = 0.18 + k * 0.12
            bx = tip_x + dir_x * length * frac
            by = tip_y + dir_y * length * frac + 12.0 * (frac * frac)
            for side in (-1.0, 1.0):
                sp_ang = angle + side * rng.uniform(0.32, 0.68) + 0.18
                sp_len = rng.uniform(14.0, 24.0) * (1.1 - 0.45 * frac)
                sp_w = rng.uniform(4.5, 6.8)
                self.draw_leaf(
                    bx,
                    by,
                    sp_ang,
                    sp_len,
                    sp_w,
                    col_base=(0.80, 0.72, 0.44),
                    col_tip=(0.92, 0.84, 0.56),
                    ao=0.90,
                    rough=0.80,
                    sss=0.70,
                )


def dilate_cell(rgb: np.ndarray, alpha: np.ndarray, normal: np.ndarray, ormt: np.ndarray, iterations: int = 24) -> None:
    """In-place 8-neighbor edge dilation into alpha==0 pixels so mipmaps & bilinear filtering never pull black halos."""
    valid = alpha > 0.04
    for _ in range(iterations):
        if np.all(valid):
            break
        # Sum valid 8-neighbors
        v_f = valid.astype(np.float32)
        acc_w = np.zeros_like(v_f)
        acc_rgb = np.zeros_like(rgb)
        acc_n = np.zeros_like(normal)
        acc_o = np.zeros_like(ormt)

        for dy in (-1, 0, 1):
            for dx in (-1, 0, 1):
                if dx == 0 and dy == 0:
                    continue
                sy0, sy1 = max(0, -dy), rgb.shape[0] - max(0, dy)
                sx0, sx1 = max(0, -dx), rgb.shape[1] - max(0, dx)
                ty0, ty1 = max(0, dy), rgb.shape[0] - max(0, -dy)
                tx0, tx1 = max(0, dx), rgb.shape[1] - max(0, -dx)
                w_nb = v_f[sy0:sy1, sx0:sx1]
                acc_w[ty0:ty1, tx0:tx1] += w_nb
                acc_rgb[ty0:ty1, tx0:tx1] += rgb[sy0:sy1, sx0:sx1] * w_nb[..., None]
                acc_n[ty0:ty1, tx0:tx1] += normal[sy0:sy1, sx0:sx1] * w_nb[..., None]
                acc_o[ty0:ty1, tx0:tx1] += ormt[sy0:sy1, sx0:sx1] * w_nb[..., None]

        fill = (~valid) & (acc_w > 0.5)
        if not np.any(fill):
            break
        inv_w = 1.0 / np.maximum(acc_w[fill], 1.0)
        rgb[fill] = acc_rgb[fill] * inv_w[:, None]
        n_new = acc_n[fill] * inv_w[:, None]
        n_len = np.maximum(np.linalg.norm(n_new, axis=-1, keepdims=True), 1e-5)
        normal[fill] = n_new / n_len
        ormt[fill] = acc_o[fill] * inv_w[:, None]
        valid[fill] = True


def downsample_cell(canvas: CellCanvas) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """2x2 alpha-weighted downsample from 512x1024 to 256x512 + border dilation."""
    s = SUPERSAMPLE
    h2, w2 = TILE_H, TILE_W
    a = canvas.alpha.reshape(h2, s, w2, s)
    a_out = a.mean(axis=(1, 3))

    w = a[..., None]
    w_sum = np.maximum(w.sum(axis=(1, 3)), 1e-5)

    rgb_out = (canvas.rgb.reshape(h2, s, w2, s, 3) * w).sum(axis=(1, 3)) / w_sum
    n_out = (canvas.normal.reshape(h2, s, w2, s, 3) * w).sum(axis=(1, 3)) / w_sum
    n_len = np.maximum(np.linalg.norm(n_out, axis=-1, keepdims=True), 1e-5)
    n_out = n_out / n_len
    ormt_out = (canvas.ormt.reshape(h2, s, w2, s, 4) * w).sum(axis=(1, 3)) / w_sum

    # Default neutral normal on completely empty pixels before dilation
    empty = a_out <= 0.04
    n_out[empty] = np.array([0.0, 0.0, 1.0], dtype=np.float32)

    dilate_cell(rgb_out, a_out, n_out, ormt_out, iterations=28)
    return rgb_out, a_out, n_out, ormt_out


def paint_meadow_tussock(seed: int, variant: int) -> CellCanvas:
    """Layers 0 & 1: Valais meadow fescue/oatgrass tussock fan (12-14 blades + basal crown + seed panicles)."""
    rng = np.random.default_rng(seed)
    c = CellCanvas()

    # Dense basal sheath & short background crown blades first (lower AO)
    n_back = 10 if variant == 0 else 12
    for i in range(n_back):
        frac = (i + 0.5) / n_back
        bx = SS_W * (0.18 + 0.64 * frac) + rng.uniform(-16.0, 16.0)
        lean = (frac - 0.5) * rng.uniform(190.0, 310.0) + rng.uniform(-35.0, 35.0)
        h_blade = rng.uniform(0.42, 0.72) * SS_H
        w_base = rng.uniform(18.0, 28.0) if variant == 1 else rng.uniform(15.0, 24.0)
        is_dry = rng.random() < (0.22 if variant == 0 else 0.30)
        if is_dry:
            c_base = (0.48, 0.42, 0.24)
            c_tip = (0.80, 0.71, 0.41)
            wvl = 0.56
            rough = 0.78
        else:
            c_base = (0.26, 0.40, 0.16)
            c_tip = (0.50, 0.68, 0.28)
            wvl = 1.0
            rough = 0.62

        y_base = SS_H + 6.0
        y_top = SS_H - h_blade
        p0 = (bx, y_base)
        p1 = (bx + lean * 0.24, y_base - h_blade * 0.46)
        p2 = (bx + lean * 0.72, y_base - h_blade * 0.96)
        p3 = (np.clip(bx + lean, 28.0, SS_W - 28.0), y_top + abs(lean) * 0.34)
        c.draw_cubic_ribbon(
            p0, p1, p2, p3,
            w_base=w_base,
            w_tip=2.4,
            col_base=c_base,
            col_tip=c_tip,
            ao_base=0.40,
            ao_tip=0.84,
            rough=rough,
            wood_vs_leaf=wvl,
            sss=0.68,
            midrib_strength=0.38,
            rng=rng,
        )

    # 2-3 tall slender culms with nodding seed panicles
    n_culms = 3 if variant == 0 else 2
    for i in range(n_culms):
        bx = SS_W * (0.34 + 0.32 * (i / max(1, n_culms - 1))) + rng.uniform(-22.0, 22.0)
        lean = rng.uniform(-125.0, 125.0)
        h_culm = rng.uniform(0.76, 0.88) * SS_H
        p0 = (bx, SS_H + 4.0)
        p1 = (bx + lean * 0.18, SS_H - h_culm * 0.40)
        p2 = (bx + lean * 0.58, SS_H - h_culm * 0.78)
        p3 = (np.clip(bx + lean, 48.0, SS_W - 48.0), SS_H - h_culm)
        c.draw_cubic_ribbon(
            p0, p1, p2, p3,
            w_base=7.5,
            w_tip=2.6,
            col_base=(0.44, 0.50, 0.24),
            col_tip=(0.76, 0.70, 0.40),
            ao_base=0.52,
            ao_tip=0.96,
            rough=0.74,
            wood_vs_leaf=0.65,
            sss=0.78,
            midrib_strength=0.20,
            rng=rng,
        )
        dx = p3[0] - p2[0]
        dy = p3[1] - p2[1]
        dlen = max(1e-4, math.hypot(dx, dy))
        c.draw_seed_panicle(p3[0], p3[1], dx / dlen, dy / dlen, rng.uniform(70.0, 96.0), rng)

    # Primary foreground arched overlapping fescue blades (brightest AO & crisp midribs)
    n_front = 12 if variant == 0 else 13
    for i in range(n_front):
        frac = (i + 0.5) / n_front
        bx = SS_W * (0.14 + 0.72 * frac) + rng.uniform(-14.0, 14.0)
        # Outward fountain fan + natural droop at tips
        fan = (frac - 0.5) * 2.0
        lean = fan * rng.uniform(155.0, 235.0) + rng.uniform(-28.0, 28.0)
        h_blade = rng.uniform(0.56, 0.88) * SS_H * (1.0 - 0.18 * abs(fan))
        w_base = rng.uniform(17.0, 26.0) if variant == 0 else rng.uniform(20.0, 30.0)
        is_dry = rng.random() < (0.16 if variant == 0 else 0.24)
        if is_dry:
            c_base = (0.54, 0.47, 0.26)
            c_tip = (0.86, 0.76, 0.45)
            wvl = 0.58
            rough = 0.76
            sss = 0.72
        else:
            shade = rng.uniform(0.88, 1.12)
            c_base = (0.30 * shade, 0.46 * shade, 0.17 * shade)
            c_tip = (0.58 * shade, 0.77 * shade, 0.30 * shade)
            wvl = 1.0
            rough = 0.56
            sss = 0.88

        droop = abs(lean) * rng.uniform(0.28, 0.46)
        p0 = (bx, SS_H + 6.0)
        p1 = (bx + lean * 0.22, SS_H - h_blade * 0.48)
        p2 = (bx + lean * 0.70, SS_H - h_blade * 1.02)
        p3 = (np.clip(bx + lean, 26.0, SS_W - 26.0), SS_H - h_blade + droop)
        c.draw_cubic_ribbon(
            p0, p1, p2, p3,
            w_base=w_base,
            w_tip=2.0,
            col_base=c_base,
            col_tip=c_tip,
            ao_base=0.48,
            ao_tip=0.98,
            rough=rough,
            wood_vs_leaf=wvl,
            sss=sss,
            midrib_strength=0.42,
            rng=rng,
        )

    # Short foreground basal tuft tips to anchor root crown solidly
    for i in range(7):
        bx = SS_W * (0.20 + 0.60 * (i / 6.0)) + rng.uniform(-16.0, 16.0)
        lean = (i - 3) * rng.uniform(22.0, 42.0)
        h_s = rng.uniform(0.18, 0.34) * SS_H
        c.draw_cubic_ribbon(
            (bx, SS_H + 4.0),
            (bx + lean * 0.3, SS_H - h_s * 0.5),
            (bx + lean * 0.7, SS_H - h_s * 0.88),
            (np.clip(bx + lean, 16.0, SS_W - 16.0), SS_H - h_s),
            w_base=rng.uniform(14.0, 22.0),
            w_tip=2.4,
            col_base=(0.24, 0.34, 0.14),
            col_tip=(0.48, 0.62, 0.26),
            ao_base=0.38,
            ao_tip=0.78,
            rough=0.64,
            wood_vs_leaf=0.92,
            sss=0.62,
            rng=rng,
        )
    return c


def paint_steppe_bunchgrass(seed: int, variant: int) -> CellCanvas:
    """Layers 2 & 3: Valais rocky steppe Festuca valesiaca / Stipa spiky bunchgrass cushion."""
    rng = np.random.default_rng(seed)
    c = CellCanvas()

    # Compact woody/thatch root-crown mass at very bottom (ORM.b low = dry woody thatch)
    for i in range(9):
        bx = SS_W * (0.22 + 0.56 * (i / 8.0)) + rng.uniform(-14.0, 14.0)
        lean = (i - 4) * rng.uniform(24.0, 40.0)
        h_t = rng.uniform(0.14, 0.24) * SS_H
        c.draw_cubic_ribbon(
            (bx, SS_H + 6.0),
            (bx + lean * 0.3, SS_H - h_t * 0.45),
            (bx + lean * 0.7, SS_H - h_t * 0.80),
            (np.clip(bx + lean, 20.0, SS_W - 20.0), SS_H - h_t),
            w_base=rng.uniform(16.0, 24.0),
            w_tip=4.0,
            col_base=(0.36, 0.31, 0.21),
            col_tip=(0.56, 0.49, 0.32),
            ao_base=0.34,
            ao_tip=0.66,
            rough=0.86,
            wood_vs_leaf=0.25,
            sss=0.18,
            is_bark=True,
            rng=rng,
        )

    # 18-22 stiff narrow needle-blades fanning in a spiky xerophytic cushion
    n_blades = 18 if variant == 0 else 21
    dry_ratio = 0.40 if variant == 0 else 0.58
    for i in range(n_blades):
        frac = (i + 0.5) / n_blades
        fan = (frac - 0.5) * 2.0
        bx = SS_W * (0.18 + 0.64 * frac) + rng.uniform(-14.0, 14.0)
        lean = fan * rng.uniform(165.0, 245.0) + rng.uniform(-22.0, 22.0)
        h_blade = rng.uniform(0.45, 0.84) * SS_H * (1.0 - 0.22 * abs(fan))
        w_base = rng.uniform(9.5, 16.0)
        is_dry = rng.random() < dry_ratio
        if is_dry:
            c_base = (0.56, 0.48, 0.28)
            c_tip = (0.89, 0.79, 0.48)
            wvl = 0.52
            rough = 0.80
            sss = 0.64
        else:
            shade = rng.uniform(0.88, 1.10)
            c_base = (0.36 * shade, 0.46 * shade, 0.24 * shade)
            c_tip = (0.62 * shade, 0.72 * shade, 0.38 * shade)
            wvl = 0.95
            rough = 0.66
            sss = 0.74

        # Arching spiky steppe cushion (wider radial fan + subtle droop)
        droop = abs(lean) * rng.uniform(0.22, 0.38)
        p0 = (bx, SS_H + 5.0)
        p1 = (bx + lean * 0.26, SS_H - h_blade * 0.46)
        p2 = (bx + lean * 0.72, SS_H - h_blade * 0.94)
        p3 = (np.clip(bx + lean, 26.0, SS_W - 26.0), SS_H - h_blade + droop)
        c.draw_cubic_ribbon(
            p0, p1, p2, p3,
            w_base=w_base,
            w_tip=1.8,
            col_base=c_base,
            col_tip=c_tip,
            ao_base=0.44 if i < n_blades // 2 else 0.52,
            ao_tip=0.95,
            rough=rough,
            wood_vs_leaf=wvl,
            sss=sss,
            midrib_strength=0.35,
            vein_freq=4.0,
            rng=rng,
        )

    # 2 fine golden Stipa / steppe seed stalks
    for s_i in range(2):
        bx = SS_W * (0.38 + 0.24 * s_i) + rng.uniform(-18.0, 18.0)
        lean = rng.uniform(-95.0, 95.0)
        h_s = rng.uniform(0.78, 0.90) * SS_H
        p2 = (bx + lean * 0.65, SS_H - h_s * 0.82)
        p3 = (np.clip(bx + lean, 48.0, SS_W - 48.0), SS_H - h_s)
        c.draw_cubic_ribbon(
            (bx, SS_H + 4.0),
            (bx + lean * 0.22, SS_H - h_s * 0.42),
            p2,
            p3,
            w_base=6.0,
            w_tip=2.2,
            col_base=(0.56, 0.50, 0.29),
            col_tip=(0.86, 0.78, 0.48),
            ao_base=0.56,
            ao_tip=0.96,
            rough=0.80,
            wood_vs_leaf=0.55,
            sss=0.68,
            rng=rng,
        )
        dx, dy = p3[0] - p2[0], p3[1] - p2[1]
        dlen = max(1e-4, math.hypot(dx, dy))
        c.draw_seed_panicle(p3[0], p3[1], dx / dlen, dy / dlen, rng.uniform(62.0, 84.0), rng)
    return c


def paint_woody_scrub(seed: int, variant: int) -> CellCanvas:
    """Layers 4 & 5: Forked dark-barked woody Valais cliff & embankment scrub with open branchlet leaf clusters."""
    rng = np.random.default_rng(seed)
    c = CellCanvas()

    # Collect branchlet tips & nodes so we can paint back leaves -> woody skeleton -> front leaves!
    twigs: list[tuple[tuple[float, float], tuple[float, float], tuple[float, float], tuple[float, float], float, float]] = []
    leaf_clusters: list[tuple[float, float, float, float, int]] = []  # (x, y, angle, scale, depth_layer)

    root_x = SS_W * (0.50 if variant == 0 else 0.47)
    root_y = SS_H + 8.0

    # 3 primary gnarled woody trunks diverging from root stock
    trunk_specs = (
        [(-0.55, 0.58, 22.0), (0.04, 0.78, 25.0), (0.56, 0.56, 20.0)]
        if variant == 0
        else [(-0.62, 0.52, 24.0), (-0.08, 0.74, 24.0), (0.48, 0.64, 22.0)]
    )

    for ti, (dir_bias, height_frac, base_w) in enumerate(trunk_specs):
        bx = root_x + (ti - 1) * rng.uniform(16.0, 26.0)
        ex = np.clip(bx + dir_bias * SS_W * 0.46 + rng.uniform(-20.0, 20.0), 68.0, SS_W - 68.0)
        ey = SS_H * (1.0 - height_frac) + rng.uniform(-18.0, 18.0)
        c1 = (bx + (ex - bx) * 0.25 + rng.uniform(-24.0, 24.0), root_y - (root_y - ey) * 0.35)
        c2 = (bx + (ex - bx) * 0.72 + rng.uniform(-26.0, 26.0), root_y - (root_y - ey) * 0.72)
        twigs.append(((bx, root_y), c1, c2, (ex, ey), base_w, 6.5))

        # Secondary & tertiary forks along each main trunk
        for fi, t_fork in enumerate([0.36, 0.58, 0.78, 0.96]):
            omt = 1.0 - t_fork
            fx = (omt**3) * bx + 3 * (omt**2) * t_fork * c1[0] + 3 * omt * (t_fork**2) * c2[0] + (t_fork**3) * ex
            fy = (omt**3) * root_y + 3 * (omt**2) * t_fork * c1[1] + 3 * omt * (t_fork**2) * c2[1] + (t_fork**3) * ey
            for side in (-1.0, 1.0):
                if fi == 0 and side * dir_bias < 0 and rng.random() < 0.45:
                    continue
                b_ang = -math.pi * 0.5 + dir_bias * 0.55 + side * rng.uniform(0.32, 0.92)
                b_len = rng.uniform(90.0, 155.0) * (1.15 - 0.35 * t_fork)
                bx2 = np.clip(fx + math.cos(b_ang) * b_len, 42.0, SS_W - 42.0)
                by2 = np.clip(fy + math.sin(b_ang) * b_len, 52.0, SS_H - 95.0)
                bc1 = (fx + (bx2 - fx) * 0.4 + rng.uniform(-14.0, 14.0), fy + (by2 - fy) * 0.35)
                bc2 = (fx + (bx2 - fx) * 0.75 + rng.uniform(-14.0, 14.0), fy + (by2 - fy) * 0.78)
                twigs.append(((fx, fy), bc1, bc2, (bx2, by2), max(5.0, base_w * (0.48 - 0.14 * t_fork)), 2.8))

                # Place leaf sprays at midpoint and tip of secondary branchlets (leaving lower trunk bare bark!)
                leaf_clusters.append((bx2, by2, b_ang, rng.uniform(0.85, 1.25), 1))
                leaf_clusters.append(((fx + bx2) * 0.52, (fy + by2) * 0.52, b_ang + side * 0.25, rng.uniform(0.68, 1.02), 0))

                # Tertiary fork near outer crown
                if rng.random() < 0.65:
                    t_ang = b_ang + side * rng.uniform(0.25, 0.58)
                    t_len = rng.uniform(46.0, 82.0)
                    tx2 = np.clip(bx2 + math.cos(t_ang) * t_len, 36.0, SS_W - 36.0)
                    ty2 = np.clip(by2 + math.sin(t_ang) * t_len, 38.0, SS_H - 110.0)
                    twigs.append(((bx2, by2), ((bx2 + tx2) * 0.5, (by2 + ty2) * 0.5), (tx2, ty2), (tx2, ty2), 3.6, 1.8))
                    leaf_clusters.append((tx2, ty2, t_ang, rng.uniform(0.75, 1.10), 1))

    def paint_cluster(lx: float, ly: float, ang: float, sc: float, front: bool) -> None:
        n_leaves = int(rng.integers(9, 15))
        for _ in range(n_leaves):
            ox = lx + rng.normal(0.0, 26.0 * sc)
            oy = ly + rng.normal(0.0, 22.0 * sc)
            if ox < 20 or ox > SS_W - 20 or oy < 22 or oy > SS_H - 42:
                continue
            la = ang + rng.uniform(-1.35, 1.35)
            llen = rng.uniform(24.0, 44.0) * sc
            lw = rng.uniform(10.5, 19.0) * sc
            shade = rng.uniform(0.82, 1.12) * (1.0 if front else 0.78)
            warm = rng.uniform(0.0, 0.14)
            c.draw_leaf(
                ox,
                oy,
                la,
                llen,
                lw,
                col_base=(0.28 * shade + warm * 0.35, 0.42 * shade + warm * 0.15, 0.21 * shade),
                col_tip=(0.48 * shade + warm * 0.45, 0.66 * shade + warm * 0.18, 0.29 * shade),
                ao=rng.uniform(0.74, 0.96) if front else rng.uniform(0.46, 0.66),
                rough=0.60,
                sss=0.66,
                tilt_z=rng.uniform(-0.35, 0.35),
            )

    # 1. Back shadow foliage sprays
    for lx, ly, ang, sc, depth in leaf_clusters:
        if depth == 0:
            paint_cluster(lx, ly, ang, sc, front=False)

    # 2. Dark barked woody stems & forks (ORM.b = 0.0 wood, ORM.a = 0.0 zero SSS!)
    for p0, p1, p2, p3, wb, wt in twigs:
        bark_var = rng.uniform(0.88, 1.12)
        c.draw_cubic_ribbon(
            p0, p1, p2, p3,
            w_base=wb,
            w_tip=wt,
            col_base=(0.30 * bark_var, 0.24 * bark_var, 0.19 * bark_var),
            col_tip=(0.44 * bark_var, 0.37 * bark_var, 0.30 * bark_var),
            ao_base=0.42,
            ao_tip=0.78,
            rough=0.90,
            wood_vs_leaf=0.0,
            sss=0.0,
            is_bark=True,
            rng=rng,
        )

    # 3. Foreground crisp foliage clusters (leaving interior woody forks clearly exposed!)
    for lx, ly, ang, sc, depth in leaf_clusters:
        if depth == 1:
            paint_cluster(lx, ly, ang, sc, front=True)

    return c


def paint_woodland_fern_hazel(seed: int) -> CellCanvas:
    """Layer 6: Woodland understory arched ferns & multi-stemmed hazel/bramble shrub."""
    rng = np.random.default_rng(seed)
    c = CellCanvas()

    root_x = SS_W * 0.50
    root_y = SS_H + 8.0

    # 3 gracefully arching woodland fern fronds sweeping out from the base
    fronds = [
        (-1.0, 215.0, 0.52, 0.76),
        (1.0, 212.0, 0.48, 0.72),
        (-0.35, 165.0, 0.30, 0.60),
    ]
    for side, span, top_y_frac, mid_y_frac in fronds:
        bx = root_x + side * 22.0
        ex = np.clip(root_x + side * span, 28.0, SS_W - 28.0)
        ey = SS_H * top_y_frac
        p0 = (bx, root_y)
        p1 = (bx + side * span * 0.22, SS_H * mid_y_frac)
        p2 = (bx + side * span * 0.68, SS_H * (top_y_frac - 0.08))
        p3 = (ex, ey + 28.0)
        c.draw_cubic_ribbon(
            p0, p1, p2, p3,
            w_base=10.0,
            w_tip=2.0,
            col_base=(0.27, 0.31, 0.17),
            col_tip=(0.40, 0.52, 0.21),
            ao_base=0.40,
            ao_tip=0.78,
            rough=0.76,
            wood_vs_leaf=0.12,
            sss=0.10,
            is_bark=True,
            rng=rng,
        )
        for k in range(13):
            t = 0.16 + k * 0.066
            omt = 1.0 - t
            fx = (omt**3) * p0[0] + 3 * (omt**2) * t * p1[0] + 3 * omt * (t**2) * p2[0] + (t**3) * p3[0]
            fy = (omt**3) * p0[1] + 3 * (omt**2) * t * p1[1] + 3 * omt * (t**2) * p2[1] + (t**3) * p3[1]
            tx = 3 * (omt**2) * (p1[0] - p0[0]) + 6 * omt * t * (p2[0] - p1[0]) + 3 * (t**2) * (p3[0] - p2[0])
            ty = 3 * (omt**2) * (p1[1] - p0[1]) + 6 * omt * t * (p2[1] - p1[1]) + 3 * (t**2) * (p3[1] - p2[1])
            ang = math.atan2(ty, tx)
            size_env = math.sin(min(1.0, (t - 0.10) / 0.90) * math.pi)
            for ps in (-1.0, 1.0):
                p_ang = ang + ps * 1.06 + rng.uniform(-0.08, 0.08)
                c.draw_leaf(
                    fx,
                    fy,
                    p_ang,
                    length=rng.uniform(42.0, 64.0) * (0.38 + 0.62 * size_env),
                    width=rng.uniform(14.0, 21.0) * (0.48 + 0.52 * size_env),
                    col_base=(0.22, 0.41, 0.15),
                    col_tip=(0.45, 0.67, 0.24),
                    ao=0.52 + 0.30 * t,
                    rough=0.56,
                    sss=0.84,
                    serration=0.14,
                )

    # 4 natural arching woody hazel stems fanning organically across the silhouette
    branches = [
        ((root_x - 10.0, root_y), (root_x - 42.0, SS_H * 0.72), (root_x - 108.0, SS_H * 0.44), (root_x - 196.0, SS_H * 0.24), 16.0, 3.2),
        ((root_x + 4.0, root_y), (root_x - 12.0, SS_H * 0.66), (root_x + 28.0, SS_H * 0.36), (root_x + 18.0, SS_H * 0.10), 17.0, 3.2),
        ((root_x + 14.0, root_y), (root_x + 56.0, SS_H * 0.70), (root_x + 126.0, SS_H * 0.40), (root_x + 198.0, SS_H * 0.22), 15.0, 3.0),
        ((root_x - 4.0, SS_H * 0.58), (root_x - 68.0, SS_H * 0.42), (root_x - 110.0, SS_H * 0.26), (root_x - 142.0, SS_H * 0.13), 10.0, 2.5),
        ((root_x + 8.0, SS_H * 0.54), (root_x + 68.0, SS_H * 0.38), (root_x + 108.0, SS_H * 0.24), (root_x + 144.0, SS_H * 0.12), 10.0, 2.5),
    ]
    for p0, p1, p2, p3, wb, wt in branches:
        c.draw_cubic_ribbon(
            p0, p1, p2, p3,
            w_base=wb,
            w_tip=wt,
            col_base=(0.31, 0.24, 0.17),
            col_tip=(0.46, 0.38, 0.27),
            ao_base=0.44,
            ao_tip=0.80,
            rough=0.88,
            wood_vs_leaf=0.0,
            sss=0.0,
            is_bark=True,
            rng=rng,
        )

    # Staggered alternate serrated hazel leaves (organic asymmetric distribution)
    for bi, (p0, p1, p2, p3, _, _) in enumerate(branches):
        stops = np.linspace(0.28, 0.98, 7 if bi < 3 else 5)
        for si, t in enumerate(stops):
            omt = 1.0 - t
            fx = (omt**3) * p0[0] + 3 * (omt**2) * t * p1[0] + 3 * omt * (t**2) * p2[0] + (t**3) * p3[0]
            fy = (omt**3) * p0[1] + 3 * (omt**2) * t * p1[1] + 3 * omt * (t**2) * p2[1] + (t**3) * p3[1]
            tx = 3 * (omt**2) * (p1[0] - p0[0]) + 6 * omt * t * (p2[0] - p1[0]) + 3 * (t**2) * (p3[0] - p2[0])
            ty = 3 * (omt**2) * (p1[1] - p0[1]) + 6 * omt * t * (p2[1] - p1[1]) + 3 * (t**2) * (p3[1] - p2[1])
            ang = math.atan2(ty, tx)
            # Alternate sides plus occasional pair for bushy fullness
            sd = 1.0 if ((si + bi) % 2 == 0) else -1.0
            for mult in ((sd,) if si < len(stops) - 1 and rng.random() < 0.62 else (sd, -sd * 0.7)):
                la = ang + mult * rng.uniform(0.45, 1.05) + rng.uniform(-0.18, 0.18)
                shade = rng.uniform(0.84, 1.14)
                c.draw_leaf(
                    fx + rng.uniform(-6.0, 6.0),
                    fy + rng.uniform(-6.0, 6.0),
                    la,
                    length=rng.uniform(54.0, 92.0) * (1.05 - 0.22 * t),
                    width=rng.uniform(34.0, 58.0) * (1.05 - 0.22 * t),
                    col_base=(0.25 * shade, 0.45 * shade, 0.16 * shade),
                    col_tip=(0.49 * shade, 0.72 * shade, 0.26 * shade),
                    ao=0.66 + 0.28 * t,
                    rough=0.54,
                    sss=0.82,
                    serration=0.12,
                    tilt_z=rng.uniform(-0.30, 0.30),
                )
    return c


def paint_clavau_grapevine(seed: int) -> CellCanvas:
    """Layer 7: Low bushy Clavau terraced grapevine stock, wide horizontal woody canes & dense 5-lobed foliage."""
    rng = np.random.default_rng(seed)
    c = CellCanvas()

    cx = SS_W * 0.50
    by = SS_H + 8.0

    # Back-layer shadowed vine leaves forming a full low trellised hedge from 20%..88% height
    for _ in range(18):
        lx = rng.uniform(54.0, SS_W - 54.0)
        ly = rng.uniform(SS_H * 0.18, SS_H * 0.74)
        la = rng.uniform(-math.pi, math.pi)
        sz = rng.uniform(76.0, 118.0)
        shade = rng.uniform(0.70, 0.88)
        c.draw_leaf(
            lx,
            ly,
            la,
            length=sz,
            width=sz,
            col_base=(0.22 * shade, 0.42 * shade, 0.11 * shade),
            col_tip=(0.42 * shade, 0.66 * shade, 0.17 * shade),
            ao=rng.uniform(0.46, 0.66),
            rough=0.54,
            sss=0.76,
            lobes=5,
        )

    # Short gnarled basal vine stock (bottom 35%) + wide horizontal fruiting canes + upright shoots (ORM.b = 0.0 wood!)
    left_cane = ((cx - 6.0, SS_H * 0.72), (cx - 72.0, SS_H * 0.66), (cx - 148.0, SS_H * 0.62), (cx - 216.0, SS_H * 0.54))
    right_cane = ((cx + 6.0, SS_H * 0.70), (cx + 74.0, SS_H * 0.64), (cx + 150.0, SS_H * 0.60), (cx + 218.0, SS_H * 0.50))

    def eval_cubic(pts: tuple[tuple[float, float], ...], t: float) -> tuple[float, float]:
        omt = 1.0 - t
        x = (omt**3) * pts[0][0] + 3 * (omt**2) * t * pts[1][0] + 3 * omt * (t**2) * pts[2][0] + (t**3) * pts[3][0]
        y = (omt**3) * pts[0][1] + 3 * (omt**2) * t * pts[1][1] + 3 * omt * (t**2) * pts[2][1] + (t**3) * pts[3][1]
        return (x, y)

    # Anchor every upright shoot directly onto the horizontal cane curve (+4px embedded) so zero gaps appear
    l_outer = eval_cubic(left_cane, 0.74)
    l_inner = eval_cubic(left_cane, 0.38)
    r_inner = eval_cubic(right_cane, 0.38)
    r_outer = eval_cubic(right_cane, 0.74)

    canes = [
        ((cx, by), (cx - 18.0, SS_H * 0.88), (cx + 16.0, SS_H * 0.76), (cx - 4.0, SS_H * 0.66), 34.0, 16.0),
        (*left_cane, 16.0, 6.0),
        (*right_cane, 16.0, 6.0),
        ((l_outer[0], l_outer[1] + 4.0), (l_outer[0] - 16.0, SS_H * 0.42), (l_outer[0] - 32.0, SS_H * 0.26), (l_outer[0] - 40.0, SS_H * 0.14), 8.5, 3.0),
        ((l_inner[0], l_inner[1] + 4.0), (l_inner[0] - 14.0, SS_H * 0.42), (l_inner[0] - 26.0, SS_H * 0.24), (l_inner[0] - 34.0, SS_H * 0.10), 9.0, 3.0),
        ((cx - 4.0, SS_H * 0.67), (cx - 14.0, SS_H * 0.44), (cx + 14.0, SS_H * 0.24), (cx + 2.0, SS_H * 0.08), 10.0, 3.2),
        ((r_inner[0], r_inner[1] + 4.0), (r_inner[0] + 14.0, SS_H * 0.40), (r_inner[0] + 28.0, SS_H * 0.22), (r_inner[0] + 36.0, SS_H * 0.10), 9.0, 3.0),
        ((r_outer[0], r_outer[1] + 4.0), (r_outer[0] + 16.0, SS_H * 0.40), (r_outer[0] + 30.0, SS_H * 0.24), (r_outer[0] + 38.0, SS_H * 0.14), 8.5, 3.0),
    ]
    for p0, p1, p2, p3, wb, wt in canes:
        c.draw_cubic_ribbon(
            p0, p1, p2, p3,
            w_base=wb,
            w_tip=wt,
            col_base=(0.34, 0.26, 0.19),
            col_tip=(0.48, 0.39, 0.28),
            ao_base=0.42,
            ao_tip=0.78,
            rough=0.90,
            wood_vs_leaf=0.0,
            sss=0.0,
            is_bark=True,
            rng=rng,
        )

    # Foreground crisp 5-lobed grapevine leaves clustered richly along the shoots & horizontal canes
    for _ in range(28):
        lx = rng.uniform(44.0, SS_W - 44.0)
        ly = rng.uniform(SS_H * 0.14, SS_H * 0.72)
        # Keep lower-center gnarled trunk slightly exposed so woody stock reads clearly
        if abs(lx - cx) < 42.0 and ly > SS_H * 0.64:
            continue
        la = -math.pi * 0.5 + rng.uniform(-1.4, 1.4)
        sz = rng.uniform(74.0, 114.0) * (1.08 - 0.22 * (1.0 - ly / SS_H))
        shade = rng.uniform(0.86, 1.14)
        c.draw_leaf(
            lx,
            ly,
            la,
            length=sz,
            width=sz,
            col_base=(0.27 * shade, 0.51 * shade, 0.13 * shade),
            col_tip=(0.55 * shade, 0.80 * shade, 0.21 * shade),
            ao=rng.uniform(0.74, 0.98),
            rough=0.50,
            sss=0.86,
            lobes=5,
            tilt_z=rng.uniform(-0.26, 0.26),
        )
    return c


def build_atlas(out_dir: Path) -> None:
    out_dir.mkdir(parents=True, exist_ok=True)

    albedo_sheet = np.zeros((SHEET_H, SHEET_W, 4), dtype=np.uint8)
    normal_sheet = np.zeros((SHEET_H, SHEET_W, 3), dtype=np.uint8)
    ormt_sheet = np.zeros((SHEET_H, SHEET_W, 4), dtype=np.uint8)

    painters = [
        lambda: paint_meadow_tussock(seed=1901, variant=0),
        lambda: paint_meadow_tussock(seed=1902, variant=1),
        lambda: paint_steppe_bunchgrass(seed=1903, variant=0),
        lambda: paint_steppe_bunchgrass(seed=1904, variant=1),
        lambda: paint_woody_scrub(seed=1905, variant=0),
        lambda: paint_woody_scrub(seed=1906, variant=1),
        lambda: paint_woodland_fern_hazel(seed=1907),
        lambda: paint_clavau_grapevine(seed=1908),
    ]

    layer_stats = []
    for meta, paint_fn in zip(LAYERS, painters):
        idx = meta["index"]
        col = meta["col"]
        row = meta["row"]
        canvas = paint_fn()
        rgb, alpha, normal, ormt = downsample_cell(canvas)

        # Self-verification per cell
        opaque_mask = alpha >= 0.44
        coverage = float(opaque_mask.mean())
        assert 0.12 <= coverage <= 0.85, f"Layer {idx} ({meta['slug']}) alpha coverage {coverage:.3f} out of range [0.12, 0.85]"
        min_nz = float(normal[opaque_mask, 2].min())
        assert min_nz > 0.25, f"Layer {idx} ({meta['slug']}) normal.z min {min_nz:.3f} <= 0.25"

        # Check dilated border RGB is non-black right outside opaque pixels
        transparent_mask = alpha < 0.05
        if np.any(transparent_mask):
            border_lum = float(rgb[transparent_mask].mean())
            assert border_lum > 0.05, f"Layer {idx} ({meta['slug']}) transparent RGB dilation looks black ({border_lum:.4f})"

        # Check wood vs leaf differentiation on shrub layers 4..7
        wood_frac = float((ormt[opaque_mask, 2] < 0.35).mean())
        if meta["kind"] == "shrub":
            assert wood_frac >= 0.05, f"Shrub layer {idx} ({meta['slug']}) missing woody twig mask (wood_frac={wood_frac:.3f})"

        x0, x1 = col * TILE_W, (col + 1) * TILE_W
        y0, y1 = row * TILE_H, (row + 1) * TILE_H

        albedo_sheet[y0:y1, x0:x1, :3] = np.clip(np.round(rgb * 255.0), 0, 255).astype(np.uint8)
        albedo_sheet[y0:y1, x0:x1, 3] = np.clip(np.round(alpha * 255.0), 0, 255).astype(np.uint8)
        normal_sheet[y0:y1, x0:x1, :] = np.clip(np.round((normal * 0.5 + 0.5) * 255.0), 0, 255).astype(np.uint8)
        ormt_sheet[y0:y1, x0:x1, :] = np.clip(np.round(ormt * 255.0), 0, 255).astype(np.uint8)

        layer_stats.append({
            **meta,
            "alphaCoverageAt044": round(coverage, 4),
            "woodFraction": round(wood_frac, 4),
            "minNormalZ": round(min_nz, 4),
        })
        print(f"  [Layer {idx}] {meta['slug']:22s} coverage={coverage*100:5.1f}%  wood={wood_frac*100:4.1f}%  minNz={min_nz:.3f}")

    albedo_path = out_dir / "foliage_atlas_albedo.png"
    normal_path = out_dir / "foliage_atlas_normal.png"
    ormt_path = out_dir / "foliage_atlas_ormt.png"
    manifest_path = out_dir / "manifest.json"

    Image.fromarray(albedo_sheet, mode="RGBA").save(albedo_path, optimize=True)
    Image.fromarray(normal_sheet, mode="RGB").save(normal_path, optimize=True)
    Image.fromarray(ormt_sheet, mode="RGBA").save(ormt_path, optimize=True)

    manifest = {
        "version": 1,
        "sheetWidth": SHEET_W,
        "sheetHeight": SHEET_H,
        "cols": COLS,
        "rows": ROWS,
        "tileWidth": TILE_W,
        "tileHeight": TILE_H,
        "layerCount": len(LAYERS),
        "alphaCutoff": 0.44,
        "files": {
            "albedo": "foliage_atlas_albedo.png",
            "normal": "foliage_atlas_normal.png",
            "ormt": "foliage_atlas_ormt.png",
        },
        "layers": layer_stats,
    }
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    total_bytes = sum(p.stat().st_size for p in (albedo_path, normal_path, ormt_path, manifest_path))
    print(f"Wrote {out_dir}: total={total_bytes / (1024 * 1024):.2f} MiB "
          f"(albedo={albedo_path.stat().st_size // 1024} KiB, "
          f"normal={normal_path.stat().st_size // 1024} KiB, "
          f"ormt={ormt_path.stat().st_size // 1024} KiB)")
    assert total_bytes <= MAX_TOTAL_BYTES, f"Atlas total {total_bytes} exceeds 4 MiB budget!"


def main() -> None:
    parser = argparse.ArgumentParser(description="Bake RustToDust Cut 19a-2 GroundCover botanical 4x2 atlas.")
    default_out = Path(__file__).resolve().parents[2] / "assets" / "materials" / "ground_cover"
    parser.add_argument("--out-dir", type=Path, default=default_out)
    args = parser.parse_args()
    build_atlas(args.out_dir)


if __name__ == "__main__":
    main()
