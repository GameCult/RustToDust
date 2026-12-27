#!/usr/bin/env python3
"""
Offline Sion, Switzerland real-world map baker for RustToDust.
Fetches swissALTI3D DEM from Swisstopo STAC (plus Swisstopo TLM WMS surface masks),
uses cached swissTLM3D `TLM_GEBAEUDE_FOOTPRINT` + `swissSURFACE3D` Class-6/1 LiDAR
in $TEMP/sion-cache, and bakes a 3072m x 3072m playable arena:
  - assets/maps/sion/heightmap.f32 (1025x1025 float32, 3.0m grid, 3072m x 3072m)
  - assets/maps/sion/terrain_surface.png (2048x2048 RGB surface albedo)
  - assets/maps/sion/metadata.json
  - assets/maps/sion/buildings_manifest.json
  - assets/maps/sion/tiles/lod2_<tx>_<tz>.glb (semantic LOD2 per non-empty tile)
  - assets/maps/sion/tiles/lod1_<tx>_<tz>.glb (procedural LOD1 per non-empty tile)
  - assets/maps/sion/tiles/col_<tx>_<tz>.bin  (packed RCOL v1 collision trimesh)
"""

from __future__ import annotations

import argparse
import base64
import concurrent.futures
import ctypes
import ctypes.util
import glob
import hashlib
import io
import json
import math
import os
import re
import struct
import sys
import time
import urllib.parse
import urllib.request
import zipfile
import zlib
from collections import Counter, defaultdict
from pathlib import Path

import imagecodecs
import numpy as np
import pygltflib
import pyogrio
import pyproj
import shapely
from scipy.ndimage import (
    binary_closing,
    binary_dilation,
    binary_opening,
    distance_transform_edt,
    find_objects,
    gaussian_filter,
    label,
    map_coordinates,
    maximum_filter1d,
    zoom,
)
from shapely.geometry import Polygon, box
from shapely.ops import unary_union
import tifffile

# ---------------------------------------------------------------------------
# Arena & Swisstopo constants
# ---------------------------------------------------------------------------
ARENA_SIZE_M = 3072.0
HALF_EXTENT_M = 1536.0
GRID_RES = 6145
CELL_SIZE_M = ARENA_SIZE_M / (GRID_RES - 1)  # 0.5m exact
TILE_GRID = 16
TILE_SIZE_M = ARENA_SIZE_M / TILE_GRID  # 192.0m exact
BUILDING_TILE_GRID = 6
BUILDING_TILE_SIZE_M = ARENA_SIZE_M / BUILDING_TILE_GRID  # 512.0m legacy until Cut 13b

SURFACE_TEX_RES = 4096
SURFACE_MASK_RES = 2048

OUTER_SIZE_M = 49152.0
OUTER_HALF_M = 24576.0
OUTER_GRID_RES = 1537
OUTER_CELL_SIZE_M = OUTER_SIZE_M / (OUTER_GRID_RES - 1)  # 32.0m exact
OUTER_MASK_RES = 1536
OUTER_OVERVIEW_RES_M = 4.0
OUTER_TILE_OVERVIEW_PX = 250
OUTER_HEIGHTMAP_SCALE = 0.25

# Centered around Valere & Tourbillon twin citadels to frame:
#   - Valere & Tourbillon fortress hills
#   - Full Sion Old Town
#   - Railway & industrial yards (south-west / central)
#   - Rhone river corridor + highway bridges (south/east-to-west)
#   - Terraced alpine hillsides & vineyards (north/east/south)
DEFAULT_CENTER_E = 2594150.0
DEFAULT_CENTER_N = 1120050.0

STAC_ALTI_URL = "https://data.geo.admin.ch/api/stac/v0.9/collections/ch.swisstopo.swissalti3d/items"
WMS_BASE_URL = "https://wms.geo.admin.ch/"

TLM_OBJEKTART_INT_TO_STR: dict[int, str] = {
    0: "Gebaeude Einzelhaus",
    2: "Hochhaus",
    4: "Turm",
    6: "Lagertank",
    8: "Offenes Gebaeude",
    9: "Treibhaus",
    10: "Kamin",
    11: "Kapelle",
    12: "Sakraler Turm",
    13: "Sakrales Gebaeude",
    15: "Flugdach",
    16: "Unterirdisches Gebaeude",
    17: "Mauer gross",
    22: "Flugdach",
}

# Building-only whitelist: explicitly excludes 16 ("Unterirdisches Gebaeude"),
# 17 ("Mauer gross"), and any unmapped integer Objektart codes.
TLM_BUILDING_OBJEKTART_WHITELIST: frozenset[int] = frozenset({0, 2, 4, 6, 8, 9, 10, 11, 12, 13, 15, 22})

SKIRT_DEPTH_M = 4.0
MAX_LOD1_TRIS = 275_000
MAX_TILES_GLB_BYTES = 28_000_000
MAX_SURFACE_PNG_BYTES = 14_000_000
MAX_TOTAL_ASSETS_BYTES = 320 * 1024 * 1024  # 320 MiB (RCGA + Brokkr kit CLOD)
MAX_RCGA_BYTES = 160 * 1024 * 1024  # 160 MiB (RCGA tiles)
MAX_SINGLE_TILE_RCGA_BYTES = 2 * 1024 * 1024  # 2 MiB/tile streaming ceiling

sys.path.insert(0, str(Path(__file__).resolve().parent))
import cga_builder  # noqa: E402
import mine_swisssurface3d  # noqa: E402
import sion_overrides  # noqa: E402


# ---------------------------------------------------------------------------
# STAC query & download cache
# ---------------------------------------------------------------------------
def download_cached(url: str, dest: Path) -> Path:
    dest.parent.mkdir(parents=True, exist_ok=True)
    if dest.exists() and dest.stat().st_size > 0:
        return dest
    tmp = dest.with_suffix(dest.suffix + ".part")
    print(f"  [STAC download] {url} -> {dest.name}")
    urllib.request.urlretrieve(url, str(tmp))
    tmp.replace(dest)
    return dest


def fetch_stac_items(base_url: str, wgs84_bbox: tuple[float, float, float, float]) -> list[dict]:
    bbox_str = ",".join(f"{v:.6f}" for v in wgs84_bbox)
    items: list[dict] = []
    url: str | None = f"{base_url}?bbox={bbox_str}&limit=100"
    while url:
        with urllib.request.urlopen(url, timeout=30) as resp:
            data = json.loads(resp.read().decode("utf-8"))
        items.extend(data.get("features", []))
        url = None
        for link in data.get("links", []):
            if link.get("rel") == "next":
                url = link.get("href")
                break
    return items


def acquire_swisstopo_data(
    cache_dir: Path, e0: float, n0: float, e1: float, n1: float
) -> tuple[dict[tuple[int, int], Path], list[str]]:
    tr = pyproj.Transformer.from_crs("EPSG:2056", "EPSG:4326", always_xy=True)
    lon0, lat0 = tr.transform(e0 - 20.0, n0 - 20.0)
    lon1, lat1 = tr.transform(e1 + 20.0, n1 + 20.0)
    wgs_bbox = (lon0, lat0, lon1, lat1)

    # 1. swissALTI3D: pick latest year per 1km tile intersecting [e0, e1] x [n0, n1]
    alti_items = fetch_stac_items(STAC_ALTI_URL, wgs_bbox)
    req_ekm = range(int(math.floor(e0 / 1000.0)), int(math.floor((e1 - 1e-6) / 1000.0)) + 1)
    req_nkm = range(int(math.floor(n0 / 1000.0)), int(math.floor((n1 - 1e-6) / 1000.0)) + 1)
    needed_tiles = {(ek, nk) for ek in req_ekm for nk in req_nkm}

    best_alti: dict[tuple[int, int], tuple[int, str, str, str]] = {}
    for item in alti_items:
        m = re.match(r"swissalti3d_(\d{4})_(\d{4})-(\d{4})$", item["id"])
        if not m:
            continue
        yr, ek, nk = int(m.group(1)), int(m.group(2)), int(m.group(3))
        if (ek, nk) not in needed_tiles:
            continue
        for asset_name, asset in item.get("assets", {}).items():
            if "_0.5_2056_5728.tif" in asset_name:
                prev = best_alti.get((ek, nk))
                if prev is None or yr > prev[0]:
                    best_alti[(ek, nk)] = (yr, item["id"], asset_name, asset["href"])

    if len(best_alti) != len(needed_tiles):
        missing = needed_tiles - set(best_alti.keys())
        raise RuntimeError(f"Missing swissALTI3D tiles for bbox: {missing}")

    tif_paths: dict[tuple[int, int], Path] = {}
    stac_ids: list[str] = []
    for key, (_, item_id, fname, href) in sorted(best_alti.items()):
        tif_paths[key] = download_cached(href, cache_dir / fname)
        stac_ids.append(item_id)

    return tif_paths, stac_ids


# ---------------------------------------------------------------------------
# DEM stitching, heightmap resampling & surface albedo synthesis
# ---------------------------------------------------------------------------
def sample_mosaic_grid(
    mosaic: np.ndarray, e_origin: float, n_top: float, center_e: float, center_n: float, res: int
) -> np.ndarray:
    pixel_m = 0.5
    step_m = ARENA_SIZE_M / (res - 1)
    xs = -HALF_EXTENT_M + np.arange(res, dtype=np.float64) * step_m
    zs = -HALF_EXTENT_M + np.arange(res, dtype=np.float64) * step_m
    e_grid = center_e + xs
    n_grid = center_n - zs
    col_1d = (e_grid - e_origin) / pixel_m - 0.5
    row_1d = (n_top - n_grid) / pixel_m - 0.5
    row_coords, col_coords = np.meshgrid(row_1d, col_1d, indexing="ij")
    return map_coordinates(mosaic, [row_coords, col_coords], order=1, mode="nearest").astype(np.float32)


def _sample_hm_asl(hm_asl: np.ndarray, x: np.ndarray | float, z: np.ndarray | float) -> np.ndarray | float:
    fx = np.clip((np.asarray(x, dtype=np.float64) + HALF_EXTENT_M) / CELL_SIZE_M, 0.0, GRID_RES - 1.00001)
    fz = np.clip((np.asarray(z, dtype=np.float64) + HALF_EXTENT_M) / CELL_SIZE_M, 0.0, GRID_RES - 1.00001)
    ix = np.floor(fx).astype(np.int32)
    iz = np.floor(fz).astype(np.int32)
    tx = fx - ix
    tz = fz - iz
    h00 = hm_asl[iz, ix]
    h10 = hm_asl[iz, ix + 1]
    h01 = hm_asl[iz + 1, ix]
    h11 = hm_asl[iz + 1, ix + 1]
    return (h00 * (1.0 - tx) + h10 * tx) * (1.0 - tz) + (h01 * (1.0 - tx) + h11 * tx) * tz


def _rasterize_trench_lines(lines: list, res: int, px_m: float, half_m: float) -> np.ndarray:
    arr = np.zeros((res, res), dtype=bool)
    for ls in lines:
        c = np.asarray(ls.coords, dtype=np.float64)
        for k in range(len(c) - 1):
            ax, az = float(c[k, 0]), float(c[k, 1])
            bx, bz = float(c[k + 1, 0]), float(c[k + 1, 1])
            seg_l = math.hypot(bx - ax, bz - az)
            n_st = max(2, int(math.ceil(seg_l / (px_m * 0.5))) + 1)
            ts = np.linspace(0.0, 1.0, n_st)
            px = np.round((ax + ts * (bx - ax) + half_m) / px_m).astype(np.int32)
            pz = np.round((az + ts * (bz - az) + half_m) / px_m).astype(np.int32)
            ok = (px >= 0) & (px < res) & (pz >= 0) & (pz < res)
            arr[pz[ok], px[ok]] = True
    return arr


def _snap_and_merge_lines(lines: list, tol: float = 0.25) -> list:
    import shapely
    import shapely.ops

    if not lines:
        return []
    pts = []
    for ls in lines:
        c = np.asarray(ls.coords, dtype=np.float64)
        if len(c) >= 2:
            pts.append(c[0])
            pts.append(c[-1])
    if not pts:
        return []
    pts_arr = np.asarray(pts, dtype=np.float64)
    snapped = []
    for ls in lines:
        c = np.asarray(ls.coords, dtype=np.float64).copy()
        if len(c) < 2:
            continue
        for end_i in (0, -1):
            d2 = np.sum((pts_arr - c[end_i]) ** 2, axis=1)
            near = pts_arr[d2 <= tol * tol]
            if len(near) > 1:
                c[end_i] = near.mean(axis=0)
        snapped.append(shapely.LineString(c))
    merged = shapely.ops.linemerge(snapped)
    return list(merged.geoms) if hasattr(merged, "geoms") else [merged]


def _fill_polyline_sags(
    hm_asl: np.ndarray,
    lines: list,
    water_05: np.ndarray,
    sag_thresh: float = 1.1,
    half_w_core: float = 7.5,
    feather: float = 5.0,
    win: int = 105,
    ext_m: float = 30.0,
) -> int:
    n_fills = 0
    n_ext = int(round(ext_m))
    hw = win // 2
    for ls in lines:
        c = np.asarray(ls.coords, dtype=np.float64)
        if len(c) < 2:
            continue
        diffs = np.diff(c, axis=0)
        lens = np.hypot(diffs[:, 0], diffs[:, 1])
        cum = np.concatenate([[0.0], np.cumsum(lens)])
        tot = float(cum[-1])
        if tot < 1.0:
            continue
        s = np.linspace(0.0, tot, max(2, int(math.ceil(tot)) + 1))
        pts = np.column_stack([np.interp(s, cum, c[:, 0]), np.interp(s, cum, c[:, 1])])
        ns = len(pts)

        t0 = pts[0] - pts[min(ns - 1, 3)]
        t0 /= max(1e-6, float(np.hypot(t0[0], t0[1])))
        t1 = pts[-1] - pts[max(0, ns - 4)]
        t1 /= max(1e-6, float(np.hypot(t1[0], t1[1])))
        ext_pre = np.array([pts[0] + t0 * k for k in range(n_ext, 0, -1)], dtype=np.float64)
        ext_post = np.array([pts[-1] + t1 * k for k in range(1, n_ext + 1)], dtype=np.float64)
        pts_ext = np.vstack([ext_pre, pts, ext_post])
        s_ext = np.concatenate([
            np.arange(-n_ext, 0, dtype=np.float64),
            s,
            s[-1] + np.arange(1, n_ext + 1, dtype=np.float64),
        ])
        h_ext = _sample_hm_asl(hm_asl, pts_ext[:, 0], pts_ext[:, 1])
        n_tot = len(h_ext)
        lmax = np.array([h_ext[max(0, k - hw) : k + 1].max() for k in range(n_tot)], dtype=np.float64)
        rmax = np.array([h_ext[k : min(n_tot, k + hw + 1)].max() for k in range(n_tot)], dtype=np.float64)
        sag = np.minimum(lmax, rmax) - h_ext

        active = sag >= 0.15
        i = 0
        while i < n_tot:
            if not active[i]:
                i += 1
                continue
            j = i
            while j + 1 < n_tot and active[j + 1]:
                j += 1
            orig_i0 = max(i, n_ext)
            orig_i1 = min(j, n_ext + ns - 1)
            if orig_i1 >= orig_i0 and float(sag[orig_i0 : orig_i1 + 1].max()) >= sag_thresh:
                a0 = max(0, i - 1) if i <= n_ext + 3 else max(n_ext, i - 1)
                a1 = min(n_tot - 1, j + 1) if j >= n_ext + ns - 4 else min(n_ext + ns - 1, j + 1)
                ix_w = np.clip(np.round((pts_ext[orig_i0 : orig_i1 + 1, 0] + HALF_EXTENT_M) / CELL_SIZE_M).astype(int), 0, GRID_RES - 1)
                iz_w = np.clip(np.round((pts_ext[orig_i0 : orig_i1 + 1, 1] + HALF_EXTENT_M) / CELL_SIZE_M).astype(int), 0, GRID_RES - 1)
                if float(np.mean(water_05[iz_w, ix_w])) <= 0.15:
                    h0, h1 = float(h_ext[a0]), float(h_ext[a1])
                    s0, s1 = float(s_ext[a0]), float(s_ext[a1])
                    seg_pts = pts_ext[orig_i0 : orig_i1 + 1]
                    seg_s = s_ext[orig_i0 : orig_i1 + 1]
                    pad_m = half_w_core + feather + 1.0
                    minx, maxx = float(seg_pts[:, 0].min()) - pad_m, float(seg_pts[:, 0].max()) + pad_m
                    minz, maxz = float(seg_pts[:, 1].min()) - pad_m, float(seg_pts[:, 1].max()) + pad_m
                    cx0 = max(1, int(math.floor((minx + HALF_EXTENT_M) / CELL_SIZE_M)))
                    cx1 = min(GRID_RES - 2, int(math.ceil((maxx + HALF_EXTENT_M) / CELL_SIZE_M)))
                    cz0 = max(1, int(math.floor((minz + HALF_EXTENT_M) / CELL_SIZE_M)))
                    cz1 = min(GRID_RES - 2, int(math.ceil((maxz + HALF_EXTENT_M) / CELL_SIZE_M)))
                    if cx1 >= cx0 and cz1 >= cz0:
                        gx = -HALF_EXTENT_M + np.arange(cx0, cx1 + 1, dtype=np.float64) * CELL_SIZE_M
                        gz = -HALF_EXTENT_M + np.arange(cz0, cz1 + 1, dtype=np.float64) * CELL_SIZE_M
                        gxx, gzz = np.meshgrid(gx, gz)
                        best_d2 = np.full(gxx.shape, 1e12, dtype=np.float64)
                        best_s = np.zeros(gxx.shape, dtype=np.float64)
                        for k in range(len(seg_pts) - 1):
                            ax, az = float(seg_pts[k, 0]), float(seg_pts[k, 1])
                            bx, bz = float(seg_pts[k + 1, 0]), float(seg_pts[k + 1, 1])
                            dx, dz = bx - ax, bz - az
                            l2 = dx * dx + dz * dz
                            if l2 < 1e-8:
                                continue
                            t = np.clip(((gxx - ax) * dx + (gzz - az) * dz) / l2, 0.0, 1.0)
                            d2 = (gxx - (ax + t * dx)) ** 2 + (gzz - (az + t * dz)) ** 2
                            better = d2 < best_d2
                            best_d2[better] = d2[better]
                            best_s[better] = seg_s[k] + t[better] * (seg_s[k + 1] - seg_s[k])
                        dist = np.sqrt(best_d2)
                        tot_w = half_w_core + feather
                        in_w = (dist < tot_w) & (~water_05[cz0 : cz1 + 1, cx0 : cx1 + 1])
                        if np.any(in_w):
                            u = np.clip((dist - half_w_core) / feather, 0.0, 1.0)
                            w_lat = 1.0 - u * u * (3.0 - 2.0 * u)
                            ts = np.clip((best_s - s0) / max(1e-6, s1 - s0), 0.0, 1.0)
                            h_chord = h0 + ts * (h1 - h0)
                            sub = hm_asl[cz0 : cz1 + 1, cx0 : cx1 + 1]
                            h_blend = sub * (1.0 - w_lat) + h_chord * w_lat
                            raise_m = in_w & (h_blend > sub + 0.01)
                            if np.any(raise_m):
                                sub[raise_m] = h_blend[raise_m].astype(np.float32)
                                n_fills += 1
            i = j + 1
    return n_fills


def _pit_4dir(arr: np.ndarray, r: int, mode: str = "min") -> np.ndarray:
    sz = 2 * r + 1
    n = maximum_filter1d(arr, size=sz, axis=0, origin=-r)
    s = maximum_filter1d(arr, size=sz, axis=0, origin=r)
    w = maximum_filter1d(arr, size=sz, axis=1, origin=-r)
    e = maximum_filter1d(arr, size=sz, axis=1, origin=r)
    ns, we = np.minimum(n, s), np.minimum(w, e)
    return (np.minimum(ns, we) if mode == "min" else np.maximum(ns, we)) - arr


def _pit_8dir_max(arr: np.ndarray, radii: tuple[int, ...] = (4, 8, 12)) -> np.ndarray:
    h, w = arr.shape
    max_r = max(radii)
    dirs = ((-1, 0), (1, 0), (0, -1), (0, 1), (-1, -1), (-1, 1), (1, -1), (1, 1))
    dir_max = [np.full_like(arr, -1e9) for _ in dirs]
    best = np.full_like(arr, -1e9)
    for k in range(1, max_r + 1):
        for di, (dr, dc) in enumerate(dirs):
            r0_dst = max(0, -k * dr)
            r1_dst = h - max(0, k * dr)
            c0_dst = max(0, -k * dc)
            c1_dst = w - max(0, k * dc)
            r0_src = r0_dst + k * dr
            r1_src = r1_dst + k * dr
            c0_src = c0_dst + k * dc
            c1_src = c1_dst + k * dc
            if r1_dst > r0_dst and c1_dst > c0_dst:
                dir_max[di][r0_dst:r1_dst, c0_dst:c1_dst] = np.maximum(
                    dir_max[di][r0_dst:r1_dst, c0_dst:c1_dst],
                    arr[r0_src:r1_src, c0_src:c1_src],
                )
        if k in radii:
            ring_min = dir_max[0]
            for di in range(1, 8):
                ring_min = np.minimum(ring_min, dir_max[di])
            best = np.maximum(best, ring_min - arr)
    return best


def _compute_water_masks(
    dem_asl: np.ndarray,
    base_elev: float,
    wms_masks: dict[str, np.ndarray] | None,
    tlm_gdb: Path | None,
    out_dir: Path | None,
    center_e: float,
    center_n: float,
    res: int,
    elev_cap_wms: float = 25.0,
) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """
    Single shared water authority at grid resolution `res`:
      1. wms_tlm_color cyan extraction (elev < base_elev + elev_cap_wms)
      2. TLM_BODENBEDECKUNG OBJEKTART in {5, 10} (Fliessgewaesser / Stehendes Gewaesser)
      3. TLM_FLIESSGEWAESSER VERLAUF==100 open stream corridors (OBJ != 0 bed <= 2.3m)
    Returns (water_mask, open_stream_bed_mask, open_stream_dist_m).
    """
    import pyogrio.raw
    import shapely
    import shapely.affinity
    import shapely.wkb

    px_m = ARENA_SIZE_M / float(res - 1)
    water_mask = np.zeros((res, res), dtype=bool)
    elev_rel = dem_asl - base_elev

    if wms_masks and "tlm_color" in wms_masks:
        c_rgb = wms_masks["tlm_color"][..., :3].astype(np.int16)
        cyan = (c_rgb[..., 2] - c_rgb[..., 0] > 55) & (c_rgb[..., 2] > 200) & (c_rgb[..., 1] > 170) & (c_rgb[..., 0] < 180)
        w_src = binary_closing(cyan, structure=np.ones((9, 9)))
        if w_src.shape[0] != res:
            s_idx = np.arange(res, dtype=np.float64) * ((w_src.shape[0] - 1) / float(res - 1))
            rr, cc = np.meshgrid(s_idx, s_idx, indexing="ij")
            w_wms = map_coordinates(w_src.astype(np.uint8), [rr, cc], order=0, mode="nearest") > 0
        else:
            w_wms = w_src
        water_mask |= w_wms & (elev_rel < elev_cap_wms)
    elif tlm_gdb is None and out_dir is not None and (out_dir / "terrain_surface_mask.png").exists():
        sm = imagecodecs.png_decode((out_dir / "terrain_surface_mask.png").read_bytes())
        w_sm = sm[..., 3] > 80
        s_idx = np.arange(res, dtype=np.float64) * ((sm.shape[0] - 1) / float(res - 1))
        rr, cc = np.meshgrid(s_idx, s_idx, indexing="ij")
        water_mask |= map_coordinates(w_sm.astype(np.uint8), [rr, cc], order=0, mode="nearest") > 0

    open_stream_bed = np.zeros((res, res), dtype=bool)
    open_stream_dist_m = np.full((res, res), 1e6, dtype=np.float32)

    if tlm_gdb is not None and tlm_gdb.exists():
        bbox = (center_e - HALF_EXTENT_M - 80.0, center_n - HALF_EXTENT_M - 80.0, center_e + HALF_EXTENT_M + 80.0, center_n + HALF_EXTENT_M + 80.0)
        _, _, bb_g, bb_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_BODENBEDECKUNG", bbox=bbox, columns=["OBJEKTART"])
        bb_arr = np.zeros((res, res), dtype=np.float32)
        _rasterize_polygons_into(
            bb_g, bb_f[0], bb_arr, center_e, center_n, HALF_EXTENT_M, res, px_m,
            {5: 1.0, 10: 1.0}, mode="max",
        )
        water_mask |= (bb_arr > 0.5)

        _, _, fg_g, fg_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_FLIESSGEWAESSER", bbox=bbox, columns=["OBJEKTART", "VERLAUF", "NAME"])
        canal_lines = []
        for g_bytes, obj_raw, ver_raw, nm_raw in zip(fg_g, fg_f[0], fg_f[1], fg_f[2]):
            if int(ver_raw) == 100 and int(obj_raw) != 0 and bool(nm_raw and str(nm_raw).strip()):
                gm = shapely.affinity.affine_transform(
                    shapely.force_2d(shapely.wkb.loads(g_bytes)),
                    [1.0, 0.0, 0.0, -1.0, -center_e, center_n],
                )
                for p in (list(gm.geoms) if hasattr(gm, "geoms") else [gm]):
                    if isinstance(p, shapely.LineString):
                        canal_lines.append(p)
        if canal_lines:
            stream_px = _rasterize_trench_lines(canal_lines, res, px_m, HALF_EXTENT_M)
            open_stream_dist_m = (distance_transform_edt(~stream_px) * px_m).astype(np.float32)
            open_stream_bed = open_stream_dist_m <= 2.3
            water_mask |= open_stream_bed

    return water_mask, open_stream_bed, open_stream_dist_m


def fill_bare_earth_trenches(
    hm_asl: np.ndarray,
    cache_dir: Path,
    out_dir: Path,
    center_e: float,
    center_n: float,
    base_elev: float,
    wms_masks: dict[str, np.ndarray] | None = None,
) -> tuple[np.ndarray, np.ndarray]:
    """
    Fill artificial bare-earth DEM trenches (stripped rail/road culverts, STUFE < 0 underpasses,
    and sheer basement lightwells) while keeping Valere, Tourbillon, Clavau, Rhone, La Borgne,
    open La Sionne (ver=100), A9 medians, and +-1536m borders untouched.
    """
    import pyogrio.raw
    import shapely
    import shapely.affinity
    import shapely.wkb

    t0 = time.perf_counter()
    hm_orig = hm_asl.copy()
    hm_filled = hm_asl.copy()

    tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
    if not tlm_gdb.exists():
        zip_path = cache_dir / "swisstlm3d_2026-02_2056_5728.gdb.zip"
        if zip_path.exists():
            with zipfile.ZipFile(zip_path, "r") as zf:
                zf.extractall(cache_dir)
    if not tlm_gdb.exists():
        raise RuntimeError(f"swissTLM3D GDB missing at {tlm_gdb}; run cache setup first.")

    # 1. Unified flowing water mask (wms_tlm_color cyan + TLM_BODENBEDECKUNG + TLM_FLIESSGEWAESSER VERLAUF==100)
    water_05, open_stream_bed_05, open_stream_dist_05 = _compute_water_masks(
        hm_orig, base_elev, wms_masks, tlm_gdb, out_dir, center_e, center_n, GRID_RES
    )
    wide_water_05 = water_05 & (~open_stream_bed_05)
    water_1m = water_05[::2, ::2]

    # 2. Read swissTLM3D layers
    bbox = (center_e - HALF_EXTENT_M - 80.0, center_n - HALF_EXTENT_M - 80.0, center_e + HALF_EXTENT_M + 80.0, center_n + HALF_EXTENT_M + 80.0)

    def _to_xz(g_bytes):
        g = shapely.force_2d(shapely.wkb.loads(g_bytes))
        return shapely.affinity.affine_transform(g, [1.0, 0.0, 0.0, -1.0, -center_e, center_n])

    _, _, eb_g, eb_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_EISENBAHN", bbox=bbox, columns=["KUNSTBAUTE"])
    _, _, st_g, st_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_STRASSE", bbox=bbox, columns=["OBJEKTART", "KUNSTBAUTE", "STUFE"])
    _, _, fg_g, fg_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_FLIESSGEWAESSER", bbox=bbox, columns=["VERLAUF", "NAME"])

    stream_open_lines = []
    for g, v, nm in zip(fg_g, fg_f[0], fg_f[1]):
        if int(v) == 100 and bool(nm and str(nm).strip()):
            gm = _to_xz(g)
            for p in (list(gm.geoms) if hasattr(gm, "geoms") else [gm]):
                if isinstance(p, shapely.LineString):
                    stream_open_lines.append(p)
    res_1m = (GRID_RES + 1) // 2  # 3073 @ 1.0 m/px
    m_open_stream_1m = (open_stream_dist_05[::2, ::2] <= 10.0) | (
        distance_transform_edt(~_rasterize_trench_lines(stream_open_lines, res_1m, 1.0, HALF_EXTENT_M)) <= 10.0
    )
    stream_open_buf_4m = shapely.ops.unary_union([s.buffer(4.0) for s in stream_open_lines]) if stream_open_lines else None

    # Pass 1: Longitudinal chord fill along non-tunnel rail corridors and dry non-water KUNSTBAUTE=200 road culverts
    rail_lines = []
    for g, kun in zip(eb_g, eb_f[0]):
        if int(kun) == 1000:
            continue
        gm = _to_xz(g)
        for p in (list(gm.geoms) if hasattr(gm, "geoms") else [gm]):
            if isinstance(p, shapely.LineString) and p.length >= 1.0:
                rail_lines.append(p)
    rail_merged = _snap_and_merge_lines(rail_lines, tol=0.25)
    n_rail = _fill_polyline_sags(hm_filled, rail_merged, water_05, sag_thresh=1.1, half_w_core=7.5, feather=5.0, win=105, ext_m=30.0)

    road_k200 = []
    road_k200_urban_canal = []
    stf_neg = []
    a9_lines = []
    urban_canal_objs = {8, 20, 9, 10, 11, 12}
    for g, obj, kun, stf in zip(st_g, st_f[0], st_f[1], st_f[2]):
        gm = _to_xz(g)
        for p in (list(gm.geoms) if hasattr(gm, "geoms") else [gm]):
            if not isinstance(p, shapely.LineString):
                continue
            if int(kun) == 200 and p.length <= 28.0:
                c = np.asarray(p.coords, dtype=np.float64)
                is_dry_culvert = (stream_open_buf_4m is None) or (not stream_open_buf_4m.intersects(p))
                max_rel_h = float(np.max(_sample_hm_asl(hm_filled, c[:, 0], c[:, 1]) - base_elev))
                if is_dry_culvert and max_rel_h < 120.0:
                    road_k200.append(p)
                elif (not is_dry_culvert) and int(obj) in urban_canal_objs and max_rel_h < 60.0:
                    road_k200_urban_canal.append(p)
            if int(stf) < 0 and int(kun) != 1000:
                stf_neg.append(p)
            if int(obj) == 2 and int(stf) >= 0:
                a9_lines.append(p)
    n_k200 = _fill_polyline_sags(hm_filled, road_k200, water_05, sag_thresh=1.2, half_w_core=5.0, feather=3.5, win=95, ext_m=25.0)
    if road_k200_urban_canal:
        n_k200 += _fill_polyline_sags(
            hm_filled, road_k200_urban_canal, wide_water_05, sag_thresh=0.45, half_w_core=4.5, feather=2.5, win=65, ext_m=18.0
        )

    def _solve_laplace_mask(m1: np.ndarray) -> int:
        s_u = np.arange(GRID_RES, dtype=np.float64) * 0.5
        r_u, c_u = np.meshgrid(s_u, s_u, indexing="ij")
        m05 = (map_coordinates(m1.astype(np.uint8), [r_u, c_u], order=0, mode="nearest") > 0) & (~water_05)
        m05[0, :] = False
        m05[-1, :] = False
        m05[:, 0] = False
        m05[:, -1] = False
        if not np.any(m05):
            return 0
        _, idx = distance_transform_edt(m05, return_indices=True)
        hm_filled[m05] = hm_filled[idx[0][m05], idx[1][m05]]
        comp_lbl, n_c = label(m05)
        slices = find_objects(comp_lbl)
        omega = 1.85
        for cid, sl in enumerate(slices, 1):
            if sl is None:
                continue
            r0, r1 = max(1, sl[0].start - 1), min(GRID_RES - 1, sl[0].stop + 1)
            c0, c1 = max(1, sl[1].start - 1), min(GRID_RES - 1, sl[1].stop + 1)
            sub = hm_filled[r0 - 1 : r1 + 1, c0 - 1 : c1 + 1]
            orig_sub = hm_orig[r0 - 1 : r1 + 1, c0 - 1 : c1 + 1]
            msub = comp_lbl[r0 - 1 : r1 + 1, c0 - 1 : c1 + 1] == cid
            rr, cc_i = np.ogrid[0 : sub.shape[0], 0 : sub.shape[1]]
            par = (rr + cc_i) & 1
            m_red = msub[1:-1, 1:-1] & (par[1:-1, 1:-1] == 0)
            m_blk = msub[1:-1, 1:-1] & (par[1:-1, 1:-1] == 1)
            for _ in range(240):
                avg_r = 0.25 * (sub[:-2, 1:-1] + sub[2:, 1:-1] + sub[1:-1, :-2] + sub[1:-1, 2:])
                upd_r = np.maximum(orig_sub[1:-1, 1:-1], sub[1:-1, 1:-1] + omega * (avg_r - sub[1:-1, 1:-1]))
                sub[1:-1, 1:-1][m_red] = upd_r[m_red]
                avg_b = 0.25 * (sub[:-2, 1:-1] + sub[2:, 1:-1] + sub[1:-1, :-2] + sub[1:-1, 2:])
                upd_b = np.maximum(orig_sub[1:-1, 1:-1], sub[1:-1, 1:-1] + omega * (avg_b - sub[1:-1, 1:-1]))
                sub[1:-1, 1:-1][m_blk] = upd_b[m_blk]
        return n_c

    # Pass 2a: Bounded harmonic Laplace inpainting for STUFE < 0 underpasses
    hm1 = hm_filled[::2, ::2]
    trough24 = _pit_4dir(hm1, 24, mode="max")
    dist_stf = distance_transform_edt(~_rasterize_trench_lines(stf_neg, res_1m, 1.0, HALF_EXTENT_M))
    under_cand = (dist_stf <= 55.0) & (trough24 >= 0.65)
    under_seed = (dist_stf <= 18.0) & (trough24 >= 1.2) & (~water_1m)
    ulbl, _ = label(under_cand)
    u_keep = np.isin(ulbl, np.unique(ulbl[under_seed & (ulbl > 0)]))
    under_roi = binary_dilation(u_keep, iterations=2)
    n_under_comp = _solve_laplace_mask(under_roi)

    # Pass 2b: Unified 8-dir enclosed vertical shaft & lightwell detection across all elevations
    hm1_post = hm_filled[::2, ::2]
    pit4_15 = _pit_4dir(hm1_post, 15, mode="min")
    min_8dir = _pit_8dir_max(hm1_post, radii=(4, 8, 12))
    gy1, gx1 = np.gradient(hm1_post, 1.0)
    slope1 = np.hypot(gx1, gy1)
    a9_excl = distance_transform_edt(~_rasterize_trench_lines(a9_lines, res_1m, 1.0, HALF_EXTENT_M)) <= 25.0
    lw_cand = ((min_8dir >= 1.2) | (pit4_15 >= 1.2)) & (~water_1m) & (~m_open_stream_1m) & (~a9_excl)
    lw_seed_deep = lw_cand & (min_8dir >= 5.0)
    lw_seed_lw = lw_cand & (pit4_15 >= 2.2) & (slope1 >= 1.0)
    llbl, _ = label(lw_cand)
    lsz = np.bincount(llbl.ravel())
    deep_lbls = {int(l) for l in np.unique(llbl[lw_seed_deep & (llbl > 0)]) if 1 <= lsz[l] <= 600}
    lw_lbls = {int(l) for l in np.unique(llbl[lw_seed_lw & (llbl > 0)]) if 6 <= lsz[l] <= 600}
    lw_keep = np.isin(llbl, sorted(deep_lbls | lw_lbls))
    iso_lw = binary_dilation(lw_keep, iterations=2) & (~water_1m) & (~m_open_stream_1m)
    n_lw_comp = _solve_laplace_mask(iso_lw)
    n_comp = n_under_comp + n_lw_comp

    fill_mask_05 = (hm_filled - hm_orig) > 0.25
    fill_mask_2048 = (fill_mask_05[:-1, :-1].reshape(2048, 3, 2048, 3).max(axis=(1, 3)).astype(np.uint8) * 255)
    mask_cache_path = cache_dir / "trench_fill_mask_2048.png"
    mask_cache_path.write_bytes(imagecodecs.png_encode(fill_mask_2048, level=6))

    filled_px = int(fill_mask_05.sum())
    max_fill = float((hm_filled - hm_orig).max())
    print(
        f"[Sion TrenchFill] rail_chords={n_rail}, road_k200_chords={n_k200}, laplace_comps={n_comp}, "
        f"filled_cells(>0.25m)={filled_px:,}, max_raise={max_fill:.2f}m in {time.perf_counter() - t0:.2f}s "
        f"(mask -> {mask_cache_path})"
    )
    return hm_filled.astype(np.float32), fill_mask_05


