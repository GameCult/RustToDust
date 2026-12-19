#!/usr/bin/env python3
"""
Cut 13e-3 Offline Baker for Sion, Switzerland:
  - assets/maps/sion/streets_sion.rstr (RSTR v1 — Topological road graph, degree-2 mitered chains, filleted 3D intersections, roundabouts, SBB rails & Stade pitch)
  - assets/maps/sion/tracks_sion.rdtk  (RDTK v1 — Stroked DEM-sampling hillside & Clavau track brushes)
  - assets/maps/sion/props_sion.rdpr   (RDPR v1 — Clavau vine trellises, PostAuto shelters, La Poste mailboxes, lanterns & 14 Valais/Sion flags)

Consumes:
  - ~/nibu-ci/sion-cache/swissTLM3D_2026_LV95_LN02.gdb
  - assets/maps/sion/{heightmap_05m.u16z, metadata.json, buildings_manifest.json, buildings_cga.bin}
"""

from __future__ import annotations

import argparse
from collections import defaultdict
from dataclasses import dataclass
import math
import os
from pathlib import Path
import struct
import sys
import zlib
import json

import imagecodecs
import numpy as np
import pyogrio
import pyogrio.raw
import shapely
from shapely import box as shp_box, wkb as shp_wkb
from shapely.geometry import LineString, MultiPolygon, Point, Polygon
from shapely.geometry.polygon import orient
from shapely.ops import nearest_points, unary_union
from shapely.prepared import prep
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
SURF_ROUNDABOUT_ISLAND = 8

# RSTR featureMask bits
FEAT_CROSSWALK_A = 1 << 0
FEAT_CROSSWALK_B = 1 << 1
FEAT_BUS_ZIGZAG = 1 << 2
FEAT_BLUE_ZONE = 1 << 3
FEAT_DASHED_CENTERLINE = 1 << 4
FEAT_CONTINUOUS_EDGE_LINE = 1 << 5
FEAT_OUTER_SKIRT = 1 << 6
FEAT_ROUNDABOUT_MARKING = 1 << 7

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

CURB_RISE_M = 0.14
CURB_RISER_W_M = 0.02
CURB_CHAMFER_W_M = 0.02
CURB_CHAMFER_H_M = 0.02
CURB_COPING_W_M = 0.15
CURB_TOTAL_W_M = CURB_RISER_W_M + CURB_CHAMFER_W_M + CURB_COPING_W_M  # 0.19 m
CROWN_M = 0.035
GUTTER_CLEAR_M = 0.05
SKIRT_DROP_M = 0.18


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
            if sag > 0.08 or abs(yb - ya) > 0.90:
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
        """Emit collision-only quad (CCW looking from +Y for Box3D), orienting each triangle independently."""
        for p0, p1, p2 in ((a, d, c), (a, c, b)):
            self.add_col_tri_up(p0, p1, p2)

    def add_col_tri_up(self, p0: np.ndarray, p1: np.ndarray, p2: np.ndarray) -> None:
        """Emit collision-only triangle oriented CCW looking from +Y."""
        cp = np.cross(p1 - p0, p2 - p0)
        if float(np.linalg.norm(cp)) < 1e-6:
            return
        if float(cp[1]) < 0.0:
            self.c_tris.append(np.stack([p0, p2, p1], axis=0))
        else:
            self.c_tris.append(np.stack([p0, p1, p2], axis=0))

    def pack_tile_payload(self) -> tuple[bytes, int, int, int, int]:
        if not self.r_tris:
            return b"", 0, 0, 0, 0

        tris = np.stack(self.r_tris, axis=0)
        if self.c_tris:
            ctris_bbox = np.stack(self.c_tris, axis=0)
            all_pts = np.concatenate([tris.reshape(-1, 3), ctris_bbox.reshape(-1, 3)], axis=0)
        else:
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
        nlen = np.linalg.norm(cross, axis=1, keepdims=True)
        area_xz = 0.5 * np.abs(
            (deq_tris[:, 1, 0] - deq_tris[:, 0, 0]) * (deq_tris[:, 2, 2] - deq_tris[:, 0, 2])
            - (deq_tris[:, 2, 0] - deq_tris[:, 0, 0]) * (deq_tris[:, 1, 2] - deq_tris[:, 0, 2])
        )
        e0_xz = np.hypot(deq_tris[:, 1, 0] - deq_tris[:, 0, 0], deq_tris[:, 1, 2] - deq_tris[:, 0, 2])
        e1_xz = np.hypot(deq_tris[:, 2, 0] - deq_tris[:, 1, 0], deq_tris[:, 2, 2] - deq_tris[:, 1, 2])
        e2_xz = np.hypot(deq_tris[:, 0, 0] - deq_tris[:, 2, 0], deq_tris[:, 0, 2] - deq_tris[:, 2, 2])
        max_e_xz = np.maximum(1e-6, np.maximum(e0_xz, np.maximum(e1_xz, e2_xz)))
        min_alt_xz = 2.0 * area_xz / max_e_xz
        # Drop sub-centimeter quantization slivers that collapsed or tipped in int16 space
        horiz_mask = ((feat & FEAT_OUTER_SKIRT) == 0) & (surf != SURF_GRANITE_CURB)
        curb_sliver = ((feat & FEAT_OUTER_SKIRT) == 0) & (surf == SURF_GRANITE_CURB)
        ny_deq = np.where(nlen[:, 0] > 1e-8, cross[:, 1] / np.maximum(1e-8, nlen[:, 0]), 1.0)
        keep_deq = (
            (nlen[:, 0] > 1e-8)
            & (~(horiz_mask & (ny_deq <= 0.30) & (min_alt_xz < 0.05)))
            & (~(curb_sliver & (ny_deq < -0.10) & (min_alt_xz < 0.05)))
        )
        if not np.all(keep_deq):
            u_dm = u_dm[keep_deq]
            v_cm = v_cm[keep_deq]
            surf = surf[keep_deq]
            feat = feat[keep_deq]
            ao = ao[keep_deq]
            hw_dm = hw_dm[keep_deq]
            qpos_all = qpos_all[keep_deq]
            cross = cross[keep_deq]
            nlen = nlen[keep_deq]
            if len(qpos_all) == 0:
                return b"", 0, 0, 0, 0
        nlen = np.maximum(1e-9, nlen)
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
            cp0 = (pos_origin[None, :] + cqpos[:, 0, :].astype(np.float64) * pos_scale[None, :]).astype(np.float32)
            cp1 = (pos_origin[None, :] + cqpos[:, 1, :].astype(np.float64) * pos_scale[None, :]).astype(np.float32)
            cp2 = (pos_origin[None, :] + cqpos[:, 2, :].astype(np.float64) * pos_scale[None, :]).astype(np.float32)
            ccross = np.cross(cp1 - cp0, cp2 - cp0)
            flip_m = ccross[:, 1] < 0.0
            if np.any(flip_m):
                tmp = cqpos[flip_m, 1, :].copy()
                cqpos[flip_m, 1, :] = cqpos[flip_m, 2, :]
                cqpos[flip_m, 2, :] = tmp
                ccross[flip_m] = -ccross[flip_m]
            cnlen = np.linalg.norm(ccross, axis=1)
            cvalid = (cnlen > 1e-6) & (ccross[:, 1] > 1e-6) & ((ccross[:, 1] / np.maximum(1e-6, cnlen)) > 0.015)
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


def _emit_tri_up(tb: TileStreetBuilder, a: np.ndarray, b: np.ndarray, c: np.ndarray,
                 ua: float, ub: float, uc: float, va: float, vb: float, vc: float,
                 surf: int, feat: int, hw_dm: int, ao: tuple[int, int, int], add_collision: bool) -> None:
    if float(np.cross(b - a, c - a)[1]) >= 0.0:
        tb.add_tri_ccw(a, b, c, ua, ub, uc, va, vb, vc, surf, feat, hw_dm, ao, add_collision)
    else:
        tb.add_tri_ccw(a, c, b, ua, uc, ub, va, vc, vb, surf, feat, hw_dm, (ao[0], ao[2], ao[1]), add_collision)


def _emit_quad_up(tb: TileStreetBuilder, a: np.ndarray, b: np.ndarray, c: np.ndarray, d: np.ndarray,
                  ua: float, ub: float, va: float, vb: float,
                  surf: int, feat: int, hw_dm: int,
                  ao_a: int = 235, ao_b: int = 235, add_collision: bool = True) -> None:
    """
    Emit quad with vertices (a=s0,left; b=s0,right; c=s1,right; d=s1,left) oriented CCW looking from +Y.
    Checks each triangle independently so curved/pinched inner corners never emit inverted downward faces.
    """
    _emit_tri_up(tb, a, d, c, ua, ub, ub, va, va, vb, surf, feat, hw_dm, (ao_a, ao_a, ao_b), add_collision)
    _emit_tri_up(tb, a, c, b, ua, ub, ua, va, vb, vb, surf, feat, hw_dm, (ao_a, ao_b, ao_b), add_collision)


def _clip_emit_quad_half(
    tb: TileStreetBuilder,
    a: np.ndarray, b: np.ndarray, c: np.ndarray, d: np.ndarray,
    ua: float, ub: float, va: float, vb: float,
    surf: int, feat: int, hw_dm: int,
    ao_a: int, ao_b: int,
    blocker_union,
    emit_collision: bool,
) -> list[Polygon]:
    """Clip quad (a=s0,left; b=s0,right; c=s1,right; d=s1,left) against 2D blocker_union and emit CDT tris."""
    q_poly = Polygon([(float(a[0]), float(a[2])), (float(d[0]), float(d[2])), (float(c[0]), float(c[2])), (float(b[0]), float(b[2]))])
    if not q_poly.is_valid:
        q_poly = q_poly.buffer(0)
    if q_poly.is_empty or q_poly.area <= 1e-4:
        return []
    rem = q_poly.difference(blocker_union) if blocker_union is not None else q_poly
    if rem.is_empty or rem.area <= 0.01:
        return []

    # Reference triangles matching _emit_quad_up: T1=(a,d,c), T2=(a,c,b)
    ref_tris = (
        ((a, ua, va, float(ao_a)), (d, ub, va, float(ao_a)), (c, ub, vb, float(ao_b))),
        ((a, ua, va, float(ao_a)), (c, ub, vb, float(ao_b)), (b, ua, vb, float(ao_b))),
    )

    def _interp_pt(px: float, pz: float) -> tuple[float, float, float, int]:
        best_score = -1e18
        best_val = (float(a[1]), ua, va, ao_a)
        for v0_t, v1_t, v2_t in ref_tris:
            p0, u0_t, w0_t, ao0_t = v0_t
            p1, u1_t, w1_t, ao1_t = v1_t
            p2, u2_t, w2_t, ao2_t = v2_t
            ax, az = float(p0[0]), float(p0[2])
            bx, bz = float(p1[0]), float(p1[2])
            cx, cz = float(p2[0]), float(p2[2])
            v0x, v0z = cx - ax, cz - az
            v1x, v1z = bx - ax, bz - az
            v2x, v2z = px - ax, pz - az
            d00 = v0x * v0x + v0z * v0z
            d01 = v0x * v1x + v0z * v1z
            d02 = v0x * v2x + v0z * v2z
            d11 = v1x * v1x + v1z * v1z
            d12 = v1x * v2x + v1z * v2z
            denom = d00 * d11 - d01 * d01
            if abs(denom) < 1e-10:
                continue
            inv = 1.0 / denom
            u_b = (d11 * d02 - d01 * d12) * inv
            v_b = (d00 * d12 - d01 * d02) * inv
            w_b = 1.0 - u_b - v_b
            score = min(u_b, v_b, w_b)
            if score > best_score:
                best_score = score
                py = w_b * float(p0[1]) + v_b * float(p1[1]) + u_b * float(p2[1])
                pu = w_b * u0_t + v_b * u1_t + u_b * u2_t
                pv = w_b * w0_t + v_b * w1_t + u_b * w2_t
                pao = int(round(max(0.0, min(255.0, w_b * ao0_t + v_b * ao1_t + u_b * ao2_t))))
                best_val = (py, pu, pv, pao)
                if score >= -1e-5:
                    break
        return best_val

    emitted_geoms: list[Polygon] = []
    parts = list(rem.geoms) if hasattr(rem, "geoms") else [rem]
    for g in parts:
        if not isinstance(g, Polygon) or g.area <= 0.01:
            continue
        g = orient(g, sign=1.0)
        cdt = shapely.constrained_delaunay_triangles(g)
        if cdt.is_empty:
            continue
        t_parts = list(cdt.geoms) if hasattr(cdt, "geoms") else [cdt]
        any_tri = False
        for tg in t_parts:
            if not isinstance(tg, Polygon) or tg.area <= 5e-4:
                continue
            rc = list(tg.exterior.coords)
            if len(rc) < 4:
                continue
            x0, z0 = float(rc[0][0]), float(rc[0][1])
            x1, z1 = float(rc[1][0]), float(rc[1][1])
            x2, z2 = float(rc[2][0]), float(rc[2][1])
            max_e = max(math.hypot(x1 - x0, z1 - z0), math.hypot(x2 - x1, z2 - z1), math.hypot(x0 - x2, z0 - z2))
            if max_e > 1e-6 and (2.0 * tg.area / max_e) < 0.02:
                continue
            if blocker_union is not None and blocker_union.contains(Point((x0 + x1 + x2) / 3.0, (z0 + z1 + z2) / 3.0)):
                continue
            y0, u0_v, v0_v, ao0_v = _interp_pt(x0, z0)
            y1, u1_v, v1_v, ao1_v = _interp_pt(x1, z1)
            y2, u2_v, v2_v, ao2_v = _interp_pt(x2, z2)
            p0 = np.array([x0, y0, z0], dtype=np.float64)
            p1 = np.array([x1, y1, z1], dtype=np.float64)
            p2 = np.array([x2, y2, z2], dtype=np.float64)
            _emit_tri_up(tb, p0, p1, p2, u0_v, u1_v, u2_v, v0_v, v1_v, v2_v, surf, feat, hw_dm, (ao0_v, ao1_v, ao2_v), add_collision=False)
            if emit_collision:
                tb.add_col_tri_up(p0, p1, p2)
            any_tri = True
        if any_tri:
            emitted_geoms.append(g)
    return emitted_geoms


def _emit_quad_oriented(tb: TileStreetBuilder, p00: np.ndarray, p10: np.ndarray, p11: np.ndarray, p01: np.ndarray,
                        out_dir: np.ndarray,
                        u0: float, u1: float, v0: float, v1: float,
                        surf: int, feat: int, hw_dm: int,
                        ao0: int = 220, ao1: int = 220, add_collision: bool = True) -> None:
    """Emit quad as two triangles, orienting each triangle independently against out_dir."""
    tris = (
        (p00, p01, p11, u0, u1, u1, v0, v0, v1, (ao0, ao0, ao1)),
        (p00, p11, p10, u0, u1, u0, v0, v1, v1, (ao0, ao1, ao1)),
    )
    for a, b, c, ua, ub, uc, va, vb, vc, ao in tris:
        n = np.cross(b - a, c - a)
        if float(np.linalg.norm(n)) < 1e-8:
            continue
        if float(np.dot(n, out_dir)) >= 0.0:
            tb.add_tri_ccw(a, b, c, ua, ub, uc, va, vb, vc, surf, feat, hw_dm, ao, add_collision)
        else:
            tb.add_tri_ccw(a, c, b, ua, uc, ub, va, vc, vb, surf, feat, hw_dm, (ao[0], ao[2], ao[1]), add_collision)


def _seg_outward_normal(
    p0: np.ndarray, p1: np.ndarray, approx_out_x: float, approx_out_z: float,
    ref_pt: tuple[float, float] | None = None,
    ref_pt2: tuple[float, float] | None = None,
) -> tuple[float, float, float, float]:
    """Return (tx, tz, nx, nz) where (tx, tz) is unit tangent p0->p1 and (nx, nz) points to the opposite half-plane from ref_pt."""
    dx = float(p1[0] - p0[0])
    dz = float(p1[2] - p0[2])
    seg_len = math.hypot(dx, dz)
    if seg_len <= 1e-8:
        nl = max(1e-9, math.hypot(approx_out_x, approx_out_z))
        nx, nz = approx_out_x / nl, approx_out_z / nl
        return -nz, nx, nx, nz
    tx, tz = dx / seg_len, dz / seg_len
    nx, nz = -tz, tx
    flipped = False
    if ref_pt is not None:
        d0 = (float(ref_pt[0]) - float(p0[0])) * nx + (float(ref_pt[1]) - float(p0[2])) * nz
        if abs(d0) >= 1e-6:
            if d0 > 0.0:
                nx, nz = -nx, -nz
            flipped = True
        elif ref_pt2 is not None:
            d1 = (float(ref_pt2[0]) - float(p0[0])) * nx + (float(ref_pt2[1]) - float(p0[2])) * nz
            if abs(d1) >= 1e-6:
                if d1 > 0.0:
                    nx, nz = -nx, -nz
                flipped = True
    if not flipped and nx * approx_out_x + nz * approx_out_z < 0.0:
        nx, nz = -nx, -nz
    return tx, tz, nx, nz


def _ensure_curb_outward(
    g0: np.ndarray, g1: np.ndarray,
    c0: np.ndarray, c1: np.ndarray,
    approx_out_x: float, approx_out_z: float,
    is_right: bool = False,
) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Keep tapered/pinched curb tops outward of gutter segment g0->g1 so neither triangle tilts downward, returning (c0, c1, in_dir)."""
    tx, tz, nx, nz = _seg_outward_normal(g0, g1, approx_out_x, approx_out_z)
    in_dir = np.array([-nx, 0.15, -nz], dtype=np.float64)
    al = max(1e-9, math.hypot(approx_out_x, approx_out_z))
    approx_in_dir = np.array([-approx_out_x / al, 0.15, -approx_out_z / al], dtype=np.float64)

    def _has_downward_tri(ca: np.ndarray, cb: np.ndarray, ref_dir: np.ndarray) -> bool:
        tris = ((ca, cb, g1), (ca, g1, g0)) if is_right else ((g0, g1, cb), (g0, cb, ca))
        for a, b, c in tris:
            n = np.cross(b - a, c - a)
            nl = float(np.linalg.norm(n))
            if nl < 1e-8:
                continue
            ny_o = (-float(n[1]) if float(np.dot(n, ref_dir)) < 0.0 else float(n[1])) / nl
            if ny_o < -0.02:
                return True
        return False

    min_lat = min(
        float((c0[0] - g0[0]) * nx + (c0[2] - g0[2]) * nz),
        float((c1[0] - g1[0]) * nx + (c1[2] - g1[2]) * nz),
    )
    min_rise = min(abs(float(c0[1] - g0[1])), abs(float(c1[1] - g1[1])))
    top_edge_len = math.hypot(float(c1[0] - c0[0]), float(c1[2] - c0[2]))
    needs_fix = _has_downward_tri(c0, c1, approx_in_dir) or (min_rise < 0.03 and min_lat < 0.015) or top_edge_len < 0.02
    if not needs_fix:
        return c0, c1, approx_in_dir

    c0 = c0.copy()
    c1 = c1.copy()
    for g, c in ((g0, c0), (g1, c1)):
        lat = float((c[0] - g[0]) * nx + (c[2] - g[2]) * nz)
        if lat < 0.025:
            delta = 0.025 - lat
            c[0] += nx * delta
            c[2] += nz * delta
    if float((c1[0] - c0[0]) * tx + (c1[2] - c0[2]) * tz) < 0.0 or _has_downward_tri(c0, c1, in_dir) or (min_rise < 0.03 and min_lat < 0.015):
        c0[0], c0[2] = g0[0] + nx * 0.04, g0[2] + nz * 0.04
        c1[0], c1[2] = g1[0] + nx * 0.04, g1[2] + nz * 0.04
    return c0, c1, in_dir


def _should_emit_crosswalk(road_surf: int, old_town: bool, obj: int, eff_width_m: float) -> bool:
    """Gate Swiss crosswalk emission strictly to non-Old-Town asphalt junction mouths >= 4.5 m wide."""
    return (
        int(road_surf) == SURF_ASPHALT
        and (not bool(old_town))
        and int(obj) in (8, 20, 9)
        and float(eff_width_m) >= 4.5
    )


def _edge_curb_rise(e: dict) -> float:
    """Old Town pedestrian streets emit wall-to-wall level cobble decks (rise = 0.0)."""
    if e.get("old_town") and int(e.get("obj", 0)) in (9, 10, 11, 12):
        return 0.0
    return CURB_RISE_M if float(e.get("sw", 0.0)) > 0.05 else 0.0


def _emit_granite_curb_profile(
    tb: TileStreetBuilder,
    g0: np.ndarray,
    g1: np.ndarray,
    out_n0: np.ndarray,
    out_n1: np.ndarray,
    rise0: float,
    rise1: float,
    u0: float,
    u1: float,
    v_gut: float,
    hw_dm: int,
    is_right: bool = False,
    add_collision: bool = False,
) -> tuple[np.ndarray, np.ndarray]:
    """
    Emit a continuous 3-face extruded Valais granite curb profile:
      1. Battered riser:   (0.00 -> 0.02 m, y_gut -> y_sw - 0.02 m)
      2. Chamfered arris:  (0.02 -> 0.04 m, y_sw - 0.02 -> y_sw)
      3. Flat top coping:  (0.04 -> 0.19 m, y_sw -> y_sw)
    `out_n0`, `out_n1` point outward from the carriageway toward the sidewalk/island.
    Returns `(cop0, cop1)`, the outer top coping edge where the sidewalk joins flush.
    """
    n0 = np.asarray(out_n0, dtype=np.float64)
    n1 = np.asarray(out_n1, dtype=np.float64)
    l0 = float(np.hypot(n0[0], n0[1]))
    l1 = float(np.hypot(n1[0], n1[1]))
    if l0 > 1e-9:
        n0 = n0 / l0
    if l1 > 1e-9:
        n1 = n1 / l1

    tx, tz, nx_seg, nz_seg = _seg_outward_normal(g0, g1, float(n0[0] + n1[0]), float(n0[1] + n1[1]))
    seg_len = math.hypot(float(g1[0] - g0[0]), float(g1[2] - g0[2]))
    r0 = max(0.0, float(rise0))
    r1 = max(0.0, float(rise1))
    ch0 = min(CURB_CHAMFER_H_M, 0.35 * r0)
    ch1 = min(CURB_CHAMFER_H_M, 0.35 * r1)

    off_ris = CURB_RISER_W_M
    off_chm = CURB_RISER_W_M + CURB_CHAMFER_W_M
    off_cop = CURB_TOTAL_W_M

    ys0 = float(g0[1]) + r0
    ys1 = float(g1[1]) + r1

    if seg_len < 0.02:
        cop0 = np.array([g0[0] + nx_seg * off_cop, ys0, g0[2] + nz_seg * off_cop], dtype=np.float64)
        cop1 = np.array([g1[0] + nx_seg * off_cop, ys1, g1[2] + nz_seg * off_cop], dtype=np.float64)
        return cop0, cop1

    def _build_curb_pts(na: np.ndarray, nb: np.ndarray):
        r_a = np.array([g0[0] + na[0] * off_ris, ys0 - ch0, g0[2] + na[1] * off_ris], dtype=np.float64)
        r_b = np.array([g1[0] + nb[0] * off_ris, ys1 - ch1, g1[2] + nb[1] * off_ris], dtype=np.float64)
        c_a = np.array([g0[0] + na[0] * off_chm, ys0, g0[2] + na[1] * off_chm], dtype=np.float64)
        c_b = np.array([g1[0] + nb[0] * off_chm, ys1, g1[2] + nb[1] * off_chm], dtype=np.float64)
        k_a = np.array([g0[0] + na[0] * off_cop, ys0, g0[2] + na[1] * off_cop], dtype=np.float64)
        k_b = np.array([g1[0] + nb[0] * off_cop, ys1, g1[2] + nb[1] * off_cop], dtype=np.float64)
        nm = na + nb
        nml = max(1e-9, float(np.hypot(nm[0], nm[1])))
        nxm, nzm = float(nm[0] / nml), float(nm[1] / nml)
        r_avg_l = max(0.02, 0.5 * (r0 + r1) - 0.5 * (ch0 + ch1))
        rd = np.array([-nxm * r_avg_l, off_ris, -nzm * r_avg_l], dtype=np.float64)
        rl_l = float(np.linalg.norm(rd))
        rd = rd / rl_l if rl_l > 1e-9 else np.array([-nxm, 0.15, -nzm], dtype=np.float64)
        cd = np.array([-nxm * 0.70710678, 0.70710678, -nzm * 0.70710678], dtype=np.float64)
        return r_a, r_b, c_a, c_b, k_a, k_b, rd, cd

    def _curb_strip_invalid(p00: np.ndarray, p10: np.ndarray, p11: np.ndarray, p01: np.ndarray, out_d: np.ndarray) -> bool:
        if float((p11[0] - p01[0]) * tx + (p11[2] - p01[2]) * tz) <= 0.005:
            return True
        if float((p10[0] - p00[0]) * tx + (p10[2] - p00[2]) * tz) <= 0.005:
            return True
        for a, b, c in ((p00, p01, p11), (p00, p11, p10)):
            n = np.cross(b - a, c - a)
            nl = float(np.linalg.norm(n))
            if nl < 1e-8:
                continue
            ny_o = (-float(n[1]) if float(np.dot(n, out_d)) < 0.0 else float(n[1])) / nl
            if ny_o < -0.02:
                return True
        return False

    ris0, ris1, chm0, chm1, cop0, cop1, ris_dir, chm_dir = _build_curb_pts(n0, n1)
    bad_normals = (
        float(n0[0] * nx_seg + n0[1] * nz_seg) <= 0.0
        or float(n1[0] * nx_seg + n1[1] * nz_seg) <= 0.0
        or _curb_strip_invalid(g0, g1, ris1, ris0, ris_dir)
        or _curb_strip_invalid(ris0, ris1, chm1, chm0, chm_dir)
        or float((cop1[0] - cop0[0]) * tx + (cop1[2] - cop0[2]) * tz) <= 0.01
    )
    if bad_normals:
        if seg_len < 0.12:
            return cop0, cop1
        n_orth = np.array([nx_seg, nz_seg], dtype=np.float64)
        ris0, ris1, chm0, chm1, cop0, cop1, ris_dir, chm_dir = _build_curb_pts(n_orth, n_orth)

    sgn_v = 1.0 if v_gut >= 0.0 else -1.0
    v0 = v_gut
    v1 = v_gut + sgn_v * off_ris
    v2 = v_gut + sgn_v * off_chm
    v3 = v_gut + sgn_v * off_cop

    # 1. Riser face
    if is_right:
        _emit_quad_oriented(tb, ris0, g0, g1, ris1, ris_dir, u0, u1, v1, v0, SURF_GRANITE_CURB, 0, hw_dm, ao0=225, ao1=175, add_collision=add_collision)
        _emit_quad_oriented(tb, chm0, ris0, ris1, chm1, chm_dir, u0, u1, v2, v1, SURF_GRANITE_CURB, 0, hw_dm, ao0=245, ao1=225, add_collision=add_collision)
        _emit_quad_up(tb, chm0, cop0, cop1, chm1, u0, u1, v2, v3, SURF_GRANITE_CURB, 0, hw_dm, ao_a=245, ao_b=238, add_collision=add_collision)
    else:
        _emit_quad_oriented(tb, g0, ris0, ris1, g1, ris_dir, u0, u1, v0, v1, SURF_GRANITE_CURB, 0, hw_dm, ao0=175, ao1=225, add_collision=add_collision)
        _emit_quad_oriented(tb, ris0, chm0, chm1, ris1, chm_dir, u0, u1, v1, v2, SURF_GRANITE_CURB, 0, hw_dm, ao0=225, ao1=245, add_collision=add_collision)
        _emit_quad_up(tb, cop0, chm0, chm1, cop1, u0, u1, v3, v2, SURF_GRANITE_CURB, 0, hw_dm, ao_a=238, ao_b=245, add_collision=add_collision)

    return cop0, cop1


def _clip_station_widths_to_buildings(
    pts: np.ndarray,
    vert_nr: np.ndarray,
    hw_l: np.ndarray,
    hw_r: np.ndarray,
    sw_l: np.ndarray,
    sw_r: np.ndarray,
    bldg_footprints: list[Polygon] | None,
    bldg_fp_tree: STRtree | None,
    clearance: float = 0.05,
) -> None:
    """
    Clamp per-station carriageway half-widths (`hw_l`, `hw_r`) and sidewalk widths (`sw_l`, `sw_r`)
    against `TLM_GEBAEUDE_FOOTPRINT` polygons so carriageways and crosswalks NEVER penetrate building walls.
    Mutates `hw_l`, `hw_r`, `sw_l`, `sw_r` in place.
    """
    if not bldg_footprints or bldg_fp_tree is None:
        return
    n_pts = len(pts)
    for i in range(n_pts):
        px, pz = float(pts[i, 0]), float(pts[i, 1])
        nx_i, nz_i = float(vert_nr[i, 0]), float(vert_nr[i, 1])
        nv_len = max(1e-6, math.hypot(nx_i, nz_i))
        ux, uz = nx_i / nv_len, nz_i / nv_len
        pt_c = Point(px, pz)
        for hw_arr, sw_arr, sgn in ((hw_l, sw_l, -1.0), (hw_r, sw_r, +1.0)):
            hw_cur = float(hw_arr[i])
            sw_cur = float(sw_arr[i])
            total_lat = (hw_cur + (max(CURB_TOTAL_W_M, 0.04 + sw_cur) if sw_cur > 0.05 else 0.0)) * nv_len + clearance
            if total_lat <= 0.05:
                continue
            ray = LineString([(px, pz), (px + sgn * ux * total_lat, pz + sgn * uz * total_lat)])
            cands = bldg_fp_tree.query(ray)
            if len(cands) == 0:
                continue
            min_hit_d = total_lat
            hit_any = False
            for bi in cands:
                bp = bldg_footprints[int(bi)]
                if bp is None or bp.is_empty or not bp.intersects(ray):
                    continue
                hit_any = True
                if bp.contains(pt_c):
                    min_hit_d = 0.0
                    break
                inter = ray.intersection(bp)
                if not inter.is_empty:
                    d_hit = float(pt_c.distance(inter))
                    if d_hit < min_hit_d:
                        min_hit_d = d_hit
            if not hit_any:
                continue
            max_reach = max(0.0, (min_hit_d - clearance) / nv_len)
            if max_reach < hw_cur:
                hw_arr[i] = max_reach
                sw_arr[i] = 0.0
            elif sw_cur > 0.05:
                rem_sw = max_reach - hw_cur - CURB_TOTAL_W_M
                if rem_sw < sw_cur:
                    sw_arr[i] = rem_sw if rem_sw > 0.08 else 0.0


def _solve_roadbed_elevations(
    hm: np.ndarray,
    chains: list[dict],
    node_pos: list[tuple[float, float]] | dict[int, tuple[float, float]],
    node_to_cluster: dict[int, int] | None = None,
    node_to_rb: dict[int, int] | None = None,
    max_grade: float = 0.14,
    n_iters: int = 120,
) -> tuple[dict[int, float], dict[int, np.ndarray]]:
    """
    Single graph-wide smooth roadbed elevation solver (bi-Laplacian longitudinal solve +
    symmetric grade clamp, zero upward-only DEM hump bias).
    Welds chain endpoints sharing a graph node / junction cluster / roundabout so
    segment-to-junction vertical steps are strictly <= 0.03 m (exact 0.0 m at welded nodes).
    Returns `(node_y, chain_y)` where `chain_y[cid]` has length `len(ch["pts"])`.
    """
    node_to_cluster = node_to_cluster or {}
    node_to_rb = node_to_rb or {}

    # Assign each graph node / cluster / roundabout a canonical solver node ID
    canon_to_sid: dict[tuple[str, int], int] = {}
    sid_h0_samples: list[list[float]] = []
    sid_is_bridge: list[bool] = []
    sid_max_grade: list[float] = []

    def _canon_key(nid: int) -> tuple[str, int]:
        if nid in node_to_cluster:
            return ("c", int(node_to_cluster[nid]))
        if nid in node_to_rb:
            return ("r", int(node_to_rb[nid]))
        return ("n", int(nid))

    def _get_canon_sid(nid: int, h_init: float, is_br: bool, mg: float) -> int:
        ck = _canon_key(nid)
        sid = canon_to_sid.get(ck)
        if sid is None:
            sid = len(sid_h0_samples)
            canon_to_sid[ck] = sid
            sid_h0_samples.append([h_init])
            sid_is_bridge.append(is_br)
            sid_max_grade.append(mg)
        else:
            sid_h0_samples[sid].append(h_init)
            sid_is_bridge[sid] = sid_is_bridge[sid] or is_br
            sid_max_grade[sid] = max(sid_max_grade[sid], mg)
        return sid

    chain_sids: dict[int, list[int]] = {}
    chain_seg_lens: dict[int, np.ndarray] = {}
    eu_list: list[int] = []
    ev_list: list[int] = []
    el_list: list[float] = []

    for ch in chains:
        pts = ch.get("pts")
        if pts is None or len(pts) < 2:
            continue
        cid = int(ch["cid"])
        n_pts = len(pts)
        dem_c = _sample_hm(hm, pts[:, 0], pts[:, 1])
        # Respect explicit bridge/overpass 3D heights where present
        h_init_arr = dem_c.astype(np.float64, copy=True)
        br_mask = np.zeros(n_pts, dtype=bool)
        for _, _, sp_e in ch.get("edge_spans", ()):
            bp = sp_e.get("bridge_pts") or sp_e.get("overpass_pts")
            if bp is not None and len(bp[1]) > 0:
                bp_xy, bp_z = bp
                for k in range(n_pts):
                    d2 = (bp_xy[:, 0] - float(pts[k, 0])) ** 2 + (bp_xy[:, 1] - float(pts[k, 1])) ** 2
                    bi = int(np.argmin(d2))
                    if float(d2[bi]) <= 36.0 and float(bp_z[bi]) > float(h_init_arr[k]):
                        h_init_arr[k] = float(bp_z[bi])
                        br_mask[k] = True

        rep_obj = int(ch["edge_spans"][0][2]["obj"]) if ch.get("edge_spans") else 9
        ch_mg = 0.28 if rep_obj in (15, 16) else float(max_grade)

        sids: list[int] = []
        for k in range(n_pts):
            if k == 0:
                sid = _get_canon_sid(int(ch["start_nid"]), float(h_init_arr[k]), bool(br_mask[k]), ch_mg)
            elif k == n_pts - 1:
                sid = _get_canon_sid(int(ch["end_nid"]), float(h_init_arr[k]), bool(br_mask[k]), ch_mg)
            else:
                sid = len(sid_h0_samples)
                sid_h0_samples.append([float(h_init_arr[k])])
                sid_is_bridge.append(bool(br_mask[k]))
                sid_max_grade.append(ch_mg)
            sids.append(sid)
        chain_sids[cid] = sids
        segs = np.diff(pts, axis=0)
        slens = np.hypot(segs[:, 0], segs[:, 1])
        chain_seg_lens[cid] = slens
        for k in range(n_pts - 1):
            u_s, v_s = sids[k], sids[k + 1]
            if u_s != v_s:
                eu_list.append(u_s)
                ev_list.append(v_s)
                el_list.append(max(0.05, float(slens[k])))

    n_sids = len(sid_h0_samples)
    if n_sids == 0:
        return {}, {}

    h0 = np.array([float(np.median(s)) for s in sid_h0_samples], dtype=np.float64)
    is_br_arr = np.asarray(sid_is_bridge, dtype=bool)
    mg_arr = np.asarray(sid_max_grade, dtype=np.float64)
    h_sol = h0.copy()

    if eu_list:
        eu = np.asarray(eu_list, dtype=np.int32)
        ev = np.asarray(ev_list, dtype=np.int32)
        el = np.asarray(el_list, dtype=np.float64)
        ew = 1.0 / np.maximum(el, 0.5)

        w_sum = np.zeros(n_sids, dtype=np.float64)
        deg = np.zeros(n_sids, dtype=np.int32)
        np.add.at(w_sum, eu, ew)
        np.add.at(w_sum, ev, ew)
        np.add.at(deg, eu, 1)
        np.add.at(deg, ev, 1)
        inv_w = np.where(w_sum > 0.0, 1.0 / np.maximum(w_sum, 1e-9), 0.0)
        is_interior = deg >= 2

        alpha = 0.015
        lam = 0.45
        for _ in range(int(n_iters)):
            nbr_sum = np.zeros(n_sids, dtype=np.float64)
            np.add.at(nbr_sum, eu, ew * h_sol[ev])
            np.add.at(nbr_sum, ev, ew * h_sol[eu])
            lap = np.where(is_interior, nbr_sum * inv_w - h_sol, 0.0)

            lap_nbr = np.zeros(n_sids, dtype=np.float64)
            np.add.at(lap_nbr, eu, ew * lap[ev])
            np.add.at(lap_nbr, ev, ew * lap[eu])
            bilap = np.where(deg > 0, lap_nbr * inv_w - lap, 0.0)

            h_sol = h_sol - (0.25 * lam) * bilap - alpha * (h_sol - h0)
            h_sol = np.clip(h_sol, h0 - 0.45, h0 + 0.45)
            h_sol = np.where(is_br_arr, np.maximum(h_sol, h0), h_sol)

        # Symmetric longitudinal grade enforcement across edges (no upward-only bias)
        edge_mg = np.maximum(mg_arr[eu], mg_arr[ev])
        for _ in range(6):
            dh = h_sol[ev] - h_sol[eu]
            lim = edge_mg * el
            over = np.abs(dh) > lim
            if not np.any(over):
                break
            excess = np.where(over, dh - np.clip(dh, -lim, lim), 0.0)
            # Pull both endpoints symmetrically toward feasible grade
            adj = np.zeros(n_sids, dtype=np.float64)
            cnt = np.zeros(n_sids, dtype=np.float64)
            np.add.at(adj, eu, 0.5 * excess)
            np.add.at(adj, ev, -0.5 * excess)
            np.add.at(cnt, eu, over.astype(np.float64))
            np.add.at(cnt, ev, over.astype(np.float64))
            has_c = cnt > 0.0
            h_sol[has_c] += adj[has_c] / cnt[has_c]
            h_sol = np.where(is_br_arr, np.maximum(h_sol, h0), h_sol)

    node_y: dict[int, float] = {}
    for ch in chains:
        cid = int(ch["cid"])
        if cid not in chain_sids:
            continue
        node_y[int(ch["start_nid"])] = float(h_sol[chain_sids[cid][0]])
        node_y[int(ch["end_nid"])] = float(h_sol[chain_sids[cid][-1]])

    chain_y: dict[int, np.ndarray] = {
        cid: np.array([float(h_sol[s]) for s in sids], dtype=np.float64)
        for cid, sids in chain_sids.items()
    }
    return node_y, chain_y


def _emit_civic_plazas(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    hm: np.ndarray,
    civic_plaza_polys: list[tuple[Polygon, int]],
    bldg_footprints: list[Polygon] | None,
    bldg_fp_tree: STRtree | None,
    excl_polys: list[Polygon] | None,
    excl_tree: STRtree | None,
    water_excl_polys: list[Polygon] | None,
    water_excl_tree: STRtree | None,
    emit_collision: bool = True,
) -> int:
    """
    Emit wall-to-wall IRLS-plane civic plazas from swissTLM3D TLM_VERKEHRSAREAL ({5,8,10})
    and TLM_VERKEHRSBAUTE_PLY (4), subtracting buildings, carriageways, and open water.
    """
    if not civic_plaza_polys:
        return 0
    total_tris = 0
    for poly_raw, surf_cls in civic_plaza_polys:
        if poly_raw is None or poly_raw.is_empty or poly_raw.area < 60.0:
            continue
        p = poly_raw.buffer(0) if not poly_raw.is_valid else poly_raw
        sub_list: list[Polygon] = []
        if bldg_fp_tree is not None and bldg_footprints:
            for bi in bldg_fp_tree.query(p):
                bp = bldg_footprints[int(bi)]
                if bp is not None and not bp.is_empty and bp.intersects(p):
                    sub_list.append(bp)
        if excl_tree is not None and excl_polys:
            for ei in excl_tree.query(p):
                ep = excl_polys[int(ei)]
                if ep is not None and not ep.is_empty and ep.intersects(p):
                    sub_list.append(ep.buffer(0.05, quad_segs=1))
        if water_excl_tree is not None and water_excl_polys:
            for wi in water_excl_tree.query(p):
                wp = water_excl_polys[int(wi)]
                if wp is not None and not wp.is_empty and wp.intersects(p):
                    sub_list.append(wp.buffer(0.25, quad_segs=1))
        rem = p.difference(unary_union(sub_list)) if sub_list else p
        if rem.is_empty or rem.area < 25.0:
            continue

        # Fit a single IRLS tilted plane across interior DEM samples of the plaza
        bx0, bz0, bx1, bz1 = p.bounds
        step_g = max(2.0, min(5.0, math.sqrt(max(1.0, p.area) / 220.0)))
        xs_g = np.arange(bx0 + 0.5 * step_g, bx1, step_g, dtype=np.float64)
        zs_g = np.arange(bz0 + 0.5 * step_g, bz1, step_g, dtype=np.float64)
        if len(xs_g) == 0 or len(zs_g) == 0:
            continue
        gx, gz = np.meshgrid(xs_g, zs_g)
        inside = shapely.contains_xy(rem, gx.ravel(), gz.ravel())
        if int(inside.sum()) < 8:
            c_pt = rem.centroid
            plane_coef = np.array([0.0, 0.0, _sample_hm_scalar(hm, float(c_pt.x), float(c_pt.y)) + GUTTER_CLEAR_M], dtype=np.float64)
            cx_bar, cz_bar = float(c_pt.x), float(c_pt.y)
        else:
            fx = gx.ravel()[inside]
            fz = gz.ravel()[inside]
            fy = _sample_hm(hm, fx, fz).astype(np.float64) + GUTTER_CLEAR_M
            cx_bar, cz_bar = float(fx.mean()), float(fz.mean())
            A = np.column_stack([fx - cx_bar, fz - cz_bar, np.ones_like(fx)])
            wts = np.ones(len(fy), dtype=np.float64)
            plane_coef = np.zeros(3, dtype=np.float64)
            for _ in range(6):
                sw = np.sqrt(wts)
                plane_coef, _, _, _ = np.linalg.lstsq(A * sw[:, None], fy * sw, rcond=None)
                res = fy - (A @ plane_coef)
                wts = 1.0 / (1.0 + (res / 0.10) ** 2)
            # Reject steep hillside polygons that aren't civic plazas
            if math.hypot(float(plane_coef[0]), float(plane_coef[1])) > 0.10:
                continue

        parts = list(rem.geoms) if hasattr(rem, "geoms") else [rem]
        for g in parts:
            if not isinstance(g, Polygon) or g.area < 12.0:
                continue
            g = orient(g, sign=1.0)
            cdt = shapely.constrained_delaunay_triangles(g)
            if cdt.is_empty:
                continue
            t_parts = list(cdt.geoms) if hasattr(cdt, "geoms") else [cdt]
            for tg in t_parts:
                if not isinstance(tg, Polygon) or tg.area < 0.02:
                    continue
                rc = list(tg.exterior.coords)
                if len(rc) < 4:
                    continue
                pts3 = []
                xs_t = []
                zs_t = []
                for vk in range(3):
                    vx, vz = float(rc[vk][0]), float(rc[vk][1])
                    vy = float(plane_coef[0] * (vx - cx_bar) + plane_coef[1] * (vz - cz_bar) + plane_coef[2])
                    pts3.append(np.array([vx, vy, vz], dtype=np.float64))
                    xs_t.append(vx)
                    zs_t.append(vz)
                tcx = (xs_t[0] + xs_t[1] + xs_t[2]) / 3.0
                tcz = (zs_t[0] + zs_t[1] + zs_t[2]) / 3.0
                tb_p = _assign_tile(tiles, tcx, tcz)
                if tb_p is None:
                    continue
                _emit_tri_up(
                    tb_p, pts3[0], pts3[1], pts3[2],
                    xs_t[0] % 500.0, xs_t[1] % 500.0, xs_t[2] % 500.0,
                    zs_t[0] % 500.0, zs_t[1] % 500.0, zs_t[2] % 500.0,
                    surf_cls, 0, 50, (242, 242, 242),
                    add_collision=False,
                )
                if emit_collision:
                    tb_p.add_col_tri_up(pts3[0], pts3[1], pts3[2])
                total_tris += 1
    return total_tris


def _emit_outer_skirt_seg(
    tb: TileStreetBuilder, hm: np.ndarray | None,
    top0: np.ndarray, top1: np.ndarray,
    is_right_order: bool,
    approx_out_x: float, approx_out_z: float,
    bevel: float,
    u0: float, u1: float, v_top: float, v_bot: float,
    surf: int, hw_dm: int,
    ao_top: int, ao_bot: int,
    overpass0: bool = False, overpass1: bool = False,
    ref_pt: tuple[float, float] | None = None,
    ref_pt2: tuple[float, float] | None = None,
    water_excl_polys: list[Polygon] | None = None,
    water_excl_tree: STRtree | None = None,
) -> None:
    """Emit outer skirt quad dropping outward along segment normal with hillside bevel flare & water exclusion."""
    if math.hypot(float(top1[0] - top0[0]), float(top1[2] - top0[2])) < 0.05:
        return
    _, _, nx, nz = _seg_outward_normal(top0, top1, approx_out_x, approx_out_z, ref_pt=ref_pt, ref_pt2=ref_pt2)
    bevel_use = bevel
    if hm is not None and not overpass0 and not overpass1:
        px0, pz0 = float(top0[0]) + nx * bevel, float(top0[2]) + nz * bevel
        px1, pz1 = float(top1[0]) + nx * bevel, float(top1[2]) + nz * bevel
        drop_est = max(
            0.0,
            float(top0[1]) - _sample_hm_scalar(hm, px0, pz0),
            float(top1[1]) - _sample_hm_scalar(hm, px1, pz1),
        )
        if drop_est > 0.28:
            bevel_use = min(0.85, max(bevel, 0.55 + 0.30 * min(1.0, (drop_est - 0.28) / 1.20)))
    bx0, bz0 = float(top0[0]) + nx * bevel_use, float(top0[2]) + nz * bevel_use
    bx1, bz1 = float(top1[0]) + nx * bevel_use, float(top1[2]) + nz * bevel_use
    if (not overpass0 and not overpass1) and water_excl_tree is not None and water_excl_polys:
        sk_line = LineString([(bx0, bz0), (bx1, bz1)])
        sk_top = LineString([(float(top0[0]), float(top0[2])), (float(top1[0]), float(top1[2]))])
        for wi in water_excl_tree.query(sk_line):
            wp = water_excl_polys[int(wi)]
            if wp.intersects(sk_line) or wp.intersects(sk_top):
                return
    if hm is not None and not overpass0:
        by0 = min(float(top0[1]) - SKIRT_DROP_M, _sample_hm_scalar(hm, bx0, bz0) - 0.14)
    else:
        by0 = float(top0[1]) - 0.34
    if hm is not None and not overpass1:
        by1 = min(float(top1[1]) - SKIRT_DROP_M, _sample_hm_scalar(hm, bx1, bz1) - 0.14)
    else:
        by1 = float(top1[1]) - 0.34
    bot0 = np.array([bx0, by0, bz0], dtype=np.float64)
    bot1 = np.array([bx1, by1, bz1], dtype=np.float64)
    out_dir = np.array([nx, 0.2, nz], dtype=np.float64)
    if is_right_order:
        _emit_quad_oriented(tb, top0, bot0, bot1, top1, out_dir, u0, u1, v_top, v_bot, surf, FEAT_OUTER_SKIRT, hw_dm, ao0=ao_top, ao1=ao_bot, add_collision=False)
    else:
        _emit_quad_oriented(tb, bot0, top0, top1, bot1, out_dir, u0, u1, v_bot, v_top, surf, FEAT_OUTER_SKIRT, hw_dm, ao0=ao_bot, ao1=ao_top, add_collision=False)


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


@dataclass
class MouthAnchor:
    x: float
    z: float
    td_x: float
    td_z: float
    nr_x: float
    nr_z: float
    y_gut: float
    y_crn: float
    y_sw: float
    hw: float
    sw: float
    curb_rise: float
    tb: float
    is_junc_or_rb: bool = True

    @property
    def m_l(self) -> np.ndarray:
        return np.array([self.x - self.nr_x * self.hw, self.z - self.nr_z * self.hw], dtype=np.float64)

    @property
    def m_r(self) -> np.ndarray:
        return np.array([self.x + self.nr_x * self.hw, self.z + self.nr_z * self.hw], dtype=np.float64)

    @property
    def m_c(self) -> np.ndarray:
        return np.array([self.x, self.z], dtype=np.float64)


def _resample_polyline_with_s(
    pts: np.ndarray,
    s_orig: np.ndarray,
    max_step: float,
    hm: np.ndarray | None = None,
    min_step: float = 4.5,
) -> tuple[np.ndarray, np.ndarray]:
    if len(pts) < 2:
        return pts, s_orig
    out_p = [pts[0]]
    out_s = [float(s_orig[0])]
    for i in range(len(pts) - 1):
        a, b = pts[i], pts[i + 1]
        sa, sb = float(s_orig[i]), float(s_orig[i + 1])
        d = float(np.hypot(b[0] - a[0], b[1] - a[1]))
        if d < 1e-4:
            continue
        step = max_step
        if hm is not None and d > min_step:
            ym = _sample_hm_scalar(hm, 0.5 * (a[0] + b[0]), 0.5 * (a[1] + b[1]))
            ya = _sample_hm_scalar(hm, a[0], a[1])
            yb = _sample_hm_scalar(hm, b[0], b[1])
            sag = abs(ym - 0.5 * (ya + yb))
            if sag > 0.08 or abs(yb - ya) > 0.90:
                step = min_step
        n = max(1, int(math.ceil(d / step)))
        for k in range(1, n + 1):
            t = k / n
            out_p.append(a + (b - a) * t)
            out_s.append(sa + (sb - sa) * t)
    return np.asarray(out_p, dtype=np.float64), np.asarray(out_s, dtype=np.float64)


def _split_polyline_with_s(
    pts_xz: np.ndarray,
    s_orig: np.ndarray,
    split_s: list[float],
) -> tuple[np.ndarray, np.ndarray]:
    if not split_s or len(pts_xz) < 2:
        return pts_xz, s_orig
    s_targets = sorted(set(s for s in split_s))
    out_p = [pts_xz[0]]
    out_so = [float(s_orig[0])]
    s_acc = 0.0
    t_idx = 0
    n_seg = len(pts_xz) - 1
    for i in range(n_seg):
        a, b = pts_xz[i], pts_xz[i + 1]
        sa_o, sb_o = float(s_orig[i]), float(s_orig[i + 1])
        seg_l = float(np.hypot(b[0] - a[0], b[1] - a[1]))
        if seg_l <= 1e-6:
            continue
        s_next = s_acc + seg_l
        skip_b = False
        while t_idx < len(s_targets) and s_targets[t_idx] <= s_next + 0.12:
            st = s_targets[t_idx]
            if st <= s_acc + 1e-3:
                t_idx += 1
                continue
            if i < n_seg - 1 and abs(s_next - st) <= 0.12:
                # Snap interior vertex b directly to st to avoid <12cm slivers
                alpha = max(0.0, min(1.0, (st - s_acc) / seg_l))
                out_p.append(a + (b - a) * alpha)
                out_so.append(sa_o + (sb_o - sa_o) * alpha)
                skip_b = True
                t_idx += 1
                break
            if st < s_next - 1e-3:
                alpha = (st - s_acc) / seg_l
                out_p.append(a + (b - a) * alpha)
                out_so.append(sa_o + (sb_o - sa_o) * alpha)
            t_idx += 1
        if not skip_b:
            out_p.append(b)
            out_so.append(sb_o)
        s_acc = s_next
        while t_idx < len(s_targets) and s_targets[t_idx] <= s_acc + 1e-3:
            t_idx += 1
    return np.asarray(out_p, dtype=np.float64), np.asarray(out_so, dtype=np.float64)


def _slice_polyline_with_s(
    pts_xz: np.ndarray,
    s_orig: np.ndarray,
    s_start: float,
    s_end: float,
) -> tuple[np.ndarray, np.ndarray]:
    """Slice polyline and its parallel s_orig array to arc-length range [s_start, s_end]."""
    if len(pts_xz) < 2 or s_end <= s_start + 1e-6:
        return np.empty((0, 2), dtype=np.float64), np.empty(0, dtype=np.float64)
    seg_l = np.hypot(np.diff(pts_xz[:, 0]), np.diff(pts_xz[:, 1]))
    raw_s = np.concatenate([[0.0], np.cumsum(seg_l)])
    sliced_p: list[np.ndarray] = []
    sliced_s: list[float] = []
    for i in range(len(pts_xz) - 1):
        sa, sb = float(raw_s[i]), float(raw_s[i + 1])
        if sb <= sa + 1e-6:
            continue
        if sb < s_start - 1e-6 or sa > s_end + 1e-6:
            continue
        so_a, so_b = float(s_orig[i]), float(s_orig[i + 1])
        if not sliced_p:
            if sa < s_start:
                alpha = (s_start - sa) / (sb - sa)
                sliced_p.append(pts_xz[i] + (pts_xz[i + 1] - pts_xz[i]) * alpha)
                sliced_s.append(so_a + (so_b - so_a) * alpha)
            else:
                sliced_p.append(pts_xz[i].copy())
                sliced_s.append(so_a)
        if sb >= s_end - 1e-6:
            if sb > s_end + 1e-6:
                alpha = (s_end - sa) / (sb - sa)
                sliced_p.append(pts_xz[i] + (pts_xz[i + 1] - pts_xz[i]) * alpha)
                sliced_s.append(so_a + (so_b - so_a) * alpha)
            else:
                sliced_p.append(pts_xz[i + 1].copy())
                sliced_s.append(so_b)
            break
        else:
            sliced_p.append(pts_xz[i + 1].copy())
            sliced_s.append(so_b)
    if len(sliced_p) < 2:
        return np.empty((0, 2), dtype=np.float64), np.empty(0, dtype=np.float64)
    return np.asarray(sliced_p, dtype=np.float64), np.asarray(sliced_s, dtype=np.float64)


def _intersect_rays_2d(
    p0: np.ndarray,
    d0: np.ndarray,
    p1: np.ndarray,
    d1: np.ndarray,
) -> tuple[float, float, np.ndarray] | None:
    det = float(-d0[0] * d1[1] + d0[1] * d1[0])
    if abs(det) < 1e-6:
        return None
    dx = float(p1[0] - p0[0])
    dz = float(p1[1] - p0[1])
    t0 = (dx * (-float(d1[1])) - dz * (-float(d1[0]))) / det
    t1 = (float(d0[0]) * dz - float(d0[1]) * dx) / det
    pt = p0 + t0 * d0
    return t0, t1, pt


def _subdivide_chord_2d(p0: np.ndarray, p1: np.ndarray, max_seg: float = 4.0) -> list[np.ndarray]:
    d = float(np.hypot(p1[0] - p0[0], p1[1] - p0[1]))
    n = max(1, int(math.ceil(d / max_seg)))
    return [p0 + (p1 - p0) * (k / n) for k in range(n + 1)]


def _assign_tile(tiles: dict[tuple[int, int], TileStreetBuilder], cx: float, cz: float) -> TileStreetBuilder | None:
    if abs(cx) > HALF_EXTENT_M or abs(cz) > HALF_EXTENT_M:
        return None
    tx = max(0, min(TILE_GRID - 1, int(math.floor((cx + HALF_EXTENT_M) / TILE_SIZE_M))))
    tz = max(0, min(TILE_GRID - 1, int(math.floor((cz + HALF_EXTENT_M) / TILE_SIZE_M))))
    return tiles[(tx, tz)]


def _emit_poly_cdt_subdiv(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    hm: np.ndarray,
    poly: Polygon | MultiPolygon,
    boundary_y_map: dict[tuple[int, int], tuple[float, int]],
    poly_cx: float,
    poly_cz: float,
    tb_junc: float,
    road_surf: int,
    hw_dm: int,
    max_edge: float = 5.0,
    max_passes: int = 3,
    fixed_y: float | None = None,
    fixed_ao: int = 248,
    emit_collision: bool = True,
    out_boundary_pts: list[np.ndarray] | None = None,
    feat_mask: int = 0,
    rb_island_poly: Polygon | None = None,
) -> list[Polygon]:
    """Triangulate polygon via Constrained Delaunay + interior longest-edge bisection."""
    if poly.is_empty:
        return []
    if not poly.is_valid or not poly.is_simple:
        poly = poly.buffer(0)
    if poly.is_empty:
        return []
    geoms = list(poly.geoms) if hasattr(poly, "geoms") else [poly]
    valid_polys: list[Polygon] = []

    for g in geoms:
        if not isinstance(g, Polygon) or g.area < 0.05:
            continue
        g = orient(g, sign=1.0)
        valid_polys.append(g)
        cdt = shapely.constrained_delaunay_triangles(g)
        if cdt.is_empty:
            continue

        verts_xz: list[tuple[float, float]] = []
        vert_y: list[float] = []
        vert_ao: list[int] = []
        is_locked: list[bool] = []
        vmap: dict[tuple[int, int], int] = {}
        tris: list[tuple[int, int, int]] = []

        def get_vid(x: float, z: float) -> int:
            key = (int(round(x * 1e4)), int(round(z * 1e4)))
            vid = vmap.get(key)
            if vid is not None:
                return vid
            vid = len(verts_xz)
            vmap[key] = vid
            verts_xz.append((x, z))
            b_hit = boundary_y_map.get(key)
            if b_hit is not None:
                vy, vao = b_hit
                locked = True
            elif fixed_y is not None:
                vy, vao = fixed_y, fixed_ao
                locked = False
            else:
                vy = _sample_hm_scalar(hm, x, z) + GUTTER_CLEAR_M + tb_junc + 0.35 * CROWN_M
                vao = 248
                locked = False
            vert_y.append(float(vy))
            vert_ao.append(int(vao))
            is_locked.append(locked)
            return vid

        tri_geoms = list(cdt.geoms) if hasattr(cdt, "geoms") else [cdt]
        for tg in tri_geoms:
            if not isinstance(tg, Polygon):
                continue
            rc = list(tg.exterior.coords)
            if len(rc) < 4:
                continue
            i0 = get_vid(float(rc[0][0]), float(rc[0][1]))
            i1 = get_vid(float(rc[1][0]), float(rc[1][1]))
            i2 = get_vid(float(rc[2][0]), float(rc[2][1]))
            if i0 != i1 and i1 != i2 and i2 != i0:
                tris.append((i0, i1, i2))

        # Solve interior vertex elevations harmonically from locked boundary / MouthAnchor heights
        # (never re-sampling raw DEM inside junction/roundabout interiors).
        if fixed_y is None and tris:
            locked_ys = [vert_y[vi] for vi, lk in enumerate(is_locked) if lk]
            if locked_ys:
                mean_locked_y = sum(locked_ys) / len(locked_ys)
                nbrs: list[set[int]] = [set() for _ in range(len(verts_xz))]
                for a, b, c in tris:
                    nbrs[a].add(b)
                    nbrs[a].add(c)
                    nbrs[b].add(a)
                    nbrs[b].add(c)
                    nbrs[c].add(a)
                    nbrs[c].add(b)
                for vi in range(len(verts_xz)):
                    if not is_locked[vi]:
                        vert_y[vi] = mean_locked_y
                for _ in range(32):
                    max_delta = 0.0
                    for vi in range(len(verts_xz)):
                        if is_locked[vi] or not nbrs[vi]:
                            continue
                        w_sum = 0.0
                        wy_sum = 0.0
                        vx_i, vz_i = verts_xz[vi]
                        for nb in nbrs[vi]:
                            d_nb = max(0.05, math.hypot(verts_xz[nb][0] - vx_i, verts_xz[nb][1] - vz_i))
                            w_nb = 1.0 / d_nb
                            w_sum += w_nb
                            wy_sum += w_nb * vert_y[nb]
                        if w_sum > 0.0:
                            ny_v = wy_sum / w_sum
                            diff = abs(ny_v - vert_y[vi])
                            if diff > max_delta:
                                max_delta = diff
                            vert_y[vi] = ny_v
                    if max_delta < 1e-4:
                        break

        # Interior-only longest-edge midpoint bisection (never splits boundary edges)
        for _ in range(max_passes):
            edge_tris: dict[tuple[int, int], list[int]] = defaultdict(list)
            for ti, (a, b, c) in enumerate(tris):
                for u, v in ((a, b), (b, c), (c, a)):
                    ek = (u, v) if u < v else (v, u)
                    edge_tris[ek].append(ti)

            long_interior: list[tuple[float, tuple[int, int]]] = []
            for ek, tlist in edge_tris.items():
                if len(tlist) != 2:
                    continue
                u, v = ek
                d = math.hypot(verts_xz[u][0] - verts_xz[v][0], verts_xz[u][1] - verts_xz[v][1])
                if d > max_edge:
                    long_interior.append((d, ek))

            if not long_interior:
                break
            long_interior.sort(key=lambda item: item[0], reverse=True)
            tri_used = [False] * len(tris)
            new_tris: list[tuple[int, int, int]] = []
            split_edges: dict[tuple[int, int], int] = {}

            for _, ek in long_interior:
                t0, t1 = edge_tris[ek]
                if tri_used[t0] or tri_used[t1]:
                    continue
                u, v = ek
                mx = 0.5 * (verts_xz[u][0] + verts_xz[v][0])
                mz = 0.5 * (verts_xz[u][1] + verts_xz[v][1])
                if fixed_y is not None:
                    my = fixed_y
                else:
                    # Exact harmonic midpoint interpolation (no raw DEM hump re-sampling)
                    my = 0.5 * (vert_y[u] + vert_y[v])
                mid_id = len(verts_xz)
                verts_xz.append((mx, mz))
                vert_y.append(float(my))
                vert_ao.append(fixed_ao if fixed_y is not None else 248)
                is_locked.append(False)
                split_edges[ek] = mid_id
                tri_used[t0] = True
                tri_used[t1] = True

                for tid in (t0, t1):
                    a, b, c = tris[tid]
                    # Rotate so (a, b) is the split edge
                    if (a, b) == (u, v) or (b, a) == (u, v):
                        pass
                    elif (b, c) == (u, v) or (c, b) == (u, v):
                        a, b, c = b, c, a
                    else:
                        a, b, c = c, a, b
                    new_tris.append((a, mid_id, c))
                    new_tris.append((mid_id, b, c))

            if not split_edges:
                break
            for ti, t in enumerate(tris):
                if not tri_used[ti]:
                    new_tris.append(t)
            tris = new_tris

        # Emit triangles assigned by centroid
        use_local_uv = road_surf in (SURF_OLD_TOWN_PAVES, SURF_PLAZA_PAVES, SURF_SIDEWALK_GRANITE, SURF_ROUNDABOUT_ISLAND)
        is_rb_marking = (feat_mask & FEAT_ROUNDABOUT_MARKING) != 0
        rb_r_ref = 6.0
        if is_rb_marking and rb_island_poly is not None and not rb_island_poly.is_empty:
            rb_r_ref = max(3.5, math.sqrt(rb_island_poly.area / math.pi) + 2.5)
        for a, b, c in tris:
            ax, az = verts_xz[a]
            bx, bz = verts_xz[b]
            cx_v, cz_v = verts_xz[c]
            tcx = (ax + bx + cx_v) / 3.0
            tcz = (az + bz + cz_v) / 3.0
            tb_tile = _assign_tile(tiles, tcx, tcz)
            if tb_tile is None:
                continue
            pa = np.array([ax, vert_y[a], az], dtype=np.float64)
            pb = np.array([bx, vert_y[b], bz], dtype=np.float64)
            pc = np.array([cx_v, vert_y[c], cz_v], dtype=np.float64)
            n = np.cross(pb - pa, pc - pa)
            if float(n[1]) <= 0.0:
                pb, pc = pc, pb
                b, c = c, b
                ax, az = verts_xz[a]
                bx, bz = verts_xz[b]
                cx_v, cz_v = verts_xz[c]
            if out_boundary_pts is not None:
                for vid, pt_arr in ((a, pa), (b, pb), (c, pc)):
                    if is_locked[vid]:
                        out_boundary_pts.append(pt_arr)
            if is_rb_marking:
                # Encode u = ring_arc_m, v = dist_from_island_curb_m (unwrap seam per-triangle)
                ang_a = math.atan2(az - poly_cz, ax - poly_cx)
                ang_b = math.atan2(bz - poly_cz, bx - poly_cx)
                ang_c = math.atan2(cz_v - poly_cz, cx_v - poly_cx)
                if ang_b - ang_a > math.pi:
                    ang_b -= 2.0 * math.pi
                elif ang_b - ang_a < -math.pi:
                    ang_b += 2.0 * math.pi
                if ang_c - ang_a > math.pi:
                    ang_c -= 2.0 * math.pi
                elif ang_c - ang_a < -math.pi:
                    ang_c += 2.0 * math.pi
                ua, ub, uc = ang_a * rb_r_ref, ang_b * rb_r_ref, ang_c * rb_r_ref
                if rb_island_poly is not None and not rb_island_poly.is_empty:
                    va = float(rb_island_poly.exterior.distance(Point(ax, az)))
                    vb = float(rb_island_poly.exterior.distance(Point(bx, bz)))
                    vc = float(rb_island_poly.exterior.distance(Point(cx_v, cz_v)))
                else:
                    va = math.hypot(ax - poly_cx, az - poly_cz)
                    vb = math.hypot(bx - poly_cx, bz - poly_cz)
                    vc = math.hypot(cx_v - poly_cx, cz_v - poly_cz)
            elif use_local_uv:
                ua, ub, uc = ax - poly_cx, bx - poly_cx, cx_v - poly_cx
                va, vb, vc = az - poly_cz, bz - poly_cz, cz_v - poly_cz
            else:
                ua = ub = uc = 0.0
                va = vb = vc = 0.0
            tb_tile.add_tri_ccw(
                pa, pb, pc,
                ua, ub, uc, va, vb, vc,
                road_surf, feat_mask, hw_dm,
                ao=(vert_ao[a], vert_ao[b], vert_ao[c]),
                add_collision=emit_collision,
            )

    return valid_polys


def _dist_pt_to_seg_2d(px: float, pz: float, ax: float, az: float, bx: float, bz: float) -> float:
    dx, dz = bx - ax, bz - az
    len2 = dx * dx + dz * dz
    if len2 <= 1e-12:
        return math.hypot(px - ax, pz - az)
    t = max(0.0, min(1.0, ((px - ax) * dx + (pz - az) * dz) / len2))
    return math.hypot(px - (ax + t * dx), pz - (az + t * dz))


def _pt_in_deck_union(
    px: float,
    pz: float,
    py: float,
    all_deck_polys: list[tuple[Polygon, float, float]] | None,
    all_deck_tree: STRtree | None,
    margin: float = 0.02,
) -> bool:
    if all_deck_tree is None or not all_deck_polys:
        return False
    pt = Point(px, pz)
    hits: list[Polygon] = []
    for idx in all_deck_tree.query(pt.buffer(0.05)):
        poly_d, ymin_d, ymax_d = all_deck_polys[int(idx)]
        if py < ymin_d - 1.8 or py > ymax_d + 1.8:
            continue
        if poly_d.distance(pt) <= 0.04:
            hits.append(poly_d)
    if not hits:
        return False
    geom = hits[0] if len(hits) == 1 else unary_union(hits)
    return bool(geom.contains(pt) and geom.boundary.distance(pt) > margin)


def _pt_in_other_cw(
    px: float,
    pz: float,
    py: float,
    chain_cw_polys: list[tuple[int, int, float, Polygon, float, float]] | None,
    chain_cw_tree: STRtree | None,
    exclude_cid: int = -1,
    chain_cw_deep: list[tuple[Polygon, float, float]] | None = None,
    chain_cw_deep_tree: STRtree | None = None,
    self_s_mid: float | None = None,
    min_self_s_gap: float = 5.0,
) -> bool:
    pt = Point(px, pz)
    if chain_cw_tree is not None and chain_cw_polys:
        for idx in chain_cw_tree.query(pt):
            cid_o, _, s_mid_o, poly_o, ymin_o, ymax_o = chain_cw_polys[int(idx)]
            if py < ymin_o - 1.8 or py > ymax_o + 1.8:
                continue
            if cid_o == exclude_cid:
                if self_s_mid is not None and abs(self_s_mid - s_mid_o) > min_self_s_gap and poly_o.contains(pt):
                    return True
                continue
            if poly_o.contains(pt):
                return True
    if chain_cw_deep_tree is not None and chain_cw_deep:
        for idx in chain_cw_deep_tree.query(pt):
            poly_d, ymin_d, ymax_d = chain_cw_deep[int(idx)]
            if py < ymin_d - 1.8 or py > ymax_d + 1.8:
                continue
            if poly_d.contains(pt):
                return True
    return False


def _surviving_edge_subspans(
    a_xz: tuple[float, float],
    b_xz: tuple[float, float],
    bu_pad,
    min_len: float = 0.15,
) -> list[tuple[float, float]]:
    """Return sorted [(t0, t1), ...] sub-spans along [a_xz, b_xz] outside bu_pad with length >= min_len."""
    if bu_pad is None:
        return [(0.0, 1.0)]
    dx = b_xz[0] - a_xz[0]
    dz = b_xz[1] - a_xz[1]
    len2 = dx * dx + dz * dz
    if len2 <= 1e-12:
        return []
    edge_len = math.sqrt(len2)
    if edge_len < min_len:
        return []
    rem = LineString([a_xz, b_xz]).difference(bu_pad)
    if rem.is_empty:
        return []
    spans: list[tuple[float, float]] = []
    stack = [rem]
    while stack:
        g = stack.pop()
        if g.is_empty:
            continue
        if isinstance(g, LineString):
            if g.length < min_len:
                continue
            c0 = g.coords[0]
            c1 = g.coords[-1]
            ta = ((float(c0[0]) - a_xz[0]) * dx + (float(c0[1]) - a_xz[1]) * dz) / len2
            tb = ((float(c1[0]) - a_xz[0]) * dx + (float(c1[1]) - a_xz[1]) * dz) / len2
            t0 = max(0.0, min(ta, tb))
            t1 = min(1.0, max(ta, tb))
            if (t1 - t0) * edge_len >= min_len:
                spans.append((t0, t1))
        elif hasattr(g, "geoms"):
            stack.extend(g.geoms)
    if not spans:
        return []
    spans.sort()
    merged: list[tuple[float, float]] = [spans[0]]
    for t0, t1 in spans[1:]:
        if t0 <= merged[-1][1] + 1e-4:
            merged[-1] = (merged[-1][0], max(merged[-1][1], t1))
        else:
            merged.append((t0, t1))
    return merged


def _query_deck_blockers(
    poly_2d: Polygon,
    y_mid: float,
    all_deck_polys: list[tuple[Polygon, float, float]] | None,
    all_deck_tree: STRtree | None,
    min_area: float = 0.002,
    dy_tol: float = 1.8,
):
    """Return union of same-level deck polygons overlapping poly_2d by > min(min_area, 0.15 * area), or None."""
    if all_deck_tree is None or not all_deck_polys or poly_2d.is_empty or poly_2d.area <= 1e-4:
        return None
    eff_min = min(min_area, 0.15 * poly_2d.area)
    hits: list[Polygon] = []
    for idx in all_deck_tree.query(poly_2d):
        poly_d, ymin_d, ymax_d = all_deck_polys[int(idx)]
        if y_mid < ymin_d - dy_tol or y_mid > ymax_d + dy_tol:
            continue
        if poly_2d.intersects(poly_d) and poly_2d.intersection(poly_d).area > eff_min:
            hits.append(poly_d)
    if not hits:
        return None
    return hits[0] if len(hits) == 1 else unary_union(hits)


def _emit_curved_curb_sw(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    hm: np.ndarray,
    pts_xz: np.ndarray,
    out_n: np.ndarray,
    y_gut: np.ndarray,
    sw_arr: np.ndarray,
    rise_arr: np.ndarray,
    hw_dm: int,
    road_surf: int,
    poly_inner_prep=None,
    emit_collision: bool = True,
    u_offset: float = 0.0,
    is_island: bool = False,
    all_poly_inners: list[Polygon] | None = None,
    poly_inner_tree: STRtree | None = None,
    chain_cw_polys: list[tuple[int, int, float, Polygon, float, float]] | None = None,
    chain_cw_tree: STRtree | None = None,
    exclude_cid: int = -1,
    chain_cw_deep: list[tuple[Polygon, float, float]] | None = None,
    chain_cw_deep_tree: STRtree | None = None,
    all_deck_polys: list[tuple[Polygon, float, float]] | None = None,
    all_deck_tree: STRtree | None = None,
    blocker_union=None,
    owner_poly_prep=None,
    emitted_sw_polys: list[tuple[Polygon, float, float]] | None = None,
    pending_sw_outer_edges: list[tuple] | None = None,
    water_excl_polys: list[Polygon] | None = None,
    water_excl_tree: STRtree | None = None,
) -> None:
    """Emit curved granite curb face, wrap-around sidewalk, outer skirt, and collision bevel."""
    m = len(pts_xz)
    if m < 2:
        return
    # Keep y_gut locked to adjacent asphalt gutter elevation (never alter it here or curb bottom detaches)
    y_gut = y_gut.copy()
    s_arc = np.zeros(m, dtype=np.float64)
    for k in range(1, m):
        s_arc[k] = s_arc[k - 1] + float(np.hypot(pts_xz[k, 0] - pts_xz[k - 1, 0], pts_xz[k, 1] - pts_xz[k - 1, 1]))

    # Clamp sidewalk width where needed so outward sidewalk never intrudes into junction asphalt or adjacent carriageways
    sw_eff = sw_arr.copy()
    if poly_inner_prep is not None or chain_cw_tree is not None or all_deck_tree is not None:
        for k in range(m):
            if sw_eff[k] <= 0.05:
                continue
            cand_x = float(pts_xz[k, 0] + out_n[k, 0] * (0.04 + sw_eff[k]))
            cand_z = float(pts_xz[k, 1] + out_n[k, 1] * (0.04 + sw_eff[k]))
            cand_y = float(y_gut[k] + rise_arr[k])
            hit_j = poly_inner_prep is not None and poly_inner_prep.contains(Point(cand_x, cand_z))
            hit_c = (not is_island) and chain_cw_tree is not None and _pt_in_other_cw(cand_x, cand_z, cand_y, chain_cw_polys, chain_cw_tree, exclude_cid)
            hit_u = (not is_island) and all_deck_tree is not None and _pt_in_deck_union(cand_x, cand_z, cand_y, all_deck_polys, all_deck_tree, margin=0.02)
            if hit_j or hit_c or hit_u:
                lo, hi = 0.0, float(sw_eff[k])
                for _ in range(7):
                    mid = 0.5 * (lo + hi)
                    px = float(pts_xz[k, 0] + out_n[k, 0] * (0.04 + mid))
                    pz = float(pts_xz[k, 1] + out_n[k, 1] * (0.04 + mid))
                    bj = poly_inner_prep is not None and poly_inner_prep.contains(Point(px, pz))
                    bc = (not is_island) and chain_cw_tree is not None and _pt_in_other_cw(px, pz, cand_y, chain_cw_polys, chain_cw_tree, exclude_cid)
                    bu = (not is_island) and all_deck_tree is not None and _pt_in_deck_union(px, pz, cand_y, all_deck_polys, all_deck_tree, margin=0.02)
                    if bj or bc or bu:
                        hi = mid
                    else:
                        lo = mid
                sw_eff[k] = lo if lo > 0.08 else 0.0

    # Clip outward sidewalk on non-island curved curbs against open stream corridors (water_excl_polys)
    water_clipped_k = np.zeros(m, dtype=bool)
    if (not is_island) and water_excl_tree is not None and water_excl_polys:
        for k in range(m):
            if sw_eff[k] <= 0.05:
                continue
            px_w, pz_w = float(pts_xz[k, 0]), float(pts_xz[k, 1])
            cx_w = px_w + float(out_n[k, 0]) * 0.04
            cz_w = pz_w + float(out_n[k, 1]) * 0.04
            ox_w = px_w + float(out_n[k, 0]) * (0.04 + float(sw_eff[k]))
            oz_w = pz_w + float(out_n[k, 1]) * (0.04 + float(sw_eff[k]))
            sw_seg_w = LineString([(cx_w, cz_w), (ox_w, oz_w)])
            for wi in water_excl_tree.query(sw_seg_w):
                wp = water_excl_polys[int(wi)]
                if wp.intersects(sw_seg_w):
                    water_clipped_k[k] = True
                    diff_w = sw_seg_w.difference(wp)
                    if diff_w.is_empty:
                        sw_eff[k] = 0.0
                    else:
                        d_rem_w = float(Point(cx_w, cz_w).distance(diff_w.boundary)) if not isinstance(diff_w, LineString) else float(diff_w.length)
                        if d_rem_w < 0.35 or wp.contains(Point(cx_w, cz_w)):
                            sw_eff[k] = 0.0
                        else:
                            sw_eff[k] = min(float(sw_eff[k]), d_rem_w)
                    if sw_eff[k] <= 0.05:
                        sw_eff[k] = 0.0
                        break

    ref_hw = hw_dm * 0.1
    bu_pad = blocker_union
    for k in range(m - 1):
        p0_raw, p1_raw = pts_xz[k], pts_xz[k + 1]
        n0_raw, n1_raw = out_n[k], out_n[k + 1]
        yg0_raw, yg1_raw = float(y_gut[k]), float(y_gut[k + 1])
        sw0_raw, sw1_raw = float(sw_eff[k]), float(sw_eff[k + 1])
        r0_raw, r1_raw = float(rise_arr[k]), float(rise_arr[k + 1])
        u0_raw = (u_offset + float(s_arc[k])) % 3000.0
        u1_raw = u0_raw + float(s_arc[k + 1] - s_arc[k])

        arc_spans = _surviving_edge_subspans(
            (float(p0_raw[0]), float(p0_raw[1])),
            (float(p1_raw[0]), float(p1_raw[1])),
            bu_pad,
            min_len=0.15,
        )
        for t0, t1 in arc_spans:
            if t0 == 0.0 and t1 == 1.0:
                p0, p1 = p0_raw, p1_raw
                n0, n1 = n0_raw, n1_raw
                yg0, yg1 = yg0_raw, yg1_raw
                sw0, sw1 = sw0_raw, sw1_raw
                r0, r1 = r0_raw, r1_raw
                u0, u1 = u0_raw, u1_raw
            else:
                p0 = p0_raw + (p1_raw - p0_raw) * t0
                p1 = p0_raw + (p1_raw - p0_raw) * t1
                n0_u = n0_raw + (n1_raw - n0_raw) * t0
                n1_u = n0_raw + (n1_raw - n0_raw) * t1
                n0 = n0_u / max(1e-9, float(np.hypot(n0_u[0], n0_u[1])))
                n1 = n1_u / max(1e-9, float(np.hypot(n1_u[0], n1_u[1])))
                yg0 = yg0_raw + (yg1_raw - yg0_raw) * t0
                yg1 = yg0_raw + (yg1_raw - yg0_raw) * t1
                sw0 = sw0_raw + (sw1_raw - sw0_raw) * t0
                sw1 = sw0_raw + (sw1_raw - sw0_raw) * t1
                r0 = r0_raw + (r1_raw - r0_raw) * t0
                r1 = r0_raw + (r1_raw - r0_raw) * t1
                u0 = u0_raw + (u1_raw - u0_raw) * t0
                u1 = u0_raw + (u1_raw - u0_raw) * t1

            mid_x = 0.5 * float(p0[0] + p1[0])
            mid_z = 0.5 * float(p0[1] + p1[1])
            tb = _assign_tile(tiles, mid_x, mid_z)
            if tb is None:
                continue

            g0 = np.array([p0[0], yg0, p0[1]], dtype=np.float64)
            g1 = np.array([p1[0], yg1, p1[1]], dtype=np.float64)

            has_curb = ((sw0 > 0.05 or sw1 > 0.05) and not (water_clipped_k[k] and water_clipped_k[k + 1] and (sw0 <= 0.05 or sw1 <= 0.05))) or (is_island and (r0 > 0.02 or r1 > 0.02))
            if has_curb and (not is_island) and water_excl_tree is not None and water_excl_polys:
                c_mid_w = Point(0.5 * float(p0[0] + p1[0]), 0.5 * float(p0[1] + p1[1]))
                if any(water_excl_polys[int(wi)].contains(c_mid_w) for wi in water_excl_tree.query(c_mid_w)):
                    has_curb = False
            if has_curb:
                ys0 = yg0 + r0
                ys1 = yg1 + r1
                c0 = np.array([p0[0] + n0[0] * 0.04, ys0, p0[1] + n0[1] * 0.04], dtype=np.float64)
                c1 = np.array([p1[0] + n1[0] * 0.04, ys1, p1[1] + n1[1] * 0.04], dtype=np.float64)
                c0, c1, curb_in_dir = _ensure_curb_outward(g0, g1, c0, c1, float(n0[0] + n1[0]), float(n0[1] + n1[1]), is_right=False)
                curb_cen1 = (g0 + g1 + c1) / 3.0
                curb_cen2 = (g0 + c1 + c0) / 3.0
                cop0_chk = (p0[0] + n0[0] * CURB_TOTAL_W_M, ys0, p0[1] + n0[1] * CURB_TOTAL_W_M)
                cop1_chk = (p1[0] + n1[0] * CURB_TOTAL_W_M, ys1, p1[1] + n1[1] * CURB_TOTAL_W_M)
                curb_pts = (
                    curb_cen1,
                    curb_cen2,
                    0.5 * (g0 + g1),
                    0.5 * (c0 + c1),
                    c0,
                    c1,
                )
                skip_curb = False
                if poly_inner_prep is not None and any(
                    poly_inner_prep.contains(Point(float(cp[0]), float(cp[2])))
                    for cp in (*curb_pts, cop0_chk, cop1_chk, (0.5 * (cop0_chk[0] + cop1_chk[0]), 0.0, 0.5 * (cop0_chk[2] + cop1_chk[2])))
                ):
                    skip_curb = True
                if not skip_curb and poly_inner_tree is not None and all_poly_inners:
                    for cp in (*curb_pts, cop0_chk, cop1_chk, (0.5 * (cop0_chk[0] + cop1_chk[0]), 0.0, 0.5 * (cop0_chk[2] + cop1_chk[2]))):
                        pt_c = Point(float(cp[0]), float(cp[2]))
                        if any(all_poly_inners[int(ci)].contains(pt_c) for ci in poly_inner_tree.query(pt_c)):
                            skip_curb = True
                            break
                if not skip_curb and (chain_cw_tree is not None or chain_cw_deep_tree is not None) and not is_island:
                    if any(
                        _pt_in_other_cw(float(cp[0]), float(cp[2]), float(cp[1]), chain_cw_polys, chain_cw_tree, exclude_cid, chain_cw_deep, chain_cw_deep_tree)
                        for cp in curb_pts
                    ):
                        skip_curb = True
                if not skip_curb and all_deck_tree is not None and not is_island:
                    if any(
                        _pt_in_deck_union(float(cp[0]), float(cp[2]), float(cp[1]), all_deck_polys, all_deck_tree, margin=0.02)
                        for cp in curb_pts
                    ):
                        skip_curb = True
                if skip_curb:
                    continue

                # 3-face extruded Valais granite curb (riser + chamfer + 15 cm coping top)
                c0, c1 = _emit_granite_curb_profile(
                    tb, g0, g1, n0, n1, r0, r1, u0, u1, ref_hw, hw_dm,
                    is_right=False, add_collision=False,
                )

                eff_sw0 = max(sw0, 0.35 if is_island else 0.0)
                eff_sw1 = max(sw1, 0.35 if is_island else 0.0)
                outer_off0 = max(CURB_TOTAL_W_M, 0.04 + eff_sw0)
                outer_off1 = max(CURB_TOTAL_W_M, 0.04 + eff_sw1)
                s0 = np.array([p0[0] + n0[0] * outer_off0, ys0, p0[1] + n0[1] * outer_off0], dtype=np.float64)
                s1 = np.array([p1[0] + n1[0] * outer_off1, ys1, p1[1] + n1[1] * outer_off1], dtype=np.float64)
                v_out = ref_hw + 0.5 * (outer_off0 + outer_off1)

                skip_sw = (outer_off0 - CURB_TOTAL_W_M <= 0.03) and (outer_off1 - CURB_TOTAL_W_M <= 0.03)
                sw_bu = None
                if (not skip_sw) and (eff_sw0 > 0.05 or eff_sw1 > 0.05):
                    sw_cen1 = (c0 + c1 + s1) / 3.0
                    sw_cen2 = (c0 + s1 + s0) / 3.0
                    sw_pts = (sw_cen1, sw_cen2, s0, s1, 0.5 * (s0 + s1))
                    if poly_inner_prep is not None and any(
                        poly_inner_prep.contains(Point(float(sp[0]), float(sp[2]))) for sp in sw_pts
                    ):
                        skip_sw = True
                    if not skip_sw and poly_inner_tree is not None and all_poly_inners:
                        for sp in sw_pts:
                            pt_s = Point(float(sp[0]), float(sp[2]))
                            if any(all_poly_inners[int(ci)].distance(pt_s) < 0.01 for ci in poly_inner_tree.query(pt_s.buffer(0.02))):
                                skip_sw = True
                                break
                    if not skip_sw and (chain_cw_tree is not None or chain_cw_deep_tree is not None) and not is_island:
                        if any(
                            _pt_in_other_cw(float(sp[0]), float(sp[2]), float(sp[1]), chain_cw_polys, chain_cw_tree, exclude_cid, chain_cw_deep, chain_cw_deep_tree)
                            for sp in sw_pts
                        ):
                            skip_sw = True
                    if not skip_sw and all_deck_tree is not None and not is_island:
                        if any(
                            _pt_in_deck_union(float(sp[0]), float(sp[2]), float(sp[1]), all_deck_polys, all_deck_tree, margin=0.02)
                            for sp in sw_pts
                        ):
                            skip_sw = True
                    if not skip_sw:
                        if not is_island and all_deck_tree is not None:
                            q_sw = Polygon([(float(c0[0]), float(c0[2])), (float(c1[0]), float(c1[2])), (float(s1[0]), float(s1[2])), (float(s0[0]), float(s0[2]))])
                            if not q_sw.is_valid:
                                q_sw = q_sw.buffer(0)
                            sw_bu = _query_deck_blockers(q_sw, 0.5 * (ys0 + ys1), all_deck_polys, all_deck_tree)
                        else:
                            q_sw = Polygon([(float(c0[0]), float(c0[2])), (float(c1[0]), float(c1[2])), (float(s1[0]), float(s1[2])), (float(s0[0]), float(s0[2]))])
                            if not q_sw.is_valid:
                                q_sw = q_sw.buffer(0)
                        if sw_bu is not None:
                            sw_em = _clip_emit_quad_half(
                                tb, c0, s0, s1, c1,
                                u0, u1, ref_hw + 0.04, v_out,
                                SURF_SIDEWALK_GRANITE, 0, hw_dm, 242, 225, sw_bu, emit_collision,
                            )
                            if emitted_sw_polys is not None:
                                ymin_sw, ymax_sw = min(ys0, ys1), max(ys0, ys1)
                                for gp_sw in sw_em:
                                    emitted_sw_polys.append((gp_sw, ymin_sw, ymax_sw))
                        else:
                            _emit_quad_up(
                                tb, c0, s0, s1, c1,
                                u0, u1, ref_hw + 0.04, v_out,
                                SURF_SIDEWALK_GRANITE, 0, hw_dm, ao_a=242, ao_b=225, add_collision=False,
                            )
                            if emitted_sw_polys is not None and not q_sw.is_empty and q_sw.area > 0.01:
                                emitted_sw_polys.append((q_sw, min(ys0, ys1), max(ys0, ys1)))

                if emit_collision and not skip_sw:
                    if sw_bu is not None:
                        pass
                    elif eff_sw0 >= 0.80 and eff_sw1 >= 0.80:
                        ramp0 = min(0.42, 0.04 + eff_sw0 * 0.55)
                        ramp1 = min(0.42, 0.04 + eff_sw1 * 0.55)
                        rmp0 = np.array([p0[0] + n0[0] * ramp0, ys0, p0[1] + n0[1] * ramp0], dtype=np.float64)
                        rmp1 = np.array([p1[0] + n1[0] * ramp1, ys1, p1[1] + n1[1] * ramp1], dtype=np.float64)
                        tb.add_col_quad_up(g0, rmp0, rmp1, g1)
                        tb.add_col_quad_up(rmp0, s0, s1, rmp1)
                    else:
                        tb.add_col_quad_up(g0, s0, s1, g1)

                if not is_island and not skip_sw:
                    sk_pad = (
                        _query_deck_blockers(q_sw, 0.5 * (ys0 + ys1), all_deck_polys, all_deck_tree, dy_tol=0.45)
                        if sw_bu is not None
                        else None
                    )
                    for st0, st1 in _surviving_edge_subspans((float(s0[0]), float(s0[2])), (float(s1[0]), float(s1[2])), sk_pad, min_len=0.15):
                        ss0 = s0 + (s1 - s0) * st0
                        ss1 = s0 + (s1 - s0) * st1
                        sn0_u = n0 + (n1 - n0) * st0
                        sn1_u = n0 + (n1 - n0) * st1
                        su0 = u0 + (u1 - u0) * st0
                        su1 = u0 + (u1 - u0) * st1
                        sc0_s = c0 + (c1 - c0) * st0
                        sc1_s = c0 + (c1 - c0) * st1
                        if pending_sw_outer_edges is not None:
                            mid_ax = 0.5 * float(ss0[0] + ss1[0])
                            mid_az = 0.5 * float(ss0[2] + ss1[2])
                            is_ot = _is_old_town_xz(mid_ax, mid_az, "")
                            pending_sw_outer_edges.append((
                                tb, ss0, ss1, True,
                                float(sn0_u[0] + sn1_u[0]), float(sn0_u[1] + sn1_u[1]),
                                su0, su1, v_out, hw_dm, is_ot, False, False,
                                (float(sc0_s[0]), float(sc0_s[2])),
                                (float(sc1_s[0]), float(sc1_s[2])),
                                True,
                            ))
                        else:
                            _emit_outer_skirt_seg(
                                tb, hm, ss0, ss1, True,
                                float(sn0_u[0] + sn1_u[0]), float(sn0_u[1] + sn1_u[1]),
                                0.30, su0, su1, v_out, v_out + 0.30, SURF_SIDEWALK_GRANITE, hw_dm,
                                ao_top=230, ao_bot=215,
                                ref_pt=(float(sc0_s[0]), float(sc0_s[2])),
                                ref_pt2=(float(sc1_s[0]), float(sc1_s[2])),
                            )
            else:
                owner_prep = owner_poly_prep if owner_poly_prep is not None else poly_inner_prep
                gdx = float(g1[0] - g0[0])
                gdz = float(g1[2] - g0[2])
                gl = math.hypot(gdx, gdz)
                ref_no_sw = None
                if owner_prep is not None and gl > 1e-6:
                    cnx, cnz = -gdz / gl, gdx / gl
                    mx_e, mz_e = 0.5 * float(g0[0] + g1[0]), 0.5 * float(g0[2] + g1[2])
                    for probe_d in (0.15, 0.35):
                        in_pos = owner_prep.contains(Point(mx_e + cnx * probe_d, mz_e + cnz * probe_d))
                        in_neg = owner_prep.contains(Point(mx_e - cnx * probe_d, mz_e - cnz * probe_d))
                        if in_pos != in_neg:
                            sgn_in = 1.0 if in_pos else -1.0
                            ref_no_sw = (mx_e + sgn_in * cnx * 0.5, mz_e + sgn_in * cnz * 0.5)
                            break
                if ref_no_sw is None:
                    in0 = p0 - n0 * 0.5
                    in1 = p1 - n1 * 0.5
                    ref_no_sw = (0.5 * float(in0[0] + in1[0]), 0.5 * float(in0[1] + in1[1]))
                _emit_outer_skirt_seg(
                    tb, hm, g0, g1, True,
                    float(n0[0] + n1[0]), float(n0[1] + n1[1]),
                    0.32, u0, u1, ref_hw, ref_hw + 0.32, road_surf, hw_dm,
                    ao_top=218, ao_bot=205,
                    ref_pt=ref_no_sw,
                    water_excl_polys=water_excl_polys, water_excl_tree=water_excl_tree,
                )


def _emit_culdesac_cap(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    hm: np.ndarray,
    center_xz: np.ndarray,
    out_dir_xz: np.ndarray,
    nr_xz: np.ndarray,
    hw: float,
    sw: float,
    curb_rise: float,
    y_gut: float,
    y_crn: float,
    road_surf: int,
    emit_collision: bool = True,
    all_poly_inners: list[Polygon] | None = None,
    poly_inner_tree: STRtree | None = None,
    chain_cw_polys: list[tuple[int, Polygon, float, float]] | None = None,
    chain_cw_tree: STRtree | None = None,
    exclude_cid: int = -1,
    chain_cw_deep: list[tuple[Polygon, float, float]] | None = None,
    chain_cw_deep_tree: STRtree | None = None,
    all_deck_polys: list[tuple[Polygon, float, float]] | None = None,
    all_deck_tree: STRtree | None = None,
    committed_grid: dict | None = None,
    committed_insert_fn=None,
    water_excl_polys: list[Polygon] | None = None,
    water_excl_tree: STRtree | None = None,
    emitted_sw_polys: list[tuple[Polygon, float, float]] | None = None,
    pending_sw_outer_edges: list[tuple] | None = None,
) -> None:
    """Emit 6-segment semicircular end-cap fan + curved curb/sidewalk/skirt at interior deg==1 dead ends."""
    tb = _assign_tile(tiles, float(center_xz[0]), float(center_xz[1]))
    if tb is None:
        return
    hw_dm = max(1, min(255, int(round(hw * 10.0))))
    # Sweep from -nr (-90 deg) through +out_dir (0 deg) to +nr (+90 deg)
    n_seg = 6 if hw >= 2.8 else 4
    thetas = np.linspace(-0.5 * math.pi, 0.5 * math.pi, n_seg + 1)
    arc_pts = np.zeros((n_seg + 1, 2), dtype=np.float64)
    arc_n = np.zeros((n_seg + 1, 2), dtype=np.float64)
    for k, th in enumerate(thetas):
        nx = math.cos(th) * float(out_dir_xz[0]) + math.sin(th) * float(nr_xz[0])
        nz = math.cos(th) * float(out_dir_xz[1]) + math.sin(th) * float(nr_xz[1])
        nl = max(1e-9, math.hypot(nx, nz))
        arc_n[k] = [nx / nl, nz / nl]
        arc_pts[k] = center_xz + arc_n[k] * hw

    fan_ring = [(float(center_xz[0]), float(center_xz[1]))] + [(float(arc_pts[k, 0]), float(arc_pts[k, 1])) for k in range(n_seg + 1)]
    fan_poly = Polygon(fan_ring)
    if not fan_poly.is_valid:
        fan_poly = fan_poly.buffer(0)

    blocker_union = None
    if committed_grid is not None and not fan_poly.is_empty and fan_poly.area > 0.01:
        fb = fan_poly.bounds
        gx0_f, gz0_f = int(math.floor(fb[0] / 16.0)), int(math.floor(fb[1] / 16.0))
        gx1_f, gz1_f = int(math.floor(fb[2] / 16.0)), int(math.floor(fb[3] / 16.0))
        seen_f: set[int] = set()
        blockers_f: list[Polygon] = []
        for gx_f in range(gx0_f, gx1_f + 1):
            for gz_f in range(gz0_f, gz1_f + 1):
                for iid, poly_o, ymin_o, ymax_o, owner_cid, _ in committed_grid.get((gx_f, gz_f), ()):
                    if iid in seen_f:
                        continue
                    seen_f.add(iid)
                    if y_crn < ymin_o - 3.0 or y_gut > ymax_o + 3.0:
                        continue
                    if fan_poly.intersects(poly_o) and fan_poly.intersection(poly_o).area > 0.02:
                        blockers_f.append(poly_o)
        if blockers_f:
            blocker_union = blockers_f[0] if len(blockers_f) == 1 else unary_union(blockers_f)

    c_pt = np.array([center_xz[0], y_crn, center_xz[1]], dtype=np.float64)
    use_local = road_surf in (SURF_OLD_TOWN_PAVES, SURF_PLAZA_PAVES)
    if blocker_union is not None and not fan_poly.is_empty:
        rem_fan = fan_poly.difference(blocker_union)
        if not rem_fan.is_empty and rem_fan.area > 0.01:
            for g in (list(rem_fan.geoms) if hasattr(rem_fan, "geoms") else [rem_fan]):
                if not isinstance(g, Polygon) or g.area <= 0.01:
                    continue
                g = orient(g, sign=1.0)
                cdt = shapely.constrained_delaunay_triangles(g)
                if cdt.is_empty:
                    continue
                any_t = False
                for tg in (list(cdt.geoms) if hasattr(cdt, "geoms") else [cdt]):
                    if not isinstance(tg, Polygon) or tg.area <= 5e-4:
                        continue
                    rc = list(tg.exterior.coords)
                    if len(rc) < 4:
                        continue
                    pts_t = []
                    uvs_t = []
                    for vx, vz in rc[:3]:
                        vx, vz = float(vx), float(vz)
                        r_frac = min(1.0, math.hypot(vx - float(center_xz[0]), vz - float(center_xz[1])) / max(1e-6, hw))
                        vy = y_crn + (y_gut - y_crn) * r_frac
                        pts_t.append(np.array([vx, vy, vz], dtype=np.float64))
                        uvs_t.append((vx - float(center_xz[0]), vz - float(center_xz[1])) if use_local else (0.0, 0.0))
                    _emit_tri_up(tb, pts_t[0], pts_t[1], pts_t[2], uvs_t[0][0], uvs_t[1][0], uvs_t[2][0], uvs_t[0][1], uvs_t[1][1], uvs_t[2][1], road_surf, 0, hw_dm, (235, 235, 235), add_collision=False)
                    if emit_collision:
                        tb.add_col_tri_up(pts_t[0], pts_t[1], pts_t[2])
                    any_t = True
                if any_t and committed_insert_fn is not None:
                    committed_insert_fn(g, y_gut, y_crn + 0.08, exclude_cid, -2)
    else:
        for k in range(n_seg):
            p0 = np.array([arc_pts[k, 0], y_gut, arc_pts[k, 1]], dtype=np.float64)
            p1 = np.array([arc_pts[k + 1, 0], y_gut, arc_pts[k + 1, 1]], dtype=np.float64)
            # Ensure +Y normal
            if float(np.cross(p0 - c_pt, p1 - c_pt)[1]) < 0.0:
                p0, p1 = p1, p0
            if use_local:
                uc, u0, u1 = 0.0, float(p0[0] - center_xz[0]), float(p1[0] - center_xz[0])
                vc, v0, v1 = 0.0, float(p0[2] - center_xz[1]), float(p1[2] - center_xz[1])
            else:
                uc = u0 = u1 = 0.0
                vc = v0 = v1 = 0.0
            tb.add_tri_ccw(c_pt, p0, p1, uc, u0, u1, vc, v0, v1, road_surf, 0, hw_dm, ao=(248, 205, 205), add_collision=emit_collision)
        if committed_insert_fn is not None and not fan_poly.is_empty and fan_poly.area > 0.01:
            committed_insert_fn(fan_poly, y_gut, y_crn + 0.08, exclude_cid, -2)

    y_g_arr = np.full(n_seg + 1, y_gut, dtype=np.float64)
    sw_arr = np.full(n_seg + 1, sw, dtype=np.float64)
    r_arr = np.full(n_seg + 1, curb_rise, dtype=np.float64)
    _emit_curved_curb_sw(
        tiles, hm, arc_pts, arc_n, y_g_arr, sw_arr, r_arr, hw_dm, road_surf,
        poly_inner_prep=None, emit_collision=emit_collision,
        all_poly_inners=all_poly_inners, poly_inner_tree=poly_inner_tree,
        chain_cw_polys=chain_cw_polys, chain_cw_tree=chain_cw_tree, exclude_cid=exclude_cid,
        chain_cw_deep=chain_cw_deep, chain_cw_deep_tree=chain_cw_deep_tree,
        all_deck_polys=all_deck_polys, all_deck_tree=all_deck_tree,
        blocker_union=blocker_union,
        owner_poly_prep=prep(fan_poly) if not fan_poly.is_empty else None,
        emitted_sw_polys=emitted_sw_polys,
        pending_sw_outer_edges=pending_sw_outer_edges,
        water_excl_polys=water_excl_polys,
        water_excl_tree=water_excl_tree,
    )


def _edge_out_tangent(coords: np.ndarray, end_idx: int) -> tuple[float, float]:
    p0 = coords[0] if end_idx == 0 else coords[-1]
    seq = coords[1:] if end_idx == 0 else coords[-2::-1]
    for p in seq:
        d = float(math.hypot(p[0] - p0[0], p[1] - p0[1]))
        if d > 0.25:
            return (float(p[0] - p0[0]) / d, float(p[1] - p0[1]) / d)
    p = seq[-1]
    d = max(1e-6, float(math.hypot(p[0] - p0[0], p[1] - p0[1])))
    return (float(p[0] - p0[0]) / d, float(p[1] - p0[1]) / d)


def build_road_graph(edges: list[dict]) -> dict:
    """
    Step A: Grade-separated endpoint clustering (eps<=0.15m, |dZ|<2.0m),
    roundabout flood-fill, curb-ray setbacks, multi-node cluster consolidation,
    and interior micro-stub pruning.
    """
    endpoints: list[tuple[int, int, float, float, float, int]] = []
    for e in edges:
        c = e["coords"]
        endpoints.append((e["uid"], 0, float(c[0, 0]), float(c[0, 1]), float(e["z0"]), int(e["kun"])))
        endpoints.append((e["uid"], 1, float(c[-1, 0]), float(c[-1, 1]), float(e["z1"]), int(e["kun"])))

    parent = list(range(len(endpoints)))

    def find(x: int) -> int:
        while parent[x] != x:
            parent[x] = parent[parent[x]]
            x = parent[x]
        return x

    def union(a: int, b: int) -> None:
        ra, rb = find(a), find(b)
        if ra != rb:
            parent[rb] = ra

    grid: dict[tuple[int, int], list[int]] = defaultdict(list)
    for idx, (_, _, x, z, _, _) in enumerate(endpoints):
        grid[(int(math.floor(x / 0.25)), int(math.floor(z / 0.25)))].append(idx)

    for idx, (_, _, x, z, z3d, kun) in enumerate(endpoints):
        if kun == 1000:
            continue
        cx, cz = int(math.floor(x / 0.25)), int(math.floor(z / 0.25))
        for dx in (-1, 0, 1):
            for dz in (-1, 0, 1):
                for jdx in grid.get((cx + dx, cz + dz), ()):
                    if jdx <= idx:
                        continue
                    _, _, x2, z2, z3d_2, kun2 = endpoints[jdx]
                    if kun2 == 1000:
                        continue
                    dz_lim = 1.5 if ((200 <= kun <= 600) or (200 <= kun2 <= 600)) else 2.0
                    if math.hypot(x - x2, z - z2) <= 0.15 and abs(z3d - z3d_2) < dz_lim:
                        union(idx, jdx)

    comp: dict[int, list[int]] = defaultdict(list)
    for idx in range(len(endpoints)):
        comp[find(idx)].append(idx)

    node_pos: dict[int, tuple[float, float]] = {}
    node_spokes: dict[int, list[tuple[int, int]]] = defaultdict(list)
    for idxs in comp.values():
        nid = len(node_pos)
        mx = sum(endpoints[k][2] for k in idxs) / len(idxs)
        mz = sum(endpoints[k][3] for k in idxs) / len(idxs)
        node_pos[nid] = (mx, mz)
        for k in idxs:
            uid, end_i = endpoints[k][0], endpoints[k][1]
            node_spokes[nid].append((uid, end_i))
            if end_i == 0:
                edges[uid]["coords"][0] = [mx, mz]
                edges[uid]["n0"] = nid
            else:
                edges[uid]["coords"][-1] = [mx, mz]
                edges[uid]["n1"] = nid

    for e in edges:
        c = e["coords"]
        e["len"] = float(np.sum(np.hypot(np.diff(c[:, 0]), np.diff(c[:, 1]))))
        e["pruned"] = False
        e["cluster_internal"] = False

    # Roundabout (KREISEL == 2) connected components
    k2_edges = {e["uid"] for e in edges if e["kreisel"] == 2}
    rb_node_set = {nid for nid, sp in node_spokes.items() if any(uid in k2_edges for uid, _ in sp)}
    rb_visited: set[int] = set()
    roundabouts: list[tuple[set[int], set[int]]] = []
    for uid in sorted(k2_edges):
        if uid in rb_visited:
            continue
        q = [edges[uid]["n0"], edges[uid]["n1"]]
        seen_n: set[int] = set()
        seen_e: set[int] = set()
        while q:
            cur_n = q.pop()
            if cur_n in seen_n:
                continue
            seen_n.add(cur_n)
            for s_uid, _ in node_spokes[cur_n]:
                if s_uid in k2_edges:
                    seen_e.add(s_uid)
                    rb_visited.add(s_uid)
                    other = edges[s_uid]["n1"] if edges[s_uid]["n0"] == cur_n else edges[s_uid]["n0"]
                    if other not in seen_n:
                        q.append(other)
        roundabouts.append((seen_e, seen_n))

    # Curb-ray setbacks on non-roundabout deg >= 3 nodes
    raw_sb: dict[tuple[int, int, int], float] = {}
    ideal_sb: dict[tuple[int, int, int], float] = {}
    for nid, sp in node_spokes.items():
        if nid in rb_node_set or len(sp) < 3:
            continue
        angs = []
        for uid, end_i in sp:
            tx, tz = _edge_out_tangent(edges[uid]["coords"], end_i)
            angs.append((math.atan2(tz, tx), uid, end_i, edges[uid]["hw"]))
        angs.sort(key=lambda t: t[0])
        K = len(angs)
        raw_max = [0.0] * K
        ideal_max = [0.0] * K
        for i in range(K):
            j = (i + 1) % K
            da = (angs[j][0] - angs[i][0]) % (2.0 * math.pi)
            w_i, w_j = angs[i][3], angs[j][3]
            if 1e-4 < da < math.pi - 0.18:
                sr = max(0.0, (w_i * math.cos(da) + w_j) / math.sin(da))
                sl = max(0.0, (w_i + w_j * math.cos(da)) / math.sin(da))
                rc = min(3.2, 0.55 * min(w_i, w_j) + 1.0)
                tf = min(2.2, rc / max(0.25, math.tan(0.5 * da)))
                raw_max[i] = max(raw_max[i], sr)
                raw_max[j] = max(raw_max[j], sl)
                ideal_max[i] = max(ideal_max[i], sr + tf)
                ideal_max[j] = max(ideal_max[j], sl + tf)
        for i, (_, uid, end_i, w_i) in enumerate(angs):
            raw_sb[(nid, uid, end_i)] = min(max(4.5, 2.6 * w_i), raw_max[i])
            ideal_sb[(nid, uid, end_i)] = min(max(5.0, 2.8 * w_i), max(0.75 * w_i + 1.0, ideal_max[i]))

    # Multi-node cluster consolidation (zero centerline shifting)
    junc_nodes = sorted([nid for nid, sp in node_spokes.items() if nid not in rb_node_set and len(sp) >= 3])
    cpar = {n: n for n in junc_nodes}

    def cfind(x: int) -> int:
        while cpar[x] != x:
            cpar[x] = cpar[cpar[x]]
            x = cpar[x]
        return x

    for e in edges:
        if e["kreisel"] == 2:
            continue
        n0, n1 = e["n0"], e["n1"]
        if n0 in cpar and n1 in cpar and n0 != n1:
            r0 = raw_sb[(n0, e["uid"], 0)]
            r1 = raw_sb[(n1, e["uid"], 1)]
            if (r0 + r1 + 1.0) > 0.90 * e["len"]:
                a, b = cfind(n0), cfind(n1)
                if a != b:
                    cpar[b] = a

    # Merge nearly coincident parallel-carriageway junction nodes whose half-widths would overlap
    junc_meta = {}
    for nid in junc_nodes:
        mx, mz = node_pos[nid]
        max_hw_n = max((edges[uid]["hw"] for uid, _ in node_spokes[nid]), default=2.0)
        zs_n = [edges[uid]["z0" if ei == 0 else "z1"] for uid, ei in node_spokes[nid]]
        mz3 = sum(zs_n) / max(1, len(zs_n))
        junc_meta[nid] = (mx, mz, max_hw_n, mz3)
    for ia in range(len(junc_nodes)):
        na = junc_nodes[ia]
        xa, za, hwa, z3a = junc_meta[na]
        for ib in range(ia + 1, len(junc_nodes)):
            nb = junc_nodes[ib]
            xb, zb, hwb, z3b = junc_meta[nb]
            if abs(z3a - z3b) < 1.5 and math.hypot(xa - xb, za - zb) < 0.45 * (hwa + hwb):
                ca, cb = cfind(na), cfind(nb)
                if ca != cb:
                    cpar[cb] = ca

    junc_clusters: dict[int, set[int]] = defaultdict(set)
    for n in junc_nodes:
        junc_clusters[cfind(n)].add(n)

    for e in edges:
        if e["kreisel"] == 2:
            continue
        n0, n1 = e["n0"], e["n1"]
        if n0 in cpar and n1 in cpar and cfind(n0) == cfind(n1):
            e["cluster_internal"] = True

    def is_border_node(nid: int) -> bool:
        nx, nz = node_pos[nid]
        return abs(nx) >= HALF_EXTENT_M - 0.5 or abs(nz) >= HALF_EXTENT_M - 0.5

    # Prune interior micro-stubs (deg == 1 attached to a junction cluster and shorter than setback)
    for root, nids in list(junc_clusters.items()):
        for nid in nids:
            for uid, end_i in node_spokes[nid]:
                e = edges[uid]
                if e["cluster_internal"] or e["kreisel"] == 2:
                    continue
                other = e["n1"] if end_i == 0 else e["n0"]
                if other in nids:
                    continue
                if len(node_spokes[other]) == 1 and not is_border_node(other) and e["len"] <= ideal_sb[(nid, uid, end_i)] + 0.5:
                    e["pruned"] = True

    # Dissolve single-node clusters reduced to < 3 active spokes after stub pruning
    active_junc_clusters: dict[int, set[int]] = {}
    node_to_cluster: dict[int, int] = {}
    for root, nids in junc_clusters.items():
        ext_spokes = []
        for nid in nids:
            for uid, end_i in node_spokes[nid]:
                e = edges[uid]
                if not e["pruned"] and not e["cluster_internal"]:
                    ext_spokes.append((nid, uid, end_i))
        if len(nids) == 1 and len(ext_spokes) < 3:
            continue
        if len(ext_spokes) < 2:
            continue
        active_junc_clusters[root] = nids
        for nid in nids:
            node_to_cluster[nid] = root

    return {
        "edges": edges,
        "node_pos": node_pos,
        "node_spokes": node_spokes,
        "k2_edges": k2_edges,
        "rb_node_set": rb_node_set,
        "roundabouts": roundabouts,
        "raw_sb": raw_sb,
        "ideal_sb": ideal_sb,
        "junc_clusters": active_junc_clusters,
        "node_to_cluster": node_to_cluster,
        "is_border_node": is_border_node,
    }


def _build_chains_and_emit_topology(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    hm: np.ndarray,
    graph: dict,
    bus_stops: list[tuple[float, float, str]],
    bldg_boxes: list[Polygon],
    bldg_tree: STRtree,
    emit_collision: bool = True,
    bldg_footprints: list[Polygon] | None = None,
    rail_lines: list[np.ndarray] | None = None,
    water_excl_polys: list[Polygon] | None = None,
    water_excl_tree: STRtree | None = None,
    civic_plaza_polys: list[tuple[Polygon, int]] | None = None,
) -> dict:
    """
    Execute Steps B (Degree-2 Chain Merge & Miter Strips), C (Junction Polygons & Fillets),
    and D (Roundabouts & Cul-de-Sacs) with exact MouthAnchor welding.
    Returns audit metadata (mouth_checks, junc_polys, rb_polys, etc.).
    """
    edges = graph["edges"]
    node_pos = graph["node_pos"]
    node_spokes = graph["node_spokes"]
    k2_edges = graph["k2_edges"]
    rb_node_set = graph["rb_node_set"]
    roundabouts = graph["roundabouts"]
    ideal_sb = graph["ideal_sb"]
    junc_clusters = graph["junc_clusters"]
    node_to_cluster = graph["node_to_cluster"]
    is_border_node = graph["is_border_node"]

    arena_box = shp_box(-HALF_EXTENT_M, -HALF_EXTENT_M, HALF_EXTENT_M, HALF_EXTENT_M)
    bldg_fp_tree = STRtree(bldg_footprints) if bldg_footprints else None
    # Map roundabout node -> roundabout index & max ring hw
    node_to_rb: dict[int, int] = {}
    rb_ring_hw: dict[int, float] = {}
    for rb_idx, (r_edges, r_nodes) in enumerate(roundabouts):
        max_hw = max(edges[u]["hw"] for u in r_edges)
        rb_ring_hw[rb_idx] = max_hw
        for nid in r_nodes:
            node_to_rb[nid] = rb_idx

    # Active Step-B edges and node degrees
    active_edges = [e for e in edges if e["uid"] not in k2_edges and not e["cluster_internal"] and not e["pruned"]]
    deg_active: dict[int, list[tuple[int, int]]] = defaultdict(list)
    for e in active_edges:
        deg_active[e["n0"]].append((e["uid"], 0))
        deg_active[e["n1"]].append((e["uid"], 1))

    def is_mergeable_deg2(nid: int) -> bool:
        if nid in rb_node_set or nid in node_to_cluster:
            return False
        sp = deg_active.get(nid, ())
        if len(sp) != 2:
            return False
        u0, _ = sp[0]
        u1, _ = sp[1]
        if u0 == u1:
            return False
        return edges[u0]["road_surf"] == edges[u1]["road_surf"]

    # Step B.1: Merge maximal chains across same-surface degree-2 nodes
    visited_uid: set[int] = set()
    chains: list[dict] = []

    def trace_chain(start_uid: int, start_forward: bool) -> dict:
        seq: list[tuple[int, bool]] = []
        # Walk backwards first if start node is mergeable (for closed loops)
        cur_uid, cur_fwd = start_uid, start_forward
        visited_uid.add(cur_uid)
        seq.append((cur_uid, cur_fwd))

        # Extend forward from end of cur_uid
        while True:
            tail_nid = edges[cur_uid]["n1"] if cur_fwd else edges[cur_uid]["n0"]
            if not is_mergeable_deg2(tail_nid):
                break
            sp = deg_active[tail_nid]
            nxt_uid, nxt_end = sp[0] if sp[0][0] != cur_uid else sp[1]
            if nxt_uid in visited_uid:
                break
            visited_uid.add(nxt_uid)
            nxt_fwd = (nxt_end == 0)
            seq.append((nxt_uid, nxt_fwd))
            cur_uid, cur_fwd = nxt_uid, nxt_fwd

        # Build raw polyline & edge intervals
        raw_pts: list[np.ndarray] = []
        edge_spans: list[tuple[float, float, dict]] = []
        s_acc = 0.0
        for idx_s, (uid, fwd) in enumerate(seq):
            e = edges[uid]
            c = e["coords"] if fwd else e["coords"][::-1]
            if idx_s == 0:
                raw_pts.extend(c)
            else:
                raw_pts.extend(c[1:])
            elen = float(np.sum(np.hypot(np.diff(c[:, 0]), np.diff(c[:, 1]))))
            edge_spans.append((s_acc, s_acc + elen, e))
            s_acc += elen

        pts_arr = np.asarray(raw_pts, dtype=np.float64)
        first_uid, first_fwd = seq[0]
        last_uid, last_fwd = seq[-1]
        start_nid = edges[first_uid]["n0"] if first_fwd else edges[first_uid]["n1"]
        start_end_idx = 0 if first_fwd else 1
        end_nid = edges[last_uid]["n1"] if last_fwd else edges[last_uid]["n0"]
        end_end_idx = 1 if last_fwd else 0

        return {
            "cid": len(chains),
            "seq": seq,
            "raw_pts": pts_arr,
            "edge_spans": edge_spans,
            "raw_len": s_acc,
            "start_nid": start_nid,
            "start_uid": first_uid,
            "start_end_idx": start_end_idx,
            "end_nid": end_nid,
            "end_uid": last_uid,
            "end_end_idx": end_end_idx,
            "road_surf": edges[first_uid]["road_surf"],
        }

    # Start chains from non-mergeable terminal endpoints first
    for e in active_edges:
        uid = e["uid"]
        if uid in visited_uid:
            continue
        if not is_mergeable_deg2(e["n0"]):
            chains.append(trace_chain(uid, True))
        elif not is_mergeable_deg2(e["n1"]):
            chains.append(trace_chain(uid, False))

    # Any remaining unvisited edges belong to closed degree-2 loops
    for e in active_edges:
        uid = e["uid"]
        if uid not in visited_uid:
            chains.append(trace_chain(uid, True))

    # Build sharp-corner filleted & resampled trimmed polylines for every chain
    def _ideal_trim_for_end(nid: int, uid: int, end_i: int) -> float:
        if nid in node_to_cluster:
            return float(ideal_sb.get((nid, uid, end_i), 0.0))
        if nid in node_to_rb:
            return float(rb_ring_hw[node_to_rb[nid]] + 2.2)
        return 0.0

    def _cap_for_end(other_nid: int, total_l: float) -> float:
        if other_nid in node_to_cluster or other_nid in node_to_rb:
            return 0.45 * total_l
        if len(deg_active.get(other_nid, ())) == 1:
            return max(0.0, total_l - (0.8 if is_border_node(other_nid) else 1.5))
        return max(0.0, total_l - 0.5)

    def _eval_chain_props(edge_spans: list[tuple[float, float, dict]], s_val: float, surf_change_a: dict | None, surf_change_b: dict | None, raw_len: float) -> tuple[float, float, float, float, int]:
        # Locate edge containing s_val
        e_idx = 0
        for i_sp, (s0, s1, _) in enumerate(edge_spans):
            if s_val <= s1 + 1e-6 or i_sp == len(edge_spans) - 1:
                e_idx = i_sp
                break
        s0, s1, e = edge_spans[e_idx]
        hw = float(e["hw"])
        sw = float(e["sw"])
        rise = _edge_curb_rise(e)
        tb = float(e["tier_bias"])
        feat = int(e["base_feat"])

        # Smooth 4.0m (+/-2.0m) width/sidewalk/curb-rise transitions across internal OBJEKTART boundaries
        for b_idx in range(len(edge_spans) - 1):
            _, s_bnd, e_a = edge_spans[b_idx]
            s_b0, s_b1, e_b = edge_spans[b_idx + 1]
            if abs(e_a["hw"] - e_b["hw"]) < 1e-4 and abs(e_a["sw"] - e_b["sw"]) < 1e-4:
                continue
            half_span = min(2.0, 0.45 * min(edge_spans[b_idx][1] - edge_spans[b_idx][0], s_b1 - s_b0))
            if half_span < 0.05:
                continue
            if abs(s_val - s_bnd) <= half_span:
                t = 0.5 + 0.5 * (s_val - s_bnd) / half_span
                t = max(0.0, min(1.0, t))
                ra = _edge_curb_rise(e_a)
                rb = _edge_curb_rise(e_b)
                hw = (1.0 - t) * e_a["hw"] + t * e_b["hw"]
                sw = (1.0 - t) * e_a["sw"] + t * e_b["sw"]
                rise = (1.0 - t) * ra + t * rb
                tb = max(e_a["tier_bias"], e_b["tier_bias"])
                break

        # Smooth 2.0m ramp at surface-change deg == 2 nodes
        if surf_change_a is not None:
            span_a = min(2.0, 0.45 * (edge_spans[0][1] - edge_spans[0][0]))
            if span_a >= 0.05 and s_val <= span_a:
                t = max(0.0, min(1.0, s_val / span_a))
                hw = (1.0 - t) * surf_change_a["hw"] + t * hw
                sw = (1.0 - t) * surf_change_a["sw"] + t * sw
                rise = (1.0 - t) * surf_change_a["rise"] + t * rise
        if surf_change_b is not None:
            span_b = min(2.0, 0.45 * (edge_spans[-1][1] - edge_spans[-1][0]))
            if span_b >= 0.05 and (raw_len - s_val) <= span_b:
                t = max(0.0, min(1.0, (raw_len - s_val) / span_b))
                hw = (1.0 - t) * surf_change_b["hw"] + t * hw
                sw = (1.0 - t) * surf_change_b["sw"] + t * sw
                rise = (1.0 - t) * surf_change_b["rise"] + t * rise

        return hw, sw, rise, tb, feat

    # Identify deg==2 surface-change nodes (exact 2 active spokes with different road_surf)
    surf_change_nodes: dict[int, list[tuple[int, int]]] = {}
    for nid, sp in deg_active.items():
        if nid not in rb_node_set and nid not in node_to_cluster and len(sp) == 2:
            u0, _ = sp[0]
            u1, _ = sp[1]
            if u0 != u1 and edges[u0]["road_surf"] != edges[u1]["road_surf"]:
                surf_change_nodes[nid] = sp

    # Finalize chain polylines (trim -> sharp bend bevel -> resample -> crosswalk split)
    for ch in chains:
        raw_len = ch["raw_len"]
        id_a = _ideal_trim_for_end(ch["start_nid"], ch["start_uid"], ch["start_end_idx"])
        id_b = _ideal_trim_for_end(ch["end_nid"], ch["end_uid"], ch["end_end_idx"])
        trim_a = min(id_a, _cap_for_end(ch["end_nid"], raw_len)) if id_a > 0.0 else 0.0
        trim_b = min(id_b, _cap_for_end(ch["start_nid"], raw_len)) if id_b > 0.0 else 0.0
        if trim_a + trim_b > raw_len - 0.25:
            scale = (raw_len - 0.25) / max(1e-6, trim_a + trim_b)
            if scale < 0.0:
                trim_a = trim_b = 0.0
            else:
                trim_a *= scale
                trim_b *= scale

        s_start = trim_a
        s_end = raw_len - trim_b
        ch["trim_a"] = trim_a
        ch["trim_b"] = trim_b

        # Slice raw_pts to [s_start, s_end]
        raw_pts = ch["raw_pts"]
        raw_seg_l = np.hypot(np.diff(raw_pts[:, 0]), np.diff(raw_pts[:, 1]))
        raw_s = np.concatenate([[0.0], np.cumsum(raw_seg_l)])
        sliced_p: list[np.ndarray] = []
        sliced_s: list[float] = []
        for i in range(len(raw_pts) - 1):
            sa, sb = float(raw_s[i]), float(raw_s[i + 1])
            if sb <= sa + 1e-6:
                continue
            if sb < s_start - 1e-6 or sa > s_end + 1e-6:
                continue
            if not sliced_p:
                if sa < s_start:
                    alpha = (s_start - sa) / (sb - sa)
                    sliced_p.append(raw_pts[i] + (raw_pts[i + 1] - raw_pts[i]) * alpha)
                    sliced_s.append(s_start)
                else:
                    sliced_p.append(raw_pts[i].copy())
                    sliced_s.append(sa)
            if sb >= s_end - 1e-6:
                if sb > s_end + 1e-6:
                    alpha = (s_end - sa) / (sb - sa)
                    sliced_p.append(raw_pts[i] + (raw_pts[i + 1] - raw_pts[i]) * alpha)
                    sliced_s.append(s_end)
                else:
                    sliced_p.append(raw_pts[i + 1].copy())
                    sliced_s.append(sb)
                break
            else:
                sliced_p.append(raw_pts[i + 1].copy())
                sliced_s.append(sb)

        if len(sliced_p) < 2:
            ch["pts"] = np.empty((0, 2), dtype=np.float64)
            continue

        # Deduplicate consecutive points closer than 1e-3 (preserving endpoints)
        clean_p = [sliced_p[0]]
        clean_s = [sliced_s[0]]
        for k in range(1, len(sliced_p) - 1):
            if float(np.hypot(sliced_p[k][0] - clean_p[-1][0], sliced_p[k][1] - clean_p[-1][1])) > 1e-3:
                clean_p.append(sliced_p[k])
                clean_s.append(sliced_s[k])
        clean_p.append(sliced_p[-1])
        clean_s.append(sliced_s[-1])

        # Step B.2: Sharp-corner outer bevel / 4-seg quadratic Bezier (bend > 50 deg)
        bevel_p: list[np.ndarray] = [clean_p[0]]
        bevel_s: list[float] = [clean_s[0]]
        for k in range(1, len(clean_p) - 1):
            p_prev, p_cur, p_nxt = clean_p[k - 1], clean_p[k], clean_p[k + 1]
            v_in = p_cur - p_prev
            v_out = p_nxt - p_cur
            l_in = float(np.hypot(v_in[0], v_in[1]))
            l_out = float(np.hypot(v_out[0], v_out[1]))
            if l_in > 0.4 and l_out > 0.4:
                u_in = v_in / l_in
                u_out = v_out / l_out
                dot_v = max(-1.0, min(1.0, float(np.dot(u_in, u_out))))
                bend_deg = math.degrees(math.acos(dot_v))
                if bend_deg > 50.0:
                    hw_k, _, _, _, _ = _eval_chain_props(ch["edge_spans"], clean_s[k], None, None, raw_len)
                    d_cut = min(0.38 * l_in, 0.38 * l_out, max(2.0, 1.2 * hw_k))
                    if d_cut > 0.35:
                        pt_a = p_cur - u_in * d_cut
                        pt_b = p_cur + u_out * d_cut
                        s_a_o = clean_s[k] - (clean_s[k] - clean_s[k - 1]) * (d_cut / l_in)
                        s_b_o = clean_s[k] + (clean_s[k + 1] - clean_s[k]) * (d_cut / l_out)
                        for t in (0.0, 0.25, 0.5, 0.75, 1.0):
                            bp = ((1.0 - t) ** 2) * pt_a + (2.0 * (1.0 - t) * t) * p_cur + (t ** 2) * pt_b
                            bs = (1.0 - t) * s_a_o + t * s_b_o
                            bevel_p.append(bp)
                            bevel_s.append(bs)
                        continue
            bevel_p.append(p_cur)
            bevel_s.append(clean_s[k])
        bevel_p.append(clean_p[-1])
        bevel_s.append(clean_s[-1])

        pts_res, s_res = _resample_polyline_with_s(
            np.asarray(bevel_p, dtype=np.float64),
            np.asarray(bevel_s, dtype=np.float64),
            10.5, hm=hm, min_step=5.0,
        )

        # Crosswalks on trimmed mouths (gated strictly to non-Old-Town asphalt >= 4.5m wide)
        trimmed_len = float(np.sum(np.hypot(np.diff(pts_res[:, 0]), np.diff(pts_res[:, 1]))))
        start_junc_rb = (ch["start_nid"] in node_to_cluster) or (ch["start_nid"] in node_to_rb)
        end_junc_rb = (ch["end_nid"] in node_to_cluster) or (ch["end_nid"] in node_to_rb)
        start_ed = ch["edge_spans"][0][2]
        end_ed = ch["edge_spans"][-1][2]
        cw_a_range: tuple[float, float] | None = None
        cw_b_range: tuple[float, float] | None = None
        if (
            start_junc_rb
            and _should_emit_crosswalk(ch["road_surf"], start_ed["old_town"], start_ed["obj"], 2.0 * float(start_ed["hw"]))
            and trimmed_len >= 7.5
        ):
            cw_a_range = (0.15, 4.15)
        if (
            end_junc_rb
            and _should_emit_crosswalk(ch["road_surf"], end_ed["old_town"], end_ed["obj"], 2.0 * float(end_ed["hw"]))
            and trimmed_len >= (11.5 if cw_a_range is not None else 7.5)
        ):
            cw_b_range = (trimmed_len - 4.15, trimmed_len - 0.15)

        cw_splits: list[float] = []
        if cw_a_range is not None:
            cw_splits.extend(cw_a_range)
        if cw_b_range is not None:
            cw_splits.extend(cw_b_range)
        if cw_splits:
            pts_res, s_res = _split_polyline_with_s(pts_res, s_res, cw_splits)

        # Final dedup preserving endpoints & removing tiny bend slivers near crosswalk splits
        if cw_splits:
            res_s_cum = np.concatenate([[0.0], np.cumsum(np.hypot(np.diff(pts_res[:, 0]), np.diff(pts_res[:, 1])))])
            kept_p = [pts_res[0]]
            kept_s = [float(s_res[0])]
            for k in range(1, len(pts_res) - 1):
                sk = float(res_s_cum[k])
                is_cw_vtx = any(abs(sk - cs) <= 1e-3 for cs in cw_splits)
                if not is_cw_vtx:
                    near_cw = any(abs(sk - cs) < 0.55 for cs in cw_splits)
                    near_end = (cw_a_range is not None and sk < 0.55) or (cw_b_range is not None and (trimmed_len - sk) < 0.55)
                    if near_cw or near_end:
                        d_chord = _dist_pt_to_seg_2d(
                            float(pts_res[k, 0]), float(pts_res[k, 1]),
                            float(kept_p[-1][0]), float(kept_p[-1][1]),
                            float(pts_res[k + 1, 0]), float(pts_res[k + 1, 1]),
                        )
                        if d_chord < 0.15 or any(abs(sk - cs) < 0.35 for cs in cw_splits):
                            continue
                kept_p.append(pts_res[k])
                kept_s.append(float(s_res[k]))
            kept_p.append(pts_res[-1])
            kept_s.append(float(s_res[-1]))
            pts_res = np.asarray(kept_p, dtype=np.float64)
            s_res = np.asarray(kept_s, dtype=np.float64)

        final_p = [pts_res[0]]
        final_s = [float(s_res[0])]
        for k in range(1, len(pts_res) - 1):
            if float(np.hypot(pts_res[k, 0] - final_p[-1][0], pts_res[k, 1] - final_p[-1][1])) > 1e-3:
                final_p.append(pts_res[k])
                final_s.append(float(s_res[k]))
        if len(pts_res) >= 2 and float(np.hypot(pts_res[-1, 0] - final_p[-1][0], pts_res[-1, 1] - final_p[-1][1])) > 1e-4:
            final_p.append(pts_res[-1])
            final_s.append(float(s_res[-1]))

        if len(final_p) < 2:
            ch["pts"] = np.empty((0, 2), dtype=np.float64)
            continue

        ch["pts"] = np.asarray(final_p, dtype=np.float64)
        ch["s_orig"] = np.asarray(final_s, dtype=np.float64)
        ch["trimmed_len"] = float(np.sum(np.hypot(np.diff(ch["pts"][:, 0]), np.diff(ch["pts"][:, 1]))))
        ch["cw_a_range"] = cw_a_range
        ch["cw_b_range"] = cw_b_range

    # Solve smooth graph-wide roadbed elevation ONCE across all chains & welded junctions/roundabouts
    solved_node_y, solved_chain_y = _solve_roadbed_elevations(
        hm, chains, node_pos, node_to_cluster=node_to_cluster, node_to_rb=node_to_rb,
    )

    # Index chains attached to each node
    node_chain_spokes: dict[int, list[tuple[int, int]]] = defaultdict(list)
    for ch in chains:
        if len(ch["pts"]) < 2:
            continue
        node_chain_spokes[ch["start_nid"]].append((ch["cid"], 0))
        node_chain_spokes[ch["end_nid"]].append((ch["cid"], 1))

    # Build MouthAnchors for surface-change deg == 2 nodes
    surf_change_anchor: dict[tuple[int, int], MouthAnchor] = {}
    surf_change_mid_spec: dict[tuple[int, int], dict] = {}
    for nid, _ in surf_change_nodes.items():
        sp_ch = node_chain_spokes.get(nid, [])
        if len(sp_ch) != 2:
            continue
        (c0, e0), (c1, e1) = sp_ch
        ch0, ch1 = chains[c0], chains[c1]
        p0_a, p0_b = (ch0["pts"][0], ch0["pts"][1]) if e0 == 0 else (ch0["pts"][-1], ch0["pts"][-2])
        p1_a, p1_b = (ch1["pts"][0], ch1["pts"][1]) if e1 == 0 else (ch1["pts"][-1], ch1["pts"][-2])
        t_away_0 = p0_b - p0_a
        t_away_0 = t_away_0 / max(1e-9, float(np.hypot(t_away_0[0], t_away_0[1])))
        t_away_1 = p1_b - p1_a
        t_away_1 = t_away_1 / max(1e-9, float(np.hypot(t_away_1[0], t_away_1[1])))

        # Walk direction from ch0 -> nid -> ch1:
        # t_away_0 always points AWAY from nid along ch0, so into nid is ALWAYS -t_away_0;
        # t_away_1 always points AWAY from nid along ch1, so out of nid is ALWAYS +t_away_1.
        t_walk_in = -t_away_0
        t_walk_out = t_away_1
        if float(np.dot(t_walk_in, t_walk_out)) < 0.70:
            continue
        n_in = np.array([-t_walk_in[1], t_walk_in[0]], dtype=np.float64)
        n_out = np.array([-t_walk_out[1], t_walk_out[0]], dtype=np.float64)
        bis = n_in + n_out
        blen = float(np.hypot(bis[0], bis[1]))
        if blen < 1e-6:
            nr_walk = n_out
            mscale = 1.0
        else:
            bis_u = bis / blen
            mscale = min(1.65, 1.0 / max(0.35, float(np.dot(bis_u, n_in))))
            nr_walk = bis_u * mscale

        ed0 = ch0["edge_spans"][0 if e0 == 0 else -1][2]
        ed1 = ch1["edge_spans"][0 if e1 == 0 else -1][2]
        mid_hw = 0.5 * (ed0["hw"] + ed1["hw"])
        mid_sw = 0.5 * (ed0["sw"] + ed1["sw"])
        mid_rise = 0.5 * (_edge_curb_rise(ed0) + _edge_curb_rise(ed1))
        mid_tb = max(ed0["tier_bias"], ed1["tier_bias"])

        seg0_len_0 = float(np.hypot(p0_b[0] - p0_a[0], p0_b[1] - p0_a[1]))
        seg0_len_1 = float(np.hypot(p1_b[0] - p1_a[0], p1_b[1] - p1_a[1]))
        min_sc_seg = max(0.05, min(seg0_len_0, seg0_len_1))
        max_sc_lat = float(mid_hw + (0.04 + mid_sw if mid_sw > 0.05 else 0.0))
        if max_sc_lat > 0.1:
            n_safe_sc = n_in if seg0_len_0 <= seg0_len_1 else n_out
            p_in = abs(float(np.dot(nr_walk, t_walk_in))) * max_sc_lat
            p_out = abs(float(np.dot(nr_walk, t_walk_out))) * max_sc_lat
            if max(p_in, p_out) > 0.45 * min_sc_seg:
                # Blend toward shorter spoke normal until both longitudinal projections stay fold-free
                for step_b in range(1, 17):
                    al = step_b / 16.0
                    cand = (1.0 - al) * nr_walk + al * n_safe_sc
                    clen = float(np.hypot(cand[0], cand[1]))
                    if clen > 1e-6:
                        cand_u = cand / clen
                        d_in_c = max(0.35, float(np.dot(cand_u, n_in)))
                        d_out_c = max(0.35, float(np.dot(cand_u, n_out)))
                        sc_c = min(1.65, 1.0 / min(d_in_c, d_out_c))
                        cand_s = cand_u * sc_c
                        if max(abs(float(np.dot(cand_s, t_walk_in))), abs(float(np.dot(cand_s, t_walk_out)))) * max_sc_lat <= 0.45 * min_sc_seg:
                            nr_walk = cand_s
                            break
                else:
                    nr_walk = n_safe_sc
        nx, nz = node_pos[nid]
        y_solved_sc = solved_node_y.get(nid, _sample_hm_scalar(hm, nx, nz))
        y_gut = y_solved_sc + GUTTER_CLEAR_M + mid_tb
        crown_sc = 0.0 if (ed0["road_surf"] in (SURF_OLD_TOWN_PAVES, SURF_PLAZA_PAVES) and ed1["road_surf"] in (SURF_OLD_TOWN_PAVES, SURF_PLAZA_PAVES)) else CROWN_M
        y_crn = y_gut + crown_sc
        y_sw = y_gut + mid_rise

        # For each chain end, store its chain-frame right-normal so vertex i=0 or i=-1 uses exact nr
        for cid_k, end_k, flip_to_walk in ((c0, e0, 1.0), (c1, e1, 1.0)):
            # Wait: nr_walk is right-hand normal when walking ch0->nid->ch1.
            # For ch0: if e0 == 1 (forward enters nid), chain right == nr_walk. If e0 == 0 (forward leaves nid), chain right == -nr_walk?
            # Check: t_walk_in = -t_away_0 if e0==1 else +t_away_0. Notice if e0==0, chain forward IS +t_away_0 == t_walk_in!
            # So for ch0, n_in is ALWAYS ch0's forward right normal!
            # For ch1: t_walk_out = +t_away_1 if e1==0 else -t_away_1 == ch1's forward tangent! So n_out is ALWAYS ch1's forward right normal!
            surf_change_anchor[(cid_k, end_k)] = MouthAnchor(
                x=nx, z=nz,
                td_x=float(t_away_0[0] if cid_k == c0 else t_away_1[0]),
                td_z=float(t_away_0[1] if cid_k == c0 else t_away_1[1]),
                nr_x=float(nr_walk[0]), nr_z=float(nr_walk[1]),
                y_gut=y_gut, y_crn=y_crn, y_sw=y_sw,
                hw=mid_hw, sw=mid_sw, curb_rise=mid_rise, tb=mid_tb,
                is_junc_or_rb=False,
            )
            surf_change_mid_spec[(cid_k, end_k)] = {"hw": mid_hw, "sw": mid_sw, "rise": mid_rise}

    # Evaluate vertex properties for all chains & create MouthAnchors for junctions & roundabouts
    mouth_anchors: dict[tuple[int, int], MouthAnchor] = dict(surf_change_anchor)

    def _compute_chain_mouth(ch: dict, end_i: int, tb_shared: float) -> MouthAnchor:
        pts = ch["pts"]
        s_o = ch["s_orig"]
        if end_i == 0:
            mc = pts[0]
            td = pts[1] - pts[0]
            so = float(s_o[0])
        else:
            mc = pts[-1]
            td = pts[-2] - pts[-1]
            so = float(s_o[-1])
        td = td / max(1e-9, float(np.hypot(td[0], td[1])))
        nr = np.array([-td[1], td[0]], dtype=np.float64)
        sc_a = surf_change_mid_spec.get((ch["cid"], 0))
        sc_b = surf_change_mid_spec.get((ch["cid"], 1))
        hw, sw, rise, _, _ = _eval_chain_props(ch["edge_spans"], so, sc_a, sc_b, ch["raw_len"])
        cy_arr = solved_chain_y.get(int(ch["cid"]))
        if cy_arr is not None and len(cy_arr) >= 2:
            yg_base = float(cy_arr[0] if end_i == 0 else cy_arr[-1])
        else:
            yg_base = _sample_hm_scalar(hm, float(mc[0]), float(mc[1]))
        for _, _, end_sp in ch["edge_spans"]:
            bp_e = end_sp.get("bridge_pts") or end_sp.get("overpass_pts")
            if bp_e is not None and len(bp_e[1]) > 0:
                d2_b = (bp_e[0][:, 0] - float(mc[0])) ** 2 + (bp_e[0][:, 1] - float(mc[1])) ** 2
                bi_b = int(np.argmin(d2_b))
                if float(d2_b[bi_b]) <= 36.0:
                    yg_base = max(yg_base, float(bp_e[1][bi_b]))
        yg = yg_base + GUTTER_CLEAR_M + tb_shared
        crown_m = 0.0 if ch["road_surf"] in (SURF_OLD_TOWN_PAVES, SURF_PLAZA_PAVES) else CROWN_M
        return MouthAnchor(
            x=float(mc[0]), z=float(mc[1]),
            td_x=float(td[0]), td_z=float(td[1]),
            nr_x=float(nr[0]), nr_z=float(nr[1]),
            y_gut=yg, y_crn=yg + crown_m, y_sw=yg + rise,
            hw=hw, sw=sw, curb_rise=rise, tb=tb_shared,
            is_junc_or_rb=True,
        )

    # Junction cluster MouthAnchors
    junc_cluster_spokes: dict[int, list[tuple[int, int, MouthAnchor]]] = {}
    for root, nids in junc_clusters.items():
        sp_cids: list[tuple[int, int]] = []
        tbs: list[float] = []
        for nid in nids:
            for cid, end_i in node_chain_spokes.get(nid, ()):
                sp_cids.append((cid, end_i))
                ed = chains[cid]["edge_spans"][0 if end_i == 0 else -1][2]
                tbs.append(float(ed["tier_bias"]))
            for uid, _ in node_spokes[nid]:
                if edges[uid]["cluster_internal"]:
                    tbs.append(float(edges[uid]["tier_bias"]))
        if len(sp_cids) < 2:
            continue
        tb_junc = max(tbs) if tbs else 0.005
        cx = sum(node_pos[n][0] for n in nids) / len(nids)
        cz = sum(node_pos[n][1] for n in nids) / len(nids)
        anchors_list = []
        for cid, end_i in sp_cids:
            ma = _compute_chain_mouth(chains[cid], end_i, tb_junc)
            mouth_anchors[(cid, end_i)] = ma
            ang = math.atan2(ma.z - cz, ma.x - cx)
            anchors_list.append((ang, cid, end_i, ma))
        anchors_list.sort(key=lambda t: t[0])
        junc_cluster_spokes[root] = [(cid, end_i, ma) for _, cid, end_i, ma in anchors_list]

    # Roundabout MouthAnchors
    rb_spokes: dict[int, list[tuple[int, int, MouthAnchor]]] = {}
    for rb_idx, (r_edges, r_nodes) in enumerate(roundabouts):
        tbs = [float(edges[u]["tier_bias"]) for u in r_edges]
        sp_cids = []
        for nid in r_nodes:
            for cid, end_i in node_chain_spokes.get(nid, ()):
                sp_cids.append((cid, end_i))
                ed = chains[cid]["edge_spans"][0 if end_i == 0 else -1][2]
                tbs.append(float(ed["tier_bias"]))
        tb_rb = max(tbs) if tbs else 0.008
        rb_spokes[rb_idx] = []
        for cid, end_i in sp_cids:
            ma = _compute_chain_mouth(chains[cid], end_i, tb_rb)
            mouth_anchors[(cid, end_i)] = ma
            rb_spokes[rb_idx].append((cid, end_i, ma))

    # --- Step C: Emit Junction Polygons (defer curbs until all poly_inners are indexed) ---
    junc_polys: list[Polygon] = []
    junc_poly_sources: list[dict] = []
    jr_polys_info: list[tuple[Polygon, float, float, set[tuple[int, int]]]] = []
    pending_fillet_curbs: list[tuple] = []
    pending_ext_curbs: list[tuple] = []
    emitted_poly_boundary_pts: list[np.ndarray] = []

    for root, nids in junc_clusters.items():
        sp_list = junc_cluster_spokes.get(root)
        if not sp_list or len(sp_list) < 2:
            continue
        tb_junc = sp_list[0][2].tb
        cx = sum(ma.x for _, _, ma in sp_list) / len(sp_list)
        cz = sum(ma.z for _, _, ma in sp_list) / len(sp_list)

        # Dominant junction surface & max hw
        objs_inc = [chains[cid]["edge_spans"][0 if end_i == 0 else -1][2]["obj"] for cid, end_i, _ in sp_list]
        ot_inc = [chains[cid]["edge_spans"][0 if end_i == 0 else -1][2]["old_town"] for cid, end_i, _ in sp_list]
        if any(o in (12, 4) for o in objs_inc):
            j_surf = SURF_PLAZA_PAVES
        elif any(ot_inc):
            j_surf = SURF_OLD_TOWN_PAVES
        else:
            j_surf = SURF_ASPHALT
        max_hw = max(ma.hw for _, _, ma in sp_list)
        hw_dm_j = max(1, min(255, int(round(max_hw * 10.0))))

        ring_pts: list[tuple[float, float]] = []
        boundary_y_map: dict[tuple[int, int], tuple[float, int]] = {}

        def reg_bpt(x: float, z: float, y: float, ao: int) -> None:
            boundary_y_map[(int(round(x * 1e4)), int(round(z * 1e4)))] = (float(y), int(ao))

        K = len(sp_list)
        fillet_arcs: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, MouthAnchor, MouthAnchor]] = []

        for i in range(K):
            j = (i + 1) % K
            _, _, ma_i = sp_list[i]
            _, _, ma_j = sp_list[j]
            ml_i, mc_i, mr_i = ma_i.m_l, ma_i.m_c, ma_i.m_r
            ml_j = ma_j.m_l

            reg_bpt(float(ml_i[0]), float(ml_i[1]), ma_i.y_gut, 205)
            reg_bpt(float(mc_i[0]), float(mc_i[1]), ma_i.y_crn, 248)
            reg_bpt(float(mr_i[0]), float(mr_i[1]), ma_i.y_gut, 205)
            ring_pts.append((float(ml_i[0]), float(ml_i[1])))
            ring_pts.append((float(mc_i[0]), float(mc_i[1])))
            ring_pts.append((float(mr_i[0]), float(mr_i[1])))

            # 5-segment quadratic Bezier corner fillet between (mr_i, -td_i) and (ml_j, -td_j)
            d_i = np.array([-ma_i.td_x, -ma_i.td_z], dtype=np.float64)
            d_j = np.array([-ma_j.td_x, -ma_j.td_z], dtype=np.float64)
            chord = float(np.hypot(ml_j[0] - mr_i[0], ml_j[1] - mr_i[1]))
            hit = _intersect_rays_2d(mr_i, d_i, ml_j, d_j)
            use_bezier = False
            if hit is not None:
                ti_h, tj_h, p_int = hit
                if 0.05 < ti_h < 12.0 and 0.05 < tj_h < 12.0 and float(np.hypot(p_int[0] - mr_i[0], p_int[1] - mr_i[1])) < 3.5 * max(chord, 1.0):
                    use_bezier = True

            if use_bezier:
                n_bez = 4 if chord > 2.2 else (3 if chord > 0.8 else 2)
                ts = np.linspace(0.0, 1.0, n_bez)
                f_pts = np.array([((1.0 - t) ** 2) * mr_i + 2.0 * (1.0 - t) * t * p_int + (t ** 2) * ml_j for t in ts], dtype=np.float64)
            else:
                ts_pts = _subdivide_chord_2d(mr_i, ml_j, max_seg=5.0)
                f_pts = np.asarray(ts_pts, dtype=np.float64)

            m_f = len(f_pts)
            # Compute arc-length parameter t_s for smooth y/sw/rise interpolation
            f_s = np.zeros(m_f, dtype=np.float64)
            for kf in range(1, m_f):
                f_s[kf] = f_s[kf - 1] + float(np.hypot(f_pts[kf, 0] - f_pts[kf - 1, 0], f_pts[kf, 1] - f_pts[kf - 1, 1]))
            f_tot = max(1e-6, float(f_s[-1]))
            t_param = f_s / f_tot

            f_yg = np.zeros(m_f, dtype=np.float64)
            f_sw = (1.0 - t_param) * ma_i.sw + t_param * ma_j.sw
            f_rise = (1.0 - t_param) * ma_i.curb_rise + t_param * ma_j.curb_rise
            for kf in range(m_f):
                if kf == 0:
                    f_yg[kf] = ma_i.y_gut
                elif kf == m_f - 1:
                    f_yg[kf] = ma_j.y_gut
                else:
                    tf_k = float(t_param[kf])
                    f_yg[kf] = (1.0 - tf_k) * ma_i.y_gut + tf_k * ma_j.y_gut
                    ring_pts.append((float(f_pts[kf, 0]), float(f_pts[kf, 1])))
                    reg_bpt(float(f_pts[kf, 0]), float(f_pts[kf, 1]), float(f_yg[kf]), 205)

            # Outward normals: (+nr_i) at t=0, (-nr_j) at t=1, (+ft_z, -ft_x) in interior
            f_n = np.zeros((m_f, 2), dtype=np.float64)
            f_n[0] = [ma_i.nr_x, ma_i.nr_z]
            f_n[-1] = [-ma_j.nr_x, -ma_j.nr_z]
            for kf in range(1, m_f - 1):
                ft = f_pts[kf + 1] - f_pts[kf - 1]
                fl = max(1e-9, float(np.hypot(ft[0], ft[1])))
                f_n[kf] = [ft[1] / fl, -ft[0] / fl]

            fillet_arcs.append((f_pts, f_n, f_yg, f_sw, f_rise, ma_i, ma_j))

        poly = Polygon(ring_pts)
        used_union_fallback = False
        if not poly.is_valid or not poly.is_simple:
            # Exact A/B Street union fallback on acute <25 deg short spoke pockets
            union_parts = []
            for nid in nids:
                for uid, _ in node_spokes[nid]:
                    if edges[uid]["cluster_internal"]:
                        union_parts.append(LineString(edges[uid]["coords"]).buffer(edges[uid]["hw"], cap_style="round", join_style="round"))
            for cid, end_i, ma in sp_list:
                nid_s = chains[cid]["start_nid"] if end_i == 0 else chains[cid]["end_nid"]
                nx_s, nz_s = node_pos[nid_s]
                stub = Polygon([
                    ma.m_l, ma.m_c, ma.m_r,
                    (nx_s + ma.nr_x * ma.hw, nz_s + ma.nr_z * ma.hw),
                    (nx_s - ma.nr_x * ma.hw, nz_s - ma.nr_z * ma.hw),
                ]).buffer(0)
                union_parts.append(stub)
                union_parts.append(Point(nx_s, nz_s).buffer(ma.hw * 0.85))
            if union_parts:
                poly = unary_union(union_parts).buffer(0)
                used_union_fallback = True

        mouth_segments = [(ma.m_l, ma.m_r, ma) for _, _, ma in sp_list]
        if used_union_fallback and not poly.is_empty:
            snapped_parts: list[Polygon] = []
            for g_u in (list(poly.geoms) if hasattr(poly, "geoms") else [poly]):
                if not isinstance(g_u, Polygon) or g_u.area < 0.05:
                    continue
                g_u = orient(g_u, sign=1.0)
                u_ext, u_bmap = _snap_mouths_to_ring(list(g_u.exterior.coords)[:-1], mouth_segments, hm, tb_junc)
                boundary_y_map.update(u_bmap)
                snapped_g = Polygon(u_ext, [list(h.coords)[:-1] for h in g_u.interiors])
                if not snapped_g.is_valid:
                    for ux, uz in g_u.exterior.coords[:-1]:
                        uk = (int(round(float(ux) * 1e4)), int(round(float(uz) * 1e4)))
                        if uk not in boundary_y_map:
                            boundary_y_map[uk] = (_interp_mouth_y(float(ux), float(uz), mouth_segments, hm, tb_junc), 205)
                    snapped_g = g_u
                snapped_parts.append(snapped_g)
            if snapped_parts:
                poly = unary_union(snapped_parts) if len(snapped_parts) > 1 else snapped_parts[0]

        emitted_polys = _emit_poly_cdt_subdiv(
            tiles, hm, poly, boundary_y_map, cx, cz, tb_junc, j_surf, hw_dm_j,
            max_edge=7.0, max_passes=2, emit_collision=emit_collision,
            out_boundary_pts=emitted_poly_boundary_pts,
        )
        sp_keys_j = {(cid_s, end_s) for cid_s, end_s, _ in sp_list}
        yg_vals_j = [ma.y_gut for _, _, ma in sp_list]
        y_j_min = (min(yg_vals_j) - 1.5) if yg_vals_j else (_sample_hm_scalar(hm, cx, cz) - 1.5)
        y_j_max = (max(yg_vals_j) + 1.5) if yg_vals_j else (_sample_hm_scalar(hm, cx, cz) + 1.5)
        for ep in emitted_polys:
            junc_polys.append(ep)
            junc_poly_sources.append({"poly": ep, "root": root})
            jr_polys_info.append((ep, y_j_min, y_j_max, sp_keys_j))

        poly_inner = unary_union([ep.buffer(-0.08) for ep in emitted_polys]) if emitted_polys else Polygon()
        poly_inner_prep = prep(poly_inner) if not poly_inner.is_empty else None

        if not used_union_fallback:
            for f_pts, f_n, f_yg, f_sw, f_rise, _, _ in fillet_arcs:
                if poly_inner_prep is not None:
                    for kf in range(len(f_pts)):
                        if poly_inner_prep.contains(Point(float(f_pts[kf, 0] + f_n[kf, 0] * 0.10), float(f_pts[kf, 1] + f_n[kf, 1] * 0.10))):
                            f_n[kf] = -f_n[kf]
                pending_fillet_curbs.append((f_pts, f_n, f_yg, f_sw, f_rise, hw_dm_j, j_surf, poly_inner_prep))
        else:
            # Walk union exterior between spoke mouths for curbs & sidewalks with identical locked boundary heights
            for ep in emitted_polys:
                ext_c = np.asarray(orient(ep, sign=1.0).exterior.coords, dtype=np.float64)
                pending_ext_curbs.append((ext_c, mouth_segments, tb_junc, hw_dm_j, j_surf, poly_inner_prep, 0.0, dict(boundary_y_map)))

    # --- Step D.1: Emit Roundabouts (35 KREISEL == 2) ---
    rb_polys: list[Polygon] = []
    for rb_idx, (r_edges, r_nodes) in enumerate(roundabouts):
        sp_list = rb_spokes.get(rb_idx, [])
        ring_parts = []
        objs_rb = [edges[u]["obj"] for u in r_edges]
        ot_rb = [edges[u]["old_town"] for u in r_edges]
        for u in r_edges:
            rpts = _resample_polyline(edges[u]["coords"], 2.8)
            ring_parts.append(LineString(rpts).buffer(edges[u]["hw"], cap_style="round", join_style="round"))

        hw_ring = max(edges[u]["hw"] for u in r_edges)
        sw_ring = max(edges[u]["sw"] for u in r_edges)
        tb_rb = sp_list[0][2].tb if sp_list else max(edges[u]["tier_bias"] for u in r_edges)

        wedge_parts = []
        for cid, end_i, ma in sp_list:
            nid_s = chains[cid]["start_nid"] if end_i == 0 else chains[cid]["end_nid"]
            nx_s, nz_s = node_pos[nid_s]
            w_flare = min(ma.hw + 2.2, hw_ring + 1.5)
            wp = Polygon([
                ma.m_l, ma.m_r,
                (nx_s + ma.nr_x * w_flare, nz_s + ma.nr_z * w_flare),
                (nx_s - ma.nr_x * w_flare, nz_s - ma.nr_z * w_flare),
            ]).buffer(0)
            wedge_parts.append(wp)

        rb_poly = unary_union(ring_parts + wedge_parts).buffer(0).intersection(arena_box)
        if rb_poly.is_empty:
            continue

        # Choose largest polygon if clipped fragment, or process all valid components
        rb_geoms = [g for g in (list(rb_poly.geoms) if hasattr(rb_poly, "geoms") else [rb_poly]) if isinstance(g, Polygon) and g.area > 1.0]
        if not rb_geoms:
            continue

        if any(o in (12, 4) for o in objs_rb):
            rb_surf = SURF_PLAZA_PAVES
        elif any(ot_rb):
            rb_surf = SURF_OLD_TOWN_PAVES
        else:
            rb_surf = SURF_ASPHALT
        hw_dm_rb = max(1, min(255, int(round(hw_ring * 10.0))))

        for g_rb in rb_geoms:
            # Fill any sliver holes <= 2.0 m^2 and round hairline needle tips (< 0.30 m wide)
            kept_holes = []
            for h in g_rb.interiors:
                hp = Polygon(h)
                if hp.area <= 2.0:
                    continue
                h_pts_chk = np.asarray(h.coords[:-1], dtype=np.float64)
                has_hairpin = False
                if len(h_pts_chk) >= 3:
                    for ki in range(len(h_pts_chk)):
                        e_prev = h_pts_chk[ki] - h_pts_chk[ki - 1]
                        e_next = h_pts_chk[(ki + 1) % len(h_pts_chk)] - h_pts_chk[ki]
                        lp = float(np.hypot(e_prev[0], e_prev[1]))
                        ln = float(np.hypot(e_next[0], e_next[1]))
                        if lp > 1e-6 and ln > 1e-6 and (e_prev[0] * e_next[0] + e_prev[1] * e_next[1]) / (lp * ln) < -0.5:
                            has_hairpin = True
                            break
                if not has_hairpin:
                    kept_holes.append(h)
                    continue
                hp_open = hp.buffer(-0.15, quad_segs=2).buffer(0.15, quad_segs=2).simplify(0.10, preserve_topology=True)
                if hp_open.is_empty:
                    continue
                parts = list(hp_open.geoms) if isinstance(hp_open, MultiPolygon) else [hp_open]
                for part in parts:
                    if part.area > 2.0:
                        kept_holes.append(part.exterior)
            g_clean = Polygon(g_rb.exterior, kept_holes)
            if not g_clean.is_valid:
                g_clean = g_clean.buffer(0)
                if isinstance(g_clean, MultiPolygon):
                    g_clean = max(g_clean.geoms, key=lambda p: p.area)
            g_clean = orient(g_clean, sign=1.0)

            # Snap mouth vertices (m_l, m_c, m_r) onto exterior ring so CDT welds 100% cleanly
            ext_coords = list(g_clean.exterior.coords)[:-1]
            mouth_segments = [(ma.m_l, ma.m_r, ma) for _, _, ma in sp_list]
            snapped_ext, boundary_y_map = _snap_mouths_to_ring(ext_coords, mouth_segments, hm, tb_rb)

            # Register hole vertices in boundary_y_map using smooth harmonic interpolation from MouthAnchors
            hole_rings_data: list[tuple[np.ndarray, np.ndarray, np.ndarray]] = []
            rb_anchor_pts = [(ma.x, ma.z, ma.y_gut) for _, _, ma in sp_list]
            for h_ring in g_clean.interiors:
                hc = np.asarray(h_ring.coords, dtype=np.float64)
                # Ensure inward orientation into island hole
                h_poly = Polygon(hc)
                hc_res = _resample_ring(hc[:-1], max_step=2.8)
                m_h = len(hc_res)
                h_yg = np.zeros(m_h, dtype=np.float64)
                h_n = np.zeros((m_h, 2), dtype=np.float64)
                for kh in range(m_h):
                    px, pz = float(hc_res[kh, 0]), float(hc_res[kh, 1])
                    if rb_anchor_pts:
                        ws_a = 0.0
                        wys_a = 0.0
                        for ax_m, az_m, ay_m in rb_anchor_pts:
                            d2_a = (px - ax_m) ** 2 + (pz - az_m) ** 2 + 0.25
                            w_a = 1.0 / d2_a
                            ws_a += w_a
                            wys_a += w_a * ay_m
                        h_yg[kh] = wys_a / ws_a
                    else:
                        h_yg[kh] = _sample_hm_scalar(hm, px, pz) + GUTTER_CLEAR_M + tb_rb
                    boundary_y_map[(int(round(px * 1e4)), int(round(pz * 1e4)))] = (float(h_yg[kh]), 205)
                    p_prev = hc_res[(kh - 1) % m_h]
                    p_next = hc_res[(kh + 1) % m_h]
                    tt = p_next - p_prev
                    tl = max(1e-9, float(np.hypot(tt[0], tt[1])))
                    cand_n = np.array([-tt[1] / tl, tt[0] / tl], dtype=np.float64)
                    if not h_poly.contains(Point(px + cand_n[0] * 0.15, pz + cand_n[1] * 0.15)):
                        cand_n = -cand_n
                    h_n[kh] = cand_n
                hole_rings_data.append((hc_res, h_n, h_yg))

            g_final = Polygon(snapped_ext, [h_res for h_res, _, _ in hole_rings_data])
            if not g_final.is_valid:
                for gx, gz in g_clean.exterior.coords[:-1]:
                    gk = (int(round(float(gx) * 1e4)), int(round(float(gz) * 1e4)))
                    if gk not in boundary_y_map:
                        boundary_y_map[gk] = (_interp_mouth_y(float(gx), float(gz), mouth_segments, hm, tb_rb), 205)
                g_final = g_clean

            cx_rb, cz_rb = float(g_final.centroid.x), float(g_final.centroid.y)
            rb_feat = FEAT_ROUNDABOUT_MARKING if rb_surf == SURF_ASPHALT else 0
            rb_isl_ref = Polygon(hole_rings_data[0][0]) if hole_rings_data else None
            emitted_rb = _emit_poly_cdt_subdiv(
                tiles, hm, g_final, boundary_y_map, cx_rb, cz_rb, tb_rb, rb_surf, hw_dm_rb,
                max_edge=7.0, max_passes=2, emit_collision=emit_collision,
                out_boundary_pts=emitted_poly_boundary_pts,
                feat_mask=rb_feat,
                rb_island_poly=rb_isl_ref,
            )
            rb_polys.extend(emitted_rb)
            sp_keys_r = {(cid_s, end_s) for cid_s, end_s, _ in sp_list}
            yg_vals_r = [ma.y_gut for _, _, ma in sp_list]
            y_r_min = (min(yg_vals_r) - 1.5) if yg_vals_r else (_sample_hm_scalar(hm, cx_rb, cz_rb) - 1.5)
            y_r_max = (max(yg_vals_r) + 1.5) if yg_vals_r else (_sample_hm_scalar(hm, cx_rb, cz_rb) + 1.5)
            for ep_r in emitted_rb:
                jr_polys_info.append((ep_r, y_r_min, y_r_max, sp_keys_r))

            poly_inner = unary_union([ep.buffer(-0.08) for ep in emitted_rb]) if emitted_rb else Polygon()
            poly_inner_prep = prep(poly_inner) if not poly_inner.is_empty else None

            # Exterior curbs & sidewalks (omit spoke mouths and arena borders, reusing boundary_y_map)
            ext_closed = np.asarray(list(g_final.exterior.coords), dtype=np.float64)
            pending_ext_curbs.append((ext_closed, mouth_segments, tb_rb, hw_dm_rb, rb_surf, poly_inner_prep, sw_ring, dict(boundary_y_map)))

            # Central island inward granite curb + apron + top cap (29/35 curbed-island roundabouts)
            for h_pts, h_n, h_yg in hole_rings_data:
                h_closed = np.vstack([h_pts, h_pts[0:1]])
                hn_closed = np.vstack([h_n, h_n[0:1]])
                hy_closed = np.concatenate([h_yg, h_yg[0:1]])
                m_hc = len(h_closed)
                _emit_curved_curb_sw(
                    tiles, hm, h_closed, hn_closed, hy_closed,
                    np.full(m_hc, 0.45, dtype=np.float64),
                    np.full(m_hc, CURB_RISE_M, dtype=np.float64),
                    hw_dm_rb, rb_surf, poly_inner_prep=poly_inner_prep,
                    emit_collision=emit_collision, is_island=True,
                    water_excl_polys=water_excl_polys, water_excl_tree=water_excl_tree,
                )
                # Cap the central island inside the 0.45m granite apron so there is no hollow hole
                apron_ring = [
                    (float(h_pts[kh, 0] + h_n[kh, 0] * 0.49), float(h_pts[kh, 1] + h_n[kh, 1] * 0.49))
                    for kh in range(len(h_pts))
                ]
                isl_poly = Polygon(apron_ring).buffer(0).difference(g_final)
                if not isl_poly.is_empty and isl_poly.area > 0.2:
                    isl_bmap = {
                        (int(round(apron_ring[kh][0] * 1e4)), int(round(apron_ring[kh][1] * 1e4))): (float(h_yg[kh] + CURB_RISE_M), 225)
                        for kh in range(len(h_pts))
                    }
                    isl_y_mean = float(np.mean(h_yg)) + CURB_RISE_M
                    _emit_poly_cdt_subdiv(
                        tiles, hm, isl_poly, isl_bmap, float(isl_poly.centroid.x), float(isl_poly.centroid.y),
                        tb_rb, SURF_ROUNDABOUT_ISLAND, hw_dm_rb, max_edge=6.0, max_passes=2,
                        fixed_y=isl_y_mean, fixed_ao=225, emit_collision=emit_collision,
                    )

    # --- Step B.2b: Trim cliff-edge dead ends (e.g. Gare SBB retaining wall / Borgne abutment) & overlapping deg==1 stubs ---
    def _slice_chain_with_solved_y(ch_s: dict, a_s: float, b_s: float) -> bool:
        pts_old = ch_s["pts"]
        new_pts, new_so = _slice_polyline_with_s(pts_old, ch_s["s_orig"], a_s, b_s)
        if len(new_pts) < 2:
            return False
        cid_s = int(ch_s["cid"])
        old_sy = solved_chain_y.get(cid_s)
        if old_sy is not None and len(old_sy) == len(pts_old):
            _, new_sy = _slice_polyline_with_s(pts_old, old_sy, a_s, b_s)
            if len(new_sy) == len(new_pts):
                solved_chain_y[cid_s] = new_sy
            else:
                solved_chain_y.pop(cid_s, None)
        ch_s["pts"] = new_pts
        ch_s["s_orig"] = new_so
        ch_s["trimmed_len"] = float(np.sum(np.hypot(np.diff(new_pts[:, 0]), np.diff(new_pts[:, 1]))))
        return True

    for ch in chains:
        pts_c = ch["pts"]
        if len(pts_c) < 2:
            continue
        for end_i in (0, 1):
            nid_e = ch["start_nid"] if end_i == 0 else ch["end_nid"]
            if not (len(deg_active.get(nid_e, ())) == 1 and nid_e not in node_to_cluster and nid_e not in rb_node_set and not is_border_node(nid_e)):
                continue
            pts_cur = ch["pts"]
            if len(pts_cur) < 2:
                continue
            ls_c = LineString(pts_cur)
            tlen = float(ls_c.length)
            if tlen < 4.5:
                continue
            mc = pts_cur[0] if end_i == 0 else pts_cur[-1]
            dem_end = _sample_hm_scalar(hm, float(mc[0]), float(mc[1]))
            scan_max = min(tlen - 2.5, 6.5)
            dems_back = []
            s_probe = 1.5
            while s_probe <= scan_max + 1e-6:
                sp = ls_c.interpolate(s_probe if end_i == 0 else (tlen - s_probe))
                dems_back.append((s_probe, _sample_hm_scalar(hm, sp.x, sp.y)))
                s_probe += 0.5
            if not dems_back:
                continue
            dem_plateau = max(d for _, d in dems_back)
            if dem_plateau - dem_end > 2.0:
                trim_cliff = None
                for s_p, d_p in dems_back:
                    if s_p >= 2.0 and d_p >= dem_plateau - 0.15:
                        trim_cliff = s_p
                        break
                if trim_cliff is None:
                    for s_p, d_p in dems_back:
                        if d_p >= dem_plateau - 0.5:
                            trim_cliff = s_p
                            break
                if trim_cliff is not None and (tlen - trim_cliff) >= 2.5:
                    a_tr = trim_cliff if end_i == 0 else 0.0
                    b_tr = tlen if end_i == 0 else (tlen - trim_cliff)
                    _slice_chain_with_solved_y(ch, a_tr, b_tr)

    pre_poly_tree = STRtree(junc_polys + rb_polys) if (junc_polys or rb_polys) else None
    pre_chain_geoms: list[tuple[int, LineString, float, float, float]] = []
    for ch in chains:
        if len(ch["pts"]) < 2:
            continue
        hw_ch = min(float(sp[2]["hw"]) for sp in ch["edge_spans"])
        ys_ch = _sample_hm(hm, ch["pts"][:, 0], ch["pts"][:, 1])
        pre_chain_geoms.append((ch["cid"], LineString(ch["pts"]), hw_ch, float(ys_ch.min()), float(ys_ch.max())))
    pre_chain_tree = STRtree([ls for _, ls, _, _, _ in pre_chain_geoms]) if pre_chain_geoms else None

    for ch in chains:
        pts_c = ch["pts"]
        if len(pts_c) < 2:
            continue
        cid_c = ch["cid"]
        sc_a = surf_change_mid_spec.get((cid_c, 0))
        sc_b = surf_change_mid_spec.get((cid_c, 1))
        for end_i in (0, 1):
            nid_e = ch["start_nid"] if end_i == 0 else ch["end_nid"]
            if not (len(deg_active.get(nid_e, ())) == 1 and nid_e not in node_to_cluster and nid_e not in rb_node_set and not is_border_node(nid_e)):
                continue
            pts_cur = ch["pts"]
            if len(pts_cur) < 2:
                continue
            mc = pts_cur[0] if end_i == 0 else pts_cur[-1]
            so_e = float(ch["s_orig"][0] if end_i == 0 else ch["s_orig"][-1])
            hw_e, _, _, tb_e, _ = _eval_chain_props(ch["edge_spans"], so_e, sc_a, sc_b, ch["raw_len"])
            y_mc = _sample_hm_scalar(hm, float(mc[0]), float(mc[1])) + GUTTER_CLEAR_M + tb_e
            mc_pt = Point(float(mc[0]), float(mc[1]))

            encroaches = False
            if pre_poly_tree is not None:
                all_jr = junc_polys + rb_polys
                for pi in pre_poly_tree.query(mc_pt.buffer(hw_e + 1.5)):
                    if all_jr[int(pi)].distance(mc_pt) <= hw_e + 0.8:
                        encroaches = True
                        break
            if not encroaches and pre_chain_tree is not None:
                for ci_o in pre_chain_tree.query(mc_pt.buffer(hw_e + 6.0)):
                    o_cid, o_ls, o_hw, o_ymin, o_ymax = pre_chain_geoms[int(ci_o)]
                    if o_cid == cid_c or y_mc < o_ymin - 2.2 or y_mc > o_ymax + 2.2:
                        continue
                    if o_ls.distance(mc_pt) <= hw_e + o_hw + 0.6:
                        encroaches = True
                        break
            if not encroaches:
                continue

            ls_c = LineString(pts_cur)
            tlen = float(ls_c.length)
            # Prune short parallel deg==1 dead-end ramp completely buried inside a longer twin carriageway (e.g. Tile(14,5) split obj=9)
            if tlen < 35.0 and pre_chain_tree is not None:
                buried = False
                for ci_o in pre_chain_tree.query(ls_c.buffer(hw_e + 4.0)):
                    o_cid, o_ls, o_hw, o_ymin, o_ymax = pre_chain_geoms[int(ci_o)]
                    if o_cid == cid_c or o_ls.length <= tlen:
                        continue
                    if y_mc < o_ymin - 2.2 or y_mc > o_ymax + 2.2:
                        continue
                    n_chk = max(5, int(math.ceil(tlen / 2.0)))
                    in_cnt = sum(
                        1 for sv in np.linspace(0.0, tlen, n_chk)
                        if o_ls.distance(ls_c.interpolate(float(sv))) <= 0.65 * (hw_e + o_hw)
                    )
                    if in_cnt >= int(math.ceil(0.85 * n_chk)):
                        buried = True
                        break
                if buried:
                    ch["pts"] = np.empty((0, 2), dtype=np.float64)
                    ch["trimmed_len"] = 0.0
                    solved_chain_y.pop(cid_c, None)
                    break

            found_trim: float | None = None
            max_scan = min(tlen - 2.5, hw_e + 8.5)
            s_try = 0.5
            while s_try <= max_scan + 1e-6:
                s_q = s_try if end_i == 0 else (tlen - s_try)
                qp = ls_c.interpolate(s_q)
                yq = _sample_hm_scalar(hm, qp.x, qp.y) + GUTTER_CLEAR_M + tb_e
                bad_q = False
                if pre_poly_tree is not None:
                    all_jr = junc_polys + rb_polys
                    for pi in pre_poly_tree.query(qp.buffer(hw_e + 0.6)):
                        if all_jr[int(pi)].distance(qp) <= hw_e + 0.35:
                            bad_q = True
                            break
                if not bad_q and pre_chain_tree is not None:
                    for ci_o in pre_chain_tree.query(qp.buffer(hw_e + 6.0)):
                        o_cid, o_ls, o_hw, o_ymin, o_ymax = pre_chain_geoms[int(ci_o)]
                        if o_cid == cid_c or yq < o_ymin - 2.2 or yq > o_ymax + 2.2:
                            continue
                        if o_ls.distance(qp) <= hw_e + o_hw + 0.25:
                            bad_q = True
                            break
                if not bad_q:
                    found_trim = s_try
                    break
                s_try += 0.5

            if found_trim is None or (tlen - found_trim) < 2.5:
                if tlen <= hw_e + 8.5:
                    ch["pts"] = np.empty((0, 2), dtype=np.float64)
                    ch["trimmed_len"] = 0.0
                    solved_chain_y.pop(cid_c, None)
                    break
                ch[f"suppress_cap_{end_i}"] = True
            else:
                a_trim = found_trim if end_i == 0 else 0.0
                b_trim = tlen if end_i == 0 else (tlen - found_trim)
                if not _slice_chain_with_solved_y(ch, a_trim, b_trim):
                    ch["pts"] = np.empty((0, 2), dtype=np.float64)
                    ch["trimmed_len"] = 0.0
                    solved_chain_y.pop(cid_c, None)
                    break

    # Spatial tree of all junction & roundabout inner/deep buffers (for acute spoke & parallel-lane guards)
    all_poly_inners = [p.buffer(-0.08) for p in (junc_polys + rb_polys) if p.area > 0.05]
    all_poly_deep = [p.buffer(-0.25) for p in (junc_polys + rb_polys) if p.area > 0.05]
    poly_inner_tree = STRtree(all_poly_inners) if all_poly_inners else None
    poly_deep_tree = STRtree(all_poly_deep) if all_poly_deep else None

    # Precompute chain centerlines & elevation bounds for parallel/diverging Voronoi carriageway clamping
    chain_nbrs: list[tuple[int, LineString, float, float, float, bool, bool]] = []
    for ch in chains:
        if len(ch["pts"]) < 2:
            continue
        cid_n = int(ch["cid"])
        hw_ch_m = max(float(sp[2]["hw"]) for sp in ch["edge_spans"])
        ys_ch_m = _sample_hm(hm, ch["pts"][:, 0], ch["pts"][:, 1])
        z_ov_max = float(ys_ch_m.max())
        for _, _, sp_e in ch["edge_spans"]:
            for k_ov in ("overpass_pts", "bridge_pts"):
                ov_p = sp_e.get(k_ov)
                if ov_p is not None and len(ov_p[1]) > 0:
                    z_ov_max = max(z_ov_max, float(np.max(ov_p[1])))
        aa_n = mouth_anchors.get((cid_n, 0))
        ab_n = mouth_anchors.get((cid_n, 1))
        fix_a = bool(aa_n is not None and aa_n.is_junc_or_rb)
        fix_b = bool(ab_n is not None and ab_n.is_junc_or_rb)
        chain_nbrs.append((cid_n, LineString(ch["pts"]), hw_ch_m, float(ys_ch_m.min()), z_ov_max, fix_a, fix_b))
    chain_nbr_tree = STRtree([ls for _, ls, _, _, _, _, _ in chain_nbrs]) if chain_nbrs else None
    jr_poly_tree = STRtree([p for p, _, _, _ in jr_polys_info]) if jr_polys_info else None

    # Precompute emitted chain geometry (exact widths, normals, and emitted y_gut) so carriageway polygons & Z bounds match 1:1
    chain_geoms: dict[int, tuple] = {}
    chain_cw_polys: list[tuple[int, int, float, Polygon, float, float]] = []
    chain_cw_audit: list[tuple[Polygon, float, float]] = []
    all_deck_polys: list[tuple[Polygon, float, float]] = []
    for jp in junc_polys:
        jcx, jcz = float(jp.centroid.x), float(jp.centroid.y)
        jy = _sample_hm_scalar(hm, jcx, jcz) + GUTTER_CLEAR_M
        all_deck_polys.append((jp, jy - 2.0, jy + 2.0))
    for rp in rb_polys:
        rcx, rcz = float(rp.centroid.x), float(rp.centroid.y)
        ry = _sample_hm_scalar(hm, rcx, rcz) + GUTTER_CLEAR_M
        all_deck_polys.append((rp, ry - 2.0, ry + 2.0))

    for ch in chains:
        if len(ch["pts"]) < 2:
            continue
        cid = int(ch["cid"])
        sc_a = surf_change_mid_spec.get((cid, 0))
        sc_b = surf_change_mid_spec.get((cid, 1))
        geom = _compute_chain_strip_geom(
            hm, ch, _eval_chain_props, sc_a, sc_b,
            mouth_anchors.get((cid, 0)), mouth_anchors.get((cid, 1)),
            all_poly_inners=all_poly_inners, poly_inner_tree=poly_inner_tree,
            chain_nbrs=chain_nbrs, chain_nbr_tree=chain_nbr_tree,
            jr_polys_info=jr_polys_info, jr_poly_tree=jr_poly_tree,
            water_excl_polys=water_excl_polys, water_excl_tree=water_excl_tree,
            bldg_footprints=bldg_footprints, bldg_fp_tree=bldg_fp_tree,
            solved_y=solved_chain_y.get(cid),
        )
        if geom is None:
            continue
        chain_geoms[cid] = geom
        pts_g, _, s_cum_g, _, _, _, _, vert_nr_g, hw_lg, hw_rg, hw_vg, sw_lg, sw_rg, _, _, y_gut_g, y_crn_g, _, _ = geom
        for seg_i in range(len(pts_g) - 1):
            wl0_g, wl1_g = float(hw_lg[seg_i]), float(hw_lg[seg_i + 1])
            wr0_g, wr1_g = float(hw_rg[seg_i]), float(hw_rg[seg_i + 1])
            if (wl0_g + wr0_g) <= 0.40 and (wl1_g + wr1_g) <= 0.40:
                continue
            p0_g, p1_g = pts_g[seg_i], pts_g[seg_i + 1]
            nr0_g, nr1_g = vert_nr_g[seg_i], vert_nr_g[seg_i + 1]
            q_poly = Polygon([
                (float(p0_g[0] - nr0_g[0] * wl0_g), float(p0_g[1] - nr0_g[1] * wl0_g)),
                (float(p1_g[0] - nr1_g[0] * wl1_g), float(p1_g[1] - nr1_g[1] * wl1_g)),
                (float(p1_g[0] + nr1_g[0] * wr1_g), float(p1_g[1] + nr1_g[1] * wr1_g)),
                (float(p0_g[0] + nr0_g[0] * wr0_g), float(p0_g[1] + nr0_g[1] * wr0_g)),
            ])
            if not q_poly.is_valid:
                q_poly = q_poly.buffer(0)
            ymin_s = min(float(y_gut_g[seg_i]), float(y_gut_g[seg_i + 1]))
            ymax_s = max(float(y_gut_g[seg_i]), float(y_gut_g[seg_i + 1])) + 0.08
            if not q_poly.is_empty and q_poly.area > 0.01:
                all_deck_polys.append((q_poly, ymin_s, ymax_s))
            p_seg = q_poly.buffer(-0.08)
            if p_seg.is_empty:
                p_seg = LineString([p0_g, p1_g]).buffer(max(0.15, 0.25 * (wl0_g + wr0_g + wl1_g + wr1_g) - 0.08), cap_style="flat")
            if p_seg.is_empty:
                continue
            s_mid_g = 0.5 * float(s_cum_g[seg_i] + s_cum_g[seg_i + 1])
            chain_cw_polys.append((cid, seg_i, s_mid_g, p_seg, ymin_s, ymax_s))
            p_aud = q_poly.buffer(-0.15)
            if not p_aud.is_empty and p_aud.area > 0.05:
                chain_cw_audit.append((p_aud, ymin_s, ymax_s))

        # Include cul-de-sac cap fan polygons in all_deck_polys so adjacent curbs/sidewalks are suppressed cleanly
        for end_i in (0, 1):
            nid_e = ch["start_nid"] if end_i == 0 else ch["end_nid"]
            if (
                not ch.get(f"suppress_cap_{end_i}", False)
                and len(deg_active.get(nid_e, ())) == 1
                and nid_e not in node_to_cluster
                and nid_e not in rb_node_set
                and not is_border_node(nid_e)
            ):
                mc_c = pts_g[0] if end_i == 0 else pts_g[-1]
                t_seg_c = (pts_g[0] - pts_g[1]) if end_i == 0 else (pts_g[-1] - pts_g[-2])
                so_c = float(ch["s_orig"][0] if end_i == 0 else ch["s_orig"][-1])
                tl_c = max(1e-9, float(np.hypot(t_seg_c[0], t_seg_c[1])))
                out_dir_c = t_seg_c / tl_c
                nr_c_cap = np.array([-out_dir_c[1], out_dir_c[0]], dtype=np.float64)
                hw_ec, _, _, _, _ = _eval_chain_props(ch["edge_spans"], so_c, sc_a, sc_b, ch["raw_len"])
                n_seg_c = 6 if hw_ec >= 2.8 else 4
                thetas_c = np.linspace(-0.5 * math.pi, 0.5 * math.pi, n_seg_c + 1)
                fan_pts = [(float(mc_c[0]), float(mc_c[1]))]
                for th_c in thetas_c:
                    nx_c = math.cos(th_c) * float(out_dir_c[0]) + math.sin(th_c) * float(nr_c_cap[0])
                    nz_c = math.cos(th_c) * float(out_dir_c[1]) + math.sin(th_c) * float(nr_c_cap[1])
                    nl_c = max(1e-9, math.hypot(nx_c, nz_c))
                    fan_pts.append((float(mc_c[0] + (nx_c / nl_c) * hw_ec), float(mc_c[1] + (nz_c / nl_c) * hw_ec)))
                fan_poly = Polygon(fan_pts).buffer(0)
                if not fan_poly.is_empty and fan_poly.area > 0.05:
                    yc_g = float(y_gut_g[0] if end_i == 0 else y_gut_g[-1])
                    all_deck_polys.append((fan_poly, yc_g, yc_g + 0.08))

    chain_cw_tree = STRtree([p for _, _, _, p, _, _ in chain_cw_polys]) if chain_cw_polys else None
    chain_cw_deep_tree = STRtree([p for p, _, _ in chain_cw_audit]) if chain_cw_audit else None
    all_deck_tree = STRtree([p for p, _, _ in all_deck_polys]) if all_deck_polys else None

    emitted_sw_polys: list[tuple[Polygon, float, float]] = []
    pending_sw_outer_edges: list[tuple] = []

    for f_pts, f_n, f_yg, f_sw, f_rise, hw_dm_c, surf_c, pi_prep in pending_fillet_curbs:
        _emit_curved_curb_sw(
            tiles, hm, f_pts, f_n, f_yg, f_sw, f_rise, hw_dm_c, surf_c,
            poly_inner_prep=pi_prep, emit_collision=emit_collision,
            all_poly_inners=all_poly_inners, poly_inner_tree=poly_inner_tree,
            chain_cw_polys=chain_cw_polys, chain_cw_tree=chain_cw_tree,
            chain_cw_deep=chain_cw_audit, chain_cw_deep_tree=chain_cw_deep_tree,
            all_deck_polys=all_deck_polys, all_deck_tree=all_deck_tree,
            emitted_sw_polys=emitted_sw_polys,
            pending_sw_outer_edges=pending_sw_outer_edges,
            water_excl_polys=water_excl_polys,
            water_excl_tree=water_excl_tree,
        )
    for ext_c, m_segs, tb_p, hw_dm_c, surf_c, pi_prep, def_sw, ext_bmap in pending_ext_curbs:
        _emit_polygon_exterior_curbs(
            tiles, hm, ext_c, m_segs, tb_p, hw_dm_c, surf_c,
            pi_prep, emit_collision, default_sw=def_sw,
            all_poly_inners=all_poly_inners, poly_inner_tree=poly_inner_tree,
            chain_cw_polys=chain_cw_polys, chain_cw_tree=chain_cw_tree,
            chain_cw_deep=chain_cw_audit, chain_cw_deep_tree=chain_cw_deep_tree,
            boundary_y_map=ext_bmap,
            all_deck_polys=all_deck_polys, all_deck_tree=all_deck_tree,
            emitted_sw_polys=emitted_sw_polys,
            pending_sw_outer_edges=pending_sw_outer_edges,
            water_excl_polys=water_excl_polys,
            water_excl_tree=water_excl_tree,
        )

    # Snap bus stops to trimmed chains (Step B.3) with per-side zigzag attribution & >= 3.5m junction clearance
    chain_lines: list[LineString] = []
    chain_line_ids: list[int] = []
    for ch in chains:
        if len(ch["pts"]) >= 2:
            chain_lines.append(LineString(ch["pts"]))
            chain_line_ids.append(ch["cid"])
    chain_tree = STRtree(chain_lines) if chain_lines else None
    chain_zigzags: dict[int, list[tuple[float, float, float]]] = defaultdict(list)
    shelter_placements: list[tuple[float, float, float, float]] = []

    for bx, bz, _ in bus_stops:
        p = Point(bx, bz)
        best_pos = -1
        best_d = 22.0
        if chain_tree is not None:
            for cand_i in chain_tree.query(p.buffer(22.0)):
                cid_c = chain_line_ids[int(cand_i)]
                ch_c = chains[cid_c]
                obj_c = ch_c["edge_spans"][0][2]["obj"]
                if obj_c not in (8, 20, 9, 10, 12):
                    continue
                d = float(chain_lines[int(cand_i)].distance(p))
                if d < best_d:
                    best_d = d
                    best_pos = int(cand_i)
        if best_pos >= 0:
            cid_c = chain_line_ids[best_pos]
            ch_c = chains[cid_c]
            line = chain_lines[best_pos]
            line_len = float(line.length)
            proj_s = float(line.project(p))
            pt_on = line.interpolate(proj_s)
            eps = 0.5
            p_a = line.interpolate(max(0.0, proj_s - eps))
            p_b = line.interpolate(min(line_len, proj_s + eps))
            tx = float(p_b.x - p_a.x)
            tz = float(p_b.y - p_a.y)
            tl = max(1e-6, math.hypot(tx, tz))
            tx /= tl
            tz /= tl
            nrx, nrz = -tz, tx
            side = 1.0 if ((bx - pt_on.x) * nrx + (bz - pt_on.y) * nrz) >= 0.0 else -1.0

            # Keep bus-stop yellow zigzag strictly >= 3.5m clear of chain ends / junction mouths & crosswalks
            min_z = 3.55
            max_z = line_len - 3.55
            if ch_c.get("cw_a_range") is not None:
                min_z = max(min_z, float(ch_c["cw_a_range"][1]) + 3.55)
            if ch_c.get("cw_b_range") is not None:
                max_z = min(max_z, float(ch_c["cw_b_range"][0]) - 3.55)
            zs0 = max(min_z, proj_s - 8.5)
            zs1 = min(max_z, proj_s + 8.5)
            if zs1 - zs0 >= 4.0:
                chain_zigzags[cid_c].append((zs0, zs1, side))

            hw_c, sw_c, rise_c, tier_c, _ = _eval_chain_props(
                ch_c["edge_spans"], float(ch_c["s_orig"][0]), None, None, ch_c["raw_len"]
            )
            cg_sh = chain_geoms.get(cid_c)
            if cg_sh is not None:
                s_cg = cg_sh[2]
                hw_side_arr = cg_sh[9] if side > 0.0 else cg_sh[8]
                y_sw_cg = cg_sh[17]
                hw_c = float(np.interp(proj_s, s_cg, hw_side_arr))
                sy = float(np.interp(proj_s, s_cg, y_sw_cg))
            else:
                sy = _sample_hm_scalar(hm, float(pt_on.x), float(pt_on.y)) + GUTTER_CLEAR_M + tier_c + rise_c
            off_lat = hw_c + (max(CURB_TOTAL_W_M + 0.55, 0.85) if sw_c > 0.05 else 0.70)
            sx = float(pt_on.x + side * nrx * off_lat)
            sz = float(pt_on.y + side * nrz * off_lat)
            pt_sh = Point(sx, sz)
            sh_in_cw = all_deck_tree is not None and _pt_in_deck_union(sx, sz, sy, all_deck_polys, all_deck_tree, margin=0.05)
            sh_in_bldg = bldg_fp_tree is not None and any(bldg_footprints[int(bi)].distance(pt_sh) < 0.25 for bi in bldg_fp_tree.query(pt_sh.buffer(0.30)))
            sh_in_water = water_excl_tree is not None and any(water_excl_polys[int(wi)].contains(pt_sh) for wi in water_excl_tree.query(pt_sh))
            if not sh_in_cw and not sh_in_bldg and not sh_in_water:
                yaw = math.atan2(-side * nrx, -side * nrz)
                shelter_placements.append((sx, sy, sz, yaw))
        else:
            sy = _sample_hm_scalar(hm, bx, bz)
            pt_sh = Point(bx, bz)
            sh_in_cw = all_deck_tree is not None and _pt_in_deck_union(bx, bz, sy, all_deck_polys, all_deck_tree, margin=0.05)
            sh_in_water = water_excl_tree is not None and any(water_excl_polys[int(wi)].contains(pt_sh) for wi in water_excl_tree.query(pt_sh))
            if not sh_in_cw and not sh_in_water:
                shelter_placements.append((bx, sy, bz, 0.0))

    # --- Step B.3 & Step D.2: Emit Variable-Width Mitered Chains & Cul-de-Sac End Caps ---
    total_urban_len = 0.0
    lantern_candidates: list[tuple[float, float, float, float]] = []
    mailbox_candidates: list[tuple[float, float, float, float]] = []
    emitted_chain_mouths: list[tuple[MouthAnchor, np.ndarray, np.ndarray, np.ndarray]] = []

    committed_grid: dict[tuple[int, int], list[tuple[int, Polygon, float, float, int, int]]] = defaultdict(list)
    committed_next_id = [0]

    def _committed_insert(poly_c: Polygon, ymin_c: float, ymax_c: float, owner_cid: int, seg_idx: int) -> None:
        if poly_c.is_empty or poly_c.area <= 0.01:
            return
        iid = committed_next_id[0]
        committed_next_id[0] += 1
        b = poly_c.bounds
        gx0, gz0 = int(math.floor(b[0] / 16.0)), int(math.floor(b[1] / 16.0))
        gx1, gz1 = int(math.floor(b[2] / 16.0)), int(math.floor(b[3] / 16.0))
        rec = (iid, poly_c, float(ymin_c), float(ymax_c), int(owner_cid), int(seg_idx))
        for gx in range(gx0, gx1 + 1):
            for gz in range(gz0, gz1 + 1):
                committed_grid[(gx, gz)].append(rec)

    for jidx_c, (jp_c, ymin_jc, ymax_jc, _) in enumerate(jr_polys_info):
        _committed_insert(jp_c, ymin_jc, ymax_jc, -1 - jidx_c, -1)

    def _chain_emit_priority(ch_p: dict) -> tuple[int, float, float, int]:
        cid_p = int(ch_p["cid"])
        aa_p = mouth_anchors.get((cid_p, 0))
        ab_p = mouth_anchors.get((cid_p, 1))
        m_cnt = int(aa_p is not None and aa_p.is_junc_or_rb) + int(ab_p is not None and ab_p.is_junc_or_rb)
        hw_p = max(float(sp[2]["hw"]) for sp in ch_p["edge_spans"])
        return (-m_cnt, -hw_p, -float(ch_p.get("trimmed_len", 0.0)), cid_p)

    for ch in sorted(chains, key=_chain_emit_priority):
        pts = ch["pts"]
        if len(pts) < 2:
            continue
        cid = ch["cid"]
        total_urban_len += ch["trimmed_len"]
        sc_a = surf_change_mid_spec.get((cid, 0))
        sc_b = surf_change_mid_spec.get((cid, 1))
        blue_ranges: list[tuple[float, float, float]] = []
        rep_obj = ch["edge_spans"][0][2]["obj"]
        if rep_obj in (9, 20) and ch["trimmed_len"] >= 24.0 and (cid % 4 == 1):
            bside = 1.0 if (cid & 1) == 0 else -1.0
            if any(zside * bside > 0.0 for _, _, zside in chain_zigzags.get(cid, ())):
                bside = -bside
            blue_ranges.append((7.0, min(ch["trimmed_len"] - 7.0, 25.0), bside))

        chain_mouth_pts, end_elevs, end_sws = _emit_variable_miter_strip(
            tiles, hm, ch,
            _eval_chain_props, sc_a, sc_b,
            mouth_anchors.get((cid, 0)),
            mouth_anchors.get((cid, 1)),
            chain_zigzags.get(cid, []),
            blue_ranges,
            all_poly_inners=all_poly_inners,
            poly_inner_tree=poly_inner_tree,
            all_poly_deep=all_poly_deep,
            poly_deep_tree=poly_deep_tree,
            chain_cw_polys=chain_cw_polys,
            chain_cw_tree=chain_cw_tree,
            chain_cw_deep=chain_cw_audit,
            chain_cw_deep_tree=chain_cw_deep_tree,
            all_deck_polys=all_deck_polys,
            all_deck_tree=all_deck_tree,
            precomputed_geom=chain_geoms.get(cid),
            emit_collision=emit_collision,
            committed_grid=committed_grid,
            committed_insert_fn=_committed_insert,
            emitted_sw_polys=emitted_sw_polys,
            pending_sw_outer_edges=pending_sw_outer_edges,
            water_excl_polys=water_excl_polys,
            water_excl_tree=water_excl_tree,
        )
        if chain_mouth_pts is not None:
            for ma_ref, gl_p, c_p, gr_p in chain_mouth_pts:
                emitted_chain_mouths.append((ma_ref, gl_p, c_p, gr_p))

        # Cul-de-sac caps on interior deg == 1 dead ends (using exact smoothed strip endpoint heights)
        for end_i in (0, 1):
            nid_e = ch["start_nid"] if end_i == 0 else ch["end_nid"]
            if (
                not ch.get(f"suppress_cap_{end_i}", False)
                and len(deg_active.get(nid_e, ())) == 1
                and nid_e not in node_to_cluster
                and nid_e not in rb_node_set
                and not is_border_node(nid_e)
            ):
                if end_i == 0:
                    mc = pts[0]
                    t_seg = pts[0] - pts[1]
                    so = float(ch["s_orig"][0])
                else:
                    mc = pts[-1]
                    t_seg = pts[-1] - pts[-2]
                    so = float(ch["s_orig"][-1])
                tl = max(1e-9, float(np.hypot(t_seg[0], t_seg[1])))
                out_dir = t_seg / tl
                nr_c = np.array([-out_dir[1], out_dir[0]], dtype=np.float64)
                hw_e, sw_e, rise_e, _, _ = _eval_chain_props(ch["edge_spans"], so, sc_a, sc_b, ch["raw_len"])
                yg_e, ycr_e = end_elevs[end_i]
                sw_e_clamped = max(0.0, min(sw_e, 0.5 * (end_sws[end_i][0] + end_sws[end_i][1])))
                _emit_culdesac_cap(
                    tiles, hm, mc, out_dir, nr_c, hw_e, sw_e_clamped, rise_e, yg_e, ycr_e,
                    ch["road_surf"], emit_collision=emit_collision,
                    all_poly_inners=all_poly_inners, poly_inner_tree=poly_inner_tree,
                    chain_cw_polys=chain_cw_polys, chain_cw_tree=chain_cw_tree, exclude_cid=cid,
                    chain_cw_deep=chain_cw_audit, chain_cw_deep_tree=chain_cw_deep_tree,
                    all_deck_polys=all_deck_polys, all_deck_tree=all_deck_tree,
                    committed_grid=committed_grid, committed_insert_fn=_committed_insert,
                    water_excl_polys=water_excl_polys, water_excl_tree=water_excl_tree,
                    emitted_sw_polys=emitted_sw_polys,
                    pending_sw_outer_edges=pending_sw_outer_edges,
                )

        # Lanterns & mailboxes along clipped curb/sidewalk edge (never inside intersections, carriageways, buildings, or water)
        old_town_c = any(sp[2]["old_town"] for sp in ch["edge_spans"])
        if rep_obj in (8, 20, 9) or (old_town_c and rep_obj == 12):
            step_l = 26.0 if rep_obj in (8, 20) else (20.0 if old_town_c else 36.0)
            ls_p = LineString(pts)
            seg_len = ch["trimmed_len"]
            cg_p = chain_geoms.get(cid)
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
                hw_l, sw_l, rise_l, tb_l, _ = _eval_chain_props(ch["edge_spans"], float(ch["s_orig"][0]), sc_a, sc_b, ch["raw_len"])
                if cg_p is not None:
                    s_cg = cg_p[2]
                    hw_side_arr = cg_p[9] if side > 0.0 else cg_p[8]
                    sw_side_arr = cg_p[12] if side > 0.0 else cg_p[11]
                    y_sw_cg = cg_p[17]
                    hw_l = float(np.interp(s_cur, s_cg, hw_side_arr))
                    sw_l = float(np.interp(s_cur, s_cg, sw_side_arr))
                    ly = float(np.interp(s_cur, s_cg, y_sw_cg))
                else:
                    ly = _sample_hm_scalar(hm, float(p_on.x), float(p_on.y)) + GUTTER_CLEAR_M + tb_l + rise_l
                curb_off = hw_l + (CURB_TOTAL_W_M + min(0.35, max(0.12, 0.35 * sw_l)) if sw_l > 0.05 else 0.45)
                lx = float(p_on.x + nrx * curb_off)
                lz = float(p_on.y + nrz * curb_off)
                if abs(lx) < HALF_EXTENT_M - 3.0 and abs(lz) < HALF_EXTENT_M - 3.0:
                    pt_l = Point(lx, lz)
                    in_bldg_l = any(bldg_boxes[bi].contains(pt_l) for bi in bldg_tree.query(pt_l)) or (
                        bldg_fp_tree is not None and any(bldg_footprints[int(bi)].distance(pt_l) < 0.25 for bi in bldg_fp_tree.query(pt_l.buffer(0.30)))
                    )
                    in_cw_l = (all_deck_tree is not None and _pt_in_deck_union(lx, lz, ly, all_deck_polys, all_deck_tree, margin=0.05)) or (
                        chain_cw_tree is not None and _pt_in_other_cw(lx, lz, ly, chain_cw_polys, chain_cw_tree, -1)
                    )
                    in_water_l = water_excl_tree is not None and any(water_excl_polys[int(wi)].contains(pt_l) for wi in water_excl_tree.query(pt_l))
                    if not in_bldg_l and not in_cw_l and not in_water_l:
                        yaw = math.atan2(-nrx, -nrz)
                        lantern_candidates.append((lx, ly, lz, yaw))
                        if (cid + k_side) % 7 == 0 and len(mailbox_candidates) < 60:
                            mx = float(p_on.x + nrx * (curb_off + 0.22))
                            mz = float(p_on.y + nrz * (curb_off + 0.22))
                            pt_m = Point(mx, mz)
                            in_bldg_m = any(bldg_boxes[bi].contains(pt_m) for bi in bldg_tree.query(pt_m)) or (
                                bldg_fp_tree is not None and any(bldg_footprints[int(bi)].distance(pt_m) < 0.25 for bi in bldg_fp_tree.query(pt_m.buffer(0.30)))
                            )
                            in_cw_m = all_deck_tree is not None and _pt_in_deck_union(mx, mz, ly, all_deck_polys, all_deck_tree, margin=0.05)
                            in_water_m = water_excl_tree is not None and any(water_excl_polys[int(wi)].contains(pt_m) for wi in water_excl_tree.query(pt_m))
                            if not in_bldg_m and not in_cw_m and not in_water_m:
                                mailbox_candidates.append((mx, ly, mz, yaw))
                s_cur += step_l
                k_side += 1

    # Step E: Emit flush urban sidewalk-to-building infill aprons (Old Town / dense urban blocks)
    # and softened outer bevel skirts on open sidewalks not backed by an infill apron.
    apron_tris, apron_audit_tris = _emit_urban_sidewalk_aprons_and_skirts(
        tiles,
        hm,
        pending_sw_outer_edges,
        all_deck_polys,
        committed_grid,
        emitted_sw_polys,
        bldg_footprints=bldg_footprints,
        rail_lines=rail_lines,
        water_excl_polys=water_excl_polys,
        water_excl_tree=water_excl_tree,
        emit_collision=emit_collision,
    )
    if bldg_footprints:
        print(f"[Aprons] emitted {apron_tris:,} urban sidewalk-to-building infill triangles from {len(pending_sw_outer_edges):,} sidewalk edges")

    # Step F: Emit wall-to-wall Civic Plazas from TLM_VERKEHRSAREAL ({5,8,10}) & TLM_VERKEHRSBAUTE_PLY (4)
    if civic_plaza_polys:
        plaza_excl = [p_d for p_d, _, _ in all_deck_polys if not p_d.is_empty and p_d.area > 0.05]
        plaza_excl.extend(p_sw for p_sw, _, _ in emitted_sw_polys if not p_sw.is_empty and p_sw.area > 0.05)
        for _, _, pa_a, pb_a, pc_a in apron_audit_tris:
            ap_p = Polygon([
                (float(pa_a[0]), float(pa_a[2])),
                (float(pb_a[0]), float(pb_a[2])),
                (float(pc_a[0]), float(pc_a[2])),
            ])
            if not ap_p.is_empty and ap_p.area > 1e-3:
                plaza_excl.append(ap_p)
        plaza_excl_tree = STRtree(plaza_excl) if plaza_excl else None
        plaza_tris = _emit_civic_plazas(
            tiles, hm, civic_plaza_polys,
            bldg_footprints=bldg_footprints, bldg_fp_tree=bldg_fp_tree,
            excl_polys=plaza_excl, excl_tree=plaza_excl_tree,
            water_excl_polys=water_excl_polys, water_excl_tree=water_excl_tree,
            emit_collision=emit_collision,
        )
        print(f"[CivicPlazas] emitted {plaza_tris:,} wall-to-wall plaza triangles from {len(civic_plaza_polys)} TLM polygons")

    return {
        "total_urban_len": total_urban_len,
        "shelter_placements": shelter_placements,
        "lantern_candidates": lantern_candidates,
        "mailbox_candidates": mailbox_candidates,
        "junc_polys": junc_polys,
        "rb_polys": rb_polys,
        "emitted_chain_mouths": emitted_chain_mouths,
        "emitted_poly_boundary_pts": emitted_poly_boundary_pts,
        "chain_cw_audit": chain_cw_audit,
        "chains": chains,
        "apron_audit_tris": apron_audit_tris,
    }


def _resample_ring(pts: np.ndarray, max_step: float = 2.0) -> np.ndarray:
    n = len(pts)
    if n < 3:
        return pts
    out = []
    for i in range(n):
        a = pts[i]
        b = pts[(i + 1) % n]
        d = float(np.hypot(b[0] - a[0], b[1] - a[1]))
        steps = max(1, int(math.ceil(d / max_step)))
        for k in range(steps):
            t = k / steps
            out.append(a + (b - a) * t)
    return np.asarray(out, dtype=np.float64)


def _interp_mouth_y(
    x: float,
    z: float,
    mouth_segments: list[tuple[np.ndarray, np.ndarray, MouthAnchor]],
    hm: np.ndarray,
    tb_poly: float,
) -> float:
    """Interpolate solved junction/roundabout perimeter elevation from MouthAnchors without cliff DEM spikes."""
    if not mouth_segments:
        return float(_sample_hm_scalar(hm, x, z) + GUTTER_CLEAR_M + tb_poly)
    w_sum = 0.0
    wy_sum = 0.0
    for ml, mr, ma in mouth_segments:
        for px_a, pz_a, py_a in (
            (float(ml[0]), float(ml[1]), float(ma.y_gut)),
            (float(ma.x), float(ma.z), float(ma.y_crn)),
            (float(mr[0]), float(mr[1]), float(ma.y_gut)),
        ):
            w = 1.0 / ((x - px_a) ** 2 + (z - pz_a) ** 2 + 0.05)
            w_sum += w
            wy_sum += w * py_a
    return float(wy_sum / w_sum) if w_sum > 0.0 else float(_sample_hm_scalar(hm, x, z) + GUTTER_CLEAR_M + tb_poly)


def _snap_mouths_to_ring(
    ext_coords: list[tuple[float, float]],
    mouth_segments: list[tuple[np.ndarray, np.ndarray, MouthAnchor]],
    hm: np.ndarray,
    tb_rb: float,
) -> tuple[list[tuple[float, float]], dict[tuple[int, int], tuple[float, int]]]:
    """Ensure exact (m_l, m_c, m_r) vertices on polygon exterior ring and populate boundary_y_map."""
    ring = [np.array([p[0], p[1]], dtype=np.float64) for p in ext_coords]
    bmap: dict[tuple[int, int], tuple[float, int]] = {}

    # Snap any vertex near m_l or m_r, and insert m_c between consecutive (m_l, m_r)
    for ml, mr, ma in mouth_segments:
        bmap[(int(round(float(ml[0]) * 1e4)), int(round(float(ml[1]) * 1e4)))] = (ma.y_gut, 205)
        bmap[(int(round(float(ma.x) * 1e4)), int(round(float(ma.z) * 1e4)))] = (ma.y_crn, 248)
        bmap[(int(round(float(mr[0]) * 1e4)), int(round(float(mr[1]) * 1e4)))] = (ma.y_gut, 205)

        best_l_i, best_l_d = -1, 0.35
        best_r_i, best_r_d = -1, 0.35
        for idx, pt in enumerate(ring):
            dl = float(np.hypot(pt[0] - ml[0], pt[1] - ml[1]))
            dr = float(np.hypot(pt[0] - mr[0], pt[1] - mr[1]))
            if dl < best_l_d:
                best_l_d, best_l_i = dl, idx
            if dr < best_r_d:
                best_r_d, best_r_i = dr, idx
        if best_l_i >= 0:
            ring[best_l_i] = ml.copy()
        if best_r_i >= 0:
            ring[best_r_i] = mr.copy()

    # Insert m_c wherever adjacent vertices are m_l and m_r (either direction)
    final_ring: list[tuple[float, float]] = []
    n_r = len(ring)
    for idx in range(n_r):
        a = ring[idx]
        b = ring[(idx + 1) % n_r]
        final_ring.append((float(a[0]), float(a[1])))
        for ml, mr, ma in mouth_segments:
            if (np.hypot(a[0] - ml[0], a[1] - ml[1]) < 0.05 and np.hypot(b[0] - mr[0], b[1] - mr[1]) < 0.05) or (
                np.hypot(a[0] - mr[0], a[1] - mr[1]) < 0.05 and np.hypot(b[0] - ml[0], b[1] - ml[1]) < 0.05
            ):
                final_ring.append((ma.x, ma.z))
                break

    for x, z in final_ring:
        k = (int(round(x * 1e4)), int(round(z * 1e4)))
        if k not in bmap:
            bmap[k] = (_interp_mouth_y(x, z, mouth_segments, hm, tb_rb), 205)

    return final_ring, bmap


def _emit_polygon_exterior_curbs(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    hm: np.ndarray,
    ext_closed: np.ndarray,
    mouth_segments: list[tuple[np.ndarray, np.ndarray, MouthAnchor]],
    tb_poly: float,
    hw_dm: int,
    road_surf: int,
    poly_inner_prep,
    emit_collision: bool,
    default_sw: float = 0.0,
    all_poly_inners: list[Polygon] | None = None,
    poly_inner_tree: STRtree | None = None,
    chain_cw_polys: list[tuple[int, int, float, Polygon, float, float]] | None = None,
    chain_cw_tree: STRtree | None = None,
    chain_cw_deep: list[tuple[Polygon, float, float]] | None = None,
    chain_cw_deep_tree: STRtree | None = None,
    boundary_y_map: dict[tuple[int, int], tuple[float, int]] | None = None,
    all_deck_polys: list[tuple[Polygon, float, float]] | None = None,
    all_deck_tree: STRtree | None = None,
    emitted_sw_polys: list[tuple[Polygon, float, float]] | None = None,
    pending_sw_outer_edges: list[tuple] | None = None,
    water_excl_polys: list[Polygon] | None = None,
    water_excl_tree: STRtree | None = None,
) -> None:
    """Walk polygon exterior segments, omit mouth chords and arena borders, and emit curved curb/sidewalk arcs."""
    n_seg = len(ext_closed) - 1
    if n_seg < 3:
        return

    def _is_mouth_or_border(a: np.ndarray, b: np.ndarray) -> bool:
        mx = 0.5 * float(a[0] + b[0])
        mz = 0.5 * float(a[1] + b[1])
        if abs(mx) >= HALF_EXTENT_M - 0.15 or abs(mz) >= HALF_EXTENT_M - 0.15:
            return True
        mid_pt = Point(mx, mz)
        for ml, mr, _ in mouth_segments:
            if LineString([ml, mr]).distance(mid_pt) < 0.25:
                return True
        return False

    keep_flags = [not _is_mouth_or_border(ext_closed[k], ext_closed[k + 1]) for k in range(n_seg)]
    if not any(keep_flags):
        return

    # Group contiguous True runs (wrapping across 0 if needed)
    runs: list[list[int]] = []
    cur: list[int] = []
    for k in range(n_seg):
        if keep_flags[k]:
            cur.append(k)
        else:
            if cur:
                runs.append(cur)
                cur = []
    if cur:
        if runs and keep_flags[0]:
            runs[0] = cur + runs[0]
        else:
            runs.append(cur)

    def _match_mouth_endpoint(pt: np.ndarray) -> tuple[MouthAnchor | None, bool]:
        for ml, mr, ma in mouth_segments:
            if float(np.hypot(pt[0] - mr[0], pt[1] - mr[1])) < 0.25:
                return ma, True
            if float(np.hypot(pt[0] - ml[0], pt[1] - ml[1])) < 0.25:
                return ma, False
        return None, False

    for run in runs:
        pts_list = [ext_closed[run[0]]]
        for seg_idx in run:
            pts_list.append(ext_closed[seg_idx + 1])
        arc_pts = np.asarray(pts_list, dtype=np.float64)
        m_a = len(arc_pts)
        if m_a < 2:
            continue

        ma_start, is_r_start = _match_mouth_endpoint(arc_pts[0])
        ma_end, is_r_end = _match_mouth_endpoint(arc_pts[-1])
        sw_0 = ma_start.sw if ma_start is not None else default_sw
        sw_1 = ma_end.sw if ma_end is not None else default_sw
        r_0 = ma_start.curb_rise if ma_start is not None else (CURB_RISE_M if sw_0 > 0.05 else 0.0)
        r_1 = ma_end.curb_rise if ma_end is not None else (CURB_RISE_M if sw_1 > 0.05 else 0.0)

        f_s = np.zeros(m_a, dtype=np.float64)
        for k in range(1, m_a):
            f_s[k] = f_s[k - 1] + float(np.hypot(arc_pts[k, 0] - arc_pts[k - 1, 0], arc_pts[k, 1] - arc_pts[k - 1, 1]))
        t_param = f_s / max(1e-6, float(f_s[-1]))
        sw_arr = (1.0 - t_param) * sw_0 + t_param * sw_1
        rise_arr = (1.0 - t_param) * r_0 + t_param * r_1

        yg_arr = np.zeros(m_a, dtype=np.float64)
        out_n = np.zeros((m_a, 2), dtype=np.float64)
        for k in range(m_a):
            px_k, pz_k = float(arc_pts[k, 0]), float(arc_pts[k, 1])
            b_hit = boundary_y_map.get((int(round(px_k * 1e4)), int(round(pz_k * 1e4)))) if boundary_y_map is not None else None
            yg_arr[k] = float(b_hit[0]) if b_hit is not None else (_sample_hm_scalar(hm, px_k, pz_k) + GUTTER_CLEAR_M + tb_poly)
            if k == 0:
                t_v = arc_pts[1] - arc_pts[0]
            elif k == m_a - 1:
                t_v = arc_pts[-1] - arc_pts[-2]
            else:
                t_prev = arc_pts[k] - arc_pts[k - 1]
                t_next = arc_pts[k + 1] - arc_pts[k]
                lp = max(1e-9, float(np.hypot(t_prev[0], t_prev[1])))
                ln = max(1e-9, float(np.hypot(t_next[0], t_next[1])))
                t_v = (t_prev / lp) + (t_next / ln)
                if float(np.hypot(t_v[0], t_v[1])) < 1e-6:
                    t_v = t_next if ln >= lp else t_prev
            tl = max(1e-9, float(np.hypot(t_v[0], t_v[1])))
            cand_n = np.array([t_v[1] / tl, -t_v[0] / tl], dtype=np.float64)
            if poly_inner_prep is not None and poly_inner_prep.contains(Point(float(arc_pts[k, 0] + cand_n[0] * 0.12), float(arc_pts[k, 1] + cand_n[1] * 0.12))):
                cand_n = -cand_n
            out_n[k] = cand_n

        if ma_start is not None:
            yg_arr[0] = ma_start.y_gut
            out_n[0] = [ma_start.nr_x if is_r_start else -ma_start.nr_x, ma_start.nr_z if is_r_start else -ma_start.nr_z]
        if ma_end is not None:
            yg_arr[-1] = ma_end.y_gut
            out_n[-1] = [ma_end.nr_x if is_r_end else -ma_end.nr_x, ma_end.nr_z if is_r_end else -ma_end.nr_z]

        _emit_curved_curb_sw(
            tiles, hm, arc_pts, out_n, yg_arr, sw_arr, rise_arr, hw_dm, road_surf,
            poly_inner_prep=poly_inner_prep, emit_collision=emit_collision,
            all_poly_inners=all_poly_inners, poly_inner_tree=poly_inner_tree,
            chain_cw_polys=chain_cw_polys, chain_cw_tree=chain_cw_tree,
            chain_cw_deep=chain_cw_deep, chain_cw_deep_tree=chain_cw_deep_tree,
            all_deck_polys=all_deck_polys, all_deck_tree=all_deck_tree,
            emitted_sw_polys=emitted_sw_polys,
            pending_sw_outer_edges=pending_sw_outer_edges,
            water_excl_polys=water_excl_polys,
            water_excl_tree=water_excl_tree,
        )


def _compute_chain_strip_geom(
    hm: np.ndarray,
    ch: dict,
    eval_props_fn,
    sc_a: dict | None,
    sc_b: dict | None,
    anchor_a: MouthAnchor | None,
    anchor_b: MouthAnchor | None,
    all_poly_inners: list[Polygon] | None = None,
    poly_inner_tree: STRtree | None = None,
    chain_nbrs: list[tuple[int, LineString, float, float, float, bool, bool]] | None = None,
    chain_nbr_tree: STRtree | None = None,
    jr_polys_info: list[tuple[Polygon, float, float, set[tuple[int, int]]]] | None = None,
    jr_poly_tree: STRtree | None = None,
    water_excl_polys: list[Polygon] | None = None,
    water_excl_tree: STRtree | None = None,
    bldg_footprints: list[Polygon] | None = None,
    bldg_fp_tree: STRtree | None = None,
    solved_y: np.ndarray | None = None,
):
    """Compute mitered normals, Voronoi-clamped half-widths, sidewalk widths, and DEM-smoothed gutter/crown elevations for a chain."""
    pts = ch["pts"]
    s_o = ch["s_orig"]
    n_pts = len(pts)
    if n_pts < 2:
        return None
    segs = np.diff(pts, axis=0)
    seg_lens = np.hypot(segs[:, 0], segs[:, 1])
    s_cum = np.concatenate([[0.0], np.cumsum(seg_lens)])
    total_len = float(s_cum[-1])
    if total_len < 0.15:
        return None

    hw_v = np.zeros(n_pts, dtype=np.float64)
    sw_v = np.zeros(n_pts, dtype=np.float64)
    rise_v = np.zeros(n_pts, dtype=np.float64)
    tb_v = np.zeros(n_pts, dtype=np.float64)
    for i in range(n_pts):
        hw_i, sw_i, r_i, tb_i, _ = eval_props_fn(ch["edge_spans"], float(s_o[i]), sc_a, sc_b, ch["raw_len"])
        hw_v[i], sw_v[i], rise_v[i], tb_v[i] = hw_i, sw_i, r_i, tb_i

    seg_t = np.zeros((n_pts - 1, 2), dtype=np.float64)
    seg_nr = np.zeros((n_pts - 1, 2), dtype=np.float64)
    for i in range(n_pts - 1):
        tl = max(1e-9, float(seg_lens[i]))
        tx, tz = float(segs[i, 0]) / tl, float(segs[i, 1]) / tl
        seg_t[i] = [tx, tz]
        seg_nr[i] = [-tz, tx]

    vert_nr = np.zeros((n_pts, 2), dtype=np.float64)
    vert_nr[0] = seg_nr[0]
    vert_nr[-1] = seg_nr[-1]
    for i in range(1, n_pts - 1):
        bis = seg_nr[i - 1] + seg_nr[i]
        blen = float(np.hypot(bis[0], bis[1]))
        if blen < 1e-6:
            vert_nr[i] = seg_nr[i]
            continue
        bis_u = bis / blen
        dot_n = max(0.35, float(np.dot(bis_u, seg_nr[i - 1])))
        mscale = min(1.65, 1.0 / dot_n)
        cand_nr = bis_u * mscale
        max_lat = float(hw_v[i] + (0.04 + sw_v[i] if sw_v[i] > 0.05 else 0.0) + 0.18)
        min_adj = float(min(seg_lens[i - 1], seg_lens[i]))
        p0_l = abs(float(np.dot(cand_nr, seg_t[i - 1]))) * max_lat
        p1_l = abs(float(np.dot(cand_nr, seg_t[i]))) * max_lat
        if max(p0_l, p1_l) > 0.42 * min_adj:
            # Blend normal toward the shorter adjacent segment normal so edge projections stay well inside adjacent span
            n_safe = seg_nr[i - 1] if seg_lens[i - 1] <= seg_lens[i] else seg_nr[i]
            for step_b in range(1, 17):
                al = step_b / 16.0
                c_b = (1.0 - al) * cand_nr + al * n_safe
                cl = float(np.hypot(c_b[0], c_b[1]))
                if cl > 1e-6:
                    c_u = c_b / cl
                    d_adj = max(0.35, min(float(np.dot(c_u, seg_nr[i - 1])), float(np.dot(c_u, seg_nr[i]))))
                    sc_b_v = min(1.65, 1.0 / d_adj)
                    c_s = c_u * min(sc_b_v, mscale)
                    if max(abs(float(np.dot(c_s, seg_t[i - 1]))), abs(float(np.dot(c_s, seg_t[i])))) * max_lat <= 0.42 * min_adj:
                        cand_nr = c_s
                        break
            else:
                cand_nr = n_safe
        vert_nr[i] = cand_nr

    if anchor_a is not None:
        if anchor_a.is_junc_or_rb:
            vert_nr[0] = [anchor_a.nr_x, anchor_a.nr_z]
        else:
            sgn = 1.0 if float(anchor_a.nr_x * seg_nr[0, 0] + anchor_a.nr_z * seg_nr[0, 1]) >= 0.0 else -1.0
            vert_nr[0] = [sgn * anchor_a.nr_x, sgn * anchor_a.nr_z]
        hw_v[0], sw_v[0], rise_v[0] = anchor_a.hw, anchor_a.sw, anchor_a.curb_rise
    if anchor_b is not None:
        if anchor_b.is_junc_or_rb:
            vert_nr[-1] = [-anchor_b.nr_x, -anchor_b.nr_z]
        else:
            sgn = 1.0 if float(anchor_b.nr_x * seg_nr[-1, 0] + anchor_b.nr_z * seg_nr[-1, 1]) >= 0.0 else -1.0
            vert_nr[-1] = [sgn * anchor_b.nr_x, sgn * anchor_b.nr_z]
        hw_v[-1], sw_v[-1], rise_v[-1] = anchor_b.hw, anchor_b.sw, anchor_b.curb_rise

    # Detect overpass & water/canyon bridge spans so decks follow 3D chord heights without sagging or drop skirts
    overpass_mask = np.zeros(n_pts, dtype=bool)
    overpass_z = np.zeros(n_pts, dtype=np.float64)
    ov_items: list[tuple[np.ndarray, np.ndarray]] = []
    for sp in ch["edge_spans"]:
        if sp[2].get("overpass_pts") is not None:
            ov_items.append(sp[2]["overpass_pts"])
        if sp[2].get("bridge_pts") is not None:
            ov_items.append(sp[2]["bridge_pts"])
    is_bridge_chain = any(200 <= int(sp[2]["kun"]) <= 600 for sp in ch["edge_spans"])
    if ov_items:
        ov_pts_all = np.vstack([op[0] for op in ov_items])
        ov_z_all = np.concatenate([op[1] for op in ov_items])
        for i in range(n_pts):
            if (i == 0 and anchor_a is not None and not is_bridge_chain) or (i == n_pts - 1 and anchor_b is not None and not is_bridge_chain):
                continue
            d2 = (ov_pts_all[:, 0] - pts[i, 0]) ** 2 + (ov_pts_all[:, 1] - pts[i, 1]) ** 2
            bi = int(np.argmin(d2))
            if float(d2[bi]) <= 36.0:
                overpass_mask[i] = True
                overpass_z[i] = float(ov_z_all[bi])

    # Voronoi half-width clamping for parallel / merging / diverging carriageways & non-attached junc/rb polys
    hw_l = hw_v.copy()
    hw_r = hw_v.copy()
    sw_l = sw_v.copy()
    sw_r = sw_v.copy()
    self_cid = int(ch["cid"])
    if (chain_nbr_tree is not None and chain_nbrs) or (jr_poly_tree is not None and jr_polys_info):
        for i in range(n_pts):
            if i == 0 and anchor_a is not None and anchor_a.is_junc_or_rb:
                continue
            if i == n_pts - 1 and anchor_b is not None and anchor_b.is_junc_or_rb:
                continue
            px, pz = float(pts[i, 0]), float(pts[i, 1])
            pt = Point(px, pz)
            nv_len = max(1e-9, float(math.hypot(vert_nr[i, 0], vert_nr[i, 1])))
            n_unit_x, n_unit_z = float(vert_nr[i, 0]) / nv_len, float(vert_nr[i, 1]) / nv_len
            if i == 0:
                ti_x, ti_z = float(seg_t[0, 0]), float(seg_t[0, 1])
            elif i == n_pts - 1:
                ti_x, ti_z = float(seg_t[-1, 0]), float(seg_t[-1, 1])
            else:
                ti_x, ti_z = n_unit_z, -n_unit_x
            y_est = _sample_hm_scalar(hm, px, pz) + GUTTER_CLEAR_M + tb_v[i]
            if overpass_mask[i]:
                y_est = max(y_est, float(overpass_z[i]) + GUTTER_CLEAR_M + tb_v[i])

            if chain_nbr_tree is not None and chain_nbrs:
                for ci_n in chain_nbr_tree.query(pt.buffer(float(hw_v[i]) + 6.5)):
                    o_cid, o_ls, o_hw, o_ymin, o_ymax, o_fix_a, o_fix_b = chain_nbrs[int(ci_n)]
                    if o_cid == self_cid:
                        continue
                    if y_est < o_ymin - 3.0 or y_est > o_ymax + 3.0:
                        continue
                    d = float(o_ls.distance(pt))
                    if d >= float(hw_v[i]) + o_hw - 0.02:
                        continue
                    s_o_proj = float(o_ls.project(pt))
                    q_o = o_ls.interpolate(s_o_proj)
                    pa_o = o_ls.interpolate(max(0.0, s_o_proj - 0.5))
                    pb_o = o_ls.interpolate(min(o_ls.length, s_o_proj + 0.5))
                    ox_t, oz_t = float(pb_o.x - pa_o.x), float(pb_o.y - pa_o.y)
                    ol_t = max(1e-9, math.hypot(ox_t, oz_t))
                    to_x, to_z = ox_t / ol_t, oz_t / ol_t
                    if abs(ti_x * to_x + ti_z * to_z) <= 0.25:
                        continue
                    lat_signed = (float(q_o.x) - px) * n_unit_x + (float(q_o.y) - pz) * n_unit_z
                    if abs(lat_signed) < 0.20 * max(d, 1e-6):
                        continue
                    near_fixed_mouth = (o_fix_a and s_o_proj < 0.8) or (o_fix_b and (o_ls.length - s_o_proj) < 0.8)
                    if near_fixed_mouth:
                        limit = max(0.0, (d - o_hw - 0.02) / nv_len)
                    else:
                        limit = max(0.0, (d / nv_len) * (float(hw_v[i]) / (float(hw_v[i]) + o_hw)) - 0.02)
                    if lat_signed < 0.0:
                        if limit < hw_l[i]:
                            hw_l[i] = limit
                    else:
                        if limit < hw_r[i]:
                            hw_r[i] = limit

            if jr_poly_tree is not None and jr_polys_info:
                for ji_n in jr_poly_tree.query(pt.buffer(float(hw_v[i]) + 2.0)):
                    jp_o, ymin_j, ymax_j, sp_keys_j = jr_polys_info[int(ji_n)]
                    if y_est < ymin_j - 3.0 or y_est > ymax_j + 3.0:
                        continue
                    is_own_near_mouth = (
                        ((self_cid, 0) in sp_keys_j and float(s_cum[i]) < 2.0)
                        or ((self_cid, 1) in sp_keys_j and float(total_len - s_cum[i]) < 2.0)
                    )
                    pt_in_jp = jp_o.contains(pt)
                    if is_own_near_mouth and not pt_in_jp:
                        continue
                    if pt_in_jp:
                        for side_arr, sgn in ((hw_l, -1.0), (hw_r, +1.0)):
                            if side_arr[i] <= 0.01:
                                continue
                            ex = px + sgn * n_unit_x * float(side_arr[i]) * nv_len
                            ez = pz + sgn * n_unit_z * float(side_arr[i]) * nv_len
                            if jp_o.contains(Point(ex, ez)):
                                side_arr[i] = 0.0
                    elif jp_o.distance(pt) < max(float(hw_l[i]), float(hw_r[i])) * nv_len + 0.05:
                        for side_arr, sgn in ((hw_l, -1.0), (hw_r, +1.0)):
                            cur_reach = float(side_arr[i]) * nv_len
                            if cur_reach <= 0.01:
                                continue
                            ray = LineString([(px, pz), (px + sgn * n_unit_x * cur_reach, pz + sgn * n_unit_z * cur_reach)])
                            if ray.intersects(jp_o):
                                inter_r = ray.intersection(jp_o)
                                d_hit = float(pt.distance(inter_r))
                                lim_j = max(0.0, d_hit / nv_len - 0.03)
                                if lim_j < side_arr[i]:
                                    side_arr[i] = lim_j

            if hw_l[i] < hw_v[i] - 0.05:
                sw_l[i] = 0.0
            if hw_r[i] < hw_v[i] - 0.05:
                sw_r[i] = 0.0

    if poly_inner_tree is not None and all_poly_inners:
        for i in range(n_pts):
            if float(s_cum[i]) > 12.0 and float(total_len - s_cum[i]) > 12.0:
                continue
            if sw_l[i] <= 0.05 and sw_r[i] <= 0.05:
                continue
            p_base = pts[i]
            n_v = vert_nr[i]
            cands = poly_inner_tree.query(Point(float(p_base[0]), float(p_base[1])).buffer(float(max(hw_l[i], hw_r[i]) + sw_v[i] + 1.0)))
            if len(cands) == 0:
                continue
            for side_arr, hw_side, sgn in ((sw_l, hw_l, -1.0), (sw_r, hw_r, +1.0)):
                if side_arr[i] <= 0.05:
                    continue
                ox = float(p_base[0] + sgn * n_v[0] * (hw_side[i] + 0.04 + side_arr[i]))
                oz = float(p_base[1] + sgn * n_v[1] * (hw_side[i] + 0.04 + side_arr[i]))
                opt = Point(ox, oz)
                if any(all_poly_inners[ci].contains(opt) for ci in cands):
                    lo, hi = 0.0, float(side_arr[i])
                    for _ in range(7):
                        mid = 0.5 * (lo + hi)
                        tx_p = float(p_base[0] + sgn * n_v[0] * (hw_side[i] + 0.04 + mid))
                        tz_p = float(p_base[1] + sgn * n_v[1] * (hw_side[i] + 0.04 + mid))
                        tp = Point(tx_p, tz_p)
                        if any(all_poly_inners[ci].contains(tp) for ci in cands):
                            hi = mid
                        else:
                            lo = mid
                    side_arr[i] = lo if lo > 0.08 else 0.0

    # 4-pass forward-progression foldover guard across ALL stations (including MouthAnchor endpoints)
    for _ in range(4):
        changed_f = False
        for i in range(n_pts - 1):
            sl_i = float(seg_lens[i])
            if sl_i <= 1e-6:
                continue
            tx_i, tz_i = float(seg_t[i, 0]), float(seg_t[i, 1])
            p0_i = float(vert_nr[i, 0]) * tx_i + float(vert_nr[i, 1]) * tz_i
            p1_i = float(vert_nr[i + 1, 0]) * tx_i + float(vert_nr[i + 1, 1]) * tz_i
            lat_l0 = float(hw_l[i] + (0.04 + sw_l[i] if sw_l[i] > 0.05 else 0.0))
            lat_l1 = float(hw_l[i + 1] + (0.04 + sw_l[i + 1] if sw_l[i + 1] > 0.05 else 0.0))
            lat_r0 = float(hw_r[i] + (0.04 + sw_r[i] if sw_r[i] > 0.05 else 0.0))
            lat_r1 = float(hw_r[i + 1] + (0.04 + sw_r[i + 1] if sw_r[i + 1] > 0.05 else 0.0))
            dl_hw = sl_i - p1_i * float(hw_l[i + 1]) + p0_i * float(hw_l[i])
            dr_hw = sl_i + p1_i * float(hw_r[i + 1]) - p0_i * float(hw_r[i])
            dl_lat = sl_i - p1_i * lat_l1 + p0_i * lat_l0
            dr_lat = sl_i + p1_i * lat_r1 - p0_i * lat_r0
            if min(dl_hw, dr_hw, dl_lat, dr_lat) >= 0.08 * sl_i:
                continue
            # Relax interior endpoint(s) toward seg_nr[i] (or skewed anchor normal at i=0/i=-1 if better)
            for k_end, is_start_adj in ((i, True), (i + 1, False)):
                if k_end == 0 or k_end == n_pts - 1:
                    continue
                target_n = seg_nr[i]
                if i == 0 and anchor_a is not None and not anchor_a.is_junc_or_rb and k_end == 1:
                    if abs(float(vert_nr[0, 0] * tx_i + vert_nr[0, 1] * tz_i)) * max(lat_l0, lat_r0) > 0.40 * sl_i:
                        target_n = vert_nr[0]
                elif i == n_pts - 2 and anchor_b is not None and not anchor_b.is_junc_or_rb and k_end == n_pts - 2:
                    if abs(float(vert_nr[-1, 0] * tx_i + vert_nr[-1, 1] * tz_i)) * max(lat_l1, lat_r1) > 0.40 * sl_i:
                        target_n = vert_nr[-1]
                vert_nr[k_end] = 0.4 * vert_nr[k_end] + 0.6 * target_n
                nlen_k = float(np.hypot(vert_nr[k_end, 0], vert_nr[k_end, 1]))
                if nlen_k > 1e-6:
                    # Keep scale <= 1.35 when blending toward safe normal
                    vert_nr[k_end] = vert_nr[k_end] / nlen_k * min(nlen_k, 1.35)
                changed_f = True
        if not changed_f:
            break

    # Final tight-bend cusp guard: if R < hw still folds inner edge, clamp non-mouth inner hw/sw cleanly
    for i in range(n_pts - 1):
        sl_i = float(seg_lens[i])
        if sl_i <= 1e-6:
            continue
        tx_i, tz_i = float(seg_t[i, 0]), float(seg_t[i, 1])
        p0_i = float(vert_nr[i, 0]) * tx_i + float(vert_nr[i, 1]) * tz_i
        p1_i = float(vert_nr[i + 1, 0]) * tx_i + float(vert_nr[i + 1, 1]) * tz_i
        min_req = 0.25 * sl_i
        # Left edge backward lean: p1_i*hw_l[i+1] - p0_i*hw_l[i] > sl_i - min_req
        push_l = p1_i * float(hw_l[i + 1]) - p0_i * float(hw_l[i])
        if push_l > sl_i - min_req:
            allow = max(0.0, sl_i - min_req)
            scale_l = allow / max(1e-9, push_l)
            if not (i == 0 and anchor_a is not None and anchor_a.is_junc_or_rb) and p0_i < 0.0:
                hw_l[i] *= scale_l
                sw_l[i] = 0.0
            if not (i + 1 == n_pts - 1 and anchor_b is not None and anchor_b.is_junc_or_rb) and p1_i > 0.0:
                hw_l[i + 1] *= scale_l
                sw_l[i + 1] = 0.0
        # Right edge backward lean: p0_i*hw_r[i] - p1_i*hw_r[i+1] > sl_i - min_req
        push_r = p0_i * float(hw_r[i]) - p1_i * float(hw_r[i + 1])
        if push_r > sl_i - min_req:
            allow = max(0.0, sl_i - min_req)
            scale_r = allow / max(1e-9, push_r)
            if not (i == 0 and anchor_a is not None and anchor_a.is_junc_or_rb) and p0_i > 0.0:
                hw_r[i] *= scale_r
                sw_r[i] = 0.0
            if not (i + 1 == n_pts - 1 and anchor_b is not None and anchor_b.is_junc_or_rb) and p1_i < 0.0:
                hw_r[i + 1] *= scale_r
                sw_r[i + 1] = 0.0
        # Check outer sidewalk edge progression
        lat_l0 = float(hw_l[i] + (0.04 + sw_l[i] if sw_l[i] > 0.05 else 0.0))
        lat_l1 = float(hw_l[i + 1] + (0.04 + sw_l[i + 1] if sw_l[i + 1] > 0.05 else 0.0))
        if p1_i * lat_l1 - p0_i * lat_l0 > sl_i - min_req:
            if not (i == 0 and anchor_a is not None and anchor_a.is_junc_or_rb) and p0_i < 0.0:
                sw_l[i] = 0.0
            if not (i + 1 == n_pts - 1 and anchor_b is not None and anchor_b.is_junc_or_rb) and p1_i > 0.0:
                sw_l[i + 1] = 0.0
        lat_r0 = float(hw_r[i] + (0.04 + sw_r[i] if sw_r[i] > 0.05 else 0.0))
        lat_r1 = float(hw_r[i + 1] + (0.04 + sw_r[i + 1] if sw_r[i + 1] > 0.05 else 0.0))
        if p0_i * lat_r0 - p1_i * lat_r1 > sl_i - min_req:
            if not (i == 0 and anchor_a is not None and anchor_a.is_junc_or_rb) and p0_i > 0.0:
                sw_r[i] = 0.0
            if not (i + 1 == n_pts - 1 and anchor_b is not None and anchor_b.is_junc_or_rb) and p1_i < 0.0:
                sw_r[i + 1] = 0.0

    # Clip outer sidewalk widths on non-deck bank stations against open stream corridors (water_excl_polys),
    # including is_bridge_chain approach edges and junc/rb mouths. Only true over-water bridge deck spans are exempt.
    if water_excl_tree is not None and water_excl_polys:
        for i in range(n_pts):
            px, pz = float(pts[i, 0]), float(pts[i, 1])
            if overpass_mask[i]:
                pt_c = Point(px, pz)
                if any(water_excl_polys[int(wi)].contains(pt_c) for wi in water_excl_tree.query(pt_c)):
                    continue
            nx_i, nz_i = float(vert_nr[i, 0]), float(vert_nr[i, 1])
            for sw_arr, hw_arr, sgn in ((sw_l, hw_l, -1.0), (sw_r, hw_r, +1.0)):
                if sw_arr[i] <= 0.05:
                    continue
                curb_x = px + sgn * nx_i * (float(hw_arr[i]) + 0.04)
                curb_z = pz + sgn * nz_i * (float(hw_arr[i]) + 0.04)
                out_x = px + sgn * nx_i * (float(hw_arr[i]) + 0.04 + float(sw_arr[i]))
                out_z = pz + sgn * nz_i * (float(hw_arr[i]) + 0.04 + float(sw_arr[i]))
                sw_seg = LineString([(curb_x, curb_z), (out_x, out_z)])
                for wi in water_excl_tree.query(sw_seg):
                    wp = water_excl_polys[int(wi)]
                    if wp.intersects(sw_seg):
                        diff = sw_seg.difference(wp)
                        if diff.is_empty:
                            sw_arr[i] = 0.0
                        else:
                            d_rem = float(Point(curb_x, curb_z).distance(diff.boundary)) if not isinstance(diff, LineString) else float(diff.length)
                            if d_rem < 0.35 or wp.contains(Point(curb_x, curb_z)):
                                sw_arr[i] = 0.0
                            else:
                                sw_arr[i] = min(float(sw_arr[i]), d_rem)
                        if sw_arr[i] <= 0.05:
                            break

    # Clip carriageways & sidewalks cleanly against TLM_GEBAEUDE_FOOTPRINT so asphalt & crosswalks NEVER stab buildings
    if bldg_footprints and bldg_fp_tree is not None:
        _clip_station_widths_to_buildings(pts, vert_nr, hw_l, hw_r, sw_l, sw_r, bldg_footprints, bldg_fp_tree, clearance=0.05)

    # Single-authority smooth roadbed elevation (zero upward-only DEM hump clamping)
    if solved_y is not None and len(solved_y) == n_pts:
        y_smooth = np.asarray(solved_y, dtype=np.float64).copy()
    else:
        y_raw = _sample_hm(hm, pts[:, 0], pts[:, 1]).astype(np.float64)
        if np.any(overpass_mask):
            y_raw = np.where(overpass_mask, np.maximum(y_raw, overpass_z), y_raw)
        y_smooth = y_raw.copy()
        if n_pts >= 3 and total_len > 0.5:
            # Centered longitudinal smoothing (no upward max(dem_c, ...) hump bias)
            for _ in range(16):
                y_prev = y_smooth.copy()
                for i in range(1, n_pts - 1):
                    d_ref = min(4.0, float(s_cum[i]), float(total_len - s_cum[i]))
                    if d_ref > 0.2:
                        yl = float(np.interp(s_cum[i] - d_ref, s_cum, y_prev))
                        yr = float(np.interp(s_cum[i] + d_ref, s_cum, y_prev))
                        y_cand = 0.25 * yl + 0.50 * float(y_prev[i]) + 0.25 * yr
                        y_smooth[i] = max(y_cand, float(overpass_z[i])) if overpass_mask[i] else y_cand

    y_gut = y_smooth + GUTTER_CLEAR_M + tb_v
    # Reconcile MouthAnchor elevations smoothly across up to 16m
    da = (anchor_a.y_gut - float(y_gut[0])) if anchor_a is not None else 0.0
    db = (anchor_b.y_gut - float(y_gut[-1])) if anchor_b is not None else 0.0
    for i in range(n_pts):
        if i == 0 and anchor_a is not None:
            y_gut[0] = anchor_a.y_gut
        elif i == n_pts - 1 and anchor_b is not None:
            y_gut[-1] = anchor_b.y_gut
        else:
            adj = 0.0
            if anchor_a is not None and abs(da) > 1e-6 and float(s_cum[i]) < 16.0:
                adj += da * (1.0 - float(s_cum[i]) / 16.0)
            if anchor_b is not None and abs(db) > 1e-6 and float(total_len - s_cum[i]) < 16.0:
                adj += db * (1.0 - float(total_len - s_cum[i]) / 16.0)
            y_gut[i] += adj
    if np.any(overpass_mask):
        ov_floor = overpass_z + GUTTER_CLEAR_M + tb_v
        ov_interior = overpass_mask.copy()
        if anchor_a is not None:
            ov_interior[0] = False
        if anchor_b is not None:
            ov_interior[-1] = False
        y_gut = np.where(ov_interior, np.maximum(y_gut, ov_floor), y_gut)

    crown_ch = 0.0 if ch.get("road_surf", SURF_ASPHALT) in (SURF_OLD_TOWN_PAVES, SURF_PLAZA_PAVES) else CROWN_M
    y_crn = y_gut + crown_ch
    y_sw = y_gut + rise_v
    if anchor_a is not None:
        y_crn[0], y_sw[0] = anchor_a.y_crn, anchor_a.y_sw
    if anchor_b is not None:
        y_crn[-1], y_sw[-1] = anchor_b.y_crn, anchor_b.y_sw

    return (pts, s_o, s_cum, total_len, segs, seg_lens, seg_nr, vert_nr, hw_l, hw_r, hw_v, sw_l, sw_r, rise_v, tb_v, y_gut, y_crn, y_sw, overpass_mask)


def _emit_variable_miter_strip(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    hm: np.ndarray,
    ch: dict,
    eval_props_fn,
    sc_a: dict | None,
    sc_b: dict | None,
    anchor_a: MouthAnchor | None,
    anchor_b: MouthAnchor | None,
    zigzag_ranges: list[tuple[float, float, float]],
    blue_zone_ranges: list[tuple[float, float, float]],
    all_poly_inners: list[Polygon],
    poly_inner_tree: STRtree | None,
    all_poly_deep: list[Polygon] | None = None,
    poly_deep_tree: STRtree | None = None,
    chain_cw_polys: list[tuple[int, int, float, Polygon, float, float]] | None = None,
    chain_cw_tree: STRtree | None = None,
    chain_cw_deep: list[tuple[Polygon, float, float]] | None = None,
    chain_cw_deep_tree: STRtree | None = None,
    all_deck_polys: list[tuple[Polygon, float, float]] | None = None,
    all_deck_tree: STRtree | None = None,
    precomputed_geom=None,
    emit_collision: bool = True,
    committed_grid: dict | None = None,
    committed_insert_fn=None,
    emitted_sw_polys: list[tuple[Polygon, float, float]] | None = None,
    pending_sw_outer_edges: list[tuple] | None = None,
    water_excl_polys: list[Polygon] | None = None,
    water_excl_tree: STRtree | None = None,
) -> tuple[list[tuple[MouthAnchor, np.ndarray, np.ndarray, np.ndarray]] | None, tuple[tuple[float, float], tuple[float, float]], tuple[tuple[float, float], tuple[float, float]]]:
    """Emit variable-width mitered chain strip welded to MouthAnchors with unified collision deck + curb bevels."""
    def _curb_col_in_water(pa: np.ndarray, pb: np.ndarray, pc: np.ndarray, pd: np.ndarray) -> bool:
        if water_excl_tree is None or not water_excl_polys:
            return False
        chk = (
            (float(pa[0]), float(pa[2])),
            (float(pb[0]), float(pb[2])),
            (float(pc[0]), float(pc[2])),
            (float(pd[0]), float(pd[2])),
            (0.25 * float(pa[0] + pb[0] + pc[0] + pd[0]), 0.25 * float(pa[2] + pb[2] + pc[2] + pd[2])),
            ((float(pa[0] + pb[0] + pc[0])) / 3.0, (float(pa[2] + pb[2] + pc[2])) / 3.0),
            ((float(pa[0] + pc[0] + pd[0])) / 3.0, (float(pa[2] + pc[2] + pd[2])) / 3.0),
        )
        for px_c, pz_c in chk:
            pt_c = Point(px_c, pz_c)
            for wi in water_excl_tree.query(pt_c):
                if water_excl_polys[int(wi)].contains(pt_c):
                    return True
        return False
    self_cid = int(ch["cid"])
    geom = precomputed_geom if precomputed_geom is not None else _compute_chain_strip_geom(
        hm, ch, eval_props_fn, sc_a, sc_b, anchor_a, anchor_b,
        all_poly_inners=all_poly_inners, poly_inner_tree=poly_inner_tree,
    )
    if geom is None:
        return None, ((0.0, 0.0), (0.0, 0.0)), ((0.0, 0.0), (0.0, 0.0))

    pts, s_o, s_cum, total_len, segs, seg_lens, seg_nr, vert_nr, hw_l, hw_r, hw_v, sw_l, sw_r, rise_v, tb_v, y_gut, y_crn, y_sw, overpass_mask = geom
    n_pts = len(pts)
    sw_l = sw_l.copy()
    sw_r = sw_r.copy()
    road_surf = ch["road_surf"]
    cw_a_range = ch["cw_a_range"]
    cw_b_range = ch["cw_b_range"]

    # Clamp sidewalks against adjacent same-level dual carriageways / deck union so sidewalks fit cleanly into medians or vanish
    if chain_cw_tree is not None or all_deck_tree is not None:
        for i in range(n_pts):
            if sw_l[i] <= 0.05 and sw_r[i] <= 0.05:
                continue
            p_base = pts[i]
            n_v = vert_nr[i]
            yi = float(y_sw[i])
            si_mid = float(s_cum[i])
            for side_arr, hw_side, sgn in ((sw_l, hw_l, -1.0), (sw_r, hw_r, +1.0)):
                if side_arr[i] <= 0.05:
                    continue
                ox = float(p_base[0] + sgn * n_v[0] * (hw_side[i] + 0.04 + side_arr[i]))
                oz = float(p_base[1] + sgn * n_v[1] * (hw_side[i] + 0.04 + side_arr[i]))
                hit_cw = chain_cw_tree is not None and _pt_in_other_cw(ox, oz, yi, chain_cw_polys, chain_cw_tree, self_cid, self_s_mid=si_mid)
                hit_du = all_deck_tree is not None and _pt_in_deck_union(ox, oz, yi, all_deck_polys, all_deck_tree, margin=0.02)
                if hit_cw or hit_du:
                    lo, hi = 0.0, float(side_arr[i])
                    for _ in range(7):
                        mid = 0.5 * (lo + hi)
                        tx_p = float(p_base[0] + sgn * n_v[0] * (hw_side[i] + 0.04 + mid))
                        tz_p = float(p_base[1] + sgn * n_v[1] * (hw_side[i] + 0.04 + mid))
                        bc = chain_cw_tree is not None and _pt_in_other_cw(tx_p, tz_p, yi, chain_cw_polys, chain_cw_tree, self_cid, self_s_mid=si_mid)
                        bu = all_deck_tree is not None and _pt_in_deck_union(tx_p, tz_p, yi, all_deck_polys, all_deck_tree, margin=0.02)
                        if bc or bu:
                            hi = mid
                        else:
                            lo = mid
                    side_arr[i] = lo if lo > 0.08 else 0.0

    out_off_l = hw_l + np.where(sw_l > 0.05, 0.04 + sw_l + 0.14, 0.18)
    out_off_r = hw_r + np.where(sw_r > 0.05, 0.04 + sw_r + 0.14, 0.18)
    dem_out_l = _sample_hm(hm, pts[:, 0] - vert_nr[:, 0] * out_off_l, pts[:, 1] - vert_nr[:, 1] * out_off_l)
    dem_out_r = _sample_hm(hm, pts[:, 0] + vert_nr[:, 0] * out_off_r, pts[:, 1] + vert_nr[:, 1] * out_off_r)

    def pt3(base_xz: np.ndarray, nr: np.ndarray, lat: float, y: float) -> np.ndarray:
        return np.array([base_xz[0] + nr[0] * lat, y, base_xz[1] + nr[1] * lat], dtype=np.float64)

    seg_skip_l_curb = [False] * (n_pts - 1)
    seg_skip_l_sw = [False] * (n_pts - 1)
    seg_skip_r_curb = [False] * (n_pts - 1)
    seg_skip_r_sw = [False] * (n_pts - 1)
    seg_clipped = [False] * (n_pts - 1)

    for i in range(n_pts - 1):
        s0, s1 = float(s_cum[i]), float(s_cum[i + 1])
        mid_x = 0.5 * float(pts[i, 0] + pts[i + 1, 0])
        mid_z = 0.5 * float(pts[i, 1] + pts[i + 1, 1])
        tb = _assign_tile(tiles, mid_x, mid_z)
        if tb is None:
            continue

        _, _, _, _, base_feat = eval_props_fn(ch["edge_spans"], 0.5 * float(s_o[i] + s_o[i + 1]), sc_a, sc_b, ch["raw_len"])
        u0 = s0 % 3000.0
        u1 = u0 + (s1 - s0)

        seg_feat = base_feat
        eff_cw_width = 0.5 * (float(hw_l[i]) + float(hw_r[i]) + float(hw_l[i + 1]) + float(hw_r[i + 1]))
        ch_rep_obj_cw = int(ch["edge_spans"][0][2]["obj"])
        ch_old_town_cw = any(sp[2]["old_town"] for sp in ch["edge_spans"])
        can_emit_cw = _should_emit_crosswalk(road_surf, ch_old_town_cw, ch_rep_obj_cw, eff_cw_width)
        if can_emit_cw and cw_a_range is not None and s0 >= cw_a_range[0] - 1e-3 and s1 <= cw_a_range[1] + 1e-3:
            seg_feat = (seg_feat | FEAT_CROSSWALK_A) & ~FEAT_DASHED_CENTERLINE
            u0 = s0 - cw_a_range[0]
            u1 = s1 - cw_a_range[0]
        elif can_emit_cw and cw_b_range is not None and s0 >= cw_b_range[0] - 1e-3 and s1 <= cw_b_range[1] + 1e-3:
            seg_feat = (seg_feat | FEAT_CROSSWALK_B) & ~FEAT_DASHED_CENTERLINE
            u0 = cw_b_range[1] - s0
            u1 = cw_b_range[1] - s1

        seg_feat_l = seg_feat
        seg_feat_r = seg_feat
        s_mid_seg = 0.5 * (s0 + s1)
        is_cw_seg = (seg_feat & (FEAT_CROSSWALK_A | FEAT_CROSSWALK_B)) != 0
        if not is_cw_seg:
            for zs0, zs1, zside in zigzag_ranges:
                if s0 >= zs0 - 0.05 and s1 <= zs1 + 0.05:
                    if zside < 0.0:
                        seg_feat_l = (seg_feat_l | FEAT_BUS_ZIGZAG) & ~(FEAT_CONTINUOUS_EDGE_LINE | FEAT_BLUE_ZONE)
                    else:
                        seg_feat_r = (seg_feat_r | FEAT_BUS_ZIGZAG) & ~(FEAT_CONTINUOUS_EDGE_LINE | FEAT_BLUE_ZONE)
        if not is_cw_seg:
            for bs0, bs1, bside in blue_zone_ranges:
                if bs0 <= s_mid_seg <= bs1:
                    if bside < 0.0 and (seg_feat_l & FEAT_BUS_ZIGZAG) == 0:
                        seg_feat_l = (seg_feat_l | FEAT_BLUE_ZONE) & ~FEAT_CONTINUOUS_EDGE_LINE
                    elif bside > 0.0 and (seg_feat_r & FEAT_BUS_ZIGZAG) == 0:
                        seg_feat_r = (seg_feat_r | FEAT_BLUE_ZONE) & ~FEAT_CONTINUOUS_EDGE_LINE

        p0, p1 = pts[i], pts[i + 1]
        nr0, nr1 = vert_nr[i], vert_nr[i + 1]
        wl0, wl1 = float(hw_l[i]), float(hw_l[i + 1])
        wr0, wr1 = float(hw_r[i]), float(hw_r[i + 1])
        w0_nom, w1_nom = float(hw_v[i]), float(hw_v[i + 1])
        hw_dm = max(1, min(255, int(round(0.5 * (w0_nom + w1_nom) * 10.0))))
        hw_dm_l = max(1, min(255, int(round(0.5 * (wl0 + wl1) * 10.0))))
        hw_dm_r = max(1, min(255, int(round(0.5 * (wr0 + wr1) * 10.0))))

        c0 = pt3(p0, nr0, 0.0, float(y_crn[i]))
        c1 = pt3(p1, nr1, 0.0, float(y_crn[i + 1]))
        gl0 = pt3(p0, nr0, -wl0, float(y_gut[i]))
        gl1 = pt3(p1, nr1, -wl1, float(y_gut[i + 1]))
        gr0 = pt3(p0, nr0, +wr0, float(y_gut[i]))
        gr1 = pt3(p1, nr1, +wr1, float(y_gut[i + 1]))

        if poly_deep_tree is not None and all_poly_deep and ((seg_feat_l | seg_feat_r) & (FEAT_DASHED_CENTERLINE | FEAT_CONTINUOUS_EDGE_LINE)) != 0:
            dcands = poly_deep_tree.query(Point(mid_x, mid_z).buffer(max(wl0, wl1, wr0, wr1) + 1.0))
            if len(dcands) > 0:
                chk_pts = (
                    Point(mid_x, mid_z),
                    Point(float((gl0[0] + gl1[0] + c1[0]) / 3.0), float((gl0[2] + gl1[2] + c1[2]) / 3.0)),
                    Point(float((gl0[0] + c1[0] + c0[0]) / 3.0), float((gl0[2] + c1[2] + c0[2]) / 3.0)),
                    Point(float((c0[0] + gr0[0] + gr1[0]) / 3.0), float((c0[2] + gr0[2] + gr1[2]) / 3.0)),
                    Point(float((c0[0] + gr1[0] + c1[0]) / 3.0), float((c0[2] + gr1[2] + c1[2]) / 3.0)),
                )
                if any(all_poly_deep[int(pdi)].contains(cp) for pdi in dcands for cp in chk_pts):
                    seg_feat_l &= ~(FEAT_DASHED_CENTERLINE | FEAT_CONTINUOUS_EDGE_LINE)
                    seg_feat_r &= ~(FEAT_DASHED_CENTERLINE | FEAT_CONTINUOUS_EDGE_LINE)

        blocker_union = None
        left_edge_blocked = False
        right_edge_blocked = False
        if committed_grid is not None:
            q_seg = Polygon([
                (float(gl0[0]), float(gl0[2])),
                (float(gl1[0]), float(gl1[2])),
                (float(gr1[0]), float(gr1[2])),
                (float(gr0[0]), float(gr0[2])),
            ])
            if not q_seg.is_valid:
                q_seg = q_seg.buffer(0)
            if not q_seg.is_empty and q_seg.area > 0.01:
                ym_min_s = min(float(y_gut[i]), float(y_gut[i + 1]))
                ym_max_s = max(float(y_gut[i]), float(y_gut[i + 1])) + 0.08
                qb = q_seg.bounds
                gx0_q, gz0_q = int(math.floor(qb[0] / 16.0)), int(math.floor(qb[1] / 16.0))
                gx1_q, gz1_q = int(math.floor(qb[2] / 16.0)), int(math.floor(qb[3] / 16.0))
                seen_ids: set[int] = set()
                blockers: list[Polygon] = []
                for gx_q in range(gx0_q, gx1_q + 1):
                    for gz_q in range(gz0_q, gz1_q + 1):
                        for iid, poly_o, ymin_o, ymax_o, owner_cid, seg_idx_o in committed_grid.get((gx_q, gz_q), ()):
                            if iid in seen_ids:
                                continue
                            seen_ids.add(iid)
                            if owner_cid == self_cid and abs(seg_idx_o - i) <= 1:
                                continue
                            if ym_max_s < ymin_o - 3.0 or ym_min_s > ymax_o + 3.0:
                                continue
                            if q_seg.intersects(poly_o) and q_seg.intersection(poly_o).area > 0.02:
                                blockers.append(poly_o)
                if blockers:
                    blocker_union = blockers[0] if len(blockers) == 1 else unary_union(blockers)

        bu_pad = None
        if blocker_union is not None:
            seg_clipped[i] = True
            l_em = _clip_emit_quad_half(tb, gl0, c0, c1, gl1, u0, u1, -0.5 * (wl0 + wl1), 0.0, road_surf, seg_feat_l, hw_dm_l, 205, 248, blocker_union, emit_collision)
            r_em = _clip_emit_quad_half(tb, c0, gr0, gr1, c1, u0, u1, 0.0, +0.5 * (wr0 + wr1), road_surf, seg_feat_r, hw_dm_r, 248, 205, blocker_union, emit_collision)
            bu_pad = blocker_union
            if committed_insert_fn is not None:
                ym_min_s = min(float(y_gut[i]), float(y_gut[i + 1]))
                ym_max_s = max(float(y_gut[i]), float(y_gut[i + 1])) + 0.08
                for g_em in l_em + r_em:
                    committed_insert_fn(g_em, ym_min_s, ym_max_s, self_cid, i)
        else:
            _emit_quad_up(tb, gl0, c0, c1, gl1, u0, u1, -0.5 * (wl0 + wl1), 0.0, road_surf, seg_feat_l, hw_dm_l, ao_a=205, ao_b=248, add_collision=False)
            _emit_quad_up(tb, c0, gr0, gr1, c1, u0, u1, 0.0, +0.5 * (wr0 + wr1), road_surf, seg_feat_r, hw_dm_r, ao_a=248, ao_b=205, add_collision=False)
            if committed_insert_fn is not None:
                ym_min_s = min(float(y_gut[i]), float(y_gut[i + 1]))
                ym_max_s = max(float(y_gut[i]), float(y_gut[i + 1])) + 0.08
                q_ins = Polygon([
                    (float(gl0[0]), float(gl0[2])),
                    (float(gl1[0]), float(gl1[2])),
                    (float(gr1[0]), float(gr1[2])),
                    (float(gr0[0]), float(gr0[2])),
                ])
                if not q_ins.is_valid:
                    q_ins = q_ins.buffer(0)
                committed_insert_fn(q_ins, ym_min_s, ym_max_s, self_cid, i)

        in_inner_cands = (
            poly_inner_tree.query(Point(mid_x, mid_z).buffer(max(wl0, wl1, wr0, wr1) + 5.0))
            if (poly_inner_tree is not None and all_poly_inners and (sw_l[i] > 0.05 or sw_l[i + 1] > 0.05 or sw_r[i] > 0.05 or sw_r[i + 1] > 0.05))
            else ()
        )

        # Left & Right sidewalk / curb / skirt (independent sides & surviving sub-spans outside bu_pad)
        s_seg_mid = 0.5 * (s0 + s1)
        yg_seg0, yg_seg1 = float(y_gut[i]), float(y_gut[i + 1])
        ys_seg0, ys_seg1 = float(y_sw[i]), float(y_sw[i + 1])
        side_configs = (
            (False, -1.0, gl0, gl1, wl0, wl1, float(sw_l[i]), float(sw_l[i + 1]), hw_dm_l, dem_out_l, seg_skip_l_curb, seg_skip_l_sw),
            (True,  +1.0, gr0, gr1, wr0, wr1, float(sw_r[i]), float(sw_r[i + 1]), hw_dm_r, dem_out_r, seg_skip_r_curb, seg_skip_r_sw),
        )
        for is_right, sgn, g_e0, g_e1, w_e0, w_e1, sw_e0, sw_e1, hw_dm_s, dem_out_arr, skip_c_arr, skip_s_arr in side_configs:
            edge_line_2d = LineString([(float(g_e0[0]), float(g_e0[2])), (float(g_e1[0]), float(g_e1[2]))])
            edge_blockers = [bu_pad] if bu_pad is not None else []
            ym_edge = 0.5 * (yg_seg0 + yg_seg1)
            for ci in in_inner_cands:
                ip_c = all_poly_inners[int(ci)]
                if ip_c.intersects(edge_line_2d) and ip_c.intersection(edge_line_2d).length > 0.05:
                    edge_blockers.append(ip_c)
            if chain_cw_tree is not None and chain_cw_polys:
                for ci in chain_cw_tree.query(edge_line_2d):
                    cid_o, _, s_mid_o, poly_o, ymin_o, ymax_o = chain_cw_polys[int(ci)]
                    if ym_edge < ymin_o - 1.8 or ym_edge > ymax_o + 1.8:
                        continue
                    if cid_o == self_cid and abs(s_seg_mid - s_mid_o) <= 5.0:
                        continue
                    if poly_o.intersects(edge_line_2d) and poly_o.intersection(edge_line_2d).length > 0.05:
                        edge_blockers.append(poly_o)
            if all_deck_tree is not None and all_deck_polys:
                for ci in all_deck_tree.query(edge_line_2d):
                    poly_d, ymin_d, ymax_d = all_deck_polys[int(ci)]
                    if ym_edge < ymin_d - 1.8 or ym_edge > ymax_d + 1.8:
                        continue
                    poly_in = poly_d.buffer(-0.03)
                    if not poly_in.is_empty and poly_in.intersects(edge_line_2d) and poly_in.intersection(edge_line_2d).length > 0.05:
                        edge_blockers.append(poly_in)
            edge_bu = edge_blockers[0] if len(edge_blockers) == 1 else (unary_union(edge_blockers) if edge_blockers else None)
            edge_spans = _surviving_edge_subspans(
                (float(g_e0[0]), float(g_e0[2])),
                (float(g_e1[0]), float(g_e1[2])),
                edge_bu,
                min_len=0.15,
            )
            if edge_bu is not None:
                skip_c_arr[i] = True
                skip_s_arr[i] = True
            if not edge_spans:
                skip_c_arr[i] = True
                skip_s_arr[i] = True
                continue

            has_sw = (sw_e0 > 0.05 or sw_e1 > 0.05)
            if has_sw:
                cw_e0, cw_e1 = w_e0 + 0.04, w_e1 + 0.04
                sw_off0, sw_off1 = cw_e0 + sw_e0, cw_e1 + sw_e1
                c_top0 = pt3(p0, nr0, sgn * cw_e0, ys_seg0)
                c_top1 = pt3(p1, nr1, sgn * cw_e1, ys_seg1)
                s_out0 = pt3(p0, nr0, sgn * sw_off0, ys_seg0)
                s_out1 = pt3(p1, nr1, sgn * sw_off1, ys_seg1)
            else:
                skip_c_arr[i] = True
                skip_s_arr[i] = True

            for t0, t1 in edge_spans:
                if t0 == 0.0 and t1 == 1.0:
                    sg0, sg1 = g_e0, g_e1
                    su0, su1 = u0, u1
                    sw0_s, sw1_s = w_e0, w_e1
                    ssw0, ssw1 = sw_e0, sw_e1
                    syg0, syg1 = yg_seg0, yg_seg1
                    sys0, sys1 = ys_seg0, ys_seg1
                    snr0, snr1 = nr0, nr1
                    if has_sw:
                        sc0, sc1 = c_top0, c_top1
                        so0, so1 = s_out0, s_out1
                        scw0, scw1 = cw_e0, cw_e1
                        soff0, soff1 = sw_off0, sw_off1
                else:
                    sg0 = g_e0 + (g_e1 - g_e0) * t0
                    sg1 = g_e0 + (g_e1 - g_e0) * t1
                    su0 = u0 + (u1 - u0) * t0
                    su1 = u0 + (u1 - u0) * t1
                    sw0_s = w_e0 + (w_e1 - w_e0) * t0
                    sw1_s = w_e0 + (w_e1 - w_e0) * t1
                    ssw0 = sw_e0 + (sw_e1 - sw_e0) * t0
                    ssw1 = sw_e0 + (sw_e1 - sw_e0) * t1
                    syg0 = yg_seg0 + (yg_seg1 - yg_seg0) * t0
                    syg1 = yg_seg0 + (yg_seg1 - yg_seg0) * t1
                    sys0 = ys_seg0 + (ys_seg1 - ys_seg0) * t0
                    sys1 = ys_seg0 + (ys_seg1 - ys_seg0) * t1
                    snr0_u = nr0 + (nr1 - nr0) * t0
                    snr1_u = nr0 + (nr1 - nr0) * t1
                    snr0 = snr0_u / max(1e-9, float(np.hypot(snr0_u[0], snr0_u[1])))
                    snr1 = snr1_u / max(1e-9, float(np.hypot(snr1_u[0], snr1_u[1])))
                    if has_sw:
                        sc0 = c_top0 + (c_top1 - c_top0) * t0
                        sc1 = c_top0 + (c_top1 - c_top0) * t1
                        so0 = s_out0 + (s_out1 - s_out0) * t0
                        so1 = s_out0 + (s_out1 - s_out0) * t1
                        scw0, scw1 = sw0_s + 0.04, sw1_s + 0.04
                        soff0, soff1 = scw0 + ssw0, scw1 + ssw1

                tb_s = tb
                snr_m = snr0 + snr1
                snr_ml = max(1e-9, float(np.hypot(snr_m[0], snr_m[1])))
                snr_m_x, snr_m_z = float(snr_m[0] / snr_ml), float(snr_m[1] / snr_ml)

                if has_sw and (ssw0 > 0.05 or ssw1 > 0.05):
                    sc0, sc1, curb_in_dir = _ensure_curb_outward(sg0, sg1, sc0, sc1, sgn * snr_m_x, sgn * snr_m_z, is_right=is_right)
                    skip_curb = False
                    skip_sw = False
                    c_pts = (
                        ((sg0[0] + sg1[0] + sc1[0]) / 3.0, (sg0[1] + sg1[1] + sc1[1]) / 3.0, (sg0[2] + sg1[2] + sc1[2]) / 3.0),
                        ((sg0[0] + sc1[0] + sc0[0]) / 3.0, (sg0[1] + sc1[1] + sc0[1]) / 3.0, (sg0[2] + sc1[2] + sc0[2]) / 3.0),
                        (0.5 * (sg0[0] + sc0[0]), 0.5 * (sg0[1] + sc0[1]), 0.5 * (sg0[2] + sc0[2])),
                        (0.5 * (sg1[0] + sc1[0]), 0.5 * (sg1[1] + sc1[1]), 0.5 * (sg1[2] + sc1[2])),
                        (0.5 * (sc0[0] + sc1[0]), 0.5 * (sc0[1] + sc1[1]), 0.5 * (sc0[2] + sc1[2])),
                    )
                    s_pts = (
                        ((so0[0] + sc0[0] + sc1[0]) / 3.0, (so0[1] + sc0[1] + sc1[1]) / 3.0, (so0[2] + sc0[2] + sc1[2]) / 3.0),
                        ((so0[0] + sc1[0] + so1[0]) / 3.0, (so0[1] + sc1[1] + so1[1]) / 3.0, (so0[2] + sc1[2] + so1[2]) / 3.0),
                        (so0[0], so0[1], so0[2]),
                        (so1[0], so1[1], so1[2]),
                        (0.5 * (so0[0] + so1[0]), 0.5 * (so0[1] + so1[1]), 0.5 * (so0[2] + so1[2])),
                    )
                    if len(in_inner_cands) > 0:
                        cop0_c = (sg0[0] + sgn * snr0[0] * CURB_TOTAL_W_M, sys0, sg0[2] + sgn * snr0[1] * CURB_TOTAL_W_M)
                        cop1_c = (sg1[0] + sgn * snr1[0] * CURB_TOTAL_W_M, sys1, sg1[2] + sgn * snr1[1] * CURB_TOTAL_W_M)
                        cop_m_c = (0.5 * (cop0_c[0] + cop1_c[0]), 0.5 * (sys0 + sys1), 0.5 * (cop0_c[2] + cop1_c[2]))
                        if any(all_poly_inners[int(ci)].distance(Point(float(px), float(pz))) < 0.01 for ci in in_inner_cands for px, _, pz in (*c_pts, cop0_c, cop1_c, cop_m_c)):
                            skip_curb = True
                        if any(all_poly_inners[int(ci)].distance(Point(float(px), float(pz))) < 0.01 for ci in in_inner_cands for px, _, pz in s_pts):
                            skip_sw = True
                    if chain_cw_tree is not None or chain_cw_deep_tree is not None:
                        if not skip_curb and any(_pt_in_other_cw(float(px), float(pz), float(py), chain_cw_polys, chain_cw_tree, self_cid, chain_cw_deep, chain_cw_deep_tree, self_s_mid=s_seg_mid) for px, py, pz in c_pts):
                            skip_curb = True
                        if not skip_sw and any(_pt_in_other_cw(float(px), float(pz), float(py), chain_cw_polys, chain_cw_tree, self_cid, chain_cw_deep, chain_cw_deep_tree, self_s_mid=s_seg_mid) for px, py, pz in s_pts):
                            skip_sw = True
                    if all_deck_tree is not None:
                        if not skip_curb and any(_pt_in_deck_union(float(px), float(pz), float(py), all_deck_polys, all_deck_tree, margin=0.02) for px, py, pz in c_pts):
                            skip_curb = True

                    if not skip_curb:
                        sr0_c = max(0.0, sys0 - syg0)
                        sr1_c = max(0.0, sys1 - syg1)
                        out_n0_c = np.array([sgn * float(snr0[0]), sgn * float(snr0[1])], dtype=np.float64)
                        out_n1_c = np.array([sgn * float(snr1[0]), sgn * float(snr1[1])], dtype=np.float64)
                        v_gut_c = sgn * (0.5 * (sw0_s + sw1_s))
                        sc0, sc1 = _emit_granite_curb_profile(
                            tb_s, sg0, sg1, out_n0_c, out_n1_c, sr0_c, sr1_c,
                            su0, su1, v_gut_c, hw_dm_s, is_right=is_right, add_collision=False,
                        )
                        scw0, scw1 = sw0_s + CURB_TOTAL_W_M, sw1_s + CURB_TOTAL_W_M
                        if soff0 < scw0:
                            so0 = sc0.copy()
                            soff0 = scw0
                        if soff1 < scw1:
                            so1 = sc1.copy()
                            soff1 = scw1
                        if soff0 <= scw0 + 0.03 and soff1 <= scw1 + 0.03:
                            skip_sw = True

                    sw_bu = None
                    if not skip_sw:
                        q_sw_s = Polygon([(float(so0[0]), float(so0[2])), (float(sc0[0]), float(sc0[2])), (float(sc1[0]), float(sc1[2])), (float(so1[0]), float(so1[2]))])
                        if not q_sw_s.is_valid:
                            q_sw_s = q_sw_s.buffer(0)
                        if all_deck_tree is not None:
                            sw_bu = _query_deck_blockers(q_sw_s, 0.5 * (sys0 + sys1), all_deck_polys, all_deck_tree)
                        if sw_bu is not None:
                            if is_right:
                                sw_em = _clip_emit_quad_half(tb_s, sc0, so0, so1, sc1, su0, su1, +0.5 * (scw0 + scw1), +0.5 * (soff0 + soff1), SURF_SIDEWALK_GRANITE, 0, hw_dm_s, 242, 225, sw_bu, emit_collision)
                            else:
                                sw_em = _clip_emit_quad_half(tb_s, so0, sc0, sc1, so1, su0, su1, -0.5 * (soff0 + soff1), -0.5 * (scw0 + scw1), SURF_SIDEWALK_GRANITE, 0, hw_dm_s, 225, 242, sw_bu, emit_collision)
                            if emitted_sw_polys is not None:
                                ymin_sws, ymax_sws = min(sys0, sys1), max(sys0, sys1)
                                for gp_sw in sw_em:
                                    emitted_sw_polys.append((gp_sw, ymin_sws, ymax_sws))
                        else:
                            if is_right:
                                _emit_quad_up(tb_s, sc0, so0, so1, sc1, su0, su1, +0.5 * (scw0 + scw1), +0.5 * (soff0 + soff1), SURF_SIDEWALK_GRANITE, 0, hw_dm_s, ao_a=242, ao_b=225, add_collision=False)
                            else:
                                _emit_quad_up(tb_s, so0, sc0, sc1, so1, su0, su1, -0.5 * (soff0 + soff1), -0.5 * (scw0 + scw1), SURF_SIDEWALK_GRANITE, 0, hw_dm_s, ao_a=225, ao_b=242, add_collision=False)
                            if emitted_sw_polys is not None and not q_sw_s.is_empty and q_sw_s.area > 0.01:
                                emitted_sw_polys.append((q_sw_s, min(sys0, sys1), max(sys0, sys1)))

                        # Outer skirt / urban infill apron along surviving sidewalk outer edge
                        sk_pad = (
                            _query_deck_blockers(q_sw_s, 0.5 * (sys0 + sys1), all_deck_polys, all_deck_tree, dy_tol=0.45)
                            if sw_bu is not None
                            else None
                        )
                        v_sk_top = sgn * (0.5 * (soff0 + soff1))
                        v_sk_bot = sgn * (0.5 * (soff0 + soff1) + 0.30)
                        ch_rep_obj = ch["edge_spans"][0][2]["obj"]
                        ch_old_town = any(sp[2]["old_town"] for sp in ch["edge_spans"])
                        apron_elig = ch_old_town or (ch_rep_obj in (8, 20, 9, 12))
                        for skt0, skt1 in _surviving_edge_subspans((float(so0[0]), float(so0[2])), (float(so1[0]), float(so1[2])), sk_pad, min_len=0.15):
                            sso0 = so0 + (so1 - so0) * skt0
                            sso1 = so0 + (so1 - so0) * skt1
                            sk_nr0_u = snr0 + (snr1 - snr0) * skt0
                            sk_nr1_u = snr0 + (snr1 - snr0) * skt1
                            sk_u0 = su0 + (su1 - su0) * skt0
                            sk_u1 = su0 + (su1 - su0) * skt1
                            ssc0 = sc0 + (sc1 - sc0) * skt0
                            ssc1 = sc0 + (sc1 - sc0) * skt1
                            ref0_sw = ssc0 if is_right else ssc1
                            ref1_sw = ssc1 if is_right else ssc0
                            if pending_sw_outer_edges is not None:
                                pending_sw_outer_edges.append((
                                    tb_s, sso0, sso1, is_right,
                                    sgn * float(sk_nr0_u[0] + sk_nr1_u[0]), sgn * float(sk_nr0_u[1] + sk_nr1_u[1]),
                                    sk_u0, sk_u1, v_sk_top, hw_dm_s, ch_old_town,
                                    bool(overpass_mask[i]), bool(overpass_mask[i + 1]),
                                    (float(ref0_sw[0]), float(ref0_sw[2])),
                                    (float(ref1_sw[0]), float(ref1_sw[2])),
                                    apron_elig,
                                ))
                            else:
                                _emit_outer_skirt_seg(
                                    tb_s, hm, sso0, sso1, is_right,
                                    sgn * float(sk_nr0_u[0] + sk_nr1_u[0]), sgn * float(sk_nr0_u[1] + sk_nr1_u[1]),
                                    0.30, sk_u0, sk_u1, v_sk_top, v_sk_bot, SURF_SIDEWALK_GRANITE, hw_dm_s,
                                    ao_top=230, ao_bot=215, overpass0=bool(overpass_mask[i]), overpass1=bool(overpass_mask[i + 1]),
                                    ref_pt=(float(ref0_sw[0]), float(ref0_sw[2])),
                                    ref_pt2=(float(ref1_sw[0]), float(ref1_sw[2])),
                                )

                    if edge_bu is None and sw_bu is None:
                        skip_c_arr[i] = skip_curb
                        skip_s_arr[i] = skip_sw
                    else:
                        skip_c_arr[i] = True
                        skip_s_arr[i] = True
                        if emit_collision:
                            if sw_bu is not None:
                                pass
                            elif not skip_curb or not skip_sw:
                                rmp0_off = min(0.42, 0.04 + ssw0 * 0.55)
                                rmp1_off = min(0.42, 0.04 + ssw1 * 0.55)
                                rmp0 = np.array([sg0[0] + sgn * snr0[0] * rmp0_off, sys0, sg0[2] + sgn * snr0[1] * rmp0_off], dtype=np.float64)
                                rmp1 = np.array([sg1[0] + sgn * snr1[0] * rmp1_off, sys1, sg1[2] + sgn * snr1[1] * rmp1_off], dtype=np.float64)
                                emit_curb_col = (
                                    (not skip_curb)
                                    and (ssw0 > 0.05 and ssw1 > 0.05)
                                    and (bool(overpass_mask[i]) or bool(overpass_mask[i + 1]) or not _curb_col_in_water(sg0, rmp0, rmp1, sg1))
                                )
                                if emit_curb_col and not skip_sw:
                                    if is_right:
                                        tb_s.add_col_quad_up(sg0, rmp0, rmp1, sg1)
                                        tb_s.add_col_quad_up(rmp0, so0, so1, rmp1)
                                    else:
                                        tb_s.add_col_quad_up(rmp0, sg0, sg1, rmp1)
                                        tb_s.add_col_quad_up(so0, rmp0, rmp1, so1)
                                elif emit_curb_col:
                                    if is_right:
                                        tb_s.add_col_quad_up(sg0, rmp0, rmp1, sg1)
                                    else:
                                        tb_s.add_col_quad_up(rmp0, sg0, sg1, rmp1)
                                elif not skip_sw:
                                    if is_right:
                                        tb_s.add_col_quad_up(sc0, so0, so1, sc1)
                                    else:
                                        tb_s.add_col_quad_up(so0, sc0, sc1, so1)
                else:
                    is_bridge_seg = any(200 <= int(sp[2]["kun"]) <= 600 for sp in ch["edge_spans"]) and bool(overpass_mask[i] or overpass_mask[i + 1])
                    if is_bridge_seg:
                        # Skip parapet on Voronoi-clamped shared medians or wherever outward parapet touches another deck/junction
                        par_in0 = np.array([sg0[0] + sgn * snr0[0] * 0.04, syg0 + 0.24, sg0[2] + sgn * snr0[1] * 0.04], dtype=np.float64)
                        par_in1 = np.array([sg1[0] + sgn * snr1[0] * 0.04, syg1 + 0.24, sg1[2] + sgn * snr1[1] * 0.04], dtype=np.float64)
                        par_out0 = np.array([sg0[0] + sgn * snr0[0] * 0.18, syg0 + 0.24, sg0[2] + sgn * snr0[1] * 0.18], dtype=np.float64)
                        par_out1 = np.array([sg1[0] + sgn * snr1[0] * 0.18, syg1 + 0.24, sg1[2] + sgn * snr1[1] * 0.18], dtype=np.float64)
                        par_clr0 = np.array([sg0[0] + sgn * snr0[0] * 0.34, syg0 + 0.24, sg0[2] + sgn * snr0[1] * 0.34], dtype=np.float64)
                        par_clr1 = np.array([sg1[0] + sgn * snr1[0] * 0.34, syg1 + 0.24, sg1[2] + sgn * snr1[1] * 0.34], dtype=np.float64)
                        par_chk = (
                            par_in0, par_in1, par_out0, par_out1,
                            0.5 * (par_out0 + par_out1),
                            0.5 * (par_in0 + par_out1),
                            par_clr0, par_clr1, 0.5 * (par_clr0 + par_clr1),
                        )
                        is_median_clamped = (
                            (w_e0 < float(hw_v[i]) - 0.05)
                            or (w_e1 < float(hw_v[i + 1]) - 0.05)
                            or (edge_bu is not None)
                        )
                        par_blocked = is_median_clamped
                        if not par_blocked and len(in_inner_cands) > 0:
                            par_blocked = any(
                                all_poly_inners[int(ci)].distance(Point(float(px), float(pz))) < 0.05
                                for ci in in_inner_cands for px, _, pz in par_chk
                            )
                        if not par_blocked and (chain_cw_tree is not None or chain_cw_deep_tree is not None):
                            par_blocked = any(
                                _pt_in_other_cw(float(px), float(pz), float(py), chain_cw_polys, chain_cw_tree, self_cid, chain_cw_deep, chain_cw_deep_tree, self_s_mid=s_seg_mid)
                                for px, py, pz in par_chk
                            )
                        if not par_blocked and all_deck_tree is not None:
                            par_out_only = (par_out0, par_out1, 0.5 * (par_out0 + par_out1), par_clr0, par_clr1, 0.5 * (par_clr0 + par_clr1))
                            par_blocked = any(
                                _pt_in_deck_union(float(px), float(pz), float(py), all_deck_polys, all_deck_tree, margin=0.02)
                                for px, py, pz in par_out_only
                            )
                    else:
                        par_blocked = True

                    if is_bridge_seg and not par_blocked:
                        # Low collision-free granite bridge parapet curbs (visual only, StaticOccupancy deck stays open)
                        par_in_dir = np.array([-sgn * snr_m_x, 0.25, -sgn * snr_m_z], dtype=np.float64)
                        if is_right:
                            _emit_quad_oriented(tb_s, sg0, par_in0, par_in1, sg1, par_in_dir, su0, su1, sgn * sw0_s, sgn * (sw0_s + 0.04), SURF_GRANITE_CURB, 0, hw_dm_s, ao0=210, ao1=235, add_collision=False)
                            _emit_quad_up(tb_s, par_in0, par_out0, par_out1, par_in1, su0, su1, sgn * (sw0_s + 0.04), sgn * (sw0_s + 0.18), SURF_GRANITE_CURB, 0, hw_dm_s, ao_a=238, ao_b=225, add_collision=False)
                        else:
                            _emit_quad_oriented(tb_s, par_in0, sg0, sg1, par_in1, par_in_dir, su0, su1, sgn * (sw0_s + 0.04), sgn * sw0_s, SURF_GRANITE_CURB, 0, hw_dm_s, ao0=235, ao1=210, add_collision=False)
                            _emit_quad_up(tb_s, par_out0, par_in0, par_in1, par_out1, su0, su1, sgn * (sw0_s + 0.18), sgn * (sw0_s + 0.04), SURF_GRANITE_CURB, 0, hw_dm_s, ao_a=225, ao_b=238, add_collision=False)
                        v_sk_top = sgn * (0.5 * (sw0_s + sw1_s) + 0.18)
                        v_sk_bot = sgn * (0.5 * (sw0_s + sw1_s) + 0.34)
                        sp0_sk = p0 + (p1 - p0) * t0
                        sp1_sk = p0 + (p1 - p0) * t1
                        ref0_rd = sp0_sk if is_right else sp1_sk
                        ref1_rd = sp1_sk if is_right else sp0_sk
                        _emit_outer_skirt_seg(
                            tb_s, hm, par_out0, par_out1, is_right,
                            sgn * snr_m_x, sgn * snr_m_z,
                            0.18, su0, su1, v_sk_top, v_sk_bot, SURF_GRANITE_CURB, hw_dm_s,
                            ao_top=222, ao_bot=200, overpass0=True, overpass1=True,
                            ref_pt=(float(ref0_rd[0]), float(ref0_rd[1])),
                            ref_pt2=(float(ref1_rd[0]), float(ref1_rd[1])),
                        )
                    else:
                        v_sk_top = sgn * (0.5 * (sw0_s + sw1_s))
                        v_sk_bot = sgn * (0.5 * (sw0_s + sw1_s) + 0.32)
                        sp0_sk = p0 + (p1 - p0) * t0
                        sp1_sk = p0 + (p1 - p0) * t1
                        ref0_rd = sp0_sk if is_right else sp1_sk
                        ref1_rd = sp1_sk if is_right else sp0_sk
                        _emit_outer_skirt_seg(
                            tb_s, hm, sg0, sg1, is_right,
                            sgn * snr_m_x, sgn * snr_m_z,
                            0.32, su0, su1, v_sk_top, v_sk_bot, road_surf, hw_dm_s,
                            ao_top=218, ao_bot=205, overpass0=bool(overpass_mask[i]), overpass1=bool(overpass_mask[i + 1]),
                            ref_pt=(float(ref0_rd[0]), float(ref0_rd[1])),
                            ref_pt2=(float(ref1_rd[0]), float(ref1_rd[1])),
                        )

    # Emit unified collision deck + curb bevel over exact chord-deviation subsampled stations (vertical <=0.06m, XY <=0.12m)
    if emit_collision:
        seg_tiles = [
            (
                max(0, min(TILE_GRID - 1, int(math.floor((0.5 * float(pts[si, 0] + pts[si + 1, 0]) + HALF_EXTENT_M) / TILE_SIZE_M)))),
                max(0, min(TILE_GRID - 1, int(math.floor((0.5 * float(pts[si, 1] + pts[si + 1, 1]) + HALF_EXTENT_M) / TILE_SIZE_M)))),
            )
            for si in range(n_pts - 1)
        ]
        out_l_pts = pts - vert_nr * (hw_l + np.where(sw_l > 0.05, 0.04 + sw_l, 0.0))[:, None]
        out_r_pts = pts + vert_nr * (hw_r + np.where(sw_r > 0.05, 0.04 + sw_r, 0.0))[:, None]
        col_idxs = [0]
        last_k = 0
        for k in range(1, n_pts - 1):
            must_split = (
                float(s_cum[k + 1] - s_cum[last_k]) >= 8.5
                or seg_clipped[k]
                or seg_clipped[last_k]
                or seg_tiles[k] != seg_tiles[last_k]
                or seg_skip_l_curb[k] != seg_skip_l_curb[last_k]
                or seg_skip_l_sw[k] != seg_skip_l_sw[last_k]
                or seg_skip_r_curb[k] != seg_skip_r_curb[last_k]
                or seg_skip_r_sw[k] != seg_skip_r_sw[last_k]
                or (sw_l[k] > 0.05) != (sw_l[last_k] > 0.05)
                or (sw_l[k + 1] > 0.05) != (sw_l[last_k] > 0.05)
                or (sw_r[k] > 0.05) != (sw_r[last_k] > 0.05)
                or (sw_r[k + 1] > 0.05) != (sw_r[last_k] > 0.05)
            )
            if not must_split:
                ds_span = max(1e-6, float(s_cum[k + 1] - s_cum[last_k]))
                ax_c, az_c = float(pts[last_k, 0]), float(pts[last_k, 1])
                bx_c, bz_c = float(pts[k + 1, 0]), float(pts[k + 1, 1])
                ax_l, az_l = float(out_l_pts[last_k, 0]), float(out_l_pts[last_k, 1])
                bx_l, bz_l = float(out_l_pts[k + 1, 0]), float(out_l_pts[k + 1, 1])
                ax_r, az_r = float(out_r_pts[last_k, 0]), float(out_r_pts[last_k, 1])
                bx_r, bz_r = float(out_r_pts[k + 1, 0]), float(out_r_pts[k + 1, 1])
                for m in range(last_k + 1, k + 1):
                    t_m = float(s_cum[m] - s_cum[last_k]) / ds_span
                    yg_lin = float(y_gut[last_k]) + t_m * float(y_gut[k + 1] - y_gut[last_k])
                    ys_lin = float(y_sw[last_k]) + t_m * float(y_sw[k + 1] - y_sw[last_k])
                    if abs(float(y_gut[m]) - yg_lin) > 0.06 or abs(float(y_sw[m]) - ys_lin) > 0.06:
                        must_split = True
                        break
                    hwl_lin = float(hw_l[last_k]) + t_m * float(hw_l[k + 1] - hw_l[last_k])
                    hwr_lin = float(hw_r[last_k]) + t_m * float(hw_r[k + 1] - hw_r[last_k])
                    swl_lin = float(sw_l[last_k]) + t_m * float(sw_l[k + 1] - sw_l[last_k])
                    swr_lin = float(sw_r[last_k]) + t_m * float(sw_r[k + 1] - sw_r[last_k])
                    if (
                        abs(float(hw_l[m]) - hwl_lin) > 0.05
                        or abs(float(hw_r[m]) - hwr_lin) > 0.05
                        or abs(float(sw_l[m]) - swl_lin) > 0.05
                        or abs(float(sw_r[m]) - swr_lin) > 0.05
                    ):
                        must_split = True
                        break
                    if (
                        _dist_pt_to_seg_2d(float(pts[m, 0]), float(pts[m, 1]), ax_c, az_c, bx_c, bz_c) > 0.12
                        or _dist_pt_to_seg_2d(float(out_l_pts[m, 0]), float(out_l_pts[m, 1]), ax_l, az_l, bx_l, bz_l) > 0.12
                        or _dist_pt_to_seg_2d(float(out_r_pts[m, 0]), float(out_r_pts[m, 1]), ax_r, az_r, bx_r, bz_r) > 0.12
                    ):
                        must_split = True
                        break
            if must_split:
                col_idxs.append(k)
                last_k = k
        col_idxs.append(n_pts - 1)

        for ci in range(len(col_idxs) - 1):
            i0, i1 = col_idxs[ci], col_idxs[ci + 1]
            tb_c = tiles.get(seg_tiles[i0])
            if tb_c is None:
                continue
            p0, p1 = pts[i0], pts[i1]
            nr0, nr1 = vert_nr[i0], vert_nr[i1]
            wl0, wl1 = float(hw_l[i0]), float(hw_l[i1])
            wr0, wr1 = float(hw_r[i0]), float(hw_r[i1])
            gl0 = pt3(p0, nr0, -wl0, float(y_gut[i0]))
            gl1 = pt3(p1, nr1, -wl1, float(y_gut[i1]))
            gr0 = pt3(p0, nr0, +wr0, float(y_gut[i0]))
            gr1 = pt3(p1, nr1, +wr1, float(y_gut[i1]))
            if not (i1 == i0 + 1 and seg_clipped[i0]):
                tb_c.add_col_quad_up(gl0, gr0, gr1, gl1)
            swl0, swl1 = float(sw_l[i0]), float(sw_l[i1])
            skip_l_c = all(seg_skip_l_curb[k] for k in range(i0, i1))
            skip_l_s = all(seg_skip_l_sw[k] for k in range(i0, i1))
            if (not skip_l_c or not skip_l_s) and (swl0 > 0.05 or swl1 > 0.05):
                cwl0, cwl1 = wl0 + 0.04, wl1 + 0.04
                rmp0 = min(wl0 + 0.42, cwl0 + swl0 * 0.55)
                rmp1 = min(wl1 + 0.42, cwl1 + swl1 * 0.55)
                cl_r0 = pt3(p0, nr0, -rmp0, float(y_sw[i0]))
                cl_r1 = pt3(p1, nr1, -rmp1, float(y_sw[i1]))
                seg_has_ov = any(bool(overpass_mask[k]) for k in range(i0, i1 + 1))
                emit_l_c = (
                    (not skip_l_c)
                    and (swl0 > 0.05 and swl1 > 0.05)
                    and (seg_has_ov or not _curb_col_in_water(cl_r0, gl0, gl1, cl_r1))
                )
                if emit_l_c and not skip_l_s:
                    tb_c.add_col_quad_up(cl_r0, gl0, gl1, cl_r1)
                    sl_out0 = pt3(p0, nr0, -max(cwl0 + swl0, wl0 + CURB_TOTAL_W_M), float(y_sw[i0]))
                    sl_out1 = pt3(p1, nr1, -max(cwl1 + swl1, wl1 + CURB_TOTAL_W_M), float(y_sw[i1]))
                    tb_c.add_col_quad_up(sl_out0, cl_r0, cl_r1, sl_out1)
                elif emit_l_c:
                    tb_c.add_col_quad_up(cl_r0, gl0, gl1, cl_r1)
                elif not skip_l_s:
                    cl_top0 = pt3(p0, nr0, -cwl0, float(y_sw[i0]))
                    cl_top1 = pt3(p1, nr1, -cwl1, float(y_sw[i1]))
                    sl_out0 = pt3(p0, nr0, -max(cwl0 + swl0, wl0 + CURB_TOTAL_W_M if not skip_l_c else cwl0), float(y_sw[i0]))
                    sl_out1 = pt3(p1, nr1, -max(cwl1 + swl1, wl1 + CURB_TOTAL_W_M if not skip_l_c else cwl1), float(y_sw[i1]))
                    tb_c.add_col_quad_up(sl_out0, cl_top0, cl_top1, sl_out1)
            swr0, swr1 = float(sw_r[i0]), float(sw_r[i1])
            skip_r_c = all(seg_skip_r_curb[k] for k in range(i0, i1))
            skip_r_s = all(seg_skip_r_sw[k] for k in range(i0, i1))
            if (not skip_r_c or not skip_r_s) and (swr0 > 0.05 or swr1 > 0.05):
                cwr0, cwr1 = wr0 + 0.04, wr1 + 0.04
                rmp0 = min(wr0 + 0.42, cwr0 + swr0 * 0.55)
                rmp1 = min(wr1 + 0.42, cwr1 + swr1 * 0.55)
                cr_r0 = pt3(p0, nr0, +rmp0, float(y_sw[i0]))
                cr_r1 = pt3(p1, nr1, +rmp1, float(y_sw[i1]))
                seg_has_ov = any(bool(overpass_mask[k]) for k in range(i0, i1 + 1))
                emit_r_c = (
                    (not skip_r_c)
                    and (swr0 > 0.05 and swr1 > 0.05)
                    and (seg_has_ov or not _curb_col_in_water(gr0, cr_r0, cr_r1, gr1))
                )
                if emit_r_c and not skip_r_s:
                    tb_c.add_col_quad_up(gr0, cr_r0, cr_r1, gr1)
                    sr_out0 = pt3(p0, nr0, +max(cwr0 + swr0, wr0 + CURB_TOTAL_W_M), float(y_sw[i0]))
                    sr_out1 = pt3(p1, nr1, +max(cwr1 + swr1, wr1 + CURB_TOTAL_W_M), float(y_sw[i1]))
                    tb_c.add_col_quad_up(cr_r0, sr_out0, sr_out1, cr_r1)
                elif emit_r_c:
                    tb_c.add_col_quad_up(gr0, cr_r0, cr_r1, gr1)
                elif not skip_r_s:
                    cr_top0 = pt3(p0, nr0, +cwr0, float(y_sw[i0]))
                    cr_top1 = pt3(p1, nr1, +cwr1, float(y_sw[i1]))
                    sr_out0 = pt3(p0, nr0, +max(cwr0 + swr0, wr0 + CURB_TOTAL_W_M if not skip_r_c else cwr0), float(y_sw[i0]))
                    sr_out1 = pt3(p1, nr1, +max(cwr1 + swr1, wr1 + CURB_TOTAL_W_M if not skip_r_c else cwr1), float(y_sw[i1]))
                    tb_c.add_col_quad_up(cr_top0, sr_out0, sr_out1, cr_top1)

    mouth_res: list[tuple[MouthAnchor, np.ndarray, np.ndarray, np.ndarray]] = []
    if anchor_a is not None and anchor_a.is_junc_or_rb:
        w0 = float(hw_v[0])
        gl_a = pt3(pts[0], vert_nr[0], -w0, float(y_gut[0]))
        c_a = pt3(pts[0], vert_nr[0], 0.0, float(y_crn[0]))
        gr_a = pt3(pts[0], vert_nr[0], +w0, float(y_gut[0]))
        mouth_res.append((anchor_a, gl_a, c_a, gr_a))
    if anchor_b is not None and anchor_b.is_junc_or_rb:
        w1 = float(hw_v[-1])
        # Note: at end_i==1, anchor_b.nr is -vert_nr[-1], so anchor.m_l matches +w1*vert_nr[-1] and anchor.m_r matches -w1*vert_nr[-1]
        gl_b = pt3(pts[-1], vert_nr[-1], +w1, float(y_gut[-1]))
        c_b = pt3(pts[-1], vert_nr[-1], 0.0, float(y_crn[-1]))
        gr_b = pt3(pts[-1], vert_nr[-1], -w1, float(y_gut[-1]))
        mouth_res.append((anchor_b, gl_b, c_b, gr_b))
    end_elevs = ((float(y_gut[0]), float(y_crn[0])), (float(y_gut[-1]), float(y_crn[-1])))
    end_sws = ((float(sw_l[0]), float(sw_r[0])), (float(sw_l[-1]), float(sw_r[-1])))
    return mouth_res, end_elevs, end_sws


def _emit_urban_sidewalk_aprons_and_skirts(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    hm: np.ndarray | None,
    pending_sw_outer_edges: list[tuple],
    all_deck_polys: list[tuple[Polygon, float, float]],
    committed_grid: dict,
    emitted_sw_polys: list[tuple[Polygon, float, float]],
    bldg_footprints: list[Polygon] | None = None,
    rail_lines: list[np.ndarray] | None = None,
    water_excl_polys: list[Polygon] | None = None,
    water_excl_tree: STRtree | None = None,
    emit_collision: bool = True,
) -> tuple[int, list[tuple[int, int, np.ndarray, np.ndarray, np.ndarray]]]:
    """
    Emit flush urban sidewalk-to-building infill aprons (Old Town / dense urban blocks where a
    building plinth lies within <= 10.5m and |dy| <= 2.2m), and softened flared outer bevel skirts
    on open sidewalks not backed by an infill apron.
    Every apron polygon's vertex heights come strictly from one continuous deterministic function
    of (vx, vz) evaluated before emission, with polygon-level < 45 deg slope validation (0 tears).
    """
    apron_audit_tris: list[tuple[int, int, np.ndarray, np.ndarray, np.ndarray]] = []
    if not pending_sw_outer_edges:
        return 0, apron_audit_tris

    arena_box = shp_box(-HALF_EXTENT_M + 0.5, -HALF_EXTENT_M + 0.5, HALF_EXTENT_M - 0.5, HALF_EXTENT_M - 0.5)
    bldg_fp_tree = STRtree(bldg_footprints) if bldg_footprints else None
    bldg_core_cache: dict[int, Polygon | None] = {}

    excl_polys: list[Polygon] = []
    excl_bufs: list[float] = []
    if bldg_footprints:
        for p_d, _, _ in all_deck_polys:
            if not p_d.is_empty and p_d.area > 0.01:
                excl_polys.append(p_d)
                excl_bufs.append(0.08)
        seen_cids: set[int] = set()
        for bucket in committed_grid.values():
            for iid, poly_o, _, _, _, _ in bucket:
                if iid in seen_cids:
                    continue
                seen_cids.add(iid)
                if not poly_o.is_empty and poly_o.area > 0.01:
                    excl_polys.append(poly_o)
                    excl_bufs.append(0.08)
        for p_sw, _, _ in emitted_sw_polys:
            if not p_sw.is_empty and p_sw.area > 0.01:
                excl_polys.append(p_sw)
                excl_bufs.append(0.010)
        if rail_lines:
            for rpts in rail_lines:
                if len(rpts) >= 2:
                    excl_polys.append(LineString(rpts).buffer(2.8, quad_segs=2))
                    excl_bufs.append(0.0)
    if water_excl_polys:
        for wp_ex in water_excl_polys:
            if not wp_ex.is_empty and wp_ex.area > 0.01:
                excl_polys.append(wp_ex)
                excl_bufs.append(0.35)
    excl_tree = STRtree(excl_polys) if excl_polys else None

    apron_grid: dict[tuple[int, int], list[tuple[int, Polygon]]] = defaultdict(list)
    apron_next_id = 0
    total_apron_tris = 0

    # Build a SINGLE global spatial index of ALL non-skirt sidewalk edges across the entire city
    # (chains, intersection fillets, roundabouts, cul-de-sacs) so eval_global_apron_y(vx, vz) is
    # 100% globally continuous and independent of which apron polygon owns a vertex.
    sw_edge_grid: dict[tuple[int, int], list[tuple[float, float, float, float, float, float, float, float, float]]] = defaultdict(list)
    sw_edge_seen: set[tuple[int, int, int, int]] = set()
    SW_CELL = 4.0

    def _register_sw_edge(a: np.ndarray, b: np.ndarray) -> None:
        x0, y0, z0 = float(a[0]), float(a[1]), float(a[2])
        x1, y1, z1 = float(b[0]), float(b[1]), float(b[2])
        dx = x1 - x0
        dz = z1 - z0
        l2 = dx * dx + dz * dz
        if l2 < 1e-4:
            return
        k0 = (int(round(x0 * 200.0)), int(round(z0 * 200.0)))
        k1 = (int(round(x1 * 200.0)), int(round(z1 * 200.0)))
        ek = (k0[0], k0[1], k1[0], k1[1]) if k0 <= k1 else (k1[0], k1[1], k0[0], k0[1])
        if ek in sw_edge_seen:
            return
        sw_edge_seen.add(ek)
        rec = (x0, z0, y0, x1, z1, y1, dx, dz, 1.0 / l2)
        gx0 = int(math.floor(min(x0, x1) / SW_CELL))
        gx1 = int(math.floor(max(x0, x1) / SW_CELL))
        gz0 = int(math.floor(min(z0, z1) / SW_CELL))
        gz1 = int(math.floor(max(z0, z1) / SW_CELL))
        for gx in range(gx0, gx1 + 1):
            for gz in range(gz0, gz1 + 1):
                sw_edge_grid[(gx, gz)].append(rec)

    if bldg_footprints and hm is not None:
        for tb_sw in tiles.values():
            for tri_sw, s_sw, f_sw in zip(tb_sw.r_tris, tb_sw.r_surf, tb_sw.r_feat):
                if s_sw == SURF_SIDEWALK_GRANITE and (f_sw & FEAT_OUTER_SKIRT) == 0:
                    _register_sw_edge(tri_sw[0], tri_sw[1])
                    _register_sw_edge(tri_sw[1], tri_sw[2])
                    _register_sw_edge(tri_sw[2], tri_sw[0])
        for row_e in pending_sw_outer_edges:
            if not row_e[11] and not row_e[12]:  # not overpass
                _register_sw_edge(row_e[1], row_e[2])

    global_apron_y_cache: dict[tuple[int, int], tuple[float, int, bool]] = {}
    emitted_apron_v_grid: dict[tuple[int, int], list[tuple[float, float, float]]] = defaultdict(list)

    def _eval_global_apron_y(vx_f: float, vz_f: float) -> tuple[float, int, bool]:
        key = (int(round(vx_f * 1e4)), int(round(vz_f * 1e4)))
        cached = global_apron_y_cache.get(key)
        if cached is not None:
            return cached

        y_dem = _sample_hm_scalar(hm, vx_f, vz_f) + 0.06
        R_INF = 4.0
        R_INF_SQ = R_INF * R_INF
        R_BLEND = 2.6
        EPS_SQ = 0.0025  # (5cm)^2 smooth Shepard regularization

        gx = int(math.floor(vx_f / SW_CELL))
        gz = int(math.floor(vz_f / SW_CELL))
        w_sum = 0.0
        wy_sum = 0.0
        d_min = 1e9
        y_at_dmin = y_dem
        near_min_y = 1e9
        near_max_y = -1e9
        seen_ids: set[int] = set()

        for dgx in (-1, 0, 1):
            for dgz in (-1, 0, 1):
                bucket = sw_edge_grid.get((gx + dgx, gz + dgz))
                if not bucket:
                    continue
                for rec in bucket:
                    rid = id(rec)
                    if rid in seen_ids:
                        continue
                    seen_ids.add(rid)
                    x0, z0, y0, x1, z1, y1, dx, dz, inv_l2 = rec
                    t = ((vx_f - x0) * dx + (vz_f - z0) * dz) * inv_l2
                    if t < 0.0:
                        t = 0.0
                    elif t > 1.0:
                        t = 1.0
                    cx = x0 + dx * t
                    cz = z0 + dz * t
                    ddx = vx_f - cx
                    ddz = vz_f - cz
                    d2 = ddx * ddx + ddz * ddz
                    if d2 >= R_INF_SQ:
                        continue
                    yk = y0 + (y1 - y0) * t
                    # Skip multi-level overpass sidewalk edges (> 4.5m above/below ground DEM)
                    if abs(yk - y_dem) > 4.5:
                        continue
                    dk = math.sqrt(d2)
                    if dk < d_min:
                        d_min = dk
                        y_at_dmin = yk
                    if dk <= 0.55:
                        if yk < near_min_y:
                            near_min_y = yk
                        if yk > near_max_y:
                            near_max_y = yk
                    c = 1.0 - dk / R_INF
                    wk = (c * c) / (d2 + EPS_SQ)
                    w_sum += wk
                    wy_sum += wk * yk

        if w_sum > 0.0:
            # Interpolate strictly from adjacent curb-top / sidewalk heights so urban sidewalks bridge
            # flush wall-to-wall to building plinths without pulling down into raw DEM trenches.
            # Gently clamp within +/-0.25m of building plinth DEM only away from the curb edge.
            y_sw_blend = wy_sum / w_sum
            if d_min <= 0.25:
                y_v = y_sw_blend
            else:
                y_v = max(y_dem - 0.25, min(y_dem + 0.25, y_sw_blend)) if abs(y_sw_blend - y_dem) <= 0.65 else y_sw_blend
            ao_v = 232
        else:
            y_v = y_dem
            ao_v = 228

        res = (y_v, ao_v, True)
        global_apron_y_cache[key] = res
        return res

    for (
        tb_s, ss0, ss1, is_right, approx_out_x, approx_out_z,
        u0, u1, v_top, hw_dm_s, is_old_town, ov0, ov1, ref_pt, ref_pt2, eligible,
    ) in pending_sw_outer_edges:
        dx_s = float(ss1[0] - ss0[0])
        dz_s = float(ss1[2] - ss0[2])
        seg_len = math.hypot(dx_s, dz_s)
        if seg_len < 0.08:
            continue

        apron_backed = False
        if eligible and not ov0 and not ov1 and bldg_fp_tree is not None and hm is not None:
            tx_s, tz_s = dx_s / seg_len, dz_s / seg_len
            _, _, nx, nz = _seg_outward_normal(ss0, ss1, approx_out_x, approx_out_z, ref_pt=ref_pt, ref_pt2=ref_pt2)
            p0_2d = (float(ss0[0]), float(ss0[2]))
            p1_2d = (float(ss1[0]), float(ss1[2]))
            seg_line = LineString([p0_2d, p1_2d])
            f0_2d = (p0_2d[0] - tx_s * 0.35 + nx * 10.5, p0_2d[1] - tz_s * 0.35 + nz * 10.5)
            f1_2d = (p1_2d[0] + tx_s * 0.35 + nx * 10.5, p1_2d[1] + tz_s * 0.35 + nz * 10.5)
            corridor = Polygon([p0_2d, p1_2d, f1_2d, f0_2d])
            if not corridor.is_valid:
                corridor = corridor.buffer(0)

            y_sw0, y_sw1 = float(ss0[1]), float(ss1[1])
            y_sw_mid = 0.5 * (y_sw0 + y_sw1)
            compat_fps: list[Polygon] = []
            min_hit_d = 10.5
            max_hit_d = 0.0

            if not corridor.is_empty and corridor.area > 0.05:
                for b_idx in bldg_fp_tree.query(corridor):
                    bfp = bldg_footprints[int(b_idx)]
                    if not bfp.intersects(corridor):
                        continue
                    p_seg, p_bld = nearest_points(seg_line, bfp)
                    d_bld = float(p_seg.distance(p_bld))
                    if d_bld > 10.5:
                        continue
                    out_proj = (float(p_bld.x) - float(p_seg.x)) * nx + (float(p_bld.y) - float(p_seg.y)) * nz
                    if out_proj < -0.25:
                        continue
                    dem_bld = _sample_hm_scalar(hm, float(p_bld.x), float(p_bld.y))
                    dy_b = abs(dem_bld - y_sw_mid)
                    pinched_sunken = (y_sw_mid > dem_bld) and (d_bld <= 6.5) and (dy_b <= 4.2)
                    if not pinched_sunken and (dy_b > 2.2 or (dy_b / max(1.0, d_bld)) > 0.45):
                        continue
                    compat_fps.append(bfp)
                    min_hit_d = min(min_hit_d, d_bld)
                    max_hit_d = max(max_hit_d, d_bld)

            if compat_fps:
                compat_union = compat_fps[0] if len(compat_fps) == 1 else unary_union(compat_fps)
                ray_hits: list[float] = []
                for rt in (0.0, 0.5, 1.0):
                    rx0 = p0_2d[0] + dx_s * rt
                    rz0 = p0_2d[1] + dz_s * rt
                    ray = LineString([(rx0, rz0), (rx0 + nx * 10.8, rz0 + nz * 10.8)])
                    ih = ray.intersection(compat_union)
                    if not ih.is_empty:
                        ray_hits.append(float(Point(rx0, rz0).distance(ih)))
                reach = min(10.8, max(0.85, (max(ray_hits) if ray_hits else min_hit_d) + 0.55))

                q0_out = (p0_2d[0] - tx_s * 0.25 + nx * reach, p0_2d[1] - tz_s * 0.25 + nz * reach)
                q1_out = (p1_2d[0] + tx_s * 0.25 + nx * reach, p1_2d[1] + tz_s * 0.25 + nz * reach)
                cand = Polygon([p0_2d, p1_2d, q1_out, q0_out])
                if not cand.is_valid:
                    cand = cand.buffer(0)
                cand = cand.intersection(arena_box)

                if not cand.is_empty and cand.area > 0.12:
                    sub_list: list[Polygon] = []
                    for b_idx_raw in bldg_fp_tree.query(cand):
                        b_idx = int(b_idx_raw)
                        if b_idx not in bldg_core_cache:
                            c_fp = bldg_footprints[b_idx].buffer(-0.35, quad_segs=1, join_style="mitre", mitre_limit=2.0)
                            bldg_core_cache[b_idx] = c_fp if (not c_fp.is_empty and c_fp.area > 0.25) else None
                        core = bldg_core_cache[b_idx]
                        if core is not None and core.intersects(cand):
                            sub_list.append(core)
                    if excl_tree is not None:
                        cand_q = cand.buffer(0.10, quad_segs=1, join_style="mitre", mitre_limit=2.0)
                        for e_idx_raw in excl_tree.query(cand_q):
                            e_idx = int(e_idx_raw)
                            ep = excl_polys[e_idx]
                            if not ep.intersects(cand_q):
                                continue
                            eb = excl_bufs[e_idx]
                            ep_b = ep.buffer(eb, quad_segs=1, join_style="mitre", mitre_limit=2.0) if eb > 0.0 else ep
                            if ep_b.intersects(cand):
                                sub_list.append(ep_b)
                    cb = cand.bounds
                    gx0, gz0 = int(math.floor(cb[0] / 16.0)), int(math.floor(cb[1] / 16.0))
                    gx1, gz1 = int(math.floor(cb[2] / 16.0)), int(math.floor(cb[3] / 16.0))
                    seen_aid: set[int] = set()
                    for gx in range(gx0, gx1 + 1):
                        for gz in range(gz0, gz1 + 1):
                            for aid, ap in apron_grid.get((gx, gz), ()):
                                if aid in seen_aid:
                                    continue
                                seen_aid.add(aid)
                                if ap.intersects(cand):
                                    sub_list.append(ap.buffer(0.010, quad_segs=1, join_style="mitre", mitre_limit=2.0))

                    rem = cand.difference(unary_union(sub_list)) if sub_list else cand
                    if not rem.is_empty and rem.area > 0.10:
                        apron_surf = SURF_OLD_TOWN_PAVES if is_old_town else SURF_PLAZA_PAVES
                        parts = list(rem.geoms) if hasattr(rem, "geoms") else [rem]
                        for g in parts:
                            if not isinstance(g, Polygon) or g.area <= 0.10:
                                continue
                            if g.distance(seg_line) > 0.25:
                                continue
                            g = orient(g, sign=1.0)
                            cdt = shapely.constrained_delaunay_triangles(g)
                            if cdt.is_empty:
                                continue
                            t_parts = list(cdt.geoms) if hasattr(cdt, "geoms") else [cdt]

                            # Validate ALL triangles of polygon g using the single global continuous height field
                            # before emitting any: reject entire polygon if any vertex conflicts, any triangle is
                            # steeper than ~40.5 deg (ny < 0.76), or any vertex disagrees > 0.045m within 6cm XZ
                            # of an already-emitted apron vertex.
                            poly_tris: list[tuple[TileStreetBuilder, np.ndarray, np.ndarray, np.ndarray, list[float], list[float], list[int]]] = []
                            poly_reject = False
                            for tg in t_parts:
                                if not isinstance(tg, Polygon) or tg.area <= 0.02:
                                    continue
                                rc = list(tg.exterior.coords)
                                if len(rc) < 4:
                                    continue
                                xs_t = [float(rc[0][0]), float(rc[1][0]), float(rc[2][0])]
                                zs_t = [float(rc[0][1]), float(rc[1][1]), float(rc[2][1])]
                                max_e = max(
                                    math.hypot(xs_t[1] - xs_t[0], zs_t[1] - zs_t[0]),
                                    math.hypot(xs_t[2] - xs_t[1], zs_t[2] - zs_t[1]),
                                    math.hypot(xs_t[0] - xs_t[2], zs_t[0] - zs_t[2]),
                                )
                                if max_e > 1e-6 and (2.0 * tg.area / max_e) < 0.04:
                                    continue
                                ys_t = []
                                aos_t = []
                                for vk in range(3):
                                    yv_k, aov_k, ok_k = _eval_global_apron_y(xs_t[vk], zs_t[vk])
                                    if not ok_k:
                                        poly_reject = True
                                        break
                                    # Check continuity against any already-emitted apron vertex within 6cm XZ
                                    vgx, vgz = int(math.floor(xs_t[vk] / 0.06)), int(math.floor(zs_t[vk] / 0.06))
                                    for dgx_a in (-1, 0, 1):
                                        for dgz_a in (-1, 0, 1):
                                            for ox_a, oy_a, oz_a in emitted_apron_v_grid.get((vgx + dgx_a, vgz + dgz_a), ()):
                                                if (xs_t[vk] - ox_a) * (xs_t[vk] - ox_a) + (zs_t[vk] - oz_a) * (zs_t[vk] - oz_a) <= 0.06 * 0.06:
                                                    if 0.045 < abs(yv_k - oy_a) < 3.0:
                                                        poly_reject = True
                                                        break
                                            if poly_reject:
                                                break
                                        if poly_reject:
                                            break
                                    if poly_reject:
                                        break
                                    ys_t.append(yv_k)
                                    aos_t.append(aov_k)
                                if poly_reject:
                                    break

                                p0 = np.array([xs_t[0], ys_t[0], zs_t[0]], dtype=np.float64)
                                p1 = np.array([xs_t[1], ys_t[1], zs_t[1]], dtype=np.float64)
                                p2 = np.array([xs_t[2], ys_t[2], zs_t[2]], dtype=np.float64)
                                cr = np.cross(p1 - p0, p2 - p0)
                                clen = float(np.linalg.norm(cr))
                                if clen <= 1e-8:
                                    continue
                                if abs(float(cr[1])) / clen < 0.73:
                                    poly_reject = True
                                    break

                                cx_t = (xs_t[0] + xs_t[1] + xs_t[2]) / 3.0
                                cz_t = (zs_t[0] + zs_t[1] + zs_t[2]) / 3.0
                                tb_a = _assign_tile(tiles, cx_t, cz_t)
                                if tb_a is None:
                                    continue
                                poly_tris.append((tb_a, p0, p1, p2, xs_t, zs_t, aos_t))

                            if poly_reject or not poly_tris:
                                continue

                            for tb_a, p0, p1, p2, xs_t, zs_t, aos_t in poly_tris:
                                _emit_tri_up(
                                    tb_a, p0, p1, p2,
                                    xs_t[0] % 500.0, xs_t[1] % 500.0, xs_t[2] % 500.0,
                                    zs_t[0] % 500.0, zs_t[1] % 500.0, zs_t[2] % 500.0,
                                    apron_surf, 0, 40, (aos_t[0], aos_t[1], aos_t[2]),
                                    add_collision=False,
                                )
                                if emit_collision:
                                    tb_a.add_col_tri_up(p0, p1, p2)
                                apron_audit_tris.append((tb_a.tx, tb_a.tz, p0, p1, p2))
                                for vp_e in (p0, p1, p2):
                                    vgx = int(math.floor(float(vp_e[0]) / 0.06))
                                    vgz = int(math.floor(float(vp_e[2]) / 0.06))
                                    emitted_apron_v_grid[(vgx, vgz)].append((float(vp_e[0]), float(vp_e[1]), float(vp_e[2])))
                                total_apron_tris += 1

                            apron_backed = True
                            gb = g.bounds
                            agx0, agz0 = int(math.floor(gb[0] / 16.0)), int(math.floor(gb[1] / 16.0))
                            agx1, agz1 = int(math.floor(gb[2] / 16.0)), int(math.floor(gb[3] / 16.0))
                            rec_a = (apron_next_id, g)
                            apron_next_id += 1
                            for agx in range(agx0, agx1 + 1):
                                for agz in range(agz0, agz1 + 1):
                                    apron_grid[(agx, agz)].append(rec_a)

        if not apron_backed and not (eligible and bldg_fp_tree is not None and len(bldg_fp_tree.query(LineString([(float(ss0[0]), float(ss0[2])), (float(ss1[0]), float(ss1[2]))]).buffer(1.5))) > 0):
            v_bot = v_top + (0.30 if v_top >= 0.0 else -0.30)
            _emit_outer_skirt_seg(
                tb_s, hm, ss0, ss1, is_right,
                approx_out_x, approx_out_z,
                0.30, u0, u1, v_top, v_bot, SURF_SIDEWALK_GRANITE, hw_dm_s,
                ao_top=230, ao_bot=215, overpass0=ov0, overpass1=ov1,
                ref_pt=ref_pt, ref_pt2=ref_pt2,
                water_excl_polys=water_excl_polys, water_excl_tree=water_excl_tree,
            )

    return total_apron_tris, apron_audit_tris


def _verify_rstr_invariants(
    rstr_path: Path,
    audit_ctx: dict,
    dropped_phantoms: int,
    out_dir: Path | None = None,
) -> dict:
    """Audit baked streets_sion.rstr against all Cut 13e-3 geometric & budget invariants."""
    raw = rstr_path.read_bytes()
    magic, ver, grid, pop_cnt, total_rv, total_ri, total_ct, _ = struct.unpack_from("<4sIIIIIII", raw, 0)
    assert magic == b"RSTR" and ver == 1 and grid == TILE_GRID

    junc_polys: list[Polygon] = audit_ctx["junc_polys"]
    rb_polys: list[Polygon] = audit_ctx["rb_polys"]
    all_inners = [p.buffer(-0.08) for p in (junc_polys + rb_polys) if p.area > 0.05]
    all_deep = [p.buffer(-0.25) for p in (junc_polys + rb_polys) if p.area > 0.05]
    inner_tree = STRtree(all_inners) if all_inners else None
    deep_tree = STRtree(all_deep) if all_deep else None
    chain_cw_audit: list[tuple[Polygon, float, float]] = audit_ctx.get("chain_cw_audit", [])
    chain_cw_audit_tree = STRtree([p for p, _, _ in chain_cw_audit]) if chain_cw_audit else None

    max_rv = 0
    max_cv = 0
    inverted_deck_tris = 0
    inverted_col_tris = 0
    inverted_curb_tris = 0
    inverted_skirt_tris = 0
    min_deck_ny = 1.0
    min_col_ny = 1.0
    min_curb_ny = 1.0
    min_skirt_ny = 1.0
    interior_curb_tris = 0
    chain_curb_intrusion_tris = 0
    chain_sw_intrusion_tris = 0
    centerline_bleed_tris = 0

    # Also build spatial index of quantized tile vertices for mouth weld error check & collision parity
    tile_decoded: dict[tuple[int, int], np.ndarray] = {}
    tile_col_tris: dict[tuple[int, int], tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = {}
    tile_urban_pts: dict[tuple[int, int], tuple[np.ndarray, np.ndarray, np.ndarray]] = {}
    tile_deck_polys: dict[tuple[int, int], list[tuple[Polygon, float]]] = {}
    all_deck_audit: list[tuple[Polygon, float, int]] = []
    all_sw_audit: list[tuple[Polygon, float]] = []
    tile_curb_sw_pts: list[tuple[int, int, int, float, float, float]] = []

    dir_off = 40
    for ti in range(TILE_GRID * TILE_GRID):
        off, clen, ulen, rv, ri, cv, ci = struct.unpack_from("<7I", raw, dir_off + ti * 28)
        if clen == 0:
            continue
        max_rv = max(max_rv, rv)
        max_cv = max(max_cv, cv)
        assert rv <= 65535 and cv <= 65535, f"Tile {ti} exceeded uint16: rv={rv}, cv={cv}"

        payload = zlib.decompress(raw[off : off + clen])
        ox, oy, oz, sx, sy, sz = struct.unpack_from("<6f", payload, 0)
        origin = np.array([ox, oy, oz], dtype=np.float64)
        scale = np.array([sx, sy, sz], dtype=np.float64)

        v_dt = np.dtype([
            ("qx", "<i2"), ("qy", "<i2"), ("qz", "<i2"),
            ("nx", "i1"), ("ny", "i1"),
            ("u", "<i2"), ("v", "<i2"),
            ("c0", "u1"), ("c1", "u1"), ("c2", "u1"), ("c3", "u1"),
        ])
        v_arr = np.frombuffer(payload, dtype=v_dt, count=rv, offset=24)
        idx_arr = np.frombuffer(payload, dtype="<u2", count=ri, offset=24 + rv * 16).reshape(-1, 3)

        pos = origin[None, :] + np.stack([v_arr["qx"], v_arr["qy"], v_arr["qz"]], axis=1).astype(np.float64) * scale[None, :]
        tx, tz = ti % TILE_GRID, ti // TILE_GRID
        tile_decoded[(tx, tz)] = pos

        if cv > 0 and ci > 0:
            col_off = 24 + rv * 16 + ri * 2
            c_dt = np.dtype([("qx", "<i2"), ("qy", "<i2"), ("qz", "<i2")])
            c_arr = np.frombuffer(payload, dtype=c_dt, count=cv, offset=col_off)
            cpos = origin[None, :] + np.stack([c_arr["qx"], c_arr["qy"], c_arr["qz"]], axis=1).astype(np.float64) * scale[None, :]
            cidx = np.frombuffer(payload, dtype="<u2", count=ci, offset=col_off + cv * 6).reshape(-1, 3)
            cp0, cp1, cp2 = cpos[cidx[:, 0]], cpos[cidx[:, 1]], cpos[cidx[:, 2]]
            ccross = np.cross(cp1 - cp0, cp2 - cp0)
            cnlen = np.linalg.norm(ccross, axis=1)
            cvalid = cnlen > 1e-8
            if np.any(cvalid):
                cny = ccross[cvalid, 1] / cnlen[cvalid]
                min_col_ny = min(min_col_ny, float(np.min(cny)))
                inverted_col_tris += int(np.sum(cny <= 0.0))
            cminx = np.minimum(cp0[:, 0], np.minimum(cp1[:, 0], cp2[:, 0]))
            cmaxx = np.maximum(cp0[:, 0], np.maximum(cp1[:, 0], cp2[:, 0]))
            cminz = np.minimum(cp0[:, 2], np.minimum(cp1[:, 2], cp2[:, 2]))
            cmaxz = np.maximum(cp0[:, 2], np.maximum(cp1[:, 2], cp2[:, 2]))
            tile_col_tris[(tx, tz)] = (cp0, cp1, cp2, cminx, cmaxx, cminz, cmaxz)

        p0 = pos[idx_arr[:, 0]]
        p1 = pos[idx_arr[:, 1]]
        p2 = pos[idx_arr[:, 2]]
        cross = np.cross(p1 - p0, p2 - p0)
        nlen = np.linalg.norm(cross, axis=1)
        valid_n = nlen > 1e-8
        ny = np.where(valid_n, cross[:, 1] / np.maximum(1e-8, nlen), 1.0)

        surf_tri = v_arr["c0"][idx_arr[:, 0]]
        feat_tri = v_arr["c1"][idx_arr[:, 0]]
        is_horiz_deck = ((feat_tri & FEAT_OUTER_SKIRT) == 0) & (surf_tri != SURF_GRANITE_CURB) & valid_n
        if np.any(is_horiz_deck):
            min_ny_tile = float(np.min(ny[is_horiz_deck]))
            min_deck_ny = min(min_deck_ny, min_ny_tile)
            inverted_deck_tris += int(np.sum(ny[is_horiz_deck] <= 0.30))
        is_curb_face = ((feat_tri & FEAT_OUTER_SKIRT) == 0) & (surf_tri == SURF_GRANITE_CURB) & valid_n
        if np.any(is_curb_face):
            min_curb_ny = min(min_curb_ny, float(np.min(ny[is_curb_face])))
            inverted_curb_tris += int(np.sum(ny[is_curb_face] < -0.10))
        is_skirt_face = ((feat_tri & FEAT_OUTER_SKIRT) != 0) & valid_n
        if np.any(is_skirt_face):
            min_skirt_ny = min(min_skirt_ny, float(np.min(ny[is_skirt_face])))
            inverted_skirt_tris += int(np.sum(ny[is_skirt_face] < -0.10))

        # Check interior curbs / sidewalks & centerline bleed inside junction/roundabout interiors + adjacent chain carriageways
        cen = (p0 + p1 + p2) / 3.0
        urb_mask = ((feat_tri & FEAT_OUTER_SKIRT) == 0) & (
            (surf_tri == SURF_ASPHALT) | (surf_tri == SURF_OLD_TOWN_PAVES) | (surf_tri == SURF_SIDEWALK_GRANITE) | (surf_tri == SURF_PLAZA_PAVES)
        )
        if np.any(urb_mask):
            tile_urban_pts[(tx, tz)] = (cen[urb_mask], surf_tri[urb_mask], feat_tri[urb_mask])

        deck_mask = ((feat_tri & FEAT_OUTER_SKIRT) == 0) & (
            (surf_tri == SURF_ASPHALT) | (surf_tri == SURF_OLD_TOWN_PAVES) | (surf_tri == SURF_PLAZA_PAVES)
        )
        dpolys: list[tuple[Polygon, float]] = []
        for dk in np.flatnonzero(deck_mask):
            dp = Polygon([(float(p0[dk, 0]), float(p0[dk, 2])), (float(p1[dk, 0]), float(p1[dk, 2])), (float(p2[dk, 0]), float(p2[dk, 2]))])
            if not dp.is_empty and dp.area > 1e-4:
                cy_dk = float(cen[dk, 1])
                dpolys.append((dp, cy_dk))
                all_deck_audit.append((dp, cy_dk, int(feat_tri[dk])))
        tile_deck_polys[(tx, tz)] = dpolys
        sw_mask = ((feat_tri & FEAT_OUTER_SKIRT) == 0) & (surf_tri == SURF_SIDEWALK_GRANITE)
        for sk_i in np.flatnonzero(sw_mask):
            sp_i = Polygon([(float(p0[sk_i, 0]), float(p0[sk_i, 2])), (float(p1[sk_i, 0]), float(p1[sk_i, 2])), (float(p2[sk_i, 0]), float(p2[sk_i, 2]))])
            if not sp_i.is_empty and sp_i.area > 1e-4:
                all_sw_audit.append((sp_i, float(cen[sk_i, 1])))

        curb_sw_mask = ((surf_tri == SURF_GRANITE_CURB) | (surf_tri == SURF_SIDEWALK_GRANITE)) & ((feat_tri & FEAT_OUTER_SKIRT) == 0)
        for ck in np.flatnonzero(curb_sw_mask):
            tile_curb_sw_pts.append((tx, tz, int(surf_tri[ck]), float(cen[ck, 0]), float(cen[ck, 1]), float(cen[ck, 2])))
        if inner_tree is not None:
            for k in np.flatnonzero(curb_sw_mask):
                pt = Point(float(cen[k, 0]), float(cen[k, 2]))
                for poly_i in inner_tree.query(pt):
                    if all_inners[int(poly_i)].contains(pt):
                        interior_curb_tris += 1
                        break
        if chain_cw_audit_tree is not None:
            for k in np.flatnonzero(curb_sw_mask):
                pt = Point(float(cen[k, 0]), float(cen[k, 2]))
                cy_k = float(cen[k, 1])
                for poly_i in chain_cw_audit_tree.query(pt):
                    p_cw, ymin_c, ymax_c = chain_cw_audit[int(poly_i)]
                    if ymin_c - 1.8 <= cy_k <= ymax_c + 1.8 and p_cw.contains(pt):
                        if surf_tri[k] == SURF_GRANITE_CURB:
                            chain_curb_intrusion_tris += 1
                        else:
                            chain_sw_intrusion_tris += 1
                        break

        if deep_tree is not None:
            line_mask = ((feat_tri & (FEAT_DASHED_CENTERLINE | FEAT_CONTINUOUS_EDGE_LINE)) != 0)
            for k in np.flatnonzero(line_mask):
                pt = Point(float(cen[k, 0]), float(cen[k, 2]))
                for poly_i in deep_tree.query(pt):
                    if all_deep[int(poly_i)].contains(pt):
                        centerline_bleed_tris += 1
                        break

    # Global Box3D collision parity & uncovered urban triangle check
    uncovered_urban_tris = 0
    col_mismatch_tris = 0
    for (tx, tz), (ucen, usurf, ufeat) in tile_urban_pts.items():
        nbr_cols = [tile_col_tris[(tx + dx, tz + dz)] for dx in (-1, 0, 1) for dz in (-1, 0, 1) if (tx + dx, tz + dz) in tile_col_tris]
        if not nbr_cols:
            uncovered_urban_tris += len(ucen)
            continue
        cp0 = np.concatenate([c[0] for c in nbr_cols], axis=0)
        cp1 = np.concatenate([c[1] for c in nbr_cols], axis=0)
        cp2 = np.concatenate([c[2] for c in nbr_cols], axis=0)
        cminx = np.concatenate([c[3] for c in nbr_cols], axis=0)
        cmaxx = np.concatenate([c[4] for c in nbr_cols], axis=0)
        cminz = np.concatenate([c[5] for c in nbr_cols], axis=0)
        cmaxz = np.concatenate([c[6] for c in nbr_cols], axis=0)

        for ui in range(len(ucen)):
            px, py, pz = float(ucen[ui, 0]), float(ucen[ui, 1]), float(ucen[ui, 2])
            m_box = (cminx - 0.16 <= px) & (px <= cmaxx + 0.16) & (cminz - 0.16 <= pz) & (pz <= cmaxz + 0.16)
            idxs = np.flatnonzero(m_box)
            if len(idxs) == 0:
                uncovered_urban_tris += 1
                continue
            a = cp0[idxs]
            b = cp1[idxs]
            c = cp2[idxs]
            v0x, v0z = c[:, 0] - a[:, 0], c[:, 2] - a[:, 2]
            v1x, v1z = b[:, 0] - a[:, 0], b[:, 2] - a[:, 2]
            v2x, v2z = px - a[:, 0], pz - a[:, 2]
            d00 = v0x * v0x + v0z * v0z
            d01 = v0x * v1x + v0z * v1z
            d02 = v0x * v2x + v0z * v2z
            d11 = v1x * v1x + v1z * v1z
            d12 = v1x * v2x + v1z * v2z
            denom = d00 * d11 - d01 * d01
            valid_d = np.abs(denom) > 1e-9
            inv_d = np.where(valid_d, 1.0 / np.where(valid_d, denom, 1.0), 0.0)
            u_b = (d11 * d02 - d01 * d12) * inv_d
            v_b = (d00 * d12 - d01 * d02) * inv_d
            inside = valid_d & (u_b >= -1e-3) & (v_b >= -1e-3) & ((u_b + v_b) <= 1.001)
            if np.any(inside):
                cy_hits = a[inside, 1] + u_b[inside] * (c[inside, 1] - a[inside, 1]) + v_b[inside] * (b[inside, 1] - a[inside, 1])
                best_dy = float(np.min(np.abs(cy_hits - py)))
                if best_dy > 0.15:
                    col_mismatch_tris += 1
            else:
                # Check exact 2D distance <= 0.15m to candidate triangles
                pt_c = Point(px, pz)
                if not any(Polygon([(a[k, 0], a[k, 2]), (b[k, 0], b[k, 2]), (c[k, 0], c[k, 2])]).distance(pt_c) <= 0.15 for k in range(len(idxs))):
                    uncovered_urban_tris += 1

    # Global union curb/sidewalk >0.15m intrusion check
    tile_deck_trees: dict[tuple[int, int], STRtree | None] = {
        k: (STRtree([p for p, _ in v]) if v else None) for k, v in tile_deck_polys.items()
    }
    union_curb_in_015 = 0
    union_sw_in_015 = 0
    for tx, tz, s_c, cx_c, cy_c, cz_c in tile_curb_sw_pts:
        pt_c = Point(cx_c, cz_c)
        near_d: list[Polygon] = []
        for dx_t in (-1, 0, 1):
            for dz_t in (-1, 0, 1):
                tk = (tx + dx_t, tz + dz_t)
                tr = tile_deck_trees.get(tk)
                if tr is None:
                    continue
                dlist = tile_deck_polys[tk]
                for di in tr.query(pt_c.buffer(0.20)):
                    dp, dy_d = dlist[int(di)]
                    if abs(dy_d - cy_c) < 1.8 and dp.distance(pt_c) <= 0.18:
                        near_d.append(dp)
        if not near_d:
            continue
        u_d = near_d[0] if len(near_d) == 1 else unary_union(near_d)
        if u_d.contains(pt_c) and u_d.boundary.distance(pt_c) > 0.15:
            if s_c == SURF_GRANITE_CURB:
                union_curb_in_015 += 1
            else:
                union_sw_in_015 += 1

    # Check mouth weld error (pre-quantized exactness + post-quantized RSTR error)
    max_pre_err_xz = 0.0
    max_pre_err_y = 0.0
    max_q_err_xz = 0.0
    max_q_err_axis_xz = 0.0
    max_q_err_y = 0.0
    for ma, gl_p, c_p, gr_p in audit_ctx["emitted_chain_mouths"]:
        for expected_xz, expected_y, actual_p in (
            (ma.m_l, ma.y_gut, gl_p),
            (ma.m_c, ma.y_crn, c_p),
            (ma.m_r, ma.y_gut, gr_p),
        ):
            ex, ez = float(expected_xz[0]), float(expected_xz[1])
            max_pre_err_xz = max(max_pre_err_xz, float(math.hypot(actual_p[0] - ex, actual_p[2] - ez)))
            max_pre_err_y = max(max_pre_err_y, abs(float(actual_p[1]) - expected_y))
            if abs(ex) >= HALF_EXTENT_M - 0.05 or abs(ez) >= HALF_EXTENT_M - 0.05:
                continue
            tx = max(0, min(TILE_GRID - 1, int(math.floor((ex + HALF_EXTENT_M) / TILE_SIZE_M))))
            tz = max(0, min(TILE_GRID - 1, int(math.floor((ez + HALF_EXTENT_M) / TILE_SIZE_M))))
            best_d2 = 1e18
            best_dy = 1e18
            best_ax = 1e18
            for dx_t in (-1, 0, 1):
                for dz_t in (-1, 0, 1):
                    tpos = tile_decoded.get((tx + dx_t, tz + dz_t))
                    if tpos is None or len(tpos) == 0:
                        continue
                    dx = tpos[:, 0] - ex
                    dy = tpos[:, 1] - expected_y
                    dz = tpos[:, 2] - ez
                    d3 = dx * dx + dy * dy + dz * dz
                    bi = int(np.argmin(d3))
                    if float(d3[bi]) < best_d2:
                        best_d2 = float(d3[bi])
                        best_xz = math.hypot(float(dx[bi]), float(dz[bi]))
                        best_ax = max(abs(float(dx[bi])), abs(float(dz[bi])))
                        best_dy = abs(float(dy[bi]))
            if best_d2 < 1e18:
                max_q_err_xz = max(max_q_err_xz, best_xz)
                max_q_err_axis_xz = max(max_q_err_axis_xz, best_ax)
                max_q_err_y = max(max_q_err_y, best_dy)

    # Verify junction polygon boundary vertices did not drift from MouthAnchor heights
    poly_bpts = audit_ctx.get("emitted_poly_boundary_pts", [])
    max_poly_weld_err_y = 0.0
    if poly_bpts:
        pb_arr = np.stack(poly_bpts, axis=0)
        for ma, gl_p, c_p, gr_p in audit_ctx["emitted_chain_mouths"]:
            for expected_xz, expected_y in ((ma.m_l, ma.y_gut), (ma.m_c, ma.y_crn), (ma.m_r, ma.y_gut)):
                dx = pb_arr[:, 0] - float(expected_xz[0])
                dz = pb_arr[:, 2] - float(expected_xz[1])
                d2 = dx * dx + dz * dz
                bi = int(np.argmin(d2))
                if float(d2[bi]) < 0.02:
                    max_poly_weld_err_y = max(max_poly_weld_err_y, abs(float(pb_arr[bi, 1]) - float(expected_y)))

    # Global 2D deck-overlap & crosswalk-foldover audit (area > 0.05 m^2, |dy| < 3.0 m on non-skirt surf in {0, 1, 4})
    deck_overlap_gt010 = 0
    deck_overlap_le010 = 0
    cw_overlap_pairs = 0
    sw_vs_deck_overlaps = 0
    max_overlap_dy = 0.0
    max_overlap_area = 0.0
    if all_deck_audit:
        da_polys = [p for p, _, _ in all_deck_audit]
        da_tree = STRtree(da_polys)
        for i_da, (pi_da, yi_da, fi_da) in enumerate(all_deck_audit):
            for j_da in da_tree.query(pi_da):
                j_idx = int(j_da)
                if j_idx <= i_da:
                    continue
                pj_da, yj_da, fj_da = all_deck_audit[j_idx]
                dy_da = abs(yi_da - yj_da)
                if dy_da >= 3.0:
                    continue
                inter_da = pi_da.intersection(pj_da)
                if inter_da.area > 0.05:
                    max_overlap_dy = max(max_overlap_dy, dy_da)
                    max_overlap_area = max(max_overlap_area, float(inter_da.area))
                    if ((fi_da & (FEAT_CROSSWALK_A | FEAT_CROSSWALK_B)) != 0) or ((fj_da & (FEAT_CROSSWALK_A | FEAT_CROSSWALK_B)) != 0):
                        cw_overlap_pairs += 1
                    if dy_da > 0.10:
                        deck_overlap_gt010 += 1
                    else:
                        deck_overlap_le010 += 1
        for sp_a, sy_a in all_sw_audit:
            for j_da in da_tree.query(sp_a):
                pj_da, yj_da, _ = all_deck_audit[int(j_da)]
                if abs(sy_a - yj_da) >= 1.8:
                    continue
                if sp_a.intersection(pj_da).area > 0.05:
                    sw_vs_deck_overlaps += 1

    # Global 5cm XZ apron continuity & slope audit (render & collision):
    #   - 0 inter-apron tears (dy > 0.05m within <= 5.0cm XZ, excluding > 3.0m multi-level)
    #   - 0 apron-to-sidewalk steps (dy > 0.15m within <= 5.0cm XZ, excluding > 3.0m multi-level)
    #   - 0 apron tris steeper than 45 deg (ny < 0.70)
    apron_audit_tris = audit_ctx.get("apron_audit_tris", [])
    apron_steep_render = 0
    apron_steep_col = 0
    inter_apron_tears_5cm_r = 0
    inter_apron_tears_5cm_c = 0
    apron_sw_steps_5cm_r = 0
    apron_sw_steps_5cm_c = 0
    apron_max_tear_5cm = 0.0
    apron_max_sw_step_5cm = 0.0
    apron_min_ny = 1.0
    if apron_audit_tris:
        CELL_5CM = 0.05
        R5_SQ = CELL_5CM * CELL_5CM

        # Collect decoded quantized RSTR vertices globally across all tiles for aprons & sidewalks (render & collision)
        apron_r_grid: dict[tuple[int, int], list[tuple[float, float, float]]] = defaultdict(list)
        apron_c_grid: dict[tuple[int, int], list[tuple[float, float, float]]] = defaultdict(list)
        sw_r_grid: dict[tuple[int, int], list[tuple[float, float, float]]] = defaultdict(list)
        sw_c_grid: dict[tuple[int, int], list[tuple[float, float, float]]] = defaultdict(list)
        apron_r_verts: list[tuple[float, float, float]] = []
        apron_c_verts: list[tuple[float, float, float]] = []

        apron_by_tile: dict[tuple[int, int], list[tuple[float, float, float]]] = defaultdict(list)
        for tx_a, tz_a, pa, pb, pc in apron_audit_tris:
            apron_by_tile[(tx_a, tz_a)].append((
                (float(pa[0]) + float(pb[0]) + float(pc[0])) / 3.0,
                (float(pa[1]) + float(pb[1]) + float(pc[1])) / 3.0,
                (float(pa[2]) + float(pb[2]) + float(pc[2])) / 3.0,
            ))

        v_dt_a = np.dtype([
            ("qx", "<i2"), ("qy", "<i2"), ("qz", "<i2"),
            ("nx", "i1"), ("ny", "i1"), ("u", "<i2"), ("v", "<i2"),
            ("c0", "u1"), ("c1", "u1"), ("c2", "u1"), ("c3", "u1"),
        ])
        c_dt_a = np.dtype([("qx", "<i2"), ("qy", "<i2"), ("qz", "<i2")])

        for ti_a in range(TILE_GRID * TILE_GRID):
            off_a, clen_a, _, rv_a, ri_a, cv_a, ci_a = struct.unpack_from("<7I", raw, 40 + ti_a * 28)
            if clen_a == 0:
                continue
            tx_a, tz_a = ti_a % TILE_GRID, ti_a // TILE_GRID
            pl_a = zlib.decompress(raw[off_a : off_a + clen_a])
            ox_a, oy_a, oz_a, sx_a, sy_a, sz_a = struct.unpack_from("<6f", pl_a, 0)
            orig_a = np.array([ox_a, oy_a, oz_a], dtype=np.float64)
            sc_a = np.array([sx_a, sy_a, sz_a], dtype=np.float64)
            va_a = np.frombuffer(pl_a, dtype=v_dt_a, count=rv_a, offset=24)
            ia_a = np.frombuffer(pl_a, dtype="<u2", count=ri_a, offset=24 + rv_a * 16).reshape(-1, 3)
            pos_a = orig_a[None, :] + np.stack([va_a["qx"], va_a["qy"], va_a["qz"]], axis=1).astype(np.float64) * sc_a[None, :]
            s_tri = va_a["c0"][ia_a[:, 0]]
            f_tri = va_a["c1"][ia_a[:, 0]]
            hw_tri = va_a["c3"][ia_a[:, 0]]

            # Index all non-skirt sidewalk render vertices
            sw_mask_a = ((f_tri & FEAT_OUTER_SKIRT) == 0) & (s_tri == SURF_SIDEWALK_GRANITE)
            if np.any(sw_mask_a):
                sw_vis = np.unique(ia_a[sw_mask_a])
                for vi_s in sw_vis:
                    sx_v, sy_v, sz_v = float(pos_a[vi_s, 0]), float(pos_a[vi_s, 1]), float(pos_a[vi_s, 2])
                    sw_r_grid[(int(math.floor(sx_v / CELL_5CM)), int(math.floor(sz_v / CELL_5CM)))].append((sx_v, sy_v, sz_v))

            # Index all urban infill apron render triangles (non-skirt OldTown/Plaza with hw_dm == 40)
            ap_mask_a = ((f_tri & FEAT_OUTER_SKIRT) == 0) & ((s_tri == SURF_OLD_TOWN_PAVES) | (s_tri == SURF_PLAZA_PAVES)) & (hw_tri == 40)
            if np.any(ap_mask_a):
                ap_ia = ia_a[ap_mask_a]
                rp0, rp1, rp2 = pos_a[ap_ia[:, 0]], pos_a[ap_ia[:, 1]], pos_a[ap_ia[:, 2]]
                r_cr = np.cross(rp1 - rp0, rp2 - rp0)
                r_nl = np.linalg.norm(r_cr, axis=1)
                r_ny = np.where(r_nl > 1e-8, np.abs(r_cr[:, 1]) / np.maximum(1e-8, r_nl), 1.0)
                apron_min_ny = min(apron_min_ny, float(np.min(r_ny)))
                apron_steep_render += int(np.sum(r_ny < 0.70))
                for vi_r in np.unique(ap_ia):
                    vx_r, vy_r, vz_r = float(pos_a[vi_r, 0]), float(pos_a[vi_r, 1]), float(pos_a[vi_r, 2])
                    apron_r_verts.append((vx_r, vy_r, vz_r))
                    apron_r_grid[(int(math.floor(vx_r / CELL_5CM)), int(math.floor(vz_r / CELL_5CM)))].append((vx_r, vy_r, vz_r))

            # Collision apron & sidewalk vertices
            if cv_a > 0 and ci_a > 0:
                col_off_a = 24 + rv_a * 16 + ri_a * 2
                ca_a = np.frombuffer(pl_a, dtype=c_dt_a, count=cv_a, offset=col_off_a)
                ci_arr = np.frombuffer(pl_a, dtype="<u2", count=ci_a, offset=col_off_a + cv_a * 6).reshape(-1, 3)
                cpos_a = orig_a[None, :] + np.stack([ca_a["qx"], ca_a["qy"], ca_a["qz"]], axis=1).astype(np.float64) * sc_a[None, :]
                cp0_a, cp1_a, cp2_a = cpos_a[ci_arr[:, 0]], cpos_a[ci_arr[:, 1]], cpos_a[ci_arr[:, 2]]
                ccen = (cp0_a + cp1_a + cp2_a) / 3.0
                c_cr = np.cross(cp1_a - cp0_a, cp2_a - cp0_a)
                c_nl = np.linalg.norm(c_cr, axis=1)
                c_ny = np.where(c_nl > 1e-8, np.abs(c_cr[:, 1]) / np.maximum(1e-8, c_nl), 1.0)

                cen_list = apron_by_tile.get((tx_a, tz_a))
                ap_col_vis: set[int] = set()
                if cen_list:
                    for cx_a, cy_a, cz_a in cen_list:
                        m_c = (np.abs(ccen[:, 0] - cx_a) < 0.02) & (np.abs(ccen[:, 2] - cz_a) < 0.02) & (np.abs(ccen[:, 1] - cy_a) < 0.05)
                        for ck in np.flatnonzero(m_c):
                            if float(c_ny[ck]) < 0.70:
                                apron_steep_col += 1
                            for vi_c in ci_arr[ck]:
                                ap_col_vis.add(int(vi_c))
                for vi_c in ap_col_vis:
                    vx_c, vy_c, vz_c = float(cpos_a[vi_c, 0]), float(cpos_a[vi_c, 1]), float(cpos_a[vi_c, 2])
                    apron_c_verts.append((vx_c, vy_c, vz_c))
                    apron_c_grid[(int(math.floor(vx_c / CELL_5CM)), int(math.floor(vz_c / CELL_5CM)))].append((vx_c, vy_c, vz_c))

                # Also index non-apron collision vertices near sidewalks for apron-to-sidewalk collision step check
                for vi_c in range(cv_a):
                    if vi_c in ap_col_vis:
                        continue
                    sx_c, sy_c, sz_c = float(cpos_a[vi_c, 0]), float(cpos_a[vi_c, 1]), float(cpos_a[vi_c, 2])
                    gx_c, gz_c = int(math.floor(sx_c / CELL_5CM)), int(math.floor(sz_c / CELL_5CM))
                    # Keep only vertices that correspond to a sidewalk render vertex (within 5cm XZ & 5cm Y)
                    for dgx in (-1, 0, 1):
                        matched_sw = False
                        for dgz in (-1, 0, 1):
                            for rx, ry, rz in sw_r_grid.get((gx_c + dgx, gz_c + dgz), ()):
                                if (sx_c - rx) * (sx_c - rx) + (sz_c - rz) * (sz_c - rz) <= R5_SQ and abs(sy_c - ry) <= 0.05:
                                    sw_c_grid[(gx_c, gz_c)].append((sx_c, sy_c, sz_c))
                                    matched_sw = True
                                    break
                            if matched_sw:
                                break
                        if matched_sw:
                            break

        # 3x3 neighbor cell checks within <= 5.0cm XZ (render & collision)
        for vx, vy, vz in apron_r_verts:
            gx, gz = int(math.floor(vx / CELL_5CM)), int(math.floor(vz / CELL_5CM))
            for dgx in (-1, 0, 1):
                for dgz in (-1, 0, 1):
                    for ox, oy, oz in apron_r_grid.get((gx + dgx, gz + dgz), ()):
                        if (vx - ox) * (vx - ox) + (vz - oz) * (vz - oz) <= R5_SQ:
                            dy = abs(vy - oy)
                            if dy < 3.0 and dy > apron_max_tear_5cm:
                                apron_max_tear_5cm = dy
                            if 0.05 < dy < 3.0:
                                inter_apron_tears_5cm_r += 1
                    for sx, sy, sz in sw_r_grid.get((gx + dgx, gz + dgz), ()):
                        if (vx - sx) * (vx - sx) + (vz - sz) * (vz - sz) <= R5_SQ:
                            dy = abs(vy - sy)
                            if dy < 3.0 and dy > apron_max_sw_step_5cm:
                                apron_max_sw_step_5cm = dy
                            if 0.15 < dy < 3.0:
                                apron_sw_steps_5cm_r += 1

        for vx, vy, vz in apron_c_verts:
            gx, gz = int(math.floor(vx / CELL_5CM)), int(math.floor(vz / CELL_5CM))
            for dgx in (-1, 0, 1):
                for dgz in (-1, 0, 1):
                    for ox, oy, oz in apron_c_grid.get((gx + dgx, gz + dgz), ()):
                        if (vx - ox) * (vx - ox) + (vz - oz) * (vz - oz) <= R5_SQ:
                            dy = abs(vy - oy)
                            if dy < 3.0 and dy > apron_max_tear_5cm:
                                apron_max_tear_5cm = dy
                            if 0.05 < dy < 3.0:
                                inter_apron_tears_5cm_c += 1
                    for sx, sy, sz in sw_c_grid.get((gx + dgx, gz + dgz), ()):
                        if (vx - sx) * (vx - sx) + (vz - sz) * (vz - sz) <= R5_SQ:
                            dy = abs(vy - sy)
                            if dy < 3.0 and dy > apron_max_sw_step_5cm:
                                apron_max_sw_step_5cm = dy
                            if 0.15 < dy < 3.0:
                                apron_sw_steps_5cm_c += 1

        # Pairs counted symmetrically (a,b) and (b,a); keep exact pair count
        inter_apron_tears_5cm_r //= 2
        inter_apron_tears_5cm_c //= 2

    invalid_polys = sum(1 for p in (junc_polys + rb_polys) if (not p.is_valid or not p.is_simple))
    rstr_bytes = rstr_path.stat().st_size
    total_assets_bytes = sum(p.stat().st_size for p in out_dir.rglob("*") if p.is_file()) if out_dir is not None else rstr_bytes

    stats = {
        "rstr_bytes": rstr_bytes,
        "pop_tiles": pop_cnt,
        "total_rv": total_rv,
        "total_tris": total_ri // 3,
        "total_ct": total_ct,
        "max_rv": max_rv,
        "max_cv": max_cv,
        "junc_polys": len(junc_polys),
        "rb_polys": len(rb_polys),
        "invalid_polys": invalid_polys,
        "inverted_deck_tris": inverted_deck_tris,
        "inverted_col_tris": inverted_col_tris,
        "inverted_curb_tris": inverted_curb_tris,
        "inverted_skirt_tris": inverted_skirt_tris,
        "min_deck_ny": min_deck_ny,
        "min_col_ny": min_col_ny,
        "min_curb_ny": min_curb_ny,
        "min_skirt_ny": min_skirt_ny,
        "interior_curb_tris": interior_curb_tris,
        "chain_curb_intrusion_tris": chain_curb_intrusion_tris,
        "chain_sw_intrusion_tris": chain_sw_intrusion_tris,
        "union_curb_in_015": union_curb_in_015,
        "union_sw_in_015": union_sw_in_015,
        "uncovered_urban_tris": uncovered_urban_tris,
        "col_mismatch_tris": col_mismatch_tris,
        "centerline_bleed_tris": centerline_bleed_tris,
        "max_pre_err_xz": max_pre_err_xz,
        "max_pre_err_y": max_pre_err_y,
        "max_poly_weld_err_y": max_poly_weld_err_y,
        "max_q_err_xz": max_q_err_xz,
        "max_q_err_y": max_q_err_y,
        "deck_overlap_gt010": deck_overlap_gt010,
        "deck_overlap_le010": deck_overlap_le010,
        "cw_overlap_pairs": cw_overlap_pairs,
        "sw_vs_deck_overlaps": sw_vs_deck_overlaps,
        "max_overlap_dy": max_overlap_dy,
        "max_overlap_area": max_overlap_area,
        "dropped_phantoms": dropped_phantoms,
        "total_assets_bytes": total_assets_bytes,
    }
    print(
        f"[Audit] bytes={rstr_bytes:,} ({rstr_bytes/1048576:.3f} MiB) | pop={pop_cnt}/256 | "
        f"rv={total_rv:,} tris={total_ri//3:,} ct={total_ct:,} | max_rv={max_rv:,} max_cv={max_cv:,} | "
        f"junc={len(junc_polys)} rb={len(rb_polys)} invalid={invalid_polys} | "
        f"inv_deck={inverted_deck_tris} min_ny={min_deck_ny:.3f} inv_col={inverted_col_tris} min_col_ny={min_col_ny:.3f} "
        f"inv_curb_down={inverted_curb_tris} min_curb_ny={min_curb_ny:.3f} inv_skirt_down={inverted_skirt_tris} min_skirt_ny={min_skirt_ny:.3f} | "
        f"int_curbs={interior_curb_tris} chain_curbs={chain_curb_intrusion_tris} chain_sw={chain_sw_intrusion_tris} "
        f"union_in=({union_curb_in_015},{union_sw_in_015}) col_parity=(uncov={uncovered_urban_tris},dy>0.15={col_mismatch_tris}) cl_bleed={centerline_bleed_tris} | "
        f"deck_overlaps=(gt0.10={deck_overlap_gt010},le0.10={deck_overlap_le010},cw={cw_overlap_pairs},sw_vs_deck={sw_vs_deck_overlaps},max_dy={max_overlap_dy:.3f},max_area={max_overlap_area:.2f}) | "
        f"weld_pre=({max_pre_err_xz:.6f},{max_pre_err_y:.6f}) poly_y={max_poly_weld_err_y:.6f} weld_q=(axis={max_q_err_axis_xz:.4f},xz={max_q_err_xz:.4f},y={max_q_err_y:.4f}) | "
        f"aprons=(tris={len(apron_audit_tris)},min_ny={apron_min_ny:.3f},steep_r={apron_steep_render},steep_c={apron_steep_col},"
        f"inter_apron_tears_5cm=({inter_apron_tears_5cm_r},{inter_apron_tears_5cm_c}),max_tear_5cm={apron_max_tear_5cm:.4f},"
        f"apron_sw_steps_5cm=({apron_sw_steps_5cm_r},{apron_sw_steps_5cm_c}),max_sw_step_5cm={apron_max_sw_step_5cm:.4f}) | "
        f"dropped={dropped_phantoms}"
    )

    assert pop_cnt >= 200, f"populated tiles {pop_cnt} < 200"
    assert max_rv <= 65535 and max_cv <= 65535
    assert invalid_polys == 0, f"invalid polygons: {invalid_polys}"
    assert inverted_deck_tris == 0 and min_deck_ny > 0.30, f"inverted deck tris: {inverted_deck_tris}, min_ny={min_deck_ny}"
    assert inverted_col_tris == 0 and min_col_ny > 0.0, f"inverted collision tris: {inverted_col_tris}, min_col_ny={min_col_ny}"
    assert inverted_curb_tris == 0, f"downward-facing GraniteCurb tris (ny < -0.10): {inverted_curb_tris}, min_curb_ny={min_curb_ny:.3f}"
    assert inverted_skirt_tris == 0, f"downward-facing outer skirt tris (ny < -0.10): {inverted_skirt_tris}, min_skirt_ny={min_skirt_ny:.3f}"
    assert interior_curb_tris == 0, f"interior curbs crossing junction asphalt: {interior_curb_tris}"
    assert chain_curb_intrusion_tris == 0 and chain_sw_intrusion_tris == 0, (
        f"curbs/sidewalks intruding adjacent carriageways: curbs={chain_curb_intrusion_tris}, sw={chain_sw_intrusion_tris}"
    )
    assert union_curb_in_015 == 0 and union_sw_in_015 == 0, (
        f"curbs/sidewalks >0.15m inside deck union: curb={union_curb_in_015}, sw={union_sw_in_015}"
    )
    assert uncovered_urban_tris == 0 and col_mismatch_tris == 0, (
        f"Box3D collision parity failure: uncovered={uncovered_urban_tris}, dy>0.15={col_mismatch_tris}"
    )
    assert centerline_bleed_tris == 0, f"centerline/edge bleed inside junctions: {centerline_bleed_tris}"
    assert max_pre_err_xz <= 0.001 and max_pre_err_y <= 0.002 and max_poly_weld_err_y <= 0.002, (
        f"pre-quantized weld err ({max_pre_err_xz}, {max_pre_err_y}, poly_y={max_poly_weld_err_y})"
    )
    assert max_q_err_xz <= 0.004 and max_q_err_y <= 0.004, f"quantized weld err (axis={max_q_err_axis_xz}, xz={max_q_err_xz}, y={max_q_err_y})"
    assert cw_overlap_pairs == 0, f"crosswalk foldover/overlap pairs: {cw_overlap_pairs}"
    assert deck_overlap_gt010 == 0, f"vertical step deck overlaps (0.10 < |dy| < 3.0): {deck_overlap_gt010} (max_dy={max_overlap_dy:.3f})"
    assert inter_apron_tears_5cm_r == 0 and inter_apron_tears_5cm_c == 0, (
        f"inter-apron tears > 0.05m within <= 5cm XZ: render={inter_apron_tears_5cm_r}, col={inter_apron_tears_5cm_c}, max_tear={apron_max_tear_5cm:.4f}m"
    )
    assert apron_sw_steps_5cm_r == 0 and apron_sw_steps_5cm_c == 0, (
        f"apron-to-sidewalk steps > 0.15m within <= 5cm XZ: render={apron_sw_steps_5cm_r}, col={apron_sw_steps_5cm_c}, max_step={apron_max_sw_step_5cm:.4f}m"
    )
    assert apron_steep_render == 0 and apron_steep_col == 0, (
        f"apron triangles steeper than 45 deg (ny < 0.70): render={apron_steep_render}, col={apron_steep_col}, min_ny={apron_min_ny:.3f}"
    )
    assert rstr_bytes <= int(16.0 * 1024 * 1024), f"streets_sion.rstr too large: {rstr_bytes}"
    if out_dir is not None:
        assert total_assets_bytes < MAX_TOTAL_ASSETS_BYTES, f"total assets exceeded budget: {total_assets_bytes}"
    return stats


def audit_trapped_urban_pockets(
    rstr_path: Path,
    hm: np.ndarray,
    bldg_footprints: list[Polygon],
) -> tuple[int, int]:
    """Cut 23 build-time gate: verify 0 street-adjacent urban pockets fail <= 65 deg scramble escape."""
    from collections import deque
    from scipy.ndimage import binary_dilation

    step = 2.0
    half = 1152.0
    n = int(round(2.0 * half / step)) + 1
    xs = np.linspace(-half, half, n)
    zs = np.linspace(-half, half, n)
    xx, zz = np.meshgrid(xs, zs)
    in_play = (xx * xx + zz * zz) <= (1150.0 * 1150.0)

    dem_y = bake_sion.sample_heightmap(hm, xx.ravel(), zz.ravel()).reshape(n, n).astype(np.float32)
    surf_y = dem_y.copy()
    street_mask = np.zeros((n, n), dtype=bool)
    raw = rstr_path.read_bytes()

    for ti in range(TILE_GRID * TILE_GRID):
        off, clen, _ulen, rv, ri, cv, ci = struct.unpack_from("<7I", raw, 40 + ti * 28)
        if clen == 0 or cv == 0 or ci == 0:
            continue
        payload = zlib.decompress(raw[off : off + clen])
        ox, oy, oz, sx, sy, sz = struct.unpack_from("<6f", payload, 0)
        col_off = 24 + rv * 16 + ri * 2
        c_arr = np.frombuffer(payload, dtype=[("qx", "<i2"), ("qy", "<i2"), ("qz", "<i2")], count=cv, offset=col_off)
        cpos = np.array([ox, oy, oz], dtype=np.float64) + np.stack([c_arr["qx"], c_arr["qy"], c_arr["qz"]], axis=1) * np.array([sx, sy, sz], dtype=np.float64)
        cidx = np.frombuffer(payload, dtype="<u2", count=ci, offset=col_off + cv * 6).reshape(-1, 3)
        p0, p1, p2 = cpos[cidx[:, 0]], cpos[cidx[:, 1]], cpos[cidx[:, 2]]
        cr = np.cross(p1 - p0, p2 - p0)
        nlen = np.linalg.norm(cr, axis=1)
        valid = (nlen > 1e-8) & ((cr[:, 1] / np.maximum(1e-8, nlen)) > 0.35)
        p0, p1, p2 = p0[valid], p1[valid], p2[valid]
        ix0 = np.clip(np.ceil((np.minimum(p0[:, 0], np.minimum(p1[:, 0], p2[:, 0])) + half) / step).astype(np.int32), 0, n - 1)
        ix1 = np.clip(np.floor((np.maximum(p0[:, 0], np.maximum(p1[:, 0], p2[:, 0])) + half) / step).astype(np.int32), 0, n - 1)
        iz0 = np.clip(np.ceil((np.minimum(p0[:, 2], np.minimum(p1[:, 2], p2[:, 2])) + half) / step).astype(np.int32), 0, n - 1)
        iz1 = np.clip(np.floor((np.maximum(p0[:, 2], np.maximum(p1[:, 2], p2[:, 2])) + half) / step).astype(np.int32), 0, n - 1)
        for k in range(len(p0)):
            if ix1[k] < ix0[k] or iz1[k] < iz0[k]:
                continue
            ax, ay, az = p0[k]
            bx, by, bz = p1[k]
            cx, cy, cz = p2[k]
            v0x, v0z, v1x, v1z = bx - ax, bz - az, cx - ax, cz - az
            denom = v0x * v1z - v0z * v1x
            if abs(denom) < 1e-9:
                continue
            inv_d = 1.0 / denom
            for gzi in range(iz0[k], iz1[k] + 1):
                dz = zs[gzi] - az
                for gxi in range(ix0[k], ix1[k] + 1):
                    dx = xs[gxi] - ax
                    u = (dx * v1z - dz * v1x) * inv_d
                    v = (v0x * dz - v0z * dx) * inv_d
                    if u >= -1e-4 and v >= -1e-4 and (u + v) <= 1.0 + 1e-4:
                        yv = ay + u * (by - ay) + v * (cy - ay)
                        if yv - dem_y[gzi, gxi] <= 4.5 and yv > surf_y[gzi, gxi]:
                            surf_y[gzi, gxi] = yv
                            street_mask[gzi, gxi] = True

    bldg_mask = np.zeros((n, n), dtype=bool)
    for poly in bldg_footprints:
        minx, minz, maxx, maxz = poly.bounds
        if maxx < -half or minx > half or maxz < -half or minz > half:
            continue
        ix0, ix1 = max(0, int(math.floor((minx + half) / step))), min(n - 1, int(math.ceil((maxx + half) / step)))
        iz0, iz1 = max(0, int(math.floor((minz + half) / step))), min(n - 1, int(math.ceil((maxz + half) / step)))
        bldg_mask[iz0 : iz1 + 1, ix0 : ix1 + 1] |= shapely.contains_xy(poly, xx[iz0 : iz1 + 1, ix0 : ix1 + 1], zz[iz0 : iz1 + 1, ix0 : ix1 + 1])

    blocked = bldg_mask | (~in_play)
    sx, sz = int(round((-346.0 + half) / step)), int(round((-118.0 + half) / step))

    def _bfs(mr4: float, mr8: float, reverse: bool) -> np.ndarray:
        vis = np.zeros((n, n), dtype=bool)
        vis[sz, sx] = True
        q = deque([(sz, sx)])
        nbrs = [(-1, 0, mr4), (1, 0, mr4), (0, -1, mr4), (0, 1, mr4), (-1, -1, mr8), (-1, 1, mr8), (1, -1, mr8), (1, 1, mr8)]
        while q:
            cz, cx = q.popleft()
            yc = float(surf_y[cz, cx])
            for dz, dx, mr in nbrs:
                nz, nx = cz + dz, cx + dx
                if 0 <= nz < n and 0 <= nx < n and not blocked[nz, nx] and not vis[nz, nx]:
                    yn = float(surf_y[nz, nx])
                    if (yc - yn <= mr) if reverse else (yn - yc <= mr):
                        vis[nz, nx] = True
                        q.append((nz, nx))
        return vis

    reach = _bfs(2.0, 2.83, reverse=False)
    esc45 = _bfs(2.0, 2.83, reverse=True)
    mr65 = math.tan(math.radians(65.0)) * step
    esc65 = _bfs(mr65, mr65 * math.sqrt(2.0), reverse=True)
    near_sw = binary_dilation(street_mask, iterations=4) & (~blocked)
    tier2_cells = int((reach & near_sw & (~esc45)).sum())
    tier3_cells = int((reach & near_sw & (~esc65)).sum())
    print(f"[TrapAudit] drop_reachable={int(reach.sum()):,} | urban_tier2_45deg={tier2_cells} | urban_tier3_65deg={tier3_cells}")
    assert tier3_cells == 0, f"Found {tier3_cells} Tier-3 urban trap cells exceeding 65 deg scramble escape"
    return tier2_cells, tier3_cells


def _run_negative_control_test() -> None:
    """Synthetic test: acute 20-deg T, 90-deg sharp bend, 2.5m staggered 4-way pair, buried underpass."""
    hm = np.zeros((bake_sion.GRID_RES, bake_sion.GRID_RES), dtype=np.float32)

    def make_edge(uid: int, obj: int, coords: list[tuple[float, float]], stufe: int = 0, z_val: float = 0.0) -> dict:
        hw, sw, tb, cl, el = ROAD_SPECS[obj]
        arr = np.asarray(coords, dtype=np.float64)
        # Filter buried underpass identically to main reader
        dem_s = _sample_hm(hm, arr[:, 0], arr[:, 1])
        z3d = np.full(len(arr), z_val, dtype=np.float64)
        if (stufe < 0 and np.max(dem_s - z3d) > 2.0) or (stufe > 0 and np.min(dem_s - z3d) < -2.0):
            return {"dropped": True}
        feat = (FEAT_DASHED_CENTERLINE if cl else 0) | (FEAT_CONTINUOUS_EDGE_LINE if el else 0)
        return {
            "uid": uid, "obj": obj, "kun": 100, "stufe": stufe, "kreisel": 1, "name": "Synth",
            "coords": arr, "z0": z_val, "z1": z_val, "hw": hw, "sw": sw, "tier_bias": tb,
            "old_town": False, "road_surf": SURF_ASPHALT, "base_feat": feat,
        }

    raw_defs = [
        # Staggered 4-way pair separated by 2.5m along X: (0,0)-(2.5,0) with 4 spokes
        (0, 9, [(0.0, 0.0), (2.5, 0.0)], 0, 0.0),
        (1, 9, [(0.0, 0.0), (-30.0, 0.0)], 0, 0.0),
        (2, 9, [(0.0, 0.0), (0.0, 30.0)], 0, 0.0),
        (3, 9, [(2.5, 0.0), (30.0, 0.0)], 0, 0.0),
        (4, 9, [(2.5, 0.0), (2.5, -30.0)], 0, 0.0),
        # Acute 20-deg 3-way T at (100, 0)
        (5, 10, [(100.0, 0.0), (70.0, 0.0)], 0, 0.0),
        (6, 10, [(100.0, 0.0), (130.0, 0.0)], 0, 0.0),
        (7, 10, [(100.0, 0.0), (100.0 + 30.0 * math.cos(math.radians(20.0)), 30.0 * math.sin(math.radians(20.0)))], 0, 0.0),
        # 90-deg sharp bend at (200, 30)
        (8, 9, [(200.0, 0.0), (200.0, 30.0), (230.0, 30.0)], 0, 0.0),
        # Buried underpass (must be dropped)
        (9, 10, [(-50.0, -50.0), (50.0, -50.0)], -2, -5.0),
    ]
    edges = []
    dropped = 0
    for uid, obj, coords, stufe, zv in raw_defs:
        ed = make_edge(len(edges), obj, coords, stufe=stufe, z_val=zv)
        if ed.get("dropped"):
            dropped += 1
        else:
            edges.append(ed)
    assert dropped == 1, f"Expected buried underpass dropped=1, got {dropped}"

    g = build_road_graph(edges)
    # 2.5m staggered pair must consolidate into 1 multi-node cluster + 1 acute 20-deg cluster = 2 clusters total
    assert len(g["junc_clusters"]) == 2, f"Expected 2 clusters (staggered+acute), got {len(g['junc_clusters'])}"
    for k, sb in g["ideal_sb"].items():
        assert sb <= 15.0, f"Setback spike on {k}: {sb}"

    tiles = {(tx, tz): TileStreetBuilder(tx, tz) for tz in range(TILE_GRID) for tx in range(TILE_GRID)}
    audit_ctx = _build_chains_and_emit_topology(tiles, hm, g, [], [], STRtree([]), emit_collision=True)
    assert all(p.is_valid and p.is_simple for p in audit_ctx["junc_polys"])
    # Check no tile has inverted normal
    for tb in tiles.values():
        if not tb.r_tris:
            continue
        for i_t, tri in enumerate(tb.r_tris):
            if (tb.r_feat[i_t] & FEAT_OUTER_SKIRT) == 0 and tb.r_surf[i_t] != SURF_GRANITE_CURB:
                n = np.cross(tri[1] - tri[0], tri[2] - tri[0])
                ny = float(n[1]) / max(1e-9, float(np.linalg.norm(n)))
                assert ny > 0.30, f"Synthetic inverted tri ny={ny}"
    print("[NegControl] PASS: buried underpass rejected, 2.5m staggered pair consolidated, 20-deg acute + 90-deg bend clean.")


def _sample_rail_bridge_y(
    hm: np.ndarray,
    pts_xz: np.ndarray,
    water_mask: np.ndarray | None,
) -> tuple[np.ndarray, np.ndarray]:
    dem_raw = _sample_hm(hm, pts_xz[:, 0], pts_xz[:, 1])
    is_bridge = np.zeros(len(pts_xz), dtype=bool)
    if water_mask is None or len(pts_xz) < 2:
        return dem_raw, is_bridge

    diffs = np.diff(pts_xz, axis=0)
    lens = np.hypot(diffs[:, 0], diffs[:, 1])
    s_pts = np.concatenate([[0.0], np.cumsum(lens)])
    tot = float(s_pts[-1])
    if tot < 1.0:
        return dem_raw, is_bridge

    n_fine = max(2, int(math.ceil(tot)) + 1)
    s_fine = np.linspace(0.0, tot, n_fine)
    pts_fine = np.column_stack([
        np.interp(s_fine, s_pts, pts_xz[:, 0]),
        np.interp(s_fine, s_pts, pts_xz[:, 1]),
    ])
    w_res = water_mask.shape[0]
    ix_w = np.clip(np.round((pts_fine[:, 0] + HALF_EXTENT_M) / ARENA_SIZE_M * (w_res - 1)).astype(np.int32), 0, w_res - 1)
    iz_w = np.clip(np.round((pts_fine[:, 1] + HALF_EXTENT_M) / ARENA_SIZE_M * (w_res - 1)).astype(np.int32), 0, w_res - 1)
    w_fine = water_mask[iz_w, ix_w]
    if not np.any(w_fine):
        return dem_raw, is_bridge

    h_fine = _sample_hm(hm, pts_fine[:, 0], pts_fine[:, 1]).astype(np.float64)
    hw = 80
    lmax = np.array([h_fine[max(0, k - hw) : k + 1].max() for k in range(n_fine)], dtype=np.float64)
    rmax = np.array([h_fine[k : min(n_fine, k + hw + 1)].max() for k in range(n_fine)], dtype=np.float64)
    sag = np.minimum(lmax, rmax) - h_fine
    bridge_span = w_fine | (sag >= 0.15)
    h_out = h_fine.copy()
    i = 0
    while i < n_fine:
        if not bridge_span[i]:
            i += 1
            continue
        j = i
        while j + 1 < n_fine and bridge_span[j + 1]:
            j += 1
        if np.any(w_fine[i : j + 1]):
            a0 = 0 if i <= 3 else max(0, i - 1)
            a1 = n_fine - 1 if j >= n_fine - 4 else min(n_fine - 1, j + 1)
            if a1 > a0:
                t = (s_fine[a0 : a1 + 1] - s_fine[a0]) / max(1e-6, s_fine[a1] - s_fine[a0])
                chord = h_fine[a0] + t * (h_fine[a1] - h_fine[a0])
                h_out[a0 : a1 + 1] = np.maximum(h_out[a0 : a1 + 1], chord)
        i = j + 1

    dem_c = np.interp(s_pts, s_fine, h_out).astype(np.float64)
    is_bridge = (dem_c - dem_raw) > 0.6
    return dem_c, is_bridge


def _build_rail_strip(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    hm: np.ndarray,
    pts_xz: np.ndarray,
    emit_collision: bool = True,
    water_mask: np.ndarray | None = None,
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

    dem_c, is_bridge = _sample_rail_bridge_y(hm, pts_xz, water_mask)
    y_ballast = dem_c + 0.12
    y_track = dem_c + 0.18
    y_skirt = dem_c - 0.25

    w_track = 1.15
    w_bal = 2.35
    hw_dm = 24

    seg_skip_l_curb = [False] * (n_pts - 1)
    seg_skip_l_sw = [False] * (n_pts - 1)
    seg_skip_r_curb = [False] * (n_pts - 1)
    seg_skip_r_sw = [False] * (n_pts - 1)
    seg_clipped = [False] * (n_pts - 1)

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

        _emit_outer_skirt_seg(
            tb, hm, bl0, bl1, False, -float(nr0[0] + nr1[0]), -float(nr0[1] + nr1[1]),
            0.35, u0, u1, -w_bal, -(w_bal + 0.35), SURF_RAIL_BALLAST, hw_dm, ao_top=210, ao_bot=165,
            overpass0=bool(is_bridge[i]), overpass1=bool(is_bridge[i + 1]),
            ref_pt=(float(tl0[0]), float(tl0[2])),
            ref_pt2=(float(tl1[0]), float(tl1[2])),
        )
        _emit_outer_skirt_seg(
            tb, hm, br0, br1, True, float(nr0[0] + nr1[0]), float(nr0[1] + nr1[1]),
            0.35, u0, u1, +w_bal, +(w_bal + 0.35), SURF_RAIL_BALLAST, hw_dm, ao_top=210, ao_bot=165,
            overpass0=bool(is_bridge[i]), overpass1=bool(is_bridge[i + 1]),
            ref_pt=(float(tr0[0]), float(tr0[2])),
            ref_pt2=(float(tr1[0]), float(tr1[2])),
        )


def _build_rail_strip_col_only(
    tiles: dict[tuple[int, int], TileStreetBuilder],
    hm: np.ndarray,
    pts_xz: np.ndarray,
    water_mask: np.ndarray | None = None,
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

    dem_c, _ = _sample_rail_bridge_y(hm, pts_xz, water_mask)
    y_ballast = dem_c + 0.12
    w_bal = 2.35

    def pt(base_xz: np.ndarray, nr: np.ndarray, lat: float, y: float) -> np.ndarray:
        return np.array([base_xz[0] + nr[0] * lat, y, base_xz[1] + nr[1] * lat], dtype=np.float64)

    seg_skip_l_curb = [False] * (n_pts - 1)
    seg_skip_l_sw = [False] * (n_pts - 1)
    seg_skip_r_curb = [False] * (n_pts - 1)
    seg_skip_r_sw = [False] * (n_pts - 1)
    seg_clipped = [False] * (n_pts - 1)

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
    assert magic == b"RCGB" and ver in (1, 2)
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
    parser = argparse.ArgumentParser(description="Bake Sion Cut 13e-3 streets (RSTR), tracks (RDTK), and props/flags (RDPR).")
    parser.add_argument("--repo-root", default=str(Path(__file__).resolve().parents[3]))
    parser.add_argument("--cache-dir", default=os.path.join(os.environ.get("TEMP", "/tmp"), "sion-cache"))
    parser.add_argument("--streets-only", action="store_true", help="Bake and verify only streets_sion.rstr without rewriting RDTK/RDPR.")
    parser.add_argument("--props-only", action="store_true", help="Bake only props_sion.rdpr without rewriting RSTR/RDTK.")
    parser.add_argument("--verify", action="store_true", help="Run full post-bake geometric audit and synthetic negative control test.")
    args = parser.parse_args()

    if args.verify:
        _run_negative_control_test()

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
    water_mask_2048: np.ndarray | None = None
    surf_mask_path = out_dir / "terrain_surface_mask.png"
    if surf_mask_path.exists():
        sm_rgba = imagecodecs.png_decode(surf_mask_path.read_bytes())
        if sm_rgba.ndim == 3 and sm_rgba.shape[2] >= 4:
            water_mask_2048 = sm_rgba[..., 3] > 80
    tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
    if not tlm_gdb.exists():
        raise FileNotFoundError(f"Missing swissTLM3D GDB at {tlm_gdb}")

    landmarks, bldg_boxes, raw_bldg_boxes, bldg_zones = _read_cga_landmarks(out_dir / "buildings_cga.bin")
    bldg_tree = STRtree(bldg_boxes)
    raw_bldg_tree = STRtree(raw_bldg_boxes)

    # 0. Read TLM_GEBAEUDE_FOOTPRINT for exact building plinth faces (used by urban sidewalk-to-building infill aprons)
    _, _, wkb_fp, _ = pyogrio.raw.read(str(tlm_gdb), layer="TLM_GEBAEUDE_FOOTPRINT", bbox=bbox, columns=["OBJEKTART"])
    bldg_footprints: list[Polygon] = []
    for i in range(len(wkb_fp)):
        g = shp_wkb.loads(wkb_fp[i])
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            p = shapely.force_2d(shapely.affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0).intersection(arena_box)
            if not p.is_empty and p.area >= 6.0:
                if hasattr(p, "geoms"):
                    bldg_footprints.extend([gg for gg in p.geoms if isinstance(gg, Polygon) and gg.area >= 6.0])
                elif isinstance(p, Polygon):
                    bldg_footprints.append(p)
    print(f"[Footprints] loaded {len(bldg_footprints):,} TLM_GEBAEUDE_FOOTPRINT polygons for urban infill aprons")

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

    # 4b. Read TLM_FLIESSGEWAESSER VERLAUF==100 & TLM_BODENBEDECKUNG water polygons for stream bridges & bank clipping
    m_fg, _, wkb_fg, tbl_fg = pyogrio.raw.read(str(tlm_gdb), layer="TLM_FLIESSGEWAESSER", bbox=bbox, columns=["OBJEKTART", "VERLAUF"])
    f_fg = list(m_fg["fields"])
    io_fg, iv_fg = f_fg.index("OBJEKTART"), f_fg.index("VERLAUF")
    stream_lines_all: list[LineString] = []
    water_excl_polys: list[Polygon] = []
    for i in range(len(wkb_fg)):
        if int(tbl_fg[iv_fg][i]) != 100:
            continue
        obj_fg = int(tbl_fg[io_fg][i])
        g = shp_wkb.loads(wkb_fg[i])
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            ls = shapely.force_2d(shapely.affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).intersection(arena_box)
            for seg in (list(ls.geoms) if hasattr(ls, "geoms") else [ls]):
                if isinstance(seg, LineString) and seg.length >= 1.0:
                    stream_lines_all.append(seg)
                    if obj_fg != 0:
                        water_excl_polys.append(seg.buffer(2.6, quad_segs=2))
    m_bb, _, wkb_bb, tbl_bb = pyogrio.raw.read(str(tlm_gdb), layer="TLM_BODENBEDECKUNG", bbox=bbox, columns=["OBJEKTART"])
    io_bb = list(m_bb["fields"]).index("OBJEKTART")
    for i in range(len(wkb_bb)):
        if int(tbl_bb[io_bb][i]) in (5, 10):
            g = shp_wkb.loads(wkb_bb[i])
            for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
                p = shapely.force_2d(shapely.affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0).intersection(arena_box)
                if not p.is_empty and p.area > 1.0:
                    for gg in (list(p.geoms) if hasattr(p, "geoms") else [p]):
                        if isinstance(gg, Polygon) and gg.area > 1.0:
                            water_excl_polys.append(gg)
    stream_bridge_tree = STRtree(stream_lines_all) if stream_lines_all else None
    water_excl_tree = STRtree(water_excl_polys) if water_excl_polys else None

    # 5. Read TLM_STRASSE with 3D Z extraction and partition into Urban Built Streets vs Hillside Track Brushes
    m_st, _, wkb_st, tbl_st = pyogrio.raw.read(
        str(tlm_gdb), layer="TLM_STRASSE", bbox=bbox,
        columns=["OBJEKTART", "KUNSTBAUTE", "BELAGSART", "STUFE", "KREISEL", "STRASSENNAME", "NAME"],
    )
    f_st = list(m_st["fields"])
    io_st = f_st.index("OBJEKTART")
    ik_st = f_st.index("KUNSTBAUTE")
    ib_st = f_st.index("BELAGSART")
    ist_st = f_st.index("STUFE")
    ikr_st = f_st.index("KREISEL")
    isn_st = f_st.index("STRASSENNAME")
    in_st = f_st.index("NAME")

    urban_edges: list[dict] = []
    track_records: list[tuple[int, int, np.ndarray]] = []
    road_track_geoms: list[LineString] = []
    road_carriageway_geoms: list[tuple[LineString, float]] = []
    dropped_phantoms = 0
    dropped_sunken_ends: list[tuple[float, float, float]] = []

    for i in range(len(wkb_st)):
        obj = int(tbl_st[io_st][i])
        kun = int(tbl_st[ik_st][i])
        bel = int(tbl_st[ib_st][i])
        stufe = int(tbl_st[ist_st][i])
        kreisel = int(tbl_st[ikr_st][i])
        name = str(tbl_st[isn_st][i] or tbl_st[in_st][i] or "")

        # Exclude tunnels (kun == 1000) and steep stairs (kun == 900)
        if kun == 1000 or kun == 900:
            continue
        is_bridge = 200 <= kun <= 600

        g = shp_wkb.loads(wkb_st[i])
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            sub_t = shapely.affinity.affine_transform(
                sub, [1.0, 0.0, 0.0, 0.0, -1.0, 0.0, 0.0, 0.0, 1.0, -cE, cN, -base_elev]
            )
            raw3d = np.asarray(sub_t.coords, dtype=np.float64)
            # Keep Pont de Chandoline A9 lanes exclusive to CGA buildings_cga.bin
            if obj == 2 and kun == 200:
                mx_c = float(raw3d[:, 0].mean())
                mz_c = float(raw3d[:, 1].mean())
                if "chandoline" in name.lower() or (0.0 <= mx_c <= 400.0 and 700.0 <= mz_c <= 950.0):
                    continue
            ls = shapely.force_2d(sub_t).intersection(arena_box)
            for seg in (list(ls.geoms) if hasattr(ls, "geoms") else [ls]):
                if not isinstance(seg, LineString) or seg.length < 1.5:
                    continue

                crosses_stream = bool(
                    is_bridge
                    and stream_bridge_tree is not None
                    and any(stream_lines_all[int(si)].intersects(seg.buffer(2.0)) for si in stream_bridge_tree.query(seg.buffer(2.0)))
                )
                is_urban_bridge = is_bridge and ((obj in ROAD_SPECS and (bel == 100 or obj == 4)) or crosses_stream)

                if not is_bridge and bel == 200:
                    road_track_geoms.append(seg)
                    hw_seg = ROAD_SPECS[obj][0] if obj in ROAD_SPECS else 1.5
                    road_carriageway_geoms.append((seg, hw_seg))
                    track_records.append((obj, bel, np.asarray(seg.coords, dtype=np.float64)))
                elif not is_bridge and obj in (15, 16):
                    road_track_geoms.append(seg)
                    hw_seg = ROAD_SPECS[obj][0] if obj in ROAD_SPECS else 1.5
                    road_carriageway_geoms.append((seg, hw_seg))
                    mid_pt = seg.interpolate(0.5, normalized=True)
                    my = _sample_hm_scalar(hm, mid_pt.x, mid_pt.y)
                    in_reben = bool(reben_tree is not None and any(reben_polys[idx].contains(mid_pt) for idx in reben_tree.query(mid_pt)))
                    if in_reben or my > 14.0:
                        track_records.append((obj, bel, np.asarray(seg.coords, dtype=np.float64)))
                elif is_urban_bridge or (obj in ROAD_SPECS and (bel == 100 or obj == 4)):
                    # Interpolate 3D Z along raw3d and filter buried underpasses & elevated footbridges
                    ns = max(3, int(math.ceil(seg.length / 3.0)) + 1)
                    raw_ls2d = LineString(raw3d[:, :2])
                    raw_cum = np.concatenate([[0.0], np.cumsum(np.hypot(np.diff(raw3d[:, 0]), np.diff(raw3d[:, 1])))])
                    s_pts = np.linspace(0.0, seg.length, ns)
                    pts2d = np.array([seg.interpolate(sv).coords[0] for sv in s_pts], dtype=np.float64)
                    s_raw = np.array([raw_ls2d.project(Point(px, pz)) for px, pz in pts2d], dtype=np.float64)
                    z3d = np.interp(s_raw, raw_cum, raw3d[:, 2])
                    dem_s = _sample_hm(hm, pts2d[:, 0], pts2d[:, 1])
                    if not is_urban_bridge and ((stufe < 0 and float(np.max(dem_s - z3d)) > 2.0) or (stufe > 0 and float(np.min(dem_s - z3d)) < -2.0)):
                        dropped_phantoms += 1
                        if stufe < 0:
                            dropped_sunken_ends.append((float(pts2d[0, 0]), float(pts2d[0, 1]), float(z3d[0])))
                            dropped_sunken_ends.append((float(pts2d[-1, 0]), float(pts2d[-1, 1]), float(z3d[-1])))
                        continue

                    if obj in ROAD_SPECS:
                        hw, sw, tier_bias, has_cl, has_el = ROAD_SPECS[obj]
                    else:
                        hw, sw, tier_bias, has_cl, has_el = (1.6, 0.0, 0.004, False, False)
                    if is_urban_bridge:
                        hw = max(1.6, hw)

                    road_track_geoms.append(seg)
                    road_carriageway_geoms.append((seg, hw))

                    tol = 0.08 if kreisel == 2 else 0.35
                    simp = seg.simplify(tol, preserve_topology=True)
                    sc = np.asarray(simp.coords, dtype=np.float64)
                    if len(sc) >= 2:
                        mid_x = float(sc[:, 0].mean())
                        mid_z = float(sc[:, 1].mean())
                        old_town = _is_old_town_xz(mid_x, mid_z, name)
                        if obj in (12, 4):
                            road_surf = SURF_PLAZA_PAVES
                        elif old_town and obj in (9, 10, 11, 15, 16):
                            road_surf = SURF_OLD_TOWN_PAVES
                        elif obj in (15, 16):
                            road_surf = SURF_PLAZA_PAVES
                        else:
                            road_surf = SURF_ASPHALT
                        base_feat = 0
                        if has_cl and road_surf == SURF_ASPHALT:
                            base_feat |= FEAT_DASHED_CENTERLINE
                        if has_el and road_surf == SURF_ASPHALT:
                            base_feat |= FEAT_CONTINUOUS_EDGE_LINE

                        edge_rec = {
                            "uid": len(urban_edges),
                            "obj": obj,
                            "kun": kun,
                            "stufe": stufe,
                            "kreisel": kreisel,
                            "name": name,
                            "coords": sc,
                            "z0": float(z3d[0]),
                            "z1": float(z3d[-1]),
                            "dz_max": float(np.max(dem_s - z3d)),
                            "hw": hw,
                            "sw": sw,
                            "tier_bias": tier_bias,
                            "old_town": old_town,
                            "road_surf": road_surf,
                            "base_feat": base_feat,
                            "_pts3d_xy": pts2d,
                            "_pts3d_z": z3d,
                            "_pts3d_dem": dem_s,
                        }
                        if is_urban_bridge:
                            ya = max(float(z3d[0]), float(dem_s[0]) + 0.16)
                            yb = max(float(z3d[-1]), float(dem_s[-1]) + 0.16)
                            y_chord = ya + (s_pts / max(1e-6, seg.length)) * (yb - ya)
                            bridge_z = np.maximum(y_chord, np.where(z3d > dem_s + 0.45, z3d, dem_s + 0.15))
                            edge_rec["bridge_pts"] = (pts2d.copy(), bridge_z)
                            edge_rec["z0"] = float(bridge_z[0])
                            edge_rec["z1"] = float(bridge_z[-1])
                        urban_edges.append(edge_rec)

    # Drop sunken portal approach ramps directly touching dropped stufe<0 phantoms where 3D z drops > 1.8m below DEM
    # or dives beneath an adjacent upper road/plaza (e.g. Gare SBB underpass portal ramp).
    if dropped_sunken_ends and urban_edges:
        edge_lines = [LineString(e["coords"]) for e in urban_edges]
        edge_tree = STRtree(edge_lines)
        kept_edges: list[dict] = []
        for idx, e in enumerate(urban_edges):
            c = e["coords"]
            seg_len = float(edge_lines[idx].length)
            touches_phantom = False
            if seg_len < 30.0 and e["kun"] == 100:
                for ex_p, ez_p, ez3 in ((float(c[0, 0]), float(c[0, 1]), e["z0"]), (float(c[-1, 0]), float(c[-1, 1]), e["z1"])):
                    if any(math.hypot(ex_p - px, ez_p - pz) <= 0.25 and abs(ez3 - pz3) < 2.0 for px, pz, pz3 in dropped_sunken_ends):
                        touches_phantom = True
                        break
            drop_ramp = False
            if touches_phantom:
                if e["dz_max"] > 1.8:
                    drop_ramp = True
                elif e["dz_max"] > 1.0:
                    z_mid = 0.5 * (e["z0"] + e["z1"])
                    for oi in edge_tree.query(edge_lines[idx].buffer(e["hw"] + 6.0)):
                        oi = int(oi)
                        if oi == idx:
                            continue
                        oe = urban_edges[oi]
                        if edge_lines[idx].distance(edge_lines[oi]) <= e["hw"] + oe["hw"] + 0.5:
                            if 0.5 * (oe["z0"] + oe["z1"]) - z_mid > 2.5:
                                drop_ramp = True
                                break
            if drop_ramp:
                dropped_phantoms += 1
            else:
                e["uid"] = len(kept_edges)
                kept_edges.append(e)
        urban_edges = kept_edges

    # Mark surface Autobahn overpass spans crossing stufe<0 underpasses so they bridge at 3D height instead of dipping into the underpass pit
    underpass_lines = [LineString(e["coords"]) for e in urban_edges if e["stufe"] < 0]
    if underpass_lines:
        up_tree = STRtree(underpass_lines)
        for e in urban_edges:
            if e["obj"] == 2 and e["stufe"] >= 0:
                p2d = e["_pts3d_xy"]
                z3 = e["_pts3d_z"]
                ds_e = e["_pts3d_dem"]
                ov_mask = np.zeros(len(p2d), dtype=bool)
                for k_ov in range(len(p2d)):
                    if float(z3[k_ov] - ds_e[k_ov]) > 3.5:
                        pt_ov = Point(float(p2d[k_ov, 0]), float(p2d[k_ov, 1]))
                        if any(underpass_lines[int(ui)].distance(pt_ov) <= 16.0 for ui in up_tree.query(pt_ov.buffer(16.5))):
                            ov_mask[k_ov] = True
                if np.any(ov_mask):
                    e["overpass_pts"] = (p2d[ov_mask], z3[ov_mask])
    for e in urban_edges:
        e.pop("_pts3d_xy", None)
        e.pop("_pts3d_z", None)
        e.pop("_pts3d_dem", None)

    print(f"[Graph] urban_edges={len(urban_edges):,} | dropped_phantoms={dropped_phantoms}")
    graph = build_road_graph(urban_edges)
    print(
        f"[Graph] nodes={len(graph['node_pos']):,} | clusters={len(graph['junc_clusters'])} | "
        f"roundabouts={len(graph['roundabouts'])} | pruned_stubs={sum(1 for e in urban_edges if e['pruned'])}"
    )

    # 4c. Read TLM_VERKEHRSAREAL ({5, 8, 10}) & TLM_VERKEHRSBAUTE_PLY (4) for wall-to-wall Civic Plazas
    avail_tlm_layers = {str(row[0]) for row in pyogrio.list_layers(str(tlm_gdb))}
    civic_plaza_polys: list[tuple[Polygon, int]] = []
    if "TLM_VERKEHRSAREAL" in avail_tlm_layers:
        m_vk, _, wkb_vk, tbl_vk = pyogrio.raw.read(str(tlm_gdb), layer="TLM_VERKEHRSAREAL", bbox=bbox, columns=["OBJEKTART"])
        io_vk = list(m_vk["fields"]).index("OBJEKTART")
        for i in range(len(wkb_vk)):
            raw_o = tbl_vk[io_vk][i]
            if wkb_vk[i] is None or raw_o is None:
                continue
            if int(raw_o) in (5, 8, 10):
                g = shp_wkb.loads(wkb_vk[i])
                if g is None or g.is_empty:
                    continue
                for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
                    if sub is None or sub.is_empty:
                        continue
                    p = shapely.force_2d(shapely.affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0).intersection(arena_box)
                    for gg in (list(p.geoms) if hasattr(p, "geoms") else [p]):
                        if isinstance(gg, Polygon) and not gg.is_empty and gg.area >= 120.0:
                            pc = gg.centroid
                            is_ot_plaza = (-230.0 <= float(pc.x) <= 60.0 and -360.0 <= float(pc.y) <= -80.0)
                            civic_plaza_polys.append((gg, SURF_OLD_TOWN_PAVES if is_ot_plaza else SURF_PLAZA_PAVES))
    if "TLM_VERKEHRSBAUTE_PLY" in avail_tlm_layers:
        m_vkb, _, wkb_vkb, tbl_vkb = pyogrio.raw.read(str(tlm_gdb), layer="TLM_VERKEHRSBAUTE_PLY", bbox=bbox, columns=["OBJEKTART"])
        io_vkb = list(m_vkb["fields"]).index("OBJEKTART")
        for i in range(len(wkb_vkb)):
            raw_o = tbl_vkb[io_vkb][i]
            if wkb_vkb[i] is None or raw_o is None:
                continue
            if int(raw_o) == 4:
                g = shp_wkb.loads(wkb_vkb[i])
                if g is None or g.is_empty:
                    continue
                for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
                    if sub is None or sub.is_empty:
                        continue
                    p = shapely.force_2d(shapely.affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0).intersection(arena_box)
                    for gg in (list(p.geoms) if hasattr(p, "geoms") else [p]):
                        if isinstance(gg, Polygon) and not gg.is_empty and gg.area >= 120.0:
                            pc = gg.centroid
                            is_ot_plaza = (-230.0 <= float(pc.x) <= 60.0 and -360.0 <= float(pc.y) <= -80.0)
                            civic_plaza_polys.append((gg, SURF_OLD_TOWN_PAVES if is_ot_plaza else SURF_PLAZA_PAVES))

    # Build RSTR 16x16 street/rail/pitch tiles
    tiles: dict[tuple[int, int], TileStreetBuilder] = {(tx, tz): TileStreetBuilder(tx, tz) for tz in range(TILE_GRID) for tx in range(TILE_GRID)}
    topo_res = _build_chains_and_emit_topology(
        tiles, hm, graph, bus_stops, bldg_boxes, bldg_tree, emit_collision=True,
        bldg_footprints=bldg_footprints,
        rail_lines=rail_lines,
        water_excl_polys=water_excl_polys,
        water_excl_tree=water_excl_tree,
        civic_plaza_polys=civic_plaza_polys,
    )
    total_urban_len = topo_res["total_urban_len"]
    shelter_placements = topo_res["shelter_placements"]
    lantern_candidates = topo_res["lantern_candidates"]
    mailbox_candidates = topo_res["mailbox_candidates"]

    # Add SBB rail beds & Stade pitch chalk lines to RSTR
    for rpts in rail_lines:
        _build_rail_strip(tiles, hm, rpts, emit_collision=False, water_mask=water_mask_2048)
        col_rpts = _resample_polyline(np.asarray(LineString(rpts).simplify(1.5, preserve_topology=True).coords, dtype=np.float64), 18.0)
        _build_rail_strip_col_only(tiles, hm, col_rpts, water_mask=water_mask_2048)
    pitch_meta = landmarks.get("Stade de Tourbillon Pitch")
    pitch_top_y = float(pitch_meta[4]) if pitch_meta is not None else 8.62
    _build_stade_pitch_overlay(tiles, stade_pitch, pitch_top_y)

    if not args.props_only:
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
        print(f"[RSTR] {rstr_path.name}: {rstr_path.stat().st_size / 1048576:.2f} MiB ({rstr_path.stat().st_size:,} B) | tiles={populated_tiles}/256 | urbanLen={total_urban_len:,.1f} m | verts={total_rv:,} tris={total_ri // 3:,} colTris={total_ct:,}")

        _verify_rstr_invariants(rstr_path, topo_res, dropped_phantoms, out_dir=out_dir)
        if args.verify:
            audit_trapped_urban_pockets(rstr_path, hm, bldg_footprints)

        if args.streets_only:
            return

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
    union_reben = shapely.unary_union(reben_polys) if reben_polys else Polygon()
    # ~9.0m x 10.0m spacing across ~1.36M m^2 cleared area yields ~11,000 trellis rows
    step_row = 9.0
    step_col = 10.0
    trellis_count = 0
    trellis_clearances: list[float] = []
    if not union_reben.is_empty:
        minx, minz, maxx, maxz = union_reben.bounds
    else:
        minx = minz = 0.0
        maxx = maxz = -10.0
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
    def _rcga_mesh_top_at(fx: float, fz: float) -> float:
        """Exact vertical raycast against actual RCGA collision triangles (single authority for building-mounted flags)."""
        tx_f = max(0, min(TILE_GRID - 1, int(math.floor((fx + HALF_EXTENT_M) / TILE_SIZE_M))))
        tz_f = max(0, min(TILE_GRID - 1, int(math.floor((fz + HALF_EXTENT_M) / TILE_SIZE_M))))
        rpath = out_dir / "tiles" / f"city_{tx_f}_{tz_f}.rcga"
        if not rpath.exists():
            raise RuntimeError(f"Missing RCGA tile {rpath.name} for hero flag at ({fx:.2f}, {fz:.2f})")
        rdata = rpath.read_bytes()
        rpayload = zlib.decompress(rdata[24:])
        rb_cnt = struct.unpack_from("<I", rdata, 16)[0]
        ro = 0
        hdrs = []
        tot_s = 0
        for _ in range(rb_cnt):
            h = struct.unpack_from("<HBB3f3fII", rpayload, ro)
            ro += 36
            hdrs.append(h)
            tot_s += h[1]
        shs = [struct.unpack_from("<4I", rpayload, ro + i * 16) for i in range(tot_s)]
        ro += tot_s * 16
        sp = 0
        best_y: float | None = None
        for h in hdrs:
            zc = h[1]
            orig = np.array(h[3:6], dtype=np.float64)
            sc = np.array(h[6:9], dtype=np.float64)
            for _zi in range(zc):
                rv_c, ri_c, cv_c, ci_c = shs[sp]
                sp += 1
                ro += rv_c * 16 + ri_c * 2
                cv = np.frombuffer(rpayload, dtype="<i2", count=cv_c * 8, offset=ro).reshape(cv_c, 8)[:, :3]
                ro += cv_c * 16
                ci = np.frombuffer(rpayload, dtype="<u2", count=ci_c, offset=ro)
                ro += ci_c * 2
                pos = orig[None, :] + cv.astype(np.float64) * sc[None, :]
                if fx < float(pos[:, 0].min()) - 0.05 or fx > float(pos[:, 0].max()) + 0.05:
                    continue
                if fz < float(pos[:, 2].min()) - 0.05 or fz > float(pos[:, 2].max()) + 0.05:
                    continue
                tris = pos[ci.reshape(-1, 3)]
                a, b, c = tris[:, 0], tris[:, 1], tris[:, 2]
                v0x, v0z = b[:, 0] - a[:, 0], b[:, 2] - a[:, 2]
                v1x, v1z = c[:, 0] - a[:, 0], c[:, 2] - a[:, 2]
                denom = v0x * v1z - v0z * v1x
                valid = np.abs(denom) > 1e-8
                if not np.any(valid):
                    continue
                dx = fx - a[valid, 0]
                dz = fz - a[valid, 2]
                inv_d = 1.0 / denom[valid]
                u = (dx * v1z[valid] - dz * v1x[valid]) * inv_d
                v = (v0x[valid] * dz - v0z[valid] * dx) * inv_d
                inside = (u >= -1e-4) & (v >= -1e-4) & (u + v <= 1.0 + 1e-4)
                if np.any(inside):
                    ys = a[valid, 1][inside] + u[inside] * (b[valid, 1][inside] - a[valid, 1][inside]) + v[inside] * (c[valid, 1][inside] - a[valid, 1][inside])
                    hy = float(np.max(ys))
                    if best_y is None or hy > best_y:
                        best_y = hy
        if best_y is None:
            raise RuntimeError(f"Hero building flag at ({fx:.2f}, {fz:.2f}) missed all RCGA collision triangles in tile ({tx_f}, {tz_f})")
        return best_y - 0.05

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
        (PROP_VALAIS_FLAG_13, 349.02, _rcga_mesh_top_at(349.02, -487.97), -487.97, 0.40, 1.35, 0),  # Château de Tourbillon East Watchtower parapet
        (PROP_SION_FLAG_2,    323.50, _rcga_mesh_top_at(323.50, -524.00), -524.00, 0.20, 1.25, 0),  # Tourbillon Donjon
        (PROP_VALAIS_FLAG_13, 112.64, _rcga_mesh_top_at(112.64, -207.24), -207.24, 0.50, 1.30, 0),  # Basilique de Valère rampart wall
        (PROP_SION_FLAG_2,    142.00, _rcga_mesh_top_at(142.00, -224.00), -224.00, 0.10, 1.20, 0),  # Valère gate bastion
        (PROP_SION_FLAG_2,   -161.40, _rcga_mesh_top_at(-161.40, -319.90), -319.90, 1.57, 1.15, 0),  # Hôtel de Ville clocktower
        (PROP_VALAIS_FLAG_13, 985.00, _rcga_mesh_top_at(985.00, -115.00), -115.00, 0.55, 1.30, 0),  # Stade de Tourbillon North Stand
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
    print(f"[Sion Cut 13e-2] Total assets/maps/sion = {total_assets_bytes / 1048576:.2f} MiB / {MAX_TOTAL_ASSETS_BYTES / 1048576:.2f} MiB")
    if total_assets_bytes > MAX_TOTAL_ASSETS_BYTES:
        raise RuntimeError(f"Asset budget exceeded: {total_assets_bytes} > {MAX_TOTAL_ASSETS_BYTES}")


if __name__ == "__main__":
    main()
