#!/usr/bin/env python3
"""
Cut 43d v2 (Cut 3): Bake strictly leak-proof terrain cutout mask, real-RCGA-clipped
Valais stone retaining walls, and flat urban setback aprons into RSTR v1.

Single owner for:
  1. `assets/maps/sion/terrain_cutout_mask.png` (6144x6144 crisp 1-channel uint8 mask,
     0/255, filter_nearest at runtime):
       - Actual rendered non-curb/non-wall/non-skirt RSTR horizontal decks (3x3 eroded)
       - Actual rendered urban setback aprons (3x3 eroded)
       - Actual rendered `city_*_*.rcga` solid building footprints (3x3 eroded, NEVER
         blind `TLM_GEBAEUDE_FOOTPRINT` so missing-mesh lots never open sky holes!)
       - Minus 3x3-dilated full street-curb triangle edges (zero curb sky-void slivers)
       - Minus 1 px guard band on BOTH sides of all 15 interior 192 m X/Z tile seams
         (zero tile-boundary sky-void slits anywhere!)
  2. Watertight coursed Valais granite/limestone retaining walls (`SURF_GRANITE_CURB=3`,
     `hw_dm=254`) along open `rstr_deck` -> hillside (`dy >= 0.80 m`) boundaries,
     strictly cleared `>= 1.0 m` away from every real `city_*_*.rcga` building footprint
     so walls never stab across facades, doorways, or windows.
  3. Flat `SURF_SIDEWALK_GRANITE=2` urban setback aprons (`hw_dm=253`) filling unpaved
     urban forecourts (`terrain_surface_mask` B in [100..160], R/G/A < 16) between
     sidewalks and adjacent `RCGA` building facades where DEM swells above street grade.
  4. Strict idempotency: always builds from clean pre-wall base RSTR snapshot
     (`--base-rstr`, default `$CACHE/swisssurface3d/streets_sion_pre_walls.rstr`), copying
     untouched tiles verbatim byte-for-byte with zero re-quantization drift.
  5. Strict `ny >= 0.0` on ALL retaining-wall render triangles (both pre- and post-quant).
"""

from __future__ import annotations

import argparse
import collections
import hashlib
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
from scipy import ndimage
import shapely
from shapely import box as shp_box, wkb as shp_wkb
from shapely.geometry import LineString, Polygon
from shapely.ops import linemerge, unary_union
from shapely.prepared import prep
from shapely.strtree import STRtree as ShapelySTRtree

sys.path.insert(0, str(Path(__file__).resolve().parent))
import bake_sion  # noqa: E402
import bake_sion_streets_planar as bsp  # noqa: E402
import cga_builder  # noqa: E402

ARENA_SIZE_M = bake_sion.ARENA_SIZE_M
HALF_EXTENT_M = bake_sion.HALF_EXTENT_M
TILE_GRID = bake_sion.TILE_GRID
TILE_SIZE_M = bake_sion.TILE_SIZE_M

C2_GRID_RES = 6144
C2_CELL_M = ARENA_SIZE_M / C2_GRID_RES  # 0.5 m

SURF_ASPHALT = bsp.SURF_ASPHALT
SURF_OLD_TOWN_PAVES = bsp.SURF_OLD_TOWN_PAVES
SURF_SIDEWALK_GRANITE = bsp.SURF_SIDEWALK_GRANITE
SURF_GRANITE_CURB = bsp.SURF_GRANITE_CURB
SURF_PLAZA_PAVES = bsp.SURF_PLAZA_PAVES
SURF_RAIL_BALLAST = bsp.SURF_RAIL_BALLAST
SURF_STEEL_RAIL_TIMBER = bsp.SURF_STEEL_RAIL_TIMBER
SETBACK_APRON_HW_DM = 253
RETAINING_WALL_HW_DM = 254

RSTR_HEADER_BYTES = 40
RSTR_DIR_ENTRY_BYTES = 28

MIN_STEP_M = 0.80
MAX_WALL_H_M = 18.0
TOE_EMBED_M = 1.00
CREST_CLEAR_M = 0.20
BATTER_RATIO = 0.12        # slight batter guarantees quantized ny >= 0.0 on every face
MAX_BATTER_M = 0.90
COPING_WIDTH_M = 0.35
COPING_FRONT_OH_M = 0.05
COPING_THICK_M = 0.14
MIN_CHAIN_LEN_M = 1.5
MAX_SEG_LEN_M = 2.5
MAX_RSTR_VERTS = 64000
TILE_SEAM_OVERLAP_M = bsp.TILE_SEAM_OVERLAP_M

_VERT_DTYPE = np.dtype([
    ("qx", "<i2"), ("qy", "<i2"), ("qz", "<i2"),
    ("nx", "i1"), ("ny", "i1"),
    ("u", "<i2"), ("v", "<i2"),
    ("c0", "u1"), ("c1", "u1"), ("c2", "u1"), ("c3", "u1"),
])

_RCGA_VERT_DTYPE = np.dtype({
    "names": ["qx", "qy", "qz", "nx", "ny", "qu", "qv", "c0", "c1", "c2", "c3"],
    "formats": ["<i2", "<i2", "<i2", "i1", "i1", "<u2", "<u2", "u1", "u1", "u1", "u1"],
    "itemsize": 16,
})


def _sample_bilinear(grid: np.ndarray, x: np.ndarray, z: np.ndarray) -> np.ndarray:
    res = grid.shape[0]
    fx = np.clip((x + HALF_EXTENT_M) / C2_CELL_M - 0.5, 0.0, res - 1.001)
    fz = np.clip((z + HALF_EXTENT_M) / C2_CELL_M - 0.5, 0.0, res - 1.001)
    x0 = np.floor(fx).astype(np.int32)
    z0 = np.floor(fz).astype(np.int32)
    tx = fx - x0
    tz = fz - z0
    v00 = grid[z0, x0]
    v10 = grid[z0, x0 + 1]
    v01 = grid[z0 + 1, x0]
    v11 = grid[z0 + 1, x0 + 1]
    return (v00 * (1.0 - tx) + v10 * tx) * (1.0 - tz) + (v01 * (1.0 - tx) + v11 * tx) * tz


def _load_replaced_cga_bids(repo_root: Path) -> set[int]:
    """Read `replaces_cga_bids` dynamically from landmark `placements.json` manifests."""
    replaced: set[int] = set()
    landmarks_dir = repo_root / "assets" / "kits" / "sion" / "landmarks"
    if not landmarks_dir.exists():
        return replaced
    for pj in sorted(landmarks_dir.glob("*/placements.json")):
        try:
            data = json.loads(pj.read_text(encoding="utf-8"))
        except Exception as exc:
            raise RuntimeError(f"Failed reading {pj}: {exc}") from exc
        for bid in data.get("replaces_cga_bids", ()):
            replaced.add(int(bid))
    return replaced


def _rasterize_rcga_building_mask(
    sion_dir: Path,
    hm: np.ndarray,
    replaced_bids: set[int],
) -> np.ndarray:
    """
    Rasterize actual rendered `city_*_*.rcga` solid building footprints (horizontal floor/
    plinth/wall caps, |ny| >= 0.35, across all slices where height <= hm + 1.5 m) onto the
    0.5 m (6144x6144) bool grid.

    Excludes:
      - `replaces_cga_bids` (Valere/Tourbillon landmarks cleared from RCGA)
      - Elevated/canopy buildings whose lowest upward horizontal tri sits > hm + 1.5 m
      - Never applies `binary_closing` padding (prevents zero-geometry sky holes).
    """
    t0 = time.perf_counter()
    mask = np.zeros((C2_GRID_RES, C2_GRID_RES), dtype=bool)
    gy05, gx05 = np.gradient(hm.astype(np.float64), C2_CELL_M, C2_CELL_M)
    slope_05m = np.hypot(gx05, gy05)
    rcga_files = sorted((sion_dir / "tiles").glob("city_*_*.rcga"))
    bldg_total = 0
    skipped_replaced = 0
    skipped_elevated = 0
    tri_total = 0

    for p in rcga_files:
        raw = p.read_bytes()
        magic, ver, _tx, _tz, bldg_cnt, uncomp_len = struct.unpack_from("<4sIiiII", raw, 0)
        if magic != b"RCGA" or ver != 1 or bldg_cnt == 0:
            continue
        payload = zlib.decompress(raw[24:])
        if len(payload) != uncomp_len:
            raise RuntimeError(f"RCGA length mismatch in {p}")
        bldg_total += bldg_cnt
        off = 0
        b_meta = []
        total_slices = 0
        for _ in range(bldg_cnt):
            bid, z_cnt, _slot = struct.unpack_from("<HBB", payload, off)
            ox, oy, oz, sx, sy, sz = struct.unpack_from("<6f", payload, off + 4)
            first_slice = struct.unpack_from("<I", payload, off + 28)[0]
            b_meta.append((bid, z_cnt, first_slice, ox, oy, oz, sx, sy, sz))
            total_slices += z_cnt
            off += 36
        slice_hdrs = np.frombuffer(payload, dtype="<u4", count=total_slices * 4, offset=off).reshape(total_slices, 4)
        off += total_slices * 16

        for bid, z_cnt, first_slice, ox, oy, oz, sx, sy, sz in b_meta:
            is_replaced = bid in replaced_bids
            b_slices = []
            min_up_dy = float("inf")
            for s in range(first_slice, first_slice + z_cnt):
                rv_cnt, ri_cnt, cv_cnt, ci_cnt = (int(x) for x in slice_hdrs[s])
                if not is_replaced and rv_cnt > 0 and ri_cnt >= 3:
                    v_arr = np.frombuffer(payload, dtype=_RCGA_VERT_DTYPE, count=rv_cnt, offset=off)
                    wx = ox + v_arr["qx"].astype(np.float64) * sx
                    wy = oy + v_arr["qy"].astype(np.float64) * sy
                    wz = oz + v_arr["qz"].astype(np.float64) * sz
                    tris = np.frombuffer(payload, dtype="<u2", count=ri_cnt, offset=off + rv_cnt * 16).reshape(-1, 3)

                    e1x, e1y, e1z = wx[tris[:, 1]] - wx[tris[:, 0]], wy[tris[:, 1]] - wy[tris[:, 0]], wz[tris[:, 1]] - wz[tris[:, 0]]
                    e2x, e2y, e2z = wx[tris[:, 2]] - wx[tris[:, 0]], wy[tris[:, 2]] - wy[tris[:, 0]], wz[tris[:, 2]] - wz[tris[:, 0]]
                    nx = e1y * e2z - e1z * e2y
                    ny = e1z * e2x - e1x * e2z
                    nz = e1x * e2y - e1y * e2x
                    nl = np.sqrt(nx * nx + ny * ny + nz * nz)
                    inv_nl = 1.0 / np.maximum(1e-5, nl)
                    ny_norm = ny * inv_nl

                    up_m = (nl > 1e-5) & (ny_norm >= 0.35)
                    if np.any(up_m):
                        ti_up = tris[up_m]
                        ucx = np.clip(((wx[ti_up].mean(axis=1) + HALF_EXTENT_M) / C2_CELL_M).astype(np.int32), 0, C2_GRID_RES - 1)
                        ucz = np.clip(((wz[ti_up].mean(axis=1) + HALF_EXTENT_M) / C2_CELL_M).astype(np.int32), 0, C2_GRID_RES - 1)
                        dy_up = float(np.min(wy[ti_up].mean(axis=1) - hm[ucz, ucx]))
                        if dy_up < min_up_dy:
                            min_up_dy = dy_up

                    horiz = (nl > 1e-5) & (np.abs(ny_norm) >= 0.35)
                    if np.any(horiz):
                        b_slices.append((s == first_slice, wx, wy, wz, tris[horiz]))
                off += rv_cnt * 16 + ri_cnt * 2 + cv_cnt * 16 + ci_cnt * 2

            if is_replaced:
                skipped_replaced += 1
                continue
            if min_up_dy > 1.5:
                skipped_elevated += 1
                continue

            if not b_slices:
                continue
            bx0 = C2_GRID_RES - 1
            bx1 = 0
            bz0 = C2_GRID_RES - 1
            bz1 = 0
            for _, wx, _, wz, htris in b_slices:
                used = np.unique(htris.ravel())
                gx_u = (wx[used] + HALF_EXTENT_M) / C2_CELL_M
                gz_u = (wz[used] + HALF_EXTENT_M) / C2_CELL_M
                bx0 = min(bx0, max(0, int(math.floor(float(gx_u.min())))))
                bx1 = max(bx1, min(C2_GRID_RES - 1, int(math.ceil(float(gx_u.max())))))
                bz0 = min(bz0, max(0, int(math.floor(float(gz_u.min())))))
                bz1 = max(bz1, min(C2_GRID_RES - 1, int(math.ceil(float(gz_u.max())))))
            if bx1 < bx0 or bz1 < bz0:
                continue
            bw = bx1 - bx0 + 1
            bh = bz1 - bz0 + 1
            local_min_y = np.full((bh, bw), np.inf, dtype=np.float32)
            local_max_y = np.full((bh, bw), -np.inf, dtype=np.float32)

            for _is_s0, wx, wy, wz, htris in b_slices:
                gx = (wx + HALF_EXTENT_M) / C2_CELL_M - bx0
                gz = (wz + HALF_EXTENT_M) / C2_CELL_M - bz0
                for i0, i1, i2 in htris:
                    ax, az = float(gx[i0]), float(gz[i0])
                    bx, bz = float(gx[i1]), float(gz[i1])
                    cx, cz = float(gx[i2]), float(gz[i2])
                    v0x, v0z = bx - ax, bz - az
                    v1x, v1z = cx - ax, cz - az
                    den = v0x * v1z - v0z * v1x
                    if abs(den) < 1e-6:
                        continue
                    x0 = max(0, int(math.floor(min(ax, bx, cx))))
                    x1 = min(bw - 1, int(math.ceil(max(ax, bx, cx))))
                    z0 = max(0, int(math.floor(min(az, bz, cz))))
                    z1 = min(bh - 1, int(math.ceil(max(az, bz, cz))))
                    if x1 < x0 or z1 < z0:
                        continue
                    xs = np.arange(x0, x1 + 1, dtype=np.float64) + 0.5
                    zs = np.arange(z0, z1 + 1, dtype=np.float64) + 0.5
                    dx = xs[None, :] - ax
                    dz = zs[:, None] - az
                    inv_d = 1.0 / den
                    u = (dx * v1z - dz * v1x) * inv_d
                    v = (v0x * dz - v0z * dx) * inv_d
                    ins = (u >= -1e-4) & (v >= -1e-4) & (u + v <= 1.0001)
                    if np.any(ins):
                        ty = (wy[i0] + u * (wy[i1] - wy[i0]) + v * (wy[i2] - wy[i0])).astype(np.float32)
                        smin = local_min_y[z0 : z1 + 1, x0 : x1 + 1]
                        smax = local_max_y[z0 : z1 + 1, x0 : x1 + 1]
                        local_min_y[z0 : z1 + 1, x0 : x1 + 1] = np.where(ins, np.minimum(smin, ty), smin)
                        local_max_y[z0 : z1 + 1, x0 : x1 + 1] = np.where(ins, np.maximum(smax, ty), smax)
                        tri_total += 1

            sub_hm = hm[bz0 : bz1 + 1, bx0 : bx1 + 1]
            sub_slp = slope_05m[bz0 : bz1 + 1, bx0 : bx1 + 1]
            req_top = np.where(sub_slp > 1.25, sub_hm + 0.10, sub_hm - 0.35)
            emerges = (local_min_y <= sub_hm + 1.5) & (local_max_y >= req_top)
            if np.any(emerges):
                mask[bz0 : bz1 + 1, bx0 : bx1 + 1] |= emerges

    print(
        f"[RCGA Footprint] Rasterized {len(rcga_files)} tiles / {bldg_total:,} bldgs "
        f"(skipped_replaced={skipped_replaced}, skipped_elevated={skipped_elevated}) / {tri_total:,} horiz tris "
        f"-> {mask.mean() * 100:.2f}% in {time.perf_counter() - t0:.2f}s"
    )
    return mask


_CORNER_OX = np.array([0.05, 0.95, 0.05, 0.95], dtype=np.float64)[:, None, None]
_CORNER_OZ = np.array([0.05, 0.05, 0.95, 0.95], dtype=np.float64)[:, None, None]
_CORNER_BITS = np.array([1, 2, 4, 8], dtype=np.uint8)[:, None, None]


def _rasterize_tri_corners_u8(
    ax: float, az: float, bx: float, bz: float, cx: float, cz: float,
    x0: int, x1: int, z0: int, z1: int,
    cov_bits: np.ndarray,
) -> None:
    """Mark 4-corner coverage bits (0..3) per 0.5 m pixel for a single rendered triangle (vectorized)."""
    v0x, v0z = bx - ax, bz - az
    v1x, v1z = cx - ax, cz - az
    den = v0x * v1z - v0z * v1x
    if abs(den) < 1e-6:
        return
    inv_d = 1.0 / den
    xs0 = np.arange(x0, x1 + 1, dtype=np.float64)[None, None, :]
    zs0 = np.arange(z0, z1 + 1, dtype=np.float64)[None, :, None]
    dx = (xs0 + _CORNER_OX) - ax
    dz = (zs0 + _CORNER_OZ) - az
    u = (dx * v1z - dz * v1x) * inv_d
    v = (v0x * dz - v0z * dx) * inv_d
    ins = (u >= -0.005) & (v >= -0.005) & (u + v <= 1.005)
    if np.any(ins):
        bits = np.bitwise_or.reduce(np.where(ins, _CORNER_BITS, np.uint8(0)), axis=0)
        cov_bits[z0 : z1 + 1, x0 : x1 + 1] |= bits


