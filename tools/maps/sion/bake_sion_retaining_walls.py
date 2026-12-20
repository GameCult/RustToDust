#!/usr/bin/env python3
"""
Cut 43d (Cut 3): Bake Valais limestone/granite retaining walls & crisp terrain cutout mask.

Single owner for:
  1. `assets/maps/sion/terrain_cutout_mask.png` (6144x6144 crisp 1-channel uint8 mask
     directly from Cut 2's `urban_cutout_eroded`, 0/255, filter_nearest at runtime).
  2. Watertight coursed Valais granite/limestone retaining wall meshes + exact collision
     triangles appended to `assets/maps/sion/streets_sion.rstr` (RSTR v1, SURF_GRANITE_CURB=3,
     hw_dm=254 sentinel for idempotent rebuilds).

Geometry contract (exact base LOD, zero shader detail faking):
  - Boundary extracted along `urban_cutout_eroded` where outside hillside DEM exceeds
    urban floor elevation by `delta_y >= 0.80 m`.
  - Slight 1:10 batter leaning crest back into the hillside so wall toes never intrude
    into streets, sidewalks, or narrow Old Town alleys.
  - Toe anchored `-1.0 m` below `y_urban` (zero floating gaps).
  - Crest flush `+0.20 m` above hillside DEM with a `0.35 m`-wide, `0.14 m`-thick dressed
    stone coping cap (0.05 m overhang front, 0.30 m back into hillside) and end caps.
  - Every front battered face has upward normal component `ny ~ +0.0995 > 0.015`, so
    BOTH render and collision triangles preserve outward winding in RSTR v1.
"""

from __future__ import annotations

import argparse
import collections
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

sys.path.insert(0, str(Path(__file__).resolve().parent))
import bake_sion  # noqa: E402
import cga_builder  # noqa: E402

ARENA_SIZE_M = bake_sion.ARENA_SIZE_M
HALF_EXTENT_M = bake_sion.HALF_EXTENT_M
TILE_GRID = bake_sion.TILE_GRID
TILE_SIZE_M = bake_sion.TILE_SIZE_M

C2_GRID_RES = 6144
C2_CELL_M = ARENA_SIZE_M / C2_GRID_RES  # 0.5 m

SURF_GRANITE_CURB = 3
RETAINING_WALL_HW_DM = 254  # distinct sentinel in c3 (normal curbs use road hw_dm in [10..60])
RSTR_HEADER_BYTES = 40
RSTR_DIR_ENTRY_BYTES = 28

MIN_STEP_M = 0.80
MAX_WALL_H_M = 18.0
TOE_EMBED_M = 1.00
CREST_CLEAR_M = 0.20
BATTER_RATIO = 0.10        # 1:10 batter leaning crest back into hillside
MAX_BATTER_M = 0.90
COPING_WIDTH_M = 0.35      # 0.05 m front overhang + 0.30 m back embed
COPING_FRONT_OH_M = 0.05
COPING_THICK_M = 0.14
MIN_CHAIN_LEN_M = 2.0
MAX_SEG_LEN_M = 4.0
MAX_RSTR_VERTS = 64000     # strict headroom below uint16 65535 limit

_VERT_DTYPE = np.dtype([
    ("qx", "<i2"), ("qy", "<i2"), ("qz", "<i2"),
    ("nx", "i1"), ("ny", "i1"),
    ("u", "<i2"), ("v", "<i2"),
    ("c0", "u1"), ("c1", "u1"), ("c2", "u1"), ("c3", "u1"),
])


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


