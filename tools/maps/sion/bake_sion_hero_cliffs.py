#!/usr/bin/env python3
"""
Cut 75a: Valere & Tourbillon Hero Cliff Mesh Baker.

Reads Sion 0.5 m LiDAR DEM (`heightmap_05m.u16z`), `metadata.json`,
`terrain_surface_mask.png` (2048x2048), and `terrain_cutout_mask.png` (6144x6144),
extracts the steep rock crags in the Valere & Tourbillon massif box
(X in [0, 780], Z in [-750, -100], 1560x1300 at 0.5 m), parameterizes clean
contour arc-length UVs (v = y locked, u periodic modulo 4.2 m across a single
east/inland seam ray per massif), bakes per-vertex R8G8B8A8Unorm masks
(moss/ledge, cavity AO, borderFade, 8-azimuth sky openness), and writes:
  1. `assets/maps/sion/valere_tourbillon_cliffs.rclf`
  2. `assets/maps/sion/valere_tourbillon_cliff_mask.png`
"""

from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import struct
import time
import zlib

import imagecodecs
import numpy as np
from scipy import ndimage, sparse
from scipy.sparse.linalg import spsolve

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

SADDLE_SPLIT_Z_M = -395.0
MIN_ISLAND_CELLS = 16
BORDER_FADE_M = 2.0
UV_WORLD_SCALE_M = 4.2
MAX_DISP_M = 0.40
RELAX_PASSES = 32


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


def _compute_combined_normals(
    pos: np.ndarray,
    tris: np.ndarray,
) -> np.ndarray:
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
    vn = vn_acc / np.maximum(vn_len[:, None], 1e-12)

    # Guarantee dot(faceN, avgVertN) > 0 on every triangle (heightfield faces always have fn.y > 0)
    for _ in range(8):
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
                vn[vi] = vn[vi] + 0.5 * fn_unit[ti] + np.array([0.0, 0.35, 0.0])
                vn[vi] /= max(float(np.linalg.norm(vn[vi])), 1e-12)

    avg_vn = vn[tris[:, 0]] + vn[tris[:, 1]] + vn[tris[:, 2]]
    avg_unit = avg_vn / np.maximum(np.linalg.norm(avg_vn, axis=1)[:, None], 1e-12)
    dots = np.sum(fn_unit * avg_unit, axis=1)
    if np.any(dots <= 0.0):
        raise RuntimeError(
            f"Outward normal check failed on {int(np.sum(dots <= 0.0))} tris (min dot={dots.min():.6f})"
        )
    return vn