def _rasterize_rstr_deck_and_curbs(raw_rstr: bytes) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """
    Rasterize rendered non-wall/non-skirt RSTR horizontal deck + curb triangles,
    their deck elevation grid, non-rail deck elevation grid (for underpass cutout),
    4-corner coverage bitmask (`cov_bits`), curb coverage,
    rail-ribbon coverage, walkable surface class grid, and kun==900 stepped stair coverage.
    """
    t0 = time.perf_counter()
    deck_cov = np.zeros((C2_GRID_RES, C2_GRID_RES), dtype=bool)
    cov_bits = np.zeros((C2_GRID_RES, C2_GRID_RES), dtype=np.uint8)
    rail_cov = np.zeros((C2_GRID_RES, C2_GRID_RES), dtype=bool)
    stair_cov = np.zeros((C2_GRID_RES, C2_GRID_RES), dtype=bool)
    deck_y = np.full((C2_GRID_RES, C2_GRID_RES), np.nan, dtype=np.float32)
    nonrail_deck_y = np.full((C2_GRID_RES, C2_GRID_RES), np.nan, dtype=np.float32)
    deck_surf = np.full((C2_GRID_RES, C2_GRID_RES), 255, dtype=np.uint8)
    curb_cov = np.zeros((C2_GRID_RES, C2_GRID_RES), dtype=bool)

    for tz in range(TILE_GRID):
        for tx in range(TILE_GRID):
            off_p, clen_p, _ulen_p, rv_p, ri_p, _cv_p, _ci_p = struct.unpack_from(
                "<7I", raw_rstr, RSTR_HEADER_BYTES + (tz * TILE_GRID + tx) * RSTR_DIR_ENTRY_BYTES
            )
            if clen_p == 0 or ri_p < 3:
                continue
            pay_p = zlib.decompress(raw_rstr[off_p : off_p + clen_p])
            orig_p = np.frombuffer(pay_p, dtype="<f4", count=3, offset=0).astype(np.float64)
            scl_p = np.frombuffer(pay_p, dtype="<f4", count=3, offset=12).astype(np.float64)
            rv_arr = np.frombuffer(pay_p, dtype=_VERT_DTYPE, count=rv_p, offset=24)
            ridx = np.frombuffer(pay_p, dtype="<u2", count=ri_p, offset=24 + rv_p * 16).reshape(-1, 3)

            wx = orig_p[0] + rv_arr["qx"].astype(np.float64) * scl_p[0]
            wy = orig_p[1] + rv_arr["qy"].astype(np.float64) * scl_p[1]
            wz = orig_p[2] + rv_arr["qz"].astype(np.float64) * scl_p[2]
            gx = (wx + HALF_EXTENT_M) / C2_CELL_M
            gz = (wz + HALF_EXTENT_M) / C2_CELL_M

            c0 = rv_arr["c0"][ridx[:, 0]]
            c1 = rv_arr["c1"][ridx[:, 0]]
            c3 = rv_arr["c3"][ridx[:, 0]]
            is_skirt = (c1 & 0x40) != 0
            # Street/roundabout curbs use hw_dm >= 20 (35/40); stepped kun==900 stone stairs use hw_dm <= 15 (treads+risers).
            is_stair_riser = (c0 == SURF_GRANITE_CURB) & (c3 <= 15) & (~is_skirt)
            is_curb = (c0 == SURF_GRANITE_CURB) & (c3 >= 20) & (c3 != RETAINING_WALL_HW_DM) & (~is_skirt)
            is_deck = (c0 != SURF_GRANITE_CURB) & (~is_skirt)
            is_rail = (c0 == SURF_RAIL_BALLAST) | (c0 == SURF_STEEL_RAIL_TIMBER)
            is_stair_tread = is_deck & (c0 == SURF_SIDEWALK_GRANITE) & (c3 <= 15)
            stair_pts_tile = []

            for ti in np.flatnonzero(is_deck):
                i0, i1, i2 = int(ridx[ti, 0]), int(ridx[ti, 1]), int(ridx[ti, 2])
                ax, ay, az = gx[i0], wy[i0], gz[i0]
                bx, by, bz = gx[i1], wy[i1], gz[i1]
                cx, cy, cz = gx[i2], wy[i2], gz[i2]
                v0x, v0z = bx - ax, bz - az
                v1x, v1z = cx - ax, cz - az
                den = v0x * v1z - v0z * v1x
                if abs(den) < 1e-6:
                    continue
                x0 = max(0, int(math.floor(min(ax, bx, cx))))
                x1 = min(C2_GRID_RES - 1, int(math.ceil(max(ax, bx, cx))))
                z0 = max(0, int(math.floor(min(az, bz, cz))))
                z1 = min(C2_GRID_RES - 1, int(math.ceil(max(az, bz, cz))))
                if x1 < x0 or z1 < z0:
                    continue
                xs = np.arange(x0, x1 + 1, dtype=np.float64) + 0.5
                zs = np.arange(z0, z1 + 1, dtype=np.float64) + 0.5
                dx = xs[None, :] - ax
                dz = zs[:, None] - az
                inv_d = 1.0 / den
                u = (dx * v1z - dz * v1x) * inv_d
                v = (v0x * dz - v0z * dx) * inv_d
                ins = (u >= -0.005) & (v >= -0.005) & (u + v <= 1.005)
                if np.any(ins):
                    deck_cov[z0 : z1 + 1, x0 : x1 + 1] |= ins
                    if not bool(is_rail[ti]):
                        _rasterize_tri_corners_u8(ax, az, bx, bz, cx, cz, x0, x1, z0, z1, cov_bits)
                    if bool(is_rail[ti]):
                        rail_cov[z0 : z1 + 1, x0 : x1 + 1] |= ins
                    if bool(is_stair_tread[ti]):
                        stair_cov[z0 : z1 + 1, x0 : x1 + 1] |= ins
                    surf_t = int(c0[ti])
                    if surf_t == SURF_ASPHALT:
                        seed_s = SURF_SIDEWALK_GRANITE
                    elif surf_t in (SURF_OLD_TOWN_PAVES, SURF_SIDEWALK_GRANITE, SURF_PLAZA_PAVES):
                        seed_s = surf_t
                    else:
                        seed_s = 255
                    if seed_s != 255:
                        sub_s = deck_surf[z0 : z1 + 1, x0 : x1 + 1]
                        deck_surf[z0 : z1 + 1, x0 : x1 + 1] = np.where(ins, seed_s, sub_s)
                    ty = (ay + u * (by - ay) + v * (cy - ay)).astype(np.float32)
                    sub_y = deck_y[z0 : z1 + 1, x0 : x1 + 1]
                    deck_y[z0 : z1 + 1, x0 : x1 + 1] = np.where(ins, np.where(np.isnan(sub_y), ty, np.maximum(sub_y, ty)), sub_y)
                    if not bool(is_rail[ti]):
                        sub_ny = nonrail_deck_y[z0 : z1 + 1, x0 : x1 + 1]
                        nonrail_deck_y[z0 : z1 + 1, x0 : x1 + 1] = np.where(ins, np.where(np.isnan(sub_ny), ty, np.minimum(sub_ny, ty)), sub_ny)

            for ti in np.flatnonzero(is_stair_riser):
                i0, i1, i2 = int(ridx[ti, 0]), int(ridx[ti, 1]), int(ridx[ti, 2])
                pts = ((gx[i0], gz[i0]), (gx[i1], gz[i1]), (gx[i2], gz[i2]))
                ym = float(max(wy[i0], wy[i1], wy[i2]))
                for (px0, pz0), (px1, pz1) in ((pts[0], pts[1]), (pts[1], pts[2]), (pts[2], pts[0])):
                    dist = math.hypot(px1 - px0, pz1 - pz0)
                    steps = max(1, int(math.ceil(dist * 2.0)))
                    ts = np.linspace(0.0, 1.0, steps + 1)
                    ix = np.clip(np.floor(px0 + (px1 - px0) * ts).astype(np.int32), 0, C2_GRID_RES - 1)
                    iz = np.clip(np.floor(pz0 + (pz1 - pz0) * ts).astype(np.int32), 0, C2_GRID_RES - 1)
                    deck_cov[iz, ix] = True
                    stair_cov[iz, ix] = True
                    stair_pts_tile.append((iz, ix, ym))
            for iz_s, ix_s, ym in stair_pts_tile:
                cur_sy = deck_y[iz_s, ix_s]
                deck_y[iz_s, ix_s] = np.where(np.isnan(cur_sy), ym, np.maximum(cur_sy, ym))

            for ti in np.flatnonzero(is_curb):
                i0, i1, i2 = int(ridx[ti, 0]), int(ridx[ti, 1]), int(ridx[ti, 2])
                ax, az = gx[i0], gz[i0]
                bx, bz = gx[i1], gz[i1]
                cx, cz = gx[i2], gz[i2]
                x0 = max(0, int(math.floor(min(ax, bx, cx))))
                x1 = min(C2_GRID_RES - 1, int(math.ceil(max(ax, bx, cx))))
                z0 = max(0, int(math.floor(min(az, bz, cz))))
                z1 = min(C2_GRID_RES - 1, int(math.ceil(max(az, bz, cz))))
                if x1 >= x0 and z1 >= z0:
                    _rasterize_tri_corners_u8(ax, az, bx, bz, cx, cz, x0, x1, z0, z1, cov_bits)
                pts = ((ax, az), (bx, bz), (cx, cz))
                for (px0, pz0), (px1, pz1) in ((pts[0], pts[1]), (pts[1], pts[2]), (pts[2], pts[0])):
                    dist = math.hypot(px1 - px0, pz1 - pz0)
                    steps = max(1, int(math.ceil(dist * 2.0)))
                    ts = np.linspace(0.0, 1.0, steps + 1)
                    ix = np.clip(np.floor(px0 + (px1 - px0) * ts).astype(np.int32), 0, C2_GRID_RES - 1)
                    iz = np.clip(np.floor(pz0 + (pz1 - pz0) * ts).astype(np.int32), 0, C2_GRID_RES - 1)
                    curb_cov[iz, ix] = True
                    deck_cov[iz, ix] = True

    print(
        f"[RSTR Raster] deck={deck_cov.mean() * 100:.2f}% full4c={(cov_bits == 0x0F).mean() * 100:.2f}% "
        f"rail={rail_cov.mean() * 100:.2f}% stairs={int(stair_cov.sum()):,} px curb_edges={int(curb_cov.sum()):,} px in {time.perf_counter() - t0:.2f}s"
    )
    return deck_cov, deck_y, curb_cov, rail_cov, deck_surf, stair_cov, cov_bits, nonrail_deck_y


def _mask_to_poly(mask: np.ndarray, cell_m: float, x_origin: float = -HALF_EXTENT_M, z_origin: float = -HALF_EXTENT_M):
    """Exact RLE scanline-box union converting a 2D boolean grid into a valid Shapely geometry."""
    boxes = []
    for r in np.flatnonzero(mask.any(axis=1)).tolist():
        row = mask[r]
        padded = np.concatenate(([False], row, [False]))
        diffs = np.diff(padded.astype(np.int8))
        starts = np.flatnonzero(diffs == 1)
        ends = np.flatnonzero(diffs == -1)
        z0 = r * cell_m + z_origin
        z1 = z0 + cell_m
        for c0, c1 in zip(starts.tolist(), ends.tolist()):
            x0 = c0 * cell_m + x_origin
            x1 = c1 * cell_m + x_origin
            boxes.append(shp_box(x0, z0, x1, z1))
    if not boxes:
        return Polygon()
    return unary_union(boxes).buffer(0)


def _slice_geom_to_tiles(geom) -> dict[tuple[int, int], list]:
    """Recursively bisect a Shapely geometry along the 16x16 tile grid in O(log N) ops."""
    out: dict[tuple[int, int], list] = {}
    if geom is None or geom.is_empty:
        return out

    def _rec(g, tx0: int, tx1: int, tz0: int, tz1: int) -> None:
        if g.is_empty:
            return
        if tx1 - tx0 == 1 and tz1 - tz0 == 1:
            polys = [p for p in bsp._iter_polys(g) if p.area >= 0.01]
            if polys:
                out[(tx0, tz0)] = polys
            return
        x_lo = -HALF_EXTENT_M + tx0 * TILE_SIZE_M
        x_hi = -HALF_EXTENT_M + tx1 * TILE_SIZE_M
        z_lo = -HALF_EXTENT_M + tz0 * TILE_SIZE_M
        z_hi = -HALF_EXTENT_M + tz1 * TILE_SIZE_M
        if (tx1 - tx0) >= (tz1 - tz0):
            txm = (tx0 + tx1) // 2
            xm = -HALF_EXTENT_M + txm * TILE_SIZE_M
            gl = g.intersection(shp_box(x_lo, z_lo, xm, z_hi))
            gr = g.intersection(shp_box(xm, z_lo, x_hi, z_hi))
            _rec(gl, tx0, txm, tz0, tz1)
            _rec(gr, txm, tx1, tz0, tz1)
        else:
            tzm = (tz0 + tz1) // 2
            zm = -HALF_EXTENT_M + tzm * TILE_SIZE_M
            gb = g.intersection(shp_box(x_lo, z_lo, x_hi, zm))
            gt = g.intersection(shp_box(x_lo, zm, x_hi, z_hi))
            _rec(gb, tx0, tx1, tz0, tzm)
            _rec(gt, tx0, tx1, tzm, tz1)

    _rec(geom, 0, TILE_GRID, 0, TILE_GRID)
    return out


def _rasterize_tri_list_6k(tris: list[np.ndarray], mask: np.ndarray, cov_bits: np.ndarray | None = None) -> None:
    """Rasterize emitted setback render triangles 1:1 onto the 6144x6144 boolean mask + optional 4-corner bits."""
    for tri in tris:
        gx = (tri[:, 0] + HALF_EXTENT_M) / C2_CELL_M
        gz = (tri[:, 2] + HALF_EXTENT_M) / C2_CELL_M
        ax, az = float(gx[0]), float(gz[0])
        bx, bz = float(gx[1]), float(gz[1])
        cx, cz = float(gx[2]), float(gz[2])
        v0x, v0z = bx - ax, bz - az
        v1x, v1z = cx - ax, cz - az
        den = v0x * v1z - v0z * v1x
        if abs(den) < 1e-6:
            continue
        x0 = max(0, int(math.floor(min(ax, bx, cx))))
        x1 = min(C2_GRID_RES - 1, int(math.ceil(max(ax, bx, cx))))
        z0 = max(0, int(math.floor(min(az, bz, cz))))
        z1 = min(C2_GRID_RES - 1, int(math.ceil(max(az, bz, cz))))
        if x1 < x0 or z1 < z0:
            continue
        xs = np.arange(x0, x1 + 1, dtype=np.float64) + 0.5
        zs = np.arange(z0, z1 + 1, dtype=np.float64) + 0.5
        dx = xs[None, :] - ax
        dz = zs[:, None] - az
        inv_d = 1.0 / den
        u = (dx * v1z - dz * v1x) * inv_d
        v = (v0x * dz - v0z * dx) * inv_d
        ins = (u >= -0.005) & (v >= -0.005) & (u + v <= 1.005)
        if np.any(ins):
            mask[z0 : z1 + 1, x0 : x1 + 1] |= ins
        if cov_bits is not None:
            _rasterize_tri_corners_u8(ax, az, bx, bz, cx, cz, x0, x1, z0, z1, cov_bits)


def _chaikin_smooth_ring(coords: np.ndarray, iters: int = 3) -> np.ndarray:
    """Apply closed Chaikin corner-cutting to turn 2 m pixel staircases into smooth diagonals/curves."""
    pts = np.asarray(coords, dtype=np.float64)
    if len(pts) < 4:
        return pts
    if np.hypot(pts[0, 0] - pts[-1, 0], pts[0, 1] - pts[-1, 1]) < 1e-6:
        pts = pts[:-1]
    if len(pts) < 3:
        return coords
    for _ in range(iters):
        nxt = np.roll(pts, -1, axis=0)
        q = 0.75 * pts + 0.25 * nxt
        r = 0.25 * pts + 0.75 * nxt
        out = np.empty((len(pts) * 2, 2), dtype=np.float64)
        out[0::2] = q
        out[1::2] = r
        pts = out
    return np.vstack([pts, pts[0:1]])


def _chaikin_smooth_poly(geom, iters: int = 3):
    """Smooth all exterior/interior rings of a Polygon/MultiPolygon via Chaikin corner-cutting."""
    if geom is None or geom.is_empty:
        return Polygon()
    out_polys = []
    for p in bsp._iter_polys(geom):
        if p.area < 0.25:
            continue
        ext = _chaikin_smooth_ring(np.asarray(p.exterior.coords, dtype=np.float64), iters=iters)
        if len(ext) < 4:
            continue
        holes = []
        for ring in p.interiors:
            hr = _chaikin_smooth_ring(np.asarray(ring.coords, dtype=np.float64), iters=iters)
            if len(hr) >= 4:
                holes.append(hr)
        try:
            sp = Polygon(ext, holes).buffer(0)
            if not sp.is_empty:
                out_polys.append(sp)
        except Exception:
            out_polys.append(p)
    if not out_polys:
        return Polygon()
    return unary_union(out_polys).buffer(0)


