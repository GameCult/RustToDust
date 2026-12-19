#!/usr/bin/env python3
"""
Offline swisstopo swissSURFACE3D (15-20+ pts/m^2) LiDAR constraint & terrain-asset miner
for RustToDust Sion (Cut 18b-1).

Single-pass cached extraction over the 16 Sion core `.las.zip` tiles (3072m x 3072m):
  1. Stream 1 (Class 2 Ground -> Delaunay TIN micro-facets):
       `assets/maps/sion/terrain_leadr_inner.u16z` ("RDLD" v1 zlib raw float16 moments)
       at 2048x2048 (1.5 m/px, NW->SE matching terrain_surface_mask.png).
  2. Stream 2 (Class 3 Vegetation, AGL-filtered against heightmap_05m.u16z):
       `assets/maps/sion/terrain_veg_density.png` (2048x2048 RGBA8, NW->SE):
         R = Class 3 woody-shrub density (h_agl in [0.45..3.20] m, 0..255)
         G = shrub/low-canopy mean height / 4.0 m (clamp(h/4.0, 0, 1) * 255)
         B = tall canopy cover (h_agl > 3.20 m, 0..255)
         A = 255 (valid LiDAR coverage across the 3x3 km Sion core)
  3. Stream 3 (Class 6 Building + Class 1/2 Ruin envelopes, cached outside git):
       `$CACHE/swisssurface3d/constraints_sion.json` (Valere & Tourbillon silhouettes)
       `$CACHE/swisssurface3d/building_class6_constraints.npz` (all 2,319+ Sion buildings for Cut 18b-2)

RDLD v1 Binary Format (`assets/maps/sion/terrain_leadr_inner.u16z`):
  Header (24 bytes, little-endian `<4sIIIII`):
    [0..4]   magic            : b"RDLD"
    [4..8]   version          : uint32 = 1
    [8..12]  res              : uint32 = 2048 (width == height, NW->SE, 1.5 m/px over [-1536, +1536])
    [12..16] flags            : uint32 bitmask:
                                  bit 0 (0x1) = IEEE-754 float16 moments
                                  bit 1 (0x2) = mantissa trim2 (& 0xFFFC)
                                  bit 2 (0x4) = piecewise-step float16 quantization with strict PSD repair
                                  (default Cut 18b-1 value: flags = 5)
    [16..20] covBytesOffset   : uint32 = res * res * 2 * 2  (16,777,216 B for res=2048)
    [20..24] uncompressedBytes: uint32 = res * res * 6 * 2  (50,331,648 B for res=2048)
  Payload (bytes [24..EOF]):
    zlib-compressed (RFC 1950, level=6) concatenation of two row-major NW->SE textures:
      Buffer 0 [0 .. covBytesOffset):
        shape (res, res, 2), dtype <f2 (Godot Image.Format.Rgh):
          ch0 = M1_x = E[dy/dx]   (clamped [-8, +8])
          ch1 = M1_y = E[dy/dz]   (clamped [-8, +8])
      Buffer 1 [covBytesOffset .. uncompressedBytes):
        shape (res, res, 4), dtype <f2 (Godot Image.Format.Rgbah):
          ch0 = M2_xx = E[(dy/dx)^2]    (guaranteed >= M1_x^2)
          ch1 = M2_yy = E[(dy/dz)^2]    (guaranteed >= M1_y^2)
          ch2 = M2_xy = E[(dy/dx)*(dy/dz)]  (guaranteed |cov_xy| <= sqrt(var_x * var_y))
          ch3 = valid_ground in [0.0, 1.0]  (0.0 inside buildings / unmeasured holes)
  GLSL consumer (Dupuy et al. 2013 linear-mipmappable LEADR):
    vec2 m1 = texture(leadr_m1_tex, uv).rg;
    vec4 m2 = texture(leadr_m2_tex, uv);
    vec3 n_leadr = normalize(vec3(-m1.x, 1.0, -m1.y));
    vec3 cov = vec3(max(0.0, m2.x - m1.x * m1.x),
                    max(0.0, m2.y - m1.y * m1.y),
                    m2.z - m1.x * m1.y);
    float valid = m2.w;
"""

from __future__ import annotations

import concurrent.futures
import json
import math
import os
import shutil
import struct
import sys
import time
import urllib.request
import zipfile
import zlib
from pathlib import Path

import imagecodecs
import numpy as np
import pyproj
import shapely
from scipy.ndimage import binary_dilation, gaussian_filter
from scipy.spatial import Delaunay, QhullError

ARENA_SIZE_M = 3072.0
HALF_EXTENT_M = 1536.0
GRID_RES = 6145
CELL_SIZE_M = ARENA_SIZE_M / (GRID_RES - 1)  # 0.5 m exact

LEADR_RES = 2048
LEADR_CELL_M = ARENA_SIZE_M / LEADR_RES  # 1.5 m exact
VEG_RES = 2048
VEG_CELL_M = ARENA_SIZE_M / VEG_RES  # 1.5 m exact

RDLD_MAGIC = b"RDLD"
RDLD_VERSION = 1
RDLD_FLAG_FLOAT16 = 0x1
RDLD_FLAG_TRIM2 = 0x2
RDLD_FLAG_PIECEWISE_Q = 0x4

STAC_SURFACE3D_URL = "https://data.geo.admin.ch/api/stac/v0.9/collections/ch.swisstopo.swisssurface3d/items"

# Deterministic fallback constraints matching measured swisstopo 2594-1120 LiDAR
# Used only if `cga_builder.py` is invoked without cached `constraints_sion.json`.
DEFAULT_LANDMARK_CONSTRAINTS: dict = {
    "source": "fallback_swisssurface3d_2022_2594-1120",
    "valere": {
        "ne_wing": {"n": 6060, "p50": 119.5, "p95": 122.85, "max": 124.8},
        "ne_spur": {
            "n": 1918,
            "p50": 124.2,
            "p95": 126.60,
            "max": 126.81,
            "xmin": 168.0,
            "xmax": 183.9,
            "zmin": -265.6,
            "zmax": -254.0,
        },
        "south_tower": {"n": 1107, "p50": 119.8, "p95": 123.25, "max": 125.0},
        "west_wing": {"n": 677, "p50": 126.0, "p95": 132.96, "max": 135.2},
    },
    "tourbillon": {
        "west_curtain": {"n": 1200, "p50": 175.8, "p95": 178.5, "max": 180.4},
        "courtyard_floor": {"n": 800, "p50": 169.5, "p95": 172.0, "min": 167.5},
        "center_keep": {"n": 1415, "p50": 178.8, "p95": 180.67, "max": 182.8},
        "east_chapel": {"n": 8156, "p50": 179.9, "p95": 181.48, "max": 189.3},
        "east_chapel_peak": {"n": 1185, "p50": 183.2, "p95": 186.0, "max": 189.3},
        "donjon": {"n": 420, "p50": 168.5, "p95": 169.77, "max": 171.2},
    },
}


# ---------------------------------------------------------------------------
# Heightmap sampling helper (matches bake_sion.sample_heightmap exactly)
# ---------------------------------------------------------------------------
def sample_heightmap(hm: np.ndarray, x: np.ndarray, z: np.ndarray) -> np.ndarray:
    fx = np.clip((x + HALF_EXTENT_M) / CELL_SIZE_M, 0.0, GRID_RES - 1.00001)
    fz = np.clip((z + HALF_EXTENT_M) / CELL_SIZE_M, 0.0, GRID_RES - 1.00001)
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
# STAC acquisition & local cache management (strictly outside git repo)
# ---------------------------------------------------------------------------
def _fetch_json(url: str) -> dict:
    req = urllib.request.Request(url, headers={"User-Agent": "RustToDust-SionLidarMiner/1.0"})
    with urllib.request.urlopen(req, timeout=60) as resp:
        return json.loads(resp.read().decode("utf-8"))


def _download_file(url: str, dst: Path, idx: int, total: int) -> Path:
    if dst.exists() and dst.stat().st_size > 1024:
        return dst
    dst.parent.mkdir(parents=True, exist_ok=True)
    tmp = dst.with_suffix(dst.suffix + ".part")
    t0 = time.perf_counter()
    req = urllib.request.Request(url, headers={"User-Agent": "RustToDust-SionLidarMiner/1.0"})
    with urllib.request.urlopen(req, timeout=180) as resp, open(tmp, "wb") as f:
        shutil.copyfileobj(resp, f, length=1024 * 1024)
    os.replace(tmp, dst)
    dt = time.perf_counter() - t0
    mb = dst.stat().st_size / (1024.0 * 1024.0)
    print(f"  [LiDAR Download {idx}/{total}] {dst.name} ({mb:.1f} MiB in {dt:.1f}s)", flush=True)
    return dst


def acquire_swisssurface3d_tiles(
    cache_dir: Path,
    center_e: float,
    center_n: float,
    ring_half_m: float = HALF_EXTENT_M,
    max_download_workers: int = 4,
    keep_raw: bool = True,
) -> list[tuple[str, Path]]:
    """Query swisstopo STAC for ch.swisstopo.swisssurface3d and persist `.las.zip` tiles in `raw_laz/` outside git."""
    del keep_raw  # Raw tiles are always persisted in raw_laz/ and never purged.
    lidar_dir = cache_dir / "swisssurface3d"
    raw_dir = lidar_dir / "raw_laz"
    raw_dir.mkdir(parents=True, exist_ok=True)

    tr = pyproj.Transformer.from_crs("EPSG:2056", "EPSG:4326", always_xy=True)
    lon0, lat0 = tr.transform(center_e - ring_half_m, center_n - ring_half_m)
    lon1, lat1 = tr.transform(center_e + ring_half_m, center_n + ring_half_m)

    stac_cache = lidar_dir / f"stac_items_{int(center_e)}_{int(center_n)}_{int(ring_half_m)}.json"
    if stac_cache.exists():
        features = json.loads(stac_cache.read_text(encoding="utf-8"))
    else:
        url = f"{STAC_SURFACE3D_URL}?bbox={lon0:.6f},{lat0:.6f},{lon1:.6f},{lat1:.6f}&limit=100"
        features = []
        while url:
            page = _fetch_json(url)
            features.extend(page.get("features", []))
            next_url = None
            for lnk in page.get("links", []):
                if lnk.get("rel") == "next":
                    next_url = lnk.get("href")
                    break
            url = next_url
        stac_cache.write_text(json.dumps(features, indent=2), encoding="utf-8")

    # Resolve tile download list into raw_laz/, reusing any existing copy in legacy cache locations.
    tasks: list[tuple[str, str, Path]] = []
    for feat in sorted(features, key=lambda x: x["id"]):
        tid = feat["id"]
        assets = feat.get("assets", {})
        las_keys = [k for k in assets if k.endswith(".las.zip")]
        if not las_keys:
            continue
        fname = las_keys[0]
        href = assets[fname]["href"]
        dst = raw_dir / fname
        if not (dst.exists() and dst.stat().st_size > 1024):
            for alt in (lidar_dir / fname, cache_dir / fname):
                if alt.exists() and alt.stat().st_size > 1024:
                    print(f"  [LiDAR Cache] Reusing existing {alt} -> {dst}", flush=True)
                    shutil.move(str(alt), str(dst))
                    break
        tasks.append((tid, href, dst))

    missing = [(i + 1, tid, href, dst) for i, (tid, href, dst) in enumerate(tasks) if not (dst.exists() and dst.stat().st_size > 1024)]
    if missing:
        print(f"[LiDAR] Downloading {len(missing)}/{len(tasks)} missing .las.zip tiles into {raw_dir}...", flush=True)
        with concurrent.futures.ThreadPoolExecutor(max_workers=max_download_workers) as pool:
            futs = [
                pool.submit(_download_file, href, dst, idx, len(tasks))
                for idx, _tid, href, dst in missing
            ]
            for fut in concurrent.futures.as_completed(futs):
                fut.result()
    else:
        print(f"[LiDAR] All {len(tasks)} .las.zip tiles already cached in {raw_dir}.", flush=True)

    return [(tid, dst) for tid, _href, dst in tasks]