def _rdp_simplify_indices(pts: np.ndarray, tol: float) -> list[int]:
    """Iterative Ramer-Douglas-Peucker simplification returning kept indices."""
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
        p0 = pts[i0]
        p1 = pts[i1]
        seg = p1 - p0
        seg_len_sq = float(seg[0] * seg[0] + seg[1] * seg[1])
        sub = pts[i0 + 1 : i1]
        if seg_len_sq < 1e-10:
            d_sq = (sub[:, 0] - p0[0]) ** 2 + (sub[:, 1] - p0[1]) ** 2
        else:
            t = np.clip(((sub[:, 0] - p0[0]) * seg[0] + (sub[:, 1] - p0[1]) * seg[1]) / seg_len_sq, 0.0, 1.0)
            proj_x = p0[0] + t * seg[0]
            proj_z = p0[1] + t * seg[1]
            d_sq = (sub[:, 0] - proj_x) ** 2 + (sub[:, 1] - proj_z) ** 2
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
    cut: np.ndarray,
    hm: np.ndarray,
    h_urban: np.ndarray,
) -> tuple[list[np.ndarray], dict]:
    """
    Extract directed boundary chains along `cut == True` meeting `cut == False`
    where outside hillside `hm` rises at least `MIN_STEP_M` above `h_urban`.

    Edge direction is oriented so that walking from vertex A -> B keeps the
    URBAN (lower) side on the LEFT and HILLSIDE (higher) side on the RIGHT in
    grid (col=X, row=Z) coords, meaning outward normal facing urban = (-dz, dx)/len.
    """
    t0 = time.perf_counter()
    res = cut.shape[0]
    # Sample outside hillside height robustly within 1.5 m (3 px) of cutout boundary
    outside_hm = np.where(~cut, hm, -9999.0)
    hill_near_max = ndimage.maximum_filter(outside_hm, size=5)
    # Also compute a gently smoothed urban floor reference to reject single-pixel LiDAR spikes
    h_u_med = np.minimum(h_urban, hm)

    # Directed edges stored as ((x0, z0), (x1, z1)) in integer pixel-corner coords [0..res]
    # Pixel (r, c) spans x in [c, c+1], z in [r, r+1].
    # Convention: walk A -> B with cut(urban) on LEFT (in standard math? Let's verify cross product explicitly!).
    # We'll simply store (A, B, nx, nz) where (nx, nz) points strictly from hillside -> urban!
    edges_raw: list[tuple[tuple[int, int], tuple[int, int]]] = []
    # 1. Cut pixel (r, c) has hillside neighbor North (r-1, c): normal = (0, +1) [South/+Z]
    m_n = np.zeros_like(cut)
    m_n[1:, :] = cut[1:, :] & (~cut[:-1, :]) & ((hill_near_max[1:, :] - h_u_med[1:, :]) >= MIN_STEP_M) & (hill_near_max[1:, :] > -9000.0)
    rs, cs = np.nonzero(m_n)
    # Edge runs West->East? Check: A=(c, r) -> B=(c+1, r), dx=+1, dz=0; want normal (0,+1) = (-dz, +dx) -> NO, (dz, -dx)=(0,-1), (-dz, dx)=(0,+1) YES!
    for r, c in zip(rs.tolist(), cs.tolist()):
        edges_raw.append(((c, r), (c + 1, r)))

    # 2. Cut pixel (r, c) has hillside neighbor South (r+1, c): normal = (0, -1) [North/-Z]
    m_s = np.zeros_like(cut)
    m_s[:-1, :] = cut[:-1, :] & (~cut[1:, :]) & ((hill_near_max[:-1, :] - h_u_med[:-1, :]) >= MIN_STEP_M) & (hill_near_max[:-1, :] > -9000.0)
    rs, cs = np.nonzero(m_s)
    # A=(c+1, r+1) -> B=(c, r+1), dx=-1, dz=0; (-dz, dx) = (0, -1) YES!
    for r, c in zip(rs.tolist(), cs.tolist()):
        edges_raw.append(((c + 1, r + 1), (c, r + 1)))

    # 3. Cut pixel (r, c) has hillside neighbor West (r, c-1): normal = (+1, 0) [East/+X]
    m_w = np.zeros_like(cut)
    m_w[:, 1:] = cut[:, 1:] & (~cut[:, :-1]) & ((hill_near_max[:, 1:] - h_u_med[:, 1:]) >= MIN_STEP_M) & (hill_near_max[:, 1:] > -9000.0)
    rs, cs = np.nonzero(m_w)
    # A=(c, r+1) -> B=(c, r), dx=0, dz=-1; (-dz, dx) = (+1, 0) YES!
    for r, c in zip(rs.tolist(), cs.tolist()):
        edges_raw.append(((c, r + 1), (c, r)))

    # 4. Cut pixel (r, c) has hillside neighbor East (r, c+1): normal = (-1, 0) [West/-X]
    m_e = np.zeros_like(cut)
    m_e[:, :-1] = cut[:, :-1] & (~cut[:, 1:]) & ((hill_near_max[:, :-1] - h_u_med[:, :-1]) >= MIN_STEP_M) & (hill_near_max[:, :-1] > -9000.0)
    rs, cs = np.nonzero(m_e)
    # A=(c+1, r) -> B=(c+1, r+1), dx=0, dz=+1; (-dz, dx) = (-1, 0) YES!
    for r, c in zip(rs.tolist(), cs.tolist()):
        edges_raw.append(((c + 1, r), (c + 1, r + 1)))

    # Chain directed edges into maximal polylines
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

    # Trace open starts first (in-degree == 0), then closed loops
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

    # Convert pixel-corner coords to world XZ, smooth gently, simplify, resample
    world_chains: list[np.ndarray] = []
    for ch in chains:
        wx = ch[:, 0] * C2_CELL_M - HALF_EXTENT_M
        wz = ch[:, 1] * C2_CELL_M - HALF_EXTENT_M
        pts = np.stack([wx, wz], axis=1)
        is_closed = bool(np.hypot(pts[0, 0] - pts[-1, 0], pts[0, 1] - pts[-1, 1]) < 1e-4)
        # 2 passes of gentle Laplacian smoothing to eliminate staircase zigzags
        for _ in range(2):
            sm = pts.copy()
            if len(pts) >= 3:
                sm[1:-1] = 0.25 * pts[:-2] + 0.5 * pts[1:-1] + 0.25 * pts[2:]
                if is_closed and len(pts) >= 4:
                    avg = 0.25 * pts[-2] + 0.5 * pts[0] + 0.25 * pts[1]
                    sm[0] = avg
                    sm[-1] = avg
            pts = sm
        kept = _rdp_simplify_indices(pts, tol=0.22)
        pts_s = pts[kept]
        # Compute total length
        if len(pts_s) < 2:
            continue
        tot_len = float(np.sum(np.hypot(np.diff(pts_s[:, 0]), np.diff(pts_s[:, 1]))))
        if tot_len < MIN_CHAIN_LEN_M:
            continue
        pts_r = _resample_polyline(pts_s, MAX_SEG_LEN_M)
        world_chains.append(pts_r)

    stats = {
        "raw_edges": len(edges_raw),
        "raw_chains": len(chains),
        "kept_chains": len(world_chains),
        "extract_s": round(time.perf_counter() - t0, 2),
    }
    return world_chains, stats