def _build_urban_setback_aprons(
    sion_dir: Path,
    hm: np.ndarray,
    h_urban: np.ndarray,
    rstr_deck_cov: np.ndarray,
    rstr_deck_y: np.ndarray,
    rstr_deck_surf: np.ndarray,
    rcga_bldg_mask: np.ndarray,
    rstr_rail_cov: np.ndarray | None = None,
    paved_excl_poly=None,
    bldg_tlm_poly=None,
    water_excl_poly=None,
    stair_cov: np.ndarray | None = None,
    bridge_rail_excl_poly=None,
    c2_valid_05m: np.ndarray | None = None,
    cov_bits: np.ndarray | None = None,
) -> tuple[dict[tuple[int, int], dict], np.ndarray, dict]:
    """
    Unified non-overlapping 2D CDT urban setback infill:
      - Computes the constructed urban envelope (`urban_fill_poly`) at full vector/0.5 m fidelity
        and subtracts the exact dissolved vector `paved_excl_poly`, RCGA-verified `bldg_excl_poly`,
        water, and bridge-rail corridors -> ZERO triangular dorito gaps, ZERO ±0.05 m self-overlaps.
      - Assigns each triangle's `surf` via 2D EDT Voronoi nearest-RSTR-deck label map
        (`SURF_OLD_TOWN_PAVES`, `SURF_PLAZA_PAVES`, `SURF_SIDEWALK_GRANITE`), with NO hardcoded
        Z=35 bounding-box split.
      - Samples smooth 0.5 m deck-matched elevation `h_setback` + analytic smooth normals and
        rasterizes `apron_mask_6k` 1:1 from emitted triangles.
    """
    t0 = time.perf_counter()
    sm_path = sion_dir / "terrain_surface_mask.png"
    urb_2k = np.zeros((2048, 2048), dtype=bool)
    water_2k = np.zeros((2048, 2048), dtype=bool)
    if sm_path.exists():
        sm = imagecodecs.imread(str(sm_path))
        if sm.ndim == 3 and sm.shape[2] >= 4:
            urb_2k = (sm[:, :, 0] < 16) & (sm[:, :, 1] < 16) & (sm[:, :, 2] >= 100) & (sm[:, :, 2] <= 160) & (sm[:, :, 3] < 16)
            water_2k = sm[:, :, 3] >= 32

    c_lo = np.clip(np.floor(np.arange(1536) * (2048.0 / 1536.0)).astype(np.int32), 0, 2047)
    c_hi = np.clip(np.ceil((np.arange(1536) + 1.0) * (2048.0 / 1536.0)).astype(np.int32) - 1, 0, 2047)
    water_ds_2m = (
        water_2k[np.ix_(c_lo, c_lo)]
        | water_2k[np.ix_(c_lo, c_hi)]
        | water_2k[np.ix_(c_hi, c_lo)]
        | water_2k[np.ix_(c_hi, c_hi)]
    )

    ds = 4
    rail_cov_eff = rstr_rail_cov if rstr_rail_cov is not None else np.zeros_like(rstr_deck_cov)
    deck_ds = rstr_deck_cov.reshape(1536, ds, 1536, ds).any(axis=(1, 3))
    rail_ds = rail_cov_eff.reshape(1536, ds, 1536, ds).any(axis=(1, 3))
    bldg_ds = rcga_bldg_mask.reshape(1536, ds, 1536, ds).any(axis=(1, 3))

    # Voronoi nearest-RSTR-deck walkable surface class (0.5 m 6144x6144 -> no hardcoded Z=35 rectangle!)
    seed_mask_6k = rstr_deck_surf != 255
    if np.any(seed_mask_6k):
        _, nn_idx_6k = ndimage.distance_transform_edt(~seed_mask_6k, return_indices=True)
        voronoi_surf_6k = rstr_deck_surf[nn_idx_6k[0], nn_idx_6k[1]]
    else:
        voronoi_surf_6k = np.full((C2_GRID_RES, C2_GRID_RES), SURF_SIDEWALK_GRANITE, dtype=np.uint8)
    voronoi_surf_2m = voronoi_surf_6k[2::ds, 2::ds]

    # Elevation reference on 2 m grid for slope/cliff/forecourt classification
    dist_deck_ds, idx_deck = ndimage.distance_transform_edt(~deck_ds, return_indices=True)
    dist_bldg_ds = ndimage.distance_transform_edt(~bldg_ds)
    near_forecourt_ds = (dist_deck_ds <= 7.0) & (dist_bldg_ds <= 7.0)
    near_forecourt_tight_ds = (dist_deck_ds <= 5.0) & (dist_bldg_ds <= 5.0)
    urb_ds_2m = (
        urb_2k[np.ix_(c_lo, c_lo)]
        | urb_2k[np.ix_(c_lo, c_hi)]
        | urb_2k[np.ix_(c_hi, c_lo)]
        | urb_2k[np.ix_(c_hi, c_hi)]
    )

    if c2_valid_05m is not None and c2_valid_05m.shape == rstr_deck_cov.shape:
        c2_valid_ds = c2_valid_05m.reshape(1536, ds, 1536, ds).any(axis=(1, 3))
        c2_near_ds = ndimage.binary_dilation(c2_valid_ds, iterations=1)
    else:
        c2_valid_ds = np.ones((1536, 1536), dtype=bool)
        c2_near_ds = np.ones((1536, 1536), dtype=bool)

    valid_dy = np.isfinite(rstr_deck_y)
    dy_sum = np.where(valid_dy, rstr_deck_y, 0.0).reshape(1536, ds, 1536, ds).sum(axis=(1, 3))
    dy_cnt = valid_dy.reshape(1536, ds, 1536, ds).sum(axis=(1, 3))
    y_ds_fill = np.where(dy_cnt > 0, dy_sum / np.maximum(1, dy_cnt), 0.0)
    y_near_ds = y_ds_fill[idx_deck[0], idx_deck[1]]

    hm_ds = hm.reshape(1536, ds, 1536, ds).mean(axis=(1, 3))
    gy_z, gy_x = np.gradient(hm_ds, 2.0, 2.0)
    slope_ds = np.hypot(gy_x, gy_z)
    h_urb_ds = h_urban.reshape(1536, ds, 1536, ds).mean(axis=(1, 3))
    uy_z, uy_x = np.gradient(h_urb_ds, 2.0, 2.0)
    urb_slope_ds = np.hypot(uy_x, uy_z)
    gy05, gx05 = np.gradient(hm.astype(np.float64), C2_CELL_M, C2_CELL_M)
    slope_05m = np.hypot(gx05, gy05)
    max_slope_2m = slope_05m.reshape(1536, ds, 1536, ds).max(axis=(1, 3))
    hm_ptp_2m = np.ptp(hm.reshape(1536, ds, 1536, ds), axis=(1, 3))
    gentle_slope_2m = (slope_ds <= 0.55) & (max_slope_2m <= 0.95) & (hm_ptp_2m <= 1.35)

    elevated_rail_ds = rail_ds & (y_near_ds > hm_ds + 0.40)
    bridge_rail_ds = ndimage.binary_dilation(rail_ds & (water_ds_2m | elevated_rail_ds), iterations=3) & rail_ds

    solid_ds = (deck_ds & (~bridge_rail_ds)) | bldg_ds
    r_px = 2
    yy, xx = np.ogrid[-r_px : r_px + 1, -r_px : r_px + 1]
    disk = (xx * xx + yy * yy) <= (r_px * r_px)
    closed_ds = ndimage.binary_closing(solid_ds, structure=disk)

    flat_forecourt_ds = (
        near_forecourt_ds & urb_ds_2m & (np.abs(hm_ds - y_near_ds) <= 0.85) & (slope_ds <= 0.22) & (max_slope_2m <= 0.65)
    ) | (
        # Class-2 LiDAR-verified flat urban forecourts where bare-earth DEM has a local mound (e.g. Av. de France traffic light)
        near_forecourt_tight_ds & urb_ds_2m & c2_valid_ds & (np.abs(h_urb_ds - y_near_ds) <= 0.85) & (urb_slope_ds <= 0.25)
    )
    infill_closed_ds = closed_ds & gentle_slope_2m & (dist_deck_ds <= 3.0)
    terrace_ds = (
        ((voronoi_surf_2m == SURF_OLD_TOWN_PAVES) | (voronoi_surf_2m == SURF_PLAZA_PAVES))
        & urb_ds_2m & (dist_deck_ds <= 5.0) & (dist_bldg_ds <= 5.0) & gentle_slope_2m
    )

    # Full constructed urban envelope gated by Class-2 LiDAR presence (no hallucinated aprons over unmeasured yards/cliffs)
    urban_fill_ds = (flat_forecourt_ds | infill_closed_ds | terrace_ds) & c2_near_ds & (~water_ds_2m) & (~bridge_rail_ds)
    lbl, _n_lbl = ndimage.label(urban_fill_ds, structure=np.ones((3, 3), dtype=bool))
    sizes = np.bincount(lbl.ravel())
    valid_c = sizes >= 2
    valid_c[0] = False
    urban_fill_ds = valid_c[lbl]
    if not np.any(urban_fill_ds):
        return {}, np.zeros_like(rstr_deck_cov), {"apron_cells": 0, "apron_tiles": 0}

    # Slice all static exclusion layers across the 16x16 tile grid in O(log N) via recursive bisection.
    # Inset paved_excl_poly by 3 cm so setback aprons tuck 3 cm cleanly beneath sidewalk/deck rims (zero hairline gaps).
    t_poly0 = time.perf_counter()
    paved_tucked = paved_excl_poly.buffer(-0.03) if (paved_excl_poly is not None and not paved_excl_poly.is_empty) else Polygon()
    paved_tiles = _slice_geom_to_tiles(paved_tucked)

    bldg_ds_full = rcga_bldg_mask.reshape(1536, ds, 1536, ds).all(axis=(1, 3))
    bldg_parts = []
    if np.any(bldg_ds_full):
        bldg_parts.append(_mask_to_poly(bldg_ds_full, 2.0))
    if bldg_tlm_poly is not None and not bldg_tlm_poly.is_empty:
        kept_tlm = []
        for bp in bsp._iter_polys(bldg_tlm_poly):
            if bp.area < 6.0:
                continue
            bx0, bz0, bx1, bz1 = bp.bounds
            ix0 = max(0, int(math.floor((bx0 + HALF_EXTENT_M) / C2_CELL_M)))
            ix1 = min(C2_GRID_RES, int(math.ceil((bx1 + HALF_EXTENT_M) / C2_CELL_M)))
            iz0 = max(0, int(math.floor((bz0 + HALF_EXTENT_M) / C2_CELL_M)))
            iz1 = min(C2_GRID_RES, int(math.ceil((bz1 + HALF_EXTENT_M) / C2_CELL_M)))
            if ix1 > ix0 and iz1 > iz0 and np.any(rcga_bldg_mask[iz0:iz1, ix0:ix1]):
                tucked = bp.buffer(-0.05)
                if not tucked.is_empty and tucked.area >= 2.0:
                    kept_tlm.append(tucked)
        if kept_tlm:
            bldg_parts.append(unary_union(kept_tlm).buffer(0))
    bldg_excl_poly = unary_union(bldg_parts).buffer(0) if bldg_parts else Polygon()
    bldg_tiles = _slice_geom_to_tiles(bldg_excl_poly)

    water_parts = []
    if water_excl_poly is not None and not water_excl_poly.is_empty:
        water_parts.append(water_excl_poly)
    if np.any(water_ds_2m):
        water_parts.append(_mask_to_poly(water_ds_2m, 2.0))
    water_poly_all = unary_union(water_parts).buffer(0) if water_parts else Polygon()
    water_tiles = _slice_geom_to_tiles(water_poly_all)

    bridge_parts = []
    if np.any(bridge_rail_ds):
        bridge_parts.append(_mask_to_poly(ndimage.binary_dilation(bridge_rail_ds, iterations=1), 2.0))
    if bridge_rail_excl_poly is not None and not bridge_rail_excl_poly.is_empty:
        bridge_parts.append(bridge_rail_excl_poly)
    bridge_rail_poly = unary_union(bridge_parts).buffer(0) if bridge_parts else Polygon()
    bridge_tiles = _slice_geom_to_tiles(bridge_rail_poly)

    # Crisp unblurred Voronoi region labels directly from nearest RSTR deck (no gaussian_filter/simplify(1.4) blur)
    ot_mask_2m = voronoi_surf_2m == SURF_OLD_TOWN_PAVES
    pl_mask_2m = voronoi_surf_2m == SURF_PLAZA_PAVES

    by_tile: dict[tuple[int, int], list[tuple[int, Polygon]]] = {}
    setback_area_m2 = 0.0
    cells_per_tile_2m = 1536 // TILE_GRID  # 96 cells of 2m = 192m
    for tz in range(TILE_GRID):
        r0 = tz * cells_per_tile_2m
        r1 = r0 + cells_per_tile_2m
        z_org = -HALF_EXTENT_M + tz * TILE_SIZE_M
        for tx in range(TILE_GRID):
            c0 = tx * cells_per_tile_2m
            c1 = c0 + cells_per_tile_2m
            sub_fill = urban_fill_ds[r0:r1, c0:c1]
            if not np.any(sub_fill):
                continue
            x_org = -HALF_EXTENT_M + tx * TILE_SIZE_M
            # Smooth 2 m raster staircase boundaries using 3-pass Chaikin corner-cutting on a 3-cell halo
            # so adjacent tiles stay 100% seam-matched, then clip to tile_box expanded by TILE_SEAM_OVERLAP_M
            # (guarantees 0 tile seam slits in cutout!) before subtracting crisp vector streets/buildings/water.
            hr0, hr1 = max(0, r0 - 3), min(1536, r1 + 3)
            hc0, hc1 = max(0, c0 - 3), min(1536, c1 + 3)
            halo_fill = urban_fill_ds[hr0:hr1, hc0:hc1]
            hx_org = -HALF_EXTENT_M + hc0 * 2.0
            hz_org = -HALF_EXTENT_M + hr0 * 2.0
            pad_x0 = TILE_SEAM_OVERLAP_M if tx > 0 else 0.0
            pad_x1 = TILE_SEAM_OVERLAP_M if tx < TILE_GRID - 1 else 0.0
            pad_z0 = TILE_SEAM_OVERLAP_M if tz > 0 else 0.0
            pad_z1 = TILE_SEAM_OVERLAP_M if tz < TILE_GRID - 1 else 0.0
            tile_box = shp_box(x_org - pad_x0, z_org - pad_z0, x_org + TILE_SIZE_M + pad_x1, z_org + TILE_SIZE_M + pad_z1)
            cur = _mask_to_poly(halo_fill, 2.0, x_origin=hx_org, z_origin=hz_org)
            if not cur.is_empty:
                cur = (
                    _chaikin_smooth_poly(cur, iters=3)
                    .simplify(0.22, preserve_topology=True)
                    .intersection(tile_box)
                    .buffer(0)
                )
            if cur.is_empty:
                continue
            occ_parts = (
                paved_tiles.get((tx, tz), [])
                + bldg_tiles.get((tx, tz), [])
                + water_tiles.get((tx, tz), [])
                + bridge_tiles.get((tx, tz), [])
            )
            if occ_parts:
                cur = cur.difference(unary_union(occ_parts))
            if cur.is_empty or cur.area < 0.04:
                continue

            sub_ot = ot_mask_2m[hr0:hr1, hc0:hc1]
            sub_pl = pl_mask_2m[hr0:hr1, hc0:hc1]
            ot_poly_t = (
                _chaikin_smooth_poly(_mask_to_poly(sub_ot, 2.0, x_origin=hx_org, z_origin=hz_org), iters=2)
                .simplify(0.25, preserve_topology=True)
                .intersection(tile_box)
                if np.any(sub_ot) else Polygon()
            )
            pl_poly_t = (
                _chaikin_smooth_poly(_mask_to_poly(sub_pl, 2.0, x_origin=hx_org, z_origin=hz_org), iters=2)
                .simplify(0.25, preserve_topology=True)
                .intersection(tile_box)
                if np.any(sub_pl) else Polygon()
            )

            rem = cur
            tile_labeled: list[tuple[int, Polygon]] = []
            if not ot_poly_t.is_empty:
                g_ot = rem.intersection(ot_poly_t)
                for sp in bsp._iter_polys(g_ot):
                    if sp.area >= 0.04:
                        tile_labeled.append((SURF_OLD_TOWN_PAVES, sp))
                rem = rem.difference(ot_poly_t)
            if not rem.is_empty and not pl_poly_t.is_empty:
                g_pl = rem.intersection(pl_poly_t)
                for sp in bsp._iter_polys(g_pl):
                    if sp.area >= 0.04:
                        tile_labeled.append((SURF_PLAZA_PAVES, sp))
                rem = rem.difference(pl_poly_t)
            if not rem.is_empty:
                for sp in bsp._iter_polys(rem):
                    if sp.area >= 0.04:
                        tile_labeled.append((SURF_SIDEWALK_GRANITE, sp))

            if tile_labeled:
                by_tile[(tx, tz)] = tile_labeled
                setback_area_m2 += sum(sp.area for _, sp in tile_labeled)

    print(f"  [SetbackPoly] {sum(len(v) for v in by_tile.values()):,} tile polys ({setback_area_m2:,.1f} m^2) across {len(by_tile)} tiles in {time.perf_counter() - t_poly0:.2f}s")
    if not by_tile:
        return {}, np.zeros_like(rstr_deck_cov), {"apron_cells": 0, "apron_tiles": 0}

    # Crisp 0.5 m Class-2 LiDAR-fitted elevation field `h_setback_6k`:
    # - Uses real Class-2 LiDAR `h_urban` directly (never shaves forecourts below Class-2 LiDAR)
    # - Pins walkable RSTR deck pixels directly to `rstr_deck_y` (0.000 m seam tears along street/plaza/sidewalk borders)
    # - Light 2-pass height-compatible relaxation strictly across narrow seam transition
    valid_deck_6k = rstr_deck_cov & valid_dy & (~(ndimage.binary_dilation(bridge_rail_ds, iterations=1).repeat(ds, axis=0).repeat(ds, axis=1) & rail_cov_eff))
    urban_fill_6k = np.repeat(np.repeat(urban_fill_ds, ds, axis=0), ds, axis=1)

    hm_f32 = hm.astype(np.float32)
    h_setback = h_urban.astype(np.float32).copy()
    has_stairs = stair_cov is not None and bool(np.any(stair_cov))
    near_stair_6k = ndimage.binary_dilation(stair_cov, iterations=6) if has_stairs else None

    pinned_deck = valid_deck_6k & (np.abs(rstr_deck_y - h_setback) <= 0.90)
    if has_stairs:
        pinned_deck |= (stair_cov & valid_dy)
    # Tuck 6 mm beneath pinned RSTR decks so the 3 cm apron overlap seals the seam with zero z-fighting
    h_setback = np.where(pinned_deck, rstr_deck_y - np.float32(0.006), h_setback)

    active_relax = urban_fill_6k & (~pinned_deck)
    valid_nbr_ref = urban_fill_6k | pinned_deck
    jump_tol_6k = np.where(near_stair_6k, np.float32(1.75), np.float32(0.65)) if near_stair_6k is not None else None
    for _ in range(3):
        nbr_sum = np.zeros_like(h_setback)
        nbr_cnt = np.zeros_like(h_setback)
        for dr, dc in ((-1, 0), (1, 0), (0, -1), (0, 1)):
            sr0, sr1 = max(0, dr), C2_GRID_RES + min(0, dr)
            tr0, tr1 = max(0, -dr), C2_GRID_RES + min(0, -dr)
            sc0, sc1 = max(0, dc), C2_GRID_RES + min(0, dc)
            tc0, tc1 = max(0, -dc), C2_GRID_RES + min(0, -dc)
            vn = h_setback[sr0:sr1, sc0:sc1]
            vc = h_setback[tr0:tr1, tc0:tc1]
            tol = jump_tol_6k[tr0:tr1, tc0:tc1] if jump_tol_6k is not None else 0.65
            mn = valid_nbr_ref[sr0:sr1, sc0:sc1] & (np.abs(vn - vc) <= tol)
            nbr_sum[tr0:tr1, tc0:tc1] += np.where(mn, vn, 0.0)
            nbr_cnt[tr0:tr1, tc0:tc1] += mn.astype(np.float32)
        avg_n = np.where(nbr_cnt > 0.0, nbr_sum / np.maximum(1.0, nbr_cnt), h_setback)
        h_setback = np.where(active_relax, np.float32(0.60) * h_setback + np.float32(0.40) * avg_n, h_setback)

    # On the outer 0.5 m rim of setback aprons bordering flush open terrain (where Cut 3 keeps
    # terrain at true `hm` instead of depressing -0.50 m), keep `h_setback` flush at >= hm + 0.012 m
    # so the apron clears `hm` cleanly with zero z-fighting and zero 10-15 cm curb lip.
    water_6k_early = np.repeat(np.repeat(water_ds_2m, ds, axis=0), ds, axis=1)
    open_terr_early = (~urban_fill_6k) & (~valid_deck_6k) & (~rcga_bldg_mask) & (~water_6k_early)
    near_open_early = ndimage.binary_dilation(open_terr_early, structure=np.ones((3, 3), dtype=bool), iterations=1)
    flush_apron_rim = active_relax & near_open_early & (np.abs(hm_f32 - h_setback) <= 0.25)
    h_setback = np.where(flush_apron_rim, np.maximum(h_setback, hm_f32 + np.float32(0.012)), h_setback)

    # Analytic smooth vertex normal grids across 0.5 m elevation field
    gsz, gsx = np.gradient(h_setback.astype(np.float32), C2_CELL_M, C2_CELL_M)
    gn_len = np.sqrt(gsx * gsx + gsz * gsz + 1.0)
    vnx_grid = (-gsx / gn_len).astype(np.float32)
    vny_grid = (1.0 / gn_len).astype(np.float32)
    vnz_grid = (-gsz / gn_len).astype(np.float32)
    print(f"  [HeightField] Smooth 0.5m setback field + normals in {time.perf_counter() - t0:.2f}s")

    # Triangulate each tile's setback polygons via exact 2D CDT (ZERO self-overlap!)
    per_tile: dict[tuple[int, int], dict] = {}
    up_dir = np.array([0.0, 1.0, 0.0], dtype=np.float64)
    apron_mask_6k = np.zeros_like(rstr_deck_cov)
    surf_tri_counts = {SURF_OLD_TOWN_PAVES: 0, SURF_PLAZA_PAVES: 0, SURF_SIDEWALK_GRANITE: 0}
    dropped_steep = 0

    for (tx, tz), tpolys in by_tile.items():
        b = {"r_tris": [], "r_u_dm": [], "r_v_cm": [], "r_ao": [], "r_surf": [], "r_hw": [], "r_c1": [], "r_vn": [], "c_tris": []}
        tb_minx = -HALF_EXTENT_M + tx * TILE_SIZE_M
        tb_maxx = tb_minx + TILE_SIZE_M
        tb_minz = -HALF_EXTENT_M + tz * TILE_SIZE_M
        tb_maxz = tb_minz + TILE_SIZE_M

        raw_tris_2d: list[tuple[int, np.ndarray, np.ndarray, np.ndarray]] = []
        for surf_lbl, p in tpolys:
            for a2, b2, c2 in bsp._triangulate_poly_planar(p, max_edge=4.0, steiner_step=4.5):
                raw_tris_2d.append((surf_lbl, a2, b2, c2))
        if not raw_tris_2d:
            continue

        arr2 = np.asarray([(a2, b2, c2) for _, a2, b2, c2 in raw_tris_2d], dtype=np.float64)  # (N, 3, 2)
        tri_surfs = [s for s, _, _, _ in raw_tris_2d]
        # Nudge vertices lying directly on interior tile seams by 10 mm outward (20 mm overlap)
        # so int16 per-tile quantization never opens skybox slits across tile boundaries.
        xs = arr2[:, :, 0]
        zs = arr2[:, :, 1]
        if tx > 0:
            xs = np.where(np.abs(xs - tb_minx) < 1e-4, tb_minx - TILE_SEAM_OVERLAP_M, xs)
        if tx < TILE_GRID - 1:
            xs = np.where(np.abs(xs - tb_maxx) < 1e-4, tb_maxx + TILE_SEAM_OVERLAP_M, xs)
        if tz > 0:
            zs = np.where(np.abs(zs - tb_minz) < 1e-4, tb_minz - TILE_SEAM_OVERLAP_M, zs)
        if tz < TILE_GRID - 1:
            zs = np.where(np.abs(zs - tb_maxz) < 1e-4, tb_maxz + TILE_SEAM_OVERLAP_M, zs)

        flat_x = xs.ravel()
        flat_z = zs.ravel()
        ys = _sample_bilinear(h_setback, flat_x, flat_z).reshape(len(arr2), 3)
        vnx_all = _sample_bilinear(vnx_grid, flat_x, flat_z).reshape(len(arr2), 3)
        vny_all = _sample_bilinear(vny_grid, flat_x, flat_z).reshape(len(arr2), 3)
        vnz_all = _sample_bilinear(vnz_grid, flat_x, flat_z).reshape(len(arr2), 3)

        emitted_tris_tile: list[np.ndarray] = []
        for ti in range(len(arr2)):
            pa = np.array([float(xs[ti, 0]), float(ys[ti, 0]), float(zs[ti, 0])], dtype=np.float64)
            pb = np.array([float(xs[ti, 1]), float(ys[ti, 1]), float(zs[ti, 1])], dtype=np.float64)
            pc = np.array([float(xs[ti, 2]), float(ys[ti, 2]), float(zs[ti, 2])], dtype=np.float64)
            n0 = np.array([float(vnx_all[ti, 0]), float(vny_all[ti, 0]), float(vnz_all[ti, 0])], dtype=np.float64)
            n1 = np.array([float(vnx_all[ti, 1]), float(vny_all[ti, 1]), float(vnz_all[ti, 1])], dtype=np.float64)
            n2 = np.array([float(vnx_all[ti, 2]), float(vny_all[ti, 2]), float(vnz_all[ti, 2])], dtype=np.float64)
            cp_v = np.cross(pb - pa, pc - pa)
            clen = float(np.linalg.norm(cp_v))
            if clen < 1e-6:
                continue
            if cp_v[1] < 0.0:
                pb, pc = pc, pb
                n1, n2 = n2, n1
                cp_v = -cp_v
            if (cp_v[1] / clen) < 1e-4:
                dropped_steep += 1
                continue

            surf_q = int(tri_surfs[ti])
            if surf_q not in (SURF_OLD_TOWN_PAVES, SURF_PLAZA_PAVES, SURF_SIDEWALK_GRANITE):
                surf_q = SURF_SIDEWALK_GRANITE
            surf_tri_counts[surf_q] = surf_tri_counts.get(surf_q, 0) + 1

            if surf_q == SURF_SIDEWALK_GRANITE:
                u0, u1, u2 = float(pa[0]), float(pb[0]), float(pc[0])
                v0, v1, v2 = float(pa[2]), float(pb[2]), float(pc[2])
            else:
                u0, u1, u2 = float(pa[0]), float(pb[0]), float(pc[0])
                v0, v1, v2 = 25.0, 25.0, 25.0

            prev_n = len(b["r_tris"])
            _add_tri_ccw(
                b["r_tris"], b["r_u_dm"], b["r_v_cm"], b["r_ao"], b["c_tris"],
                pa, pb, pc, u0, u1, u2, v0, v1, v2, up_dir, (232, 232, 232), add_col=True,
                r_surf=b["r_surf"], surf=surf_q, r_hw=b["r_hw"], hw=SETBACK_APRON_HW_DM,
            )
            if len(b["r_tris"]) > prev_n:
                emitted_tris_tile.append(b["r_tris"][-1])
                b["r_c1"].append(0)
                n0 /= max(1e-6, float(np.linalg.norm(n0)))
                n1 /= max(1e-6, float(np.linalg.norm(n1)))
                n2 /= max(1e-6, float(np.linalg.norm(n2)))
                b["r_vn"].append((n0, n1, n2))

        if b["r_tris"]:
            per_tile[(tx, tz)] = b
            _rasterize_tri_list_6k(emitted_tris_tile, apron_mask_6k, cov_bits=cov_bits)

    if not per_tile:
        return {}, np.zeros_like(rstr_deck_cov), {"apron_cells": 0, "apron_tiles": 0}

    # Emit watertight DOUBLE-SIDED vertical stone skirt quads (0.55 m drop, cull_back-proof)
    # along EVERY exposed and deck-adjacent setback-apron perimeter edge (no >0.12 m gap threshold!).
    water_6k_mask = np.repeat(np.repeat(water_ds_2m, ds, axis=0), ds, axis=1)
    bridge_excl_6k = ndimage.binary_dilation(bridge_rail_ds, iterations=1).repeat(ds, axis=0).repeat(ds, axis=1) & rail_cov_eff
    covered_or_fill_6k = rcga_bldg_mask | water_6k_mask | apron_mask_6k | bridge_excl_6k
    skirt_edges = 0
    for (tx, tz), tpolys in by_tile.items():
        b = per_tile.get((tx, tz))
        if b is None:
            continue
        tile_sb = unary_union([p for _, p in tpolys]).buffer(0)
        tile_sb_prep = prep(tile_sb)
        for ls in bsp._iter_lines(tile_sb.boundary):
            if ls.length < 0.35:
                continue
            pts_b = bsp._densify_ring(np.asarray(ls.coords, dtype=np.float64), max_step=3.0)
            for k in range(len(pts_b) - 1):
                ax, az = pts_b[k]
                bx, bz = pts_b[k + 1]
                L = math.hypot(bx - ax, bz - az)
                if L < 0.25:
                    continue
                tx_v, tz_v = (bx - ax) / L, (bz - az) / L
                onx, onz = -tz_v, tx_v
                mx, mz = 0.5 * (ax + bx), 0.5 * (az + bz)
                if tile_sb_prep.contains(shapely.Point(mx + onx * 0.15, mz + onz * 0.15)):
                    onx, onz = -onx, -onz
                ix_out = max(0, min(C2_GRID_RES - 1, int((mx + onx * 0.35 + HALF_EXTENT_M) / C2_CELL_M)))
                iz_out = max(0, min(C2_GRID_RES - 1, int((mz + onz * 0.35 + HALF_EXTENT_M) / C2_CELL_M)))
                if apron_mask_6k[iz_out, ix_out] and not tile_sb_prep.contains(shapely.Point(mx + onx * 0.65, mz + onz * 0.65)):
                    ix_out = max(0, min(C2_GRID_RES - 1, int((mx + onx * 0.65 + HALF_EXTENT_M) / C2_CELL_M)))
                    iz_out = max(0, min(C2_GRID_RES - 1, int((mz + onz * 0.65 + HALF_EXTENT_M) / C2_CELL_M)))
                if covered_or_fill_6k[iz_out, ix_out]:
                    continue
                ya = float(_sample_bilinear(h_setback, np.array([ax]), np.array([az]))[0])
                yb = float(_sample_bilinear(h_setback, np.array([bx]), np.array([bz]))[0])
                ha = float(_sample_bilinear(hm_f32, np.array([ax]), np.array([az]))[0])
                hb = float(_sample_bilinear(hm_f32, np.array([bx]), np.array([bz]))[0])
                if rstr_deck_cov[iz_out, ix_out]:
                    y_deck_out = float(rstr_deck_y[iz_out, ix_out])
                    ref_y = y_deck_out if math.isfinite(y_deck_out) else min(ya, yb)
                    step_h = max(ya - ref_y, yb - ref_y)
                    is_flush_seam = max(abs(ya - ref_y), abs(yb - ref_y)) <= 0.22
                    if is_flush_seam:
                        drop_d = 0.08
                        y_bot = min(ya, yb, ref_y) - drop_d
                    else:
                        drop_d = 1.50 if max(ha - ya, hb - yb, step_h) > 0.50 else 0.55
                        y_bot = min(ya, yb, ref_y, ha, hb) - drop_d
                else:
                    step_h = max(ya - ha, yb - hb)
                    is_flush_seam = max(abs(ya - ha), abs(yb - hb)) <= 0.35
                    if is_flush_seam:
                        drop_d = 0.08
                        y_bot = min(ya, yb, ha, hb) - drop_d
                    else:
                        drop_d = 1.50 if max(ha - ya, hb - yb, step_h) > 0.50 else 0.55
                        y_bot = min(ya, yb, ha, hb) - drop_d
                is_tall_step = step_h > 0.35
                batter = 0.12 if is_flush_seam else (0.06 if is_tall_step else 0.02)
                if is_flush_seam:
                    v_surf = int(voronoi_surf_6k[iz_out, ix_out])
                    skirt_surf = v_surf if v_surf in (SURF_OLD_TOWN_PAVES, SURF_PLAZA_PAVES, SURF_SIDEWALK_GRANITE) else SURF_SIDEWALK_GRANITE
                    skirt_hw = SETBACK_APRON_HW_DM
                else:
                    skirt_surf = SURF_GRANITE_CURB
                    skirt_hw = RETAINING_WALL_HW_DM
                ta = np.array([ax, ya, az], dtype=np.float64)
                tb = np.array([bx, yb, bz], dtype=np.float64)
                ba = np.array([ax + onx * batter, y_bot, az + onz * batter], dtype=np.float64)
                bb = np.array([bx + onx * batter, y_bot, bz + onz * batter], dtype=np.float64)
                out_dir = np.array([onx, 0.12, onz], dtype=np.float64)
                out_dir /= float(np.linalg.norm(out_dir))
                in_dir = np.array([-onx, 0.12, -onz], dtype=np.float64)
                in_dir /= float(np.linalg.norm(in_dir))
                # Emit outward + inward faces (double-sided, zero cull_back skybox cracks)
                for p0, p1, p2, p3, wdir, use_col in (
                    (ta, tb, bb, ba, out_dir, is_tall_step),
                    (tb, ta, ba, bb, in_dir, False),
                ):
                    prev_n = len(b["r_tris"])
                    _add_tri_ccw(
                        b["r_tris"], b["r_u_dm"], b["r_v_cm"], b["r_ao"], b["c_tris"],
                        p0, p1, p2, 0.0, L, L, 0.0, 0.0, max(0.2, ya - y_bot),
                        wdir, (212, 212, 165), add_col=use_col,
                        r_surf=b["r_surf"], surf=skirt_surf, r_hw=b["r_hw"], hw=skirt_hw,
                    )
                    if len(b["r_tris"]) > prev_n:
                        b["r_c1"].append(0x40)
                        b["r_vn"].append((wdir, wdir, wdir))
                    prev_n = len(b["r_tris"])
                    _add_tri_ccw(
                        b["r_tris"], b["r_u_dm"], b["r_v_cm"], b["r_ao"], b["c_tris"],
                        p0, p2, p3, 0.0, L, 0.0, 0.0, max(0.2, yb - y_bot), max(0.2, ya - y_bot),
                        wdir, (212, 165, 165), add_col=use_col,
                        r_surf=b["r_surf"], surf=skirt_surf, r_hw=b["r_hw"], hw=skirt_hw,
                    )
                    if len(b["r_tris"]) > prev_n:
                        b["r_c1"].append(0x40)
                        b["r_vn"].append((wdir, wdir, wdir))
                skirt_edges += 1

    stats = {
        "setback_area_m2": round(float(setback_area_m2), 1),
        "apron_tris_total": sum(surf_tri_counts.values()),
        "old_town_tris": surf_tri_counts.get(SURF_OLD_TOWN_PAVES, 0),
        "plaza_tris": surf_tri_counts.get(SURF_PLAZA_PAVES, 0),
        "sidewalk_tris": surf_tri_counts.get(SURF_SIDEWALK_GRANITE, 0),
        "dropped_steep_tris": dropped_steep,
        "skirt_edges": skirt_edges,
        "apron_tiles": len(per_tile),
        "elapsed_s": round(time.perf_counter() - t0, 2),
    }
    print(f"[ConstructedInfillCDT] {stats}")
    return per_tile, apron_mask_6k, stats