# ---------------------------------------------------------------------------
# Pure-NumPy LAS 1.2 / 1.4 decoder (zero laspy dependency)
# ---------------------------------------------------------------------------
def decode_las_zip(
    zip_path: Path,
    center_e: float,
    center_n: float,
    base_elev: float,
    clip_half_m: float = HALF_EXTENT_M + 10.0,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, int]:
    """
    Decode an uncompressed LAS 1.2/1.4 file inside a `.las.zip` archive directly to
    RTD world coordinates `(px, py, pz)` float32 + ASPRS `cls` uint8.
    Returns `(px, py, pz, cls, raw_total_points)`.
    """
    with zipfile.ZipFile(zip_path, "r") as zf:
        las_names = [n for n in zf.namelist() if n.lower().endswith(".las")]
        if not las_names:
            raise RuntimeError(f"No .las member found inside {zip_path}")
        raw = zf.read(las_names[0])

    if len(raw) < 227 or raw[:4] != b"LASF":
        raise RuntimeError(f"Invalid LASF header in {zip_path}")

    hdr_size = struct.unpack_from("<H", raw, 94)[0]
    pt_off = struct.unpack_from("<I", raw, 96)[0]
    rec_fmt = struct.unpack_from("<B", raw, 104)[0] & 0x3F
    rec_len = struct.unpack_from("<H", raw, 105)[0]
    n_pts = struct.unpack_from("<I", raw, 107)[0]
    if n_pts == 0 and hdr_size >= 375:
        n_pts = struct.unpack_from("<Q", raw, 247)[0]
    sx, sy, sz, ox, oy, oz = struct.unpack_from("<6d", raw, 131)

    avail_pts = (len(raw) - pt_off) // rec_len
    n_pts = min(int(n_pts), int(avail_pts))

    cls_off = 16 if rec_fmt >= 6 else 15
    rec_dtype = np.dtype({
        "names": ["x", "y", "z", "cls"],
        "formats": ["<i4", "<i4", "<i4", "u1"],
        "offsets": [0, 4, 8, cls_off],
        "itemsize": rec_len,
    })
    arr = np.frombuffer(raw, dtype=rec_dtype, count=n_pts, offset=pt_off)

    # Convert in float64 before subtracting large LV95 offsets so zero float32 precision loss
    px = (arr["x"].astype(np.float64) * sx + (ox - center_e)).astype(np.float32)
    py = (arr["z"].astype(np.float64) * sz + (oz - base_elev)).astype(np.float32)
    pz = (-(arr["y"].astype(np.float64) * sy + (oy - center_n))).astype(np.float32)
    cls = arr["cls"].copy()
    if rec_fmt < 6:
        cls &= np.uint8(0x1F)

    in_clip = (
        (px >= -clip_half_m) & (px <= clip_half_m)
        & (pz >= -clip_half_m) & (pz <= clip_half_m)
    )
    if not np.all(in_clip):
        px = px[in_clip]
        py = py[in_clip]
        pz = pz[in_clip]
        cls = cls[in_clip]
    return px, py, pz, cls, n_pts


# ---------------------------------------------------------------------------
# Stream 1 worker: 100 m sub-block exact 2D Delaunay TIN LEADR moment accumulator
# ---------------------------------------------------------------------------
def _leadr_subblock_worker(args: tuple) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, int]:
    """
    Worker over a single 100m x 100m (+3m halo) Class 2 ground sub-block.
    Returns sparse `(flat_idx, w_sum, sx_sum, sy_sum, sxx_sum, syy_sum, sxy_sum, tri_count)`.
    """
    pts_x, pts_y, pts_z, bx0, bx1, bz0, bz1, res, cell_m = args
    empty_i = np.empty(0, dtype=np.int32)
    empty_f = np.empty(0, dtype=np.float64)
    if len(pts_x) < 4:
        return empty_i, empty_f, empty_f, empty_f, empty_f, empty_f, empty_f, 0

    xy = np.column_stack([pts_x.astype(np.float64), pts_z.astype(np.float64)])
    try:
        tri = Delaunay(xy, qhull_options="QJ")
    except QhullError:
        return empty_i, empty_f, empty_f, empty_f, empty_f, empty_f, empty_f, 0

    simplices = tri.simplices
    if len(simplices) == 0:
        return empty_i, empty_f, empty_f, empty_f, empty_f, empty_f, empty_f, 0

    i0, i1, i2 = simplices[:, 0], simplices[:, 1], simplices[:, 2]
    x0, x1, x2 = pts_x[i0].astype(np.float64), pts_x[i1].astype(np.float64), pts_x[i2].astype(np.float64)
    z0, z1, z2 = pts_z[i0].astype(np.float64), pts_z[i1].astype(np.float64), pts_z[i2].astype(np.float64)

    cx = (x0 + x1 + x2) * (1.0 / 3.0)
    cz = (z0 + z1 + z2) * (1.0 / 3.0)
    core = (
        (cx >= bx0) & (cx < bx1)
        & (cz >= bz0) & (cz < bz1)
        & (cx >= -HALF_EXTENT_M) & (cx < HALF_EXTENT_M)
        & (cz >= -HALF_EXTENT_M) & (cz < HALF_EXTENT_M)
    )
    if not np.any(core):
        return empty_i, empty_f, empty_f, empty_f, empty_f, empty_f, empty_f, 0

    i0, i1, i2 = i0[core], i1[core], i2[core]
    x0, x1, x2 = x0[core], x1[core], x2[core]
    z0, z1, z2 = z0[core], z1[core], z2[core]
    cx, cz = cx[core], cz[core]

    dx1, dz1 = x1 - x0, z1 - z0
    dx2, dz2 = x2 - x0, z2 - z0
    dx3, dz3 = x2 - x1, z2 - z1

    e1_sq = dx1 * dx1 + dz1 * dz1
    e2_sq = dx2 * dx2 + dz2 * dz2
    e3_sq = dx3 * dx3 + dz3 * dz3
    max_e_sq = np.maximum(e1_sq, np.maximum(e2_sq, e3_sq))

    det = dx1 * dz2 - dx2 * dz1
    area2d = 0.5 * np.abs(det)

    keep = (area2d > 1e-4) & (max_e_sq <= 3.5 * 3.5)
    if not np.any(keep):
        return empty_i, empty_f, empty_f, empty_f, empty_f, empty_f, empty_f, 0

    i0, i1, i2 = i0[keep], i1[keep], i2[keep]
    dx1, dz1 = dx1[keep], dz1[keep]
    dx2, dz2 = dx2[keep], dz2[keep]
    det = det[keep]
    w = area2d[keep]
    cx, cz = cx[keep], cz[keep]

    y0 = pts_y[i0].astype(np.float64)
    y1 = pts_y[i1].astype(np.float64)
    y2 = pts_y[i2].astype(np.float64)
    dy1 = y1 - y0
    dy2 = y2 - y0

    inv_det = 1.0 / det
    sx = np.clip((dy1 * dz2 - dy2 * dz1) * inv_det, -8.0, 8.0)
    sy = np.clip((dx1 * dy2 - dx2 * dy1) * inv_det, -8.0, 8.0)

    col = np.clip(np.floor((cx + HALF_EXTENT_M) / cell_m).astype(np.int32), 0, res - 1)
    row = np.clip(np.floor((cz + HALF_EXTENT_M) / cell_m).astype(np.int32), 0, res - 1)
    flat = row * res + col

    uniq, inv = np.unique(flat, return_inverse=True)
    n_u = len(uniq)
    w_s = np.bincount(inv, weights=w, minlength=n_u)
    sx_s = np.bincount(inv, weights=w * sx, minlength=n_u)
    sy_s = np.bincount(inv, weights=w * sy, minlength=n_u)
    sxx_s = np.bincount(inv, weights=w * sx * sx, minlength=n_u)
    syy_s = np.bincount(inv, weights=w * sy * sy, minlength=n_u)
    sxy_s = np.bincount(inv, weights=w * sx * sy, minlength=n_u)
    return uniq.astype(np.int32), w_s, sx_s, sy_s, sxx_s, syy_s, sxy_s, int(len(w))


def _mine_tile_leadr(
    px2: np.ndarray,
    py2: np.ndarray,
    pz2: np.ndarray,
    pool: concurrent.futures.ProcessPoolExecutor,
    res: int = LEADR_RES,
    cell_m: float = LEADR_CELL_M,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, int]:
    """Partition Class 2 points into 100m x 100m sub-blocks (+3m halo) and compute exact Delaunay moments."""
    if len(px2) < 4:
        e_i = np.empty(0, dtype=np.int32)
        e_f = np.empty(0, dtype=np.float64)
        return e_i, e_f, e_f, e_f, e_f, e_f, e_f, 0

    xmin = max(-HALF_EXTENT_M, math.floor(float(px2.min()) / 100.0) * 100.0)
    xmax = min(HALF_EXTENT_M, math.ceil(float(px2.max()) / 100.0) * 100.0)
    zmin = max(-HALF_EXTENT_M, math.floor(float(pz2.min()) / 100.0) * 100.0)
    zmax = min(HALF_EXTENT_M, math.ceil(float(pz2.max()) / 100.0) * 100.0)

    # Sort by X once for O(log N) slicing per 100m column
    order_x = np.argsort(px2)
    sx_arr = px2[order_x]
    sy_arr = py2[order_x]
    sz_arr = pz2[order_x]

    halo = 3.0
    block_size = 100.0
    sub_tasks: list[tuple] = []
    bx = xmin
    while bx < xmax - 1e-6:
        bx1 = min(bx + block_size, HALF_EXTENT_M)
        i_lo = int(np.searchsorted(sx_arr, bx - halo, side="left"))
        i_hi = int(np.searchsorted(sx_arr, bx1 + halo, side="right"))
        if i_hi - i_lo >= 4:
            col_x = sx_arr[i_lo:i_hi]
            col_y = sy_arr[i_lo:i_hi]
            col_z = sz_arr[i_lo:i_hi]
            bz = zmin
            while bz < zmax - 1e-6:
                bz1 = min(bz + block_size, HALF_EXTENT_M)
                m = (col_z >= bz - halo) & (col_z <= bz1 + halo)
                if int(np.count_nonzero(m)) >= 4:
                    sub_tasks.append((col_x[m], col_y[m], col_z[m], bx, bx1, bz, bz1, res, cell_m))
                bz += block_size
        bx += block_size

    if not sub_tasks:
        e_i = np.empty(0, dtype=np.int32)
        e_f = np.empty(0, dtype=np.float64)
        return e_i, e_f, e_f, e_f, e_f, e_f, e_f, 0

    flat_parts: list[np.ndarray] = []
    w_parts: list[np.ndarray] = []
    sx_parts: list[np.ndarray] = []
    sy_parts: list[np.ndarray] = []
    sxx_parts: list[np.ndarray] = []
    syy_parts: list[np.ndarray] = []
    sxy_parts: list[np.ndarray] = []
    total_tris = 0

    for uniq, w_s, sx_s, sy_s, sxx_s, syy_s, sxy_s, n_tris in pool.map(_leadr_subblock_worker, sub_tasks, chunksize=2):
        total_tris += n_tris
        if len(uniq) > 0:
            flat_parts.append(uniq)
            w_parts.append(w_s)
            sx_parts.append(sx_s)
            sy_parts.append(sy_s)
            sxx_parts.append(sxx_s)
            syy_parts.append(syy_s)
            sxy_parts.append(sxy_s)

    if not flat_parts:
        e_i = np.empty(0, dtype=np.int32)
        e_f = np.empty(0, dtype=np.float64)
        return e_i, e_f, e_f, e_f, e_f, e_f, e_f, total_tris

    all_flat = np.concatenate(flat_parts)
    uniq, inv = np.unique(all_flat, return_inverse=True)
    n_u = len(uniq)
    w_tot = np.bincount(inv, weights=np.concatenate(w_parts), minlength=n_u)
    sx_tot = np.bincount(inv, weights=np.concatenate(sx_parts), minlength=n_u)
    sy_tot = np.bincount(inv, weights=np.concatenate(sy_parts), minlength=n_u)
    sxx_tot = np.bincount(inv, weights=np.concatenate(sxx_parts), minlength=n_u)
    syy_tot = np.bincount(inv, weights=np.concatenate(syy_parts), minlength=n_u)
    sxy_tot = np.bincount(inv, weights=np.concatenate(sxy_parts), minlength=n_u)
    return uniq.astype(np.int32), w_tot, sx_tot, sy_tot, sxx_tot, syy_tot, sxy_tot, total_tris