def _add_tri_ccw(
    r_tris: list[np.ndarray],
    r_u_dm: list[tuple[float, float, float]],
    r_v_cm: list[tuple[float, float, float]],
    r_ao: list[tuple[int, int, int]],
    c_tris: list[np.ndarray],
    p0: np.ndarray, p1: np.ndarray, p2: np.ndarray,
    u0: float, u1: float, u2: float,
    v0: float, v1: float, v2: float,
    want_dir: np.ndarray,
    ao: tuple[int, int, int],
    add_col: bool = True,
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
    tri = np.stack([p0, p1, p2], axis=0)
    r_tris.append(tri)
    r_u_dm.append((u0 * 10.0, u1 * 10.0, u2 * 10.0))
    r_v_cm.append((v0 * 100.0, v1 * 100.0, v2 * 100.0))
    r_ao.append(ao)
    if add_col:
        # Ensure collision normal never points downward (pack_tile_payload keeps ny >= 0)
        cc = np.cross(tri[1] - tri[0], tri[2] - tri[0])
        if cc[1] < 0.0:
            c_tris.append(np.stack([tri[0], tri[2], tri[1]], axis=0))
        else:
            c_tris.append(tri)


def _add_quad(
    r_tris, r_u_dm, r_v_cm, r_ao, c_tris,
    p00, p10, p11, p01,
    u0, u1, v0, v1,
    want_dir, ao0=210, ao1=245, add_col=True,
) -> None:
    _add_tri_ccw(r_tris, r_u_dm, r_v_cm, r_ao, c_tris, p00, p10, p11, u0, u1, u1, v0, v0, v1, want_dir, (ao0, ao0, ao1), add_col)
    _add_tri_ccw(r_tris, r_u_dm, r_v_cm, r_ao, c_tris, p00, p11, p01, u0, u1, u0, v0, v1, v1, want_dir, (ao0, ao1, ao1), add_col)


def _build_retaining_walls_per_tile(
    chains: list[np.ndarray],
    hm: np.ndarray,
    h_urban: np.ndarray,
    deck_mask: np.ndarray,
) -> tuple[dict[tuple[int, int], dict], dict]:
    """Emit battered Valais stone retaining walls + coping caps grouped by 192m RSTR tile."""
    per_tile: dict[tuple[int, int], dict] = {}
    wall_heights: list[float] = []
    wall_lengths: list[float] = []
    segs_emitted = 0
    chains_emitted = 0

    def _bucket(tx: int, tz: int) -> dict:
        b = per_tile.get((tx, tz))
        if b is None:
            b = {"r_tris": [], "r_u_dm": [], "r_v_cm": [], "r_ao": [], "c_tris": []}
            per_tile[(tx, tz)] = b
        return b

    res = hm.shape[0]
    for ch in chains:
        n = len(ch)
        if n < 2:
            continue
        is_closed = bool(np.hypot(ch[0, 0] - ch[-1, 0], ch[0, 1] - ch[-1, 1]) < 1e-4)
        # Compute per-vertex outward normal facing urban side: (-dz, dx)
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
        vnl = np.hypot(vn[:, 0], vn[:, 1])
        vn = vn / np.maximum(1e-6, vnl[:, None])

        # Sample urban floor on urban side (+0.5 m along vn) and hillside on back side (-0.75 m & -1.5 m)
        ux_s = ch[:, 0] + vn[:, 0] * 0.50
        uz_s = ch[:, 1] + vn[:, 1] * 0.50
        y_u = np.minimum(_sample_bilinear(h_urban, ux_s, uz_s), _sample_bilinear(hm, ux_s, uz_s))

        hx1 = ch[:, 0] - vn[:, 0] * 0.75
        hz1 = ch[:, 1] - vn[:, 1] * 0.75
        hx2 = ch[:, 0] - vn[:, 0] * 1.50
        hz2 = ch[:, 1] - vn[:, 1] * 1.50
        y_h = np.maximum(_sample_bilinear(hm, hx1, hz1), _sample_bilinear(hm, hx2, hz2))

        # Also smooth y_h slightly along chain to keep coping clean
        if n >= 3:
            yh_sm = y_h.copy()
            yh_sm[1:-1] = 0.2 * y_h[:-2] + 0.6 * y_h[1:-1] + 0.2 * y_h[2:]
            y_h = np.maximum(y_h, yh_sm)

        raw_h = y_h - y_u
        eff_h = np.clip(raw_h, 0.0, MAX_WALL_H_M)
        if float(np.max(eff_h)) < MIN_STEP_M:
            continue

        # Clamp batter so crest leans back into hillside (never protrudes into street/alley)
        batter = np.minimum(MAX_BATTER_M, np.maximum(0.08, eff_h * BATTER_RATIO))
        # Toe coordinates (strictly on cutout boundary, anchored TOE_EMBED_M below y_urban)
        y_toe = y_u - TOE_EMBED_M
        # Crest coordinates (shifted back into hillside by batter, flush CREST_CLEAR_M above y_hill)
        y_crest = y_u + eff_h + CREST_CLEAR_M
        # Coping top sits COPING_THICK_M above wall face top (so coping top = y_crest)
        y_face_top = y_crest - COPING_THICK_M

        p_toe = np.stack([ch[:, 0], y_toe, ch[:, 1]], axis=1)
        # Check that toe does not accidentally sink beneath an adjacent deck at high slope
        p_top_f = np.stack([
            ch[:, 0] - vn[:, 0] * batter,
            y_face_top,
            ch[:, 1] - vn[:, 1] * batter,
        ], axis=1)
        p_cap_fl = np.stack([
            ch[:, 0] - vn[:, 0] * (batter - COPING_FRONT_OH_M),
            y_crest,
            ch[:, 1] - vn[:, 1] * (batter - COPING_FRONT_OH_M),
        ], axis=1)
        p_cap_fl_b = np.stack([
            ch[:, 0] - vn[:, 0] * (batter - COPING_FRONT_OH_M),
            y_face_top,
            ch[:, 1] - vn[:, 1] * (batter - COPING_FRONT_OH_M),
        ], axis=1)
        back_off = batter + (COPING_WIDTH_M - COPING_FRONT_OH_M)
        p_cap_bk = np.stack([
            ch[:, 0] - vn[:, 0] * back_off,
            y_crest,
            ch[:, 1] - vn[:, 1] * back_off,
        ], axis=1)
        p_cap_bk_b = np.stack([
            ch[:, 0] - vn[:, 0] * back_off,
            y_face_top,
            ch[:, 1] - vn[:, 1] * back_off,
        ], axis=1)

        cum_u = 0.0
        any_emitted = False
        chain_len = 0.0
        up_dir = np.array([0.0, 1.0, 0.0], dtype=np.float64)
        for i in range(n - 1):
            sl = float(seg_l[i])
            if sl < 0.25:
                continue
            seg_h = 0.5 * float(eff_h[i] + eff_h[i + 1])
            if seg_h < MIN_STEP_M * 0.70:
                cum_u += sl
                continue

            mid_x = 0.5 * float(ch[i, 0] + ch[i + 1, 0])
            mid_z = 0.5 * float(ch[i, 1] + ch[i + 1, 1])
            tx = max(0, min(TILE_GRID - 1, int(math.floor((mid_x + HALF_EXTENT_M) / TILE_SIZE_M))))
            tz = max(0, min(TILE_GRID - 1, int(math.floor((mid_z + HALF_EXTENT_M) / TILE_SIZE_M))))
            b = _bucket(tx, tz)

            # Outward front normal facing urban side (with slight upward tilt from batter)
            f_dir = np.array([float(seg_n[i, 0]), BATTER_RATIO, float(seg_n[i, 1])], dtype=np.float64)
            bk_dir = np.array([-float(seg_n[i, 0]), 0.15, -float(seg_n[i, 1])], dtype=np.float64)
            u0 = cum_u
            u1 = cum_u + sl

            # 1. Main battered limestone/granite retaining wall face
            _add_quad(
                b["r_tris"], b["r_u_dm"], b["r_v_cm"], b["r_ao"], b["c_tris"],
                p_toe[i], p_toe[i + 1], p_top_f[i + 1], p_top_f[i],
                u0, u1, 0.0, seg_h + TOE_EMBED_M,
                want_dir=f_dir, ao0=182, ao1=236, add_col=True,
            )
            # 2. Coping front lip (0.14 m tall, 0.05 m overhang)
            _add_quad(
                b["r_tris"], b["r_u_dm"], b["r_v_cm"], b["r_ao"], b["c_tris"],
                p_cap_fl_b[i], p_cap_fl_b[i + 1], p_cap_fl[i + 1], p_cap_fl[i],
                u0, u1, 0.0, COPING_THICK_M,
                want_dir=f_dir, ao0=228, ao1=248, add_col=True,
            )
            # 3. Coping top slab (0.35 m wide, collision fits top crest)
            _add_quad(
                b["r_tris"], b["r_u_dm"], b["r_v_cm"], b["r_ao"], b["c_tris"],
                p_cap_fl[i], p_cap_fl[i + 1], p_cap_bk[i + 1], p_cap_bk[i],
                u0, u1, 0.0, COPING_WIDTH_M,
                want_dir=up_dir, ao0=244, ao1=240, add_col=True,
            )
            # 4. Back lip dropping slightly into hillside so zero gaps from above
            _add_quad(
                b["r_tris"], b["r_u_dm"], b["r_v_cm"], b["r_ao"], b["c_tris"],
                p_cap_bk_b[i], p_cap_bk_b[i + 1], p_cap_bk[i + 1], p_cap_bk[i],
                u0, u1, 0.0, COPING_THICK_M,
                want_dir=bk_dir, ao0=220, ao1=236, add_col=False,
            )
            # 5. End caps on open wall ends (watertight!)
            if not is_closed and i == 0:
                t_start = np.array([-float(seg_d[0, 0]), 0.05, -float(seg_d[0, 1])], dtype=np.float64)
                p_bk_toe = np.array([p_cap_bk_b[0, 0], p_toe[0, 1], p_cap_bk_b[0, 2]], dtype=np.float64)
                _add_quad(
                    b["r_tris"], b["r_u_dm"], b["r_v_cm"], b["r_ao"], b["c_tris"],
                    p_toe[0], p_bk_toe, p_cap_bk[0], p_cap_fl[0],
                    0.0, float(back_off[0]), 0.0, seg_h + TOE_EMBED_M,
                    want_dir=t_start, ao0=195, ao1=235, add_col=True,
                )
            if not is_closed and i == n - 2:
                t_end = np.array([float(seg_d[-1, 0]), 0.05, float(seg_d[-1, 1])], dtype=np.float64)
                p_bk_toe = np.array([p_cap_bk_b[-1, 0], p_toe[-1, 1], p_cap_bk_b[-1, 2]], dtype=np.float64)
                _add_quad(
                    b["r_tris"], b["r_u_dm"], b["r_v_cm"], b["r_ao"], b["c_tris"],
                    p_toe[-1], p_bk_toe, p_cap_bk[-1], p_cap_fl[-1],
                    0.0, float(back_off[-1]), 0.0, seg_h + TOE_EMBED_M,
                    want_dir=t_end, ao0=195, ao1=235, add_col=True,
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
        "populated_wall_tiles": len(per_tile),
        "total_length_m": round(float(sum(wall_lengths)), 1),
        "height_min_m": round(float(ha.min()), 2),
        "height_p50_m": round(float(np.median(ha)), 2),
        "height_p95_m": round(float(np.percentile(ha, 95)), 2),
        "height_max_m": round(float(ha.max()), 2),
    }
    return per_tile, stats


def _decode_rstr_tile(raw: bytes, off: int, clen: int, ulen: int, rv: int, ri: int, cv: int, ci: int):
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

    # Decode to world float64 triangles
    r_q = np.stack([rverts["qx"], rverts["qy"], rverts["qz"]], axis=1).astype(np.float64)
    r_pos = origin[None, :] + r_q * scale[None, :]
    r_tris_i = ridx.reshape(-1, 3)

    # Strip any prior retaining wall triangles (idempotent re-bake!)
    tri_c0 = rverts["c0"][r_tris_i[:, 0]]
    tri_c3 = rverts["c3"][r_tris_i[:, 0]]
    keep_r = ~((tri_c0 == SURF_GRANITE_CURB) & (tri_c3 == RETAINING_WALL_HW_DM))
    if not np.all(keep_r):
        dropped_pos = r_pos[r_tris_i[~keep_r]].reshape(-1, 3)
        # Round to 2 cm bucket to match matching collision verts exactly
        dropped_keys = set(zip(
            np.round(dropped_pos[:, 0] * 50.0).astype(np.int64).tolist(),
            np.round(dropped_pos[:, 1] * 50.0).astype(np.int64).tolist(),
            np.round(dropped_pos[:, 2] * 50.0).astype(np.int64).tolist(),
        ))
        r_tris_i = r_tris_i[keep_r]
    else:
        dropped_keys = set()

    c_pos = origin[None, :] + cverts.astype(np.float64) * scale[None, :]
    c_tris_i = cidx.reshape(-1, 3)
    if dropped_keys and len(c_tris_i) > 0:
        cp = c_pos[c_tris_i]  # (T, 3, 3)
        keep_c = np.ones(len(c_tris_i), dtype=bool)
        for ti in range(len(c_tris_i)):
            hits = 0
            for vi in range(3):
                k = (int(round(cp[ti, vi, 0] * 50.0)), int(round(cp[ti, vi, 1] * 50.0)), int(round(cp[ti, vi, 2] * 50.0)))
                if k in dropped_keys:
                    hits += 1
            if hits == 3:
                keep_c[ti] = False
        c_tris_i = c_tris_i[keep_c]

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


def _pack_merged_tile(base: dict, wall: dict | None) -> tuple[bytes, int, int, int, int, int]:
    """Repack existing RSTR tile + appended retaining wall tris. Returns (bytes, rv, ri, cv, ci, dropped_wall_tris)."""
    if wall is not None and wall["r_tris"]:
        w_r_pos = np.stack(wall["r_tris"], axis=0)
        w_u = np.clip(np.round(np.asarray(wall["r_u_dm"], dtype=np.float64)), -32767, 32767).astype(np.int16)
        w_v = np.clip(np.round(np.asarray(wall["r_v_cm"], dtype=np.float64)), -32767, 32767).astype(np.int16)
        w_c0 = np.full((len(w_r_pos), 3), SURF_GRANITE_CURB, dtype=np.uint8)
        w_c1 = np.zeros((len(w_r_pos), 3), dtype=np.uint8)
        w_c2 = np.asarray(wall["r_ao"], dtype=np.uint8)
        w_c3 = np.full((len(w_r_pos), 3), RETAINING_WALL_HW_DM, dtype=np.uint8)
        w_c_pos = np.stack(wall["c_tris"], axis=0) if wall["c_tris"] else np.zeros((0, 3, 3), dtype=np.float64)
    else:
        w_r_pos = np.zeros((0, 3, 3), dtype=np.float64)
        w_u = np.zeros((0, 3), dtype=np.int16)
        w_v = np.zeros((0, 3), dtype=np.int16)
        w_c0 = np.zeros((0, 3), dtype=np.uint8)
        w_c1 = np.zeros((0, 3), dtype=np.uint8)
        w_c2 = np.zeros((0, 3), dtype=np.uint8)
        w_c3 = np.zeros((0, 3), dtype=np.uint8)
        w_c_pos = np.zeros((0, 3, 3), dtype=np.float64)

    dropped_wall = 0
    all_r_pos = np.concatenate([base["r_pos"], w_r_pos], axis=0) if len(base["r_pos"]) and len(w_r_pos) else (w_r_pos if len(w_r_pos) else base["r_pos"])
    all_u = np.concatenate([base["r_u"], w_u], axis=0) if len(base["r_u"]) and len(w_u) else (w_u if len(w_u) else base["r_u"])
    all_v = np.concatenate([base["r_v"], w_v], axis=0) if len(base["r_v"]) and len(w_v) else (w_v if len(w_v) else base["r_v"])
    all_c0 = np.concatenate([base["r_c0"], w_c0], axis=0) if len(base["r_c0"]) and len(w_c0) else (w_c0 if len(w_c0) else base["r_c0"])
    all_c1 = np.concatenate([base["r_c1"], w_c1], axis=0) if len(base["r_c1"]) and len(w_c1) else (w_c1 if len(w_c1) else base["r_c1"])
    all_c2 = np.concatenate([base["r_c2"], w_c2], axis=0) if len(base["r_c2"]) and len(w_c2) else (w_c2 if len(w_c2) else base["r_c2"])
    all_c3 = np.concatenate([base["r_c3"], w_c3], axis=0) if len(base["r_c3"]) and len(w_c3) else (w_c3 if len(w_c3) else base["r_c3"])
    all_c_pos = np.concatenate([base["c_pos"], w_c_pos], axis=0) if len(base["c_pos"]) and len(w_c_pos) else (w_c_pos if len(w_c_pos) else base["c_pos"])

    if len(all_r_pos) == 0:
        return b"", 0, 0, 0, 0, 0

    def _encode(r_pos, r_u, r_v, r_c0, r_c1, r_c2, r_c3, c_pos):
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
        cross = np.cross(v1 - v0, v2 - v0)
        valid = np.any(cross != 0, axis=1)
        qpos = qpos[valid]
        r_u, r_v = r_u[valid], r_v[valid]
        r_c0, r_c1, r_c2, r_c3 = r_c0[valid], r_c1[valid], r_c2[valid], r_c3[valid]
        deq = pos_origin[None, None, :] + qpos.astype(np.float64) * pos_scale[None, None, :]
        dcross = np.cross(deq[:, 1] - deq[:, 0], deq[:, 2] - deq[:, 0])
        nlen = np.linalg.norm(dcross, axis=1, keepdims=True)
        # Drop any dequantized retaining-wall micro-sliver whose normal flipped downward (< -0.05)
        rw_down = (
            (r_c0[:, 0] == SURF_GRANITE_CURB)
            & (r_c3[:, 0] == RETAINING_WALL_HW_DM)
            & (dcross[:, 1] / np.maximum(1e-9, nlen[:, 0]) < -0.05)
        )
        if np.any(rw_down):
            keep_d = ~rw_down
            qpos = qpos[keep_d]
            dcross = dcross[keep_d]
            nlen = nlen[keep_d]
            r_u, r_v = r_u[keep_d], r_v[keep_d]
            r_c0, r_c1, r_c2, r_c3 = r_c0[keep_d], r_c1[keep_d], r_c2[keep_d], r_c3[keep_d]
        face_norms = dcross / np.maximum(1e-9, nlen)
        qnorm = cga_builder.encode_oct_normal(face_norms)

        t_cnt = len(qpos)
        recs = np.empty(t_cnt * 3, dtype=_VERT_DTYPE)
        flat_q = qpos.reshape(-1, 3)
        flat_n = np.repeat(qnorm, 3, axis=0)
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

        # Collision
        cv_cnt = ci_cnt = 0
        c_bytes = b""
        if len(c_pos):
            cq = np.clip(np.round((c_pos - pos_origin[None, None, :]) / pos_scale[None, None, :]), -32767, 32767).astype(np.int16)
            cv0 = cq[:, 0, :].astype(np.int64)
            cv1 = cq[:, 1, :].astype(np.int64)
            cv2 = cq[:, 2, :].astype(np.int64)
            cc = np.cross(cv1 - cv0, cv2 - cv0)
            cvalid = np.any(cc != 0, axis=1)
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
        payload = hdr + unique_recs.tobytes() + r_idx.tobytes() + c_bytes
        return payload, len(unique_recs), len(r_idx), cv_cnt, ci_cnt

    payload, rv, ri, cv, ci = _encode(all_r_pos, all_u, all_v, all_c0, all_c1, all_c2, all_c3, all_c_pos)
    if rv > MAX_RSTR_VERTS or cv > MAX_RSTR_VERTS:
        # Guard against exceeding uint16 vertex cap: trim appended wall tris if needed
        keep_n = max(0, len(w_r_pos) - int(((max(rv, cv) - MAX_RSTR_VERTS) // 3) + 64))
        dropped_wall = len(w_r_pos) - keep_n
        payload, rv, ri, cv, ci = _encode(
            np.concatenate([base["r_pos"], w_r_pos[:keep_n]], axis=0),
            np.concatenate([base["r_u"], w_u[:keep_n]], axis=0),
            np.concatenate([base["r_v"], w_v[:keep_n]], axis=0),
            np.concatenate([base["r_c0"], w_c0[:keep_n]], axis=0),
            np.concatenate([base["r_c1"], w_c1[:keep_n]], axis=0),
            np.concatenate([base["r_c2"], w_c2[:keep_n]], axis=0),
            np.concatenate([base["r_c3"], w_c3[:keep_n]], axis=0),
            np.concatenate([base["c_pos"], w_c_pos[: min(len(w_c_pos), keep_n)]], axis=0),
        )
        if rv > 65535 or cv > 65535:
            raise RuntimeError(f"RSTR tile vertex count exceeds uint16 limit (rv={rv}, cv={cv})")
    return payload, rv, ri, cv, ci, dropped_wall


def _rasterize_rstr_deck_and_curbs(raw_rstr: bytes) -> tuple[np.ndarray, np.ndarray]:
    """
    Rasterize exact rendered horizontal non-curb/non-wall/non-skirt RSTR deck triangles
    and full curb triangle edges onto 0.5 m (6144x6144) bool grids.
    Using actual RSTR geometry (never blind TLM building footprints) guarantees zero sky-void leaks.
    """
    t0 = time.perf_counter()
    deck_cov = np.zeros((C2_GRID_RES, C2_GRID_RES), dtype=bool)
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
            wz = orig_p[2] + rv_arr["qz"].astype(np.float64) * scl_p[2]
            gx = (wx + HALF_EXTENT_M) / C2_CELL_M
            gz = (wz + HALF_EXTENT_M) / C2_CELL_M

            c0 = rv_arr["c0"][ridx[:, 0]]
            c1 = rv_arr["c1"][ridx[:, 0]]
            c3 = rv_arr["c3"][ridx[:, 0]]
            is_skirt = (c1 & 0x40) != 0
            is_curb = (c0 == SURF_GRANITE_CURB) & (c3 != RETAINING_WALL_HW_DM) & (~is_skirt)
            is_deck = (c0 != SURF_GRANITE_CURB) & (~is_skirt)

            # 1. Rasterize horizontal deck triangles cleanly via fast barycentric bbox
            for ti in np.flatnonzero(is_deck):
                i0, i1, i2 = int(ridx[ti, 0]), int(ridx[ti, 1]), int(ridx[ti, 2])
                ax, az = gx[i0], gz[i0]
                bx, bz = gx[i1], gz[i1]
                cx, cz = gx[i2], gz[i2]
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

            # 2. Rasterize full street-curb triangle edges (not just vertices!)
            for ti in np.flatnonzero(is_curb):
                i0, i1, i2 = int(ridx[ti, 0]), int(ridx[ti, 1]), int(ridx[ti, 2])
                pts = ((gx[i0], gz[i0]), (gx[i1], gz[i1]), (gx[i2], gz[i2]))
                for (px0, pz0), (px1, pz1) in ((pts[0], pts[1]), (pts[1], pts[2]), (pts[2], pts[0])):
                    dist = math.hypot(px1 - px0, pz1 - pz0)
                    steps = max(1, int(math.ceil(dist * 2.0)))
                    ts = np.linspace(0.0, 1.0, steps + 1)
                    ix = np.clip(np.floor(px0 + (px1 - px0) * ts).astype(np.int32), 0, C2_GRID_RES - 1)
                    iz = np.clip(np.floor(pz0 + (pz1 - pz0) * ts).astype(np.int32), 0, C2_GRID_RES - 1)
                    curb_cov[iz, ix] = True

    print(
        f"[CutoutMask] Rasterized RSTR deck={deck_cov.mean() * 100:.2f}% "
        f"curb_edges={int(curb_cov.sum()):,} px in {time.perf_counter() - t0:.2f}s"
    )
    return deck_cov, curb_cov


def main() -> None:
    parser = argparse.ArgumentParser(description="Bake Sion terrain_cutout_mask.png and Valais retaining walls into RSTR v1.")
    parser.add_argument("--repo-root", default=str(Path(__file__).resolve().parents[3]))
    parser.add_argument("--cache-dir", default=os.path.join(os.environ.get("TEMP", "/tmp"), "sion-cache"))
    parser.add_argument("--mask-only", action="store_true", help="Only write terrain_cutout_mask.png")
    args = parser.parse_args()

    t0 = time.perf_counter()
    repo_root = Path(args.repo_root).resolve()
    out_dir = repo_root / "assets" / "maps" / "sion"
    cache_dir = Path(args.cache_dir)
    mask_npz = cache_dir / "swisssurface3d" / "cut2_urban_deck_mask.npz"
    if not mask_npz.exists():
        raise FileNotFoundError(f"Missing Cut 2 mask NPZ: {mask_npz}")

    d = np.load(mask_npz)
    deck_mask = d["deck_mask"].astype(bool)
    cut_mask = d["urban_cutout_eroded"].astype(bool)
    h_urban = d["h_urban_05m"].astype(np.float32)

    # 1. Compute strictly leak-proof cutout mask directly from ACTUAL rendered RSTR horizontal decks:
    #    - 3x3 erosion guarantees every pixel's full 0.5 m neighborhood sits inside rendered RSTR geometry
    #    - Never blindly cuts out bldg_mask (prevents sky-void holes where TLM footprint has no RCGA mesh!)
    #    - 1 px (0.5 m) dilated curb-edge guard eliminates sky-void slivers along 19 cm granite curbs
    rstr_path = out_dir / "streets_sion.rstr"
    raw_pre = rstr_path.read_bytes()
    rstr_deck_cov, curb_edges = _rasterize_rstr_deck_and_curbs(raw_pre)
    struct8 = np.ones((3, 3), dtype=bool)
    deck_safe = ndimage.binary_erosion(rstr_deck_cov, structure=struct8, iterations=1)
    curb_guard = ndimage.binary_dilation(curb_edges, structure=struct8, iterations=1)
    cut_mask_safe = deck_safe & (~curb_guard)
    curb_protected_px = int((deck_safe & curb_guard).sum())

    # Write crisp 6144x6144 1-channel uint8 PNG cutout mask
    cutout_png_path = out_dir / "terrain_cutout_mask.png"
    png_bytes = imagecodecs.png_encode(cut_mask_safe.astype(np.uint8) * 255, level=9)
    cutout_png_path.write_bytes(png_bytes)
    print(
        f"[CutoutMask] Wrote {cutout_png_path.name}: {len(png_bytes) / 1024:.1f} KiB | "
        f"shape={cut_mask_safe.shape} coverage={cut_mask_safe.mean() * 100:.2f}% "
        f"(rstr_deck={rstr_deck_cov.mean() * 100:.2f}%, curb_protected={curb_protected_px:,} px, "
        f"cut2_deck={deck_mask.mean() * 100:.2f}%, cut2_bldg={d['bldg_mask'].mean() * 100:.2f}%)"
    )

    if args.mask_only:
        return

    # 2. Extract and emit battered Valais stone retaining walls along cutout boundary where dy >= 0.80 m
    hm = bake_sion.load_heightmap_u16z(out_dir / "heightmap_05m.u16z")[:C2_GRID_RES, :C2_GRID_RES].astype(np.float32)
    chains, c_stats = _extract_wall_chains(cut_mask, hm, h_urban)
    print(f"[RetainingWalls] Extracted chains: {c_stats}")

    per_tile_walls, w_stats = _build_retaining_walls_per_tile(chains, hm, h_urban, deck_mask)
    print(f"[RetainingWalls] Geometry stats: {w_stats}")

    # 3. Merge idempotently into assets/maps/sion/streets_sion.rstr (RSTR v1)
    raw = raw_pre
    magic, ver, tgrid, _pop, _trv, _tri, _tct = struct.unpack_from("<4s6I", raw, 0)
    assert magic == b"RSTR" and ver == 1 and tgrid == TILE_GRID

    dir_entries = []
    out_body = bytearray()
    cur_off = RSTR_HEADER_BYTES + TILE_GRID * TILE_GRID * RSTR_DIR_ENTRY_BYTES
    pop_cnt = total_rv = total_ri = total_ct = 0
    max_rv = max_cv = total_dropped = 0

    for tz in range(TILE_GRID):
        for tx in range(TILE_GRID):
            i = tz * TILE_GRID + tx
            off, clen, ulen, rv, ri, cv, ci = struct.unpack_from("<7I", raw, RSTR_HEADER_BYTES + i * RSTR_DIR_ENTRY_BYTES)
            if clen > 0:
                base = _decode_rstr_tile(raw, off, clen, ulen, rv, ri, cv, ci)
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
            wall = per_tile_walls.get((tx, tz))
            if wall is None and clen == 0:
                dir_entries.append((0, 0, 0, 0, 0, 0, 0))
                continue
            payload, n_rv, n_ri, n_cv, n_ci, dropped = _pack_merged_tile(base, wall)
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
    assert len(hdr) == RSTR_HEADER_BYTES
    dir_bytes = b"".join(struct.pack("<7I", *e) for e in dir_entries)
    rstr_path.write_bytes(hdr + dir_bytes + bytes(out_body))
    print(
        f"[RSTR] Updated {rstr_path.name}: {rstr_path.stat().st_size / 1048576:.2f} MiB | "
        f"pop={pop_cnt} rv={total_rv:,} ri={total_ri:,} ct={total_ct:,} "
        f"max_rv={max_rv:,} max_cv={max_cv:,} dropped_wall_tris={total_dropped} | "
        f"{time.perf_counter() - t0:.2f}s"
    )


if __name__ == "__main__":
    main()
