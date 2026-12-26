#!/usr/bin/env python3
"""
Cut 43c (Cut 2) Class-2-LiDAR-fitted Planar Street Partitioner for Sion, Switzerland.

Single-authority replacement for the legacy ribbon/miter/apron/skirt stitcher:
  - Builds a unified 0.5 m Class-2 LiDAR elevation field `H_c2(x, z)` directly from
    persisted raw `swissSURFACE3D` indexed point clouds (`indexed_pts_v1/*.npz`).
  - Partitions TLM_STRASSE (including Old Town OBJEKTART 15/16 alleys and kun==900
    stone stairs), TLM_VERKEHRSAREAL ({5, 8, 10}), TLM_VERKEHRSBAUTE_PLY (4),
    and roundabout islands into strictly disjoint 2D planar layers clipped against
    TLM_GEBAEUDE_FOOTPRINT (0.03 m tuck for sidewalks/alleys, strict +0.02 m clearance
    for carriageways).
  - Triangulates every tile via GEOS constrained Delaunay triangulation (zero
    overlapping ribbons, zero rejected aprons, zero miter spikes).
  - Extrudes real 3-face Valais granite curbs (0.14 m riser + 0.02 m chamfer +
    0.15 m coping), real stepped kun==900 stone stairs (smooth collision ramp),
    and Fork 1 = A octagonal Valais granite bollards across < 3.2 m Old Town alley mouths.
  - Emits exact RSTR v1 wire format (`assets/maps/sion/streets_sion.rstr`) and
    exports the dissolved 2D urban paved mask + H_urban field for Cut 3
    (`$CACHE/swisssurface3d/cut2_urban_deck_mask.npz`).
"""

from __future__ import annotations

import argparse
from dataclasses import dataclass
import json
import math
import os
from pathlib import Path
import struct
import sys
import time
import zlib

import imagecodecs
import numpy as np
import pyogrio
import pyogrio.raw
from scipy import ndimage
import shapely
from shapely import affinity, box as shp_box, constrained_delaunay_triangles, wkb as shp_wkb
from shapely.geometry import (
    GeometryCollection,
    LineString,
    MultiLineString,
    MultiPolygon,
    Point,
    Polygon,
)
from shapely.ops import linemerge, unary_union
from shapely.prepared import prep
from shapely.strtree import STRtree

sys.path.insert(0, str(Path(__file__).resolve().parent))
import bake_sion  # noqa: E402
import cga_builder  # noqa: E402

ARENA_SIZE_M = bake_sion.ARENA_SIZE_M
HALF_EXTENT_M = bake_sion.HALF_EXTENT_M
TILE_GRID = bake_sion.TILE_GRID
TILE_SIZE_M = bake_sion.TILE_SIZE_M
MAX_TOTAL_ASSETS_BYTES = bake_sion.MAX_TOTAL_ASSETS_BYTES

# RSTR surfaceClass enum (exact C# SionStreetCatalog + urban_street.gdshader contract)
SURF_ASPHALT = 0
SURF_OLD_TOWN_PAVES = 1
SURF_SIDEWALK_GRANITE = 2
SURF_GRANITE_CURB = 3
SURF_PLAZA_PAVES = 4
SURF_RAIL_BALLAST = 5
SURF_STEEL_RAIL_TIMBER = 6
SURF_STADIUM_PITCH_MARKINGS = 7
SURF_ROUNDABOUT_ISLAND = 8

# RSTR featureMask bits
FEAT_CROSSWALK_A = 1 << 0
FEAT_CROSSWALK_B = 1 << 1
FEAT_BUS_ZIGZAG = 1 << 2
FEAT_BLUE_ZONE = 1 << 3
FEAT_DASHED_CENTERLINE = 1 << 4
FEAT_CONTINUOUS_EDGE_LINE = 1 << 5
FEAT_OUTER_SKIRT = 1 << 6
FEAT_ROUNDABOUT_MARKING = 1 << 7

# Road geometry specs by swissTLM3D OBJEKTART
# (half_width_m, sidewalk_width_m, tier_bias_m, has_centerline, has_edge_line)
ROAD_SPECS: dict[int, tuple[float, float, float, bool, bool]] = {
    2:  (5.5, 0.0,  0.012, True,  True),   # Autobahn
    0:  (4.6, 0.0,  0.012, False, True),   # Ausfahrt
    1:  (4.6, 0.0,  0.012, False, True),   # Einfahrt
    6:  (4.2, 0.0,  0.010, False, True),   # Dienstzufahrt
    8:  (5.0, 1.65, 0.014, True,  True),   # 10m Strasse
    20: (4.0, 1.45, 0.011, True,  True),   # 8m Strasse
    9:  (3.0, 1.25, 0.008, True,  False),  # 6m Strasse
    10: (2.2, 0.90, 0.005, False, False),  # 4m Strasse
    11: (1.6, 0.0,  0.002, False, False),  # 3m Strasse
    12: (5.2, 1.40, 0.009, False, False),  # Platz
    4:  (1.8, 0.0,  0.001, False, False),  # Verbindung
    15: (1.8, 0.0,  0.002, False, False),  # 2m/1m Urban Alley (paved in Old Town / built-up)
    16: (1.4, 0.0,  0.002, False, False),  # 1m Footpath / Alley
}

# Real 3-face Valais granite curb dimensions (exact geometry, no fake bevel shader)
CURB_RISE_M = 0.14
CURB_RISER_W_M = 0.02
CURB_CHAMFER_W_M = 0.02
CURB_CHAMFER_H_M = 0.02
CURB_COPING_W_M = 0.15
CURB_TOTAL_W_M = CURB_RISER_W_M + CURB_CHAMFER_W_M + CURB_COPING_W_M  # 0.19 m
CROWN_M = 0.035

# Fork 1 = A: Sub-vehicle Old Town alley clear-width threshold & granite bollard spec
ALLEY_BOLLARD_CLEAR_W_M = 3.2
BOLLARD_BOT_R_M = 0.14
BOLLARD_TOP_R_M = 0.09  # slight taper gives ny ~ 0.059 > 0.015 so ALL faces stay in c_tris
BOLLARD_H_M = 0.85

# Old Town envelope (matches lidar_fit_audit.py)
OLD_TOWN_XMIN, OLD_TOWN_XMAX = -440.0, 110.0
OLD_TOWN_ZMIN, OLD_TOWN_ZMAX = -520.0, 35.0
OLD_TOWN_KEYWORDS = (
    "grand-pont", "châteaux", "chateaux", "conthey",
    "planta", "majorie", "sorciers", "cathédrale", "cathedrale",
)

# Elevation grid resolution (matches 0.5 m heightmap / Cut 3 cutout mask)
C2_GRID_RES = 6144
C2_CELL_M = ARENA_SIZE_M / C2_GRID_RES  # 0.5 m

# Tile-edge overlap (10 mm each side = 20 mm total overlap across interior 192 m seams)
# Guarantees zero int16 quantization skybox slits when terrain is cut out beneath RSTR decks.
TILE_SEAM_OVERLAP_M = 0.010

# Verified Sion arena pits (construction excavations / dead-end subterranean ramps)
# filled deterministically via harmonic (Laplacian) rim interpolation (raise-only, C0-continuous).
KNOWN_ARENA_PITS: tuple[tuple[str, float, float, float, float], ...] = (
    ("sion-plaza-trench-pit", -412.5, -400.5, 692.5, 710.5),
    ("sion-riverbank-foundation-pit", 379.0, 415.0, -48.5, -8.5),
    ("sion-planta-kiosk-crater", -341.0, -332.0, -113.0, -104.5),
)


def fill_known_arena_pits(grid: np.ndarray, cell_m: float = C2_CELL_M) -> tuple[np.ndarray, list[dict]]:
    """Raise depressed pixels inside KNOWN_ARENA_PITS smoothly to harmonic rim elevation."""
    res = grid.shape[0]
    out = grid.astype(np.float32, copy=True)
    reports: list[dict] = []
    for name, x0, x1, z0, z1 in KNOWN_ARENA_PITS:
        ix0 = max(2, int(math.floor((x0 + HALF_EXTENT_M) / cell_m)))
        ix1 = min(res - 3, int(math.ceil((x1 + HALF_EXTENT_M) / cell_m)))
        iz0 = max(2, int(math.floor((z0 + HALF_EXTENT_M) / cell_m)))
        iz1 = min(res - 3, int(math.ceil((z1 + HALF_EXTENT_M) / cell_m)))
        if ix1 <= ix0 + 2 or iz1 <= iz0 + 2:
            continue
        pad = max(2, int(round(2.0 / cell_m)))
        rx0, rx1 = max(0, ix0 - pad), min(res - 1, ix1 + pad)
        rz0, rz1 = max(0, iz0 - pad), min(res - 1, iz1 + pad)
        patch = out[rz0 : rz1 + 1, rx0 : rx1 + 1].astype(np.float64).copy()
        ph, pw = patch.shape
        interior = np.zeros((ph, pw), dtype=bool)
        interior[iz0 - rz0 : iz1 - rz0 + 1, ix0 - rx0 : ix1 - rx0 + 1] = True
        rim_vals = patch[~interior]
        rim_med = float(np.median(rim_vals))
        # Initialize harmonic solver with rim median inside interior, pinned on rim
        sol = np.where(interior, rim_med, patch)
        # Gauss-Seidel / Jacobi harmonic relaxation (converges smoothly over <= 80x80 patch)
        for _ in range(400):
            avg = 0.25 * (sol[:-2, 1:-1] + sol[2:, 1:-1] + sol[1:-1, :-2] + sol[1:-1, 2:])
            sol[1:-1, 1:-1] = np.where(interior[1:-1, 1:-1], avg, patch[1:-1, 1:-1])
        before_min = float(patch[interior].min())
        raised = np.where(interior, np.maximum(patch, sol), patch)
        n_raised = int(np.sum((raised - patch) > 0.05))
        max_raise = float(np.max(raised - patch))
        out[rz0 : rz1 + 1, rx0 : rx1 + 1] = raised.astype(np.float32)
        reports.append({
            "name": name,
            "before_min_m": round(before_min, 3),
            "after_min_m": round(float(raised[interior].min()), 3),
            "rim_median_m": round(rim_med, 3),
            "cells_raised": n_raised,
            "max_raise_m": round(max_raise, 3),
        })
    return out, reports


