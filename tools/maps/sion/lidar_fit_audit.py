#!/usr/bin/env python3
"""
Bidirectional Quantitative LiDAR-to-mesh divergence audit (v2) for RustToDust Sion.

Compares baked Sion artifacts against raw swisstopo swissSURFACE3D indexed point
clouds (`$CACHE/swisssurface3d/indexed_pts_v1/`) in BOTH directions:
  1. `heightmap_05m.u16z` vs Class 2 ground (full arena, rural/non-urban, Old Town, Valere/Tourbillon slopes)
  2. `streets_sion.rstr`  <-> Class 2 ground (real->sim AND sim->real sampled decks + competing-ground-plane "dorito" detector)
  3. `tiles/city_*.rcga`  <-> Class 6 roofs  (real->sim signed vertical/normal AND sim->real sampled roof surfaces, per-building)
  4. `tiles/city_*.rcga`  vs verified planar vertical wall returns (global & per-building `wall_hit_pct` + P50/P95, never dropping misses)
  5. Per-building watertightness check (`open_edge_count` ignoring ground skirt, `inward_tri_count`)

Emits v1-compatible JSON (`--out`) and/or v2 bidirectional attribution JSON (`--v2-out`)
with global summary metrics + ranked `worst_buildings` and `worst_street_tiles`.
"""

from __future__ import annotations

import argparse
import json
import math
import struct
import time
import zlib
from pathlib import Path

import imagecodecs
import numpy as np
from scipy.spatial import cKDTree

ARENA_SIZE_M = 3072.0
HALF_EXTENT_M = 1536.0
TILE_GRID = 16
TILE_SIZE_M = 192.0

# Matches bake_sion_streets_planar.py::_is_old_town_xz
OLD_TOWN_XMIN, OLD_TOWN_XMAX = -440.0, 110.0
OLD_TOWN_ZMIN, OLD_TOWN_ZMAX = -520.0, 35.0

# Valere / Tourbillon hillside corridor (steep slopes meeting Old Town)
HILLSIDE_XMIN, HILLSIDE_XMAX = 10.0, 400.0
HILLSIDE_ZMIN, HILLSIDE_ZMAX = -560.0, -110.0

SURF_NAMES = {
    0: "asphalt",
    1: "old_town_paves",
    2: "sidewalk_granite",
    3: "granite_curb",
    4: "plaza_paves",
    5: "rail_ballast",
    6: "steel_rail_timber",
    7: "stadium_pitch",
    8: "roundabout_island",
}
SURF_GRANITE_CURB = 3
SURF_RAIL_BALLAST = 5
SURF_STEEL_RAIL_TIMBER = 6
FEAT_OUTER_SKIRT = 1 << 6
ZONE_ROOF_SEGMENT = 4

RSTR_HEADER_BYTES = 40
RSTR_DIR_ENTRY_BYTES = 28

_HM_DTYPE_VERT = np.dtype({
    "names": ["qx", "qy", "qz", "nx", "ny", "qu", "qv", "c0", "c1", "c2", "c3"],
    "formats": ["<i2", "<i2", "<i2", "i1", "i1", "<u2", "<u2", "u1", "u1", "u1", "u1"],
    "itemsize": 16,
})


# ---------------------------------------------------------------------------
# Stats accumulator (exact streaming RMS/bias + reservoir sample for quantiles)
# ---------------------------------------------------------------------------
class ResidualStats:
    """Streaming exact mean/RMS/threshold stats + bounded deterministic reservoir for P50/P95/P99."""

    def __init__(self, max_sample: int = 2_000_000, seed: int = 1337) -> None:
        self.count = 0
        self.sum_signed = 0.0
        self.sum_abs = 0.0
        self.sum_sq = 0.0
        self.within_15 = 0
        self.within_30 = 0
        self.within_50 = 0
        self.gt_75 = 0
        self._max_sample = max_sample
        self._rng = np.random.default_rng(seed)
        self._chunks: list[np.ndarray] = []
        self._sample_len = 0

    def add(self, d_m: np.ndarray) -> None:
        if d_m.size == 0:
            return
        d = np.asarray(d_m, dtype=np.float64)
        d = d[np.isfinite(d)]
        if d.size == 0:
            return
        ad = np.abs(d)
        self.count += int(d.size)
        self.sum_signed += float(np.sum(d))
        self.sum_abs += float(np.sum(ad))
        self.sum_sq += float(np.sum(d * d))
        self.within_15 += int(np.count_nonzero(ad <= 0.15))
        self.within_30 += int(np.count_nonzero(ad <= 0.30))
        self.within_50 += int(np.count_nonzero(ad <= 0.50))
        self.gt_75 += int(np.count_nonzero(ad > 0.75))

        # Keep exact samples when under cap; stride-downsample evenly once large
        if self._sample_len + d.size <= self._max_sample:
            self._chunks.append(d.astype(np.float32, copy=True))
            self._sample_len += int(d.size)
        elif self._sample_len < self._max_sample:
            take = self._max_sample - self._sample_len
            idx = np.linspace(0, d.size - 1, take, dtype=np.int64)
            self._chunks.append(d[idx].astype(np.float32, copy=True))
            self._sample_len += take
        else:
            if len(self._chunks) > 1:
                self._chunks = [np.concatenate(self._chunks)]
            buf = self._chunks[0]
            p_accept = min(1.0, self._max_sample / max(self.count, 1))
            n_rep = min(buf.size, d.size, int(self._rng.binomial(d.size, p_accept)))
            if n_rep > 0:
                src = self._rng.choice(d.size, size=n_rep, replace=False)
                dst = self._rng.choice(buf.size, size=n_rep, replace=False)
                buf[dst] = d[src].astype(np.float32)

    def to_dict(self) -> dict:
        if self.count == 0:
            return {"count": 0}
        arr = np.concatenate(self._chunks) if self._chunks else np.empty(0, dtype=np.float32)
        abs_arr = np.abs(arr)
        return {
            "count": self.count,
            "sample_n": int(arr.size),
            "bias_cm": round(100.0 * self.sum_signed / self.count, 2),
            "mae_cm": round(100.0 * self.sum_abs / self.count, 2),
            "rms_cm": round(100.0 * math.sqrt(self.sum_sq / self.count), 2),
            "signed_p05_cm": round(float(np.percentile(arr, 5)) * 100.0, 2),
            "signed_p50_cm": round(float(np.percentile(arr, 50)) * 100.0, 2),
            "signed_p95_cm": round(float(np.percentile(arr, 95)) * 100.0, 2),
            "abs_p50_cm": round(float(np.percentile(abs_arr, 50)) * 100.0, 2),
            "abs_p95_cm": round(float(np.percentile(abs_arr, 95)) * 100.0, 2),
            "abs_p99_cm": round(float(np.percentile(abs_arr, 99)) * 100.0, 2),
            "pct_within_15cm": round(100.0 * self.within_15 / self.count, 2),
            "pct_within_30cm": round(100.0 * self.within_30 / self.count, 2),
            "pct_within_50cm": round(100.0 * self.within_50 / self.count, 2),
            "pct_gt_75cm": round(100.0 * self.gt_75 / self.count, 2),
        }


# ---------------------------------------------------------------------------
# Exact binary loaders (matching C# runtime catalogs byte-for-byte)
# ---------------------------------------------------------------------------
def load_rdhm_v2(path: Path) -> tuple[np.ndarray, float]:
    raw = path.read_bytes()
    magic, ver, grid_res, min_y, scale, _ = struct.unpack_from("<4sIIffI", raw, 0)
    if magic != b"RDHM" or ver != 2:
        raise RuntimeError(f"Unsupported heightmap format in {path}")
    payload = zlib.decompress(raw[24:])
    zz = np.frombuffer(payload, dtype="<u2").reshape(grid_res, grid_res)
    diff = ((zz.astype(np.int32) >> 1) ^ -(zz.astype(np.int32) & 1)).astype(np.int64)
    col0 = np.cumsum(diff[:, 0]) & 0xFFFF
    q = np.empty((grid_res, grid_res), dtype=np.int64)
    q[:, 0] = col0
    q[:, 1:] = (col0[:, None] + np.cumsum(diff[:, 1:], axis=1)) & 0xFFFF
    hm = (min_y + q.astype(np.float32) * scale).astype(np.float32)
    cell_m = ARENA_SIZE_M / (grid_res - 1)
    return hm, cell_m


def sample_heightmap_chunked(hm: np.ndarray, cell_m: float, x: np.ndarray, z: np.ndarray) -> np.ndarray:
    grid_res = hm.shape[0]
    fx = np.clip((np.asarray(x, dtype=np.float64) + HALF_EXTENT_M) / cell_m, 0.0, grid_res - 1.0001)
    fz = np.clip((np.asarray(z, dtype=np.float64) + HALF_EXTENT_M) / cell_m, 0.0, grid_res - 1.0001)
    ix = np.clip(np.floor(fx).astype(np.int32), 0, grid_res - 2)
    iz = np.clip(np.floor(fz).astype(np.int32), 0, grid_res - 2)
    tx = (fx - ix).astype(np.float32)
    tz = (fz - iz).astype(np.float32)
    h00 = hm[iz, ix]
    h10 = hm[iz, ix + 1]
    h01 = hm[iz + 1, ix]
    h11 = hm[iz + 1, ix + 1]
    return (h00 * (1.0 - tx) + h10 * tx) * (1.0 - tz) + (h01 * (1.0 - tx) + h11 * tx) * tz