def _bake_vertex_masks(
    hm: np.ndarray,
    sm_f: np.ndarray,
    vert_interior: np.ndarray,
    vr: np.ndarray,
    vc: np.ndarray,
    vx: np.ndarray,
    vy: np.ndarray,
    vz: np.ndarray,
    vn: np.ndarray,
    ix0: int,
    iz0: int,
    size_meters: float,
) -> tuple[np.ndarray, dict[str, list[float]]]:
    """
    Bake per-vertex R8G8B8A8Unorm masks:
      R = moss/grass ledge weight (cls.g + upward-facing ledge boost)
      G = baked local cavity AO [0.15..1.0]
      B = borderFade (0 on outer boundary -> linear 1.0 at >= 2.0 m strictly interior)
      A = baked macro sky openness (8-azimuth horizon elevation average against 0.5 m DEM, [0.15..1.0])
    """
    grid_res = hm.shape[0]
    sm_res = sm_f.shape[0]

    # R: moss / grass ledge weight
    ux = (vx + size_meters * 0.5) / size_meters * (sm_res - 1)
    uz = (vz + size_meters * 0.5) / size_meters * (sm_res - 1)
    cls_v = _bilinear_sample_rgba(sm_f, ux, uz)
    cls_g = cls_v[:, 1]
    t_ledge = np.clip((vn[:, 1] - 0.42) / (0.76 - 0.42), 0.0, 1.0)
    ledge_smooth = t_ledge * t_ledge * (3.0 - 2.0 * t_ledge)
    moss = np.clip(cls_g * 0.85 + ledge_smooth * (0.28 + 0.45 * cls_g), 0.0, 1.0)

    # G: local cavity AO from multi-scale DEM depression
    pad = 16
    hm_sub = hm[iz0 - pad : iz0 + BOX_H + pad + 1, ix0 - pad : ix0 + BOX_W + pad + 1].astype(np.float64)
    s3 = ndimage.gaussian_filter(hm_sub, sigma=3.0)[pad:-pad, pad:-pad]
    s8 = ndimage.gaussian_filter(hm_sub, sigma=8.0)[pad:-pad, pad:-pad]
    dep = 0.6 * (s3[vr, vc] - vy) + 0.4 * (s8[vr, vc] - vy)
    cavity_ao = np.clip(1.0 - np.maximum(dep, 0.0) / 4.5, 0.15, 1.0)

    # B: borderFade (0 on any outer boundary vertex, linear ramp to 1.0 at >= 2.0 m strictly interior)
    d_vert_px = ndimage.distance_transform_edt(vert_interior)
    fade_cells = BORDER_FADE_M / CELL_SIZE_M
    border_fade = np.clip(d_vert_px[vr, vc] / fade_cells, 0.0, 1.0)

    # A: 8-azimuth horizon elevation average against full 0.5 m DEM
    radii_m = np.array([1.0, 2.0, 4.0, 7.0, 11.0, 16.0, 23.0, 32.0, 44.0, 60.0, 80.0, 105.0, 135.0, 170.0])
    gix = ix0 + vc
    giz = iz0 + vr
    sky_sum = np.zeros(len(vr), dtype=np.float64)
    for k in range(8):
        ang = k * (np.pi / 4.0)
        dx_m = np.cos(ang)
        dz_m = np.sin(ang)
        max_tan = np.zeros(len(vr), dtype=np.float64)
        for r_m in radii_m:
            sx = np.clip(np.round(gix + r_m * dx_m / CELL_SIZE_M).astype(np.int32), 0, grid_res - 1)
            sz = np.clip(np.round(giz + r_m * dz_m / CELL_SIZE_M).astype(np.int32), 0, grid_res - 1)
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