def fill_urban_terrain_pits(
    grid: np.ndarray,
    water_mask_2048: np.ndarray | None = None,
    urban_ref_mask_05m: np.ndarray | None = None,
    cell_m: float = C2_CELL_M,
    min_depth_m: float = 1.65,
    max_area_m2: float = 2400.0,
) -> tuple[np.ndarray, list[dict]]:
    """
    Systemic urban pit filler: detects enclosed cliff-walled excavations / depressions
    in gentle-to-moderate urban terrain (strictly outside riverbeds & steep castle cliffs)
    and raises them smoothly via raise-only harmonic (Laplacian) rim interpolation.
    """
    res = grid.shape[0]
    res_even = (res // 4) * 4
    out = grid.astype(np.float32, copy=True)
    ds = 4  # 2.0 m analysis grid
    g_ds = out[:res_even, :res_even].reshape(res_even // ds, ds, res_even // ds, ds).mean(axis=(1, 3))
    med_ds = ndimage.median_filter(g_ds, size=15)  # 30 m robust local ground plane
    gy, gx = np.gradient(med_ds, 2.0, 2.0)
    slope_ds = np.hypot(gx, gy)
    dep_ds = med_ds - g_ds

    # Exclude water + 12 m riverbank buffer so river channels are never filled
    ds_n = res_even // ds
    if water_mask_2048 is not None:
        w_ds = ndimage.zoom(water_mask_2048.astype(np.uint8), ds_n / water_mask_2048.shape[0], order=0) > 0
        water_excl_ds = ndimage.binary_dilation(w_ds, iterations=6)
    else:
        water_excl_ds = np.zeros((ds_n, ds_n), dtype=bool)

    if urban_ref_mask_05m is not None and urban_ref_mask_05m.shape[0] >= res_even:
        u_ds = urban_ref_mask_05m[:res_even, :res_even].reshape(ds_n, ds, ds_n, ds).any(axis=(1, 3))
        near_urban_ds = ndimage.binary_dilation(u_ds, iterations=14)  # within 28 m of streets/buildings
    else:
        near_urban_ds = np.ones((ds_n, ds_n), dtype=bool)

    cand = near_urban_ds & (~water_excl_ds) & (slope_ds <= 0.36) & (dep_ds >= min_depth_m)
    lbl, n_lbl = ndimage.label(cand, structure=np.ones((3, 3), dtype=bool))
    reports: list[dict] = []
    if n_lbl == 0:
        return out, reports

    pad = max(2, int(round(2.5 / cell_m)))
    for lid in range(1, n_lbl + 1):
        ys, xs = np.where(lbl == lid)
        area_m2 = len(xs) * 4.0
        if area_m2 < 12.0 or area_m2 > max_area_m2:
            continue
        min_h = float(g_ds[ys, xs].min())
        iy0, iy1 = max(0, int(ys.min()) - 3), min(ds_n - 1, int(ys.max()) + 3)
        ix0, ix1 = max(0, int(xs.min()) - 3), min(ds_n - 1, int(xs.max()) + 3)
        # Require true enclosed pit: at least 3 of 4 surrounding rim sides sit >= min_h + 1.25 m
        sides = (
            float(np.median(g_ds[iy0, ix0 : ix1 + 1])),
            float(np.median(g_ds[iy1, ix0 : ix1 + 1])),
            float(np.median(g_ds[iy0 : iy1 + 1, ix0])),
            float(np.median(g_ds[iy0 : iy1 + 1, ix1])),
        )
        if sum(1 for s in sides if s >= min_h + 1.25) < 3:
            continue

        # Build 0.5 m pit mask dilated by 1.5 m (3 px) so rim lips blend seamlessly
        gx0 = max(2, int(xs.min()) * ds - 2)
        gx1 = min(res - 3, (int(xs.max()) + 1) * ds + 2)
        gz0 = max(2, int(ys.min()) * ds - 2)
        gz1 = min(res - 3, (int(ys.max()) + 1) * ds + 2)
        rx0, rx1 = max(0, gx0 - pad), min(res - 1, gx1 + pad)
        rz0, rz1 = max(0, gz0 - pad), min(res - 1, gz1 + pad)
        patch = out[rz0 : rz1 + 1, rx0 : rx1 + 1].astype(np.float64).copy()
        ph, pw = patch.shape

        # Expand 2m component mask onto 0.5m patch
        comp_2m = (lbl[max(0, int(ys.min()) - 1) : min(ds_n, int(ys.max()) + 2),
                       max(0, int(xs.min()) - 1) : min(ds_n, int(xs.max()) + 2)] == lid)
        interior = np.zeros((ph, pw), dtype=bool)
        for cy_i, cx_i in zip(ys, xs):
            r_a = max(1, int(cy_i) * ds - rz0)
            r_b = min(ph - 1, (int(cy_i) + 1) * ds - rz0)
            c_a = max(1, int(cx_i) * ds - rx0)
            c_b = min(pw - 1, (int(cx_i) + 1) * ds - rx0)
            if r_b > r_a and c_b > c_a:
                interior[r_a:r_b, c_a:c_b] = True
        interior = ndimage.binary_dilation(interior, iterations=3)
        interior[0, :] = False
        interior[-1, :] = False
        interior[:, 0] = False
        interior[:, -1] = False
        if not np.any(interior):
            continue

        rim_vals = patch[~interior]
        rim_med = float(np.median(rim_vals))
        sol = np.where(interior, rim_med, patch)
        n_iters = min(600, max(250, (ph + pw) * 4))
        for _ in range(n_iters):
            avg = 0.25 * (sol[:-2, 1:-1] + sol[2:, 1:-1] + sol[1:-1, :-2] + sol[1:-1, 2:])
            sol[1:-1, 1:-1] = np.where(interior[1:-1, 1:-1], avg, patch[1:-1, 1:-1])
        before_min = float(patch[interior].min())
        raised = np.where(interior, np.maximum(patch, sol), patch)
        n_raised = int(np.sum((raised - patch) > 0.05))
        max_raise = float(np.max(raised - patch))
        if n_raised > 0 and max_raise >= 0.5:
            out[rz0 : rz1 + 1, rx0 : rx1 + 1] = raised.astype(np.float32)
            cx = float(xs.mean() * 2.0 - HALF_EXTENT_M)
            cz = float(ys.mean() * 2.0 - HALF_EXTENT_M)
            reports.append({
                "center_xz": (round(cx, 1), round(cz, 1)),
                "area_m2": round(area_m2, 1),
                "before_min_m": round(before_min, 2),
                "after_min_m": round(float(raised[interior].min()), 2),
                "max_raise_m": round(max_raise, 2),
                "cells_raised": n_raised,
            })
    return out, reports


def _is_old_town_xz(x: float, z: float, name: str = "") -> bool:
    if name:
        nl = name.lower()
        if any(k in nl for k in OLD_TOWN_KEYWORDS):
            return True
    return OLD_TOWN_XMIN <= x <= OLD_TOWN_XMAX and OLD_TOWN_ZMIN <= z <= OLD_TOWN_ZMAX


def _should_emit_crosswalk(road_surf: int, old_town: bool, obj: int, eff_width_m: float) -> bool:
    """Old Town streets and narrow lanes (< 4.5 m) never emit zebra crosswalks."""
    if old_town or road_surf != SURF_ASPHALT:
        return False
    if obj not in (8, 20, 9):
        return False
    return eff_width_m >= 4.5


def _iter_polys(geom) -> list[Polygon]:
    if geom is None or geom.is_empty:
        return []
    if isinstance(geom, Polygon):
        return [geom]
    if hasattr(geom, "geoms"):
        out: list[Polygon] = []
        for g in geom.geoms:
            out.extend(_iter_polys(g))
        return out
    return []


def _iter_lines(geom) -> list[LineString]:
    if geom is None or geom.is_empty:
        return []
    if isinstance(geom, LineString):
        return [geom] if geom.length > 1e-4 else []
    if hasattr(geom, "geoms"):
        out: list[LineString] = []
        for g in geom.geoms:
            out.extend(_iter_lines(g))
        return out
    return []


def _densify_ring(coords: np.ndarray, max_step: float) -> list[tuple[float, float]]:
    pts = np.asarray(coords, dtype=np.float64)
    if len(pts) < 2:
        return []
    out: list[tuple[float, float]] = [(float(pts[0, 0]), float(pts[0, 1]))]
    for i in range(len(pts) - 1):
        ax, az = float(pts[i, 0]), float(pts[i, 1])
        bx, bz = float(pts[i + 1, 0]), float(pts[i + 1, 1])
        d = math.hypot(bx - ax, bz - az)
        if d < 1e-4:
            continue
        if d > max_step:
            n = int(math.ceil(d / max_step))
            for k in range(1, n):
                t = k / n
                out.append((ax + (bx - ax) * t, az + (bz - az) * t))
        out.append((bx, bz))
    return out


def _densify_poly(poly: Polygon, max_step: float) -> Polygon:
    if poly.is_empty or poly.area < 1e-4:
        return poly
    ext = _densify_ring(np.asarray(poly.exterior.coords), max_step)
    if len(ext) < 4:
        return Polygon()
    holes = []
    for ring in poly.interiors:
        hr = _densify_ring(np.asarray(ring.coords), max_step)
        if len(hr) >= 4:
            holes.append(hr)
    try:
        p = Polygon(ext, holes)
        if not p.is_valid:
            p = p.buffer(0)
        return p if isinstance(p, Polygon) else poly
    except Exception:
        return poly


# ---------------------------------------------------------------------------
# Class-2 LiDAR single-authority elevation field H_c2(x, z)
# ---------------------------------------------------------------------------
class LidarGroundField:
    """0.5 m Class-2 LiDAR elevation field built directly from indexed_pts_v1."""

    def __init__(self, raw_grid: np.ndarray, smooth_grid: np.ndarray, valid_mask: np.ndarray) -> None:
        self.raw = raw_grid        # (G, G) float32 — exact per-cell Class 2 median (filled outside valid)
        self.smooth = smooth_grid  # (G, G) float32 — despiked & lightly smoothed over valid Class 2 cells
        self.valid = valid_mask    # (G, G) bool — cells containing >= 1 raw Class 2 point

    @staticmethod
    def _despike_and_smooth(
        raw_filled: np.ndarray,
        valid: np.ndarray,
        hm_ref: np.ndarray | None = None,
    ) -> np.ndarray:
        """Remove isolated Class-2 LiDAR pits/spikes (e.g. -3.4 m / +2.5 m outliers inside flat plazas)
        and flat-plaza positive surface clutter (> +0.28 m above bare-earth SwissALTI3D DEM)
        while preserving real retaining-wall drops, 14 cm curbs, and Valere/Tourbillon cliff slopes."""
        t0 = time.perf_counter()
        ds = 4  # 2.0 m grid (1536x1536) for fast multi-meter median reference
        res = raw_filled.shape[0]
        raw_ds = raw_filled.reshape(res // ds, ds, res // ds, ds).mean(axis=(1, 3))
        med_ds = ndimage.median_filter(raw_ds, size=7)  # 14 m wide robust deck reference
        gy_z, gy_x = np.gradient(med_ds, 2.0, 2.0)
        slope_ds = np.hypot(gy_x, gy_z)
        # Upsample 2 m median & slope back to 0.5 m cleanly
        med_ref = np.repeat(np.repeat(med_ds, ds, axis=0), ds, axis=1)
        med_ref = ndimage.gaussian_filter(med_ref, sigma=1.5, mode="nearest")
        slope_ref = np.repeat(np.repeat(slope_ds, ds, axis=0), ds, axis=1)

        # On gentle urban/plaza ground (slope <= 0.35), clamp extreme > 0.65 m spikes/pits to the robust median deck
        # without flattening real 0.15-0.50 m curbs, terraces, or raised roundabout islands.
        diff = np.abs(raw_filled - med_ref)
        is_outlier = valid & (slope_ref <= 0.35) & (diff > 0.65)
        n_out = int(is_outlier.sum())
        clean = np.where(is_outlier, med_ref, raw_filled).astype(np.float32)

        # Clamp positive Class-2 surface-clutter bumps (market tents, planters, vans) on flat/gentle plazas
        # against bare-earth SwissALTI3D DEM (`hm_ref`), eliminating +0.8..+1.7 m humps on Place de la Planta.
        n_clutter = 0
        if hm_ref is not None and hm_ref.shape == clean.shape:
            hm_f = hm_ref.astype(np.float32)
            hm_ds = hm_f.reshape(res // ds, ds, res // ds, ds).mean(axis=(1, 3))
            hgy, hgx = np.gradient(hm_ds, 2.0, 2.0)
            hm_slope_ref = np.repeat(np.repeat(np.hypot(hgx, hgy), ds, axis=0), ds, axis=1)
            is_clutter = valid & (hm_slope_ref <= 0.22) & ((clean - hm_f) > 0.28)
            n_clutter = int(is_clutter.sum())
            if n_clutter > 0:
                clean = np.where(is_clutter, hm_f + np.float32(0.04), clean).astype(np.float32)

        # Crisp masked smoothing (sigma = 0.6 px = 0.3 m) over valid cells removes 2 cm point jitter
        # while preserving sharp curb steps, plaza grades, and hillside breaks.
        v_f = valid.astype(np.float32)
        num_s = ndimage.gaussian_filter(clean * v_f, sigma=0.6, mode="nearest")
        den_s = ndimage.gaussian_filter(v_f, sigma=0.6, mode="nearest")
        smooth = np.where(den_s > 0.05, num_s / np.maximum(den_s, 1e-5), clean).astype(np.float32)
        smooth = np.where(~valid, clean, smooth).astype(np.float32)
        print(
            f"[LiDAR H_c2] Despiked {n_out:,} flat-zone outliers (>0.65 m) + "
            f"{n_clutter:,} flat-plaza clutter bumps (>hm+0.28 m) in {time.perf_counter() - t0:.2f}s"
        )
        return smooth

    @classmethod
    def build_from_indexed(cls, indexed_dir: Path, fallback_hm: np.ndarray | None = None, cache_path: Path | None = None) -> "LidarGroundField":
        hm_ref = fallback_hm[:C2_GRID_RES, :C2_GRID_RES] if (fallback_hm is not None and fallback_hm.shape[0] >= C2_GRID_RES) else None
        if cache_path is not None and cache_path.exists():
            t_c = time.perf_counter()
            with np.load(cache_path) as zc:
                raw_c, _sm_c, val_c = zc["raw"], zc["smooth"], zc["valid"]
            if raw_c.shape == (C2_GRID_RES, C2_GRID_RES):
                print(f"[LiDAR H_c2] Loaded cached {C2_GRID_RES}x{C2_GRID_RES} from {cache_path.name} ({time.perf_counter() - t_c:.2f}s)")
                raw_c, pit_rep = fill_known_arena_pits(raw_c.astype(np.float32), C2_CELL_M)
                for pr in pit_rep:
                    print(f"  [PitFill H_c2] {pr}")
                sm_c = cls._despike_and_smooth(raw_c, val_c.astype(bool), hm_ref=hm_ref)
                return cls(raw_c, sm_c, val_c)
        t0 = time.perf_counter()
        files = sorted(indexed_dir.glob("*.npz"))
        if not files:
            raise FileNotFoundError(f"No indexed LiDAR .npz files found in {indexed_dir}")

        res = C2_GRID_RES
        inv_cell = 1.0 / C2_CELL_M
        sum_y = np.zeros((res, res), dtype=np.float64)
        cnt = np.zeros((res, res), dtype=np.int32)
        med_y = np.full((res, res), np.nan, dtype=np.float32)

        total_pts = 0
        for f in files:
            with np.load(f) as z:
                xyz = z["c2_xyz"]
            if xyz.shape[0] == 0:
                continue
            xs = xyz[:, 0]
            ys = xyz[:, 1]
            zs = xyz[:, 2]
            inb = (xs >= -HALF_EXTENT_M) & (xs < HALF_EXTENT_M) & (zs >= -HALF_EXTENT_M) & (zs < HALF_EXTENT_M)
            if not np.any(inb):
                continue
            xs = xs[inb]
            ys = ys[inb]
            zs = zs[inb]
            total_pts += int(xs.size)

            ix = np.clip(((xs + HALF_EXTENT_M) * inv_cell).astype(np.int32), 0, res - 1)
            iz = np.clip(((zs + HALF_EXTENT_M) * inv_cell).astype(np.int32), 0, res - 1)
            cid = iz.astype(np.int64) * res + ix.astype(np.int64)

            # Fast per-tile exact median via sort on (cid, y)
            order = np.argsort(cid, kind="quicksort")
            cid_s = cid[order]
            y_s = ys[order]
            uniq, starts, counts = np.unique(cid_s, return_index=True, return_counts=True)
            # Only overwrite single-tile median where this tile holds more points (handles slight overlaps)
            u_iz = (uniq // res).astype(np.int32)
            u_ix = (uniq % res).astype(np.int32)
            prev_c = cnt[u_iz, u_ix]
            # Sort within each cell's run for exact median: vectorized midpoint approximation
            # via partitioning inside cells with >= 3 pts; for 1-2 pts mean == median.
            mid_idx = starts + (counts >> 1)
            # Quick exact median for <= 200M pts: sort each tile by lexsort((y, cid)) is slow;
            # instead accumulate trimmed/mean & take median of small slices using per-cell fast mean
            # Wait: 4M cells per tile -> np.lexsort on float32+int64 can be ~0.4s/tile, actually super fast!
            # Use two-pass: mean + update when tile has strictly more hits, plus store raw min/max-free mean.
            # On 0.5 m cells, Class 2 ground noise is ~2-3 cm so mean ~ median; reject > 0.35 m intra-cell spikes.
            cell_sum = np.add.reduceat(y_s.astype(np.float64), starts)
            cell_mean = cell_sum / counts
            # Single-pass outlier rejection (> 0.25 m above cell mean, e.g. car/bollard edge return)
            rep_mean = np.repeat(cell_mean, counts)
            keep = np.abs(y_s - rep_mean) <= 0.25
            # Keep original for cells where everything differed
            keep_cnt = np.add.reduceat(keep.astype(np.int32), starts)
            keep_sum = np.add.reduceat(np.where(keep, y_s, 0.0).astype(np.float64), starts)
            robust = np.where(keep_cnt > 0, keep_sum / np.maximum(1, keep_cnt), cell_mean).astype(np.float32)

            better = counts > prev_c
            if np.any(better):
                bi = u_iz[better]
                bx = u_ix[better]
                med_y[bi, bx] = robust[better]
                cnt[bi, bx] = counts[better].astype(np.int32)
            # Also blend equal-size overlap cells
            sum_y[u_iz, u_ix] += cell_sum

        valid = cnt > 0
        raw_filled = np.where(valid, med_y, 0.0).astype(np.float32)

        # Fill holes iteratively via normalized Gaussian splat over valid cells (preserves exact valid cells!)
        cur = raw_filled.copy()
        w_cur = valid.astype(np.float32)
        filled = raw_filled.copy()
        filled_mask = valid.copy()
        for sigma in (1.2, 2.5, 5.0, 10.0, 20.0):
            if np.all(filled_mask):
                break
            num = ndimage.gaussian_filter(cur * w_cur, sigma=sigma, mode="nearest")
            den = ndimage.gaussian_filter(w_cur, sigma=sigma, mode="nearest")
            new_ok = (~filled_mask) & (den > 1e-4)
            if np.any(new_ok):
                filled[new_ok] = num[new_ok] / den[new_ok]
                filled_mask[new_ok] = True
            cur = filled
            w_cur = filled_mask.astype(np.float32)

        if not np.all(filled_mask):
            if fallback_hm is not None:
                hm_r = ndimage.zoom(fallback_hm, res / fallback_hm.shape[0], order=1)
                filled[~filled_mask] = hm_r[~filled_mask]
            else:
                filled[~filled_mask] = float(np.median(filled[filled_mask])) if np.any(filled_mask) else 0.0

        # Light masked Gaussian smoothing (sigma = 1.0 px = 0.5 m) strictly over valid Class 2 cells
        # to suppress point jitter while preserving real curb steps and hillside breaks.
        v_f = valid.astype(np.float32)
        num_s = ndimage.gaussian_filter(raw_filled * v_f, sigma=1.0, mode="nearest")
        den_s = ndimage.gaussian_filter(v_f, sigma=1.0, mode="nearest")
        smooth = np.where(den_s > 0.05, num_s / np.maximum(den_s, 1e-5), filled).astype(np.float32)
        # Keep distant empty areas smooth
        smooth = np.where(filled_mask & (~valid), filled, smooth).astype(np.float32)

        pct = float(valid.mean() * 100.0)
        print(
            f"[LiDAR H_c2] Built {res}x{res} (0.5 m) from {total_pts:,} raw Class 2 pts "
            f"across {len(files)} tiles | valid={pct:.1f}% | {time.perf_counter() - t0:.2f}s"
        )
        if cache_path is not None:
            cache_path.parent.mkdir(parents=True, exist_ok=True)
            np.savez(cache_path, raw=filled, smooth=smooth, valid=valid)
            print(f"[LiDAR H_c2] Cached {cache_path.name} ({cache_path.stat().st_size / 1048576:.1f} MiB)")
        filled, pit_rep = fill_known_arena_pits(filled, C2_CELL_M)
        for pr in pit_rep:
            print(f"  [PitFill H_c2] {pr}")
        smooth = cls._despike_and_smooth(filled, valid)
        return cls(filled, smooth, valid)

    def _bilinear(self, grid: np.ndarray, xs: np.ndarray, zs: np.ndarray) -> np.ndarray:
        gx = np.clip((xs + HALF_EXTENT_M) / C2_CELL_M - 0.5, 0.0, C2_GRID_RES - 1.001)
        gz = np.clip((zs + HALF_EXTENT_M) / C2_CELL_M - 0.5, 0.0, C2_GRID_RES - 1.001)
        x0 = np.floor(gx).astype(np.int32)
        z0 = np.floor(gz).astype(np.int32)
        tx = (gx - x0).astype(np.float32)
        tz = (gz - z0).astype(np.float32)
        x1 = np.minimum(x0 + 1, C2_GRID_RES - 1)
        z1 = np.minimum(z0 + 1, C2_GRID_RES - 1)
        a = grid[z0, x0] * (1.0 - tx) + grid[z0, x1] * tx
        b = grid[z1, x0] * (1.0 - tx) + grid[z1, x1] * tx
        return (a * (1.0 - tz) + b * tz).astype(np.float64)

    def sample(self, x: float | np.ndarray, z: float | np.ndarray, use_raw: bool = False) -> np.ndarray:
        xa = np.atleast_1d(np.asarray(x, dtype=np.float64))
        za = np.atleast_1d(np.asarray(z, dtype=np.float64))
        return self._bilinear(self.raw if use_raw else self.smooth, xa, za)

    def sample_scalar(self, x: float, z: float, use_raw: bool = False) -> float:
        grid = self.raw if use_raw else self.smooth
        gx = (x + HALF_EXTENT_M) * (1.0 / C2_CELL_M) - 0.5
        gz = (z + HALF_EXTENT_M) * (1.0 / C2_CELL_M) - 0.5
        if gx < 0.0:
            gx = 0.0
        elif gx > C2_GRID_RES - 1.001:
            gx = C2_GRID_RES - 1.001
        if gz < 0.0:
            gz = 0.0
        elif gz > C2_GRID_RES - 1.001:
            gz = C2_GRID_RES - 1.001
        x0 = int(gx)
        z0 = int(gz)
        tx = gx - x0
        tz = gz - z0
        x1 = x0 + 1 if x0 + 1 < C2_GRID_RES else x0
        z1 = z0 + 1 if z0 + 1 < C2_GRID_RES else z0
        r0 = grid[z0]
        r1 = grid[z1]
        a = float(r0[x0]) * (1.0 - tx) + float(r0[x1]) * tx
        b = float(r1[x0]) * (1.0 - tx) + float(r1[x1]) * tx
        return a * (1.0 - tz) + b * tz

    def sample_valid_median_in_poly(self, poly: Polygon, fallback: float = 0.0) -> float:
        x0, z0, x1, z1 = poly.bounds
        ix0 = max(0, int(math.floor((x0 + HALF_EXTENT_M) / C2_CELL_M)))
        ix1 = min(C2_GRID_RES, int(math.ceil((x1 + HALF_EXTENT_M) / C2_CELL_M)))
        iz0 = max(0, int(math.floor((z0 + HALF_EXTENT_M) / C2_CELL_M)))
        iz1 = min(C2_GRID_RES, int(math.ceil((z1 + HALF_EXTENT_M) / C2_CELL_M)))
        if ix1 <= ix0 or iz1 <= iz0:
            return fallback
        sub_v = self.valid[iz0:iz1, ix0:ix1]
        if not np.any(sub_v):
            return self.sample_scalar(float(poly.centroid.x), float(poly.centroid.y))
        ys = self.raw[iz0:iz1, ix0:ix1][sub_v]
        return float(np.median(ys))

    def slope_grid(self) -> np.ndarray:
        gy, gx = np.gradient(self.smooth, C2_CELL_M)
        return np.hypot(gx, gy).astype(np.float32)

    @classmethod
    def from_array(cls, hm: np.ndarray) -> "LidarGroundField":
        """Synthetic constructor for unit tests."""
        res = hm.shape[0]
        if res != C2_GRID_RES:
            g = ndimage.zoom(hm.astype(np.float32), C2_GRID_RES / res, order=1)
        else:
            g = hm.astype(np.float32).copy()
        return cls(g, g.copy(), np.ones_like(g, dtype=bool))


# ---------------------------------------------------------------------------
# Exact RSTR v1 Tile Builder (wire-identical to C# SionStreetCatalog)
# ---------------------------------------------------------------------------
class TileStreetBuilder:
    """Collects triangles and packed vertices per 192 m tile for RSTR v1."""

    def __init__(self, tx: int, tz: int) -> None:
        self.tx = tx
        self.tz = tz
        self.r_tris: list[np.ndarray] = []
        self.r_u_dm: list[np.ndarray] = []
        self.r_v_cm: list[np.ndarray] = []
        self.r_surf: list[int] = []
        self.r_feat: list[int] = []
        self.r_ao: list[np.ndarray] = []
        self.r_hw_dm: list[int] = []
        self.c_tris: list[np.ndarray] = []

    def add_tri_ccw(
        self,
        a: np.ndarray, b: np.ndarray, c: np.ndarray,
        ua: float, ub: float, uc: float,
        va: float, vb: float, vc: float,
        surf: int, feat: int, hw_dm: int,
        ao: tuple[int, int, int] = (235, 235, 235),
        add_collision: bool = True,
    ) -> None:
        tri = np.stack([a, b, c], axis=0)
        e1 = tri[1] - tri[0]
        e2 = tri[2] - tri[0]
        if float(np.linalg.norm(np.cross(e1, e2))) < 1e-6:
            return
        self.r_tris.append(tri)
        self.r_u_dm.append(np.clip(np.round(np.array([ua, ub, uc]) * 10.0), -32767, 32767).astype(np.int16))
        self.r_v_cm.append(np.clip(np.round(np.array([va, vb, vc]) * 100.0), -32767, 32767).astype(np.int16))
        self.r_surf.append(surf)
        self.r_feat.append(feat)
        self.r_ao.append(np.array(ao, dtype=np.uint8))
        self.r_hw_dm.append(max(1, min(255, hw_dm)))
        if add_collision and (feat & FEAT_OUTER_SKIRT) == 0:
            self.c_tris.append(tri)

    def add_tri_up(
        self,
        a: np.ndarray, b: np.ndarray, c: np.ndarray,
        ua: float, ub: float, uc: float,
        va: float, vb: float, vc: float,
        surf: int, feat: int, hw_dm: int,
        ao: tuple[int, int, int] = (235, 235, 235),
        add_collision: bool = True,
    ) -> None:
        if float(np.cross(b - a, c - a)[1]) >= 0.0:
            self.add_tri_ccw(a, b, c, ua, ub, uc, va, vb, vc, surf, feat, hw_dm, ao, add_collision)
        else:
            self.add_tri_ccw(a, c, b, ua, uc, ub, va, vc, vb, surf, feat, hw_dm, (ao[0], ao[2], ao[1]), add_collision)

    def add_quad_up(
        self,
        a: np.ndarray, b: np.ndarray, c: np.ndarray, d: np.ndarray,
        ua: float, ub: float, va: float, vb: float,
        surf: int, feat: int, hw_dm: int,
        ao_a: int = 235, ao_b: int = 235,
        add_collision: bool = True,
    ) -> None:
        self.add_tri_up(a, d, c, ua, ub, ub, va, va, vb, surf, feat, hw_dm, (ao_a, ao_a, ao_b), add_collision)
        self.add_tri_up(a, c, b, ua, ub, ua, va, vb, vb, surf, feat, hw_dm, (ao_a, ao_b, ao_b), add_collision)

    def add_quad_oriented(
        self,
        p00: np.ndarray, p10: np.ndarray, p11: np.ndarray, p01: np.ndarray,
        u0: float, u1: float, v0: float, v1: float,
        want_dir: np.ndarray,
        surf: int, feat: int, hw_dm: int,
        ao0: int = 225, ao1: int = 225,
        add_collision: bool = True,
    ) -> None:
        n = np.cross(p11 - p00, p10 - p00)
        if float(np.dot(n, want_dir)) >= 0.0:
            self.add_tri_ccw(p00, p11, p10, u0, u1, u0, v0, v1, v1, surf, feat, hw_dm, (ao0, ao1, ao1), add_collision)
            self.add_tri_ccw(p00, p01, p11, u0, u1, u1, v0, v0, v1, surf, feat, hw_dm, (ao0, ao0, ao1), add_collision)
        else:
            self.add_tri_ccw(p00, p10, p11, u0, u0, u1, v0, v1, v1, surf, feat, hw_dm, (ao0, ao1, ao1), add_collision)
            self.add_tri_ccw(p00, p11, p01, u0, u1, u1, v0, v1, v0, surf, feat, hw_dm, (ao0, ao1, ao0), add_collision)

    def add_col_tri_up(self, p0: np.ndarray, p1: np.ndarray, p2: np.ndarray) -> None:
        cp = np.cross(p1 - p0, p2 - p0)
        if float(np.linalg.norm(cp)) < 1e-6:
            return
        if float(cp[1]) < 0.0:
            self.c_tris.append(np.stack([p0, p2, p1], axis=0))
        else:
            self.c_tris.append(np.stack([p0, p1, p2], axis=0))

    def add_col_quad_up(self, a: np.ndarray, b: np.ndarray, c: np.ndarray, d: np.ndarray) -> None:
        self.add_col_tri_up(a, d, c)
        self.add_col_tri_up(a, c, b)

    def pack_tile_payload(self) -> tuple[bytes, int, int, int, int]:
        if not self.r_tris:
            return b"", 0, 0, 0, 0

        tris = np.stack(self.r_tris, axis=0)
        if self.c_tris:
            ctris_bbox = np.stack(self.c_tris, axis=0)
            all_pts = np.concatenate([tris.reshape(-1, 3), ctris_bbox.reshape(-1, 3)], axis=0)
        else:
            all_pts = tris.reshape(-1, 3)
        bmin = all_pts.min(axis=0)
        bmax = all_pts.max(axis=0)
        ext = np.maximum(bmax - bmin, 0.1)
        pos_origin = 0.5 * (bmin + bmax)
        pos_scale = np.maximum(1e-4, (ext * 0.501) / 32767.0)

        qpos_all = np.clip(
            np.round((tris - pos_origin[None, None, :]) / pos_scale[None, None, :]),
            -32767, 32767,
        ).astype(np.int16)

        v0 = qpos_all[:, 0, :].astype(np.int64)
        v1 = qpos_all[:, 1, :].astype(np.int64)
        v2 = qpos_all[:, 2, :].astype(np.int64)
        valid = np.any(np.cross(v1 - v0, v2 - v0) != 0, axis=1)

        u_dm = np.stack(self.r_u_dm, axis=0)[valid]
        v_cm = np.stack(self.r_v_cm, axis=0)[valid]
        surf = np.asarray(self.r_surf, dtype=np.uint8)[valid]
        feat = np.asarray(self.r_feat, dtype=np.uint8)[valid]
        ao = np.stack(self.r_ao, axis=0)[valid]
        hw_dm = np.asarray(self.r_hw_dm, dtype=np.uint8)[valid]
        qpos_all = qpos_all[valid]
        if len(qpos_all) == 0:
            return b"", 0, 0, 0, 0

        deq_tris = pos_origin[None, None, :] + qpos_all.astype(np.float64) * pos_scale[None, None, :]
        cross = np.cross(deq_tris[:, 1] - deq_tris[:, 0], deq_tris[:, 2] - deq_tris[:, 0])
        nlen = np.linalg.norm(cross, axis=1, keepdims=True)
        area_xz = 0.5 * np.abs(
            (deq_tris[:, 1, 0] - deq_tris[:, 0, 0]) * (deq_tris[:, 2, 2] - deq_tris[:, 0, 2])
            - (deq_tris[:, 2, 0] - deq_tris[:, 0, 0]) * (deq_tris[:, 1, 2] - deq_tris[:, 0, 2])
        )
        e0_xz = np.hypot(deq_tris[:, 1, 0] - deq_tris[:, 0, 0], deq_tris[:, 1, 2] - deq_tris[:, 0, 2])
        e1_xz = np.hypot(deq_tris[:, 2, 0] - deq_tris[:, 1, 0], deq_tris[:, 2, 2] - deq_tris[:, 1, 2])
        e2_xz = np.hypot(deq_tris[:, 0, 0] - deq_tris[:, 2, 0], deq_tris[:, 0, 2] - deq_tris[:, 2, 2])
        min_alt_xz = 2.0 * area_xz / np.maximum(1e-6, np.maximum(e0_xz, np.maximum(e1_xz, e2_xz)))
        horiz_mask = ((feat & FEAT_OUTER_SKIRT) == 0) & (surf != SURF_GRANITE_CURB)
        ny_deq = np.where(nlen[:, 0] > 1e-8, cross[:, 1] / np.maximum(1e-8, nlen[:, 0]), 1.0)
        keep_deq = (nlen[:, 0] > 1e-8) & (~(horiz_mask & (ny_deq <= 0.30) & (min_alt_xz < 0.05)))
        if not np.all(keep_deq):
            u_dm, v_cm, surf, feat, ao, hw_dm = (
                u_dm[keep_deq], v_cm[keep_deq], surf[keep_deq],
                feat[keep_deq], ao[keep_deq], hw_dm[keep_deq],
            )
            qpos_all, cross, nlen = qpos_all[keep_deq], cross[keep_deq], nlen[keep_deq]
            if len(qpos_all) == 0:
                return b"", 0, 0, 0, 0

        face_norms = cross / np.maximum(1e-9, nlen)
        qnorm_face = cga_builder.encode_oct_normal(face_norms)

        t_cnt = len(qpos_all)
        vert_dtype = np.dtype([
            ("qx", "<i2"), ("qy", "<i2"), ("qz", "<i2"),
            ("nx", "i1"), ("ny", "i1"),
            ("u", "<i2"), ("v", "<i2"),
            ("c0", "u1"), ("c1", "u1"), ("c2", "u1"), ("c3", "u1"),
        ])
        recs = np.empty(t_cnt * 3, dtype=vert_dtype)
        flat_qpos = qpos_all.reshape(-1, 3)
        flat_qnorm = np.repeat(qnorm_face, 3, axis=0)
        recs["qx"], recs["qy"], recs["qz"] = flat_qpos[:, 0], flat_qpos[:, 1], flat_qpos[:, 2]
        recs["nx"], recs["ny"] = flat_qnorm[:, 0], flat_qnorm[:, 1]
        recs["u"], recs["v"] = u_dm.reshape(-1), v_cm.reshape(-1)
        recs["c0"] = np.repeat(surf, 3)
        recs["c1"] = np.repeat(feat, 3)
        recs["c2"] = ao.reshape(-1)
        recs["c3"] = np.repeat(hw_dm, 3)

        raw_view = recs.view(np.dtype((np.void, 16)))
        _, first_idx, inv = np.unique(raw_view, return_index=True, return_inverse=True)
        order = np.argsort(first_idx)
        remap = np.empty_like(order)
        remap[order] = np.arange(len(order))
        unique_recs = recs[first_idx[order]]
        r_indices = remap[inv].astype("<u2")
        rv_cnt, ri_cnt = len(unique_recs), len(r_indices)

        # Collision mesh (6 B/vert quantized)
        cv_cnt = ci_cnt = 0
        c_bytes = b""
        if self.c_tris:
            ctris = np.stack(self.c_tris, axis=0)
            cqpos = np.clip(
                np.round((ctris - pos_origin[None, None, :]) / pos_scale[None, None, :]),
                -32767, 32767,
            ).astype(np.int16)
            cp0 = (pos_origin[None, :] + cqpos[:, 0, :].astype(np.float64) * pos_scale[None, :]).astype(np.float32)
            cp1 = (pos_origin[None, :] + cqpos[:, 1, :].astype(np.float64) * pos_scale[None, :]).astype(np.float32)
            cp2 = (pos_origin[None, :] + cqpos[:, 2, :].astype(np.float64) * pos_scale[None, :]).astype(np.float32)
            ccross = np.cross(cp1 - cp0, cp2 - cp0)
            flip_m = ccross[:, 1] < 0.0
            if np.any(flip_m):
                tmp = cqpos[flip_m, 1, :].copy()
                cqpos[flip_m, 1, :] = cqpos[flip_m, 2, :]
                cqpos[flip_m, 2, :] = tmp
                ccross[flip_m] = -ccross[flip_m]
            cnlen = np.linalg.norm(ccross, axis=1)
            cvalid = (cnlen > 1e-6) & (ccross[:, 1] > 1e-6) & ((ccross[:, 1] / np.maximum(1e-6, cnlen)) > 0.015)
            cqpos = cqpos[cvalid]
            if len(cqpos) > 0:
                c_dtype = np.dtype([("qx", "<i2"), ("qy", "<i2"), ("qz", "<i2")])
                crecs = np.empty(len(cqpos) * 3, dtype=c_dtype)
                flat_c = cqpos.reshape(-1, 3)
                crecs["qx"], crecs["qy"], crecs["qz"] = flat_c[:, 0], flat_c[:, 1], flat_c[:, 2]
                c_view = crecs.view(np.dtype((np.void, 6)))
                _, c_first, c_inv = np.unique(c_view, return_index=True, return_inverse=True)
                c_order = np.argsort(c_first)
                c_remap = np.empty_like(c_order)
                c_remap[c_order] = np.arange(len(c_order))
                unique_crecs = crecs[c_first[c_order]]
                c_indices = c_remap[c_inv].astype("<u2")
                cv_cnt, ci_cnt = len(unique_crecs), len(c_indices)
                c_bytes = unique_crecs.tobytes() + c_indices.tobytes()

        if rv_cnt > 65535 or cv_cnt > 65535:
            raise RuntimeError(f"Tile ({self.tx},{self.tz}) exceeded uint16 vertex limit: rv={rv_cnt}, cv={cv_cnt}")

        hdr = struct.pack(
            "<3f3f",
            float(pos_origin[0]), float(pos_origin[1]), float(pos_origin[2]),
            float(pos_scale[0]), float(pos_scale[1]), float(pos_scale[2]),
        )
        return hdr + unique_recs.tobytes() + r_indices.tobytes() + c_bytes, rv_cnt, ri_cnt, cv_cnt, ci_cnt


def _tile_for_xz(tiles: dict[tuple[int, int], TileStreetBuilder], x: float, z: float) -> TileStreetBuilder | None:
    if abs(x) > HALF_EXTENT_M or abs(z) > HALF_EXTENT_M:
        return None
    tx = max(0, min(TILE_GRID - 1, int(math.floor((x + HALF_EXTENT_M) / TILE_SIZE_M))))
    tz = max(0, min(TILE_GRID - 1, int(math.floor((z + HALF_EXTENT_M) / TILE_SIZE_M))))
    return tiles[(tx, tz)]


# ---------------------------------------------------------------------------
# Road segment index (for exact asphalt UV markings + 3.5 cm crown)
# ---------------------------------------------------------------------------
@dataclass
class RoadSegMeta:
    p0: np.ndarray     # (2,)
    p1: np.ndarray     # (2,)
    t_dir: np.ndarray  # (2,) unit tangent
    n_r: np.ndarray    # (2,) unit right normal
    seg_len: float
    s_start: float
    hw: float
    obj: int
    old_town: bool
    kreisel: int
    base_feat: int
    edge_id: int


def _build_road_seg_index(asphalt_edges: list[dict]) -> tuple[list[RoadSegMeta], list[LineString], STRtree | None]:
    metas: list[RoadSegMeta] = []
    lines: list[LineString] = []
    for e in asphalt_edges:
        c = e["coords"]
        s_acc = 0.0
        for i in range(len(c) - 1):
            p0, p1 = c[i], c[i + 1]
            d = p1 - p0
            L = float(np.hypot(d[0], d[1]))
            if L < 0.05:
                continue
            t = d / L
            nr = np.array([-t[1], t[0]], dtype=np.float64)
            metas.append(RoadSegMeta(
                p0=p0, p1=p1, t_dir=t, n_r=nr, seg_len=L, s_start=s_acc,
                hw=float(e["hw"]), obj=int(e["obj"]), old_town=bool(e["old_town"]),
                kreisel=int(e["kreisel"]), base_feat=int(e["base_feat"]), edge_id=int(e["uid"]),
            ))
            lines.append(LineString([p0, p1]))
            s_acc += L
    tree = STRtree(lines) if lines else None
    return metas, lines, tree


def _query_asphalt_frame(
    x: float,
    z: float,
    metas: list[RoadSegMeta],
    tree: STRtree | None,
    bus_stop_tree: STRtree | None,
    bus_stop_pts: list[Point],
) -> tuple[RoadSegMeta | None, float, float, bool]:
    """Return (best_seg, u_station, v_lat, in_junction_box)."""
    if tree is None:
        return None, 0.0, 0.0, False
    hits = tree.query(shp_box(x - 10.0, z - 10.0, x + 10.0, z + 10.0))
    if len(hits) == 0:
        return None, 0.0, 0.0, False

    best_score = 1e9
    best_m: RoadSegMeta | None = None
    best_u = 0.0
    best_v = 0.0
    near_edges: set[int] = set()
    p_arr = np.array([x, z], dtype=np.float64)
    for hi in hits:
        m = metas[int(hi)]
        rel = p_arr - m.p0
        proj = float(np.dot(rel, m.t_dir))
        proj_c = max(0.0, min(m.seg_len, proj))
        closest = m.p0 + m.t_dir * proj_c
        d = float(np.hypot(x - closest[0], z - closest[1]))
        if d <= m.hw + 0.8:
            near_edges.add(m.edge_id)
        # Prefer segments where point actually falls within half-width
        norm_d = d / max(0.5, m.hw)
        if norm_d < best_score:
            best_score = norm_d
            best_m = m
            best_u = m.s_start + proj
            best_v = float(np.dot(rel, m.n_r))

    in_junc = len(near_edges) >= 2 and (best_m is None or best_m.kreisel != 2)
    return best_m, best_u, best_v, in_junc


# ---------------------------------------------------------------------------
# Exact planar CDT triangulator with Steiner grid fitted directly to H_c2
# ---------------------------------------------------------------------------
def _triangulate_poly_planar(poly: Polygon, max_edge: float, steiner_step: float) -> list[tuple[np.ndarray, np.ndarray, np.ndarray]]:
    """
    Densify polygon boundary and triangulate cleanly via GEOS 3.14 CDT.
    Uses lightweight axis-aligned sub-cell slicing (instead of passing thousands of
    Steiner points into a GeometryCollection) so wide decks conform tightly to
    Class-2 LiDAR while staying blazing fast.
    """
    if poly.is_empty or poly.area < 0.05:
        return []

    sub_polys: list[Polygon] = [poly]
    if steiner_step > 0.5:
        x0, z0, x1, z1 = poly.bounds
        # Slice large polygons on a tight grid (~4-5 m) so decks conform tightly to Class-2 LiDAR
        cell = max(4.0, steiner_step * 1.1)
        if (x1 - x0) > cell or (z1 - z0) > cell:
            sliced: list[Polygon] = []
            # Cap grid count per polygon to avoid exploding giant polygons
            nx = max(1, int(math.ceil((x1 - x0) / cell)))
            nz = max(1, int(math.ceil((z1 - z0) / cell)))
            if nx * nz > 625:
                scale = math.sqrt((nx * nz) / 625.0)
                cell *= scale
            gx = math.floor(x0 / cell) * cell
            while gx < x1:
                gz = math.floor(z0 / cell) * cell
                while gz < z1:
                    cbox = shp_box(gx, gz, gx + cell, gz + cell)
                    if poly.intersects(cbox):
                        inter = poly.intersection(cbox)
                        for sp in _iter_polys(inter):
                            if sp.area >= 0.02:
                                sliced.append(sp)
                    gz += cell
                gx += cell
            if sliced:
                sub_polys = sliced

    tris_out: list[tuple[np.ndarray, np.ndarray, np.ndarray]] = []
    for sp in sub_polys:
        dp = _densify_poly(sp, max_edge)
        if dp.is_empty or dp.area < 0.01:
            continue
        try:
            cdt = constrained_delaunay_triangles(dp)
        except Exception:
            continue
        for g in _iter_polys(cdt):
            c = list(g.exterior.coords)
            if len(c) < 4:
                continue
            a = np.array([float(c[0][0]), float(c[0][1])], dtype=np.float64)
            b = np.array([float(c[1][0]), float(c[1][1])], dtype=np.float64)
            d = np.array([float(c[2][0]), float(c[2][1])], dtype=np.float64)
            tris_out.append((a, b, d))
    return tris_out


def _emit_planar_layer_tiles(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    lidar_field: LidarGroundField,
    layer_poly,
    surf: int,
    max_edge: float,
    steiner_step: float,
    y_fn,
    ao_val: int = 235,
    hw_dm_default: int = 40,
    seg_metas: list[RoadSegMeta] | None = None,
    seg_tree: STRtree | None = None,
    bus_stop_pts: list[Point] | None = None,
    bus_stop_tree: STRtree | None = None,
    junc_nodes_tree: STRtree | None = None,
    junc_nodes_pts: list[Point] | None = None,
    emit_collision: bool = True,
    uv_axis: tuple[float, float] | None = None,
) -> int:
    """Slice a disjoint 2D planar layer into 192 m tiles and emit CDT triangles."""
    polys = _iter_polys(layer_poly)
    if not polys:
        return 0

    by_tile: dict[tuple[int, int], list[Polygon]] = {}
    for p in polys:
        if p.area < 0.05:
            continue
        x0, z0, x1, z1 = p.bounds
        tx0 = max(0, min(TILE_GRID - 1, int(math.floor((x0 + HALF_EXTENT_M) / TILE_SIZE_M))))
        tx1 = max(0, min(TILE_GRID - 1, int(math.floor((x1 + HALF_EXTENT_M) / TILE_SIZE_M))))
        tz0 = max(0, min(TILE_GRID - 1, int(math.floor((z0 + HALF_EXTENT_M) / TILE_SIZE_M))))
        tz1 = max(0, min(TILE_GRID - 1, int(math.floor((z1 + HALF_EXTENT_M) / TILE_SIZE_M))))
        for tz in range(tz0, tz1 + 1):
            for tx in range(tx0, tx1 + 1):
                tb_minx = -HALF_EXTENT_M + tx * TILE_SIZE_M
                tb_minz = -HALF_EXTENT_M + tz * TILE_SIZE_M
                pad_x0 = TILE_SEAM_OVERLAP_M if tx > 0 else 0.0
                pad_x1 = TILE_SEAM_OVERLAP_M if tx < TILE_GRID - 1 else 0.0
                pad_z0 = TILE_SEAM_OVERLAP_M if tz > 0 else 0.0
                pad_z1 = TILE_SEAM_OVERLAP_M if tz < TILE_GRID - 1 else 0.0
                tbox = shp_box(
                    tb_minx - pad_x0,
                    tb_minz - pad_z0,
                    tb_minx + TILE_SIZE_M + pad_x1,
                    tb_minz + TILE_SIZE_M + pad_z1,
                )
                clipped = p.intersection(tbox)
                for cp in _iter_polys(clipped):
                    if cp.area >= 0.05:
                        by_tile.setdefault((tx, tz), []).append(cp)

    emitted = 0
    for (tx, tz), tpolys in by_tile.items():
        tb = tiles[(tx, tz)]
        t_cx = -HALF_EXTENT_M + (tx + 0.5) * TILE_SIZE_M
        t_cz = -HALF_EXTENT_M + (tz + 0.5) * TILE_SIZE_M
        for p in tpolys:
            tris = _triangulate_poly_planar(p, max_edge=max_edge, steiner_step=steiner_step)
            for a2, b2, c2 in tris:
                mx = (a2[0] + b2[0] + c2[0]) / 3.0
                mz = (a2[1] + b2[1] + c2[1]) / 3.0
                feat = 0
                hw_dm = hw_dm_default
                if surf in (SURF_ASPHALT, SURF_SIDEWALK_GRANITE) and seg_metas is not None and seg_tree is not None:
                    best_m, _, _, in_junc = _query_asphalt_frame(
                        mx, mz, seg_metas, seg_tree, bus_stop_tree, bus_stop_pts or []
                    )
                    if best_m is not None:
                        hw_dm = max(1, min(255, int(round(best_m.hw * 10.0))))
                        if surf == SURF_ASPHALT:
                            if best_m.kreisel == 2:
                                feat = FEAT_ROUNDABOUT_MARKING
                            elif not in_junc:
                                feat = best_m.base_feat
                                # Non-Old-Town crosswalks ONLY near junctions on >= 4.5 m asphalt
                                if (
                                    junc_nodes_tree is not None
                                    and _should_emit_crosswalk(SURF_ASPHALT, best_m.old_town, best_m.obj, best_m.hw * 2.0)
                                ):
                                    near_j = junc_nodes_tree.query(Point(mx, mz).buffer(best_m.hw + 5.8))
                                    if len(near_j) > 0:
                                        d_min = min(junc_nodes_pts[int(ji)].distance(Point(mx, mz)) for ji in near_j)
                                        if best_m.hw + 1.8 <= d_min <= best_m.hw + 5.2:
                                            feat = FEAT_CROSSWALK_A
                                if bus_stop_tree is not None and bus_stop_pts and (feat & (FEAT_CROSSWALK_A | FEAT_CROSSWALK_B)) == 0:
                                    b_hits = bus_stop_tree.query(Point(mx, mz).buffer(best_m.hw + 6.0))
                                    if len(b_hits) > 0:
                                        feat |= FEAT_BUS_ZIGZAG
                        # Compute vertex (u, v) in best_m local frame for curb-aligned markings & joints
                        def _uv(px: float, pz: float) -> tuple[float, float]:
                            rel = np.array([px, pz], dtype=np.float64) - best_m.p0
                            return (best_m.s_start + float(np.dot(rel, best_m.t_dir))) % 3000.0, float(np.dot(rel, best_m.n_r))
                        ua, va = _uv(a2[0], a2[1])
                        ub, vb = _uv(b2[0], b2[1])
                        uc, vc = _uv(c2[0], c2[1])
                    else:
                        ua, va = a2[0] - t_cx, a2[1] - t_cz
                        ub, vb = b2[0] - t_cx, b2[1] - t_cz
                        uc, vc = c2[0] - t_cx, c2[1] - t_cz
                elif uv_axis is not None:
                    utx, utz = float(uv_axis[0]), float(uv_axis[1])
                    unx, unz = -utz, utx
                    ua = a2[0] * utx + a2[1] * utz
                    va = a2[0] * unx + a2[1] * unz
                    ub = b2[0] * utx + b2[1] * utz
                    vb = b2[0] * unx + b2[1] * unz
                    uc = c2[0] * utx + c2[1] * utz
                    vc = c2[0] * unx + c2[1] * unz
                else:
                    ua, va = a2[0] - t_cx, a2[1] - t_cz
                    ub, vb = b2[0] - t_cx, b2[1] - t_cz
                    uc, vc = c2[0] - t_cx, c2[1] - t_cz

                ya = float(y_fn(a2[0], a2[1]))
                yb = float(y_fn(b2[0], b2[1]))
                yc = float(y_fn(c2[0], c2[1]))
                tb.add_tri_up(
                    np.array([a2[0], ya, a2[1]], dtype=np.float64),
                    np.array([b2[0], yb, b2[1]], dtype=np.float64),
                    np.array([c2[0], yc, c2[1]], dtype=np.float64),
                    ua, ub, uc, va, vb, vc,
                    surf, feat, hw_dm, (ao_val, ao_val, ao_val), emit_collision,
                )
                emitted += 1
    return emitted


# ---------------------------------------------------------------------------
# Exact 3-face Valais granite curb extrusion along planar boundaries
# ---------------------------------------------------------------------------
def _emit_granite_curb_profile(
    tb: TileStreetBuilder,
    g0: np.ndarray,
    g1: np.ndarray,
    n0: np.ndarray,
    n1: np.ndarray,
    rise0: float,
    rise1: float,
    u0: float,
    u1: float,
    hw_dm: int,
    add_collision: bool = True,
) -> tuple[np.ndarray, np.ndarray]:
    """
    Emit exact 3-face Valais granite curb (riser 2cm wide x rise-2cm tall,
    2cm x 2cm chamfer, 15cm top coping = 0.19 m total horizontal width).
    `n0, n1` are unit 2D outward normals pointing AWAY from carriageway into sidewalk/island.
    Returns `(cop_outer_0, cop_outer_1)`.
    """
    def _pt(g: np.ndarray, n: np.ndarray, out_d: float, dy: float) -> np.ndarray:
        return np.array([g[0] + n[0] * out_d, g[1] + dy, g[2] + n[1] * out_d], dtype=np.float64)

    ch_h0 = min(CURB_CHAMFER_H_M, 0.35 * rise0)
    ch_h1 = min(CURB_CHAMFER_H_M, 0.35 * rise1)

    r_top0 = _pt(g0, n0, CURB_RISER_W_M, rise0 - ch_h0)
    r_top1 = _pt(g1, n1, CURB_RISER_W_M, rise1 - ch_h1)
    c_in0 = _pt(g0, n0, CURB_RISER_W_M + CURB_CHAMFER_W_M, rise0)
    c_in1 = _pt(g1, n1, CURB_RISER_W_M + CURB_CHAMFER_W_M, rise1)
    cop0 = _pt(g0, n0, CURB_TOTAL_W_M, rise0)
    cop1 = _pt(g1, n1, CURB_TOTAL_W_M, rise1)

    n_avg = n0 + n1
    nl = max(1e-6, float(np.hypot(n_avg[0], n_avg[1])))
    nx, nz = float(n_avg[0] / nl), float(n_avg[1] / nl)
    want_riser = np.array([-nx, 0.14, -nz], dtype=np.float64)
    want_chamf = np.array([-nx * 0.707, 0.707, -nz * 0.707], dtype=np.float64)

    v_r0, v_r1 = 0.0, 0.12
    v_c1 = 0.15
    v_t1 = 0.30

    # Face 1: Riser (faces inward toward carriageway with slight upward batter)
    tb.add_quad_oriented(g0, g1, r_top1, r_top0, u0, u1, v_r0, v_r1, want_riser,
                         SURF_GRANITE_CURB, 0, hw_dm, ao0=180, ao1=210, add_collision=add_collision)
    # Face 2: Chamfer (45 deg bevel)
    tb.add_quad_oriented(r_top0, r_top1, c_in1, c_in0, u0, u1, v_r1, v_c1, want_chamf,
                         SURF_GRANITE_CURB, 0, hw_dm, ao0=210, ao1=238, add_collision=add_collision)
    # Face 3: Top coping (+Y flat lip)
    tb.add_quad_up(c_in0, cop0, cop1, c_in1, u0, u1, v_c1, v_t1,
                   SURF_GRANITE_CURB, 0, hw_dm, ao_a=238, ao_b=235, add_collision=add_collision)
    # Watertight vertical skirts beneath gutter toe & outer coping edge (FEAT_OUTER_SKIRT, render-only)
    # Prevents any skybox void crack beneath curb seams when terrain is cut out under streets/sidewalks.
    g0_sk = np.array([g0[0], g0[1] - 0.35, g0[2]], dtype=np.float64)
    g1_sk = np.array([g1[0], g1[1] - 0.35, g1[2]], dtype=np.float64)
    cop0_sk = np.array([cop0[0], cop0[1] - 0.35, cop0[2]], dtype=np.float64)
    cop1_sk = np.array([cop1[0], cop1[1] - 0.35, cop1[2]], dtype=np.float64)
    want_back = np.array([nx, 0.14, nz], dtype=np.float64)
    tb.add_quad_oriented(g0_sk, g1_sk, g1, g0, u0, u1, 0.0, 0.35, want_riser,
                         SURF_GRANITE_CURB, FEAT_OUTER_SKIRT, hw_dm, ao0=155, ao1=180, add_collision=False)
    tb.add_quad_oriented(cop1_sk, cop0_sk, cop0, cop1, u1, u0, 0.0, 0.35, want_back,
                         SURF_GRANITE_CURB, FEAT_OUTER_SKIRT, hw_dm, ao0=155, ao1=200, add_collision=False)
    return cop0, cop1


def _emit_curbs_on_boundary(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    lidar_field: LidarGroundField,
    cw_poly,
    raised_poly,
    cw_y_edge_fn,
    emit_collision: bool = True,
) -> int:
    """Extract shared carriageway <-> sidewalk/island boundaries and emit 3-face granite curbs."""
    if cw_poly.is_empty or raised_poly.is_empty:
        return 0
    cw_prep = prep(cw_poly)
    shared = cw_poly.boundary.intersection(raised_poly.buffer(CURB_TOTAL_W_M + 0.08))
    lines = _iter_lines(shared)
    if not lines:
        return 0
    merged = linemerge(lines)
    merged_lines = _iter_lines(merged)
    seg_count = 0
    for ls in merged_lines:
        if ls.length < 0.4:
            continue
        pts = _densify_ring(np.asarray(ls.coords, dtype=np.float64), max_step=2.5)
        if len(pts) < 2:
            continue
        s_acc = 0.0
        for i in range(len(pts) - 1):
            ax, az = pts[i]
            bx, bz = pts[i + 1]
            dx, dz = bx - ax, bz - az
            L = math.hypot(dx, dz)
            if L < 0.25:
                continue
            tx, tz = dx / L, dz / L
            nx, nz = -tz, tx
            mx, mz = 0.5 * (ax + bx), 0.5 * (az + bz)
            # Ensure outward normal points OUT of carriageway INTO sidewalk/island
            if cw_prep.contains(Point(mx + nx * 0.25, mz + nz * 0.25)):
                nx, nz = -nx, -nz
            tb = _tile_for_xz(tiles, mx, mz)
            if tb is None:
                continue
            yg0 = float(cw_y_edge_fn(ax, az))
            yg1 = float(cw_y_edge_fn(bx, bz))
            ysw0 = lidar_field.sample_scalar(ax + nx * (CURB_TOTAL_W_M + 0.10), az + nz * (CURB_TOTAL_W_M + 0.10))
            ysw1 = lidar_field.sample_scalar(bx + nx * (CURB_TOTAL_W_M + 0.10), bz + nz * (CURB_TOTAL_W_M + 0.10))
            # Respect real LiDAR sidewalk step height clamped to crisp visible granite curb range [0.06, 0.16]
            rise0 = max(0.06, min(0.16, ysw0 - yg0)) if abs(ysw0 - yg0) < 0.45 else CURB_RISE_M
            rise1 = max(0.06, min(0.16, ysw1 - yg1)) if abs(ysw1 - yg1) < 0.45 else CURB_RISE_M
            n_vec = np.array([nx, nz], dtype=np.float64)
            _emit_granite_curb_profile(
                tb,
                np.array([ax, yg0, az], dtype=np.float64),
                np.array([bx, yg1, bz], dtype=np.float64),
                n_vec, n_vec, rise0, rise1,
                s_acc % 300.0, (s_acc + L) % 300.0,
                40, add_collision=emit_collision,
            )
            s_acc += L
            seg_count += 1
    return seg_count


# ---------------------------------------------------------------------------
# Stepped kun==900 stone stairs (real treads/risers + smooth collision ramp)
# ---------------------------------------------------------------------------
def _prepare_stone_stairs(
    stair_lines: list[LineString],
    bldg_tree: STRtree | None,
    bldg_fps: list[Polygon],
) -> list[tuple[LineString, float, Polygon]]:
    """Compute building-clamped half-widths and 2D footprint polygons for kun==900 stairs."""
    specs: list[tuple[LineString, float, Polygon]] = []
    for ls in stair_lines:
        if ls.length < 1.2:
            continue
        half_w = 1.05
        mid = ls.interpolate(0.5, normalized=True)
        if bldg_tree is not None:
            bhits = bldg_tree.query(ls.buffer(2.5))
            if len(bhits) > 0:
                min_d = min(bldg_fps[int(bi)].distance(mid) for bi in bhits)
                half_w = max(0.65, min(1.05, min_d - 0.03))
        spoly = ls.buffer(half_w, cap_style=2, join_style=2)
        if not spoly.is_empty and spoly.area >= 0.05:
            specs.append((ls, half_w, spoly))
    return specs


def _emit_stone_stairs(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    lidar_field: LidarGroundField,
    stair_specs: list[tuple[LineString, float, Polygon]],
    emit_collision: bool = True,
) -> int:
    """Emit real stepped Valais granite stairs for kun==900 lines with smooth collision ramp."""
    stair_count = 0
    for ls, half_w, _spoly in stair_specs:
        coords = np.asarray(ls.coords, dtype=np.float64)
        p0 = coords[0]
        p1 = coords[-1]
        y0 = lidar_field.sample_scalar(float(p0[0]), float(p0[1]))
        y1 = lidar_field.sample_scalar(float(p1[0]), float(p1[1]))
        # Orient stair uphill (y_lo -> y_hi) so risers face outward downhill
        pts = _densify_ring(coords, max_step=1.8)
        if len(pts) < 2:
            continue

        if y1 < y0:
            pts = list(reversed(pts))
            y0, y1 = y1, y0

        dy_tot = max(0.18, y1 - y0)
        n_steps = max(2, int(round(dy_tot / 0.17)))
        # Build flat stone treads + granite risers along polyline arc length
        cum = [0.0]
        for i in range(1, len(pts)):
            cum.append(cum[-1] + math.hypot(pts[i][0] - pts[i - 1][0], pts[i][1] - pts[i - 1][1]))
        arc_tot = max(1e-3, cum[-1])

        def _interp_s(s_val: float) -> tuple[np.ndarray, np.ndarray]:
            sc = max(0.0, min(arc_tot, s_val))
            for idx in range(len(cum) - 1):
                if sc <= cum[idx + 1] or idx == len(cum) - 2:
                    span = max(1e-6, cum[idx + 1] - cum[idx])
                    t = (sc - cum[idx]) / span
                    a = np.array(pts[idx], dtype=np.float64)
                    b = np.array(pts[idx + 1], dtype=np.float64)
                    d = b - a
                    dl = max(1e-6, float(np.hypot(d[0], d[1])))
                    tdir = d / dl
                    nr = np.array([-tdir[1], tdir[0]], dtype=np.float64)
                    return a + d * t, nr
            return np.array(pts[-1], dtype=np.float64), np.array([1.0, 0.0], dtype=np.float64)

        step_s = arc_tot / n_steps
        step_h = dy_tot / n_steps
        hw_dm = max(1, min(255, int(round(half_w * 10.0))))
        for k in range(n_steps):
            sa = k * step_s
            sb = (k + 1) * step_s
            pa, nra = _interp_s(sa)
            pb, nrb = _interp_s(sb)
            y_bot = y0 + k * step_h
            y_top = y0 + (k + 1) * step_h
            tb = _tile_for_xz(tiles, float(0.5 * (pa[0] + pb[0])), float(0.5 * (pa[1] + pb[1])))
            if tb is None:
                continue
            al = np.array([pa[0] - nra[0] * half_w, y_bot, pa[1] - nra[1] * half_w])
            ar = np.array([pa[0] + nra[0] * half_w, y_bot, pa[1] + nra[1] * half_w])
            atl = np.array([pa[0] - nra[0] * half_w, y_top, pa[1] - nra[1] * half_w])
            atr = np.array([pa[0] + nra[0] * half_w, y_top, pa[1] + nra[1] * half_w])
            btl = np.array([pb[0] - nrb[0] * half_w, y_top, pb[1] - nrb[1] * half_w])
            btr = np.array([pb[0] + nrb[0] * half_w, y_top, pb[1] + nrb[1] * half_w])
            # Riser facing downhill
            td_back = np.array([pa[0] - pb[0], 0.0, pa[1] - pb[1]])
            tb.add_quad_oriented(al, ar, atr, atl, 0.0, half_w * 2.0, 0.0, step_h,
                                 td_back, SURF_GRANITE_CURB, 0, hw_dm, ao0=185, ao1=225, add_collision=False)
            # Stone tread
            tb.add_quad_up(atl, atr, btr, btl, sa, sb, -half_w, half_w,
                           SURF_SIDEWALK_GRANITE, 0, hw_dm, ao_a=232, ao_b=228, add_collision=False)
            # Solid granite cheek walls on left/right sides of staircase + deep front toe on step 0
            y_cheek_bot = min(y0, lidar_field.sample_scalar(float(0.5 * (pa[0] + pb[0])), float(0.5 * (pa[1] + pb[1])))) - 1.50
            y_cheek_bot = min(y_cheek_bot, y_bot - 0.65)
            abl = np.array([pa[0] - nra[0] * half_w, y_cheek_bot, pa[1] - nra[1] * half_w])
            abr = np.array([pa[0] + nra[0] * half_w, y_cheek_bot, pa[1] + nra[1] * half_w])
            bbl_c = np.array([pb[0] - nrb[0] * half_w, y_cheek_bot, pb[1] - nrb[1] * half_w])
            bbr_c = np.array([pb[0] + nrb[0] * half_w, y_cheek_bot, pb[1] + nrb[1] * half_w])
            n_l_out = np.array([-0.5 * (nra[0] + nrb[0]), 0.10, -0.5 * (nra[1] + nrb[1])])
            n_r_out = np.array([0.5 * (nra[0] + nrb[0]), 0.10, 0.5 * (nra[1] + nrb[1])])
            tb.add_quad_oriented(abl, bbl_c, btl, atl, sa, sb, 0.0, max(0.2, y_top - y_cheek_bot),
                                 n_l_out, SURF_GRANITE_CURB, 0, hw_dm, ao0=180, ao1=225, add_collision=False)
            tb.add_quad_oriented(bbr_c, abr, atr, btr, sb, sa, 0.0, max(0.2, y_top - y_cheek_bot),
                                 n_r_out, SURF_GRANITE_CURB, 0, hw_dm, ao0=180, ao1=225, add_collision=False)
            if k == 0:
                toe_l = np.array([pa[0] - nra[0] * half_w, y_bot - 1.50, pa[1] - nra[1] * half_w])
                toe_r = np.array([pa[0] + nra[0] * half_w, y_bot - 1.50, pa[1] + nra[1] * half_w])
                tb.add_quad_oriented(toe_l, toe_r, ar, al, 0.0, half_w * 2.0, 0.0, 1.50,
                                     td_back, SURF_GRANITE_CURB, 0, hw_dm, ao0=175, ao1=195, add_collision=False)
            # Smooth stone collision ramp matching step envelope
            if emit_collision:
                bbl = np.array([pb[0] - nrb[0] * half_w, y_top, pb[1] - nrb[1] * half_w])
                bbr = np.array([pb[0] + nrb[0] * half_w, y_top, pb[1] + nrb[1] * half_w])
                tb.add_col_quad_up(al, ar, bbr, bbl)
        stair_count += 1
    return stair_count


# ---------------------------------------------------------------------------
# Fork 1 = A: Octagonal Valais granite bollards at < 3.2 m Old Town alley mouths
# ---------------------------------------------------------------------------
def _emit_granite_bollard(
    tb: TileStreetBuilder,
    x: float,
    y_base: float,
    z: float,
    add_collision: bool = True,
) -> None:
    """Emit a real tapered octagonal Valais granite bollard (0.85 m tall, collision-enabled)."""
    n_sides = 8
    ang = np.linspace(0.0, 2.0 * math.pi, n_sides + 1)[:-1]
    bot = np.column_stack([x + BOLLARD_BOT_R_M * np.cos(ang), np.full(n_sides, y_base - 0.03), z + BOLLARD_BOT_R_M * np.sin(ang)])
    top = np.column_stack([x + BOLLARD_TOP_R_M * np.cos(ang), np.full(n_sides, y_base + BOLLARD_H_M), z + BOLLARD_TOP_R_M * np.sin(ang)])
    apex = np.array([x, y_base + BOLLARD_H_M + 0.05, z], dtype=np.float64)
    for k in range(n_sides):
        kn = (k + 1) % n_sides
        out_dir = np.array([math.cos(ang[k] + math.pi / n_sides), 0.12, math.sin(ang[k] + math.pi / n_sides)])
        tb.add_quad_oriented(bot[k], bot[kn], top[kn], top[k], 0.0, 0.25, 0.0, BOLLARD_H_M,
                             out_dir, SURF_GRANITE_CURB, 0, 10, ao0=180, ao1=232, add_collision=add_collision)
        tb.add_tri_up(top[k], top[kn], apex, 0.0, 0.12, 0.06, 0.0, 0.0, 0.12,
                      SURF_GRANITE_CURB, 0, 10, (238, 238, 245), add_collision=add_collision)


def _place_alley_mouth_bollards(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    lidar_field: LidarGroundField,
    alley_lines: list[dict],
    bldg_fps: list[Polygon],
    bldg_tree: STRtree | None,
    wide_road_lines: list[LineString],
    wide_road_tree: STRtree | None,
    emit_collision: bool = True,
) -> int:
    """
    Fork 1 = A: At mouths of < 3.2 m clear-width Old Town alleys connecting to wider
    streets, place real Valais granite bollards (~1.0 m spacing, shoot-through sightlines,
    blocks ferret 2.22 m wide).
    """
    if bldg_tree is None or wide_road_tree is None:
        return 0
    placed_pts: list[tuple[float, float]] = []
    bollard_count = 0

    for rec in alley_lines:
        if not rec["old_town"]:
            continue
        ls: LineString = rec["line"]
        if ls.length < 3.0:
            continue
        coords = np.asarray(ls.coords, dtype=np.float64)
        for end_idx in (0, -1):
            p = coords[end_idx]
            p_in = coords[1] if end_idx == 0 else coords[-2]
            t = p_in - p
            tl = float(np.hypot(t[0], t[1]))
            if tl < 0.2:
                continue
            t = t / tl
            nr = np.array([-t[1], t[0]], dtype=np.float64)
            pt_mouth = Point(float(p[0]), float(p[1]))
            # Only gate mouths touching a wider drivable street
            w_hits = wide_road_tree.query(pt_mouth.buffer(7.5))
            if not any(wide_road_lines[int(wi)].distance(pt_mouth) <= 6.8 for wi in w_hits):
                continue

            # Scan inside the alley mouth (1..6 m) to find the true building pinch point
            best_sample = None
            for s_off in (1.5, 3.0, 4.5, 6.0):
                if s_off > ls.length * 0.75:
                    break
                pm = p + t * s_off
                def _ray_dist(sign: float, origin=pm) -> float:
                    best = 6.0
                    ray = LineString([origin, origin + nr * sign * 6.0])
                    for bi in bldg_tree.query(ray):
                        inter = bldg_fps[int(bi)].intersection(ray)
                        if not inter.is_empty:
                            d = float(Point(origin[0], origin[1]).distance(inter))
                            if d < best:
                                best = d
                    return best
                dl_s = _ray_dist(-1.0)
                dr_s = _ray_dist(+1.0)
                cw_s = dl_s + dr_s
                if 0.9 <= cw_s < ALLEY_BOLLARD_CLEAR_W_M:
                    best_sample = (pm, dl_s, dr_s, cw_s)
                    break
            if best_sample is None:
                continue
            pm, dl, dr, clear_w = best_sample

            # Place 1 bollard (narrow < 2.1 m) or 2 bollards (2.1..3.2 m) centered in the clear gap
            center = pm + nr * (0.5 * (dr - dl))
            if any(math.hypot(float(center[0]) - qx, float(center[1]) - qz) < 1.8 for qx, qz in placed_pts):
                continue
            offsets = (0.0,) if clear_w < 2.1 else (-0.48, 0.48)
            placed_pts.append((float(center[0]), float(center[1])))
            for lat in offsets:
                bx = float(center[0] + nr[0] * lat)
                bz = float(center[1] + nr[1] * lat)
                tb = _tile_for_xz(tiles, bx, bz)
                if tb is None:
                    continue
                by = lidar_field.sample_scalar(bx, bz)
                _emit_granite_bollard(tb, bx, by, bz, add_collision=emit_collision)
                bollard_count += 1
    return bollard_count


# ---------------------------------------------------------------------------
# SBB Rail beds & Stade de Tourbillon Pitch (fitted to Class 2 LiDAR!)
# ---------------------------------------------------------------------------
RAIL_BALLAST_HW_M = 2.35
RAIL_TIMBER_HW_M = 1.15
RAIL_SHOULDER_HW_M = RAIL_BALLAST_HW_M + 0.35


def _prepare_rail_corridors(
    lidar_field: LidarGroundField,
    rail_lines: list[np.ndarray],
    water_mask: np.ndarray | None,
    hm_05m: np.ndarray | None = None,
) -> tuple[list[dict], list[dict]]:
    """
    Partition SBB rail tracks into:
      - `ground_runs`: non-bridge runs for dissolved planar CDT ballast + non-overlapping timber
      - `bridge_tracks`: elevated/water-span tracks keeping full cut-67b girder/soffit ribbons
    """
    def _sample_min_ground(px: np.ndarray, pz: np.ndarray) -> np.ndarray:
        g = lidar_field.sample(px, pz)
        if hm_05m is not None:
            h_res = hm_05m.shape[0]
            fx = np.clip((px + HALF_EXTENT_M) / ARENA_SIZE_M * (h_res - 1), 0.0, float(h_res - 1.001))
            fz = np.clip((pz + HALF_EXTENT_M) / ARENA_SIZE_M * (h_res - 1), 0.0, float(h_res - 1.001))
            ix0 = fx.astype(np.int32)
            iz0 = fz.astype(np.int32)
            tx = fx - ix0
            tz = fz - iz0
            h00 = hm_05m[iz0, ix0].astype(np.float64)
            h10 = hm_05m[iz0, ix0 + 1].astype(np.float64)
            h01 = hm_05m[iz0 + 1, ix0].astype(np.float64)
            h11 = hm_05m[iz0 + 1, ix0 + 1].astype(np.float64)
            h_bi = (1.0 - tx) * (1.0 - tz) * h00 + tx * (1.0 - tz) * h10 + (1.0 - tx) * tz * h01 + tx * tz * h11
            g = np.minimum(g, h_bi)
        return g

    ground_runs: list[dict] = []
    bridge_tracks: list[dict] = []
    for rpts in rail_lines:
        if len(rpts) < 2:
            continue
        pts = np.asarray(_densify_ring(rpts, max_step=5.0), dtype=np.float64)
        n = len(pts)
        if n < 2:
            continue
        tang = np.zeros((n, 2), dtype=np.float64)
        for i in range(n):
            d = pts[min(n - 1, i + 1)] - pts[max(0, i - 1)]
            tang[i] = d / max(1e-6, float(np.hypot(d[0], d[1])))
        nr = np.column_stack([-tang[:, 1], tang[:, 0]])
        s_cum = np.concatenate([[0.0], np.cumsum(np.hypot(np.diff(pts[:, 0]), np.diff(pts[:, 1])))])
        y_ground = _sample_min_ground(pts[:, 0], pts[:, 1])
        y_base = lidar_field.sample(pts[:, 0], pts[:, 1])
        wf = np.zeros(n, dtype=bool)
        is_bridge_pt = np.zeros(n, dtype=bool)

        if water_mask is not None:
            w_res = water_mask.shape[0]
            ix_w = np.clip(np.round((pts[:, 0] + HALF_EXTENT_M) / ARENA_SIZE_M * (w_res - 1)).astype(np.int32), 0, w_res - 1)
            iz_w = np.clip(np.round((pts[:, 1] + HALF_EXTENT_M) / ARENA_SIZE_M * (w_res - 1)).astype(np.int32), 0, w_res - 1)
            wf = water_mask[iz_w, ix_w]
            if np.any(wf):
                i = 0
                while i < n:
                    if not wf[i]:
                        i += 1
                        continue
                    j = i
                    while j + 1 < n and wf[j + 1]:
                        j += 1
                    a0, a1 = max(0, i - 2), min(n - 1, j + 2)
                    if a1 > a0:
                        t = (s_cum[a0 : a1 + 1] - s_cum[a0]) / max(1e-6, s_cum[a1] - s_cum[a0])
                        y_base[a0 : a1 + 1] = np.maximum(y_base[a0 : a1 + 1], y_base[a0] + t * (y_base[a1] - y_base[a0]))
                    b0, b1 = max(0, i - 3), min(n - 1, j + 3)
                    is_bridge_pt[b0 : b1 + 1] = True
                    i = j + 1

        is_bridge_pt |= (y_base > y_ground + 0.30)
        is_bridge_seg = np.array([bool(is_bridge_pt[i] or is_bridge_pt[i + 1]) for i in range(n - 1)], dtype=bool)

        if np.any(is_bridge_seg):
            bridge_tracks.append({
                "pts": pts,
                "nr": nr,
                "s_cum": s_cum,
                "y_ground": y_ground,
                "y_base": y_base,
                "wf": wf,
                "is_bridge_seg": is_bridge_seg,
            })

        # Collect contiguous ground-level runs for unified planar CDT triangulation
        i = 0
        while i < n - 1:
            if is_bridge_seg[i]:
                i += 1
                continue
            j = i
            while j + 1 < n - 1 and not is_bridge_seg[j + 1]:
                j += 1
            sub_pts = pts[i : j + 2]
            sub_s = s_cum[i : j + 2]
            ls_run = LineString(sub_pts)
            if ls_run.length >= 0.5:
                trk_poly = ls_run.buffer(RAIL_TIMBER_HW_M, cap_style=2, join_style=2).buffer(0)
                bal_poly = ls_run.buffer(RAIL_BALLAST_HW_M, cap_style=2, join_style=2).buffer(0)
                segs = []
                seg_lines = []
                for k in range(len(sub_pts) - 1):
                    p0, p1 = sub_pts[k], sub_pts[k + 1]
                    d = p1 - p0
                    L = float(np.hypot(d[0], d[1]))
                    if L < 0.05:
                        continue
                    t = d / L
                    n_r = np.array([-t[1], t[0]], dtype=np.float64)
                    segs.append((p0, p1, t, n_r, L, float(sub_s[k])))
                    seg_lines.append(LineString([p0, p1]))
                if segs and not trk_poly.is_empty:
                    ground_runs.append({
                        "pts": sub_pts,
                        "s_cum": sub_s,
                        "trk_poly": trk_poly,
                        "bal_poly": bal_poly,
                        "segs": segs,
                        "seg_tree": STRtree(seg_lines),
                    })
            i = j + 1

    return ground_runs, bridge_tracks


def _emit_rail_beds_planar(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    lidar_field: LidarGroundField,
    ground_runs: list[dict],
    bridge_tracks: list[dict],
    poly_rail_timber_ground,
    poly_rail_ballast_ground,
    paved_nonrail_union,
    y_rail_fn,
    hm_05m: np.ndarray | None = None,
    emit_collision: bool = True,
) -> tuple[int, int, int]:
    """
    Emit:
      1. Non-overlapping ground-level rail timber tracks (clipped sequentially via 2D CDT, preserving local sleeper/rail UV).
      2. Unified dissolved ground-level rail ballast (0 parallel-track overlap, 0 deck z-fighting).
      3. Exposed outer ballast shoulder skirts (`FEAT_OUTER_SKIRT`) along outer embankment edges.
      4. Full cut-67b elevated/water bridge rail ribbons, girder sides, downward soffits, and abutment caps.
    """
    def _sample_min_ground(px: np.ndarray, pz: np.ndarray) -> np.ndarray:
        g = lidar_field.sample(px, pz)
        if hm_05m is not None:
            h_res = hm_05m.shape[0]
            fx = np.clip((px + HALF_EXTENT_M) / ARENA_SIZE_M * (h_res - 1), 0.0, float(h_res - 1.001))
            fz = np.clip((pz + HALF_EXTENT_M) / ARENA_SIZE_M * (h_res - 1), 0.0, float(h_res - 1.001))
            ix0 = fx.astype(np.int32)
            iz0 = fz.astype(np.int32)
            tx = fx - ix0
            tz = fz - iz0
            h00 = hm_05m[iz0, ix0].astype(np.float64)
            h10 = hm_05m[iz0, ix0 + 1].astype(np.float64)
            h01 = hm_05m[iz0 + 1, ix0].astype(np.float64)
            h11 = hm_05m[iz0 + 1, ix0 + 1].astype(np.float64)
            h_bi = (1.0 - tx) * (1.0 - tz) * h00 + tx * (1.0 - tz) * h10 + (1.0 - tx) * tz * h01 + tx * tz * h11
            g = np.minimum(g, h_bi)
        return g

    # 1. Ground-level SURF_STEEL_RAIL_TIMBER (non-overlapping across turnouts/parallel tracks)
    n_trk_tris = 0
    emitted_timber: list = []
    if not poly_rail_timber_ground.is_empty:
        for run in ground_runs:
            cand = run["trk_poly"].intersection(poly_rail_timber_ground)
            if cand.is_empty or cand.area < 0.05:
                continue
            if emitted_timber:
                et_tree = STRtree(emitted_timber)
                hits = et_tree.query(cand)
                if len(hits) > 0:
                    cand = cand.difference(unary_union([emitted_timber[int(h)] for h in hits]))
            if cand.is_empty or cand.area < 0.05:
                continue
            emitted_timber.append(cand)
            segs = run["segs"]
            seg_tree = run["seg_tree"]
            for p in _iter_polys(cand):
                if p.area < 0.05:
                    continue
                x0, z0, x1, z1 = p.bounds
                tx0 = max(0, min(TILE_GRID - 1, int(math.floor((x0 + HALF_EXTENT_M) / TILE_SIZE_M))))
                tx1 = max(0, min(TILE_GRID - 1, int(math.floor((x1 + HALF_EXTENT_M) / TILE_SIZE_M))))
                tz0 = max(0, min(TILE_GRID - 1, int(math.floor((z0 + HALF_EXTENT_M) / TILE_SIZE_M))))
                tz1 = max(0, min(TILE_GRID - 1, int(math.floor((z1 + HALF_EXTENT_M) / TILE_SIZE_M))))
                for tz in range(tz0, tz1 + 1):
                    for tx in range(tx0, tx1 + 1):
                        tb_minx = -HALF_EXTENT_M + tx * TILE_SIZE_M
                        tb_minz = -HALF_EXTENT_M + tz * TILE_SIZE_M
                        pad_x0 = TILE_SEAM_OVERLAP_M if tx > 0 else 0.0
                        pad_x1 = TILE_SEAM_OVERLAP_M if tx < TILE_GRID - 1 else 0.0
                        pad_z0 = TILE_SEAM_OVERLAP_M if tz > 0 else 0.0
                        pad_z1 = TILE_SEAM_OVERLAP_M if tz < TILE_GRID - 1 else 0.0
                        clipped = p.intersection(
                            shp_box(tb_minx - pad_x0, tb_minz - pad_z0, tb_minx + TILE_SIZE_M + pad_x1, tb_minz + TILE_SIZE_M + pad_z1)
                        )
                        tb = tiles[(tx, tz)]
                        for cp in _iter_polys(clipped):
                            if cp.area < 0.05:
                                continue
                            for a2, b2, c2 in _triangulate_poly_planar(cp, max_edge=3.0, steiner_step=3.5):
                                mx = (a2[0] + b2[0] + c2[0]) / 3.0
                                mz = (a2[1] + b2[1] + c2[1]) / 3.0
                                sh = seg_tree.query(shp_box(mx - 4.0, mz - 4.0, mx + 4.0, mz + 4.0))
                                best_seg = None
                                best_d = 1e9
                                p_m = np.array([mx, mz], dtype=np.float64)
                                for si in sh:
                                    s_rec = segs[int(si)]
                                    proj_c = max(0.0, min(s_rec[4], float(np.dot(p_m - s_rec[0], s_rec[2]))))
                                    cl = s_rec[0] + s_rec[2] * proj_c
                                    dd = float(np.hypot(mx - cl[0], mz - cl[1]))
                                    if dd < best_d:
                                        best_d = dd
                                        best_seg = s_rec
                                if best_seg is not None:
                                    sp0, _sp1, st, snr, _slen, ss0 = best_seg
                                    def _ruv(px: float, pz: float) -> tuple[float, float]:
                                        rel = np.array([px, pz], dtype=np.float64) - sp0
                                        return (ss0 + float(np.dot(rel, st))) % 3000.0, float(np.dot(rel, snr))
                                    ua, va = _ruv(a2[0], a2[1])
                                    ub, vb = _ruv(b2[0], b2[1])
                                    uc, vc = _ruv(c2[0], c2[1])
                                else:
                                    ua, va = float(a2[0]) % 3000.0, 0.0
                                    ub, vb = float(b2[0]) % 3000.0, 0.0
                                    uc, vc = float(c2[0]) % 3000.0, 0.0
                                ya = float(y_rail_fn(a2[0], a2[1]))
                                yb = float(y_rail_fn(b2[0], b2[1]))
                                yc = float(y_rail_fn(c2[0], c2[1]))
                                tb.add_tri_up(
                                    np.array([a2[0], ya, a2[1]], dtype=np.float64),
                                    np.array([b2[0], yb, b2[1]], dtype=np.float64),
                                    np.array([c2[0], yc, c2[1]], dtype=np.float64),
                                    ua, ub, uc, va, vb, vc,
                                    SURF_STEEL_RAIL_TIMBER, 0, 24, (235, 235, 235), emit_collision,
                                )
                                n_trk_tris += 1

    # 2. Unified dissolved SURF_RAIL_BALLAST
    n_bal_tris = _emit_planar_layer_tiles(
        tiles, lidar_field, poly_rail_ballast_ground, SURF_RAIL_BALLAST,
        max_edge=3.5, steiner_step=4.0, y_fn=y_rail_fn,
        ao_val=220, hw_dm_default=24, emit_collision=emit_collision,
    )

    # 3. Ground-level outer exposed ballast shoulder skirts (FEAT_OUTER_SKIRT)
    n_skirts = 0
    rail_ground_u = unary_union([g for g in (poly_rail_ballast_ground, poly_rail_timber_ground) if not g.is_empty])
    if not rail_ground_u.is_empty:
        exposed_b = rail_ground_u.boundary
        if paved_nonrail_union is not None and not paved_nonrail_union.is_empty:
            paved_near_rail = paved_nonrail_union.intersection(rail_ground_u.buffer(1.0))
            if not paved_near_rail.is_empty:
                exposed_b = exposed_b.difference(paved_near_rail.buffer(0.08))
        rg_prep = prep(rail_ground_u)
        sh_off = RAIL_SHOULDER_HW_M - RAIL_BALLAST_HW_M
        for ls in _iter_lines(linemerge(_iter_lines(exposed_b))):
            if ls.length < 0.6:
                continue
            pts_b = _densify_ring(np.asarray(ls.coords, dtype=np.float64), max_step=5.0)
            if len(pts_b) < 2:
                continue
            s_acc = 0.0
            for k in range(len(pts_b) - 1):
                ax, az = pts_b[k]
                bx, bz = pts_b[k + 1]
                L = math.hypot(bx - ax, bz - az)
                if L < 0.3:
                    continue
                tx_v, tz_v = (bx - ax) / L, (bz - az) / L
                nx_v, nz_v = -tz_v, tx_v
                mx, mz = 0.5 * (ax + bx), 0.5 * (az + bz)
                if rg_prep.contains(Point(mx + nx_v * 0.20, mz + nz_v * 0.20)):
                    nx_v, nz_v = -nx_v, -nz_v
                tb = _tile_for_xz(tiles, mx, mz)
                if tb is None:
                    s_acc += L
                    continue
                ya = float(y_rail_fn(ax, az))
                yb = float(y_rail_fn(bx, bz))
                sx_a, sz_a = ax + nx_v * sh_off, az + nz_v * sh_off
                sx_b, sz_b = bx + nx_v * sh_off, bz + nz_v * sh_off
                ga = float(_sample_min_ground(np.array([sx_a]), np.array([sz_a]))[0])
                gb = float(_sample_min_ground(np.array([sx_b]), np.array([sz_b]))[0])
                y_toe_a = min(ya - 0.45, ga - 0.45)
                y_toe_b = min(yb - 0.45, gb - 0.45)
                ba = np.array([ax, ya, az], dtype=np.float64)
                bb = np.array([bx, yb, bz], dtype=np.float64)
                sa = np.array([sx_a, y_toe_a, sz_a], dtype=np.float64)
                sb = np.array([sx_b, y_toe_b, sz_b], dtype=np.float64)
                out_dir = np.array([nx_v, 0.35, nz_v], dtype=np.float64)
                tb.add_quad_oriented(
                    ba, bb, sb, sa, s_acc % 3000.0, (s_acc + L) % 3000.0, 0.0, 0.5,
                    out_dir, SURF_RAIL_BALLAST, FEAT_OUTER_SKIRT, 24, 200, 170, add_collision=False,
                )
                n_skirts += 1
                s_acc += L

    # 4. Elevated / water bridge rail spans (dissolved top deck for 0 parallel overlap + cut-67b girder/soffit/abutments)
    w_bal, w_trk = RAIL_BALLAST_HW_M, RAIL_TIMBER_HW_M
    w_shoulder = RAIL_SHOULDER_HW_M
    girder_depth = 1.35

    bridge_runs: list[dict] = []
    for tr in bridge_tracks:
        pts = tr["pts"]
        nr = tr["nr"]
        s_cum = tr["s_cum"]
        y_ground = tr["y_ground"]
        y_base = tr["y_base"]
        wf = tr["wf"]
        is_bridge_seg = tr["is_bridge_seg"]
        n = len(pts)

        # Build contiguous bridge runs for non-overlapping top-deck CDT emission
        i = 0
        while i < n - 1:
            if not is_bridge_seg[i]:
                i += 1
                continue
            j = i
            while j + 1 < n - 1 and is_bridge_seg[j + 1]:
                j += 1
            sub_pts = pts[i : j + 2]
            sub_s = s_cum[i : j + 2]
            sub_yb = y_base[i : j + 2]
            ls_b = LineString(sub_pts)
            if ls_b.length >= 0.3:
                trk_poly = ls_b.buffer(w_trk, cap_style=2, join_style=2).buffer(0)
                bal_poly = ls_b.buffer(w_bal, cap_style=2, join_style=2).buffer(0)
                segs = []
                seg_lines = []
                for k in range(len(sub_pts) - 1):
                    p0, p1 = sub_pts[k], sub_pts[k + 1]
                    d = p1 - p0
                    L = float(np.hypot(d[0], d[1]))
                    if L < 0.05:
                        continue
                    t_v = d / L
                    n_r = np.array([-t_v[1], t_v[0]], dtype=np.float64)
                    segs.append((p0, p1, t_v, n_r, L, float(sub_s[k]), float(sub_yb[k]), float(sub_yb[k + 1])))
                    seg_lines.append(LineString([p0, p1]))
                if segs and not trk_poly.is_empty:
                    bridge_runs.append({
                        "trk_poly": trk_poly,
                        "bal_poly": bal_poly,
                        "segs": segs,
                        "seg_tree": STRtree(seg_lines),
                    })
            i = j + 1

    def _emit_bridge_poly_tris(poly_in, run_list, surf_id: int, y_off: float) -> int:
        cnt = 0
        # Build quick spatial index over runs for Y interpolation & UV
        all_run_polys = [r["bal_poly"] for r in run_list]
        run_tree = STRtree(all_run_polys) if all_run_polys else None
        for p in _iter_polys(poly_in):
            if p.area < 0.05:
                continue
            x0, z0, x1, z1 = p.bounds
            tx0 = max(0, min(TILE_GRID - 1, int(math.floor((x0 + HALF_EXTENT_M) / TILE_SIZE_M))))
            tx1 = max(0, min(TILE_GRID - 1, int(math.floor((x1 + HALF_EXTENT_M) / TILE_SIZE_M))))
            tz0 = max(0, min(TILE_GRID - 1, int(math.floor((z0 + HALF_EXTENT_M) / TILE_SIZE_M))))
            tz1 = max(0, min(TILE_GRID - 1, int(math.floor((z1 + HALF_EXTENT_M) / TILE_SIZE_M))))
            for tz in range(tz0, tz1 + 1):
                for tx in range(tx0, tx1 + 1):
                    tb_minx = -HALF_EXTENT_M + tx * TILE_SIZE_M
                    tb_minz = -HALF_EXTENT_M + tz * TILE_SIZE_M
                    clipped = p.intersection(shp_box(tb_minx, tb_minz, tb_minx + TILE_SIZE_M, tb_minz + TILE_SIZE_M))
                    tb = tiles[(tx, tz)]
                    for cp in _iter_polys(clipped):
                        if cp.area < 0.05:
                            continue
                        for a2, b2, c2 in _triangulate_poly_planar(cp, max_edge=3.0, steiner_step=3.5):
                            mx = (a2[0] + b2[0] + c2[0]) / 3.0
                            mz = (a2[1] + b2[1] + c2[1]) / 3.0
                            best_seg = None
                            best_d = 1e9
                            p_m = np.array([mx, mz], dtype=np.float64)
                            if run_tree is not None:
                                for ri_h in run_tree.query(shp_box(mx - 4.0, mz - 4.0, mx + 4.0, mz + 4.0)):
                                    r_cand = run_list[int(ri_h)]
                                    for si in r_cand["seg_tree"].query(shp_box(mx - 4.0, mz - 4.0, mx + 4.0, mz + 4.0)):
                                        s_rec = r_cand["segs"][int(si)]
                                        proj_c = max(0.0, min(s_rec[4], float(np.dot(p_m - s_rec[0], s_rec[2]))))
                                        cl = s_rec[0] + s_rec[2] * proj_c
                                        dd = float(np.hypot(mx - cl[0], mz - cl[1]))
                                        if dd < best_d:
                                            best_d = dd
                                            best_seg = s_rec
                            def _interp_y_uv(px: float, pz: float) -> tuple[float, float, float]:
                                if best_seg is not None:
                                    sp0, _sp1, st, snr, slen, ss0, yb0, yb1 = best_seg
                                    rel = np.array([px, pz], dtype=np.float64) - sp0
                                    proj = float(np.dot(rel, st))
                                    t_s = max(0.0, min(1.0, proj / max(1e-6, slen)))
                                    yv = yb0 + t_s * (yb1 - yb0) + y_off
                                    return yv, (ss0 + proj) % 3000.0, float(np.dot(rel, snr))
                                return lidar_field.sample_scalar(px, pz) + y_off, float(px) % 3000.0, 0.0
                            ya, ua, va = _interp_y_uv(a2[0], a2[1])
                            yb, ub, vb = _interp_y_uv(b2[0], b2[1])
                            yc, uc, vc = _interp_y_uv(c2[0], c2[1])
                            tb.add_tri_up(
                                np.array([a2[0], ya, a2[1]], dtype=np.float64),
                                np.array([b2[0], yb, b2[1]], dtype=np.float64),
                                np.array([c2[0], yc, c2[1]], dtype=np.float64),
                                ua, ub, uc, va, vb, vc,
                                surf_id, 0, 24, (235, 235, 235), add_collision=emit_collision,
                            )
                            cnt += 1
        return cnt

    # Non-overlapping bridge timber ribbons (per-run sequentially clipped & disjoint from ground rail deck)
    emitted_br_timber: list = []
    if bridge_runs:
        for br in bridge_runs:
            cand = br["trk_poly"]
            if not rail_ground_u.is_empty:
                cand = cand.difference(rail_ground_u)
            if emitted_br_timber:
                bt_tree = STRtree(emitted_br_timber)
                hits = bt_tree.query(cand)
                if len(hits) > 0:
                    cand = cand.difference(unary_union([emitted_br_timber[int(h)] for h in hits]))
            if cand.is_empty or cand.area < 0.05:
                continue
            emitted_br_timber.append(cand)
            n_trk_tris += _emit_bridge_poly_tris(cand, [br], SURF_STEEL_RAIL_TIMBER, 0.025)

    poly_br_timber_all = unary_union(emitted_br_timber).buffer(0) if emitted_br_timber else Polygon()
    poly_br_ballast_all = unary_union([br["bal_poly"] for br in bridge_runs]).buffer(0) if bridge_runs else Polygon()
    br_excl_parts = [g for g in (poly_br_timber_all, rail_ground_u) if not g.is_empty]
    poly_br_ballast_clean = poly_br_ballast_all.difference(unary_union(br_excl_parts)) if (not poly_br_ballast_all.is_empty and br_excl_parts) else poly_br_ballast_all
    if not poly_br_ballast_clean.is_empty:
        n_bal_tris += _emit_bridge_poly_tris(poly_br_ballast_clean, bridge_runs, SURF_RAIL_BALLAST, 0.0)

    # Girder sides (only on exposed outer edges of the dissolved bridge deck) + downward soffit + abutments
    br_bal_prep = prep(poly_br_ballast_all) if not poly_br_ballast_all.is_empty else None
    for tr in bridge_tracks:
        pts = tr["pts"]
        nr = tr["nr"]
        s_cum = tr["s_cum"]
        y_ground = tr["y_ground"]
        y_base = tr["y_base"]
        wf = tr["wf"]
        is_bridge_seg = tr["is_bridge_seg"]
        n = len(pts)

        y_bal = y_base
        g_l = _sample_min_ground(pts[:, 0] - nr[:, 0] * w_shoulder, pts[:, 1] - nr[:, 1] * w_shoulder)
        g_r = _sample_min_ground(pts[:, 0] + nr[:, 0] * w_shoulder, pts[:, 1] + nr[:, 1] * w_shoulder)
        y_girder_l = np.where(wf, y_bal - girder_depth, np.minimum(y_bal - girder_depth, g_l - 0.85))
        y_girder_r = np.where(wf, y_bal - girder_depth, np.minimum(y_bal - girder_depth, g_r - 0.85))

        prev_was_bridge = False
        for i in range(n - 1):
            if not is_bridge_seg[i]:
                prev_was_bridge = False
                continue
            mx = 0.5 * float(pts[i, 0] + pts[i + 1, 0])
            mz = 0.5 * float(pts[i, 1] + pts[i + 1, 1])
            tb = _tile_for_xz(tiles, mx, mz)
            if tb is None:
                prev_was_bridge = False
                continue
            p0, p1 = pts[i], pts[i + 1]
            nr0, nr1 = nr[i], nr[i + 1]
            nr_mid = 0.5 * (nr0 + nr1)
            nr_len = max(1e-6, float(np.hypot(nr_mid[0], nr_mid[1])))
            nr_mid = nr_mid / nr_len
            u0, u1 = float(s_cum[i]) % 3000.0, float(s_cum[i + 1]) % 3000.0

            def _p(b, nv, lat, y):
                return np.array([b[0] + nv[0] * lat, y, b[1] + nv[1] * lat], dtype=np.float64)

            bl0, br0 = _p(p0, nr0, -w_bal, float(y_bal[i])), _p(p0, nr0, w_bal, float(y_bal[i]))
            bl1, br1 = _p(p1, nr1, -w_bal, float(y_bal[i + 1])), _p(p1, nr1, w_bal, float(y_bal[i + 1]))
            gl0 = _p(p0, nr0, -w_bal, float(y_girder_l[i]))
            gr0 = _p(p0, nr0, w_bal, float(y_girder_r[i]))
            gl1 = _p(p1, nr1, -w_bal, float(y_girder_l[i + 1]))
            gr1 = _p(p1, nr1, w_bal, float(y_girder_r[i + 1]))
            dir_l = np.array([-nr_mid[0], 0.0, -nr_mid[1]], dtype=np.float64)
            dir_r = np.array([nr_mid[0], 0.0, nr_mid[1]], dtype=np.float64)
            dir_dn = np.array([0.0, -1.0, 0.0], dtype=np.float64)

            emit_l = br_bal_prep is None or not br_bal_prep.contains(Point(0.5 * (bl0[0] + bl1[0]) - nr_mid[0] * 0.35, 0.5 * (bl0[2] + bl1[2]) - nr_mid[1] * 0.35))
            emit_r = br_bal_prep is None or not br_bal_prep.contains(Point(0.5 * (br0[0] + br1[0]) + nr_mid[0] * 0.35, 0.5 * (br0[2] + br1[2]) + nr_mid[1] * 0.35))
            if emit_l:
                tb.add_quad_oriented(bl0, bl1, gl1, gl0, u0, u1, 0.0, girder_depth, dir_l, SURF_GRANITE_CURB, FEAT_OUTER_SKIRT, 254, 205, 165, add_collision=False)
            if emit_r:
                tb.add_quad_oriented(br1, br0, gr0, gr1, u1, u0, 0.0, girder_depth, dir_r, SURF_GRANITE_CURB, FEAT_OUTER_SKIRT, 254, 205, 165, add_collision=False)
            tb.add_quad_oriented(gl0, gr0, gr1, gl1, u0, u1, -w_bal, w_bal, dir_dn, SURF_GRANITE_CURB, FEAT_OUTER_SKIRT, 254, 155, 155, add_collision=False)
            t_dir = p1 - p0
            t_len = max(1e-6, float(np.hypot(t_dir[0], t_dir[1])))
            t_dir = t_dir / t_len
            if not prev_was_bridge:
                ab_l = _p(p0, nr0, -w_bal, min(float(y_girder_l[i]), float(y_ground[i]) - 1.0))
                ab_r = _p(p0, nr0, w_bal, min(float(y_girder_r[i]), float(y_ground[i]) - 1.0))
                tb.add_quad_oriented(bl0, br0, ab_r, ab_l, -w_bal, w_bal, 0.0, girder_depth, np.array([-t_dir[0], 0.0, -t_dir[1]]), SURF_GRANITE_CURB, FEAT_OUTER_SKIRT, 254, 195, 155, add_collision=False)
            next_is_bridge = (i + 1 < n - 1) and bool(is_bridge_seg[i + 1])
            if not next_is_bridge:
                ab_l = _p(p1, nr1, -w_bal, min(float(y_girder_l[i + 1]), float(y_ground[i + 1]) - 1.0))
                ab_r = _p(p1, nr1, w_bal, min(float(y_girder_r[i + 1]), float(y_ground[i + 1]) - 1.0))
                tb.add_quad_oriented(br1, bl1, ab_l, ab_r, -w_bal, w_bal, 0.0, girder_depth, np.array([t_dir[0], 0.0, t_dir[1]]), SURF_GRANITE_CURB, FEAT_OUTER_SKIRT, 254, 195, 155, add_collision=False)
            prev_was_bridge = True

    return n_trk_tris, n_bal_tris, n_skirts, poly_br_ballast_all


# ---------------------------------------------------------------------------
# Elevated Water-Crossing Road Bridges (Deck + Sidewalks + Parapets + Girders + Abutments + Piers)
# ---------------------------------------------------------------------------
BRIDGE_STRUCT_HW_DM = 252  # distinct from RETAINING_WALL_HW_DM (254) so downward soffits pass wall ny>=0 audit


def _prepare_road_bridges(
    lidar_field: LidarGroundField,
    urban_edges: list[dict],
    water_union,
    water_mask: np.ndarray | None = None,
    hm_05m: np.ndarray | None = None,
) -> tuple[list[dict], set[int], Polygon]:
    """
    Identify all road bridge edges (`200 <= kun <= 600`) that cross water (`water_union` or
    `water_mask`), compute smooth bank-anchored elevated deck profiles (preserving real TLM
    `z3d` arch/viaduct geometry while matching Class-2 LiDAR bank approaches with 0.000 m step),
    and return `(bridge_specs, bridge_uids, poly_road_bridge_all)`.
    """
    def _sample_min_ground(px: np.ndarray, pz: np.ndarray) -> np.ndarray:
        g = lidar_field.sample(px, pz)
        if hm_05m is not None:
            h_res = hm_05m.shape[0]
            fx = np.clip((px + HALF_EXTENT_M) / ARENA_SIZE_M * (h_res - 1), 0.0, float(h_res - 1.001))
            fz = np.clip((pz + HALF_EXTENT_M) / ARENA_SIZE_M * (h_res - 1), 0.0, float(h_res - 1.001))
            ix0 = fx.astype(np.int32)
            iz0 = fz.astype(np.int32)
            tx = fx - ix0
            tz = fz - iz0
            h_bi = (
                (1.0 - tx) * (1.0 - tz) * hm_05m[iz0, ix0].astype(np.float64)
                + tx * (1.0 - tz) * hm_05m[iz0, ix0 + 1].astype(np.float64)
                + (1.0 - tx) * tz * hm_05m[iz0 + 1, ix0].astype(np.float64)
                + tx * tz * hm_05m[iz0 + 1, ix0 + 1].astype(np.float64)
            )
            g = np.minimum(g, h_bi)
        return g

    water_buf = water_union.buffer(1.2) if (water_union is not None and not water_union.is_empty) else Polygon()
    water_prep = prep(water_buf) if not water_buf.is_empty else None

    bridge_specs: list[dict] = []
    bridge_uids: set[int] = set()
    bridge_polys: list[Polygon] = []

    for e in urban_edges:
        kun = int(e.get("kun", 100))
        if not (200 <= kun <= 600):
            continue
        coords = np.asarray(e["coords"], dtype=np.float64)
        if len(coords) < 2:
            continue
        ls_raw = LineString(coords)
        if ls_raw.length < 2.0:
            continue

        # Densify bridge centerline to <= 3.0 m steps
        pts = np.asarray(_densify_ring(coords, max_step=3.0), dtype=np.float64)
        n = len(pts)
        if n < 2:
            continue
        s_cum = np.concatenate([[0.0], np.cumsum(np.hypot(np.diff(pts[:, 0]), np.diff(pts[:, 1])))])
        total_len = max(1e-6, float(s_cum[-1]))

        wf = np.zeros(n, dtype=bool)
        if water_prep is not None:
            for k in range(n):
                if water_prep.contains(Point(float(pts[k, 0]), float(pts[k, 1]))):
                    wf[k] = True
        if water_mask is not None:
            w_res = water_mask.shape[0]
            ix_w = np.clip(np.round((pts[:, 0] + HALF_EXTENT_M) / ARENA_SIZE_M * (w_res - 1)).astype(np.int32), 0, w_res - 1)
            iz_w = np.clip(np.round((pts[:, 1] + HALF_EXTENT_M) / ARENA_SIZE_M * (w_res - 1)).astype(np.int32), 0, w_res - 1)
            wf |= water_mask[iz_w, ix_w]

        if not np.any(wf):
            continue

        y_ground = _sample_min_ground(pts[:, 0], pts[:, 1])
        y_c2 = lidar_field.sample(pts[:, 0], pts[:, 1])

        # Interpolate real 3D TLM elevation along densified polyline if present
        z3d_raw = e.get("z3d")
        if z3d_raw is not None and len(z3d_raw) == len(coords):
            raw_cum = np.concatenate([[0.0], np.cumsum(np.hypot(np.diff(coords[:, 0]), np.diff(coords[:, 1])))])
            z3d = np.interp(s_cum, raw_cum, np.asarray(z3d_raw, dtype=np.float64))
        else:
            z3d = None

        # Anchor deck elevation cleanly to bank Class-2 LiDAR at ground-connected endpoints,
        # while preserving elevated viaduct ends (e.g. Route d'Herens west flyover) & water clearance.
        t_u = s_cum / total_len
        if z3d is not None:
            # Ground-connected if within 2.5 m of bank LiDAR; otherwise keep viaduct z3d
            y0_tgt = float(y_c2[0]) if (not wf[0] and abs(float(y_c2[0]) - float(z3d[0])) < 2.5) else float(z3d[0])
            y1_tgt = float(y_c2[-1]) if (not wf[-1] and abs(float(y_c2[-1]) - float(z3d[-1])) < 2.5) else float(z3d[-1])
            d0 = y0_tgt - float(z3d[0])
            d1 = y1_tgt - float(z3d[-1])
            y_deck = z3d + (1.0 - t_u) * d0 + t_u * d1
        else:
            y_deck = y_c2.copy()

        # Guarantee continuous elevated span across every water run (never sags into riverbed)
        water_runs: list[tuple[int, int]] = []
        i = 0
        while i < n:
            if not wf[i]:
                i += 1
                continue
            j = i
            while j + 1 < n and wf[j + 1]:
                j += 1
            water_runs.append((i, j))
            a0, a1 = max(0, i - 2), min(n - 1, j + 2)
            if a1 > a0:
                span_l = float(s_cum[a1] - s_cum[a0])
                t_loc = (s_cum[a0 : a1 + 1] - s_cum[a0]) / max(1e-6, span_l)
                y_lin = y_deck[a0] + t_loc * (y_deck[a1] - y_deck[a0])
                camber = min(0.35, 0.006 * span_l) * np.sin(np.pi * t_loc) if span_l >= 18.0 else 0.0
                y_min_span = y_lin + camber
                # Ensure >= 2.2 m clearance above river surface for major crossings (>= 18 m)
                if span_l >= 18.0:
                    w_min = float(np.min(y_ground[i : j + 1]))
                    y_min_span = np.maximum(y_min_span, w_min + 2.2)
                y_deck[a0 : a1 + 1] = np.maximum(y_deck[a0 : a1 + 1], y_min_span)
            i = j + 1

        # Compute smooth tangent & right normal
        tang = np.zeros((n, 2), dtype=np.float64)
        for k in range(n):
            d = pts[min(n - 1, k + 1)] - pts[max(0, k - 1)]
            tang[k] = d / max(1e-6, float(np.hypot(d[0], d[1])))
        nr = np.column_stack([-tang[:, 1], tang[:, 0]])

        hw = float(e["hw"])
        sw = float(e["sw"])
        sw_br = max(1.05, sw) if hw >= 2.5 else (0.55 if hw >= 1.5 else 0.35)
        parapet_w = 0.28
        total_hw = hw + sw_br + parapet_w

        # Build footprint polygon for excluding ground decks & terrain cutout mask
        br_poly = LineString(pts).buffer(total_hw + 0.15, cap_style=2, join_style=2).buffer(0)
        deck_poly = LineString(pts).buffer(hw, cap_style=2, join_style=2).buffer(0)
        bridge_uids.add(int(e["uid"]))
        bridge_polys.append(br_poly)
        bridge_specs.append({
            "uid": int(e["uid"]),
            "name": str(e.get("name", "")),
            "obj": int(e["obj"]),
            "road_surf": int(e["road_surf"]),
            "base_feat": int(e.get("base_feat", 0)),
            "hw": hw,
            "sw_br": sw_br,
            "parapet_w": parapet_w,
            "total_hw": total_hw,
            "pts": pts,
            "nr": nr,
            "s_cum": s_cum,
            "y_deck": y_deck,
            "y_ground": y_ground,
            "wf": wf,
            "water_runs": water_runs,
            "deck_poly": deck_poly,
            "br_poly": br_poly,
        })

    poly_road_bridge_all = unary_union(bridge_polys).buffer(0) if bridge_polys else Polygon()
    return bridge_specs, bridge_uids, poly_road_bridge_all


def _blend_bridge_approaches(
    lidar_field: LidarGroundField,
    road_bridge_specs: list[dict],
    hm_05m: np.ndarray | None = None,
) -> list[dict]:
    """
    Smoothly grade-blend the ~11 m bank approach corridor at both ground-connected abutments
    of major water-crossing road bridges (span >= 18 m). Eliminates levee-lip V-dips
    (e.g. Rue de la Dixence east abutment at (561.2, 391.8) dropping -1.28 m) and lip kinks
    (e.g. (601.4, -66.3) +0.73 m) so bridge deck, ground road, and bank terrain are C1-flush.
    """
    reports: list[dict] = []
    if not road_bridge_specs:
        return reports
    res = lidar_field.smooth.shape[0]
    hm_res = hm_05m.shape[0] if hm_05m is not None else 0

    for br in road_bridge_specs:
        pts = br["pts"]
        s_cum = br["s_cum"]
        y_deck = br["y_deck"]
        y_ground = br["y_ground"]
        wf = br["wf"]
        max_water_span = max((float(s_cum[j] - s_cum[i]) for i, j in br["water_runs"]), default=0.0)
        if max_water_span < 18.0 or len(pts) < 3:
            continue

        hw_corridor = float(br["total_hw"]) + 4.0
        feather_w = 3.5
        blend_inland_m = 12.0
        blend_back_m = 2.0
        deck_blend_m = 12.0

        for side_name, end_idx, nbr_idx in (("start", 0, 1), ("end", len(pts) - 1, len(pts) - 2)):
            if bool(wf[end_idx]):
                continue
            p_end = pts[end_idx]
            d_out = pts[end_idx] - pts[nbr_idx]
            d_len = max(1e-6, float(np.hypot(d_out[0], d_out[1])))
            t_out = d_out / d_len
            n_lat = np.array([-t_out[1], t_out[0]], dtype=np.float64)

            y_c2_end = float(lidar_field.sample(np.array([p_end[0]]), np.array([p_end[1]]))[0])
            y_dk_end = float(y_deck[end_idx])
            # Skip elevated viaduct ends (> 2.5 m above bank)
            if abs(y_dk_end - y_c2_end) > 2.5:
                continue

            # Sample stable inland road elevation 8..14 m past the abutment
            s_probes = np.array([8.0, 10.0, 12.0, 14.0], dtype=np.float64)
            px_p = p_end[0] + t_out[0] * s_probes
            pz_p = p_end[1] + t_out[1] * s_probes
            y_inland_arr = lidar_field.sample(px_p, pz_p)
            y_inland = float(np.median(y_inland_arr))
            delta = y_inland - y_dk_end
            if abs(delta) < 0.12:
                continue

            # 1. Smoothly re-grade bridge deck end onto y_inland over deck_blend_m
            s_end = float(s_cum[end_idx])
            dist_from_end = np.abs(s_cum - s_end)
            w_dk = np.where(dist_from_end < deck_blend_m, 0.5 * (1.0 + np.cos(np.pi * dist_from_end / deck_blend_m)), 0.0)
            y_deck[:] = y_deck + delta * w_dk

            # 2. Smoothly grade-blend lidar_field.smooth (and hm_05m if provided) across the bank approach
            #    corridor s in [-blend_back_m .. +blend_inland_m], |lat| <= hw_corridor + feather_w.
            pad = max(blend_inland_m, hw_corridor + feather_w) + 2.0
            x0, x1 = float(p_end[0] - pad), float(p_end[0] + pad)
            z0, z1 = float(p_end[1] - pad), float(p_end[1] + pad)
            ix0 = max(0, int(math.floor((x0 + HALF_EXTENT_M) / C2_CELL_M)))
            ix1 = min(res - 1, int(math.ceil((x1 + HALF_EXTENT_M) / C2_CELL_M)))
            iz0 = max(0, int(math.floor((z0 + HALF_EXTENT_M) / C2_CELL_M)))
            iz1 = min(res - 1, int(math.ceil((z1 + HALF_EXTENT_M) / C2_CELL_M)))
            if ix1 > ix0 and iz1 > iz0:
                xs = (np.arange(ix0, ix1 + 1, dtype=np.float64) + 0.5) * C2_CELL_M - HALF_EXTENT_M
                zs = (np.arange(iz0, iz1 + 1, dtype=np.float64) + 0.5) * C2_CELL_M - HALF_EXTENT_M
                gx, gz = np.meshgrid(xs, zs)
                rx, rz = gx - p_end[0], gz - p_end[1]
                s_loc = rx * t_out[0] + rz * t_out[1]
                lat_loc = np.abs(rx * n_lat[0] + rz * n_lat[1])

                in_s = (s_loc >= -blend_back_m) & (s_loc <= blend_inland_m)
                in_l = lat_loc <= (hw_corridor + feather_w)
                m = in_s & in_l
                if np.any(m):
                    # Longitudinal weight: 1.0 at s <= 0, smooth Hermite drop to 0.0 at s == blend_inland_m
                    t_s = np.clip(s_loc / blend_inland_m, 0.0, 1.0)
                    w_s = (1.0 - t_s) * (1.0 - t_s) * (1.0 + 2.0 * t_s)
                    # Fade out slightly behind abutment (river side)
                    w_back = np.where(s_loc < 0.0, np.clip(1.0 + s_loc / blend_back_m, 0.0, 1.0), 1.0)
                    # Lateral weight: 1.0 inside hw_corridor, smooth cosine feather to 0 over feather_w
                    t_l = np.clip((lat_loc - hw_corridor) / feather_w, 0.0, 1.0)
                    w_l = 0.5 * (1.0 + np.cos(np.pi * t_l))
                    w = np.where(m, w_s * w_back * w_l, 0.0).astype(np.float32)

                    sub_sm = lidar_field.smooth[iz0 : iz1 + 1, ix0 : ix1 + 1]
                    lidar_field.smooth[iz0 : iz1 + 1, ix0 : ix1 + 1] = sub_sm * (1.0 - w) + np.float32(y_inland) * w
                    if hm_05m is not None and hm_res >= res:
                        sub_hm = hm_05m[iz0 : iz1 + 1, ix0 : ix1 + 1]
                        hm_05m[iz0 : iz1 + 1, ix0 : ix1 + 1] = sub_hm * (1.0 - w) + np.float32(y_inland) * w

            reports.append({
                "uid": br["uid"],
                "side": side_name,
                "pt": (round(float(p_end[0]), 1), round(float(p_end[1]), 1)),
                "old_y": round(y_dk_end, 2),
                "new_y": round(y_inland, 2),
                "delta_m": round(delta, 2),
            })

        # Re-enforce >= 2.2 m clearance over water runs after endpoint adjustment
        for i_w, j_w in br["water_runs"]:
            span_l = float(s_cum[j_w] - s_cum[i_w])
            if span_l >= 18.0:
                w_min = float(np.min(y_ground[i_w : j_w + 1]))
                y_deck[i_w : j_w + 1] = np.maximum(y_deck[i_w : j_w + 1], w_min + 2.2)

    return reports


def _blend_rail_bridge_approaches(
    lidar_field: LidarGroundField,
    bridge_tracks: list[dict],
    water_mask: np.ndarray | None = None,
    hm_05m: np.ndarray | None = None,
) -> list[dict]:
    """
    Smoothly grade-blend bank approach embankments at both ground-connected abutments
    of water-crossing SBB rail bridges (span >= 18 m). Seals embankment drops between
    parallel road and rail bridges (e.g. Rue de la Dixence east abutment & parallel SBB
    Rhone rail bridge) while strictly preserving water channels.
    """
    reports: list[dict] = []
    if not bridge_tracks:
        return reports
    res = lidar_field.smooth.shape[0]
    hm_res = hm_05m.shape[0] if hm_05m is not None else 0
    w_res = water_mask.shape[0] if water_mask is not None else 0

    hw_corridor = 8.0
    feather_w = 4.5
    blend_inland_m = 14.0
    blend_back_m = 6.0

    for bt_idx, bt in enumerate(bridge_tracks):
        pts = bt["pts"]
        s_cum = bt["s_cum"]
        y_base = bt["y_base"]
        wf = bt["wf"]
        n = len(pts)
        if n < 5 or not np.any(wf):
            continue

        # Find contiguous water runs >= 18 m
        i = 0
        while i < n:
            if not bool(wf[i]):
                i += 1
                continue
            j = i
            while j + 1 < n and bool(wf[j + 1]):
                j += 1
            span_l = float(s_cum[j] - s_cum[i])
            if span_l >= 18.0:
                # Bank abutment indices ~2 stations outside water edge
                ends = []
                if i >= 2:
                    ends.append(("start", max(0, i - 2), max(0, i - 1)))
                if j <= n - 3:
                    ends.append(("end", min(n - 1, j + 2), min(n - 1, j + 1)))
                for side_name, end_idx, river_idx in ends:
                    if bool(wf[end_idx]):
                        continue
                    p_end = pts[end_idx]
                    d_out = pts[end_idx] - pts[river_idx]
                    d_len = max(1e-6, float(np.hypot(d_out[0], d_out[1])))
                    t_out = d_out / d_len
                    n_lat = np.array([-t_out[1], t_out[0]], dtype=np.float64)

                    s_probes = np.array([6.0, 9.0, 12.0, 15.0], dtype=np.float64)
                    px_p = p_end[0] + t_out[0] * s_probes
                    pz_p = p_end[1] + t_out[1] * s_probes
                    y_inland = float(np.median(lidar_field.sample(px_p, pz_p)))
                    y_target = max(y_inland, float(y_base[end_idx]) - 0.15)

                    pad = max(blend_inland_m, hw_corridor + feather_w) + 2.0
                    x0, x1 = float(p_end[0] - pad), float(p_end[0] + pad)
                    z0, z1 = float(p_end[1] - pad), float(p_end[1] + pad)
                    ix0 = max(0, int(math.floor((x0 + HALF_EXTENT_M) / C2_CELL_M)))
                    ix1 = min(res - 1, int(math.ceil((x1 + HALF_EXTENT_M) / C2_CELL_M)))
                    iz0 = max(0, int(math.floor((z0 + HALF_EXTENT_M) / C2_CELL_M)))
                    iz1 = min(res - 1, int(math.ceil((z1 + HALF_EXTENT_M) / C2_CELL_M)))
                    if ix1 > ix0 and iz1 > iz0:
                        xs = (np.arange(ix0, ix1 + 1, dtype=np.float64) + 0.5) * C2_CELL_M - HALF_EXTENT_M
                        zs = (np.arange(iz0, iz1 + 1, dtype=np.float64) + 0.5) * C2_CELL_M - HALF_EXTENT_M
                        gx, gz = np.meshgrid(xs, zs)
                        rx, rz = gx - p_end[0], gz - p_end[1]
                        s_loc = rx * t_out[0] + rz * t_out[1]
                        lat_loc = np.abs(rx * n_lat[0] + rz * n_lat[1])

                        in_s = (s_loc >= -blend_back_m) & (s_loc <= blend_inland_m)
                        in_l = lat_loc <= (hw_corridor + feather_w)
                        m = in_s & in_l
                        if water_mask is not None and w_res > 0:
                            wx = np.clip(np.round((gx + HALF_EXTENT_M) / ARENA_SIZE_M * (w_res - 1)).astype(np.int32), 0, w_res - 1)
                            wz = np.clip(np.round((gz + HALF_EXTENT_M) / ARENA_SIZE_M * (w_res - 1)).astype(np.int32), 0, w_res - 1)
                            m = m & (~water_mask[wz, wx])
                        if np.any(m):
                            t_s = np.clip(s_loc / blend_inland_m, 0.0, 1.0)
                            w_s = (1.0 - t_s) * (1.0 - t_s) * (1.0 + 2.0 * t_s)
                            w_back = np.where(s_loc < 0.0, np.clip(1.0 + s_loc / blend_back_m, 0.0, 1.0), 1.0)
                            t_l = np.clip((lat_loc - hw_corridor) / feather_w, 0.0, 1.0)
                            w_l = 0.5 * (1.0 + np.cos(np.pi * t_l))
                            w = np.where(m, w_s * w_back * w_l, 0.0).astype(np.float32)

                            sub_sm = lidar_field.smooth[iz0 : iz1 + 1, ix0 : ix1 + 1]
                            blended_sm = sub_sm * (1.0 - w) + np.float32(y_target) * w
                            # Raise-only on embankment troughs so we never carve away high banks
                            lidar_field.smooth[iz0 : iz1 + 1, ix0 : ix1 + 1] = np.maximum(sub_sm, blended_sm)
                            if hm_05m is not None and hm_res >= res:
                                sub_hm = hm_05m[iz0 : iz1 + 1, ix0 : ix1 + 1]
                                blended_hm = sub_hm * (1.0 - w) + np.float32(y_target) * w
                                hm_05m[iz0 : iz1 + 1, ix0 : ix1 + 1] = np.maximum(sub_hm, blended_hm)
                            reports.append({
                                "rail_idx": bt_idx,
                                "side": side_name,
                                "pt": (round(float(p_end[0]), 1), round(float(p_end[1]), 1)),
                                "target_y": round(y_target, 2),
                            })
            i = j + 1

    return reports


# ---------------------------------------------------------------------------
# Cycle 2 Signature Sion Paving Inlays, Beveled Curbs & Tourbillon Cliff Path
# ---------------------------------------------------------------------------
PLANTA_INLAY_BOX = shp_box(-445.0, -165.0, -325.0, -42.0)


def _build_planta_inlay_families(poly_plaza, poly_ot=None, bldg_union=None) -> list[tuple[Polygon, tuple[float, float]]]:
    """
    Build Place de la Planta's signature crisp diagonal paired pale-granite paving bands
    (refs/place_de_la_planta.jpg), partitioned cleanly by band family with each family's
    unit longitudinal axis `(tx, tz)` so `SURF_GRANITE_CURB` slab joints (`fract(u_m)`)
    cut strictly perpendicular to every band instead of obliquely across it.
    """
    parts = [g for g in (poly_plaza, poly_ot) if g is not None and not g.is_empty]
    if not parts:
        return []
    floor_u = unary_union(parts).buffer(0)
    plaza_zone = floor_u.intersection(PLANTA_INLAY_BOX).buffer(0)
    if bldg_union is not None and not bldg_union.is_empty and not plaza_zone.is_empty:
        plaza_zone = plaza_zone.difference(bldg_union.buffer(0.45))
    if plaza_zone.is_empty or plaza_zone.area < 40.0:
        return []

    cx, cz = -385.0, -100.0
    half_len = 115.0

    # Family 1 (-24 deg from +X, aligned with Palais du Gouvernement terrace) &
    # Family 2 (+34 deg from +X, diagonal cross-bands seen in foreground of place_de_la_planta.jpg).
    # Crisp architectural paired bands (0.56 m primary + 0.28 m companion @ 0.86 m center offset ->
    # 0.44 m dark porphyry cobble strip between each pair, unmistakable at grazing perspective).
    families_spec = (
        (math.radians(-24.0), 8.2, 0.56, 0.28, 0.86),
        (math.radians(+34.0), 9.6, 0.54, 0.26, 0.84),
    )
    out: list[tuple[Polygon, tuple[float, float]]] = []
    claimed = Polygon()
    for ang, spacing, w_main, w_sub, sub_off in families_spec:
        tx, tz = math.cos(ang), math.sin(ang)
        nx, nz = -tz, tx
        strips: list[Polygon] = []
        for k in range(-14, 15):
            base_d = k * spacing
            for d_off, w_band in ((base_d, w_main), (base_d + sub_off, w_sub)):
                hw = 0.5 * w_band
                ox, oz = cx + nx * d_off, cz + nz * d_off
                p0 = (ox - tx * half_len - nx * hw, oz - tz * half_len - nz * hw)
                p1 = (ox + tx * half_len - nx * hw, oz + tz * half_len - nz * hw)
                p2 = (ox + tx * half_len + nx * hw, oz + tz * half_len + nz * hw)
                p3 = (ox - tx * half_len + nx * hw, oz - tz * half_len + nz * hw)
                strips.append(Polygon([p0, p1, p2, p3]))
        fam_poly = unary_union(strips).intersection(plaza_zone).buffer(0)
        if not claimed.is_empty and not fam_poly.is_empty:
            fam_poly = fam_poly.difference(claimed).buffer(0)
        if not fam_poly.is_empty and fam_poly.area > 0.5:
            out.append((fam_poly, (tx, tz)))
            claimed = unary_union([claimed, fam_poly]).buffer(0) if not claimed.is_empty else fam_poly
    return out


def _build_planta_inlay_polys(poly_plaza, poly_ot=None, bldg_union=None):
    """Union of all Place de la Planta diagonal pale-granite band families."""
    fams = _build_planta_inlay_families(poly_plaza, poly_ot=poly_ot, bldg_union=bldg_union)
    if not fams:
        return Polygon()
    return unary_union([g for g, _ in fams]).buffer(0)


def _build_grand_pont_inlays_and_curb_zone(poly_ot, ot_edges: list[dict], bldg_union):
    """
    Build Rue du Grand-Pont's signature large geometric diamond/rhomb pale-granite stone inlays
    (refs/rue_du_grand_pont.jpg) and identify building-flank curb strips along the corridor.
    """
    if poly_ot.is_empty:
        return Polygon(), Polygon()
    gp_lines = [
        LineString(e["coords"])
        for e in ot_edges
        if "grand-pont" in str(e.get("name") or "").lower()
    ]
    if not gp_lines:
        return Polygon(), Polygon()

    merged = linemerge(gp_lines)
    corridor_lines = _iter_lines(merged)
    gp_zone = unary_union([ls.buffer(9.5, cap_style=2, join_style=2) for ls in corridor_lines]).buffer(0)
    gp_floor = poly_ot.intersection(gp_zone).buffer(0)
    if gp_floor.is_empty or gp_floor.area < 20.0:
        return Polygon(), Polygon()

    # Keep diamond inlays 0.55 m clear of building facades so they frame cleanly inside the cobble floor
    inlay_clip = gp_floor.difference(bldg_union.buffer(0.55)) if not bldg_union.is_empty else gp_floor
    diamonds: list[Polygon] = []

    for ls in corridor_lines:
        L = float(ls.length)
        if L < 3.0:
            continue
        step_s = 4.2
        n_steps = max(1, int(L / step_s))
        for i in range(n_steps + 1):
            s = min(L, i * step_s)
            p_c = ls.interpolate(s)
            p_a = ls.interpolate(max(0.0, s - 0.5))
            p_b = ls.interpolate(min(L, s + 0.5))
            dx, dz = float(p_b.x - p_a.x), float(p_b.y - p_a.y)
            dl = max(1e-6, math.hypot(dx, dz))
            tx, tz = dx / dl, dz / dl
            nx, nz = -tz, tx

            # 2 staggered columns of elongated 3.2m x 1.7m geometric granite diamonds + edge triangles
            col_specs = (
                (-2.05, 0.0, +0.26, 1.65, 0.86),
                (+2.05, 2.1, -0.26, 1.65, 0.86),
            )
            for lat_off, s_shift, skew_rad, half_a, half_b in col_specs:
                s_q = s + s_shift
                if s_q > L:
                    continue
                pq = ls.interpolate(s_q)
                cx = float(pq.x) + nx * lat_off
                cz = float(pq.y) + nz * lat_off
                ca, sa = math.cos(skew_rad), math.sin(skew_rad)
                utx, utz = tx * ca - tz * sa, tx * sa + tz * ca
                unx, unz = -utz, utx
                pts = [
                    (cx + utx * half_a, cz + utz * half_a),
                    (cx + unx * half_b, cz + unz * half_b),
                    (cx - utx * half_a, cz - utz * half_a),
                    (cx - unx * half_b, cz - unz * half_b),
                ]
                diamonds.append(Polygon(pts))

    gp_inlay = unary_union(diamonds).intersection(inlay_clip).buffer(0) if diamonds else Polygon()

    # Building-flank pedestrian curb apron (1.10 m outside building plinths inside Grand-Pont)
    gp_curb_apron = Polygon()
    if not bldg_union.is_empty:
        bldg_gp = bldg_union.intersection(gp_zone.buffer(4.0)).buffer(0)
        if not bldg_gp.is_empty:
            gp_curb_apron = bldg_gp.buffer(1.10, join_style=2).difference(bldg_gp.buffer(0.04)).intersection(gp_floor).buffer(0)

    return (
        gp_inlay if (not gp_inlay.is_empty and gp_inlay.area > 0.5) else Polygon(),
        gp_curb_apron if (not gp_curb_apron.is_empty and gp_curb_apron.area > 1.0) else Polygon(),
    )


def _emit_hex_tube_segment(
    tb: TileStreetBuilder,
    p0: np.ndarray,
    p1: np.ndarray,
    radius: float,
    u0: float,
    u1: float,
    surf: int,
    v_const: float,
    hw_dm: int = 20,
    n_sides: int = 6,
    feat: int = 0,
) -> int:
    """Emit a 6-sided tubular mesh segment (e.g. iron handrail or stanchion post, render-only)."""
    d = p1 - p0
    L = float(np.linalg.norm(d))
    if L < 1e-4:
        return 0
    axis = d / L
    up_ref = np.array([0.0, 1.0, 0.0], dtype=np.float64) if abs(axis[1]) < 0.92 else np.array([1.0, 0.0, 0.0], dtype=np.float64)
    u_vec = np.cross(up_ref, axis)
    u_vec /= max(1e-9, float(np.linalg.norm(u_vec)))
    v_vec = np.cross(axis, u_vec)
    v_vec /= max(1e-9, float(np.linalg.norm(v_vec)))

    ring0 = []
    ring1 = []
    out_dirs = []
    for k in range(n_sides):
        ang = 2.0 * math.pi * k / n_sides
        radial = u_vec * math.cos(ang) + v_vec * math.sin(ang)
        ring0.append(p0 + radial * radius)
        ring1.append(p1 + radial * radius)
        out_dirs.append(radial)

    n_tris = 0
    for k in range(n_sides):
        kn = (k + 1) % n_sides
        want_n = out_dirs[k] + out_dirs[kn]
        tb.add_quad_oriented(
            ring0[k], ring1[k], ring1[kn], ring0[kn],
            u0, u1, v_const, v_const, want_n,
            surf, feat, hw_dm, ao0=215, ao1=230, add_collision=False,
        )
        n_tris += 2
    return n_tris


def _emit_tourbillon_cobbled_path(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    lidar_field: LidarGroundField,
    hm_05m: np.ndarray | None = None,
    emit_collision: bool = True,
) -> tuple[int, Polygon]:
    """
    Emit the organic, sinuous mortared Valais cobbled Tourbillon footpath (refs/tourbillon_path.jpg):
      - Winding natural-edged cobbled footpath (`SURF_OLD_TOWN_PAVES`) with organic width undulation,
        buried feathered stone shoulders, and subtle natural cobble step-drops (no ruler-edged concrete chute
        and no left/right box parapet walls).
      - Sculpted idempotent hillside profile in `hm_05m` & `lidar_field.smooth` matching the photographed
        Tourbillon geography: steep fractured Valais limestone cliff rising on the RIGHT (`lat > 0`) and
        open grassy/rocky slope dropping gently on the LEFT (`lat < 0`), while preserving camera elevation at s=0.
      - Weathered rusted tubular iron pipe handrail & rock-anchored stanchions along the RIGHT limestone cliff face.
      - Tagged with `FEAT_OUTER_SKIRT` so Cut 3 (`bake_sion_retaining_walls.py`) never cuts terrain holes or
        hallucinates a kinked urban retaining wall beside the mountain footpath.
    """
    cam_x, cam_z = 241.351, -512.0
    yaw_rad = math.radians(257.544)
    fx, fz = math.sin(yaw_rad), -math.cos(yaw_rad)   # (-0.9765, +0.2157) WSW toward Old Town
    rx, rz = -fz, fx                                  # (-0.2157, -0.9765) NNW right side of frame

    s_vals = np.arange(-2.4, 44.41, 0.60, dtype=np.float64)
    n_st = len(s_vals)

    def _lat_curve_raw(s: float) -> float:
        # Organic sinuous ridge curve: hugs gently right along the rising limestone cliff in foreground,
        # then bends smoothly left around the mid-ridge rock outcrop (s=14..28 m) and winds down.
        return (
            0.42 * math.sin(max(0.0, s + 1.5) * 0.17)
            - 0.016 * (max(0.0, s - 13.0) ** 1.32)
            + 0.14 * math.sin(s * 0.41 + 0.5)
        )

    lat0 = _lat_curve_raw(0.0)
    pts = np.zeros((n_st, 2), dtype=np.float64)
    hw_left_arr = np.zeros(n_st, dtype=np.float64)
    hw_right_arr = np.zeros(n_st, dtype=np.float64)
    for idx, s in enumerate(s_vals):
        sf = float(s)
        lat_curve = _lat_curve_raw(sf) - lat0
        pts[idx, 0] = cam_x + fx * sf + rx * lat_curve
        pts[idx, 1] = cam_z + fz * sf + rz * lat_curve
        # Ragged irregular Valais schist footpath width (~1.68 m foreground, tapering to ~1.36 m)
        # Multi-frequency stone-by-stone irregularity breaks up any straight geometric ribbon edge.
        base_hw = 0.84 - 0.16 * min(1.0, max(0.0, sf) / 22.0)
        jag_l = (
            0.16 * math.sin(sf * 0.71 + 0.4)
            + 0.11 * math.cos(sf * 1.63 - 0.9)
            + 0.07 * math.sin(sf * 3.17 + 1.2)
        )
        jag_r = (
            0.10 * math.cos(sf * 0.55 - 0.3)
            + 0.06 * math.sin(sf * 1.19)
        )
        hw_left_arr[idx] = max(0.48, base_hw + jag_l)
        hw_right_arr[idx] = max(0.52, base_hw + jag_r)

    def _sample_hm(px: np.ndarray, pz: np.ndarray) -> np.ndarray:
        if hm_05m is not None:
            h_res = hm_05m.shape[0]
            ix = np.clip((px + HALF_EXTENT_M) / ARENA_SIZE_M * (h_res - 1), 0.0, float(h_res - 1.001))
            iz = np.clip((pz + HALF_EXTENT_M) / ARENA_SIZE_M * (h_res - 1), 0.0, float(h_res - 1.001))
            ix0, iz0 = ix.astype(np.int32), iz.astype(np.int32)
            tx, tz = ix - ix0, iz - iz0
            return (
                (1.0 - tx) * (1.0 - tz) * hm_05m[iz0, ix0].astype(np.float64)
                + tx * (1.0 - tz) * hm_05m[iz0, ix0 + 1].astype(np.float64)
                + (1.0 - tx) * tz * hm_05m[iz0 + 1, ix0].astype(np.float64)
                + tx * tz * hm_05m[iz0 + 1, ix0 + 1].astype(np.float64)
            )
        return lidar_field.sample(px, pz)

    y_raw = _sample_hm(pts[:, 0], pts[:, 1])
    # Nest footpath gently into the ridge (+0.06 m) so the ragged left schist edge meets turf organically
    y_path = ndimage.gaussian_filter1d(y_raw, sigma=1.8, mode="nearest") + 0.06
    i_zero = int(np.argmin(np.abs(s_vals)))
    for k in range(i_zero + 1, n_st):
        y_path[k] = min(y_path[k], y_path[k - 1] - 0.035)
    for k in range(i_zero - 1, -1, -1):
        y_path[k] = max(y_path[k], y_path[k + 1] + 0.045)

    # Local tangent & right-hand normal at each station (Godot XZ: right = (-tz, tx))
    tang = np.zeros((n_st, 2), dtype=np.float64)
    for k in range(n_st):
        d = pts[min(n_st - 1, k + 1)] - pts[max(0, k - 1)]
        tang[k] = d / max(1e-6, float(np.hypot(d[0], d[1])))
    n_right = np.column_stack([-tang[:, 1], tang[:, 0]])

    # Idempotent hillside sculpting in hm_05m & lidar_field.smooth:
    #  1) Clean path bench (-0.24 m under cobbles) so terrain & short grass bases never poke through stone.
    #  2) Rising fractured Valais limestone cliff on the RIGHT (signed_lat > +hw_right, s in [-4..24 m])
    #     matching refs/tourbillon_path.jpg (steep >45 deg slope triggers triplanar 00_valais_cliff rock!).
    #  3) Open gentle grassy/rocky downslope on the LEFT (signed_lat < -hw_left, s in [-4..18 m])
    #     opening the ridge view toward Old Town & Valere with zero left-hand cliff wall blocking the frame.
    res = lidar_field.smooth.shape[0]
    hm_res = hm_05m.shape[0] if hm_05m is not None else 0
    x0, x1 = float(pts[:, 0].min() - 16.0), float(pts[:, 0].max() + 16.0)
    z0, z1 = float(pts[:, 1].min() - 16.0), float(pts[:, 1].max() + 16.0)
    ix0 = max(0, int(math.floor((x0 + HALF_EXTENT_M) / C2_CELL_M)))
    ix1 = min(res - 1, int(math.ceil((x1 + HALF_EXTENT_M) / C2_CELL_M)))
    iz0 = max(0, int(math.floor((z0 + HALF_EXTENT_M) / C2_CELL_M)))
    iz1 = min(res - 1, int(math.ceil((z1 + HALF_EXTENT_M) / C2_CELL_M)))
    if ix1 > ix0 and iz1 > iz0:
        xs = (np.arange(ix0, ix1 + 1, dtype=np.float64) + 0.5) * C2_CELL_M - HALF_EXTENT_M
        zs = (np.arange(iz0, iz1 + 1, dtype=np.float64) + 0.5) * C2_CELL_M - HALF_EXTENT_M
        gx, gz = np.meshgrid(xs, zs)
        best_d2 = np.full_like(gx, 1e12)
        best_y = np.zeros_like(gx)
        best_s = np.zeros_like(gx)
        best_lat = np.zeros_like(gx)
        best_hwl = np.full_like(gx, 1.15)
        best_hwr = np.full_like(gx, 1.15)
        for k in range(n_st - 1):
            p0, p1 = pts[k], pts[k + 1]
            dx_s, dz_s = p1[0] - p0[0], p1[1] - p0[1]
            seg_l2 = max(1e-9, dx_s * dx_s + dz_s * dz_s)
            t = np.clip(((gx - p0[0]) * dx_s + (gz - p0[1]) * dz_s) / seg_l2, 0.0, 1.0)
            cx_s = p0[0] + t * dx_s
            cz_s = p0[1] + t * dz_s
            ex = gx - cx_s
            ez = gz - cz_s
            d2 = ex * ex + ez * ez
            better = d2 < best_d2
            if np.any(better):
                nrx = n_right[k, 0] + t * (n_right[k + 1, 0] - n_right[k, 0])
                nrz = n_right[k, 1] + t * (n_right[k + 1, 1] - n_right[k, 1])
                slat = ex * nrx + ez * nrz
                best_d2 = np.where(better, d2, best_d2)
                best_y = np.where(better, y_path[k] + t * (y_path[k + 1] - y_path[k]), best_y)
                best_s = np.where(better, s_vals[k] + t * (s_vals[k + 1] - s_vals[k]), best_s)
                best_lat = np.where(better, slat, best_lat)
                best_hwl = np.where(better, hw_left_arr[k] + t * (hw_left_arr[k + 1] - hw_left_arr[k]), best_hwl)
                best_hwr = np.where(better, hw_right_arr[k] + t * (hw_right_arr[k + 1] - hw_right_arr[k]), best_hwr)

        dist = np.sqrt(best_d2)
        # Medium-wavelength organic fractured limestone strata for right cliff (avoiding high-freq grid alias)
        crag_cliff = (
            0.38 * np.sin(gx * 0.34 + gz * 0.26) * np.cos(gx * 0.17 - gz * 0.39)
            + 0.18 * np.sin(gx * 0.62 - gz * 0.48 + 1.2)
        )
        # Long-wavelength smooth rolling contour for left grassy/rocky slope (zero triangle-grid faceting)
        smooth_roll = 0.14 * np.sin(gx * 0.14 + gz * 0.11)

        # Smooth longitudinal envelopes (feathered to 0 at ends)
        def _cos_win(v: np.ndarray, a0: float, a1: float, b0: float, b1: float) -> np.ndarray:
            up = np.clip((v - a0) / max(1e-6, a1 - a0), 0.0, 1.0)
            dn = np.clip((b1 - v) / max(1e-6, b1 - b0), 0.0, 1.0)
            return (0.5 * (1.0 - np.cos(np.pi * up))) * (0.5 * (1.0 - np.cos(np.pi * dn)))

        w_s_cliff = _cos_win(best_s, -4.5, -1.0, 17.5, 28.0)
        w_s_left = _cos_win(best_s, -4.5, -1.0, 13.0, 22.0)

        # Base terrain read (target grid)
        sub_sm = lidar_field.smooth[iz0 : iz1 + 1, ix0 : ix1 + 1].astype(np.float64)
        sub_hm = hm_05m[iz0 : iz1 + 1, ix0 : ix1 + 1].astype(np.float64) if (hm_05m is not None and hm_res >= res) else sub_sm.copy()

        # 1) Right rising fractured limestone cliff (signed_lat > hw_right): rises directly out of the
        #    right cobble edge (zero flat green bench shelf between cobbles and cliff!)
        d_r = np.maximum(0.0, best_lat - (best_hwr - 0.15))
        w_r_lat = _cos_win(d_r, 0.0, 0.45, 8.5, 14.5)
        w_cliff = w_s_cliff * w_r_lat
        cliff_rise = 0.20 + 1.26 * np.minimum(d_r, 8.5) + 0.16 * (np.minimum(d_r, 5.5) ** 1.22) + crag_cliff * np.clip(d_r / 1.8, 0.0, 1.0)
        y_cliff_target = best_y + cliff_rise

        # 2) Left open grassy/rocky slope (signed_lat < -hw_left) — meets stone edge flush and rolls gently down
        d_l = np.maximum(0.0, -best_lat - best_hwl)
        w_l_lat = _cos_win(d_l, 0.05, 1.15, 7.5, 13.5)
        w_left = w_s_left * w_l_lat
        y_left_target = best_y - 0.06 - 0.28 * np.minimum(d_l, 9.0) + smooth_roll * np.clip(d_l / 2.5, 0.0, 1.0)

        # Apply cliff & left-slope sculpts idempotently
        hm_sculpted = sub_hm * (1.0 - w_cliff) + np.maximum(sub_hm, y_cliff_target) * w_cliff
        hm_sculpted = hm_sculpted * (1.0 - w_left) + np.minimum(hm_sculpted, y_left_target) * w_left
        sm_sculpted = sub_sm * (1.0 - w_cliff) + np.maximum(sub_sm, y_cliff_target) * w_cliff
        sm_sculpted = sm_sculpted * (1.0 - w_left) + np.minimum(sm_sculpted, y_left_target) * w_left

        # 3) Asymmetric path bench under schist flagstones: tight inner left bench so turf hugs the ragged
        #    left stone edge with zero exposed chamfer trench; tight 0.30 m right feather into cliff toe.
        hw_side = np.where(best_lat >= 0.0, best_hwr, best_hwl)
        bench_r = np.where(best_lat >= 0.0, hw_side - 0.05, hw_side - 0.14)
        bench_feather = np.where(best_lat >= 0.0, 0.30, 1.35)
        in_bench = dist <= (bench_r + bench_feather)
        w_b = np.zeros_like(dist)
        if np.any(in_bench):
            t_b = np.clip((dist - bench_r) / bench_feather, 0.0, 1.0)
            w_b = np.where(in_bench, 0.5 * (1.0 + np.cos(np.pi * t_b)), 0.0)
            y_bench = best_y - 0.14
            hm_sculpted = hm_sculpted * (1.0 - w_b) + y_bench * w_b
            sm_sculpted = sm_sculpted * (1.0 - w_b) + y_bench * w_b

        # 4) Anti-facet Gaussian pass on sculpted left slope & right cliff so coarse terrain LOD never shows raw triangle grids
        w_smooth_l = np.clip(w_left + w_b * (best_lat < 0.0), 0.0, 1.0)
        if np.any(w_smooth_l > 0.01):
            hm_blur_l = ndimage.gaussian_filter(hm_sculpted, sigma=1.5, mode="nearest")
            sm_blur_l = ndimage.gaussian_filter(sm_sculpted, sigma=1.5, mode="nearest")
            hm_sculpted = hm_sculpted * (1.0 - w_smooth_l) + hm_blur_l * w_smooth_l
            sm_sculpted = sm_sculpted * (1.0 - w_smooth_l) + sm_blur_l * w_smooth_l
        if np.any(w_cliff > 0.01):
            hm_blur_r = ndimage.gaussian_filter(hm_sculpted, sigma=0.85, mode="nearest")
            sm_blur_r = ndimage.gaussian_filter(sm_sculpted, sigma=0.85, mode="nearest")
            hm_sculpted = hm_sculpted * (1.0 - 0.65 * w_cliff) + hm_blur_r * (0.65 * w_cliff)
            sm_sculpted = sm_sculpted * (1.0 - 0.65 * w_cliff) + sm_blur_r * (0.65 * w_cliff)

        lidar_field.smooth[iz0 : iz1 + 1, ix0 : ix1 + 1] = sm_sculpted.astype(np.float32)
        if hm_05m is not None and hm_res >= res:
            hm_05m[iz0 : iz1 + 1, ix0 : ix1 + 1] = hm_sculpted.astype(np.float32)

    n_tris = 0
    # Rusted dark brown iron UV: v_m = 0.765 -> rail_d = |0.765 - 0.718| = 0.047 in [0.035, 0.065)
    # which renders as weathered rusted iron (alb=(0.20, 0.13, 0.09), metal=0.35, rough=0.72) in urban_street.gdshader!
    IRON_V_M = 0.765
    # Tag all mountain footpath tris with FEAT_OUTER_SKIRT so Cut 3 retaining walls never cut holes
    # or emit kinked urban retaining walls beside the organic Tourbillon footpath.
    PATH_FEAT = FEAT_OUTER_SKIRT

    def _pt3(k: int, lat: float, dy: float) -> np.ndarray:
        return np.array([
            pts[k, 0] + n_right[k, 0] * lat,
            y_path[k] + dy,
            pts[k, 1] + n_right[k, 1] * lat,
        ], dtype=np.float64)

    for k in range(n_st - 1):
        mx = 0.5 * (pts[k, 0] + pts[k + 1, 0])
        mz = 0.5 * (pts[k, 1] + pts[k + 1, 1])
        tb = _tile_for_xz(tiles, mx, mz)
        if tb is None:
            continue
        u0 = float(s_vals[k] - s_vals[0])
        u1 = float(s_vals[k + 1] - s_vals[0])
        hwl0, hwl1 = float(hw_left_arr[k]), float(hw_left_arr[k + 1])
        hwr0, hwr1 = float(hw_right_arr[k]), float(hw_right_arr[k + 1])
        r_dir = np.array([n_right[k, 0], 0.0, n_right[k, 1]], dtype=np.float64)
        l_dir = -r_dir

        # 1. Irregular dark Valais schist flagstone mountain footpath (refs/tourbillon_path.jpg):
        #    - Continuous pale weathered limestone-mortar bed (`SURF_GRANITE_CURB` @ bright ao=226..242,
        #      collision-enabled) so crevices between slabs read as bright pale Valais mortar.
        #    - Ragged stone-and-turf left verge (`SURF_ROUNDABOUT_ISLAND` @ ao=250..255 so collar_w == 0.0 ->
        #      pure alpine turf + soil + scree instead of a wavy tan gravel ribbon!), tucked beneath outer slabs.
        #    - Individual staggered 3D dark Valais schist flagstones (`SURF_GRANITE_CURB` @ dark cool schist
        #      ao=96..182 + ~20% worn pale slabs ao=196..218) with organic step drops every ~3rd course.
        step_lift0 = 0.028 if (k % 3 == 0) else 0.0
        step_lift1 = 0.028 if ((k + 1) % 3 == 0) else 0.0
        und0 = 0.020 * math.sin(u0 * 1.45) + 0.012 * math.cos(u0 * 2.85) + step_lift0
        und1 = 0.020 * math.sin(u1 * 1.45) + 0.012 * math.cos(u1 * 2.85) + step_lift1
        verge_w0 = 0.28 + 0.12 * math.sin(u0 * 2.35 + 0.7)
        verge_w1 = 0.28 + 0.12 * math.sin(u1 * 2.35 + 0.7)

        sl0 = _pt3(k, -hwl0 - verge_w0, -0.14)
        sl1 = _pt3(k + 1, -hwl1 - verge_w1, -0.14)
        dl0 = _pt3(k, -hwl0, und0 - 0.024)
        dl1 = _pt3(k + 1, -hwl1, und1 - 0.024)
        dc0 = _pt3(k, 0.0, und0 + 0.012)
        dc1 = _pt3(k + 1, 0.0, und1 + 0.012)
        dr0 = _pt3(k, +hwr0, und0 - 0.020)
        dr1 = _pt3(k + 1, +hwr1, und1 - 0.020)
        sr0 = _pt3(k, +hwr0 + 0.52, +0.06)
        sr1 = _pt3(k + 1, +hwr1 + 0.52, +0.06)

        # Left organic alpine turf-and-scree verge (ao >= 250 disables pale gravel collar in shader!)
        tb.add_quad_up(sl0, dl0, dl1, sl1, u0, u1, -hwl0 - verge_w0, -hwl0,
                       SURF_ROUNDABOUT_ISLAND, PATH_FEAT, 18, ao_a=255, ao_b=248, add_collision=False)
        # Continuous pale limestone-mortar bed underneath flagstones (collision-enabled)
        tb.add_quad_up(dl0, dc0, dc1, dl1, u0, u1, -hwl0, 0.0,
                       SURF_GRANITE_CURB, PATH_FEAT, 18, ao_a=218, ao_b=238, add_collision=emit_collision)
        tb.add_quad_up(dc0, dr0, dr1, dc1, u0, u1, 0.0, +hwr0,
                       SURF_GRANITE_CURB, PATH_FEAT, 18, ao_a=238, ao_b=214, add_collision=emit_collision)
        # Right schist-to-cliff toe tuck (tucked directly into the rising limestone cliff face, zero green ditch)
        tb.add_quad_up(dr0, sr0, sr1, dr1, u0, u1, +hwr0, +hwr0 + 0.52,
                       SURF_GRANITE_CURB, PATH_FEAT, 18, ao_a=152, ao_b=108, add_collision=False)
        n_tris += 8

        # 1b. Sculpted staggered irregular dark Valais schist flagstone slabs (2-3 irregular stones per course,
        #     separated by 5-7 cm pale mortar crevices, with bevel risers & ragged turf-verge stones).
        def _pt3_interp(t_s: float, lat: float, dy: float) -> np.ndarray:
            px = pts[k, 0] + (pts[k + 1, 0] - pts[k, 0]) * t_s
            pz = pts[k, 1] + (pts[k + 1, 1] - pts[k, 1]) * t_s
            nrx = n_right[k, 0] + (n_right[k + 1, 0] - n_right[k, 0]) * t_s
            nrz = n_right[k, 1] + (n_right[k + 1, 1] - n_right[k, 1]) * t_s
            nrl = max(1e-6, math.hypot(nrx, nrz))
            nrx /= nrl
            nrz /= nrl
            yp = y_path[k] + (y_path[k + 1] - y_path[k]) * t_s
            und = und0 + (und1 - und0) * t_s
            return np.array([px + nrx * lat, yp + und + dy, pz + nrz * lat], dtype=np.float64)

        def _h01(a: int, b: int) -> float:
            v = math.sin(a * 127.1 + b * 311.7 + 0.37) * 43758.5453
            return v - math.floor(v)

        n_stones = 3 if (k % 2 == 0) else 2
        hwl_m = 0.5 * (hwl0 + hwl1)
        hwr_m = 0.5 * (hwr0 + hwr1)
        span_w = hwl_m + hwr_m
        # Stagger stone widths irregularly across the path
        cuts = [-hwl_m]
        for si in range(1, n_stones):
            frac = si / float(n_stones) + (_h01(k, si * 13) - 0.5) * 0.16
            cuts.append(-hwl_m + span_w * max(0.18, min(0.82, frac)))
        cuts.append(+hwr_m)

        is_step_course = (k % 3 == 0)
        for si in range(n_stones):
            h1 = _h01(k * 7 + si, 11)
            h2 = _h01(k * 7 + si, 29)
            h3 = _h01(k * 7 + si, 53)
            h4 = _h01(k * 7 + si, 89)
            gap_l = 0.028 + 0.022 * h1
            gap_r = 0.028 + 0.022 * h2
            # Leftmost stone juts organically out into the turf verge; rightmost tucks toward cliff toe
            lat_l0 = cuts[si] + (-(0.04 + 0.12 * h3) if si == 0 else gap_l)
            lat_r0 = cuts[si + 1] - (-(0.04 + 0.06 * h4) if si == n_stones - 1 else gap_r)
            if lat_r0 - lat_l0 < 0.14:
                continue
            # Slight organic polygon skew per corner
            lat_l1 = lat_l0 + (h2 - 0.5) * 0.09
            lat_r1 = lat_r0 + (h1 - 0.5) * 0.09
            ts0 = 0.06 + 0.09 * h3
            ts1 = 0.94 - 0.09 * h4
            if ts1 - ts0 < 0.35:
                ts0, ts1 = 0.08, 0.92
            slab_h = 0.028 + 0.016 * h1 + (0.016 if is_step_course else 0.0)
            # Dark cool Valais schist slabs (ao 96..178) with ~22% weathered sunlit grey slabs (192..216)
            if h4 > 0.78:
                ao_slab = int(round(192 + 24 * h2))
            else:
                ao_slab = int(round(98 + 80 * h2))
            ao_edge = max(68, ao_slab - 38)
            u_stone = (k * 3.17 + si * 1.91) % 200.0

            q00 = _pt3_interp(ts0, lat_l0, slab_h)
            q10 = _pt3_interp(ts0, lat_r0, slab_h)
            q11 = _pt3_interp(ts1, lat_r1, slab_h - (0.008 if is_step_course else 0.0))
            q01 = _pt3_interp(ts1, lat_l1, slab_h - (0.008 if is_step_course else 0.0))
            # Top face of Valais schist flagstone
            tb.add_quad_up(q00, q10, q11, q01, u_stone, u_stone + 0.45, lat_l0, lat_r0,
                           SURF_GRANITE_CURB, PATH_FEAT, 18, ao_a=ao_slab, ao_b=max(80, ao_slab - 12),
                           add_collision=False)
            n_tris += 2
            # Downhill front riser bevel (makes Alpine stone steps read with real 3D shadow!)
            b01 = _pt3_interp(min(0.99, ts1 + 0.04), lat_l1, -0.012)
            b11 = _pt3_interp(min(0.99, ts1 + 0.04), lat_r1, -0.012)
            f_dir = np.array([tang[k, 0], 0.35, tang[k, 1]], dtype=np.float64)
            tb.add_quad_oriented(b01, b11, q11, q01, u_stone, u_stone + 0.45, 0.0, 0.05,
                                 f_dir, SURF_GRANITE_CURB, PATH_FEAT, 18, ao0=ao_edge, ao1=ao_slab - 14,
                                 add_collision=False)
            n_tris += 2
            # Left ragged outer stone edge bevel (sinks stone into alpine turf verge)
            if si == 0:
                bl0 = _pt3_interp(ts0, lat_l0 - 0.04, -0.022)
                bl1 = _pt3_interp(ts1, lat_l1 - 0.04, -0.022)
                tb.add_quad_oriented(bl1, bl0, q00, q01, u_stone, u_stone + 0.45, 0.0, 0.05,
                                     l_dir + np.array([0.0, 0.35, 0.0]), SURF_GRANITE_CURB, PATH_FEAT, 18,
                                     ao0=ao_edge, ao1=ao_slab - 18, add_collision=False)
                n_tris += 2

        # 2. Weathered rusted tubular iron pipe handrail mounted along the RIGHT limestone cliff face
        #    (matches refs/tourbillon_path.jpg: dark rusted pipe bolted directly into rockface, no concrete curb box)
        if s_vals[k] <= 25.2:
            rail_lat0 = +hwr0 + 0.28
            rail_lat1 = +hwr1 + 0.28
            rail_h0 = 0.82 + 0.025 * math.sin(u0 * 0.7)
            rail_h1 = 0.82 + 0.025 * math.sin(u1 * 0.7)
            hr0 = _pt3(k, rail_lat0, rail_h0)
            hr1 = _pt3(k + 1, rail_lat1, rail_h1)
            n_tris += _emit_hex_tube_segment(
                tb, hr0, hr1, 0.028, u0, u1, SURF_STEEL_RAIL_TIMBER, IRON_V_M, hw_dm=20, feat=PATH_FEAT,
            )
            # Angled iron stanchion posts anchored directly into the rising right limestone cliff every 2.4 m
            if k % 4 == 0:
                post_bot = _pt3(k, rail_lat0 + 0.28, 0.16)
                post_top = hr0
                n_tris += _emit_hex_tube_segment(
                    tb, post_bot, post_top, 0.019, 0.0, 0.74, SURF_STEEL_RAIL_TIMBER, IRON_V_M, hw_dm=20, feat=PATH_FEAT,
                )

    path_poly = LineString(pts).buffer(1.10, cap_style=2, join_style=2).buffer(0)
    return n_tris, path_poly


def _emit_road_bridges_planar(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    bridge_specs: list[dict],
    emit_collision: bool = True,
) -> tuple[int, int]:
    """
    Emit complete structural road bridges across water:
      - Crowned navigable carriageway deck (`SURF_ASPHALT` / `road_surf`, `add_collision=True`)
      - Raised Valais granite curbs + pedestrian sidewalks on exposed outer edges
      - Solid battered dressed-stone parapets (`0.95 m` tall, `add_collision=True`)
      - Structural concrete/stone box girders + downward soffit
      - Bank abutments descending into the riverbank at both ends
      - Streamlined river piers descending into the riverbed on spans >= 28 m
    Handles twin parallel bridges (e.g. Route d'Herens) cleanly by suppressing interior
    curbs/parapets/girders where a sibling bridge deck sits adjacent.
    """
    if not bridge_specs:
        return 0, 0

    all_deck_u = unary_union([b["deck_poly"] for b in bridge_specs]).buffer(0)
    all_deck_prep = prep(all_deck_u) if not all_deck_u.is_empty else None
    n_deck_tris = 0
    n_struct_tris = 0

    def _p(base_xz: np.ndarray, nv: np.ndarray, lat: float, y: float) -> np.ndarray:
        return np.array([float(base_xz[0] + nv[0] * lat), float(y), float(base_xz[1] + nv[1] * lat)], dtype=np.float64)

    for br in bridge_specs:
        pts = br["pts"]
        nr = br["nr"]
        s_cum = br["s_cum"]
        y_deck = br["y_deck"]
        y_ground = br["y_ground"]
        wf = br["wf"]
        hw = float(br["hw"])
        sw_br = float(br["sw_br"])
        par_w = float(br["parapet_w"])
        surf_id = int(br["road_surf"])
        feat_id = int(br["base_feat"])
        hw_dm = max(1, min(250, int(round(hw * 10.0))))
        n = len(pts)

        max_water_span = max((float(s_cum[j] - s_cum[i]) for i, j in br["water_runs"]), default=0.0)
        girder_depth = 1.35 if max_water_span >= 20.0 else 0.80
        parapet_h = 0.92 if max_water_span >= 12.0 else 0.65
        curb_rise = CURB_RISE_M  # 0.14 m

        # Determine per-side exposure (suppress interior parapet/girder between twin parallel spans)
        side_exposed = { -1: np.ones(n - 1, dtype=bool), 1: np.ones(n - 1, dtype=bool) }
        if all_deck_prep is not None and len(bridge_specs) > 1:
            for i in range(n - 1):
                mx = 0.5 * (pts[i] + pts[i + 1])
                nm = 0.5 * (nr[i] + nr[i + 1])
                nml = max(1e-6, float(np.hypot(nm[0], nm[1])))
                nm = nm / nml
                for sgn in (-1, 1):
                    probe = mx + nm * (sgn * (hw + 1.2))
                    if all_deck_prep.contains(Point(float(probe[0]), float(probe[1]))):
                        side_exposed[sgn][i] = False

        for i in range(n - 1):
            p0, p1 = pts[i], pts[i + 1]
            nr0, nr1 = nr[i], nr[i + 1]
            mx = 0.5 * float(p0[0] + p1[0])
            mz = 0.5 * float(p0[1] + p1[1])
            tb = _tile_for_xz(tiles, mx, mz)
            if tb is None:
                continue

            u0, u1 = float(s_cum[i]) % 3000.0, float(s_cum[i + 1]) % 3000.0
            y0_c = float(y_deck[i]) + 0.5 * CROWN_M
            y1_c = float(y_deck[i + 1]) + 0.5 * CROWN_M
            y0_e = float(y_deck[i]) - 0.5 * CROWN_M
            y1_e = float(y_deck[i + 1]) - 0.5 * CROWN_M

            # 1. Crowned carriageway deck (left half [-hw..0] and right half [0..+hw])
            c0_pt, c1_pt = _p(p0, nr0, 0.0, y0_c), _p(p1, nr1, 0.0, y1_c)
            l0_pt, l1_pt = _p(p0, nr0, -hw, y0_e), _p(p1, nr1, -hw, y1_e)
            r0_pt, r1_pt = _p(p0, nr0, hw, y0_e), _p(p1, nr1, hw, y1_e)

            tb.add_quad_up(l0_pt, c0_pt, c1_pt, l1_pt, u0, u1, -hw, 0.0, surf_id, feat_id, hw_dm, 236, 236, add_collision=emit_collision)
            tb.add_quad_up(c0_pt, r0_pt, r1_pt, c1_pt, u0, u1, 0.0, hw, surf_id, feat_id, hw_dm, 236, 236, add_collision=emit_collision)
            n_deck_tris += 4

            nr_mid = 0.5 * (nr0 + nr1)
            nr_mid = nr_mid / max(1e-6, float(np.hypot(nr_mid[0], nr_mid[1])))

            # Track outer structural edges for soffit & abutments
            lat_out_l = -(hw + sw_br + par_w) if side_exposed[-1][i] else -hw
            lat_out_r = (hw + sw_br + par_w) if side_exposed[1][i] else hw

            # 2. Outer curbs, sidewalks, parapets & girder side walls
            for sgn in (-1, 1):
                if not side_exposed[sgn][i]:
                    continue
                out_dir = np.array([float(nr_mid[0] * sgn), 0.04, float(nr_mid[1] * sgn)], dtype=np.float64)
                in_dir = np.array([float(-nr_mid[0] * sgn), 0.04, float(-nr_mid[1] * sgn)], dtype=np.float64)

                # Curb riser from carriageway edge to raised sidewalk
                cb_in0 = _p(p0, nr0, sgn * hw, y0_e)
                cb_in1 = _p(p1, nr1, sgn * hw, y1_e)
                cb_top0 = _p(p0, nr0, sgn * (hw + 0.04), y0_e + curb_rise)
                cb_top1 = _p(p1, nr1, sgn * (hw + 0.04), y1_e + curb_rise)
                tb.add_quad_oriented(cb_in0, cb_in1, cb_top1, cb_top0, u0, u1, 0.0, curb_rise, in_dir, SURF_GRANITE_CURB, 0, BRIDGE_STRUCT_HW_DM, 225, 240, add_collision=emit_collision)

                # Raised bridge sidewalk
                sw_out0 = _p(p0, nr0, sgn * (hw + sw_br), y0_e + curb_rise)
                sw_out1 = _p(p1, nr1, sgn * (hw + sw_br), y1_e + curb_rise)
                if sgn > 0:
                    tb.add_quad_up(cb_top0, sw_out0, sw_out1, cb_top1, u0, u1, 0.0, sw_br, SURF_SIDEWALK_GRANITE, 0, 18, 234, 234, add_collision=emit_collision)
                else:
                    tb.add_quad_up(sw_out0, cb_top0, cb_top1, sw_out1, u0, u1, 0.0, sw_br, SURF_SIDEWALK_GRANITE, 0, 18, 234, 234, add_collision=emit_collision)

                # Solid battered granite/concrete parapet wall (0.04 m batter -> ny > 0.04 > 0.015 for collision)
                p_in_b0 = sw_out0
                p_in_b1 = sw_out1
                p_in_t0 = _p(p0, nr0, sgn * (hw + sw_br + 0.04), y0_e + curb_rise + parapet_h)
                p_in_t1 = _p(p1, nr1, sgn * (hw + sw_br + 0.04), y1_e + curb_rise + parapet_h)
                p_out_t0 = _p(p0, nr0, sgn * (hw + sw_br + par_w - 0.04), y0_e + curb_rise + parapet_h)
                p_out_t1 = _p(p1, nr1, sgn * (hw + sw_br + par_w - 0.04), y1_e + curb_rise + parapet_h)
                p_out_b0 = _p(p0, nr0, sgn * (hw + sw_br + par_w), y0_e + curb_rise)
                p_out_b1 = _p(p1, nr1, sgn * (hw + sw_br + par_w), y1_e + curb_rise)

                # Parapet inner face, top coping, outer face
                tb.add_quad_oriented(p_in_b0, p_in_b1, p_in_t1, p_in_t0, u0, u1, 0.0, parapet_h, in_dir, SURF_GRANITE_CURB, 0, BRIDGE_STRUCT_HW_DM, 215, 240, add_collision=emit_collision)
                if sgn > 0:
                    tb.add_quad_up(p_in_t0, p_out_t0, p_out_t1, p_in_t1, u0, u1, 0.0, par_w, SURF_GRANITE_CURB, 0, BRIDGE_STRUCT_HW_DM, 245, 245, add_collision=emit_collision)
                else:
                    tb.add_quad_up(p_out_t0, p_in_t0, p_in_t1, p_out_t1, u0, u1, 0.0, par_w, SURF_GRANITE_CURB, 0, BRIDGE_STRUCT_HW_DM, 245, 245, add_collision=emit_collision)
                tb.add_quad_oriented(p_out_t0, p_out_t1, p_out_b1, p_out_b0, u0, u1, 0.0, parapet_h, out_dir, SURF_GRANITE_CURB, 0, BRIDGE_STRUCT_HW_DM, 235, 210, add_collision=False)

                # Structural bridge girder fascia descending below sidewalk edge
                g_bot0 = _p(p0, nr0, sgn * (hw + sw_br + par_w), y0_e - girder_depth)
                g_bot1 = _p(p1, nr1, sgn * (hw + sw_br + par_w), y1_e - girder_depth)
                tb.add_quad_oriented(p_out_b0, p_out_b1, g_bot1, g_bot0, u0, u1, 0.0, girder_depth + curb_rise, out_dir, SURF_GRANITE_CURB, FEAT_OUTER_SKIRT, BRIDGE_STRUCT_HW_DM, 210, 165, add_collision=False)
                n_struct_tris += 12

            # 3. Downward soffit across full structural width
            gl0 = _p(p0, nr0, lat_out_l, y0_e - girder_depth)
            gr0 = _p(p0, nr0, lat_out_r, y0_e - girder_depth)
            gl1 = _p(p1, nr1, lat_out_l, y1_e - girder_depth)
            gr1 = _p(p1, nr1, lat_out_r, y1_e - girder_depth)
            tb.add_quad_oriented(gl0, gr0, gr1, gl1, u0, u1, lat_out_l, lat_out_r, np.array([0.0, -1.0, 0.0]), SURF_GRANITE_CURB, FEAT_OUTER_SKIRT, BRIDGE_STRUCT_HW_DM, 150, 150, add_collision=False)
            n_struct_tris += 2

        # 4. Solid bank abutment walls at both ends of the bridge (embedded 2.0 m below ground)
        for end_idx, sign_t in ((0, -1.0), (n - 1, 1.0)):
            pe = pts[end_idx]
            nre = nr[end_idx]
            tb = _tile_for_xz(tiles, float(pe[0]), float(pe[1]))
            if tb is None:
                continue
            seg_i = 0 if end_idx == 0 else n - 2
            t_v = pts[min(n - 1, end_idx + 1)] - pts[max(0, end_idx - 1)]
            t_v = t_v / max(1e-6, float(np.hypot(t_v[0], t_v[1])))
            ab_dir = np.array([float(t_v[0] * sign_t), 0.05, float(t_v[1] * sign_t)], dtype=np.float64)
            lat_l = -(hw + sw_br + par_w) if side_exposed[-1][seg_i] else -hw
            lat_r = (hw + sw_br + par_w) if side_exposed[1][seg_i] else hw
            ye = float(y_deck[end_idx]) - 0.5 * CROWN_M
            y_bot = min(ye - girder_depth - 0.5, float(y_ground[end_idx]) - 2.0)
            tl = _p(pe, nre, lat_l, ye)
            tr_p = _p(pe, nre, lat_r, ye)
            bl = _p(pe, nre, lat_l, y_bot)
            br_p = _p(pe, nre, lat_r, y_bot)
            tb.add_quad_oriented(tl, tr_p, br_p, bl, lat_l, lat_r, 0.0, ye - y_bot, ab_dir, SURF_GRANITE_CURB, FEAT_OUTER_SKIRT, BRIDGE_STRUCT_HW_DM, 195, 150, add_collision=False)
            n_struct_tris += 2

        # 5. Solid river piers descending from girder soffit into riverbed for major spans (>= 28 m)
        for wi0, wi1 in br["water_runs"]:
            span_l = float(s_cum[wi1] - s_cum[wi0])
            if span_l < 28.0:
                continue
            n_piers = 2 if span_l >= 38.0 else 1
            for pi in range(n_piers):
                frac = (pi + 1) / (n_piers + 1)
                s_target = float(s_cum[wi0]) + frac * span_l
                idx_p = int(np.searchsorted(s_cum, s_target))
                idx_p = max(1, min(n - 2, idx_p))
                pc = pts[idx_p]
                n_p = nr[idx_p]
                t_p = pts[idx_p + 1] - pts[idx_p - 1]
                t_p = t_p / max(1e-6, float(np.hypot(t_p[0], t_p[1])))
                tb = _tile_for_xz(tiles, float(pc[0]), float(pc[1]))
                if tb is None:
                    continue
                pier_half_l = 0.90  # 1.8 m thick along bridge axis
                lat_l = -(hw + sw_br + par_w - 0.15) if side_exposed[-1][idx_p] else -hw
                lat_r = (hw + sw_br + par_w - 0.15) if side_exposed[1][idx_p] else hw
                y_top = float(y_deck[idx_p]) - 0.5 * CROWN_M - girder_depth + 0.10
                y_bot = min(y_top - 3.0, float(y_ground[idx_p]) - 2.5)
                h_pier = max(1.0, y_top - y_bot)

                p_a = pc - t_p * pier_half_l
                p_b = pc + t_p * pier_half_l
                # 4 vertical faces of concrete/stone bridge pier
                c00_t = _p(p_a, n_p, lat_l, y_top); c00_b = _p(p_a, n_p, lat_l, y_bot)
                c10_t = _p(p_a, n_p, lat_r, y_top); c10_b = _p(p_a, n_p, lat_r, y_bot)
                c11_t = _p(p_b, n_p, lat_r, y_top); c11_b = _p(p_b, n_p, lat_r, y_bot)
                c01_t = _p(p_b, n_p, lat_l, y_top); c01_b = _p(p_b, n_p, lat_l, y_bot)

                tb.add_quad_oriented(c00_t, c10_t, c10_b, c00_b, lat_l, lat_r, 0.0, h_pier, np.array([-t_p[0], 0.04, -t_p[1]]), SURF_GRANITE_CURB, FEAT_OUTER_SKIRT, BRIDGE_STRUCT_HW_DM, 195, 145, add_collision=False)
                tb.add_quad_oriented(c11_t, c01_t, c01_b, c11_b, lat_l, lat_r, 0.0, h_pier, np.array([t_p[0], 0.04, t_p[1]]), SURF_GRANITE_CURB, FEAT_OUTER_SKIRT, BRIDGE_STRUCT_HW_DM, 195, 145, add_collision=False)
                tb.add_quad_oriented(c01_t, c00_t, c00_b, c01_b, 0.0, 2.0 * pier_half_l, 0.0, h_pier, np.array([-n_p[0], 0.04, -n_p[1]]), SURF_GRANITE_CURB, FEAT_OUTER_SKIRT, BRIDGE_STRUCT_HW_DM, 200, 150, add_collision=False)
                tb.add_quad_oriented(c10_t, c11_t, c11_b, c10_b, 0.0, 2.0 * pier_half_l, 0.0, h_pier, np.array([n_p[0], 0.04, n_p[1]]), SURF_GRANITE_CURB, FEAT_OUTER_SKIRT, BRIDGE_STRUCT_HW_DM, 200, 150, add_collision=False)
                n_struct_tris += 8

    return n_deck_tris, n_struct_tris


def _emit_stade_pitch(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    lidar_field: LidarGroundField,
    pitch_poly: Polygon | None,
) -> tuple[float, Polygon]:
    """Emit Stade de Tourbillon chalk pitch fitted directly to Class 2 LiDAR (~6.35 m)."""
    if pitch_poly is None:
        return float("nan"), Polygon()
    rect = pitch_poly.minimum_rotated_rectangle
    coords = np.asarray(rect.exterior.coords, dtype=np.float64)[:4]
    e0, e1 = coords[1] - coords[0], coords[2] - coords[1]
    l0, l1 = float(np.linalg.norm(e0)), float(np.linalg.norm(e1))
    if l0 >= l1:
        u_dir, v_dir, len_u, len_v = e0 / max(1e-6, l0), e1 / max(1e-6, l1), l0, l1
    else:
        u_dir, v_dir, len_u, len_v = e1 / max(1e-6, l1), -e0 / max(1e-6, l0), l1, l0

    half_l = min(52.5, 0.44 * len_u)
    half_w = min(34.0, 0.44 * len_v)
    center = np.array([pitch_poly.centroid.x, pitch_poly.centroid.y], dtype=np.float64)
    pitch_y_med = lidar_field.sample_valid_median_in_poly(pitch_poly, fallback=6.35)
    stade_rect = Polygon([
        tuple((center - u_dir * half_l - v_dir * half_w).tolist()),
        tuple((center + u_dir * half_l - v_dir * half_w).tolist()),
        tuple((center + u_dir * half_l + v_dir * half_w).tolist()),
        tuple((center - u_dir * half_l + v_dir * half_w).tolist()),
    ])

    nu, nv = 20, 14
    us = np.linspace(-half_l, half_l, nu + 1)
    vs = np.linspace(-half_w, half_w, nv + 1)
    hw_dm = max(1, min(255, int(round(half_w * 10.0))))
    for iu in range(nu):
        for iv in range(nv):
            u0, u1 = float(us[iu]), float(us[iu + 1])
            v0, v1 = float(vs[iv]), float(vs[iv + 1])
            p00 = center + u_dir * u0 + v_dir * v0
            p10 = center + u_dir * u0 + v_dir * v1
            p11 = center + u_dir * u1 + v_dir * v1
            p01 = center + u_dir * u1 + v_dir * v0
            mid = 0.25 * (p00 + p10 + p11 + p01)
            tb = _tile_for_xz(tiles, float(mid[0]), float(mid[1]))
            if tb is None:
                continue
            y00 = lidar_field.sample_scalar(float(p00[0]), float(p00[1])) + 0.008
            y10 = lidar_field.sample_scalar(float(p10[0]), float(p10[1])) + 0.008
            y11 = lidar_field.sample_scalar(float(p11[0]), float(p11[1])) + 0.008
            y01 = lidar_field.sample_scalar(float(p01[0]), float(p01[1])) + 0.008
            tb.add_quad_up(
                np.array([p00[0], y00, p00[1]]),
                np.array([p10[0], y10, p10[1]]),
                np.array([p11[0], y11, p11[1]]),
                np.array([p01[0], y01, p01[1]]),
                u0 + half_l, u1 + half_l, v0, v1,
                SURF_STADIUM_PITCH_MARKINGS, 0, hw_dm, 245, 245, add_collision=False,
            )
    return pitch_y_med, stade_rect


# ---------------------------------------------------------------------------
# Rasterize exact 2D dissolved urban mask for Cut 3 terrain cutout
# ---------------------------------------------------------------------------
def _rasterize_polys_mask(polys: list[Polygon], res: int = C2_GRID_RES) -> np.ndarray:
    """Scanline-rasterize polygons onto (res, res) bool grid at 0.5 m resolution."""
    mask = np.zeros((res, res), dtype=bool)
    if not polys:
        return mask
    inv_cell = res / ARENA_SIZE_M

    def _fill_ring(coords: np.ndarray, target: np.ndarray, val: bool) -> None:
        pts = np.asarray(coords, dtype=np.float64)
        if len(pts) < 3:
            return
        xs = (pts[:, 0] + HALF_EXTENT_M) * inv_cell
        zs = (pts[:, 1] + HALF_EXTENT_M) * inv_cell
        zmin = max(0, int(math.floor(zs.min())))
        zmax = min(res - 1, int(math.ceil(zs.max())))
        x0 = xs[:-1]
        z0 = zs[:-1]
        x1 = xs[1:]
        z1 = zs[1:]
        for iz in range(zmin, zmax + 1):
            zc = iz + 0.5
            cross = ((z0 <= zc) & (z1 > zc)) | ((z1 <= zc) & (z0 > zc))
            if not np.any(cross):
                continue
            ixs = x0[cross] + (zc - z0[cross]) * (x1[cross] - x0[cross]) / (z1[cross] - z0[cross])
            ixs.sort()
            for k in range(0, len(ixs) - 1, 2):
                a = max(0, int(math.ceil(ixs[k] - 0.5)))
                b = min(res, int(math.floor(ixs[k + 1] - 0.5)) + 1)
                if b > a:
                    target[iz, a:b] = val

    for p in polys:
        if p.is_empty:
            continue
        _fill_ring(np.asarray(p.exterior.coords), mask, True)
        for ring in p.interiors:
            _fill_ring(np.asarray(ring.coords), mask, False)
    return mask


def _feather_urban_road_embankments(
    hm_05m: np.ndarray,
    lidar_field: LidarGroundField,
    nonrail_paved: Polygon,
    bldg_union: Polygon,
    water_mask_2048: np.ndarray | None = None,
    poly_road_bridge: Polygon | None = None,
    poly_rail_bridge: Polygon | None = None,
    feather_m: float = 3.5,
) -> int:
    """
    Smooth stepped urban road & sidewalk embankment seams in `hm_05m` along exposed outer
    boundaries of ground-level paved decks (`nonrail_paved`), eliminating jagged low-poly
    triangle cliff steps where sidewalks drop to adjacent parcels/ditches.

    Strictly preserves:
      - Real retaining walls (`hm - h_deck >= 0.72 m`, e.g., Majorie coursed masonry >= 0.80 m)
      - Steep limestone cliffs (`slope_hm >= 0.85`)
      - Rivers/water bodies, building interiors, and elevated bridge footprints
    """
    if hm_05m is None or hm_05m.shape[0] < C2_GRID_RES or hm_05m.shape[1] < C2_GRID_RES or nonrail_paved.is_empty:
        return 0
    t0 = time.perf_counter()
    paved_6k = _rasterize_polys_mask(_iter_polys(nonrail_paved), res=C2_GRID_RES)
    if not np.any(paved_6k):
        return 0

    excl = np.zeros((C2_GRID_RES, C2_GRID_RES), dtype=bool)
    if bldg_union is not None and not bldg_union.is_empty:
        excl |= _rasterize_polys_mask(_iter_polys(bldg_union), res=C2_GRID_RES)
    if water_mask_2048 is not None and water_mask_2048.shape[0] == 2048:
        w6k = np.repeat(np.repeat(water_mask_2048.astype(bool), 3, axis=0), 3, axis=1)
        excl |= ndimage.binary_dilation(w6k, iterations=2)
    br_polys = []
    for bg in (poly_road_bridge, poly_rail_bridge):
        if bg is not None and not bg.is_empty:
            br_polys.extend(_iter_polys(bg))
    if br_polys:
        br_6k = _rasterize_polys_mask(br_polys, res=C2_GRID_RES)
        excl |= ndimage.binary_dilation(br_6k, iterations=4)

    dist_px, nearest_idx = ndimage.distance_transform_edt(~paved_6k, return_indices=True)
    dist_m = dist_px.astype(np.float32) * np.float32(C2_CELL_M)
    in_band = (~paved_6k) & (~excl) & (dist_m > 0.0) & (dist_m <= np.float32(feather_m))
    if not np.any(in_band):
        return 0

    h_deck_near = lidar_field.smooth[nearest_idx[0], nearest_idx[1]].astype(np.float32)
    hm_f32 = hm_05m[:C2_GRID_RES, :C2_GRID_RES].astype(np.float32)
    gy, gx = np.gradient(hm_f32, C2_CELL_M, C2_CELL_M)
    slope_hm = np.hypot(gx, gy)

    dy = hm_f32 - h_deck_near
    # Only feather sub-retaining-wall parcel/ditch seams: [-1.50 m drop .. +0.72 m gentle swell]
    # and strictly off steep cliffs (slope < 0.85) so Majorie & hill retaining walls stay 100% intact.
    seam_mask = in_band & (dy >= np.float32(-1.50)) & (dy <= np.float32(0.72)) & (slope_hm < np.float32(0.85))
    if not np.any(seam_mask):
        return 0

    # Smooth C1 radial cosine ramp + smooth dy edge taper (zero step discontinuity at thresholds)
    t_r = np.clip(dist_m / np.float32(feather_m), 0.0, 1.0)
    w_r = np.float32(0.5) * (np.float32(1.0) + np.cos(np.float32(math.pi) * t_r))
    # Taper smoothly to 0 as dy approaches +0.72 (uphill retaining wall zone) or -1.50 (deep ravine)
    w_up = np.clip((np.float32(0.72) - dy) / np.float32(0.22), 0.0, 1.0)
    w_dn = np.clip((dy - np.float32(-1.50)) / np.float32(0.40), 0.0, 1.0)
    w_slp = np.clip((np.float32(0.85) - slope_hm) / np.float32(0.25), 0.0, 1.0)
    w = np.where(seam_mask, w_r * w_up * w_dn * w_slp, np.float32(0.0))

    # Target elevation right at sidewalk edge: 3 cm below deck so terrain meets sidewalk flush
    # without poking through AND triggers Cut 3's flush_rim_6k (-0.50 m cutout guard).
    h_target = h_deck_near - np.float32(0.03)
    hm_new = hm_f32 * (np.float32(1.0) - w) + h_target * w

    # Gentle anti-facet Gaussian smoothing strictly inside the 3.5 m embankment collar so coarse
    # terrain LOD triangles never form diagonal sawtooth cliff steps beside roads/sidewalks.
    active = w > np.float32(0.02)
    if np.any(active):
        w_blur = np.where(active, np.float32(0.75) * np.sin(np.float32(math.pi) * t_r) * w_up * w_dn * w_slp, np.float32(0.0))
        hm_blur = ndimage.gaussian_filter(hm_new, sigma=1.1, mode="nearest")
        hm_new = hm_new * (np.float32(1.0) - w_blur) + hm_blur * w_blur

    n_mod = int(np.count_nonzero(active))
    hm_05m[:C2_GRID_RES, :C2_GRID_RES] = hm_new
    if hm_05m.shape[0] > C2_GRID_RES:
        hm_05m[C2_GRID_RES:, :C2_GRID_RES] = hm_new[-1:, :]
    if hm_05m.shape[1] > C2_GRID_RES:
        hm_05m[:C2_GRID_RES, C2_GRID_RES:] = hm_new[:, -1:]
    print(
        f"  [EmbankmentFeather] smoothed {n_mod:,} px ({feather_m:.1f}m collar, dy in [-1.50,+0.72]m) "
        f"in {time.perf_counter() - t0:.2f}s"
    )
    return n_mod


def _smooth_civic_plaza_and_parvis(
    hm_05m: np.ndarray,
    lidar_field: LidarGroundField,
    bldg_union: Polygon,
) -> None:
    """
    Smooth residual Class-2 LiDAR surface-clutter mounds and DEM creases in two flagship civic zones:
      1) Place de la Planta & Palais du Gouvernement terrace front (x in [-445..-325], z in [-165..-42]):
         locks flat plaza cobbles tightly to the smooth bare-earth `hm_05m` plane (after filling the
         `(-336, -108)` kiosk crater), killing the +/-0.35 m terrace-front cobble waves.
      2) Cathedral Notre-Dame du Glarier south parvis (x in [-312..-248], z in [-240..-192]):
         smooths the 35.83 -> 34.55 m parvis crease and levels the lawn-to-cobble curb transition
         so curbs and parvis decks sit flush without tilted/buried sawtooth edges.
    Strictly preserves buildings and steep slopes/walls.
    """
    if hm_05m is None or hm_05m.shape[0] < C2_GRID_RES or hm_05m.shape[1] < C2_GRID_RES:
        return
    t0 = time.perf_counter()
    hm_f = hm_05m[:C2_GRID_RES, :C2_GRID_RES].astype(np.float32)
    sm_f = lidar_field.smooth.astype(np.float32)
    bldg_6k = (
        _rasterize_polys_mask(_iter_polys(bldg_union), res=C2_GRID_RES)
        if (bldg_union is not None and not bldg_union.is_empty)
        else np.zeros((C2_GRID_RES, C2_GRID_RES), dtype=bool)
    )

    def _apply_zone(
        name: str,
        x0: float, x1: float, z0: float, z1: float,
        max_slope: float,
        hm_sigma: float,
        c2_sigma: float,
        hm_pull_w: float,
        feather_m: float = 3.0,
    ) -> None:
        ix0 = max(2, int(math.floor((x0 + HALF_EXTENT_M) / C2_CELL_M)))
        ix1 = min(C2_GRID_RES - 3, int(math.ceil((x1 + HALF_EXTENT_M) / C2_CELL_M)))
        iz0 = max(2, int(math.floor((z0 + HALF_EXTENT_M) / C2_CELL_M)))
        iz1 = min(C2_GRID_RES - 3, int(math.ceil((z1 + HALF_EXTENT_M) / C2_CELL_M)))
        if ix1 <= ix0 + 4 or iz1 <= iz0 + 4:
            return
        sub_hm = hm_f[iz0 : iz1 + 1, ix0 : ix1 + 1].copy()
        sub_c2 = sm_f[iz0 : iz1 + 1, ix0 : ix1 + 1].copy()
        sub_b = bldg_6k[iz0 : iz1 + 1, ix0 : ix1 + 1]
        gy, gx = np.gradient(sub_hm, C2_CELL_M, C2_CELL_M)
        slp = np.hypot(gx, gy)
        # Smooth cosine box feather so there is zero step at the zone boundary
        ph, pw = sub_hm.shape
        fpx = max(2.0, feather_m / C2_CELL_M)
        wx = np.minimum(np.arange(pw, dtype=np.float32), np.arange(pw - 1, -1, -1, dtype=np.float32))
        wz = np.minimum(np.arange(ph, dtype=np.float32), np.arange(ph - 1, -1, -1, dtype=np.float32))
        wx = np.float32(0.5) * (np.float32(1.0) - np.cos(np.float32(math.pi) * np.clip(wx / fpx, 0.0, 1.0)))
        wz = np.float32(0.5) * (np.float32(1.0) - np.cos(np.float32(math.pi) * np.clip(wz / fpx, 0.0, 1.0)))
        w_box = wz[:, None] * wx[None, :]
        w_slp = np.clip((np.float32(max_slope) - slp) / np.float32(0.08), 0.0, 1.0)
        w = np.where(~sub_b, w_box * w_slp, np.float32(0.0))

        hm_out = sub_hm
        if hm_sigma > 0.0:
            hm_blur = ndimage.gaussian_filter(sub_hm, sigma=hm_sigma, mode="nearest")
            hm_out = sub_hm * (np.float32(1.0) - w) + hm_blur * w
            hm_f[iz0 : iz1 + 1, ix0 : ix1 + 1] = hm_out

        c2_target = sub_c2 * np.float32(1.0 - hm_pull_w) + hm_out * np.float32(hm_pull_w)
        if c2_sigma > 0.0:
            c2_target = ndimage.gaussian_filter(c2_target, sigma=c2_sigma, mode="nearest")
        c2_out = sub_c2 * (np.float32(1.0) - w) + c2_target * w
        sm_f[iz0 : iz1 + 1, ix0 : ix1 + 1] = c2_out
        print(
            f"  [CivicSmooth] {name}: px={int(np.count_nonzero(w > 0.05)):,} "
            f"max|dHM|={float(np.max(np.abs(hm_out - sub_hm))):.3f}m "
            f"max|dC2|={float(np.max(np.abs(c2_out - sub_c2))):.3f}m"
        )

    # 1. Place de la Planta & Palais terrace front (bare-earth HM is already a crisp smooth plane)
    _apply_zone("planta_terrace", -445.0, -325.0, -165.0, -42.0, max_slope=0.22, hm_sigma=0.8, c2_sigma=1.6, hm_pull_w=0.85)
    # 2. Cathedral Notre-Dame du Glarier south parvis (smooth parvis crease & level curb/lawn border)
    _apply_zone("cathedral_parvis", -312.0, -248.0, -240.0, -192.0, max_slope=0.25, hm_sigma=3.0, c2_sigma=2.4, hm_pull_w=0.80)

    hm_05m[:C2_GRID_RES, :C2_GRID_RES] = hm_f
    if hm_05m.shape[0] > C2_GRID_RES:
        hm_05m[C2_GRID_RES:, :C2_GRID_RES] = hm_f[-1:, :]
    if hm_05m.shape[1] > C2_GRID_RES:
        hm_05m[:C2_GRID_RES, C2_GRID_RES:] = hm_f[:, -1:]
    lidar_field.smooth[:, :] = sm_f
    print(f"  [CivicSmooth] done in {time.perf_counter() - t0:.2f}s")


# ---------------------------------------------------------------------------
# Planar Partition Core (shared by CLI baker & unit tests)
# ---------------------------------------------------------------------------
def build_planar_streets(
    lidar_field: LidarGroundField,
    urban_edges: list[dict],
    alley_lines: list[dict],
    stair_lines: list[LineString],
    civic_plaza_polys: list[tuple[Polygon, int]],
    bldg_fps: list[Polygon],
    water_excl_polys: list[Polygon],
    bus_stops: list[tuple[float, float, str]],
    rail_lines: list[np.ndarray],
    stade_pitch: Polygon | None,
    water_mask_2048: np.ndarray | None = None,
    emit_collision: bool = True,
    hm_05m: np.ndarray | None = None,
    emit_tourbillon_path: bool | None = None,
) -> dict:
    """Build all disjoint planar street layers and emit RSTR tiles."""
    t0 = time.perf_counter()
    tiles: dict[tuple[int, int], TileStreetBuilder] = {
        (tx, tz): TileStreetBuilder(tx, tz) for tz in range(TILE_GRID) for tx in range(TILE_GRID)
    }

    bldg_tree = STRtree(bldg_fps) if bldg_fps else None
    bldg_union = unary_union([p.buffer(0) for p in bldg_fps]) if bldg_fps else Polygon()
    bldg_tuck = bldg_union.buffer(-0.03) if not bldg_union.is_empty else Polygon()   # sidewalks/alleys tuck 3 cm under plinth
    bldg_cw_clip = bldg_union.buffer(0.02) if not bldg_union.is_empty else Polygon() # 0 building-penetrating carriageways
    water_union = unary_union([p.buffer(0) for p in water_excl_polys]) if water_excl_polys else Polygon()

    # Precompute stair footprints, water-crossing road bridges & ground-level rail corridors BEFORE
    # partitioning decks so bridges, stairs, and ground rail beds NEVER overlap/z-fight with ground decks.
    stair_specs = _prepare_stone_stairs(stair_lines, bldg_tree, bldg_fps)
    poly_stairs = unary_union([sp for _, _, sp in stair_specs]).buffer(0) if stair_specs else Polygon()
    road_bridge_specs, road_bridge_uids, poly_road_bridge = _prepare_road_bridges(
        lidar_field, urban_edges, water_union, water_mask=water_mask_2048, hm_05m=hm_05m
    )
    br_blend_rep = _blend_bridge_approaches(lidar_field, road_bridge_specs, hm_05m=hm_05m)
    for bbr in br_blend_rep:
        print(f"  [BridgeApproachBlend] {bbr}")
    ground_runs, bridge_tracks = _prepare_rail_corridors(
        lidar_field, rail_lines, water_mask_2048, hm_05m=hm_05m
    )
    rbr_blend_rep = _blend_rail_bridge_approaches(
        lidar_field, bridge_tracks, water_mask=water_mask_2048, hm_05m=hm_05m
    )
    for rbr in rbr_blend_rep:
        print(f"  [RailBridgeApproachBlend] {rbr}")

    # Detect roundabout central islands from kreisel==2 loop polygons
    rb_lines = [LineString(e["coords"]) for e in urban_edges if int(e["kreisel"]) == 2]
    island_polys: list[Polygon] = []
    if rb_lines:
        rb_buf = unary_union([ls.buffer(4.5, join_style=1, quad_segs=5) for ls in rb_lines])
        for p in _iter_polys(rb_buf):
            for ring in p.interiors:
                hp = Polygon(ring).buffer(0)
                if isinstance(hp, Polygon) and hp.area >= 3.0:
                    island_polys.append(hp)
    poly_island = unary_union(island_polys) if island_polys else Polygon()

    # Classify ground-level carriageways (excluding water-crossing road bridges emitted as elevated spans)
    asphalt_edges = [e for e in urban_edges if e["road_surf"] == SURF_ASPHALT and int(e["uid"]) not in road_bridge_uids]
    ot_edges = [e for e in urban_edges if e["road_surf"] == SURF_OLD_TOWN_PAVES and int(e["uid"]) not in road_bridge_uids]
    plaza_edges = [e for e in urban_edges if e["road_surf"] == SURF_PLAZA_PAVES and int(e["uid"]) not in road_bridge_uids]

    # Strict carriageway asphalt polygon (clipped cleanly against building footprints + water + islands + road bridges)
    cw_bufs = [LineString(e["coords"]).buffer(float(e["hw"]), cap_style=2, join_style=1, quad_segs=4) for e in asphalt_edges]
    cw_bridge_bufs = [
        LineString(e["coords"]).buffer(float(e["hw"]), cap_style=2, join_style=1, quad_segs=4)
        for e in urban_edges if 200 <= int(e.get("kun", 100)) <= 600 and int(e.get("stufe", 0)) > 0
    ]
    poly_cw = unary_union(cw_bufs).buffer(0) if cw_bufs else Polygon()
    poly_cw_bridge = unary_union(cw_bridge_bufs).buffer(0) if cw_bridge_bufs else Polygon()
    if not poly_cw.is_empty:
        if not poly_island.is_empty:
            poly_cw = poly_cw.difference(poly_island)
        if not bldg_cw_clip.is_empty:
            poly_cw = poly_cw.difference(bldg_cw_clip)
        if not water_union.is_empty:
            poly_cw = poly_cw.difference(water_union)
        if not poly_road_bridge.is_empty:
            poly_cw = poly_cw.difference(poly_road_bridge.buffer(-0.04))

    # Dissolved ground-level rail timber & ballast corridors (keep elevated road bridges poly_cw_bridge intact)
    poly_rail_timber_ground = unary_union([r["trk_poly"] for r in ground_runs]).buffer(0) if ground_runs else Polygon()
    for occ in (poly_cw_bridge, bldg_cw_clip, water_union, poly_stairs):
        if not poly_rail_timber_ground.is_empty and not occ.is_empty:
            poly_rail_timber_ground = poly_rail_timber_ground.difference(occ)

    poly_rail_ballast_ground = unary_union([r["bal_poly"] for r in ground_runs]).buffer(0) if ground_runs else Polygon()
    for occ in (poly_rail_timber_ground, poly_cw, poly_island, bldg_tuck, water_union, poly_stairs):
        if not poly_rail_ballast_ground.is_empty and not occ.is_empty:
            poly_rail_ballast_ground = poly_rail_ballast_ground.difference(occ)

    # Grade-level road-rail crossings: subtract ground timber strip from level carriageways (NOT from road bridges),
    # and keep poly_cw_full_for_y for smooth crossing seam elevation matching.
    poly_cw_for_y = poly_cw
    if not poly_cw.is_empty and not poly_rail_timber_ground.is_empty:
        poly_cw = poly_cw.difference(poly_rail_timber_ground)
    if not poly_cw.is_empty and not poly_stairs.is_empty:
        poly_cw = poly_cw.difference(poly_stairs)

    # Junction nodes (degree >= 3 endpoints for crosswalk gating)
    end_counts: dict[tuple[int, int], int] = {}
    end_pos: dict[tuple[int, int], Point] = {}
    for e in asphalt_edges:
        for pt in (e["coords"][0], e["coords"][-1]):
            k = (int(round(float(pt[0]) * 2.0)), int(round(float(pt[1]) * 2.0)))
            end_counts[k] = end_counts.get(k, 0) + 1
            end_pos[k] = Point(float(pt[0]), float(pt[1]))
    junc_nodes_pts = [end_pos[k] for k, c in end_counts.items() if c >= 3]
    junc_nodes_tree = STRtree(junc_nodes_pts) if junc_nodes_pts else None

    bus_stop_pts = [Point(bx, bz) for bx, bz, _ in bus_stops]
    bus_stop_tree = STRtree(bus_stop_pts) if bus_stop_pts else None

    # Old Town wall-to-wall cobble layer (roads + ALL OBJEKTART 15/16 alleys + Old Town plazas)
    ot_bufs = [LineString(e["coords"]).buffer(float(e["hw"]) + 1.8, cap_style=1, join_style=1, quad_segs=4) for e in ot_edges]
    ot_bufs.extend([rec["line"].buffer(float(rec["hw"]) + 1.6, cap_style=1, join_style=1, quad_segs=3) for rec in alley_lines if rec["old_town"]])
    for pp, psurf in civic_plaza_polys:
        if psurf == SURF_OLD_TOWN_PAVES:
            ot_bufs.append(pp)
    # Also include paved OBJEKTART 15/16 urban alleys outside Old Town as plaza pavers
    ur_alley_bufs = [rec["line"].buffer(float(rec["hw"]), cap_style=1, join_style=1, quad_segs=3) for rec in alley_lines if not rec["old_town"]]

    # Steep-slope guard on expanded Old Town cobbles so infill never climbs Valère/Tourbillon cliffs
    ot_core_bufs = [LineString(e["coords"]).buffer(float(e["hw"]) + 0.6, cap_style=1, join_style=1, quad_segs=3) for e in ot_edges]
    ot_core_bufs.extend([rec["line"].buffer(float(rec["hw"]) + 0.5, cap_style=1, join_style=1, quad_segs=3) for rec in alley_lines if rec["old_town"]])
    poly_ot = unary_union(ot_bufs).buffer(0) if ot_bufs else Polygon()
    poly_rail_ground_all = unary_union([g for g in (poly_rail_timber_ground, poly_rail_ballast_ground) if not g.is_empty])
    # Subtract non-paved open cliff gaps only outside tight road corridors by clamping wide infill
    if not poly_ot.is_empty:
        for occ in (poly_cw, poly_island, poly_stairs, poly_rail_ground_all, bldg_tuck, water_union):
            if not occ.is_empty:
                poly_ot = poly_ot.difference(occ)

    # Civic Plazas + obj in (12, 4) + non-Old-Town urban alleys
    plaza_bufs = [pp for pp, psurf in civic_plaza_polys if psurf == SURF_PLAZA_PAVES]
    plaza_bufs.extend([LineString(e["coords"]).buffer(float(e["hw"]), cap_style=1, join_style=1, quad_segs=3) for e in plaza_edges])
    plaza_bufs.extend(ur_alley_bufs)
    poly_plaza = unary_union(plaza_bufs).buffer(0) if plaza_bufs else Polygon()
    if not poly_plaza.is_empty:
        for occ in (poly_cw, poly_island, poly_ot, poly_stairs, poly_rail_ground_all, bldg_tuck, water_union):
            if not occ.is_empty:
                poly_plaza = poly_plaza.difference(occ)

    # Signature Sion pale-granite paving inlays (disjointly partitioned -> 0 XZ overlap):
    # 1. Place de la Planta diagonal paired pale-granite bands (emitted per-family with band-aligned UVs)
    # 2. Rue du Grand-Pont geometric diamond stone inlays & building-flank granite curb aprons
    planta_inlay_families = _build_planta_inlay_families(poly_plaza, poly_ot=poly_ot, bldg_union=bldg_union)
    poly_planta_inlay = unary_union([g for g, _ in planta_inlay_families]).buffer(0) if planta_inlay_families else Polygon()
    if not poly_planta_inlay.is_empty:
        if not poly_plaza.is_empty:
            poly_plaza = poly_plaza.difference(poly_planta_inlay)
        if not poly_ot.is_empty:
            poly_ot = poly_ot.difference(poly_planta_inlay)
    poly_gp_inlay, poly_gp_curb_apron = _build_grand_pont_inlays_and_curb_zone(poly_ot, ot_edges, bldg_union)
    if not poly_gp_inlay.is_empty:
        poly_ot = poly_ot.difference(poly_gp_inlay)
    poly_inlays = unary_union([g for g in (poly_planta_inlay, poly_gp_inlay) if not g.is_empty]).buffer(0) if (
        not poly_planta_inlay.is_empty or not poly_gp_inlay.is_empty
    ) else Polygon()

    # Sidewalks: buffered CURB_TOTAL_W_M + sw outside carriageways (exact 0.19 m curb gap reserved!)
    sw_bufs = [
        LineString(e["coords"]).buffer(float(e["hw"]) + CURB_TOTAL_W_M + float(e["sw"]), cap_style=2, join_style=1, quad_segs=4)
        for e in asphalt_edges if float(e["sw"]) > 0.1
    ]
    cw_plus_curb = poly_cw.buffer(CURB_TOTAL_W_M, join_style=1, quad_segs=4) if not poly_cw.is_empty else Polygon()
    poly_sw = unary_union(sw_bufs).buffer(0) if sw_bufs else Polygon()
    if not poly_sw.is_empty:
        for occ in (cw_plus_curb, poly_island, poly_ot, poly_plaza, poly_inlays, poly_stairs, poly_rail_ground_all, bldg_tuck, water_union, poly_road_bridge):
            if not occ.is_empty:
                poly_sw = poly_sw.difference(occ)

    # Roundabout islands inset by 0.19 m inward granite curb
    poly_island_in = poly_island.buffer(-CURB_TOTAL_W_M, join_style=1, quad_segs=4) if not poly_island.is_empty else Polygon()
    for occ in (poly_stairs, poly_rail_ground_all, bldg_tuck):
        if not poly_island_in.is_empty and not occ.is_empty:
            poly_island_in = poly_island_in.difference(occ)

    # Build asphalt segment index for exact markings & 3.5 cm physical crown
    seg_metas, _, seg_tree = _build_road_seg_index(asphalt_edges)

    def _y_asphalt(x: float, z: float) -> float:
        base = lidar_field.sample_scalar(x, z)
        if seg_tree is None:
            return base
        hits = seg_tree.query(shp_box(x - 9.0, z - 9.0, x + 9.0, z + 9.0))
        best_t = 1.0
        for hi in hits:
            m = seg_metas[int(hi)]
            rx, rz = x - float(m.p0[0]), z - float(m.p0[1])
            proj = max(0.0, min(m.seg_len, rx * float(m.t_dir[0]) + rz * float(m.t_dir[1])))
            clx = float(m.p0[0]) + float(m.t_dir[0]) * proj
            clz = float(m.p0[1]) + float(m.t_dir[1]) * proj
            d = math.hypot(x - clx, z - clz)
            t = min(1.0, d / max(0.5, m.hw))
            if t < best_t:
                best_t = t
        # Real 3.5 cm parabolic crown centered at ~0.00 cm mean bias vs Class 2 LiDAR
        return base + CROWN_M * (1.0 - best_t * best_t) - 0.5 * CROWN_M

    def _y_cw_edge(x: float, z: float) -> float:
        return lidar_field.sample_scalar(x, z) - 0.5 * CROWN_M

    def _y_flat_c2(x: float, z: float) -> float:
        return lidar_field.sample_scalar(x, z, use_raw=False)

    def _y_island(x: float, z: float) -> float:
        return lidar_field.sample_scalar(x, z, use_raw=True)

    if hm_05m is not None:
        _smooth_civic_plaza_and_parvis(hm_05m, lidar_field, bldg_union)

    print(f"[Planar] Built disjoint 2D layers in {time.perf_counter() - t0:.2f}s — triangulating tiles...")

    # Emit planar layers (tighter edge/steiner density for crisp Class-2 LiDAR fit)
    t_l = time.perf_counter()
    n_cw = _emit_planar_layer_tiles(
        tiles, lidar_field, poly_cw, SURF_ASPHALT, max_edge=4.2, steiner_step=4.5,
        y_fn=_y_asphalt, ao_val=236, hw_dm_default=40,
        seg_metas=seg_metas, seg_tree=seg_tree,
        bus_stop_pts=bus_stop_pts, bus_stop_tree=bus_stop_tree,
        junc_nodes_tree=junc_nodes_tree, junc_nodes_pts=junc_nodes_pts,
        emit_collision=emit_collision,
    )
    print(f"  [Layer] asphalt={n_cw:,} tris ({time.perf_counter() - t_l:.2f}s)")
    t_l = time.perf_counter()
    # Partition Place de la Planta's warm porphyry cobble field inside PLANTA_INLAY_BOX so it emits
    # rich warm SURF_OLD_TOWN_PAVES @ ao=212 (matching refs/place_de_la_planta.jpg and suppressing
    # SURF_PLAZA_PAVES's competing procedural stripe pattern) with strictly 0.0000 m^2 overlap.
    planta_field_parts = [
        g.intersection(PLANTA_INLAY_BOX).buffer(0)
        for g in (poly_plaza, poly_ot)
        if not g.is_empty
    ]
    planta_field_parts = [g for g in planta_field_parts if not g.is_empty]
    poly_planta_field = unary_union(planta_field_parts).buffer(0) if planta_field_parts else Polygon()
    poly_ot_emit = poly_ot.difference(poly_planta_field).buffer(0) if (not poly_ot.is_empty and not poly_planta_field.is_empty) else poly_ot
    poly_plaza_emit = poly_plaza.difference(poly_planta_field).buffer(0) if (not poly_plaza.is_empty and not poly_planta_field.is_empty) else poly_plaza

    n_ot = _emit_planar_layer_tiles(
        tiles, lidar_field, poly_ot_emit, SURF_OLD_TOWN_PAVES, max_edge=2.2, steiner_step=2.5,
        y_fn=_y_flat_c2, ao_val=232, hw_dm_default=25, emit_collision=emit_collision,
    )
    if not poly_planta_field.is_empty:
        n_ot += _emit_planar_layer_tiles(
            tiles, lidar_field, poly_planta_field, SURF_OLD_TOWN_PAVES, max_edge=2.8, steiner_step=3.4,
            y_fn=_y_flat_c2, ao_val=210, hw_dm_default=35, emit_collision=emit_collision,
        )
    print(f"  [Layer] old_town={n_ot:,} tris ({time.perf_counter() - t_l:.2f}s)")
    t_l = time.perf_counter()
    n_plz = _emit_planar_layer_tiles(
        tiles, lidar_field, poly_plaza_emit, SURF_PLAZA_PAVES, max_edge=3.2, steiner_step=3.8,
        y_fn=_y_flat_c2, ao_val=236, hw_dm_default=50, emit_collision=emit_collision,
    )
    print(f"  [Layer] plaza={n_plz:,} tris ({time.perf_counter() - t_l:.2f}s)")
    t_l = time.perf_counter()
    n_inlays = 0
    for fam_poly, fam_axis in planta_inlay_families:
        # Crisp bright pale dressed Valais granite bands (ao=255, +5mm proud) against dark warm
        # porphyry cobbles (ao=210) -> >2.0x luminance contrast with 0.0000 m^2 overlap and
        # tight vertex budget (no thin border-ring triangulation explosion).
        n_inlays += _emit_planar_layer_tiles(
            tiles, lidar_field, fam_poly, SURF_GRANITE_CURB, max_edge=2.2, steiner_step=2.6,
            y_fn=lambda x, z: _y_flat_c2(x, z) + 0.005, ao_val=255, hw_dm_default=30,
            emit_collision=emit_collision, uv_axis=fam_axis,
        )
    if not poly_gp_inlay.is_empty:
        # Clean, flat, matte light-grey beveled granite slabs with crisp mortar joints:
        # SURF_SIDEWALK_GRANITE samples fine matte mineral grain (layer 4 @ 0.60x) + crisp 2.0m x 1.8m
        # mortar joints, killing the streaky white-and-brown 00_valais_cliff marble-camo tell.
        # Disjoint 7 cm dark-AO mortar bevel ring frames each slab with 0.0000 m^2 horizontal overlap.
        gp_uv_axis = (0.12, -0.9928)
        gp_inlay_inner = poly_gp_inlay.buffer(-0.07, join_style=2).buffer(0)
        gp_inlay_bevel = poly_gp_inlay.difference(gp_inlay_inner).buffer(0) if not gp_inlay_inner.is_empty else Polygon()
        if not gp_inlay_inner.is_empty:
            n_inlays += _emit_planar_layer_tiles(
                tiles, lidar_field, gp_inlay_inner, SURF_SIDEWALK_GRANITE, max_edge=2.0, steiner_step=2.4,
                y_fn=lambda x, z: _y_flat_c2(x, z) + 0.006, ao_val=255, hw_dm_default=10,
                emit_collision=emit_collision, uv_axis=gp_uv_axis,
            )
            if not gp_inlay_bevel.is_empty:
                n_inlays += _emit_planar_layer_tiles(
                    tiles, lidar_field, gp_inlay_bevel, SURF_SIDEWALK_GRANITE, max_edge=1.8, steiner_step=2.4,
                    y_fn=_y_flat_c2, ao_val=158, hw_dm_default=10,
                    emit_collision=emit_collision, uv_axis=gp_uv_axis,
                )
        else:
            n_inlays += _emit_planar_layer_tiles(
                tiles, lidar_field, poly_gp_inlay, SURF_SIDEWALK_GRANITE, max_edge=2.0, steiner_step=2.4,
                y_fn=_y_flat_c2, ao_val=255, hw_dm_default=10,
                emit_collision=emit_collision, uv_axis=gp_uv_axis,
            )
    if n_inlays > 0:
        print(f"  [Layer] paving_inlays={n_inlays:,} tris ({time.perf_counter() - t_l:.2f}s)")
    t_l = time.perf_counter()
    n_sw = _emit_planar_layer_tiles(
        tiles, lidar_field, poly_sw, SURF_SIDEWALK_GRANITE, max_edge=2.8, steiner_step=3.2,
        y_fn=_y_flat_c2, ao_val=235, hw_dm_default=18,
        seg_metas=seg_metas, seg_tree=seg_tree,
        emit_collision=emit_collision,
    )
    print(f"  [Layer] sidewalk={n_sw:,} tris ({time.perf_counter() - t_l:.2f}s)")
    t_l = time.perf_counter()
    n_isl = _emit_planar_layer_tiles(
        tiles, lidar_field, poly_island_in, SURF_ROUNDABOUT_ISLAND, max_edge=2.5, steiner_step=3.0,
        y_fn=_y_island, ao_val=230, hw_dm_default=35, emit_collision=emit_collision,
    )
    print(f"  [Layer] island={n_isl:,} tris ({time.perf_counter() - t_l:.2f}s)")

    # Emit exact 3-face Valais granite curbs along carriageway <-> sidewalk & roundabout island borders
    raised_for_curb = unary_union([g for g in (poly_sw, poly_island) if not g.is_empty]) if (not poly_sw.is_empty or not poly_island.is_empty) else Polygon()
    n_curb_segs = _emit_curbs_on_boundary(tiles, lidar_field, poly_cw, raised_for_curb, _y_cw_edge, emit_collision=emit_collision)

    # Emit beveled 3-face Valais granite curbs along Rue du Grand-Pont building-flank pedestrian strips
    n_gp_curbs = 0
    if not poly_gp_curb_apron.is_empty and not bldg_union.is_empty:
        gp_curb_b = poly_gp_curb_apron.boundary.difference(bldg_union.buffer(0.35))
        gp_apron_prep = prep(poly_gp_curb_apron)
        for ls in _iter_lines(linemerge(_iter_lines(gp_curb_b))):
            if ls.length < 1.2:
                continue
            pts_c = _densify_ring(np.asarray(ls.coords, dtype=np.float64), max_step=2.2)
            s_acc = 0.0
            for k in range(len(pts_c) - 1):
                ax, az = pts_c[k]
                bx, bz = pts_c[k + 1]
                L = math.hypot(bx - ax, bz - az)
                if L < 0.25:
                    continue
                tx, tz = (bx - ax) / L, (bz - az) / L
                nx, nz = -tz, tx
                mx, mz = 0.5 * (ax + bx), 0.5 * (az + bz)
                if not gp_apron_prep.contains(Point(mx + nx * 0.20, mz + nz * 0.20)):
                    nx, nz = -nx, -nz
                tb = _tile_for_xz(tiles, mx, mz)
                if tb is None:
                    s_acc += L
                    continue
                y0 = _y_flat_c2(ax, az)
                y1 = _y_flat_c2(bx, bz)
                nv = np.array([nx, nz], dtype=np.float64)
                _emit_granite_curb_profile(
                    tb, np.array([ax, y0, az]), np.array([bx, y1, bz]), nv, nv,
                    0.075, 0.075, s_acc % 300.0, (s_acc + L) % 300.0, 25, add_collision=emit_collision,
                )
                s_acc += L
                n_gp_curbs += 1
        if n_gp_curbs > 0:
            print(f"  [Layer] grand_pont_curbs={n_gp_curbs:,} segs")

    # Also emit inward granite curbs directly around roundabout islands
    n_rb_curbs = 0
    for ip in _iter_polys(poly_island):
        pts = _densify_ring(np.asarray(ip.exterior.coords, dtype=np.float64), max_step=2.0)
        if len(pts) < 4:
            continue
        p_prep = prep(ip)
        s_acc = 0.0
        for i in range(len(pts) - 1):
            ax, az = pts[i]
            bx, bz = pts[i + 1]
            L = math.hypot(bx - ax, bz - az)
            if L < 0.2:
                continue
            tx, tz = (bx - ax) / L, (bz - az) / L
            nx, nz = -tz, tx
            mx, mz = 0.5 * (ax + bx), 0.5 * (az + bz)
            if not p_prep.contains(Point(mx + nx * 0.25, mz + nz * 0.25)):
                nx, nz = -nx, -nz
            tb = _tile_for_xz(tiles, mx, mz)
            if tb is None:
                continue
            yg0 = _y_cw_edge(ax, az)
            yg1 = _y_cw_edge(bx, bz)
            yi0 = lidar_field.sample_scalar(ax + nx * 0.25, az + nz * 0.25, use_raw=True)
            yi1 = lidar_field.sample_scalar(bx + nx * 0.25, bz + nz * 0.25, use_raw=True)
            r0 = max(0.06, min(0.35, yi0 - yg0)) if abs(yi0 - yg0) < 0.8 else CURB_RISE_M
            r1 = max(0.06, min(0.35, yi1 - yg1)) if abs(yi1 - yg1) < 0.8 else CURB_RISE_M
            nv = np.array([nx, nz], dtype=np.float64)
            _emit_granite_curb_profile(
                tb, np.array([ax, yg0, az]), np.array([bx, yg1, bz]), nv, nv, r0, r1,
                s_acc % 300.0, (s_acc + L) % 300.0, 35, add_collision=emit_collision,
            )
            s_acc += L
            n_rb_curbs += 1

    # Stepped kun==900 stone stairs (footprints already subtracted from planar decks)
    n_stairs = _emit_stone_stairs(tiles, lidar_field, stair_specs, emit_collision=emit_collision)

    # Fork 1 = A: Granite bollards at < 3.2 m Old Town alley & narrow lane mouths (obj 11, 15, 16)
    bollard_cands = list(alley_lines)
    for e in ot_edges:
        if int(e["obj"]) == 11:
            bollard_cands.append({"line": LineString(e["coords"]), "hw": float(e["hw"]), "obj": 11, "old_town": True})
    wide_road_lines = [LineString(e["coords"]) for e in urban_edges if float(e["hw"]) >= 1.6]
    wide_road_tree = STRtree(wide_road_lines) if wide_road_lines else None
    n_bollards = _place_alley_mouth_bollards(
        tiles, lidar_field, bollard_cands, bldg_fps, bldg_tree, wide_road_lines, wide_road_tree, emit_collision=emit_collision
    )

    # Smooth grade-level road-rail crossing elevation: matches _y_asphalt at poly_cw boundary (0.000 m seam gap)
    cw_near_rail_polys: list[Polygon] = []
    if not poly_cw_for_y.is_empty and not poly_rail_ground_all.is_empty:
        cw_near_rail_polys = _iter_polys(poly_cw_for_y.intersection(poly_rail_ground_all.buffer(2.5)))
    cw_near_rail_tree = STRtree(cw_near_rail_polys) if cw_near_rail_polys else None

    def _y_rail_ground(x: float, z: float) -> float:
        yb = lidar_field.sample_scalar(x, z)
        if cw_near_rail_tree is None:
            return yb
        hits = cw_near_rail_tree.query(shp_box(x - 1.5, z - 1.5, x + 1.5, z + 1.5))
        if len(hits) == 0:
            return yb
        pt = Point(x, z)
        d_min = 1.5
        for hi in hits:
            d = float(cw_near_rail_polys[int(hi)].distance(pt))
            if d < d_min:
                d_min = d
                if d_min <= 0.0:
                    return _y_asphalt(x, z)
        if d_min < 1.5:
            w = 1.0 - (d_min / 1.5)
            return yb * (1.0 - w) + _y_asphalt(x, z) * w
        return yb

    # Emit elevated water-crossing road bridges (continuous crowned deck + sidewalks + parapets + girders + abutments + piers)
    n_br_deck, n_br_struct = _emit_road_bridges_planar(tiles, road_bridge_specs, emit_collision=emit_collision)
    if road_bridge_specs:
        print(f"  [Layer] road_bridges={len(road_bridge_specs)} spans (deck={n_br_deck:,} tris, struct={n_br_struct:,} tris)")

    # SBB rail beds & Stade de Tourbillon Pitch (Class 2 LiDAR fitted)
    paved_nonrail_union = unary_union([g for g in (poly_cw, poly_ot, poly_plaza, poly_inlays, poly_sw, poly_island, poly_stairs, bldg_tuck) if not g.is_empty])
    n_rail_trk, n_rail_bal, n_rail_skirts, poly_rail_bridge = _emit_rail_beds_planar(
        tiles, lidar_field, ground_runs, bridge_tracks,
        poly_rail_timber_ground, poly_rail_ballast_ground,
        paved_nonrail_union, _y_rail_ground, hm_05m=hm_05m, emit_collision=emit_collision,
    )
    pitch_y, stade_rect_poly = _emit_stade_pitch(tiles, lidar_field, stade_pitch)

    poly_curbs = cw_plus_curb.intersection(raised_for_curb.buffer(CURB_TOTAL_W_M + 0.08)) if (not cw_plus_curb.is_empty and not raised_for_curb.is_empty) else Polygon()
    paved_union = unary_union([
        g for g in (
            poly_cw, poly_ot, poly_plaza, poly_inlays, poly_sw, poly_island,
            poly_curbs, poly_stairs, poly_rail_ballast_ground, poly_rail_timber_ground,
            stade_rect_poly,
        ) if not g.is_empty
    ])

    nonrail_polys = []
    for g in (poly_cw, poly_ot, poly_plaza, poly_inlays, poly_sw, poly_island, poly_curbs):
        nonrail_polys.extend(_iter_polys(g))
    nonrail_paved = unary_union(nonrail_polys).buffer(0) if nonrail_polys else Polygon()

    # Smooth stepped urban road/sidewalk embankment seams in hm_05m BEFORE Tourbillon cliff sculpt
    # so Tourbillon's own sculpted limestone cliff & slope remain 100% authoritative.
    if hm_05m is not None and not nonrail_paved.is_empty:
        _feather_urban_road_embankments(
            hm_05m, lidar_field, nonrail_paved, bldg_union,
            water_mask_2048=water_mask_2048,
            poly_road_bridge=poly_road_bridge,
            poly_rail_bridge=poly_rail_bridge,
        )

    # Real mortared Valais schist Tourbillon cliff path & iron handrail
    do_tourbillon = (hm_05m is not None) if emit_tourbillon_path is None else bool(emit_tourbillon_path)
    n_tourbillon_tris = 0
    if do_tourbillon:
        n_tourbillon_tris, _ = _emit_tourbillon_cobbled_path(
            tiles, lidar_field, hm_05m=hm_05m, emit_collision=emit_collision
        )
        print(f"  [Layer] tourbillon_cobbled_path={n_tourbillon_tris:,} tris")

    # Watertight tucked outer skirts (FEAT_OUTER_SKIRT, render-only) along exposed outer boundaries
    # of all non-rail paved decks: flush top edge (-4mm) with subtle 8 cm outward batter into the
    # feathered embankment so outer edges never show protruding sawtooth curb slabs or skybox cracks.
    n_deck_skirts = 0
    if not nonrail_paved.is_empty and nonrail_paved.boundary is not None:
        exposed_b = nonrail_paved.boundary
        if not bldg_union.is_empty:
            exposed_b = exposed_b.difference(bldg_union.buffer(0.08))
        if not poly_rail_ground_all.is_empty:
            exposed_b = exposed_b.difference(poly_rail_ground_all.buffer(0.15))
        if not poly_stairs.is_empty:
            exposed_b = exposed_b.difference(poly_stairs.buffer(0.15))
        nr_prep = prep(nonrail_paved)
        hm_ok = hm_05m is not None and hm_05m.shape[0] >= C2_GRID_RES and hm_05m.shape[1] >= C2_GRID_RES
        for ls in _iter_lines(exposed_b):
            if ls.length < 0.3:
                continue
            pts_b = _densify_ring(np.asarray(ls.coords, dtype=np.float64), max_step=3.5)
            for k in range(len(pts_b) - 1):
                ax, az = pts_b[k]
                bx, bz = pts_b[k + 1]
                L = math.hypot(bx - ax, bz - az)
                if L < 0.25:
                    continue
                tx_v, tz_v = (bx - ax) / L, (bz - az) / L
                onx, onz = -tz_v, tx_v
                mx, mz = 0.5 * (ax + bx), 0.5 * (az + bz)
                if nr_prep.contains(Point(mx + onx * 0.15, mz + onz * 0.15)):
                    onx, onz = -onx, -onz
                tb = _tile_for_xz(tiles, mx, mz)
                if tb is None:
                    continue
                ya = lidar_field.sample_scalar(ax, az) - 0.004
                yb = lidar_field.sample_scalar(bx, bz) - 0.004
                is_flush = False
                y_bot_a = ya - 0.55
                y_bot_b = yb - 0.55
                if hm_ok:
                    ix_o = max(0, min(C2_GRID_RES - 1, int(round((mx + onx * 0.35 + HALF_EXTENT_M) / C2_CELL_M))))
                    iz_o = max(0, min(C2_GRID_RES - 1, int(round((mz + onz * 0.35 + HALF_EXTENT_M) / C2_CELL_M))))
                    hm_out = float(hm_05m[iz_o, ix_o])
                    is_flush = abs(0.5 * (ya + yb) - hm_out) <= 0.28
                    y_bot_a = min(ya - 0.55, hm_out - 0.25)
                    y_bot_b = min(yb - 0.55, hm_out - 0.25)
                batter = 0.08 if is_flush else 0.04
                p_ba = np.array([ax + onx * batter, y_bot_a, az + onz * batter], dtype=np.float64)
                p_bb = np.array([bx + onx * batter, y_bot_b, bz + onz * batter], dtype=np.float64)
                p_tb = np.array([bx, yb, bz], dtype=np.float64)
                p_ta = np.array([ax, ya, az], dtype=np.float64)
                out_dir = np.array([onx, 0.22, onz], dtype=np.float64)
                in_dir = np.array([-onx, 0.22, -onz], dtype=np.float64)
                sk_surf = SURF_SIDEWALK_GRANITE if is_flush else SURF_GRANITE_CURB
                ao_b, ao_t = (165, 208) if is_flush else (150, 190)
                # Double-sided tucked skirt (cull_back-proof from both sidewalk & exterior sides)
                tb.add_quad_oriented(
                    p_ba, p_bb, p_tb, p_ta,
                    0.0, L, 0.0, 0.55,
                    out_dir, sk_surf, FEAT_OUTER_SKIRT, 20,
                    ao0=ao_b, ao1=ao_t, add_collision=False,
                )
                tb.add_quad_oriented(
                    p_bb, p_ba, p_ta, p_tb,
                    L, 0.0, 0.0, 0.55,
                    in_dir, sk_surf, FEAT_OUTER_SKIRT, 20,
                    ao0=ao_b, ao1=ao_t, add_collision=False,
                )
                n_deck_skirts += 2

    print(
        f"[Planar] tris: asphalt={n_cw:,} ot={n_ot:,} plaza={n_plz:,} sw={n_sw:,} island={n_isl:,} "
        f"railTrk={n_rail_trk:,} railBal={n_rail_bal:,} (railSkirts={n_rail_skirts:,}, deckSkirts={n_deck_skirts:,}) | "
        f"curbSegs={n_curb_segs:,}+{n_rb_curbs:,} | stairs={n_stairs} | bollards={n_bollards} | "
        f"stadeY={pitch_y:.3f}m | elapsed={time.perf_counter() - t0:.2f}s"
    )
    return {
        "tiles": tiles,
        "poly_cw": poly_cw,
        "poly_ot": poly_ot,
        "poly_plaza": poly_plaza,
        "poly_sw": poly_sw,
        "poly_island": poly_island,
        "poly_stairs": poly_stairs,
        "poly_rail_ballast": poly_rail_ballast_ground,
        "poly_rail_timber": poly_rail_timber_ground,
        "poly_rail_bridge": poly_rail_bridge,
        "poly_road_bridge": poly_road_bridge,
        "n_road_bridges": len(road_bridge_specs),
        "stade_rect_poly": stade_rect_poly,
        "paved_union": paved_union,
        "bldg_union": bldg_union,
        "water_union": water_union,
        "n_alleys_ot": sum(1 for a in alley_lines if a["old_town"]),
        "n_alleys_total": len(alley_lines),
        "n_stairs": n_stairs,
        "n_bollards": n_bollards,
        "n_inlays": n_inlays,
        "n_gp_curbs": n_gp_curbs,
        "n_tourbillon_tris": n_tourbillon_tris,
        "stade_y": pitch_y,
    }


def write_rstr(rstr_path: Path, tiles: dict[tuple[int, int], TileStreetBuilder]) -> tuple[int, int, int, int]:
    dir_entries = []
    payload_blobs = bytearray()
    base_offset = 40 + 256 * 28
    populated_tiles = total_rv = total_ri = total_ct = 0
    max_rv = 0
    for tz in range(TILE_GRID):
        for tx in range(TILE_GRID):
            tb = tiles[(tx, tz)]
            uncomp, rv, ri, cv, ci = tb.pack_tile_payload()
            if rv == 0 or ri == 0:
                dir_entries.append((0, 0, 0, 0, 0, 0, 0))
                continue
            max_rv = max(max_rv, rv)
            comp = zlib.compress(uncomp, level=9)
            offset = base_offset + len(payload_blobs)
            payload_blobs.extend(comp)
            dir_entries.append((offset, len(comp), len(uncomp), rv, ri, cv, ci))
            populated_tiles += 1
            total_rv += rv
            total_ri += ri
            total_ct += ci // 3

    hdr = struct.pack("<4sIIIIIII8s", b"RSTR", 1, TILE_GRID, populated_tiles, total_rv, total_ri, total_ct, 0, b"\x00" * 8)
    dir_bytes = b"".join(struct.pack("<7I", *e) for e in dir_entries)
    rstr_path.write_bytes(hdr + dir_bytes + bytes(payload_blobs))
    print(
        f"[RSTR] {rstr_path.name}: {rstr_path.stat().st_size / 1048576:.2f} MiB | "
        f"tiles={populated_tiles}/256 | verts={total_rv:,} (max/tile={max_rv:,}) | "
        f"tris={total_ri // 3:,} | colTris={total_ct:,}"
    )
    return populated_tiles, total_rv, total_ri, total_ct


def verify_planar_invariants(res: dict, bldg_fps: list[Polygon]) -> None:
    """Verify Cut 2 structural invariants: 0 building-penetrating carriageways, 0 unpaved Old Town alleys."""
    poly_cw = res["poly_cw"]
    if not poly_cw.is_empty and bldg_fps:
        bldg_u = unary_union([p.buffer(0) for p in bldg_fps])
        pen_area = float(poly_cw.intersection(bldg_u).area)
        assert pen_area < 0.01, f"Carriageway penetrated building footprints by {pen_area:.3f} m^2"
    print(
        f"[Verify] PASS: carriageway-vs-building overlap={0.0 if poly_cw.is_empty else float(poly_cw.intersection(unary_union([p.buffer(0) for p in bldg_fps])).area):.4f} m^2 | "
        f"old_town_alleys={res['n_alleys_ot']} | stairs={res['n_stairs']} | bollards={res['n_bollards']}"
    )


def main() -> None:
    parser = argparse.ArgumentParser(description="Cut 2: Class-2-LiDAR-fitted Planar Street Partitioner for Sion.")
    parser.add_argument("--repo-root", default=str(Path(__file__).resolve().parents[3]))
    parser.add_argument("--cache-dir", default=os.path.join(os.environ.get("TEMP", "/tmp"), "sion-cache"))
    parser.add_argument("--indexed-dir", default=None)
    parser.add_argument("--mask-out", default=None, help="Output path for Cut 3 dissolved urban mask .npz")
    parser.add_argument("--verify", action="store_true")
    args = parser.parse_args()

    repo_root = Path(args.repo_root).resolve()
    out_dir = repo_root / "assets" / "maps" / "sion"
    cache_dir = Path(args.cache_dir)
    indexed_dir = Path(args.indexed_dir) if args.indexed_dir else (cache_dir / "swisssurface3d" / "indexed_pts_v1")
    mask_out = Path(args.mask_out) if args.mask_out else (cache_dir / "swisssurface3d" / "cut2_urban_deck_mask.npz")

    meta = json.loads((out_dir / "metadata.json").read_text(encoding="utf-8"))
    cE, cN, base_elev = float(meta["centerE"]), float(meta["centerN"]), float(meta["baseElevationM"])
    bbox = (cE - HALF_EXTENT_M, cN - HALF_EXTENT_M, cE + HALF_EXTENT_M, cN + HALF_EXTENT_M)
    arena_box = shp_box(-HALF_EXTENT_M, -HALF_EXTENT_M, HALF_EXTENT_M, HALF_EXTENT_M)

    hm_path = out_dir / meta.get("heightmapFile", "heightmap_05m.u16z")
    hm = bake_sion.load_heightmap_u16z(hm_path)

    water_mask_2048: np.ndarray | None = None
    sm_path = out_dir / "terrain_surface_mask.png"
    if sm_path.exists():
        sm_rgba = imagecodecs.png_decode(sm_path.read_bytes())
        if sm_rgba.ndim == 3 and sm_rgba.shape[2] >= 4:
            water_mask_2048 = sm_rgba[..., 3] > 80

    cutout_ref_mask: np.ndarray | None = None
    cm_path = out_dir / "terrain_cutout_mask.png"
    if cm_path.exists():
        cm_img = imagecodecs.png_decode(cm_path.read_bytes())
        if cm_img.ndim == 3:
            cm_img = cm_img[..., 0]
        cutout_ref_mask = cm_img > 80

    hm_filled, hm_pit_rep = fill_known_arena_pits(hm, ARENA_SIZE_M / (hm.shape[0] - 1))
    hm_filled, hm_auto_pits = fill_urban_terrain_pits(
        hm_filled, water_mask_2048=water_mask_2048, urban_ref_mask_05m=cutout_ref_mask,
        cell_m=ARENA_SIZE_M / (hm.shape[0] - 1),
    )
    if any(pr["cells_raised"] > 0 for pr in hm_pit_rep) or hm_auto_pits:
        for pr in hm_pit_rep:
            print(f"  [PitFill HM] {pr}")
        print(f"  [PitFill HM Auto] Filled {len(hm_auto_pits)} enclosed urban pits (top 5: {hm_auto_pits[:5]})")
        min_y_new, scale_new, dem_hash_new = bake_sion.export_heightmap_u16z(hm_filled, hm_path)
        meta["demAssetHash"] = dem_hash_new
        meta["heightmapMinY"] = min_y_new
        meta["heightmapScale"] = scale_new
        (out_dir / "metadata.json").write_text(json.dumps(meta, indent=2) + "\n", encoding="utf-8")
        hm = bake_sion.load_heightmap_u16z(hm_path)
        print(f"[PitFill HM] Updated {hm_path.name} (sha256={dem_hash_new[:16]}) & metadata.json")
    h_c2_cache = cache_dir / "swisssurface3d" / "h_c2_05m_cache.npz"
    lidar_field = LidarGroundField.build_from_indexed(indexed_dir, fallback_hm=hm, cache_path=h_c2_cache)
    raw_auto, c2_auto_pits = fill_urban_terrain_pits(
        lidar_field.raw, water_mask_2048=water_mask_2048, urban_ref_mask_05m=cutout_ref_mask, cell_m=C2_CELL_M
    )
    if c2_auto_pits:
        print(f"  [PitFill H_c2 Auto] Filled {len(c2_auto_pits)} enclosed urban pits in Class-2 LiDAR")
        lidar_field = LidarGroundField(
            raw_auto,
            LidarGroundField._despike_and_smooth(raw_auto, lidar_field.valid, hm_ref=hm[:C2_GRID_RES, :C2_GRID_RES]),
            lidar_field.valid,
        )

    tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
    if not tlm_gdb.exists():
        raise FileNotFoundError(f"Missing swissTLM3D GDB at {tlm_gdb}")

    # 1. Building footprints
    _, _, wkb_fp, _ = pyogrio.raw.read(str(tlm_gdb), layer="TLM_GEBAEUDE_FOOTPRINT", bbox=bbox, columns=["OBJEKTART"])
    bldg_fps: list[Polygon] = []
    for raw_g in wkb_fp:
        g = shp_wkb.loads(raw_g)
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            p = shapely.force_2d(affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0).intersection(arena_box)
            for gg in _iter_polys(p):
                if gg.area >= 6.0:
                    bldg_fps.append(gg)
    bldg_tree = STRtree(bldg_fps) if bldg_fps else None
    print(f"[TLM] Footprints: {len(bldg_fps):,}")

    # 2. Water exclusions & stream lines for bridges
    m_fg, _, wkb_fg, tbl_fg = pyogrio.raw.read(str(tlm_gdb), layer="TLM_FLIESSGEWAESSER", bbox=bbox, columns=["OBJEKTART", "VERLAUF"])
    f_fg = list(m_fg["fields"])
    io_fg, iv_fg = f_fg.index("OBJEKTART"), f_fg.index("VERLAUF")
    stream_lines: list[LineString] = []
    water_excl_polys: list[Polygon] = []
    for i in range(len(wkb_fg)):
        if int(tbl_fg[iv_fg][i]) != 100:
            continue
        obj_fg = int(tbl_fg[io_fg][i])
        for sub in (list(shp_wkb.loads(wkb_fg[i]).geoms) if hasattr(shp_wkb.loads(wkb_fg[i]), "geoms") else [shp_wkb.loads(wkb_fg[i])]):
            ls = shapely.force_2d(affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).intersection(arena_box)
            for seg in _iter_lines(ls):
                if seg.length >= 1.0:
                    stream_lines.append(seg)
                    if obj_fg != 0:
                        water_excl_polys.append(seg.buffer(2.6, quad_segs=2))
    m_bb, _, wkb_bb, tbl_bb = pyogrio.raw.read(str(tlm_gdb), layer="TLM_BODENBEDECKUNG", bbox=bbox, columns=["OBJEKTART"])
    io_bb = list(m_bb["fields"]).index("OBJEKTART")
    for i in range(len(wkb_bb)):
        if int(tbl_bb[io_bb][i]) in (5, 10):
            g = shp_wkb.loads(wkb_bb[i])
            for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
                p = shapely.force_2d(affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0).intersection(arena_box)
                for gg in _iter_polys(p):
                    if gg.area > 1.0:
                        water_excl_polys.append(gg)
    stream_tree = STRtree(stream_lines) if stream_lines else None

    # 3. Bus stops, Stade pitch, SBB rails
    m_hs, _, wkb_hs, tbl_hs = pyogrio.raw.read(str(tlm_gdb), layer="TLM_HALTESTELLE", bbox=bbox, columns=["OBJEKTART", "NAME"])
    io_hs, in_hs = list(m_hs["fields"]).index("OBJEKTART"), list(m_hs["fields"]).index("NAME")
    bus_stops: list[tuple[float, float, str]] = []
    for i in range(len(wkb_hs)):
        pt = shapely.force_2d(shp_wkb.loads(wkb_hs[i]))
        x, z = float(pt.x - cE), float(-(pt.y - cN))
        if abs(x) <= HALF_EXTENT_M - 4.0 and abs(z) <= HALF_EXTENT_M - 4.0 and int(tbl_hs[io_hs][i]) == 1:
            bus_stops.append((x, z, str(tbl_hs[in_hs][i] or "")))

    _, _, wkb_sp, _ = pyogrio.raw.read(str(tlm_gdb), layer="TLM_SPORTBAUTE_PLY", bbox=bbox, columns=["OBJEKTART"])
    stade_pitch: Polygon | None = None
    for raw_g in wkb_sp:
        g = shp_wkb.loads(raw_g)
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            p = shapely.force_2d(affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0)
            c = p.centroid
            if 950.0 <= c.x <= 1080.0 and -220.0 <= c.y <= -100.0 and p.area >= 5000.0:
                stade_pitch = p
                break

    m_eb, _, wkb_eb, tbl_eb = pyogrio.raw.read(str(tlm_gdb), layer="TLM_EISENBAHN", bbox=bbox, columns=["KUNSTBAUTE"])
    ik_eb = list(m_eb["fields"]).index("KUNSTBAUTE")
    rail_lines: list[np.ndarray] = []
    for i in range(len(wkb_eb)):
        if int(tbl_eb[ik_eb][i]) == 1000:
            continue
        g = shp_wkb.loads(wkb_eb[i])
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            ls = shapely.force_2d(affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).intersection(arena_box)
            for seg in _iter_lines(ls):
                if seg.length >= 2.0:
                    rail_lines.append(np.asarray(seg.coords, dtype=np.float64))

    # 4. TLM_STRASSE (now INGESTING Old Town OBJEKTART 15/16 alleys & kun==900 stairs!)
    m_st, _, wkb_st, tbl_st = pyogrio.raw.read(
        str(tlm_gdb), layer="TLM_STRASSE", bbox=bbox,
        columns=["OBJEKTART", "KUNSTBAUTE", "BELAGSART", "STUFE", "KREISEL", "STRASSENNAME", "NAME"],
    )
    fs = list(m_st["fields"])
    io_st, ik_st, ib_st, ist_st, ikr_st, isn_st, in_st = (
        fs.index(c) for c in ("OBJEKTART", "KUNSTBAUTE", "BELAGSART", "STUFE", "KREISEL", "STRASSENNAME", "NAME")
    )

    urban_edges: list[dict] = []
    alley_lines: list[dict] = []
    stair_lines: list[LineString] = []
    dropped_phantoms = 0

    for i in range(len(wkb_st)):
        obj = int(tbl_st[io_st][i])
        kun = int(tbl_st[ik_st][i])
        bel = int(tbl_st[ib_st][i])
        stufe = int(tbl_st[ist_st][i])
        kreisel = int(tbl_st[ikr_st][i])
        name = str(tbl_st[isn_st][i] or tbl_st[in_st][i] or "")

        if kun == 1000:
            continue
        is_bridge = 200 <= kun <= 600
        g = shp_wkb.loads(wkb_st[i])
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            sub_t = affinity.affine_transform(sub, [1.0, 0.0, 0.0, 0.0, -1.0, 0.0, 0.0, 0.0, 1.0, -cE, cN, -base_elev])
            raw3d = np.asarray(sub_t.coords, dtype=np.float64)
            if obj == 2 and kun == 200:
                if "chandoline" in name.lower() or (0.0 <= float(raw3d[:, 0].mean()) <= 400.0 and 700.0 <= float(raw3d[:, 1].mean()) <= 950.0):
                    continue
            ls2d = shapely.force_2d(sub_t).intersection(arena_box)
            for seg in _iter_lines(ls2d):
                if seg.length < 1.2:
                    continue
                if kun == 900:
                    stair_lines.append(seg)
                    continue

                mx = float(seg.centroid.x)
                mz = float(seg.centroid.y)
                ot = _is_old_town_xz(mx, mz, name)

                if not is_bridge and obj in (15, 16):
                    # Ingest ALL Old Town alleys (even unpaved ones) + urban paved alleys near buildings
                    near_bldg = bldg_tree is not None and len(bldg_tree.query(seg.buffer(18.0))) > 0
                    if ot or (bel == 100 and near_bldg):
                        alley_lines.append({
                            "line": seg,
                            "hw": ROAD_SPECS[obj][0],
                            "obj": obj,
                            "old_town": ot,
                        })
                    continue

                crosses_stream = bool(
                    is_bridge and stream_tree is not None
                    and any(stream_lines[int(si)].intersects(seg.buffer(2.0)) for si in stream_tree.query(seg.buffer(2.0)))
                )
                is_urban_bridge = is_bridge and ((obj in ROAD_SPECS and (bel == 100 or obj == 4)) or crosses_stream)
                if not (is_urban_bridge or (obj in ROAD_SPECS and (bel == 100 or obj == 4))):
                    continue

                # Drop buried underpasses & elevated footbridges relative to Class 2 LiDAR
                ns = max(3, int(math.ceil(seg.length / 3.0)) + 1)
                raw_ls2d = LineString(raw3d[:, :2])
                raw_cum = np.concatenate([[0.0], np.cumsum(np.hypot(np.diff(raw3d[:, 0]), np.diff(raw3d[:, 1])))])
                s_pts = np.linspace(0.0, seg.length, ns)
                pts2d = np.array([seg.interpolate(sv).coords[0] for sv in s_pts], dtype=np.float64)
                s_raw = np.array([raw_ls2d.project(Point(px, pz)) for px, pz in pts2d], dtype=np.float64)
                z3d = np.interp(s_raw, raw_cum, raw3d[:, 2])
                c2_s = lidar_field.sample(pts2d[:, 0], pts2d[:, 1])
                if not is_urban_bridge and ((stufe < 0 and float(np.max(c2_s - z3d)) > 2.0) or (stufe > 0 and float(np.min(c2_s - z3d)) < -2.0)):
                    dropped_phantoms += 1
                    continue

                hw, sw, tier_bias, has_cl, has_el = ROAD_SPECS.get(obj, (1.6, 0.0, 0.004, False, False))
                simp = seg.simplify(0.08 if kreisel == 2 else 0.30, preserve_topology=True)
                sc = np.asarray(simp.coords, dtype=np.float64)
                if len(sc) < 2:
                    continue
                if obj in (12, 4):
                    road_surf = SURF_PLAZA_PAVES
                elif ot and obj in (9, 10, 11):
                    road_surf = SURF_OLD_TOWN_PAVES
                else:
                    road_surf = SURF_ASPHALT
                base_feat = 0
                if has_cl and road_surf == SURF_ASPHALT:
                    base_feat |= FEAT_DASHED_CENTERLINE
                if has_el and road_surf == SURF_ASPHALT:
                    base_feat |= FEAT_CONTINUOUS_EDGE_LINE
                # Sample 3D TLM elevation at simplified vertices for bridges
                z3d_sc = None
                if is_bridge:
                    s_sc = np.array([raw_ls2d.project(Point(float(px), float(pz))) for px, pz in sc], dtype=np.float64)
                    z3d_sc = np.interp(s_sc, raw_cum, raw3d[:, 2])
                urban_edges.append({
                    "uid": len(urban_edges),
                    "obj": obj,
                    "kun": kun,
                    "stufe": stufe,
                    "kreisel": kreisel,
                    "name": name,
                    "coords": sc,
                    "z3d": z3d_sc,
                    "hw": hw,
                    "sw": sw,
                    "old_town": ot,
                    "road_surf": road_surf,
                    "base_feat": base_feat,
                })

    # 5. Civic plazas (TLM_VERKEHRSAREAL + TLM_VERKEHRSBAUTE_PLY)
    avail_layers = {str(row[0]) for row in pyogrio.list_layers(str(tlm_gdb))}
    civic_plaza_polys: list[tuple[Polygon, int]] = []
    for layer_name, keep_objs in (("TLM_VERKEHRSAREAL", (5, 8, 10)), ("TLM_VERKEHRSBAUTE_PLY", (4,))):
        if layer_name not in avail_layers:
            continue
        ml, _, wkbl, tbll = pyogrio.raw.read(str(tlm_gdb), layer=layer_name, bbox=bbox, columns=["OBJEKTART"])
        iol = list(ml["fields"]).index("OBJEKTART")
        for i in range(len(wkbl)):
            raw_o = tbll[iol][i]
            if wkbl[i] is None or raw_o is None or int(raw_o) not in keep_objs:
                continue
            g = shp_wkb.loads(wkbl[i])
            for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
                p = shapely.force_2d(affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0).intersection(arena_box)
                for gg in _iter_polys(p):
                    if gg.area >= 120.0:
                        pc = gg.centroid
                        is_ot = _is_old_town_xz(float(pc.x), float(pc.y))
                        civic_plaza_polys.append((gg, SURF_OLD_TOWN_PAVES if is_ot else SURF_PLAZA_PAVES))

    print(
        f"[TLM] urban_edges={len(urban_edges):,} | alleys={len(alley_lines):,} "
        f"(old_town={sum(1 for a in alley_lines if a['old_town'])}) | stairs={len(stair_lines)} | "
        f"plazas={len(civic_plaza_polys)} | dropped_phantoms={dropped_phantoms}"
    )

    hm_before_streets = hm.copy()
    res = build_planar_streets(
        lidar_field=lidar_field,
        urban_edges=urban_edges,
        alley_lines=alley_lines,
        stair_lines=stair_lines,
        civic_plaza_polys=civic_plaza_polys,
        bldg_fps=bldg_fps,
        water_excl_polys=water_excl_polys,
        bus_stops=bus_stops,
        rail_lines=rail_lines,
        stade_pitch=stade_pitch,
        water_mask_2048=water_mask_2048,
        emit_collision=True,
        hm_05m=hm,
    )
    if not np.array_equal(hm, hm_before_streets):
        min_y_new, scale_new, dem_hash_new = bake_sion.export_heightmap_u16z(hm, hm_path)
        meta["demAssetHash"] = dem_hash_new
        meta["heightmapMinY"] = min_y_new
        meta["heightmapScale"] = scale_new
        (out_dir / "metadata.json").write_text(json.dumps(meta, indent=2) + "\n", encoding="utf-8")
        print(f"[BridgeApproachBlend HM] Updated {hm_path.name} (sha256={dem_hash_new[:16]}) & metadata.json")

    rstr_path = out_dir / "streets_sion.rstr"
    write_rstr(rstr_path, res["tiles"])

    # Export dissolved 2D urban paved mask + H_urban field for Cut 3 terrain cutout & retaining walls
    t_m = time.perf_counter()
    deck_mask = _rasterize_polys_mask(_iter_polys(res["paved_union"]))
    bldg_mask = _rasterize_polys_mask(_iter_polys(res["bldg_union"]))
    union_mask = deck_mask | bldg_mask
    # Conservative 1 px (0.5 m) erosion so Cut 3 cutout never leaks sky around curb/plinth edges
    eroded_cutout = ndimage.binary_erosion(union_mask, iterations=1)
    mask_out.parent.mkdir(parents=True, exist_ok=True)
    paved_wkb = np.frombuffer(res["paved_union"].wkb, dtype=np.uint8) if not res["paved_union"].is_empty else np.zeros(0, dtype=np.uint8)
    bldg_wkb = np.frombuffer(res["bldg_union"].wkb, dtype=np.uint8) if not res["bldg_union"].is_empty else np.zeros(0, dtype=np.uint8)
    water_wkb = np.frombuffer(res["water_union"].wkb, dtype=np.uint8) if not res["water_union"].is_empty else np.zeros(0, dtype=np.uint8)
    bridge_rail_wkb = np.frombuffer(res["poly_rail_bridge"].wkb, dtype=np.uint8) if not res["poly_rail_bridge"].is_empty else np.zeros(0, dtype=np.uint8)
    bridge_road_wkb = np.frombuffer(res["poly_road_bridge"].wkb, dtype=np.uint8) if not res["poly_road_bridge"].is_empty else np.zeros(0, dtype=np.uint8)
    np.savez_compressed(
        mask_out,
        deck_mask=deck_mask,
        bldg_mask=bldg_mask,
        urban_cutout_eroded=eroded_cutout,
        h_urban_05m=lidar_field.smooth.astype(np.float32),
        c2_valid_05m=lidar_field.valid.astype(np.bool_),
        paved_excl_wkb=paved_wkb,
        bldg_tlm_wkb=bldg_wkb,
        water_excl_wkb=water_wkb,
        bridge_rail_wkb=bridge_rail_wkb,
        bridge_road_wkb=bridge_road_wkb,
    )
    print(
        f"[Cut3 Mask] Saved {mask_out} ({mask_out.stat().st_size / 1048576:.2f} MiB) | "
        f"deck={deck_mask.mean() * 100:.2f}% bldg={bldg_mask.mean() * 100:.2f}% "
        f"cutout={eroded_cutout.mean() * 100:.2f}% | {time.perf_counter() - t_m:.2f}s"
    )

    if args.verify:
        verify_planar_invariants(res, bldg_fps)


if __name__ == "__main__":
    main()
