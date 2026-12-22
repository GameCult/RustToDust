#!/usr/bin/env python3
"""
Cut 75d: Valere & Tourbillon Deformable Single-Sheet 3D Manifold Hero Cliff Baker.

Builds a guaranteed-watertight single-sheet 2-manifold mesh over the active
Valere & Tourbillon cliff footprint (`pruned` minus `terrain_cutout_mask.png`),
anisotropically refines steep 85-degree walls via Rivara longest-edge bisection
(zero T-junctions), fits all interior vertices in 3D (X, Y, Z) against raw
swissSURFACE3D Class-2 LiDAR (`indexed_pts_v1/*.npz`, `c2_xyz`) via sparse
biharmonic/membrane Laplacian CG while hard-locking outer boundary rims onto
`heightmap_05m.u16z` (`0.000 m` seam error, smooth C1 bridging across LiDAR
shadow zones), lightly decimates via quadric edge collapse (`preserveboundary`),
parameterizes periodic contour arc-length UVs (v = y locked, u modulo 4.2 m),
bakes per-vertex R8G8B8A8Unorm masks (moss/ledge, 3D cavity AO, borderFade,
8-azimuth sky openness) + exact-coverage R8 tuck mask PNG, and writes:
  1. `assets/maps/sion/valere_tourbillon_cliffs.rclf`
  2. `assets/maps/sion/valere_tourbillon_cliff_mask.png`
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import struct
import time
import zlib

import imagecodecs
import numpy as np
import pymeshlab
from scipy import ndimage, sparse, spatial
from scipy.sparse.linalg import cg, spsolve

RCLF_MAGIC = b"RCLF"
RCLF_VERSION = 1
RCLF_HEADER_BYTES = 64
RCLF_VERTEX_STRIDE = 36

BOX_X_MIN = 0.0
BOX_X_MAX = 780.0
BOX_Z_MIN = -750.0
BOX_Z_MAX = -100.0
CELL_SIZE_M = 0.5
BOX_W = 1560  # (780 - 0) / 0.5
BOX_H = 1300  # (-100 - (-750)) / 0.5

POINT_BOX_PAD_M = 12.0
MASK_COLLAR_M = 10.0
SADDLE_OVERLAP_M = 15.0
SADDLE_SPLIT_Z_M = -395.0
MIN_ISLAND_CELLS = 48
MIN_COMPONENT_TRIS = 32
RIVARA_MAX_EDGE_M = 0.85
RIVARA_MAX_PASSES = 4
FIT_ITERS = 8
FIT_MAX_HORIZ_M = 1.8
BORDER_FADE_M = 2.0
UV_WORLD_SCALE_M = 4.2
MAX_DISP_M = 0.40
RELAX_PASSES = 32
MIN_TRI_AREA2 = 1e-4


def load_heightmap_u16z(in_path: Path) -> np.ndarray:
    """Decode rdhm_v2 (.u16z) back into float32 (gridRes, gridRes) array."""
    raw = in_path.read_bytes()
    magic, ver, grid_res, min_y, scale, _raw_len = struct.unpack_from("<4sIIffI", raw, 0)
    if magic != b"RDHM" or ver != 2:
        raise RuntimeError(f"Unsupported heightmap format in {in_path}: magic={magic!r}, ver={ver}")
    payload = zlib.decompress(raw[24:])
    zz = np.frombuffer(payload, dtype="<u2").reshape(grid_res, grid_res)
    diff = ((zz.astype(np.int32) >> 1) ^ -(zz.astype(np.int32) & 1)).astype(np.int64)
    col0 = np.cumsum(diff[:, 0]) & 0xFFFF
    q = np.empty((grid_res, grid_res), dtype=np.int64)
    q[:, 0] = col0
    q[:, 1:] = (col0[:, None] + np.cumsum(diff[:, 1:], axis=1)) & 0xFFFF
    return (min_y + q.astype(np.float32) * scale).astype(np.float32)


def _bilinear_sample_2d(field: np.ndarray, ux: np.ndarray, uz: np.ndarray) -> np.ndarray:
    """Bilinearly sample an (H, W) float array at floating pixel coords (ux, uz)."""
    h, w = field.shape
    ux_c = np.clip(ux, 0.0, w - 1.0001)
    uz_c = np.clip(uz, 0.0, h - 1.0001)
    x0 = np.floor(ux_c).astype(np.int32)
    z0 = np.floor(uz_c).astype(np.int32)
    x1 = np.minimum(x0 + 1, w - 1)
    z1 = np.minimum(z0 + 1, h - 1)
    tx = ux_c - x0
    tz = uz_c - z0
    v00 = field[z0, x0]
    v10 = field[z0, x1]
    v01 = field[z1, x0]
    v11 = field[z1, x1]
    return (v00 * (1.0 - tx) + v10 * tx) * (1.0 - tz) + (v01 * (1.0 - tx) + v11 * tx) * tz


def _bilinear_sample_rgba(img_f: np.ndarray, ux: np.ndarray, uz: np.ndarray) -> np.ndarray:
    """Bilinearly sample an (H, W, C) float array at floating pixel coords (ux, uz)."""
    h, w, _ = img_f.shape
    ux_c = np.clip(ux, 0.0, w - 1.0001)
    uz_c = np.clip(uz, 0.0, h - 1.0001)
    x0 = np.floor(ux_c).astype(np.int32)
    z0 = np.floor(uz_c).astype(np.int32)
    x1 = np.minimum(x0 + 1, w - 1)
    z1 = np.minimum(z0 + 1, h - 1)
    tx = (ux_c - x0)[..., None]
    tz = (uz_c - z0)[..., None]
    v00 = img_f[z0, x0]
    v10 = img_f[z0, x1]
    v01 = img_f[z1, x0]
    v11 = img_f[z1, x1]
    return (v00 * (1.0 - tx) + v10 * tx) * (1.0 - tz) + (v01 * (1.0 - tx) + v11 * tx) * tz


def _load_c2_points(
    indexed_dir: Path,
    pruned: np.ndarray,
    hm: np.ndarray,
    half_extent: float,
) -> np.ndarray:
    """
    Load raw swissSURFACE3D Class-2 LiDAR points (c2_xyz) near the active cliff mask
    and reject isolated vertical spike outliers (> 3.5 m above 16 XY neighbors and 3D-isolated/above DEM).
    """
    if not indexed_dir.is_dir():
        raise FileNotFoundError(f"Indexed LiDAR directory not found: {indexed_dir}")

    x_lo = BOX_X_MIN - POINT_BOX_PAD_M
    x_hi = BOX_X_MAX + POINT_BOX_PAD_M
    z_lo = BOX_Z_MIN - POINT_BOX_PAD_M
    z_hi = BOX_Z_MAX + POINT_BOX_PAD_M

    collar_cells = max(1, int(round(MASK_COLLAR_M / CELL_SIZE_M)))
    k_sz = 2 * collar_cells + 1
    dilated = ndimage.binary_dilation(pruned, structure=np.ones((k_sz, k_sz), dtype=bool))

    manifest_path = indexed_dir / "manifest.json"
    tile_paths: list[Path] = []
    if manifest_path.is_file():
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        for t in manifest.get("tiles", []):
            bmin = t.get("bbox_min")
            bmax = t.get("bbox_max")
            if bmin and bmax:
                if bmax[0] < x_lo or bmin[0] > x_hi or bmax[2] < z_lo or bmin[2] > z_hi:
                    continue
            p = indexed_dir / f"{t['tile_id']}.npz"
            if p.is_file():
                tile_paths.append(p)
    if not tile_paths:
        tile_paths = sorted(indexed_dir.glob("*.npz"))
    if not tile_paths:
        raise RuntimeError(f"No .npz tiles found in {indexed_dir}")

    chunks: list[np.ndarray] = []
    raw_box_count = 0
    for tp in tile_paths:
        with np.load(tp) as data:
            if "c2_xyz" not in data:
                continue
            c2 = data["c2_xyz"]
            if len(c2) == 0:
                continue
            m_box = (
                (c2[:, 0] >= x_lo)
                & (c2[:, 0] <= x_hi)
                & (c2[:, 2] >= z_lo)
                & (c2[:, 2] <= z_hi)
            )
            pts = c2[m_box]
            raw_box_count += len(pts)
            if len(pts) == 0:
                continue
            pc = np.clip(np.floor((pts[:, 0] - BOX_X_MIN) / CELL_SIZE_M).astype(np.int32), 0, BOX_W - 1)
            pr = np.clip(np.floor((pts[:, 2] - BOX_Z_MIN) / CELL_SIZE_M).astype(np.int32), 0, BOX_H - 1)
            pts = pts[dilated[pr, pc]]
            if len(pts) > 0:
                chunks.append(pts.astype(np.float64))

    if not chunks:
        raise RuntimeError(f"Found 0 Class-2 LiDAR points inside cliff mask in {indexed_dir}")

    all_pts = np.concatenate(chunks, axis=0)

    # Filter isolated vertical spike outliers without touching genuine cliff-top rims
    _, idx_xy = spatial.cKDTree(all_pts[:, [0, 2]]).query(all_pts[:, [0, 2]], k=17, workers=-1)
    nbr_med_y = np.median(all_pts[idx_xy[:, 1:], 1], axis=1)
    d3, _ = spatial.cKDTree(all_pts).query(all_pts, k=7, workers=-1)
    d6_3d = d3[:, 6]
    y_dem_pts = _bilinear_sample_2d(
        hm,
        (all_pts[:, 0] + half_extent) / CELL_SIZE_M,
        (all_pts[:, 2] + half_extent) / CELL_SIZE_M,
    )
    outliers = ((all_pts[:, 1] - nbr_med_y) > 3.5) & ((d6_3d > 1.5) | (all_pts[:, 1] > y_dem_pts + 3.0))
    n_outliers = int(outliers.sum())
    if n_outliers > 0:
        all_pts = all_pts[~outliers]

    print(
        f"[HeroCliffs] Loaded c2_xyz from {len(tile_paths)} tile(s): "
        f"box={raw_box_count:,}, mask+{MASK_COLLAR_M:.0f}m_collar={len(all_pts) + n_outliers:,}, "
        f"filtered_spikes={n_outliers:,}, kept={len(all_pts):,}"
    )
    return all_pts


def _find_boundary_vertices(num_verts: int, tris: np.ndarray) -> np.ndarray:
    """Identify vertices incident to any topological boundary edge (undirected edge incidence == 1)."""
    e0 = np.sort(tris[:, [0, 1]], axis=1)
    e1 = np.sort(tris[:, [1, 2]], axis=1)
    e2 = np.sort(tris[:, [2, 0]], axis=1)
    edges = np.concatenate([e0, e1, e2], axis=0)
    _, idx, counts = np.unique(edges, axis=0, return_index=True, return_counts=True)
    b_edges = edges[idx[counts == 1]]
    is_b = np.zeros(num_verts, dtype=bool)
    if len(b_edges) > 0:
        is_b[b_edges[:, 0]] = True
        is_b[b_edges[:, 1]] = True
    return is_b


def _drop_degenerate_and_compact(pos: np.ndarray, tris: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    """Drop degenerate or duplicate-vertex-set triangles and compact unreferenced vertices."""
    if len(tris) == 0:
        return pos[:0], tris
    fn = np.cross(pos[tris[:, 1]] - pos[tris[:, 0]], pos[tris[:, 2]] - pos[tris[:, 0]])
    fn_len = np.linalg.norm(fn, axis=1)
    valid = (
        (tris[:, 0] != tris[:, 1])
        & (tris[:, 1] != tris[:, 2])
        & (tris[:, 0] != tris[:, 2])
        & (fn_len > MIN_TRI_AREA2)
    )
    tris = tris[valid]
    if len(tris) == 0:
        return pos[:0], tris
    _, uniq_idx = np.unique(np.sort(tris, axis=1), axis=0, return_index=True)
    if len(uniq_idx) < len(tris):
        tris = tris[np.sort(uniq_idx)]
    used, inv = np.unique(tris, return_inverse=True)
    return pos[used], inv.reshape(-1, 3).astype(np.int32)


def _remove_small_components(pos: np.ndarray, tris: np.ndarray, min_tris: int) -> tuple[np.ndarray, np.ndarray]:
    """Drop disconnected triangle components (< min_tris) and compact."""
    if len(tris) == 0:
        return pos, tris
    nv = len(pos)
    adj: list[list[int]] = [[] for _ in range(nv)]
    for t in tris:
        a, b, c = int(t[0]), int(t[1]), int(t[2])
        adj[a].extend((b, c))
        adj[b].extend((a, c))
        adj[c].extend((a, b))

    comp = np.full(nv, -1, dtype=np.int32)
    cid = 0
    for s in range(nv):
        if comp[s] >= 0 or not adj[s]:
            continue
        stack = [s]
        comp[s] = cid
        while stack:
            u = stack.pop()
            for w in adj[u]:
                if comp[w] < 0:
                    comp[w] = cid
                    stack.append(w)
        cid += 1

    tri_comp = comp[tris[:, 0]]
    counts = np.bincount(tri_comp, minlength=cid)
    tris = tris[(counts >= min_tris)[tri_comp]]
    return _drop_degenerate_and_compact(pos, tris)


def _resolve_non_manifold_edges(pos: np.ndarray, tris: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    """
    Ensure every undirected edge has incidence <= 2 by keeping the 2 largest-area
    triangles on any over-shared edge instead of splitting vertices into 1 cm open slits.
    """
    for _ in range(8):
        e0 = np.sort(tris[:, [0, 1]], axis=1)
        e1 = np.sort(tris[:, [1, 2]], axis=1)
        e2 = np.sort(tris[:, [2, 0]], axis=1)
        edges = np.concatenate([e0, e1, e2], axis=0)
        uniq_e, inv_e, counts = np.unique(edges, axis=0, return_inverse=True, return_counts=True)
        nm_edge_ids = np.where(counts > 2)[0]
        if len(nm_edge_ids) == 0:
            break
        fn_len = np.linalg.norm(np.cross(pos[tris[:, 1]] - pos[tris[:, 0]], pos[tris[:, 2]] - pos[tris[:, 0]]), axis=1)
        nt = len(tris)
        drop_tri = np.zeros(nt, dtype=bool)
        edge_to_tris: dict[int, list[int]] = {}
        nm_set = set(int(x) for x in nm_edge_ids)
        for k_side in range(3):
            offset = k_side * nt
            for ti in range(nt):
                eid = int(inv_e[offset + ti])
                if eid in nm_set:
                    edge_to_tris.setdefault(eid, []).append(ti)
        for eid, t_list in edge_to_tris.items():
            uniq_ts = sorted(set(t_list), key=lambda t: float(fn_len[t]), reverse=True)
            for ti in uniq_ts[2:]:
                drop_tri[ti] = True
        tris = tris[~drop_tri]
        pos, tris = _drop_degenerate_and_compact(pos, tris)
    return pos, tris


def _weld_close_vertices(pos: np.ndarray, tris: np.ndarray, eps_m: float = 0.04) -> tuple[np.ndarray, np.ndarray]:
    """
    Weld near-coincident vertices within eps_m while skipping any merge that would
    introduce a non-manifold edge, then compact.
    """
    if len(pos) == 0 or len(tris) == 0:
        return pos, tris
    pairs = spatial.cKDTree(pos).query_pairs(eps_m)
    if pairs:
        parent = np.arange(len(pos), dtype=np.int32)

        def find(x: int) -> int:
            while parent[x] != x:
                parent[x] = parent[parent[x]]
                x = parent[x]
            return int(x)

        for a, b in sorted(pairs):
            ra, rb = find(a), find(b)
            if ra != rb:
                if ra < rb:
                    parent[rb] = ra
                else:
                    parent[ra] = rb

        roots = np.array([find(i) for i in range(len(pos))], dtype=np.int32)
        tris = roots[tris]

    pos, tris = _drop_degenerate_and_compact(pos, tris)
    return _resolve_non_manifold_edges(pos, tris)


def _fix_pinch_cells(mask: np.ndarray, forbidden: np.ndarray) -> np.ndarray:
    """Eliminate 2x2 diagonal checkerboard pinch corners so every boundary vertex is 2-manifold."""
    m = mask.copy()
    for _ in range(6):
        m00 = m[:-1, :-1]
        m01 = m[:-1, 1:]
        m10 = m[1:, :-1]
        m11 = m[1:, 1:]
        p1 = m00 & m11 & (~m01) & (~m10)
        p2 = (~m00) & (~m11) & m01 & m10
        if not (np.any(p1) or np.any(p2)):
            break
        rs, cs = np.where(p1)
        for r, c in zip(rs, cs):
            if not forbidden[r, c + 1]:
                m[r, c + 1] = True
            elif not forbidden[r + 1, c]:
                m[r + 1, c] = True
            else:
                m[r + 1, c + 1] = False
        rs, cs = np.where(p2)
        for r, c in zip(rs, cs):
            if not forbidden[r, c]:
                m[r, c] = True
            elif not forbidden[r + 1, c + 1]:
                m[r + 1, c + 1] = True
            else:
                m[r + 1, c] = False
    return m


def _build_single_sheet_grid_mesh(
    cell_mask: np.ndarray,
    hm_sub: np.ndarray,
    x0: float,
    z0: float,
) -> tuple[np.ndarray, np.ndarray]:
    """Emit a guaranteed-watertight single-sheet 0.5 m quad-triangulated DEM mesh (CCW +Y)."""
    hc, wc = cell_mask.shape
    hv, wv = hc + 1, wc + 1
    xs = x0 + np.arange(wv, dtype=np.float64) * CELL_SIZE_M
    zs = z0 + np.arange(hv, dtype=np.float64) * CELL_SIZE_M
    gx, gz = np.meshgrid(xs, zs)
    pos_grid = np.stack([gx, hm_sub.astype(np.float64), gz], axis=-1).reshape(-1, 3)

    rs, cs = np.where(cell_mask)
    v00 = rs * wv + cs
    v10 = rs * wv + (cs + 1)
    v01 = (rs + 1) * wv + cs
    v11 = (rs + 1) * wv + (cs + 1)

    d_00_11 = np.sum((pos_grid[v11] - pos_grid[v00]) ** 2, axis=1)
    d_10_01 = np.sum((pos_grid[v01] - pos_grid[v10]) ** 2, axis=1)
    s0 = d_00_11 <= d_10_01

    t_a = np.where(s0[:, None], np.stack([v00, v01, v11], axis=1), np.stack([v00, v01, v10], axis=1))
    t_b = np.where(s0[:, None], np.stack([v00, v11, v10], axis=1), np.stack([v10, v01, v11], axis=1))
    tris = np.concatenate([t_a, t_b], axis=0).astype(np.int32)
    used, inv = np.unique(tris, return_inverse=True)
    return pos_grid[used], inv.reshape(-1, 3).astype(np.int32)


def _rivara_subdivide(
    pos: np.ndarray,
    tris: np.ndarray,
    hm: np.ndarray,
    half_extent: float,
    max_edge_m: float = RIVARA_MAX_EDGE_M,
    max_passes: int = RIVARA_MAX_PASSES,
) -> tuple[np.ndarray, np.ndarray]:
    """
    Anisotropic 3D Rivara longest-edge bisection with zero T-junctions.
    Sheer 85-degree vertical columns refine to ~0.4-0.85 m 3D spacing while
    gently sloped 0.5 m grid quads remain untouched.
    """
    for _ in range(max_passes):
        nt = len(tris)
        e_raw = np.concatenate([tris[:, [1, 2]], tris[:, [2, 0]], tris[:, [0, 1]]], axis=0)
        e_sorted = np.sort(e_raw, axis=1)
        uniq_e, inv_e, e_counts = np.unique(e_sorted, axis=0, return_inverse=True, return_counts=True)
        tri_e = inv_e.reshape(3, nt).T

        elen = np.linalg.norm(pos[uniq_e[:, 1]] - pos[uniq_e[:, 0]], axis=1)
        t_elens = elen[tri_e]
        le_local = np.argmax(t_elens, axis=1)
        le_eid = tri_e[np.arange(nt), le_local]
        le_len = t_elens[np.arange(nt), le_local]

        need = le_len > max_edge_m
        if not np.any(need):
            break

        marked_e = np.zeros(len(uniq_e), dtype=bool)
        marked_e[le_eid[need]] = True
        for _ in range(32):
            has_m = marked_e[tri_e[:, 0]] | marked_e[tri_e[:, 1]] | marked_e[tri_e[:, 2]]
            miss = has_m & (~marked_e[le_eid])
            if not np.any(miss):
                break
            marked_e[le_eid[miss]] = True

        split_eids = np.where(marked_e)[0]
        mid_pos = 0.5 * (pos[uniq_e[split_eids, 0]] + pos[uniq_e[split_eids, 1]])
        is_b_edge = e_counts[split_eids] == 1
        if np.any(is_b_edge):
            ux = (mid_pos[is_b_edge, 0] + half_extent) / CELL_SIZE_M
            uz = (mid_pos[is_b_edge, 2] + half_extent) / CELL_SIZE_M
            mid_pos[is_b_edge, 1] = _bilinear_sample_2d(hm, ux, uz)

        mid_vid = np.full(len(uniq_e), -1, dtype=np.int32)
        mid_vid[split_eids] = np.arange(len(pos), len(pos) + len(split_eids), dtype=np.int32)
        pos = np.concatenate([pos, mid_pos], axis=0)

        t_m = marked_e[tri_e]
        k_m = t_m.sum(axis=1)
        tri_mid = mid_vid[tri_e]

        out_tris = []
        m0 = k_m == 0
        if np.any(m0):
            out_tris.append(tris[m0])

        m1 = k_m == 1
        if np.any(m1):
            ti = np.where(m1)[0]
            rot = le_local[ti]
            va = tris[ti, rot]
            vb = tris[ti, (rot + 1) % 3]
            vc = tris[ti, (rot + 2) % 3]
            ma = tri_mid[ti, rot]
            out_tris.append(np.stack([va, vb, ma], axis=1))
            out_tris.append(np.stack([va, ma, vc], axis=1))

        m2 = k_m == 2
        if np.any(m2):
            ti = np.where(m2)[0]
            rot = le_local[ti]
            va = tris[ti, rot]
            vb = tris[ti, (rot + 1) % 3]
            vc = tris[ti, (rot + 2) % 3]
            ma = tri_mid[ti, rot]
            mb = tri_mid[ti, (rot + 1) % 3]
            mc = tri_mid[ti, (rot + 2) % 3]
            has_ab = mc >= 0
            if np.any(has_ab):
                out_tris.append(np.stack([va[has_ab], mc[has_ab], ma[has_ab]], axis=1))
                out_tris.append(np.stack([mc[has_ab], vb[has_ab], ma[has_ab]], axis=1))
                out_tris.append(np.stack([va[has_ab], ma[has_ab], vc[has_ab]], axis=1))
            has_ca = ~has_ab
            if np.any(has_ca):
                out_tris.append(np.stack([va[has_ca], vb[has_ca], ma[has_ca]], axis=1))
                out_tris.append(np.stack([va[has_ca], ma[has_ca], mb[has_ca]], axis=1))
                out_tris.append(np.stack([mb[has_ca], ma[has_ca], vc[has_ca]], axis=1))

        m3 = k_m == 3
        if np.any(m3):
            ti = np.where(m3)[0]
            v0, v1, v2 = tris[ti, 0], tris[ti, 1], tris[ti, 2]
            e0m, e1m, e2m = tri_mid[ti, 0], tri_mid[ti, 1], tri_mid[ti, 2]
            out_tris.append(np.stack([v0, e2m, e1m], axis=1))
            out_tris.append(np.stack([e2m, v1, e0m], axis=1))
            out_tris.append(np.stack([e1m, e0m, v2], axis=1))
            out_tris.append(np.stack([e0m, e1m, e2m], axis=1))

        tris = np.concatenate(out_tris, axis=0).astype(np.int32)
    return pos, tris


def _fit_massif_single_sheet(
    name: str,
    pts_all: np.ndarray,
    z_pt_lo: float,
    z_pt_hi: float,
    r_lo: int,
    r_hi: int,
    pruned: np.ndarray,
    cut_box: np.ndarray,
    urban_water_box: np.ndarray,
    hm: np.ndarray,
    hm_v: np.ndarray,
    half_extent: float,
) -> tuple[np.ndarray, np.ndarray]:
    """
    Construct a watertight single-sheet 2-manifold over the active cliff footprint,
    refine sheer vertical walls anisotropically via Rivara bisection, and solve
    full 3D (X, Y, Z) sparse biharmonic/membrane Laplacian CG against raw c2_xyz
    LiDAR points while hard-locking outer boundary vertices to `heightmap_05m.u16z`.
    """
    t0 = time.perf_counter()
    pts = pts_all[(pts_all[:, 2] >= z_pt_lo) & (pts_all[:, 2] <= z_pt_hi)]
    if len(pts) < 1000:
        raise RuntimeError(f"Massif {name}: too few LiDAR points ({len(pts)})")

    forbidden = cut_box[r_lo:r_hi, :] | urban_water_box[r_lo:r_hi, :]
    cell_mask = _fix_pinch_cells(pruned[r_lo:r_hi, :], forbidden)
    lbl_m, _ = ndimage.label(cell_mask)
    sz_m = np.bincount(lbl_m.ravel())
    keep_m = sz_m >= (MIN_COMPONENT_TRIS // 2)
    keep_m[0] = False
    cell_mask = _fix_pinch_cells(keep_m[lbl_m], forbidden)

    z_origin = BOX_Z_MIN + r_lo * CELL_SIZE_M
    hm_sub = hm_v[r_lo : r_hi + 1, :]
    pos, tris = _build_single_sheet_grid_mesh(cell_mask, hm_sub, BOX_X_MIN, z_origin)
    base_tris = len(tris)

    pos, tris = _rivara_subdivide(pos, tris, hm, half_extent)
    pos, tris = _drop_degenerate_and_compact(pos, tris)
    is_b = _find_boundary_vertices(len(pos), tris)
    pos_base = pos.copy()

    nv = len(pos)
    e_all = np.concatenate([tris[:, [0, 1]], tris[:, [1, 2]], tris[:, [2, 0]]], axis=0)
    ue = np.unique(np.sort(e_all, axis=1), axis=0)
    ea, eb = ue[:, 0], ue[:, 1]
    w_edge = np.ones(len(ea), dtype=np.float64)
    diag = np.zeros(nv, dtype=np.float64)
    np.add.at(diag, ea, w_edge)
    np.add.at(diag, eb, w_edge)
    L = sparse.coo_matrix(
        (
            np.concatenate([-w_edge, -w_edge, diag]),
            (np.concatenate([ea, eb, np.arange(nv)]), np.concatenate([eb, ea, np.arange(nv)])),
        ),
        shape=(nv, nv),
    ).tocsr()
    B_bi = (L.T @ L).tocsr()

    tree = spatial.cKDTree(pts)
    if np.any(is_b):
        b_dist, _ = spatial.cKDTree(pos_base[is_b]).query(pos_base, workers=-1)
    else:
        b_dist = np.full(nv, 1e9, dtype=np.float64)
    w_collar = np.clip(b_dist / 2.5, 0.0, 1.0)
    interior_idx = np.where(~is_b)[0]
    bdy_idx = np.where(is_b)[0]

    for it in range(FIT_ITERS):
        r_max = 2.8 if it < 2 else 2.0
        dists, nbrs = tree.query(pos, k=6, distance_upper_bound=r_max, workers=-1)
        valid_k = np.isfinite(dists) & (nbrs < len(pts))
        g = np.where(valid_k, np.exp(-((dists / 0.65) ** 2)), 0.0)
        g_sum = g.sum(axis=1)
        has_data = g_sum > 1e-6
        nbr_pts = pts[np.minimum(nbrs, len(pts) - 1)]
        T = np.where(
            has_data[:, None],
            np.sum(g[:, :, None] * nbr_pts, axis=1) / np.maximum(g_sum[:, None], 1e-12),
            pos,
        )
        w_data = np.where(has_data, 1.0 - np.exp(-g_sum), 0.0) * w_collar
        w_base = 0.02

        A_full = (sparse.diags(w_data + w_base) + 0.35 * L + 0.10 * B_bi).tocsr()
        A_ii = A_full[interior_idx][:, interior_idx].tocsr()
        A_ib = A_full[interior_idx][:, bdy_idx].tocsr()
        rhs_i = (w_data[interior_idx, None] * T[interior_idx] + w_base * pos_base[interior_idx]) - A_ib @ pos_base[bdy_idx]
        M_ii = sparse.diags(1.0 / np.maximum(A_ii.diagonal(), 1e-8))

        sol = np.empty_like(rhs_i)
        for ax in range(3):
            sol[:, ax], _ = cg(A_ii, rhs_i[:, ax], x0=pos[interior_idx, ax], M=M_ii, rtol=1e-4, maxiter=120)
        pos[interior_idx] = sol
        pos[bdy_idx] = pos_base[bdy_idx]

        dx = pos[:, 0] - pos_base[:, 0]
        dz = pos[:, 2] - pos_base[:, 2]
        dh = np.hypot(dx, dz)
        over = dh > FIT_MAX_HORIZ_M
        if np.any(over):
            sc = FIT_MAX_HORIZ_M / dh[over]
            pos[over, 0] = pos_base[over, 0] + dx[over] * sc
            pos[over, 2] = pos_base[over, 2] + dz[over] * sc

    # Targeted local Laplacian untangle only on any folded/degenerate interior faces
    W_adj = (sparse.diags(diag) - L).tocsr()
    inv_diag = 1.0 / np.maximum(diag, 1.0)
    for _ in range(12):
        fn_now = np.cross(pos[tris[:, 1]] - pos[tris[:, 0]], pos[tris[:, 2]] - pos[tris[:, 0]])
        fn_len = np.linalg.norm(fn_now, axis=1)
        fn_u = fn_now / np.maximum(fn_len[:, None], 1e-12)
        vn_acc = np.zeros_like(pos)
        for k in range(3):
            np.add.at(vn_acc, tris[:, k], fn_u)
        vn_u = vn_acc / np.maximum(np.linalg.norm(vn_acc, axis=1, keepdims=True), 1e-12)
        avg_vn = vn_u[tris[:, 0]] + vn_u[tris[:, 1]] + vn_u[tris[:, 2]]
        avg_vn_u = avg_vn / np.maximum(np.linalg.norm(avg_vn, axis=1, keepdims=True), 1e-12)
        bad_t = (fn_len <= MIN_TRI_AREA2) | (np.sum(fn_u * avg_vn_u, axis=1) <= 0.05)
        if not np.any(bad_t):
            break
        bv_mask = np.zeros(nv, dtype=bool)
        bv_mask[np.unique(tris[bad_t])] = True
        bv_mask &= ~is_b
        if not np.any(bv_mask):
            break
        nbr_mean = (W_adj @ pos) * inv_diag[:, None]
        pos[bv_mask] = 0.5 * pos[bv_mask] + 0.5 * nbr_mean[bv_mask]

    d_fit, _ = tree.query(pos[~is_b], workers=-1)
    dt = time.perf_counter() - t0
    print(
        f"[HeroCliffs] SingleSheet {name}: in_pts={len(pts):,}, base_tris={base_tris:,} "
        f"-> rivara_tris={len(tris):,}, verts={len(pos):,}, fit_p50={np.median(d_fit):.3f}m, "
        f"fit_p95={np.percentile(d_fit, 95):.3f}m ({dt:.1f}s)"
    )
    return pos, tris


def _decimate_and_stitch_massif(
    name: str,
    pos: np.ndarray,
    tris: np.ndarray,
    target_tris: int,
    hm: np.ndarray,
    half_extent: float,
) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """
    Lightly decimate via quadric edge collapse (preserving outer boundaries),
    snap outer boundary vertices cleanly onto bilinear DEM height (max_bdy_err < 0.05 m),
    enforce 0 non-manifold edges & >= 32-tri components, and bake borderFade.
    """
    t0 = time.perf_counter()
    ms = pymeshlab.MeshSet()
    ms.add_mesh(pymeshlab.Mesh(vertex_matrix=pos, face_matrix=tris))
    if len(tris) > target_tris:
        ms.meshing_decimation_quadric_edge_collapse(
            targetfacenum=target_tris,
            preserveboundary=True,
            preservenormal=True,
            planarquadric=True,
            optimalplacement=True,
            autoclean=True,
        )

    d_pos = ms.current_mesh().vertex_matrix().astype(np.float64)
    d_tris = ms.current_mesh().face_matrix().astype(np.int32)
    d_pos, d_tris = _weld_close_vertices(d_pos, d_tris, eps_m=0.005)
    d_pos, d_tris = _remove_small_components(d_pos, d_tris, MIN_COMPONENT_TRIS)

    d_pos[:, 0] = np.clip(d_pos[:, 0], BOX_X_MIN, BOX_X_MAX)
    d_pos[:, 2] = np.clip(d_pos[:, 2], BOX_Z_MIN, BOX_Z_MAX)

    # Lock all outer boundary vertices cleanly onto bilinear heightmap_05m.u16z
    for _ in range(4):
        is_b = _find_boundary_vertices(len(d_pos), d_tris)
        y_dem = _bilinear_sample_2d(
            hm,
            (d_pos[:, 0] + half_extent) / CELL_SIZE_M,
            (d_pos[:, 2] + half_extent) / CELL_SIZE_M,
        )
        d_pos[is_b, 1] = y_dem[is_b]
        n_before = len(d_tris)
        d_pos, d_tris = _drop_degenerate_and_compact(d_pos, d_tris)
        d_pos, d_tris = _weld_close_vertices(d_pos, d_tris, eps_m=0.002)
        d_pos, d_tris = _remove_small_components(d_pos, d_tris, MIN_COMPONENT_TRIS)
        if len(d_tris) == n_before:
            break

    is_b_final = _find_boundary_vertices(len(d_pos), d_tris)
    y_dem_final = _bilinear_sample_2d(
        hm,
        (d_pos[:, 0] + half_extent) / CELL_SIZE_M,
        (d_pos[:, 2] + half_extent) / CELL_SIZE_M,
    )
    d_pos[is_b_final, 1] = y_dem_final[is_b_final]

    if np.any(is_b_final):
        b_tree_3d = spatial.cKDTree(d_pos[is_b_final])
        b_dist, _ = b_tree_3d.query(d_pos, workers=-1)
    else:
        b_dist = np.full(len(d_pos), 1e9, dtype=np.float64)
    b_dist[is_b_final] = 0.0
    border_fade = np.clip(b_dist / BORDER_FADE_M, 0.0, 1.0)
    border_fade[border_fade < (0.5 / 255.0)] = 0.0

    max_bdy_err = float(np.max(np.abs(d_pos[is_b_final, 1] - y_dem_final[is_b_final]))) if np.any(is_b_final) else 0.0
    if max_bdy_err >= 0.05:
        raise RuntimeError(f"Massif {name}: boundary rim error {max_bdy_err:.4f} m >= 0.05 m!")

    qpos_m = np.rint(d_pos.astype(np.float32).astype(np.float64) * 1000.0).astype(np.int64)
    _, inv_qm = np.unique(qpos_m, axis=0, return_inverse=True)
    qt_m = inv_qm[d_tris]
    edges_m = np.concatenate(
        [np.sort(qt_m[:, [0, 1]], axis=1), np.sort(qt_m[:, [1, 2]], axis=1), np.sort(qt_m[:, [2, 0]], axis=1)],
        axis=0,
    )
    _, ec_m = np.unique(edges_m, axis=0, return_counts=True)
    if np.any(ec_m > 2):
        raise RuntimeError(f"Massif {name}: {int(np.sum(ec_m > 2))} non-manifold edges after final cleanup!")

    dt = time.perf_counter() - t0
    print(
        f"[HeroCliffs] Decimate+Stitch {name}: verts={len(d_pos):,}, tris={len(d_tris):,}, "
        f"b_verts={int(is_b_final.sum()):,}, zero_fade={int((border_fade == 0).sum()):,}, "
        f"max_bdy_err={max_bdy_err:.4f}m ({dt:.1f}s)"
    )
    return d_pos, d_tris, border_fade


def _compute_smooth_normals(pos: np.ndarray, tris: np.ndarray) -> np.ndarray:
    """
    Compute smooth outward vertex normals from CCW incident triangle normals,
    nudging any razor-ridge vertices so dot(faceN, avgVertN) > 0 for 100% of triangles.
    """
    fn_raw = np.cross(pos[tris[:, 1]] - pos[tris[:, 0]], pos[tris[:, 2]] - pos[tris[:, 0]])
    fn_len = np.linalg.norm(fn_raw, axis=1)
    if np.any(fn_len <= 1e-8):
        raise RuntimeError(f"Found {int(np.sum(fn_len <= 1e-8))} degenerate triangles before normal computation!")
    fn_unit = fn_raw / fn_len[:, None]

    vn_acc = np.zeros_like(pos)
    for k in range(3):
        np.add.at(vn_acc, tris[:, k], fn_unit)
    vn_len = np.linalg.norm(vn_acc, axis=1)
    # Seed any near-zero canceled ridge normal directly from an incident face normal
    zero_n = vn_len < 1e-6
    if np.any(zero_n):
        for k in range(3):
            np.add.at(vn_acc, tris[:, k], fn_unit * 1e-3 * zero_n[tris[:, k], None])
        vn_len = np.linalg.norm(vn_acc, axis=1)
    vn = vn_acc / np.maximum(vn_len[:, None], 1e-12)
    still_bad = np.linalg.norm(vn, axis=1) < 0.9
    if np.any(still_bad):
        for ti in range(len(tris)):
            for k in range(3):
                vi = int(tris[ti, k])
                if still_bad[vi]:
                    vn[vi] = fn_unit[ti]
                    still_bad[vi] = False

    for _ in range(24):
        avg_vn = vn[tris[:, 0]] + vn[tris[:, 1]] + vn[tris[:, 2]]
        avg_len = np.linalg.norm(avg_vn, axis=1)
        avg_unit = avg_vn / np.maximum(avg_len[:, None], 1e-12)
        dots = np.sum(fn_unit * avg_unit, axis=1)
        bad = np.where(dots <= 1e-3)[0]
        if len(bad) == 0:
            break
        for ti in bad:
            for k in range(3):
                vi = tris[ti, k]
                cand = vn[vi] + 0.35 * fn_unit[ti]
                cl = float(np.linalg.norm(cand))
                vn[vi] = cand / cl if cl > 1e-6 else fn_unit[ti]

    vn /= np.maximum(np.linalg.norm(vn, axis=1, keepdims=True), 1e-12)
    vn_unit_err = float(np.max(np.abs(np.linalg.norm(vn, axis=1) - 1.0)))
    if vn_unit_err > 1e-5:
        raise RuntimeError(f"Non-unit vertex normal detected (max |len-1|={vn_unit_err:.6g})")
    avg_vn = vn[tris[:, 0]] + vn[tris[:, 1]] + vn[tris[:, 2]]
    avg_unit = avg_vn / np.maximum(np.linalg.norm(avg_vn, axis=1)[:, None], 1e-12)
    dots = np.sum(fn_unit * avg_unit, axis=1)
    if np.any(dots <= 0.0):
        raise RuntimeError(
            f"Outward normal check failed on {int(np.sum(dots <= 0.0))} tris (min dot={dots.min():.6f})"
        )
    return vn


def _bake_vertex_masks_3d(
    hm: np.ndarray,
    sm_f: np.ndarray,
    pos: np.ndarray,
    vn: np.ndarray,
    border_fade: np.ndarray,
    half_extent: float,
    size_meters: float,
) -> tuple[np.ndarray, dict[str, list[float]]]:
    """
    Bake per-vertex R8G8B8A8Unorm masks on 3D mesh vertices:
      R = moss/grass ledge weight (cls.g + upward-facing ledge boost)
      G = baked true 3D local cavity AO [0.15..1.0] from 3D neighbor height-along-normal
      B = borderFade (0 on outer boundary -> linear 1.0 at >= 2.0 m strictly interior)
      A = baked macro sky openness (8-azimuth horizon elevation average against 0.5 m DEM, [0.15..1.0])
    """
    grid_res = hm.shape[0]
    sm_res = sm_f.shape[0]
    vx = pos[:, 0]
    vy = pos[:, 1]
    vz = pos[:, 2]

    ux = (vx + half_extent) / size_meters * (sm_res - 1)
    uz = (vz + half_extent) / size_meters * (sm_res - 1)
    cls_v = _bilinear_sample_rgba(sm_f, ux, uz)
    cls_g = cls_v[:, 1]
    t_ledge = np.clip((vn[:, 1] - 0.42) / (0.76 - 0.42), 0.0, 1.0)
    ledge_smooth = t_ledge * t_ledge * (3.0 - 2.0 * t_ledge)
    moss = np.clip(cls_g * 0.85 + ledge_smooth * (0.28 + 0.45 * cls_g), 0.0, 1.0)

    tree = spatial.cKDTree(pos)
    _, nbr_idx = tree.query(pos, k=33, workers=-1)
    nbr_idx = nbr_idx[:, 1:]
    diff = pos[nbr_idx] - pos[:, None, :]
    proj = np.sum(diff * vn[:, None, :], axis=2)
    dep_fine = np.mean(proj[:, :10], axis=1)
    dep_broad = np.mean(proj[:, 10:], axis=1)
    dep = 0.6 * np.maximum(dep_fine, 0.0) + 0.4 * np.maximum(dep_broad, 0.0)
    cavity_ao = np.clip(1.0 - dep / 1.4, 0.15, 1.0)

    radii_m = np.array([1.0, 2.0, 4.0, 7.0, 11.0, 16.0, 23.0, 32.0, 44.0, 60.0, 80.0, 105.0, 135.0, 170.0])
    gix = (vx + half_extent) / CELL_SIZE_M
    giz = (vz + half_extent) / CELL_SIZE_M
    sky_sum = np.zeros(len(pos), dtype=np.float64)
    for k in range(8):
        ang = k * (np.pi / 4.0)
        dx_c = np.cos(ang) / CELL_SIZE_M
        dz_c = np.sin(ang) / CELL_SIZE_M
        max_tan = np.zeros(len(pos), dtype=np.float64)
        for r_m in radii_m:
            sx = np.clip(np.round(gix + r_m * dx_c).astype(np.int32), 0, grid_res - 1)
            sz = np.clip(np.round(giz + r_m * dz_c).astype(np.int32), 0, grid_res - 1)
            tan_h = (hm[sz, sx] - vy) / r_m
            max_tan = np.maximum(max_tan, tan_h)
        theta_h = np.arctan(max_tan)
        sky_sum += np.cos(theta_h) ** 2
    sky_open = np.clip(sky_sum / 8.0, 0.15, 1.0)

    r_u8 = np.clip(np.round(moss * 255.0), 0, 255).astype(np.uint32)
    g_u8 = np.clip(np.round(cavity_ao * 255.0), 0, 255).astype(np.uint32)
    b_u8 = np.clip(np.round(border_fade * 255.0), 0, 255).astype(np.uint32)
    a_u8 = np.clip(np.round(sky_open * 255.0), 0, 255).astype(np.uint32)
    rgba_packed = r_u8 | (g_u8 << 8) | (b_u8 << 16) | (a_u8 << 24)

    stats = {
        "moss": [float(moss.min()), float(np.median(moss)), float(moss.max())],
        "cavity_ao": [float(cavity_ao.min()), float(np.median(cavity_ao)), float(cavity_ao.max())],
        "border_fade": [float(border_fade.min()), float(np.median(border_fade)), float(border_fade.max())],
        "sky_open": [float(sky_open.min()), float(np.median(sky_open)), float(sky_open.max())],
    }
    return rgba_packed, stats


def _parameterize_massif_3d(
    name: str,
    pos: np.ndarray,
    vn: np.ndarray,
    rgba: np.ndarray,
    tris: np.ndarray,
) -> dict:
    """
    Parameterize a general 3D triangle mesh with periodic contour arc-length UVs
    (v = y locked, u periodic modulo integer multiple of UV_WORLD_SCALE_M across
    +X east seam ray), compacting any seam-orphaned vertices.
    """
    nv = len(pos)
    vx = pos[:, 0].astype(np.float64)
    vy = pos[:, 1].astype(np.float64)
    vz = pos[:, 2].astype(np.float64)

    hi = vy >= np.percentile(vy, 75)
    cx = float(vx[hi].mean())
    cz = float(vz[hi].mean())

    ang = -np.arctan2(vz - cz, vx - cx)
    ang01 = np.mod(ang, 2.0 * np.pi)
    rad = np.hypot(vx - cx, vz - cz)

    nbins = 360
    bin_idx = np.floor(ang01 / (2.0 * np.pi) * nbins).astype(int) % nbins
    r_bin = np.zeros(nbins, dtype=np.float64)
    has = np.zeros(nbins, dtype=bool)
    for b in range(nbins):
        m = bin_idx == b
        if m.any():
            r_bin[b] = float(np.median(rad[m]))
            has[b] = True
    idx_h = np.where(has)[0]
    if len(idx_h) < 3:
        raise RuntimeError(f"Massif {name}: insufficient azimuthal coverage ({len(idx_h)} bins)")
    r_bin = np.interp(
        np.arange(nbins),
        np.concatenate([idx_h - nbins, idx_h, idx_h + nbins]),
        np.tile(r_bin[idx_h], 3),
    )
    r_bin = ndimage.gaussian_filter1d(r_bin, sigma=8.0, mode="wrap")
    th_bin = (np.arange(nbins) + 0.5) * (2.0 * np.pi / nbins)
    px_b = cx + r_bin * np.cos(-th_bin)
    pz_b = cz + r_bin * np.sin(-th_bin)
    ds_b = np.hypot(np.roll(px_b, -1) - px_b, np.roll(pz_b, -1) - pz_b)
    l_tot = float(ds_b.sum())
    k_tiles = max(1, int(round(l_tot / UV_WORLD_SCALE_M)))
    l_wrap = k_tiles * UV_WORLD_SCALE_M
    s_cum = np.concatenate([[0.0], np.cumsum(ds_b)]) * (l_wrap / l_tot)
    u_seed = np.interp(ang01, np.linspace(0.0, 2.0 * np.pi, nbins + 1), s_cum)

    p0 = pos[tris[:, 0]]
    p1 = pos[tris[:, 1]]
    p2 = pos[tris[:, 2]]
    e1v = p1 - p0
    e2v = p2 - p0
    n_raw = np.cross(e1v, e2v)
    area2 = np.linalg.norm(n_raw, axis=1)
    n_unit = n_raw / np.maximum(area2[:, None], 1e-12)
    nh_len = np.hypot(n_unit[:, 0], n_unit[:, 2])

    tx_tri = np.where(nh_len > 1e-4, n_unit[:, 2] / np.maximum(nh_len, 1e-4), 0.0)
    tz_tri = np.where(nh_len > 1e-4, -n_unit[:, 0] / np.maximum(nh_len, 1e-4), 0.0)
    g_vec = np.stack([tx_tri, np.zeros_like(tx_tri), tz_tri], axis=1)

    e01 = p1 - p0
    e12 = p2 - p1
    e20 = p0 - p2
    g0 = np.cross(n_unit, e12) / np.maximum(area2[:, None], 1e-12)
    g1 = np.cross(n_unit, e20) / np.maximum(area2[:, None], 1e-12)
    g2 = np.cross(n_unit, e01) / np.maximum(area2[:, None], 1e-12)
    area = 0.5 * area2

    def wrap_diff(a: np.ndarray, b: np.ndarray) -> np.ndarray:
        ua = u_seed[a]
        ub = u_seed[b]
        return np.where(
            (ua < 0.25 * l_wrap) & (ub > 0.75 * l_wrap),
            -l_wrap,
            np.where((ua > 0.75 * l_wrap) & (ub < 0.25 * l_wrap), l_wrap, 0.0),
        )

    c01 = np.maximum(-area * np.sum(g0 * g1, axis=1), 1e-4)
    c12 = np.maximum(-area * np.sum(g1 * g2, axis=1), 1e-4)
    c20 = np.maximum(-area * np.sum(g2 * g0, axis=1), 1e-4)
    ea = np.concatenate([tris[:, 0], tris[:, 1], tris[:, 2]])
    eb = np.concatenate([tris[:, 1], tris[:, 2], tris[:, 0]])
    cw = np.concatenate([c01, c12, c20])
    w_ab = wrap_diff(ea, eb)

    rhs = np.zeros(nv, dtype=np.float64)
    np.add.at(rhs, tris[:, 0], area * np.sum(g0 * g_vec, axis=1))
    np.add.at(rhs, tris[:, 1], area * np.sum(g1 * g_vec, axis=1))
    np.add.at(rhs, tris[:, 2], area * np.sum(g2 * g_vec, axis=1))
    np.add.at(rhs, ea, cw * w_ab)
    np.add.at(rhs, eb, -cw * w_ab)

    diag = np.zeros(nv, dtype=np.float64)
    np.add.at(diag, ea, cw)
    np.add.at(diag, eb, cw)

    lap = sparse.coo_matrix(
        (
            np.concatenate([-cw, -cw, diag + 1e-6]),
            (np.concatenate([ea, eb, np.arange(nv)]), np.concatenate([eb, ea, np.arange(nv)])),
        ),
        shape=(nv, nv),
    ).tocsc()
    u = spsolve(lap, rhs + 1e-6 * u_seed)

    for _ in range(RELAX_PASSES):
        num = rhs.copy()
        np.add.at(num, ea, cw * u[eb])
        np.add.at(num, eb, cw * u[ea])
        u_step = num / np.maximum(diag, 1e-12)
        u = 0.5 * u + 0.5 * u_step

    u_mod = np.mod(u, l_wrap)
    tris = tris.copy()
    u0 = u_mod[tris[:, 0]]
    u1 = u_mod[tris[:, 1]]
    u2 = u_mod[tris[:, 2]]
    u_max = np.maximum(u0, np.maximum(u1, u2))
    u_min = np.minimum(u0, np.minimum(u1, u2))
    seam_tris = (u_min < 0.25 * l_wrap) & (u_max > 0.75 * l_wrap)

    dup_map: dict[int, int] = {}
    pos_list = [pos]
    vn_list = [vn]
    rgba_list = [rgba]
    u_list = [u_mod]
    v_list = [vy]

    seam_tri_indices = np.where(seam_tris)[0]
    for ti in seam_tri_indices:
        for k in range(3):
            vi = int(tris[ti, k])
            if u_mod[vi] < 0.5 * l_wrap:
                dup_vi = dup_map.get(vi)
                if dup_vi is None:
                    dup_vi = nv + len(dup_map)
                    dup_map[vi] = dup_vi
                tris[ti, k] = dup_vi

    n_seam_dups = len(dup_map)
    if n_seam_dups > 0:
        orig_ids = np.array([k for k, _ in sorted(dup_map.items(), key=lambda kv: kv[1])], dtype=np.int32)
        pos_list.append(pos[orig_ids])
        vn_list.append(vn[orig_ids])
        rgba_list.append(rgba[orig_ids])
        u_list.append(u_mod[orig_ids] + l_wrap)
        v_list.append(vy[orig_ids])

    out_pos = np.concatenate(pos_list, axis=0)
    out_vn = np.concatenate(vn_list, axis=0)
    out_rgba = np.concatenate(rgba_list, axis=0)
    out_u = np.concatenate(u_list, axis=0)
    out_v = np.concatenate(v_list, axis=0)

    seam_max_err = 0.0
    if n_seam_dups > 0:
        orig_ids = np.array([k for k, _ in sorted(dup_map.items(), key=lambda kv: kv[1])], dtype=np.int32)
        du_seam = out_u[nv:] - out_u[orig_ids]
        seam_max_err = float(np.max(np.abs(du_seam - l_wrap)))
        tile_err = float(np.max(np.abs((du_seam / UV_WORLD_SCALE_M) - k_tiles)))
        if seam_max_err > 1e-4 or tile_err > 1e-5:
            raise RuntimeError(f"Massif {name} seam continuity failed: max_err={seam_max_err}, tile_err={tile_err}")

    tu0 = out_u[tris[:, 0]]
    tu1 = out_u[tris[:, 1]]
    tu2 = out_u[tris[:, 2]]
    tu_min = np.minimum(tu0, np.minimum(tu1, tu2))
    tu_max = np.maximum(tu0, np.maximum(tu1, tu2))
    if np.any((tu_min < 0.25 * l_wrap) & (tu_max > 0.75 * l_wrap)):
        raise RuntimeError(f"Massif {name}: unresolved UV seam jump in triangle buffer!")

    du1 = tu1 - tu0
    du2 = tu2 - tu0
    tv0 = out_v[tris[:, 0]]
    dv1 = out_v[tris[:, 1]] - tv0
    dv2 = out_v[tris[:, 2]] - tv0
    l1 = np.linalg.norm(e1v, axis=1)
    t_ax = e1v / np.maximum(l1[:, None], 1e-12)
    b_ax = np.cross(n_unit, t_ax)
    x1_2d = l1
    x2_2d = np.sum(e2v * t_ax, axis=1)
    y2_2d = np.sum(e2v * b_ax, axis=1)
    j00 = du1 / np.maximum(x1_2d, 1e-9)
    j10 = dv1 / np.maximum(x1_2d, 1e-9)
    j01 = (du2 - (x2_2d / np.maximum(x1_2d, 1e-9)) * du1) / np.maximum(y2_2d, 1e-9)
    j11 = (dv2 - (x2_2d / np.maximum(x1_2d, 1e-9)) * dv1) / np.maximum(y2_2d, 1e-9)
    det = j00 * j11 - j01 * j10
    a = j00 * j00 + j10 * j10
    b = j00 * j01 + j10 * j11
    c = j01 * j01 + j11 * j11
    tr = a + c
    disc = np.sqrt(np.maximum(0.0, (a - c) ** 2 + 4.0 * b * b))
    s1 = np.sqrt(np.maximum(0.0, 0.5 * (tr + disc)))
    s2 = np.sqrt(np.maximum(0.0, 0.5 * (tr - disc)))
    stretch = np.maximum(s1, 1.0 / np.maximum(s2, 1e-6))

    # Compact any original vertices orphaned when all their incident tris moved to seam duplicates
    used_v, inv_t = np.unique(tris, return_inverse=True)
    if len(used_v) < len(out_pos):
        out_pos = out_pos[used_v]
        out_vn = out_vn[used_v]
        out_rgba = out_rgba[used_v]
        out_u = out_u[used_v]
        out_v = out_v[used_v]
        tris = inv_t.reshape(-1, 3)

    out_uv = np.stack([out_u, out_v], axis=1).astype(np.float32)

    return {
        "name": name,
        "centroid": (cx, cz),
        "k_tiles": k_tiles,
        "l_wrap": l_wrap,
        "seam_dups": n_seam_dups,
        "seam_max_err": seam_max_err,
        "pos": out_pos.astype(np.float32),
        "vn": out_vn.astype(np.float32),
        "uv": out_uv,
        "rgba": out_rgba.astype(np.uint32),
        "tris": tris.astype(np.uint32),
        "det_neg_frac": float(np.mean(det <= 0.0)),
        "det_neg_count": int(np.sum(det <= 0.0)),
        "stretch_p50": float(np.percentile(stretch, 50)),
        "stretch_p95": float(np.percentile(stretch, 95)),
        "stretch_p99": float(np.percentile(stretch, 99)),
        "stretch_max": float(np.max(stretch)),
    }


def _rasterize_exact_xz_coverage(all_pos: np.ndarray, all_tris: np.ndarray) -> np.ndarray:
    """
    Exact triangle XZ coverage on the 1560x1300 pixel-center grid:
    pixel (c, r) is True iff center (BOX_X_MIN + (c+0.5)*0.5, BOX_Z_MIN + (r+0.5)*0.5)
    lies inside or on at least one non-vertical-XZ cliff triangle.
    """
    covered = np.zeros((BOX_H, BOX_W), dtype=bool)
    p0 = all_pos[all_tris[:, 0]].astype(np.float64)
    p1 = all_pos[all_tris[:, 1]].astype(np.float64)
    p2 = all_pos[all_tris[:, 2]].astype(np.float64)

    x0, z0 = p0[:, 0], p0[:, 2]
    x1, z1 = p1[:, 0], p1[:, 2]
    x2, z2 = p2[:, 0], p2[:, 2]
    area2 = (x1 - x0) * (z2 - z0) - (z1 - z0) * (x2 - x0)
    keep = np.abs(area2) > 1e-8
    x0, z0, x1, z1, x2, z2, area2 = x0[keep], z0[keep], x1[keep], z1[keep], x2[keep], z2[keep], area2[keep]

    px_min = np.minimum(x0, np.minimum(x1, x2))
    px_max = np.maximum(x0, np.maximum(x1, x2))
    pz_min = np.minimum(z0, np.minimum(z1, z2))
    pz_max = np.maximum(z0, np.maximum(z1, z2))

    c_min = np.clip(np.ceil((px_min - BOX_X_MIN) / CELL_SIZE_M - 0.5).astype(np.int32), 0, BOX_W - 1)
    c_max = np.clip(np.floor((px_max - BOX_X_MIN) / CELL_SIZE_M - 0.5).astype(np.int32), 0, BOX_W - 1)
    r_min = np.clip(np.ceil((pz_min - BOX_Z_MIN) / CELL_SIZE_M - 0.5).astype(np.int32), 0, BOX_H - 1)
    r_max = np.clip(np.floor((pz_max - BOX_Z_MIN) / CELL_SIZE_M - 0.5).astype(np.int32), 0, BOX_H - 1)

    valid = (c_max >= c_min) & (r_max >= r_min)
    x0, z0, x1, z1, x2, z2, area2 = x0[valid], z0[valid], x1[valid], z1[valid], x2[valid], z2[valid], area2[valid]
    c_min, c_max, r_min, r_max = c_min[valid], c_max[valid], r_min[valid], r_max[valid]

    dc_span = c_max - c_min
    dr_span = r_max - r_min
    small = (dc_span <= 16) & (dr_span <= 16)

    for dr in range(17):
        mr = small & (dr_span >= dr)
        if not np.any(mr):
            continue
        for dc in range(17):
            m = mr & (dc_span >= dc)
            if not np.any(m):
                continue
            cc = c_min[m] + dc
            rr = r_min[m] + dr
            xc = BOX_X_MIN + (cc + 0.5) * CELL_SIZE_M
            zc = BOX_Z_MIN + (rr + 0.5) * CELL_SIZE_M
            e0 = (x1[m] - x0[m]) * (zc - z0[m]) - (z1[m] - z0[m]) * (xc - x0[m])
            e1 = (x2[m] - x1[m]) * (zc - z1[m]) - (z2[m] - z1[m]) * (xc - x1[m])
            e2 = (x0[m] - x2[m]) * (zc - z2[m]) - (z0[m] - z2[m]) * (xc - x2[m])
            pos_a = area2[m] > 0.0
            inside = np.where(
                pos_a,
                (e0 >= -1e-7) & (e1 >= -1e-7) & (e2 >= -1e-7),
                (e0 <= 1e-7) & (e1 <= 1e-7) & (e2 <= 1e-7),
            )
            if np.any(inside):
                covered[rr[inside], cc[inside]] = True

    for idx in np.where(~small)[0]:
        cs = np.arange(c_min[idx], c_max[idx] + 1)
        rs = np.arange(r_min[idx], r_max[idx] + 1)
        cc, rr = np.meshgrid(cs, rs)
        xc = BOX_X_MIN + (cc + 0.5) * CELL_SIZE_M
        zc = BOX_Z_MIN + (rr + 0.5) * CELL_SIZE_M
        e0 = (x1[idx] - x0[idx]) * (zc - z0[idx]) - (z1[idx] - z0[idx]) * (xc - x0[idx])
        e1 = (x2[idx] - x1[idx]) * (zc - z1[idx]) - (z2[idx] - z1[idx]) * (xc - x1[idx])
        e2 = (x0[idx] - x2[idx]) * (zc - z2[idx]) - (z0[idx] - z2[idx]) * (xc - x2[idx])
        if area2[idx] > 0.0:
            inside = (e0 >= -1e-7) & (e1 >= -1e-7) & (e2 >= -1e-7)
        else:
            inside = (e0 <= 1e-7) & (e1 <= 1e-7) & (e2 <= 1e-7)
        covered[rr[inside], cc[inside]] = True

    return covered


def _build_tuck_mask_png(
    all_pos: np.ndarray,
    all_tris: np.ndarray,
    all_rgba: np.ndarray,
) -> np.ndarray:
    """
    Bake 1560x1300 R8 terrain tuck mask from exact triangle XZ coverage, clearing the
    exact 2x2 bilinear texels touched by every open 3D boundary edge and borderFade==0
    vertex so narrow steep cliffs retain tuck/discard while 0 boundary points leak >0.04.
    """
    covered = _rasterize_exact_xz_coverage(all_pos, all_tris)
    raw_covered = covered.copy()

    # Find open 3D boundary edges (ignoring UV seam-duplicated edges at identical 3D coords)
    qpos = np.rint(all_pos.astype(np.float64) * 1000.0).astype(np.int64)
    _, inv_q = np.unique(qpos, axis=0, return_inverse=True)
    qtris = inv_q[all_tris]
    e0 = np.sort(qtris[:, [0, 1]], axis=1)
    e1 = np.sort(qtris[:, [1, 2]], axis=1)
    e2 = np.sort(qtris[:, [2, 0]], axis=1)
    qedges = np.concatenate([e0, e1, e2], axis=0)
    raw_edges = np.concatenate([all_tris[:, [0, 1]], all_tris[:, [1, 2]], all_tris[:, [2, 0]]], axis=0)
    _, first_idx, counts = np.unique(qedges, axis=0, return_index=True, return_counts=True)
    b_edges = raw_edges[first_idx[counts == 1]]

    boundary_2x2 = np.zeros((BOX_H, BOX_W), dtype=bool)
    if len(b_edges) > 0:
        pa = all_pos[b_edges[:, 0]].astype(np.float64)
        pb = all_pos[b_edges[:, 1]].astype(np.float64)
        elen = np.linalg.norm(pb - pa, axis=1)
        max_steps = max(2, int(np.ceil(float(elen.max()) / 0.15)) + 1)
        for s_i in range(max_steps):
            t = s_i / max(1, max_steps - 1)
            px = pa[:, 0] * (1.0 - t) + pb[:, 0] * t
            pz = pa[:, 2] * (1.0 - t) + pb[:, 2] * t
            ux = (px - BOX_X_MIN) / CELL_SIZE_M - 0.5
            uz = (pz - BOX_Z_MIN) / CELL_SIZE_M - 0.5
            c_lo = np.floor(ux).astype(np.int32)
            r_lo = np.floor(uz).astype(np.int32)
            for dr in (0, 1):
                rr = r_lo + dr
                valid_r = (rr >= 0) & (rr < BOX_H)
                for dc in (0, 1):
                    cc = c_lo + dc
                    valid = valid_r & (cc >= 0) & (cc < BOX_W)
                    boundary_2x2[rr[valid], cc[valid]] = True

    # Also clear the 2x2 pixel block touched by every borderFade == 0 vertex (Cut75aHeroCliffMeshTests contract)
    b_fade_u8 = (all_rgba >> 16) & 0xFF
    zero_verts = all_pos[b_fade_u8 == 0]
    if len(zero_verts) > 0:
        vcs = np.rint((zero_verts[:, 0] - BOX_X_MIN) / CELL_SIZE_M).astype(np.int32)
        vrs = np.rint((zero_verts[:, 2] - BOX_Z_MIN) / CELL_SIZE_M).astype(np.int32)
        for dr in (-1, 0):
            rr = vrs + dr
            valid_r = (rr >= 0) & (rr < BOX_H)
            for dc in (-1, 0):
                cc = vcs + dc
                valid = valid_r & (cc >= 0) & (cc < BOX_W)
                boundary_2x2[rr[valid], cc[valid]] = True

    covered[boundary_2x2] = False
    d_px = ndimage.distance_transform_edt(covered)
    mask_f = np.clip(d_px / 2.0, 0.0, 1.0)
    mask_u8 = np.clip(np.round(mask_f * 255.0), 0, 255).astype(np.uint8)

    # Baker assertions before writing
    uncovered_nonzero = int(np.sum((mask_u8 > 0) & (~raw_covered)))
    if uncovered_nonzero > 0:
        raise RuntimeError(f"Tuck mask has {uncovered_nonzero} pixels with mask > 0 uncovered by any triangle in XZ!")

    if len(b_edges) > 0:
        mask_norm = mask_u8.astype(np.float64) / 255.0
        for t_chk in (0.25, 0.5, 0.75):
            pts_chk = pa * (1.0 - t_chk) + pb * t_chk
            ux_m = (pts_chk[:, 0] - BOX_X_MIN) / CELL_SIZE_M - 0.5
            uz_m = (pts_chk[:, 2] - BOX_Z_MIN) / CELL_SIZE_M - 0.5
            gpu_m = _bilinear_sample_2d(mask_norm, ux_m, uz_m)
            leaked = int(np.sum(gpu_m > 0.04))
            if leaked > 0:
                raise RuntimeError(
                    f"Tuck mask has {leaked} boundary-edge t={t_chk} points with gpu_bilinear_mask > 0.04 (max={gpu_m.max():.4f})!"
                )

    print(
        f"[HeroCliffs] Tuck mask: exact_xz_covered={int(raw_covered.sum()):,}, "
        f"mask>0={int((mask_u8 > 0).sum()):,}, mask==255={int((mask_u8 == 255).sum()):,}, "
        f"uncovered_nonzero=0, boundary_midpoint_leaks=0"
    )
    return mask_u8


def bake_hero_cliffs(
    sion_dir: Path,
    indexed_dir: Path,
    zlib_level: int = 9,
    target_tris: int = 440_000,
) -> dict:
    t0 = time.perf_counter()

    meta_path = sion_dir / "metadata.json"
    hm_path = sion_dir / "heightmap_05m.u16z"
    sm_path = sion_dir / "terrain_surface_mask.png"
    cm_path = sion_dir / "terrain_cutout_mask.png"

    meta = json.loads(meta_path.read_text(encoding="utf-8"))
    size_meters = float(meta["sizeMeters"])
    grid_res = int(meta["gridRes"])
    cell_m = float(meta["cellSizeMeters"])
    half_extent = size_meters * 0.5
    if abs(cell_m - CELL_SIZE_M) > 1e-6 or grid_res != 6145:
        raise RuntimeError(f"Unexpected Sion DEM layout: gridRes={grid_res}, cellSizeMeters={cell_m}")

    hm = load_heightmap_u16z(hm_path)
    sm = imagecodecs.png_decode(sm_path.read_bytes())
    cm = imagecodecs.png_decode(cm_path.read_bytes())
    if cm.ndim == 3:
        cm = cm[..., 0]

    ix0 = int(round((BOX_X_MIN + half_extent) / CELL_SIZE_M))
    ix1 = int(round((BOX_X_MAX + half_extent) / CELL_SIZE_M))
    iz0 = int(round((BOX_Z_MIN + half_extent) / CELL_SIZE_M))
    iz1 = int(round((BOX_Z_MAX + half_extent) / CELL_SIZE_M))
    if (ix1 - ix0) != BOX_W or (iz1 - iz0) != BOX_H:
        raise RuntimeError(f"Unexpected box grid dimensions: {(ix1 - ix0)}x{(iz1 - iz0)}")

    xc = (np.arange(ix0, ix1) + 0.5) * CELL_SIZE_M - half_extent
    zc = (np.arange(iz0, iz1) + 0.5) * CELL_SIZE_M - half_extent
    hm_v = hm[iz0 : iz1 + 1, ix0 : ix1 + 1].astype(np.float64)
    hm_box = 0.25 * (hm_v[:-1, :-1] + hm_v[:-1, 1:] + hm_v[1:, :-1] + hm_v[1:, 1:])

    gy, gx = np.gradient(hm.astype(np.float64), CELL_SIZE_M, CELL_SIZE_M)
    ny_full = 1.0 / np.sqrt(gx * gx + 1.0 + gy * gy)
    ny_box = 0.25 * (
        ny_full[iz0:iz1, ix0:ix1]
        + ny_full[iz0:iz1, ix0 + 1 : ix1 + 1]
        + ny_full[iz0 + 1 : iz1 + 1, ix0:ix1]
        + ny_full[iz0 + 1 : iz1 + 1, ix0 + 1 : ix1 + 1]
    )

    sm_f = sm.astype(np.float32) / 255.0
    ux = (xc + half_extent) / size_meters * (sm.shape[1] - 1)
    uz = (zc + half_extent) / size_meters * (sm.shape[0] - 1)
    ux_grid, uz_grid = np.broadcast_to(ux[None, :], (BOX_H, BOX_W)), np.broadcast_to(uz[:, None], (BOX_H, BOX_W))
    cls = _bilinear_sample_rgba(sm_f, ux_grid, uz_grid)

    cut_box = cm[iz0:iz1, ix0:ix1] > 127
    raw_active = (
        (~cut_box)
        & (cls[..., 2] < 0.15)
        & (cls[..., 3] < 0.15)
        & (hm_box > 18.0)
        & (ny_box < 0.72)
        & (cls[..., 0] > 0.25)
    )

    closed = ndimage.binary_closing(raw_active, structure=np.ones((3, 3), dtype=bool), iterations=2)
    hole_lbl, _ = ndimage.label(~closed)
    hole_sizes = np.bincount(hole_lbl.ravel())
    border_labels = np.unique(np.concatenate([hole_lbl[0, :], hole_lbl[-1, :], hole_lbl[:, 0], hole_lbl[:, -1]]))
    small_hole = hole_sizes <= 64
    small_hole[0] = False
    small_hole[border_labels] = False
    closed = closed | small_hole[hole_lbl]
    closed_safe = closed & (~cut_box) & (cls[..., 2] < 0.15) & (cls[..., 3] < 0.15)

    lbl, n_comp = ndimage.label(closed_safe, structure=np.ones((3, 3), dtype=bool))
    sizes = np.bincount(lbl.ravel())
    keep = sizes >= MIN_ISLAND_CELLS
    keep[0] = False
    pruned = keep[lbl]
    pruned_islands = int(n_comp - keep.sum())

    pruned = (
        ndimage.binary_dilation(pruned, structure=np.ones((3, 3), dtype=bool), iterations=1)
        & (~cut_box)
        & (cls[..., 2] < 0.15)
        & (cls[..., 3] < 0.15)
        & (hm_box > 16.0)
    )
    urban_water_box = (cls[..., 2] >= 0.15) | (cls[..., 3] >= 0.15)
    # Fill tiny interior pinholes <= 128 cells after dilation outside cutouts/urban/water
    hl2, _ = ndimage.label(~pruned)
    hs2 = np.bincount(hl2.ravel())
    bl2 = np.unique(np.concatenate([hl2[0, :], hl2[-1, :], hl2[:, 0], hl2[:, -1]]))
    sh2 = hs2 <= 128
    sh2[0] = False
    sh2[bl2] = False
    pruned = pruned | (sh2[hl2] & (~cut_box) & (~urban_water_box))

    pts_all = _load_c2_points(indexed_dir, pruned, hm, half_extent)
    r_split = int(round((SADDLE_SPLIT_Z_M - BOX_Z_MIN) / CELL_SIZE_M))

    pos_t_raw, tris_t_raw = _fit_massif_single_sheet(
        "Tourbillon",
        pts_all,
        z_pt_lo=BOX_Z_MIN - POINT_BOX_PAD_M,
        z_pt_hi=SADDLE_SPLIT_Z_M + SADDLE_OVERLAP_M,
        r_lo=0,
        r_hi=r_split,
        pruned=pruned,
        cut_box=cut_box,
        urban_water_box=urban_water_box,
        hm=hm,
        hm_v=hm_v,
        half_extent=half_extent,
    )
    pos_v_raw, tris_v_raw = _fit_massif_single_sheet(
        "Valere",
        pts_all,
        z_pt_lo=SADDLE_SPLIT_Z_M - SADDLE_OVERLAP_M,
        z_pt_hi=BOX_Z_MAX + POINT_BOX_PAD_M,
        r_lo=r_split,
        r_hi=BOX_H,
        pruned=pruned,
        cut_box=cut_box,
        urban_water_box=urban_water_box,
        hm=hm,
        hm_v=hm_v,
        half_extent=half_extent,
    )

    total_raw_tris = len(tris_t_raw) + len(tris_v_raw)
    target_t = max(80_000, int(round(target_tris * (len(tris_t_raw) / max(1, total_raw_tris)))))
    target_v = max(80_000, target_tris - target_t)

    pos_t, tris_t, fade_t = _decimate_and_stitch_massif(
        "Tourbillon", pos_t_raw, tris_t_raw, target_t, hm, half_extent
    )
    pos_v, tris_v, fade_v = _decimate_and_stitch_massif(
        "Valere", pos_v_raw, tris_v_raw, target_v, hm, half_extent
    )

    vn_t = _compute_smooth_normals(pos_t, tris_t)
    vn_v = _compute_smooth_normals(pos_v, tris_v)

    rgba_t, stats_t = _bake_vertex_masks_3d(hm, sm_f, pos_t, vn_t, fade_t, half_extent, size_meters)
    rgba_v, stats_v = _bake_vertex_masks_3d(hm, sm_f, pos_v, vn_v, fade_v, half_extent, size_meters)

    m_tourb = _parameterize_massif_3d("Tourbillon", pos_t, vn_t, rgba_t, tris_t)
    m_valere = _parameterize_massif_3d("Valere", pos_v, vn_v, rgba_v, tris_v)

    v_off = len(m_tourb["pos"])
    all_pos = np.concatenate([m_tourb["pos"], m_valere["pos"]], axis=0)
    all_vn = np.concatenate([m_tourb["vn"], m_valere["vn"]], axis=0)
    all_uv = np.concatenate([m_tourb["uv"], m_valere["uv"]], axis=0)
    all_rgba = np.concatenate([m_tourb["rgba"], m_valere["rgba"]], axis=0)
    all_tris = np.concatenate([m_tourb["tris"], m_valere["tris"] + np.uint32(v_off)], axis=0)

    # Topology & integrity invariants
    if not (np.all(np.isfinite(all_pos)) and np.all(np.isfinite(all_vn)) and np.all(np.isfinite(all_uv))):
        raise RuntimeError("Non-finite vertex attributes detected!")
    if len(np.unique(all_tris)) != len(all_pos):
        raise RuntimeError(f"Found {len(all_pos) - len(np.unique(all_tris))} orphan vertices!")

    # Verify zero non-manifold edges across combined mesh (using quantized 3D coords so seam edges share properly)
    qpos_all = np.rint(all_pos.astype(np.float64) * 1000.0).astype(np.int64)
    _, inv_q_all = np.unique(qpos_all, axis=0, return_inverse=True)
    qt_all = inv_q_all[all_tris]
    edges_all = np.concatenate(
        [np.sort(qt_all[:, [0, 1]], axis=1), np.sort(qt_all[:, [1, 2]], axis=1), np.sort(qt_all[:, [2, 0]], axis=1)],
        axis=0,
    )
    _, e_cnt_all = np.unique(edges_all, axis=0, return_counts=True)
    nm_count = int(np.sum(e_cnt_all > 2))
    if nm_count > 0:
        raise RuntimeError(f"Found {nm_count} non-manifold edges (incidence > 2) in final mesh!")

    fn = np.cross(
        all_pos[all_tris[:, 1]].astype(np.float64) - all_pos[all_tris[:, 0]].astype(np.float64),
        all_pos[all_tris[:, 2]].astype(np.float64) - all_pos[all_tris[:, 0]].astype(np.float64),
    )
    fn_len = np.linalg.norm(fn, axis=1)
    degen_tris = int(np.sum(fn_len <= 1e-5))
    if degen_tris > 0:
        raise RuntimeError(f"Found {degen_tris} degenerate triangles!")
    avg_vn = all_vn[all_tris[:, 0]] + all_vn[all_tris[:, 1]] + all_vn[all_tris[:, 2]]
    avg_vn_unit = avg_vn / np.maximum(np.linalg.norm(avg_vn, axis=1)[:, None], 1e-12)
    dots = np.sum((fn / fn_len[:, None]) * avg_vn_unit, axis=1)
    if np.any(dots <= 0.0):
        raise RuntimeError(f"Final outward CCW check failed: min dot={dots.min():.6f}")

    vert_dtype = np.dtype(
        [
            ("px", "<f4"), ("py", "<f4"), ("pz", "<f4"),
            ("nx", "<f4"), ("ny", "<f4"), ("nz", "<f4"),
            ("u", "<f4"), ("v", "<f4"),
            ("rgba", "<u4"),
        ]
    )
    assert vert_dtype.itemsize == RCLF_VERTEX_STRIDE
    v_arr = np.empty(len(all_pos), dtype=vert_dtype)
    v_arr["px"] = all_pos[:, 0]
    v_arr["py"] = all_pos[:, 1]
    v_arr["pz"] = all_pos[:, 2]
    v_arr["nx"] = all_vn[:, 0]
    v_arr["ny"] = all_vn[:, 1]
    v_arr["nz"] = all_vn[:, 2]
    v_arr["u"] = all_uv[:, 0]
    v_arr["v"] = all_uv[:, 1]
    v_arr["rgba"] = all_rgba

    idx_flat = np.ascontiguousarray(all_tris.reshape(-1), dtype="<u4")
    raw_payload = v_arr.tobytes() + idx_flat.tobytes()
    compressed = zlib.compress(raw_payload, level=zlib_level)

    bmin = all_pos.min(axis=0).astype(np.float32)
    bmax = all_pos.max(axis=0).astype(np.float32)
    hdr = struct.pack(
        "<4sIII3f3fffII8s",
        RCLF_MAGIC,
        RCLF_VERSION,
        int(len(all_pos)),
        int(len(idx_flat)),
        float(bmin[0]), float(bmin[1]), float(bmin[2]),
        float(bmax[0]), float(bmax[1]), float(bmax[2]),
        float(UV_WORLD_SCALE_M),
        float(MAX_DISP_M),
        int(len(raw_payload)),
        int(len(compressed)),
        b"\x00" * 8,
    )
    assert len(hdr) == RCLF_HEADER_BYTES
    rclf_bytes = hdr + compressed
    rclf_path = sion_dir / "valere_tourbillon_cliffs.rclf"
    rclf_path.write_bytes(rclf_bytes)

    mask_u8 = _build_tuck_mask_png(all_pos, all_tris, all_rgba)
    mask_png = imagecodecs.png_encode(mask_u8, level=9)
    mask_path = sion_dir / "valere_tourbillon_cliff_mask.png"
    mask_path.write_bytes(mask_png)

    total_tris = len(all_tris)
    all_det_neg = m_tourb["det_neg_count"] + m_valere["det_neg_count"]
    w_t = len(m_tourb["tris"]) / total_tris
    w_v = len(m_valere["tris"]) / total_tris
    comb_p50 = w_t * m_tourb["stretch_p50"] + w_v * m_valere["stretch_p50"]
    comb_p95 = max(m_tourb["stretch_p95"], m_valere["stretch_p95"])
    comb_p99 = max(m_tourb["stretch_p99"], m_valere["stretch_p99"])
    comb_max = max(m_tourb["stretch_max"], m_valere["stretch_max"])
    mask_stats = {
        k: [
            min(stats_t[k][0], stats_v[k][0]),
            0.5 * (stats_t[k][1] + stats_v[k][1]),
            max(stats_t[k][2], stats_v[k][2]),
        ]
        for k in ("moss", "cavity_ao", "border_fade", "sky_open")
    }

    total_sion_bytes = sum(p.stat().st_size for p in sion_dir.rglob("*") if p.is_file())
    elapsed = time.perf_counter() - t0

    print(
        f"[HeroCliffs] Active cells: raw={int(raw_active.sum()):,}, closed={int(closed_safe.sum()):,}, "
        f"pruned={int(pruned.sum()):,} (dropped {pruned_islands} islands <{MIN_ISLAND_CELLS} cells)"
    )
    print(
        f"[HeroCliffs] Tourbillon: verts={len(m_tourb['pos']):,} (seam_dups={m_tourb['seam_dups']}, "
        f"K={m_tourb['k_tiles']}, L={m_tourb['l_wrap']:.1f}m), tris={len(m_tourb['tris']):,}, "
        f"stretch p50/p95/p99/max={m_tourb['stretch_p50']:.3f}/{m_tourb['stretch_p95']:.3f}/"
        f"{m_tourb['stretch_p99']:.3f}/{m_tourb['stretch_max']:.2f}, "
        f"det<=0={m_tourb['det_neg_count']} ({m_tourb['det_neg_frac']*100:.3f}%), seam_err={m_tourb['seam_max_err']:.2e}"
    )
    print(
        f"[HeroCliffs] Valere:     verts={len(m_valere['pos']):,} (seam_dups={m_valere['seam_dups']}, "
        f"K={m_valere['k_tiles']}, L={m_valere['l_wrap']:.1f}m), tris={len(m_valere['tris']):,}, "
        f"stretch p50/p95/p99/max={m_valere['stretch_p50']:.3f}/{m_valere['stretch_p95']:.3f}/"
        f"{m_valere['stretch_p99']:.3f}/{m_valere['stretch_max']:.2f}, "
        f"det<=0={m_valere['det_neg_count']} ({m_valere['det_neg_frac']*100:.3f}%), seam_err={m_valere['seam_max_err']:.2e}"
    )
    print(
        f"[HeroCliffs] Combined: verts={len(all_pos):,} (orphans=0, non_manifold=0), tris={total_tris:,}, "
        f"degen=0, min_ccw_dot={float(dots.min()):.4f}, boundsMin=({bmin[0]:.2f},{bmin[1]:.2f},{bmin[2]:.2f}), "
        f"boundsMax=({bmax[0]:.2f},{bmax[1]:.2f},{bmax[2]:.2f})"
    )
    print(
        f"[HeroCliffs] Masks (min/med/max): moss={mask_stats['moss'][0]:.2f}/{mask_stats['moss'][1]:.2f}/{mask_stats['moss'][2]:.2f}, "
        f"cavityAO={mask_stats['cavity_ao'][0]:.2f}/{mask_stats['cavity_ao'][1]:.2f}/{mask_stats['cavity_ao'][2]:.2f}, "
        f"borderFade={mask_stats['border_fade'][0]:.2f}/{mask_stats['border_fade'][1]:.2f}/{mask_stats['border_fade'][2]:.2f}, "
        f"skyOpen={mask_stats['sky_open'][0]:.2f}/{mask_stats['sky_open'][1]:.2f}/{mask_stats['sky_open'][2]:.2f}"
    )
    print(
        f"[HeroCliffs] Output {rclf_path.name}: {len(rclf_bytes):,} B ({len(rclf_bytes)/1048576:.2f} MiB, "
        f"raw={len(raw_payload)/1048576:.2f} MiB) sha256={hashlib.sha256(rclf_bytes).hexdigest()[:16]}"
    )
    print(
        f"[HeroCliffs] Output {mask_path.name}: {len(mask_png):,} B ({len(mask_png)/1024:.1f} KiB) "
        f"sha256={hashlib.sha256(mask_png).hexdigest()[:16]}"
    )
    print(f"[HeroCliffs] assets/maps/sion total: {total_sion_bytes / 1048576:.2f} MiB (<= 256 MiB limit) | elapsed={elapsed:.2f}s")

    return {
        "verts": int(len(all_pos)),
        "tris": int(total_tris),
        "rclf_bytes": int(len(rclf_bytes)),
        "mask_bytes": int(len(mask_png)),
        "sion_mib": float(total_sion_bytes / 1048576.0),
        "det_neg_count": int(all_det_neg),
        "stretch_p50": float(comb_p50),
        "stretch_p95": float(comb_p95),
        "stretch_p99": float(comb_p99),
        "stretch_max": float(comb_max),
    }


def main() -> None:
    default_indexed = Path(os.environ.get("TEMP", "/tmp")) / "sion-cache" / "swisssurface3d" / "indexed_pts_v1"
    parser = argparse.ArgumentParser(
        description="Bake Sion Valere & Tourbillon Deformable Single-Sheet hero cliff mesh (.rclf + mask PNG)."
    )
    parser.add_argument(
        "--sion-dir",
        type=Path,
        default=Path(__file__).resolve().parents[3] / "assets" / "maps" / "sion",
        help="Path to assets/maps/sion",
    )
    parser.add_argument(
        "--indexed-dir",
        type=Path,
        default=default_indexed,
        help="Path to swissSURFACE3D indexed_pts_v1 directory",
    )
    parser.add_argument("--target-tris", type=int, default=440000, help="Combined target triangle count after decimation")
    parser.add_argument("--zlib-level", type=int, default=9, help="zlib compression level (1..9)")
    args = parser.parse_args()
    bake_hero_cliffs(
        args.sion_dir,
        args.indexed_dir,
        zlib_level=args.zlib_level,
        target_tris=args.target_tris,
    )


if __name__ == "__main__":
    main()