def condition_urban_plazas_and_roads(
    hm_asl: np.ndarray,
    cache_dir: Path,
    out_dir: Path,
    center_e: float,
    center_n: float,
    wms_masks: dict[str, np.ndarray] | None = None,
) -> np.ndarray:
    """
    Systemically condition bare-earth DEM across urban plazas/parking aprons and paved surface roads:
      Pass A: 6-step IRLS tilted planes on SwissTLM3D TLM_VERKEHRSAREAL (OBJEKTART in {5,8,10}) +
              TLM_VERKEHRSBAUTE_PLY (OBJEKTART==4) polygons >= 250 m2, feathered 6m with outer-slope,
              jump, and 1m TLM_GEBAEUDE_FOOTPRINT threshold guards.
      Pass B: Snapped (0.25m) 1.5m-resampled graph over paved surface TLM_STRASSE segments with
              35th-pct cross-track sampling, 160-step bi-Laplacian-damped longitudinal solve, and
              class-prioritized carriageway blending (hw + sw*0.5, 4.5m feather) with steep-wall,
              side-cut, and 1m building guards.
    """
    import pyogrio.raw
    import shapely
    import shapely.wkb

    t0 = time.perf_counter()
    tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
    if not tlm_gdb.exists():
        zip_path = cache_dir / "swisstlm3d_2026-02_2056_5728.gdb.zip"
        if zip_path.exists():
            with zipfile.ZipFile(zip_path, "r") as zf:
                zf.extractall(cache_dir)
    if not tlm_gdb.exists():
        raise RuntimeError(f"swissTLM3D GDB missing at {tlm_gdb}; run cache setup first.")

    hm_orig = hm_asl.astype(np.float64, copy=True)
    hm = hm_orig.copy()
    gy0, gx0 = np.gradient(hm_orig, CELL_SIZE_M)
    slope0 = np.hypot(gx0, gy0)

    e_min = center_e - HALF_EXTENT_M
    n_max = center_n + HALF_EXTENT_M
    grid_e = e_min + np.arange(GRID_RES, dtype=np.float64) * CELL_SIZE_M
    grid_n = n_max - np.arange(GRID_RES, dtype=np.float64) * CELL_SIZE_M

    # 1. Flowing water mask (shared _compute_water_masks authority)
    base_elev_est = round(float(np.percentile(hm_orig, 5.0)), 2)
    water_05, open_stream_bed_05, _ = _compute_water_masks(
        hm_orig.astype(np.float32), base_elev_est, wms_masks, tlm_gdb, out_dir, center_e, center_n, GRID_RES
    )
    wide_water_05 = water_05 & (~open_stream_bed_05)

    # 2. Building footprint mask & 1m threshold distance field
    bbox = (e_min - 30.0, center_n - HALF_EXTENT_M - 30.0, center_e + HALF_EXTENT_M + 30.0, n_max + 30.0)
    _, _, gf_g, _ = pyogrio.raw.read(str(tlm_gdb), layer="TLM_GEBAEUDE_FOOTPRINT", bbox=bbox, columns=[])
    bldg_05 = np.zeros((GRID_RES, GRID_RES), dtype=bool)
    for g_bytes in gf_g:
        geom = shapely.force_2d(shapely.wkb.loads(g_bytes))
        for p in (list(geom.geoms) if hasattr(geom, "geoms") else [geom]):
            if p.is_empty:
                continue
            bx0, by0, bx1, by1 = p.bounds
            ix0 = max(0, int(math.floor((bx0 - e_min) / CELL_SIZE_M)))
            ix1 = min(GRID_RES - 1, int(math.ceil((bx1 - e_min) / CELL_SIZE_M)))
            iz0 = max(0, int(math.floor((n_max - by1) / CELL_SIZE_M)))
            iz1 = min(GRID_RES - 1, int(math.ceil((n_max - by0) / CELL_SIZE_M)))
            if ix1 < ix0 or iz1 < iz0:
                continue
            ge, gn = np.meshgrid(grid_e[ix0 : ix1 + 1], grid_n[iz0 : iz1 + 1])
            bldg_05[iz0 : iz1 + 1, ix0 : ix1 + 1] |= shapely.contains_xy(p, ge.ravel(), gn.ravel()).reshape(ge.shape)
    bldg_dist_05 = distance_transform_edt(~bldg_05) * CELL_SIZE_M

    # ------------------------------------------------------------------
    # Pass A: Urban Plazas & Parking Aprons (6-step IRLS tilted planes)
    # ------------------------------------------------------------------
    import pyogrio
    avail_layers = {str(row[0]) for row in pyogrio.list_layers(str(tlm_gdb))}
    plaza_polys = []
    if "TLM_VERKEHRSAREAL" in avail_layers:
        m_vk, _, vk_g, vk_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_VERKEHRSAREAL", bbox=bbox, columns=["OBJEKTART"])
        vk_obj = vk_f[list(m_vk["fields"]).index("OBJEKTART")]
        for g_bytes, raw_obj in zip(vk_g, vk_obj):
            if g_bytes is None or raw_obj is None:
                continue
            if int(raw_obj) in {5, 8, 10}:
                geom = shapely.force_2d(shapely.wkb.loads(g_bytes))
                if geom is None or geom.is_empty:
                    continue
                for p in (list(geom.geoms) if hasattr(geom, "geoms") else [geom]):
                    if p is not None and not p.is_empty and p.area >= 250.0:
                        plaza_polys.append(p)
    if "TLM_VERKEHRSBAUTE_PLY" in avail_layers:
        m_vkb, _, vkb_g, vkb_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_VERKEHRSBAUTE_PLY", bbox=bbox, columns=["OBJEKTART"])
        vkb_obj = vkb_f[list(m_vkb["fields"]).index("OBJEKTART")]
        for g_bytes, raw_obj in zip(vkb_g, vkb_obj):
            if g_bytes is None or raw_obj is None:
                continue
            if int(raw_obj) == 4:
                geom = shapely.force_2d(shapely.wkb.loads(g_bytes))
                if geom is None or geom.is_empty:
                    continue
                for p in (list(geom.geoms) if hasattr(geom, "geoms") else [geom]):
                    if p is not None and not p.is_empty and p.area >= 250.0:
                        plaza_polys.append(p)

    plaza_core_05 = np.zeros((GRID_RES, GRID_RES), dtype=bool)
    n_plaza_fit = 0
    plaza_feather_m = 6.0

    for p in plaza_polys:
        bx0, by0, bx1, by1 = p.bounds
        pad = plaza_feather_m + 1.0
        ix0 = max(1, int(math.floor((bx0 - pad - e_min) / CELL_SIZE_M)))
        ix1 = min(GRID_RES - 2, int(math.ceil((bx1 + pad - e_min) / CELL_SIZE_M)))
        iz0 = max(1, int(math.floor((n_max - (by1 + pad)) / CELL_SIZE_M)))
        iz1 = min(GRID_RES - 2, int(math.ceil((n_max - (by0 - pad)) / CELL_SIZE_M)))
        if ix1 < ix0 or iz1 < iz0:
            continue

        ge, gn = np.meshgrid(grid_e[ix0 : ix1 + 1], grid_n[iz0 : iz1 + 1])
        poly_in = shapely.contains_xy(p, ge.ravel(), gn.ravel()).reshape(ge.shape)
        w_sub = water_05[iz0 : iz1 + 1, ix0 : ix1 + 1]
        bd_sub = bldg_dist_05[iz0 : iz1 + 1, ix0 : ix1 + 1]
        fit_m = poly_in & (~w_sub) & (bd_sub > 1.0)
        if int(fit_m.sum()) < 200:
            continue

        hm_sub = hm[iz0 : iz1 + 1, ix0 : ix1 + 1]
        fe = ge[fit_m]
        fn = gn[fit_m]
        fz = hm_sub[fit_m]
        e_bar = float(fe.mean())
        n_bar = float(fn.mean())
        dx = fe - e_bar
        dn = fn - n_bar
        A = np.column_stack([dx, dn, np.ones_like(dx)])

        # 6-step IRLS tilted plane fit with asymmetric residual band [-0.28, +0.16]m
        wts = np.ones(len(fz), dtype=np.float64)
        coef = np.zeros(3, dtype=np.float64)
        for _ in range(6):
            sw = np.sqrt(wts)
            coef, _, _, _ = np.linalg.lstsq(A * sw[:, None], fz * sw, rcond=None)
            res = fz - (A @ coef)
            in_band = (res >= -0.28) & (res <= 0.16)
            wts = np.where(
                in_band,
                1.0 / (1.0 + (res / 0.08) ** 2),
                0.015 / (1.0 + (res / 0.12) ** 2),
            )

        res = fz - (A @ coef)
        inlier = (res >= -0.28) & (res <= 0.16)
        inlier_frac = float(inlier.mean())
        slope_plane = math.hypot(float(coef[0]), float(coef[1]))
        if slope_plane > 0.08 or inlier_frac < 0.35:
            continue
        rms_in = float(np.sqrt(np.mean(res[inlier] ** 2)))
        if rms_in > 0.18:
            continue

        # Final unweighted OLS refit on inliers to lock exact plane
        coef, _, _, _ = np.linalg.lstsq(A[inlier], fz[inlier], rcond=None)
        if math.hypot(float(coef[0]), float(coef[1])) > 0.08:
            continue

        z_plane = coef[0] * (ge - e_bar) + coef[1] * (gn - n_bar) + coef[2]
        dist_out = distance_transform_edt(~poly_in) * CELL_SIZE_M
        u = np.clip(dist_out / plaza_feather_m, 0.0, 1.0)
        w = 1.0 - u * u * (3.0 - 2.0 * u)

        # Outer slope & jump guards outside the polygon
        outer = dist_out > 0.0
        s0_sub = slope0[iz0 : iz1 + 1, ix0 : ix1 + 1]
        jump = np.abs(z_plane - hm_sub)
        w = np.where(outer, w * np.clip((0.35 - s0_sub) / 0.20, 0.0, 1.0) * np.clip((0.85 - jump) / 0.55, 0.0, 1.0), w)
        w[w_sub] = 0.0
        w[bldg_05[iz0 : iz1 + 1, ix0 : ix1 + 1]] = 0.0

        delta = w * (z_plane - hm_sub)
        # Soft building-threshold guard: preserve building plinths without creating a 0.20m step-trench
        near_b = (bd_sub <= 0.65) & (~bldg_05[iz0 : iz1 + 1, ix0 : ix1 + 1])
        if np.any(near_b):
            hm_orig_sub = hm_orig[iz0 : iz1 + 1, ix0 : ix1 + 1]
            tot_d = (hm_sub + delta) - hm_orig_sub
            clamped_d = np.clip(tot_d, -0.45, 0.45)
            delta = np.where(near_b, (hm_orig_sub + clamped_d) - hm_sub, delta)

        hm[iz0 : iz1 + 1, ix0 : ix1 + 1] = hm_sub + delta
        plaza_core_05[iz0 : iz1 + 1, ix0 : ix1 + 1] |= fit_m
        n_plaza_fit += 1

    # ------------------------------------------------------------------
    # Pass B: Paved Surface Roads (snapped graph + bi-Laplacian solve)
    # ------------------------------------------------------------------
    road_specs = {
        2: (5.5, 0.0),
        0: (4.6, 0.0),
        1: (4.6, 0.0),
        6: (4.2, 0.0),
        8: (5.0, 1.65),
        20: (4.0, 1.45),
        9: (3.0, 1.25),
        10: (2.2, 0.90),
        11: (1.6, 0.0),
        12: (5.2, 1.40),
        4: (1.8, 0.0),
        15: (1.5, 0.0),
        16: (1.2, 0.0),
    }
    excl_kun = {200, 450, 900, 1000, 1100, 1200}

    # Urban settlement mask & vineyard exclusion so paved climbing lanes (obj 15/16) bench Old Town
    # (Rue des Chateaux / Place de la Majorie) without disturbing Clavau dry-stone footpaths.
    _, _, sn_g, sn_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_SIEDLUNGSNAME", bbox=bbox, columns=["OBJEKTART"])
    sied_polys = [
        p
        for g_b, o_r in zip(sn_g, sn_f[0])
        if int(o_r) in {2, 3}
        for p in (lambda gm: list(gm.geoms) if hasattr(gm, "geoms") else [gm])(shapely.force_2d(shapely.wkb.loads(g_b)))
        if not p.is_empty
    ]
    _, _, na_g_b, na_f_b = pyogrio.raw.read(str(tlm_gdb), layer="TLM_NUTZUNGSAREAL", bbox=bbox, columns=["OBJEKTART"])
    reben_polys = [
        p
        for g_b, o_r in zip(na_g_b, na_f_b[0])
        if int(o_r) == 17
        for p in (lambda gm: list(gm.geoms) if hasattr(gm, "geoms") else [gm])(shapely.force_2d(shapely.wkb.loads(g_b)))
        if not p.is_empty
    ]
    sied_tree = shapely.STRtree(sied_polys) if sied_polys else None
    reben_tree = shapely.STRtree(reben_polys) if reben_polys else None

    m_st, _, st_g, st_f = pyogrio.raw.read(
        str(tlm_gdb), layer="TLM_STRASSE", bbox=bbox, columns=["OBJEKTART", "KUNSTBAUTE", "BELAGSART", "STUFE"]
    )
    st_idx = {str(name): i for i, name in enumerate(m_st["fields"])}
    st_obj = st_f[st_idx["OBJEKTART"]]
    st_kun = st_f[st_idx["KUNSTBAUTE"]]
    st_bel = st_f[st_idx["BELAGSART"]]
    st_stf = st_f[st_idx["STUFE"]]

    def _snap_key(x_m: float, z_m: float) -> tuple[int, int]:
        return (int(round(x_m * 4.0)), int(round(z_m * 4.0)))

    excl_anchor_keys: set[tuple[int, int]] = set()
    raw_road_segs: list[tuple[np.ndarray, float, float, int, bool]] = []
    urban_canal_bridge_objs = {8, 20, 9, 10, 11, 12}

    for g_bytes, o_raw, k_raw, b_raw, s_raw in zip(st_g, st_obj, st_kun, st_bel, st_stf):
        obj = int(o_raw)
        kun = int(k_raw)
        bel = int(b_raw)
        stf = int(s_raw)
        geom = shapely.force_2d(shapely.wkb.loads(g_bytes))
        parts = list(geom.geoms) if hasattr(geom, "geoms") else [geom]
        is_excl = (kun in excl_kun) or (stf != 0)
        for ls in parts:
            if not isinstance(ls, shapely.LineString):
                continue
            coords = np.asarray(ls.coords, dtype=np.float64)
            if len(coords) < 2:
                continue
            xz = np.column_stack([coords[:, 0] - center_e, center_n - coords[:, 1]])
            # Allow short urban culverted canal crossings (kun==200 over narrow open_stream_bed, NOT wide rivers)
            # to participate in the roadbed grade solve so streets bridge continuously over La Sionne.
            is_urban_canal_bridge = False
            if kun == 200 and stf == 0 and obj in urban_canal_bridge_objs and ls.length <= 28.0:
                ix_chk = np.clip(np.round((xz[:, 0] + HALF_EXTENT_M) / CELL_SIZE_M).astype(np.int32), 0, GRID_RES - 1)
                iz_chk = np.clip(np.round((xz[:, 1] + HALF_EXTENT_M) / CELL_SIZE_M).astype(np.int32), 0, GRID_RES - 1)
                if not np.any(wide_water_05[iz_chk, ix_chk]):
                    is_urban_canal_bridge = True
                    is_excl = False
            if is_excl:
                excl_anchor_keys.add(_snap_key(float(xz[0, 0]), float(xz[0, 1])))
                excl_anchor_keys.add(_snap_key(float(xz[-1, 0]), float(xz[-1, 1])))
                continue
            if obj in {15, 16}:
                if bel != 100:
                    continue
                mid_lv = ls.interpolate(0.5, normalized=True)
                in_sied = bool(sied_tree is not None and any(sied_polys[int(si)].contains(mid_lv) for si in sied_tree.query(mid_lv)))
                in_reben = bool(reben_tree is not None and any(reben_polys[int(ri)].contains(mid_lv) for ri in reben_tree.query(mid_lv)))
                if not in_sied or in_reben:
                    continue
            elif not (bel == 100 or obj == 4 or is_urban_canal_bridge):
                continue
            spec = road_specs.get(obj)
            if spec is None:
                continue
            hw_m, sw_m = spec
            raw_road_segs.append((xz, hw_m, sw_m, obj, is_urban_canal_bridge))

    # Build 0.25m-snapped, 1.5m-resampled graph
    node_key_to_id: dict[tuple[int, int], int] = {}
    node_x: list[float] = []
    node_z: list[float] = []
    node_samples: list[list[float]] = []
    node_pinned: list[bool] = []
    seg_chains: list[tuple[list[int], float, float, int, bool]] = []

    def _get_or_add_node(x_m: float, z_m: float, snap: bool) -> int:
        if snap:
            key = _snap_key(x_m, z_m)
            nid = node_key_to_id.get(key)
            if nid is not None:
                return nid
            nid = len(node_x)
            node_key_to_id[key] = nid
            node_x.append(key[0] * 0.25)
            node_z.append(key[1] * 0.25)
            node_samples.append([])
            node_pinned.append(key in excl_anchor_keys)
            return nid
        nid = len(node_x)
        node_x.append(x_m)
        node_z.append(z_m)
        node_samples.append([])
        node_pinned.append(False)
        return nid

    hm_f32_post_a = hm.astype(np.float32)
    cross_offsets = np.linspace(-1.0, 1.0, 7, dtype=np.float64)

    for xz, hw_m, sw_m, _obj, is_canal_br in raw_road_segs:
        diffs = np.diff(xz, axis=0)
        lens = np.hypot(diffs[:, 0], diffs[:, 1])
        keep = np.concatenate([[True], lens > 1e-4])
        xz = xz[keep]
        if len(xz) < 2:
            continue
        diffs = np.diff(xz, axis=0)
        cum = np.concatenate([[0.0], np.cumsum(np.hypot(diffs[:, 0], diffs[:, 1]))])
        tot = float(cum[-1])
        if tot < 0.5:
            continue
        n_pts = max(2, int(round(tot / 1.5)) + 1)
        s_vals = np.linspace(0.0, tot, n_pts)
        px = np.interp(s_vals, cum, xz[:, 0])
        pz = np.interp(s_vals, cum, xz[:, 1])

        span = min(2.2, 0.45 * hw_m)
        h_end_a = float(_sample_hm_asl(hm_f32_post_a, np.array([px[0]]), np.array([pz[0]]))[0])
        h_end_b = float(_sample_hm_asl(hm_f32_post_a, np.array([px[-1]]), np.array([pz[-1]]))[0])
        chain: list[int] = []
        for k in range(n_pts):
            if is_canal_br and 0 < k < n_pts - 1:
                t_br = float(s_vals[k]) / max(1e-6, tot)
                h_rob = h_end_a + t_br * (h_end_b - h_end_a)
            else:
                k0 = max(0, k - 1)
                k1 = min(n_pts - 1, k + 1)
                tx = px[k1] - px[k0]
                tz = pz[k1] - pz[k0]
                tlen = math.hypot(tx, tz)
                if tlen > 1e-6:
                    nx, nz = -tz / tlen, tx / tlen
                else:
                    nx, nz = 0.0, 1.0
                sx = px[k] + cross_offsets * span * nx
                sz = pz[k] + cross_offsets * span * nz
                hs = _sample_hm_asl(hm_f32_post_a, sx, sz)
                cross_slope = abs(float(hs[-1] - hs[0])) / max(0.5, 2.0 * span)
                pct = 35.0 + 15.0 * float(np.clip((cross_slope - 0.06) / 0.10, 0.0, 1.0))
                h_rob = float(np.percentile(hs, pct))
            nid = _get_or_add_node(float(px[k]), float(pz[k]), snap=(k == 0 or k == n_pts - 1))
            node_samples[nid].append(h_rob)
            if not chain or chain[-1] != nid:
                chain.append(nid)
        if len(chain) >= 2:
            seg_chains.append((chain, hw_m, sw_m, _obj, is_canal_br))

    n_nodes = len(node_x)
    n_road_edges = 0
    if n_nodes > 0 and seg_chains:
        nx_arr = np.asarray(node_x, dtype=np.float64)
        nz_arr = np.asarray(node_z, dtype=np.float64)
        h0 = np.array([float(np.median(s)) for s in node_samples], dtype=np.float64)
        pinned = np.asarray(node_pinned, dtype=bool)

        # Pin arena borders, plaza cores, and wide rivers (allow urban culverted canal crossings to solve smoothly)
        pinned |= (np.abs(nx_arr) >= HALF_EXTENT_M - 6.0) | (np.abs(nz_arr) >= HALF_EXTENT_M - 6.0)
        ix_n = np.clip(np.round((nx_arr + HALF_EXTENT_M) / CELL_SIZE_M).astype(np.int32), 0, GRID_RES - 1)
        iz_n = np.clip(np.round((nz_arr + HALF_EXTENT_M) / CELL_SIZE_M).astype(np.int32), 0, GRID_RES - 1)
        pinned |= plaza_core_05[iz_n, ix_n] | wide_water_05[iz_n, ix_n]

        # Build undirected adjacency edge lists
        edge_u_list: list[int] = []
        edge_v_list: list[int] = []
        for chain, _, _, _, _ in seg_chains:
            for k in range(len(chain) - 1):
                u_id, v_id = chain[k], chain[k + 1]
                if u_id != v_id:
                    edge_u_list.append(u_id)
                    edge_v_list.append(v_id)
        eu = np.asarray(edge_u_list, dtype=np.int32)
        ev = np.asarray(edge_v_list, dtype=np.int32)
        n_road_edges = len(eu)
        deg = np.zeros(n_nodes, dtype=np.float64)
        np.add.at(deg, eu, 1.0)
        np.add.at(deg, ev, 1.0)
        inv_deg = np.where(deg > 0.0, 1.0 / np.maximum(deg, 1.0), 0.0)
        is_interior = deg >= 2.0

        # 160-step bi-Laplacian-damped longitudinal solve (alpha=0.008, lam=0.5, |dH|<=0.55m)
        h_sol = h0.copy()
        alpha = 0.008
        lam = 0.5
        for _ in range(160):
            nbr_sum = np.zeros(n_nodes, dtype=np.float64)
            np.add.at(nbr_sum, eu, h_sol[ev])
            np.add.at(nbr_sum, ev, h_sol[eu])
            lap = np.where(is_interior, nbr_sum * inv_deg - h_sol, 0.0)

            lap_nbr = np.zeros(n_nodes, dtype=np.float64)
            np.add.at(lap_nbr, eu, lap[ev])
            np.add.at(lap_nbr, ev, lap[eu])
            bilap = np.where(deg > 0.0, lap_nbr * inv_deg - lap, 0.0)

            h_sol = h_sol - (0.25 * lam) * bilap - alpha * (h_sol - h0)
            h_sol = np.clip(h_sol, h0 - 0.55, h0 + 0.55)
            h_sol[pinned] = h0[pinned]

        # Blend class-prioritized carriageways (core_hw = hw + sw*0.5, 4.5m feather)
        road_feather_m = 4.5
        best_pri = np.full((GRID_RES, GRID_RES), -1.0, dtype=np.float32)
        best_dist = np.full((GRID_RES, GRID_RES), 1e6, dtype=np.float32)
        best_core = np.zeros((GRID_RES, GRID_RES), dtype=np.float32)
        best_h = np.zeros((GRID_RES, GRID_RES), dtype=np.float32)
        best_climb = np.zeros((GRID_RES, GRID_RES), dtype=bool)
        best_canal_br = np.zeros((GRID_RES, GRID_RES), dtype=bool)
        best_urban_deck = np.zeros((GRID_RES, GRID_RES), dtype=bool)

        # Sort by core width ascending so higher-class roads overwrite lower-class ones cleanly
        seg_chains.sort(key=lambda item: item[1] + item[2] * 0.5)
        for chain, hw_m, sw_m, seg_obj, is_canal_br in seg_chains:
            is_climb_obj = seg_obj in {15, 16}
            is_urban_obj = seg_obj in {8, 20, 9, 10, 11, 12}
            core_hw = hw_m + sw_m * 0.5
            tot_w = core_hw + road_feather_m
            pri = float(core_hw)
            for k in range(len(chain) - 1):
                u_id, v_id = chain[k], chain[k + 1]
                ax, az = float(nx_arr[u_id]), float(nz_arr[u_id])
                bx, bz = float(nx_arr[v_id]), float(nz_arr[v_id])
                hu, hv = float(h_sol[u_id]), float(h_sol[v_id])
                ix0 = max(1, int(math.floor((min(ax, bx) - tot_w + HALF_EXTENT_M) / CELL_SIZE_M)))
                ix1 = min(GRID_RES - 2, int(math.ceil((max(ax, bx) + tot_w + HALF_EXTENT_M) / CELL_SIZE_M)))
                iz0 = max(1, int(math.floor((min(az, bz) - tot_w + HALF_EXTENT_M) / CELL_SIZE_M)))
                iz1 = min(GRID_RES - 2, int(math.ceil((max(az, bz) + tot_w + HALF_EXTENT_M) / CELL_SIZE_M)))
                if ix1 < ix0 or iz1 < iz0:
                    continue
                gx = -HALF_EXTENT_M + np.arange(ix0, ix1 + 1, dtype=np.float64)[None, :] * CELL_SIZE_M
                gz = -HALF_EXTENT_M + np.arange(iz0, iz1 + 1, dtype=np.float64)[:, None] * CELL_SIZE_M
                dx, dz = bx - ax, bz - az
                l2 = dx * dx + dz * dz
                if l2 < 1e-8:
                    t = np.zeros((iz1 - iz0 + 1, ix1 - ix0 + 1), dtype=np.float64)
                    dist = np.hypot(gx - ax, gz - az)
                else:
                    t = np.clip(((gx - ax) * dx + (gz - az) * dz) / l2, 0.0, 1.0)
                    dist = np.hypot(gx - (ax + t * dx), gz - (az + t * dz))
                in_r = dist < tot_w
                if not np.any(in_r):
                    continue
                sub_pri = best_pri[iz0 : iz1 + 1, ix0 : ix1 + 1]
                sub_dist = best_dist[iz0 : iz1 + 1, ix0 : ix1 + 1]
                sub_core = best_core[iz0 : iz1 + 1, ix0 : ix1 + 1]
                sub_h = best_h[iz0 : iz1 + 1, ix0 : ix1 + 1]
                sub_climb = best_climb[iz0 : iz1 + 1, ix0 : ix1 + 1]
                sub_cbr = best_canal_br[iz0 : iz1 + 1, ix0 : ix1 + 1]
                sub_ud = best_urban_deck[iz0 : iz1 + 1, ix0 : ix1 + 1]

                in_core = dist <= core_hw
                prev_in_core = (sub_pri >= 0.0) & (sub_dist <= sub_core)
                # Core beats feather; higher priority wins in core; closest wins on tie
                win = in_r & (
                    (sub_pri < 0.0)
                    | (in_core & (~prev_in_core))
                    | (in_core & prev_in_core & ((pri > sub_pri + 1e-4) | ((np.abs(pri - sub_pri) <= 1e-4) & (dist < sub_dist))))
                    | ((~in_core) & (~prev_in_core) & ((dist - core_hw) < (sub_dist - sub_core)))
                )
                if np.any(win):
                    h_edge = (hu + t * (hv - hu)).astype(np.float32)
                    sub_pri[win] = pri
                    sub_dist[win] = dist[win].astype(np.float32)
                    sub_core[win] = core_hw
                    sub_h[win] = h_edge[win]
                    sub_climb[win] = is_climb_obj
                    sub_cbr[win] = is_canal_br
                    sub_ud[win] = is_urban_obj & in_core[win]

        # Allow urban roads & culverted canal crossings to condition across narrow open_stream_bed (La Sionne culvert),
        # while always keeping wide rivers (Rhone / La Borgne) untouched.
        eff_water_05 = np.where(best_canal_br | best_urban_deck, wide_water_05, water_05)
        active = (best_pri >= 0.0) & (~plaza_core_05) & (~eff_water_05) & (~bldg_05)
        if np.any(active):
            hm_before_b = hm.copy()
            water_dist_05 = distance_transform_edt(~eff_water_05) * CELL_SIZE_M
            u = np.clip((best_dist[active] - best_core[active]) / road_feather_m, 0.0, 1.0)
            w = 1.0 - u * u * (3.0 - 2.0 * u)
            outer = best_dist[active] > best_core[active]
            s0_a = slope0[active]
            hm_a = hm[active]
            dh_a = best_h[active] - hm_a
            iz_act, ix_act = np.where(active)
            gx_act = -HALF_EXTENT_M + ix_act.astype(np.float64) * CELL_SIZE_M
            gz_act = -HALF_EXTENT_M + iz_act.astype(np.float64) * CELL_SIZE_M
            in_old_town_climb = (gx_act >= -120.0) & (gx_act <= 150.0) & (gz_act >= -345.0) & (gz_act <= -150.0)
            is_climb_bench = best_climb[active] | in_old_town_climb | (gz_act <= -380.0)
            is_urban_core = best_urban_deck[active] | best_canal_br[active]
            # Full longitudinal grade leveling inside urban road cores & culverted canal crossings
            # so zero LiDAR cross-slope noise or canal trench steps survive across roads/junctions.
            water_guard = np.where(best_canal_br[active], 1.0, np.clip(water_dist_05[active] / 2.0, 0.0, 1.0))
            outer_dh_guard = np.clip((2.60 - np.abs(dh_a)) / 0.80, 0.0, 1.0)
            outer_slope_guard = np.clip((0.85 - s0_a) / 0.30, 0.0, 1.0)
            valley_dh_guard = np.clip((0.90 - np.abs(dh_a)) / 0.45, 0.0, 1.0)
            valley_slope_guard = np.clip((0.32 - s0_a) / 0.14, 0.0, 1.0)
            valley_outer_slope = np.clip((0.40 - s0_a) / 0.22, 0.0, 1.0)
            core_w = np.where(
                is_urban_core | is_climb_bench,
                w * water_guard,
                w * valley_dh_guard * valley_slope_guard * water_guard,
            )
            outer_w = np.where(
                is_climb_bench,
                w * outer_dh_guard * outer_slope_guard * water_guard,
                w * valley_dh_guard * valley_slope_guard * valley_outer_slope * water_guard,
            )
            w = np.where(outer, outer_w, core_w)
            delta_b = np.zeros_like(hm)
            delta_b[active] = w * dh_a
            # Soft building-edge guard (0..0.65m): avoid 0.20m shelf trenches inside narrow canyons
            near_b = (bldg_dist_05 <= 0.65) & (~bldg_05)
            if np.any(near_b):
                tot_pre = (hm_before_b[near_b] + delta_b[near_b]) - hm_orig[near_b]
                delta_b[near_b] = (hm_orig[near_b] + np.clip(tot_pre, -0.45, 0.45)) - hm_before_b[near_b]
            # Mild 0.6m Gaussian smoothing on Pass B delta prevents sharp 1-cell steps at mask/guard edges
            delta_b = gaussian_filter(delta_b, sigma=1.2)
            delta_b[plaza_core_05 | eff_water_05 | bldg_05] = 0.0
            hm = hm_before_b + delta_b
            if np.any(near_b):
                tot_d = np.clip(hm[near_b] - hm_orig[near_b], -0.45, 0.45)
                hm[near_b] = hm_orig[near_b] + tot_d

        # Physics DEM parity recess: lower bare-earth DEM cleanly by 5 cm beneath urban road & plaza decks
        # (feathered over 1.5 m outside deck cores, never touching buildings or wide rivers) so bare terrain
        # never pokes through smooth RSTR decks while TerrainField stays step-free (<= 5 cm delta).
        deck_recess_core = (plaza_core_05 | best_urban_deck | best_canal_br) & (~bldg_05) & (~wide_water_05)
        if np.any(deck_recess_core):
            dist_recess = distance_transform_edt(~deck_recess_core) * CELL_SIZE_M
            u_rec = np.clip(dist_recess / 1.5, 0.0, 1.0)
            w_rec = (1.0 - u_rec * u_rec * (3.0 - 2.0 * u_rec)) * (~bldg_05) * (~wide_water_05)
            hm -= 0.05 * w_rec

    # Keep arena border untouched
    hm[0, :] = hm_orig[0, :]
    hm[-1, :] = hm_orig[-1, :]
    hm[:, 0] = hm_orig[:, 0]
    hm[:, -1] = hm_orig[:, -1]

    diff_abs = np.abs(hm - hm_orig)
    touched = int((diff_abs > 0.01).sum())
    perim_mask = (bldg_dist_05 <= 1.0) & (~bldg_05)
    perim_over = int((diff_abs[perim_mask] > 0.30).sum()) if np.any(perim_mask) else 0
    print(
        f"[Sion DEM Condition] plazas_fit={n_plaza_fit}/{len(plaza_polys)}, road_nodes={n_nodes:,}, "
        f"road_edges={n_road_edges:,}, touched_cells(>1cm)={touched:,}, max_delta={float(diff_abs.max()):.2f}m, "
        f"bldg_perim(>0.30m)={perim_over} in {time.perf_counter() - t0:.2f}s"
    )
    return hm.astype(np.float32)


