#!/usr/bin/env python3
"""
Cut 13e-2 Offline Baker for Sion, Switzerland:
  - assets/maps/sion/streets_sion.rstr (RSTR v1 — Built curbed urban Swiss streets, plazas, SBB rails & Stade pitch lines)
  - assets/maps/sion/tracks_sion.rdtk  (RDTK v1 — Stroked DEM-sampling hillside & Clavau track brushes)
  - assets/maps/sion/props_sion.rdpr   (RDPR v1 — Clavau vine trellises, PostAuto shelters, La Poste mailboxes, lanterns & 14 Valais/Sion flags)

Consumes:
  - ~/nibu-ci/sion-cache/swissTLM3D_2026_LV95_LN02.gdb
  - assets/maps/sion/{heightmap_05m.u16z, metadata.json, buildings_manifest.json, buildings_cga.bin}
"""

from __future__ import annotations

import argparse
from collections import defaultdict
import math
import os
from pathlib import Path
import struct
import sys
import zlib
import json

import numpy as np
import pyogrio.raw
import shapely
from shapely import box as shp_box, wkb as shp_wkb
from shapely.geometry import LineString, MultiPolygon, Point, Polygon
from shapely.ops import nearest_points
from shapely.strtree import STRtree

sys.path.insert(0, str(Path(__file__).resolve().parent))
import bake_sion  # noqa: E402
import cga_builder  # noqa: E402

ARENA_SIZE_M = bake_sion.ARENA_SIZE_M
HALF_EXTENT_M = bake_sion.HALF_EXTENT_M
TILE_GRID = bake_sion.TILE_GRID
TILE_SIZE_M = bake_sion.TILE_SIZE_M
DEFAULT_CENTER_E = bake_sion.DEFAULT_CENTER_E
DEFAULT_CENTER_N = bake_sion.DEFAULT_CENTER_N
MAX_TOTAL_ASSETS_BYTES = bake_sion.MAX_TOTAL_ASSETS_BYTES

# RSTR surfaceClass enum (must match C# SionStreetCatalog + urban_street.gdshader)
SURF_ASPHALT = 0
SURF_OLD_TOWN_PAVES = 1
SURF_SIDEWALK_GRANITE = 2
SURF_GRANITE_CURB = 3
SURF_PLAZA_PAVES = 4
SURF_RAIL_BALLAST = 5
SURF_STEEL_RAIL_TIMBER = 6
SURF_STADIUM_PITCH_MARKINGS = 7

# RSTR featureMask bits
FEAT_CROSSWALK_A = 1 << 0
FEAT_CROSSWALK_B = 1 << 1
FEAT_BUS_ZIGZAG = 1 << 2
FEAT_BLUE_ZONE = 1 << 3
FEAT_DASHED_CENTERLINE = 1 << 4
FEAT_CONTINUOUS_EDGE_LINE = 1 << 5
FEAT_OUTER_SKIRT = 1 << 6

# RDPR propKind enum (must match C# SionPropCatalog + WorldPropRenderer)
PROP_VINE_TRELLIS_4M = 0
PROP_LA_POSTE_MAILBOX = 1
PROP_POSTAUTO_SHELTER = 2
PROP_STREET_LANTERN = 3
PROP_VALAIS_FLAG_13 = 4
PROP_SION_FLAG_2 = 5

# Road geometry specs by swissTLM3D OBJEKTART
# (half_width_m, sidewalk_width_m, tier_bias_m, has_centerline, has_edge_line)
ROAD_SPECS = {
    2:  (5.5, 0.0, 0.012, True,  True),   # Autobahn
    0:  (4.6, 0.0, 0.012, False, True),   # Ausfahrt
    1:  (4.6, 0.0, 0.012, False, True),   # Einfahrt
    6:  (4.2, 0.0, 0.010, False, True),   # Dienstzufahrt
    8:  (5.0, 1.65, 0.014, True, True),   # 10m Strasse
    20: (4.0, 1.45, 0.011, True, True),   # 8m Strasse
    9:  (3.0, 1.25, 0.008, True, False),  # 6m Strasse
    10: (2.2, 0.90, 0.005, False, False), # 4m Strasse
    11: (1.6, 0.0,  0.002, False, False), # 3m Strasse
    12: (5.2, 1.40, 0.009, False, False), # Platz
    4:  (1.8, 0.0,  0.001, False, False), # Verbindung
}

CURB_RISE_M = 0.12
CROWN_M = 0.04
GUTTER_CLEAR_M = 0.05
SKIRT_DROP_M = 0.34


def _sample_hm(hm: np.ndarray, xs: np.ndarray | float, zs: np.ndarray | float) -> np.ndarray:
    xa = np.atleast_1d(np.asarray(xs, dtype=np.float64))
    za = np.atleast_1d(np.asarray(zs, dtype=np.float64))
    return bake_sion.sample_heightmap(hm, xa, za)


def _sample_hm_scalar(hm: np.ndarray, x: float, z: float) -> float:
    return float(bake_sion.sample_heightmap(hm, np.array([x]), np.array([z]))[0])


def _resample_polyline(pts: np.ndarray, max_step: float, hm: np.ndarray | None = None, min_step: float = 4.5) -> np.ndarray:
    if len(pts) < 2:
        return pts
    out = [pts[0]]
    for i in range(len(pts) - 1):
        a = pts[i]
        b = pts[i + 1]
        d = float(np.hypot(b[0] - a[0], b[1] - a[1]))
        if d < 1e-4:
            continue
        step = max_step
        if hm is not None and d > min_step:
            # Use finer sampling where terrain curves vertically along the segment
            ym = _sample_hm_scalar(hm, 0.5 * (a[0] + b[0]), 0.5 * (a[1] + b[1]))
            ya = _sample_hm_scalar(hm, a[0], a[1])
            yb = _sample_hm_scalar(hm, b[0], b[1])
            sag = abs(ym - 0.5 * (ya + yb))
            if sag > 0.08 or abs(yb - ya) > 0.35:
                step = min_step
        n = max(1, int(math.ceil(d / step)))
        for k in range(1, n + 1):
            t = k / n
            out.append(a + (b - a) * t)
    return np.asarray(out, dtype=np.float64)


def _is_old_town_xz(x: float, z: float, name: str) -> bool:
    nl = name.lower()
    if any(k in nl for k in ("grand-pont", "châteaux", "chateaux", "conthey", "planta", "majorie", "sorciers", "cathédrale", "cathedrale")):
        return True
    return -440.0 <= x <= 110.0 and -520.0 <= z <= 35.0


def _clip_line_to_tile(p0: np.ndarray, p1: np.ndarray, x0: float, z0: float, x1: float, z1: float) -> tuple[float, float] | None:
    dx = float(p1[0] - p0[0])
    dz = float(p1[1] - p0[1])
    t0, t1 = 0.0, 1.0
    for p, q in (
        (-dx, p0[0] - x0),
        (dx, x1 - p0[0]),
        (-dz, p0[1] - z0),
        (dz, z1 - p0[1]),
    ):
        if abs(p) < 1e-12:
            if q < 0.0:
                return None
        else:
            r = q / p
            if p < 0.0:
                if r > t1:
                    return None
                if r > t0:
                    t0 = r
            else:
                if r < t0:
                    return None
                if r < t1:
                    t1 = r
    if t1 <= t0 + 1e-6:
        return None
    return t0, t1


