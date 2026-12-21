#!/usr/bin/env python3
"""
Offline Swiss Topographic Tactical Minimap Baker for Sion (Cut 56).

Reads the real Sion substrate directly from assets/maps/sion/:
  - heightmap_05m.u16z       (RDHM v2, 6145x6145 0.5m DEM -> NW hillshade + 10m/50m contours)
  - terrain_surface_mask.png (2048x2048 RGBA: R=rock, G=grass, B=asphalt, A=water)
  - terrain_veg_density.png  (2048x2048 RGBA: shrub/canopy/valid)
  - streets_sion.rstr        (RSTR v1: asphalt, Old Town cobbles, plazas, sidewalks, roundabouts, rail, stadium pitch)
  - tracks_sion.rdtk         (RDTK v1: SBB rail corridors with crosstie hatch marks)
  - trees_sion.bin           (RDTR v1: 6,500 real tree canopies for subtle embankment/park stipple)
  - buildings_cga.bin        (RCGB v2: building names, micro_zone, arch_style, groundY/roofY)
  - tiles/city_*.rcga        (RCGA v1: exact polygonal roof/floor/wall silhouettes + roof facet normals)

Produces:
  - assets/maps/sion/sion_tactical_map.png (2048x2048 RGB PNG, <= 2.5 MiB)
    Coordinate convention matches TacticalRadarMath & metadata.json:
      row 0 = North (Z = -1536), row H-1 = South (Z = +1536)
      col 0 = West  (X = -1536), col W-1 = East  (X = +1536)
"""

from __future__ import annotations

import argparse
import struct
import time
import zlib
from pathlib import Path

import imagecodecs
import numpy as np
from scipy import ndimage

# Arena bounds (matching metadata.json sizeMeters = 3072.0)
HALF_EXTENT_M = 1536.0
WORLD_SIZE_M = 3072.0
TILE_GRID = 16
TILE_SIZE_M = 192.0

# RSTR surfaceClass enum (exact bake_sion_streets_planar.py contract)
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
FEAT_DASHED_CENTERLINE = 1 << 4
FEAT_ROUNDABOUT_MARKING = 1 << 7

# RCGB CgaZoneKind / CgaMicroZone / CgaArchStyle
ZONE_PLINTH = 0
ZONE_WALL_BAY = 1
ZONE_FLOOR_SLAB = 2
ZONE_INTERIOR_CORE = 3
ZONE_ROOF_SEGMENT = 4

MZ_OLD_TOWN = 0
MZ_FORTRESS = 5
MZ_CIVIC = 6
MZ_MODERN_COMMERCIAL = 7

# Palette tuned directly to client/Hud.cs (crisp low-to-medium luminance so bright blips pop effortlessly)
# All colors in sRGB [0..1] float32.
COL_BASE_VALLEY = np.array([0.072, 0.098, 0.080], dtype=np.float32)      # #121914 dark olive charcoal
COL_BASE_GRASS = np.array([0.092, 0.132, 0.092], dtype=np.float32)       # #172217 meadow / vineyard tint
COL_BASE_ROCK = np.array([0.138, 0.158, 0.154], dtype=np.float32)        # #232827 alpine crag slate
COL_BASE_URBAN = np.array([0.095, 0.112, 0.106], dtype=np.float32)       # #181c1b urban ground

COL_SHADOW_TINT = np.array([0.032, 0.048, 0.044], dtype=np.float32)
COL_SUN_TINT = np.array([0.215, 0.258, 0.205], dtype=np.float32)

COL_WATER_DEEP = np.array([0.055, 0.175, 0.225], dtype=np.float32)       # #0e2d39 deep slate-teal
COL_WATER_SHALLOW = np.array([0.088, 0.242, 0.295], dtype=np.float32)    # #163e4b
COL_WATER_SHORE = np.array([0.235, 0.465, 0.525], dtype=np.float32)      # #3c7786 crisp shoreline

COL_CONTOUR_MINOR = np.array([0.265, 0.335, 0.260], dtype=np.float32)    # subtle olive-slate 10m
COL_CONTOUR_MAJOR = np.array([0.445, 0.525, 0.390], dtype=np.float32)    # crisp warm sage 50m

COL_GRID_MINOR = np.array([0.185, 0.252, 0.205], dtype=np.float32)
COL_GRID_MAJOR = np.array([0.275, 0.360, 0.285], dtype=np.float32)

COL_STADIUM_TURF = np.array([0.105, 0.245, 0.155], dtype=np.float32)
COL_STADIUM_LINE = np.array([0.320, 0.520, 0.380], dtype=np.float32)

COL_SIDEWALK = np.array([0.175, 0.198, 0.182], dtype=np.float32)
COL_PLAZA = np.array([0.225, 0.228, 0.195], dtype=np.float32)
COL_OLD_TOWN_PAVE = np.array([0.285, 0.248, 0.195], dtype=np.float32)    # warm-sand cobblestone
COL_ROUNDABOUT_ISLAND = np.array([0.112, 0.162, 0.120], dtype=np.float32)
COL_ROAD_CASING = np.array([0.036, 0.048, 0.042], dtype=np.float32)
COL_ROAD_LOCAL = np.array([0.215, 0.242, 0.226], dtype=np.float32)
COL_ROAD_ARTERIAL = np.array([0.295, 0.325, 0.304], dtype=np.float32)
COL_ROAD_MARKING = np.array([0.455, 0.490, 0.452], dtype=np.float32)

COL_RAIL_BALLAST = np.array([0.115, 0.128, 0.132], dtype=np.float32)
COL_RAIL_TIE = np.array([0.295, 0.325, 0.335], dtype=np.float32)
COL_RAIL_STEEL = np.array([0.475, 0.520, 0.535], dtype=np.float32)

COL_WALL_STONE = np.array([0.275, 0.285, 0.250], dtype=np.float32)       # dry vineyard walls

COL_TREE_SHADOW = np.array([0.035, 0.052, 0.040], dtype=np.float32)
COL_TREE_CANOPY = np.array([0.122, 0.192, 0.128], dtype=np.float32)

COL_BLDG_SHADOW = np.array([0.020, 0.028, 0.024], dtype=np.float32)
COL_BLDG_EDGE = np.array([0.490, 0.575, 0.495], dtype=np.float32)
COL_BLDG_EDGE_TALL = np.array([0.620, 0.715, 0.620], dtype=np.float32)

# Hero landmark accent (warm architectural amber-ochre harmonized with HUD GoldCol #e6b838)
COL_HERO_FILL = np.array([0.445, 0.335, 0.165], dtype=np.float32)
COL_HERO_LIT = np.array([0.615, 0.472, 0.232], dtype=np.float32)
COL_HERO_EDGE = np.array([0.885, 0.695, 0.305], dtype=np.float32)


def load_rdhm_v2(path: Path) -> np.ndarray:
    """Decode rdhm_v2 (.u16z) into float32 (gridRes, gridRes) elevation in meters."""
    raw = path.read_bytes()
    magic, ver, grid_res, min_y, scale, _raw_len = struct.unpack_from("<4sIIffI", raw, 0)
    if magic != b"RDHM" or ver != 2:
        raise RuntimeError(f"Unsupported heightmap format in {path}")
    payload = zlib.decompress(raw[24:])
    zz = np.frombuffer(payload, dtype="<u2").reshape(grid_res, grid_res)
    diff = ((zz.astype(np.int32) >> 1) ^ -(zz.astype(np.int32) & 1)).astype(np.int64)
    col0 = np.cumsum(diff[:, 0]) & 0xFFFF
    q = np.empty((grid_res, grid_res), dtype=np.int64)
    q[:, 0] = col0
    q[:, 1:] = (col0[:, None] + np.cumsum(diff[:, 1:], axis=1)) & 0xFFFF
    return (min_y + q.astype(np.float32) * scale).astype(np.float32)