def build_heightmap(
    tif_paths: dict[tuple[int, int], Path],
    center_e: float,
    center_n: float,
    cache_dir: Path | None = None,
    out_dir: Path | None = None,
    wms_masks: dict[str, np.ndarray] | None = None,
) -> tuple[np.ndarray, np.ndarray, float, float, float]:
    ekms = sorted({k[0] for k in tif_paths})
    nkms = sorted({k[1] for k in tif_paths}, reverse=True)  # north-to-south rows
    tile_px = 2000
    mosaic = np.zeros((len(nkms) * tile_px, len(ekms) * tile_px), dtype=np.float32)

    for ni, nk in enumerate(nkms):
        for ei, ek in enumerate(ekms):
            arr = tifffile.imread(str(tif_paths[(ek, nk)]))
            if arr.shape != (tile_px, tile_px):
                raise RuntimeError(f"Unexpected DEM tile shape {arr.shape} in {tif_paths[(ek, nk)]}")
            mosaic[ni * tile_px : (ni + 1) * tile_px, ei * tile_px : (ei + 1) * tile_px] = arr

    e_origin = ekms[0] * 1000.0
    n_top = (nkms[0] + 1) * 1000.0

    # Grid coordinates in RustToDust:
    # row iz (0..6144): Z = -1536 + iz * 0.5 (North -> South), N = center_n - Z
    # col ix (0..6144): X = -1536 + ix * 0.5 (West -> East),   E = center_e + X
    hm_asl = sample_mosaic_grid(mosaic, e_origin, n_top, center_e, center_n, GRID_RES)

    # Anchor valley floor near y = 0m using 5th percentile BEFORE trench fill!
    base_elev = round(float(np.percentile(hm_asl, 5.0)), 2)

    if cache_dir is not None and out_dir is not None:
        hm_asl, _ = fill_bare_earth_trenches(
            hm_asl, cache_dir, out_dir, center_e, center_n, base_elev, wms_masks=wms_masks
        )
        hm_asl = condition_urban_plazas_and_roads(
            hm_asl, cache_dir, out_dir, center_e, center_n, wms_masks=wms_masks
        )

    step_s = (GRID_RES - 1) / float(SURFACE_TEX_RES - 1)
    s_idx = np.arange(SURFACE_TEX_RES, dtype=np.float64) * step_s
    rs, cs = np.meshgrid(s_idx, s_idx, indexing="ij")
    surf_dem_asl = map_coordinates(hm_asl, [rs, cs], order=1, mode="nearest").astype(np.float32)

    hm_rel = (hm_asl - base_elev).astype(np.float32)
    return hm_rel, surf_dem_asl, base_elev, float(hm_rel.min()), float(hm_rel.max())


def export_heightmap_u16z(
    hm: np.ndarray,
    out_path: Path,
    fixed_scale: float | None = None,
    zlib_level: int = 6,
) -> tuple[float, float, str]:
    """
    Export quantized heightmap as rdhm_v2 (.u16z):
      Header (24 bytes LE):
        magic="RDHM", uint32 version=2, uint32 gridRes,
        float32 minY, float32 scale, uint32 rawByteCount
      Payload:
        zlib-compressed row-wise zig-zag int16 spatial prediction residuals of uint16[gridRes*gridRes].
    """
    min_y = float(np.float32(hm.min()))
    max_y = float(np.float32(hm.max()))
    if fixed_scale is not None:
        scale = float(np.float32(fixed_scale))
        if (max_y - min_y) / scale > 65535.0:
            raise RuntimeError(
                f"Height range [{min_y:.2f}, {max_y:.2f}] exceeds uint16 capacity at fixed_scale={scale}"
            )
    else:
        scale = float(np.float32(max(1e-6, (max_y - min_y) / 65535.0)))
    q = np.clip(np.round((hm.astype(np.float64) - min_y) / scale), 0, 65535).astype(np.uint16)

    pred = np.empty_like(q)
    pred[0, 0] = 0
    pred[1:, 0] = q[:-1, 0]
    pred[:, 1:] = q[:, :-1]

    diff = (q.astype(np.int32) - pred.astype(np.int32)).astype(np.int16)
    d32 = diff.astype(np.int32)
    zz = (((d32 << 1) ^ (d32 >> 15)) & 0xFFFF).astype(np.uint16)
    raw_bytes = np.ascontiguousarray(zz, dtype="<u2").tobytes()
    compressed = zlib.compress(raw_bytes, level=zlib_level)
    header = struct.pack("<4sIIffI", b"RDHM", 2, int(hm.shape[0]), min_y, scale, len(raw_bytes))
    payload = header + compressed
    out_path.write_bytes(payload)
    dem_hash = hashlib.sha256(payload).hexdigest()
    return min_y, scale, dem_hash


def load_heightmap_u16z(in_path: Path) -> np.ndarray:
    """Decode rdhm_v2 (.u16z) back into float32 (gridRes, gridRes) array."""
    raw = in_path.read_bytes()
    magic, ver, grid_res, min_y, scale, _raw_len = struct.unpack_from("<4sIIffI", raw, 0)
    if magic != b"RDHM" or ver != 2:
        raise RuntimeError(f"Unsupported heightmap format in {in_path}")
    payload = zlib.decompress(raw[24:])
    zz = np.frombuffer(payload, dtype="<u2").reshape(grid_res, grid_res)
    diff = ((zz.astype(np.int32) >> 1) ^ -(zz.astype(np.int32) & 1)).astype(np.int64)
    col0 = np.cumsum(diff[:, 0]) & 0xFFFF
    q = np.empty((grid_res, grid_res), dtype=np.int64)
    q[:, 0] = col0
    q[:, 1:] = (col0[:, None] + np.cumsum(diff[:, 1:], axis=1)) & 0xFFFF
    return (min_y + q.astype(np.float32) * scale).astype(np.float32)


class _HttpRangeFile(io.RawIOBase):
    def __init__(self, url: str) -> None:
        self.url = url
        for attempt in range(4):
            try:
                req = urllib.request.Request(url, method="HEAD", headers={"User-Agent": "RustToDust-SionBaker/1.0"})
                with urllib.request.urlopen(req, timeout=20) as r:
                    self.length = int(r.headers["Content-Length"])
                break
            except Exception:
                if attempt == 3:
                    raise
                time.sleep(0.5 * (attempt + 1))
        self.pos = 0

    def readable(self) -> bool:
        return True

    def seekable(self) -> bool:
        return True

    def seek(self, offset: int, whence: int = io.SEEK_SET) -> int:
        if whence == io.SEEK_SET:
            self.pos = offset
        elif whence == io.SEEK_CUR:
            self.pos += offset
        elif whence == io.SEEK_END:
            self.pos = self.length + offset
        return self.pos

    def tell(self) -> int:
        return self.pos

    def read(self, size: int = -1) -> bytes:
        if size is None or size < 0:
            size = self.length - self.pos
        if size <= 0 or self.pos >= self.length:
            return b""
        end = min(self.length - 1, self.pos + size - 1)
        for attempt in range(4):
            try:
                req = urllib.request.Request(
                    self.url,
                    headers={"Range": f"bytes={self.pos}-{end}", "User-Agent": "RustToDust-SionBaker/1.0"},
                )
                with urllib.request.urlopen(req, timeout=30) as r:
                    data = r.read()
                self.pos += len(data)
                return data
            except Exception:
                if attempt == 3:
                    raise
                time.sleep(0.5 * (attempt + 1))
        return b""


def _fetch_stac_alti_4m_catalog(wgs_bbox: tuple[float, float, float, float]) -> dict[tuple[int, int], str]:
    bbox_str = f"{wgs_bbox[0]:.6f},{wgs_bbox[1]:.6f},{wgs_bbox[2]:.6f},{wgs_bbox[3]:.6f}"
    url: str | None = f"{STAC_ALTI_URL}?bbox={urllib.parse.quote(bbox_str)}&limit=100"
    best: dict[tuple[int, int], tuple[int, str]] = {}
    pages = 0
    while url:
        req = urllib.request.Request(url, headers={"User-Agent": "RustToDust-SionBaker/1.0"})
        with urllib.request.urlopen(req, timeout=30) as r:
            data = json.loads(r.read().decode("utf-8"))
        for item in data.get("features", []):
            m = re.match(r"swissalti3d_(\d{4})_(\d{4})-(\d{4})$", item["id"])
            if not m:
                continue
            yr, ek, nk = int(m.group(1)), int(m.group(2)), int(m.group(3))
            for asset_name, asset in item.get("assets", {}).items():
                if "_2_2056_5728.tif" in asset_name:
                    prev = best.get((ek, nk))
                    if prev is None or yr > prev[0]:
                        best[(ek, nk)] = (yr, asset["href"])
        next_url = None
        for link in data.get("links", []):
            if link.get("rel") == "next":
                next_url = link.get("href")
                break
        url = next_url
        pages += 1
        if pages > 80:
            break
    return {k: v[1] for k, v in best.items()}


def _fetch_tile_page1(ek: int, nk: int, href: str, tile_cache_dir: Path) -> None:
    npy_path = tile_cache_dir / f"{ek}_{nk}_4m.npy"
    if npy_path.exists():
        arr = np.load(npy_path)
        if arr.shape == (OUTER_TILE_OVERVIEW_PX, OUTER_TILE_OVERVIEW_PX):
            return
    for attempt in range(4):
        try:
            with _HttpRangeFile(href) as f:
                with tifffile.TiffFile(f) as tif:
                    idx = 1 if len(tif.pages) > 1 else 0
                    arr = tif.pages[idx].asarray().astype(np.float32)
            break
        except Exception:
            if attempt == 3:
                raise
            time.sleep(0.5 * (attempt + 1))
    if arr.shape != (OUTER_TILE_OVERVIEW_PX, OUTER_TILE_OVERVIEW_PX):
        arr = zoom(arr, (OUTER_TILE_OVERVIEW_PX / arr.shape[0], OUTER_TILE_OVERVIEW_PX / arr.shape[1]), order=1).astype(np.float32)
    tmp_path = tile_cache_dir / f".tmp_{ek}_{nk}.npy"
    np.save(tmp_path, arr)
    tmp_path.replace(npy_path)


def acquire_outer_dem_mosaic(
    cache_dir: Path, center_e: float, center_n: float
) -> tuple[np.ndarray, float, float]:
    e0 = center_e - OUTER_HALF_M - 200.0
    e1 = center_e + OUTER_HALF_M + 200.0
    n0 = center_n - OUTER_HALF_M - 200.0
    n1 = center_n + OUTER_HALF_M + 200.0

    ek_min = int(math.floor(e0 / 1000.0))
    ek_max = int(math.floor((e1 - 1e-6) / 1000.0))
    nk_min = int(math.floor(n0 / 1000.0))
    nk_max = int(math.floor((n1 - 1e-6) / 1000.0))

    needed = [(ek, nk) for ek in range(ek_min, ek_max + 1) for nk in range(nk_min, nk_max + 1)]
    tile_cache_dir = cache_dir / "alpine_4m"
    tile_cache_dir.mkdir(parents=True, exist_ok=True)

    missing = [(ek, nk) for (ek, nk) in needed if not (tile_cache_dir / f"{ek}_{nk}_4m.npy").exists()]
    if missing:
        tr = pyproj.Transformer.from_crs("EPSG:2056", "EPSG:4326", always_xy=True)
        lon0, lat0 = tr.transform(e0, n0)
        lon1, lat1 = tr.transform(e1, n1)
        print(f"[Sion Outer] Querying swissALTI3D STAC for {len(needed)} 1km tiles ({len(missing)} uncached)...")
        catalog = _fetch_stac_alti_4m_catalog((lon0, lat0, lon1, lat1))
        tasks = [(ek, nk, catalog[(ek, nk)]) for (ek, nk) in missing if (ek, nk) in catalog]
        with concurrent.futures.ThreadPoolExecutor(max_workers=6) as pool:
            futs = [pool.submit(_fetch_tile_page1, ek, nk, href, tile_cache_dir) for (ek, nk, href) in tasks]
            done = 0
            for fut in concurrent.futures.as_completed(futs):
                fut.result()
                done += 1
                if done % 200 == 0 or done == len(futs):
                    print(f"  fetched {done}/{len(futs)} 4m DEM overviews")

    cols = ek_max - ek_min + 1
    rows = nk_max - nk_min + 1
    mosaic = np.full((rows * OUTER_TILE_OVERVIEW_PX, cols * OUTER_TILE_OVERVIEW_PX), np.nan, dtype=np.float32)

    valid_count = 0
    for ek in range(ek_min, ek_max + 1):
        for nk in range(nk_min, nk_max + 1):
            p = tile_cache_dir / f"{ek}_{nk}_4m.npy"
            if p.exists():
                arr = np.load(p)
                r0 = (nk_max - nk) * OUTER_TILE_OVERVIEW_PX
                c0 = (ek - ek_min) * OUTER_TILE_OVERVIEW_PX
                mosaic[r0 : r0 + OUTER_TILE_OVERVIEW_PX, c0 : c0 + OUTER_TILE_OVERVIEW_PX] = arr
                valid_count += 1

    print(f"[Sion Outer] Loaded {valid_count}/{len(needed)} 4m tiles into {mosaic.shape[1]}x{mosaic.shape[0]} mosaic")
    if np.isnan(mosaic).any():
        from scipy.ndimage import distance_transform_edt
        mask = np.isnan(mosaic)
        _, idx = distance_transform_edt(mask, return_indices=True)
        mosaic[mask] = mosaic[idx[0][mask], idx[1][mask]]

    e_origin = ek_min * 1000.0
    n_top = (nk_max + 1) * 1000.0
    return mosaic, e_origin, n_top


def _rasterize_polygons_into(
    geoms_wkb,
    values,
    target: np.ndarray,
    center_e: float,
    center_n: float,
    half_m: float,
    res: int,
    px_m: float,
    value_map: dict[int, float],
    mode: str = "max",
) -> None:
    import shapely.wkb
    grid_e = center_e - half_m + (np.arange(res, dtype=np.float64) + 0.5) * px_m
    grid_n = center_n + half_m - (np.arange(res, dtype=np.float64) + 0.5) * px_m
    e_min = center_e - half_m
    n_max = center_n + half_m
    min_small_area = px_m * px_m * 0.25

    for g_bytes, raw_val in zip(geoms_wkb, values):
        code = int(raw_val)
        w = value_map.get(code)
        if w is None:
            continue
        geom = shapely.wkb.loads(g_bytes)
        parts = list(geom.geoms) if hasattr(geom, "geoms") else [geom]
        for p in parts:
            if p.is_empty:
                continue
            minx, miny, maxx, maxy = p.bounds
            ix0 = max(0, int((minx - e_min) / px_m))
            ix1 = min(res - 1, int((maxx - e_min) / px_m))
            iz0 = max(0, int((n_max - maxy) / px_m))
            iz1 = min(res - 1, int((n_max - miny) / px_m))
            if ix1 < ix0 or iz1 < iz0:
                continue
            if ix0 == ix1 and iz0 == iz1:
                if p.area >= min_small_area:
                    if mode == "max":
                        if w > target[iz0, ix0]:
                            target[iz0, ix0] = w
                    else:
                        target[iz0, ix0] = w
            else:
                xs = grid_e[ix0 : ix1 + 1]
                zs = grid_n[iz0 : iz1 + 1]
                gx, gz = np.meshgrid(xs, zs)
                hit = shapely.contains_xy(p, gx.ravel(), gz.ravel()).reshape(gz.shape)
                sub = target[iz0 : iz1 + 1, ix0 : ix1 + 1]
                if mode == "max":
                    sub[hit] = np.maximum(sub[hit], w)
                else:
                    sub[hit] = w


def _rasterize_lines_into(
    geoms_wkb,
    values,
    target: np.ndarray,
    center_e: float,
    center_n: float,
    half_m: float,
    res: int,
    px_m: float,
    value_map: dict[int, float],
    step_m: float = 16.0,
) -> None:
    import shapely.wkb
    e_min = center_e - half_m
    n_max = center_n + half_m
    inv_px = 1.0 / px_m

    for g_bytes, raw_val in zip(geoms_wkb, values):
        w = value_map.get(int(raw_val))
        if w is None:
            continue
        geom = shapely.wkb.loads(g_bytes)
        parts = list(geom.geoms) if hasattr(geom, "geoms") else [geom]
        for ls in parts:
            coords = np.asarray(ls.coords, dtype=np.float64)
            if len(coords) < 2:
                continue
            p0 = coords[:-1, :2]
            p1 = coords[1:, :2]
            segs = p1 - p0
            lens = np.hypot(segs[:, 0], segs[:, 1])
            for k in range(len(lens)):
                seg_len = float(lens[k])
                n_pts = max(2, int(math.ceil(seg_len / step_m)) + 1)
                ts = np.linspace(0.0, 1.0, n_pts, dtype=np.float64)
                es = p0[k, 0] + ts * segs[k, 0]
                ns = p0[k, 1] + ts * segs[k, 1]
                ixs = np.floor((es - e_min) * inv_px).astype(np.int32)
                izs = np.floor((n_max - ns) * inv_px).astype(np.int32)
                valid = (ixs >= 0) & (ixs < res) & (izs >= 0) & (izs < res)
                if np.any(valid):
                    target[izs[valid], ixs[valid]] = np.maximum(target[izs[valid], ixs[valid]], w)


def _rasterize_road_lines_into(
    geoms_wkb,
    obj_vals,
    kun_vals,
    bel_vals,
    road_mask: np.ndarray,
    sidewalk_mask: np.ndarray,
    center_e: float,
    center_n: float,
    half_m: float,
    res: int,
    px_m: float,
) -> None:
    """Rasterize swissTLM3D TLM_STRASSE paved carriageways & sidewalk aprons aligned with RSTR."""
    import shapely.wkb

    road_specs = {
        2: (5.5, 0.0),
        0: (4.6, 0.0),
        1: (4.6, 0.0),
        6: (4.2, 0.0),
        8: (5.0, 1.65),
        20: (4.0, 1.45),
        9: (3.0, 1.25),
        10: (2.2, 0.90),
        11: (1.6, 0.0),
        12: (5.2, 1.40),
        4: (1.8, 0.0),
    }
    e_min = center_e - half_m
    n_max = center_n + half_m
    inv_px = 1.0 / px_m

    for g_bytes, obj_raw, kun_raw, bel_raw in zip(geoms_wkb, obj_vals, kun_vals, bel_vals):
        obj = int(obj_raw)
        kun = int(kun_raw)
        bel = int(bel_raw)
        if kun == 1000 or (200 <= kun <= 600) or bel == 200:
            continue
        spec = road_specs.get(obj)
        if spec is None:
            continue
        hw_m, sw_m = spec
        total_sw_m = hw_m + sw_m + (0.65 if sw_m > 0.0 else 0.0)
        geom = shapely.wkb.loads(g_bytes)
        parts = list(geom.geoms) if hasattr(geom, "geoms") else [geom]
        for ls in parts:
            coords = np.asarray(ls.coords, dtype=np.float64)
            if len(coords) < 2:
                continue
            for k in range(len(coords) - 1):
                ax, az = float(coords[k, 0] - e_min), float(n_max - coords[k, 1])
                bx, bz = float(coords[k + 1, 0] - e_min), float(n_max - coords[k + 1, 1])
                pad_m = total_sw_m + px_m
                ix0 = max(0, int(math.floor((min(ax, bx) - pad_m) * inv_px)))
                ix1 = min(res - 1, int(math.ceil((max(ax, bx) + pad_m) * inv_px)))
                iz0 = max(0, int(math.floor((min(az, bz) - pad_m) * inv_px)))
                iz1 = min(res - 1, int(math.ceil((max(az, bz) + pad_m) * inv_px)))
                if ix1 < ix0 or iz1 < iz0:
                    continue
                gx = (np.arange(ix0, ix1 + 1, dtype=np.float64)[None, :] + 0.5) * px_m
                gz = (np.arange(iz0, iz1 + 1, dtype=np.float64)[:, None] + 0.5) * px_m
                dx, dz = bx - ax, bz - az
                len2 = dx * dx + dz * dz
                if len2 < 1e-8:
                    dist2 = (gx - ax) ** 2 + (gz - az) ** 2
                else:
                    t = np.clip(((gx - ax) * dx + (gz - az) * dz) / len2, 0.0, 1.0)
                    px_c = ax + t * dx
                    pz_c = az + t * dz
                    dist2 = (gx - px_c) ** 2 + (gz - pz_c) ** 2
                road_mask[iz0 : iz1 + 1, ix0 : ix1 + 1] |= dist2 <= (hw_m + 0.35) ** 2
                if sw_m > 0.0:
                    sidewalk_mask[iz0 : iz1 + 1, ix0 : ix1 + 1] |= dist2 <= (total_sw_m) ** 2


def bake_outer_terrain(
    out_dir: Path,
    cache_dir: Path,
    center_e: float,
    center_n: float,
    base_elev: float,
    hm_inner: np.ndarray,
) -> dict:
    """
    Bake 49.152 km x 49.152 km outer DEM (heightmap_outer.u16z, 1537x1537 @ 32m/px, 0.25m step)
    and swissTLM3D landcover mask (terrain_outer_mask.png, 1536x1536 RGBA8), feathering the
    central +-1536m seamlessly onto hm_inner and terrain_surface_mask.png.
    """
    import pyogrio.raw

    mosaic, e_origin, n_top = acquire_outer_dem_mosaic(cache_dir, center_e, center_n)

    coords = -OUTER_HALF_M + np.arange(OUTER_GRID_RES, dtype=np.float64) * OUTER_CELL_SIZE_M
    xs, zs = np.meshgrid(coords, coords)
    e_pts = center_e + xs
    n_pts = center_n - zs
    col_coords = (e_pts - e_origin) / OUTER_OVERVIEW_RES_M - 0.5
    row_coords = (n_top - n_pts) / OUTER_OVERVIEW_RES_M - 0.5
    outer_dem_asl = map_coordinates(mosaic, [row_coords, col_coords], order=1, mode="nearest").astype(np.float32)
    outer_hm_rel = (outer_dem_asl - base_elev).astype(np.float32)

    # Feather central +-1536m cleanly onto hm_05m (which shares exact 32m multiples on grid!)
    in_res = hm_inner.shape[0]
    in_step = ARENA_SIZE_M / (in_res - 1)
    in_cx = np.clip((xs + HALF_EXTENT_M) / in_step, 0.0, float(in_res - 1))
    in_cz = np.clip((zs + HALF_EXTENT_M) / in_step, 0.0, float(in_res - 1))
    inner_sampled = map_coordinates(hm_inner, [in_cz, in_cx], order=1, mode="nearest").astype(np.float32)

    cheb = np.maximum(np.abs(xs), np.abs(zs))
    feather_w = np.clip((cheb - HALF_EXTENT_M) / 128.0, 0.0, 1.0).astype(np.float32)
    feather_w = feather_w * feather_w * (3.0 - 2.0 * feather_w)
    blended_hm = (inner_sampled * (1.0 - feather_w) + outer_hm_rel * feather_w).astype(np.float32)

    outer_hm_path = out_dir / "heightmap_outer.u16z"
    outer_min_y, outer_scale, outer_hash = export_heightmap_u16z(
        blended_hm, outer_hm_path, fixed_scale=OUTER_HEIGHTMAP_SCALE, zlib_level=9
    )
    print(
        f"[Sion Outer] Wrote {outer_hm_path.name}: {blended_hm.shape}, {outer_hm_path.stat().st_size:,} B "
        f"({outer_hm_path.stat().st_size / (1024 * 1024):.2f} MiB), "
        f"Y=[{blended_hm.min():.2f}, {blended_hm.max():.2f}]m (scale={outer_scale:.3f}m, sha={outer_hash[:12]}...)"
    )

    # Build 1536x1536 RGBA8 outer mask from swissTLM3D across 49.152 km
    tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
    if not tlm_gdb.exists():
        zip_path = cache_dir / "swisstlm3d_2026-02_2056_5728.gdb.zip"
        if zip_path.exists():
            with zipfile.ZipFile(zip_path, "r") as zf:
                zf.extractall(cache_dir)
    if not tlm_gdb.exists():
        raise RuntimeError(f"swissTLM3D GDB missing at {tlm_gdb}; run Sion baker cache setup first.")

    px_m = OUTER_SIZE_M / OUTER_MASK_RES  # 32.0m
    m_coords = -OUTER_HALF_M + (np.arange(OUTER_MASK_RES, dtype=np.float64) + 0.5) * px_m
    mxs, mzs = np.meshgrid(m_coords, m_coords)
    me_pts = center_e + mxs
    mn_pts = center_n - mzs
    m_col = (me_pts - e_origin) / OUTER_OVERVIEW_RES_M - 0.5
    m_row = (n_top - mn_pts) / OUTER_OVERVIEW_RES_M - 0.5
    mask_dem_asl = map_coordinates(mosaic, [m_row, m_col], order=1, mode="nearest").astype(np.float32)

    dem_smooth = gaussian_filter(mask_dem_asl, sigma=0.65)
    gy, gx = np.gradient(dem_smooth, px_m)
    slope = np.hypot(gx, gy)
    normal_y = 1.0 / np.sqrt(1.0 + slope * slope)

    rock = np.zeros((OUTER_MASK_RES, OUTER_MASK_RES), dtype=np.float32)
    veg = np.zeros((OUTER_MASK_RES, OUTER_MASK_RES), dtype=np.float32)
    urban = np.zeros((OUTER_MASK_RES, OUTER_MASK_RES), dtype=np.float32)
    water = np.zeros((OUTER_MASK_RES, OUTER_MASK_RES), dtype=np.float32)
    snow = np.zeros((OUTER_MASK_RES, OUTER_MASK_RES), dtype=np.float32)

    bbox = (center_e - OUTER_HALF_M, center_n - OUTER_HALF_M, center_e + OUTER_HALF_M, center_n + OUTER_HALF_M)

    print("[Sion Outer] Rasterizing swissTLM3D 49.152km layers into 1536x1536 outer mask...")
    _, _, bb_geoms, bb_flds = pyogrio.raw.read(str(tlm_gdb), layer="TLM_BODENBEDECKUNG", bbox=bbox, columns=["OBJEKTART"])
    _rasterize_polygons_into(
        bb_geoms, bb_flds[0], rock, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {1: 1.0, 2: 0.88, 3: 0.80, 7: 0.55, 8: 0.55}, mode="max"
    )
    _rasterize_polygons_into(
        bb_geoms, bb_flds[0], veg, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {12: 1.0, 13: 0.86, 6: 0.88, 14: 0.85}, mode="max"
    )
    wald_outer = veg.copy()
    _rasterize_polygons_into(
        bb_geoms, bb_flds[0], water, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {5: 1.0, 10: 1.0}, mode="max"
    )
    _rasterize_polygons_into(
        bb_geoms, bb_flds[0], snow, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {9: 1.0, 15: 0.95}, mode="max"
    )

    _, _, na_geoms, na_flds = pyogrio.raw.read(str(tlm_gdb), layer="TLM_NUTZUNGSAREAL", bbox=bbox, columns=["OBJEKTART"])
    _rasterize_polygons_into(
        na_geoms, na_flds[0], veg, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {17: 0.45, 15: 0.42, 16: 0.34, 18: 0.30}, mode="max"
    )
    na_urban = np.zeros((OUTER_MASK_RES, OUTER_MASK_RES), dtype=np.float32)
    _rasterize_polygons_into(
        na_geoms, na_flds[0], na_urban, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {0: 0.75, 4: 0.75, 5: 0.75, 9: 0.75, 10: 0.75, 14: 0.75, 19: 0.75, 21: 0.75, 23: 0.75, 25: 0.75}, mode="max"
    )

    _, _, sn_geoms, sn_flds = pyogrio.raw.read(str(tlm_gdb), layer="TLM_SIEDLUNGSNAME", bbox=bbox, columns=["OBJEKTART"])
    sn_urban = np.zeros((OUTER_MASK_RES, OUTER_MASK_RES), dtype=np.float32)
    _rasterize_polygons_into(
        sn_geoms, sn_flds[0], sn_urban, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {0: 0.55, 1: 0.55, 2: 0.55, 3: 0.55}, mode="max"
    )
    # Gate TLM_SIEDLUNGSNAME and broad TLM_NUTZUNGSAREAL settlement blocks out of forest/vegetated zones
    # and the inner-border meadow skirt so suburban lawns/meadows around +-1536m are never washed town-grey.
    m_cheb_outer = np.maximum(np.abs(mxs), np.abs(mzs))
    sn_gate = (veg < 0.18) & (wald_outer < 0.25) & (water < 0.15) & (m_cheb_outer >= HALF_EXTENT_M + 320.0)
    urban = np.maximum(urban, np.where(sn_gate, np.maximum(na_urban, sn_urban), 0.0))

    _, _, vk_geoms, vk_flds = pyogrio.raw.read(str(tlm_gdb), layer="TLM_VERKEHRSAREAL", bbox=bbox, columns=["OBJEKTART"])
    _rasterize_polygons_into(
        vk_geoms, vk_flds[0], urban, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {5: 0.90, 6: 0.90, 7: 0.90, 8: 0.90, 10: 0.85}, mode="max"
    )
    _, _, vkb_geoms, vkb_flds = pyogrio.raw.read(str(tlm_gdb), layer="TLM_VERKEHRSBAUTE_PLY", bbox=bbox, columns=["OBJEKTART"])
    _rasterize_polygons_into(
        vkb_geoms, vkb_flds[0], urban, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {4: 0.90, 6: 0.92}, mode="max"
    )

    _, _, st_geoms, st_flds = pyogrio.raw.read(str(tlm_gdb), layer="TLM_STRASSE", bbox=bbox, columns=["OBJEKTART"])
    _rasterize_lines_into(
        st_geoms, st_flds[0], urban, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {0: 0.85, 1: 0.90, 2: 0.95, 3: 0.85, 4: 0.80, 8: 0.85, 20: 0.88},
        step_m=16.0,
    )

    # Steep rock cliff boost & residual alpine pasture below treeline (~1950m ASL)
    slope_rock = np.clip((0.90 - normal_y) / 0.18, 0.0, 1.0)
    rock = np.clip(np.maximum(rock, slope_rock * 0.92), 0.0, 1.0)

    pasture_alt = np.clip((1980.0 - mask_dem_asl) / 260.0, 0.0, 1.0)
    pasture = pasture_alt * np.clip(1.0 - rock * 1.1, 0.0, 1.0) * np.clip(1.0 - urban, 0.0, 1.0) * np.clip(1.0 - water, 0.0, 1.0)
    veg = np.clip(np.maximum(veg, pasture * 0.28), 0.0, 1.0)
    veg = np.clip(veg * (1.0 - water * 0.95) * (1.0 - np.clip(snow, 0.0, 1.0) * 0.90), 0.0, 1.0)

    # Natural snowline & north-facing couloirs above 2100m ASL combined with TLM glaciers/snowfields
    fbm_snow = smooth_fbm_2d(OUTER_MASK_RES, seed=2100)
    north_aspect = np.clip(gy * 0.55, -0.25, 0.40)
    alt_snow = np.clip((mask_dem_asl + north_aspect * 320.0 - 2080.0 + (fbm_snow - 0.5) * 220.0) / 260.0, 0.0, 1.0)
    snow_hold = np.clip((normal_y - 0.55) / 0.22, 0.0, 1.0)
    snow = np.clip(np.maximum(snow, alt_snow * snow_hold), 0.0, 1.0)

    # Pack A: 128 neutral; < 128 water (down to 0); > 128 snow/glacier (up to 255). Prevents bilinear snow-water bleed!
    a_float = np.full((OUTER_MASK_RES, OUTER_MASK_RES), 128.0, dtype=np.float32)
    a_float -= np.clip(water, 0.0, 1.0) * 128.0
    a_float += np.clip(snow, 0.0, 1.0) * 127.0 * np.clip(1.0 - water, 0.0, 1.0)

    # Feather central +-1536m against terrain_surface_mask.png if present (keep valley meadow G <= 0.45 so it stays out of conifer band!)
    inner_mask_path = out_dir / "terrain_surface_mask.png"
    if inner_mask_path.exists():
        in_m = imagecodecs.png_decode(inner_mask_path.read_bytes()).astype(np.float32) / 255.0
        ih, iw = in_m.shape[:2]
        ix_in = np.clip((mxs + HALF_EXTENT_M) / ARENA_SIZE_M * (iw - 1), 0.0, iw - 1.0)
        iz_in = np.clip((mzs + HALF_EXTENT_M) / ARENA_SIZE_M * (ih - 1), 0.0, ih - 1.0)
        in_r = map_coordinates(in_m[..., 0], [iz_in, ix_in], order=1, mode="nearest")
        in_g_raw = map_coordinates(in_m[..., 1], [iz_in, ix_in], order=1, mode="nearest")
        # Preserve dense forest (Wald) G >= 0.85 across the +-1536m border so dense_forest never drops out;
        # only cap non-forest meadow/vineyard G at 0.45 so open pasture stays out of the conifer band.
        is_forest_px = (wald_outer >= 0.68) & (in_g_raw >= 0.35)
        in_g = np.where(is_forest_px, np.maximum(wald_outer, in_g_raw), in_g_raw * 0.45)
        in_b = map_coordinates(in_m[..., 2], [iz_in, ix_in], order=1, mode="nearest")
        in_a_wat = map_coordinates(in_m[..., 3], [iz_in, ix_in], order=1, mode="nearest")
        in_a_packed = 128.0 - np.clip(in_a_wat, 0.0, 1.0) * 128.0

        m_cheb = np.maximum(np.abs(mxs), np.abs(mzs))
        m_w = np.clip(1.0 - (m_cheb - HALF_EXTENT_M) / 160.0, 0.0, 1.0)
        rock = rock * (1.0 - m_w) + in_r * m_w
        veg = veg * (1.0 - m_w) + in_g * m_w
        urban = urban * (1.0 - m_w) + in_b * m_w
        a_float = a_float * (1.0 - m_w) + in_a_packed * m_w

    rgba = np.stack(
        [
            np.clip(np.round(rock * 63.0) * 4, 0, 252),
            np.clip(np.round(veg * 63.0) * 4, 0, 252),
            np.clip(np.round(urban * 63.0) * 4, 0, 252),
            np.clip(np.round(a_float / 4.0) * 4, 0, 252),
        ],
        axis=-1,
    ).astype(np.uint8)
    outer_mask_path = out_dir / "terrain_outer_mask.png"
    outer_mask_bytes = imagecodecs.png_encode(rgba, level=9)
    outer_mask_path.write_bytes(outer_mask_bytes)
    print(
        f"[Sion Outer] Wrote {outer_mask_path.name}: {OUTER_MASK_RES}x{OUTER_MASK_RES} RGBA8, "
        f"{len(outer_mask_bytes):,} B ({len(outer_mask_bytes) / (1024 * 1024):.2f} MiB)"
    )

    return {
        "outerSizeMeters": OUTER_SIZE_M,
        "outerGridRes": OUTER_GRID_RES,
        "outerCellSizeMeters": OUTER_CELL_SIZE_M,
        "outerHeightmapFile": "heightmap_outer.u16z",
        "outerHeightmapFormat": "rdhm_v2_u16_zigzag_zlib",
        "outerHeightmapMinY": outer_min_y,
        "outerHeightmapScale": outer_scale,
        "outerMaskTexture": "terrain_outer_mask.png",
        "outerMaskTextureSize": OUTER_MASK_RES,
        "outerMaskFormat": "png_rgba_rock_veg_urban_watersnow128",
    }