# ---------------------------------------------------------------------------
# Stream 2 & 3 helpers: per-tile vegetation binning + landmark/building C6 mining
# ---------------------------------------------------------------------------
def _accumulate_tile_veg_and_c6(
    px: np.ndarray,
    py: np.ndarray,
    pz: np.ndarray,
    cls: np.ndarray,
    hm: np.ndarray,
    res: int = VEG_RES,
    cell_m: float = VEG_CELL_M,
) -> dict[str, np.ndarray]:
    """Bin all points (tot_cnt), Class 3 shrub/canopy counts & shrub height sum, and Class 6 count onto 2048x2048."""
    in_arena = (
        (px >= -HALF_EXTENT_M) & (px < HALF_EXTENT_M)
        & (pz >= -HALF_EXTENT_M) & (pz < HALF_EXTENT_M)
    )
    ax, ay, az, ac = px[in_arena], py[in_arena], pz[in_arena], cls[in_arena]
    col = np.clip(np.floor((ax + HALF_EXTENT_M) / cell_m).astype(np.int32), 0, res - 1)
    row = np.clip(np.floor((az + HALF_EXTENT_M) / cell_m).astype(np.int32), 0, res - 1)
    flat = row * res + col

    uniq_all, inv_all = np.unique(flat, return_inverse=True)
    tot_cnt = np.bincount(inv_all, minlength=len(uniq_all)).astype(np.int32)

    is_c6 = ac == 6
    c6_cnt = np.bincount(inv_all, weights=is_c6.astype(np.float64), minlength=len(uniq_all)).astype(np.int32)

    is_c3 = ac == 3
    if np.any(is_c3):
        c3_x = ax[is_c3].astype(np.float64)
        c3_y = ay[is_c3].astype(np.float64)
        c3_z = az[is_c3].astype(np.float64)
        c3_inv = inv_all[is_c3]
        c3_agl = c3_y - sample_heightmap(hm, c3_x, c3_z)

        is_shrub = (c3_agl >= 0.45) & (c3_agl <= 3.20)
        is_low_can = (c3_agl >= 0.45) & (c3_agl <= 4.00)
        is_tall = c3_agl > 3.20

        shrub_cnt = np.bincount(c3_inv[is_shrub], minlength=len(uniq_all)).astype(np.int32)
        low_cnt = np.bincount(c3_inv[is_low_can], minlength=len(uniq_all)).astype(np.int32)
        low_h_sum = np.bincount(c3_inv[is_low_can], weights=c3_agl[is_low_can], minlength=len(uniq_all)).astype(np.float32)
        canopy_cnt = np.bincount(c3_inv[is_tall], minlength=len(uniq_all)).astype(np.int32)
    else:
        z_i = np.zeros(len(uniq_all), dtype=np.int32)
        shrub_cnt = z_i
        low_cnt = z_i
        low_h_sum = np.zeros(len(uniq_all), dtype=np.float32)
        canopy_cnt = z_i

    return {
        "veg_flat": uniq_all.astype(np.int32),
        "tot_cnt": tot_cnt,
        "c6_cnt": c6_cnt,
        "shrub_cnt": shrub_cnt,
        "low_cnt": low_cnt,
        "low_h_sum": low_h_sum,
        "canopy_cnt": canopy_cnt,
    }


def _extract_landmark_constraints(
    valere_c6: list[np.ndarray],
    tourb_pts: list[np.ndarray],
    hm: np.ndarray,
) -> dict:
    """Compute exact Valere & Tourbillon elevation/spur constraints from mined LiDAR points."""
    def _stats(ys: np.ndarray, fallback: dict) -> dict:
        if len(ys) < 10:
            return dict(fallback)
        return {
            "n": int(len(ys)),
            "p50": round(float(np.percentile(ys, 50)), 3),
            "p95": round(float(np.percentile(ys, 95)), 3),
            "max": round(float(np.max(ys)), 3),
        }

    out = {
        "source": "swisssurface3d_2022_16tiles",
        "valere": dict(DEFAULT_LANDMARK_CONSTRAINTS["valere"]),
        "tourbillon": dict(DEFAULT_LANDMARK_CONSTRAINTS["tourbillon"]),
    }

    if valere_c6:
        vc6 = np.vstack(valere_c6)
        vx, vy, vz = vc6[:, 0], vc6[:, 1], vc6[:, 2]

        m_ne_wing = (vx >= 138.0) & (vx <= 170.0) & (vz >= -270.0) & (vz <= -248.0)
        out["valere"]["ne_wing"] = _stats(vy[m_ne_wing], DEFAULT_LANDMARK_CONSTRAINTS["valere"]["ne_wing"])

        m_ne_spur = (vx >= 168.0) & (vx <= 185.5) & (vz >= -267.5) & (vz <= -254.0)
        spur_st = _stats(vy[m_ne_spur], DEFAULT_LANDMARK_CONSTRAINTS["valere"]["ne_spur"])
        if int(np.count_nonzero(m_ne_spur)) >= 20:
            spur_st["xmin"] = round(float(np.percentile(vx[m_ne_spur], 1)), 2)
            spur_st["xmax"] = round(float(np.percentile(vx[m_ne_spur], 99)), 2)
            spur_st["zmin"] = round(float(np.percentile(vz[m_ne_spur], 1)), 2)
            spur_st["zmax"] = round(float(np.percentile(vz[m_ne_spur], 99)), 2)
        out["valere"]["ne_spur"] = spur_st

        m_south = (vx >= 84.0) & (vx <= 108.0) & (vz >= -184.0) & (vz <= -162.0)
        out["valere"]["south_tower"] = _stats(vy[m_south], DEFAULT_LANDMARK_CONSTRAINTS["valere"]["south_tower"])

        m_west = (vx >= 42.0) & (vx <= 96.0) & (vz >= -215.0) & (vz <= -150.0)
        out["valere"]["west_wing"] = _stats(vy[m_west], DEFAULT_LANDMARK_CONSTRAINTS["valere"]["west_wing"])

        m_nave = (vx >= 95.0) & (vx <= 145.0) & (vz >= -240.0) & (vz <= -200.0)
        out["valere"]["nave_tower"] = _stats(vy[m_nave], {"n": 0, "p50": 152.5, "p95": 160.7, "max": 164.6})

    if tourb_pts:
        tp = np.vstack(tourb_pts)
        tx, ty, tz, tc = tp[:, 0], tp[:, 1], tp[:, 2], tp[:, 3]
        t_c6 = tc == 6
        t_c2 = tc == 2
        t_c16 = (tc == 1) | (tc == 6)

        # West ruined curtain (x=[270..308], z=[-524..-486]): un-roofed masonry is Class 1/2 above ground
        m_west_c16 = t_c16 & (tx >= 270.0) & (tx <= 308.0) & (tz >= -524.0) & (tz <= -486.0)
        west_ys = ty[m_west_c16]
        if len(west_ys) >= 20:
            # Filter points well above local DEM (>= +1.5m) to isolate ruined wall crests
            w_agl = west_ys - sample_heightmap(hm, tx[m_west_c16], tz[m_west_c16])
            wall_ys = west_ys[w_agl >= 1.5]
            if len(wall_ys) >= 20:
                west_ys = wall_ys
        out["tourbillon"]["west_curtain"] = _stats(west_ys, DEFAULT_LANDMARK_CONSTRAINTS["tourbillon"]["west_curtain"])

        # Open interior courtyard floor (Class 2 inside x=[282..316], z=[-512..-492])
        m_court = t_c2 & (tx >= 282.0) & (tx <= 316.0) & (tz >= -512.0) & (tz <= -492.0)
        if int(np.count_nonzero(m_court)) >= 20:
            cy = ty[m_court]
            out["tourbillon"]["courtyard_floor"] = {
                "n": int(len(cy)),
                "p50": round(float(np.percentile(cy, 50)), 3),
                "p95": round(float(np.percentile(cy, 95)), 3),
                "min": round(float(np.min(cy)), 3),
            }

        m_center = t_c6 & (tx >= 308.0) & (tx <= 330.0) & (tz >= -516.0) & (tz <= -483.0)
        out["tourbillon"]["center_keep"] = _stats(ty[m_center], DEFAULT_LANDMARK_CONSTRAINTS["tourbillon"]["center_keep"])

        m_east = t_c6 & (tx >= 330.0) & (tx <= 358.0) & (tz >= -520.0) & (tz <= -483.0)
        out["tourbillon"]["east_chapel"] = _stats(ty[m_east], DEFAULT_LANDMARK_CONSTRAINTS["tourbillon"]["east_chapel"])

        m_east_pk = t_c6 & (tx >= 339.0) & (tx <= 355.0) & (tz >= -518.0) & (tz <= -488.0)
        out["tourbillon"]["east_chapel_peak"] = _stats(ty[m_east_pk], DEFAULT_LANDMARK_CONSTRAINTS["tourbillon"]["east_chapel_peak"])

        m_donjon = t_c6 & (tx >= 318.0) & (tx <= 329.0) & (tz >= -528.0) & (tz <= -520.0)
        out["tourbillon"]["donjon"] = _stats(ty[m_donjon], DEFAULT_LANDMARK_CONSTRAINTS["tourbillon"]["donjon"])

    return out


def _accumulate_building_c6_stats(
    px6: np.ndarray,
    py6: np.ndarray,
    pz6: np.ndarray,
    bldg_boxes: np.ndarray,
    bldg_roof_y: np.ndarray,
    bldg_pts_y: list[list[np.ndarray]],
    bldg_super_bins: list[set[tuple[int, int]]],
) -> None:
    """Query Class 6 points per building bbox (+1.0m buffer) using X-sorted searchsorted."""
    if len(px6) == 0 or len(bldg_boxes) == 0:
        return
    tx0, tx1 = float(px6.min()), float(px6.max())
    tz0, tz1 = float(pz6.min()), float(pz6.max())

    cand = np.nonzero(
        (bldg_boxes[:, 2] >= tx0 - 1.0) & (bldg_boxes[:, 0] <= tx1 + 1.0)
        & (bldg_boxes[:, 3] >= tz0 - 1.0) & (bldg_boxes[:, 1] <= tz1 + 1.0)
    )[0]
    if len(cand) == 0:
        return

    order = np.argsort(px6)
    sx = px6[order]
    sy = py6[order]
    sz = pz6[order]

    for bi in cand:
        x0, z0, x1, z1 = bldg_boxes[bi]
        lo = int(np.searchsorted(sx, x0 - 1.0, side="left"))
        hi = int(np.searchsorted(sx, x1 + 1.0, side="right"))
        if hi <= lo:
            continue
        sub_z = sz[lo:hi]
        m = (sub_z >= z0 - 1.0) & (sub_z <= z1 + 1.0)
        if not np.any(m):
            continue
        sub_y = sy[lo:hi][m]
        bldg_pts_y[bi].append(sub_y.astype(np.float32, copy=True))
        # Record 1m cells exceeding nominal roof plane by > 0.6 m (superstructures: bulkheads/HVAC/chimneys)
        sup_m = sub_y > (bldg_roof_y[bi] + 0.6)
        if np.any(sup_m):
            sup_x = np.floor(sx[lo:hi][m][sup_m]).astype(np.int32)
            sup_z = np.floor(sub_z[m][sup_m]).astype(np.int32)
            sb = bldg_super_bins[bi]
            for bx_i, bz_i in zip(sup_x.tolist(), sup_z.tolist()):
                sb.add((bx_i, bz_i))