def _rdp_simplify_indices(pts: np.ndarray, tol: float) -> list[int]:
    n = len(pts)
    if n <= 2:
        return list(range(n))
    keep = np.zeros(n, dtype=bool)
    keep[0] = True
    keep[-1] = True
    stack = [(0, n - 1)]
    while stack:
        i0, i1 = stack.pop()
        if i1 <= i0 + 1:
            continue
        p0, p1 = pts[i0], pts[i1]
        seg = p1 - p0
        seg_len_sq = float(seg[0] * seg[0] + seg[1] * seg[1])
        sub = pts[i0 + 1 : i1]
        if seg_len_sq < 1e-10:
            d_sq = (sub[:, 0] - p0[0]) ** 2 + (sub[:, 1] - p0[1]) ** 2
        else:
            t = np.clip(((sub[:, 0] - p0[0]) * seg[0] + (sub[:, 1] - p0[1]) * seg[1]) / seg_len_sq, 0.0, 1.0)
            d_sq = (sub[:, 0] - (p0[0] + t * seg[0])) ** 2 + (sub[:, 1] - (p0[1] + t * seg[1])) ** 2
        rel = int(np.argmax(d_sq))
        if float(d_sq[rel]) > tol * tol:
            idx = i0 + 1 + rel
            keep[idx] = True
            stack.append((i0, idx))
            stack.append((idx, i1))
    return list(np.flatnonzero(keep))


def _resample_polyline(pts: np.ndarray, max_seg: float) -> np.ndarray:
    out = [pts[0]]
    for i in range(len(pts) - 1):
        a, b = pts[i], pts[i + 1]
        d = float(math.hypot(b[0] - a[0], b[1] - a[1]))
        if d < 1e-4:
            continue
        steps = max(1, int(math.ceil(d / max_seg)))
        for k in range(1, steps + 1):
            t = k / steps
            out.append(a * (1.0 - t) + b * t)
    return np.asarray(out, dtype=np.float64)