def reblend_outer_from_existing(out_dir: Path, hm_inner: np.ndarray) -> dict:
    """Re-blend inner +-1536m heightmap into existing heightmap_outer.u16z without fetching alpine_4m STAC."""
    outer_hm_path = out_dir / "heightmap_outer.u16z"
    outer_mask_path = out_dir / "terrain_outer_mask.png"
    if not (outer_hm_path.exists() and outer_mask_path.exists()):
        raise RuntimeError("Existing outer terrain files missing; cannot use --skip-outer.")
    existing_outer = load_heightmap_u16z(outer_hm_path)
    coords = -OUTER_HALF_M + np.arange(OUTER_GRID_RES, dtype=np.float64) * OUTER_CELL_SIZE_M
    xs, zs = np.meshgrid(coords, coords)
    in_res = hm_inner.shape[0]
    in_step = ARENA_SIZE_M / (in_res - 1)
    in_cx = np.clip((xs + HALF_EXTENT_M) / in_step, 0.0, float(in_res - 1))
    in_cz = np.clip((zs + HALF_EXTENT_M) / in_step, 0.0, float(in_res - 1))
    inner_sampled = map_coordinates(hm_inner, [in_cz, in_cx], order=1, mode="nearest").astype(np.float32)
    cheb = np.maximum(np.abs(xs), np.abs(zs))
    blended_hm = np.where(cheb < HALF_EXTENT_M, inner_sampled, existing_outer).astype(np.float32)
    outer_min_y, outer_scale, outer_hash = export_heightmap_u16z(
        blended_hm, outer_hm_path, fixed_scale=OUTER_HEIGHTMAP_SCALE, zlib_level=9
    )
    print(
        f"[Sion Outer] Re-blended inner core into {outer_hm_path.name}: "
        f"{outer_hm_path.stat().st_size:,} B (sha={outer_hash[:12]}...)"
    )
    return {
        "outerSizeMeters": OUTER_SIZE_M,
        "outerGridRes": OUTER_GRID_RES,
        "outerCellSizeMeters": OUTER_CELL_SIZE_M,
        "outerHeightmapFile": "heightmap_outer.u16z",
        "outerHeightmapFormat": "rdhm_v2_u16_zigzag_zlib",
        "outerHeightmapMinY": outer_min_y,
        "outerHeightmapScale": outer_scale,
        "outerMaskTexture": "terrain_outer_mask.png",
        "outerMaskTextureSize": OUTER_MASK_RES,
        "outerMaskFormat": "png_rgba_rock_veg_urban_watersnow128",
    }


def acquire_wms_masks(
    cache_dir: Path, e0: float, n0: float, e1: float, n1: float, res: int = SURFACE_TEX_RES
) -> dict[str, np.ndarray]:
    """Fetch and cache Swisstopo label-free TLM WMS layers for water, roads, rail, and forest."""
    bbox_key = f"{int(round(e0))}_{int(round(n0))}_{int(round(e1))}_{int(round(n1))}_{res}"
    specs = {
        "tlm_color": ("ch.swisstopo.swisstlm3d-karte-farbe", "FALSE"),
        "roads": ("ch.swisstopo.swisstlm3d-strassen", "TRUE"),
        "rail": ("ch.swisstopo.swisstlm3d-eisenbahnnetz", "TRUE"),
        "forest": ("ch.swisstopo.swisstlm3d-wald", "TRUE"),
    }
    out: dict[str, np.ndarray] = {}
    for key, (layer, transparent) in specs.items():
        dest = cache_dir / f"wms_{key}_{bbox_key}.png"
        if not (dest.exists() and dest.stat().st_size > 0):
            url = (
                f"{WMS_BASE_URL}?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap"
                f"&LAYERS={layer}&STYLES=default&CRS=EPSG:2056"
                f"&BBOX={e0:.1f},{n0:.1f},{e1:.1f},{n1:.1f}"
                f"&WIDTH={res}&HEIGHT={res}&FORMAT=image/png&TRANSPARENT={transparent}"
            )
            print(f"  [WMS fetch] {layer} -> {dest.name}")
            req = urllib.request.Request(url, headers={"User-Agent": "RustToDust-SionBaker/1.0"})
            tmp = dest.with_suffix(".png.part")
            try:
                with urllib.request.urlopen(req, timeout=45) as resp:
                    tmp.write_bytes(resp.read())
                tmp.replace(dest)
            except Exception:
                if res > 2048:
                    fallback = acquire_wms_masks(cache_dir, e0, n0, e1, n1, 2048)
                    return {
                        k: zoom(v, (res / v.shape[0], res / v.shape[1], 1), order=1)
                        for k, v in fallback.items()
                    }
                raise
        out[key] = imagecodecs.png_decode(dest.read_bytes())
    return out


def rasterize_triangles_xz(tris_list: list[np.ndarray], res: int) -> np.ndarray:
    """Rasterize 3D (N, 3, 3) triangles projected to (X, Z) onto a (res, res) boolean mask."""
    mask = np.zeros((res, res), dtype=bool)
    if not tris_list:
        return mask
    tris = np.asarray(tris_list, dtype=np.float64)
    scale = (res - 1) / ARENA_SIZE_M
    px = (tris[:, :, 0] + HALF_EXTENT_M) * scale
    pz = (tris[:, :, 2] + HALF_EXTENT_M) * scale

    for i in range(len(tris)):
        x0, x1, x2 = px[i, 0], px[i, 1], px[i, 2]
        y0, y1, y2 = pz[i, 0], pz[i, 1], pz[i, 2]
        area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0)
        if abs(area) < 0.25:
            continue
        if area < 0.0:
            x1, x2 = x2, x1
            y1, y2 = y2, y1
        ix0 = max(0, int(math.floor(min(x0, x1, x2))))
        ix1 = min(res - 1, int(math.ceil(max(x0, x1, x2))))
        iy0 = max(0, int(math.floor(min(y0, y1, y2))))
        iy1 = min(res - 1, int(math.ceil(max(y0, y1, y2))))
        if ix1 < ix0 or iy1 < iy0:
            continue
        gx = np.arange(ix0, ix1 + 1, dtype=np.float64)[None, :] + 0.5
        gy = np.arange(iy0, iy1 + 1, dtype=np.float64)[:, None] + 0.5
        e0 = (x1 - x0) * (gy - y0) - (y1 - y0) * (gx - x0)
        e1 = (x2 - x1) * (gy - y1) - (y2 - y1) * (gx - x1)
        e2 = (x0 - x2) * (gy - y2) - (y0 - y2) * (gx - x2)
        inside = (e0 >= -0.05) & (e1 >= -0.05) & (e2 >= -0.05)
        mask[iy0 : iy1 + 1, ix0 : ix1 + 1] |= inside
    return mask


def smooth_fbm_2d(res: int, seed: int = 42) -> np.ndarray:
    """Deterministic multi-octave smooth value noise in [0, 1] without high-frequency PNG-bloating grain."""
    rng = np.random.default_rng(seed)
    acc = np.zeros((res, res), dtype=np.float32)
    weights = [(16, 0.45), (48, 0.30), (128, 0.17), (320, 0.08)]
    for grid_n, w in weights:
        coarse = rng.random((grid_n, grid_n), dtype=np.float32)
        up = zoom(coarse, res / grid_n, order=1)[:res, :res]
        if up.shape != (res, res):
            pad = np.zeros((res, res), dtype=np.float32)
            pad[: up.shape[0], : up.shape[1]] = up
            up = pad
        acc += up * w
    acc = (acc - acc.min()) / max(1e-6, float(acc.max() - acc.min()))
    return acc


def build_terrain_surface_texture(
    dem_asl: np.ndarray,
    base_elev: float,
    wms_masks: dict[str, np.ndarray] | None,
    fp_res_tris: list[np.ndarray],
    fp_ind_tris: list[np.ndarray],
    fp_fort_tris: list[np.ndarray],
    tlm_gdb: Path | None = None,
    center_e: float = DEFAULT_CENTER_E,
    center_n: float = DEFAULT_CENTER_N,
) -> tuple[bytes, bytes]:
    """
    Synthesize 4096x4096 RGB surface albedo PNG and 2048x2048 RGBA8 surface class mask PNG
    (R=rock_cliff, G=grass_vineyard, B=urban_paving/asphalt, A=water_channel).
    """
    res = dem_asl.shape[0]
    px_m = ARENA_SIZE_M / (res - 1)  # 0.75m/px @ 4096
    elev_rel = dem_asl - base_elev

    # DEM slope & aspect (row increases South, col increases East)
    dem_smooth = gaussian_filter(dem_asl, sigma=0.75)
    gy, gx = np.gradient(dem_smooth, px_m)
    slope = np.hypot(gx, gy)
    normal_y = 1.0 / np.sqrt(1.0 + slope * slope)

    fbm = smooth_fbm_2d(res, seed=2056)
    fbm2 = smooth_fbm_2d(res, seed=1120)

    # 1. Vibrant Section 6.5 Valais meadow / hillside emerald & terraced vineyards
    hill_t = np.clip((elev_rel - 10.0) / 85.0, 0.0, 1.0)
    valley_col = np.array([0.18, 0.38, 0.11], dtype=np.float32)
    hill_col = np.array([0.14, 0.32, 0.09], dtype=np.float32)
    rgb = valley_col * (1.0 - hill_t[..., None]) + hill_col * hill_t[..., None]
    rgb += (fbm[..., None] - 0.5) * np.array([0.05, 0.07, 0.03], dtype=np.float32)

    # Load swissTLM3D urban, green, vineyard & road layers inside the 3km arena
    parking_mask = np.zeros((res, res), dtype=bool)
    plaza_mask = np.zeros((res, res), dtype=bool)
    civic_yard_mask = np.zeros((res, res), dtype=bool)
    fort_yard_mask = np.zeros((res, res), dtype=bool)
    urban_green_mask = np.zeros((res, res), dtype=bool)
    reben_mask = np.zeros((res, res), dtype=bool)
    siedlung_mask = np.zeros((res, res), dtype=bool)
    tlm_forest_mask = np.zeros((res, res), dtype=bool)
    tlm_road_mask = np.zeros((res, res), dtype=bool)
    tlm_road_sw_mask = np.zeros((res, res), dtype=bool)
    runway_mask = np.zeros((res, res), dtype=bool)

    if tlm_gdb is not None and tlm_gdb.exists():
        import pyogrio.raw
        bbox = (center_e - HALF_EXTENT_M, center_n - HALF_EXTENT_M, center_e + HALF_EXTENT_M, center_n + HALF_EXTENT_M)

        def _poly_bool(geoms, vals, codes: set[int]) -> np.ndarray:
            arr = np.zeros((res, res), dtype=np.float32)
            _rasterize_polygons_into(
                geoms, vals, arr, center_e, center_n, HALF_EXTENT_M, res, px_m,
                {c: 1.0 for c in codes}, mode="max",
            )
            return arr > 0.5

        _, _, vk_g, vk_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_VERKEHRSAREAL", bbox=bbox, columns=["OBJEKTART"])
        parking_mask = _poly_bool(vk_g, vk_f[0], {5, 6, 7, 10})
        plaza_mask = _poly_bool(vk_g, vk_f[0], {8})

        _, _, vkb_g, vkb_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_VERKEHRSBAUTE_PLY", bbox=bbox, columns=["OBJEKTART"])
        runway_mask = _poly_bool(vkb_g, vkb_f[0], {6})
        plaza_mask |= _poly_bool(vkb_g, vkb_f[0], {4})

        _, _, na_g, na_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_NUTZUNGSAREAL", bbox=bbox, columns=["OBJEKTART"])
        civic_yard_mask = _poly_bool(na_g, na_f[0], {0, 4, 5, 9, 10, 14, 19, 21, 23, 25})
        fort_yard_mask = _poly_bool(na_g, na_f[0], {7, 11})
        urban_green_mask = _poly_bool(na_g, na_f[0], {6, 15, 16, 17, 18})
        reben_mask = _poly_bool(na_g, na_f[0], {17})

        _, _, sp_g, sp_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_SPORTBAUTE_PLY", bbox=bbox, columns=["OBJEKTART"])
        sports_turf = _poly_bool(sp_g, sp_f[0], {0})
        urban_green_mask |= sports_turf

        _, _, sn_g, sn_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_SIEDLUNGSNAME", bbox=bbox, columns=["OBJEKTART"])
        siedlung_mask = _poly_bool(sn_g, sn_f[0], {2, 3})

        _, _, bb_g, bb_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_BODENBEDECKUNG", bbox=bbox, columns=["OBJEKTART"])
        tlm_forest_mask = _poly_bool(bb_g, bb_f[0], {6, 12, 13, 14})
        urban_green_mask |= tlm_forest_mask

        m_st, _, st_g, st_f = pyogrio.raw.read(
            str(tlm_gdb), layer="TLM_STRASSE", bbox=bbox, columns=["OBJEKTART", "KUNSTBAUTE", "BELAGSART"]
        )
        st_idx = {str(name): i for i, name in enumerate(m_st["fields"])}
        _rasterize_road_lines_into(
            st_g, st_f[st_idx["OBJEKTART"]], st_f[st_idx["KUNSTBAUTE"]], st_f[st_idx["BELAGSART"]],
            tlm_road_mask, tlm_road_sw_mask,
            center_e, center_n, HALF_EXTENT_M, res, px_m,
        )

    # Terraced Vineyard Ground Enhancement (TLM_NUTZUNGSAREAL == 17 Reben)
    terrace_wave = 0.5 + 0.5 * np.sin(dem_asl * 1.45 + fbm2 * 1.6)
    vine_loam = np.array([0.12, 0.21, 0.08], dtype=np.float32)
    vine_strip = np.array([0.25, 0.45, 0.12], dtype=np.float32)
    if np.any(reben_mask):
        reben_soft = gaussian_filter(reben_mask.astype(np.float32), sigma=1.2)
        vine_tex = vine_loam * (1.0 - terrace_wave[..., None]) + vine_strip * terrace_wave[..., None]
        vine_tex += (fbm[..., None] - 0.5) * 0.035
        rgb = rgb * (1.0 - reben_soft[..., None] * 0.92) + vine_tex * (reben_soft[..., None] * 0.92)
    else:
        south_facing = np.clip((-gy - 0.05) / 0.35, 0.0, 1.0)
        vine_band = np.clip((elev_rel - 14.0) / 18.0, 0.0, 1.0) * np.clip((260.0 - elev_rel) / 60.0, 0.0, 1.0)
        vine_slope = np.clip((slope - 0.10) / 0.18, 0.0, 1.0) * np.clip((0.68 - slope) / 0.25, 0.0, 1.0)
        vine_w = south_facing * vine_band * vine_slope * (0.30 + 0.60 * terrace_wave)
        vine_tex = vine_loam * (1.0 - terrace_wave[..., None]) + vine_strip * terrace_wave[..., None]
        rgb = rgb * (1.0 - vine_w[..., None] * 0.80) + vine_tex * (vine_w[..., None] * 0.80)

    # Forest floor tint from TLM Wald + WMS Wald (Section 6.5 deep emerald)
    forest_mask = tlm_forest_mask.copy()
    if wms_masks and "forest" in wms_masks:
        forest_mask |= wms_masks["forest"][..., 3] > 60
    if np.any(forest_mask):
        forest_soft = gaussian_filter(forest_mask.astype(np.float32), sigma=2.0)
        forest_col = np.array([0.06, 0.19, 0.06], dtype=np.float32) + (fbm2[..., None] - 0.5) * 0.03
        rgb = rgb * (1.0 - forest_soft[..., None] * 0.84) + forest_col * (forest_soft[..., None] * 0.84)

    # 2. Constructed Sion Urban Ground Plane (yards, plazas, parking, sidewalks & courtyards)
    mask_res = rasterize_triangles_xz(fp_res_tris, res)
    mask_ind = rasterize_triangles_xz(fp_ind_tris, res)
    mask_fort = rasterize_triangles_xz(fp_fort_tris, res)
    all_bldg_mask = mask_res | mask_ind | mask_fort

    # Widened concrete sidewalk aprons (10-14 px inside urban quarters, tighter outside)
    in_urban = siedlung_mask & (~urban_green_mask)
    apron_urban = binary_dilation(mask_res | mask_fort, iterations=11) | binary_dilation(mask_ind, iterations=13)
    apron_rural = binary_dilation(all_bldg_mask, iterations=5)
    apron_mask = ((apron_urban & in_urban) | (apron_rural & (~urban_green_mask))) & (normal_y > 0.85)

    # Enclosed courtyard infill inside non-park urban blocks between streets & buildings
    courtyard_seed = (apron_mask | tlm_road_sw_mask | tlm_road_mask) & in_urban
    courtyard_mask = binary_closing(courtyard_seed, structure=np.ones((21, 21))) & in_urban & (normal_y > 0.86)

    # Paved concrete/stone urban yards (schools, barracks, commercial/civic, plazas, courtyards)
    sidewalk_courtyard_bool = (
        apron_mask | courtyard_mask | tlm_road_sw_mask | plaza_mask | (civic_yard_mask & (~urban_green_mask))
    ) & (normal_y > 0.82)
    sidewalk_soft = gaussian_filter(sidewalk_courtyard_bool.astype(np.float32), sigma=1.1)

    # Concrete sidewalk / light granite plaza ~(138, 135, 130) sRGB; civic yards ~(124, 123, 120)
    sidewalk_col = np.array([0.541, 0.529, 0.510], dtype=np.float32) + (fbm[..., None] - 0.5) * 0.035
    civic_col = np.array([0.486, 0.482, 0.471], dtype=np.float32) + (fbm2[..., None] - 0.5) * 0.03
    yard_t = gaussian_filter((civic_yard_mask & (~apron_mask) & (~plaza_mask)).astype(np.float32), sigma=1.2)
    paver_col = sidewalk_col * (1.0 - yard_t[..., None]) + civic_col * yard_t[..., None]
    rgb = rgb * (1.0 - sidewalk_soft[..., None] * 0.94) + paver_col * (sidewalk_soft[..., None] * 0.94)

    # Stone-paver plazas (TLM_VERKEHRSAREAL == 8, e.g. Planta / Midi) ~(136, 134, 128) sRGB
    if np.any(plaza_mask):
        plaza_soft = gaussian_filter(plaza_mask.astype(np.float32), sigma=0.9)
        plaza_col = np.array([0.533, 0.525, 0.502], dtype=np.float32) + (fbm[..., None] - 0.5) * 0.025
        rgb = rgb * (1.0 - plaza_soft[..., None] * 0.95) + plaza_col * (plaza_soft[..., None] * 0.95)

    # Historic fortress courtyards (Valere / Tourbillon TLM_NUTZUNGSAREAL == 7, 11)
    if np.any(fort_yard_mask):
        fort_y_soft = gaussian_filter((fort_yard_mask & (normal_y > 0.78)).astype(np.float32), sigma=1.2)
        fort_col = np.array([0.44, 0.41, 0.36], dtype=np.float32) + (fbm[..., None] - 0.5) * 0.03
        rgb = rgb * (1.0 - fort_y_soft[..., None] * 0.85) + fort_col * (fort_y_soft[..., None] * 0.85)

    # Paved airport runways & taxiways (TLM_VERKEHRSBAUTE_PLY == 6)
    runway_soft = np.zeros((res, res), dtype=np.float32)
    if np.any(runway_mask):
        runway_soft = gaussian_filter(runway_mask.astype(np.float32), sigma=0.7)
        runway_col = np.array([0.30, 0.31, 0.33], dtype=np.float32) + (fbm2[..., None] - 0.5) * 0.025
        rgb = rgb * (1.0 - runway_soft[..., None] * 0.95) + runway_col * (runway_soft[..., None] * 0.95)

    # Parking bays (TLM_VERKEHRSAREAL 5, 6, 7, 10) ~(84, 86, 90) sRGB + subtle bay line modulation
    parking_soft = np.zeros((res, res), dtype=np.float32)
    if np.any(parking_mask):
        parking_soft = gaussian_filter(parking_mask.astype(np.float32), sigma=0.8)
        coord_m = np.arange(res, dtype=np.float32) * px_m
        bay_x = (np.abs(np.sin(coord_m * (math.pi / 2.5))) > 0.94).astype(np.float32)[None, :]
        bay_z = (np.abs(np.sin(coord_m * (math.pi / 5.0))) > 0.96).astype(np.float32)[:, None]
        bay_lines = np.clip(np.maximum(bay_x, bay_z), 0.0, 1.0) * 0.045
        park_col = np.array([0.329, 0.337, 0.353], dtype=np.float32) + bay_lines[..., None]
        rgb = rgb * (1.0 - parking_soft[..., None] * 0.95) + park_col * (parking_soft[..., None] * 0.95)

    # 3. Railway yard ballast corridor
    rail_ch = np.zeros((res, res), dtype=np.float32)
    if wms_masks and "rail" in wms_masks:
        rail_alpha = wms_masks["rail"][..., 3] > 50
        rail_corridor = binary_dilation(rail_alpha, iterations=4)
        rail_ch = gaussian_filter(rail_corridor.astype(np.float32), sigma=1.2)
        rail_col = np.array([0.31, 0.29, 0.27], dtype=np.float32)
        rgb = rgb * (1.0 - rail_ch[..., None] * 0.85) + rail_col * (rail_ch[..., None] * 0.85)

    # 4. Steep alpine limestone cliff faces (Valere / Tourbillon / escarpments; shielded under forest polygons matching outer shader)
    forest_shield = forest_soft if np.any(forest_mask) else 0.0
    cliff_t = np.clip((0.88 - normal_y) / (0.88 - 0.72), 0.0, 1.0) * (1.0 - forest_shield * 0.85)
    strata = 0.5 + 0.5 * np.sin(dem_asl * 0.85 + fbm * 3.0)
    cliff_col = (
        np.array([0.46, 0.45, 0.43], dtype=np.float32)
        + (strata[..., None] - 0.5) * np.array([0.07, 0.07, 0.06], dtype=np.float32)
        + (fbm2[..., None] - 0.5) * 0.04
    )
    rgb = rgb * (1.0 - cliff_t[..., None]) + cliff_col * cliff_t[..., None]

    # 5. Shared water authority + dressed Valais stone bank walls on VERLAUF==100 canals (La Sionne)
    water_mask, open_stream_bed, open_stream_dist_m = _compute_water_masks(
        dem_asl, base_elev, wms_masks, tlm_gdb, None, center_e, center_n, res
    )
    bank_wall_mask = (~water_mask) & (open_stream_dist_m <= 6.2) & (normal_y < 0.90)
    bank_wall_t = gaussian_filter(bank_wall_mask.astype(np.float32), sigma=0.55) if np.any(bank_wall_mask) else np.zeros((res, res), dtype=np.float32)

    # 6. Crisp RSTR-aligned cool dark charcoal roadways ~(52, 54, 58) sRGB with zero grass bleed
    road_total = np.zeros((res, res), dtype=np.float32)
    if np.any(tlm_road_mask):
        road_total = np.maximum(road_total, gaussian_filter(tlm_road_mask.astype(np.float32), sigma=0.35))
    if wms_masks and "roads" in wms_masks:
        r_rgba = wms_masks["roads"]
        r_alpha = r_rgba[..., 3] > 80
        wms_road_soft = gaussian_filter(r_alpha.astype(np.float32), sigma=0.45)
        road_total = np.maximum(road_total, wms_road_soft)
    road_total = np.clip(road_total, 0.0, 1.0)

    # Zero asphalt/sidewalk/building bleed inside water channels & stone canal walls
    water_ch = np.clip(
        np.maximum(water_mask.astype(np.float32), gaussian_filter(water_mask.astype(np.float32), sigma=0.55)),
        0.0, 1.0,
    ) if np.any(water_mask) else np.zeros((res, res), dtype=np.float32)
    canal_keepout = np.clip(np.maximum(water_ch, bank_wall_t), 0.0, 1.0)
    road_total = road_total * (1.0 - canal_keepout)
    sidewalk_soft = sidewalk_soft * (1.0 - canal_keepout)

    road_charcoal = np.array([0.204, 0.212, 0.227], dtype=np.float32)
    rgb = rgb * (1.0 - road_total[..., None] * 0.96) + road_charcoal * (road_total[..., None] * 0.96)

    if np.any(bank_wall_mask):
        ashlar = 0.5 + 0.5 * np.sin(dem_asl * 3.8 + fbm * 2.4)
        stone_wall_col = (
            np.array([0.43, 0.41, 0.38], dtype=np.float32)
            + (ashlar[..., None] - 0.5) * np.array([0.07, 0.06, 0.05], dtype=np.float32)
            + (fbm2[..., None] - 0.5) * 0.03
        )
        rgb = rgb * (1.0 - bank_wall_t[..., None] * 0.94) + stone_wall_col * (bank_wall_t[..., None] * 0.94)

    if np.any(water_mask):
        bank_mask = binary_dilation(water_mask, iterations=4) & (~water_mask) & (~bank_wall_mask)
        bank_soft = gaussian_filter(bank_mask.astype(np.float32), sigma=1.0) * (1.0 - road_total) * (1.0 - bank_wall_t)
        bank_col = np.array([0.44, 0.42, 0.37], dtype=np.float32)
        rgb = rgb * (1.0 - bank_soft[..., None] * 0.80) + bank_col * (bank_soft[..., None] * 0.80)

        water_col = np.array([0.13, 0.27, 0.34], dtype=np.float32) + (fbm[..., None] - 0.5) * 0.03
        rgb = rgb * (1.0 - water_ch[..., None] * 0.97) + water_col * (water_ch[..., None] * 0.97)

    # Darken slightly under exact building footprints for subtle ambient grounding
    bldg_under = all_bldg_mask & (normal_y > 0.75) & (~water_mask) & (~bank_wall_mask)
    rgb[bldg_under] *= 0.88

    # Build 2048x2048 RGBA8 surface class mask:
    # R = rock_cliff (includes dressed Valais stone canal walls)
    # G = vegetated green (grass / park / forest / vineyard; 0 on urban paving / road / bldg / water / canal walls)
    # B = urban paving vs road asphalt (0 inside water & stone canal walls)
    # A = water_channel (crisp 255 inside open waterways & La Sionne canal)
    bldg_excl = binary_dilation(all_bldg_mask & (normal_y > 0.72), iterations=1).astype(np.float32) * (1.0 - canal_keepout)
    asphalt_road = np.clip(np.maximum(bldg_excl, np.maximum(road_total, np.maximum(parking_soft, np.maximum(runway_soft, rail_ch)))) * (1.0 - canal_keepout), 0.0, 1.0)
    urban_paving = np.clip(np.maximum(sidewalk_soft, fort_y_soft if np.any(fort_yard_mask) else 0.0) * (1.0 - asphalt_road) * (1.0 - canal_keepout), 0.0, 1.0)
    rock_cliff = np.clip(np.maximum(cliff_t, bank_wall_t), 0.0, 1.0)
    step = max(1, res // SURFACE_MASK_RES)
    def _ds(arr: np.ndarray) -> np.ndarray:
        return arr.reshape(SURFACE_MASK_RES, step, SURFACE_MASK_RES, step).mean(axis=(1, 3)) if step > 1 else arr
    rock_ds = _ds(rock_cliff)
    water_ds = _ds(water_ch)
    asph_ds = _ds(asphalt_road)
    pav_ds = _ds(urban_paving)
    bldg_ds = _ds(bldg_excl)
    canal_ds = _ds(canal_keepout)
    is_asph_ds = asph_ds >= 0.45
    is_pav_ds = (pav_ds >= 0.45) & (~is_asph_ds)
    asph_b_ds = np.where(is_asph_ds, np.clip(0.80 + 0.14 * asph_ds, 0.80, 0.94), asph_ds * 0.40)
    pav_b_ds = np.where(is_pav_ds, np.clip(pav_ds * 0.48, 0.34, 0.48), pav_ds * 0.30)
    b_ds = np.clip(np.maximum(asph_b_ds, pav_b_ds) * (1.0 - np.clip(canal_ds * 1.4, 0.0, 1.0)), 0.0, 1.0)
    g_ds = np.clip((1.0 - rock_ds) * (1.0 - water_ds) * (1.0 - np.maximum(asph_ds, pav_ds)) * (1.0 - bldg_ds) * (1.0 - canal_ds), 0.0, 1.0)
    g_ds[is_asph_ds | is_pav_ds] = 0.0
    mask_ds = np.stack([rock_ds, g_ds, b_ds, water_ds], axis=-1)
    mask_u8 = np.clip(np.round(mask_ds * 255.0), 0, 255).astype(np.uint8)
    mask_png_bytes = imagecodecs.png_encode(mask_u8, level=9)
    if len(mask_png_bytes) > 2_500_000:
        mask_u8 = (mask_u8 & 0xFC)
        mask_png_bytes = imagecodecs.png_encode(mask_u8, level=9)

    rgb_u8 = np.clip(np.round(rgb * 255.0), 0, 255).astype(np.uint8)
    png_bytes = imagecodecs.png_encode(rgb_u8, level=9)
    if len(png_bytes) >= MAX_SURFACE_PNG_BYTES:
        # Mild bit-depth quantization (7-bit per channel) preserves smooth gradients while halving PNG size
        rgb_u8 = (rgb_u8 & 0xFE)
        png_bytes = imagecodecs.png_encode(rgb_u8, level=9)
    if len(png_bytes) >= MAX_SURFACE_PNG_BYTES:
        rgb_u8 = (rgb_u8 & 0xFC)
        png_bytes = imagecodecs.png_encode(rgb_u8, level=9)
    return png_bytes, mask_png_bytes


def load_ground_heightmap_05m(
    out_dir: Path,
    cache_dir: Path,
    existing_meta: dict | None = None,
    center_e: float = DEFAULT_CENTER_E,
    center_n: float = DEFAULT_CENTER_N,
) -> tuple[np.ndarray, Path]:
    """
    Load the 0.5m inner ground elevation grid without requiring retired `heightmap_05m.u16z`:
      1. Prefer legacy `heightmap_05m.u16z` only if it explicitly exists on disk.
      2. Next, use cached `swissalti3d_05m_hm.npy` (or stitch it once from cached
         `swissalti3d_2024_*.tif` via `build_heightmap` so all 4,312 building IDs and
         landmark `replaces_cga_bids` stay 100% deterministic with zero drift).
      3. Fallback: `lidar.smooth` from `h_c2_05m_cache.npz` padded to 6145x6145.
    Returns `(hm_float32, source_path)`.
    """
    hm_name = (existing_meta or {}).get("heightmapFile", "heightmap_05m.u16z")
    hm_path = out_dir / hm_name
    if hm_path.exists():
        return load_heightmap_u16z(hm_path), hm_path

    alti_npy = cache_dir / "swissalti3d_05m_hm.npy"
    if alti_npy.exists():
        arr = np.load(alti_npy)
        if arr.shape == (GRID_RES, GRID_RES):
            return arr.astype(np.float32, copy=False), alti_npy

    tif_map: dict[tuple[int, int], Path] = {}
    for tp in sorted(cache_dir.glob("swissalti3d_*_*-*_0.5_2056_5728.tif")):
        m = re.match(r"swissalti3d_\d{4}_(\d{4})-(\d{4})_", tp.name)
        if m:
            tif_map[(int(m.group(1)), int(m.group(2)))] = tp
    if len(tif_map) >= 16:
        e0_k = int(math.floor((center_e - HALF_EXTENT_M) / 1000.0))
        e1_k = int(math.floor((center_e + HALF_EXTENT_M) / 1000.0))
        n0_k = int(math.floor((center_n - HALF_EXTENT_M) / 1000.0))
        n1_k = int(math.floor((center_n + HALF_EXTENT_M) / 1000.0))
        needed_tifs = {
            (ek, nk): tif_map[(ek, nk)]
            for ek in range(e0_k, e1_k + 1)
            for nk in range(n0_k, n1_k + 1)
            if (ek, nk) in tif_map
        }
        if len(needed_tifs) == (e1_k - e0_k + 1) * (n1_k - n0_k + 1):
            print(f"[Sion CGA] Stitching cached swissALTI3D 0.5m DTM ({len(needed_tifs)} tiles) -> {alti_npy.name}...", flush=True)
            wms_masks = None
            try:
                wms_masks = acquire_wms_masks(
                    cache_dir,
                    center_e - HALF_EXTENT_M, center_n - HALF_EXTENT_M,
                    center_e + HALF_EXTENT_M, center_n + HALF_EXTENT_M,
                    SURFACE_TEX_RES,
                )
            except Exception:
                wms_masks = None
            hm_rel, _, _, _, _ = build_heightmap(
                needed_tifs, center_e, center_n, cache_dir=cache_dir, out_dir=out_dir, wms_masks=wms_masks
            )
            np.save(alti_npy, hm_rel.astype(np.float32, copy=False))
            return hm_rel.astype(np.float32, copy=False), alti_npy

    h_c2_cache = cache_dir / "swisssurface3d" / "h_c2_05m_cache.npz"
    if not h_c2_cache.exists():
        import bake_sion_streets_planar as bsp
        indexed_dir = cache_dir / "swisssurface3d" / "indexed_pts_v1"
        lidar = bsp.LidarGroundField.build_from_indexed(indexed_dir, fallback_hm=None, cache_path=h_c2_cache)
        smooth = lidar.smooth.astype(np.float32, copy=False)
    else:
        with np.load(h_c2_cache) as npz:
            smooth = npz["smooth"].astype(np.float32, copy=False)
    if smooth.shape[0] == GRID_RES - 1 and smooth.shape[1] == GRID_RES - 1:
        smooth = np.pad(smooth, ((0, 1), (0, 1)), mode="edge")
    return smooth, h_c2_cache


def _load_hm_any(path: Path) -> np.ndarray:
    suf = path.suffix.lower()
    if suf == ".npy":
        return np.load(path, mmap_mode="r")
    if suf == ".npz":
        with np.load(path) as npz:
            smooth = npz["smooth"].astype(np.float32, copy=False)
        if smooth.shape[0] == GRID_RES - 1 and smooth.shape[1] == GRID_RES - 1:
            smooth = np.pad(smooth, ((0, 1), (0, 1)), mode="edge")
        return smooth
    return load_heightmap_u16z(path)


def sample_heightmap(hm: np.ndarray, x: np.ndarray | float, z: np.ndarray | float) -> np.ndarray | float:
    res = hm.shape[0]
    fx = np.clip((np.asarray(x) + HALF_EXTENT_M) / CELL_SIZE_M, 0.0, res - 1.00001)
    fz = np.clip((np.asarray(z) + HALF_EXTENT_M) / CELL_SIZE_M, 0.0, res - 1.00001)
    ix = np.floor(fx).astype(np.int32)
    iz = np.floor(fz).astype(np.int32)
    tx = fx - ix
    tz = fz - iz
    h00 = hm[iz, ix]
    h10 = hm[iz, ix + 1]
    h01 = hm[iz + 1, ix]
    h11 = hm[iz + 1, ix + 1]
    return (h00 * (1.0 - tx) + h10 * tx) * (1.0 - tz) + (h01 * (1.0 - tx) + h11 * tx) * tz


# ---------------------------------------------------------------------------
# Coordinate conversion & geometry utilities
# ---------------------------------------------------------------------------
def enz_to_rtd(pts: np.ndarray, center_e: float, center_n: float, base_elev: float) -> np.ndarray:
    """EPSG:2056 (E, N, Z) -> RustToDust right-handed glTF (X=E-cE, Y=Z-base, Z=-(N-cN)). det=+1."""
    out = np.empty_like(pts, dtype=np.float64)
    out[:, 0] = pts[:, 0] - center_e
    out[:, 1] = pts[:, 2] - base_elev
    out[:, 2] = -(pts[:, 1] - center_n)
    return out


def newell_normal(pts: np.ndarray) -> np.ndarray:
    p0 = pts
    p1 = np.roll(pts, -1, axis=0)
    n = np.array(
        [
            np.sum((p0[:, 1] - p1[:, 1]) * (p0[:, 2] + p1[:, 2])),
            np.sum((p0[:, 2] - p1[:, 2]) * (p0[:, 0] + p1[:, 0])),
            np.sum((p0[:, 0] - p1[:, 0]) * (p0[:, 1] + p1[:, 1])),
        ],
        dtype=np.float64,
    )
    length = float(np.linalg.norm(n))
    return n / length if length > 1e-12 else np.array([0.0, 1.0, 0.0], dtype=np.float64)


def triangulate_polygon_3d(pts: np.ndarray) -> np.ndarray:
    """Triangulate a 3D simple polygon (N, 3) into (M, 3, 3) triangles preserving winding."""
    n_pts = len(pts)
    if n_pts == 3:
        return pts[None, :, :]
    if n_pts == 4:
        # Check convexity via normal consistency, split along shorter diagonal
        d02 = np.sum((pts[2] - pts[0]) ** 2)
        d13 = np.sum((pts[3] - pts[1]) ** 2)
        if d02 <= d13:
            return np.stack([pts[[0, 1, 2]], pts[[0, 2, 3]]], axis=0)
        return np.stack([pts[[1, 2, 3]], pts[[1, 3, 0]]], axis=0)

    # Project onto dominant plane for ear-clipping
    normal = newell_normal(pts)
    ref = np.array([1.0, 0.0, 0.0]) if abs(normal[0]) < 0.8 else np.array([0.0, 1.0, 0.0])
    u = np.cross(normal, ref)
    u /= np.linalg.norm(u)
    v = np.cross(normal, u)
    pts2 = np.column_stack([pts @ u, pts @ v])

    # Ensure CCW in 2D for ear-clipping test, track if flipped
    area2 = 0.0
    for i in range(n_pts):
        j = (i + 1) % n_pts
        area2 += pts2[i, 0] * pts2[j, 1] - pts2[j, 0] * pts2[i, 1]
    order = list(range(n_pts))
    if area2 < 0:
        order.reverse()

    tris_idx: list[tuple[int, int, int]] = []
    idx = list(order)
    guard = 0
    while len(idx) > 3 and guard < n_pts * n_pts:
        guard += 1
        ear_found = False
        m = len(idx)
        for k in range(m):
            ia, ib, ic = idx[(k - 1) % m], idx[k], idx[(k + 1) % m]
            a, b, c = pts2[ia], pts2[ib], pts2[ic]
            cross = (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0])
            if cross <= 1e-10:
                continue
            # Check if any other point lies inside triangle (a, b, c)
            inside = False
            for o in idx:
                if o in (ia, ib, ic):
                    continue
                p = pts2[o]
                c1 = (b[0] - a[0]) * (p[1] - a[1]) - (b[1] - a[1]) * (p[0] - a[0])
                c2 = (c[0] - b[0]) * (p[1] - b[1]) - (c[1] - b[1]) * (p[0] - b[0])
                c3 = (a[0] - c[0]) * (p[1] - c[1]) - (a[1] - c[1]) * (p[0] - c[0])
                if c1 >= -1e-9 and c2 >= -1e-9 and c3 >= -1e-9:
                    inside = True
                    break
            if not inside:
                tris_idx.append((ia, ib, ic) if area2 >= 0 else (ia, ic, ib))
                del idx[k]
                ear_found = True
                break
        if not ear_found:
            break
    if len(idx) == 3:
        ia, ib, ic = idx
        tris_idx.append((ia, ib, ic) if area2 >= 0 else (ia, ic, ib))
    if not tris_idx:
        # Fallback fan
        tris_idx = [(0, k, k + 1) for k in range(1, n_pts - 1)]
    return pts[np.array(tris_idx, dtype=np.int32)]