# ---------------------------------------------------------------------------
# Building footprint mask helper (for clean LEADR + veg exclusion)
# ---------------------------------------------------------------------------
def _rasterize_building_footprint_mask(
    out_dir: Path,
    res: int,
    cell_m: float,
) -> tuple[np.ndarray, list[dict]]:
    """
    Build a (res, res) bool building mask from buildings_manifest.json AABBs
    (supplemented by LiDAR Class 6 cell hits) and return manifest building entries.
    """
    manifest_path = out_dir / "buildings_manifest.json"
    mask = np.zeros((res, res), dtype=bool)
    entries: list[dict] = []
    if not manifest_path.exists():
        return mask, entries

    data = json.loads(manifest_path.read_text(encoding="utf-8"))
    entries = data.get("buildings", [])
    # Slightly inset AABBs by 0.25m so narrow streets beside angled buildings stay unmasked
    # while LiDAR c6_cnt >= 3 catches exact rotated corners cleanly.
    for b in entries:
        cx, _, cz = b["center"]
        sx, _, sz = b["size"]
        hx = max(0.5, 0.5 * float(sx) - 0.35)
        hz = max(0.5, 0.5 * float(sz) - 0.35)
        ix0 = max(0, int(math.floor((float(cx) - hx + HALF_EXTENT_M) / cell_m)))
        ix1 = min(res - 1, int(math.floor((float(cx) + hx + HALF_EXTENT_M) / cell_m)))
        iz0 = max(0, int(math.floor((float(cz) - hz + HALF_EXTENT_M) / cell_m)))
        iz1 = min(res - 1, int(math.floor((float(cz) + hz + HALF_EXTENT_M) / cell_m)))
        if ix1 >= ix0 and iz1 >= iz0:
            # Only stamp AABB directly for compact buildings; large rotated complexes (Valere/Tourbillon/industrial)
            # are masked cleanly by exact LiDAR Class 6 hits so rocky cliffs inside AABB corners stay unmasked!
            if float(sx) <= 28.0 and float(sz) <= 28.0:
                mask[iz0 : iz1 + 1, ix0 : ix1 + 1] = True
    return mask, entries


# ---------------------------------------------------------------------------
# RDLD v1 float16 packing with strict PSD variance invariant
# ---------------------------------------------------------------------------
def _q_piecewise_signed_f16(x: np.ndarray, s0: float, t1: float, s1: float, t2: float, s2: float) -> np.ndarray:
    """Quantize signed float32 moments with fine valley/meadow step and coarser cliff step into standard IEEE-754 float16."""
    ax = np.abs(x)
    st = np.where(ax < t1, s0, np.where(ax < t2, s1, s2))
    return (np.round(x / st) * st).astype(np.float16)


def _q_piecewise_pos_ceil_f16(x: np.ndarray, s0: float, t1: float, s1: float, t2: float, s2: float) -> np.ndarray:
    """Smallest piecewise-quantized non-negative float16 >= x (guarantees M2 >= M1^2 strictly!)."""
    ax = np.maximum(0.0, x)
    st = np.where(ax < t1, s0, np.where(ax < t2, s1, s2))
    return (np.ceil(ax / st) * st).astype(np.float16)