def load_rstr_tiles(rstr_path: Path) -> dict[tuple[int, int], tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]]:
    """
    Parse `streets_sion.rstr` into `{ (tx, tz): (v0, v1, v2, surf_u8) }` for non-skirt render triangles.
    Also preserves `feat_u8` filtering (`FEAT_OUTER_SKIRT` excluded).
    """
    raw = rstr_path.read_bytes()
    magic, ver, tgrid, _pop_cnt = struct.unpack_from("<4sIII", raw, 0)
    if magic != b"RSTR" or ver != 1 or tgrid != TILE_GRID:
        raise RuntimeError(f"Unsupported RSTR header in {rstr_path}")

    tiles: dict[tuple[int, int], tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = {}
    dir_off = RSTR_HEADER_BYTES
    for tz in range(TILE_GRID):
        for tx in range(TILE_GRID):
            off, clen, ulen, rv, ri, _cv, _ci = struct.unpack_from("<7I", raw, dir_off)
            dir_off += RSTR_DIR_ENTRY_BYTES
            if clen == 0 or ri < 3:
                continue
            payload = zlib.decompress(raw[off : off + clen])
            if len(payload) != ulen:
                raise RuntimeError(f"RSTR tile ({tx},{tz}) len mismatch")
            ox, oy, oz, sx, sy, sz = struct.unpack_from("<6f", payload, 0)
            v_arr = np.frombuffer(payload, dtype=_HM_DTYPE_VERT, count=rv, offset=24)
            pos = np.empty((rv, 3), dtype=np.float32)
            pos[:, 0] = ox + v_arr["qx"].astype(np.float32) * sx
            pos[:, 1] = oy + v_arr["qy"].astype(np.float32) * sy
            pos[:, 2] = oz + v_arr["qz"].astype(np.float32) * sz
            surf = v_arr["c0"]
            feat = v_arr["c1"]
            i_off = 24 + rv * 16
            tris = np.frombuffer(payload, dtype="<u2", count=ri, offset=i_off).reshape(-1, 3)

            # Keep non-skirt triangles (curbs excluded separately by normal / surf)
            is_skirt = (feat[tris[:, 0]] & FEAT_OUTER_SKIRT) | (feat[tris[:, 1]] & FEAT_OUTER_SKIRT) | (feat[tris[:, 2]] & FEAT_OUTER_SKIRT)
            keep = is_skirt == 0
            if not np.any(keep):
                continue
            tris = tris[keep]
            v0 = pos[tris[:, 0]]
            v1 = pos[tris[:, 1]]
            v2 = pos[tris[:, 2]]
            t_surf = surf[tris[:, 0]]
            tiles[(tx, tz)] = (v0, v1, v2, t_surf)
    return tiles


def load_buildings_cga_zone_kinds(cga_bin_path: Path) -> tuple[dict[tuple[int, int], int], dict[int, list[float]]]:
    """
    Parse `buildings_cga.bin` (RCGB v2) to extract:
      - `zone_kinds`: `{ (building_id, local_zone_index): zone_kind }` (where `4 == ZONE_ROOF_SEGMENT`)
      - `bldg_aabbs`: `{ building_id: [xmin, ymin, zmin, xmax, ymax, zmax] }`
    """
    raw = cga_bin_path.read_bytes()
    magic, ver, bldg_cnt, total_zone_cnt, _tgrid, _tsize, _sha, flags, uncomp_len = struct.unpack_from("<4sIIIIf32sII", raw, 0)
    if magic != b"RCGB" or ver < 1:
        raise RuntimeError(f"Unsupported RCGB header in {cga_bin_path}")
    body = zlib.decompress(raw[64:]) if (flags & 1) else raw[64:]
    if len(body) != uncomp_len:
        raise RuntimeError(f"RCGB body length mismatch in {cga_bin_path}")

    bldg_recs: list[tuple[int, int, int]] = []
    bldg_aabbs: dict[int, list[float]] = {}
    off = 0
    for _ in range(bldg_cnt):
        vals = struct.unpack_from("<HBBBBBBI I 3f 3f ff Q IHH", body, off)
        bid = int(vals[0])
        z_cnt = int(vals[6])
        first_zone = int(vals[7])
        bldg_recs.append((bid, z_cnt, first_zone))
        bldg_aabbs[bid] = [
            float(vals[9]), float(vals[10]), float(vals[11]),
            float(vals[12]), float(vals[13]), float(vals[14]),
        ]
        off += 64

    zone_base = bldg_cnt * 64
    zone_kinds: dict[tuple[int, int], int] = {}
    for bid, z_cnt, first_zone in bldg_recs:
        for zi in range(z_cnt):
            z_off = zone_base + (first_zone + zi) * 44
            _sup, z_kind, _mat, _zflags, z_idx = struct.unpack_from("<QBBBB", body, z_off)
            zone_kinds[(bid, int(z_idx))] = int(z_kind)
    return zone_kinds, bldg_aabbs


def _load_rcga_tile_tris_stream(
    path: Path,
    use_col: bool,
    return_bids: bool = False,
    return_zones: bool = False,
    zone_kinds: dict[tuple[int, int], int] | None = None,
) -> tuple:
    """
    Decode `city_X_Y.rcga` render or collision triangles into `(v0, v1, v2, tri_normal)` (float32),
    `(v0, v1, v2, tri_normal, building_ids)` when `return_bids=True`,
    or `(v0, v1, v2, tri_normal, building_ids, local_zone_idxs, zone_kinds_u8)` when `return_zones=True`.
    Matches SionCityCatalog.cs::ParseRcgaTileBytes byte-for-byte.
    """
    raw = path.read_bytes()
    magic, ver, _tx, _tz, bldg_cnt, uncomp_len = struct.unpack_from("<4sIiiII", raw, 0)
    if magic != b"RCGA" or ver != 1:
        raise RuntimeError(f"Unsupported RCGA header in {path}")
    payload = zlib.decompress(raw[24:])
    if len(payload) != uncomp_len:
        raise RuntimeError(f"RCGA len mismatch in {path}")

    off = 0
    b_meta = []
    total_slices = 0
    for _ in range(bldg_cnt):
        bid, z_cnt, _slot = struct.unpack_from("<HBB", payload, off)
        ox, oy, oz, sx, sy, sz = struct.unpack_from("<6f", payload, off + 4)
        first_slice = struct.unpack_from("<I", payload, off + 28)[0]
        b_meta.append((int(bid), z_cnt, first_slice, ox, oy, oz, sx, sy, sz))
        total_slices += z_cnt
        off += 36

    slice_hdrs = np.frombuffer(payload, dtype="<u4", count=total_slices * 4, offset=off).reshape(total_slices, 4)
    off += total_slices * 16

    v0_parts: list[np.ndarray] = []
    v1_parts: list[np.ndarray] = []
    v2_parts: list[np.ndarray] = []
    bid_parts: list[np.ndarray] = []
    zidx_parts: list[np.ndarray] = []
    zkind_parts: list[np.ndarray] = []

    for bid, z_cnt, first_slice, ox, oy, oz, sx, sy, sz in b_meta:
        for local_zi, s in enumerate(range(first_slice, first_slice + z_cnt)):
            rv_cnt, ri_cnt, cv_cnt, ci_cnt = (int(x) for x in slice_hdrs[s])
            if use_col:
                v_cnt, i_cnt, v_off = cv_cnt, ci_cnt, off + rv_cnt * 16 + ri_cnt * 2
            else:
                v_cnt, i_cnt, v_off = rv_cnt, ri_cnt, off
            if v_cnt > 0 and i_cnt >= 3:
                v_arr = np.frombuffer(payload, dtype=_HM_DTYPE_VERT, count=v_cnt, offset=v_off)
                pos = np.empty((v_cnt, 3), dtype=np.float32)
                pos[:, 0] = ox + v_arr["qx"].astype(np.float32) * sx
                pos[:, 1] = oy + v_arr["qy"].astype(np.float32) * sy
                pos[:, 2] = oz + v_arr["qz"].astype(np.float32) * sz
                i_off = v_off + v_cnt * 16
                tris = np.frombuffer(payload, dtype="<u2", count=i_cnt, offset=i_off).reshape(-1, 3)
                n_t = len(tris)
                v0_parts.append(pos[tris[:, 0]])
                v1_parts.append(pos[tris[:, 1]])
                v2_parts.append(pos[tris[:, 2]])
                bid_parts.append(np.full(n_t, bid, dtype=np.int32))
                if return_zones:
                    zidx_parts.append(np.full(n_t, local_zi, dtype=np.int32))
                    zk = zone_kinds.get((bid, local_zi), 255) if zone_kinds is not None else 255
                    zkind_parts.append(np.full(n_t, zk, dtype=np.uint8))
            off += rv_cnt * 16 + ri_cnt * 2 + cv_cnt * 16 + ci_cnt * 2

    if not v0_parts:
        e = np.empty((0, 3), dtype=np.float32)
        if return_zones:
            return e, e, e, e, np.empty(0, dtype=np.int32), np.empty(0, dtype=np.int32), np.empty(0, dtype=np.uint8)
        if return_bids:
            return e, e, e, e, np.empty(0, dtype=np.int32)
        return e, e, e, e

    v0 = np.vstack(v0_parts)
    v1 = np.vstack(v1_parts)
    v2 = np.vstack(v2_parts)
    bids = np.concatenate(bid_parts)
    n = np.cross(v1 - v0, v2 - v0)
    n_len = np.linalg.norm(n, axis=1, keepdims=True)
    valid = n_len[:, 0] > 1e-6
    v0, v1, v2, n, n_len, bids = v0[valid], v1[valid], v2[valid], n[valid], n_len[valid], bids[valid]
    n = (n / n_len).astype(np.float32)
    if return_zones:
        zidxs = np.concatenate(zidx_parts)[valid]
        zkinds = np.concatenate(zkind_parts)[valid]
        return v0, v1, v2, n, bids, zidxs, zkinds
    if return_bids:
        return v0, v1, v2, n, bids
    return v0, v1, v2, n


def load_rcga_tile_tris(path: Path) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Decode `city_X_Y.rcga` render triangles into `(v0, v1, v2, tri_normal)` (float32)."""
    return _load_rcga_tile_tris_stream(path, use_col=False, return_bids=False)


def load_rcga_tile_col_tris(path: Path) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Decode `city_X_Y.rcga` structural collision triangles into `(v0, v1, v2, tri_normal)` (float32)."""
    return _load_rcga_tile_tris_stream(path, use_col=True, return_bids=False)


def load_rcga_tile_tris_with_bids(path: Path) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Decode `city_X_Y.rcga` render triangles into `(v0, v1, v2, tri_normal, building_ids)`."""
    return _load_rcga_tile_tris_stream(path, use_col=False, return_bids=True)


def load_rcga_tile_col_tris_with_bids(path: Path) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Decode `city_X_Y.rcga` structural collision triangles into `(v0, v1, v2, tri_normal, building_ids)`."""
    return _load_rcga_tile_tris_stream(path, use_col=True, return_bids=True)


# ---------------------------------------------------------------------------
# Fast vectorized 2D cell-binned vertical point-in-triangle & 3D point-to-tri
# ---------------------------------------------------------------------------
def _build_tri_grid_2d(
    v0: np.ndarray,
    v1: np.ndarray,
    v2: np.ndarray,
    x0: float,
    z0: float,
    grid_res: int,
    cell_m: float,
    pad_m: float = 0.0,
) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """
    Build CSR-like `(cell_starts, cell_counts, tri_ids)` binning each triangle's
    padded XZ AABB onto a `(grid_res, grid_res)` tile grid.
    """
    n_cells = grid_res * grid_res
    if len(v0) == 0:
        return np.zeros(n_cells, dtype=np.int32), np.zeros(n_cells, dtype=np.int32), np.empty(0, dtype=np.int32)

    tx0 = np.minimum(v0[:, 0], np.minimum(v1[:, 0], v2[:, 0])) - pad_m
    tx1 = np.maximum(v0[:, 0], np.maximum(v1[:, 0], v2[:, 0])) + pad_m
    tz0 = np.minimum(v0[:, 2], np.minimum(v1[:, 2], v2[:, 2])) - pad_m
    tz1 = np.maximum(v0[:, 2], np.maximum(v1[:, 2], v2[:, 2])) + pad_m

    ix0 = np.clip(np.floor((tx0 - x0) / cell_m).astype(np.int32), 0, grid_res - 1)
    ix1 = np.clip(np.floor((tx1 - x0) / cell_m).astype(np.int32), 0, grid_res - 1)
    iz0 = np.clip(np.floor((tz0 - z0) / cell_m).astype(np.int32), 0, grid_res - 1)
    iz1 = np.clip(np.floor((tz1 - z0) / cell_m).astype(np.int32), 0, grid_res - 1)

    nx = ix1 - ix0 + 1
    nz = iz1 - iz0 + 1
    # Guard degenerate giant triangles spanning half a tile
    keep_span = (nx * nz) <= 4096
    c_list: list[np.ndarray] = []
    t_list: list[np.ndarray] = []
    for ti in np.nonzero(keep_span)[0]:
        gx = np.arange(ix0[ti], ix1[ti] + 1, dtype=np.int32)
        gz = np.arange(iz0[ti], iz1[ti] + 1, dtype=np.int32)
        cids = (gz[:, None] * grid_res + gx[None, :]).ravel()
        c_list.append(cids)
        t_list.append(np.full(cids.size, ti, dtype=np.int32))
    if not c_list:
        return np.zeros(n_cells, dtype=np.int32), np.zeros(n_cells, dtype=np.int32), np.empty(0, dtype=np.int32)

    all_c = np.concatenate(c_list)
    all_t = np.concatenate(t_list)
    order = np.argsort(all_c, kind="mergesort")
    all_c = all_c[order]
    all_t = all_t[order]
    counts = np.bincount(all_c, minlength=n_cells).astype(np.int32)
    starts = np.zeros(n_cells, dtype=np.int32)
    starts[1:] = np.cumsum(counts[:-1])
    return starts, counts, all_t


def _eval_vertical_point_in_tris(
    pts: np.ndarray,
    v0: np.ndarray,
    v1: np.ndarray,
    v2: np.ndarray,
    x0: float,
    z0: float,
    grid_res: int,
    cell_m: float,
    max_abs_dy: float = 6.0,
    mode: str = "highest",
) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """
    For each point `(x, y, z)`, find covering triangle in XZ and return:
      `(hit_mask bool, signed_dy float32 = y_pt - y_tri, best_tri_idx int32)`.
    mode='highest' picks the highest covering triangle (best for streets);
    mode='nearest' picks the closest vertical match (best for multi-tier roofs/dormers).
    """
    n_pts = len(pts)
    hit = np.zeros(n_pts, dtype=bool)
    best_dy = np.zeros(n_pts, dtype=np.float32)
    best_tri = np.full(n_pts, -1, dtype=np.int32)
    if n_pts == 0 or len(v0) == 0:
        return hit, best_dy, best_tri

    starts, counts, tri_ids = _build_tri_grid_2d(v0, v1, v2, x0, z0, grid_res, cell_m, pad_m=0.02)
    if tri_ids.size == 0:
        return hit, best_dy, best_tri

    cx = np.clip(np.floor((pts[:, 0] - x0) / cell_m).astype(np.int32), 0, grid_res - 1)
    cz = np.clip(np.floor((pts[:, 2] - z0) / cell_m).astype(np.int32), 0, grid_res - 1)
    cid = cz * grid_res + cx
    p_cnt = counts[cid]
    nonempty = p_cnt > 0
    if not np.any(nonempty):
        return hit, best_dy, best_tri

    p_idx_all = np.nonzero(nonempty)[0]
    best_y_top = np.full(n_pts, -1e9, dtype=np.float32)
    best_abs = np.full(n_pts, max_abs_dy + 1e-3, dtype=np.float32)

    p_cnt_ne = p_cnt[p_idx_all]
    p_start_ne = starts[cid[p_idx_all]]
    max_pairs = 2_000_000
    chunk_lo = 0
    n_ne = len(p_idx_all)

    while chunk_lo < n_ne:
        pair_acc = 0
        chunk_hi = chunk_lo
        while chunk_hi < n_ne and (pair_acc + int(p_cnt_ne[chunk_hi]) <= max_pairs or chunk_hi == chunk_lo):
            pair_acc += int(p_cnt_ne[chunk_hi])
            chunk_hi += 1

        pi_sub = p_idx_all[chunk_lo:chunk_hi]
        st_sub = p_start_ne[chunk_lo:chunk_hi]
        cn_sub = p_cnt_ne[chunk_lo:chunk_hi]

        rep_p = np.repeat(pi_sub, cn_sub)
        offsets = np.arange(pair_acc, dtype=np.int32) - np.repeat(np.cumsum(cn_sub) - cn_sub, cn_sub)
        rep_t = tri_ids[np.repeat(st_sub, cn_sub) + offsets]

        px = pts[rep_p, 0]
        py = pts[rep_p, 1]
        pz = pts[rep_p, 2]
        a = v0[rep_t]
        b = v1[rep_t]
        c = v2[rep_t]

        e1x = b[:, 0] - a[:, 0]
        e1z = b[:, 2] - a[:, 2]
        e2x = c[:, 0] - a[:, 0]
        e2z = c[:, 2] - a[:, 2]
        det = e1x * e2z - e1z * e2x
        ok_det = np.abs(det) > 1e-6
        if np.any(ok_det):
            dx = px[ok_det] - a[ok_det, 0]
            dz = pz[ok_det] - a[ok_det, 2]
            inv_d = 1.0 / det[ok_det]
            u = (dx * e2z[ok_det] - dz * e2x[ok_det]) * inv_d
            v = (e1x[ok_det] * dz - e1z[ok_det] * dx) * inv_d
            inside = (u >= -1e-3) & (v >= -1e-3) & ((u + v) <= 1.001)
            if np.any(inside):
                p_in = rep_p[ok_det][inside]
                t_in = rep_t[ok_det][inside]
                u_in = u[inside]
                v_in = v[inside]
                y_tri = a[ok_det, 1][inside] + u_in * (b[ok_det, 1][inside] - a[ok_det, 1][inside]) + v_in * (c[ok_det, 1][inside] - a[ok_det, 1][inside])
                dy = py[ok_det][inside] - y_tri
                ady = np.abs(dy)
                ok_dy = ady <= max_abs_dy
                if np.any(ok_dy):
                    p_f = p_in[ok_dy]
                    t_f = t_in[ok_dy]
                    y_f = y_tri[ok_dy]
                    dy_f = dy[ok_dy]
                    ady_f = ady[ok_dy]
                    if mode == "highest":
                        ord_h = np.lexsort((-y_f, p_f))
                        p_s = p_f[ord_h]
                        first = np.empty(p_s.size, dtype=bool)
                        first[0] = True
                        first[1:] = p_s[1:] != p_s[:-1]
                        idx_f = ord_h[first]
                        pf_u, yf_u, dy_u, tf_u = p_f[idx_f], y_f[idx_f], dy_f[idx_f], t_f[idx_f]
                        better = yf_u > best_y_top[pf_u]
                        pb = pf_u[better]
                        best_y_top[pb] = yf_u[better]
                        best_dy[pb] = dy_u[better]
                        best_tri[pb] = tf_u[better]
                        hit[pb] = True
                    else:
                        ord_h = np.lexsort((ady_f, p_f))
                        p_s = p_f[ord_h]
                        first = np.empty(p_s.size, dtype=bool)
                        first[0] = True
                        first[1:] = p_s[1:] != p_s[:-1]
                        idx_f = ord_h[first]
                        pf_u, ad_u, dy_u, tf_u = p_f[idx_f], ady_f[idx_f], dy_f[idx_f], t_f[idx_f]
                        better = ad_u < best_abs[pf_u]
                        pb = pf_u[better]
                        best_abs[pb] = ad_u[better]
                        best_dy[pb] = dy_u[better]
                        best_tri[pb] = tf_u[better]
                        hit[pb] = True

        chunk_lo = chunk_hi

    return hit, best_dy, best_tri


def _closest_pts_to_tris_3d(
    p: np.ndarray,
    a: np.ndarray,
    b: np.ndarray,
    c: np.ndarray,
) -> np.ndarray:
    """Exact closest point on triangle (a, b, c) for vectorized arrays (Ericson RTCD 5.1.5)."""
    ab = b - a
    ac = c - a
    ap = p - a
    d1 = np.sum(ab * ap, axis=1)
    d2 = np.sum(ac * ap, axis=1)

    bp = p - b
    d3 = np.sum(ab * bp, axis=1)
    d4 = np.sum(ac * bp, axis=1)

    cp = p - c
    d5 = np.sum(ab * cp, axis=1)
    d6 = np.sum(ac * cp, axis=1)

    vc = d1 * d4 - d3 * d2
    vb = d5 * d2 - d1 * d6
    va = d3 * d6 - d5 * d4
    denom = va + vb + vc
    safe = np.where(np.abs(denom) > 1e-12, denom, 1.0)
    out = a + ((vb / safe)[:, None]) * ab + ((vc / safe)[:, None]) * ac

    m_bc = (va <= 0.0) & ((d4 - d3) >= 0.0) & ((d5 - d6) >= 0.0)
    if np.any(m_bc):
        w = (d4[m_bc] - d3[m_bc]) / np.maximum((d4[m_bc] - d3[m_bc]) + (d5[m_bc] - d6[m_bc]), 1e-12)
        out[m_bc] = b[m_bc] + w[:, None] * (c[m_bc] - b[m_bc])

    m_ac = (vb <= 0.0) & (d2 >= 0.0) & (d6 <= 0.0)
    if np.any(m_ac):
        w = d2[m_ac] / np.maximum(d2[m_ac] - d6[m_ac], 1e-12)
        out[m_ac] = a[m_ac] + w[:, None] * ac[m_ac]

    m_ab = (vc <= 0.0) & (d1 >= 0.0) & (d3 <= 0.0)
    if np.any(m_ab):
        v = d1[m_ab] / np.maximum(d1[m_ab] - d3[m_ab], 1e-12)
        out[m_ab] = a[m_ab] + v[:, None] * ab[m_ab]

    m_c = (d6 >= 0.0) & (d5 <= d6)
    if np.any(m_c):
        out[m_c] = c[m_c]
    m_b = (d3 >= 0.0) & (d4 <= d3)
    if np.any(m_b):
        out[m_b] = b[m_b]
    m_a = (d1 <= 0.0) & (d2 <= 0.0)
    if np.any(m_a):
        out[m_a] = a[m_a]
    return out


def _eval_wall_3d_distance(
    wall_xyz: np.ndarray,
    wall_n: np.ndarray,
    v0: np.ndarray,
    v1: np.ndarray,
    v2: np.ndarray,
    tri_n: np.ndarray,
    x0: float,
    z0: float,
    grid_res: int,
    cell_m: float,
    max_dist_m: float = 2.0,
    return_tri_idx: bool = False,
) -> tuple:
    """
    Nearest wall triangle signed distance along outward `tri_n` for verified vertical wall returns.
    Requires `|dot(tri_n, wall_n)| >= 0.50` so corners don't cross-match orthogonal facades.
    """
    n_pts = len(wall_xyz)
    hit = np.zeros(n_pts, dtype=bool)
    best_sd = np.zeros(n_pts, dtype=np.float32)
    best_tri = np.full(n_pts, -1, dtype=np.int32)
    if n_pts == 0 or len(v0) == 0:
        return (hit, best_sd, best_tri) if return_tri_idx else (hit, best_sd)

    starts, counts, tri_ids = _build_tri_grid_2d(v0, v1, v2, x0, z0, grid_res, cell_m, pad_m=max_dist_m)
    if tri_ids.size == 0:
        return (hit, best_sd, best_tri) if return_tri_idx else (hit, best_sd)

    cx = np.clip(np.floor((wall_xyz[:, 0] - x0) / cell_m).astype(np.int32), 0, grid_res - 1)
    cz = np.clip(np.floor((wall_xyz[:, 2] - z0) / cell_m).astype(np.int32), 0, grid_res - 1)
    cid = cz * grid_res + cx
    p_cnt = counts[cid]
    nonempty = p_cnt > 0
    if not np.any(nonempty):
        return (hit, best_sd, best_tri) if return_tri_idx else (hit, best_sd)

    p_idx_all = np.nonzero(nonempty)[0]
    p_cnt_ne = p_cnt[p_idx_all]
    p_start_ne = starts[cid[p_idx_all]]
    best_abs = np.full(n_pts, max_dist_m + 1e-4, dtype=np.float32)

    max_pairs = 1_500_000
    chunk_lo = 0
    n_ne = len(p_idx_all)
    while chunk_lo < n_ne:
        pair_acc = 0
        chunk_hi = chunk_lo
        while chunk_hi < n_ne and (pair_acc + int(p_cnt_ne[chunk_hi]) <= max_pairs or chunk_hi == chunk_lo):
            pair_acc += int(p_cnt_ne[chunk_hi])
            chunk_hi += 1

        pi_sub = p_idx_all[chunk_lo:chunk_hi]
        st_sub = p_start_ne[chunk_lo:chunk_hi]
        cn_sub = p_cnt_ne[chunk_lo:chunk_hi]

        rep_p = np.repeat(pi_sub, cn_sub)
        offsets = np.arange(pair_acc, dtype=np.int32) - np.repeat(np.cumsum(cn_sub) - cn_sub, cn_sub)
        rep_t = tri_ids[np.repeat(st_sub, cn_sub) + offsets]

        ndot = np.abs(np.sum(wall_n[rep_p] * tri_n[rep_t], axis=1))
        ok_n = ndot >= 0.50
        if np.any(ok_n):
            rp = rep_p[ok_n]
            rt = rep_t[ok_n]
            p = wall_xyz[rp]
            a, b, c = v0[rt], v1[rt], v2[rt]
            ymin = np.minimum(a[:, 1], np.minimum(b[:, 1], c[:, 1])) - max_dist_m
            ymax = np.maximum(a[:, 1], np.maximum(b[:, 1], c[:, 1])) + max_dist_m
            ok_y = (p[:, 1] >= ymin) & (p[:, 1] <= ymax)
            if np.any(ok_y):
                rp, rt, p, a, b, c = rp[ok_y], rt[ok_y], p[ok_y], a[ok_y], b[ok_y], c[ok_y]
                q = _closest_pts_to_tris_3d(p, a, b, c)
                diff = p - q
                dist = np.linalg.norm(diff, axis=1)
                ok_d = dist <= max_dist_m
                if np.any(ok_d):
                    rp, rt, diff, dist = rp[ok_d], rt[ok_d], diff[ok_d], dist[ok_d]
                    signed = np.where(np.sum(diff * tri_n[rt], axis=1) >= 0.0, dist, -dist)
                    ord_w = np.lexsort((dist, rp))
                    rp_s = rp[ord_w]
                    first = np.empty(rp_s.size, dtype=bool)
                    first[0] = True
                    first[1:] = rp_s[1:] != rp_s[:-1]
                    idx_f = ord_w[first]
                    pf_u, d_u, sd_u, t_u = rp[idx_f], dist[idx_f], signed[idx_f], rt[idx_f]
                    better = d_u < best_abs[pf_u]
                    pb = pf_u[better]
                    best_abs[pb] = d_u[better]
                    best_sd[pb] = sd_u[better]
                    best_tri[pb] = t_u[better]
                    hit[pb] = True

        chunk_lo = chunk_hi

    return (hit, best_sd, best_tri) if return_tri_idx else (hit, best_sd)


# ---------------------------------------------------------------------------
# Bidirectional v2 helpers: area-weighted surface sampling, topology, doritos
# ---------------------------------------------------------------------------
def _sample_triangles_area_weighted(
    v0: np.ndarray,
    v1: np.ndarray,
    v2: np.ndarray,
    spacing_m: float,
    max_per_tri: int = 64,
    seed: int = 2026,
) -> tuple[np.ndarray, np.ndarray]:
    """
    Deterministically sample points across triangles proportional to triangle area
    at ~`spacing_m` spacing. Returns `(sample_xyz float32 (M,3), sample_tri_idx int32 (M,))`.
    """
    if len(v0) == 0:
        return np.empty((0, 3), dtype=np.float32), np.empty(0, dtype=np.int32)
    areas = 0.5 * np.linalg.norm(np.cross(v1 - v0, v2 - v0), axis=1)
    cell_area = max(spacing_m * spacing_m, 1e-4)
    counts = np.clip(np.rint(areas / cell_area).astype(np.int32), 1, max_per_tri)
    counts[areas < 1e-3] = 0
    total = int(np.sum(counts))
    if total == 0:
        return np.empty((0, 3), dtype=np.float32), np.empty(0, dtype=np.int32)

    tri_idx = np.repeat(np.arange(len(v0), dtype=np.int32), counts)
    rng = np.random.default_rng(seed)
    r1 = rng.random(total, dtype=np.float32)
    r2 = rng.random(total, dtype=np.float32)
    sr1 = np.sqrt(r1)
    w0 = 1.0 - sr1
    w1 = sr1 * (1.0 - r2)
    w2 = sr1 * r2
    pts = (
        w0[:, None] * v0[tri_idx]
        + w1[:, None] * v1[tri_idx]
        + w2[:, None] * v2[tri_idx]
    ).astype(np.float32)
    return pts, tri_idx


def _compute_slice_topology(
    v0: np.ndarray,
    v1: np.ndarray,
    v2: np.ndarray,
    skirt_y_q: int,
) -> tuple[int, int]:
    """
    Vectorized per-slice watertightness & winding check:
      - `open_or_nonmanifold_edges`: boundary edges (count == 1, ignoring ground-skirt bottom edges)
        PLUS non-manifold edges (count > 2).
      - `inward_tri_count`: triangles incident to same-direction 2-manifold edge conflicts, or all
        triangles in this slice if slice signed volume is significantly negative (< -0.5 m^3).
    """
    n_tris = len(v0)
    if n_tris == 0:
        return 0, 0

    all_v = np.stack([v0, v1, v2], axis=1)  # (N, 3, 3)
    q = np.rint(all_v * 50.0).astype(np.int64)
    q_min = q.min(axis=(0, 1))
    qs = (q - q_min).astype(np.uint64)
    vkey = (qs[:, :, 0] << np.uint64(42)) | (qs[:, :, 1] << np.uint64(21)) | qs[:, :, 2]

    u = np.concatenate([vkey[:, 0], vkey[:, 1], vkey[:, 2]])
    v = np.concatenate([vkey[:, 1], vkey[:, 2], vkey[:, 0]])
    uy = np.concatenate([q[:, 0, 1], q[:, 1, 1], q[:, 2, 1]])
    vy = np.concatenate([q[:, 1, 1], q[:, 2, 1], q[:, 0, 1]])
    t_idx = np.tile(np.arange(n_tris, dtype=np.int32), 3)

    non_deg = u != v
    u, v, uy, vy, t_idx = u[non_deg], v[non_deg], uy[non_deg], vy[non_deg], t_idx[non_deg]
    if u.size == 0:
        return 0, 0

    lo = np.minimum(u, v)
    hi = np.maximum(u, v)
    is_fwd = u < v

    edge_dt = np.dtype([("lo", "<u8"), ("hi", "<u8")])
    undir = np.empty(u.size, dtype=edge_dt)
    undir["lo"] = lo
    undir["hi"] = hi

    order = np.argsort(undir, kind="mergesort")
    undir_s = undir[order]
    fwd_s = is_fwd[order]
    uy_s = uy[order]
    vy_s = vy[order]
    ti_s = t_idx[order]

    chg = np.empty(undir_s.size, dtype=bool)
    chg[0] = True
    chg[1:] = undir_s[1:] != undir_s[:-1]
    starts = np.nonzero(chg)[0]
    ends = np.append(starts[1:], undir_s.size)
    counts = ends - starts

    # 1) Open boundary edges (count == 1, ignoring ground-skirt bottom) + non-manifold edges (count > 2)
    is_open = counts == 1
    if np.any(is_open):
        open_idx = starts[is_open]
        is_skirt_edge = (uy_s[open_idx] <= skirt_y_q) & (vy_s[open_idx] <= skirt_y_q)
        open_boundary = int(np.count_nonzero(~is_skirt_edge))
    else:
        open_boundary = 0
    non_manifold = int(np.count_nonzero(counts > 2))
    open_edge_count = open_boundary + non_manifold

    # 2) Winding-inconsistent 2-manifold edges (count == 2 with both directed the same way)
    is_two = counts == 2
    bad_tri_mask = np.zeros(n_tris, dtype=bool)
    if np.any(is_two):
        s2 = starts[is_two]
        same_dir = fwd_s[s2] == fwd_s[s2 + 1]
        if np.any(same_dir):
            bad_s = s2[same_dir]
            bad_tri_mask[ti_s[bad_s]] = True
            bad_tri_mask[ti_s[bad_s + 1]] = True
    inward_tri_count = int(np.count_nonzero(bad_tri_mask))

    # 3) Per-slice signed volume relative to slice centroid
    sc = np.mean((v0 + v1 + v2) / 3.0, axis=0)
    signed_vol = float(np.sum(np.einsum("ij,ij->i", v0 - sc, np.cross(v1 - sc, v2 - sc))) / 6.0)
    if signed_vol < -0.5 and open_boundary == 0:
        inward_tri_count = max(inward_tri_count, n_tris)

    return open_edge_count, inward_tri_count


def _compute_building_topology(
    v0: np.ndarray,
    v1: np.ndarray,
    v2: np.ndarray,
    z_idxs: np.ndarray | None = None,
) -> tuple[int, int]:
    """
    Evaluate watertightness & winding per individual RCGA zone slice (so a small inverted
    slice is never masked by a large outward slice) and sum across slices.
    """
    n_tris = len(v0)
    if n_tris == 0:
        return 0, 0

    ymin = float(min(v0[:, 1].min(), v1[:, 1].min(), v2[:, 1].min()))
    skirt_y_q = int(round((ymin + 0.25) * 50.0))

    if z_idxs is None:
        return _compute_slice_topology(v0, v1, v2, skirt_y_q)

    total_open = 0
    total_inward = 0
    for zi in np.unique(z_idxs):
        m = z_idxs == zi
        oe, it = _compute_slice_topology(v0[m], v1[m], v2[m], skirt_y_q)
        total_open += oe
        total_inward += it
    return total_open, total_inward


class BuildingAccumulator:
    """Per-building bidirectional audit accumulator."""

    __slots__ = (
        "building_id",
        "tile_xy",
        "aabb_min",
        "aabb_max",
        "roof_r2s",
        "roof_s2r",
        "wall_total_pts",
        "wall_hit_pts",
        "wall_hits",
        "open_edge_count",
        "inward_tri_count",
        "worst_normal_acc",
        "worst_normal_weight",
        "render_tri_count",
    )

    def __init__(self, building_id: int, tile_xy: tuple[int, int], aabb_min: np.ndarray, aabb_max: np.ndarray) -> None:
        self.building_id = building_id
        self.tile_xy = [int(tile_xy[0]), int(tile_xy[1])]
        self.aabb_min = aabb_min.astype(np.float64)
        self.aabb_max = aabb_max.astype(np.float64)
        self.roof_r2s = ResidualStats(max_sample=25_000, seed=1000 + building_id)
        self.roof_s2r = ResidualStats(max_sample=25_000, seed=2000 + building_id)
        self.wall_total_pts = 0
        self.wall_hit_pts = 0
        self.wall_hits = ResidualStats(max_sample=25_000, seed=3000 + building_id)
        self.open_edge_count = 0
        self.inward_tri_count = 0
        self.worst_normal_acc = np.zeros(3, dtype=np.float64)
        self.worst_normal_weight = 0.0
        self.render_tri_count = 0

    def merge_aabb(self, aabb_min: np.ndarray, aabb_max: np.ndarray) -> None:
        self.aabb_min = np.minimum(self.aabb_min, aabb_min)
        self.aabb_max = np.maximum(self.aabb_max, aabb_max)

    def add_worst_normal(self, normal_vec: np.ndarray, weight: float) -> None:
        if weight > 0.0 and np.all(np.isfinite(normal_vec)):
            self.worst_normal_acc += normal_vec * weight
            self.worst_normal_weight += weight

    def to_record(self) -> dict:
        r2s_d = self.roof_r2s.to_dict()
        s2r_d = self.roof_s2r.to_dict()
        w_d = self.wall_hits.to_dict()

        roof_r2s_rms = float(r2s_d.get("rms_cm", 0.0)) if r2s_d.get("count", 0) > 0 else 0.0
        roof_r2s_p95 = float(r2s_d.get("abs_p95_cm", 0.0)) if r2s_d.get("count", 0) > 0 else 0.0
        roof_s2r_rms = float(s2r_d.get("rms_cm", 0.0)) if s2r_d.get("count", 0) > 0 else 0.0
        roof_s2r_p95 = float(s2r_d.get("abs_p95_cm", 0.0)) if s2r_d.get("count", 0) > 0 else 0.0
        roof_s2r_gt75 = float(s2r_d.get("pct_gt_75cm", 0.0)) if s2r_d.get("count", 0) > 0 else 0.0

        wall_hit_pct = round(100.0 * self.wall_hit_pts / self.wall_total_pts, 2) if self.wall_total_pts > 0 else 100.0
        wall_p50 = float(w_d.get("abs_p50_cm", 0.0)) if w_d.get("count", 0) > 0 else 0.0
        wall_p95 = float(w_d.get("abs_p95_cm", 0.0)) if w_d.get("count", 0) > 0 else 0.0

        # Normalize worst_face_normal (horizontal fallback to +Z)
        n_len = float(np.linalg.norm(self.worst_normal_acc))
        if n_len > 1e-6:
            wn = (self.worst_normal_acc / n_len).tolist()
        else:
            wn = [0.0, 0.0, 1.0]

        error_codes: list[str] = []
        if s2r_d.get("count", 0) >= 10 and (roof_s2r_gt75 >= 20.0 or roof_s2r_p95 >= 120.0):
            error_codes.append("ROOF_S2R_HALLUCINATION")
        if r2s_d.get("count", 0) >= 20 and (roof_r2s_rms >= 60.0 or roof_r2s_p95 >= 120.0):
            error_codes.append("ROOF_R2S_HIGH")
        if self.wall_total_pts >= 30 and wall_hit_pct < 70.0:
            error_codes.append("WALL_LOW_HIT_PCT")
        if w_d.get("count", 0) >= 20 and wall_p95 >= 75.0:
            error_codes.append("WALL_HIGH_P95")
        if self.open_edge_count > 0:
            error_codes.append("OPEN_EDGES")
        if self.inward_tri_count > 0:
            error_codes.append("INWARD_TRIS")

        if "ROOF_S2R_HALLUCINATION" in error_codes or "ROOF_R2S_HIGH" in error_codes:
            suspected_stage = "cga_roof_fit"
        elif "WALL_LOW_HIT_PCT" in error_codes or "WALL_HIGH_P95" in error_codes:
            suspected_stage = "cga_wall_extrusion"
        elif "OPEN_EDGES" in error_codes or "INWARD_TRIS" in error_codes:
            suspected_stage = "cga_shell_topology"
        else:
            suspected_stage = "clean"

        # Composite severity score for ranking worst buildings
        severity = (
            (roof_s2r_rms / 25.0) * (1.0 if s2r_d.get("count", 0) >= 10 else 0.0)
            + (roof_s2r_gt75 / 15.0) * (1.0 if s2r_d.get("count", 0) >= 10 else 0.0)
            + (roof_r2s_rms / 25.0) * (1.0 if r2s_d.get("count", 0) >= 20 else 0.0)
            + ((100.0 - wall_hit_pct) / 12.0) * (1.0 if self.wall_total_pts >= 30 else 0.0)
            + (wall_p95 / 35.0) * (1.0 if w_d.get("count", 0) >= 20 else 0.0)
            + min(5.0, self.open_edge_count * 0.25)
            + min(5.0, self.inward_tri_count * 0.05)
        )

        return {
            "building_id": self.building_id,
            "tile_xy": self.tile_xy,
            "world_aabb": [
                round(float(self.aabb_min[0]), 2),
                round(float(self.aabb_min[1]), 2),
                round(float(self.aabb_min[2]), 2),
                round(float(self.aabb_max[0]), 2),
                round(float(self.aabb_max[1]), 2),
                round(float(self.aabb_max[2]), 2),
            ],
            "roof_r2s_count": int(r2s_d.get("count", 0)),
            "roof_r2s_rms_cm": round(roof_r2s_rms, 2),
            "roof_r2s_p95_cm": round(roof_r2s_p95, 2),
            "roof_s2r_count": int(s2r_d.get("count", 0)),
            "roof_s2r_rms_cm": round(roof_s2r_rms, 2),
            "roof_s2r_p95_cm": round(roof_s2r_p95, 2),
            "roof_s2r_gt75_pct": round(roof_s2r_gt75, 2),
            "wall_total_pts": int(self.wall_total_pts),
            "wall_hit_pct": round(wall_hit_pct, 2),
            "wall_p50_cm": round(wall_p50, 2),
            "wall_p95_cm": round(wall_p95, 2),
            "open_edge_count": int(self.open_edge_count),
            "inward_tri_count": int(self.inward_tri_count),
            "worst_face_normal": [round(float(x), 4) for x in wn],
            "error_codes": error_codes,
            "suspected_stage": suspected_stage,
            "severity_score": round(float(severity), 3),
        }


# ---------------------------------------------------------------------------
# Main audit driver
# ---------------------------------------------------------------------------
def _old_town_mask(pts: np.ndarray) -> np.ndarray:
    return (
        (pts[:, 0] >= OLD_TOWN_XMIN) & (pts[:, 0] <= OLD_TOWN_XMAX)
        & (pts[:, 2] >= OLD_TOWN_ZMIN) & (pts[:, 2] <= OLD_TOWN_ZMAX)
    )


def _hillside_mask(pts: np.ndarray) -> np.ndarray:
    return (
        (pts[:, 0] >= HILLSIDE_XMIN) & (pts[:, 0] <= HILLSIDE_XMAX)
        & (pts[:, 2] >= HILLSIDE_ZMIN) & (pts[:, 2] <= HILLSIDE_ZMAX)
    )


def _detect_dorito_tiles(
    sion_dir: Path,
    hm: np.ndarray,
    hm_cell_m: float,
    rstr_tiles: dict[tuple[int, int], tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]],
) -> dict[tuple[int, int], dict]:
    """
    Competing-ground-plane ("dorito") detector:
    Compare un-cut pixels in `terrain_cutout_mask.png` (`mask < 128`, i.e. < 0.5) against
    horizontal RSTR deck triangles (`heightmap_y - rstr_y > 0.15m`, excluding steep cliffs/stairs).
    """
    cutout_path = sion_dir / "terrain_cutout_mask.png"
    results: dict[tuple[int, int], dict] = {}
    if not cutout_path.exists():
        print("  [Dorito] terrain_cutout_mask.png not found; skipping dorito detector.", flush=True)
        return results

    cutout = imagecodecs.png_decode(cutout_path.read_bytes())
    if cutout.ndim == 3:
        cutout = cutout[..., 0]
    res = cutout.shape[0]
    px_per_tile = res // TILE_GRID
    px_size_m = ARENA_SIZE_M / res
    px_area_m2 = px_size_m * px_size_m

    for key, (v0, v1, v2, t_surf) in sorted(rstr_tiles.items()):
        tx, tz = key
        tn = np.cross(v1 - v0, v2 - v0)
        tl = np.linalg.norm(tn, axis=1)
        good = (tl > 1e-6) & (~np.isin(t_surf, (SURF_GRANITE_CURB, SURF_RAIL_BALLAST, SURF_STEEL_RAIL_TIMBER)))
        good[good] &= np.abs(tn[good, 1] / tl[good]) >= 0.70
        if not np.any(good):
            continue
        gv0, gv1, gv2 = v0[good], v1[good], v2[good]

        r0, r1 = tz * px_per_tile, (tz + 1) * px_per_tile
        c0, c1 = tx * px_per_tile, (tx + 1) * px_per_tile
        tile_cut = cutout[r0:r1, c0:c1]
        uncut_rc = np.argwhere(tile_cut < 128)
        if len(uncut_rc) == 0:
            continue

        x0 = -HALF_EXTENT_M + tx * TILE_SIZE_M
        z0 = -HALF_EXTENT_M + tz * TILE_SIZE_M
        px = x0 + (uncut_rc[:, 1].astype(np.float32) + 0.5) * px_size_m
        pz = z0 + (uncut_rc[:, 0].astype(np.float32) + 0.5) * px_size_m
        hm_y = sample_heightmap_chunked(hm, hm_cell_m, px, pz)

        # Exclude steep cliffs / stairs (heightmap slope >= 0.55)
        gx = (sample_heightmap_chunked(hm, hm_cell_m, px + 1.0, pz) - sample_heightmap_chunked(hm, hm_cell_m, px - 1.0, pz)) * 0.5
        gz = (sample_heightmap_chunked(hm, hm_cell_m, px, pz + 1.0) - sample_heightmap_chunked(hm, hm_cell_m, px, pz - 1.0)) * 0.5
        gentle = np.hypot(gx, gz) < 0.55
        if not np.any(gentle):
            continue

        px_g, py_g, pz_g = px[gentle], hm_y[gentle], pz[gentle]
        pts_g = np.column_stack([px_g, py_g, pz_g])
        hit, dy, _ = _eval_vertical_point_in_tris(
            pts_g, gv0, gv1, gv2, x0, z0, grid_res=96, cell_m=2.0, max_abs_dy=6.0, mode="highest"
        )
        # dy = hm_y - rstr_y; > 0.15m means un-cut terrain pokes above street deck!
        dorito = hit & (dy > 0.15)
        n_dorito = int(np.count_nonzero(dorito))
        if n_dorito == 0:
            continue

        d_vals = dy[dorito]
        d_px = px_g[dorito]
        d_pz = pz_g[dorito]
        worst_i = int(np.argmax(d_vals))
        results[key] = {
            "tile_xy": [int(tx), int(tz)],
            "dorito_pixel_count": n_dorito,
            "dorito_area_m2": round(n_dorito * px_area_m2, 2),
            "max_protrusion_cm": round(float(d_vals[worst_i]) * 100.0, 2),
            "p95_protrusion_cm": round(float(np.percentile(d_vals, 95)) * 100.0, 2),
            "worst_xz": [round(float(d_px[worst_i]), 2), round(float(d_pz[worst_i]), 2)],
        }

    return results