def rays_inside_solid(
    points: np.ndarray, normals: np.ndarray, solid_tris: np.ndarray, eps: float = 0.03
) -> np.ndarray:
    """
    For each query (point + eps*normal), test 3 rays against closed solid_tris (K,3,3) via Moller-Trumbore.
    Returns boolean mask: True if point+eps*normal is INSIDE solid (meaning normal points INWARD and must flip).
    """
    if len(solid_tris) < 4 or len(points) == 0:
        return np.zeros(len(points), dtype=bool)
    v0 = solid_tris[:, 0, :]  # (K, 3)
    e1 = solid_tris[:, 1, :] - v0
    e2 = solid_tris[:, 2, :] - v0
    origins = points + normals * eps  # (M, 3)

    ray_dirs = np.array(
        [
            [0.37139068, 0.21899573, 0.90226797],
            [-0.81239412, 0.41502134, 0.40984511],
            [0.29510421, -0.88142173, 0.36901342],
        ],
        dtype=np.float64,
    )

    votes = np.zeros(len(points), dtype=np.int32)
    # Process in chunks to keep peak memory tiny even for Basilique de Valere
    chunk = 256
    for d in ray_dirs:
        pvec = np.cross(d[None, :], e2)  # (K, 3)
        det = np.sum(e1 * pvec, axis=1)  # (K,)
        valid = np.abs(det) > 1e-10
        inv_det = np.zeros_like(det)
        inv_det[valid] = 1.0 / det[valid]
        q_e1 = e1[valid]
        q_e2 = e2[valid]
        q_v0 = v0[valid]
        q_pvec = pvec[valid]
        q_inv = inv_det[valid]
        if len(q_v0) == 0:
            continue
        for s in range(0, len(origins), chunk):
            orig = origins[s : s + chunk]  # (C, 3)
            tvec = orig[:, None, :] - q_v0[None, :, :]  # (C, K', 3)
            u = np.sum(tvec * q_pvec[None, :, :], axis=2) * q_inv[None, :]
            m = (u >= 0.0) & (u <= 1.0)
            qvec = np.cross(tvec, q_e1[None, :, :])
            v = np.sum(d[None, None, :] * qvec, axis=2) * q_inv[None, :]
            m &= (v >= 0.0) & (u + v <= 1.0)
            t = np.sum(q_e2[None, :, :] * qvec, axis=2) * q_inv[None, :]
            m &= t > 1e-5
            hits = m.sum(axis=1)
            votes[s : s + chunk] += (hits % 2).astype(np.int32)
    return votes >= 2


# ---------------------------------------------------------------------------
# Building classification for terrain surface masks
# ---------------------------------------------------------------------------
def classify_building_surface(objektart: str, name: str, ce: float, cn: float, ground_asl: float) -> str:
    nl = name.lower()
    if objektart in ("Sakrales Gebaeude", "Kapelle", "Sakraler Turm", "Mauer gross"):
        return "fortress"
    if any(k in nl for k in ("valère", "valere", "tourbillon", "basilique", "château", "chateau", "cathédral")):
        return "fortress"
    if 2594180.0 <= ce <= 2594650.0 and 1120180.0 <= cn <= 1120660.0 and ground_asl > 545.0:
        return "fortress"
    if objektart in ("Hochhaus", "Offenes Gebaeude", "Flugdach", "Unterirdisches Gebaeude", "Im Bau", "Lagertank", "Treibhaus"):
        return "industrial"
    return "residential"


def _triangulate_footprint_for_surface(poly: Polygon, y_val: float = 0.0) -> list[np.ndarray]:
    tris: list[np.ndarray] = []
    try:
        cdt = shapely.constrained_delaunay_triangles(poly)
    except Exception:
        return tris
    for tp in cdt.geoms:
        c = list(tp.exterior.coords)
        if len(c) >= 4:
            tris.append(np.array([
                [c[0][0], y_val, c[0][1]],
                [c[1][0], y_val, c[1][1]],
                [c[2][0], y_val, c[2][1]],
            ], dtype=np.float64))
    return tris


# ---------------------------------------------------------------------------
# Fast GLB exporter (indexed flat-shaded per material)
# ---------------------------------------------------------------------------
MATERIAL_SPECS: dict[str, tuple[tuple[float, float, float, float], float, float]] = {
    # name: ((r, g, b, a), metallic, roughness)
    "roof_terracotta": ((0.50, 0.16, 0.09, 1.0), 0.02, 0.74),
    "roof_fortress": ((0.19, 0.21, 0.24, 1.0), 0.05, 0.78),
    "roof_industrial": ((0.29, 0.32, 0.35, 1.0), 0.12, 0.80),
    "wall_plaster": ((0.76, 0.67, 0.55, 1.0), 0.00, 0.86),
    "wall_fortress": ((0.35, 0.31, 0.26, 1.0), 0.02, 0.90),
    "wall_industrial": ((0.48, 0.48, 0.46, 1.0), 0.08, 0.84),
    "foundation_stone": ((0.22, 0.20, 0.18, 1.0), 0.02, 0.93),
    "stone_trim": ((0.52, 0.48, 0.42, 1.0), 0.02, 0.86),
    "concrete_trim": ((0.42, 0.43, 0.44, 1.0), 0.06, 0.85),
    "window_glass": ((0.04, 0.07, 0.11, 1.0), 0.25, 0.12),
    "industrial_door": ((0.16, 0.19, 0.22, 1.0), 0.45, 0.55),
}


def export_glb(mat_tris: dict[str, list[np.ndarray]], out_path: Path, mesh_name: str) -> tuple[int, int]:
    out_path.parent.mkdir(parents=True, exist_ok=True)
    blob = bytearray()
    buffer_views = []
    accessors = []
    materials = []
    primitives = []

    total_tris = 0
    for mat_idx, (mat_name, tri_list) in enumerate(sorted(mat_tris.items())):
        if not tri_list:
            continue
        tris = np.asarray(tri_list, dtype=np.float32)  # (N, 3, 3)
        # Filter degenerate triangles
        e1 = tris[:, 1] - tris[:, 0]
        e2 = tris[:, 2] - tris[:, 0]
        cross = np.cross(e1, e2)
        nlen = np.linalg.norm(cross, axis=1)
        valid = nlen > 1e-6
        tris = tris[valid]
        if len(tris) == 0:
            continue
        n_face = (cross[valid] / nlen[valid, None]).astype(np.float32)

        total_tris += len(tris)
        raw_verts = tris.reshape(-1, 3)  # (N*3, 3)
        raw_norms = np.repeat(n_face, 3, axis=0)  # (N*3, 3)

        # Deduplicate vertices sharing identical (position, hard-surface normal)
        q_pos = np.round(raw_verts * 2000.0).astype(np.int64)
        q_nrm = np.round(raw_norms * 250.0).astype(np.int64)
        keys = np.ascontiguousarray(np.hstack([q_pos, q_nrm])).view(
            np.dtype((np.void, 6 * 8))
        ).ravel()
        _, uniq_idx, inv_idx = np.unique(keys, return_index=True, return_inverse=True)
        verts = np.ascontiguousarray(raw_verts[uniq_idx], dtype=np.float32)
        norms = np.ascontiguousarray(raw_norms[uniq_idx], dtype=np.float32)
        if len(verts) < 65535:
            indices = inv_idx.astype(np.uint16)
            idx_comp_type = pygltflib.UNSIGNED_SHORT
            idx_elem_bytes = 2
        else:
            indices = inv_idx.astype(np.uint32)
            idx_comp_type = pygltflib.UNSIGNED_INT
            idx_elem_bytes = 4

        # Position buffer view
        while len(blob) % 4 != 0:
            blob.append(0)
        pos_off = len(blob)
        blob.extend(verts.tobytes())
        pos_bv = len(buffer_views)
        buffer_views.append(pygltflib.BufferView(buffer=0, byteOffset=pos_off, byteLength=len(verts) * 12, target=pygltflib.ARRAY_BUFFER))
        pos_acc = len(accessors)
        accessors.append(
            pygltflib.Accessor(
                bufferView=pos_bv,
                componentType=pygltflib.FLOAT,
                count=len(verts),
                type=pygltflib.VEC3,
                min=verts.min(axis=0).tolist(),
                max=verts.max(axis=0).tolist(),
            )
        )

        # Normal buffer view
        nrm_off = len(blob)
        blob.extend(norms.tobytes())
        nrm_bv = len(buffer_views)
        buffer_views.append(pygltflib.BufferView(buffer=0, byteOffset=nrm_off, byteLength=len(norms) * 12, target=pygltflib.ARRAY_BUFFER))
        nrm_acc = len(accessors)
        accessors.append(
            pygltflib.Accessor(
                bufferView=nrm_bv,
                componentType=pygltflib.FLOAT,
                count=len(norms),
                type=pygltflib.VEC3,
            )
        )

        # Index buffer view
        while len(blob) % 4 != 0:
            blob.append(0)
        idx_off = len(blob)
        blob.extend(indices.tobytes())
        idx_bv = len(buffer_views)
        buffer_views.append(
            pygltflib.BufferView(
                buffer=0, byteOffset=idx_off, byteLength=len(indices) * idx_elem_bytes, target=pygltflib.ELEMENT_ARRAY_BUFFER
            )
        )
        idx_acc = len(accessors)
        accessors.append(
            pygltflib.Accessor(
                bufferView=idx_bv,
                componentType=idx_comp_type,
                count=len(indices),
                type=pygltflib.SCALAR,
            )
        )

        col, met, rough = MATERIAL_SPECS[mat_name]
        m_id = len(materials)
        materials.append(
            pygltflib.Material(
                name=mat_name,
                pbrMetallicRoughness=pygltflib.PbrMetallicRoughness(
                    baseColorFactor=list(col),
                    metallicFactor=met,
                    roughnessFactor=rough,
                ),
            )
        )
        primitives.append(
            pygltflib.Primitive(
                attributes=pygltflib.Attributes(POSITION=pos_acc, NORMAL=nrm_acc),
                indices=idx_acc,
                material=m_id,
            )
        )

    gltf = pygltflib.GLTF2(
        asset=pygltflib.Asset(version="2.0", generator="RustToDust Sion Map Baker"),
        scene=0,
        scenes=[pygltflib.Scene(nodes=[0])],
        nodes=[pygltflib.Node(mesh=0, name=mesh_name)],
        meshes=[pygltflib.Mesh(name=mesh_name, primitives=primitives)],
        materials=materials,
        buffers=[pygltflib.Buffer(byteLength=len(blob))],
        bufferViews=buffer_views,
        accessors=accessors,
    )
    gltf.set_binary_blob(bytes(blob))
    gltf.save_binary(str(out_path))
    return total_tris, out_path.stat().st_size


def export_collision_bin(
    tris_list: list[np.ndarray], out_path: Path, tx: int, tz: int
) -> tuple[int, int, int, list[float], list[float]]:
    """
    Export compact RCOL v1 binary static collision trimesh for Ymir.AddStaticMesh:
      Header (48 bytes LE):
        magic[4] = b"RCOL", uint32 version = 1, int32 tx, int32 tz,
        uint32 vertexCount, uint32 indexCount,
        float32[3] boundsMin, float32[3] boundsMax
      Payload:
        float32[vertexCount * 3] positions (X, Y, Z in arena glTF space)
        int32[indexCount] triangle indices (CCW outward)
    """
    out_path.parent.mkdir(parents=True, exist_ok=True)
    if not tris_list:
        raise RuntimeError(f"Cannot export empty collision bin for tile ({tx}, {tz})")

    tris = np.asarray(tris_list, dtype=np.float32)
    e1 = tris[:, 1] - tris[:, 0]
    e2 = tris[:, 2] - tris[:, 0]
    cross = np.cross(e1, e2)
    valid = np.linalg.norm(cross, axis=1) > 1e-5
    tris = tris[valid]
    if len(tris) == 0:
        raise RuntimeError(f"All collision triangles degenerate for tile ({tx}, {tz})")

    raw_verts = tris.reshape(-1, 3)
    # Position-only deduplication at 2mm grid (collision has no per-face normals)
    q_pos = np.round(raw_verts * 500.0).astype(np.int64)
    keys = np.ascontiguousarray(q_pos).view(np.dtype((np.void, 3 * 8))).ravel()
    _, uniq_idx, inv_idx = np.unique(keys, return_index=True, return_inverse=True)
    verts = np.ascontiguousarray(raw_verts[uniq_idx], dtype="<f4")
    indices = np.ascontiguousarray(inv_idx, dtype="<i4")

    # Drop degenerate indexed triangles after vertex snapping
    tri_idx = indices.reshape(-1, 3)
    non_deg = (tri_idx[:, 0] != tri_idx[:, 1]) & (tri_idx[:, 1] != tri_idx[:, 2]) & (tri_idx[:, 0] != tri_idx[:, 2])
    indices = np.ascontiguousarray(tri_idx[non_deg].ravel(), dtype="<i4")

    bmin = verts.min(axis=0).astype(float).tolist()
    bmax = verts.max(axis=0).astype(float).tolist()
    v_count = int(len(verts))
    i_count = int(len(indices))
    header = struct.pack(
        "<4sIiiII3f3f",
        b"RCOL",
        1,
        tx,
        tz,
        v_count,
        i_count,
        bmin[0], bmin[1], bmin[2],
        bmax[0], bmax[1], bmax[2],
    )
    out_path.write_bytes(header + verts.tobytes() + indices.tobytes())
    return v_count, i_count // 3, out_path.stat().st_size, [round(v, 3) for v in bmin], [round(v, 3) for v in bmax]


def _load_tlm_building_footprints(
    cache_dir: Path,
    cE: float,
    cN: float,
    e0: float,
    n0: float,
    e1: float,
    n1: float,
) -> list[dict]:
    """
    Load authoritative 2D building footprints from swissTLM3D `TLM_GEBAEUDE_FOOTPRINT`,
    convert to RTD XZ, clean via `_clean_polygon_2d(poly, min_area=4.0)`, deduplicate
    overlapping footprints (largest area wins), and sort deterministically by
    `(round(cx, 2), round(cz, 2), uuid)`.
    """
    import pyogrio.raw
    import shapely.wkb
    from shapely.affinity import affine_transform
    from shapely.strtree import STRtree

    tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
    if not tlm_gdb.exists():
        zip_path = cache_dir / "swisstlm3d_2026-02_2056_5728.gdb.zip"
        if zip_path.exists():
            with zipfile.ZipFile(zip_path, "r") as zf:
                zf.extractall(cache_dir)
    if not tlm_gdb.exists():
        raise RuntimeError(f"swissTLM3D GDB missing at {tlm_gdb}; cannot load TLM_GEBAEUDE_FOOTPRINT")

    print("[Sion Baker] Reading swissTLM3D TLM_GEBAEUDE_FOOTPRINT...")
    _, _, wkbs, flds = pyogrio.raw.read(
        str(tlm_gdb),
        layer="TLM_GEBAEUDE_FOOTPRINT",
        bbox=(e0, n0, e1, n1),
        columns=["UUID", "OBJEKTART", "NAME"],
    )

    raw_items: list[dict] = []
    for i in range(len(wkbs)):
        w = wkbs[i]
        if w is None:
            continue
        g = shapely.wkb.loads(w)
        if g is None or g.is_empty:
            continue
        g_rtd = affine_transform(shapely.force_2d(g), [1.0, 0.0, 0.0, -1.0, -cE, cN])
        geoms = list(g_rtd.geoms) if hasattr(g_rtd, "geoms") else [g_rtd]
        u = str(flds[0][i] or "").strip()
        if flds[1][i] is None:
            continue
        obj_int = int(flds[1][i])
        is_hero = 1 if u.upper() in cga_builder.HERO_LANDMARK_UUIDS else 0
        if (not is_hero) and obj_int not in TLM_BUILDING_OBJEKTART_WHITELIST:
            continue
        if obj_int not in TLM_OBJEKTART_INT_TO_STR:
            continue
        obj_str = TLM_OBJEKTART_INT_TO_STR[obj_int]
        nm = str(flds[2][i] or "").strip()
        for sub in geoms:
            if not isinstance(sub, Polygon) or sub.is_empty:
                continue
            cleaned = cga_builder._clean_polygon_2d(sub.simplify(0.08, preserve_topology=True), min_area=4.0)
            if cleaned is None:
                continue
            c = cleaned.centroid
            if not (-HALF_EXTENT_M + 2.0 <= c.x <= HALF_EXTENT_M - 2.0 and -HALF_EXTENT_M + 2.0 <= c.y <= HALF_EXTENT_M - 2.0):
                continue
            raw_items.append({
                "uuid": u,
                "obj_int": obj_int,
                "objektart": obj_str,
                "name": nm,
                "is_hero": is_hero,
                "poly": cleaned,
                "area": float(cleaned.area),
                "cx": float(c.x),
                "cz": float(c.y),
            })

    kept = _partition_tlm_footprints_zero_overlap(raw_items)
    print(f"  Loaded {len(raw_items)} raw TLM footprints -> {len(kept)} zero-overlap footprints")
    return kept


def _partition_tlm_footprints_zero_overlap(raw_items: list[dict]) -> list[dict]:
    """Enforce building-only whitelist and zero-overlap 2D partition over TLM footprints."""
    from shapely.strtree import STRtree

    filtered = [
        dict(it)
        for it in raw_items
        if (
            int(it.get("obj_int", -1)) in TLM_BUILDING_OBJEKTART_WHITELIST
            or (
                str(it.get("uuid", "")).upper() in cga_builder.HERO_LANDMARK_UUIDS
                and int(it.get("obj_int", -1)) in TLM_OBJEKTART_INT_TO_STR
            )
        )
    ]
    for it in filtered:
        if "is_hero" not in it:
            it["is_hero"] = 1 if str(it.get("uuid", "")).upper() in cga_builder.HERO_LANDMARK_UUIDS else 0
        if "area" not in it:
            it["area"] = float(it["poly"].area)
        if "cx" not in it or "cz" not in it:
            c = it["poly"].centroid
            it["cx"] = float(c.x)
            it["cz"] = float(c.y)

    # Deterministic priority: Hero landmarks first, then largest area, then spatial/UUID tie-break
    filtered.sort(key=lambda it: (-it["is_hero"], -it["area"], round(it["cx"], 2), round(it["cz"], 2), it["uuid"]))
    kept: list[dict] = []
    kept_polys: list[Polygon] = []
    kept_bounds: list[tuple[float, float, float, float]] = []
    grid_idx: dict[tuple[int, int], list[int]] = defaultdict(list)

    for it in filtered:
        p: Polygon = it["poly"]
        orig_area = float(it["area"])
        b = p.bounds
        gx0, gx1 = int(math.floor(b[0] / 32.0)), int(math.floor(b[2] / 32.0))
        gz0, gz1 = int(math.floor(b[1] / 32.0)), int(math.floor(b[3] / 32.0))
        seen_cands: set[int] = set()
        for gx in range(gx0, gx1 + 1):
            for gz in range(gz0, gz1 + 1):
                for ki in grid_idx.get((gx, gz), ()):
                    if ki in seen_cands:
                        continue
                    kb = kept_bounds[ki]
                    if kb[2] < b[0] or kb[0] > b[2] or kb[3] < b[1] or kb[1] > b[3]:
                        continue
                    seen_cands.add(ki)

        blockers = [kept_polys[ki] for ki in seen_cands if p.intersects(kept_polys[ki])]
        if blockers:
            u_blk = unary_union(blockers)
            if float(p.intersection(u_blk).area) > 0.01:
                rem = p.difference(u_blk)
                rem_geoms = list(rem.geoms) if hasattr(rem, "geoms") else [rem]
                cands: list[Polygon] = []
                for g in rem_geoms:
                    if not isinstance(g, Polygon) or g.is_empty:
                        continue
                    cg = cga_builder._clean_polygon_2d(g, min_area=4.0)
                    if cg is None:
                        continue
                    if (2.0 * cg.area / max(1e-6, cg.length)) < 0.65:
                        continue
                    cands.append(cg)
                if not cands:
                    continue
                p = max(cands, key=lambda g: g.area)
                if p.area < 12.0 and p.area < 0.45 * orig_area:
                    continue
                # Post-clean re-difference guard: ensure _clean_polygon_2d never re-expanded into u_blk
                if float(p.intersection(u_blk).area) > 0.05:
                    rem2 = p.difference(u_blk)
                    rem2_geoms = list(rem2.geoms) if hasattr(rem2, "geoms") else [rem2]
                    cands2 = [g for g in rem2_geoms if isinstance(g, Polygon) and not g.is_empty and g.is_valid and g.area >= 4.0]
                    if not cands2:
                        continue
                    p = max(cands2, key=lambda g: g.area)
                    if p.area < 12.0 and p.area < 0.45 * orig_area:
                        continue
                c_new = p.centroid
                it["poly"] = p
                it["area"] = float(p.area)
                it["cx"] = float(c_new.x)
                it["cz"] = float(c_new.y)
                b = p.bounds

        ki_new = len(kept)
        kept.append(it)
        kept_polys.append(p)
        kept_bounds.append(b)
        gx0_n, gx1_n = int(math.floor(b[0] / 32.0)), int(math.floor(b[2] / 32.0))
        gz0_n, gz1_n = int(math.floor(b[1] / 32.0)), int(math.floor(b[3] / 32.0))
        for gx in range(gx0_n, gx1_n + 1):
            for gz in range(gz0_n, gz1_n + 1):
                grid_idx[(gx, gz)].append(ki_new)

    # City-wide post-partition invariant assert: zero overlapping building polygons (> 0.25 m^2)
    if len(kept_polys) >= 2:
        tree = STRtree(kept_polys)
        pairs = tree.query(kept_polys, predicate="intersects")
        max_ov = 0.0
        for ia, ib in zip(pairs[0].tolist(), pairs[1].tolist()):
            if ia < ib:
                ov = float(kept_polys[ia].intersection(kept_polys[ib]).area)
                if ov > max_ov:
                    max_ov = ov
        assert max_ov <= 0.25, f"TLM zero-overlap partition violated: max_ov={max_ov:.4f} m^2"

    kept.sort(key=lambda it: (round(it["cx"], 2), round(it["cz"], 2), it["uuid"]))
    return kept


