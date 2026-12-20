#!/usr/bin/env python3
"""
Quantitative LiDAR-to-mesh divergence audit for RustToDust Sion.

Compares baked Sion artifacts against raw swisstopo swissSURFACE3D indexed point
clouds (`$CACHE/swisssurface3d/indexed_pts_v1/`):
  1. `heightmap_05m.u16z` vs Class 2 ground (full arena, rural/non-urban, Old Town, Valere/Tourbillon slopes)
  2. `streets_sion.rstr`  vs Class 2 ground (all horizontal decks, per surface class, Old Town streets)
  3. `tiles/city_*.rcga`  vs Class 6 roofs  (signed vertical + exact signed normal point-to-triangle distance)
  4. `tiles/city_*.rcga`  vs verified planar vertical wall returns (Class 1 / Class 6 facade audit)

Reports exact bias, RMS, P50, P95, P99 (in cm), and % within 15 cm / 30 cm.
Saves structured JSON report (e.g. `lidar_divergence_baseline.json`) for before/after cut gates.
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
FEAT_OUTER_SKIRT = 1 << 6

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
    fx = np.clip((x + HALF_EXTENT_M) / cell_m, 0.0, grid_res - 1.00001)
    fz = np.clip((z + HALF_EXTENT_M) / cell_m, 0.0, grid_res - 1.00001)
    ix = np.floor(fx).astype(np.int32)
    iz = np.floor(fz).astype(np.int32)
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
    magic, ver, tgrid, pop_cnt = struct.unpack_from("<4sIII", raw, 0)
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


def _load_rcga_tile_tris_stream(path: Path, use_col: bool) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """
    Decode `city_X_Y.rcga` render or collision triangles into `(v0, v1, v2, tri_normal)` (float32).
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
        _bid, z_cnt, _slot = struct.unpack_from("<HBB", payload, off)
        ox, oy, oz, sx, sy, sz = struct.unpack_from("<6f", payload, off + 4)
        first_slice = struct.unpack_from("<I", payload, off + 28)[0]
        b_meta.append((z_cnt, first_slice, ox, oy, oz, sx, sy, sz))
        total_slices += z_cnt
        off += 36

    slice_hdrs = np.frombuffer(payload, dtype="<u4", count=total_slices * 4, offset=off).reshape(total_slices, 4)
    off += total_slices * 16

    v0_parts: list[np.ndarray] = []
    v1_parts: list[np.ndarray] = []
    v2_parts: list[np.ndarray] = []

    for z_cnt, first_slice, ox, oy, oz, sx, sy, sz in b_meta:
        for s in range(first_slice, first_slice + z_cnt):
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
                v0_parts.append(pos[tris[:, 0]])
                v1_parts.append(pos[tris[:, 1]])
                v2_parts.append(pos[tris[:, 2]])
            off += rv_cnt * 16 + ri_cnt * 2 + cv_cnt * 16 + ci_cnt * 2

    if not v0_parts:
        e = np.empty((0, 3), dtype=np.float32)
        return e, e, e, e

    v0 = np.vstack(v0_parts)
    v1 = np.vstack(v1_parts)
    v2 = np.vstack(v2_parts)
    n = np.cross(v1 - v0, v2 - v0)
    n_len = np.linalg.norm(n, axis=1, keepdims=True)
    valid = (n_len[:, 0] > 1e-6)
    v0, v1, v2, n, n_len = v0[valid], v1[valid], v2[valid], n[valid], n_len[valid]
    n = (n / n_len).astype(np.float32)
    return v0, v1, v2, n