def run_audit(
    sion_dir: Path,
    indexed_dir: Path,
    out_json: Path | None,
    max_pts_per_tile_c2: int = 1_000_000,
    max_pts_per_tile_c6: int = 1_000_000,
    v2_out: Path | None = None,
    top_k: int = 25,
    top_k_streets: int = 16,
) -> dict:
    t_all = time.perf_counter()
    manifest_path = indexed_dir / "manifest.json"
    if not manifest_path.exists():
        raise FileNotFoundError(f"Missing indexed point store manifest: {manifest_path}")
    idx_manifest = json.loads(manifest_path.read_text(encoding="utf-8"))

    print(f"[Audit v2] Loading baked Sion assets from {sion_dir}...", flush=True)
    hm, hm_cell_m = load_rdhm_v2(sion_dir / "heightmap_05m.u16z")
    rstr_tiles = load_rstr_tiles(sion_dir / "streets_sion.rstr")
    print(f"  Loaded heightmap {hm.shape} (cell={hm_cell_m:.3f}m), RSTR populated tiles={len(rstr_tiles)}", flush=True)

    # Load terrain_surface_mask.png (2048x2048 RGBA: R=rock, G=grass, B=asphalt/bldg, A=water)
    sm_path = sion_dir / "terrain_surface_mask.png"
    urban_mask_2048 = np.zeros((2048, 2048), dtype=bool)
    water_mask_2048 = np.zeros((2048, 2048), dtype=bool)
    if sm_path.exists():
        sm = imagecodecs.png_decode(sm_path.read_bytes())
        if sm.ndim == 3 and sm.shape[0] == 2048 and sm.shape[1] == 2048:
            urban_mask_2048 = sm[..., 2] > 128
            water_mask_2048 = sm[..., 3] > 80

    # Load zone_kind metadata from buildings_cga.bin (so roof_s2r strictly samples ZONE_ROOF_SEGMENT == 4)
    cga_bin_path = sion_dir / "buildings_cga.bin"
    zone_kinds: dict[tuple[int, int], int] | None = None
    if cga_bin_path.exists():
        zone_kinds, _ = load_buildings_cga_zone_kinds(cga_bin_path)
        print(f"  Loaded {len(zone_kinds):,} zone kinds from {cga_bin_path.name}.", flush=True)
    else:
        print(f"  WARNING: {cga_bin_path} not found; falling back to normal-only roof filtering.", flush=True)

    # Pre-index RCGA tiles by (tx, tz)
    rcga_paths: dict[tuple[int, int], Path] = {}
    for p in (sion_dir / "tiles").glob("city_*_*.rcga"):
        parts = p.stem.split("_")
        if len(parts) == 3:
            rcga_paths[(int(parts[1]), int(parts[2]))] = p
    print(f"  Found {len(rcga_paths)} RCGA tile files.", flush=True)

    # -----------------------------------------------------------------------
    # Pre-pass: Per-building topology + AABBs + sim->real surface samples
    # -----------------------------------------------------------------------
    t_pre = time.perf_counter()
    buildings: dict[int, BuildingAccumulator] = {}
    # Per-tile building AABB index for attributing wall misses cleanly
    tile_bldg_aabbs: dict[tuple[int, int], tuple[np.ndarray, np.ndarray, np.ndarray]] = {}
    # Per-tile sampled sim roof points (xyz, bid) and best sim->real 3D distance
    roof_s2r_samples: dict[tuple[int, int], tuple[np.ndarray, np.ndarray, np.ndarray]] = {}
    # Per-tile sampled sim street deck points (xyz) and best sim->real 3D distance
    street_s2r_samples: dict[tuple[int, int], tuple[np.ndarray, np.ndarray]] = {}

    for key, rpath in sorted(rcga_paths.items()):
        v0, v1, v2, tn, bids, zidxs, zkinds = _load_rcga_tile_tris_stream(
            rpath, use_col=False, return_bids=True, return_zones=True, zone_kinds=zone_kinds
        )
        if len(v0) == 0:
            continue

        # Group triangles by building_id in this tile
        order = np.argsort(bids, kind="mergesort")
        bids_s = bids[order]
        chg = np.empty(len(bids_s), dtype=bool)
        chg[0] = True
        chg[1:] = bids_s[1:] != bids_s[:-1]
        starts = np.nonzero(chg)[0]
        ends = np.append(starts[1:], len(bids_s))

        t_bids_list: list[int] = []
        t_min_list: list[np.ndarray] = []
        t_max_list: list[np.ndarray] = []

        for s, e in zip(starts.tolist(), ends.tolist()):
            bid = int(bids_s[s])
            idx = order[s:e]
            bv0, bv1, bv2, bzi = v0[idx], v1[idx], v2[idx], zidxs[idx]
            bmin = np.minimum(bv0.min(axis=0), np.minimum(bv1.min(axis=0), bv2.min(axis=0)))
            bmax = np.maximum(bv0.max(axis=0), np.maximum(bv1.max(axis=0), bv2.max(axis=0)))
            open_e, inward_t = _compute_building_topology(bv0, bv1, bv2, z_idxs=bzi)

            acc = buildings.get(bid)
            if acc is None:
                acc = BuildingAccumulator(bid, key, bmin, bmax)
                buildings[bid] = acc
            else:
                acc.merge_aabb(bmin, bmax)
            acc.open_edge_count += open_e
            acc.inward_tri_count += inward_t
            acc.render_tri_count += int(len(idx))

            t_bids_list.append(bid)
            t_min_list.append(bmin)
            t_max_list.append(bmax)

        if t_bids_list:
            tile_bldg_aabbs[key] = (
                np.array(t_bids_list, dtype=np.int32),
                np.vstack(t_min_list).astype(np.float32),
                np.vstack(t_max_list).astype(np.float32),
            )

        # Sample upward-facing ZONE_ROOF_SEGMENT (z_kind == 4) triangles at ~0.75m spacing for sim->real audit
        if zone_kinds is not None:
            m_roof = (zkinds == ZONE_ROOF_SEGMENT) & (tn[:, 1] >= 0.35)
        else:
            m_roof = tn[:, 1] >= 0.35
        if np.any(m_roof):
            rv0, rv1, rv2, rbids = v0[m_roof], v1[m_roof], v2[m_roof], bids[m_roof]
            s_pts, s_tri = _sample_triangles_area_weighted(rv0, rv1, rv2, spacing_m=0.75, max_per_tri=64, seed=2026 + key[0] * 31 + key[1])
            if len(s_pts) > 0:
                roof_s2r_samples[key] = (
                    s_pts,
                    rbids[s_tri],
                    np.full(len(s_pts), np.inf, dtype=np.float32),
                )

    for key, (v0, v1, v2, t_surf) in sorted(rstr_tiles.items()):
        tn = np.cross(v1 - v0, v2 - v0)
        tl = np.linalg.norm(tn, axis=1)
        good = (tl > 1e-6) & (t_surf != SURF_GRANITE_CURB)
        good[good] &= np.abs(tn[good, 1] / tl[good]) >= 0.5
        if not np.any(good):
            continue
        s_pts, _ = _sample_triangles_area_weighted(v0[good], v1[good], v2[good], spacing_m=1.0, max_per_tri=64, seed=4096 + key[0] * 31 + key[1])
        if len(s_pts) > 0:
            street_s2r_samples[key] = (s_pts, np.full(len(s_pts), np.inf, dtype=np.float32))

    print(
        f"  [Pre-pass] Indexed {len(buildings):,} buildings, "
        f"{sum(len(v[0]) for v in roof_s2r_samples.values()):,} roof s2r samples, "
        f"{sum(len(v[0]) for v in street_s2r_samples.values()):,} street s2r samples in {time.perf_counter() - t_pre:.1f}s",
        flush=True,
    )

    # Competing-ground-plane ("dorito") detection per street tile
    t_dor = time.perf_counter()
    dorito_by_tile = _detect_dorito_tiles(sion_dir, hm, hm_cell_m, rstr_tiles)
    print(
        f"  [Dorito] Found {len(dorito_by_tile)} tiles with competing un-cut terrain "
        f"(total area={sum(v['dorito_area_m2'] for v in dorito_by_tile.values()):.1f} m^2) in {time.perf_counter() - t_dor:.1f}s",
        flush=True,
    )

    # -----------------------------------------------------------------------
    # Global & per-tile accumulators
    # -----------------------------------------------------------------------
    hm_all = ResidualStats()
    hm_rural = ResidualStats()
    hm_old_town = ResidualStats()
    hm_hillside_steep = ResidualStats()

    str_all = ResidualStats()
    str_paved = ResidualStats()
    str_old_town = ResidualStats()
    str_by_surf: dict[str, ResidualStats] = {name: ResidualStats(max_sample=1_000_000) for name in SURF_NAMES.values()}
    str_ot_by_surf: dict[str, ResidualStats] = {name: ResidualStats(max_sample=500_000) for name in SURF_NAMES.values()}
    str_r2s_by_tile: dict[tuple[int, int], ResidualStats] = {}
    ot_c2_total = 0
    ot_c2_street_hit = 0
    ot_c2_roof_covered = 0
    ot_c2_neither = 0

    roof_all_vert = ResidualStats()
    roof_all_perp = ResidualStats()
    roof_all_flat_perp = ResidualStats()
    roof_all_pitched_perp = ResidualStats()
    roof_ot_vert = ResidualStats()
    roof_ot_perp = ResidualStats()
    roof_ot_flat_perp = ResidualStats()
    roof_ot_pitched_perp = ResidualStats()
    roof_all_miss_over_50cm = 0
    roof_all_hits = 0

    wall_all = ResidualStats(max_sample=1_000_000)
    wall_ot = ResidualStats(max_sample=500_000)
    wall_hillside = ResidualStats(max_sample=500_000)
    wall_col_all = ResidualStats(max_sample=1_000_000)
    wall_col_ot = ResidualStats(max_sample=500_000)
    wall_col_hillside = ResidualStats(max_sample=500_000)
    wall_col_c1 = ResidualStats(max_sample=500_000)
    wall_col_c6 = ResidualStats(max_sample=1_000_000)
    wall_input_total = 0
    wall_input_ot = 0

    # -----------------------------------------------------------------------
    # Iterate 1km LAS indexed point shards
    # -----------------------------------------------------------------------
    for ti, tinfo in enumerate(idx_manifest["tiles"], start=1):
        npz_path = indexed_dir / tinfo["indexed_file"]
        t0 = time.perf_counter()
        data = np.load(npz_path)
        c2 = data["c2_xyz"]
        c6 = data["c6_xyz"]
        w_xyz = data["wall_xyz"]
        w_n = data["wall_normal"]
        w_cls = data["wall_cls"] if "wall_cls" in data else np.full(len(w_xyz), 6, dtype=np.uint8)

        def _clip_arena(arr: np.ndarray) -> np.ndarray:
            if len(arr) == 0:
                return arr
            m = (arr[:, 0] >= -HALF_EXTENT_M) & (arr[:, 0] < HALF_EXTENT_M) & (arr[:, 2] >= -HALF_EXTENT_M) & (arr[:, 2] < HALF_EXTENT_M)
            return arr[m]

        c2 = _clip_arena(c2)
        c6 = _clip_arena(c6)
        if len(w_xyz) > 0:
            mw = (w_xyz[:, 0] >= -HALF_EXTENT_M) & (w_xyz[:, 0] < HALF_EXTENT_M) & (w_xyz[:, 2] >= -HALF_EXTENT_M) & (w_xyz[:, 2] < HALF_EXTENT_M)
            w_xyz = w_xyz[mw]
            w_n = w_n[mw]
            w_cls = w_cls[mw]

        if len(c2) > max_pts_per_tile_c2:
            ot_m = _old_town_mask(c2)
            hs_m = _hillside_mask(c2) & (~ot_m)
            keep_core = ot_m | hs_m
            core_pts = c2[keep_core]
            rest_pts = c2[~keep_core]
            rem = max(0, max_pts_per_tile_c2 - len(core_pts))
            if len(rest_pts) > rem and rem > 0:
                idx = np.linspace(0, len(rest_pts) - 1, rem, dtype=np.int64)
                c2_eval = np.vstack([core_pts, rest_pts[idx]])
            elif rem == 0:
                c2_eval = core_pts
            else:
                c2_eval = c2
        else:
            c2_eval = c2

        if len(c6) > max_pts_per_tile_c6:
            ot_m6 = _old_town_mask(c6)
            core6 = c6[ot_m6]
            rest6 = c6[~ot_m6]
            rem6 = max(0, max_pts_per_tile_c6 - len(core6))
            if len(rest6) > rem6 and rem6 > 0:
                idx6 = np.linspace(0, len(rest6) - 1, rem6, dtype=np.int64)
                c6_eval = np.vstack([core6, rest6[idx6]])
            elif rem6 == 0:
                c6_eval = core6
            else:
                c6_eval = c6
        else:
            c6_eval = c6

        # 1) Heightmap vs Class 2 (signed = lidar_y - heightmap_y)
        if len(c2_eval) > 0:
            hm_y = sample_heightmap_chunked(hm, hm_cell_m, c2_eval[:, 0], c2_eval[:, 2])
            dy_hm = c2_eval[:, 1] - hm_y
            hm_all.add(dy_hm)

            mc = np.clip(np.floor((c2_eval[:, 0] + HALF_EXTENT_M) / 1.5).astype(np.int32), 0, 2047)
            mr = np.clip(np.floor((c2_eval[:, 2] + HALF_EXTENT_M) / 1.5).astype(np.int32), 0, 2047)
            is_rural = (~urban_mask_2048[mr, mc]) & (~water_mask_2048[mr, mc])
            hm_rural.add(dy_hm[is_rural])

            ot2 = _old_town_mask(c2_eval)
            if np.any(ot2):
                hm_old_town.add(dy_hm[ot2])
                ot_c2_total += int(np.count_nonzero(ot2))

            hs2 = _hillside_mask(c2_eval)
            if np.any(hs2):
                px = c2_eval[hs2, 0]
                pz = c2_eval[hs2, 2]
                gx = (sample_heightmap_chunked(hm, hm_cell_m, px + 1.0, pz) - sample_heightmap_chunked(hm, hm_cell_m, px - 1.0, pz)) * 0.5
                gz = (sample_heightmap_chunked(hm, hm_cell_m, px, pz + 1.0) - sample_heightmap_chunked(hm, hm_cell_m, px, pz - 1.0)) * 0.5
                steep = np.hypot(gx, gz) >= 0.30
                if np.any(steep):
                    hm_hillside_steep.add(dy_hm[hs2][steep])

        def _bin_192(pts: np.ndarray) -> dict[tuple[int, int], np.ndarray]:
            if len(pts) == 0:
                return {}
            tx = np.clip(np.floor((pts[:, 0] + HALF_EXTENT_M) / TILE_SIZE_M).astype(np.int32), 0, TILE_GRID - 1)
            tz = np.clip(np.floor((pts[:, 2] + HALF_EXTENT_M) / TILE_SIZE_M).astype(np.int32), 0, TILE_GRID - 1)
            tid = tz * TILE_GRID + tx
            order = np.argsort(tid, kind="mergesort")
            tid_s = tid[order]
            chg = np.empty(len(tid_s), dtype=bool)
            chg[0] = True
            chg[1:] = tid_s[1:] != tid_s[:-1]
            starts = np.nonzero(chg)[0]
            ends = np.append(starts[1:], len(tid_s))
            out: dict[tuple[int, int], np.ndarray] = {}
            for s, e in zip(starts.tolist(), ends.tolist()):
                k = int(tid_s[s])
                out[(k % TILE_GRID, k // TILE_GRID)] = order[s:e]
            return out

        c2_bins = _bin_192(c2_eval)
        c6_bins = _bin_192(c6_eval)
        w_bins = _bin_192(w_xyz)

        # Update sim->real cKDTree minimum distances for overlapping 192m tiles (seam-safe!)
        if len(c6) > 0:
            c6_min_x, c6_max_x = float(c6[:, 0].min()) - 2.0, float(c6[:, 0].max()) + 2.0
            c6_min_z, c6_max_z = float(c6[:, 2].min()) - 2.0, float(c6[:, 2].max()) + 2.0
            tx0 = max(0, int(math.floor((c6_min_x + HALF_EXTENT_M) / TILE_SIZE_M)))
            tx1 = min(TILE_GRID - 1, int(math.floor((c6_max_x + HALF_EXTENT_M) / TILE_SIZE_M)))
            tz0 = max(0, int(math.floor((c6_min_z + HALF_EXTENT_M) / TILE_SIZE_M)))
            tz1 = min(TILE_GRID - 1, int(math.floor((c6_max_z + HALF_EXTENT_M) / TILE_SIZE_M)))
            tree6 = None
            for tz_i in range(tz0, tz1 + 1):
                for tx_i in range(tx0, tx1 + 1):
                    entry = roof_s2r_samples.get((tx_i, tz_i))
                    if entry is None:
                        continue
                    s_pts, _s_bids, best_d = entry
                    in_shard = (
                        (s_pts[:, 0] >= c6_min_x) & (s_pts[:, 0] <= c6_max_x)
                        & (s_pts[:, 2] >= c6_min_z) & (s_pts[:, 2] <= c6_max_z)
                    )
                    if not np.any(in_shard):
                        continue
                    if tree6 is None:
                        tree6 = cKDTree(c6)
                    d_q, _ = tree6.query(s_pts[in_shard], k=1, distance_upper_bound=10.0)
                    d_q = np.where(np.isfinite(d_q), d_q, 10.0).astype(np.float32)
                    best_d[in_shard] = np.minimum(best_d[in_shard], d_q)

        if len(c2) > 0:
            c2_min_x, c2_max_x = float(c2[:, 0].min()) - 2.0, float(c2[:, 0].max()) + 2.0
            c2_min_z, c2_max_z = float(c2[:, 2].min()) - 2.0, float(c2[:, 2].max()) + 2.0
            tx0 = max(0, int(math.floor((c2_min_x + HALF_EXTENT_M) / TILE_SIZE_M)))
            tx1 = min(TILE_GRID - 1, int(math.floor((c2_max_x + HALF_EXTENT_M) / TILE_SIZE_M)))
            tz0 = max(0, int(math.floor((c2_min_z + HALF_EXTENT_M) / TILE_SIZE_M)))
            tz1 = min(TILE_GRID - 1, int(math.floor((c2_max_z + HALF_EXTENT_M) / TILE_SIZE_M)))
            tree2 = None
            for tz_i in range(tz0, tz1 + 1):
                for tx_i in range(tx0, tx1 + 1):
                    entry = street_s2r_samples.get((tx_i, tz_i))
                    if entry is None:
                        continue
                    s_pts, best_d = entry
                    in_shard = (
                        (s_pts[:, 0] >= c2_min_x) & (s_pts[:, 0] <= c2_max_x)
                        & (s_pts[:, 2] >= c2_min_z) & (s_pts[:, 2] <= c2_max_z)
                    )
                    if not np.any(in_shard):
                        continue
                    if tree2 is None:
                        tree2 = cKDTree(c2)
                    d_q, _ = tree2.query(s_pts[in_shard], k=1, distance_upper_bound=10.0)
                    d_q = np.where(np.isfinite(d_q), d_q, 10.0).astype(np.float32)
                    best_d[in_shard] = np.minimum(best_d[in_shard], d_q)

        # 2) Streets (RSTR) vs Class 2 (real->sim)
        ot_street_hit_by_tile: dict[tuple[int, int], np.ndarray] = {}
        for key, idxs in c2_bins.items():
            if key not in rstr_tiles:
                continue
            v0, v1, v2, t_surf = rstr_tiles[key]
            tn = np.cross(v1 - v0, v2 - v0)
            tl = np.linalg.norm(tn, axis=1)
            good = (tl > 1e-6) & (t_surf != SURF_GRANITE_CURB)
            good[good] &= np.abs(tn[good, 1] / tl[good]) >= 0.5
            if not np.any(good):
                continue
            gv0, gv1, gv2, gs = v0[good], v1[good], v2[good], t_surf[good]
            pts = c2_eval[idxs]
            tx, tz = key
            x0 = -HALF_EXTENT_M + tx * TILE_SIZE_M
            z0 = -HALF_EXTENT_M + tz * TILE_SIZE_M
            hit, dy, btri = _eval_vertical_point_in_tris(pts, gv0, gv1, gv2, x0, z0, grid_res=96, cell_m=2.0, max_abs_dy=4.0, mode="highest")
            ot_street_hit_by_tile[key] = hit
            if not np.any(hit):
                continue
            dy_h = dy[hit]
            s_h = gs[btri[hit]]
            pts_h = pts[hit]
            str_all.add(dy_h)
            ts_acc = str_r2s_by_tile.get(key)
            if ts_acc is None:
                ts_acc = ResidualStats(max_sample=100_000, seed=5000 + tx * 31 + tz)
                str_r2s_by_tile[key] = ts_acc
            ts_acc.add(dy_h)
            is_paved = np.isin(s_h, (0, 1, 2, 4, 8))
            if np.any(is_paved):
                str_paved.add(dy_h[is_paved])
            ot_h = _old_town_mask(pts_h)
            if np.any(ot_h):
                str_old_town.add(dy_h[ot_h])
                ot_c2_street_hit += int(np.count_nonzero(ot_h))
            for sid, sname in SURF_NAMES.items():
                ms = s_h == sid
                if np.any(ms):
                    str_by_surf[sname].add(dy_h[ms])
                    if np.any(ot_h & ms):
                        str_ot_by_surf[sname].add(dy_h[ot_h & ms])

        # 3) RCGA roofs vs Class 6 & RCGA walls vs verified vertical wall returns (preserving building_id!)
        rcga_keys = set(c6_bins.keys()) | set(w_bins.keys()) | set(c2_bins.keys())
        for key in sorted(rcga_keys):
            if key not in rcga_paths:
                continue
            has_c6 = key in c6_bins
            has_w = key in w_bins
            tx, tz = key
            x0 = -HALF_EXTENT_M + tx * TILE_SIZE_M
            z0 = -HALF_EXTENT_M + tz * TILE_SIZE_M
            overlaps_ot = not (x0 + TILE_SIZE_M < OLD_TOWN_XMIN or x0 > OLD_TOWN_XMAX or z0 + TILE_SIZE_M < OLD_TOWN_ZMIN or z0 > OLD_TOWN_ZMAX)
            if not has_c6 and not has_w and not (overlaps_ot and key in c2_bins):
                continue

            v0, v1, v2, tn, bids = load_rcga_tile_tris_with_bids(rcga_paths[key])
            if len(v0) == 0:
                continue

            m_roof = tn[:, 1] >= 0.35
            m_wall = np.abs(tn[:, 1]) < 0.35

            if has_c6 and np.any(m_roof):
                rv0, rv1, rv2, rn, rbids = v0[m_roof], v1[m_roof], v2[m_roof], tn[m_roof], bids[m_roof]
                pts6 = c6_eval[c6_bins[key]]
                hit6, dy6, bt6 = _eval_vertical_point_in_tris(pts6, rv0, rv1, rv2, x0, z0, grid_res=96, cell_m=2.0, max_abs_dy=8.0, mode="nearest")
                if np.any(hit6):
                    dy_h = dy6[hit6]
                    n_h = rn[bt6[hit6]]
                    bid_h = rbids[bt6[hit6]]
                    d_perp = dy_h * n_h[:, 1]
                    roof_all_vert.add(dy_h)
                    roof_all_perp.add(d_perp)
                    m_flat_r = n_h[:, 1] > 0.98
                    if np.any(m_flat_r):
                        roof_all_flat_perp.add(d_perp[m_flat_r])
                    if np.any(~m_flat_r):
                        roof_all_pitched_perp.add(d_perp[~m_flat_r])
                    roof_all_hits += int(dy_h.size)
                    roof_all_miss_over_50cm += int(np.count_nonzero(np.abs(d_perp) > 0.50))
                    ot6 = _old_town_mask(pts6[hit6])
                    if np.any(ot6):
                        roof_ot_vert.add(dy_h[ot6])
                        roof_ot_perp.add(d_perp[ot6])
                        ot_flat = ot6 & m_flat_r
                        ot_pitch = ot6 & (~m_flat_r)
                        if np.any(ot_flat):
                            roof_ot_flat_perp.add(d_perp[ot_flat])
                        if np.any(ot_pitch):
                            roof_ot_pitched_perp.add(d_perp[ot_pitch])

                    # Per-building roof_r2s accumulation
                    ord_b = np.argsort(bid_h, kind="mergesort")
                    bs = bid_h[ord_b]
                    dp_s = d_perp[ord_b]
                    chg_b = np.empty(len(bs), dtype=bool)
                    chg_b[0] = True
                    chg_b[1:] = bs[1:] != bs[:-1]
                    st_b = np.nonzero(chg_b)[0]
                    en_b = np.append(st_b[1:], len(bs))
                    for s_i, e_i in zip(st_b.tolist(), en_b.tolist()):
                        b_acc = buildings.get(int(bs[s_i]))
                        if b_acc is not None:
                            b_acc.roof_r2s.add(dp_s[s_i:e_i])

            if overlaps_ot and (key in c2_bins) and np.any(m_roof):
                pts2 = c2_eval[c2_bins[key]]
                ot2 = _old_town_mask(pts2)
                if np.any(ot2):
                    rv0, rv1, rv2 = v0[m_roof], v1[m_roof], v2[m_roof]
                    hit_r, _, _ = _eval_vertical_point_in_tris(pts2[ot2], rv0, rv1, rv2, x0, z0, grid_res=64, cell_m=3.0, max_abs_dy=40.0, mode="highest")
                    ot_c2_roof_covered += int(np.count_nonzero(hit_r))
                    st_hit_full = ot_street_hit_by_tile.get(key)
                    if st_hit_full is not None:
                        ot_c2_neither += int(np.count_nonzero((~hit_r) & (~st_hit_full[ot2])))
                    else:
                        ot_c2_neither += int(np.count_nonzero(~hit_r))

            if has_w:
                wi = w_bins[key]
                wp = w_xyz[wi]
                wn = w_n[wi]
                wc = w_cls[wi]
                wall_input_total += int(len(wp))
                otw_all = _old_town_mask(wp)
                wall_input_ot += int(np.count_nonzero(otw_all))
                if np.any(m_wall):
                    wv0, wv1, wv2, wn_tri = v0[m_wall], v1[m_wall], v2[m_wall], tn[m_wall]
                    hit_w, sd_w = _eval_wall_3d_distance(wp, wn, wv0, wv1, wv2, wn_tri, x0, z0, grid_res=96, cell_m=2.0, max_dist_m=2.0)
                    if np.any(hit_w):
                        sd_h = sd_w[hit_w]
                        wp_h = wp[hit_w]
                        wall_all.add(sd_h)
                        otw = _old_town_mask(wp_h)
                        if np.any(otw):
                            wall_ot.add(sd_h[otw])
                        hsw = _hillside_mask(wp_h)
                        if np.any(hsw):
                            wall_hillside.add(sd_h[hsw])

                # Structural outer wall audit uses col_tris (omit_render=True strips kit-covered WallBay render_tris!)
                cv0, cv1, cv2, cn, cbids = load_rcga_tile_col_tris_with_bids(rcga_paths[key])
                mc_wall = np.abs(cn[:, 1]) < 0.35
                hit_cw = np.zeros(len(wp), dtype=bool)
                sd_cw = np.zeros(len(wp), dtype=np.float32)
                bt_cw = np.full(len(wp), -1, dtype=np.int32)
                cw_bids = cbids[mc_wall] if np.any(mc_wall) else np.empty(0, dtype=np.int32)
                cw_n = cn[mc_wall] if np.any(mc_wall) else np.empty((0, 3), dtype=np.float32)

                if np.any(mc_wall):
                    hit_cw, sd_cw, bt_cw = _eval_wall_3d_distance(
                        wp, wn, cv0[mc_wall], cv1[mc_wall], cv2[mc_wall], cw_n,
                        x0, z0, grid_res=96, cell_m=2.0, max_dist_m=2.0, return_tri_idx=True,
                    )
                    if np.any(hit_cw):
                        sd_ch = sd_cw[hit_cw]
                        wp_ch = wp[hit_cw]
                        wc_ch = wc[hit_cw]
                        wall_col_all.add(sd_ch)
                        otw_c = _old_town_mask(wp_ch)
                        if np.any(otw_c):
                            wall_col_ot.add(sd_ch[otw_c])
                        hsw_c = _hillside_mask(wp_ch)
                        if np.any(hsw_c):
                            wall_col_hillside.add(sd_ch[hsw_c])
                        if np.any(wc_ch == 1):
                            wall_col_c1.add(sd_ch[wc_ch == 1])
                        if np.any(wc_ch == 6):
                            wall_col_c6.add(sd_ch[wc_ch == 6])

                        # Attribute matched wall hits to their exact building_id
                        hit_bids = cw_bids[bt_cw[hit_cw]]
                        hit_tri_n = cw_n[bt_cw[hit_cw]]
                        ord_hb = np.argsort(hit_bids, kind="mergesort")
                        hb_s = hit_bids[ord_hb]
                        sd_s = sd_ch[ord_hb]
                        hn_s = hit_tri_n[ord_hb]
                        chg_hb = np.empty(len(hb_s), dtype=bool)
                        chg_hb[0] = True
                        chg_hb[1:] = hb_s[1:] != hb_s[:-1]
                        st_hb = np.nonzero(chg_hb)[0]
                        en_hb = np.append(st_hb[1:], len(hb_s))
                        for s_i, e_i in zip(st_hb.tolist(), en_hb.tolist()):
                            b_acc = buildings.get(int(hb_s[s_i]))
                            if b_acc is not None:
                                sub_sd = sd_s[s_i:e_i]
                                b_acc.wall_total_pts += int(e_i - s_i)
                                b_acc.wall_hit_pts += int(e_i - s_i)
                                b_acc.wall_hits.add(sub_sd)
                                # Weight worst_face_normal by high-error wall hits (> 35cm)
                                bad_w = np.abs(sub_sd) > 0.35
                                if np.any(bad_w):
                                    b_acc.add_worst_normal(np.mean(hn_s[s_i:e_i][bad_w], axis=0), float(np.sum(np.abs(sub_sd[bad_w]))))

                # Attribute wall MISSES to the nearest building AABB (expanded 2.5m XZ, 1.5m Y) so missing walls penalize wall_hit_pct!
                miss_mask = ~hit_cw
                if np.any(miss_mask) and key in tile_bldg_aabbs:
                    m_pts = wp[miss_mask]
                    m_n = wn[miss_mask]
                    tbids, tbmin, tbmax = tile_bldg_aabbs[key]
                    # Compute squared distance from each missed wall point to each building's AABB (chunked if large)
                    pad = np.array([2.5, 1.5, 2.5], dtype=np.float32)
                    b_lo = tbmin - pad
                    b_hi = tbmax + pad
                    # Vectorized AABB distance: clamp point to [tbmin, tbmax]
                    chunk_sz = 4096
                    for c_lo in range(0, len(m_pts), chunk_sz):
                        mp = m_pts[c_lo : c_lo + chunk_sz]  # (C, 3)
                        mn = m_n[c_lo : c_lo + chunk_sz]
                        # Broadcast (C, B, 3)
                        clamped = np.clip(mp[:, None, :], tbmin[None, :, :], tbmax[None, :, :])
                        d2 = np.sum((mp[:, None, :] - clamped) ** 2, axis=2)
                        in_pad = (
                            (mp[:, None, 0] >= b_lo[None, :, 0]) & (mp[:, None, 0] <= b_hi[None, :, 0])
                            & (mp[:, None, 1] >= b_lo[None, :, 1]) & (mp[:, None, 1] <= b_hi[None, :, 1])
                            & (mp[:, None, 2] >= b_lo[None, :, 2]) & (mp[:, None, 2] <= b_hi[None, :, 2])
                        )
                        d2 = np.where(in_pad, d2, np.inf)
                        best_bi = np.argmin(d2, axis=1)
                        best_d2 = d2[np.arange(len(mp)), best_bi]
                        valid_m = np.isfinite(best_d2)
                        if not np.any(valid_m):
                            continue
                        assigned_bids = tbids[best_bi[valid_m]]
                        mp_v = mp[valid_m]
                        mn_v = mn[valid_m]
                        for u_bid in np.unique(assigned_bids):
                            um = assigned_bids == u_bid
                            b_acc = buildings.get(int(u_bid))
                            if b_acc is not None:
                                cnt_m = int(np.count_nonzero(um))
                                b_acc.wall_total_pts += cnt_m
                                # Orient PCA wall normal outward from building centroid
                                bc = 0.5 * (b_acc.aabb_min + b_acc.aabb_max)
                                out_vec = mp_v[um] - bc[None, :]
                                n_sub = mn_v[um].copy()
                                flip = np.sum(n_sub * out_vec, axis=1) < 0.0
                                n_sub[flip] = -n_sub[flip]
                                b_acc.add_worst_normal(np.mean(n_sub, axis=0), float(cnt_m) * 2.0)

        dt = time.perf_counter() - t0
        print(f"  [Audit Tile {ti:2d}/{len(idx_manifest['tiles'])}] {tinfo['tile_id']} (c2={len(c2_eval):,}, c6={len(c6_eval):,}, wall={len(w_xyz):,}) in {dt:.1f}s", flush=True)

    # -----------------------------------------------------------------------
    # Finalize sim -> real roof & street stats across all tiles
    # -----------------------------------------------------------------------
    roof_s2r_global = ResidualStats(max_sample=1_000_000, seed=7001)
    roof_s2r_ot = ResidualStats(max_sample=500_000, seed=7002)
    for key, (s_pts, s_bids, best_d) in roof_s2r_samples.items():
        # Cap un-covered (inf) at 10.0m (no LiDAR Class 6 return anywhere within 10m -> severe hallucination)
        d_fin = np.where(np.isfinite(best_d), best_d, 10.0).astype(np.float32)
        roof_s2r_global.add(d_fin)
        ot_s = _old_town_mask(s_pts)
        if np.any(ot_s):
            roof_s2r_ot.add(d_fin[ot_s])
        ord_sb = np.argsort(s_bids, kind="mergesort")
        sb_s = s_bids[ord_sb]
        d_s = d_fin[ord_sb]
        chg_sb = np.empty(len(sb_s), dtype=bool)
        chg_sb[0] = True
        chg_sb[1:] = sb_s[1:] != sb_s[:-1]
        st_sb = np.nonzero(chg_sb)[0]
        en_sb = np.append(st_sb[1:], len(sb_s))
        for s_i, e_i in zip(st_sb.tolist(), en_sb.tolist()):
            b_acc = buildings.get(int(sb_s[s_i]))
            if b_acc is not None:
                b_acc.roof_s2r.add(d_s[s_i:e_i])

    street_s2r_global = ResidualStats(max_sample=1_000_000, seed=8001)
    street_s2r_by_tile: dict[tuple[int, int], ResidualStats] = {}
    for key, (s_pts, best_d) in street_s2r_samples.items():
        d_fin = np.where(np.isfinite(best_d), best_d, 10.0).astype(np.float32)
        street_s2r_global.add(d_fin)
        st_s2r = ResidualStats(max_sample=50_000, seed=8100 + key[0] * 31 + key[1])
        st_s2r.add(d_fin)
        street_s2r_by_tile[key] = st_s2r

    # Compute exact global wall hit percentages (never dropping misses!)
    wall_render_hit_pct = round(100.0 * wall_all.count / max(1, wall_input_total), 2)
    wall_col_hit_pct = round(100.0 * wall_col_all.count / max(1, wall_input_total), 2)
    wall_ot_render_hit_pct = round(100.0 * wall_ot.count / max(1, wall_input_ot), 2)
    wall_ot_col_hit_pct = round(100.0 * wall_col_ot.count / max(1, wall_input_ot), 2)

    # Finalize per-building records and rank worst_buildings
    all_bldg_records = [acc.to_record() for acc in buildings.values()]
    all_bldg_records.sort(key=lambda r: (-r["severity_score"], -r["roof_s2r_rms_cm"], r["wall_hit_pct"]))
    worst_buildings = all_bldg_records[:top_k]

    open_edge_building_count = sum(1 for r in all_bldg_records if r["open_edge_count"] > 0)
    inward_tri_building_count = sum(1 for r in all_bldg_records if r["inward_tri_count"] > 0)

    # Finalize per-street-tile records and rank worst_street_tiles
    street_tile_keys = set(dorito_by_tile.keys()) | set(street_s2r_by_tile.keys()) | set(str_r2s_by_tile.keys())
    all_street_records: list[dict] = []
    for key in sorted(street_tile_keys):
        tx, tz = key
        dor = dorito_by_tile.get(key)
        s2r_d = street_s2r_by_tile[key].to_dict() if key in street_s2r_by_tile else {"count": 0}
        r2s_d = str_r2s_by_tile[key].to_dict() if key in str_r2s_by_tile else {"count": 0}

        dor_area = float(dor["dorito_area_m2"]) if dor else 0.0
        dor_px = int(dor["dorito_pixel_count"]) if dor else 0
        dor_max = float(dor["max_protrusion_cm"]) if dor else 0.0
        dor_p95 = float(dor["p95_protrusion_cm"]) if dor else 0.0
        if dor:
            worst_xz = dor["worst_xz"]
        else:
            worst_xz = [
                round(-HALF_EXTENT_M + (tx + 0.5) * TILE_SIZE_M, 2),
                round(-HALF_EXTENT_M + (tz + 0.5) * TILE_SIZE_M, 2),
            ]

        s2r_rms = float(s2r_d.get("rms_cm", 0.0)) if s2r_d.get("count", 0) > 0 else 0.0
        s2r_p95 = float(s2r_d.get("abs_p95_cm", 0.0)) if s2r_d.get("count", 0) > 0 else 0.0
        r2s_rms = float(r2s_d.get("rms_cm", 0.0)) if r2s_d.get("count", 0) > 0 else 0.0

        s_codes: list[str] = []
        if dor_area >= 10.0:
            s_codes.append("COMPETING_GROUND_DORITO")
        if s2r_p95 >= 60.0:
            s_codes.append("STREET_S2R_FLOAT_OR_OFFSET")
        if r2s_rms >= 30.0:
            s_codes.append("STREET_R2S_HIGH")

        if "COMPETING_GROUND_DORITO" in s_codes:
            s_stage = "terrain_cutout_mask"
        elif "STREET_S2R_FLOAT_OR_OFFSET" in s_codes or "STREET_R2S_HIGH" in s_codes:
            s_stage = "rstr_street_bake"
        else:
            s_stage = "clean"

        s_sev = (dor_area / 20.0) + (dor_p95 / 25.0) + (s2r_rms / 30.0) + (r2s_rms / 25.0)
        all_street_records.append({
            "tile_xy": [int(tx), int(tz)],
            "dorito_pixel_count": dor_px,
            "dorito_area_m2": round(dor_area, 2),
            "max_protrusion_cm": round(dor_max, 2),
            "p95_protrusion_cm": round(dor_p95, 2),
            "worst_xz": worst_xz,
            "street_s2r_rms_cm": round(s2r_rms, 2),
            "street_s2r_p95_cm": round(s2r_p95, 2),
            "street_r2s_rms_cm": round(r2s_rms, 2),
            "error_codes": s_codes,
            "suspected_stage": s_stage,
            "severity_score": round(float(s_sev), 3),
        })

    all_street_records.sort(key=lambda r: (-r["dorito_area_m2"], -r["severity_score"]))
    worst_street_tiles = all_street_records[:top_k_streets]

    elapsed_s = round(time.perf_counter() - t_all, 1)

    report_v1 = {
        "source": "ch.swisstopo.swisssurface3d",
        "sion_dir": str(sion_dir),
        "indexed_dir": str(indexed_dir),
        "elapsed_s": elapsed_s,
        "sampling": {
            "max_pts_per_tile_c2": max_pts_per_tile_c2,
            "max_pts_per_tile_c6": max_pts_per_tile_c6,
            "old_town_bbox_xz": [OLD_TOWN_XMIN, OLD_TOWN_XMAX, OLD_TOWN_ZMIN, OLD_TOWN_ZMAX],
            "hillside_bbox_xz": [HILLSIDE_XMIN, HILLSIDE_XMAX, HILLSIDE_ZMIN, HILLSIDE_ZMAX],
        },
        "heightmap_vs_c2": {
            "all_arena": hm_all.to_dict(),
            "rural_non_urban": hm_rural.to_dict(),
            "old_town": hm_old_town.to_dict(),
            "valere_tourbillon_steep": hm_hillside_steep.to_dict(),
        },
        "streets_rstr_vs_c2": {
            "all_horizontal_decks": str_all.to_dict(),
            "road_sidewalk_plaza_decks": str_paved.to_dict(),
            "old_town_decks": str_old_town.to_dict(),
            "sim_to_real_all_decks": street_s2r_global.to_dict(),
            "by_surface": {k: v.to_dict() for k, v in str_by_surf.items() if v.count > 0},
            "old_town_by_surface": {k: v.to_dict() for k, v in str_ot_by_surf.items() if v.count > 0},
            "old_town_coverage": {
                "c2_pts_evaluated": ot_c2_total,
                "c2_hit_rstr_deck": ot_c2_street_hit,
                "c2_under_rcga_roof": ot_c2_roof_covered,
                "c2_neither_rstr_nor_roof": ot_c2_neither,
                "pct_of_non_roof_covered_by_rstr": round(100.0 * ot_c2_street_hit / max(1, ot_c2_total - ot_c2_roof_covered), 2),
            },
        },
        "rcga_roofs_vs_c6": {
            "all_arena_vertical_dy": roof_all_vert.to_dict(),
            "all_arena_normal_perp": roof_all_perp.to_dict(),
            "all_arena_flat_ny98_perp": roof_all_flat_perp.to_dict(),
            "all_arena_pitched_perp": roof_all_pitched_perp.to_dict(),
            "old_town_vertical_dy": roof_ot_vert.to_dict(),
            "old_town_normal_perp": roof_ot_perp.to_dict(),
            "old_town_flat_ny98_perp": roof_ot_flat_perp.to_dict(),
            "old_town_pitched_perp": roof_ot_pitched_perp.to_dict(),
            "sim_to_real_all_arena": roof_s2r_global.to_dict(),
            "sim_to_real_old_town": roof_s2r_ot.to_dict(),
            "pct_perp_over_50cm": round(100.0 * roof_all_miss_over_50cm / max(1, roof_all_hits), 2),
        },
        "rcga_walls_vs_vertical_lidar": {
            "wall_pts_matching_rcga_tiles_total": wall_input_total,
            "wall_pts_matching_rcga_tiles_old_town": wall_input_ot,
            "wall_render_hit_pct": wall_render_hit_pct,
            "wall_col_hit_pct": wall_col_hit_pct,
            "wall_ot_render_hit_pct": wall_ot_render_hit_pct,
            "wall_ot_col_hit_pct": wall_ot_col_hit_pct,
            "all_arena_signed_3d": wall_all.to_dict(),
            "old_town_signed_3d": wall_ot.to_dict(),
            "hillside_signed_3d": wall_hillside.to_dict(),
            "all_arena_col_signed_3d": wall_col_all.to_dict(),
            "old_town_col_signed_3d": wall_col_ot.to_dict(),
            "hillside_col_signed_3d": wall_col_hillside.to_dict(),
            "all_arena_col_cls1_3d": wall_col_c1.to_dict(),
            "all_arena_col_cls6_3d": wall_col_c6.to_dict(),
        },
    }

    roof_r2s_d = report_v1["rcga_roofs_vs_c6"]["all_arena_normal_perp"]
    roof_s2r_d = report_v1["rcga_roofs_vs_c6"]["sim_to_real_all_arena"]
    wall_col_d = report_v1["rcga_walls_vs_vertical_lidar"]["all_arena_col_signed_3d"]
    str_r2s_d = report_v1["streets_rstr_vs_c2"]["all_horizontal_decks"]
    str_s2r_d = report_v1["streets_rstr_vs_c2"]["sim_to_real_all_decks"]

    report_v2 = {
        "schema_version": 2,
        "source": "ch.swisstopo.swisssurface3d",
        "sion_dir": str(sion_dir),
        "indexed_dir": str(indexed_dir),
        "elapsed_s": elapsed_s,
        "global_summary": {
            "buildings_audited": len(all_bldg_records),
            "open_edge_building_count": open_edge_building_count,
            "inward_tri_building_count": inward_tri_building_count,
            "wall_input_total": wall_input_total,
            "wall_col_hit_pct": wall_col_hit_pct,
            "wall_render_hit_pct": wall_render_hit_pct,
            "wall_ot_col_hit_pct": wall_ot_col_hit_pct,
            "wall_col_p50_cm": wall_col_d.get("abs_p50_cm", 0.0),
            "wall_col_p95_cm": wall_col_d.get("abs_p95_cm", 0.0),
            "roof_r2s_rms_cm": roof_r2s_d.get("rms_cm", 0.0),
            "roof_r2s_p95_cm": roof_r2s_d.get("abs_p95_cm", 0.0),
            "roof_s2r_rms_cm": roof_s2r_d.get("rms_cm", 0.0),
            "roof_s2r_p95_cm": roof_s2r_d.get("abs_p95_cm", 0.0),
            "roof_s2r_gt75_pct": roof_s2r_d.get("pct_gt_75cm", 0.0),
            "street_r2s_rms_cm": str_r2s_d.get("rms_cm", 0.0),
            "street_r2s_p95_cm": str_r2s_d.get("abs_p95_cm", 0.0),
            "street_s2r_rms_cm": str_s2r_d.get("rms_cm", 0.0),
            "street_s2r_p95_cm": str_s2r_d.get("abs_p95_cm", 0.0),
            "dorito_tile_count": len(dorito_by_tile),
            "dorito_total_area_m2": round(sum(v["dorito_area_m2"] for v in dorito_by_tile.values()), 2),
        },
        "worst_buildings": worst_buildings,
        "worst_street_tiles": worst_street_tiles,
        "v1_metrics": report_v1,
    }

    if out_json is not None:
        out_json.parent.mkdir(parents=True, exist_ok=True)
        out_json.write_text(json.dumps(report_v1, indent=2), encoding="utf-8")
        print(f"\n[Audit] Saved v1 report to {out_json} in {elapsed_s}s", flush=True)

    if v2_out is not None:
        v2_out.parent.mkdir(parents=True, exist_ok=True)
        v2_out.write_text(json.dumps(report_v2, indent=2), encoding="utf-8")
        print(f"[Audit v2] Saved v2 report to {v2_out} in {elapsed_s}s", flush=True)

    def _fmt(label: str, d: dict) -> str:
        if d.get("count", 0) == 0:
            return f"  {label:32s}: NO HITS"
        return (
            f"  {label:32s}: n={d['count']:9,} | bias={d['bias_cm']:+6.1f} cm | "
            f"RMS={d['rms_cm']:5.1f} cm | P95={d['abs_p95_cm']:5.1f} cm | P99={d['abs_p99_cm']:5.1f} cm | "
            f"<=15cm={d['pct_within_15cm']:5.1f}%"
        )

    print("\n=== SION LiDAR BIDIRECTIONAL DIVERGENCE SUMMARY (v2) ===")
    print(_fmt("DEM all arena (C2)", report_v1["heightmap_vs_c2"]["all_arena"]))
    print(_fmt("RSTR all decks r2s (C2)", str_r2s_d))
    print(_fmt("RSTR all decks s2r (C2)", str_s2r_d))
    print(_fmt("RCGA roofs r2s d_perp (C6)", roof_r2s_d))
    print(_fmt("RCGA roofs s2r 3D (C6)", roof_s2r_d))
    print(_fmt("RCGA walls all 3D (col)", wall_col_d))
    gs = report_v2["global_summary"]
    print(
        f"  {'Wall hit % (col / render)':32s}: {gs['wall_col_hit_pct']:.2f}% / {gs['wall_render_hit_pct']:.2f}% "
        f"(OT col={gs['wall_ot_col_hit_pct']:.2f}%, total={wall_input_total:,})"
    )
    print(
        f"  {'Buildings topology':32s}: total={gs['buildings_audited']:,} | "
        f"open_edge_bldgs={gs['open_edge_building_count']} | inward_tri_bldgs={gs['inward_tri_building_count']}"
    )
    print(
        f"  {'Competing ground (dorito)':32s}: {gs['dorito_tile_count']} tiles | "
        f"total_area={gs['dorito_total_area_m2']:.1f} m^2"
    )
    return report_v2


def main() -> int:
    ap = argparse.ArgumentParser(description="Bidirectional audit (v2) of baked Sion meshes against raw swissSURFACE3D LiDAR.")
    ap.add_argument(
        "--sion-dir",
        type=Path,
        default=Path(__file__).resolve().parents[3] / "assets" / "maps" / "sion",
        help="Path to assets/maps/sion.",
    )
    ap.add_argument(
        "--indexed-dir",
        type=Path,
        required=True,
        help="Path to swisssurface3d/indexed_pts_v1/.",
    )
    ap.add_argument(
        "--out",
        type=Path,
        default=None,
        help="Optional v1-compatible output JSON report path.",
    )
    ap.add_argument(
        "--v2-out",
        type=Path,
        default=None,
        help="Output path for v2 bidirectional audit JSON (e.g. lidar_audit_v2.json).",
    )
    ap.add_argument("--top-k", type=int, default=25, help="Number of worst buildings to emit in v2 JSON.")
    ap.add_argument("--top-k-streets", type=int, default=16, help="Number of worst street tiles to emit in v2 JSON.")
    ap.add_argument("--max-c2-per-tile", type=int, default=1_000_000)
    ap.add_argument("--max-c6-per-tile", type=int, default=1_000_000)
    args = ap.parse_args()
    if args.out is None and args.v2_out is None:
        ap.error("At least one of --out or --v2-out is required.")
    run_audit(
        args.sion_dir,
        args.indexed_dir,
        args.out,
        args.max_c2_per_tile,
        args.max_c6_per_tile,
        v2_out=args.v2_out,
        top_k=args.top_k,
        top_k_streets=args.top_k_streets,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