class TileStreetBuilder:
    """Collects triangles and packed vertices per 192m tile for RSTR v1."""

    def __init__(self, tx: int, tz: int) -> None:
        self.tx = tx
        self.tz = tz
        self.r_tris: list[np.ndarray] = []
        self.r_u_dm: list[np.ndarray] = []      # (3,) int16 per tri
        self.r_v_cm: list[np.ndarray] = []      # (3,) int16 per tri
        self.r_surf: list[int] = []
        self.r_feat: list[int] = []
        self.r_ao: list[np.ndarray] = []        # (3,) uint8
        self.r_hw_dm: list[int] = []
        self.c_tris: list[np.ndarray] = []

    def add_quad(
        self,
        p00: np.ndarray, p10: np.ndarray, p11: np.ndarray, p01: np.ndarray,
        u0: float, u1: float, v0: float, v1: float,
        surf: int, feat: int, hw_dm: int,
        ao00: int = 235, ao10: int = 235, ao11: int = 235, ao01: int = 235,
        add_collision: bool = True,
    ) -> None:
        # CCW upward winding when viewed from +Y:
        # Assume p00=(s0, left), p10=(s0, right), p11=(s1, right), p01=(s1, left)
        # Wait: ensure outward normal points UP (+Y) for deck quads!
        t1 = np.stack([p00, p01, p11], axis=0)
        t2 = np.stack([p00, p11, p10], axis=0)
        # Check orientation on first tri if non-skirt horizontal: ensure consistent winding passed by caller
        self._append_tri(t1, u0, u1, u1, v0, v0, v1, surf, feat, hw_dm, (ao00, ao01, ao11), add_collision)
        self._append_tri(t2, u0, u1, u0, v0, v1, v1, surf, feat, hw_dm, (ao00, ao11, ao10), add_collision)

    def add_tri_ccw(
        self,
        a: np.ndarray, b: np.ndarray, c: np.ndarray,
        ua: float, ub: float, uc: float,
        va: float, vb: float, vc: float,
        surf: int, feat: int, hw_dm: int,
        ao: tuple[int, int, int] = (235, 235, 235),
        add_collision: bool = True,
    ) -> None:
        tri = np.stack([a, b, c], axis=0)
        self._append_tri(tri, ua, ub, uc, va, vb, vc, surf, feat, hw_dm, ao, add_collision)

    def _append_tri(
        self,
        tri: np.ndarray,
        ua: float, ub: float, uc: float,
        va: float, vb: float, vc: float,
        surf: int, feat: int, hw_dm: int,
        ao: tuple[int, int, int],
        add_collision: bool,
    ) -> None:
        e1 = tri[1] - tri[0]
        e2 = tri[2] - tri[0]
        if float(np.linalg.norm(np.cross(e1, e2))) < 1e-6:
            return
        self.r_tris.append(tri)
        u_arr = np.clip(np.round(np.array([ua, ub, uc]) * 10.0), -32767, 32767).astype(np.int16)
        v_arr = np.clip(np.round(np.array([va, vb, vc]) * 100.0), -32767, 32767).astype(np.int16)
        self.r_u_dm.append(u_arr)
        self.r_v_cm.append(v_arr)
        self.r_surf.append(surf)
        self.r_feat.append(feat)
        self.r_ao.append(np.array(ao, dtype=np.uint8))
        self.r_hw_dm.append(max(1, min(255, hw_dm)))
        if add_collision and (feat & FEAT_OUTER_SKIRT) == 0:
            self.c_tris.append(tri)

    def add_col_quad_up(self, a: np.ndarray, b: np.ndarray, c: np.ndarray, d: np.ndarray) -> None:
        """Emit collision-only quad (CCW looking from +Y for Box3D)."""
        n = np.cross(d - a, b - a)
        if float(n[1]) >= 0.0:
            tris = (np.stack([a, d, c], axis=0), np.stack([a, c, b], axis=0))
        else:
            tris = (np.stack([a, c, d], axis=0), np.stack([a, b, c], axis=0))
        for tri in tris:
            if float(np.linalg.norm(np.cross(tri[1] - tri[0], tri[2] - tri[0]))) >= 1e-6:
                self.c_tris.append(tri)

    def pack_tile_payload(self) -> tuple[bytes, int, int, int, int]:
        if not self.r_tris:
            return b"", 0, 0, 0, 0

        tris = np.stack(self.r_tris, axis=0)
        all_pts = tris.reshape(-1, 3)
        bmin = all_pts.min(axis=0)
        bmax = all_pts.max(axis=0)
        ext = np.maximum(bmax - bmin, 0.1)
        pos_origin = 0.5 * (bmin + bmax)
        pos_scale = np.maximum(1e-4, (ext * 0.501) / 32767.0)

        qpos_all = np.clip(
            np.round((tris - pos_origin[None, None, :]) / pos_scale[None, None, :]),
            -32767, 32767
        ).astype(np.int16)

        v0 = qpos_all[:, 0, :].astype(np.int64)
        v1 = qpos_all[:, 1, :].astype(np.int64)
        v2 = qpos_all[:, 2, :].astype(np.int64)
        cross_q = np.cross(v1 - v0, v2 - v0)
        valid = np.any(cross_q != 0, axis=1)

        u_dm = np.stack(self.r_u_dm, axis=0)[valid]
        v_cm = np.stack(self.r_v_cm, axis=0)[valid]
        surf = np.asarray(self.r_surf, dtype=np.uint8)[valid]
        feat = np.asarray(self.r_feat, dtype=np.uint8)[valid]
        ao = np.stack(self.r_ao, axis=0)[valid]
        hw_dm = np.asarray(self.r_hw_dm, dtype=np.uint8)[valid]
        qpos_all = qpos_all[valid]
        if len(qpos_all) == 0:
            return b"", 0, 0, 0, 0

        deq_tris = pos_origin[None, None, :] + qpos_all.astype(np.float64) * pos_scale[None, None, :]
        cross = np.cross(deq_tris[:, 1] - deq_tris[:, 0], deq_tris[:, 2] - deq_tris[:, 0])
        nlen = np.maximum(1e-9, np.linalg.norm(cross, axis=1, keepdims=True))
        face_norms = cross / nlen
        qnorm_face = cga_builder.encode_oct_normal(face_norms)

        T = len(qpos_all)
        vert_dtype = np.dtype([
            ("qx", "<i2"), ("qy", "<i2"), ("qz", "<i2"),
            ("nx", "i1"), ("ny", "i1"),
            ("u", "<i2"), ("v", "<i2"),
            ("c0", "u1"), ("c1", "u1"), ("c2", "u1"), ("c3", "u1"),
        ])
        recs = np.empty(T * 3, dtype=vert_dtype)
        flat_qpos = qpos_all.reshape(-1, 3)
        flat_qnorm = np.repeat(qnorm_face, 3, axis=0)
        recs["qx"] = flat_qpos[:, 0]
        recs["qy"] = flat_qpos[:, 1]
        recs["qz"] = flat_qpos[:, 2]
        recs["nx"] = flat_qnorm[:, 0]
        recs["ny"] = flat_qnorm[:, 1]
        recs["u"] = u_dm.reshape(-1)
        recs["v"] = v_cm.reshape(-1)
        recs["c0"] = np.repeat(surf, 3)
        recs["c1"] = np.repeat(feat, 3)
        recs["c2"] = ao.reshape(-1)
        recs["c3"] = np.repeat(hw_dm, 3)

        raw_view = recs.view(np.dtype((np.void, 16)))
        _, first_idx, inv = np.unique(raw_view, return_index=True, return_inverse=True)
        order = np.argsort(first_idx)
        remap = np.empty_like(order)
        remap[order] = np.arange(len(order))
        unique_recs = recs[first_idx[order]]
        r_indices = remap[inv].astype("<u2")
        rv_cnt = len(unique_recs)
        ri_cnt = len(r_indices)

        # Collision mesh (top decks + curbs only, quantized 6B per vert)
        if self.c_tris:
            ctris = np.stack(self.c_tris, axis=0)
            cqpos = np.clip(
                np.round((ctris - pos_origin[None, None, :]) / pos_scale[None, None, :]),
                -32767, 32767
            ).astype(np.int16)
            cv0 = cqpos[:, 0, :].astype(np.int64)
            cv1 = cqpos[:, 1, :].astype(np.int64)
            cv2 = cqpos[:, 2, :].astype(np.int64)
            cvalid = np.any(np.cross(cv1 - cv0, cv2 - cv0) != 0, axis=1)
            cqpos = cqpos[cvalid]
            if len(cqpos) > 0:
                c_dtype = np.dtype([("qx", "<i2"), ("qy", "<i2"), ("qz", "<i2")])
                crecs = np.empty(len(cqpos) * 3, dtype=c_dtype)
                flat_c = cqpos.reshape(-1, 3)
                crecs["qx"] = flat_c[:, 0]
                crecs["qy"] = flat_c[:, 1]
                crecs["qz"] = flat_c[:, 2]
                c_view = crecs.view(np.dtype((np.void, 6)))
                _, c_first, c_inv = np.unique(c_view, return_index=True, return_inverse=True)
                c_order = np.argsort(c_first)
                c_remap = np.empty_like(c_order)
                c_remap[c_order] = np.arange(len(c_order))
                unique_crecs = crecs[c_first[c_order]]
                c_indices = c_remap[c_inv].astype("<u2")
                cv_cnt = len(unique_crecs)
                ci_cnt = len(c_indices)
                c_bytes = unique_crecs.tobytes() + c_indices.tobytes()
            else:
                cv_cnt = ci_cnt = 0
                c_bytes = b""
        else:
            cv_cnt = ci_cnt = 0
            c_bytes = b""

        if rv_cnt > 65535 or cv_cnt > 65535:
            raise RuntimeError(f"Tile ({self.tx},{self.tz}) exceeded uint16 vertex limit: rv={rv_cnt}, cv={cv_cnt}")

        hdr = struct.pack(
            "<3f3f",
            float(pos_origin[0]), float(pos_origin[1]), float(pos_origin[2]),
            float(pos_scale[0]), float(pos_scale[1]), float(pos_scale[2]),
        )
        payload = hdr + unique_recs.tobytes() + r_indices.tobytes() + c_bytes
        return payload, rv_cnt, ri_cnt, cv_cnt, ci_cnt


def _emit_quad_up(tb: TileStreetBuilder, a: np.ndarray, b: np.ndarray, c: np.ndarray, d: np.ndarray,
                  ua: float, ub: float, va: float, vb: float,
                  surf: int, feat: int, hw_dm: int,
                  ao_a: int = 235, ao_b: int = 235, add_collision: bool = True) -> None:
    """
    Emit quad with vertices (a=s0,left; b=s0,right; c=s1,right; d=s1,left) oriented CCW looking from +Y.
    Check cross(d-a, b-a).y > 0; if negative, emit flipped winding so face normal always matches geometric face!
    """
    n = np.cross(d - a, b - a)
    if float(n[1]) >= 0.0:
        tb.add_tri_ccw(a, d, c, ua, ub, ub, va, va, vb, surf, feat, hw_dm, (ao_a, ao_a, ao_b), add_collision)
        tb.add_tri_ccw(a, c, b, ua, ub, ua, va, vb, vb, surf, feat, hw_dm, (ao_a, ao_b, ao_b), add_collision)
    else:
        tb.add_tri_ccw(a, c, d, ua, ub, ub, va, vb, va, surf, feat, hw_dm, (ao_a, ao_b, ao_a), add_collision)
        tb.add_tri_ccw(a, b, c, ua, ua, ub, va, vb, vb, surf, feat, hw_dm, (ao_a, ao_b, ao_b), add_collision)


def _emit_quad_oriented(tb: TileStreetBuilder, p00: np.ndarray, p10: np.ndarray, p11: np.ndarray, p01: np.ndarray,
                        out_dir: np.ndarray,
                        u0: float, u1: float, v0: float, v1: float,
                        surf: int, feat: int, hw_dm: int,
                        ao0: int = 220, ao1: int = 220, add_collision: bool = True) -> None:
    n = np.cross(p01 - p00, p11 - p00)
    if float(np.dot(n, out_dir)) >= 0.0:
        tb.add_tri_ccw(p00, p01, p11, u0, u1, u1, v0, v0, v1, surf, feat, hw_dm, (ao0, ao0, ao1), add_collision)
        tb.add_tri_ccw(p00, p11, p10, u0, u1, u0, v0, v1, v1, surf, feat, hw_dm, (ao0, ao1, ao1), add_collision)
    else:
        tb.add_tri_ccw(p00, p11, p01, u0, u1, u1, v0, v1, v0, surf, feat, hw_dm, (ao0, ao1, ao0), add_collision)
        tb.add_tri_ccw(p00, p10, p11, u0, u0, u1, v0, v1, v1, surf, feat, hw_dm, (ao0, ao1, ao1), add_collision)


def _split_polyline_at_s(pts_xz: np.ndarray, split_s: list[float]) -> np.ndarray:
    """Insert exact interpolated vertices at arc-length distances in split_s."""
    if not split_s or len(pts_xz) < 2:
        return pts_xz
    s_targets = sorted(set(s for s in split_s))
    out = [pts_xz[0]]
    s_acc = 0.0
    t_idx = 0
    for i in range(len(pts_xz) - 1):
        a = pts_xz[i]
        b = pts_xz[i + 1]
        seg_l = float(np.hypot(b[0] - a[0], b[1] - a[1]))
        if seg_l <= 1e-6:
            continue
        s_next = s_acc + seg_l
        while t_idx < len(s_targets) and s_targets[t_idx] <= s_next - 1e-3:
            st = s_targets[t_idx]
            if st > s_acc + 1e-3:
                alpha = (st - s_acc) / seg_l
                out.append(a + (b - a) * alpha)
            t_idx += 1
        out.append(b)
        s_acc = s_next
        while t_idx < len(s_targets) and s_targets[t_idx] <= s_acc + 1e-3:
            t_idx += 1
    return np.asarray(out, dtype=np.float64)