def _split_staggered_hillside_footprint(
    rec: dict,
    pts: np.ndarray,
    terrain_min_y: float,
    terrain_max_y: float,
) -> list[tuple[dict, np.ndarray]]:
    """Split a consolidated non-hero hillside TLM footprint into disjoint sub-buildings
    when its LiDAR roof cloud contains >= 2 distinct vertical terrace clusters (>= 4.0m step).
    """
    from shapely.geometry import LineString
    from shapely.ops import polygonize

    u_up = str(rec.get("uuid", "")).upper()
    if u_up in cga_builder.HERO_LANDMARK_UUIDS:
        return [(rec, pts)]
    if (terrain_max_y - terrain_min_y) < 4.0 or len(pts) < 24:
        return [(rec, pts)]
    if float(np.percentile(pts[:, 1], 90) - np.percentile(pts[:, 1], 10)) < 5.5:
        return [(rec, pts)]

    fp: Polygon = rec["poly"]
    m_in = shapely.contains_xy(fp, pts[:, 0], pts[:, 2])
    pts_in = pts[m_in]
    if len(pts_in) < 24:
        return [(rec, pts)]

    # 1.0m occupied LiDAR roof cells
    ix = np.floor(pts_in[:, 0]).astype(np.int64)
    iz = np.floor(pts_in[:, 2]).astype(np.int64)
    keys = (ix << 32) | (iz & 0xFFFFFFFF)
    order = np.lexsort((pts_in[:, 1], keys))
    ks = keys[order]
    ps = pts_in[order]
    chg = np.empty(len(ks), dtype=bool)
    chg[0] = True
    chg[1:] = ks[1:] != ks[:-1]
    starts = np.nonzero(chg)[0]
    ends = np.append(starts[1:], len(ks))
    counts = ends - starts
    cell_x = np.add.reduceat(ps[:, 0], starts) / counts
    cell_z = np.add.reduceat(ps[:, 2], starts) / counts
    cell_y = ps[starts + (counts >> 1), 1]

    if len(cell_y) < 40:
        return [(rec, pts)]

    # 1D height clustering of 1.0m cells: find contiguous 1.0m height-bin modes (>= 3 cells/bin)
    # separated by empty/sparse valleys, then merge any adjacent modes closer than 4.0m in median Y.
    y_min_b = int(math.floor(float(cell_y.min())))
    y_max_b = int(math.floor(float(cell_y.max())))
    n_bins = y_max_b - y_min_b + 1
    bin_idx = np.floor(cell_y).astype(np.int64) - y_min_b
    bin_cnt = np.bincount(bin_idx, minlength=n_bins)

    # First check direct sorted gap >= 4.0m; if none, use dense-bin mode separation (>= 3 cells/bin)
    y_ord = np.argsort(cell_y)
    y_sorted = cell_y[y_ord]
    direct_gaps = np.nonzero(np.diff(y_sorted) >= 4.0)[0]
    clusters_idx: list[np.ndarray] = []
    if len(direct_gaps) > 0:
        cuts = [0] + (direct_gaps + 1).tolist() + [len(y_sorted)]
        for a_i, b_i in zip(cuts[:-1], cuts[1:]):
            clusters_idx.append(y_ord[a_i:b_i])
    else:
        dense = bin_cnt >= 3
        modes: list[tuple[int, int]] = []
        bi = 0
        while bi < n_bins:
            if dense[bi]:
                bj = bi
                while bj + 1 < n_bins and dense[bj + 1]:
                    bj += 1
                modes.append((bi, bj))
                bi = bj + 1
            else:
                bi += 1
        if len(modes) >= 2:
            mode_meds = [
                float(np.median(cell_y[(bin_idx >= m0) & (bin_idx <= m1)]))
                for m0, m1 in modes
            ]
            # Merge adjacent modes whose medians are < 4.0m apart
            merged_modes: list[list[float]] = [[mode_meds[0]]]
            for mm in mode_meds[1:]:
                if mm - merged_modes[-1][-1] < 4.0:
                    merged_modes[-1].append(mm)
                else:
                    merged_modes.append([mm])
            if len(merged_modes) >= 2:
                centers = np.array([float(np.mean(g)) for g in merged_modes], dtype=np.float64)
                nearest = np.argmin(np.abs(cell_y[:, None] - centers[None, :]), axis=1)
                for ci in range(len(centers)):
                    idx_c = np.nonzero(nearest == ci)[0]
                    if len(idx_c) > 0:
                        clusters_idx.append(idx_c)

    # Keep clusters with >= 20 m^2 (>= 20 1.0m cells) of support
    clusters_idx = [c for c in clusters_idx if len(c) >= 20]
    if len(clusters_idx) < 2:
        return [(rec, pts)]

    # Verify adjacent surviving clusters still have >= 4.0m median vertical separation
    clusters_idx.sort(key=lambda c: float(np.median(cell_y[c])))
    merged_cl: list[np.ndarray] = [clusters_idx[0]]
    for c_next in clusters_idx[1:]:
        if float(np.median(cell_y[c_next])) - float(np.median(cell_y[merged_cl[-1]])) < 4.0:
            merged_cl[-1] = np.concatenate([merged_cl[-1], c_next])
        else:
            merged_cl.append(c_next)
    if len(merged_cl) < 2:
        return [(rec, pts)]

    # Collect exterior edge normals of fp for architectural snapping
    ext_coords = list(fp.exterior.coords)
    edge_normals: list[np.ndarray] = []
    for ei in range(len(ext_coords) - 1):
        dx = float(ext_coords[ei + 1][0] - ext_coords[ei][0])
        dz = float(ext_coords[ei + 1][1] - ext_coords[ei][1])
        elen = math.hypot(dx, dz)
        if elen >= 1.0:
            edge_normals.append(np.array([-dz / elen, dx / elen], dtype=np.float64))

    bx0, bz0, bx1, bz1 = fp.bounds
    px0, pz0, px1, pz1 = bx0 - 2.0, bz0 - 2.0, bx1 + 2.0, bz1 + 2.0
    cos_22 = math.cos(math.radians(22.0))

    def _clip_sep_line(nx_l: float, nz_l: float, d_l: float) -> LineString | None:
        pts_b: list[tuple[float, float]] = []
        if abs(nz_l) > 1e-9:
            for xv in (px0, px1):
                zv = -(nx_l * xv + d_l) / nz_l
                if pz0 - 1e-6 <= zv <= pz1 + 1e-6:
                    pts_b.append((xv, max(pz0, min(pz1, zv))))
        if abs(nx_l) > 1e-9:
            for zv in (pz0, pz1):
                xv = -(nz_l * zv + d_l) / nx_l
                if px0 - 1e-6 <= xv <= px1 + 1e-6:
                    pts_b.append((max(px0, min(px1, xv)), zv))
        uniq: list[tuple[float, float]] = []
        for p_b in pts_b:
            if all(math.hypot(p_b[0] - q[0], p_b[1] - q[1]) > 1e-4 for q in uniq):
                uniq.append(p_b)
        if len(uniq) >= 2:
            return LineString([uniq[0], uniq[-1]])
        return None

    # Build footprint-aligned separator lines between adjacent height clusters
    centroids = [np.array([float(np.mean(cell_x[c])), float(np.mean(cell_z[c]))], dtype=np.float64) for c in merged_cl]
    sep_lines: list[LineString] = []
    for ci in range(len(merged_cl) - 1):
        dv = centroids[ci + 1] - centroids[ci]
        dlen = float(np.linalg.norm(dv))
        if dlen < 1.0:
            continue
        d_vec = dv / dlen
        # Snap d_vec to nearest fp exterior edge normal if within 22 deg
        best_dot = cos_22
        best_n = d_vec
        for en in edge_normals:
            dp = float(np.dot(d_vec, en))
            if abs(dp) >= best_dot:
                best_dot = abs(dp)
                best_n = en if dp >= 0.0 else -en
        d_vec = best_n

        # Optimal 1D split threshold along d_vec minimizing misclassified cells between cluster ci and ci+1
        proj_a = cell_x[merged_cl[ci]] * d_vec[0] + cell_z[merged_cl[ci]] * d_vec[1]
        proj_b = cell_x[merged_cl[ci + 1]] * d_vec[0] + cell_z[merged_cl[ci + 1]] * d_vec[1]
        all_p = np.concatenate([proj_a, proj_b])
        all_lbl = np.concatenate([np.zeros(len(proj_a), dtype=np.int32), np.ones(len(proj_b), dtype=np.int32)])
        p_ord = np.argsort(all_p)
        sp_vals = all_p[p_ord]
        sp_lbl = all_lbl[p_ord]
        # Prefix count of class 1 (misclassified on left) + suffix count of class 0 (misclassified on right)
        err_left_1 = np.cumsum(sp_lbl == 1)
        tot_0 = int(np.count_nonzero(sp_lbl == 0))
        err_right_0 = tot_0 - np.cumsum(sp_lbl == 0)
        tot_err = err_left_1[:-1] + err_right_0[:-1]
        best_k = int(np.argmin(tot_err))
        t_split = 0.5 * float(sp_vals[best_k] + sp_vals[best_k + 1])

        ls = _clip_sep_line(float(d_vec[0]), float(d_vec[1]), -t_split)
        if ls is not None and ls.intersects(fp):
            sep_lines.append(ls)

    if not sep_lines:
        return [(rec, pts)]

    noded = unary_union([fp.boundary] + sep_lines)
    faces = [
        f for f in polygonize(noded)
        if isinstance(f, Polygon) and not f.is_empty and f.area >= 0.5 and fp.contains(f.representative_point())
    ]
    if len(faces) < 2:
        return [(rec, pts)]

    # Assign each face to the height cluster with max cell support inside it (fallback nearest centroid)
    cluster_faces: dict[int, list[Polygon]] = defaultdict(list)
    for f in faces:
        best_ci = -1
        best_cnt = 0
        for ci, c_idx in enumerate(merged_cl):
            cnt = int(np.count_nonzero(shapely.contains_xy(f, cell_x[c_idx], cell_z[c_idx])))
            if cnt > best_cnt:
                best_cnt = cnt
                best_ci = ci
        if best_ci < 0:
            rp = f.representative_point()
            rp_v = np.array([float(rp.x), float(rp.y)], dtype=np.float64)
            best_ci = int(np.argmin([float(np.linalg.norm(rp_v - c)) for c in centroids]))
        cluster_faces[best_ci].append(f)

    # Union faces per cluster, clean, and enforce strict 0.0 m^2 disjointness
    sub_polys: list[Polygon] = []
    used_u = None
    for ci in sorted(cluster_faces.keys()):
        u_f = unary_union(cluster_faces[ci]).simplify(0.10, preserve_topology=True)
        if used_u is not None:
            u_f = u_f.difference(used_u)
        geoms_u = list(u_f.geoms) if hasattr(u_f, "geoms") else [u_f]
        cands_u = [
            cg for g in geoms_u
            if isinstance(g, Polygon) and not g.is_empty
            for cg in [cga_builder._clean_polygon_2d(g, min_area=12.0)]
            if cg is not None
        ]
        if not cands_u:
            continue
        sp = max(cands_u, key=lambda g: g.area)
        if used_u is not None and float(sp.intersection(used_u).area) > 0.01:
            rem_s = sp.difference(used_u)
            rg = [g for g in (rem_s.geoms if hasattr(rem_s, "geoms") else [rem_s]) if isinstance(g, Polygon) and g.is_valid and g.area >= 12.0]
            if not rg:
                continue
            sp = max(rg, key=lambda g: g.area)
        sub_polys.append(sp)
        used_u = sp if used_u is None else unary_union([used_u, sp])

    if len(sub_polys) < 2:
        return [(rec, pts)]

    sub_polys.sort(key=lambda g: (round(float(g.centroid.x), 2), round(float(g.centroid.y), 2)))

    out_records: list[tuple[dict, np.ndarray]] = []
    for si, sp in enumerate(sub_polys):
        others = [sub_polys[oj] for oj in range(len(sub_polys)) if oj != si]
        other_u = unary_union(others)
        # Keep 0.65m eave overhang on exterior edges, but strictly exclude neighboring split sub-footprints
        # so upper-house roof points cannot bleed across the shared seam into the lower house.
        sub_eave = sp.buffer(0.65, join_style="bevel").difference(other_u)
        sub_pts = pts[shapely.contains_xy(sub_eave, pts[:, 0], pts[:, 2])]
        if len(sub_pts) < 12:
            continue
        c_sp = sp.centroid
        sub_rec = dict(rec)
        sub_rec["uuid"] = f"{rec['uuid']}#S{si}"
        sub_rec["poly"] = sp
        sub_rec["area"] = float(sp.area)
        sub_rec["cx"] = float(c_sp.x)
        sub_rec["cz"] = float(c_sp.y)
        out_records.append((sub_rec, sub_pts))

    if len(out_records) < 2:
        return [(rec, pts)]
    return out_records


def _load_tlm_cut13e1_features(
    cache_dir: Path,
    cE: float,
    cN: float,
    base_elev: float,
    e0: float,
    n0: float,
    e1: float,
    n1: float,
) -> dict:
    """Load Pont de Chandoline, Stade pitch, Gare Perrons, Rail & Reben polygons from cached swissTLM3D GDB."""
    import pyogrio.raw
    import shapely.wkb
    from shapely.affinity import affine_transform

    tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
    if not tlm_gdb.exists():
        zip_path = cache_dir / "swisstlm3d_2026-02_2056_5728.gdb.zip"
        if zip_path.exists():
            with zipfile.ZipFile(zip_path, "r") as zf:
                zf.extractall(cache_dir)
    if not tlm_gdb.exists():
        print(f"  [Sion CGA warning] swissTLM3D GDB not found at {tlm_gdb}; skipping TLM procedural landmarks")
        return {"chandoline_lanes": [], "stade_pitch": None, "perrons": [], "rails": [], "reben": []}

    bbox = (e0, n0, e1, n1)
    arena_box = box(-HALF_EXTENT_M, -HALF_EXTENT_M, HALF_EXTENT_M, HALF_EXTENT_M)

    # 1. Pont de Chandoline A9 carriageways
    _, _, wkb_st, tbl_st = pyogrio.raw.read(
        str(tlm_gdb), layer="TLM_STRASSE", bbox=bbox, columns=["OBJEKTART", "KUNSTBAUTE", "NAME"]
    )
    chandoline_lanes: list[np.ndarray] = []
    for i in range(len(wkb_st)):
        if int(tbl_st[0][i]) == 2 and int(tbl_st[1][i]) == 200:
            nm = str(tbl_st[2][i] or "")
            g = shapely.wkb.loads(wkb_st[i])
            for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
                coords = np.asarray(sub.coords, dtype=np.float64)
                rtd = np.column_stack([coords[:, 0] - cE, coords[:, 2] - base_elev, -(coords[:, 1] - cN)])
                if "chandoline" in nm.lower() or (0.0 <= float(rtd[:, 0].mean()) <= 400.0 and 700.0 <= float(rtd[:, 2].mean()) <= 950.0):
                    chandoline_lanes.append(rtd)

    # 2. Stade de Tourbillon pitch polygon
    _, _, wkb_sp, tbl_sp = pyogrio.raw.read(str(tlm_gdb), layer="TLM_SPORTBAUTE_PLY", bbox=bbox, columns=["OBJEKTART"])
    stade_pitch = None
    for i in range(len(wkb_sp)):
        g = shapely.wkb.loads(wkb_sp[i])
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            p_rtd = shapely.force_2d(affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0)
            c = p_rtd.centroid
            if 950.0 <= c.x <= 1080.0 and -220.0 <= c.y <= -100.0 and p_rtd.area >= 5000.0:
                stade_pitch = p_rtd
                break

    # 3. Gare SBB Perrons
    _, _, wkb_vk, tbl_vk = pyogrio.raw.read(str(tlm_gdb), layer="TLM_VERKEHRSBAUTE_PLY", bbox=bbox, columns=["OBJEKTART"])
    perrons: list[Polygon] = []
    for i in range(len(wkb_vk)):
        if int(tbl_vk[0][i]) == 4:
            g = shapely.wkb.loads(wkb_vk[i])
            for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
                p_rtd = shapely.force_2d(affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0).intersection(arena_box)
                if isinstance(p_rtd, Polygon) and p_rtd.area > 50.0:
                    perrons.append(p_rtd)

    # 4. SBB Rail corridor
    _, _, wkb_eb, tbl_eb = pyogrio.raw.read(str(tlm_gdb), layer="TLM_EISENBAHN", bbox=bbox, columns=["KUNSTBAUTE"])
    rails: list[np.ndarray] = []
    for i in range(len(wkb_eb)):
        if int(tbl_eb[0][i]) != 1000:
            g = shapely.wkb.loads(wkb_eb[i])
            for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
                coords = np.asarray(sub.coords, dtype=np.float64)
                rails.append(np.column_stack([coords[:, 0] - cE, coords[:, 2] - base_elev, -(coords[:, 1] - cN)]))

    # 5. Reben vineyards (OBJEKTART=17)
    _, _, wkb_na, tbl_na = pyogrio.raw.read(str(tlm_gdb), layer="TLM_NUTZUNGSAREAL", bbox=bbox, columns=["OBJEKTART"])
    reben: list[Polygon] = []
    for i in range(len(wkb_na)):
        if int(tbl_na[0][i]) == 17:
            g = shapely.wkb.loads(wkb_na[i])
            for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
                p_rtd = shapely.force_2d(affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0).intersection(arena_box)
                if not p_rtd.is_empty and p_rtd.area > 50.0:
                    if hasattr(p_rtd, "geoms"):
                        reben.extend([gg for gg in p_rtd.geoms if isinstance(gg, Polygon) and gg.area > 50.0])
                    elif isinstance(p_rtd, Polygon):
                        reben.append(p_rtd)

    print(
        f"[Sion TLM] Loaded Chandoline={len(chandoline_lanes)} lanes, StadePitch={'yes' if stade_pitch else 'no'}, "
        f"Perrons={len(perrons)}, Rails={len(rails)}, Reben={len(reben)}"
    )
    return {
        "chandoline_lanes": chandoline_lanes,
        "stade_pitch": stade_pitch,
        "perrons": perrons,
        "rails": rails,
        "reben": reben,
    }


class _IndexedClass6Store:
    """Fast 2D grid-indexed Class 6 (+ optional Class 1 wall) raw swissSURFACE3D LiDAR query store."""

    def __init__(self, indexed_dir: Path, cell_m: float = 16.0) -> None:
        self.cell_m = float(cell_m)
        self.grid_res = int(math.ceil(ARENA_SIZE_M / self.cell_m))
        self.buckets: list[np.ndarray | None] = [None] * (self.grid_res * self.grid_res)
        self.c1_buckets: list[np.ndarray | None] = [None] * (self.grid_res * self.grid_res)
        self.total_pts = 0
        self.total_c1_pts = 0
        manifest_path = indexed_dir / "manifest.json"
        if not manifest_path.exists():
            return
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        c6_chunks: dict[int, list[np.ndarray]] = defaultdict(list)
        c1_chunks: dict[int, list[np.ndarray]] = defaultdict(list)

        def _append_pts(pts: np.ndarray, chunks: dict[int, list[np.ndarray]]) -> int:
            if len(pts) == 0:
                return 0
            m = (
                (pts[:, 0] >= -HALF_EXTENT_M) & (pts[:, 0] < HALF_EXTENT_M)
                & (pts[:, 2] >= -HALF_EXTENT_M) & (pts[:, 2] < HALF_EXTENT_M)
            )
            pts = pts[m]
            if len(pts) == 0:
                return 0
            cx = np.clip(np.floor((pts[:, 0] + HALF_EXTENT_M) / self.cell_m).astype(np.int32), 0, self.grid_res - 1)
            cz = np.clip(np.floor((pts[:, 2] + HALF_EXTENT_M) / self.cell_m).astype(np.int32), 0, self.grid_res - 1)
            cid = cz * self.grid_res + cx
            order = np.argsort(cid, kind="mergesort")
            cid_s = cid[order]
            pts_s = pts[order]
            chg = np.empty(len(cid_s), dtype=bool)
            chg[0] = True
            chg[1:] = cid_s[1:] != cid_s[:-1]
            starts = np.nonzero(chg)[0]
            ends = np.append(starts[1:], len(cid_s))
            for s, e in zip(starts.tolist(), ends.tolist()):
                chunks[int(cid_s[s])].append(np.ascontiguousarray(pts_s[s:e], dtype=np.float32))
            return len(pts)

        for tinfo in manifest.get("tiles", []):
            npz_path = indexed_dir / tinfo["indexed_file"]
            if not npz_path.exists():
                continue
            with np.load(npz_path, allow_pickle=False) as data:
                self.total_pts += _append_pts(data["c6_xyz"], c6_chunks)
                if "c1_xyz" in data:
                    self.total_c1_pts += _append_pts(data["c1_xyz"], c1_chunks)
                elif "wall_xyz" in data and "wall_cls" in data:
                    m_c1 = data["wall_cls"] == 1
                    if np.any(m_c1):
                        self.total_c1_pts += _append_pts(data["wall_xyz"][m_c1], c1_chunks)

        for k, parts in c6_chunks.items():
            self.buckets[k] = parts[0] if len(parts) == 1 else np.vstack(parts)
        for k, parts in c1_chunks.items():
            self.c1_buckets[k] = parts[0] if len(parts) == 1 else np.vstack(parts)

    def _query_buckets(
        self,
        buckets: list[np.ndarray | None],
        x0: float,
        z0: float,
        x1: float,
        z1: float,
        cx0: int,
        cx1: int,
        cz0: int,
        cz1: int,
    ) -> np.ndarray:
        parts: list[np.ndarray] = []
        for cz in range(cz0, cz1 + 1):
            row = cz * self.grid_res
            for cx in range(cx0, cx1 + 1):
                arr = buckets[row + cx]
                if arr is not None:
                    parts.append(arr)
        if not parts:
            return np.empty((0, 3), dtype=np.float32)
        cand = parts[0] if len(parts) == 1 else np.vstack(parts)
        m = (cand[:, 0] >= x0) & (cand[:, 0] <= x1) & (cand[:, 2] >= z0) & (cand[:, 2] <= z1)
        return cand[m]

    def query_bbox(
        self,
        xmin: float,
        zmin: float,
        xmax: float,
        zmax: float,
        pad_m: float = 1.2,
        include_class1: bool = False,
    ) -> np.ndarray:
        if self.total_pts == 0 and (not include_class1 or self.total_c1_pts == 0):
            return np.empty((0, 3), dtype=np.float32)
        x0, z0 = xmin - pad_m, zmin - pad_m
        x1, z1 = xmax + pad_m, zmax + pad_m
        cx0 = max(0, min(self.grid_res - 1, int(math.floor((x0 + HALF_EXTENT_M) / self.cell_m))))
        cx1 = max(0, min(self.grid_res - 1, int(math.floor((x1 + HALF_EXTENT_M) / self.cell_m))))
        cz0 = max(0, min(self.grid_res - 1, int(math.floor((z0 + HALF_EXTENT_M) / self.cell_m))))
        cz1 = max(0, min(self.grid_res - 1, int(math.floor((z1 + HALF_EXTENT_M) / self.cell_m))))
        c6_pts = (
            self._query_buckets(self.buckets, x0, z0, x1, z1, cx0, cx1, cz0, cz1)
            if self.total_pts > 0
            else np.empty((0, 3), dtype=np.float32)
        )
        if not include_class1 or self.total_c1_pts == 0:
            return c6_pts
        c1_pts = self._query_buckets(self.c1_buckets, x0, z0, x1, z1, cx0, cx1, cz0, cz1)
        if len(c6_pts) == 0:
            return c1_pts
        if len(c1_pts) == 0:
            return c6_pts
        return np.vstack((c6_pts, c1_pts))


_RSTR_VERT_DTYPE = np.dtype({
    "names": ["qx", "qy", "qz", "nx", "ny", "qu", "qv", "c0", "c1", "c2", "c3"],
    "formats": ["<i2", "<i2", "<i2", "i1", "i1", "<u2", "<u2", "u1", "u1", "u1", "u1"],
    "itemsize": 16,
})


class RstrGroundSampler:
    """Fast lazy 4m spatial-grid sampler over unified `ground_sion.rsgd` (RSGD v1) TIN (or legacy RSTR)."""

    def __init__(self, ground_path: Path, hm: np.ndarray) -> None:
        self.hm = hm
        self.bucket_m = 4.0
        self.bucket_res = max(1, int(round(TILE_SIZE_M / self.bucket_m)))
        self._tile_tris: dict[tuple[int, int], tuple[np.ndarray, np.ndarray, np.ndarray]] = {}
        self._buckets: dict[tuple[int, int], dict[tuple[int, int], list[int]]] = {}
        self._rsgd_raw: bytes | None = None
        self._rsgd_dir: dict[tuple[int, int], tuple[int, int, int, int, int, int, int]] = {}

        if not ground_path.exists():
            print(f"[Sion CGA] Warning: {ground_path} missing; ground sampler using heightmap fallback only.")
            return

        raw = ground_path.read_bytes()
        if len(raw) < 40:
            return
        magic = raw[:4]
        if magic == b"RSGD":
            _, ver, tgrid, _flags, _pop, _rv, _ri, _ct, _res = struct.unpack_from("<4sIIIIIII8s", raw, 0)
            if ver != 1 or tgrid != TILE_GRID:
                raise RuntimeError(f"Unsupported RSGD header in {ground_path}")
            self._rsgd_raw = raw
            dir_off = 40
            for tz in range(TILE_GRID):
                for tx in range(TILE_GRID):
                    entry = struct.unpack_from("<7I", raw, dir_off)
                    dir_off += 28
                    if entry[1] > 0 and entry[6] >= 3:
                        self._rsgd_dir[(tx, tz)] = entry
            return

        magic, ver, tgrid, _pop = struct.unpack_from("<4sIII", raw, 0)
        if magic != b"RSTR" or ver != 1 or tgrid != TILE_GRID:
            raise RuntimeError(f"Unsupported ground header ({magic!r}) in {ground_path}")

        t0 = time.perf_counter()
        tri_total = 0
        dir_off = 40
        for tz in range(TILE_GRID):
            for tx in range(TILE_GRID):
                off, clen, ulen, rv, ri, _cv, _ci = struct.unpack_from("<7I", raw, dir_off)
                dir_off += 28
                if clen == 0 or ri < 3:
                    continue
                pay = zlib.decompress(raw[off : off + clen])
                if len(pay) != ulen:
                    raise RuntimeError(f"RSTR tile ({tx},{tz}) len mismatch")
                ox, oy, oz, sx, sy, sz = struct.unpack_from("<6f", pay, 0)
                va = np.frombuffer(pay, dtype=_RSTR_VERT_DTYPE, count=rv, offset=24)
                tris = np.frombuffer(pay, dtype="<u2", count=ri, offset=24 + rv * 16).reshape(-1, 3)

                pos = np.empty((rv, 3), dtype=np.float64)
                pos[:, 0] = ox + va["qx"].astype(np.float64) * sx
                pos[:, 1] = oy + va["qy"].astype(np.float64) * sy
                pos[:, 2] = oz + va["qz"].astype(np.float64) * sz

                feat = va["c1"]
                surf = va["c0"]
                is_skirt = ((feat[tris[:, 0]] | feat[tris[:, 1]] | feat[tris[:, 2]]) & 0x40) != 0
                is_curb = surf[tris[:, 0]] == 3  # exclude SURF_GRANITE_CURB (curbs & retaining walls)
                v0 = pos[tris[:, 0]]
                v1 = pos[tris[:, 1]]
                v2 = pos[tris[:, 2]]
                cr = np.cross(v1 - v0, v2 - v0)
                nl = np.linalg.norm(cr, axis=1)
                keep = (~is_skirt) & (~is_curb) & (nl > 1e-5) & (np.abs(cr[:, 1]) / np.maximum(1e-5, nl) >= 0.35)
                if not np.any(keep):
                    continue
                self._index_tile_tris(tx, tz, v0[keep], v1[keep], v2[keep])
                tri_total += int(np.count_nonzero(keep))

        print(
            f"[Sion CGA] Indexed {tri_total:,} non-skirt RSTR deck tris across "
            f"{len(self._buckets)} tiles in {time.perf_counter() - t0:.2f}s",
            flush=True,
        )

    def _index_tile_tris(self, tx: int, tz: int, v0: np.ndarray, v1: np.ndarray, v2: np.ndarray) -> None:
        self._tile_tris[(tx, tz)] = (v0, v1, v2)
        x_base = -HALF_EXTENT_M + tx * TILE_SIZE_M
        z_base = -HALF_EXTENT_M + tz * TILE_SIZE_M
        minx = np.minimum(np.minimum(v0[:, 0], v1[:, 0]), v2[:, 0])
        maxx = np.maximum(np.maximum(v0[:, 0], v1[:, 0]), v2[:, 0])
        minz = np.minimum(np.minimum(v0[:, 2], v1[:, 2]), v2[:, 2])
        maxz = np.maximum(np.maximum(v0[:, 2], v1[:, 2]), v2[:, 2])
        bx0 = np.clip(np.floor((minx - x_base) / self.bucket_m).astype(np.int32), 0, self.bucket_res - 1)
        bx1 = np.clip(np.floor((maxx - x_base) / self.bucket_m).astype(np.int32), 0, self.bucket_res - 1)
        bz0 = np.clip(np.floor((minz - z_base) / self.bucket_m).astype(np.int32), 0, self.bucket_res - 1)
        bz1 = np.clip(np.floor((maxz - z_base) / self.bucket_m).astype(np.int32), 0, self.bucket_res - 1)

        grid: dict[tuple[int, int], list[int]] = {}
        for ti in range(len(v0)):
            for bz in range(int(bz0[ti]), int(bz1[ti]) + 1):
                for bx in range(int(bx0[ti]), int(bx1[ti]) + 1):
                    grid.setdefault((bx, bz), []).append(ti)
        self._buckets[(tx, tz)] = grid

    def _ensure_rsgd_tile(self, tx: int, tz: int) -> None:
        key = (tx, tz)
        if key in self._buckets or self._rsgd_raw is None:
            return
        entry = self._rsgd_dir.get(key)
        if entry is None:
            self._buckets[key] = {}
            return
        po, cl, ul, rv, ri, cv, ci = entry
        pay = zlib.decompress(self._rsgd_raw[po : po + cl])
        if len(pay) != ul:
            raise RuntimeError(f"RSGD tile ({tx},{tz}) len mismatch")
        ox = -HALF_EXTENT_M + tx * TILE_SIZE_M
        oz = -HALF_EXTENT_M + tz * TILE_SIZE_M
        coff = rv * 26 + ri * 4
        cloc = np.frombuffer(pay, dtype="<f4", count=cv * 3, offset=coff).reshape(cv, 3)
        cidx = np.frombuffer(pay, dtype="<u4", count=ci, offset=coff + cv * 12).reshape(-1, 3)
        pos = np.empty((cv, 3), dtype=np.float64)
        pos[:, 0] = cloc[:, 0].astype(np.float64) + ox
        pos[:, 1] = cloc[:, 1].astype(np.float64)
        pos[:, 2] = cloc[:, 2].astype(np.float64) + oz
        v0 = pos[cidx[:, 0]]
        v1 = pos[cidx[:, 1]]
        v2 = pos[cidx[:, 2]]
        cr = np.cross(v1 - v0, v2 - v0)
        nl = np.linalg.norm(cr, axis=1)
        keep = (nl > 1e-5) & (cr[:, 1] / np.maximum(1e-5, nl) >= 0.35)
        if not np.any(keep):
            self._buckets[key] = {}
            return
        self._index_tile_tris(tx, tz, v0[keep], v1[keep], v2[keep])

    def sample_point(self, x: float, z: float) -> float | None:
        tx = int(math.floor((x + HALF_EXTENT_M) / TILE_SIZE_M))
        tz = int(math.floor((z + HALF_EXTENT_M) / TILE_SIZE_M))
        if self._rsgd_raw is not None:
            self._ensure_rsgd_tile(tx, tz)
        grid = self._buckets.get((tx, tz))
        if grid is None:
            return None
        bx = max(0, min(self.bucket_res - 1, int(math.floor((x - (-HALF_EXTENT_M + tx * TILE_SIZE_M)) / self.bucket_m))))
        bz = max(0, min(self.bucket_res - 1, int(math.floor((z - (-HALF_EXTENT_M + tz * TILE_SIZE_M)) / self.bucket_m))))
        cands = grid.get((bx, bz))
        if not cands:
            return None
        v0, v1, v2 = self._tile_tris[(tx, tz)]
        best_y: float | None = None
        for ti in cands:
            ax, ay, az = float(v0[ti, 0]), float(v0[ti, 1]), float(v0[ti, 2])
            bx_, by_, bz_ = float(v1[ti, 0]), float(v1[ti, 1]), float(v1[ti, 2])
            cx_, cy_, cz_ = float(v2[ti, 0]), float(v2[ti, 1]), float(v2[ti, 2])
            v0x, v0z = bx_ - ax, bz_ - az
            v1x, v1z = cx_ - ax, cz_ - az
            den = v0x * v1z - v0z * v1x
            if abs(den) < 1e-8:
                continue
            dx, dz = x - ax, z - az
            u = (dx * v1z - dz * v1x) / den
            v = (v0x * dz - v0z * dx) / den
            if u >= -1e-3 and v >= -1e-3 and u + v <= 1.001:
                y = ay + u * (by_ - ay) + v * (cy_ - ay)
                if best_y is None or y > best_y:
                    best_y = float(y)
        return best_y

    def sample_min_y(self, xs: np.ndarray, zs: np.ndarray) -> float | None:
        if self._rsgd_raw is None or len(xs) == 0:
            return None
        best_min: float | None = None
        for x, z in zip(np.asarray(xs, dtype=np.float64).ravel().tolist(), np.asarray(zs, dtype=np.float64).ravel().tolist()):
            y = self.sample_point(x, z)
            if y is not None and (best_min is None or y < best_min):
                best_min = y
        return best_min

    def sample_edge_outward(
        self,
        sa_xz: np.ndarray | tuple[float, float],
        sb_xz: np.ndarray | tuple[float, float],
        n_out_xz: np.ndarray | tuple[float, float],
    ) -> tuple[float, float, float, bool]:
        ax, az = float(sa_xz[0]), float(sa_xz[1])
        bx, bz = float(sb_xz[0]), float(sb_xz[1])
        nx, nz = float(n_out_xz[0]), float(n_out_xz[1])
        nlen = math.hypot(nx, nz)
        if nlen > 1e-8:
            nx /= nlen
            nz /= nlen

        vals: list[float] = []
        rstr_hits = 0
        for u in (0.10, 0.30, 0.50, 0.70, 0.90):
            ux = ax + (bx - ax) * u
            uz = az + (bz - az) * u
            hit_y: float | None = None
            for d in (0.35, 0.55, 0.85, 1.25):
                hit_y = self.sample_point(ux + nx * d, uz + nz * d)
                if hit_y is not None:
                    rstr_hits += 1
                    break
            if hit_y is None:
                hit_y = float(sample_heightmap(self.hm, ux + nx * 0.50, uz + nz * 0.50))
            vals.append(hit_y)

        return (
            float(min(vals)),
            float(max(vals)),
            float(np.median(vals)),
            rstr_hits > 0,
        )