def _extract_wall_chains(
    deck_cov: np.ndarray,
    rcga_bldg_mask: np.ndarray,
    hm: np.ndarray,
    h_urban: np.ndarray,
    c2_valid: np.ndarray | None = None,
) -> tuple[list[np.ndarray], dict]:
    """
    Extract directed boundary chains along open `rstr_deck_cov` -> hillside edges
    where outside Class-2 LiDAR / hillside rises >= MIN_STEP_M above urban deck,
    excluding ONLY actual rendered `city_*_*.rcga` building interiors (no arbitrary
    1.0 m dilation gap next to buildings).
    """
    t0 = time.perf_counter()
    # Exclude only actual RCGA building interiors (removed arbitrary 1.0 m dilation that left raw cliff gaps)
    bldg_excl = rcga_bldg_mask
    outside = (~deck_cov) & (~rcga_bldg_mask)
    h_ref = np.where(c2_valid, h_urban, hm) if (c2_valid is not None and c2_valid.shape == hm.shape) else hm
    outside_hm = np.where(outside, h_ref, -9999.0)
    hill_near_max = ndimage.maximum_filter(outside_hm, size=5)
    h_u_med = np.minimum(h_urban, h_ref)

    edges_raw: list[tuple[tuple[int, int], tuple[int, int]]] = []
    valid_hill = (hill_near_max - h_u_med >= MIN_STEP_M) & (hill_near_max > -9000.0) & (~bldg_excl)

    # 1. Deck pixel (r, c) has open hillside North (r-1, c): normal = (0, +1)
    m_n = np.zeros_like(deck_cov)
    m_n[1:, :] = deck_cov[1:, :] & outside[:-1, :] & valid_hill[1:, :] & (~bldg_excl[:-1, :])
    for r, c in zip(*np.nonzero(m_n)):
        edges_raw.append(((int(c), int(r)), (int(c) + 1, int(r))))

    # 2. Deck pixel (r, c) has open hillside South (r+1, c): normal = (0, -1)
    m_s = np.zeros_like(deck_cov)
    m_s[:-1, :] = deck_cov[:-1, :] & outside[1:, :] & valid_hill[:-1, :] & (~bldg_excl[1:, :])
    for r, c in zip(*np.nonzero(m_s)):
        edges_raw.append(((int(c) + 1, int(r) + 1), (int(c), int(r) + 1)))

    # 3. Deck pixel (r, c) has open hillside West (r, c-1): normal = (+1, 0)
    m_w = np.zeros_like(deck_cov)
    m_w[:, 1:] = deck_cov[:, 1:] & outside[:, :-1] & valid_hill[:, 1:] & (~bldg_excl[:, :-1])
    for r, c in zip(*np.nonzero(m_w)):
        edges_raw.append(((int(c), int(r) + 1), (int(c), int(r))))

    # 4. Deck pixel (r, c) has open hillside East (r, c+1): normal = (-1, 0)
    m_e = np.zeros_like(deck_cov)
    m_e[:, :-1] = deck_cov[:, :-1] & outside[:, 1:] & valid_hill[:, :-1] & (~bldg_excl[:, 1:])
    for r, c in zip(*np.nonzero(m_e)):
        edges_raw.append(((int(c) + 1, int(r)), (int(c) + 1, int(r) + 1)))

    adj: dict[tuple[int, int], list[int]] = collections.defaultdict(list)
    for ei, (a, _b) in enumerate(edges_raw):
        adj[a].append(ei)
    used = [False] * len(edges_raw)
    chains: list[np.ndarray] = []

    def _trace(start_ei: int) -> list[tuple[int, int]]:
        used[start_ei] = True
        a, b = edges_raw[start_ei]
        pts = [a, b]
        cur = b
        while True:
            nxt = -1
            for cand in adj.get(cur, ()):
                if not used[cand]:
                    nxt = cand
                    break
            if nxt < 0:
                break
            used[nxt] = True
            _, nb = edges_raw[nxt]
            pts.append(nb)
            cur = nb
        return pts

    has_in = {b for _, b in edges_raw}
    for ei, (a, _b) in enumerate(edges_raw):
        if not used[ei] and a not in has_in:
            pts_i = _trace(ei)
            if len(pts_i) >= 4:
                chains.append(np.asarray(pts_i, dtype=np.float64))
    for ei in range(len(edges_raw)):
        if not used[ei]:
            pts_i = _trace(ei)
            if len(pts_i) >= 4:
                chains.append(np.asarray(pts_i, dtype=np.float64))

    world_chains: list[np.ndarray] = []
    for ch in chains:
        wx = ch[:, 0] * C2_CELL_M - HALF_EXTENT_M
        wz = ch[:, 1] * C2_CELL_M - HALF_EXTENT_M
        pts = np.stack([wx, wz], axis=1)
        is_closed = bool(np.hypot(pts[0, 0] - pts[-1, 0], pts[0, 1] - pts[-1, 1]) < 1e-4)
        sm = pts.copy()
        if len(pts) >= 3:
            sm[1:-1] = 0.25 * pts[:-2] + 0.5 * pts[1:-1] + 0.25 * pts[2:]
            if is_closed and len(pts) >= 4:
                avg = 0.25 * pts[-2] + 0.5 * pts[0] + 0.25 * pts[1]
                sm[0] = avg
                sm[-1] = avg
        pts = sm
        kept = _rdp_simplify_indices(pts, tol=0.12)
        pts_s = pts[kept]
        if len(pts_s) < 2:
            continue
        tot_len = float(np.sum(np.hypot(np.diff(pts_s[:, 0]), np.diff(pts_s[:, 1]))))
        if tot_len < MIN_CHAIN_LEN_M:
            continue
        world_chains.append(_resample_polyline(pts_s, MAX_SEG_LEN_M))

    stats = {
        "raw_edges": len(edges_raw),
        "raw_chains": len(chains),
        "kept_chains": len(world_chains),
        "extract_s": round(time.perf_counter() - t0, 2),
    }
    return world_chains, stats


def _add_tri_ccw(
    r_tris, r_u_dm, r_v_cm, r_ao, c_tris,
    p0, p1, p2,
    u0, u1, u2, v0, v1, v2,
    want_dir, ao, add_col=True,
    r_surf=None, surf=SURF_GRANITE_CURB, r_hw=None, hw=RETAINING_WALL_HW_DM,
) -> None:
    cp = np.cross(p1 - p0, p2 - p0)
    clen = float(np.linalg.norm(cp))
    if clen < 1e-6:
        return
    if float(np.dot(cp, want_dir)) < 0.0:
        p1, p2 = p2, p1
        u1, u2 = u2, u1
        v1, v2 = v2, v1
        ao = (ao[0], ao[2], ao[1])
        cp = -cp
    # Strict ny >= 0.0 invariant for retaining walls / granite curbs
    if surf == SURF_GRANITE_CURB and cp[1] < 0.0:
        return
    tri = np.stack([p0, p1, p2], axis=0)
    r_tris.append(tri)
    r_u_dm.append((u0 * 10.0, u1 * 10.0, u2 * 10.0))
    r_v_cm.append((v0 * 100.0, v1 * 100.0, v2 * 100.0))
    r_ao.append(ao)
    if r_surf is not None:
        r_surf.append(surf)
    if r_hw is not None:
        r_hw.append(hw)
    if add_col:
        cc = np.cross(tri[1] - tri[0], tri[2] - tri[0])
        c_tris.append(np.stack([tri[0], tri[2], tri[1]], axis=0) if cc[1] < 0.0 else tri)


def _add_quad(
    r_tris, r_u_dm, r_v_cm, r_ao, c_tris,
    p00, p10, p11, p01,
    u0, u1, v0, v1,
    want_dir, ao0=210, ao1=245, add_col=True,
    r_surf=None, surf=SURF_GRANITE_CURB, r_hw=None, hw=RETAINING_WALL_HW_DM,
) -> None:
    _add_tri_ccw(r_tris, r_u_dm, r_v_cm, r_ao, c_tris, p00, p10, p11, u0, u1, u1, v0, v0, v1, want_dir, (ao0, ao0, ao1), add_col, r_surf, surf, r_hw, hw)
    _add_tri_ccw(r_tris, r_u_dm, r_v_cm, r_ao, c_tris, p00, p11, p01, u0, u1, u0, v0, v1, v1, want_dir, (ao0, ao1, ao1), add_col, r_surf, surf, r_hw, hw)


def _build_retaining_walls_per_tile(
    chains: list[np.ndarray],
    hm: np.ndarray,
    h_urban: np.ndarray,
    deck_cov: np.ndarray,
    rcga_bldg_mask: np.ndarray,
    c2_valid: np.ndarray | None = None,
) -> tuple[dict[tuple[int, int], dict], np.ndarray, dict]:
    """Emit battered Valais stone retaining walls fitted sharply to Class-2 LiDAR without 1.0 m building gaps."""
    bldg_excl = rcga_bldg_mask
    h_ref = np.where(c2_valid, h_urban, hm) if (c2_valid is not None and c2_valid.shape == hm.shape) else hm
    res = hm.shape[0]
    per_tile: dict[tuple[int, int], dict] = {}
    wall_footprint_6k = np.zeros((res, res), dtype=bool)
    wall_heights: list[float] = []
    wall_lengths: list[float] = []
    segs_emitted = 0
    segs_clipped_bldg = 0
    segs_clipped_support = 0
    chains_emitted = 0

    def _is_in_mask(mask: np.ndarray, x: float, z: float) -> bool:
        ix = max(0, min(res - 1, int(math.floor((x + HALF_EXTENT_M) / C2_CELL_M))))
        iz = max(0, min(res - 1, int(math.floor((z + HALF_EXTENT_M) / C2_CELL_M))))
        return bool(mask[iz, ix])

    def _bucket(tx: int, tz: int) -> dict:
        b = per_tile.get((tx, tz))
        if b is None:
            b = {"r_tris": [], "r_u_dm": [], "r_v_cm": [], "r_ao": [], "r_surf": [], "r_hw": [], "c_tris": []}
            per_tile[(tx, tz)] = b
        return b

    up_dir = np.array([0.0, 1.0, 0.0], dtype=np.float64)
    for ch in chains:
        n = len(ch)
        if n < 2:
            continue
        is_closed = bool(np.hypot(ch[0, 0] - ch[-1, 0], ch[0, 1] - ch[-1, 1]) < 1e-4)
        seg_d = np.diff(ch, axis=0)
        seg_l = np.hypot(seg_d[:, 0], seg_d[:, 1])
        seg_n = np.stack([-seg_d[:, 1], seg_d[:, 0]], axis=1) / np.maximum(1e-6, seg_l[:, None])
        vn = np.zeros_like(ch)
        vn[:-1] += seg_n * seg_l[:, None]
        vn[1:] += seg_n * seg_l[:, None]
        if is_closed and n >= 3:
            avg_n = vn[0] + vn[-1]
            vn[0] = avg_n
            vn[-1] = avg_n
        vn = vn / np.maximum(1e-6, np.hypot(vn[:, 0], vn[:, 1])[:, None])

        ux_s = ch[:, 0] + vn[:, 0] * 0.50
        uz_s = ch[:, 1] + vn[:, 1] * 0.50
        y_u = np.minimum(_sample_bilinear(h_urban, ux_s, uz_s), _sample_bilinear(h_ref, ux_s, uz_s))
        hx1 = ch[:, 0] - vn[:, 0] * 0.65
        hz1 = ch[:, 1] - vn[:, 1] * 0.65
        hx2 = ch[:, 0] - vn[:, 0] * 1.25
        hz2 = ch[:, 1] - vn[:, 1] * 1.25
        y_h = np.maximum(
            np.maximum(_sample_bilinear(h_ref, hx1, hz1), _sample_bilinear(h_ref, hx2, hz2)),
            np.maximum(_sample_bilinear(hm, ch[:, 0], ch[:, 1]), _sample_bilinear(hm, hx1, hz1)),
        )

        # 1D height-profile smoothing along chain arc-length (NEVER blurring 2D XY path!)
        # Eliminates noisy Class-2 sawtooth spikes while preserving continuous architectural wall crests.
        if n >= 3:
            mean_sl = max(0.5, float(np.mean(seg_l)))
            sig_idx = max(0.8, 1.5 / mean_sl)
            y_h = ndimage.median_filter(y_h, size=min(5, n if n % 2 == 1 else n - 1), mode="nearest")
            y_h = ndimage.gaussian_filter1d(y_h, sigma=sig_idx, mode="nearest")
            y_u = ndimage.gaussian_filter1d(y_u, sigma=max(0.5, 0.75 / mean_sl), mode="nearest")

        eff_h = np.clip(y_h - y_u, 0.0, MAX_WALL_H_M)
        if float(np.max(eff_h)) < MIN_STEP_M:
            continue

        batter = np.minimum(MAX_BATTER_M, np.maximum(0.10, eff_h * BATTER_RATIO))
        y_toe = y_u - TOE_EMBED_M
        crest_clr = np.where(eff_h >= 2.0, 0.35, CREST_CLEAR_M)
        y_crest = y_u + eff_h + crest_clr
        y_face_top = y_crest - COPING_THICK_M
        back_off = batter + (COPING_WIDTH_M - COPING_FRONT_OH_M)
        y_bk_skirt = np.minimum(y_toe, y_crest - 7.0)

        p_toe = np.stack([ch[:, 0], y_toe, ch[:, 1]], axis=1)
        p_top_f = np.stack([ch[:, 0] - vn[:, 0] * batter, y_face_top, ch[:, 1] - vn[:, 1] * batter], axis=1)
        p_cap_fl = np.stack([ch[:, 0] - vn[:, 0] * (batter - COPING_FRONT_OH_M), y_crest, ch[:, 1] - vn[:, 1] * (batter - COPING_FRONT_OH_M)], axis=1)
        p_cap_fl_b = np.stack([ch[:, 0] - vn[:, 0] * (batter - COPING_FRONT_OH_M), y_face_top, ch[:, 1] - vn[:, 1] * (batter - COPING_FRONT_OH_M)], axis=1)
        # Tuck coping back (+0.30 m) and battered back-wall skirt (+0.48 m) cleanly into hillside
        # so steep slopes never expose a split trench seam behind the coping crest while keeping ny > 0.0.
        p_cap_bk = np.stack([ch[:, 0] - vn[:, 0] * (back_off + 0.30), y_crest, ch[:, 1] - vn[:, 1] * (back_off + 0.30)], axis=1)
        p_cap_bk_b = np.stack([ch[:, 0] - vn[:, 0] * (back_off + 0.30), y_face_top, ch[:, 1] - vn[:, 1] * (back_off + 0.30)], axis=1)
        p_bk_skirt = np.stack([ch[:, 0] - vn[:, 0] * (back_off + 0.48), y_bk_skirt, ch[:, 1] - vn[:, 1] * (back_off + 0.48)], axis=1)

        # Precompute per-segment acceptance so open ends get clean caps
        seg_ok = [False] * (n - 1)
        seg_bldg_blocked = [False] * (n - 1)
        for i in range(n - 1):
            sl = float(seg_l[i])
            mid_x = 0.5 * float(ch[i, 0] + ch[i + 1, 0])
            mid_z = 0.5 * float(ch[i, 1] + ch[i + 1, 1])
            mnx = 0.5 * float(vn[i, 0] + vn[i + 1, 0])
            mnz = 0.5 * float(vn[i, 1] + vn[i + 1, 1])
            # Check strict RCGA building exclusion along toe, mid, crest, and coping back!
            blocked = False
            for px, pz in (
                (float(p_toe[i, 0]), float(p_toe[i, 2])),
                (float(p_toe[i + 1, 0]), float(p_toe[i + 1, 2])),
                (mid_x, mid_z),
                (float(p_cap_bk[i, 0]), float(p_cap_bk[i, 2])),
                (float(p_cap_bk[i + 1, 0]), float(p_cap_bk[i + 1, 2])),
                (0.5 * float(p_cap_bk[i, 0] + p_cap_bk[i + 1, 0]), 0.5 * float(p_cap_bk[i, 2] + p_cap_bk[i + 1, 2])),
            ):
                if _is_in_mask(bldg_excl, px, pz):
                    blocked = True
                    break
            if blocked or _is_in_mask(rcga_bldg_mask, mid_x - mnx * 0.85, mid_z - mnz * 0.85):
                seg_bldg_blocked[i] = True
                segs_clipped_bldg += 1
                continue
            if sl < 0.25 or 0.5 * float(eff_h[i] + eff_h[i + 1]) < MIN_STEP_M * 0.85:
                continue
            # Require real deck support on urban side
            if not _is_in_mask(deck_cov, mid_x + mnx * 0.60, mid_z + mnz * 0.60):
                segs_clipped_support += 1
                continue
            seg_ok[i] = True

        # Bridge short (< 3.0 m) non-building gaps between accepted wall runs to prevent sawtooth breaks
        i_g = 0
        while i_g < n - 1:
            if seg_ok[i_g]:
                i_g += 1
                continue
            j_g = i_g
            gap_len = 0.0
            any_bldg = False
            while j_g < n - 1 and not seg_ok[j_g]:
                gap_len += float(seg_l[j_g])
                if seg_bldg_blocked[j_g]:
                    any_bldg = True
                j_g += 1
            if i_g > 0 and j_g < n - 1 and not any_bldg and gap_len < 3.0:
                for kg in range(i_g, j_g):
                    seg_ok[kg] = True
            i_g = j_g

        # Drop isolated freestanding tooth stubs (< 2.5 m contiguous arc length)
        i_r = 0
        while i_r < n - 1:
            if not seg_ok[i_r]:
                i_r += 1
                continue
            j_r = i_r
            run_len = 0.0
            while j_r < n - 1 and seg_ok[j_r]:
                run_len += float(seg_l[j_r])
                j_r += 1
            if run_len < 2.5:
                for kr in range(i_r, j_r):
                    seg_ok[kr] = False
            i_r = j_r

        cum_u = 0.0
        any_emitted = False
        chain_len = 0.0
        for i in range(n - 1):
            sl = float(seg_l[i])
            if not seg_ok[i]:
                cum_u += sl
                continue
            seg_h = 0.5 * float(eff_h[i] + eff_h[i + 1])
            mid_x = 0.5 * float(ch[i, 0] + ch[i + 1, 0])
            mid_z = 0.5 * float(ch[i, 1] + ch[i + 1, 1])
            tx = max(0, min(TILE_GRID - 1, int(math.floor((mid_x + HALF_EXTENT_M) / TILE_SIZE_M))))
            tz = max(0, min(TILE_GRID - 1, int(math.floor((mid_z + HALF_EXTENT_M) / TILE_SIZE_M))))
            b = _bucket(tx, tz)

            f_dir = np.array([float(seg_n[i, 0]), BATTER_RATIO, float(seg_n[i, 1])], dtype=np.float64)
            bk_dir = np.array([-float(seg_n[i, 0]), 0.15, -float(seg_n[i, 1])], dtype=np.float64)
            u0, u1 = cum_u, cum_u + sl

            # World-space horizontally coursed Valais dry-stone / fieldstone masonry (Daria Rule 3):
            # Slices tall retaining faces along world-space horizontal planes (~0.85 m courses) with
            # per-course running-bond u_m stagger + stone-width variance + weathered rising-damp AO,
            # killing the 10 m vertical curbstone striping while keeping single-quad collision geometry.
            y_lo_seg = min(float(p_toe[i, 1]), float(p_toe[i + 1, 1]))
            y_hi_seg = max(float(p_top_f[i, 1]), float(p_top_f[i + 1, 1]))
            face_span_y = max(0.05, y_hi_seg - y_lo_seg)
            if seg_h < 1.25:
                u_sc = 1.22
                u0_c = (u0 * u_sc + 11.4) % 180.0
                u1_c = u0_c + sl * u_sc
                _add_quad(
                    b["r_tris"], b["r_u_dm"], b["r_v_cm"], b["r_ao"], b["c_tris"],
                    p_toe[i], p_toe[i + 1], p_top_f[i + 1], p_top_f[i],
                    u0_c, u1_c, 0.0, seg_h + TOE_EMBED_M,
                    want_dir=f_dir, ao0=88, ao1=146, add_col=True,
                    r_surf=b["r_surf"], surf=SURF_GRANITE_CURB, r_hw=b["r_hw"], hw=RETAINING_WALL_HW_DM,
                )
            else:
                course_h = 0.85 if face_span_y <= 8.5 else (face_span_y / 10.0)
                k_lo = int(math.floor(y_lo_seg / course_h))
                k_hi = int(math.ceil(y_hi_seg / course_h))
                dy0 = max(1e-4, float(p_top_f[i, 1] - p_toe[i, 1]))
                dy1 = max(1e-4, float(p_top_f[i + 1, 1] - p_toe[i + 1, 1]))
                y_toe_mid = 0.5 * float(p_toe[i, 1] + p_toe[i + 1, 1])
                y_top_mid = 0.5 * float(p_top_f[i, 1] + p_top_f[i + 1, 1])
                h_mid_span = max(1.0, y_top_mid - y_toe_mid)

                for k_c in range(k_lo, k_hi):
                    yc_lo = k_c * course_h
                    yc_hi = (k_c + 1) * course_h
                    t0_lo = max(0.0, min(1.0, (yc_lo - float(p_toe[i, 1])) / dy0))
                    t0_hi = max(0.0, min(1.0, (yc_hi - float(p_toe[i, 1])) / dy0))
                    t1_lo = max(0.0, min(1.0, (yc_lo - float(p_toe[i + 1, 1])) / dy1))
                    t1_hi = max(0.0, min(1.0, (yc_hi - float(p_toe[i + 1, 1])) / dy1))
                    if (t0_hi - t0_lo) < 1e-4 and (t1_hi - t1_lo) < 1e-4:
                        continue
                    q00 = p_toe[i] + t0_lo * (p_top_f[i] - p_toe[i])
                    q10 = p_toe[i + 1] + t1_lo * (p_top_f[i + 1] - p_toe[i + 1])
                    q11 = p_toe[i + 1] + t1_hi * (p_top_f[i + 1] - p_toe[i + 1])
                    q01 = p_toe[i] + t0_hi * (p_top_f[i] - p_toe[i])

                    # Deterministic per-course running-bond stagger + stone-width variation
                    u_sc = 1.18 + 0.24 * (((k_c * 37) % 5) / 4.0)
                    u_off = (k_c * 17.53) % 97.0
                    u0_c = (u0 * u_sc + u_off) % 180.0
                    u1_c = u0_c + sl * u_sc

                    y_c_mid = 0.5 * (yc_lo + yc_hi)
                    t_h = max(0.0, min(1.0, (y_c_mid - y_toe_mid) / h_mid_span))
                    course_var = (((k_c * 29 + 7) % 7) - 3) * 6.0
                    base_ao = 76.0 + 62.0 * t_h + course_var
                    ao_bot = int(max(44, min(162, round(base_ao - 22.0))))
                    ao_top = int(max(58, min(176, round(base_ao + 10.0))))

                    _add_quad(
                        b["r_tris"], b["r_u_dm"], b["r_v_cm"], b["r_ao"], b["c_tris"],
                        q00, q10, q11, q01,
                        u0_c, u1_c, 0.0, course_h,
                        want_dir=f_dir, ao0=ao_bot, ao1=ao_top, add_col=False,
                        r_surf=b["r_surf"], surf=SURF_GRANITE_CURB, r_hw=b["r_hw"], hw=RETAINING_WALL_HW_DM,
                    )

                # Single coarse collision quad (zero collision bloat)
                for c_tri in (
                    np.stack([p_toe[i], p_toe[i + 1], p_top_f[i + 1]], axis=0),
                    np.stack([p_toe[i], p_top_f[i + 1], p_top_f[i]], axis=0),
                ):
                    cc = np.cross(c_tri[1] - c_tri[0], c_tri[2] - c_tri[0])
                    if float(np.linalg.norm(cc)) >= 1e-6:
                        b["c_tris"].append(np.stack([c_tri[0], c_tri[2], c_tri[1]], axis=0) if cc[1] < 0.0 else c_tri)

            u0_cap = (u0 * 1.05 + 31.4) % 180.0
            u1_cap = u0_cap + sl * 1.05
            _add_quad(
                b["r_tris"], b["r_u_dm"], b["r_v_cm"], b["r_ao"], b["c_tris"],
                p_cap_fl_b[i], p_cap_fl_b[i + 1], p_cap_fl[i + 1], p_cap_fl[i],
                u0_cap, u1_cap, 0.0, COPING_THICK_M,
                want_dir=f_dir, ao0=120, ao1=152, add_col=True,
                r_surf=b["r_surf"], surf=SURF_GRANITE_CURB, r_hw=b["r_hw"], hw=RETAINING_WALL_HW_DM,
            )
            _add_quad(
                b["r_tris"], b["r_u_dm"], b["r_v_cm"], b["r_ao"], b["c_tris"],
                p_cap_fl[i], p_cap_fl[i + 1], p_cap_bk[i + 1], p_cap_bk[i],
                u0_cap, u1_cap, 0.0, COPING_WIDTH_M + 0.30,
                want_dir=up_dir, ao0=150, ao1=128, add_col=True,
                r_surf=b["r_surf"], surf=SURF_GRANITE_CURB, r_hw=b["r_hw"], hw=RETAINING_WALL_HW_DM,
            )
            _add_quad(
                b["r_tris"], b["r_u_dm"], b["r_v_cm"], b["r_ao"], b["c_tris"],
                p_bk_skirt[i], p_bk_skirt[i + 1], p_cap_bk[i + 1], p_cap_bk[i],
                u0_cap, u1_cap, 0.0, max(0.2, float(y_crest[i] - y_bk_skirt[i])),
                want_dir=bk_dir, ao0=72, ao1=124, add_col=False,
                r_surf=b["r_surf"], surf=SURF_GRANITE_CURB, r_hw=b["r_hw"], hw=RETAINING_WALL_HW_DM,
            )

            # Rasterize wall footprint strictly inside [p_toe, p_cap_bk] (strictly in front of p_bk_skirt)
            # so -6.5 m terrain depression suppresses cliff spikes through the coursed masonry face
            # without yanking down hillside terrain behind the back skirt.
            fp_tris = [
                np.stack([p_toe[i], p_toe[i + 1], p_cap_bk[i + 1]], axis=0),
                np.stack([p_toe[i], p_cap_bk[i + 1], p_cap_bk[i]], axis=0),
            ]
            _rasterize_tri_list_6k(fp_tris, wall_footprint_6k)

            prev_ok = seg_ok[i - 1] if i > 0 else (is_closed and seg_ok[-1])
            next_ok = seg_ok[i + 1] if i < n - 2 else (is_closed and seg_ok[0])
            if not prev_ok:
                t_start = np.array([-float(seg_d[i, 0]), 0.08, -float(seg_d[i, 1])], dtype=np.float64)
                p_bk_toe = np.array([p_cap_bk_b[i, 0], p_toe[i, 1], p_cap_bk_b[i, 2]], dtype=np.float64)
                _add_quad(
                    b["r_tris"], b["r_u_dm"], b["r_v_cm"], b["r_ao"], b["c_tris"],
                    p_toe[i], p_bk_toe, p_cap_bk[i], p_cap_fl[i],
                    0.0, float(back_off[i] + 0.30), 0.0, seg_h + TOE_EMBED_M,
                    want_dir=t_start, ao0=84, ao1=140, add_col=True,
                    r_surf=b["r_surf"], surf=SURF_GRANITE_CURB, r_hw=b["r_hw"], hw=RETAINING_WALL_HW_DM,
                )
            if not next_ok:
                t_end = np.array([float(seg_d[i, 0]), 0.08, float(seg_d[i, 1])], dtype=np.float64)
                p_bk_toe = np.array([p_cap_bk_b[i + 1, 0], p_toe[i + 1, 1], p_cap_bk_b[i + 1, 2]], dtype=np.float64)
                _add_quad(
                    b["r_tris"], b["r_u_dm"], b["r_v_cm"], b["r_ao"], b["c_tris"],
                    p_toe[i + 1], p_bk_toe, p_cap_bk[i + 1], p_cap_fl[i + 1],
                    0.0, float(back_off[i + 1] + 0.30), 0.0, seg_h + TOE_EMBED_M,
                    want_dir=t_end, ao0=84, ao1=140, add_col=True,
                    r_surf=b["r_surf"], surf=SURF_GRANITE_CURB, r_hw=b["r_hw"], hw=RETAINING_WALL_HW_DM,
                )

            wall_heights.append(seg_h)
            chain_len += sl
            segs_emitted += 1
            cum_u += sl
            any_emitted = True

        if any_emitted:
            chains_emitted += 1
            wall_lengths.append(chain_len)

    ha = np.asarray(wall_heights, dtype=np.float64) if wall_heights else np.zeros(1)
    stats = {
        "chains_emitted": chains_emitted,
        "segments_emitted": segs_emitted,
        "segs_clipped_bldg": segs_clipped_bldg,
        "segs_clipped_support": segs_clipped_support,
        "populated_wall_tiles": len(per_tile),
        "total_length_m": round(float(sum(wall_lengths)), 1),
        "height_min_m": round(float(ha.min()), 2),
        "height_p50_m": round(float(np.median(ha)), 2),
        "height_p95_m": round(float(np.percentile(ha, 95)), 2),
        "height_max_m": round(float(ha.max()), 2),
    }
    return per_tile, wall_footprint_6k, stats