def _build_street_strip(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    hm: np.ndarray,
    pts_xz: np.ndarray,
    w_road: float,
    w_sw: float,
    tier_bias: float,
    road_surf: int,
    base_feat: int,
    crosswalk_a: bool,
    crosswalk_b: bool,
    zigzag_ranges: list[tuple[float, float]],
    blue_zone_ranges: list[tuple[float, float]],
    emit_collision: bool = True,
) -> None:
    if len(pts_xz) < 2:
        return
    hw_dm = max(1, min(255, int(round(w_road * 10.0))))

    # Compute cumulative arc length & insert exact 4.0m discrete crosswalk band splits
    segs = np.diff(pts_xz, axis=0)
    seg_lens = np.hypot(segs[:, 0], segs[:, 1])
    keep = np.concatenate([[True], seg_lens > 1e-3])
    pts_xz = pts_xz[keep]
    if len(pts_xz) < 2:
        return

    raw_len = float(np.sum(np.hypot(np.diff(pts_xz[:, 0]), np.diff(pts_xz[:, 1]))))
    cw_a_range: tuple[float, float] | None = None
    cw_b_range: tuple[float, float] | None = None
    if crosswalk_a and raw_len >= 12.0:
        cw_a_range = (2.0, 6.0)
    if crosswalk_b and raw_len >= (16.0 if cw_a_range is not None else 12.0):
        cw_b_range = (raw_len - 6.0, raw_len - 2.0)

    cw_splits: list[float] = []
    if cw_a_range is not None:
        cw_splits.extend(cw_a_range)
    if cw_b_range is not None:
        cw_splits.extend(cw_b_range)
    if cw_splits:
        pts_xz = _split_polyline_at_s(pts_xz, cw_splits)

    n_pts = len(pts_xz)
    tangents = np.zeros((n_pts, 2), dtype=np.float64)
    for i in range(n_pts):
        if i == 0:
            t = pts_xz[1] - pts_xz[0]
        elif i == n_pts - 1:
            t = pts_xz[-1] - pts_xz[-2]
        else:
            t = pts_xz[i + 1] - pts_xz[i - 1]
        l = max(1e-6, float(np.hypot(t[0], t[1])))
        tangents[i] = t / l

    # Right-hand perpendicular in XZ: +Z is South, +X is East -> right of tangent (tx, tz) is (-tz, tx)
    normals_r = np.column_stack([-tangents[:, 1], tangents[:, 0]])

    s_cum = np.zeros(n_pts, dtype=np.float64)
    for i in range(1, n_pts):
        s_cum[i] = s_cum[i - 1] + float(np.hypot(pts_xz[i, 0] - pts_xz[i - 1, 0], pts_xz[i, 1] - pts_xz[i - 1, 1]))
    total_len = float(s_cum[-1])
    if total_len < 0.5:
        return

    # Sample DEM along centerline and both edges
    dem_c = _sample_hm(hm, pts_xz[:, 0], pts_xz[:, 1])
    dem_l = _sample_hm(hm, pts_xz[:, 0] - normals_r[:, 0] * w_road, pts_xz[:, 1] - normals_r[:, 1] * w_road)
    dem_r = _sample_hm(hm, pts_xz[:, 0] + normals_r[:, 0] * w_road, pts_xz[:, 1] + normals_r[:, 1] * w_road)
    y_raw = np.maximum(dem_c, 0.5 * (dem_l + dem_r))

    # Gentle 3-tap smoothing on longitudinal y_raw while never sinking below dem_c
    y_smooth = y_raw.copy()
    if n_pts >= 3:
        y_smooth[1:-1] = np.maximum(dem_c[1:-1], 0.25 * y_raw[:-2] + 0.50 * y_raw[1:-1] + 0.25 * y_raw[2:])

    y_gut = y_smooth + GUTTER_CLEAR_M + tier_bias
    y_crn = y_gut + CROWN_M
    y_sw = y_gut + CURB_RISE_M

    outer_w = w_road + (0.04 + w_sw if w_sw > 0.05 else 0.0)
    dem_out_l = _sample_hm(hm, pts_xz[:, 0] - normals_r[:, 0] * (outer_w + 0.12), pts_xz[:, 1] - normals_r[:, 1] * (outer_w + 0.12))
    dem_out_r = _sample_hm(hm, pts_xz[:, 0] + normals_r[:, 0] * (outer_w + 0.12), pts_xz[:, 1] + normals_r[:, 1] * (outer_w + 0.12))

    # Build each segment and assign to tile(s) cleanly by segment midpoint (short <=4.5m steps keep tile alignment tight)
    for i in range(n_pts - 1):
        s0 = float(s_cum[i])
        s1 = float(s_cum[i + 1])
        s_mid = 0.5 * (s0 + s1)
        mid_x = 0.5 * float(pts_xz[i, 0] + pts_xz[i + 1, 0])
        mid_z = 0.5 * float(pts_xz[i, 1] + pts_xz[i + 1, 1])
        if abs(mid_x) > HALF_EXTENT_M or abs(mid_z) > HALF_EXTENT_M:
            continue
        tx = max(0, min(TILE_GRID - 1, int(math.floor((mid_x + HALF_EXTENT_M) / TILE_SIZE_M))))
        tz = max(0, min(TILE_GRID - 1, int(math.floor((mid_z + HALF_EXTENT_M) / TILE_SIZE_M))))
        tb = tiles[(tx, tz)]

        # Wrap u cleanly within int16 dm range [0..3000m]
        u0 = s0 % 3000.0
        u1 = u0 + (s1 - s0)

        seg_feat = base_feat
        if cw_a_range is not None and s0 >= cw_a_range[0] - 1e-3 and s1 <= cw_a_range[1] + 1e-3:
            seg_feat = (seg_feat | FEAT_CROSSWALK_A) & ~FEAT_DASHED_CENTERLINE
            u0 = s0 - cw_a_range[0]
            u1 = s1 - cw_a_range[0]
        elif cw_b_range is not None and s0 >= cw_b_range[0] - 1e-3 and s1 <= cw_b_range[1] + 1e-3:
            seg_feat = (seg_feat | FEAT_CROSSWALK_B) & ~FEAT_DASHED_CENTERLINE
            u0 = cw_b_range[1] - s0
            u1 = cw_b_range[1] - s1
        for zs0, zs1 in zigzag_ranges:
            if s1 >= zs0 and s0 <= zs1:
                seg_feat |= FEAT_BUS_ZIGZAG
                break
        if (seg_feat & (FEAT_CROSSWALK_A | FEAT_CROSSWALK_B | FEAT_BUS_ZIGZAG)) == 0:
            for bs0, bs1 in blue_zone_ranges:
                if s1 >= bs0 and s0 <= bs1:
                    seg_feat |= FEAT_BLUE_ZONE
                    break

        p0, p1 = pts_xz[i], pts_xz[i + 1]
        nr0, nr1 = normals_r[i], normals_r[i + 1]

        def pt(base_xz: np.ndarray, nr: np.ndarray, lat: float, y: float) -> np.ndarray:
            return np.array([base_xz[0] + nr[0] * lat, y, base_xz[1] + nr[1] * lat], dtype=np.float64)

        # Carriageway: left gutter -> center crown -> right gutter
        c0 = pt(p0, nr0, 0.0, float(y_crn[i]))
        c1 = pt(p1, nr1, 0.0, float(y_crn[i + 1]))
        gl0 = pt(p0, nr0, -w_road, float(y_gut[i]))
        gl1 = pt(p1, nr1, -w_road, float(y_gut[i + 1]))
        gr0 = pt(p0, nr0, +w_road, float(y_gut[i]))
        gr1 = pt(p1, nr1, +w_road, float(y_gut[i + 1]))

        _emit_quad_up(tb, gl0, c0, c1, gl1, u0, u1, -w_road, 0.0, road_surf, seg_feat, hw_dm, ao_a=205, ao_b=248, add_collision=False)
        _emit_quad_up(tb, c0, gr0, gr1, c1, u0, u1, 0.0, +w_road, road_surf, seg_feat, hw_dm, ao_a=248, ao_b=205, add_collision=False)
        # Simplified collision carriageway (single quad, half the triangle count)
        if emit_collision:
            tb.add_col_quad_up(gl0, gr0, gr1, gl1)

        if w_sw > 0.05:
            cw_off = w_road + 0.04
            sw_off = w_road + 0.04 + w_sw
            cl_top0 = pt(p0, nr0, -cw_off, float(y_sw[i]))
            cl_top1 = pt(p1, nr1, -cw_off, float(y_sw[i + 1]))
            cr_top0 = pt(p0, nr0, +cw_off, float(y_sw[i]))
            cr_top1 = pt(p1, nr1, +cw_off, float(y_sw[i + 1]))

            # Left & right vertical granite curb faces (0.12m rise visual; collision uses gentle sloped bevel below)
            _emit_quad_oriented(
                tb, gl0, cl_top0, cl_top1, gl1,
                np.array([nr0[0], 0.15, nr0[1]]),
                u0, u1, -w_road, -cw_off, SURF_GRANITE_CURB, 0, hw_dm, ao0=180, ao1=235, add_collision=False,
            )
            _emit_quad_oriented(
                tb, cr_top0, gr0, gr1, cr_top1,
                np.array([-nr0[0], 0.15, -nr0[1]]),
                u0, u1, +cw_off, +w_road, SURF_GRANITE_CURB, 0, hw_dm, ao0=235, ao1=180, add_collision=False,
            )

            # Sidewalks
            sl_out0 = pt(p0, nr0, -sw_off, float(y_sw[i]))
            sl_out1 = pt(p1, nr1, -sw_off, float(y_sw[i + 1]))
            sr_out0 = pt(p0, nr0, +sw_off, float(y_sw[i]))
            sr_out1 = pt(p1, nr1, +sw_off, float(y_sw[i + 1]))
            _emit_quad_up(tb, sl_out0, cl_top0, cl_top1, sl_out1, u0, u1, -sw_off, -cw_off, SURF_SIDEWALK_GRANITE, 0, hw_dm, ao_a=225, ao_b=242, add_collision=False)
            _emit_quad_up(tb, cr_top0, sr_out0, sr_out1, cr_top1, u0, u1, +cw_off, +sw_off, SURF_SIDEWALK_GRANITE, 0, hw_dm, ao_a=242, ao_b=225, add_collision=False)

            # Collision-only gentle ~16-deg curb bevel + sidewalk deck (walkers step +0.12m; wheeled chassis roll smoothly)
            if emit_collision:
                ramp_off = min(w_road + 0.42, w_road + 0.04 + w_sw * 0.55)
                cl_ramp0 = pt(p0, nr0, -ramp_off, float(y_sw[i]))
                cl_ramp1 = pt(p1, nr1, -ramp_off, float(y_sw[i + 1]))
                cr_ramp0 = pt(p0, nr0, +ramp_off, float(y_sw[i]))
                cr_ramp1 = pt(p1, nr1, +ramp_off, float(y_sw[i + 1]))
                tb.add_col_quad_up(cl_ramp0, gl0, gl1, cl_ramp1)
                tb.add_col_quad_up(sl_out0, cl_ramp0, cl_ramp1, sl_out1)
                tb.add_col_quad_up(gr0, cr_ramp0, cr_ramp1, gr1)
                tb.add_col_quad_up(cr_ramp0, sr_out0, sr_out1, cr_ramp1)

            # Outer skirts (excluded from collision!)
            sk_l0 = pt(p0, nr0, -(sw_off + 0.14), min(float(y_sw[i]) - SKIRT_DROP_M, float(dem_out_l[i]) - 0.25))
            sk_l1 = pt(p1, nr1, -(sw_off + 0.14), min(float(y_sw[i + 1]) - SKIRT_DROP_M, float(dem_out_l[i + 1]) - 0.25))
            sk_r0 = pt(p0, nr0, +(sw_off + 0.14), min(float(y_sw[i]) - SKIRT_DROP_M, float(dem_out_r[i]) - 0.25))
            sk_r1 = pt(p1, nr1, +(sw_off + 0.14), min(float(y_sw[i + 1]) - SKIRT_DROP_M, float(dem_out_r[i + 1]) - 0.25))
            _emit_quad_oriented(
                tb, sk_l0, sl_out0, sl_out1, sk_l1,
                np.array([-nr0[0], 0.2, -nr0[1]]),
                u0, u1, -(sw_off + 0.14), -sw_off, SURF_SIDEWALK_GRANITE, FEAT_OUTER_SKIRT, hw_dm, ao0=155, ao1=215, add_collision=False,
            )
            _emit_quad_oriented(
                tb, sr_out0, sk_r0, sk_r1, sr_out1,
                np.array([nr0[0], 0.2, nr0[1]]),
                u0, u1, +sw_off, +(sw_off + 0.14), SURF_SIDEWALK_GRANITE, FEAT_OUTER_SKIRT, hw_dm, ao0=215, ao1=155, add_collision=False,
            )
        else:
            # No sidewalk (narrow street / Autobahn / link): outer skirt directly off road edge
            sk_l0 = pt(p0, nr0, -(w_road + 0.18), min(float(y_gut[i]) - SKIRT_DROP_M, float(dem_out_l[i]) - 0.25))
            sk_l1 = pt(p1, nr1, -(w_road + 0.18), min(float(y_gut[i + 1]) - SKIRT_DROP_M, float(dem_out_l[i + 1]) - 0.25))
            sk_r0 = pt(p0, nr0, +(w_road + 0.18), min(float(y_gut[i]) - SKIRT_DROP_M, float(dem_out_r[i]) - 0.25))
            sk_r1 = pt(p1, nr1, +(w_road + 0.18), min(float(y_gut[i + 1]) - SKIRT_DROP_M, float(dem_out_r[i + 1]) - 0.25))
            _emit_quad_oriented(
                tb, sk_l0, gl0, gl1, sk_l1,
                np.array([-nr0[0], 0.2, -nr0[1]]),
                u0, u1, -(w_road + 0.18), -w_road, road_surf, FEAT_OUTER_SKIRT, hw_dm, ao0=155, ao1=205, add_collision=False,
            )
            _emit_quad_oriented(
                tb, gr0, sk_r0, sk_r1, gr1,
                np.array([nr0[0], 0.2, nr0[1]]),
                u0, u1, +w_road, +(w_road + 0.18), road_surf, FEAT_OUTER_SKIRT, hw_dm, ao0=205, ao1=155, add_collision=False,
            )