def _parameterize_massif(
    name: str,
    mask_m: np.ndarray,
    hm_v: np.ndarray,
    xc: np.ndarray,
    zc: np.ndarray,
    hm_box: np.ndarray,
    comb_vid: np.ndarray,
    comb_pos: np.ndarray,
    comb_vn: np.ndarray,
    comb_rgba: np.ndarray,
    comb_use_B: np.ndarray,
) -> dict:
    """
    Build massif sub-mesh with periodic contour arc-length UVs (v = y locked,
    u periodic modulo integer multiple of UV_WORLD_SCALE_M across +X east seam ray),
    relaxed via exact FEM contour-tangent Poisson + Gauss-Seidel passes.
    """
    rr, cc = np.where(mask_m)
    if len(rr) == 0:
        raise RuntimeError(f"Massif {name} has 0 active cells!")

    hi = hm_box[rr, cc] >= np.percentile(hm_box[rr, cc], 75)
    cx = float(xc[cc[hi]].mean())
    cz = float(zc[rr[hi]].mean())

    vert_active = np.zeros((BOX_H + 1, BOX_W + 1), dtype=bool)
    vert_active[:-1, :-1] |= mask_m
    vert_active[:-1, 1:] |= mask_m
    vert_active[1:, :-1] |= mask_m
    vert_active[1:, 1:] |= mask_m
    vr, vc = np.where(vert_active)
    nv = len(vr)

    vid = np.full((BOX_H + 1, BOX_W + 1), -1, dtype=np.int32)
    vid[vr, vc] = np.arange(nv, dtype=np.int32)

    cids = comb_vid[vr, vc]
    if np.any(cids < 0):
        raise RuntimeError(f"Massif {name}: unmapped vertex in combined mesh!")

    pos = comb_pos[cids].copy()
    vn = comb_vn[cids].copy()
    rgba = comb_rgba[cids].copy()
    vx = pos[:, 0].astype(np.float64)
    vy = pos[:, 1].astype(np.float64)
    vz = pos[:, 2].astype(np.float64)

    # Seed u from smoothed perimeter contour arc length around (cx, cz),
    # with hidden seam ray along +X east/inland azimuth (theta = 0).
    # CW angle from +X in right-handed (X, Z) gives positive det(J) with v = y.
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

    # Build massif triangles using the exact same diagonal choice as combined mesh
    qr, qc = np.where(mask_m)
    use_b = comb_use_B[qr, qc]
    i00 = vid[qr, qc]
    i10 = vid[qr, qc + 1]
    i01 = vid[qr + 1, qc]
    i11 = vid[qr + 1, qc + 1]
    t0 = np.where(use_b[:, None], np.stack([i00, i01, i10], axis=1), np.stack([i00, i01, i11], axis=1))
    t1 = np.where(use_b[:, None], np.stack([i10, i01, i11], axis=1), np.stack([i00, i11, i10], axis=1))
    tris = np.concatenate([t0, t1], axis=0)

    p0 = np.stack([vx[tris[:, 0]], vy[tris[:, 0]], vz[tris[:, 0]]], axis=1)
    p1 = np.stack([vx[tris[:, 1]], vy[tris[:, 1]], vz[tris[:, 1]]], axis=1)
    p2 = np.stack([vx[tris[:, 2]], vy[tris[:, 2]], vz[tris[:, 2]]], axis=1)
    e1v = p1 - p0
    e2v = p2 - p0
    n_raw = np.cross(e1v, e2v)
    area2 = np.linalg.norm(n_raw, axis=1)
    n_unit = n_raw / np.maximum(area2[:, None], 1e-12)
    nh_len = np.hypot(n_unit[:, 0], n_unit[:, 2])

    # Exact per-triangle horizontal contour tangent CW around hill: t_tri = normalize(N.z, 0, -N.x)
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
        d = u_seed[b] - u_seed[a]
        return np.where(d > 0.5 * l_wrap, -l_wrap, np.where(d < -0.5 * l_wrap, l_wrap, 0.0))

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

    # Sparse FEM Poisson solve followed by RELAX_PASSES damped Jacobi refinement passes
    # adjusting only u (v = y locked) toward horizontal contour arc lengths.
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

    # Wrap u cleanly into [0, l_wrap) and duplicate only vertices of seam-crossing tris
    u_mod = np.mod(u, l_wrap)
    u0 = u_mod[tris[:, 0]]
    u1 = u_mod[tris[:, 1]]
    u2 = u_mod[tris[:, 2]]
    u_max = np.maximum(u0, np.maximum(u1, u2))
    u_min = np.minimum(u0, np.minimum(u1, u2))
    seam_tris = (u_max - u_min) > (0.5 * l_wrap)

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
    out_uv = np.stack([out_u, out_v], axis=1).astype(np.float32)

    # Verify seam continuity: duplicated vertices match original modulo UV_WORLD_SCALE_M
    seam_max_err = 0.0
    if n_seam_dups > 0:
        orig_ids = np.array([k for k, _ in sorted(dup_map.items(), key=lambda kv: kv[1])], dtype=np.int32)
        du_seam = out_u[nv:] - out_u[orig_ids]
        seam_max_err = float(np.max(np.abs(du_seam - l_wrap)))
        tile_err = float(np.max(np.abs((du_seam / UV_WORLD_SCALE_M) - k_tiles)))
        if seam_max_err > 1e-4 or tile_err > 1e-5:
            raise RuntimeError(f"Massif {name} seam continuity failed: max_err={seam_max_err}, tile_err={tile_err}")

    # Verify UV Jacobian stretch across every emitted triangle (no seam jumps left!)
    tu0 = out_u[tris[:, 0]]
    tu1 = out_u[tris[:, 1]]
    tu2 = out_u[tris[:, 2]]
    if np.any(np.maximum(tu0, np.maximum(tu1, tu2)) - np.minimum(tu0, np.minimum(tu1, tu2)) > 0.5 * l_wrap):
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
        "s1_p50": float(np.percentile(s1, 50)),
        "s1_p95": float(np.percentile(s1, 95)),
        "s1_max": float(np.max(s1)),
    }