def load_rcga_tile_tris(path: Path) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Decode `city_X_Y.rcga` render triangles into `(v0, v1, v2, tri_normal)` (float32)."""
    return _load_rcga_tile_tris_stream(path, use_col=False)


def load_rcga_tile_col_tris(path: Path) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Decode `city_X_Y.rcga` structural collision triangles into `(v0, v1, v2, tri_normal)` (float32)."""
    return _load_rcga_tile_tris_stream(path, use_col=True)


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

    # Process in chunks of candidate pairs (~4M max) to keep RAM crisp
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

        # 2D barycentric in XZ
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
                        # Sort by (point_idx, -y_tri) so first occurrence per point_idx is highest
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

    # Default interior barycentric projection
    vc = d1 * d4 - d3 * d2
    vb = d5 * d2 - d1 * d6
    va = d3 * d6 - d5 * d4
    denom = va + vb + vc
    safe = np.where(np.abs(denom) > 1e-12, denom, 1.0)
    out = a + ((vb / safe)[:, None]) * ab + ((vc / safe)[:, None]) * ac

    # Edge BC
    m_bc = (va <= 0.0) & ((d4 - d3) >= 0.0) & ((d5 - d6) >= 0.0)
    if np.any(m_bc):
        w = (d4[m_bc] - d3[m_bc]) / np.maximum((d4[m_bc] - d3[m_bc]) + (d5[m_bc] - d6[m_bc]), 1e-12)
        out[m_bc] = b[m_bc] + w[:, None] * (c[m_bc] - b[m_bc])

    # Edge AC
    m_ac = (vb <= 0.0) & (d2 >= 0.0) & (d6 <= 0.0)
    if np.any(m_ac):
        w = d2[m_ac] / np.maximum(d2[m_ac] - d6[m_ac], 1e-12)
        out[m_ac] = a[m_ac] + w[:, None] * ac[m_ac]

    # Edge AB
    m_ab = (vc <= 0.0) & (d1 >= 0.0) & (d3 <= 0.0)
    if np.any(m_ab):
        v = d1[m_ab] / np.maximum(d1[m_ab] - d3[m_ab], 1e-12)
        out[m_ab] = a[m_ab] + v[:, None] * ab[m_ab]

    # Vertices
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
) -> tuple[np.ndarray, np.ndarray]:
    """
    Nearest wall triangle signed distance along outward `tri_n` for verified vertical wall returns.
    Requires `|dot(tri_n, wall_n)| >= 0.50` so corners don't cross-match orthogonal facades.
    """
    n_pts = len(wall_xyz)
    hit = np.zeros(n_pts, dtype=bool)
    best_sd = np.zeros(n_pts, dtype=np.float32)
    if n_pts == 0 or len(v0) == 0:
        return hit, best_sd

    starts, counts, tri_ids = _build_tri_grid_2d(v0, v1, v2, x0, z0, grid_res, cell_m, pad_m=max_dist_m)
    if tri_ids.size == 0:
        return hit, best_sd

    cx = np.clip(np.floor((wall_xyz[:, 0] - x0) / cell_m).astype(np.int32), 0, grid_res - 1)
    cz = np.clip(np.floor((wall_xyz[:, 2] - z0) / cell_m).astype(np.int32), 0, grid_res - 1)
    cid = cz * grid_res + cx
    p_cnt = counts[cid]
    nonempty = p_cnt > 0
    if not np.any(nonempty):
        return hit, best_sd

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

        # Normal alignment filter (either sign, because PCA eigenvector sign is arbitrary)
        ndot = np.abs(np.sum(wall_n[rep_p] * tri_n[rep_t], axis=1))
        ok_n = ndot >= 0.50
        if np.any(ok_n):
            rp = rep_p[ok_n]
            rt = rep_t[ok_n]
            p = wall_xyz[rp]
            a, b, c = v0[rt], v1[rt], v2[rt]
            # Fast vertical AABB reject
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
                    pf_u, d_u, sd_u = rp[idx_f], dist[idx_f], signed[idx_f]
                    better = d_u < best_abs[pf_u]
                    pb = pf_u[better]
                    best_abs[pb] = d_u[better]
                    best_sd[pb] = sd_u[better]
                    hit[pb] = True

        chunk_lo = chunk_hi

    return hit, best_sd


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