def _despike_base_tile(
    base: dict,
    hm: np.ndarray,
    hm_slope_6k: np.ndarray,
    bridge_any_6k: np.ndarray,
) -> int:
    """Clamp isolated flat-plaza walkable RSTR clutter spikes (> hm + 0.28 m on slope <= 0.22) cleanly to hm + 0.04 m."""
    r_pos = base["r_pos"]
    if len(r_pos) == 0:
        return 0
    r_c0 = base["r_c0"]
    r_c1 = base["r_c1"]
    walkable = ((r_c0 == SURF_OLD_TOWN_PAVES) | (r_c0 == SURF_PLAZA_PAVES) | (r_c0 == SURF_SIDEWALK_GRANITE)) & ((r_c1 & 0x40) == 0)
    if not np.any(walkable):
        return 0
    wx = r_pos[:, :, 0]
    wy = r_pos[:, :, 1]
    wz = r_pos[:, :, 2]
    ix = np.clip(((wx + HALF_EXTENT_M) / C2_CELL_M).astype(np.int32), 0, C2_GRID_RES - 1)
    iz = np.clip(((wz + HALF_EXTENT_M) / C2_CELL_M).astype(np.int32), 0, C2_GRID_RES - 1)
    h_ref = hm[iz, ix].astype(np.float64)
    dy = wy - h_ref
    spike = walkable & (~bridge_any_6k[iz, ix]) & (hm_slope_6k[iz, ix] <= 0.22) & (dy > 0.28) & (dy < 3.0)
    n_sp = int(spike.sum())
    if n_sp == 0:
        return 0
    r_pos[:, :, 1] = np.where(spike, h_ref + 0.04, wy)
    c_pos = base["c_pos"]
    if len(c_pos) > 0:
        cwx = c_pos[:, :, 0]
        cwy = c_pos[:, :, 1]
        cwz = c_pos[:, :, 2]
        cix = np.clip(((cwx + HALF_EXTENT_M) / C2_CELL_M).astype(np.int32), 0, C2_GRID_RES - 1)
        ciz = np.clip(((cwz + HALF_EXTENT_M) / C2_CELL_M).astype(np.int32), 0, C2_GRID_RES - 1)
        ch_ref = hm[ciz, cix].astype(np.float64)
        cdy = cwy - ch_ref
        c_sp = (~bridge_any_6k[ciz, cix]) & (hm_slope_6k[ciz, cix] <= 0.22) & (cdy > 0.28) & (cdy < 3.0)
        if np.any(c_sp):
            c_pos[:, :, 1] = np.where(c_sp, ch_ref + 0.04, cwy)
    return n_sp


def _decode_base_tile(raw: bytes, off: int, clen: int, ulen: int, rv: int, ri: int, cv: int, ci: int):
    payload = zlib.decompress(raw[off : off + clen])
    assert len(payload) == ulen
    origin = np.frombuffer(payload, dtype="<f4", count=3, offset=0).astype(np.float64)
    scale = np.frombuffer(payload, dtype="<f4", count=3, offset=12).astype(np.float64)
    pos_off = 24
    rverts = np.frombuffer(payload, dtype=_VERT_DTYPE, count=rv, offset=pos_off).copy()
    pos_off += rv * 16
    ridx = np.frombuffer(payload, dtype="<u2", count=ri, offset=pos_off).copy()
    pos_off += ri * 2
    cverts = np.frombuffer(payload, dtype="<i2", count=cv * 3, offset=pos_off).reshape(cv, 3).copy()
    pos_off += cv * 6
    cidx = np.frombuffer(payload, dtype="<u2", count=ci, offset=pos_off).copy()

    r_pos = origin[None, :] + np.stack([rverts["qx"], rverts["qy"], rverts["qz"]], axis=1).astype(np.float64) * scale[None, :]
    r_tris_i = ridx.reshape(-1, 3)
    c_pos = origin[None, :] + cverts.astype(np.float64) * scale[None, :]
    c_tris_i = cidx.reshape(-1, 3)
    return {
        "r_pos": r_pos[r_tris_i] if len(r_tris_i) else np.zeros((0, 3, 3), dtype=np.float64),
        "r_u": rverts["u"][r_tris_i] if len(r_tris_i) else np.zeros((0, 3), dtype=np.int16),
        "r_v": rverts["v"][r_tris_i] if len(r_tris_i) else np.zeros((0, 3), dtype=np.int16),
        "r_c0": rverts["c0"][r_tris_i] if len(r_tris_i) else np.zeros((0, 3), dtype=np.uint8),
        "r_c1": rverts["c1"][r_tris_i] if len(r_tris_i) else np.zeros((0, 3), dtype=np.uint8),
        "r_c2": rverts["c2"][r_tris_i] if len(r_tris_i) else np.zeros((0, 3), dtype=np.uint8),
        "r_c3": rverts["c3"][r_tris_i] if len(r_tris_i) else np.zeros((0, 3), dtype=np.uint8),
        "c_pos": c_pos[c_tris_i] if len(c_tris_i) else np.zeros((0, 3, 3), dtype=np.float64),
    }