def downsample_box_to(arr: np.ndarray, out_res: int) -> np.ndarray:
    """Area-average 2D array down to (out_res, out_res) via bilinear/block resampling."""
    h, w = arr.shape[:2]
    if h == out_res and w == out_res:
        return arr.astype(np.float32, copy=False)
    # 6145 -> 6144 -> 2048 clean 3x3 box average for heightmap_05m.u16z!
    if h == 6145 and out_res == 2048:
        return arr[:6144, :6144].reshape(2048, 3, 2048, 3).mean(axis=(1, 3)).astype(np.float32)
    coords_y = np.linspace(0, h - 1, out_res, dtype=np.float32)
    coords_x = np.linspace(0, w - 1, out_res, dtype=np.float32)
    yy, xx = np.meshgrid(coords_y, coords_x, indexing="ij")
    if arr.ndim == 2:
        return ndimage.map_coordinates(arr.astype(np.float32), [yy, xx], order=1, mode="nearest")
    out = np.empty((out_res, out_res, arr.shape[2]), dtype=np.float32)
    for c in range(arr.shape[2]):
        out[:, :, c] = ndimage.map_coordinates(arr[:, :, c].astype(np.float32), [yy, xx], order=1, mode="nearest")
    return out


def world_to_px(x: np.ndarray, z: np.ndarray, res: int) -> tuple[np.ndarray, np.ndarray]:
    """Map arena XZ ([-1536, +1536]) to image pixel coordinates (col, row) matching metadata.json."""
    u = (x + HALF_EXTENT_M) / WORLD_SIZE_M
    v = (z + HALF_EXTENT_M) / WORLD_SIZE_M
    return u * (res - 1), v * (res - 1)