_LANDMARK_PACK_EXPLICIT_UUIDS: dict[str, set[str]] = {
    "cathedral": {
        cga_builder.UUID_CATHEDRALE,
        "{FE55092D-1CF4-4582-8D7D-56EA0D377D13}",
        "{F83BBDCD-0E03-4902-A2FC-790B372DBB2C}",
    },
    "gare_cff": {
        cga_builder.UUID_GARE_SBB,
        "{21601BCC-3A65-4A10-9A13-26010553C3B5}",
        "{1F9FBAF2-9088-4B3C-B7B5-2B149949117D}",
        "{6E15E671-1D1A-45B0-9EC3-27C3821EB280}",
    },
    "hotel_de_ville": {
        cga_builder.UUID_HOTEL_DE_VILLE,
        cga_builder.UUID_TOUR_DES_SORCIERS,
        "{4FB1A89B-98EB-4C0F-9037-D00BBDD1FE37}",
    },
    "oldtown_churches": {
        cga_builder.UUID_JESUIT,
        cga_builder.UUID_ST_THEODULE,
        "{FA071E70-E43C-4015-9D82-2ABFEA73ECF9}",
        "{E0781F9C-CB8C-4431-8F9D-0C2E7FFB485F}",
        "{33CA552B-92C4-41B3-8100-9CAF21984D1C}",
        "{BA23271E-71A3-432E-8678-7ED8D1153337}",
    },
    "oldtown_patrician": {
        "{4F4E9C94-38DB-490C-ABE9-704781F68C45}",
        "{8FDF260B-F941-4929-940A-C862635FB5AA}",
        "{BB93C56C-3E36-418E-9893-2D5752A8F43A}",
        "{19C14512-B8F5-4936-9C98-808FCDE21A10}",
    },
    "stade_tourbillon": set(cga_builder.UUID_STADE_STANDS) | {
        "{F7AA95F5-760A-4E74-A569-731D0F8E176B}",
        "{25FC5E74-FEC5-40D5-86AB-562CA4BBCA4F}",
        "{D7C61986-9229-4203-9865-2177FFD1245D}",
        "{STADE-PITCH}",
    },
    "tourbillon": {
        cga_builder.UUID_TOURBILLON_KEEP,
        cga_builder.UUID_TOURBILLON_DONJON,
        "{3D21A046-A2DA-4C2F-9553-72894A04353F}",
    } | set(cga_builder.UUID_TOURBILLON_RAMPARTS),
    "valere": {
        cga_builder.UUID_VALERE,
        "{2E1B0D21-50AB-48DA-A8FF-C1F673556504}",
        "{1C4EF3E2-4027-47CB-B168-D73E084CDD6F}",
        "{C9F172AD-471D-4C57-85DE-B2651747748B}",
        "{29764B9D-F6C5-4EEB-88D1-1734554691D7}",
        "{14A0B6B1-4C90-4FA3-9C8C-0F426B8147A4}",
    },
    "valere_ramparts": {
        "{0B7ABEB4-EC9B-40AF-8BD0-936B2CD96CD9}",
        "{45B776E0-97C5-40D9-B776-E55FB19FA98C}",
        "{5096FC99-6AA3-4072-9363-6125F30ACCB4}",
        "{966A3095-C3A2-4545-8B9A-F61295DC6519}",
        "{36A0B4A2-139F-4FE9-992B-EE349E512560}",
        "{75EE7C64-4669-4BC4-B25B-2716D891E42F}",
        "{8DB818B1-E1EB-4902-9ED6-2D54D88248E1}",
        "{90A636D2-83CA-4624-81DD-702B0AD9EEE7}",
        "{9AA84D69-6D75-4AEB-9B04-9094A40EFD8F}",
        "{BB7263AB-81A4-4F50-96C3-8B61904D0043}",
        "{DA01171F-32D0-460D-B57A-3B1A16E91F13}",
        "{B82FDEA6-1DE0-44D0-BD81-4476C9370730}",
        "{30147EE7-2108-4896-B114-65D6CF409662}",
        "{E50EFA95-4A77-4265-A15D-58A8752A55B9}",
    },
}

# Explicit exclusion UUIDs: Chapelle Tous-les-Saints & Rue des Châteaux houses must NEVER be suppressed
_LANDMARK_GLOBAL_EXCLUDED_UUIDS: set[str] = {
    "{7C2AA1F7-6E91-4A09-A0E9-0BDF71DE4410}",  # Chapelle Tous-les-Saints
    "{8BE68F4B-2A71-4D0E-8C8C-45A43643B61B}",  # Rue des Châteaux house
    "{9E8F4CD2-5D51-44B9-B29D-04EB1DEB2D38}",  # Rue des Châteaux house
    "{E2437276-D6DE-45BC-9750-C7CC4715B94A}",  # Rue des Châteaux house
    "{CE9F78AD-54DB-4C47-A7BC-92CC420B129F}",  # Rue des Châteaux house
    "{6623F4F1-2811-4FA1-B510-8D1C1A95B1C6}",  # Rue des Châteaux house
    "{40DF73C7-75A7-4D5D-B27A-60682C494E31}",  # Rue des Châteaux house
}

_LANDMARK_PACK_EXCLUDED_UUIDS: dict[str, set[str]] = {
    "valere_ramparts": {cga_builder.UUID_TOUR_DES_SORCIERS},
}


