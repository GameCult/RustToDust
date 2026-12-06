#!/usr/bin/env python3
"""
Offline 36 km x 36 km Valais Alps outer horizon skirt baker for RustToDust (Sion).
Reads:
  - assets/maps/sion/metadata.json
  - assets/maps/sion/heightmap_05m.u16z (for exact +-1536 m seam weld)
  - assets/maps/sion/terrain_surface.png (for seamless +-1536 m albedo edge continuity)
  - ch.swisstopo.swissalti3d 2 m COGs page 1 (4 m float32 overviews via STAC + HTTP range)
Exports:
  - assets/maps/sion/alpine_horizon.bin (HORZ v1 zlib-compressed concentric Chebyshev ring mesh)
  - assets/maps/sion/alpine_horizon_albedo.png (1024x1024 RGB macro Valais geology + snowpack)
"""

from __future__ import annotations

import argparse
import concurrent.futures
import io
import json
import math
import re
import struct
import urllib.parse
import urllib.request
import zlib
from pathlib import Path

import imagecodecs
import numpy as np
import pyproj
import tifffile
from scipy.ndimage import gaussian_filter, map_coordinates, zoom

STAC_ALTI_URL = "https://data.geo.admin.ch/api/stac/v0.9/collections/ch.swisstopo.swissalti3d/items"
INNER_HALF_M = 1536.0
OUTER_HALF_M = 18000.0
OVERVIEW_RES_M = 4.0
TILE_OVERVIEW_PX = 250  # swissalti3d 2m COG page 1 is 250x250 @ 4m/px
ALBEDO_RES = 768
SKIRT_DROP_M = 4.5

# 15 expanding radial bands from 1536.0m to exactly 18000.0m (sum = 16464.0m)
RING_WIDTHS_M = [48.0, 72.0, 110.0, 160.0, 230.0, 320.0, 450.0, 620.0, 850.0, 1150.0, 1500.0, 2000.0, 2550.0, 3150.0, 3254.0]
# Segments per side per ring (r0..r15): 512 inner (6m weld), 2:1 steps at bands 3->4 and 8->9
RING_SEGS = [512, 512, 512, 512, 256, 256, 256, 256, 256, 128, 128, 128, 128, 128, 128, 128]


class HttpRangeFile(io.RawIOBase):
    def __init__(self, url: str) -> None:
        self.url = url
        req = urllib.request.Request(url, method="HEAD", headers={"User-Agent": "RustToDust-AlpineHorizon/1.0"})
        with urllib.request.urlopen(req, timeout=20) as r:
            self.length = int(r.headers["Content-Length"])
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
        req = urllib.request.Request(
            self.url,
            headers={"Range": f"bytes={self.pos}-{end}", "User-Agent": "RustToDust-AlpineHorizon/1.0"},
        )
        with urllib.request.urlopen(req, timeout=30) as r:
            data = r.read()
        self.pos += len(data)
        return data


def load_heightmap_u16z_fast(in_path: Path) -> np.ndarray:
    """Fast vectorized decode of heightmap_05m.u16z into float32 (gridRes, gridRes)."""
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


def fetch_stac_alti_catalog(wgs_bbox: tuple[float, float, float, float]) -> dict[tuple[int, int], tuple[int, str, str]]:
    bbox_str = f"{wgs_bbox[0]:.6f},{wgs_bbox[1]:.6f},{wgs_bbox[2]:.6f},{wgs_bbox[3]:.6f}"
    url: str | None = f"{STAC_ALTI_URL}?bbox={urllib.parse.quote(bbox_str)}&limit=100"
    best: dict[tuple[int, int], tuple[int, str, str]] = {}
    pages = 0
    while url:
        req = urllib.request.Request(url, headers={"User-Agent": "RustToDust-AlpineHorizon/1.0"})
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
                        best[(ek, nk)] = (yr, asset_name, asset["href"])
        next_url = None
        for link in data.get("links", []):
            if link.get("rel") == "next":
                next_url = link.get("href")
                break
        url = next_url
        pages += 1
        if pages > 60:
            break
    return best