def rasterize_tris_id(
    tris_xz: np.ndarray,
    values: np.ndarray,
    canvas: np.ndarray,
    res: int,
    mode: str = "set",
) -> None:
    """
    Fast vectorized triangle rasterizer onto a 2D array `canvas` (res, res).
    `tris_xz`: float32 (N, 3, 2) in pixel coordinates (x=col, y=row).
    `values`:  array (N,) written where triangles cover pixel centers.
    `mode`:    'set' (overwrite), 'max' (keep max), or 'or' (bitwise OR).
    """
    if len(tris_xz) == 0:
        return
    p0x, p0y = tris_xz[:, 0, 0], tris_xz[:, 0, 1]
    p1x, p1y = tris_xz[:, 1, 0], tris_xz[:, 1, 1]
    p2x, p2y = tris_xz[:, 2, 0], tris_xz[:, 2, 1]

    min_x = np.clip(np.floor(np.minimum(np.minimum(p0x, p1x), p2x)).astype(np.int32), 0, res - 1)
    max_x = np.clip(np.ceil(np.maximum(np.maximum(p0x, p1x), p2x)).astype(np.int32), 0, res - 1)
    min_y = np.clip(np.floor(np.minimum(np.minimum(p0y, p1y), p2y)).astype(np.int32), 0, res - 1)
    max_y = np.clip(np.ceil(np.maximum(np.maximum(p0y, p1y), p2y)).astype(np.int32), 0, res - 1)

    # Vectorized fast-path ONLY for truly sub-pixel/1px triangles (no stippled polka-dot grid!)
    bw = max_x - min_x
    bh = max_y - min_y
    small = (bw == 0) & (bh == 0) & (max_x >= min_x) & (max_y >= min_y)
    if np.any(small):
        sx = min_x[small]
        sy = min_y[small]
        sv = values[small]
        if mode == "set":
            canvas[sy, sx] = sv
        elif mode == "max":
            np.maximum.at(canvas, (sy, sx), sv)
        else:
            np.bitwise_or.at(canvas, (sy, sx), sv)

    large_idx = np.nonzero((~small) & (max_x >= min_x) & (max_y >= min_y))[0]
    if len(large_idx) == 0:
        return

    # Pure vectorized chunked bbox rasterizer (zero Python per-triangle loop!)
    chunk_size = 32768
    for c0 in range(0, len(large_idx), chunk_size):
        ci = large_idx[c0 : c0 + chunk_size]
        px0, py0 = p0x[ci], p0y[ci]
        px1, py1 = p1x[ci].copy(), p1y[ci].copy()
        px2, py2 = p2x[ci].copy(), p2y[ci].copy()
        bx0, bx1 = min_x[ci], max_x[ci]
        by0, by1 = min_y[ci], max_y[ci]
        cv = values[ci]

        area = (px1 - px0) * (py2 - py0) - (px2 - px0) * (py1 - py0)
        flip = area < 0.0
        if np.any(flip):
            tx, ty = px1[flip].copy(), py1[flip].copy()
            px1[flip], py1[flip] = px2[flip], py2[flip]
            px2[flip], py2[flip] = tx, ty
            area = np.abs(area)
        keep = area > 1e-4
        if not np.any(keep):
            continue
        px0, py0, px1, py1, px2, py2 = px0[keep], py0[keep], px1[keep], py1[keep], px2[keep], py2[keep]
        bx0, bx1, by0, by1, cv = bx0[keep], bx1[keep], by0[keep], by1[keep], cv[keep]

        # Clamp pathological huge bboxes safely to exact sub-chunk loop only if > 24x24
        bw_c = bx1 - bx0 + 1
        bh_c = by1 - by0 + 1
        huge = (bw_c.astype(np.int64) * bh_c.astype(np.int64)) > 1024
        if np.any(huge):
            for hi in np.nonzero(huge)[0]:
                x0h, x1h = int(bx0[hi]), int(bx1[hi])
                y0h, y1h = int(by0[hi]), int(by1[hi])
                xs = np.arange(x0h, x1h + 1, dtype=np.float32)[None, :] + 0.5
                ys = np.arange(y0h, y1h + 1, dtype=np.float32)[:, None] + 0.5
                w0 = (px1[hi] - px0[hi]) * (ys - py0[hi]) - (py1[hi] - py0[hi]) * (xs - px0[hi])
                w1 = (px2[hi] - px1[hi]) * (ys - py1[hi]) - (py2[hi] - py1[hi]) * (xs - px1[hi])
                w2 = (px0[hi] - px2[hi]) * (ys - py2[hi]) - (py0[hi] - py2[hi]) * (xs - px2[hi])
                inside = (w0 >= -1e-3) & (w1 >= -1e-3) & (w2 >= -1e-3)
                if np.any(inside):
                    sub = canvas[y0h : y1h + 1, x0h : x1h + 1]
                    if mode == "set":
                        sub[inside] = cv[hi]
                    elif mode == "max":
                        np.maximum(sub, cv[hi], out=sub, where=inside)
                    else:
                        sub[inside] |= cv[hi]
            norm = ~huge
            if not np.any(norm):
                continue
            px0, py0, px1, py1, px2, py2 = px0[norm], py0[norm], px1[norm], py1[norm], px2[norm], py2[norm]
            bx0, bx1, by0, by1, cv = bx0[norm], bx1[norm], by0[norm], by1[norm], cv[norm]
            bw_c, bh_c = bw_c[norm], bh_c[norm]

        counts = bw_c.astype(np.int64) * bh_c.astype(np.int64)
        total_px = int(counts.sum())
        if total_px == 0:
            continue
        # Sub-batch so expanded pixel arrays stay tiny in L3 cache
        tri_starts = np.cumsum(counts) - counts
        local_idx = np.arange(total_px, dtype=np.int64)
        tri_id = np.repeat(np.arange(len(counts), dtype=np.int32), counts)
        rel = local_idx - tri_starts[tri_id]
        bw_r = bw_c[tri_id]
        gx_i = bx0[tri_id] + (rel % bw_r).astype(np.int32)
        gy_i = by0[tri_id] + (rel // bw_r).astype(np.int32)
        gx = gx_i.astype(np.float32) + 0.5
        gy = gy_i.astype(np.float32) + 0.5

        t0x, t0y = px0[tri_id], py0[tri_id]
        t1x, t1y = px1[tri_id], py1[tri_id]
        t2x, t2y = px2[tri_id], py2[tri_id]
        w0 = (t1x - t0x) * (gy - t0y) - (t1y - t0y) * (gx - t0x)
        w1 = (t2x - t1x) * (gy - t1y) - (t2y - t1y) * (gx - t1x)
        w2 = (t0x - t2x) * (gy - t2y) - (t0y - t2y) * (gx - t2x)
        inside = (w0 >= -1e-3) & (w1 >= -1e-3) & (w2 >= -1e-3)
        if not np.any(inside):
            continue
        ix = gx_i[inside]
        iy = gy_i[inside]
        iv = cv[tri_id[inside]]
        if mode == "set":
            canvas[iy, ix] = iv
        elif mode == "max":
            np.maximum.at(canvas, (iy, ix), iv)
        else:
            np.bitwise_or.at(canvas, (iy, ix), iv)


def load_rcgb_metadata(cga_bin_path: Path) -> dict[int, dict]:
    """Decode RCGB v2 building catalog metadata keyed by building_id."""
    raw = cga_bin_path.read_bytes()
    magic, ver, bc, zc, _tg, _tsz, _sha, _flags, _ulen = struct.unpack_from("<4sIIIIf32sII", raw, 0)
    if magic != b"RCGB" or ver not in (1, 2):
        raise RuntimeError(f"Invalid RCGB header in {cga_bin_path}")
    body = zlib.decompress(raw[64:])

    z_off = bc * 64
    str_len = struct.unpack_from("<I", body, z_off + zc * 44)[0]
    str_base = z_off + zc * 44 + 4
    str_tab = body[str_base : str_base + str_len]

    meta: dict[int, dict] = {}
    for i in range(bc):
        (
            bid, tx, tz, _lslot, mz, astyle, zcnt, fz, _egid,
            minx, _miny, minz, maxx, _maxy, maxz, gy, ry, _gmask, noff, nlen, _pad,
        ) = struct.unpack_from("<HBBBBBBII3f3fffQIHH", body, i * 64)
        name = ""
        if nlen > 0 and noff != 0xFFFFFFFF:
            name = str_tab[noff : noff + nlen].decode("utf-8", errors="replace")
        # Read per-zone kinds for RCGA decoding
        zone_kinds = []
        for zi in range(zcnt):
            zk = body[z_off + (fz + zi) * 44 + 8]
            zone_kinds.append(zk)
        meta[bid] = {
            "tx": tx,
            "tz": tz,
            "mz": mz,
            "astyle": astyle,
            "name": name,
            "ground_y": gy,
            "roof_y": ry,
            "height": max(0.0, ry - gy),
            "zone_kinds": zone_kinds,
            "cx": 0.5 * (minx + maxx),
            "cz": 0.5 * (minz + maxz),
        }
    return meta


def is_hero_landmark(info: dict) -> bool:
    """Identify iconic Sion architectural landmarks for subtle amber/ochre accent."""
    name = info["name"]
    if not name or name.startswith("hero:"):
        return False
    # Exclude the central stadium pitch building ("Stade de Tourbillon") so the emerald turf pitch shows
    # framed cleanly by the four amber grandstands ("Stade de Tourbillon Stand").
    if name == "Stade de Tourbillon":
        return False
    hero_keywords = (
        "Basilique de Val",
        "Château de Tourbillon",
        "Donjon de Tourbillon",
        "Cathédrale Notre-Dame",
        "Stade de Tourbillon Stand",
        "Hôtel de Ville",
        "Tour des Sorciers",
        "Église Saint-Théodule",
        "Église des Jésuites",
        "Tous les Saints",
        "Eglise de la Sainte Famille",
        "Patinoire",
    )
    return any(k in name for k in hero_keywords)


def draw_aa_line(canvas: np.ndarray, x0: float, y0: float, x1: float, y1: float, radius: float, color: np.ndarray, alpha: float = 1.0) -> None:
    """Simple anti-aliased capsule segment blend directly onto float32 RGB canvas."""
    res = canvas.shape[0]
    pad = int(np.ceil(radius + 1.5))
    ix0 = max(0, int(np.floor(min(x0, x1))) - pad)
    ix1 = min(res - 1, int(np.ceil(max(x0, x1))) + pad)
    iy0 = max(0, int(np.floor(min(y0, y1))) - pad)
    iy1 = min(res - 1, int(np.ceil(max(y0, y1))) + pad)
    if ix1 < ix0 or iy1 < iy0:
        return
    dx = x1 - x0
    dy = y1 - y0
    l2 = dx * dx + dy * dy
    xs = np.arange(ix0, ix1 + 1, dtype=np.float32)[None, :] + 0.5
    ys = np.arange(iy0, iy1 + 1, dtype=np.float32)[:, None] + 0.5
    if l2 < 1e-6:
        dist = np.hypot(xs - x0, ys - y0)
    else:
        t = np.clip(((xs - x0) * dx + (ys - y0) * dy) / l2, 0.0, 1.0)
        dist = np.hypot(xs - (x0 + t * dx), ys - (y0 + t * dy))
    cov = np.clip(radius + 0.5 - dist, 0.0, 1.0) * alpha
    if np.any(cov > 0.0):
        sub = canvas[iy0 : iy1 + 1, ix0 : ix1 + 1]
        sub += (color[None, None, :] - sub) * cov[:, :, None]


def rasterize_streets(sion_dir: Path, res: int) -> dict[str, np.ndarray]:
    """Rasterize RSTR v1 tiles into clean semantic class & width masks."""
    rstr_path = sion_dir / "streets_sion.rstr"
    raw = rstr_path.read_bytes()
    magic, ver, grid, _pop, _rv, _ri, _ct, _res0 = struct.unpack_from("<4sIIIIIII", raw, 0)
    if magic != b"RSTR" or ver != 1:
        raise RuntimeError(f"Unsupported RSTR header in {rstr_path}")

    # Integer priority layers (float/uint8 masks)
    asphalt = np.zeros((res, res), dtype=np.uint8)        # 0=none, 1=local, 2=arterial
    old_town = np.zeros((res, res), dtype=np.uint8)
    plaza = np.zeros((res, res), dtype=np.uint8)
    sidewalk = np.zeros((res, res), dtype=np.uint8)
    roundabout_island = np.zeros((res, res), dtype=np.uint8)
    rail_ballast = np.zeros((res, res), dtype=np.uint8)
    rail_steel = np.zeros((res, res), dtype=np.uint8)
    stadium = np.zeros((res, res), dtype=np.uint8)
    marking = np.zeros((res, res), dtype=np.uint8)

    dir_base = 40
    for ti in range(grid * grid):
        off, clen, _ulen, rv_cnt, ri_cnt, _cv, _ci = struct.unpack_from("<7I", raw, dir_base + ti * 28)
        if clen == 0 or rv_cnt == 0 or ri_cnt == 0:
            continue
        blob = zlib.decompress(raw[off : off + clen])
        ox, oy, oz, sx, sy, sz = struct.unpack_from("<3f3f", blob, 0)
        vert_dtype = np.dtype([
            ("qx", "<i2"), ("qy", "<i2"), ("qz", "<i2"),
            ("nx", "i1"), ("ny", "i1"),
            ("u", "<i2"), ("v", "<i2"),
            ("c0", "u1"), ("c1", "u1"), ("c2", "u1"), ("c3", "u1"),
        ])
        verts = np.frombuffer(blob, dtype=vert_dtype, count=rv_cnt, offset=24)
        idxs = np.frombuffer(blob, dtype="<u2", count=ri_cnt, offset=24 + rv_cnt * 16).reshape(-1, 3)

        px_all, py_all = world_to_px(
            ox + verts["qx"].astype(np.float32) * sx,
            oz + verts["qz"].astype(np.float32) * sz,
            res,
        )
        tris = np.stack([px_all[idxs], py_all[idxs]], axis=-1)  # (T, 3, 2)
        surf = verts["c0"][idxs[:, 0]]
        feat = verts["c1"][idxs[:, 0]]
        hw_dm = verts["c3"][idxs[:, 0]]

        # Ignore vertical curb skirts/outer skirts in top-down plan
        is_flat = (surf != SURF_GRANITE_CURB) & ((feat & (1 << 6)) == 0)
        tris = tris[is_flat]
        surf = surf[is_flat]
        feat = feat[is_flat]
        hw_dm = hw_dm[is_flat]
        if len(tris) == 0:
            continue

        # Rasterize per surface class
        m = surf == SURF_SIDEWALK_GRANITE
        if np.any(m):
            rasterize_tris_id(tris[m], np.ones(int(m.sum()), dtype=np.uint8), sidewalk, res, "set")
        m = surf == SURF_PLAZA_PAVES
        if np.any(m):
            rasterize_tris_id(tris[m], np.ones(int(m.sum()), dtype=np.uint8), plaza, res, "set")
        m = surf == SURF_OLD_TOWN_PAVES
        if np.any(m):
            rasterize_tris_id(tris[m], np.ones(int(m.sum()), dtype=np.uint8), old_town, res, "set")
        m = surf == SURF_ROUNDABOUT_ISLAND
        if np.any(m):
            rasterize_tris_id(tris[m], np.ones(int(m.sum()), dtype=np.uint8), roundabout_island, res, "set")
        m = surf == SURF_RAIL_BALLAST
        if np.any(m):
            rasterize_tris_id(tris[m], np.ones(int(m.sum()), dtype=np.uint8), rail_ballast, res, "set")
        m = surf == SURF_STEEL_RAIL_TIMBER
        if np.any(m):
            rasterize_tris_id(tris[m], np.ones(int(m.sum()), dtype=np.uint8), rail_steel, res, "set")
        m = surf == SURF_STADIUM_PITCH_MARKINGS
        if np.any(m):
            rasterize_tris_id(tris[m], np.ones(int(m.sum()), dtype=np.uint8), stadium, res, "set")
        m = surf == SURF_ASPHALT
        if np.any(m):
            tier = np.where(hw_dm[m] >= 38, 2, 1).astype(np.uint8)
            rasterize_tris_id(tris[m], tier, asphalt, res, "max")
            mm = (feat[m] & (FEAT_ROUNDABOUT_MARKING | FEAT_CROSSWALK_A | FEAT_CROSSWALK_B)) != 0
            if np.any(mm):
                rasterize_tris_id(tris[m][mm], np.ones(int(mm.sum()), dtype=np.uint8), marking, res, "set")

    return {
        "asphalt": asphalt,
        "old_town": old_town,
        "plaza": plaza,
        "sidewalk": sidewalk,
        "roundabout_island": roundabout_island,
        "rail_ballast": rail_ballast,
        "rail_steel": rail_steel,
        "stadium": stadium,
        "marking": marking,
    }


def rasterize_buildings(sion_dir: Path, bldg_meta: dict[int, dict], res: int) -> dict[str, np.ndarray]:
    """
    Rasterize exact polygonal building roofs (and fallback plinth/floor slabs) from tiles/city_*.rcga.
    Captures:
      - bldg_mask   (uint8): 0=none, 1=normal, 2=old_town, 3=civic/fortress, 4=hero
      - bldg_height (float32): meters above groundY
      - bldg_shade  (float32): NW directional roof slope shading [0..1]
      - bldg_id_map (int32): building ID for razor-sharp inter-building 1px eave outlines
      - wall_mask   (uint8): dry stone vineyard terrace walls ("Mur en pierres sèches")
    """
    bldg_mask = np.zeros((res, res), dtype=np.uint8)
    bldg_height = np.zeros((res, res), dtype=np.float32)
    bldg_shade = np.full((res, res), 0.55, dtype=np.float32)
    bldg_id_map = np.full((res, res), -1, dtype=np.int32)
    wall_mask = np.zeros((res, res), dtype=np.uint8)

    # Light direction in world XZ + Y (from NW = (-X, +Y, -Z) matching swisstopo hillshade)
    sun_dir = np.array([-0.62, 0.58, -0.53], dtype=np.float32)
    sun_dir /= np.linalg.norm(sun_dir)

    vert_dtype = np.dtype([
        ("qx", "<i2"), ("qy", "<i2"), ("qz", "<i2"),
        ("nx", "i1"), ("ny", "i1"),
        ("u", "<i2"), ("v", "<i2"),
        ("c0", "u1"), ("c1", "u1"), ("c2", "u1"), ("c3", "u1"),
    ])

    tiles_dir = sion_dir / "tiles"
    rcga_files = sorted(tiles_dir.glob("city_*.rcga"))

    # Separate dry-stone walls, normal buildings, and hero landmarks so heroes always win draw order
    hero_batches: list[tuple[np.ndarray, np.ndarray, float, int]] = []
    bldg_count = 0
    hero_count = 0

    for rf in rcga_files:
        raw = rf.read_bytes()
        magic, ver, _tx, _tz, n_b, _u_b = struct.unpack_from("<4sIiiII", raw, 0)
        if magic != b"RCGA" or ver != 1 or n_b == 0:
            continue
        blob = zlib.decompress(raw[24:])

        b_hdrs = []
        off = 0
        total_zones = 0
        for _ in range(n_b):
            bid, zcnt, _lslot, ox, oy, oz, sx, sy, sz, zsi, _pad = struct.unpack_from("<HBB3f3fII", blob, off)
            off += 36
            b_hdrs.append((bid, zcnt, (ox, oy, oz), (sx, sy, sz), zsi))
            total_zones = max(total_zones, zsi + zcnt)

        z_hdrs = []
        for _ in range(total_zones):
            rv, ri, cv, ci = struct.unpack_from("<4I", blob, off)
            off += 16
            z_hdrs.append((rv, ri, cv, ci))

        geo_off = off
        for bid, zcnt, (ox, oy, oz), (sx, sy, sz), zsi in b_hdrs:
            info = bldg_meta.get(bid)
            zone_kinds = info["zone_kinds"] if info is not None else []
            is_wall = info is not None and "Mur en pierres" in info["name"]
            is_hero = info is not None and is_hero_landmark(info)
            height_m = info["height"] if info is not None else 8.0
            mz = info["mz"] if info is not None else 1

            roof_tris_list = []
            roof_shades_list = []
            fallback_tris_list = []
            fallback_shades_list = []

            for zi in range(zcnt):
                rv, ri, cv, ci = z_hdrs[zsi + zi]
                zk = zone_kinds[zi] if zi < len(zone_kinds) else ZONE_ROOF_SEGMENT
                v_off = geo_off
                i_off = v_off + rv * 16
                next_off = i_off + ri * 2 + cv * 16 + ci * 2
                if rv > 0 and ri > 0 and zk in (ZONE_ROOF_SEGMENT, ZONE_FLOOR_SLAB, ZONE_PLINTH):
                    verts = np.frombuffer(blob, dtype=vert_dtype, count=rv, offset=v_off)
                    idxs = np.frombuffer(blob, dtype="<u2", count=ri, offset=i_off).reshape(-1, 3)
                    # Compute exact 3D geometric face normals directly from positions (immune to oct-normal axis packing)
                    wx = ox + verts["qx"].astype(np.float32) * sx
                    wy = oy + verts["qy"].astype(np.float32) * sy
                    wz = oz + verts["qz"].astype(np.float32) * sz
                    p0 = np.stack([wx[idxs[:, 0]], wy[idxs[:, 0]], wz[idxs[:, 0]]], axis=-1)
                    p1 = np.stack([wx[idxs[:, 1]], wy[idxs[:, 1]], wz[idxs[:, 1]]], axis=-1)
                    p2 = np.stack([wx[idxs[:, 2]], wy[idxs[:, 2]], wz[idxs[:, 2]]], axis=-1)
                    cross = np.cross(p1 - p0, p2 - p0)
                    nlen = np.linalg.norm(cross, axis=1)
                    # Orient upward to catch all horizontal / pitched roof faces
                    flip_dn = cross[:, 1] < 0.0
                    if np.any(flip_dn):
                        cross[flip_dn] = -cross[flip_dn]
                    n_unit = cross / np.maximum(nlen[:, None], 1e-6)
                    up_mask = (nlen > 1e-4) & (n_unit[:, 1] > 0.25)
                    if np.any(up_mask):
                        idxs_u = idxs[up_mask]
                        nrms_u = n_unit[up_mask]
                        shade_u = np.clip(nrms_u @ sun_dir * 0.72 + 0.52, 0.18, 1.0).astype(np.float32)
                        px_v, py_v = world_to_px(wx, wz, res)
                        tris_u = np.stack([px_v[idxs_u], py_v[idxs_u]], axis=-1)
                        if zk == ZONE_ROOF_SEGMENT:
                            roof_tris_list.append(tris_u)
                            roof_shades_list.append(shade_u)
                        else:
                            fallback_tris_list.append(tris_u)
                            fallback_shades_list.append(shade_u)
                geo_off = next_off

            if roof_tris_list:
                tris = np.concatenate(roof_tris_list, axis=0)
                shades = np.concatenate(roof_shades_list, axis=0)
            elif fallback_tris_list:
                tris = np.concatenate(fallback_tris_list, axis=0)
                shades = np.concatenate(fallback_shades_list, axis=0)
            else:
                continue

            if info is not None and info["name"] == "Stade de Tourbillon":
                continue

            if is_wall:
                rasterize_tris_id(tris, np.ones(len(tris), dtype=np.uint8), wall_mask, res, "set")
                continue

            if is_hero:
                hero_batches.append((tris, shades, height_m, bid))
                hero_count += 1
                continue

            cls_val = 2 if mz == MZ_OLD_TOWN else (3 if mz in (MZ_FORTRESS, MZ_CIVIC) else 1)
            n = len(tris)
            rasterize_tris_id(tris, np.full(n, cls_val, dtype=np.uint8), bldg_mask, res, "set")
            rasterize_tris_id(tris, np.full(n, height_m, dtype=np.float32), bldg_height, res, "max")
            rasterize_tris_id(tris, shades, bldg_shade, res, "set")
            rasterize_tris_id(tris, np.full(n, bid, dtype=np.int32), bldg_id_map, res, "set")
            bldg_count += 1

    # Draw hero landmarks last so they always pop cleanly over adjacent structures
    for tris, shades, height_m, bid in hero_batches:
        n = len(tris)
        rasterize_tris_id(tris, np.full(n, 4, dtype=np.uint8), bldg_mask, res, "set")
        rasterize_tris_id(tris, np.full(n, height_m, dtype=np.float32), bldg_height, res, "max")
        rasterize_tris_id(tris, shades, bldg_shade, res, "set")
        rasterize_tris_id(tris, np.full(n, bid, dtype=np.int32), bldg_id_map, res, "set")

    print(f"[Minimap] Buildings rasterized: {bldg_count:,} standard + {hero_count:,} hero landmarks")
    return {
        "mask": bldg_mask,
        "height": bldg_height,
        "shade": bldg_shade,
        "id_map": bldg_id_map,
        "wall_mask": wall_mask,
    }


def draw_tree_canopies(sion_dir: Path, canvas: np.ndarray, water_mask: np.ndarray, res: int) -> None:
    """Subtle dark botanical stipple for Sion parks, avenues, and Rhône embankment trees."""
    trees_path = sion_dir / "trees_sion.bin"
    if not trees_path.exists():
        return
    raw = trees_path.read_bytes()
    magic, ver, count, _pad = struct.unpack_from("<4sIII", raw, 0)
    if magic != b"RDTR" or ver != 1 or count == 0:
        return
    tree_dtype = np.dtype([
        ("id", "<u2"), ("tx", "u1"), ("tz", "u1"),
        ("x", "<f4"), ("y", "<f4"), ("z", "<f4"),
        ("yaw", "<f4"), ("height", "<f4"), ("radius", "<f4"),
        ("species", "u1"), ("variant", "u1"),
    ])
    trees = np.frombuffer(raw, dtype=tree_dtype, offset=16, count=count)
    px_per_m = (res - 1) / WORLD_SIZE_M
    for t in trees:
        cx = (float(t["x"]) + HALF_EXTENT_M) * px_per_m
        cy = (float(t["z"]) + HALF_EXTENT_M) * px_per_m
        rad = np.clip(float(t["radius"]) * 0.65 * px_per_m, 1.0, 3.6)
        ix, iy = int(round(cx)), int(round(cy))
        if not (0 <= ix < res and 0 <= iy < res) or water_mask[iy, ix] > 0.5:
            continue
        rpad = int(np.ceil(rad + 2.0))
        x0, x1 = max(0, ix - rpad), min(res - 1, ix + rpad)
        y0, y1 = max(0, iy - rpad), min(res - 1, iy + rpad)
        xs = np.arange(x0, x1 + 1, dtype=np.float32)[None, :]
        ys = np.arange(y0, y1 + 1, dtype=np.float32)[:, None]
        d_sh = np.hypot(xs - (cx + 0.8), ys - (cy + 0.8))
        d_ca = np.hypot(xs - cx, ys - cy)
        sub = canvas[y0 : y1 + 1, x0 : x1 + 1]
        a_sh = np.clip(rad + 0.35 - d_sh, 0.0, 1.0) * 0.30
        a_ca = np.clip(rad + 0.35 - d_ca, 0.0, 1.0) * 0.36
        sub += (COL_TREE_SHADOW[None, None, :] - sub) * a_sh[:, :, None]
        sub += (COL_TREE_CANOPY[None, None, :] - sub) * a_ca[:, :, None]
    print(f"[Minimap] Tree canopies stippled: {count:,}")


def bake_minimap(sion_dir: Path, out_path: Path, res: int = 2048, preview_dir: Path | None = None) -> None:
    t0 = time.perf_counter()
    print(f"[Minimap] Baking {res}x{res} Swiss tactical map from {sion_dir}...")

    # 1. Load terrain DEM & surface mask
    hm_full = load_rdhm_v2(sion_dir / "heightmap_05m.u16z")
    hm = downsample_box_to(hm_full, res)
    del hm_full
    # Gentle smoothing for clean cartographic contours & noise-free hillshade
    hm_smooth = ndimage.gaussian_filter(hm, sigma=1.15)
    cell_m = WORLD_SIZE_M / res

    surf_mask_u8 = imagecodecs.png_decode((sion_dir / "terrain_surface_mask.png").read_bytes())
    surf_mask = downsample_box_to(surf_mask_u8, res) / 255.0
    rock_m = surf_mask[:, :, 0]
    grass_m = surf_mask[:, :, 1]
    asphalt_m = surf_mask[:, :, 2]
    water_raw = surf_mask[:, :, 3]

    # Clean water mask for crisp Rhône/Borgne shoreline
    water_bin = water_raw > 0.32
    water_bin = ndimage.binary_closing(water_bin, iterations=1)
    water_bin = ndimage.binary_opening(water_bin, iterations=1)
    water_m = ndimage.gaussian_filter(water_bin.astype(np.float32), sigma=0.75)

    # 2. Base landcover tint
    canvas = np.empty((res, res, 3), dtype=np.float32)
    canvas[:, :] = COL_BASE_VALLEY
    canvas += (COL_BASE_GRASS - canvas) * (np.clip(grass_m, 0.0, 1.0)[:, :, None] * 0.65)
    canvas += (COL_BASE_URBAN - canvas) * (np.clip(asphalt_m, 0.0, 1.0)[:, :, None] * 0.55)
    canvas += (COL_BASE_ROCK - canvas) * (np.clip(rock_m, 0.0, 1.0)[:, :, None] * 0.85)

    # 3. Directional NW Swiss hillshade + subtle local ridge/valley AO
    gy, gx = np.gradient(hm_smooth, cell_m)
    # Surface normal in world space (row increases +Z South, col increases +X East)
    nx = -gx
    ny = np.ones_like(gx)
    nz = -gy
    nlen = np.sqrt(nx * nx + ny * ny + nz * nz)
    nx /= nlen
    ny /= nlen
    nz /= nlen
    # Classic Swiss cartographic sun from NW (azimuth 315 deg, altitude 38 deg)
    sun = np.array([-0.557, 0.616, -0.557], dtype=np.float32)
    ndotl = np.clip(nx * sun[0] + ny * sun[1] + nz * sun[2], 0.0, 1.0)
    # Subtle relief boost on flat valley vs steep Valère/Tourbillon slopes
    slope = np.clip(np.hypot(gx, gy), 0.0, 1.5)
    ao_local = np.clip((hm_smooth - ndimage.gaussian_filter(hm_smooth, sigma=18.0)) / 35.0, -0.5, 0.5)
    shade = np.clip((ndotl - 0.55) * 1.45 + ao_local * 0.25, -0.65, 0.72)

    shadow_amt = np.clip(-shade * (0.48 + 0.35 * np.minimum(slope, 1.0)), 0.0, 0.62)
    sun_amt = np.clip(shade * (0.34 + 0.32 * np.minimum(slope, 1.0)), 0.0, 0.48)
    canvas += (COL_SHADOW_TINT - canvas) * shadow_amt[:, :, None]
    canvas += (COL_SUN_TINT - canvas) * sun_amt[:, :, None]

    # Subtle ambient elevation lift on twin hills & high Alpine slopes
    elev_lift = np.clip((hm_smooth - 20.0) / 260.0, 0.0, 1.0) * 0.032
    canvas += elev_lift[:, :, None] * np.array([0.85, 0.96, 0.88], dtype=np.float32)

    # 4. Crisp anti-aliased Swiss topo elevation contour lines (10m minor, 50m major)
    grad_mag_px = np.hypot(*np.gradient(hm_smooth))  # meters per pixel
    valid_land = (~water_bin) & (grad_mag_px > 0.08)

    # Minor contours every 10 m
    f10 = np.abs(((hm_smooth + 5.0) % 10.0) - 5.0)
    d10_px = f10 / np.maximum(grad_mag_px, 0.15)
    c10 = np.clip(1.0 - (d10_px - 0.10) / 0.85, 0.0, 1.0) * valid_land

    # Major index contours every 50 m
    f50 = np.abs(((hm_smooth + 25.0) % 50.0) - 25.0)
    d50_px = f50 / np.maximum(grad_mag_px, 0.15)
    c50 = np.clip(1.0 - (d50_px - 0.35) / 0.95, 0.0, 1.0) * valid_land

    canvas += (COL_CONTOUR_MINOR - canvas) * (c10 * 0.44)[:, :, None]
    canvas += (COL_CONTOUR_MAJOR - canvas) * (c50 * 0.72)[:, :, None]

    # 5. Subtle military coordinate grid (250m minor / 500m major + intersection ticks)
    px_per_m = (res - 1) / WORLD_SIZE_M
    world_axis = (np.arange(res, dtype=np.float32) / px_per_m) - HALF_EXTENT_M
    g250 = np.abs(((world_axis + 125.0) % 250.0) - 125.0) * px_per_m
    g500 = np.abs(((world_axis + 250.0) % 500.0) - 250.0) * px_per_m
    line250 = np.clip(1.0 - g250 / 0.75, 0.0, 1.0)
    line500 = np.clip(1.0 - g500 / 0.90, 0.0, 1.0)
    grid_minor_m = np.maximum(line250[:, None], line250[None, :])
    grid_major_m = np.maximum(line500[:, None], line500[None, :])
    canvas += (COL_GRID_MINOR - canvas) * (grid_minor_m * 0.24)[:, :, None]
    canvas += (COL_GRID_MAJOR - canvas) * (grid_major_m * 0.30)[:, :, None]

    # 6. Waterways (Rhône River & Borgne / Canals)
    dist_in_water = ndimage.distance_transform_edt(water_bin)
    depth_t = np.clip(dist_in_water / 8.0, 0.0, 1.0)
    water_col = COL_WATER_SHALLOW * (1.0 - depth_t[:, :, None]) + COL_WATER_DEEP * depth_t[:, :, None]
    # Subtle diagonal water hatching texture
    yy_idx, xx_idx = np.indices((res, res), dtype=np.int32)
    ripple = (((xx_idx + yy_idx) % 7 == 0) & water_bin).astype(np.float32) * 0.025
    water_col = water_col + ripple[:, :, None] * np.array([0.5, 0.9, 1.0], dtype=np.float32)
    canvas += (water_col - canvas) * water_m[:, :, None]

    # Crisp 1-px shoreline edge
    water_edge = ndimage.binary_dilation(water_bin, iterations=1) ^ water_bin
    water_edge_f = ndimage.gaussian_filter(water_edge.astype(np.float32), sigma=0.4)
    canvas += (COL_WATER_SHORE - canvas) * (np.clip(water_edge_f * 1.4, 0.0, 1.0) * 0.80)[:, :, None]

    # 7. Streets, Old Town cobbles, plazas, stadium pitch, rail ballast (from RSTR v1)
    print("[Minimap] Rasterizing streets_sion.rstr...")
    streets = rasterize_streets(sion_dir, res)

    # Stadium pitch first
    st_m = streets["stadium"] > 0
    if np.any(st_m):
        canvas[st_m] = COL_STADIUM_TURF
        # Subtle mowed pitch stripe texture
        stripe = (((xx_idx // 5) % 2) == 0) & st_m
        canvas[stripe] += np.array([0.015, 0.032, 0.020], dtype=np.float32)
        st_edge = st_m & (~ndimage.binary_erosion(st_m, iterations=1))
        canvas[st_edge] = COL_STADIUM_LINE

    # Also close 1-px micro seams in Old Town cobblestone, plazas, and sidewalks for solid ribbons
    canvas[ndimage.binary_closing(streets["sidewalk"] > 0, iterations=1)] = COL_SIDEWALK
    canvas[ndimage.binary_closing(streets["plaza"] > 0, iterations=1)] = COL_PLAZA

    # Old Town cobblestone lanes (warm-sand tint)
    ot_m = ndimage.binary_closing(streets["old_town"] > 0, iterations=1)
    if np.any(ot_m):
        ot_edge = ndimage.binary_dilation(ot_m, iterations=1) & (~ot_m)
        canvas[ot_edge] = canvas[ot_edge] * 0.50 + COL_ROAD_CASING * 0.50
        canvas[ot_m] = COL_OLD_TOWN_PAVE

    # SBB Rail ballast bed + steel rail hatch pattern directly from streets_sion.rstr
    rb_m = (streets["rail_ballast"] > 0) | (streets["rail_steel"] > 0)
    if np.any(rb_m):
        rb_m = ndimage.binary_closing(rb_m, iterations=1)
        canvas[rb_m] = COL_RAIL_BALLAST
    rs_m = streets["rail_steel"] > 0
    if np.any(rs_m):
        rs_m = ndimage.binary_dilation(rs_m, iterations=1)
        # Fine diagonal/perpendicular crosstie hatch along the true SBB railway corridor
        ties = (((xx_idx * 2 + yy_idx) % 5) == 0) & rs_m
        canvas[rs_m] = COL_RAIL_STEEL * 0.72 + COL_RAIL_BALLAST * 0.28
        canvas[ties] = COL_RAIL_TIE

    # Asphalt road casing -> fill -> subtle markings (with 1-px closing to guarantee crack-free solid ribbons)
    asp = streets["asphalt"]
    asp_bin = asp > 0
    if np.any(asp_bin):
        # Clean sub-pixel seams between adjacent street deck triangles
        asp_closed = ndimage.binary_closing(asp_bin, iterations=1)
        asp_art = ndimage.binary_closing(asp == 2, iterations=1)
        casing = ndimage.binary_dilation(asp_closed, iterations=1) & (~asp_closed)
        canvas[casing] = canvas[casing] * 0.30 + COL_ROAD_CASING * 0.70
        canvas[asp_closed] = COL_ROAD_LOCAL
        canvas[asp_art] = COL_ROAD_ARTERIAL
        mk_m = (streets["marking"] > 0) & asp_closed
        canvas[mk_m] = canvas[mk_m] * 0.55 + COL_ROAD_MARKING * 0.45

    # Roundabout center islands
    ri_m = streets["roundabout_island"] > 0
    if np.any(ri_m):
        canvas[ri_m] = COL_ROUNDABOUT_ISLAND
        ri_edge = ndimage.binary_dilation(ri_m, iterations=1) & (~ri_m)
        canvas[ri_edge] = COL_ROAD_MARKING * 0.75 + COL_ROAD_ARTERIAL * 0.25

    # 8. Trees (subtle canopy stipple in parks & embankments, below buildings)
    draw_tree_canopies(sion_dir, canvas, water_m, res)

    # 10. Buildings from RCGB v2 + exact RCGA v1 roof polygons
    print("[Minimap] Decoding buildings_cga.bin + tiles/city_*.rcga...")
    bldg_meta = load_rcgb_metadata(sion_dir / "buildings_cga.bin")
    bldgs = rasterize_buildings(sion_dir, bldg_meta, res)

    # Dry-stone vineyard terrace walls (delicate contour strokes)
    wm = bldgs["wall_mask"] > 0
    if np.any(wm):
        canvas[wm] = canvas[wm] * 0.45 + COL_WALL_STONE * 0.55

    bm = bldgs["mask"]
    bh = bldgs["height"]
    bsh = bldgs["shade"]
    bid_map = bldgs["id_map"]
    b_bin = bm > 0

    # SE drop shadow offset proportional to clamped building height (soft tactile depth!)
    sh_small = ndimage.shift((bh >= 1.0).astype(np.float32), shift=(1.8, 1.8), order=1, mode="constant", cval=0.0)
    sh_tall = ndimage.shift((bh >= 13.0).astype(np.float32), shift=(3.6, 3.6), order=1, mode="constant", cval=0.0)
    sh_total = np.clip(np.maximum(sh_small * 0.48, sh_tall * 0.42), 0.0, 0.56) * (~b_bin)
    canvas += (COL_BLDG_SHADOW - canvas) * sh_total[:, :, None]

    # Subtle height-coded architectural roofs + NW-lit pitched facets (calibrated so bright HUD blips dominate)
    h_norm = np.clip((bh - 3.5) / 22.0, 0.0, 1.0)
    base_low = np.array([0.195, 0.242, 0.212], dtype=np.float32)
    base_mid = np.array([0.275, 0.332, 0.288], dtype=np.float32)
    base_tall = np.array([0.370, 0.435, 0.378], dtype=np.float32)

    roof_col = np.where(
        h_norm[:, :, None] < 0.5,
        base_low + (base_mid - base_low) * (h_norm[:, :, None] * 2.0),
        base_mid + (base_tall - base_mid) * ((h_norm[:, :, None] - 0.5) * 2.0),
    )

    # Subtle warm terracotta-ochre district hint for Old Town (bm == 2)
    ot_b = bm == 2
    roof_col[ot_b] += np.array([0.055, 0.022, -0.008], dtype=np.float32)

    # Subtle cool limestone hint for Fortress / Civic (bm == 3)
    civ_b = bm == 3
    roof_col[civ_b] += np.array([0.022, 0.020, 0.012], dtype=np.float32)

    # Apply directional NW roof slope shading
    shade_gain = (0.76 + 0.46 * bsh)[:, :, None]
    roof_col = np.clip(roof_col * shade_gain, 0.0, 1.0)

    # Hero landmarks (Valère, Tourbillon, Cathédrale, Stade, Hôtel de Ville, etc.)
    hero_b = bm == 4
    if np.any(hero_b):
        # Soft architectural amber halo just outside hero footprints
        hero_halo = ndimage.gaussian_filter(hero_b.astype(np.float32), sigma=2.2)
        hero_halo = np.clip(hero_halo * 1.4, 0.0, 1.0) * (~b_bin)
        canvas += (COL_HERO_EDGE - canvas) * (hero_halo * 0.22)[:, :, None]

        ht = np.clip((bsh - 0.25) / 0.75, 0.0, 1.0)[:, :, None]
        roof_col[hero_b] = (COL_HERO_FILL * (1.0 - ht) + COL_HERO_LIT * ht)[hero_b]

    canvas[b_bin] = roof_col[b_bin]

    # Razor-sharp 1-px exterior & inter-building eave outlines using building ID discontinuities
    id_diff = np.zeros((res, res), dtype=bool)
    id_diff[:-1, :] |= (bid_map[:-1, :] != bid_map[1:, :]) & (bid_map[:-1, :] >= 0)
    id_diff[1:, :] |= (bid_map[1:, :] != bid_map[:-1, :]) & (bid_map[1:, :] >= 0)
    id_diff[:, :-1] |= (bid_map[:, :-1] != bid_map[:, 1:]) & (bid_map[:, :-1] >= 0)
    id_diff[:, 1:] |= (bid_map[:, 1:] != bid_map[:, :-1]) & (bid_map[:, 1:] >= 0)

    edge_norm = id_diff & (~hero_b) & (bh < 18.0)
    edge_tall = id_diff & (~hero_b) & (bh >= 18.0)
    edge_hero = id_diff & hero_b

    canvas[edge_norm] = canvas[edge_norm] * 0.25 + COL_BLDG_EDGE * 0.75
    canvas[edge_tall] = canvas[edge_tall] * 0.15 + COL_BLDG_EDGE_TALL * 0.85
    canvas[edge_hero] = COL_HERO_EDGE

    # Also ensure the emerald Stade de Tourbillon turf pitch is drawn crisp inside the 4 amber grandstands
    if np.any(st_m):
        st_clean = ndimage.binary_closing(st_m, iterations=1) & (~b_bin)
        canvas[st_clean] = COL_STADIUM_TURF
        stripe = (((xx_idx // 4) % 2) == 0) & st_clean
        canvas[stripe] += np.array([0.022, 0.048, 0.028], dtype=np.float32)
        st_edge = st_clean & (~ndimage.binary_erosion(st_clean, iterations=1))
        canvas[st_edge] = COL_STADIUM_LINE

    # 11. Subtle arena boundary tick frame at +-1504 m (visible in NorthUp / map edges)
    pad_px = int(round(32.0 * px_per_m))
    b_col = np.array([0.45, 0.36, 0.18], dtype=np.float32)
    for idx in range(pad_px, res - pad_px):
        if (idx // 10) % 2 == 0:
            canvas[pad_px, idx] = canvas[pad_px, idx] * 0.4 + b_col * 0.6
            canvas[res - 1 - pad_px, idx] = canvas[res - 1 - pad_px, idx] * 0.4 + b_col * 0.6
            canvas[idx, pad_px] = canvas[idx, pad_px] * 0.4 + b_col * 0.6
            canvas[idx, res - 1 - pad_px] = canvas[idx, res - 1 - pad_px] * 0.4 + b_col * 0.6

    # Mild 2-LSB rounding step on flat tones keeps PNG crisp and well under 2.5 MiB with zero visible banding
    rgb8 = np.clip(np.round(canvas * 255.0), 0, 255).astype(np.uint8)
    png_bytes = imagecodecs.png_encode(rgb8, level=9)
    if len(png_bytes) > int(2.45 * 1024 * 1024):
        # Gentle even-value quantization on smooth background channels keeps razor-sharp edges compact
        rgb8_q = (rgb8 & 0xFE)
        png_bytes = imagecodecs.png_encode(rgb8_q, level=9)
        rgb8 = rgb8_q
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_bytes(png_bytes)
    size_mib = len(png_bytes) / (1024.0 * 1024.0)
    elapsed = time.perf_counter() - t0
    print(f"[Minimap] Wrote {out_path} ({res}x{res} RGB, {size_mib:.2f} MiB, lum_mean={rgb8.mean():.1f}, {elapsed:.1f}s)")

    if preview_dir is not None:
        preview_dir.mkdir(parents=True, exist_ok=True)
        # Zoomed crop of Old Town + Cathédrale + Valère + Tourbillon (world X in [-480, 720], Z in [-680, 320])
        x0 = int(round((-480.0 + HALF_EXTENT_M) * px_per_m))
        x1 = int(round((720.0 + HALF_EXTENT_M) * px_per_m))
        y0 = int(round((-680.0 + HALF_EXTENT_M) * px_per_m))
        y1 = int(round((320.0 + HALF_EXTENT_M) * px_per_m))
        crop = rgb8[max(0, y0) : min(res, y1), max(0, x0) : min(res, x1)]
        crop_path = preview_dir / "sion_tactical_crop_oldtown_valere.png"
        crop_path.write_bytes(imagecodecs.png_encode(crop, level=6))

        # Zoomed crop of Rhône + Stade de Tourbillon (world X in [600, 1300], Z in [-450, 450])
        sx0 = int(round((600.0 + HALF_EXTENT_M) * px_per_m))
        sx1 = int(round((1300.0 + HALF_EXTENT_M) * px_per_m))
        sy0 = int(round((-450.0 + HALF_EXTENT_M) * px_per_m))
        sy1 = int(round((450.0 + HALF_EXTENT_M) * px_per_m))
        scrop = rgb8[max(0, sy0) : min(res, sy1), max(0, sx0) : min(res, sx1)]
        scrop_path = preview_dir / "sion_tactical_crop_stade_rhone.png"
        scrop_path.write_bytes(imagecodecs.png_encode(scrop, level=6))
        print(f"[Minimap] Wrote inspection crops to {preview_dir}")


def main() -> None:
    parser = argparse.ArgumentParser(description="Bake Swiss topographic tactical minimap for Sion.")
    parser.add_argument(
        "--sion-dir",
        type=Path,
        default=Path(__file__).resolve().parents[3] / "assets" / "maps" / "sion",
        help="Path to assets/maps/sion directory.",
    )
    parser.add_argument(
        "--out",
        type=Path,
        default=None,
        help="Output PNG path (defaults to <sion-dir>/sion_tactical_map.png).",
    )
    parser.add_argument("--res", type=int, default=2048, help="Output resolution (default: 2048).")
    parser.add_argument("--preview-dir", type=Path, default=None, help="Optional directory for zoomed inspection crops.")
    args = parser.parse_args()
    out_path = args.out or (args.sion_dir / "sion_tactical_map.png")
    bake_minimap(args.sion_dir, out_path, res=args.res, preview_dir=args.preview_dir)


if __name__ == "__main__":
    main()