def _build_street_strip_col_only(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    hm: np.ndarray,
    pts_xz: np.ndarray,
    w_road: float,
    w_sw: float,
    tier_bias: float,
) -> None:
    if len(pts_xz) < 2:
        return
    segs = np.diff(pts_xz, axis=0)
    seg_lens = np.hypot(segs[:, 0], segs[:, 1])
    keep = np.concatenate([[True], seg_lens > 1e-3])
    pts_xz = pts_xz[keep]
    n_pts = len(pts_xz)
    if n_pts < 2:
        return

    tangents = np.zeros((n_pts, 2), dtype=np.float64)
    for i in range(n_pts):
        t = pts_xz[1] - pts_xz[0] if i == 0 else (pts_xz[-1] - pts_xz[-2] if i == n_pts - 1 else pts_xz[i + 1] - pts_xz[i - 1])
        l = max(1e-6, float(np.hypot(t[0], t[1])))
        tangents[i] = t / l
    normals_r = np.column_stack([-tangents[:, 1], tangents[:, 0]])

    dem_c = _sample_hm(hm, pts_xz[:, 0], pts_xz[:, 1])
    dem_l = _sample_hm(hm, pts_xz[:, 0] - normals_r[:, 0] * w_road, pts_xz[:, 1] - normals_r[:, 1] * w_road)
    dem_r = _sample_hm(hm, pts_xz[:, 0] + normals_r[:, 0] * w_road, pts_xz[:, 1] + normals_r[:, 1] * w_road)
    y_raw = np.maximum(dem_c, 0.5 * (dem_l + dem_r))
    y_smooth = y_raw.copy()
    if n_pts >= 3:
        y_smooth[1:-1] = np.maximum(dem_c[1:-1], 0.25 * y_raw[:-2] + 0.50 * y_raw[1:-1] + 0.25 * y_raw[2:])

    y_gut = y_smooth + GUTTER_CLEAR_M + tier_bias
    y_sw = y_gut + CURB_RISE_M

    def pt(base_xz: np.ndarray, nr: np.ndarray, lat: float, y: float) -> np.ndarray:
        return np.array([base_xz[0] + nr[0] * lat, y, base_xz[1] + nr[1] * lat], dtype=np.float64)

    for i in range(n_pts - 1):
        mid_x = 0.5 * float(pts_xz[i, 0] + pts_xz[i + 1, 0])
        mid_z = 0.5 * float(pts_xz[i, 1] + pts_xz[i + 1, 1])
        if abs(mid_x) > HALF_EXTENT_M or abs(mid_z) > HALF_EXTENT_M:
            continue
        tx = max(0, min(TILE_GRID - 1, int(math.floor((mid_x + HALF_EXTENT_M) / TILE_SIZE_M))))
        tz = max(0, min(TILE_GRID - 1, int(math.floor((mid_z + HALF_EXTENT_M) / TILE_SIZE_M))))
        tb = tiles[(tx, tz)]

        p0, p1 = pts_xz[i], pts_xz[i + 1]
        nr0, nr1 = normals_r[i], normals_r[i + 1]
        gl0 = pt(p0, nr0, -w_road, float(y_gut[i]))
        gl1 = pt(p1, nr1, -w_road, float(y_gut[i + 1]))
        gr0 = pt(p0, nr0, +w_road, float(y_gut[i]))
        gr1 = pt(p1, nr1, +w_road, float(y_gut[i + 1]))
        tb.add_col_quad_up(gl0, gr0, gr1, gl1)

        if w_sw > 0.05:
            cw_off = w_road + 0.04
            sw_off = cw_off + w_sw
            ramp_off = min(w_road + 0.42, cw_off + w_sw * 0.55)
            cl_ramp0 = pt(p0, nr0, -ramp_off, float(y_sw[i]))
            cl_ramp1 = pt(p1, nr1, -ramp_off, float(y_sw[i + 1]))
            cr_ramp0 = pt(p0, nr0, +ramp_off, float(y_sw[i]))
            cr_ramp1 = pt(p1, nr1, +ramp_off, float(y_sw[i + 1]))
            sl_out0 = pt(p0, nr0, -sw_off, float(y_sw[i]))
            sl_out1 = pt(p1, nr1, -sw_off, float(y_sw[i + 1]))
            sr_out0 = pt(p0, nr0, +sw_off, float(y_sw[i]))
            sr_out1 = pt(p1, nr1, +sw_off, float(y_sw[i + 1]))
            tb.add_col_quad_up(cl_ramp0, gl0, gl1, cl_ramp1)
            tb.add_col_quad_up(sl_out0, cl_ramp0, cl_ramp1, sl_out1)
            tb.add_col_quad_up(gr0, cr_ramp0, cr_ramp1, gr1)
            tb.add_col_quad_up(cr_ramp0, sr_out0, sr_out1, cr_ramp1)


def _build_rail_strip(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    hm: np.ndarray,
    pts_xz: np.ndarray,
    emit_collision: bool = True,
) -> None:
    if len(pts_xz) < 2:
        return
    pts_xz = _resample_polyline(pts_xz, 5.0)
    n_pts = len(pts_xz)
    if n_pts < 2:
        return

    tangents = np.zeros((n_pts, 2), dtype=np.float64)
    for i in range(n_pts):
        t = pts_xz[min(n_pts - 1, i + 1)] - pts_xz[max(0, i - 1)]
        l = max(1e-6, float(np.hypot(t[0], t[1])))
        tangents[i] = t / l
    normals_r = np.column_stack([-tangents[:, 1], tangents[:, 0]])

    s_cum = np.zeros(n_pts, dtype=np.float64)
    for i in range(1, n_pts):
        s_cum[i] = s_cum[i - 1] + float(np.hypot(pts_xz[i, 0] - pts_xz[i - 1, 0], pts_xz[i, 1] - pts_xz[i - 1, 1]))

    dem_c = _sample_hm(hm, pts_xz[:, 0], pts_xz[:, 1])
    y_ballast = dem_c + 0.12
    y_track = dem_c + 0.18
    y_skirt = dem_c - 0.25

    w_track = 1.15
    w_bal = 2.35
    hw_dm = 24

    for i in range(n_pts - 1):
        mid_x = 0.5 * float(pts_xz[i, 0] + pts_xz[i + 1, 0])
        mid_z = 0.5 * float(pts_xz[i, 1] + pts_xz[i + 1, 1])
        if abs(mid_x) > HALF_EXTENT_M or abs(mid_z) > HALF_EXTENT_M:
            continue
        tx = max(0, min(TILE_GRID - 1, int(math.floor((mid_x + HALF_EXTENT_M) / TILE_SIZE_M))))
        tz = max(0, min(TILE_GRID - 1, int(math.floor((mid_z + HALF_EXTENT_M) / TILE_SIZE_M))))
        tb = tiles[(tx, tz)]

        u0 = float(s_cum[i]) % 3000.0
        u1 = u0 + float(s_cum[i + 1] - s_cum[i])
        p0, p1 = pts_xz[i], pts_xz[i + 1]
        nr0, nr1 = normals_r[i], normals_r[i + 1]

        def pt(base_xz: np.ndarray, nr: np.ndarray, lat: float, y: float) -> np.ndarray:
            return np.array([base_xz[0] + nr[0] * lat, y, base_xz[1] + nr[1] * lat], dtype=np.float64)

        tl0 = pt(p0, nr0, -w_track, float(y_track[i]))
        tl1 = pt(p1, nr1, -w_track, float(y_track[i + 1]))
        tr0 = pt(p0, nr0, +w_track, float(y_track[i]))
        tr1 = pt(p1, nr1, +w_track, float(y_track[i + 1]))
        _emit_quad_up(tb, tl0, tr0, tr1, tl1, u0, u1, -w_track, +w_track, SURF_STEEL_RAIL_TIMBER, 0, hw_dm, ao_a=235, ao_b=235, add_collision=False)

        bl0 = pt(p0, nr0, -w_bal, float(y_ballast[i]))
        bl1 = pt(p1, nr1, -w_bal, float(y_ballast[i + 1]))
        br0 = pt(p0, nr0, +w_bal, float(y_ballast[i]))
        br1 = pt(p1, nr1, +w_bal, float(y_ballast[i + 1]))
        _emit_quad_up(tb, bl0, tl0, tl1, bl1, u0, u1, -w_bal, -w_track, SURF_RAIL_BALLAST, 0, hw_dm, ao_a=210, ao_b=230, add_collision=False)
        _emit_quad_up(tb, tr0, br0, br1, tr1, u0, u1, +w_track, +w_bal, SURF_RAIL_BALLAST, 0, hw_dm, ao_a=230, ao_b=210, add_collision=False)
        if emit_collision:
            tb.add_col_quad_up(bl0, br0, br1, bl1)

        skl0 = pt(p0, nr0, -(w_bal + 0.35), float(y_skirt[i]))
        skl1 = pt(p1, nr1, -(w_bal + 0.35), float(y_skirt[i + 1]))
        skr0 = pt(p0, nr0, +(w_bal + 0.35), float(y_skirt[i]))
        skr1 = pt(p1, nr1, +(w_bal + 0.35), float(y_skirt[i + 1]))
        _emit_quad_oriented(tb, skl0, bl0, bl1, skl1, np.array([-nr0[0], 0.3, -nr0[1]]), u0, u1, -(w_bal + 0.35), -w_bal, SURF_RAIL_BALLAST, FEAT_OUTER_SKIRT, hw_dm, ao0=165, ao1=210, add_collision=False)
        _emit_quad_oriented(tb, br0, skr0, skr1, br1, np.array([nr0[0], 0.3, nr0[1]]), u0, u1, +w_bal, +(w_bal + 0.35), SURF_RAIL_BALLAST, FEAT_OUTER_SKIRT, hw_dm, ao0=210, ao1=165, add_collision=False)