def fetch_tile_page1(ek: int, nk: int, href: str, tile_cache_dir: Path) -> tuple[tuple[int, int], np.ndarray]:
    npy_path = tile_cache_dir / f"{ek}_{nk}_4m.npy"
    if npy_path.exists():
        arr = np.load(npy_path)
        if arr.shape == (TILE_OVERVIEW_PX, TILE_OVERVIEW_PX):
            return (ek, nk), arr
    with HttpRangeFile(href) as f:
        with tifffile.TiffFile(f) as tif:
            idx = 1 if len(tif.pages) > 1 else 0
            arr = tif.pages[idx].asarray().astype(np.float32)
    if arr.shape != (TILE_OVERVIEW_PX, TILE_OVERVIEW_PX):
        # Resample if source tile differs from 250x250
        arr = zoom(arr, (TILE_OVERVIEW_PX / arr.shape[0], TILE_OVERVIEW_PX / arr.shape[1]), order=1).astype(np.float32)
    tmp_path = tile_cache_dir / f".tmp_{ek}_{nk}.npy"
    np.save(tmp_path, arr)
    tmp_path.replace(npy_path)
    return (ek, nk), arr


def acquire_dem_mosaic(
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

    missing_from_cache = [(ek, nk) for (ek, nk) in needed if not (tile_cache_dir / f"{ek}_{nk}_4m.npy").exists()]
    catalog: dict[tuple[int, int], tuple[int, str, str]] = {}
    if missing_from_cache:
        tr = pyproj.Transformer.from_crs("EPSG:2056", "EPSG:4326", always_xy=True)
        lon0, lat0 = tr.transform(e0, n0)
        lon1, lat1 = tr.transform(e1, n1)
        print(f"[AlpineHorizon] Querying swissALTI3D STAC for {len(needed)} 1km tiles ({len(missing_from_cache)} uncached)...")
        catalog = fetch_stac_alti_catalog((lon0, lat0, lon1, lat1))

        tasks = [(ek, nk, catalog[(ek, nk)][2]) for (ek, nk) in missing_from_cache if (ek, nk) in catalog]
        with concurrent.futures.ThreadPoolExecutor(max_workers=16) as pool:
            futs = [pool.submit(fetch_tile_page1, ek, nk, href, tile_cache_dir) for (ek, nk, href) in tasks]
            done = 0
            for fut in concurrent.futures.as_completed(futs):
                fut.result()
                done += 1
                if done % 200 == 0 or done == len(futs):
                    print(f"  fetched {done}/{len(futs)} 4m DEM overviews")

    cols = ek_max - ek_min + 1
    rows = nk_max - nk_min + 1
    mosaic = np.full((rows * TILE_OVERVIEW_PX, cols * TILE_OVERVIEW_PX), np.nan, dtype=np.float32)

    valid_count = 0
    for ek in range(ek_min, ek_max + 1):
        for nk in range(nk_min, nk_max + 1):
            p = tile_cache_dir / f"{ek}_{nk}_4m.npy"
            if p.exists():
                arr = np.load(p)
                r0 = (nk_max - nk) * TILE_OVERVIEW_PX
                c0 = (ek - ek_min) * TILE_OVERVIEW_PX
                mosaic[r0 : r0 + TILE_OVERVIEW_PX, c0 : c0 + TILE_OVERVIEW_PX] = arr
                valid_count += 1

    print(f"[AlpineHorizon] Loaded {valid_count}/{len(needed)} 4m tiles into {mosaic.shape[1]}x{mosaic.shape[0]} mosaic")

    # Fill any out-of-border NaNs (if any) cleanly from nearest valid elevation
    if np.isnan(mosaic).any():
        from scipy.ndimage import distance_transform_edt

        mask = np.isnan(mosaic)
        _, idx = distance_transform_edt(mask, return_indices=True)
        mosaic[mask] = mosaic[idx[0][mask], idx[1][mask]]

    e_origin = ek_min * 1000.0
    n_top = (nk_max + 1) * 1000.0
    return mosaic, e_origin, n_top


def sample_dem_xz(
    mosaic: np.ndarray, e_origin: float, n_top: float, center_e: float, center_n: float, xs: np.ndarray, zs: np.ndarray
) -> np.ndarray:
    e_pts = center_e + xs
    n_pts = center_n - zs
    col_coords = (e_pts - e_origin) / OVERVIEW_RES_M - 0.5
    row_coords = (n_top - n_pts) / OVERVIEW_RES_M - 0.5
    return map_coordinates(mosaic, [row_coords, col_coords], order=1, mode="nearest").astype(np.float32)


def sample_inner_hm_xz(hm_rel: np.ndarray, xs: np.ndarray, zs: np.ndarray) -> np.ndarray:
    res = hm_rel.shape[0]
    step = (2.0 * INNER_HALF_M) / (res - 1)
    cx = np.clip((xs + INNER_HALF_M) / step, 0.0, float(res - 1))
    cz = np.clip((zs + INNER_HALF_M) / step, 0.0, float(res - 1))
    return map_coordinates(hm_rel, [cz, cx], order=1, mode="nearest").astype(np.float32)


def smooth_fbm_2d(res: int, seed: int) -> np.ndarray:
    rng = np.random.default_rng(seed)
    out = np.zeros((res, res), dtype=np.float32)
    amp = 0.5
    norm = 0.0
    for grid_n in (8, 16, 32, 64, 128):
        coarse = rng.random((grid_n, grid_n), dtype=np.float32)
        up = zoom(coarse, res / grid_n, order=1).astype(np.float32)
        out += up * amp
        norm += amp
        amp *= 0.5
    return out / norm


def generate_ring_coords(radius_m: float, segs_per_side: int) -> tuple[np.ndarray, np.ndarray]:
    """Generate 4 * segs_per_side vertices around a Chebyshev square ring in clockwise perimeter order (N->E->S->W)."""
    t = np.linspace(-radius_m, radius_m, segs_per_side, endpoint=False, dtype=np.float64)
    # Top edge (North, z = -r, x: -r -> +r)
    x_top = t
    z_top = np.full_like(t, -radius_m)
    # Right edge (East, x = +r, z: -r -> +r)
    x_right = np.full_like(t, radius_m)
    z_right = t
    # Bottom edge (South, z = +r, x: +r -> -r)
    x_bot = -t
    z_bot = np.full_like(t, radius_m)
    # Left edge (West, x = -r, z: +r -> -r)
    x_left = np.full_like(t, -radius_m)
    z_left = -t
    xs = np.concatenate([x_top, x_right, x_bot, x_left])
    zs = np.concatenate([z_top, z_right, z_bot, z_left])
    return xs, zs


def synthesize_albedo_and_snow(
    mosaic: np.ndarray,
    e_origin: float,
    n_top: float,
    center_e: float,
    center_n: float,
    base_elev: float,
    inner_surface_path: Path,
) -> tuple[np.ndarray, np.ndarray]:
    """Build 1024x1024 macro RGB albedo and matching snow-mask grid over [-18km, +18km]^2."""
    coords = np.linspace(-OUTER_HALF_M, OUTER_HALF_M, ALBEDO_RES, dtype=np.float64)
    xg, zg = np.meshgrid(coords, coords)
    dem_asl = sample_dem_xz(mosaic, e_origin, n_top, center_e, center_n, xg.ravel(), zg.ravel()).reshape(ALBEDO_RES, ALBEDO_RES)
    elev_rel = dem_asl - base_elev

    px_m = (2.0 * OUTER_HALF_M) / (ALBEDO_RES - 1)
    dem_smooth = gaussian_filter(dem_asl, sigma=0.75)
    gy, gx = np.gradient(dem_smooth, px_m)
    slope = np.hypot(gx, gy)
    normal_y = 1.0 / np.sqrt(1.0 + slope * slope)

    fbm1 = smooth_fbm_2d(ALBEDO_RES, seed=4101)
    fbm2 = smooth_fbm_2d(ALBEDO_RES, seed=4102)

    # Match bake_sion.py palette at valley/hill elevations so +-1536m join has identical tone
    valley_col = np.array([0.31, 0.36, 0.22], dtype=np.float32)
    hill_col = np.array([0.24, 0.31, 0.16], dtype=np.float32)
    forest_col = np.array([0.15, 0.22, 0.12], dtype=np.float32)
    alpine_meadow_col = np.array([0.33, 0.34, 0.21], dtype=np.float32)
    scree_col = np.array([0.42, 0.40, 0.36], dtype=np.float32)
    cliff_col = np.array([0.46, 0.45, 0.42], dtype=np.float32)
    snow_col = np.array([0.86, 0.89, 0.94], dtype=np.float32)

    hill_t = np.clip((elev_rel - 15.0) / 140.0, 0.0, 1.0)
    rgb = valley_col * (1.0 - hill_t[..., None]) + hill_col * hill_t[..., None]

    # Montane conifer forest belt (~650..1850 m ASL -> elev_rel 165..1365 m) on moderate slopes
    forest_band = np.clip((elev_rel - 110.0) / 160.0, 0.0, 1.0) * np.clip((1400.0 - elev_rel) / 260.0, 0.0, 1.0)
    forest_slope = np.clip((normal_y - 0.72) / 0.14, 0.0, 1.0)
    forest_patch = np.clip(0.35 + 0.85 * fbm1, 0.0, 1.0)
    forest_w = forest_band * forest_slope * forest_patch * 0.78
    rgb = rgb * (1.0 - forest_w[..., None]) + forest_col * forest_w[..., None]

    # Subalpine meadow / pasture (~1800..2350 m ASL -> elev_rel 1320..1870 m)
    alp_band = np.clip((elev_rel - 1200.0) / 220.0, 0.0, 1.0) * np.clip((1950.0 - elev_rel) / 240.0, 0.0, 1.0)
    rgb = rgb * (1.0 - alp_band[..., None] * 0.75) + alpine_meadow_col * (alp_band[..., None] * 0.75)

    # High alpine scree / moraine (> 2150 m ASL -> elev_rel > 1670 m)
    scree_t = np.clip((elev_rel - 1580.0) / 300.0, 0.0, 1.0)
    rgb = rgb * (1.0 - scree_t[..., None] * 0.88) + scree_col * (scree_t[..., None] * 0.88)

    # Exposed slate/gneiss cliffs (steep slopes anywhere)
    cliff_t = np.clip((0.86 - normal_y) / 0.16, 0.0, 1.0)
    strata = 0.5 + 0.5 * np.sin(dem_asl * 0.25 + fbm1 * 4.0)
    cliff_shaded = cliff_col + (strata[..., None] - 0.5) * 0.06 + (fbm2[..., None] - 0.5) * 0.05
    rgb = rgb * (1.0 - cliff_t[..., None]) + cliff_shaded * cliff_t[..., None]

    # High Valais snowpack & glaciers (> 2350 m ASL -> elev_rel > 1870 m, lower on north-facing aspects: gy > 0)
    north_aspect = np.clip(gy * 0.45, -0.25, 0.35)
    snow_alt = np.clip((elev_rel + north_aspect * 350.0 - 1780.0 + (fbm1 - 0.5) * 260.0) / 320.0, 0.0, 1.0)
    snow_hold = np.clip((normal_y - 0.56) / 0.22, 0.0, 1.0)
    snow_mask = np.clip(snow_alt * snow_hold, 0.0, 1.0)
    rgb = rgb * (1.0 - snow_mask[..., None] * 0.92) + snow_col * (snow_mask[..., None] * 0.92)

    rgb += (fbm2[..., None] - 0.5) * 0.04

    # Blend edge pixels of inner terrain_surface.png inside [-1536, +1536] for exact visual seam continuity
    if inner_surface_path.exists():
        surf_img = imagecodecs.png_decode(inner_surface_path.read_bytes())[..., :3].astype(np.float32) / 255.0
        sh, sw = surf_img.shape[:2]
        in_x = np.clip((xg + INNER_HALF_M) / (2.0 * INNER_HALF_M) * (sw - 1), 0.0, sw - 1.0)
        in_z = np.clip((zg + INNER_HALF_M) / (2.0 * INNER_HALF_M) * (sh - 1), 0.0, sh - 1.0)
        inner_rgb = np.stack(
            [
                map_coordinates(surf_img[..., c], [in_z, in_x], order=1, mode="nearest")
                for c in range(3)
            ],
            axis=-1,
        )
        cheb = np.maximum(np.abs(xg), np.abs(zg))
        seam_w = np.clip(1.0 - (cheb - INNER_HALF_M) / 260.0, 0.0, 1.0)
        rgb = rgb * (1.0 - seam_w[..., None]) + inner_rgb * seam_w[..., None]

    rgb_u8 = np.clip(np.round(rgb * 255.0), 0, 255).astype(np.uint8)
    return rgb_u8, snow_mask.astype(np.float32)


def build_horizon_mesh(
    mosaic: np.ndarray,
    e_origin: float,
    n_top: float,
    center_e: float,
    center_n: float,
    base_elev: float,
    hm_rel: np.ndarray,
    snow_grid: np.ndarray,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    radii = [INNER_HALF_M]
    for w in RING_WIDTHS_M:
        radii.append(radii[-1] + w)
    assert abs(radii[-1] - OUTER_HALF_M) < 1e-3, f"Expected outer radius {OUTER_HALF_M}, got {radii[-1]}"
    assert len(radii) == len(RING_SEGS)

    ring_start: list[int] = []
    all_x: list[np.ndarray] = []
    all_z: list[np.ndarray] = []
    all_y: list[np.ndarray] = []
    all_is_flange_flags: list[bool] = []

    def sample_heights_and_normals(xs: np.ndarray, zs: np.ndarray, is_inner: bool) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
        dem_y = sample_dem_xz(mosaic, e_origin, n_top, center_e, center_n, xs, zs) - base_elev
        hm_y = sample_inner_hm_xz(hm_rel, xs, zs)
        if is_inner:
            ys = hm_y - 0.08
        else:
            cheb = np.maximum(np.abs(xs), np.abs(zs))
            w = np.clip((cheb - INNER_HALF_M) / 140.0, 0.0, 1.0)
            w = w * w * (3.0 - 2.0 * w)
            ys = hm_y * (1.0 - w) + dem_y * w

        # Analytical DEM finite-difference normals on 4m overview mosaic
        eps = 8.0
        y_px = sample_dem_xz(mosaic, e_origin, n_top, center_e, center_n, xs + eps, zs) - base_elev
        y_nx = sample_dem_xz(mosaic, e_origin, n_top, center_e, center_n, xs - eps, zs) - base_elev
        y_pz = sample_dem_xz(mosaic, e_origin, n_top, center_e, center_n, xs, zs + eps) - base_elev
        y_nz = sample_dem_xz(mosaic, e_origin, n_top, center_e, center_n, xs, zs - eps) - base_elev
        nx = y_nx - y_px
        ny = np.full_like(nx, 2.0 * eps)
        nz = y_nz - y_pz
        inv_l = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-12)
        nrms = np.stack([nx * inv_l, ny * inv_l, nz * inv_l], axis=-1).astype(np.float32)

        # Sample snow mask from synthesized 1024x1024 snow grid
        su = np.clip((xs + OUTER_HALF_M) / (2.0 * OUTER_HALF_M) * (ALBEDO_RES - 1), 0.0, ALBEDO_RES - 1.0)
        sv = np.clip((zs + OUTER_HALF_M) / (2.0 * OUTER_HALF_M) * (ALBEDO_RES - 1), 0.0, ALBEDO_RES - 1.0)
        snow = map_coordinates(snow_grid, [sv, su], order=1, mode="nearest").astype(np.float32)
        return ys.astype(np.float32), nrms, snow

    xs_list: list[np.ndarray] = []
    zs_list: list[np.ndarray] = []
    ys_list: list[np.ndarray] = []
    nrms_list: list[np.ndarray] = []
    snow_list: list[np.ndarray] = []

    offset = 0
    # Optional Ring -1: downward inner weld flange at r=1536m so zero pinhole seam can ever appear
    xs_f, zs_f = generate_ring_coords(INNER_HALF_M, RING_SEGS[0])
    ys_inner, nrms_inner, snow_inner = sample_heights_and_normals(xs_f, zs_f, is_inner=True)
    flange_start = offset
    xs_list.append(xs_f)
    zs_list.append(zs_f)
    ys_list.append((ys_inner - SKIRT_DROP_M).astype(np.float32))
    nrms_list.append(nrms_inner)
    snow_list.append(snow_inner)
    offset += len(xs_f)

    for r_idx, (rad, segs) in enumerate(zip(radii, RING_SEGS)):
        xs, zs = generate_ring_coords(rad, segs)
        if r_idx == 0:
            ys, nrms, snow = ys_inner, nrms_inner, snow_inner
        else:
            ys, nrms, snow = sample_heights_and_normals(xs, zs, is_inner=False)
        ring_start.append(offset)
        xs_list.append(xs)
        zs_list.append(zs)
        ys_list.append(ys)
        nrms_list.append(nrms)
        snow_list.append(snow)
        offset += len(xs)

    vx = np.concatenate(xs_list).astype(np.float32)
    vy = np.concatenate(ys_list).astype(np.float32)
    vz = np.concatenate(zs_list).astype(np.float32)
    vnrm = np.concatenate(nrms_list, axis=0).astype(np.float32)
    vsnow = np.concatenate(snow_list).astype(np.float32)

    tris: list[tuple[int, int, int]] = []

    # Flange strip connecting flange_start -> ring_start[0] (Godot CW front-face facing inward toward arena)
    n0 = 4 * RING_SEGS[0]
    r0_s = ring_start[0]
    for i in range(n0):
        i_next = (i + 1) % n0
        f0 = flange_start + i
        f1 = flange_start + i_next
        g0 = r0_s + i
        g1 = r0_s + i_next
        tris.append((f0, g0, g1))
        tris.append((f0, g1, f1))

    # Surface bands connecting ring_start[k] -> ring_start[k+1]
    surface_tri_start = len(tris)
    for k in range(len(radii) - 1):
        s_in = RING_SEGS[k]
        s_out = RING_SEGS[k + 1]
        in_base = ring_start[k]
        out_base = ring_start[k + 1]
        n_in = 4 * s_in
        n_out = 4 * s_out
        if s_in == s_out:
            for i in range(n_in):
                in0 = in_base + i
                in1 = in_base + (i + 1) % n_in
                out0 = out_base + i
                out1 = out_base + (i + 1) % n_out
                # Godot Spatial cull_back uses CW front-face winding: cross(v1 - v0, v2 - v0).y < 0
                tris.append((in0, out1, in1))
                tris.append((in0, out0, out1))
        elif s_in == 2 * s_out:
            for j in range(n_out):
                i0 = (2 * j) % n_in
                i1 = (2 * j + 1) % n_in
                i2 = (2 * j + 2) % n_in
                o0 = j
                o1 = (j + 1) % n_out
                in0 = in_base + i0
                in1 = in_base + i1
                in2 = in_base + i2
                out0 = out_base + o0
                out1 = out_base + o1
                tris.append((in0, out0, in1))
                tris.append((in1, out0, out1))
                tris.append((in1, out1, in2))
        else:
            raise RuntimeError(f"Unsupported segment step {s_in} -> {s_out}")

    indices = np.array(tris, dtype=np.uint32)

    # Verify Godot CW upward-facing winding on all surface triangles (cross(v1 - v0, v2 - v0).y < 0)
    surf_tris = indices[surface_tri_start:]
    p0 = np.stack([vx[surf_tris[:, 0]], vy[surf_tris[:, 0]], vz[surf_tris[:, 0]]], axis=-1)
    p1 = np.stack([vx[surf_tris[:, 1]], vy[surf_tris[:, 1]], vz[surf_tris[:, 1]]], axis=-1)
    p2 = np.stack([vx[surf_tris[:, 2]], vy[surf_tris[:, 2]], vz[surf_tris[:, 2]]], axis=-1)
    cross_y = np.cross(p1 - p0, p2 - p0)[:, 1]
    flipped = int(np.sum(cross_y >= 0.0))
    if flipped > 0:
        raise RuntimeError(f"Detected {flipped} inverted surface triangles in alpine horizon mesh!")

    return vx, vy, vz, vnrm, vsnow, indices


def export_horz_v1(
    out_path: Path,
    vx: np.ndarray,
    vy: np.ndarray,
    vz: np.ndarray,
    vnrm: np.ndarray,
    vsnow: np.ndarray,
    indices: np.ndarray,
) -> int:
    vcount = len(vx)
    icount = int(indices.size)
    # 16-byte packed vertex struct: <fffBBBB (x, y, z, nx_q, ny_q, nz_q, snow_q)
    vert_dt = np.dtype([
        ("x", "<f4"), ("y", "<f4"), ("z", "<f4"),
        ("nx", "u1"), ("ny", "u1"), ("nz", "u1"), ("snow", "u1"),
    ])
    verts = np.empty(vcount, dtype=vert_dt)
    verts["x"] = vx
    verts["y"] = vy
    verts["z"] = vz
    verts["nx"] = np.clip(np.round((vnrm[:, 0] * 0.5 + 0.5) * 255.0), 0, 255).astype(np.uint8)
    verts["ny"] = np.clip(np.round((vnrm[:, 1] * 0.5 + 0.5) * 255.0), 0, 255).astype(np.uint8)
    verts["nz"] = np.clip(np.round((vnrm[:, 2] * 0.5 + 0.5) * 255.0), 0, 255).astype(np.uint8)
    verts["snow"] = np.clip(np.round(vsnow * 255.0), 0, 255).astype(np.uint8)

    raw_payload = verts.tobytes() + np.ascontiguousarray(indices, dtype="<u4").tobytes()
    compressed = zlib.compress(raw_payload, level=9)
    header = struct.pack("<4sIIIff", b"HORZ", 1, vcount, icount, INNER_HALF_M, OUTER_HALF_M)
    out_path.write_bytes(header + compressed)
    return out_path.stat().st_size


def main() -> int:
    parser = argparse.ArgumentParser(description="Bake 36km x 36km Swisstopo Valais Alps outer horizon skirt for Sion.")
    parser.add_argument("--sion-dir", type=Path, default=Path(__file__).resolve().parents[3] / "assets" / "maps" / "sion")
    parser.add_argument("--cache-dir", type=Path, default=Path.home() / "nibu-ci" / "sion-cache")
    args = parser.parse_args()

    sion_dir: Path = args.sion_dir
    meta = json.loads((sion_dir / "metadata.json").read_text(encoding="utf-8"))
    center_e = float(meta["centerE"])
    center_n = float(meta["centerN"])
    base_elev = float(meta["baseElevationM"])
    hm_path = sion_dir / meta.get("heightmapFile", "heightmap_05m.u16z")
    surf_path = sion_dir / meta.get("surfaceTexture", "terrain_surface.png")

    print(f"[AlpineHorizon] Sion center=({center_e}, {center_n}), baseElev={base_elev:.2f}m")
    hm_rel = load_heightmap_u16z_fast(hm_path)
    mosaic, e_origin, n_top = acquire_dem_mosaic(args.cache_dir, center_e, center_n)

    # Verify iconic Valais peaks inside [-18km, +18km]
    peaks = [
        ("Wildhorn", 2594000.0, 1134000.0),
        ("Mont Gele", 2590000.0, 1105000.0),
        ("Pic d'Arzinol", 2600000.0, 1106000.0),
        ("Becs de Bosson", 2606000.0, 1113000.0),
        ("Haut de Cry", 2582000.0, 1122000.0),
        ("Dent de Nendaz", 2589000.0, 1110000.0),
    ]
    for name, pe, pn in peaks:
        px = np.array([pe - center_e], dtype=np.float64)
        pz = np.array([center_n - pn], dtype=np.float64)
        elev = float(sample_dem_xz(mosaic, e_origin, n_top, center_e, center_n, px, pz)[0])
        print(f"  DEM sample {name:16s} @ ({pe:.0f}, {pn:.0f}): {elev:.1f}m ASL (local Y={elev - base_elev:.1f}m)")

    albedo_u8, snow_grid = synthesize_albedo_and_snow(
        mosaic, e_origin, n_top, center_e, center_n, base_elev, surf_path
    )
    albedo_path = sion_dir / "alpine_horizon_albedo.png"
    albedo_path.write_bytes(imagecodecs.png_encode(albedo_u8, level=9))

    vx, vy, vz, vnrm, vsnow, indices = build_horizon_mesh(
        mosaic, e_origin, n_top, center_e, center_n, base_elev, hm_rel, snow_grid
    )
    bin_path = sion_dir / "alpine_horizon.bin"
    bin_bytes = export_horz_v1(bin_path, vx, vy, vz, vnrm, vsnow, indices)
    alb_bytes = albedo_path.stat().st_size
    total_horizon = bin_bytes + alb_bytes
    total_sion = sum(p.stat().st_size for p in sion_dir.rglob("*") if p.is_file())

    print(
        f"[AlpineHorizon] Baked {len(vx):,} verts, {len(indices):,} tris -> "
        f"{bin_path.name}={bin_bytes:,} B + {albedo_path.name}={alb_bytes:,} B = {total_horizon / 1024.0:.1f} KiB "
        f"(total Sion bundle={total_sion / (1024 * 1024):.2f} MiB / 85.0 MiB max)"
    )
    if total_horizon >= 1_258_291:
        raise RuntimeError(f"Horizon asset budget exceeded 1.2 MiB: {total_horizon} B")
    if total_sion >= 85 * 1024 * 1024:
        raise RuntimeError(f"Total Sion bundle exceeded 85 MiB: {total_sion} B")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