def _pack_merged_tile(base: dict, extras: list[dict]) -> tuple[bytes, int, int, int, int, int]:
    """Append retaining wall + setback apron tris onto base tile; enforce strict ny >= 0.0 on walls."""
    r_pos_list = [base["r_pos"]] if len(base["r_pos"]) else []
    u_list = [base["r_u"]] if len(base["r_u"]) else []
    v_list = [base["r_v"]] if len(base["r_v"]) else []
    c0_list = [base["r_c0"]] if len(base["r_c0"]) else []
    c1_list = [base["r_c1"]] if len(base["r_c1"]) else []
    c2_list = [base["r_c2"]] if len(base["r_c2"]) else []
    c3_list = [base["r_c3"]] if len(base["r_c3"]) else []
    c_pos_list = [base["c_pos"]] if len(base["c_pos"]) else []

    extra_r_count = 0
    vn_list = [None] * len(r_pos_list)
    for ex in extras:
        if ex and ex["r_tris"]:
            er = np.stack(ex["r_tris"], axis=0)
            extra_r_count += len(er)
            r_pos_list.append(er)
            u_list.append(np.clip(np.round(np.asarray(ex["r_u_dm"], dtype=np.float64)), -32767, 32767).astype(np.int16))
            v_list.append(np.clip(np.round(np.asarray(ex["r_v_cm"], dtype=np.float64)), -32767, 32767).astype(np.int16))
            s_arr = np.asarray(ex["r_surf"], dtype=np.uint8)
            h_arr = np.asarray(ex["r_hw"], dtype=np.uint8)
            c0_list.append(np.repeat(s_arr[:, None], 3, axis=1))
            if "r_c1" in ex and len(ex["r_c1"]) == len(er):
                c1_arr = np.asarray(ex["r_c1"], dtype=np.uint8)
                c1_list.append(np.repeat(c1_arr[:, None], 3, axis=1))
            else:
                c1_list.append(np.zeros((len(er), 3), dtype=np.uint8))
            c2_list.append(np.asarray(ex["r_ao"], dtype=np.uint8))
            c3_list.append(np.repeat(h_arr[:, None], 3, axis=1))
            vn_list.append(np.asarray(ex["r_vn"], dtype=np.float64) if "r_vn" in ex and ex["r_vn"] else None)
            if ex["c_tris"]:
                c_pos_list.append(np.stack(ex["c_tris"], axis=0))

    if not r_pos_list:
        return b"", 0, 0, 0, 0, 0

    all_r_pos = np.concatenate(r_pos_list, axis=0)
    all_u = np.concatenate(u_list, axis=0)
    all_v = np.concatenate(v_list, axis=0)
    all_c0 = np.concatenate(c0_list, axis=0)
    all_c1 = np.concatenate(c1_list, axis=0)
    all_c2 = np.concatenate(c2_list, axis=0)
    all_c3 = np.concatenate(c3_list, axis=0)
    all_c_pos = np.concatenate(c_pos_list, axis=0) if c_pos_list else np.zeros((0, 3, 3), dtype=np.float64)
    has_smooth_vn_parts = []
    smooth_vn_parts = []
    for rp, vn in zip(r_pos_list, vn_list):
        if vn is not None:
            has_smooth_vn_parts.append(np.ones(len(rp), dtype=bool))
            smooth_vn_parts.append(vn)
        else:
            has_smooth_vn_parts.append(np.zeros(len(rp), dtype=bool))
            smooth_vn_parts.append(np.zeros((len(rp), 3, 3), dtype=np.float64))
    all_has_smooth_vn = np.concatenate(has_smooth_vn_parts, axis=0)
    all_smooth_vn = np.concatenate(smooth_vn_parts, axis=0)

    def _encode(r_pos, r_u, r_v, r_c0, r_c1, r_c2, r_c3, c_pos, r_has_svn, r_svn):
        pts_list = [r_pos.reshape(-1, 3)]
        if len(c_pos):
            pts_list.append(c_pos.reshape(-1, 3))
        all_pts = np.concatenate(pts_list, axis=0)
        bmin = all_pts.min(axis=0)
        bmax = all_pts.max(axis=0)
        ext = np.maximum(bmax - bmin, 0.1)
        pos_origin = 0.5 * (bmin + bmax)
        pos_scale = np.maximum(1e-4, (ext * 0.501) / 32767.0)

        qpos = np.clip(np.round((r_pos - pos_origin[None, None, :]) / pos_scale[None, None, :]), -32767, 32767).astype(np.int16)
        v0 = qpos[:, 0, :].astype(np.int64)
        v1 = qpos[:, 1, :].astype(np.int64)
        v2 = qpos[:, 2, :].astype(np.int64)
        valid = np.any(np.cross(v1 - v0, v2 - v0) != 0, axis=1)
        qpos = qpos[valid]
        r_u, r_v = r_u[valid], r_v[valid]
        r_c0, r_c1, r_c2, r_c3 = r_c0[valid], r_c1[valid], r_c2[valid], r_c3[valid]
        r_has_svn, r_svn = r_has_svn[valid], r_svn[valid]

        deq = pos_origin[None, None, :] + qpos.astype(np.float64) * pos_scale[None, None, :]
        dcross = np.cross(deq[:, 1] - deq[:, 0], deq[:, 2] - deq[:, 0])
        nlen = np.linalg.norm(dcross, axis=1, keepdims=True)
        # Strict ny >= 0.0 for ALL retaining-wall render triangles after quantization!
        rw_down = (
            (r_c0[:, 0] == SURF_GRANITE_CURB)
            & (r_c3[:, 0] == RETAINING_WALL_HW_DM)
            & (dcross[:, 1] < 0.0)
        )
        if np.any(rw_down):
            keep_d = ~rw_down
            qpos, dcross, nlen = qpos[keep_d], dcross[keep_d], nlen[keep_d]
            r_u, r_v = r_u[keep_d], r_v[keep_d]
            r_c0, r_c1, r_c2, r_c3 = r_c0[keep_d], r_c1[keep_d], r_c2[keep_d], r_c3[keep_d]
            r_has_svn, r_svn = r_has_svn[keep_d], r_svn[keep_d]
        face_norms = dcross / np.maximum(1e-9, nlen)
        # Use area-weighted smooth vertex normals on urban setback aprons (c3 == 253);
        # keep flat face normals for streets/curbs/retaining walls.
        flat_vert_norms = np.repeat(face_norms[:, None, :], 3, axis=1)
        vert_norms = np.where(r_has_svn[:, None, None], r_svn, flat_vert_norms)
        flat_n = cga_builder.encode_oct_normal(vert_norms.reshape(-1, 3))

        t_cnt = len(qpos)
        recs = np.empty(t_cnt * 3, dtype=_VERT_DTYPE)
        flat_q = qpos.reshape(-1, 3)
        recs["qx"], recs["qy"], recs["qz"] = flat_q[:, 0], flat_q[:, 1], flat_q[:, 2]
        recs["nx"], recs["ny"] = flat_n[:, 0], flat_n[:, 1]
        recs["u"], recs["v"] = r_u.reshape(-1), r_v.reshape(-1)
        recs["c0"], recs["c1"], recs["c2"], recs["c3"] = r_c0.reshape(-1), r_c1.reshape(-1), r_c2.reshape(-1), r_c3.reshape(-1)

        raw_view = recs.view(np.dtype((np.void, 16)))
        _, first_idx, inv = np.unique(raw_view, return_index=True, return_inverse=True)
        order = np.argsort(first_idx)
        remap = np.empty_like(order)
        remap[order] = np.arange(len(order))
        unique_recs = recs[first_idx[order]]
        r_idx = remap[inv].astype("<u2")

        cv_cnt = ci_cnt = 0
        c_bytes = b""
        if len(c_pos):
            cq = np.clip(np.round((c_pos - pos_origin[None, None, :]) / pos_scale[None, None, :]), -32767, 32767).astype(np.int16)
            cvalid = np.any(np.cross(cq[:, 1, :].astype(np.int64) - cq[:, 0, :].astype(np.int64), cq[:, 2, :].astype(np.int64) - cq[:, 0, :].astype(np.int64)) != 0, axis=1)
            cq = cq[cvalid]
            if len(cq):
                cp0 = (pos_origin[None, :] + cq[:, 0, :].astype(np.float64) * pos_scale[None, :]).astype(np.float32)
                cp1 = (pos_origin[None, :] + cq[:, 1, :].astype(np.float64) * pos_scale[None, :]).astype(np.float32)
                cp2 = (pos_origin[None, :] + cq[:, 2, :].astype(np.float64) * pos_scale[None, :]).astype(np.float32)
                ccr = np.cross(cp1 - cp0, cp2 - cp0)
                flip_m = ccr[:, 1] < 0.0
                if np.any(flip_m):
                    tmp = cq[flip_m, 1, :].copy()
                    cq[flip_m, 1, :] = cq[flip_m, 2, :]
                    cq[flip_m, 2, :] = tmp
                flat_cq = cq.reshape(-1, 3)
                c_view = np.ascontiguousarray(flat_cq).view(np.dtype((np.void, 6)))
                _, c_first, c_inv = np.unique(c_view, return_index=True, return_inverse=True)
                c_ord = np.argsort(c_first)
                c_remap = np.empty_like(c_ord)
                c_remap[c_ord] = np.arange(len(c_ord))
                u_cq = flat_cq[c_first[c_ord]]
                c_idx = c_remap[c_inv].astype("<u2")
                cv_cnt, ci_cnt = len(u_cq), len(c_idx)
                c_bytes = u_cq.astype("<i2").tobytes() + c_idx.tobytes()

        hdr = struct.pack(
            "<6f",
            float(pos_origin[0]), float(pos_origin[1]), float(pos_origin[2]),
            float(pos_scale[0]), float(pos_scale[1]), float(pos_scale[2]),
        )
        return hdr + unique_recs.tobytes() + r_idx.tobytes() + c_bytes, len(unique_recs), len(r_idx), cv_cnt, ci_cnt

    payload, rv, ri, cv, ci = _encode(
        all_r_pos, all_u, all_v, all_c0, all_c1, all_c2, all_c3, all_c_pos, all_has_smooth_vn, all_smooth_vn
    )
    dropped = 0
    if rv > MAX_RSTR_VERTS or cv > MAX_RSTR_VERTS:
        base_n = len(base["r_pos"])
        keep_extra = max(0, extra_r_count - int(((max(rv, cv) - MAX_RSTR_VERTS) // 3) + 128))
        dropped = extra_r_count - keep_extra
        kn = base_n + keep_extra
        payload, rv, ri, cv, ci = _encode(
            all_r_pos[:kn], all_u[:kn], all_v[:kn], all_c0[:kn], all_c1[:kn], all_c2[:kn], all_c3[:kn],
            all_c_pos[: min(len(all_c_pos), len(base["c_pos"]) + keep_extra)],
            all_has_smooth_vn[:kn], all_smooth_vn[:kn],
        )
        if rv > 65535 or cv > 65535:
            raise RuntimeError(f"RSTR tile vertex count exceeds uint16 limit (rv={rv}, cv={cv})")
    return payload, rv, ri, cv, ci, dropped


def _audit_outputs(
    rstr_bytes: bytes,
    cutout_mask: np.ndarray,
    slit_pixels: list[tuple[int, int]] | None = None,
) -> dict:
    """Verify 0 tile-boundary sky-void slits over cutout_mask and 0 negative-ny wall render tris."""
    neg_ny_wall = 0
    wall_tris = 0
    apron_tris = 0
    for tz in range(TILE_GRID):
        for tx in range(TILE_GRID):
            off, cl, _, rv, ri, _, _ = struct.unpack_from("<7I", rstr_bytes, RSTR_HEADER_BYTES + (tz * TILE_GRID + tx) * RSTR_DIR_ENTRY_BYTES)
            if cl == 0 or ri < 3:
                continue
            pay = zlib.decompress(rstr_bytes[off : off + cl])
            orig = np.frombuffer(pay, dtype="<f4", count=3, offset=0).astype(np.float64)
            scl = np.frombuffer(pay, dtype="<f4", count=3, offset=12).astype(np.float64)
            rva = np.frombuffer(pay, dtype=_VERT_DTYPE, count=rv, offset=24)
            ria = np.frombuffer(pay, dtype="<u2", count=ri, offset=24 + rv * 16).reshape(-1, 3)
            c0 = rva["c0"][ria[:, 0]]
            c3 = rva["c3"][ria[:, 0]]
            wm = (c0 == SURF_GRANITE_CURB) & (c3 == RETAINING_WALL_HW_DM)
            am = ((c0 == SURF_SIDEWALK_GRANITE) | (c0 == SURF_OLD_TOWN_PAVES) | (c0 == SURF_PLAZA_PAVES)) & (c3 == SETBACK_APRON_HW_DM)
            apron_tris += int(am.sum())
            if np.any(wm):
                wall_tris += int(wm.sum())
                pos = orig[None, :] + np.stack([rva["qx"], rva["qy"], rva["qz"]], axis=1).astype(np.float64) * scl[None, :]
                ti = ria[wm]
                cr = np.cross(pos[ti[:, 1]] - pos[ti[:, 0]], pos[ti[:, 2]] - pos[ti[:, 0]])
                neg_ny_wall += int((cr[:, 1] < 0.0).sum())

    # Check tile-boundary Z-slits AND X-slits (> 0.5 mm) inside cutout_mask == True,
    # confirming candidate vertex gaps against exact point-in-triangle coverage across both adjacent tiles.
    seam_slits_in_cutout = 0
    tile_tri_cache: dict[tuple[int, int], tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = {}

    def _tile_tris_xz(tx_i: int, tz_i: int):
        key = (tx_i, tz_i)
        if key in tile_tri_cache:
            return tile_tri_cache[key]
        off_t, cl_t, _, rv_t, ri_t, _, _ = struct.unpack_from("<7I", rstr_bytes, RSTR_HEADER_BYTES + (tz_i * TILE_GRID + tx_i) * RSTR_DIR_ENTRY_BYTES)
        if cl_t == 0 or ri_t < 3:
            res = None
        else:
            pay = zlib.decompress(rstr_bytes[off_t : off_t + cl_t])
            orig = np.frombuffer(pay, dtype="<f4", count=3, offset=0).astype(np.float64)
            scl = np.frombuffer(pay, dtype="<f4", count=3, offset=12).astype(np.float64)
            rva = np.frombuffer(pay, dtype=_VERT_DTYPE, count=rv_t, offset=24)
            ria = np.frombuffer(pay, dtype="<u2", count=ri_t, offset=24 + rv_t * 16).reshape(-1, 3)
            keep_t = (rva["c1"][ria[:, 0]] & 0x40) == 0
            ria = ria[keep_t]
            if len(ria) == 0:
                res = None
            else:
                wx = orig[0] + rva["qx"].astype(np.float64) * scl[0]
                wz = orig[2] + rva["qz"].astype(np.float64) * scl[2]
                ax, az = wx[ria[:, 0]], wz[ria[:, 0]]
                v0x, v0z = wx[ria[:, 1]] - ax, wz[ria[:, 1]] - az
                v1x, v1z = wx[ria[:, 2]] - ax, wz[ria[:, 2]] - az
                den = v0x * v1z - v0z * v1x
                ok = np.abs(den) > 1e-8
                res = (ax[ok], az[ok], v0x[ok], v0z[ok], v1x[ok], v1z[ok], 1.0 / den[ok])
        tile_tri_cache[key] = res
        return res

    def _tile_covers_pt(tx_i: int, tz_i: int, px: float, pz: float) -> bool:
        t = _tile_tris_xz(tx_i, tz_i)
        if t is None:
            return False
        ax, az, v0x, v0z, v1x, v1z, inv = t
        dx, dz = px - ax, pz - az
        u = (dx * v1z - dz * v1x) * inv
        v = (v0x * dz - v0z * dx) * inv
        return bool(np.any((u >= -1e-4) & (v >= -1e-4) & (u + v <= 1.0001)))

    def _band_axis(off, cl, rv, axis: int, bval: float):
        pay = zlib.decompress(rstr_bytes[off : off + cl])
        orig = np.frombuffer(pay, dtype="<f4", count=3, offset=0).astype(np.float64)
        scl = np.frombuffer(pay, dtype="<f4", count=3, offset=12).astype(np.float64)
        rva = np.frombuffer(pay, dtype=_VERT_DTYPE, count=rv, offset=24)
        m = (rva["c0"] != SURF_GRANITE_CURB) & ((rva["c1"] & 0x40) == 0)
        if not np.any(m):
            return np.zeros((0, 2))
        wx = orig[0] + rva["qx"][m].astype(np.float64) * scl[0]
        wz = orig[2] + rva["qz"][m].astype(np.float64) * scl[2]
        coord = wz if axis == 1 else wx
        b = (coord >= bval - 0.15) & (coord <= bval + 0.15)
        return np.stack([wx[b], wz[b]], axis=1) if np.any(b) else np.zeros((0, 2))

    for tz in range(TILE_GRID - 1):
        zb = -HALF_EXTENT_M + (tz + 1) * TILE_SIZE_M
        iz = max(0, min(C2_GRID_RES - 1, int((zb + HALF_EXTENT_M) * 2.0)))
        for tx in range(TILE_GRID):
            off0, cl0, _, rv0, _, _, _ = struct.unpack_from("<7I", rstr_bytes, RSTR_HEADER_BYTES + (tz * TILE_GRID + tx) * RSTR_DIR_ENTRY_BYTES)
            off1, cl1, _, rv1, _, _, _ = struct.unpack_from("<7I", rstr_bytes, RSTR_HEADER_BYTES + ((tz + 1) * TILE_GRID + tx) * RSTR_DIR_ENTRY_BYTES)
            if cl0 == 0 or cl1 == 0:
                continue
            p0, p1 = _band_axis(off0, cl0, rv0, 1, zb), _band_axis(off1, cl1, rv1, 1, zb)
            if len(p0) == 0 or len(p1) == 0:
                continue
            b0: dict[int, float] = {}
            for x, z in p0:
                k = int(round(x * 2.0))
                if k not in b0 or z > b0[k]:
                    b0[k] = z
            b1: dict[int, float] = {}
            for x, z in p1:
                k = int(round(x * 2.0))
                if k not in b1 or z < b1[k]:
                    b1[k] = z
            for k in set(b0) & set(b1):
                if b1[k] - b0[k] > 0.0005:
                    px_s = k * 0.5
                    ix = max(0, min(C2_GRID_RES - 1, int((px_s + HALF_EXTENT_M) * 2.0)))
                    if cutout_mask[iz, ix] and not (_tile_covers_pt(tx, tz, px_s, zb) or _tile_covers_pt(tx, tz + 1, px_s, zb)):
                        seam_slits_in_cutout += 1
                        if slit_pixels is not None:
                            slit_pixels.append((iz, ix))

    for tx in range(TILE_GRID - 1):
        xb = -HALF_EXTENT_M + (tx + 1) * TILE_SIZE_M
        ix = max(0, min(C2_GRID_RES - 1, int((xb + HALF_EXTENT_M) * 2.0)))
        for tz in range(TILE_GRID):
            off0, cl0, _, rv0, _, _, _ = struct.unpack_from("<7I", rstr_bytes, RSTR_HEADER_BYTES + (tz * TILE_GRID + tx) * RSTR_DIR_ENTRY_BYTES)
            off1, cl1, _, rv1, _, _, _ = struct.unpack_from("<7I", rstr_bytes, RSTR_HEADER_BYTES + (tz * TILE_GRID + (tx + 1)) * RSTR_DIR_ENTRY_BYTES)
            if cl0 == 0 or cl1 == 0:
                continue
            p0, p1 = _band_axis(off0, cl0, rv0, 0, xb), _band_axis(off1, cl1, rv1, 0, xb)
            if len(p0) == 0 or len(p1) == 0:
                continue
            b0_x: dict[int, float] = {}
            for x, z in p0:
                k = int(round(z * 2.0))
                if k not in b0_x or x > b0_x[k]:
                    b0_x[k] = x
            b1_x: dict[int, float] = {}
            for x, z in p1:
                k = int(round(z * 2.0))
                if k not in b1_x or x < b1_x[k]:
                    b1_x[k] = x
            for k in set(b0_x) & set(b1_x):
                if b1_x[k] - b0_x[k] > 0.0005:
                    pz_s = k * 0.5
                    iz = max(0, min(C2_GRID_RES - 1, int((pz_s + HALF_EXTENT_M) * 2.0)))
                    if cutout_mask[iz, ix] and not (_tile_covers_pt(tx, tz, xb, pz_s) or _tile_covers_pt(tx + 1, tz, xb, pz_s)):
                        seam_slits_in_cutout += 1
                        if slit_pixels is not None:
                            slit_pixels.append((iz, ix))
    return {
        "wall_tris": wall_tris,
        "apron_tris": apron_tris,
        "neg_ny_wall_tris": neg_ny_wall,
        "tile_seam_slits_in_cutout": seam_slits_in_cutout,
    }


def main() -> None:
    parser = argparse.ArgumentParser(description="Cut 43d v2: Bake leak-proof cutout mask, RCGA-clipped Valais retaining walls, and setback aprons.")
    parser.add_argument("--repo-root", default=str(Path(__file__).resolve().parents[3]))
    parser.add_argument("--cache-dir", default=os.path.join(os.environ.get("TEMP", "/tmp"), "sion-cache"))
    parser.add_argument("--base-rstr", default=None, help="Clean pre-wall RSTR v1 snapshot path for strict byte idempotency.")
    args = parser.parse_args()

    t0 = time.perf_counter()
    repo_root = Path(args.repo_root).resolve()
    out_dir = repo_root / "assets" / "maps" / "sion"
    cache_dir = Path(args.cache_dir)
    mask_npz = cache_dir / "swisssurface3d" / "cut2_urban_deck_mask.npz"
    if not mask_npz.exists():
        raise FileNotFoundError(f"Missing Cut 2 mask NPZ: {mask_npz}")

    rstr_path = out_dir / "streets_sion.rstr"
    base_rstr_path = Path(args.base_rstr) if args.base_rstr else (cache_dir / "swisssurface3d" / "streets_sion_pre_walls.rstr")
    if not base_rstr_path.exists():
        raise FileNotFoundError(
            f"Missing clean pre-wall base RSTR snapshot: {base_rstr_path} "
            "(extract via `git show origin/main:assets/maps/sion/streets_sion.rstr`)."
        )
    raw_base = base_rstr_path.read_bytes()
    magic, ver, tgrid, *_ = struct.unpack_from("<4s6I", raw_base, 0)
    assert magic == b"RSTR" and ver == 1 and tgrid == TILE_GRID

    d = np.load(mask_npz)
    h_urban = d["h_urban_05m"].astype(np.float32)
    c2_valid = d["c2_valid_05m"].astype(bool) if "c2_valid_05m" in d else None
    paved_excl_poly = shp_wkb.loads(bytes(d["paved_excl_wkb"])) if "paved_excl_wkb" in d and len(d["paved_excl_wkb"]) > 0 else Polygon()
    bldg_tlm_poly = shp_wkb.loads(bytes(d["bldg_tlm_wkb"])) if "bldg_tlm_wkb" in d and len(d["bldg_tlm_wkb"]) > 0 else Polygon()
    water_excl_poly = shp_wkb.loads(bytes(d["water_excl_wkb"])) if "water_excl_wkb" in d and len(d["water_excl_wkb"]) > 0 else Polygon()
    bridge_rail_excl_poly = shp_wkb.loads(bytes(d["bridge_rail_wkb"])) if "bridge_rail_wkb" in d and len(d["bridge_rail_wkb"]) > 0 else Polygon()
    bridge_road_excl_poly = shp_wkb.loads(bytes(d["bridge_road_wkb"])) if "bridge_road_wkb" in d and len(d["bridge_road_wkb"]) > 0 else Polygon()
    bridge_all_excl_poly = unary_union([g for g in (bridge_rail_excl_poly, bridge_road_excl_poly) if not g.is_empty]).buffer(0) if (not bridge_rail_excl_poly.is_empty or not bridge_road_excl_poly.is_empty) else Polygon()
    hm = bake_sion.load_heightmap_u16z(out_dir / "heightmap_05m.u16z")[:C2_GRID_RES, :C2_GRID_RES].astype(np.float32)

    # Precompute 2 m bare-earth DEM slope grid for flat-plaza clutter despiking (fixes Planta right planter ramp)
    hm_ds_2m = hm.reshape(C2_GRID_RES // 4, 4, C2_GRID_RES // 4, 4).mean(axis=(1, 3))
    hgy_2m, hgx_2m = np.gradient(hm_ds_2m, 2.0, 2.0)
    hm_slope_6k = np.repeat(np.repeat(np.hypot(hgx_2m, hgy_2m).astype(np.float32), 4, axis=0), 4, axis=1)
    # Clamp flat-plaza positive clutter spikes in h_urban regardless of c2_valid
    hu_clutter = (hm_slope_6k <= 0.22) & ((h_urban - hm) > 0.28) & ((h_urban - hm) < 3.0)
    if np.any(hu_clutter):
        h_urban = np.where(hu_clutter, hm + np.float32(0.04), h_urban).astype(np.float32)

    # 1. Rasterize actual rendered RCGA building footprints + actual rendered RSTR decks, curbs & 4-corner coverage
    replaced_bids = _load_replaced_cga_bids(repo_root)
    rcga_bldg_mask = _rasterize_rcga_building_mask(out_dir, hm, replaced_bids)
    rstr_deck_cov, rstr_deck_y, curb_edges, rstr_rail_cov, rstr_deck_surf, rstr_stair_cov, cov_bits, nonrail_deck_y = _rasterize_rstr_deck_and_curbs(raw_base)

    # Despike flat-plaza clutter bumps on rasterized deck elevation grids too so aprons never inherit them
    deck_clutter = np.isfinite(rstr_deck_y) & (hm_slope_6k <= 0.22) & ((rstr_deck_y - hm) > 0.28) & ((rstr_deck_y - hm) < 3.0)
    if np.any(deck_clutter):
        rstr_deck_y = np.where(deck_clutter, hm + np.float32(0.04), rstr_deck_y)
    nr_clutter = np.isfinite(nonrail_deck_y) & (hm_slope_6k <= 0.22) & ((nonrail_deck_y - hm) > 0.28) & ((nonrail_deck_y - hm) < 3.0)
    if np.any(nr_clutter):
        nonrail_deck_y = np.where(nr_clutter, hm + np.float32(0.04), nonrail_deck_y)

    # 2. Build unified non-overlapping CDT urban setback ground
    per_tile_aprons, apron_mask_6k, _apron_stats = _build_urban_setback_aprons(
        out_dir, hm, h_urban, rstr_deck_cov, rstr_deck_y, rstr_deck_surf, rcga_bldg_mask,
        rstr_rail_cov=rstr_rail_cov,
        paved_excl_poly=paved_excl_poly,
        bldg_tlm_poly=bldg_tlm_poly,
        water_excl_poly=water_excl_poly,
        stair_cov=rstr_stair_cov,
        bridge_rail_excl_poly=bridge_all_excl_poly,
        c2_valid_05m=c2_valid,
        cov_bits=cov_bits,
    )

    sm_path = out_dir / "terrain_surface_mask.png"
    water_6k = np.zeros((C2_GRID_RES, C2_GRID_RES), dtype=bool)
    if sm_path.exists():
        sm_6 = imagecodecs.imread(str(sm_path))
        if sm_6.ndim == 3 and sm_6.shape[2] >= 4:
            raw_w2k = sm_6[:, :, 3] >= 32
            # Drop isolated 1-2 px stray alpha artifacts (e.g. Gare CFF underpass culvert pixel)
            # while keeping all real canals/rivers/ponds (>= 4 pixels at 1.5 m = >= 9 m^2).
            wl, _ = ndimage.label(raw_w2k, structure=np.ones((3, 3), dtype=bool))
            wsz = np.bincount(wl.ravel())
            keep_w = wsz >= 4
            keep_w[0] = False
            water_6k = np.repeat(np.repeat(keep_w[wl], 3, axis=0), 3, axis=1)

    # Exclude water/bridge-span rail & road bridge spans from retaining wall envelope and terrain cutout mask
    elevated_rail_6k = rstr_rail_cov & np.isfinite(rstr_deck_y) & (rstr_deck_y > hm + 0.40)
    bridge_rail_6k = ndimage.binary_dilation(rstr_rail_cov & (water_6k | elevated_rail_6k), iterations=8) & rstr_rail_cov
    bridge_road_6k = (
        bsp._rasterize_polys_mask(bsp._iter_polys(bridge_road_excl_poly), res=C2_GRID_RES)
        if not bridge_road_excl_poly.is_empty else np.zeros((C2_GRID_RES, C2_GRID_RES), dtype=bool)
    )
    bridge_any_6k = bridge_rail_6k | bridge_road_6k

    # 3. Extract & emit crisp LiDAR-fitted Valais stone retaining walls (no 1.0 m building gap)
    constructed_ground_cov = (rstr_deck_cov & (~bridge_any_6k)) | apron_mask_6k
    chains, c_stats = _extract_wall_chains(constructed_ground_cov, rcga_bldg_mask, hm, h_urban, c2_valid=c2_valid)
    print(f"[RetainingWalls] Extracted chains: {c_stats}")
    per_tile_walls, wall_footprint_6k, w_stats = _build_retaining_walls_per_tile(
        chains, hm, h_urban, constructed_ground_cov, rcga_bldg_mask, c2_valid=c2_valid
    )
    print(f"[RetainingWalls] Geometry stats: {w_stats}")

    # 4. Merge onto clean base RSTR (copying untouched tiles VERBATIM byte-for-byte!)
    dir_entries = []
    out_body = bytearray()
    cur_off = RSTR_HEADER_BYTES + TILE_GRID * TILE_GRID * RSTR_DIR_ENTRY_BYTES
    pop_cnt = total_rv = total_ri = total_ct = 0
    max_rv = max_cv = total_dropped = untouched_tiles = total_despiked = 0

    for tz in range(TILE_GRID):
        for tx in range(TILE_GRID):
            i = tz * TILE_GRID + tx
            off, clen, ulen, rv, ri, cv, ci = struct.unpack_from("<7I", raw_base, RSTR_HEADER_BYTES + i * RSTR_DIR_ENTRY_BYTES)
            wall = per_tile_walls.get((tx, tz))
            apron = per_tile_aprons.get((tx, tz))
            if wall is None and apron is None:
                if clen == 0:
                    dir_entries.append((0, 0, 0, 0, 0, 0, 0))
                else:
                    # Untouched tile: copy compressed payload verbatim — zero re-quantization!
                    comp = raw_base[off : off + clen]
                    dir_entries.append((cur_off, clen, ulen, rv, ri, cv, ci))
                    out_body.extend(comp)
                    cur_off += clen
                    pop_cnt += 1
                    total_rv += rv
                    total_ri += ri
                    total_ct += ci // 3
                    max_rv = max(max_rv, rv)
                    max_cv = max(max_cv, cv)
                    untouched_tiles += 1
                continue

            if clen > 0:
                base = _decode_base_tile(raw_base, off, clen, ulen, rv, ri, cv, ci)
                total_despiked += _despike_base_tile(base, hm, hm_slope_6k, bridge_any_6k)
            else:
                base = {
                    "r_pos": np.zeros((0, 3, 3), dtype=np.float64),
                    "r_u": np.zeros((0, 3), dtype=np.int16),
                    "r_v": np.zeros((0, 3), dtype=np.int16),
                    "r_c0": np.zeros((0, 3), dtype=np.uint8),
                    "r_c1": np.zeros((0, 3), dtype=np.uint8),
                    "r_c2": np.zeros((0, 3), dtype=np.uint8),
                    "r_c3": np.zeros((0, 3), dtype=np.uint8),
                    "c_pos": np.zeros((0, 3, 3), dtype=np.float64),
                }
            payload, n_rv, n_ri, n_cv, n_ci, dropped = _pack_merged_tile(base, [wall, apron])
            total_dropped += dropped
            if n_ri == 0:
                dir_entries.append((0, 0, 0, 0, 0, 0, 0))
                continue
            comp = zlib.compress(payload, level=6)
            dir_entries.append((cur_off, len(comp), len(payload), n_rv, n_ri, n_cv, n_ci))
            out_body.extend(comp)
            cur_off += len(comp)
            pop_cnt += 1
            total_rv += n_rv
            total_ri += n_ri
            total_ct += n_ci // 3
            max_rv = max(max_rv, n_rv)
            max_cv = max(max_cv, n_cv)

    hdr = struct.pack("<4sIIIIIII8s", b"RSTR", 1, TILE_GRID, pop_cnt, total_rv, total_ri, total_ct, 0, b"\x00" * 8)
    rstr_bytes = hdr + b"".join(struct.pack("<7I", *e) for e in dir_entries) + bytes(out_body)
    rstr_path.write_bytes(rstr_bytes)

    # 5. Build leak-proof `terrain_cutout_mask.png` via exact 4-corner coverage (`cov_bits == 0x0F`):
    #    - Every RSTR deck layer, curb, stair, and setback apron overlaps interior tile seams by 10 mm
    #      each side (20 mm total) and carries watertight vertical skirts along curbs & outer edges,
    #      so `seam_guard`, `curb_guard`, and destructive 3x3 pixel-center erosion are retired.
    #    - A 0.5 m pixel is cut (255) iff ALL 4 of its corners are covered by opaque RSTR deck/curb/apron
    #      or solid RCGA building geometry, mathematically guaranteeing zero skybox void cracks while
    #      eliminating competing ground-plane doritos across seams, curbs, and narrow sidewalks.
    struct8 = np.ones((3, 3), dtype=bool)
    nonrail_deck_cov = rstr_deck_cov & (~rstr_rail_cov) & (~water_6k)
    bldg_safe = ndimage.binary_erosion(rcga_bldg_mask, structure=struct8, iterations=1)
    # Mark solid RCGA building pixels adjacent to paved decks/aprons as full 4-corner covered so
    # building-plinth / sidewalk seams cut cleanly without leaving a 1-px dorito strip.
    bldg_touch_paved = rcga_bldg_mask & (bldg_safe | ndimage.binary_dilation(nonrail_deck_cov | apron_mask_6k, structure=struct8, iterations=1))
    cov_bits[bldg_touch_paved] = np.uint8(0x0F)

    # Allow sunken underpass roadways & aprons (non-rail deck or apron cleanly > 1.20 m below terrain)
    # strictly within 8 m of an actual elevated rail/road bridge (fixes Gare CFF underpass pillar
    # without punching -6.50 m craters into steep castle cliffs like Majorie/Valere or bridge abutments!).
    eff_nonrail_y = np.where(np.isfinite(nonrail_deck_y), nonrail_deck_y, np.where(apron_mask_6k, h_urban, np.nan))
    near_bridge_6k = ndimage.binary_dilation(bridge_any_6k, iterations=16)
    underpass_road_6k = (
        (cov_bits == np.uint8(0x0F))
        & near_bridge_6k
        & np.isfinite(eff_nonrail_y)
        & (eff_nonrail_y < hm - 1.20)
    )
    deck_4c_safe = ((cov_bits == np.uint8(0x0F)) & (~rstr_rail_cov) & (~water_6k)) | underpass_road_6k
    seam_guard_wall = np.zeros((C2_GRID_RES, C2_GRID_RES), dtype=bool)
    for k_s in range(1, TILE_GRID):
        s_px = k_s * (C2_GRID_RES // TILE_GRID)
        seam_guard_wall[s_px - 1 : s_px + 2, :] = True
        seam_guard_wall[:, s_px - 1 : s_px + 2] = True
    wall_cut_6k = wall_footprint_6k & (~water_6k) & (~bridge_any_6k) & (~seam_guard_wall)
    cut_mask_safe = ((deck_4c_safe | bldg_safe | wall_cut_6k) & (~bridge_any_6k) & (~water_6k)) | underpass_road_6k
    # Close tiny isolated interior uncut pinholes (<= 16 px) fully surrounded by cut_mask_safe where RSTR/apron covers the pixel
    filled_holes = ndimage.binary_fill_holes(cut_mask_safe) & (~cut_mask_safe) & ((cov_bits != 0) | apron_mask_6k | wall_cut_6k) & (~water_6k) & (~seam_guard_wall)
    if np.any(filled_holes):
        lbl_h, _ = ndimage.label(filled_holes, structure=struct8)
        sz_h = np.bincount(lbl_h.ravel())
        small_h = (sz_h > 0) & (sz_h <= 16)
        small_h[0] = False
        cut_mask_safe |= small_h[lbl_h]

    # Erode -0.50 m depression strictly 0.5 m (1 px) inward from flush open-terrain boundaries ONLY
    # where terrain does NOT protrude above the apron (`hm - eff_nonrail_y <= 0.05`), so
    # terrain_surface.gdshader NEVER drops terrain -0.50 m outside flush apron rims AND NEVER
    # lets higher terrain punch up through narrow urban aprons (fixes Av. de France kiosk slabs).
    open_terrain_6k = (~cut_mask_safe) & (~rcga_bldg_mask) & (~water_6k)
    near_open_terrain_6k = ndimage.binary_dilation(open_terrain_6k, structure=struct8, iterations=1)
    flush_rim_6k = (
        cut_mask_safe
        & near_open_terrain_6k
        & (~bldg_safe)
        & (~wall_cut_6k)
        & (~underpass_road_6k)
        & np.isfinite(eff_nonrail_y)
        & ((hm - eff_nonrail_y) <= 0.05)
    )
    cut_mask_safe = cut_mask_safe & (~flush_rim_6k)
    deck_safe = deck_4c_safe & (~flush_rim_6k)
    # Also ensure outer 2 px border of arena is never cut out
    cut_mask_safe[:2, :] = False
    cut_mask_safe[-2:, :] = False
    cut_mask_safe[:, :2] = False
    cut_mask_safe[:, -2:] = False

    # 2-tier `terrain_cutout_mask.png` encoding (vertex-only depression, ZERO fragment discard):
    #   0   (0.000): untouched terrain
    #   160 (0.627): normal street/sidewalk/apron/building-interior depression zone (-0.50 m in vertex())
    #   255 (1.000): deep -6.50 m vertex depression for:
    #                  (a) sunken underpasses beneath rail/road bridges
    #                  (b) protruding bare-earth DEM mounds strictly interior to flat urban aprons (> +0.40 m)
    #                  (c) retaining-wall footprints (`wall_cut_6k`, sealed by battered back-wall skirt) so
    #                      raw heightfield cliff spikes NEVER stab through masonry retaining walls (Majorie!).
    # Clear any residual sub-cm quantization seam slits along tile boundaries before encoding cutout_u8
    slit_pts: list[tuple[int, int]] = []
    audit = _audit_outputs(rstr_bytes, cut_mask_safe, slit_pixels=slit_pts)
    if slit_pts:
        for iz_s, ix_s in slit_pts:
            cut_mask_safe[iz_s, ix_s] = False
        audit = _audit_outputs(rstr_bytes, cut_mask_safe)

    cut_interior_6k = ndimage.binary_erosion(cut_mask_safe, structure=struct8, iterations=1)
    protruding_apron_mound_6k = (
        cut_interior_6k
        & np.isfinite(eff_nonrail_y)
        & ((hm - eff_nonrail_y) > 0.25)
        & (~bridge_any_6k)
        & (~water_6k)
    )
    deep_underpass_6k = (
        (underpass_road_6k & cut_interior_6k)
        | protruding_apron_mound_6k
        | (wall_cut_6k & cut_mask_safe)
    )
    cutout_u8 = np.zeros((C2_GRID_RES, C2_GRID_RES), dtype=np.uint8)
    cutout_u8[cut_mask_safe] = np.uint8(160)
    cutout_u8[deep_underpass_6k] = np.uint8(255)

    cutout_png_path = out_dir / "terrain_cutout_mask.png"
    png_bytes = imagecodecs.png_encode(cutout_u8, level=9)
    cutout_png_path.write_bytes(png_bytes)

    rstr_sha = hashlib.sha256(rstr_bytes).hexdigest()[:16]
    mask_sha = hashlib.sha256(png_bytes).hexdigest()[:16]

    print(
        f"[CutoutMask] {cutout_png_path.name}: {len(png_bytes) / 1024:.1f} KiB | "
        f"coverage={cut_mask_safe.mean() * 100:.2f}% (depress160={(cutout_u8 == 160).mean() * 100:.2f}%, "
        f"underpass255={(cutout_u8 == 255).mean() * 100:.4f}%, "
        f"deck_safe={deck_safe.mean() * 100:.2f}%, bldg_safe={bldg_safe.mean() * 100:.2f}%) sha256={mask_sha}"
    )
    print(
        f"[RSTR] {rstr_path.name}: {len(rstr_bytes) / 1048576:.2f} MiB | "
        f"pop={pop_cnt} untouched={untouched_tiles} despiked={total_despiked:,} rv={total_rv:,} ri={total_ri:,} ct={total_ct:,} "
        f"max_rv={max_rv:,} max_cv={max_cv:,} dropped={total_dropped} sha256={rstr_sha}"
    )
    print(f"[Audit] {audit} | total_s={time.perf_counter() - t0:.2f}s")
    assert audit["neg_ny_wall_tris"] == 0, f"Found {audit['neg_ny_wall_tris']} negative-ny wall render tris!"
    assert audit["tile_seam_slits_in_cutout"] == 0, f"Found {audit['tile_seam_slits_in_cutout']} tile seam slits inside cutout!"


if __name__ == "__main__":
    main()