def _build_rail_strip_col_only(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    hm: np.ndarray,
    pts_xz: np.ndarray,
) -> None:
    if len(pts_xz) < 2:
        return
    segs = np.diff(pts_xz, axis=0)
    seg_lens = np.hypot(segs[:, 0], segs[:, 1])
    keep = np.concatenate([[True], seg_lens > 1e-3])
    pts_xz = pts_xz[keep]
    n_pts = len(pts_xz)
    if n_pts < 2:
        return

    tangents = np.zeros((n_pts, 2), dtype=np.float64)
    for i in range(n_pts):
        t = pts_xz[min(n_pts - 1, i + 1)] - pts_xz[max(0, i - 1)]
        l = max(1e-6, float(np.hypot(t[0], t[1])))
        tangents[i] = t / l
    normals_r = np.column_stack([-tangents[:, 1], tangents[:, 0]])

    dem_c = _sample_hm(hm, pts_xz[:, 0], pts_xz[:, 1])
    y_ballast = dem_c + 0.12
    w_bal = 2.35

    def pt(base_xz: np.ndarray, nr: np.ndarray, lat: float, y: float) -> np.ndarray:
        return np.array([base_xz[0] + nr[0] * lat, y, base_xz[1] + nr[1] * lat], dtype=np.float64)

    for i in range(n_pts - 1):
        mid_x = 0.5 * float(pts_xz[i, 0] + pts_xz[i + 1, 0])
        mid_z = 0.5 * float(pts_xz[i, 1] + pts_xz[i + 1, 1])
        if abs(mid_x) > HALF_EXTENT_M or abs(mid_z) > HALF_EXTENT_M:
            continue
        tx = max(0, min(TILE_GRID - 1, int(math.floor((mid_x + HALF_EXTENT_M) / TILE_SIZE_M))))
        tz = max(0, min(TILE_GRID - 1, int(math.floor((mid_z + HALF_EXTENT_M) / TILE_SIZE_M))))
        tb = tiles[(tx, tz)]

        p0, p1 = pts_xz[i], pts_xz[i + 1]
        nr0, nr1 = normals_r[i], normals_r[i + 1]
        bl0 = pt(p0, nr0, -w_bal, float(y_ballast[i]))
        bl1 = pt(p1, nr1, -w_bal, float(y_ballast[i + 1]))
        br0 = pt(p0, nr0, +w_bal, float(y_ballast[i]))
        br1 = pt(p1, nr1, +w_bal, float(y_ballast[i + 1]))
        tb.add_col_quad_up(bl0, br0, br1, bl1)


def _build_stade_pitch_overlay(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    pitch_poly: Polygon | None,
    pitch_top_y: float,
) -> None:
    if pitch_poly is None:
        return
    rect = pitch_poly.minimum_rotated_rectangle
    coords = np.asarray(rect.exterior.coords, dtype=np.float64)[:4]
    e0 = coords[1] - coords[0]
    e1 = coords[2] - coords[1]
    l0 = float(np.linalg.norm(e0))
    l1 = float(np.linalg.norm(e1))
    if l0 >= l1:
        u_dir = e0 / max(1e-6, l0)
        v_dir = e1 / max(1e-6, l1)
        len_u, len_v = l0, l1
    else:
        u_dir = e1 / max(1e-6, l1)
        v_dir = -e0 / max(1e-6, l0)
        len_u, len_v = l1, l0

    # Standard Swiss Super League pitch inside the Stade turf polygon (105m x 68m max)
    half_l = min(52.5, 0.44 * len_u)
    half_w = min(34.0, 0.44 * len_v)
    center = np.array([pitch_poly.centroid.x, pitch_poly.centroid.y], dtype=np.float64)
    y = pitch_top_y + 0.03

    nu, nv = 20, 14
    us = np.linspace(-half_l, half_l, nu + 1)
    vs = np.linspace(-half_w, half_w, nv + 1)
    hw_dm = max(1, min(255, int(round(half_w * 10.0))))

    for iu in range(nu):
        for iv in range(nv):
            u0, u1 = float(us[iu]), float(us[iu + 1])
            v0, v1 = float(vs[iv]), float(vs[iv + 1])
            p00_xz = center + u_dir * u0 + v_dir * v0
            p10_xz = center + u_dir * u0 + v_dir * v1
            p11_xz = center + u_dir * u1 + v_dir * v1
            p01_xz = center + u_dir * u1 + v_dir * v0
            mid_xz = 0.25 * (p00_xz + p10_xz + p11_xz + p01_xz)
            tx = max(0, min(TILE_GRID - 1, int(math.floor((float(mid_xz[0]) + HALF_EXTENT_M) / TILE_SIZE_M))))
            tz = max(0, min(TILE_GRID - 1, int(math.floor((float(mid_xz[1]) + HALF_EXTENT_M) / TILE_SIZE_M))))
            tb = tiles[(tx, tz)]
            _emit_quad_up(
                tb,
                np.array([p00_xz[0], y, p00_xz[1]]),
                np.array([p10_xz[0], y, p10_xz[1]]),
                np.array([p11_xz[0], y, p11_xz[1]]),
                np.array([p01_xz[0], y, p01_xz[1]]),
                u0 + half_l, u1 + half_l, v0, v1,
                SURF_STADIUM_PITCH_MARKINGS, 0, hw_dm, ao_a=245, ao_b=245, add_collision=False,
            )


def _read_cga_landmarks(cga_bin_path: Path):
    """Return (landmarks, padded_bldg_boxes, raw_bldg_boxes, bldg_zones) from buildings_cga.bin."""
    raw = cga_bin_path.read_bytes()
    magic, ver, bldg_cnt, zone_cnt, tg = struct.unpack_from("<4sIIII", raw, 0)
    assert magic == b"RCGB" and ver == 1
    body = zlib.decompress(raw[64:])
    str_off = bldg_cnt * 64 + zone_cnt * 44
    str_len = struct.unpack_from("<I", body, str_off)[0]
    str_bytes = body[str_off + 4 : str_off + 4 + str_len]

    landmarks: dict[str, tuple[float, float, float, float, float, float]] = {}
    all_boxes: list[Polygon] = []
    raw_boxes: list[Polygon] = []
    bldg_zones: list[tuple[float, float, float, float, float, float]] = []
    for i in range(bldg_cnt):
        off = i * 64
        _, _, _, _, _, _, zcnt, first_z, _ = struct.unpack_from("<HBBBBBBII", body, off)
        bmin = struct.unpack_from("<3f", body, off + 16)
        bmax = struct.unpack_from("<3f", body, off + 28)
        noff, nlen = struct.unpack_from("<IH", body, off + 56)
        name = str_bytes[noff:noff + nlen].decode("utf-8", "replace") if noff != 0xFFFFFFFF else ""
        if name:
            landmarks[name] = (*bmin, *bmax)
        # Skip Pont de Chandoline elevated spans for clearance; dry-stone walls & buildings keep clearance
        if not name.startswith("Pont de Chandoline"):
            all_boxes.append(shp_box(bmin[0] - 0.5, bmin[2] - 0.5, bmax[0] + 0.5, bmax[2] + 0.5))
            raw_boxes.append(shp_box(bmin[0], bmin[2], bmax[0], bmax[2]))
        for zi in range(first_z, first_z + zcnt):
            zoff = bldg_cnt * 64 + zi * 44
            _, _, _, _, _, _, _, zminx, zminy, zminz, zmaxx, zmaxy, zmaxz = struct.unpack_from("<QBBBBff3f3f", body, zoff)
            bldg_zones.append((zminx, zminy, zminz, zmaxx, zmaxy, zmaxz))
    return landmarks, all_boxes, raw_boxes, bldg_zones