def pack_rdld_v1(
    m1_x: np.ndarray,
    m1_y: np.ndarray,
    m2_xx: np.ndarray,
    m2_yy: np.ndarray,
    m2_xy: np.ndarray,
    valid_ground: np.ndarray,
    piecewise_q: bool = True,
) -> tuple[bytes, dict]:
    """
    Pack LEADR slope moments into RDLD v1 binary bytes (`<4sIIIII` + zlib(buf0 + buf1)).
    Output buffers are standard IEEE-754 `<f2` ready for direct GPU upload (`Image.Format.Rgh` + `Image.Format.Rgbah`)
    with zero CPU unshuffling. Enforces strict post-quantization PSD invariants:
      - zero NaN / Inf
      - M2_xx >= M1_x^2 and M2_yy >= M1_y^2 everywhere
      - |M2_xy - M1_x*M1_y| <= sqrt(Var_x * Var_y)
    """
    res = m1_x.shape[0]
    assert m1_x.shape == (res, res)

    if piecewise_q:
        # Preserve fine valley/meadow slope & variance resolution while eliminating sub-0.01-deg
        # IEEE-754 float16 exponent noise across 16 real non-repeating LiDAR tiles (~9.2 MiB on disk).
        p1 = (0.05, 0.6, 0.10, 2.0, 0.20)
        p2 = (0.03, 0.3, 0.12, 2.0, 0.35)
        q_m1x = _q_piecewise_signed_f16(m1_x, *p1)
        q_m1y = _q_piecewise_signed_f16(m1_y, *p1)
        q_val = (np.round(np.clip(valid_ground, 0.0, 1.0) * 8.0) / 8.0).astype(np.float16)

        e_m1x = q_m1x.astype(np.float32)
        e_m1y = q_m1y.astype(np.float32)
        vx_raw = np.maximum(0.0, m2_xx.astype(np.float32) - m1_x.astype(np.float32) ** 2)
        vy_raw = np.maximum(0.0, m2_yy.astype(np.float32) - m1_y.astype(np.float32) ** 2)

        q_m2xx = _q_piecewise_pos_ceil_f16(np.maximum(e_m1x * e_m1x + vx_raw, e_m1x * e_m1x), *p2)
        q_m2yy = _q_piecewise_pos_ceil_f16(np.maximum(e_m1y * e_m1y + vy_raw, e_m1y * e_m1y), *p2)
        for q_arr, sq_val in ((q_m2xx, e_m1x * e_m1x), (q_m2yy, e_m1y * e_m1y)):
            bad = q_arr.astype(np.float32) < sq_val
            if np.any(bad):
                u = q_arr.view(np.uint16)
                u[bad] = np.minimum(u[bad].astype(np.int32) + 1, 0x7BFF).astype(np.uint16)

        var_x = np.maximum(0.0, q_m2xx.astype(np.float32) - e_m1x * e_m1x)
        var_y = np.maximum(0.0, q_m2yy.astype(np.float32) - e_m1y * e_m1y)
        max_cov = np.sqrt(var_x * var_y)
        cov_raw = m2_xy.astype(np.float32) - m1_x.astype(np.float32) * m1_y.astype(np.float32)
        cov_clamped = np.clip(cov_raw, -max_cov, max_cov)
        q_m2xy = _q_piecewise_signed_f16(e_m1x * e_m1y + cov_clamped, *p2)
        flags = RDLD_FLAG_FLOAT16 | RDLD_FLAG_PIECEWISE_Q
    else:
        q_m1x = m1_x.astype(np.float16)
        q_m1y = m1_y.astype(np.float16)
        q_val = np.clip(valid_ground, 0.0, 1.0).astype(np.float16)
        e_m1x = q_m1x.astype(np.float32)
        e_m1y = q_m1y.astype(np.float32)
        q_m2xx = np.maximum(m2_xx.astype(np.float32), e_m1x * e_m1x).astype(np.float16)
        q_m2yy = np.maximum(m2_yy.astype(np.float32), e_m1y * e_m1y).astype(np.float16)
        for q_arr, sq_val in ((q_m2xx, e_m1x * e_m1x), (q_m2yy, e_m1y * e_m1y)):
            bad = q_arr.astype(np.float32) < sq_val
            if np.any(bad):
                u = q_arr.view(np.uint16)
                u[bad] = np.minimum(u[bad].astype(np.int32) + 1, 0x7BFF).astype(np.uint16)
        var_x = np.maximum(0.0, q_m2xx.astype(np.float32) - e_m1x * e_m1x)
        var_y = np.maximum(0.0, q_m2yy.astype(np.float32) - e_m1y * e_m1y)
        max_cov = np.sqrt(var_x * var_y)
        cov_clamped = np.clip(m2_xy.astype(np.float32) - e_m1x * e_m1y, -max_cov, max_cov)
        q_m2xy = (e_m1x * e_m1y + cov_clamped).astype(np.float16)
        flags = RDLD_FLAG_FLOAT16

    # Strict post-quantization 2x2 covariance PSD / Cauchy-Schwarz repair in exact float64 arithmetic
    # on the stored float16 values: guarantees Var_x >= 0, Var_y >= 0, and Var_x*Var_y - Cov_xy^2 >= 0
    # across 100% of texels (and therefore across every linear hardware mip level by convexity).
    m1x_64 = q_m1x.astype(np.float64)
    m1y_64 = q_m1y.astype(np.float64)
    sq_x64 = m1x_64 * m1x_64
    sq_y64 = m1y_64 * m1y_64
    prod_64 = m1x_64 * m1y_64

    for q_arr, sq64 in ((q_m2xx, sq_x64), (q_m2yy, sq_y64)):
        for _ in range(4):
            bad = q_arr.astype(np.float64) < sq64
            if not np.any(bad):
                break
            u = q_arr.view(np.uint16)
            u[bad] = np.minimum(u[bad].astype(np.int32) + 1, 0x7BFF).astype(np.uint16)

    vx_64 = q_m2xx.astype(np.float64) - sq_x64
    vy_64 = q_m2yy.astype(np.float64) - sq_y64
    cxy_64 = q_m2xy.astype(np.float64) - prod_64
    det_64 = vx_64 * vy_64 - cxy_64 * cxy_64
    bad_cs = det_64 < 0.0
    if np.any(bad_cs):
        # Step 1: snap violating q_m2xy strictly inside [prod - sqrt(vx*vy), prod + sqrt(vx*vy)]
        bi = np.nonzero(bad_cs)
        p_b = prod_64[bi]
        mc_b = np.sqrt(np.maximum(0.0, vx_64[bi] * vy_64[bi]))
        lo_b = p_b - mc_b
        hi_b = p_b + mc_b
        cur_b = q_m2xy[bi].astype(np.float64)
        # First try stepping inward on the piecewise grid to preserve zlib compressibility
        if piecewise_q:
            st_b = np.where(np.abs(cur_b) < 0.3, 0.03, np.where(np.abs(cur_b) < 2.0, 0.12, 0.35))
            cand_hi = (np.floor(hi_b / st_b) * st_b).astype(np.float16)
            cand_lo = (np.ceil(lo_b / st_b) * st_b).astype(np.float16)
            in_grid_hi = (cur_b > hi_b) & (cand_hi.astype(np.float64) >= lo_b) & (cand_hi.astype(np.float64) <= hi_b)
            in_grid_lo = (cur_b < lo_b) & (cand_lo.astype(np.float64) >= lo_b) & (cand_lo.astype(np.float64) <= hi_b)
            fixed_b = np.where(
                in_grid_hi, cand_hi,
                np.where(in_grid_lo, cand_lo, np.clip(cur_b, lo_b, hi_b).astype(np.float16))
            )
        else:
            fixed_b = np.clip(cur_b, lo_b, hi_b).astype(np.float16)
        q_m2xy[bi] = fixed_b

        # Step 2: iterative exact float16 ULP repair (inward q_m2xy -> upward q_m2xx/q_m2yy if prod itself rounds)
        prod_f16 = prod_64.astype(np.float16)
        for _ in range(16):
            vx_64 = q_m2xx.astype(np.float64) - sq_x64
            vy_64 = q_m2yy.astype(np.float64) - sq_y64
            cxy_64 = q_m2xy.astype(np.float64) - prod_64
            bad_cs = (vx_64 * vy_64 - cxy_64 * cxy_64) < 0.0
            if not np.any(bad_cs):
                break
            bi = np.nonzero(bad_cs)
            cur_f16 = q_m2xy[bi]
            tgt_f16 = prod_f16[bi]
            can_step = cur_f16 != tgt_f16
            if np.any(can_step):
                stepped = np.nextafter(cur_f16, tgt_f16)
                q_m2xy[bi] = np.where(can_step, stepped, cur_f16)
            # For texels already at nearest float16 to prod (e.g. vx==0 or vy==0), bump diagonal variance 1 f16 ULP
            stuck_mask = ~can_step
            if np.any(stuck_mask):
                si = (bi[0][stuck_mask], bi[1][stuck_mask])
                ux = q_m2xx.view(np.uint16)
                uy = q_m2yy.view(np.uint16)
                ux[si] = np.minimum(ux[si].astype(np.int32) + 1, 0x7BFF).astype(np.uint16)
                uy[si] = np.minimum(uy[si].astype(np.int32) + 1, 0x7BFF).astype(np.uint16)

    buf0 = np.stack([q_m1x, q_m1y], axis=-1).astype("<f2")
    buf1 = np.stack([q_m2xx, q_m2yy, q_m2xy, q_val], axis=-1).astype("<f2")
    assert np.all(np.isfinite(buf0)) and np.all(np.isfinite(buf1)), "Non-finite LEADR moment detected!"

    # Hard full-grid & Mip-1 2x2 PSD verification before emitting bytes
    vx_f64 = q_m2xx.astype(np.float64) - q_m1x.astype(np.float64) ** 2
    vy_f64 = q_m2yy.astype(np.float64) - q_m1y.astype(np.float64) ** 2
    cxy_f64 = q_m2xy.astype(np.float64) - q_m1x.astype(np.float64) * q_m1y.astype(np.float64)
    det_f64 = vx_f64 * vy_f64 - cxy_f64 * cxy_f64
    min_det = float(det_f64.min())
    assert float(vx_f64.min()) >= 0.0 and float(vy_f64.min()) >= 0.0, f"Negative LEADR diagonal variance: ({vx_f64.min()}, {vy_f64.min()})"
    assert min_det >= -1e-7, f"LEADR Cauchy-Schwarz violated: min det(Cov) = {min_det:.6g}"

    # Verify 2x2 box-averaged Mip 1 PSD explicitly
    m1x_mip1 = q_m1x.astype(np.float64).reshape(res // 2, 2, res // 2, 2).mean(axis=(1, 3))
    m1y_mip1 = q_m1y.astype(np.float64).reshape(res // 2, 2, res // 2, 2).mean(axis=(1, 3))
    m2xx_mip1 = q_m2xx.astype(np.float64).reshape(res // 2, 2, res // 2, 2).mean(axis=(1, 3))
    m2yy_mip1 = q_m2yy.astype(np.float64).reshape(res // 2, 2, res // 2, 2).mean(axis=(1, 3))
    m2xy_mip1 = q_m2xy.astype(np.float64).reshape(res // 2, 2, res // 2, 2).mean(axis=(1, 3))
    vx_m1 = m2xx_mip1 - m1x_mip1 * m1x_mip1
    vy_m1 = m2yy_mip1 - m1y_mip1 * m1y_mip1
    cxy_m1 = m2xy_mip1 - m1x_mip1 * m1y_mip1
    min_det_mip1 = float((vx_m1 * vy_m1 - cxy_m1 * cxy_m1).min())
    assert min_det_mip1 >= -1e-7, f"LEADR Mip 1 Cauchy-Schwarz violated: min det(Cov) = {min_det_mip1:.6g}"

    raw_b0 = buf0.tobytes()
    raw_b1 = buf1.tobytes()
    cov_off = len(raw_b0)
    uncomp_bytes = cov_off + len(raw_b1)
    header = struct.pack("<4sIIIII", RDLD_MAGIC, RDLD_VERSION, res, flags, cov_off, uncomp_bytes)
    comp = zlib.compress(raw_b0 + raw_b1, level=9)
    payload = header + comp

    # Compute verification stats on decoded float16 values
    vx_f = q_m2xx.astype(np.float32) - q_m1x.astype(np.float32) ** 2
    vy_f = q_m2yy.astype(np.float32) - q_m1y.astype(np.float32) ** 2
    valid_m = q_val.astype(np.float32) > 0.5
    std_x = np.sqrt(np.maximum(0.0, vx_f[valid_m])) if np.any(valid_m) else np.zeros(1, dtype=np.float32)
    stats = {
        "res": res,
        "flags": flags,
        "covBytesOffset": cov_off,
        "uncompressedBytes": uncomp_bytes,
        "compressedBytes": len(payload),
        "minVarX": float(vx_f.min()),
        "minVarY": float(vy_f.min()),
        "minDetCov": min_det,
        "minDetCovMip1": min_det_mip1,
        "validFrac": float(np.mean(valid_m)),
        "stdSxP50": float(np.percentile(std_x, 50)),
        "stdSxP95": float(np.percentile(std_x, 95)),
        "stdSxP99": float(np.percentile(std_x, 99)),
    }
    return payload, stats


# ---------------------------------------------------------------------------
# Main offline baking entrypoint
# ---------------------------------------------------------------------------
def bake_swisssurface3d(
    out_dir: Path,
    cache_dir: Path,
    hm: np.ndarray,
    center_e: float,
    center_n: float,
    base_elev: float,
    ring_half_m: float = HALF_EXTENT_M,
    force_recompute: bool = False,
) -> dict:
    """
    Run single-pass cached swissSURFACE3D LiDAR mining across the Sion core (16 tiles),
    emitting:
      - `assets/maps/sion/terrain_leadr_inner.u16z`
      - `assets/maps/sion/terrain_veg_density.png`
      - `$CACHE/swisssurface3d/constraints_sion.json`
      - `$CACHE/swisssurface3d/building_class6_constraints.npz`
    Returns metadata fields to merge into `metadata.json`.
    """
    t_all = time.perf_counter()
    tiles = acquire_swisssurface3d_tiles(cache_dir, center_e, center_n, ring_half_m=ring_half_m)
    lidar_dir = cache_dir / "swisssurface3d"
    tile_cache_dir = lidar_dir / "tile_cache_v1"
    tile_cache_dir.mkdir(parents=True, exist_ok=True)

    bldg_mask_manifest, manifest_entries = _rasterize_building_footprint_mask(out_dir, LEADR_RES, LEADR_CELL_M)
    n_bldgs = len(manifest_entries)
    bldg_boxes = np.zeros((n_bldgs, 4), dtype=np.float64)
    bldg_roof_y = np.zeros(n_bldgs, dtype=np.float32)
    bldg_uuids: list[str] = []
    bldg_ids: list[str] = []
    for i, b in enumerate(manifest_entries):
        cx, _, cz = b["center"]
        sx, _, sz = b["size"]
        bldg_boxes[i] = [cx - 0.5 * sx, cz - 0.5 * sz, cx + 0.5 * sx, cz + 0.5 * sz]
        bldg_roof_y[i] = float(b.get("roofY", 0.0))
        bldg_uuids.append(str(b.get("uuid", "")))
        bldg_ids.append(str(b.get("id", f"sion_{i + 1:04d}")))

    # Global accumulators
    n_cells = LEADR_RES * LEADR_RES
    w_grid = np.zeros(n_cells, dtype=np.float64)
    sx_grid = np.zeros(n_cells, dtype=np.float64)
    sy_grid = np.zeros(n_cells, dtype=np.float64)
    sxx_grid = np.zeros(n_cells, dtype=np.float64)
    syy_grid = np.zeros(n_cells, dtype=np.float64)
    sxy_grid = np.zeros(n_cells, dtype=np.float64)

    tot_cnt_grid = np.zeros(n_cells, dtype=np.int32)
    c6_cnt_grid = np.zeros(n_cells, dtype=np.int32)
    shrub_cnt_grid = np.zeros(n_cells, dtype=np.int32)
    low_cnt_grid = np.zeros(n_cells, dtype=np.int32)
    low_h_sum_grid = np.zeros(n_cells, dtype=np.float32)
    canopy_cnt_grid = np.zeros(n_cells, dtype=np.int32)

    valere_c6_chunks: list[np.ndarray] = []
    tourb_chunks: list[np.ndarray] = []
    bldg_pts_y: list[list[np.ndarray]] = [[] for _ in range(n_bldgs)]
    bldg_super_bins: list[set[tuple[int, int]]] = [set() for _ in range(n_bldgs)]

    total_raw_pts = 0
    total_c2_pts = 0
    total_c3_pts = 0
    total_c6_pts = 0
    total_tin_tris = 0

    n_workers = min(8, os.cpu_count() or 4)
    print(f"[LiDAR] Mining {len(tiles)} tiles (workers={n_workers}, cache={tile_cache_dir})...", flush=True)

    c6_cache_path = lidar_dir / "building_class6_constraints.npz"
    need_bldg_c6 = force_recompute or (not c6_cache_path.exists())
    need_landmarks = force_recompute or (not (lidar_dir / "constraints_sion.json").exists())

    with concurrent.futures.ProcessPoolExecutor(max_workers=n_workers) as pool:
        for t_idx, (tid, zpath) in enumerate(tiles, start=1):
            ck_path = tile_cache_dir / f"{tid}.npz"
            t0 = time.perf_counter()

            # Check if tile overlaps Valere/Tourbillon (2594-1120)
            is_landmark_tile = ("2594-1120" in tid) or ("2594-1121" in tid) or ("2593-1120" in tid)

            if ck_path.exists() and not force_recompute and not need_bldg_c6 and not (need_landmarks and is_landmark_tile):
                ck = np.load(ck_path)
                lf = ck["leadr_flat"]
                if len(lf) > 0:
                    w_grid[lf] += ck["w_s"]
                    sx_grid[lf] += ck["sx_s"]
                    sy_grid[lf] += ck["sy_s"]
                    sxx_grid[lf] += ck["sxx_s"]
                    syy_grid[lf] += ck["syy_s"]
                    sxy_grid[lf] += ck["sxy_s"]
                vf = ck["veg_flat"]
                if len(vf) > 0:
                    tot_cnt_grid[vf] += ck["tot_cnt"]
                    c6_cnt_grid[vf] += ck["c6_cnt"]
                    shrub_cnt_grid[vf] += ck["shrub_cnt"]
                    low_cnt_grid[vf] += ck["low_cnt"]
                    low_h_sum_grid[vf] += ck["low_h_sum"]
                    canopy_cnt_grid[vf] += ck["canopy_cnt"]
                total_raw_pts += int(ck["raw_pts"])
                total_c2_pts += int(ck["c2_pts"])
                total_c3_pts += int(ck["c3_pts"])
                total_c6_pts += int(ck["c6_pts"])
                total_tin_tris += int(ck["tin_tris"])
                print(
                    f"  [LiDAR Tile {t_idx:2d}/{len(tiles)}] {tid}: cached "
                    f"(pts={int(ck['raw_pts']):,}, tris={int(ck['tin_tris']):,})",
                    flush=True,
                )
                continue

            px, py, pz, cls, raw_n = decode_las_zip(zpath, center_e, center_n, base_elev)
            m_c2 = cls == 2
            m_c3 = cls == 3
            m_c6 = cls == 6
            n_c2 = int(np.count_nonzero(m_c2))
            n_c3 = int(np.count_nonzero(m_c3))
            n_c6 = int(np.count_nonzero(m_c6))

            # Stream 3: landmark + per-building Class 6 points
            if is_landmark_tile:
                mv = m_c6 & (px >= 35.0) & (px <= 195.0) & (pz >= -275.0) & (pz <= -145.0)
                if np.any(mv):
                    valere_c6_chunks.append(np.column_stack([px[mv], py[mv], pz[mv]]).astype(np.float32))
                mt = ((cls == 1) | (cls == 2) | (cls == 6)) & (px >= 265.0) & (px <= 365.0) & (pz >= -535.0) & (pz <= -475.0)
                if np.any(mt):
                    tourb_chunks.append(np.column_stack([px[mt], py[mt], pz[mt], cls[mt].astype(np.float32)]).astype(np.float32))

            if need_bldg_c6 and n_c6 > 0:
                _accumulate_building_c6_stats(px[m_c6], py[m_c6], pz[m_c6], bldg_boxes, bldg_roof_y, bldg_pts_y, bldg_super_bins)

            if ck_path.exists() and not force_recompute:
                ck = np.load(ck_path)
                lf = ck["leadr_flat"]
                w_s, sx_s, sy_s, sxx_s, syy_s, sxy_s = ck["w_s"], ck["sx_s"], ck["sy_s"], ck["sxx_s"], ck["syy_s"], ck["sxy_s"]
                n_tris = int(ck["tin_tris"])
                veg_d = {
                    "veg_flat": ck["veg_flat"],
                    "tot_cnt": ck["tot_cnt"],
                    "c6_cnt": ck["c6_cnt"],
                    "shrub_cnt": ck["shrub_cnt"],
                    "low_cnt": ck["low_cnt"],
                    "low_h_sum": ck["low_h_sum"],
                    "canopy_cnt": ck["canopy_cnt"],
                }
            else:
                lf, w_s, sx_s, sy_s, sxx_s, syy_s, sxy_s, n_tris = _mine_tile_leadr(
                    px[m_c2], py[m_c2], pz[m_c2], pool, res=LEADR_RES, cell_m=LEADR_CELL_M
                )
                veg_d = _accumulate_tile_veg_and_c6(px, py, pz, cls, hm, res=VEG_RES, cell_m=VEG_CELL_M)
                np.savez_compressed(
                    ck_path,
                    leadr_flat=lf,
                    w_s=w_s,
                    sx_s=sx_s,
                    sy_s=sy_s,
                    sxx_s=sxx_s,
                    syy_s=syy_s,
                    sxy_s=sxy_s,
                    tin_tris=np.int64(n_tris),
                    raw_pts=np.int64(raw_n),
                    c2_pts=np.int64(n_c2),
                    c3_pts=np.int64(n_c3),
                    c6_pts=np.int64(n_c6),
                    **veg_d,
                )

            if len(lf) > 0:
                w_grid[lf] += w_s
                sx_grid[lf] += sx_s
                sy_grid[lf] += sy_s
                sxx_grid[lf] += sxx_s
                syy_grid[lf] += syy_s
                sxy_grid[lf] += sxy_s
            vf = veg_d["veg_flat"]
            if len(vf) > 0:
                tot_cnt_grid[vf] += veg_d["tot_cnt"]
                c6_cnt_grid[vf] += veg_d["c6_cnt"]
                shrub_cnt_grid[vf] += veg_d["shrub_cnt"]
                low_cnt_grid[vf] += veg_d["low_cnt"]
                low_h_sum_grid[vf] += veg_d["low_h_sum"]
                canopy_cnt_grid[vf] += veg_d["canopy_cnt"]

            total_raw_pts += raw_n
            total_c2_pts += n_c2
            total_c3_pts += n_c3
            total_c6_pts += n_c6
            total_tin_tris += n_tris
            dt = time.perf_counter() - t0
            print(
                f"  [LiDAR Tile {t_idx:2d}/{len(tiles)}] {tid}: {raw_n:,} pts "
                f"(C2={n_c2:,}, C3={n_c3:,}, C6={n_c6:,}, TIN={n_tris:,} tris) in {dt:.1f}s",
                flush=True,
            )

    # Reshape 2D grids (row 0 = North z=-1536, col 0 = West x=-1536)
    w_2d = w_grid.reshape(LEADR_RES, LEADR_RES)
    sx_2d = sx_grid.reshape(LEADR_RES, LEADR_RES)
    sy_2d = sy_grid.reshape(LEADR_RES, LEADR_RES)
    sxx_2d = sxx_grid.reshape(LEADR_RES, LEADR_RES)
    syy_2d = syy_grid.reshape(LEADR_RES, LEADR_RES)
    sxy_2d = sxy_grid.reshape(LEADR_RES, LEADR_RES)

    tot_2d = tot_cnt_grid.reshape(VEG_RES, VEG_RES)
    c6_2d = c6_cnt_grid.reshape(VEG_RES, VEG_RES)
    shrub_2d = shrub_cnt_grid.reshape(VEG_RES, VEG_RES)
    low_cnt_2d = low_cnt_grid.reshape(VEG_RES, VEG_RES)
    low_h_2d = low_h_sum_grid.reshape(VEG_RES, VEG_RES)
    canopy_2d = canopy_cnt_grid.reshape(VEG_RES, VEG_RES)

    # Load terrain_surface_mask.png (2048x2048 RGBA: R=rock, G=grass, B=asphalt/bldg, A=water)
    surf_mask_path = out_dir / "terrain_surface_mask.png"
    water_excl = np.zeros((VEG_RES, VEG_RES), dtype=bool)
    road_excl = np.zeros((VEG_RES, VEG_RES), dtype=bool)
    if surf_mask_path.exists():
        sm = imagecodecs.png_decode(surf_mask_path.read_bytes())
        if sm.shape[0] == VEG_RES and sm.shape[1] == VEG_RES and sm.shape[2] >= 4:
            water_excl = sm[..., 3] > 80
            road_excl = sm[..., 2] > 195  # asphalt roadways + building footprints

    # Exact building footprint exclusion (LiDAR Class 6 >= 3 pts/cell OR manifest compact footprints)
    bldg_excl = bldg_mask_manifest | (c6_2d >= 3)

    # Exclude filled bare-earth trenches so stale raw Class 2 LiDAR wall slopes fall back to post-fill DEM
    filled_trench_excl = np.zeros((LEADR_RES, LEADR_RES), dtype=bool)
    trench_mask_path = cache_dir / "trench_fill_mask_2048.png"
    if trench_mask_path.exists():
        tm = imagecodecs.png_decode(trench_mask_path.read_bytes())
        if tm.ndim >= 2 and tm.shape[0] == LEADR_RES and tm.shape[1] == LEADR_RES:
            tm_2d = tm[..., 0] if tm.ndim == 3 else tm
            filled_trench_excl = binary_dilation(tm_2d > 127, iterations=1)
            print(f"[LiDAR LEADR] Masking {int(filled_trench_excl.sum()):,} filled-trench cells to post-fill DEM gradient", flush=True)

    # -----------------------------------------------------------------------
    # Finalize Stream 1: terrain_leadr_inner.u16z (RDLD v1, 2048x2048, flags=5 FLOAT16|PIECEWISE_Q)
    # -----------------------------------------------------------------------
    cell_area = LEADR_CELL_M * LEADR_CELL_M
    has_ground = (w_2d > 1e-4) & (~bldg_excl) & (~filled_trench_excl)

    # Fallback DEM gradient at 2048x2048 cell centers for holes & masked building interiors
    xs_c = -HALF_EXTENT_M + (np.arange(LEADR_RES, dtype=np.float64) + 0.5) * LEADR_CELL_M
    zs_c = -HALF_EXTENT_M + (np.arange(LEADR_RES, dtype=np.float64) + 0.5) * LEADR_CELL_M
    gx_m, gz_m = np.meshgrid(xs_c, zs_c)
    dem_2048 = sample_heightmap(hm, gx_m, gz_m)
    dem_gy, dem_gx = np.gradient(dem_2048, LEADR_CELL_M)
    dem_gx = np.clip(dem_gx, -8.0, 8.0)
    dem_gy = np.clip(dem_gy, -8.0, 8.0)

    safe_w = np.where(has_ground, w_2d, 1.0)
    m1_x = np.where(has_ground, sx_2d / safe_w, dem_gx).astype(np.float32)
    m1_y = np.where(has_ground, sy_2d / safe_w, dem_gy).astype(np.float32)
    m2_xx = np.where(has_ground, sxx_2d / safe_w, dem_gx * dem_gx).astype(np.float32)
    m2_yy = np.where(has_ground, syy_2d / safe_w, dem_gy * dem_gy).astype(np.float32)
    m2_xy = np.where(has_ground, sxy_2d / safe_w, dem_gx * dem_gy).astype(np.float32)
    valid_ground = np.where(has_ground, np.clip(w_2d / (cell_area * 0.35), 0.0, 1.0), 0.0).astype(np.float32)

    # Zero variance inside water so water surfaces stay smooth
    if np.any(water_excl):
        m1_x[water_excl] = 0.0
        m1_y[water_excl] = 0.0
        m2_xx[water_excl] = 0.0
        m2_yy[water_excl] = 0.0
        m2_xy[water_excl] = 0.0
        valid_ground[water_excl] = 0.0

    leadr_bytes, leadr_stats = pack_rdld_v1(m1_x, m1_y, m2_xx, m2_yy, m2_xy, valid_ground, piecewise_q=True)
    leadr_path = out_dir / "terrain_leadr_inner.u16z"
    leadr_path.write_bytes(leadr_bytes)
    print(
        f"[LiDAR LEADR] Wrote {leadr_path.name}: {len(leadr_bytes):,} B ({len(leadr_bytes)/1048576:.2f} MiB) | "
        f"valid={leadr_stats['validFrac']*100:.1f}%, std(sx) p50={leadr_stats['stdSxP50']:.3f}, "
        f"p95={leadr_stats['stdSxP95']:.3f}, p99={leadr_stats['stdSxP99']:.3f}, "
        f"minVar=({leadr_stats['minVarX']:.6f}, {leadr_stats['minVarY']:.6f}), "
        f"minDet=(mip0:{leadr_stats['minDetCov']:.6g}, mip1:{leadr_stats['minDetCovMip1']:.6g})",
        flush=True,
    )

    # -----------------------------------------------------------------------
    # Finalize Stream 2: terrain_veg_density.png (2048x2048 RGBA8, NW->SE)
    #   R = Class 3 woody-shrub density (h_agl in [0.45..3.20] m, 0..255)
    #   G = shrub/low-canopy mean height / 4.0 m (clamp(h/4.0, 0, 1) * 255)
    #   B = tall canopy cover (h_agl > 3.20 m, 0..255)
    #   A = 255 (valid LiDAR coverage)
    # -----------------------------------------------------------------------
    denom_tot = np.maximum(1.0, tot_2d.astype(np.float32))
    shrub_raw = np.where(
        shrub_2d >= 2,
        np.clip(np.maximum(shrub_2d / (0.35 * denom_tot), shrub_2d / (4.0 * cell_area)), 0.0, 1.0),
        0.0,
    ).astype(np.float32)

    canopy_raw = np.where(
        canopy_2d >= 2,
        np.clip(canopy_2d / (0.65 * denom_tot), 0.0, 1.0),
        0.0,
    ).astype(np.float32)

    # Height-weighted smooth so smoothed shrub edges preserve accurate mean height
    shrub_excl = bldg_excl | road_excl | water_excl
    canopy_excl = bldg_excl | water_excl

    shrub_raw[shrub_excl] = 0.0
    canopy_raw[canopy_excl] = 0.0

    low_cnt_clean = np.where((low_cnt_2d >= 2) & (~shrub_excl), low_cnt_2d.astype(np.float32), 0.0)
    low_h_clean = np.where((low_cnt_2d >= 2) & (~shrub_excl), low_h_2d.astype(np.float32), 0.0)

    shrub_sm = gaussian_filter(shrub_raw, sigma=0.7)
    shrub_sm[shrub_excl] = 0.0
    shrub_sm = np.clip(shrub_sm, 0.0, 1.0)

    low_cnt_sm = gaussian_filter(low_cnt_clean, sigma=0.7)
    low_h_sm = gaussian_filter(low_h_clean, sigma=0.7)
    mean_h_m = np.where((low_cnt_sm > 1e-3) & (~shrub_excl) & (shrub_sm > 0.01), low_h_sm / np.maximum(1e-3, low_cnt_sm), 0.0)
    mean_h_norm = np.clip(mean_h_m / 4.0, 0.0, 1.0)

    canopy_sm = gaussian_filter(canopy_raw, sigma=0.7)
    canopy_sm[canopy_excl] = 0.0
    canopy_sm = np.clip(canopy_sm, 0.0, 1.0)

    # 5-bit quantization (& 0xF8 -> 32 steps) on R/G/B keeps RGBA8 2048x2048 ~2.6 MiB while keeping A=255 exact
    r_u8 = (np.clip(np.round(shrub_sm * 255.0), 0, 255).astype(np.uint8) & np.uint8(0xF8))
    g_u8 = (np.clip(np.round(mean_h_norm * 255.0), 0, 255).astype(np.uint8) & np.uint8(0xF8))
    b_u8 = (np.clip(np.round(canopy_sm * 255.0), 0, 255).astype(np.uint8) & np.uint8(0xF8))
    # Zero tiny quantization dust where shrub density is 0
    g_u8[r_u8 == 0] = 0
    a_u8 = np.full((VEG_RES, VEG_RES), 255, dtype=np.uint8)

    veg_rgba = np.stack([r_u8, g_u8, b_u8, a_u8], axis=-1)
    veg_png_bytes = imagecodecs.png_encode(veg_rgba, level=9)
    veg_path = out_dir / "terrain_veg_density.png"
    veg_path.write_bytes(veg_png_bytes)

    shrub_nonzero = float(np.mean(r_u8 > 0))
    canopy_nonzero = float(np.mean(b_u8 > 0))
    print(
        f"[LiDAR Veg] Wrote {veg_path.name}: {len(veg_png_bytes):,} B ({len(veg_png_bytes)/1048576:.2f} MiB) | "
        f"RGBA8 {VEG_RES}x{VEG_RES}, shrubCov={shrub_nonzero*100:.1f}%, tallCanopyCov={canopy_nonzero*100:.1f}%",
        flush=True,
    )

    # -----------------------------------------------------------------------
    # Finalize Stream 3: Landmark constraints JSON + per-building Class 6 NPZ
    # -----------------------------------------------------------------------
    constraints_path = lidar_dir / "constraints_sion.json"
    if need_landmarks or not constraints_path.exists():
        constraints = _extract_landmark_constraints(valere_c6_chunks, tourb_chunks, hm)
        constraints["tileCount"] = len(tiles)
        constraints["totalRawPoints"] = int(total_raw_pts)
        constraints["totalClass2Points"] = int(total_c2_pts)
        constraints["totalClass3Points"] = int(total_c3_pts)
        constraints["totalClass6Points"] = int(total_c6_pts)
        constraints["totalTinTriangles"] = int(total_tin_tris)
        constraints_path.write_text(json.dumps(constraints, indent=2), encoding="utf-8")
        print(f"[LiDAR Constraints] Wrote {constraints_path}", flush=True)
    else:
        constraints = json.loads(constraints_path.read_text(encoding="utf-8"))

    if need_bldg_c6 and n_bldgs > 0:
        c6_n = np.zeros(n_bldgs, dtype=np.int32)
        c6_p50 = np.full(n_bldgs, np.nan, dtype=np.float32)
        c6_p95 = np.full(n_bldgs, np.nan, dtype=np.float32)
        c6_max = np.full(n_bldgs, np.nan, dtype=np.float32)
        super_cells = np.zeros(n_bldgs, dtype=np.int32)
        flatness_ratio = np.zeros(n_bldgs, dtype=np.float32)
        for bi in range(n_bldgs):
            if bldg_pts_y[bi]:
                ys = np.concatenate(bldg_pts_y[bi])
                c6_n[bi] = int(len(ys))
                p50 = float(np.percentile(ys, 50))
                p95 = float(np.percentile(ys, 95))
                c6_p50[bi] = p50
                c6_p95[bi] = p95
                c6_max[bi] = float(np.max(ys))
                super_cells[bi] = int(len(bldg_super_bins[bi]))
                # Fraction of Class 6 points within +-0.45m of p50 (high -> flat roof)
                flatness_ratio[bi] = float(np.mean(np.abs(ys - p50) <= 0.45))
        np.savez_compressed(
            c6_cache_path,
            building_ids=np.array(bldg_ids),
            uuids=np.array(bldg_uuids),
            n_pts=c6_n,
            c6_p50_y=c6_p50,
            c6_p95_y=c6_p95,
            c6_max_y=c6_max,
            superstructure_cells=super_cells,
            flatness_ratio=flatness_ratio,
        )
        hit_bldgs = int(np.count_nonzero(c6_n >= 10))
        print(
            f"[LiDAR Cut18b-2 Cache] Wrote {c6_cache_path} ({c6_cache_path.stat().st_size:,} B, "
            f"{hit_bldgs}/{n_bldgs} buildings >= 10 Class 6 pts)",
            flush=True,
        )

    dt_all = time.perf_counter() - t_all
    print(
        f"[LiDAR Complete] {len(tiles)} tiles, {total_raw_pts:,} raw pts "
        f"(C2={total_c2_pts:,}, C3={total_c3_pts:,}, C6={total_c6_pts:,}, TIN={total_tin_tris:,} tris) in {dt_all:.1f}s",
        flush=True,
    )

    return {
        "leadrTexture": "terrain_leadr_inner.u16z",
        "leadrGridRes": LEADR_RES,
        "leadrCellSizeMeters": LEADR_CELL_M,
        "leadrFormat": "rdld_v1_m1_m2_f16_piecewise_q",
        "vegDensityTexture": "terrain_veg_density.png",
        "vegDensitySize": VEG_RES,
        "vegDensityFormat": "png_rgba_shrub_lowheight4m_canopycov_valid",
        "lidarSummary": {
            "source": "ch.swisstopo.swisssurface3d",
            "tileCount": len(tiles),
            "totalRawPoints": int(total_raw_pts),
            "totalClass2Points": int(total_c2_pts),
            "totalClass3Points": int(total_c3_pts),
            "totalClass6Points": int(total_c6_pts),
            "totalTinTriangles": int(total_tin_tris),
            "leadrBytes": int(len(leadr_bytes)),
            "vegDensityBytes": int(len(veg_png_bytes)),
        },
    }


def ensure_landmark_constraints(cache_dir: Path | None) -> dict:
    """Load cached Valere/Tourbillon LiDAR constraints if present, else deterministic defaults."""
    if cache_dir is not None:
        p = cache_dir / "swisssurface3d" / "constraints_sion.json"
        if p.exists():
            return json.loads(p.read_text(encoding="utf-8"))
    return json.loads(json.dumps(DEFAULT_LANDMARK_CONSTRAINTS))


# ---------------------------------------------------------------------------
# Cut 1: Raw persistence, LAS class histogram, vertical wall probe & indexed store
# ---------------------------------------------------------------------------
def _extract_vertical_wall_returns(
    px: np.ndarray,
    py: np.ndarray,
    pz: np.ndarray,
    cls: np.ndarray,
    voxel_m: float = 1.0,
    min_pts_per_voxel: int = 6,
    max_abs_ny: float = 0.35,
    max_planarity_ratio: float = 0.25,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, dict]:
    """
    Estimate local plane normals via batched 3D voxel-grid PCA (pure NumPy) on Class 1 & Class 6 points
    (combined per tile so walls split across classes still fit cleanly).
    Returns `(wall_xyz float32 (M,3), wall_normal float32 (M,3), wall_cls uint8 (M,), stats dict)`.
    Note: RTD world coords are Y-up, so `|ny| < 0.35` == LAS Z-up `|nz| < 0.35`.
    """
    mask16 = (cls == 1) | (cls == 6)
    wx = px[mask16].astype(np.float64)
    wy = py[mask16].astype(np.float64)
    wz = pz[mask16].astype(np.float64)
    wc = cls[mask16]

    empty_xyz = np.empty((0, 3), dtype=np.float32)
    empty_c = np.empty(0, dtype=np.uint8)
    stats = {
        "input_c1": int(np.count_nonzero(wc == 1)),
        "input_c6": int(np.count_nonzero(wc == 6)),
        "voxel_m": voxel_m,
        "min_pts_per_voxel": min_pts_per_voxel,
        "max_abs_ny": max_abs_ny,
        "max_planarity_ratio": max_planarity_ratio,
        "occupied_voxels": 0,
        "eligible_voxels": 0,
        "raw_vertical_voxels": 0,
        "planar_vertical_voxels": 0,
        "raw_vertical_pts_c1": 0,
        "raw_vertical_pts_c6": 0,
        "planar_vertical_pts_c1": 0,
        "planar_vertical_pts_c6": 0,
    }
    if len(wx) < min_pts_per_voxel:
        return empty_xyz, empty_xyz, empty_c, stats

    # Quantize to 3D voxel grid and pack to uint64 key
    ix = np.floor((wx - wx.min()) / voxel_m).astype(np.int64)
    iy = np.floor((wy - wy.min()) / voxel_m).astype(np.int64)
    iz = np.floor((wz - wz.min()) / voxel_m).astype(np.int64)
    key = (ix << 40) | (iy << 20) | iz

    order = np.argsort(key, kind="mergesort")
    key_s = key[order]
    wx_s, wy_s, wz_s, wc_s = wx[order], wy[order], wz[order], wc[order]

    change = np.empty(len(key_s), dtype=bool)
    change[0] = True
    change[1:] = key_s[1:] != key_s[:-1]
    starts = np.nonzero(change)[0]
    counts = np.diff(np.append(starts, len(key_s)))
    stats["occupied_voxels"] = int(len(starts))

    elig = counts >= min_pts_per_voxel
    stats["eligible_voxels"] = int(np.count_nonzero(elig))
    if not np.any(elig):
        return empty_xyz, empty_xyz, empty_c, stats

    # Filter points belonging to eligible voxels (sorted contiguous runs)
    v_id = np.cumsum(change) - 1
    pt_elig = elig[v_id]
    ex, ey, ez, ec = wx_s[pt_elig], wy_s[pt_elig], wz_s[pt_elig], wc_s[pt_elig]
    elig_counts = counts[elig]
    n_ev = len(elig_counts)
    ev = np.repeat(np.arange(n_ev, dtype=np.int32), elig_counts)

    inv_cnt = 1.0 / elig_counts.astype(np.float64)
    mx = np.bincount(ev, weights=ex, minlength=n_ev) * inv_cnt
    my = np.bincount(ev, weights=ey, minlength=n_ev) * inv_cnt
    mz = np.bincount(ev, weights=ez, minlength=n_ev) * inv_cnt

    dx = ex - mx[ev]
    dy = ey - my[ev]
    dz = ez - mz[ev]

    cov = np.empty((n_ev, 3, 3), dtype=np.float64)
    cov[:, 0, 0] = np.bincount(ev, weights=dx * dx, minlength=n_ev) * inv_cnt
    cov[:, 0, 1] = np.bincount(ev, weights=dx * dy, minlength=n_ev) * inv_cnt
    cov[:, 0, 2] = np.bincount(ev, weights=dx * dz, minlength=n_ev) * inv_cnt
    cov[:, 1, 1] = np.bincount(ev, weights=dy * dy, minlength=n_ev) * inv_cnt
    cov[:, 1, 2] = np.bincount(ev, weights=dy * dz, minlength=n_ev) * inv_cnt
    cov[:, 2, 2] = np.bincount(ev, weights=dz * dz, minlength=n_ev) * inv_cnt
    cov[:, 1, 0] = cov[:, 0, 1]
    cov[:, 2, 0] = cov[:, 0, 2]
    cov[:, 2, 1] = cov[:, 1, 2]

    # Batched symmetric eigendecomposition (ascending eigenvalues: evals[:, 0] smallest)
    evals, evecs = np.linalg.eigh(cov)
    normals = evecs[:, :, 0]  # (n_ev, 3)
    abs_ny = np.abs(normals[:, 1])

    is_raw_vert = abs_ny < max_abs_ny
    # Planarity: thin sheet (lambda0 / lambda1 small) and meaningful extent (lambda2 > 0.02 m^2, lambda1 > 0.005 m^2)
    lam0 = np.maximum(evals[:, 0], 0.0)
    lam1 = np.maximum(evals[:, 1], 1e-9)
    lam2 = np.maximum(evals[:, 2], 1e-9)
    is_planar = (lam0 / lam1 < max_planarity_ratio) & (lam1 > 0.005) & (lam2 > 0.02)
    is_planar_vert = is_raw_vert & is_planar

    stats["raw_vertical_voxels"] = int(np.count_nonzero(is_raw_vert))
    stats["planar_vertical_voxels"] = int(np.count_nonzero(is_planar_vert))

    pt_raw_vert = is_raw_vert[ev]
    pt_planar_vert = is_planar_vert[ev]
    stats["raw_vertical_pts_c1"] = int(np.count_nonzero(pt_raw_vert & (ec == 1)))
    stats["raw_vertical_pts_c6"] = int(np.count_nonzero(pt_raw_vert & (ec == 6)))
    stats["planar_vertical_pts_c1"] = int(np.count_nonzero(pt_planar_vert & (ec == 1)))
    stats["planar_vertical_pts_c6"] = int(np.count_nonzero(pt_planar_vert & (ec == 6)))

    if not np.any(pt_planar_vert):
        return empty_xyz, empty_xyz, empty_c, stats

    w_xyz = np.column_stack([ex[pt_planar_vert], ey[pt_planar_vert], ez[pt_planar_vert]]).astype(np.float32)
    w_n = normals[ev[pt_planar_vert]].astype(np.float32)
    w_c = ec[pt_planar_vert].astype(np.uint8)
    return w_xyz, w_n, w_c, stats


def build_indexed_point_store(
    cache_dir: Path,
    meta_path: Path,
    keep_raw: bool = True,
    force_reindex: bool = False,
    max_download_workers: int = 4,
    only_tiles: set[str] | None = None,
) -> dict:
    """
    Acquire & persist all 16 raw `.las.zip` tiles in `$CACHE/swisssurface3d/raw_laz/`,
    print exact per-tile LAS classification histograms & vertical facade/retaining-wall density,
    and write a tile-sharded binary `.npz` indexed point store in `$CACHE/swisssurface3d/indexed_pts_v1/`.
    """
    meta = json.loads(meta_path.read_text(encoding="utf-8"))
    center_e = float(meta["centerE"])
    center_n = float(meta["centerN"])
    base_elev = float(meta["baseElevationM"])

    tiles = acquire_swisssurface3d_tiles(
        cache_dir,
        center_e,
        center_n,
        ring_half_m=HALF_EXTENT_M,
        max_download_workers=max_download_workers,
        keep_raw=keep_raw,
    )

    lidar_dir = cache_dir / "swisssurface3d"
    idx_dir = lidar_dir / "indexed_pts_v1"
    idx_dir.mkdir(parents=True, exist_ok=True)

    # Load DEM heightmap if present for retaining-wall / slope diagnostics
    hm = None
    hm_path = meta_path.parent / str(meta.get("heightmapFile", "heightmap_05m.u16z"))
    if hm_path.exists():
        raw_hm = hm_path.read_bytes()
        magic, ver, grid_res, min_y, scale, _ = struct.unpack_from("<4sIIffI", raw_hm, 0)
        if magic == b"RDHM" and ver == 2:
            payload = zlib.decompress(raw_hm[24:])
            zz = np.frombuffer(payload, dtype="<u2").reshape(grid_res, grid_res)
            diff = ((zz.astype(np.int32) >> 1) ^ -(zz.astype(np.int32) & 1)).astype(np.int64)
            col0 = np.cumsum(diff[:, 0]) & 0xFFFF
            q = np.empty((grid_res, grid_res), dtype=np.int64)
            q[:, 0] = col0
            q[:, 1:] = (col0[:, None] + np.cumsum(diff[:, 1:], axis=1)) & 0xFFFF
            hm = (min_y + q.astype(np.float32) * scale).astype(np.float32)

    agg_hist = np.zeros(256, dtype=np.int64)
    tile_summaries: list[dict] = []
    agg_wall = {
        "input_c1": 0,
        "input_c6": 0,
        "occupied_voxels": 0,
        "eligible_voxels": 0,
        "raw_vertical_voxels": 0,
        "planar_vertical_voxels": 0,
        "raw_vertical_pts_c1": 0,
        "raw_vertical_pts_c6": 0,
        "planar_vertical_pts_c1": 0,
        "planar_vertical_pts_c6": 0,
        "retaining_slope_wall_pts": 0,
    }
    total_raw_bytes = 0
    total_idx_bytes = 0
    total_raw_pts = 0
    total_clipped_pts = 0

    for t_idx, (tid, zpath) in enumerate(tiles, start=1):
        if only_tiles is not None and not any(tok in tid for tok in only_tiles):
            continue
        raw_sz = int(zpath.stat().st_size)
        total_raw_bytes += raw_sz
        out_npz = idx_dir / f"{tid}.npz"
        out_meta = idx_dir / f"{tid}.meta.json"
        t0 = time.perf_counter()

        if out_npz.exists() and out_meta.exists() and not force_reindex:
            ts = json.loads(out_meta.read_text(encoding="utf-8"))
            h_arr = np.zeros(256, dtype=np.int64)
            for k, v in ts["class_hist"].items():
                h_arr[int(k)] = int(v)
            agg_hist += h_arr
            total_raw_pts += int(ts["raw_total_pts"])
            total_clipped_pts += int(ts["clipped_pts"])
            idx_sz = int(out_npz.stat().st_size)
            total_idx_bytes += idx_sz
            ws = ts["wall_stats"]
            for k in agg_wall:
                agg_wall[k] += int(ws.get(k, 0))
            tile_summaries.append(ts)
            print(f"  [Index {t_idx:2d}/{len(tiles)}] {tid}: cached ({idx_sz/1048576:.1f} MiB)", flush=True)
            continue

        px, py, pz, cls, raw_n = decode_las_zip(zpath, center_e, center_n, base_elev)
        hist = np.bincount(cls, minlength=256).astype(np.int64)
        agg_hist += hist
        total_raw_pts += int(raw_n)
        total_clipped_pts += int(len(cls))

        m_c2 = cls == 2
        m_c6 = cls == 6
        c2_xyz = np.column_stack([px[m_c2], py[m_c2], pz[m_c2]]).astype(np.float32)
        c6_xyz = np.column_stack([px[m_c6], py[m_c6], pz[m_c6]]).astype(np.float32)

        wall_xyz, wall_n, wall_cls, wall_stats = _extract_vertical_wall_returns(px, py, pz, cls)

        # Quantify retaining-wall / hillside slope wall candidates (planar vertical wall pts near steep DEM slope)
        ret_pts = 0
        if hm is not None and len(wall_xyz) > 0:
            wx = wall_xyz[:, 0].astype(np.float64)
            wy = wall_xyz[:, 1].astype(np.float64)
            wz = wall_xyz[:, 2].astype(np.float64)
            h0 = sample_heightmap(hm, wx, wz)
            hx = sample_heightmap(hm, wx + 1.0, wz) - sample_heightmap(hm, wx - 1.0, wz)
            hz = sample_heightmap(hm, wx, wz + 1.0) - sample_heightmap(hm, wx, wz - 1.0)
            slope = np.hypot(hx * 0.5, hz * 0.5)
            h_agl = wy - h0
            ret_pts = int(np.count_nonzero((slope >= 0.40) & (h_agl >= -0.5) & (h_agl <= 12.0)))
        wall_stats["retaining_slope_wall_pts"] = ret_pts

        # Keep exact float32 tile-sharded arrays (uncompressed npz for instant mmap-friendly reads)
        np.savez(
            out_npz,
            c2_xyz=c2_xyz,
            c6_xyz=c6_xyz,
            wall_xyz=wall_xyz,
            wall_normal=wall_n,
            wall_cls=wall_cls,
            class_hist=hist,
        )
        idx_sz = int(out_npz.stat().st_size)
        total_idx_bytes += idx_sz

        nonzero_hist = {str(i): int(hist[i]) for i in range(256) if hist[i] > 0}
        ts = {
            "tile_id": tid,
            "raw_file": zpath.name,
            "raw_bytes": raw_sz,
            "indexed_file": out_npz.name,
            "indexed_bytes": idx_sz,
            "raw_total_pts": int(raw_n),
            "clipped_pts": int(len(cls)),
            "c2_pts": int(len(c2_xyz)),
            "c6_pts": int(len(c6_xyz)),
            "wall_pts": int(len(wall_xyz)),
            "bbox_min": [round(float(px.min()), 2), round(float(py.min()), 2), round(float(pz.min()), 2)] if len(px) else None,
            "bbox_max": [round(float(px.max()), 2), round(float(py.max()), 2), round(float(pz.max()), 2)] if len(px) else None,
            "class_hist": nonzero_hist,
            "wall_stats": wall_stats,
        }
        out_meta.write_text(json.dumps(ts, indent=2), encoding="utf-8")
        tile_summaries.append(ts)
        for k in agg_wall:
            agg_wall[k] += int(wall_stats.get(k, 0))

        dt = time.perf_counter() - t0
        hist_str = ", ".join(f"C{k}={v:,}" for k, v in nonzero_hist.items())
        print(
            f"  [Index {t_idx:2d}/{len(tiles)}] {tid}: raw={raw_n:,} clip={len(cls):,} | "
            f"{hist_str} | wall_planar={len(wall_xyz):,} "
            f"(C1={wall_stats['planar_vertical_pts_c1']:,}, C6={wall_stats['planar_vertical_pts_c6']:,}, "
            f"ret={ret_pts:,}) | {idx_sz/1048576:.1f} MiB in {dt:.1f}s",
            flush=True,
        )

    agg_nonzero = {str(i): int(agg_hist[i]) for i in range(256) if agg_hist[i] > 0}
    manifest = {
        "source": "ch.swisstopo.swisssurface3d",
        "centerE": center_e,
        "centerN": center_n,
        "baseElevationM": base_elev,
        "raw_dir": str(lidar_dir / "raw_laz"),
        "indexed_dir": str(idx_dir),
        "tile_count": len(tile_summaries),
        "total_raw_bytes": total_raw_bytes,
        "total_indexed_bytes": total_idx_bytes,
        "total_raw_pts": total_raw_pts,
        "total_clipped_pts": total_clipped_pts,
        "aggregate_class_hist": agg_nonzero,
        "aggregate_wall_stats": agg_wall,
        "tiles": tile_summaries,
    }
    (idx_dir / "manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")

    print("\n=== AGGREGATE LAS CLASS HISTOGRAM (CLIPPED TO SION ARENA) ===")
    for k, v in agg_nonzero.items():
        pct = 100.0 * v / max(1, total_clipped_pts)
        print(f"  Class {int(k):2d}: {v:12,} ({pct:5.2f}%)")
    print(
        f"\nAggregate raw={total_raw_bytes/1048576:.1f} MiB | indexed={total_idx_bytes/1048576:.1f} MiB | "
        f"wall_raw_vert(C1={agg_wall['raw_vertical_pts_c1']:,}, C6={agg_wall['raw_vertical_pts_c6']:,}) | "
        f"wall_planar_vert(C1={agg_wall['planar_vertical_pts_c1']:,}, C6={agg_wall['planar_vertical_pts_c6']:,}) | "
        f"retaining_slope_wall_pts={agg_wall['retaining_slope_wall_pts']:,}",
        flush=True,
    )
    return manifest


def _cli_main() -> int:
    import argparse

    ap = argparse.ArgumentParser(description="Acquire, inspect, and index swissSURFACE3D LiDAR tiles for Sion.")
    ap.add_argument("--cache-dir", type=Path, required=True, help="External sion-cache directory (outside git).")
    ap.add_argument(
        "--metadata",
        type=Path,
        default=Path(__file__).resolve().parents[3] / "assets" / "maps" / "sion" / "metadata.json",
        help="Path to assets/maps/sion/metadata.json.",
    )
    ap.add_argument("--keep-raw", action="store_true", default=True, help="Persist raw .las.zip tiles in raw_laz/ (default: True).")
    ap.add_argument("--index-pts", action="store_true", help="Build tile-sharded indexed_pts_v1/ store and print class/wall stats.")
    ap.add_argument("--force-reindex", action="store_true", help="Re-decode raw tiles even if indexed_pts_v1/*.npz exists.")
    ap.add_argument("--download-workers", type=int, default=4, help="Parallel STAC tile download workers.")
    ap.add_argument("--only-tiles", type=str, default="", help="Comma-separated substring filter for tile IDs.")
    args = ap.parse_args()

    only = {s.strip() for s in args.only_tiles.split(",") if s.strip()} if args.only_tiles else None
    if args.index_pts:
        build_indexed_point_store(
            args.cache_dir,
            args.metadata,
            keep_raw=args.keep_raw,
            force_reindex=args.force_reindex,
            max_download_workers=args.download_workers,
            only_tiles=only,
        )
    else:
        meta = json.loads(args.metadata.read_text(encoding="utf-8"))
        acquire_swisssurface3d_tiles(
            args.cache_dir,
            float(meta["centerE"]),
            float(meta["centerN"]),
            ring_half_m=HALF_EXTENT_M,
            max_download_workers=args.download_workers,
            keep_raw=args.keep_raw,
        )
    return 0


if __name__ == "__main__":
    raise SystemExit(_cli_main())