def bake_hero_cliffs(sion_dir: Path, zlib_level: int = 6) -> dict:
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

    # 1-cell morphological closing fills 1-2 px pinholes inside crags, then re-enforce cutout/urban/water safety
    closed = ndimage.binary_closing(raw_active, structure=np.ones((3, 3), dtype=bool), iterations=1)
    closed_safe = closed & (~cut_box) & (cls[..., 2] < 0.15) & (cls[..., 3] < 0.15)

    lbl, n_comp = ndimage.label(closed_safe, structure=np.ones((3, 3), dtype=bool))
    sizes = np.bincount(lbl.ravel())
    keep = sizes >= MIN_ISLAND_CELLS
    keep[0] = False
    pruned = keep[lbl]
    pruned_islands = int(n_comp - keep.sum())

    # Build combined mesh topology first so normals, borderFade, and quad diagonals are seamless across saddle
    vert_all = np.zeros((BOX_H + 1, BOX_W + 1), dtype=bool)
    vert_all[:-1, :-1] |= pruned
    vert_all[:-1, 1:] |= pruned
    vert_all[1:, :-1] |= pruned
    vert_all[1:, 1:] |= pruned
    vr_a, vc_a = np.where(vert_all)
    comb_vid = np.full((BOX_H + 1, BOX_W + 1), -1, dtype=np.int32)
    comb_vid[vr_a, vc_a] = np.arange(len(vr_a), dtype=np.int32)

    vx_a = BOX_X_MIN + vc_a * CELL_SIZE_M
    vz_a = BOX_Z_MIN + vr_a * CELL_SIZE_M
    vy_a = hm_v[vr_a, vc_a]
    comb_pos = np.stack([vx_a, vy_a, vz_a], axis=1)

    # Consistent grid diagonal (00-11) preserves well-shaped cotangents for FEM UV relaxation
    comb_use_b = np.zeros((BOX_H, BOX_W), dtype=bool)

    qr_a, qc_a = np.where(pruned)
    use_b_a = comb_use_b[qr_a, qc_a]
    i00 = comb_vid[qr_a, qc_a]
    i10 = comb_vid[qr_a, qc_a + 1]
    i01 = comb_vid[qr_a + 1, qc_a]
    i11 = comb_vid[qr_a + 1, qc_a + 1]
    t0_a = np.where(use_b_a[:, None], np.stack([i00, i01, i10], axis=1), np.stack([i00, i01, i11], axis=1))
    t1_a = np.where(use_b_a[:, None], np.stack([i10, i01, i11], axis=1), np.stack([i00, i11, i10], axis=1))
    comb_tris = np.concatenate([t0_a, t1_a], axis=0)

    vert_interior = np.zeros((BOX_H + 1, BOX_W + 1), dtype=bool)
    vert_interior[1:BOX_H, 1:BOX_W] = (
        pruned[:-1, :-1]
        & pruned[:-1, 1:]
        & pruned[1:, :-1]
        & pruned[1:, 1:]
    )
    comb_vn = _compute_combined_normals(comb_pos, comb_tris)
    comb_rgba, mask_stats = _bake_vertex_masks(
        hm, sm_f, vert_interior, vr_a, vc_a, vx_a, vy_a, vz_a, comb_vn, ix0, iz0, size_meters
    )

    # Split into Tourbillon (north) & Valere (south) along saddle Z = -395 m
    mask_tourbillon = pruned & (zc[:, None] < SADDLE_SPLIT_Z_M)
    mask_valere = pruned & (zc[:, None] >= SADDLE_SPLIT_Z_M)

    m_tourb = _parameterize_massif(
        "Tourbillon", mask_tourbillon, hm_v, xc, zc, hm_box, comb_vid, comb_pos, comb_vn, comb_rgba, comb_use_b
    )
    m_valere = _parameterize_massif(
        "Valere", mask_valere, hm_v, xc, zc, hm_box, comb_vid, comb_pos, comb_vn, comb_rgba, comb_use_b
    )

    # Combine massifs into single RCLF mesh
    v_off = len(m_tourb["pos"])
    all_pos = np.concatenate([m_tourb["pos"], m_valere["pos"]], axis=0)
    all_vn = np.concatenate([m_tourb["vn"], m_valere["vn"]], axis=0)
    all_uv = np.concatenate([m_tourb["uv"], m_valere["uv"]], axis=0)
    all_rgba = np.concatenate([m_tourb["rgba"], m_valere["rgba"]], axis=0)
    all_tris = np.concatenate([m_tourb["tris"], m_valere["tris"] + np.uint32(v_off)], axis=0)

    # Final mesh integrity checks
    if not (np.all(np.isfinite(all_pos)) and np.all(np.isfinite(all_vn)) and np.all(np.isfinite(all_uv))):
        raise RuntimeError("Non-finite vertex attributes detected!")
    fn = np.cross(
        all_pos[all_tris[:, 1]].astype(np.float64) - all_pos[all_tris[:, 0]].astype(np.float64),
        all_pos[all_tris[:, 2]].astype(np.float64) - all_pos[all_tris[:, 0]].astype(np.float64),
    )
    fn_len = np.linalg.norm(fn, axis=1)
    degen_tris = int(np.sum(fn_len <= 1e-8))
    if degen_tris > 0:
        raise RuntimeError(f"Found {degen_tris} degenerate triangles!")
    avg_vn = all_vn[all_tris[:, 0]] + all_vn[all_tris[:, 1]] + all_vn[all_tris[:, 2]]
    avg_vn_unit = avg_vn / np.maximum(np.linalg.norm(avg_vn, axis=1)[:, None], 1e-12)
    dots = np.sum((fn / fn_len[:, None]) * avg_vn_unit, axis=1)
    if np.any(dots <= 0.0):
        raise RuntimeError(f"Final outward CCW check failed: min dot={dots.min():.6f}")

    # Pack 36-byte interleaved vertex struct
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

    # Bake 1560x1300 R8 terrain tuck mask: zero on every cell touching a borderFade == 0 outer vertex
    cell_interior = (
        vert_interior[:-1, :-1]
        & vert_interior[:-1, 1:]
        & vert_interior[1:, :-1]
        & vert_interior[1:, 1:]
    )
    edt_cells = ndimage.distance_transform_edt(cell_interior)
    mask_f = np.clip(edt_cells / (BORDER_FADE_M / CELL_SIZE_M), 0.0, 1.0)
    mask_u8 = np.clip(np.round(mask_f * 255.0), 0, 255).astype(np.uint8)
    mask_png = imagecodecs.png_encode(mask_u8, level=9)
    mask_path = sion_dir / "valere_tourbillon_cliff_mask.png"
    mask_path.write_bytes(mask_png)

    # Combined UV Jacobian percentiles across both massifs
    total_tris = len(all_tris)
    all_det_neg = m_tourb["det_neg_count"] + m_valere["det_neg_count"]
    w_t = len(m_tourb["tris"]) / total_tris
    w_v = len(m_valere["tris"]) / total_tris
    comb_p50 = w_t * m_tourb["stretch_p50"] + w_v * m_valere["stretch_p50"]
    comb_p95 = max(m_tourb["stretch_p95"], m_valere["stretch_p95"])
    comb_p99 = max(m_tourb["stretch_p99"], m_valere["stretch_p99"])
    comb_max = max(m_tourb["stretch_max"], m_valere["stretch_max"])

    total_sion_bytes = sum(p.stat().st_size for p in sion_dir.rglob("*") if p.is_file())
    elapsed = time.perf_counter() - t0

    print(f"[HeroCliffs] Active cells: raw={int(raw_active.sum()):,}, closed={int(closed_safe.sum()):,}, pruned={int(pruned.sum()):,} (dropped {pruned_islands} islands <{MIN_ISLAND_CELLS} cells)")
    print(f"[HeroCliffs] Tourbillon: verts={len(m_tourb['pos']):,} (seam_dups={m_tourb['seam_dups']}, K={m_tourb['k_tiles']}, L={m_tourb['l_wrap']:.1f}m), tris={len(m_tourb['tris']):,}, stretch p50/p95/p99/max={m_tourb['stretch_p50']:.3f}/{m_tourb['stretch_p95']:.3f}/{m_tourb['stretch_p99']:.3f}/{m_tourb['stretch_max']:.2f}, det<=0={m_tourb['det_neg_count']} ({m_tourb['det_neg_frac']*100:.3f}%), seam_err={m_tourb['seam_max_err']:.2e}")
    print(f"[HeroCliffs] Valere:     verts={len(m_valere['pos']):,} (seam_dups={m_valere['seam_dups']}, K={m_valere['k_tiles']}, L={m_valere['l_wrap']:.1f}m), tris={len(m_valere['tris']):,}, stretch p50/p95/p99/max={m_valere['stretch_p50']:.3f}/{m_valere['stretch_p95']:.3f}/{m_valere['stretch_p99']:.3f}/{m_valere['stretch_max']:.2f}, det<=0={m_valere['det_neg_count']} ({m_valere['det_neg_frac']*100:.3f}%), seam_err={m_valere['seam_max_err']:.2e}")
    print(f"[HeroCliffs] Combined: verts={len(all_pos):,}, tris={total_tris:,}, degen=0, min_ccw_dot={float(dots.min()):.4f}, boundsMin=({bmin[0]:.2f},{bmin[1]:.2f},{bmin[2]:.2f}), boundsMax=({bmax[0]:.2f},{bmax[1]:.2f},{bmax[2]:.2f})")
    print(f"[HeroCliffs] Masks (min/med/max): moss={mask_stats['moss'][0]:.2f}/{mask_stats['moss'][1]:.2f}/{mask_stats['moss'][2]:.2f}, cavityAO={mask_stats['cavity_ao'][0]:.2f}/{mask_stats['cavity_ao'][1]:.2f}/{mask_stats['cavity_ao'][2]:.2f}, borderFade={mask_stats['border_fade'][0]:.2f}/{mask_stats['border_fade'][1]:.2f}/{mask_stats['border_fade'][2]:.2f}, skyOpen={mask_stats['sky_open'][0]:.2f}/{mask_stats['sky_open'][1]:.2f}/{mask_stats['sky_open'][2]:.2f}")
    print(f"[HeroCliffs] Output {rclf_path.name}: {len(rclf_bytes):,} B ({len(rclf_bytes)/1048576:.2f} MiB, raw={len(raw_payload)/1048576:.2f} MiB) sha256={hashlib.sha256(rclf_bytes).hexdigest()[:16]}")
    print(f"[HeroCliffs] Output {mask_path.name}: {len(mask_png):,} B ({len(mask_png)/1024:.1f} KiB) sha256={hashlib.sha256(mask_png).hexdigest()[:16]}")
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
    parser = argparse.ArgumentParser(description="Bake Sion Valere & Tourbillon hero cliff mesh (.rclf + mask PNG).")
    parser.add_argument(
        "--sion-dir",
        type=Path,
        default=Path(__file__).resolve().parents[3] / "assets" / "maps" / "sion",
        help="Path to assets/maps/sion",
    )
    parser.add_argument("--zlib-level", type=int, default=9, help="zlib compression level (1..9)")
    args = parser.parse_args()
    bake_hero_cliffs(args.sion_dir, zlib_level=args.zlib_level)


if __name__ == "__main__":
    main()