def run_audit(
    sion_dir: Path,
    indexed_dir: Path,
    out_json: Path,
    max_pts_per_tile_c2: int = 1_000_000,
    max_pts_per_tile_c6: int = 1_000_000,
) -> dict:
    t_all = time.perf_counter()
    manifest_path = indexed_dir / "manifest.json"
    if not manifest_path.exists():
        raise FileNotFoundError(f"Missing indexed point store manifest: {manifest_path}")
    idx_manifest = json.loads(manifest_path.read_text(encoding="utf-8"))

    print(f"[Audit] Loading baked Sion assets from {sion_dir}...", flush=True)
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

    # Pre-index RCGA tiles by (tx, tz)
    rcga_paths: dict[tuple[int, int], Path] = {}
    for p in (sion_dir / "tiles").glob("city_*_*.rcga"):
        parts = p.stem.split("_")
        if len(parts) == 3:
            rcga_paths[(int(parts[1]), int(parts[2]))] = p
    print(f"  Found {len(rcga_paths)} RCGA tile files.", flush=True)

    # Accumulators
    hm_all = ResidualStats()
    hm_rural = ResidualStats()
    hm_old_town = ResidualStats()
    hm_hillside_steep = ResidualStats()

    str_all = ResidualStats()
    str_paved = ResidualStats()
    str_old_town = ResidualStats()
    str_by_surf: dict[str, ResidualStats] = {name: ResidualStats(max_sample=1_000_000) for name in SURF_NAMES.values()}
    str_ot_by_surf: dict[str, ResidualStats] = {name: ResidualStats(max_sample=500_000) for name in SURF_NAMES.values()}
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

    # Load all indexed point shards into per-192m-tile buckets lazily per 1km LAS tile
    # To avoid blowing RAM, iterate over the 16 1km LAS tiles, bin their points into overlapping 192m RSTR/RCGA tiles, and cache loaded RSTR/RCGA tile grids!
    # Simpler and super fast: load all 192m RCGA/RSTR geometry? Let's measure: 245 RCGA tiles ~ ~600k-1.2M tris total (~40 MB), tiny!
    # Still, per-LAS-tile iteration keeps memory tight and deterministic.
    for ti, tinfo in enumerate(idx_manifest["tiles"], start=1):
        npz_path = indexed_dir / tinfo["indexed_file"]
        t0 = time.perf_counter()
        data = np.load(npz_path)
        c2 = data["c2_xyz"]
        c6 = data["c6_xyz"]
        w_xyz = data["wall_xyz"]
        w_n = data["wall_normal"]
        w_cls = data["wall_cls"] if "wall_cls" in data else np.full(len(w_xyz), 6, dtype=np.uint8)

        # Clamp strictly to arena [-1536, 1536)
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

        # Deterministic stride subsample for huge tiles so full 16-tile audit finishes cleanly in ~60-120s
        if len(c2) > max_pts_per_tile_c2:
            # Always keep 100% of Old Town and Hillside points, subsample rest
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

            # Rural/non-urban mask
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

        # Group points by 192m game tile for RSTR / RCGA lookups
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

        # 2) Streets (RSTR) vs Class 2 (track exact per-point Old Town hit masks)
        ot_street_hit_by_tile: dict[tuple[int, int], np.ndarray] = {}
        for key, idxs in c2_bins.items():
            if key not in rstr_tiles:
                continue
            v0, v1, v2, t_surf = rstr_tiles[key]
            # Keep horizontal deck triangles (non-curb, |ny| >= 0.5)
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

        # 3) RCGA roofs vs Class 6 & RCGA walls vs verified vertical wall returns
        rcga_keys = set(c6_bins.keys()) | set(w_bins.keys()) | set(c2_bins.keys())
        for key in sorted(rcga_keys):
            if key not in rcga_paths:
                continue
            has_c6 = key in c6_bins
            has_w = key in w_bins
            # Only load RCGA for OT coverage check if tile overlaps OT
            tx, tz = key
            x0 = -HALF_EXTENT_M + tx * TILE_SIZE_M
            z0 = -HALF_EXTENT_M + tz * TILE_SIZE_M
            overlaps_ot = not (x0 + TILE_SIZE_M < OLD_TOWN_XMIN or x0 > OLD_TOWN_XMAX or z0 + TILE_SIZE_M < OLD_TOWN_ZMIN or z0 > OLD_TOWN_ZMAX)
            if not has_c6 and not has_w and not (overlaps_ot and key in c2_bins):
                continue

            v0, v1, v2, tn = load_rcga_tile_tris(rcga_paths[key])
            if len(v0) == 0:
                continue

            m_roof = tn[:, 1] >= 0.35
            m_wall = np.abs(tn[:, 1]) < 0.35

            if has_c6 and np.any(m_roof):
                rv0, rv1, rv2, rn = v0[m_roof], v1[m_roof], v2[m_roof], tn[m_roof]
                pts6 = c6_eval[c6_bins[key]]
                hit6, dy6, bt6 = _eval_vertical_point_in_tris(pts6, rv0, rv1, rv2, x0, z0, grid_res=96, cell_m=2.0, max_abs_dy=8.0, mode="nearest")
                if np.any(hit6):
                    dy_h = dy6[hit6]
                    n_h = rn[bt6[hit6]]
                    # Signed perpendicular distance to roof plane = dy * n.y (since point shares XZ with plane point!)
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

            # Count Old Town Class 2 points sitting directly beneath a roof polygon (building interior)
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
                cv0, cv1, cv2, cn = load_rcga_tile_col_tris(rcga_paths[key])
                mc_wall = np.abs(cn[:, 1]) < 0.35
                if np.any(mc_wall):
                    hit_cw, sd_cw = _eval_wall_3d_distance(wp, wn, cv0[mc_wall], cv1[mc_wall], cv2[mc_wall], cn[mc_wall], x0, z0, grid_res=96, cell_m=2.0, max_dist_m=2.0)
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

        dt = time.perf_counter() - t0
        print(f"  [Audit Tile {ti:2d}/{len(idx_manifest['tiles'])}] {tinfo['tile_id']} (c2={len(c2_eval):,}, c6={len(c6_eval):,}, wall={len(w_xyz):,}) in {dt:.1f}s", flush=True)

    report = {
        "source": "ch.swisstopo.swisssurface3d",
        "sion_dir": str(sion_dir),
        "indexed_dir": str(indexed_dir),
        "elapsed_s": round(time.perf_counter() - t_all, 1),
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
            "pct_perp_over_50cm": round(100.0 * roof_all_miss_over_50cm / max(1, roof_all_hits), 2),
        },
        "rcga_walls_vs_vertical_lidar": {
            "wall_pts_matching_rcga_tiles_total": wall_input_total,
            "wall_pts_matching_rcga_tiles_old_town": wall_input_ot,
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

    out_json.parent.mkdir(parents=True, exist_ok=True)
    out_json.write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(f"\n[Audit] Saved report to {out_json} in {report['elapsed_s']}s", flush=True)

    def _fmt(label: str, d: dict) -> str:
        if d.get("count", 0) == 0:
            return f"  {label:32s}: NO HITS"
        return (
            f"  {label:32s}: n={d['count']:9,} | bias={d['bias_cm']:+6.1f} cm | "
            f"RMS={d['rms_cm']:5.1f} cm | P95={d['abs_p95_cm']:5.1f} cm | P99={d['abs_p99_cm']:5.1f} cm | "
            f"<=15cm={d['pct_within_15cm']:5.1f}%"
        )

    print("\n=== SION LiDAR DIVERGENCE SUMMARY ===")
    print(_fmt("DEM all arena (C2)", report["heightmap_vs_c2"]["all_arena"]))
    print(_fmt("DEM rural non-urban (C2)", report["heightmap_vs_c2"]["rural_non_urban"]))
    print(_fmt("DEM Old Town (C2)", report["heightmap_vs_c2"]["old_town"]))
    print(_fmt("DEM Valere/Tourbillon steep", report["heightmap_vs_c2"]["valere_tourbillon_steep"]))
    print(_fmt("RSTR all decks (C2)", report["streets_rstr_vs_c2"]["all_horizontal_decks"]))
    print(_fmt("RSTR road/sw/plaza (C2)", report["streets_rstr_vs_c2"]["road_sidewalk_plaza_decks"]))
    print(_fmt("RSTR Old Town decks (C2)", report["streets_rstr_vs_c2"]["old_town_decks"]))
    ot_cov = report["streets_rstr_vs_c2"]["old_town_coverage"]
    print(f"  {'RSTR Old Town non-roof cov':32s}: {ot_cov['pct_of_non_roof_covered_by_rstr']:.1f}% (hit={ot_cov['c2_hit_rstr_deck']:,}, roof={ot_cov['c2_under_rcga_roof']:,}, neither={ot_cov['c2_neither_rstr_nor_roof']:,})")
    print(_fmt("RCGA roofs all dy (C6)", report["rcga_roofs_vs_c6"]["all_arena_vertical_dy"]))
    print(_fmt("RCGA roofs all d_perp (C6)", report["rcga_roofs_vs_c6"]["all_arena_normal_perp"]))
    print(_fmt("RCGA roofs all flat ny>0.98", report["rcga_roofs_vs_c6"]["all_arena_flat_ny98_perp"]))
    print(_fmt("RCGA roofs all pitched", report["rcga_roofs_vs_c6"]["all_arena_pitched_perp"]))
    print(_fmt("RCGA roofs Old Town dy (C6)", report["rcga_roofs_vs_c6"]["old_town_vertical_dy"]))
    print(_fmt("RCGA roofs Old Town d_perp", report["rcga_roofs_vs_c6"]["old_town_normal_perp"]))
    print(_fmt("RCGA roofs OT flat ny>0.98", report["rcga_roofs_vs_c6"]["old_town_flat_ny98_perp"]))
    print(_fmt("RCGA roofs OT pitched", report["rcga_roofs_vs_c6"]["old_town_pitched_perp"]))
    print(_fmt("RCGA walls all 3D (render)", report["rcga_walls_vs_vertical_lidar"]["all_arena_signed_3d"]))
    print(_fmt("RCGA walls all 3D (col)", report["rcga_walls_vs_vertical_lidar"]["all_arena_col_signed_3d"]))
    print(_fmt("RCGA walls OT 3D (render)", report["rcga_walls_vs_vertical_lidar"]["old_town_signed_3d"]))
    print(_fmt("RCGA walls OT 3D (col)", report["rcga_walls_vs_vertical_lidar"]["old_town_col_signed_3d"]))
    print(_fmt("RCGA walls Hillside (col)", report["rcga_walls_vs_vertical_lidar"]["hillside_col_signed_3d"]))
    return report


def main() -> int:
    ap = argparse.ArgumentParser(description="Audit baked Sion meshes against raw swissSURFACE3D LiDAR.")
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
        required=True,
        help="Output JSON report path.",
    )
    ap.add_argument("--max-c2-per-tile", type=int, default=1_000_000)
    ap.add_argument("--max-c6-per-tile", type=int, default=1_000_000)
    args = ap.parse_args()
    run_audit(args.sion_dir, args.indexed_dir, args.out, args.max_c2_per_tile, args.max_c6_per_tile)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