def _glb_placement_footprint_xz(glb_path: Path, px: float, pz: float, yaw_deg: float, scale: float) -> Polygon | None:
    """Extract 2D world-space XZ footprint polygon from a placed landmark GLB."""
    if not glb_path.exists():
        return None
    raw = glb_path.read_bytes()
    if len(raw) < 20:
        return None
    magic, ver, _length = struct.unpack_from("<III", raw, 0)
    if magic != 0x46546C67 or ver != 2:
        return None
    jlen, jtype = struct.unpack_from("<II", raw, 12)
    if jtype != 0x4E4F534A:
        return None
    g = json.loads(raw[20 : 20 + jlen].decode("utf-8"))
    bin_off = 20 + jlen
    bin_data = b""
    if bin_off + 8 <= len(raw):
        blen, btype = struct.unpack_from("<II", raw, bin_off)
        if btype == 0x004E4942:
            bin_data = raw[bin_off + 8 : bin_off + 8 + blen]

    pts_list: list[np.ndarray] = []
    bvs = g.get("bufferViews", [])
    accs = g.get("accessors", [])
    for mesh in g.get("meshes", []):
        for prim in mesh.get("primitives", []):
            pos_idx = prim.get("attributes", {}).get("POSITION")
            if pos_idx is None or pos_idx >= len(accs):
                continue
            acc = accs[pos_idx]
            bv_idx = acc.get("bufferView")
            if bv_idx is not None and bv_idx < len(bvs) and bin_data and acc.get("componentType") == 5126:
                bv = bvs[bv_idx]
                off = int(bv.get("byteOffset", 0)) + int(acc.get("byteOffset", 0))
                cnt = int(acc.get("count", 0))
                stride = int(bv.get("byteStride", 12))
                if cnt > 0 and off + cnt * stride <= len(bin_data):
                    if stride == 12:
                        arr = np.frombuffer(bin_data, dtype="<f4", count=cnt * 3, offset=off).reshape(cnt, 3)
                    else:
                        arr = np.lib.stride_tricks.as_strided(
                            np.frombuffer(bin_data, dtype=np.uint8, offset=off),
                            shape=(cnt, 3),
                            strides=(stride, 4),
                        ).view("<f4")
                    step = max(1, cnt // 500)
                    pts_list.append(arr[::step, [0, 2]].astype(np.float64))
                    continue
            mn, mx = acc.get("min"), acc.get("max")
            if mn and mx and len(mn) >= 3 and len(mx) >= 3:
                pts_list.append(np.array([
                    [mn[0], mn[2]], [mx[0], mn[2]], [mx[0], mx[2]], [mn[0], mx[2]],
                ], dtype=np.float64))
    if not pts_list:
        return None
    pts = np.vstack(pts_list) * float(scale)
    yaw_rad = math.radians(float(yaw_deg))
    c_y, s_y = math.cos(yaw_rad), math.sin(yaw_rad)
    wx = pts[:, 0] * c_y + pts[:, 1] * s_y + float(px)
    wz = -pts[:, 0] * s_y + pts[:, 1] * c_y + float(pz)
    hull = shapely.geometry.MultiPoint(np.column_stack([wx, wz])).convex_hull
    return hull if isinstance(hull, Polygon) and not hull.is_empty and hull.area > 0.5 else None


def sync_replaced_landmark_bids(
    all_cga_buildings: list[cga_builder.CgaBuildingResult],
    out_dir: Path,
    write_manifests: bool = False,
    protected_bids: set[int] | None = None,
) -> set[int]:
    """
    Match each of the 9 `assets/kits/sion/landmarks/*/placements.json` packs against
    `all_cga_buildings` by stable TLM UUIDs + GLB footprint overlap (>= 0.35),
    respecting explicit exclusions (Chapelle Tous-les-Saints, Rue des Châteaux houses),
    and write updated `replaces_cga_bids` deterministically BEFORE LOD2 export.
    """
    landmarks_root = out_dir.parent.parent / "kits" / "sion" / "landmarks"
    if not landmarks_root.is_dir():
        return set()

    # Precompute 2D footprint polygons for all CGA buildings (Zone 0 plinth hull or bbox)
    bldg_polys: list[tuple[cga_builder.CgaBuildingResult, Polygon]] = []
    for b in all_cga_buildings:
        bp: Polygon | None = None
        if b.zones and len(b.zones[0].col_tris) > 0:
            p0 = b.zones[0].col_tris.reshape(-1, 3)
            h = shapely.geometry.MultiPoint(p0[:, [0, 2]]).convex_hull
            if isinstance(h, Polygon) and not h.is_empty and h.area > 0.5:
                bp = h
        if bp is None:
            bp = box(float(b.bounds_min[0]), float(b.bounds_min[2]), float(b.bounds_max[0]), float(b.bounds_max[2]))
        bldg_polys.append((b, bp))

    replaced_all: set[int] = set()
    for manifest_path in sorted(landmarks_root.glob("*/placements.json")):
        pack_name = manifest_path.parent.name
        doc = json.loads(manifest_path.read_text(encoding="utf-8"))
        placements = doc.get("placements") or []
        if not placements:
            continue

        explicit_uuids = _LANDMARK_PACK_EXPLICIT_UUIDS.get(pack_name, set())
        excluded_uuids = _LANDMARK_GLOBAL_EXCLUDED_UUIDS | _LANDMARK_PACK_EXCLUDED_UUIDS.get(pack_name, set())

        glb_polys: list[Polygon] = []
        for pl in placements:
            glb_name = pl.get("glb")
            if not glb_name:
                continue
            gp = _glb_placement_footprint_xz(
                manifest_path.parent / glb_name,
                float(pl.get("x", 0.0)),
                float(pl.get("z", 0.0)),
                float(pl.get("yawDeg", pl.get("yaw_deg", 0.0))),
                float(pl.get("scale", 1.0)),
            )
            if gp is not None:
                glb_polys.append(gp)

        glb_union = unary_union(glb_polys) if glb_polys else None
        matched_bids: list[int] = []
        for b, bp in bldg_polys:
            u_up = b.uuid.upper()
            if u_up in excluded_uuids:
                continue
            is_match = False
            if u_up in explicit_uuids:
                is_match = True
            elif pack_name == "gare_cff" and u_up.startswith("{GARE-PERRON-"):
                is_match = True
            elif pack_name == "stade_tourbillon" and b.name == "Stade de Tourbillon Pitch":
                is_match = True
            elif glb_union is not None and bp.intersects(glb_union):
                inter_a = float(bp.intersection(glb_union).area)
                ov = inter_a / max(1e-6, min(float(bp.area), float(glb_union.area)))
                if ov >= 0.35:
                    # For valere_ramparts, only match fortifications/terraces or explicit UUIDs
                    if pack_name == "valere_ramparts":
                        if b.micro_zone == cga_builder.MICRO_FORTRESS or b.objektart == "Mauer gross":
                            is_match = True
                    else:
                        is_match = True
            if is_match:
                matched_bids.append(int(b.building_id))

        matched_bids = sorted(set(matched_bids))
        if protected_bids:
            matched_bids = [b_id for b_id in matched_bids if b_id not in protected_bids]
        existing_bids = doc.get("replaces_cga_bids")
        if existing_bids != matched_bids:
            if write_manifests:
                doc["replaces_cga_bids"] = matched_bids
                manifest_path.write_text(json.dumps(doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
            else:
                print(f"  [Landmark Sync] {pack_name}: preserved existing replaces_cga_bids={existing_bids} (matched={matched_bids})")
        effective_bids = existing_bids if existing_bids is not None else []
        replaced_all.update(int(x) for x in effective_bids)
        print(f"  [Landmark Sync] {pack_name}: replaces_cga_bids={effective_bids}")

    return replaced_all


_CGA_WORKER_STATE: dict = {}


def _cga_worker_init(hm_path_str: str, ground_path_str: str, lidar_constraints: dict, cE: float, cN: float, base_elev: float) -> None:
    hm = _load_hm_any(Path(hm_path_str))
    ground_sampler = RstrGroundSampler(Path(ground_path_str), hm)
    _CGA_WORKER_STATE["hm"] = hm
    def _sample_grounded(xs, zs):
        return sample_heightmap(hm, xs, zs)
    _sample_grounded.sample_rsgd_min = ground_sampler.sample_min_y
    _CGA_WORKER_STATE["sample_fn"] = _sample_grounded
    _CGA_WORKER_STATE["edge_fn"] = ground_sampler.sample_edge_outward
    _CGA_WORKER_STATE["lidar_constraints"] = lidar_constraints
    _CGA_WORKER_STATE["cE"] = cE
    _CGA_WORKER_STATE["cN"] = cN
    _CGA_WORKER_STATE["base_elev"] = base_elev


def _cga_worker_build(task: tuple[int, dict, np.ndarray]) -> tuple[int, cga_builder.CgaBuildingResult, float | None]:
    bldg_id, rec, b_pts = task
    fp: Polygon = rec["poly"]
    u = rec["uuid"]
    objektart = rec["objektart"]
    name = rec["name"]
    sample_fn = _CGA_WORKER_STATE["sample_fn"]
    cE = _CGA_WORKER_STATE["cE"]
    cN = _CGA_WORKER_STATE["cN"]
    base_elev = _CGA_WORKER_STATE["base_elev"]

    ext_xz = np.asarray(fp.exterior.coords, dtype=np.float64)
    ext_y = np.asarray(sample_fn(ext_xz[:, 0], ext_xz[:, 1]), dtype=np.float64) + base_elev
    pts_enz = np.column_stack([ext_xz[:, 0] + cE, -ext_xz[:, 1] + cN, ext_y])

    res = cga_builder.build_cga_building(
        building_id=bldg_id,
        egid=0,
        uuid=u,
        name=name,
        objektart=objektart,
        pts_enz=pts_enz,
        footprint_poly=fp,
        sample_terrain_fn=sample_fn,
        tx=0,
        tz=0,
        local_slot=0,
        lidar_constraints=_CGA_WORKER_STATE["lidar_constraints"],
        lidar_c6_pts=b_pts,
        sample_ground_edge_fn=_CGA_WORKER_STATE["edge_fn"],
        ortho_info=rec.get("ortho"),
    )
    raw_lim: float | None = None
    if len(b_pts) >= 8 and u.upper() not in cga_builder.HERO_LANDMARK_UUIDS:
        raw_y_max = float(b_pts[:, 1].max())
        if not (res.micro_zone == cga_builder.MICRO_CLAVAU and res.roof_y > raw_y_max + 0.75):
            raw_lim = raw_y_max
    return bldg_id, res, raw_lim


def bake_cga_city(
    hm: np.ndarray,
    out_dir: Path,
    tiles_dir: Path,
    cE: float,
    cN: float,
    base_elev: float,
    e0: float,
    n0: float,
    e1: float,
    n1: float,
    cache_dir: Path,
) -> tuple[str, list[dict], str]:
    """
    Build watertight CGA zone decompositions for all buildings inside the 3km arena
    purely from `TLM_GEBAEUDE_FOOTPRINT` + `swissSURFACE3D` Class-6/1 LiDAR,
    sync landmark `replaces_cga_bids`, emit lockstep `buildings_manifest.json`,
    export `tiles/city_<tx>_<tz>.rcga` + `buildings_cga.bin`,
    and run automated watertightness & SupportMask DAG verification.
    """
    for stale in tiles_dir.glob("city_*.rcga"):
        stale.unlink()
    for stale in tiles_dir.glob("city_lod2_*.glb"):
        stale.unlink()

    ground_path = out_dir / "ground_sion.rsgd"
    if not ground_path.exists():
        ground_path = out_dir / "streets_sion.rstr"
    rstr_sampler = RstrGroundSampler(ground_path, hm)
    sample_fn = lambda xs, zs: sample_heightmap(hm, xs, zs)
    repo_root = out_dir.parent.parent.parent
    building_overrides = sion_overrides.load_building_overrides(repo_root)
    if building_overrides:
        print(f"[Sion CGA] Loaded {len(building_overrides)} declarative building override(s)")

    tlm_footprints = _load_tlm_building_footprints(cache_dir, cE, cN, e0, n0, e1, n1)
    lidar_constraints = mine_swisssurface3d.ensure_landmark_constraints(cache_dir)

    indexed_dir = cache_dir / "swisssurface3d" / "indexed_pts_v1"
    if not (indexed_dir / "manifest.json").exists():
        raise RuntimeError(f"Indexed swissSURFACE3D Class-6/1 store missing at {indexed_dir}")
    t_c6 = time.perf_counter()
    c6_store = _IndexedClass6Store(indexed_dir, cell_m=16.0)
    print(
        f"[Sion CGA] Indexed {c6_store.total_pts:,} Class 6 + {c6_store.total_c1_pts:,} Class 1 LiDAR points "
        f"from {indexed_dir.name} in {time.perf_counter() - t_c6:.1f}s",
        flush=True,
    )

    # Anti-Ghost Gate: filter TLM footprints against 2022 Class-6/1 LiDAR
    surviving_records: list[tuple[dict, np.ndarray]] = []
    dropped_ghosts = 0
    rescued_c1_glass = 0
    split_hillside_src = 0
    split_hillside_out = 0

    for rec in tlm_footprints:
        fp: Polygon = rec["poly"]
        u_up = rec["uuid"].upper()
        use_c1 = (u_up in cga_builder.HERO_LANDMARK_UUIDS)

        terrain_min_y, terrain_max_y = cga_builder._sample_terrain_over_polygons([fp], sample_fn)
        terrain_med_y = 0.5 * (terrain_min_y + terrain_max_y)
        fp_eave_buf = fp.buffer(0.65, join_style="bevel")

        raw_pts = c6_store.query_bbox(*fp.bounds, pad_m=0.8, include_class1=use_c1)
        if len(raw_pts) > 0:
            min_y_gate = terrain_min_y + (1.2 if use_c1 else 1.4)
            m_ok = (raw_pts[:, 1] >= min_y_gate) & shapely.contains_xy(fp_eave_buf, raw_pts[:, 0], raw_pts[:, 2])
            pts = raw_pts[m_ok]
        else:
            pts = np.empty((0, 3), dtype=np.float32)

        if use_c1:
            if len(pts) < 8:
                dropped_ghosts += 1
                continue
        else:
            fp_in = cga_builder._clean_polygon_2d(fp.buffer(-0.15), min_area=1.0) or fp
            if len(pts) > 0:
                pts_in = pts[shapely.contains_xy(fp_in, pts[:, 0], pts[:, 2])]
            else:
                pts_in = np.empty((0, 3), dtype=np.float32)

            # 2m-cell coverage over footprint
            bx0, bz0, bx1, bz1 = fp.bounds
            cx0_2 = int(math.floor(bx0 / 2.0))
            cx1_2 = int(math.floor(bx1 / 2.0))
            cz0_2 = int(math.floor(bz0 / 2.0))
            cz1_2 = int(math.floor(bz1 / 2.0))
            xs_2 = (np.arange(cx0_2, cx1_2 + 1, dtype=np.float64) + 0.5) * 2.0
            zs_2 = (np.arange(cz0_2, cz1_2 + 1, dtype=np.float64) + 0.5) * 2.0
            gx2, gz2 = np.meshgrid(xs_2, zs_2)
            in_2 = shapely.contains_xy(fp, gx2.ravel(), gz2.ravel())
            n_fp_cells = max(1, int(np.count_nonzero(in_2)))
            if len(pts_in) > 0:
                occ_keys = np.unique(
                    (np.floor(pts_in[:, 0] / 2.0).astype(np.int64) << 32)
                    | (np.floor(pts_in[:, 2] / 2.0).astype(np.int64) & 0xFFFFFFFF)
                )
                cov_2m = len(occ_keys) / float(n_fp_cells)
            else:
                cov_2m = 0.0

            min_pts_req = max(16, int(1.5 * fp.area))
            fails_c6 = (
                len(pts_in) < min_pts_req
                or float(np.percentile(pts_in[:, 1], 75)) < terrain_med_y + 1.8
                or cov_2m < 0.35
            )
            if fails_c6:
                # Rescue glass/metal roofs where Class-6 was misclassified as Class-1
                c1_cand = c6_store.query_bbox(*fp.bounds, pad_m=0.8, include_class1=True)
                if len(c1_cand) > 0:
                    m_c1_in = (c1_cand[:, 1] >= terrain_med_y + 1.8) & shapely.contains_xy(fp, c1_cand[:, 0], c1_cand[:, 2])
                    c1_hi = c1_cand[m_c1_in]
                else:
                    c1_hi = np.empty((0, 3), dtype=np.float32)
                if len(c1_hi) >= 16:
                    m_c1_eave = (c1_cand[:, 1] >= terrain_min_y + 1.4) & shapely.contains_xy(fp_eave_buf, c1_cand[:, 0], c1_cand[:, 2])
                    pts = c1_cand[m_c1_eave]
                    rescued_c1_glass += 1
                else:
                    dropped_ghosts += 1
                    continue

        split_items = _split_staggered_hillside_footprint(rec, pts, terrain_min_y, terrain_max_y)
        if len(split_items) > 1:
            split_hillside_src += 1
            split_hillside_out += len(split_items)
        surviving_records.extend(split_items)

    surviving_records.sort(key=lambda item: (round(item[0]["cx"], 2), round(item[0]["cz"], 2), item[0]["uuid"]))
    print(
        f"[Sion CGA] Anti-ghost gate: kept={len(surviving_records)}, dropped={dropped_ghosts}, "
        f"c1_glass_rescued={rescued_c1_glass}, hillside_splits={split_hillside_src}->{split_hillside_out}",
        flush=True,
    )

    # Cut S4: Sample SWISSIMAGE 10cm roof colors on main process (1 tile at a time) BEFORE ProcessPoolExecutor
    import ortho_reference
    ortho_inputs: list[dict] = []
    for rec, b_pts in surviving_records:
        is_flat_l = False
        if len(b_pts) >= 12:
            ys_l = b_pts[:, 1]
            med_y_l = float(np.median(ys_l))
            is_flat_l = float(np.mean(np.abs(ys_l - med_y_l) <= 0.35)) >= 0.70
        u_up_o = rec["uuid"].upper()
        obj_o = rec["objektart"]
        is_hist = (
            u_up_o in cga_builder.HERO_LANDMARK_UUIDS
            or obj_o in ("Sakralbau", "Turm", "Schloss", "Kirche", "Kapelle")
            or (-250.0 <= float(rec["cx"]) <= 250.0 and -320.0 <= float(rec["cz"]) <= 180.0)
        )
        ortho_inputs.append({
            "poly": rec["poly"],
            "cx": rec["cx"],
            "cz": rec["cz"],
            "is_flat_roof": is_flat_l,
            "is_historic_or_civic": is_hist,
        })
    ortho_results = ortho_reference.sample_buildings_roof_ortho(ortho_inputs, cache_dir, cE, cN)
    for idx_o, (rec, _b_pts) in enumerate(surviving_records):
        rec["ortho"] = ortho_results.get(idx_o)

    tile_buildings: dict[tuple[int, int], list[cga_builder.CgaBuildingResult]] = defaultdict(list)
    tile_slot_counter: Counter[tuple[int, int]] = Counter()
    all_cga_buildings: list[cga_builder.CgaBuildingResult] = []
    micro_counts: Counter[int] = Counter()
    raw_max_y_by_bid: dict[int, float] = {}

    t_build_loop = time.perf_counter()
    n_workers = max(1, min(6, (os.cpu_count() or 4) - 1))
    hm_path = out_dir / "heightmap_05m.u16z"
    if not hm_path.exists():
        hm_path = cache_dir / "swissalti3d_05m_hm.npy"
    if not hm_path.exists():
        hm_path = cache_dir / "swisssurface3d" / "h_c2_05m_cache.npz"
    rstr_path = ground_path
    tasks = [(bldg_id, rec, b_pts) for bldg_id, (rec, b_pts) in enumerate(surviving_records)]

    if n_workers > 1 and hm_path.exists():
        print(f"[Sion CGA] Dispatching {len(tasks)} buildings across {n_workers} worker processes (hm={hm_path.name}, ground={rstr_path.name})...", flush=True)
        with concurrent.futures.ProcessPoolExecutor(
            max_workers=n_workers,
            initializer=_cga_worker_init,
            initargs=(str(hm_path), str(rstr_path), lidar_constraints, cE, cN, base_elev),
        ) as ex:
            built_iter = ex.map(_cga_worker_build, tasks, chunksize=16)
            for idx_done, (bldg_id, res, raw_lim) in enumerate(built_iter, 1):
                if idx_done % 500 == 0:
                    print(
                        f"  [Sion CGA] Built {idx_done}/{len(tasks)} buildings ({time.perf_counter() - t_build_loop:.1f}s)...",
                        flush=True,
                    )
                final_center = 0.5 * (res.bounds_min + res.bounds_max)
                tx = max(0, min(TILE_GRID - 1, int(math.floor((float(final_center[0]) + HALF_EXTENT_M) / TILE_SIZE_M))))
                tz = max(0, min(TILE_GRID - 1, int(math.floor((float(final_center[2]) + HALF_EXTENT_M) / TILE_SIZE_M))))
                slot = tile_slot_counter[(tx, tz)]
                tile_slot_counter[(tx, tz)] += 1
                res.tx = tx
                res.tz = tz
                res.local_slot = slot
                all_cga_buildings.append(res)
                tile_buildings[(tx, tz)].append(res)
                micro_counts[res.micro_zone] += 1
                if raw_lim is not None:
                    raw_max_y_by_bid[bldg_id] = raw_lim
    else:
        for bldg_id, rec, b_pts in tasks:
            if bldg_id > 0 and bldg_id % 250 == 0:
                print(
                    f"  [Sion CGA] Built {bldg_id}/{len(tasks)} buildings ({time.perf_counter() - t_build_loop:.1f}s)...",
                    flush=True,
                )
            fp: Polygon = rec["poly"]
            u = rec["uuid"]
            objektart = rec["objektart"]
            name = rec["name"]
            ext_xz = np.asarray(fp.exterior.coords, dtype=np.float64)
            ext_y = np.asarray(sample_fn(ext_xz[:, 0], ext_xz[:, 1]), dtype=np.float64) + base_elev
            pts_enz = np.column_stack([ext_xz[:, 0] + cE, -ext_xz[:, 1] + cN, ext_y])
            res = cga_builder.build_cga_building(
                building_id=bldg_id, egid=0, uuid=u, name=name, objektart=objektart,
                pts_enz=pts_enz, footprint_poly=fp, sample_terrain_fn=sample_fn,
                tx=0, tz=0, local_slot=0, lidar_constraints=lidar_constraints,
                lidar_c6_pts=b_pts, sample_ground_edge_fn=rstr_sampler.sample_edge_outward,
                ortho_info=rec.get("ortho"),
            )
            final_center = 0.5 * (res.bounds_min + res.bounds_max)
            tx = max(0, min(TILE_GRID - 1, int(math.floor((float(final_center[0]) + HALF_EXTENT_M) / TILE_SIZE_M))))
            tz = max(0, min(TILE_GRID - 1, int(math.floor((float(final_center[2]) + HALF_EXTENT_M) / TILE_SIZE_M))))
            slot = tile_slot_counter[(tx, tz)]
            tile_slot_counter[(tx, tz)] += 1
            res.tx = tx
            res.tz = tz
            res.local_slot = slot
            all_cga_buildings.append(res)
            tile_buildings[(tx, tz)].append(res)
            micro_counts[res.micro_zone] += 1
            if len(b_pts) >= 8 and u.upper() not in cga_builder.HERO_LANDMARK_UUIDS:
                raw_y_max = float(b_pts[:, 1].max())
                if not (res.micro_zone == cga_builder.MICRO_CLAVAU and res.roof_y > raw_y_max + 0.75):
                    raw_max_y_by_bid[bldg_id] = raw_y_max

    print(f"  [Sion CGA] Main loop finished: {len(surviving_records)} buildings in {time.perf_counter() - t_build_loop:.1f}s", flush=True)

    # Synthesize Cut 13e-1 TLM procedural landmarks, bridge, stadium extras & Clavau dry-stone walls
    def sample_fn_grounded(xs, zs):
        return sample_heightmap(hm, xs, zs)
    sample_fn_grounded.sample_rsgd_min = rstr_sampler.sample_min_y

    tlm_data = _load_tlm_cut13e1_features(cache_dir, cE, cN, base_elev, e0, n0, e1, n1)
    existing_fps = [
        box(float(b.bounds_min[0]), float(b.bounds_min[2]), float(b.bounds_max[0]), float(b.bounds_max[2]))
        for b in all_cga_buildings
    ]
    for item in cga_builder.build_pont_de_chandoline(
        tlm_data["chandoline_lanes"], sample_fn_grounded, len(all_cga_buildings), tile_slot_counter
    ):
        item.building_id = len(all_cga_buildings)
        all_cga_buildings.append(item)
        tile_buildings[(item.tx, item.tz)].append(item)
        micro_counts[item.micro_zone] += 1

    for item in cga_builder.build_stade_extras(
        tlm_data["stade_pitch"], sample_fn_grounded, len(all_cga_buildings), tile_slot_counter
    ):
        item.building_id = len(all_cga_buildings)
        all_cga_buildings.append(item)
        tile_buildings[(item.tx, item.tz)].append(item)
        micro_counts[item.micro_zone] += 1

    for item in cga_builder.build_gare_perrons_and_catenary(
        tlm_data["perrons"], tlm_data["rails"], sample_fn_grounded, len(all_cga_buildings), tile_slot_counter
    ):
        item.building_id = len(all_cga_buildings)
        all_cga_buildings.append(item)
        tile_buildings[(item.tx, item.tz)].append(item)
        micro_counts[item.micro_zone] += 1

    for item in cga_builder.build_clavau_drystone_walls(
        tlm_data["reben"], hm, existing_fps, sample_fn_grounded, len(all_cga_buildings), tile_slot_counter
    ):
        item.building_id = len(all_cga_buildings)
        all_cga_buildings.append(item)
        tile_buildings[(item.tx, item.tz)].append(item)
        micro_counts[item.micro_zone] += 1

    print(
        f"[Sion CGA] Built {len(all_cga_buildings)} watertight CGA buildings across "
        f"{len(tile_buildings)}/{TILE_GRID*TILE_GRID} 192m tiles | microZones={dict(sorted(micro_counts.items()))}"
    )

    overridden_bids = sion_overrides.apply_building_overrides(all_cga_buildings, building_overrides)
    if overridden_bids:
        print(f"[Sion CGA] Applied {len(overridden_bids)} building override(s) cleanly (non-destructive post-CGA pass)")

    # Sync landmark replaces_cga_bids (never clobbering active overrides)
    sync_replaced_landmark_bids(all_cga_buildings, out_dir, protected_bids=overridden_bids)

    # Emit lockstep buildings_manifest.json directly from all_cga_buildings in exact 0..N-1 bIdx order
    arch_names = {
        cga_builder.ARCH_RESIDENTIAL: "residential",
        cga_builder.ARCH_INDUSTRIAL: "industrial",
        cga_builder.ARCH_FORTRESS: "fortress",
    }
    class_counts: Counter[str] = Counter()
    manifest_entries: list[dict] = []
    for b in all_cga_buildings:
        class_counts[b.objektart] += 1
        bmin = b.bounds_min
        bmax = b.bounds_max
        ctr = 0.5 * (bmin + bmax)
        sz = bmax - bmin
        manifest_entries.append({
            "id": f"sion_{b.building_id:04d}",
            "buildingId": int(b.building_id),
            "uuid": b.uuid,
            "name": b.name,
            "class": b.objektart,
            "archStyle": arch_names.get(b.arch_style, "residential"),
            "tile": [int(b.tx), int(b.tz)],
            "center": [round(float(v), 3) for v in ctr],
            "size": [round(float(v), 3) for v in sz],
            "groundY": round(float(b.ground_y), 3),
            "roofY": round(float(b.roof_y), 3),
            "zoneCount": int(len(b.zones)),
            "roofPal": int(getattr(b, "roof_pal", cga_builder.PAL_ROOF_INDUSTRIAL)),
            "wallPal": int(getattr(b, "wall_pal", cga_builder.PAL_CREPIS_SAND)),
            "roofRgb": list(b.roof_rgb_srgb) if getattr(b, "roof_rgb_srgb", None) is not None else None,
        })
    manifest = {
        "map": "sion",
        "coordinateSystem": "rusttodust_arena_gltf",
        "attribution": "Federal Office of Topography swisstopo",
        "sizeMeters": ARENA_SIZE_M,
        "tileGrid": TILE_GRID,
        "tileSizeMeters": TILE_SIZE_M,
        "count": len(manifest_entries),
        "classes": dict(class_counts.most_common()),
        "buildings": manifest_entries,
    }
    manifest_path = out_dir / "buildings_manifest.json"
    manifest_path.write_text(json.dumps(manifest, separators=(",", ":"), ensure_ascii=False), encoding="utf-8")
    print(f"[Sion CGA] Exported lockstep buildings_manifest.json ({len(manifest_entries)} entries)")

    rcga_hashes: list[bytes] = []
    cga_tile_entries: list[dict] = []
    for (tx, tz), bldgs in sorted(tile_buildings.items()):
        rcga_path = tiles_dir / f"city_{tx}_{tz}.rcga"
        r_bytes, r_tris, c_tris = cga_builder.export_rcga_tile(tx, tz, bldgs, rcga_path)
        if r_bytes > MAX_SINGLE_TILE_RCGA_BYTES:
            raise RuntimeError(
                f"RCGA tile city_{tx}_{tz}.rcga exceeds {MAX_SINGLE_TILE_RCGA_BYTES // (1024 * 1024)} MiB "
                f"streaming ceiling: {r_bytes:,} bytes > {MAX_SINGLE_TILE_RCGA_BYTES:,}"
            )
        rcga_hashes.append(hashlib.sha256(rcga_path.read_bytes()).digest())

        bmins = np.vstack([b.bounds_min for b in bldgs]).min(axis=0)
        bmaxs = np.vstack([b.bounds_max for b in bldgs]).max(axis=0)
        tile_cx = -HALF_EXTENT_M + (tx + 0.5) * TILE_SIZE_M
        tile_cz = -HALF_EXTENT_M + (tz + 0.5) * TILE_SIZE_M
        cga_tile_entries.append({
            "tx": tx,
            "tz": tz,
            "rcga": f"tiles/city_{tx}_{tz}.rcga",
            "buildingCount": len(bldgs),
            "renderTris": int(r_tris),
            "colTris": int(c_tris),
            "rcgaBytes": int(r_bytes),
            "center": [round(tile_cx, 2), 0.0, round(tile_cz, 2)],
            "boundsMin": [round(float(v), 3) for v in bmins],
            "boundsMax": [round(float(v), 3) for v in bmaxs],
        })

    cga_bin_path = out_dir / "buildings_cga.bin"
    fingerprint, bin_bytes = cga_builder.export_buildings_cga_bin(all_cga_buildings, rcga_hashes, cga_bin_path)
    print(f"[Sion CGA] Exported buildings_cga.bin ({bin_bytes:,} bytes, fingerprint={fingerprint[:16]}...)")

    audit = cga_builder.verify_rcga_outputs(out_dir, raw_max_y_by_bid=raw_max_y_by_bid)
    print(
        f"[Sion CGA Verify] buildings={audit['verified_buildings']}, zones={audit['zones']}, "
        f"renderTris={audit['render_tris']:,}, colTris={audit['col_tris']:,}, "
        f"open={audit['open_boundary_edges']}, nonManifold={audit['non_manifold_edges']}, "
        f"deg={audit['degenerate_tris']}, cycles={audit['support_dag_cycles']}, "
        f"unreachable={audit['ground_unreachable']}, "
        f"rcga={audit['rcga_bytes']/1e6:.2f} MB (<= {MAX_RCGA_BYTES / 1048576:.0f} MiB), "
        f"maxTileRcga={audit['max_rcga_tile_bytes']/1048576:.2f} MiB (<= {MAX_SINGLE_TILE_RCGA_BYTES / 1048576:.1f} MiB)"
    )
    raw_roof_arr = np.array([raw_max_y_by_bid.get(i, np.nan) for i in range(len(all_cga_buildings))], dtype="<f4")
    raw_roof_b64 = base64.b64encode(zlib.compress(raw_roof_arr.tobytes(), level=9)).decode("ascii")
    return fingerprint, cga_tile_entries, raw_roof_b64


# ---------------------------------------------------------------------------
# Main pipeline
# ---------------------------------------------------------------------------
def main() -> None:
    parser = argparse.ArgumentParser(description="Bake Sion, Switzerland 3km tiled map assets for RustToDust.")
    parser.add_argument("--repo-root", default=str(Path(__file__).resolve().parents[3]))
    parser.add_argument("--cache-dir", default=os.path.join(os.environ.get("TEMP", "/tmp"), "sion-cache"))
    parser.add_argument("--center-e", type=float, default=DEFAULT_CENTER_E)
    parser.add_argument("--center-n", type=float, default=DEFAULT_CENTER_N)
    parser.add_argument("--terrain-only", action="store_true", help="Re-bake 0.5m DEM, outer 49km DEM/mask, surface, mask & metadata.json while preserving existing tiles/ & buildings_manifest.json")
    parser.add_argument("--surface-only", action="store_true", help="Re-bake terrain_surface.png, terrain_surface_mask.png & terrain_outer_mask.png from existing heightmap_05m.u16z + swissTLM3D")
    parser.add_argument("--outer-only", action="store_true", help="Bake 49.152km outer DEM (heightmap_outer.u16z), terrain_outer_mask.png & outer* metadata fields only")
    parser.add_argument("--lidar-only", action="store_true", help="Mine swissSURFACE3D LiDAR into terrain_leadr_inner.u16z, terrain_veg_density.png & cached Cut 18b constraints")
    parser.add_argument("--lidar-force", action="store_true", help="Recompute cached per-tile LiDAR intermediates during --lidar-only")
    parser.add_argument("--cga-only", action="store_true", help="Re-bake CGA city (buildings_cga.bin, city_*.rcga) preserving existing DEM & legacy tiles")
    parser.add_argument("--verify-rcga", action="store_true", help="Mechanically verify buildings_cga.bin + city_*.rcga and exit")
    parser.add_argument("--skip-outer", action="store_true", help="Re-blend inner core into existing heightmap_outer.u16z without fetching alpine_4m STAC")
    parser.add_argument("--clean-legacy", action="store_true", help="Remove legacy lod1/lod2/col tiles (Cut 13c+)")
    args = parser.parse_args()

    repo_root = Path(args.repo_root).resolve()
    out_dir = repo_root / "assets" / "maps" / "sion"
    tiles_dir = out_dir / "tiles"
    out_dir.mkdir(parents=True, exist_ok=True)
    tiles_dir.mkdir(parents=True, exist_ok=True)
    cache_dir = Path(args.cache_dir)
    cache_dir.mkdir(parents=True, exist_ok=True)

    if args.verify_rcga:
        audit = cga_builder.verify_rcga_outputs(out_dir)
        print(json.dumps(audit, indent=2))
        return

    cE, cN = args.center_e, args.center_n
    e0, n0, e1, n1 = cE - HALF_EXTENT_M, cN - HALF_EXTENT_M, cE + HALF_EXTENT_M, cN + HALF_EXTENT_M

    if args.lidar_only:
        meta_path = out_dir / "metadata.json"
        existing_meta = json.loads(meta_path.read_text(encoding="utf-8"))
        base_elev = float(existing_meta["baseElevationM"])
        hm = load_heightmap_u16z(out_dir / existing_meta.get("heightmapFile", "heightmap_05m.u16z"))
        # Minify buildings_manifest.json losslessly (-0.50 MiB) if pretty-printed
        manifest_path = out_dir / "buildings_manifest.json"
        if manifest_path.exists():
            raw_m = manifest_path.read_text(encoding="utf-8")
            compact_m = json.dumps(json.loads(raw_m), separators=(",", ":"), ensure_ascii=False)
            if len(compact_m.encode("utf-8")) < len(raw_m.encode("utf-8")):
                manifest_path.write_text(compact_m, encoding="utf-8")
                print(
                    f"[Sion Baker] Minified buildings_manifest.json: "
                    f"{len(raw_m.encode('utf-8')):,} B -> {len(compact_m.encode('utf-8')):,} B"
                )
        lidar_meta = mine_swisssurface3d.bake_swisssurface3d(
            out_dir, cache_dir, hm, cE, cN, base_elev,
            ring_half_m=HALF_EXTENT_M, force_recompute=args.lidar_force,
        )
        existing_meta = json.loads(meta_path.read_text(encoding="utf-8"))
        existing_meta.update(lidar_meta)
        meta_path.write_text(json.dumps(existing_meta, indent=2), encoding="utf-8")
        total_assets_bytes = sum(
            p.stat().st_size for p in out_dir.rglob("*")
            if p.is_file() and not (p.suffix == ".clod" and p.name != "city_kit.clod")
        )
        print(
            f"[Sion Baker] LiDAR-only complete | Total assets/maps/sion = "
            f"{total_assets_bytes / 1048576:.2f} MiB ({total_assets_bytes:,} B / {MAX_TOTAL_ASSETS_BYTES / 1048576:.0f} MiB limit)"
        )
        if total_assets_bytes > MAX_TOTAL_ASSETS_BYTES:
            raise RuntimeError(f"Total asset budget exceeded: {total_assets_bytes} bytes > {MAX_TOTAL_ASSETS_BYTES}")
        return

    if args.surface_only:
        meta_path = out_dir / "metadata.json"
        existing_meta = json.loads(meta_path.read_text(encoding="utf-8"))
        base_elev = float(existing_meta["baseElevationM"])
        hm = load_heightmap_u16z(out_dir / existing_meta.get("heightmapFile", "heightmap_05m.u16z"))
        hm_res = hm.shape[0]
        step_s = (hm_res - 1) / float(SURFACE_TEX_RES - 1)
        s_idx = np.arange(SURFACE_TEX_RES, dtype=np.float64) * step_s
        rs, cs = np.meshgrid(s_idx, s_idx, indexing="ij")
        surf_dem_asl = (map_coordinates(hm, [rs, cs], order=1, mode="nearest") + base_elev).astype(np.float32)

        wms_masks = None
        try:
            wms_masks = acquire_wms_masks(cache_dir, e0, n0, e1, n1, SURFACE_TEX_RES)
        except Exception as exc:
            print(f"  [WMS warning] Falling back without WMS ({exc})")

        fp_res_tris: list[np.ndarray] = []
        fp_ind_tris: list[np.ndarray] = []
        fp_fort_tris: list[np.ndarray] = []
        tlm_fps = _load_tlm_building_footprints(cache_dir, cE, cN, e0, n0, e1, n1)
        for rec in tlm_fps:
            fp = rec["poly"]
            gy_rtd = float(sample_heightmap(hm, rec["cx"], rec["cz"]))
            arch_style = classify_building_surface(
                rec["objektart"], rec["name"], rec["cx"] + cE, -rec["cz"] + cN, gy_rtd + base_elev
            )
            tris = _triangulate_footprint_for_surface(fp, y_val=gy_rtd)
            if arch_style == "fortress":
                fp_fort_tris.extend(tris)
            elif arch_style == "industrial":
                fp_ind_tris.extend(tris)
            else:
                fp_res_tris.extend(tris)

        tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
        print(f"[Sion Baker] Re-baking {SURFACE_TEX_RES}x{SURFACE_TEX_RES} terrain_surface.png + {SURFACE_MASK_RES}x{SURFACE_MASK_RES} terrain_surface_mask.png...")
        surf_png, mask_png = build_terrain_surface_texture(
            surf_dem_asl, base_elev, wms_masks, fp_res_tris, fp_ind_tris, fp_fort_tris,
            tlm_gdb=tlm_gdb, center_e=cE, center_n=cN,
        )
        (out_dir / "terrain_surface.png").write_bytes(surf_png)
        (out_dir / "terrain_surface_mask.png").write_bytes(mask_png)
        print(f"  terrain_surface.png: {len(surf_png):,} B ({len(surf_png)/1e6:.2f} MB)")
        print(f"  terrain_surface_mask.png: {len(mask_png):,} B ({len(mask_png)/1e6:.2f} MB)")
        outer_meta = reblend_outer_from_existing(out_dir, hm) if args.skip_outer else bake_outer_terrain(out_dir, cache_dir, cE, cN, base_elev, hm)
        existing_meta.update(outer_meta)
        meta_path.write_text(json.dumps(existing_meta, indent=2), encoding="utf-8")
        total_assets_bytes = sum(
            p.stat().st_size for p in out_dir.rglob("*")
            if p.is_file() and not (p.suffix == ".clod" and p.name != "city_kit.clod")
        )
        print(f"[Sion Baker] Surface-only complete | Total assets/maps/sion = {total_assets_bytes/(1024*1024):.2f} MiB ({total_assets_bytes:,} B)")
        if total_assets_bytes >= MAX_TOTAL_ASSETS_BYTES:
            raise RuntimeError(f"Total asset budget exceeded: {total_assets_bytes} bytes >= {MAX_TOTAL_ASSETS_BYTES}")
        return

    if args.outer_only:
        meta_path = out_dir / "metadata.json"
        existing_meta = json.loads(meta_path.read_text(encoding="utf-8"))
        base_elev = float(existing_meta["baseElevationM"])
        hm = load_heightmap_u16z(out_dir / existing_meta.get("heightmapFile", "heightmap_05m.u16z"))
        outer_meta = reblend_outer_from_existing(out_dir, hm) if args.skip_outer else bake_outer_terrain(out_dir, cache_dir, cE, cN, base_elev, hm)
        existing_meta.update(outer_meta)
        meta_path.write_text(json.dumps(existing_meta, indent=2), encoding="utf-8")
        total_assets_bytes = sum(
            p.stat().st_size for p in out_dir.rglob("*")
            if p.is_file() and not (p.suffix == ".clod" and p.name != "city_kit.clod")
        )
        print(
            f"[Sion Baker] Outer-only complete | Total assets/maps/sion = {total_assets_bytes / (1024 * 1024):.2f} MiB "
            f"({total_assets_bytes:,} B / {MAX_TOTAL_ASSETS_BYTES / (1024 * 1024):.0f} MiB limit)"
        )
        if total_assets_bytes >= MAX_TOTAL_ASSETS_BYTES:
            raise RuntimeError(f"Total asset budget exceeded: {total_assets_bytes} bytes >= {MAX_TOTAL_ASSETS_BYTES}")
        return

    if args.cga_only:
        meta_path = out_dir / "metadata.json"
        existing_meta = json.loads(meta_path.read_text(encoding="utf-8"))
        base_elev = float(existing_meta["baseElevationM"])
        hm, hm_src = load_ground_heightmap_05m(out_dir, cache_dir, existing_meta, center_e=cE, center_n=cN)
        print(f"[Sion CGA] Ground elevation grid loaded from {hm_src.name} ({hm.shape})", flush=True)
        fingerprint, cga_tiles, raw_roof_b64 = bake_cga_city(hm, out_dir, tiles_dir, cE, cN, base_elev, e0, n0, e1, n1, cache_dir=cache_dir)
        existing_meta["sources"] = [
            "ch.swisstopo.swissalti3d (0.5m DTM, Open Government Data)",
            "ch.swisstopo.swisstlm3d (TLM_GEBAEUDE_FOOTPRINT 2D Footprints, Open Government Data)",
            "ch.swisstopo.swisssurface3d (Class-6/1 LiDAR Roof Reconstruction, Open Government Data)",
        ]
        existing_meta["cgaCatalogFile"] = "buildings_cga.bin"
        existing_meta["cgaCatalogVersion"] = cga_builder.RCGB_VERSION
        existing_meta["cgaAssetFingerprint"] = f"rcga:{fingerprint}"
        existing_meta["cgaRawRoofYB64"] = raw_roof_b64
        existing_meta["cgaTileGrid"] = TILE_GRID
        existing_meta["cgaTileSizeMeters"] = TILE_SIZE_M
        existing_meta["rcgaFormat"] = {
            "magic": "RCGA",
            "version": 1,
            "vertexStrideBytes": 16,
            "vertexLayout": "int16[3] qpos, int8[2] octNormal, uint16[2] uv, uint8[4] color0(ZoneIndex, MaterialPaletteId, EdgeWearAO, BldgLocalSlot)",
            "uvScale": 1.0 / cga_builder.UV_QUANT_SCALE,
        }
        existing_meta["cgaTileCount"] = len(cga_tiles)
        existing_meta["cgaTiles"] = cga_tiles
        meta_path.write_text(json.dumps(existing_meta, indent=2), encoding="utf-8")
        total_assets_bytes = sum(
            p.stat().st_size for p in out_dir.rglob("*")
            if p.is_file() and not (p.suffix == ".clod" and p.name != "city_kit.clod")
        )
        print(f"[Sion Baker] CGA-only complete | Total assets/maps/sion = {total_assets_bytes/1048576:.2f} MiB ({total_assets_bytes:,} B)")
        if total_assets_bytes > MAX_TOTAL_ASSETS_BYTES:
            raise RuntimeError(f"Total asset budget exceeded: {total_assets_bytes} bytes > {MAX_TOTAL_ASSETS_BYTES}")
        return

    # Cut obsolete single-monolith GLBs & legacy float32 heightmap
    for obsolete in ("sion_lod2.glb", "sion_lod1.glb", "heightmap.f32"):
        obs_path = out_dir / obsolete
        if obs_path.exists():
            obs_path.unlink()
            print(f"[Sion Baker] Removed obsolete {obs_path.name}")
    if args.clean_legacy and not args.terrain_only:
        for stale in tiles_dir.iterdir():
            if stale.is_file():
                stale.unlink()

    cE, cN = args.center_e, args.center_n
    e0, n0, e1, n1 = cE - HALF_EXTENT_M, cN - HALF_EXTENT_M, cE + HALF_EXTENT_M, cN + HALF_EXTENT_M

    print(
        f"[Sion Baker] Arena {ARENA_SIZE_M:.0f}m x {ARENA_SIZE_M:.0f}m (terrain {TILE_GRID}x{TILE_GRID} @ {TILE_SIZE_M:.0f}m, "
        f"bldg {BUILDING_TILE_GRID}x{BUILDING_TILE_GRID} @ {BUILDING_TILE_SIZE_M:.0f}m) "
        f"EPSG:2056 center=({cE:.1f}, {cN:.1f}) bbox=[{e0:.1f}..{e1:.1f}, {n0:.1f}..{n1:.1f}]"
    )
    tif_paths, stac_ids = acquire_swisstopo_data(cache_dir, e0, n0, e1, n1)

    wms_masks: dict[str, np.ndarray] | None = None
    try:
        wms_masks = acquire_wms_masks(cache_dir, e0, n0, e1, n1, SURFACE_TEX_RES)
    except Exception as exc:
        print(f"  [WMS warning] Falling back to DEM-only river/road synthesis ({exc})")

    print(f"[Sion Baker] Stitching & resampling swissALTI3D 0.5m to {GRID_RES}x{GRID_RES}...")
    hm, surf_dem_asl, base_elev, min_y, max_y = build_heightmap(
        tif_paths, cE, cN, cache_dir=cache_dir, out_dir=out_dir, wms_masks=wms_masks
    )
    hm_path = out_dir / "heightmap_05m.u16z"
    hm_min_y, hm_scale, dem_hash = export_heightmap_u16z(hm, hm_path)
    print(
        f"  heightmap_05m.u16z: {hm.shape}, {hm_path.stat().st_size:,} bytes, "
        f"baseElevationM={base_elev:.2f}m, Y=[{min_y:.2f}, {max_y:.2f}]m (scale={hm_scale:.6f}m/step, sha256={dem_hash[:12]}...)"
    )

    if args.terrain_only:
        meta_path = out_dir / "metadata.json"
        existing_meta = json.loads(meta_path.read_text(encoding="utf-8")) if meta_path.exists() else {}
        manifest_path = out_dir / "buildings_manifest.json"
        manifest_data = json.loads(manifest_path.read_text(encoding="utf-8"))
        fp_res_tris: list[np.ndarray] = []
        fp_ind_tris: list[np.ndarray] = []
        fp_fort_tris: list[np.ndarray] = []
        for b in manifest_data.get("buildings", []):
            cx, cz = float(b["center"][0]), float(b["center"][2])
            hx, hz = float(b["size"][0]) * 0.5, float(b["size"][2]) * 0.5
            gy = float(b.get("groundY", 0.0))
            p0 = np.array([cx - hx, gy, cz - hz])
            p1 = np.array([cx + hx, gy, cz - hz])
            p2 = np.array([cx + hx, gy, cz + hz])
            p3 = np.array([cx - hx, gy, cz + hz])
            t1 = np.stack([p0, p1, p2], axis=0)
            t2 = np.stack([p0, p2, p3], axis=0)
            st = b.get("archStyle", "residential")
            if st == "fortress":
                fp_fort_tris.extend((t1, t2))
            elif st == "industrial":
                fp_ind_tris.extend((t1, t2))
            else:
                fp_res_tris.extend((t1, t2))

        tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
        print(f"[Sion Baker] Synthesizing {SURFACE_TEX_RES}x{SURFACE_TEX_RES} terrain_surface.png + {SURFACE_MASK_RES}x{SURFACE_MASK_RES} terrain_surface_mask.png...")
        surf_png, mask_png = build_terrain_surface_texture(
            surf_dem_asl, base_elev, wms_masks, fp_res_tris, fp_ind_tris, fp_fort_tris,
            tlm_gdb=tlm_gdb, center_e=cE, center_n=cN,
        )
        surf_path = out_dir / "terrain_surface.png"
        surf_path.write_bytes(surf_png)
        mask_path = out_dir / "terrain_surface_mask.png"
        mask_path.write_bytes(mask_png)
        print(f"  terrain_surface.png: {len(surf_png):,} bytes ({len(surf_png)/1e6:.2f} MB)")
        print(f"  terrain_surface_mask.png: {len(mask_png):,} bytes ({len(mask_png)/1e6:.2f} MB)")

        meta = {
            "name": "Sion, Valais, Switzerland",
            "attribution": "Federal Office of Topography swisstopo",
            "sources": [
                "ch.swisstopo.swissalti3d (0.5m DTM, Open Government Data)",
                "ch.swisstopo.swisstlm3d (TLM_GEBAEUDE_FOOTPRINT 2D Footprints, Open Government Data)",
                "ch.swisstopo.swisssurface3d (Class-6/1 LiDAR Roof Reconstruction, Open Government Data)",
            ],
            "stacItems": stac_ids,
            "demAssetHash": dem_hash,
            "crs": "EPSG:2056",
            "originE": e0,
            "originN": n0,
            "centerE": cE,
            "centerN": cN,
            "baseElevationM": base_elev,
            "minY": round(min_y, 3),
            "maxY": round(max_y, 3),
            "reliefM": round(max_y - min_y, 3),
            "sizeMeters": ARENA_SIZE_M,
            "tileGrid": TILE_GRID,
            "tileSizeMeters": TILE_SIZE_M,
            "buildingTileGrid": BUILDING_TILE_GRID,
            "buildingTileSizeMeters": BUILDING_TILE_SIZE_M,
            "gridRes": GRID_RES,
            "cellSizeMeters": CELL_SIZE_M,
            "heightmapFile": "heightmap_05m.u16z",
            "heightmapFormat": "rdhm_v2_u16_zigzag_zlib",
            "heightmapMinY": hm_min_y,
            "heightmapScale": hm_scale,
            "surfaceTexture": "terrain_surface.png",
            "surfaceTextureSize": SURFACE_TEX_RES,
            "surfaceTextureFormat": "png_rgb_north_to_south_west_to_east",
            "surfaceMaskTexture": "terrain_surface_mask.png",
            "surfaceMaskTextureSize": SURFACE_MASK_RES,
            "surfaceMaskFormat": "png_rgba_rock_grass_asphalt_water",
            "collisionFormat": existing_meta.get("collisionFormat", {}),
            "rowOrder": "north_to_south_z_neg_to_pos",
            "colOrder": "west_to_east_x_neg_to_pos",
            "coordinateTransform": {
                "X": "E - centerE (East = +X)",
                "Y": "Z_asl - baseElevationM (Up = +Y)",
                "Z": "-(N - centerN) (North = -Z)",
            },
            "tileCount": existing_meta.get("tileCount", len(existing_meta.get("tiles", []))),
            "tiles": existing_meta.get("tiles", []),
        }
        outer_meta = reblend_outer_from_existing(out_dir, hm) if args.skip_outer else bake_outer_terrain(out_dir, cache_dir, cE, cN, base_elev, hm)
        existing_meta.update(meta)
        existing_meta.update(outer_meta)
        meta_path.write_text(json.dumps(existing_meta, indent=2), encoding="utf-8")
        total_assets_bytes = sum(
            p.stat().st_size for p in out_dir.rglob("*")
            if p.is_file() and not (p.suffix == ".clod" and p.name != "city_kit.clod")
        )
        print(f"[Sion Baker] Terrain-only complete | Total assets/maps/sion = {total_assets_bytes/(1024*1024):.2f} MiB (< {MAX_TOTAL_ASSETS_BYTES/(1024*1024):.0f} MiB limit)")
        if total_assets_bytes >= MAX_TOTAL_ASSETS_BYTES:
            raise RuntimeError(f"Total asset budget exceeded: {total_assets_bytes} bytes >= {MAX_TOTAL_ASSETS_BYTES}")
        return

    fp_res_tris: list[np.ndarray] = []
    fp_ind_tris: list[np.ndarray] = []
    fp_fort_tris: list[np.ndarray] = []
    tlm_fps = _load_tlm_building_footprints(cache_dir, cE, cN, e0, n0, e1, n1)
    for rec in tlm_fps:
        gy_rtd = float(sample_heightmap(hm, rec["cx"], rec["cz"]))
        arch_style = classify_building_surface(
            rec["objektart"], rec["name"], rec["cx"] + cE, -rec["cz"] + cN, gy_rtd + base_elev
        )
        tris = _triangulate_footprint_for_surface(rec["poly"], y_val=gy_rtd)
        if arch_style == "fortress":
            fp_fort_tris.extend(tris)
        elif arch_style == "industrial":
            fp_ind_tris.extend(tris)
        else:
            fp_res_tris.extend(tris)

    # Bake 4096x4096 terrain_surface.png albedo + 2048x2048 terrain_surface_mask.png
    print(f"[Sion Baker] Synthesizing {SURFACE_TEX_RES}x{SURFACE_TEX_RES} terrain_surface.png + {SURFACE_MASK_RES}x{SURFACE_MASK_RES} terrain_surface_mask.png...")
    tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
    surf_png, mask_png = build_terrain_surface_texture(
        surf_dem_asl, base_elev, wms_masks, fp_res_tris, fp_ind_tris, fp_fort_tris,
        tlm_gdb=tlm_gdb, center_e=cE, center_n=cN,
    )
    surf_path = out_dir / "terrain_surface.png"
    surf_path.write_bytes(surf_png)
    mask_path = out_dir / "terrain_surface_mask.png"
    mask_path.write_bytes(mask_png)
    print(f"  terrain_surface.png: {len(surf_png):,} bytes ({len(surf_png)/1e6:.2f} MB)")
    print(f"  terrain_surface_mask.png: {len(mask_png):,} bytes ({len(mask_png)/1e6:.2f} MB)")
    if len(surf_png) >= MAX_SURFACE_PNG_BYTES:
        raise RuntimeError(f"terrain_surface.png exceeded budget: {len(surf_png)} bytes")

    cga_fingerprint, cga_tiles, cga_raw_roof_b64 = bake_cga_city(
        hm, out_dir, tiles_dir, cE, cN, base_elev, e0, n0, e1, n1, cache_dir=cache_dir
    )

    meta = {
        "name": "Sion, Valais, Switzerland",
        "attribution": "Federal Office of Topography swisstopo",
        "sources": [
            "ch.swisstopo.swissalti3d (0.5m DTM, Open Government Data)",
            "ch.swisstopo.swisstlm3d (TLM_GEBAEUDE_FOOTPRINT 2D Footprints, Open Government Data)",
            "ch.swisstopo.swisssurface3d (Class-6/1 LiDAR Roof Reconstruction, Open Government Data)",
        ],
        "stacItems": stac_ids,
        "demAssetHash": dem_hash,
        "crs": "EPSG:2056",
        "originE": e0,
        "originN": n0,
        "centerE": cE,
        "centerN": cN,
        "baseElevationM": base_elev,
        "minY": round(min_y, 3),
        "maxY": round(max_y, 3),
        "reliefM": round(max_y - min_y, 3),
        "sizeMeters": ARENA_SIZE_M,
        "tileGrid": TILE_GRID,
        "tileSizeMeters": TILE_SIZE_M,
        "buildingTileGrid": BUILDING_TILE_GRID,
        "buildingTileSizeMeters": BUILDING_TILE_SIZE_M,
        "gridRes": GRID_RES,
        "cellSizeMeters": CELL_SIZE_M,
        "heightmapFile": "heightmap_05m.u16z",
        "heightmapFormat": "rdhm_v2_u16_zigzag_zlib",
        "heightmapMinY": hm_min_y,
        "heightmapScale": hm_scale,
        "surfaceTexture": "terrain_surface.png",
        "surfaceTextureSize": SURFACE_TEX_RES,
        "surfaceTextureFormat": "png_rgb_north_to_south_west_to_east",
        "surfaceMaskTexture": "terrain_surface_mask.png",
        "surfaceMaskTextureSize": SURFACE_MASK_RES,
        "surfaceMaskFormat": "png_rgba_rock_grass_asphalt_water",
        "rowOrder": "north_to_south_z_neg_to_pos",
        "colOrder": "west_to_east_x_neg_to_pos",
        "coordinateTransform": {
            "X": "E - centerE (East = +X)",
            "Y": "Z_asl - baseElevationM (Up = +Y)",
            "Z": "-(N - centerN) (North = -Z)",
        },
        "cgaCatalogFile": "buildings_cga.bin",
        "cgaCatalogVersion": cga_builder.RCGB_VERSION,
        "cgaAssetFingerprint": f"rcga:{cga_fingerprint}",
        "cgaRawRoofYB64": cga_raw_roof_b64,
        "cgaTileGrid": TILE_GRID,
        "cgaTileSizeMeters": TILE_SIZE_M,
        "rcgaFormat": {
            "magic": "RCGA",
            "version": 1,
            "vertexStrideBytes": 16,
            "vertexLayout": "int16[3] qpos, int8[2] octNormal, uint16[2] uv, uint8[4] color0(ZoneIndex, MaterialPaletteId, EdgeWearAO, BldgLocalSlot)",
            "uvScale": 1.0 / cga_builder.UV_QUANT_SCALE,
        },
        "cgaTileCount": len(cga_tiles),
        "cgaTiles": cga_tiles,
    }
    outer_meta = bake_outer_terrain(out_dir, cache_dir, cE, cN, base_elev, hm)
    meta_path = out_dir / "metadata.json"
    existing_full_meta = json.loads(meta_path.read_text(encoding="utf-8")) if meta_path.exists() else {}
    existing_full_meta.update(meta)
    existing_full_meta.update(outer_meta)
    meta_path.write_text(json.dumps(existing_full_meta, indent=2), encoding="utf-8")

    total_assets_bytes = sum(
        p.stat().st_size for p in out_dir.rglob("*")
        if p.is_file() and not (p.suffix == ".clod" and p.name != "city_kit.clod")
    )
    print(
        f"[Sion Baker] Summary: {len(cga_tiles)} CGA tiles | "
        f"Total assets/maps/sion = {total_assets_bytes/1048576:.2f} MiB (<= {MAX_TOTAL_ASSETS_BYTES/1048576:.0f} MiB limit)"
    )
    if total_assets_bytes >= MAX_TOTAL_ASSETS_BYTES:
        raise RuntimeError(f"Total asset budget exceeded: {total_assets_bytes} bytes >= {MAX_TOTAL_ASSETS_BYTES}")


if __name__ == "__main__":
    main()