def main() -> None:
    parser = argparse.ArgumentParser(description="Bake Sion Cut 13e-2 streets (RSTR), tracks (RDTK), and props/flags (RDPR).")
    parser.add_argument("--repo-root", default=str(Path(__file__).resolve().parents[3]))
    parser.add_argument("--cache-dir", default=os.path.join(os.environ.get("TEMP", "/tmp"), "sion-cache"))
    args = parser.parse_args()

    repo_root = Path(args.repo_root).resolve()
    out_dir = repo_root / "assets" / "maps" / "sion"
    cache_dir = Path(args.cache_dir)

    meta = json.loads((out_dir / "metadata.json").read_text(encoding="utf-8"))
    cE = float(meta["centerE"])
    cN = float(meta["centerN"])
    base_elev = float(meta["baseElevationM"])
    e0, n0 = cE - HALF_EXTENT_M, cN - HALF_EXTENT_M
    e1, n1 = cE + HALF_EXTENT_M, cN + HALF_EXTENT_M
    bbox = (e0, n0, e1, n1)
    arena_box = shp_box(-HALF_EXTENT_M, -HALF_EXTENT_M, HALF_EXTENT_M, HALF_EXTENT_M)

    hm = bake_sion.load_heightmap_u16z(out_dir / meta.get("heightmapFile", "heightmap_05m.u16z"))
    tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
    if not tlm_gdb.exists():
        raise FileNotFoundError(f"Missing swissTLM3D GDB at {tlm_gdb}")

    landmarks, bldg_boxes, raw_bldg_boxes, bldg_zones = _read_cga_landmarks(out_dir / "buildings_cga.bin")
    bldg_tree = STRtree(bldg_boxes)
    raw_bldg_tree = STRtree(raw_bldg_boxes)

    # 1. Read TLM_NUTZUNGSAREAL (Reben vineyards)
    m_na, _, wkb_na, tbl_na = pyogrio.raw.read(str(tlm_gdb), layer="TLM_NUTZUNGSAREAL", bbox=bbox, columns=["OBJEKTART"])
    io_na = list(m_na["fields"]).index("OBJEKTART")
    reben_polys: list[Polygon] = []
    for i in range(len(wkb_na)):
        if int(tbl_na[io_na][i]) == 17:
            g = shp_wkb.loads(wkb_na[i])
            for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
                p = shapely.force_2d(shapely.affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0).intersection(arena_box)
                if not p.is_empty and p.area > 50.0:
                    if hasattr(p, "geoms"):
                        reben_polys.extend([gg for gg in p.geoms if isinstance(gg, Polygon) and gg.area > 50.0])
                    elif isinstance(p, Polygon):
                        reben_polys.append(p)
    reben_tree = STRtree(reben_polys) if reben_polys else None

    # 2. Read TLM_HALTESTELLE (1 Bahn + 62 Bus stops)
    m_hs, _, wkb_hs, tbl_hs = pyogrio.raw.read(str(tlm_gdb), layer="TLM_HALTESTELLE", bbox=bbox, columns=["OBJEKTART", "NAME"])
    f_hs = list(m_hs["fields"])
    io_hs, in_hs = f_hs.index("OBJEKTART"), f_hs.index("NAME")
    bus_stops: list[tuple[float, float, str]] = []
    for i in range(len(wkb_hs)):
        g = shp_wkb.loads(wkb_hs[i])
        pt = shapely.force_2d(g)
        x = float(pt.x - cE)
        z = float(-(pt.y - cN))
        if abs(x) <= HALF_EXTENT_M - 4.0 and abs(z) <= HALF_EXTENT_M - 4.0:
            if int(tbl_hs[io_hs][i]) == 1:
                bus_stops.append((x, z, str(tbl_hs[in_hs][i] or "")))

    # 3. Read TLM_SPORTBAUTE_PLY (Stade pitch)
    m_sp, _, wkb_sp, tbl_sp = pyogrio.raw.read(str(tlm_gdb), layer="TLM_SPORTBAUTE_PLY", bbox=bbox, columns=["OBJEKTART"])
    stade_pitch: Polygon | None = None
    for i in range(len(wkb_sp)):
        g = shp_wkb.loads(wkb_sp[i])
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            p = shapely.force_2d(shapely.affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0)
            c = p.centroid
            if 950.0 <= c.x <= 1080.0 and -220.0 <= c.y <= -100.0 and p.area >= 5000.0:
                stade_pitch = p
                break

    # 4. Read TLM_EISENBAHN
    m_eb, _, wkb_eb, tbl_eb = pyogrio.raw.read(str(tlm_gdb), layer="TLM_EISENBAHN", bbox=bbox, columns=["KUNSTBAUTE"])
    ik_eb = list(m_eb["fields"]).index("KUNSTBAUTE")
    rail_lines: list[np.ndarray] = []
    for i in range(len(wkb_eb)):
        if int(tbl_eb[ik_eb][i]) == 1000:
            continue
        g = shp_wkb.loads(wkb_eb[i])
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            ls = shapely.force_2d(shapely.affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).intersection(arena_box)
            for seg in (list(ls.geoms) if hasattr(ls, "geoms") else [ls]):
                if isinstance(seg, LineString) and seg.length >= 2.0:
                    rail_lines.append(np.asarray(seg.coords, dtype=np.float64))

    # 5. Read TLM_STRASSE and partition into Urban Built Streets vs Hillside Track Brushes
    m_st, _, wkb_st, tbl_st = pyogrio.raw.read(
        str(tlm_gdb), layer="TLM_STRASSE", bbox=bbox, columns=["OBJEKTART", "KUNSTBAUTE", "BELAGSART", "STRASSENNAME", "NAME"]
    )
    f_st = list(m_st["fields"])
    io_st = f_st.index("OBJEKTART")
    ik_st = f_st.index("KUNSTBAUTE")
    ib_st = f_st.index("BELAGSART")
    isn_st = f_st.index("STRASSENNAME")
    in_st = f_st.index("NAME")

    urban_records: list[tuple[int, int, str, np.ndarray]] = []
    track_records: list[tuple[int, int, np.ndarray]] = []
    endpoint_degree: dict[tuple[int, int], int] = defaultdict(int)
    road_track_geoms: list[LineString] = []
    road_carriageway_geoms: list[tuple[LineString, float]] = []

    for i in range(len(wkb_st)):
        obj = int(tbl_st[io_st][i])
        kun = int(tbl_st[ik_st][i])
        bel = int(tbl_st[ib_st][i])
        name = str(tbl_st[isn_st][i] or tbl_st[in_st][i] or "")

        # Exclude tunnels (kun == 1000) and bridges (kun in 200..600)
        if kun == 1000 or (200 <= kun <= 600):
            continue

        g = shp_wkb.loads(wkb_st[i])
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            ls = shapely.force_2d(shapely.affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).intersection(arena_box)
            for seg in (list(ls.geoms) if hasattr(ls, "geoms") else [ls]):
                if not isinstance(seg, LineString) or seg.length < 1.5:
                    continue
                road_track_geoms.append(seg)
                hw_seg = ROAD_SPECS[obj][0] if obj in ROAD_SPECS else 1.5
                road_carriageway_geoms.append((seg, hw_seg))
                coords = np.asarray(seg.coords, dtype=np.float64)

                # Partition rule:
                # 1) BELAGSART == 200 (Natur) -> GradedTrack
                # 2) Narrow paths (obj in 15, 16) inside Reben OR hillside (dem_y > 14m) -> GradedTrack
                # 3) Paved roads/plazas/ramps (obj in ROAD_SPECS) -> Urban Built Streets (RSTR)
                if bel == 200:
                    track_records.append((obj, bel, coords))
                elif obj in (15, 16):
                    mid_pt = seg.interpolate(0.5, normalized=True)
                    my = _sample_hm_scalar(hm, mid_pt.x, mid_pt.y)
                    in_reben = bool(reben_tree is not None and any(reben_polys[idx].contains(mid_pt) for idx in reben_tree.query(mid_pt)))
                    if in_reben or my > 14.0:
                        track_records.append((obj, bel, coords))
                elif obj in ROAD_SPECS and (bel == 100 or obj == 4):
                    simp = seg.simplify(0.35, preserve_topology=True)
                    sc = np.asarray(simp.coords, dtype=np.float64)
                    if len(sc) >= 2:
                        urban_records.append((obj, kun, name, sc))
                        a_key = (int(round(sc[0, 0] * 2.0)), int(round(sc[0, 1] * 2.0)))
                        b_key = (int(round(sc[-1, 0] * 2.0)), int(round(sc[-1, 1] * 2.0)))
                        endpoint_degree[a_key] += 1
                        endpoint_degree[b_key] += 1

    # Snap bus stops to nearest urban street segment for BusZigzag + PostAutoShelter placement
    urban_lines = [LineString(rec[3]) for rec in urban_records]
    urban_tree = STRtree(urban_lines)
    street_zigzags: dict[int, list[tuple[float, float]]] = defaultdict(list)
    shelter_placements: list[tuple[float, float, float, float]] = []  # (x, y, z, yaw)

    for bx, bz, bname in bus_stops:
        p = Point(bx, bz)
        best_idx = -1
        best_d = 22.0
        for cand_idx in urban_tree.query(p.buffer(22.0)):
            obj_c = urban_records[cand_idx][0]
            if obj_c not in (8, 20, 9, 10, 12):
                continue
            d = float(urban_lines[cand_idx].distance(p))
            if d < best_d:
                best_d = d
                best_idx = int(cand_idx)
        if best_idx >= 0:
            line = urban_lines[best_idx]
            proj_s = float(line.project(p))
            street_zigzags[best_idx].append((max(0.0, proj_s - 9.0), min(float(line.length), proj_s + 9.0)))
            pt_on = line.interpolate(proj_s)
            eps = 0.5
            p_a = line.interpolate(max(0.0, proj_s - eps))
            p_b = line.interpolate(min(float(line.length), proj_s + eps))
            tx = float(p_b.x - p_a.x)
            tz = float(p_b.y - p_a.y)
            tl = max(1e-6, math.hypot(tx, tz))
            tx /= tl
            tz /= tl
            # Right-hand normal (-tz, tx); pick side closer to bus stop point
            nrx, nrz = -tz, tx
            side = 1.0 if ((bx - pt_on.x) * nrx + (bz - pt_on.y) * nrz) >= 0.0 else -1.0
            hw_c, sw_c, tier_c, _, _ = ROAD_SPECS[urban_records[best_idx][0]]
            off_lat = hw_c + (0.85 if sw_c > 0.05 else 0.70)
            sx = float(pt_on.x + side * nrx * off_lat)
            sz = float(pt_on.y + side * nrz * off_lat)
            sy = _sample_hm_scalar(hm, float(pt_on.x), float(pt_on.y)) + GUTTER_CLEAR_M + tier_c + (CURB_RISE_M if sw_c > 0.05 else 0.0)
            # Face toward the road centerline
            yaw = math.atan2(-side * nrx, -side * nrz)
            shelter_placements.append((sx, sy, sz, yaw))
        else:
            sy = _sample_hm_scalar(hm, bx, bz)
            shelter_placements.append((bx, sy, bz, 0.0))

    # Build RSTR 16x16 street/rail/pitch tiles
    tiles: dict[tuple[int, int], TileStreetBuilder] = {(tx, tz): TileStreetBuilder(tx, tz) for tz in range(TILE_GRID) for tx in range(TILE_GRID)}
    total_urban_len = 0.0
    lantern_candidates: list[tuple[float, float, float, float]] = []
    mailbox_candidates: list[tuple[float, float, float, float]] = []

    for idx, (obj, kun, name, sc) in enumerate(urban_records):
        hw, sw, tier_bias, has_cl, has_el = ROAD_SPECS[obj]
        pts = _resample_polyline(sc, 9.5, hm=hm, min_step=4.5)
        if len(pts) < 2:
            continue
        seg_len = float(np.sum(np.hypot(np.diff(pts[:, 0]), np.diff(pts[:, 1]))))
        total_urban_len += seg_len

        mid_x = float(pts[:, 0].mean())
        mid_z = float(pts[:, 1].mean())
        old_town = _is_old_town_xz(mid_x, mid_z, name)
        if obj in (12, 4):
            road_surf = SURF_PLAZA_PAVES
        elif old_town and obj in (9, 10, 11):
            road_surf = SURF_OLD_TOWN_PAVES
        else:
            road_surf = SURF_ASPHALT

        base_feat = 0
        if has_cl and road_surf == SURF_ASPHALT:
            base_feat |= FEAT_DASHED_CENTERLINE
        if has_el and road_surf == SURF_ASPHALT:
            base_feat |= FEAT_CONTINUOUS_EDGE_LINE

        a_key = (int(round(sc[0, 0] * 2.0)), int(round(sc[0, 1] * 2.0)))
        b_key = (int(round(sc[-1, 0] * 2.0)), int(round(sc[-1, 1] * 2.0)))
        cw_a = obj in (8, 20, 9) and endpoint_degree[a_key] >= 3
        cw_b = obj in (8, 20, 9) and endpoint_degree[b_key] >= 3

        blue_ranges: list[tuple[float, float]] = []
        if obj in (9, 20) and seg_len >= 24.0 and (idx % 4 == 1):
            blue_ranges.append((7.0, min(seg_len - 7.0, 25.0)))

        _build_street_strip(
            tiles, hm, pts, hw, sw, tier_bias, road_surf, base_feat,
            cw_a, cw_b, street_zigzags.get(idx, []), blue_ranges,
            emit_collision=False,
        )
        # Coarser simplified collision strip for Box3D BVH perf while tracking DEM crest curvature
        col_sc = np.asarray(LineString(sc).simplify(0.8, preserve_topology=True).coords, dtype=np.float64)
        col_pts = _resample_polyline(col_sc, 11.0, hm=hm, min_step=5.5)
        if len(col_pts) >= 2:
            _build_street_strip_col_only(tiles, hm, col_pts, hw, sw, tier_bias)

        # Sample lanterns and mailboxes on sidewalks
        if obj in (8, 20, 9) or (old_town and obj == 12):
            step_l = 26.0 if obj in (8, 20) else (20.0 if old_town else 36.0)
            ls_p = LineString(pts)
            s_cur = 8.0
            k_side = 0
            while s_cur < seg_len - 6.0:
                p_on = ls_p.interpolate(s_cur)
                p_n = ls_p.interpolate(min(seg_len, s_cur + 0.5))
                tx_v, tz_v = p_n.x - p_on.x, p_n.y - p_on.y
                tl_v = max(1e-6, math.hypot(tx_v, tz_v))
                tx_v /= tl_v
                tz_v /= tl_v
                side = 1.0 if (k_side % 2 == 0) else -1.0
                nrx, nrz = -tz_v * side, tx_v * side
                lx = float(p_on.x + nrx * (hw + 0.50))
                lz = float(p_on.y + nrz * (hw + 0.50))
                if abs(lx) < HALF_EXTENT_M - 3.0 and abs(lz) < HALF_EXTENT_M - 3.0:
                    if not any(bldg_boxes[bi].contains(Point(lx, lz)) for bi in bldg_tree.query(Point(lx, lz))):
                        ly = _sample_hm_scalar(hm, float(p_on.x), float(p_on.y)) + GUTTER_CLEAR_M + tier_bias + (CURB_RISE_M if sw > 0.05 else 0.0)
                        yaw = math.atan2(-nrx, -nrz)
                        lantern_candidates.append((lx, ly, lz, yaw))
                        if (idx + k_side) % 7 == 0 and len(mailbox_candidates) < 60:
                            mx = float(p_on.x + nrx * (hw + 0.72))
                            mz = float(p_on.y + nrz * (hw + 0.72))
                            if not any(bldg_boxes[bi].contains(Point(mx, mz)) for bi in bldg_tree.query(Point(mx, mz))):
                                mailbox_candidates.append((mx, ly, mz, yaw))
                s_cur += step_l
                k_side += 1

    # Add SBB rail beds & Stade pitch chalk lines to RSTR
    for rpts in rail_lines:
        _build_rail_strip(tiles, hm, rpts, emit_collision=False)
        col_rpts = _resample_polyline(np.asarray(LineString(rpts).simplify(1.5, preserve_topology=True).coords, dtype=np.float64), 18.0)
        _build_rail_strip_col_only(tiles, hm, col_rpts)
    pitch_meta = landmarks.get("Stade de Tourbillon Pitch")
    pitch_top_y = float(pitch_meta[4]) if pitch_meta is not None else 8.62
    _build_stade_pitch_overlay(tiles, stade_pitch, pitch_top_y)

    # Export RSTR v1
    rstr_path = out_dir / "streets_sion.rstr"
    dir_entries = []
    payload_blobs = bytearray()
    base_offset = 40 + 256 * 28
    populated_tiles = 0
    total_rv = total_ri = total_ct = 0

    for tz in range(TILE_GRID):
        for tx in range(TILE_GRID):
            tb = tiles[(tx, tz)]
            uncomp, rv, ri, cv, ci = tb.pack_tile_payload()
            if rv == 0 or ri == 0:
                dir_entries.append((0, 0, 0, 0, 0, 0, 0))
                continue
            comp = zlib.compress(uncomp, level=9)
            offset = base_offset + len(payload_blobs)
            payload_blobs.extend(comp)
            dir_entries.append((offset, len(comp), len(uncomp), rv, ri, cv, ci))
            populated_tiles += 1
            total_rv += rv
            total_ri += ri
            total_ct += ci // 3

    rstr_hdr = struct.pack(
        "<4sIIIIIII8s",
        b"RSTR", 1, TILE_GRID, populated_tiles, total_rv, total_ri, total_ct, 0, b"\x00" * 8
    )
    dir_bytes = b"".join(struct.pack("<7I", *e) for e in dir_entries)
    rstr_path.write_bytes(rstr_hdr + dir_bytes + bytes(payload_blobs))
    print(f"[RSTR] {rstr_path.name}: {rstr_path.stat().st_size / 1048576:.2f} MiB | tiles={populated_tiles}/256 | urbanLen={total_urban_len:,.1f} m | verts={total_rv:,} tris={total_ri // 3:,} colTris={total_ct:,}")

    # 6. Export RDTK v1 (Hillside & Clavau Stroked DEM-Sampling Track Brushes)
    rdtk_recs = bytearray()
    track_count = 0
    for obj, bel, coords in track_records:
        ls = LineString(coords).simplify(1.2, preserve_topology=True)
        sc = np.asarray(ls.coords, dtype=np.float64)
        # Split long segments <= 16m so capsules tightly follow hillside curvature
        pts = _resample_polyline(sc, 16.0)
        if len(pts) < 2:
            continue
        is_natur = (bel == 200)
        if is_natur:
            half_w = 2.45 if obj in (10, 11) else (1.95 if obj == 15 else 1.55)
            col_r, col_g, col_b = 0.50, 0.43, 0.34
            grade_w = 0.90
            rough = 0.94
        else:
            half_w = 1.65 if obj == 15 else 1.35
            col_r, col_g, col_b = 0.58, 0.55, 0.50
            grade_w = 0.85
            rough = 0.88

        for i in range(len(pts) - 1):
            p0, p1 = pts[i], pts[i + 1]
            dx = float(p1[0] - p0[0])
            dz = float(p1[1] - p0[1])
            seg_l = math.hypot(dx, dz)
            if seg_l < 0.8:
                continue
            cx = 0.5 * float(p0[0] + p1[0])
            cz = 0.5 * float(p0[1] + p1[1])
            if abs(cx) > HALF_EXTENT_M or abs(cz) > HALF_EXTENT_M:
                continue
            rot = math.atan2(dz, dx)
            half_l = 0.5 * seg_l
            rdtk_recs.extend(struct.pack(
                "<11f",
                cx, cz, rot, half_l, half_w, 0.04,
                col_r, col_g, col_b, rough, grade_w,
            ))
            track_count += 1

    rdtk_checksum = zlib.crc32(rdtk_recs) & 0xFFFFFFFF
    rdtk_hdr = struct.pack("<4sIIffI", b"RDTK", 1, track_count, 1.85, 0.22, rdtk_checksum)
    rdtk_path = out_dir / "tracks_sion.rdtk"
    rdtk_path.write_bytes(rdtk_hdr + bytes(rdtk_recs))
    print(f"[RDTK] {rdtk_path.name}: {rdtk_path.stat().st_size / 1024:.1f} KiB | trackBrushes={track_count:,} from {len(track_records)} polylines")

    # 7. Export RDPR v1 (Clavau Vine Trellises + Civic Props + 14 Valais/Sion Flags)
    props: list[tuple[int, int, int, int, float, float, float, float, float]] = []

    def add_prop(kind: int, x: float, y: float, z: float, yaw: float, scale: float = 1.0, vflags: int = 0) -> None:
        if abs(x) >= HALF_EXTENT_M - 1.0 or abs(z) >= HALF_EXTENT_M - 1.0:
            return
        tx = max(0, min(TILE_GRID - 1, int(math.floor((x + HALF_EXTENT_M) / TILE_SIZE_M))))
        tz = max(0, min(TILE_GRID - 1, int(math.floor((z + HALF_EXTENT_M) / TILE_SIZE_M))))
        props.append((kind, tx, tz, vflags & 0xFF, float(x), float(y), float(z), float(yaw), float(scale)))

    # 7a. Clavau Vine Trellis Rows inside Reben (contour-aligned, cleared from buildings & roads)
    road_tree = STRtree(road_track_geoms) if road_track_geoms else None
    union_reben = shapely.unary_union(reben_polys)
    # ~9.0m x 10.0m spacing across ~1.36M m^2 cleared area yields ~11,000 trellis rows
    minx, minz, maxx, maxz = union_reben.bounds
    step_row = 9.0
    step_col = 10.0
    trellis_count = 0
    trellis_clearances: list[float] = []
    gz = minz + 3.0
    row_i = 0
    while gz <= maxz - 3.0:
        gx = minx + (3.0 if (row_i % 2 == 0) else 8.0)
        while gx <= maxx - 2.0:
            pt = Point(gx, gz)
            if union_reben.contains(pt):
                # Check clearance from buildings/dry-stone walls and roads/tracks
                clear_b = not any(bldg_boxes[bi].distance(pt) < 2.2 for bi in bldg_tree.query(pt.buffer(2.4)))
                clear_r = road_tree is None or not any(road_track_geoms[ri].distance(pt) < 3.0 for ri in road_tree.query(pt.buffer(3.2)))
                if clear_b and clear_r:
                    h_c = _sample_hm_scalar(hm, gx, gz)
                    h_x = _sample_hm_scalar(hm, gx + 1.0, gz)
                    h_z = _sample_hm_scalar(hm, gx, gz + 1.0)
                    grad_x = h_x - h_c
                    grad_z = h_z - h_c
                    slope = math.hypot(grad_x, grad_z)
                    if slope < 0.90:
                        # Godot RHS Basis(Vector3.Up, yaw) maps local +X -> (cos(yaw), 0, -sin(yaw)).
                        # To align +X perpendicular to gradient (grad_x, grad_z):
                        # cos(yaw)*grad_x - sin(yaw)*grad_z == 0 -> yaw = atan2(-grad_x, -grad_z).
                        yaw = math.atan2(-grad_x, -grad_z) if slope > 0.04 else 0.35
                        ux, uz = math.cos(yaw), -math.sin(yaw)
                        if slope > 0.04:
                            assert abs(ux * grad_x + uz * grad_z) < 1e-5, f"Non-orthogonal trellis yaw={yaw}"
                        # Validate end-post DEM clearance (+/-1.85m, or shorten to scale=0.65 -> +/-1.20m)
                        h_l = _sample_hm_scalar(hm, gx - 1.85 * ux, gz - 1.85 * uz)
                        h_r = _sample_hm_scalar(hm, gx + 1.85 * ux, gz + 1.85 * uz)
                        end_clr = max(abs(h_c - h_l), abs(h_c - h_r))
                        t_scale = 1.0
                        if end_clr > 0.35:
                            h_ls = _sample_hm_scalar(hm, gx - 1.20 * ux, gz - 1.20 * uz)
                            h_rs = _sample_hm_scalar(hm, gx + 1.20 * ux, gz + 1.20 * uz)
                            short_clr = max(abs(h_c - h_ls), abs(h_c - h_rs))
                            if short_clr <= 0.35:
                                t_scale = 0.65
                                end_clr = short_clr
                            else:
                                gx += step_col
                                continue
                        trellis_clearances.append(end_clr)
                        vflag = (trellis_count * 37 + row_i) & 0xFF
                        add_prop(PROP_VINE_TRELLIS_4M, gx, h_c, gz, yaw, scale=t_scale, vflags=vflag)
                        trellis_count += 1
            gx += step_col
        gz += step_row
        row_i += 1

    clr_arr = np.asarray(trellis_clearances, dtype=np.float64)
    pct_le_035 = float((clr_arr <= 0.35).mean() * 100.0) if len(clr_arr) else 0.0
    max_clr = float(clr_arr.max()) if len(clr_arr) else 0.0
    print(f"[Trellis] count={trellis_count:,} | end-post clearance <=0.35m: {pct_le_035:.2f}% | max={max_clr:.3f}m")
    assert pct_le_035 >= 99.0 and max_clr <= 0.60, f"Trellis clearance check failed: {pct_le_035:.2f}%, max={max_clr:.3f}m"

    # 7b. PostAuto shelters (62)
    for sx, sy, sz, yaw in shelter_placements:
        add_prop(PROP_POSTAUTO_SHELTER, sx, sy, sz, yaw, scale=1.0)

    # 7c. La Poste mailboxes (~55)
    for mx, my, mz, yaw in mailbox_candidates[:55]:
        add_prop(PROP_LA_POSTE_MAILBOX, mx, my, mz, yaw, scale=1.0)

    # 7d. Street lanterns (~750)
    for i, (lx, ly, lz, yaw) in enumerate(lantern_candidates):
        if len(lantern_candidates) > 880 and (i % 5 == 4):
            continue
        add_prop(PROP_STREET_LANTERN, lx, ly, lz, yaw, scale=1.0)

    # 7e. 14 Hero Valais (13-star) & Sion (2-star) Flags
    def _zone_top_at(fx: float, fz: float, fallback_y: float) -> float:
        hits = [
            zmaxy for (zminx, zminy, zminz, zmaxx, zmaxy, zmaxz) in bldg_zones
            if zminx - 0.35 <= fx <= zmaxx + 0.35 and zminz - 0.35 <= fz <= zmaxz + 0.35
        ]
        return max(hits) - 0.08 if hits else fallback_y

    def _find_open_plaza_spot(cx: float, cz: float) -> tuple[float, float, float]:
        for rad in (0.0, 2.0, 4.0, 6.0, 8.0, 10.0, 12.0, 15.0, 18.0):
            angs = (0.0,) if rad == 0.0 else tuple(k * math.pi / 8.0 for k in range(16))
            for ang in angs:
                cand_x = cx + rad * math.cos(ang)
                cand_z = cz + rad * math.sin(ang)
                cpt = Point(cand_x, cand_z)
                b_hits = [bi for bi in raw_bldg_tree.query(cpt.buffer(1.1)) if raw_bldg_boxes[bi].distance(cpt) < 1.1]
                if b_hits:
                    continue
                in_road = road_tree is not None and any(
                    road_carriageway_geoms[ri][0].distance(cpt) < road_carriageway_geoms[ri][1] + 0.85
                    for ri in road_tree.query(cpt.buffer(7.5))
                )
                if not in_road:
                    return cand_x, _sample_hm_scalar(hm, cand_x, cand_z), cand_z
        raise RuntimeError(f"Could not find open sidewalk/plaza flag spot near ({cx}, {cz})")

    gb = landmarks["Guérite Brûlefer"]
    # SW corner edge of Guérite Brûlefer deck/roof cornice, angled slightly outward (vflags=0x80) over Clavau vineyards
    gb_sw_x = float(gb[0] + 0.32)
    gb_sw_z = float(gb[5] - 0.32)
    gb_sw_y = float(gb[4] - 0.22)

    bldg_flags = [
        (PROP_VALAIS_FLAG_13, gb_sw_x, gb_sw_y, gb_sw_z, -3.0 * math.pi / 4.0, 1.15, 0x80),  # Guérite Brûlefer SW corner!
        (PROP_VALAIS_FLAG_13, 313.9, _zone_top_at(313.9, -508.5, 185.10), -508.5, 0.40, 1.35, 0),  # Château de Tourbillon keep parapet
        (PROP_SION_FLAG_2,    323.5, _zone_top_at(323.5, -524.0, 169.50), -524.0, 0.20, 1.25, 0),  # Tourbillon Donjon
        (PROP_VALAIS_FLAG_13, 113.1, _zone_top_at(113.1, -210.3, 143.70), -210.3, 0.50, 1.30, 0),  # Basilique de Valère rampart
        (PROP_SION_FLAG_2,    142.0, _zone_top_at(142.0, -224.0, 152.40), -224.0, 0.10, 1.20, 0),  # Valère gate bastion
        (PROP_SION_FLAG_2,   -161.4, _zone_top_at(-161.4, -319.9, 59.30), -319.9, 1.57, 1.15, 0),  # Hôtel de Ville roof
        (PROP_VALAIS_FLAG_13, 985.0, _zone_top_at(985.0, -115.0, 20.95), -115.0, 0.55, 1.30, 0),  # Stade de Tourbillon North Stand
    ]
    plaza_targets = [
        (PROP_VALAIS_FLAG_13, -179.0, -270.0, 1.57, 1.10),  # Rue du Grand-Pont North sidewalk
        (PROP_SION_FLAG_2,    -174.0, -190.0, 1.57, 1.10),  # Rue du Grand-Pont South sidewalk
        (PROP_VALAIS_FLAG_13, -345.0, -125.0, 0.00, 1.25),  # Place de la Planta West
        (PROP_SION_FLAG_2,    -325.0, -125.0, 0.00, 1.25),  # Place de la Planta East
        (PROP_VALAIS_FLAG_13, -282.8,  458.0, 0.00, 1.25),  # Gare SBB Plaza West
        (PROP_SION_FLAG_2,    -268.0,  458.0, 0.00, 1.25),  # Gare SBB Plaza East
        (PROP_SION_FLAG_2,     -55.0,   15.0, 0.00, 1.15),  # Place du Midi
    ]
    hero_flag_count = len(bldg_flags) + len(plaza_targets)
    for fkind, fx, fy, fz, fyaw, fscale, fvflags in bldg_flags:
        add_prop(fkind, fx, fy, fz, fyaw, scale=fscale, vflags=fvflags)
    for fkind, cx, cz, fyaw, fscale in plaza_targets:
        fx, fy, fz = _find_open_plaza_spot(cx, cz)
        fpt = Point(fx, fz)
        assert not any(raw_bldg_boxes[bi].contains(fpt) for bi in raw_bldg_tree.query(fpt)), f"Street flag inside building at ({fx},{fz})"
        assert not any(
            road_carriageway_geoms[ri][0].distance(fpt) < road_carriageway_geoms[ri][1] + 0.30
            for ri in road_tree.query(fpt.buffer(7.0))
        ), f"Street flag inside carriageway at ({fx},{fz})"
        assert abs(fy - _sample_hm_scalar(hm, fx, fz)) < 1e-4, f"Street flag not flush with DEM at ({fx},{fz})"
        add_prop(fkind, fx, fy, fz, fyaw, scale=fscale)

    prop_buf = bytearray()
    for kind, tx, tz, vflags, px, py, pz, pyaw, pscale in props:
        prop_buf.extend(struct.pack("<4B5f", kind, tx, tz, vflags, px, py, pz, pyaw, pscale))

    comp_props = zlib.compress(bytes(prop_buf), level=9)
    rdpr_checksum = zlib.crc32(prop_buf) & 0xFFFFFFFF
    rdpr_hdr = struct.pack("<4sIIIII", b"RDPR", 1, 6, len(props), len(comp_props), rdpr_checksum)
    rdpr_path = out_dir / "props_sion.rdpr"
    rdpr_path.write_bytes(rdpr_hdr + comp_props)
    print(
        f"[RDPR] {rdpr_path.name}: {rdpr_path.stat().st_size / 1024:.1f} KiB | totalProps={len(props):,} "
        f"(trellis={trellis_count:,}, shelters={len(shelter_placements)}, mailboxes={min(55, len(mailbox_candidates))}, "
        f"lanterns={len(props) - trellis_count - len(shelter_placements) - min(55, len(mailbox_candidates)) - hero_flag_count}, flags={hero_flag_count})"
    )

    total_assets_bytes = sum(p.stat().st_size for p in out_dir.rglob("*") if p.is_file())
    print(f"[Sion Cut 13e-2] Total assets/maps/sion = {total_assets_bytes / 1048576:.2f} MiB / 85.00 MiB")
    if total_assets_bytes > MAX_TOTAL_ASSETS_BYTES:
        raise RuntimeError(f"Asset budget exceeded: {total_assets_bytes} > {MAX_TOTAL_ASSETS_BYTES}")


if __name__ == "__main__":
    main()
