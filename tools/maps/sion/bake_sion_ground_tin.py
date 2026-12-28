#!/usr/bin/env python3
"""
Unified +/-1536m 16x16 PSLG Constrained Delaunay TIN Baker for Sion, Switzerland.

Emits `assets/maps/sion/ground_sion.rsgd` (RSGD v1 uint32):
  - Reuses `bake_sion_streets_planar.build_planar_streets()` raw float64 TileStreetBuilder
    decks (`r_tris`/`c_tris` prior to int16 quantization), storing `hw_dm` in byte 25 (`COLOR.a`).
  - Partitions the remaining basin area per 192m tile into strictly disjoint vector
    polygons via Shapely/GEOS 3.14:
      * RiverShingle (13): TLM_BODENBEDECKUNG {5,10} + VERLAUF==100 streams (open La Sionne)
      * ForestFloor (11): TLM_BODENBEDECKUNG {6,12,14}
      * AlpineRock (12): TLM_BODENBEDECKUNG {1,2} (render tucked under valere_tourbillon_cliffs.rclf)
      * VineyardSoil (10): TLM_NUTZUNGSAREAL {17}
      * SetbackGravel (15): urban complement inside TLM_SIEDLUNGSNAME / TLM_NUTZUNGSAREAL
        {0,4,5,9,10,14,19,21,23,25} (solid ground under buildings)
      * MeadowTurf (9): remaining complement covering 100% of every 192m tile
  - Extrudes single-sided vector CanalWall (14) and GraniteCurb (3) retaining walls where
    |dy| >= 0.45m (excluding buildings/bridges, keeping La Sionne open with bridges).
  - Adds smooth vector-offset RailBallast (5) embankment slopes flanking ground rail runs.
  - Enforces exact 4.0m + crossing-vertex conformity along all 15 interior 192m X/Z tile seams
    and locks outer +/-1536m rim vertices to exact bilinear `heightmap_outer.u16z`.
"""

from __future__ import annotations

import argparse
from collections import defaultdict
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
import pyogrio
import pyogrio.raw
import shapely
from shapely import affinity, box as shp_box, constrained_delaunay_triangles, wkb as shp_wkb
from shapely.geometry import LineString, Point, Polygon
from shapely.ops import linemerge, unary_union
from shapely.prepared import prep
from shapely.strtree import STRtree

sys.path.insert(0, str(Path(__file__).resolve().parent))
import bake_sion  # noqa: E402
import bake_sion_streets_planar as bsp  # noqa: E402
import cga_builder  # noqa: E402

ARENA_SIZE_M = bsp.ARENA_SIZE_M
HALF_EXTENT_M = bsp.HALF_EXTENT_M
TILE_GRID = bsp.TILE_GRID
TILE_SIZE_M = bsp.TILE_SIZE_M

RSGD_MAGIC = b"RSGD"
RSGD_VERSION = 1
RSGD_HEADER_BYTES = 40
RSGD_DIR_ENTRY_BYTES = 28
RSGD_RENDER_VERTEX_BYTES = 26
RSGD_COL_VERTEX_BYTES = 12
RSGD_MAX_BYTES = 110 * 1024 * 1024

# SionGroundSurfaceClass (matches SionGroundCatalog.cs 0..15)
SURF_ASPHALT = bsp.SURF_ASPHALT
SURF_OLD_TOWN_PAVES = bsp.SURF_OLD_TOWN_PAVES
SURF_SIDEWALK_GRANITE = bsp.SURF_SIDEWALK_GRANITE
SURF_GRANITE_CURB = bsp.SURF_GRANITE_CURB
SURF_PLAZA_PAVES = bsp.SURF_PLAZA_PAVES
SURF_RAIL_BALLAST = bsp.SURF_RAIL_BALLAST
SURF_STEEL_RAIL_TIMBER = bsp.SURF_STEEL_RAIL_TIMBER
SURF_STADIUM_PITCH_MARKINGS = bsp.SURF_STADIUM_PITCH_MARKINGS
SURF_ROUNDABOUT_ISLAND = bsp.SURF_ROUNDABOUT_ISLAND
SURF_MEADOW_TURF = 9
SURF_VINEYARD_SOIL = 10
SURF_FOREST_FLOOR = 11
SURF_ALPINE_ROCK = 12
SURF_RIVER_SHINGLE = 13
SURF_CANAL_WALL = 14
SURF_SETBACK_GRAVEL = 15

HORIZ_DECK_SURFS = frozenset({
    SURF_ASPHALT,
    SURF_OLD_TOWN_PAVES,
    SURF_SIDEWALK_GRANITE,
    SURF_PLAZA_PAVES,
    SURF_RAIL_BALLAST,
    SURF_STEEL_RAIL_TIMBER,
    SURF_STADIUM_PITCH_MARKINGS,
    SURF_ROUNDABOUT_ISLAND,
})

SMOOTH_GROUND_SURFS = frozenset({
    SURF_MEADOW_TURF,
    SURF_VINEYARD_SOIL,
    SURF_FOREST_FLOOR,
    SURF_ALPINE_ROCK,
    SURF_RIVER_SHINGLE,
    SURF_SETBACK_GRAVEL,
})

SEAM_STEP_M = 4.0
RIM_BLEND_M = 12.0
WALL_DY_THRESHOLD_M = 0.45
WALL_BATTER_M = 0.07
RAIL_EMBANK_W_M = 2.0

HERO_CLIFF_BOUNDS = (0.0, -750.0, 780.0, 650.0)  # x0, z0, w, h of valere_tourbillon_cliff_mask.png


class OuterRimOracle:
    """Exact bilinear sampler for heightmap_outer.u16z matching terrain_surface.gdshader:119-125."""

    def __init__(self, hm_outer: np.ndarray, outer_size_m: float, outer_grid_res: int) -> None:
        self.hm = hm_outer.astype(np.float64, copy=False)
        self.outer_size = float(outer_size_m)
        self.half_outer = self.outer_size * 0.5
        self.res = int(outer_grid_res)
        self.step = self.outer_size / max(1, self.res - 1)

    def sample_scalar(self, wx: float, wz: float) -> float:
        fx = min(float(self.res - 1), max(0.0, (wx + self.half_outer) / self.step))
        fz = min(float(self.res - 1), max(0.0, (wz + self.half_outer) / self.step))
        x0 = min(self.res - 2, int(math.floor(fx)))
        z0 = min(self.res - 2, int(math.floor(fz)))
        tx = fx - x0
        tz = fz - z0
        r0 = self.hm[z0]
        r1 = self.hm[z0 + 1]
        a = float(r0[x0]) * (1.0 - tx) + float(r0[x0 + 1]) * tx
        b = float(r1[x0]) * (1.0 - tx) + float(r1[x0 + 1]) * tx
        return a * (1.0 - tz) + b * tz

    def sample_vec(self, wx: np.ndarray, wz: np.ndarray) -> np.ndarray:
        fx = np.clip((wx + self.half_outer) / self.step, 0.0, float(self.res - 1))
        fz = np.clip((wz + self.half_outer) / self.step, 0.0, float(self.res - 1))
        x0 = np.minimum(self.res - 2, np.floor(fx).astype(np.int32))
        z0 = np.minimum(self.res - 2, np.floor(fz).astype(np.int32))
        tx = fx - x0
        tz = fz - z0
        a = self.hm[z0, x0] * (1.0 - tx) + self.hm[z0, x0 + 1] * tx
        b = self.hm[z0 + 1, x0] * (1.0 - tx) + self.hm[z0 + 1, x0 + 1] * tx
        return a * (1.0 - tz) + b * tz

    def blend_rim_scalar(self, wx: float, wz: float, y_inner: float) -> float:
        d_rim = HALF_EXTENT_M - max(abs(wx), abs(wz))
        if d_rim >= RIM_BLEND_M:
            return y_inner
        y_out = self.sample_scalar(wx, wz)
        if d_rim <= 1e-4:
            return y_out
        w = 0.5 * (1.0 + math.cos(math.pi * d_rim / RIM_BLEND_M))
        return y_inner * (1.0 - w) + y_out * w

    def blend_rim_vec(self, wx: np.ndarray, wz: np.ndarray, y_inner: np.ndarray) -> np.ndarray:
        d_rim = HALF_EXTENT_M - np.maximum(np.abs(wx), np.abs(wz))
        mask = d_rim < RIM_BLEND_M
        if not np.any(mask):
            return y_inner
        out = y_inner.copy()
        y_out = self.sample_vec(wx[mask], wz[mask])
        dr = d_rim[mask]
        w = np.where(dr <= 1e-4, 1.0, 0.5 * (1.0 + np.cos(math.pi * dr / RIM_BLEND_M)))
        out[mask] = y_inner[mask] * (1.0 - w) + y_out * w
        return out


class HeroCliffTuckOracle:
    """Exact valere_tourbillon_cliffs.rclf surface height oracle & mask for cliff tuck clamping."""

    def __init__(self, mask_u8: np.ndarray, rclf_path: Path, cell_m: float = 2.0) -> None:
        self.mask_u8 = mask_u8
        self.mask = mask_u8.astype(np.float64) / 255.0
        self.h, self.w = self.mask.shape
        self.bx0, self.bz0, self.bw, self.bh = HERO_CLIFF_BOUNDS

        raw = rclf_path.read_bytes()
        hdr = raw[:64]
        magic, ver, nv, ni, x0, y0, z0, x1, y1, z1, _uv, _md, ul, cl, _res = struct.unpack("<4sIII3f3fffII8s", hdr)
        if magic != b"RCLF" or ver != 1:
            raise RuntimeError(f"Unexpected RCLF header in {rclf_path}")
        payload = zlib.decompress(raw[64 : 64 + cl])
        if len(payload) != ul:
            raise RuntimeError(f"RCLF decompressed size mismatch in {rclf_path}")
        vdtype = np.dtype([
            ("px", "<f4"), ("py", "<f4"), ("pz", "<f4"),
            ("nx", "<f4"), ("ny", "<f4"), ("nz", "<f4"),
            ("u", "<f4"), ("v", "<f4"),
            ("rgba", "<u4"),
        ])
        va = np.frombuffer(payload[: nv * 36], dtype=vdtype)
        ia = np.frombuffer(payload[nv * 36 : nv * 36 + ni * 4], dtype="<u4").reshape(-1, 3)
        self.rclf_pos = np.column_stack([va["px"], va["py"], va["pz"]]).astype(np.float64)
        self.rclf_tris = ia
        self.rx0, _, self.rz0 = float(x0), float(y0), float(z0)
        self.rx1, _, self.rz1 = float(x1), float(y1), float(z1)

        # Build 2.0m spatial hash grid over all RCLF triangles
        self.cell_m = float(cell_m)
        self.gx_n = int(math.ceil(self.bw / self.cell_m))
        self.gz_n = int(math.ceil(self.bh / self.cell_m))
        tpos = self.rclf_pos[ia]  # (T, 3, 3)
        self.tx0 = tpos[:, 0, 0]; self.ty0 = tpos[:, 0, 1]; self.tz0 = tpos[:, 0, 2]
        self.tx1 = tpos[:, 1, 0]; self.ty1 = tpos[:, 1, 1]; self.tz1 = tpos[:, 1, 2]
        self.tx2 = tpos[:, 2, 0]; self.ty2 = tpos[:, 2, 1]; self.tz2 = tpos[:, 2, 2]
        self.tdet = (self.tz1 - self.tz2) * (self.tx0 - self.tx2) + (self.tx2 - self.tx1) * (self.tz0 - self.tz2)

        ix_min = np.clip(np.floor((tpos[:, :, 0].min(axis=1) - self.bx0) / self.cell_m).astype(np.int32), 0, self.gx_n - 1)
        ix_max = np.clip(np.floor((tpos[:, :, 0].max(axis=1) - self.bx0) / self.cell_m).astype(np.int32), 0, self.gx_n - 1)
        iz_min = np.clip(np.floor((tpos[:, :, 2].min(axis=1) - self.bz0) / self.cell_m).astype(np.int32), 0, self.gz_n - 1)
        iz_max = np.clip(np.floor((tpos[:, :, 2].max(axis=1) - self.bz0) / self.cell_m).astype(np.int32), 0, self.gz_n - 1)

        buckets: list[list[int]] = [[] for _ in range(self.gx_n * self.gz_n)]
        for ti in range(len(ia)):
            x_a, x_b = int(ix_min[ti]), int(ix_max[ti])
            z_a, z_b = int(iz_min[ti]), int(iz_max[ti])
            for cz in range(z_a, z_b + 1):
                row = cz * self.gx_n
                for cx in range(x_a, x_b + 1):
                    buckets[row + cx].append(ti)
        self.cells: list[np.ndarray | None] = [
            np.asarray(b, dtype=np.int32) if b else None for b in buckets
        ]
        self._y_cache: dict[tuple[float, float], float | None] = {}

    def bbox_overlaps_mask(self, min_x: float, min_z: float, max_x: float, max_z: float) -> bool:
        if max_x < self.bx0 or min_x > self.bx0 + self.bw or max_z < self.bz0 or min_z > self.bz0 + self.bh:
            return False
        ix0 = max(0, min(self.w - 1, int(math.floor((min_x - self.bx0) / self.bw * (self.w - 1)))))
        ix1 = max(0, min(self.w - 1, int(math.ceil((max_x - self.bx0) / self.bw * (self.w - 1)))))
        iz0 = max(0, min(self.h - 1, int(math.floor((min_z - self.bz0) / self.bh * (self.h - 1)))))
        iz1 = max(0, min(self.h - 1, int(math.ceil((max_z - self.bz0) / self.bh * (self.h - 1)))))
        return bool(np.any(self.mask_u8[iz0 : iz1 + 1, ix0 : ix1 + 1] > 0))

    def query_rclf_min_y_scalar(self, wx: float, wz: float) -> float | None:
        if not (self.rx0 <= wx <= self.rx1 and self.rz0 <= wz <= self.rz1):
            return None
        key = (round(wx, 4), round(wz, 4))
        if key in self._y_cache:
            return self._y_cache[key]
        cx = int(math.floor((wx - self.bx0) / self.cell_m))
        cz = int(math.floor((wz - self.bz0) / self.cell_m))
        if not (0 <= cx < self.gx_n and 0 <= cz < self.gz_n):
            self._y_cache[key] = None
            return None
        cands = self.cells[cz * self.gx_n + cx]
        if cands is None:
            self._y_cache[key] = None
            return None
        det = self.tdet[cands]
        ok_det = np.abs(det) > 1e-9
        if not np.any(ok_det):
            self._y_cache[key] = None
            return None
        c = cands[ok_det]
        det = det[ok_det]
        w0 = ((self.tz1[c] - self.tz2[c]) * (wx - self.tx2[c]) + (self.tx2[c] - self.tx1[c]) * (wz - self.tz2[c])) / det
        w1 = ((self.tz2[c] - self.tz0[c]) * (wx - self.tx2[c]) + (self.tx0[c] - self.tx2[c]) * (wz - self.tz2[c])) / det
        w2 = 1.0 - w0 - w1
        hit = (w0 >= -1e-5) & (w1 >= -1e-5) & (w2 >= -1e-5)
        if not np.any(hit):
            self._y_cache[key] = None
            return None
        ys = w0[hit] * self.ty0[c[hit]] + w1[hit] * self.ty1[c[hit]] + w2[hit] * self.ty2[c[hit]]
        res = float(np.min(ys))
        self._y_cache[key] = res
        return res

    def clamp_scalar_y(self, wx: float, wy: float, wz: float, tuck_m: float = 0.35) -> float:
        if not (self.rx0 <= wx <= self.rx1 and self.rz0 <= wz <= self.rz1):
            return wy
        fx = min(float(self.w - 1), max(0.0, (wx - self.bx0) / self.bw * (self.w - 1)))
        fz = min(float(self.h - 1), max(0.0, (wz - self.bz0) / self.bh * (self.h - 1)))
        mv = int(self.mask_u8[int(round(fz)), int(round(fx))])
        if mv == 0:
            return wy
        ry = self.query_rclf_min_y_scalar(wx, wz)
        if ry is None:
            return wy
        scale = 1.0 if mv >= 200 else (mv / 200.0)
        cy = ry - tuck_m * scale
        return wy if wy <= cy else cy

    def clamp_positions_vec(self, pts_xyz: np.ndarray, tuck_m: float = 0.35) -> np.ndarray:
        """Clamp every vertex inside the cliff mask covered by RCLF to min(y, rclf_min_y - tuck_m)."""
        wx = pts_xyz[:, 0]
        wz = pts_xyz[:, 2]
        in_rclf = (wx >= self.rx0) & (wx <= self.rx1) & (wz >= self.rz0) & (wz <= self.rz1)
        if not np.any(in_rclf):
            return pts_xyz[:, 1]
        out_y = pts_xyz[:, 1].copy()
        idxs = np.where(in_rclf)[0]
        xs = wx[idxs]
        zs = wz[idxs]
        fx = np.clip((xs - self.bx0) / self.bw * (self.w - 1), 0.0, float(self.w - 1.001))
        fz = np.clip((zs - self.bz0) / self.bh * (self.h - 1), 0.0, float(self.h - 1.001))
        x0 = fx.astype(np.int32)
        z0 = fz.astype(np.int32)
        tx = fx - x0
        tz = fz - z0
        m00 = self.mask[z0, x0]
        m10 = self.mask[z0, x0 + 1]
        m01 = self.mask[z0 + 1, x0]
        m11 = self.mask[z0 + 1, x0 + 1]
        m = (m00 * (1.0 - tx) + m10 * tx) * (1.0 - tz) + (m01 * (1.0 - tx) + m11 * tx) * tz
        # Also catch nearest texel > 0 so mask edges are never missed
        nx_i = np.clip(np.rint(fx).astype(np.int32), 0, self.w - 1)
        nz_i = np.clip(np.rint(fz).astype(np.int32), 0, self.h - 1)
        has_mask = (m > 0.0) | (self.mask_u8[nz_i, nx_i] > 0)
        for k in np.where(has_mask)[0]:
            vi = int(idxs[k])
            rclf_y = self.query_rclf_min_y_scalar(float(wx[vi]), float(wz[vi]))
            if rclf_y is not None:
                scale = 1.0 if self.mask_u8[nz_i[k], nx_i[k]] >= 200 else max(float(m[k]), float(self.mask_u8[nz_i[k], nx_i[k]]) / 255.0)
                clamp_y = rclf_y - tuck_m * min(1.0, scale / (200.0 / 255.0))
                if out_y[vi] > clamp_y:
                    out_y[vi] = clamp_y
        return out_y


class TileGroundCollector:
    """Stores raw float64 render and collision triangles per 192m tile prior to RSGD v1 packing."""

    def __init__(self, tx: int, tz: int) -> None:
        self.tx = tx
        self.tz = tz
        self.origin_x = -HALF_EXTENT_M + tx * TILE_SIZE_M
        self.origin_z = -HALF_EXTENT_M + tz * TILE_SIZE_M
        self.r_tris: list[np.ndarray] = []
        self.r_uv: list[np.ndarray] = []
        self.r_surf: list[int] = []
        self.r_feat: list[int] = []
        self.r_ao: list[np.ndarray] = []
        self.r_hw_dm: list[int] = []
        self.c_tris: list[np.ndarray] = []
        self.c_is_wall: list[bool] = []

    def add_render_tri(
        self,
        tri: np.ndarray,
        uv: np.ndarray,
        surf: int,
        feat: int,
        ao: np.ndarray,
        hw_dm: int,
    ) -> None:
        self.r_tris.append(tri)
        self.r_uv.append(uv)
        self.r_surf.append(int(surf))
        self.r_feat.append(int(feat))
        self.r_ao.append(ao)
        self.r_hw_dm.append(max(0, min(255, int(hw_dm))))

    def add_col_tri(self, tri: np.ndarray, is_wall: bool = False) -> None:
        self.c_tris.append(tri)
        self.c_is_wall.append(bool(is_wall))

    def add_tri_up(
        self,
        a: np.ndarray,
        b: np.ndarray,
        c: np.ndarray,
        ua: float,
        ub: float,
        uc: float,
        va: float,
        vb: float,
        vc: float,
        surf: int,
        feat: int = 0,
        hw_dm: int = 40,
        ao: tuple[int, int, int] = (235, 235, 235),
        add_collision: bool = True,
    ) -> None:
        if float(np.cross(b - a, c - a)[1]) >= 0.0:
            tri = np.stack([a, b, c], axis=0)
            uv = np.array([[ua, va], [ub, vb], [uc, vc]], dtype=np.float64)
            ao_arr = np.array(ao, dtype=np.uint8)
        else:
            tri = np.stack([a, c, b], axis=0)
            uv = np.array([[ua, va], [uc, vc], [ub, vb]], dtype=np.float64)
            ao_arr = np.array((ao[0], ao[2], ao[1]), dtype=np.uint8)
        cr = np.cross(tri[1] - tri[0], tri[2] - tri[0])
        if float(np.linalg.norm(cr)) < 1e-8 or float(cr[1]) <= 0.0:
            return
        self.add_render_tri(tri, uv, surf, feat, ao_arr, hw_dm)
        if add_collision:
            self.add_col_tri(tri)

    def add_quad_oriented(
        self,
        p00: np.ndarray,
        p10: np.ndarray,
        p11: np.ndarray,
        p01: np.ndarray,
        u0: float,
        u1: float,
        v0: float,
        v1: float,
        want_dir: np.ndarray,
        surf: int,
        feat: int = 0,
        hw_dm: int = 254,
        ao0: int = 195,
        ao1: int = 230,
        add_collision: bool = True,
        is_wall: bool = False,
    ) -> None:
        n = np.cross(p11 - p00, p10 - p00)
        if float(np.dot(n, want_dir)) >= 0.0:
            pairs = (
                (p00, p11, p10, (u0, v0), (u1, v1), (u0, v1), (ao0, ao1, ao1)),
                (p00, p01, p11, (u0, v0), (u1, v0), (u1, v1), (ao0, ao0, ao1)),
            )
        else:
            pairs = (
                (p00, p10, p11, (u0, v0), (u0, v1), (u1, v1), (ao0, ao1, ao1)),
                (p00, p11, p01, (u0, v0), (u1, v1), (u1, v0), (ao0, ao1, ao0)),
            )
        for ta, tb, tc, uva, uvb, uvc, tao in pairs:
            tri = np.stack([ta, tb, tc], axis=0)
            cr = np.cross(tri[1] - tri[0], tri[2] - tri[0])
            if float(np.linalg.norm(cr)) < 1e-8:
                continue
            uv = np.array([uva, uvb, uvc], dtype=np.float64)
            ao_arr = np.array(tao, dtype=np.uint8)
            self.add_render_tri(tri, uv, surf, feat, ao_arr, hw_dm)
            if add_collision and float(cr[1]) > 1e-8:
                self.add_col_tri(tri, is_wall=is_wall)


def _load_tlm_polys(
    tlm_gdb: Path,
    layer: str,
    bbox: tuple[float, float, float, float],
    cE: float,
    cN: float,
    arena_box: Polygon,
    keep_obj_codes: set[int] | None = None,
) -> list[Polygon]:
    m, _, wkbs, tbl = pyogrio.raw.read(str(tlm_gdb), layer=layer, bbox=bbox, columns=["OBJEKTART"])
    io = list(m["fields"]).index("OBJEKTART")
    out: list[Polygon] = []
    for i in range(len(wkbs)):
        raw_g = wkbs[i]
        raw_o = tbl[io][i]
        if raw_g is None or raw_o is None:
            continue
        if keep_obj_codes is not None and int(raw_o) not in keep_obj_codes:
            continue
        g = shp_wkb.loads(raw_g)
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            p = shapely.force_2d(affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0).intersection(arena_box)
            for gg in bsp._iter_polys(p):
                if gg.area >= 0.5:
                    out.append(gg)
    return out


def _union_strided(polys: list[Polygon], chunk: int = 256):
    if not polys:
        return Polygon()
    cur = polys
    while len(cur) > chunk:
        nxt = [unary_union(cur[i : i + chunk]).buffer(0) for i in range(0, len(cur), chunk)]
        cur = [g for g in nxt if not g.is_empty]
    res = unary_union(cur).buffer(0)
    return res


def _load_urban_inputs(
    tlm_gdb: Path,
    bbox: tuple[float, float, float, float],
    arena_box: Polygon,
    cE: float,
    cN: float,
    base_elev: float,
    lidar: bsp.LidarGroundField,
) -> dict:
    """Load exact vector inputs expected by bake_sion_streets_planar.build_planar_streets."""
    _, _, wkb_fp, _ = pyogrio.raw.read(str(tlm_gdb), layer="TLM_GEBAEUDE_FOOTPRINT", bbox=bbox, columns=["OBJEKTART"])
    bldg_fps: list[Polygon] = []
    for raw_g in wkb_fp:
        g = shp_wkb.loads(raw_g)
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            p = shapely.force_2d(affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0).intersection(arena_box)
            for gg in bsp._iter_polys(p):
                if gg.area >= 6.0:
                    bldg_fps.append(gg)
    bldg_tree = STRtree(bldg_fps) if bldg_fps else None

    m_fg, _, wkb_fg, tbl_fg = pyogrio.raw.read(str(tlm_gdb), layer="TLM_FLIESSGEWAESSER", bbox=bbox, columns=["OBJEKTART", "VERLAUF"])
    f_fg = list(m_fg["fields"])
    io_fg, iv_fg = f_fg.index("OBJEKTART"), f_fg.index("VERLAUF")
    stream_lines: list[LineString] = []
    water_excl_polys: list[Polygon] = []
    stream_all_polys: list[Polygon] = []
    for i in range(len(wkb_fg)):
        if int(tbl_fg[iv_fg][i]) != 100:
            continue
        obj_fg = int(tbl_fg[io_fg][i])
        g = shp_wkb.loads(wkb_fg[i])
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            ls = shapely.force_2d(affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).intersection(arena_box)
            for seg in bsp._iter_lines(ls):
                if seg.length >= 1.0:
                    stream_lines.append(seg)
                    buf_w = 2.6 if obj_fg != 0 else 1.0
                    bp = seg.buffer(buf_w, quad_segs=2)
                    stream_all_polys.append(bp)
                    if obj_fg != 0:
                        water_excl_polys.append(bp)

    bb_water_polys = _load_tlm_polys(tlm_gdb, "TLM_BODENBEDECKUNG", bbox, cE, cN, arena_box, {5, 10})
    water_excl_polys.extend(bb_water_polys)
    stream_tree = STRtree(stream_lines) if stream_lines else None

    m_hs, _, wkb_hs, tbl_hs = pyogrio.raw.read(str(tlm_gdb), layer="TLM_HALTESTELLE", bbox=bbox, columns=["OBJEKTART", "NAME"])
    io_hs, in_hs = list(m_hs["fields"]).index("OBJEKTART"), list(m_hs["fields"]).index("NAME")
    bus_stops: list[tuple[float, float, str]] = []
    for i in range(len(wkb_hs)):
        pt = shapely.force_2d(shp_wkb.loads(wkb_hs[i]))
        x, z = float(pt.x - cE), float(-(pt.y - cN))
        if abs(x) <= HALF_EXTENT_M - 4.0 and abs(z) <= HALF_EXTENT_M - 4.0 and int(tbl_hs[io_hs][i]) == 1:
            bus_stops.append((x, z, str(tbl_hs[in_hs][i] or "")))

    _, _, wkb_sp, _ = pyogrio.raw.read(str(tlm_gdb), layer="TLM_SPORTBAUTE_PLY", bbox=bbox, columns=["OBJEKTART"])
    stade_pitch: Polygon | None = None
    for raw_g in wkb_sp:
        g = shp_wkb.loads(raw_g)
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            p = shapely.force_2d(affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0)
            c = p.centroid
            if 950.0 <= c.x <= 1080.0 and -220.0 <= c.y <= -100.0 and p.area >= 5000.0:
                stade_pitch = p
                break

    m_eb, _, wkb_eb, tbl_eb = pyogrio.raw.read(str(tlm_gdb), layer="TLM_EISENBAHN", bbox=bbox, columns=["KUNSTBAUTE"])
    ik_eb = list(m_eb["fields"]).index("KUNSTBAUTE")
    rail_lines: list[np.ndarray] = []
    for i in range(len(wkb_eb)):
        if int(tbl_eb[ik_eb][i]) == 1000:
            continue
        g = shp_wkb.loads(wkb_eb[i])
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            ls = shapely.force_2d(affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).intersection(arena_box)
            for seg in bsp._iter_lines(ls):
                if seg.length >= 2.0:
                    rail_lines.append(np.asarray(seg.coords, dtype=np.float64))

    m_st, _, wkb_st, tbl_st = pyogrio.raw.read(
        str(tlm_gdb), layer="TLM_STRASSE", bbox=bbox,
        columns=["OBJEKTART", "KUNSTBAUTE", "BELAGSART", "STUFE", "KREISEL", "STRASSENNAME", "NAME"],
    )
    fs = list(m_st["fields"])
    io_st, ik_st, ib_st, ist_st, ikr_st, isn_st, in_st = (
        fs.index(c) for c in ("OBJEKTART", "KUNSTBAUTE", "BELAGSART", "STUFE", "KREISEL", "STRASSENNAME", "NAME")
    )
    urban_edges: list[dict] = []
    alley_lines: list[dict] = []
    stair_lines: list[LineString] = []
    for i in range(len(wkb_st)):
        obj = int(tbl_st[io_st][i])
        kun = int(tbl_st[ik_st][i])
        bel = int(tbl_st[ib_st][i])
        stufe = int(tbl_st[ist_st][i])
        kreisel = int(tbl_st[ikr_st][i])
        name = str(tbl_st[isn_st][i] or tbl_st[in_st][i] or "")
        if kun == 1000:
            continue
        is_bridge = 200 <= kun <= 600
        g = shp_wkb.loads(wkb_st[i])
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            sub_t = affinity.affine_transform(sub, [1.0, 0.0, 0.0, 0.0, -1.0, 0.0, 0.0, 0.0, 1.0, -cE, cN, -base_elev])
            raw3d = np.asarray(sub_t.coords, dtype=np.float64)
            if obj == 2 and kun == 200 and (
                "chandoline" in name.lower()
                or (0.0 <= float(raw3d[:, 0].mean()) <= 400.0 and 700.0 <= float(raw3d[:, 1].mean()) <= 950.0)
            ):
                continue
            ls2d = shapely.force_2d(sub_t).intersection(arena_box)
            for seg in bsp._iter_lines(ls2d):
                if seg.length < 1.2:
                    continue
                if kun == 900:
                    stair_lines.append(seg)
                    continue
                mx, mz = float(seg.centroid.x), float(seg.centroid.y)
                ot = bsp._is_old_town_xz(mx, mz, name)
                if not is_bridge and obj in (15, 16):
                    near_bldg = bldg_tree is not None and len(bldg_tree.query(seg.buffer(18.0))) > 0
                    if ot or (bel == 100 and near_bldg):
                        alley_lines.append({"line": seg, "hw": bsp.ROAD_SPECS[obj][0], "obj": obj, "old_town": ot})
                    continue
                crosses_stream = bool(
                    is_bridge and stream_tree is not None
                    and any(stream_lines[int(si)].intersects(seg.buffer(2.0)) for si in stream_tree.query(seg.buffer(2.0)))
                )
                is_urban_bridge = is_bridge and ((obj in bsp.ROAD_SPECS and (bel == 100 or obj == 4)) or crosses_stream)
                if not (is_urban_bridge or (obj in bsp.ROAD_SPECS and (bel == 100 or obj == 4))):
                    continue
                ns = max(3, int(math.ceil(seg.length / 3.0)) + 1)
                raw_ls2d = LineString(raw3d[:, :2])
                raw_cum = np.concatenate([[0.0], np.cumsum(np.hypot(np.diff(raw3d[:, 0]), np.diff(raw3d[:, 1])))])
                pts2d = np.array([seg.interpolate(sv).coords[0] for sv in np.linspace(0.0, seg.length, ns)], dtype=np.float64)
                s_raw = np.array([raw_ls2d.project(Point(px, pz)) for px, pz in pts2d], dtype=np.float64)
                z3d = np.interp(s_raw, raw_cum, raw3d[:, 2])
                c2_s = lidar.sample(pts2d[:, 0], pts2d[:, 1])
                if not is_urban_bridge and ((stufe < 0 and float(np.max(c2_s - z3d)) > 2.0) or (stufe > 0 and float(np.min(c2_s - z3d)) < -2.0)):
                    continue
                hw, sw, _tb, has_cl, has_el = bsp.ROAD_SPECS.get(obj, (1.6, 0.0, 0.004, False, False))
                simp = seg.simplify(0.08 if kreisel == 2 else 0.30, preserve_topology=True)
                sc = np.asarray(simp.coords, dtype=np.float64)
                if len(sc) < 2:
                    continue
                road_surf = bsp.SURF_PLAZA_PAVES if obj in (12, 4) else (bsp.SURF_OLD_TOWN_PAVES if (ot and obj in (9, 10, 11)) else bsp.SURF_ASPHALT)
                base_feat = 0
                if has_cl and road_surf == bsp.SURF_ASPHALT:
                    base_feat |= bsp.FEAT_DASHED_CENTERLINE
                if has_el and road_surf == bsp.SURF_ASPHALT:
                    base_feat |= bsp.FEAT_CONTINUOUS_EDGE_LINE
                z3d_sc = (
                    np.interp(np.array([raw_ls2d.project(Point(float(px), float(pz))) for px, pz in sc], dtype=np.float64), raw_cum, raw3d[:, 2])
                    if is_bridge else None
                )
                urban_edges.append({
                    "uid": len(urban_edges), "obj": obj, "kun": kun, "stufe": stufe, "kreisel": kreisel,
                    "name": name, "coords": sc, "z3d": z3d_sc, "hw": hw, "sw": sw, "old_town": ot,
                    "road_surf": road_surf, "base_feat": base_feat,
                })

    avail_layers = {str(row[0]) for row in pyogrio.list_layers(str(tlm_gdb))}
    civic_plaza_polys: list[tuple[Polygon, int]] = []
    for layer_name, keep_objs in (("TLM_VERKEHRSAREAL", (5, 8, 10)), ("TLM_VERKEHRSBAUTE_PLY", (4,))):
        if layer_name not in avail_layers:
            continue
        ml, _, wkbl, tbll = pyogrio.raw.read(str(tlm_gdb), layer=layer_name, bbox=bbox, columns=["OBJEKTART"])
        iol = list(ml["fields"]).index("OBJEKTART")
        for i in range(len(wkbl)):
            raw_o = tbll[iol][i]
            if wkbl[i] is None or raw_o is None or int(raw_o) not in keep_objs:
                continue
            g = shp_wkb.loads(wkbl[i])
            for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
                p = shapely.force_2d(affinity.affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0).intersection(arena_box)
                for gg in bsp._iter_polys(p):
                    if gg.area >= 120.0:
                        pc = gg.centroid
                        civic_plaza_polys.append(
                            (gg, bsp.SURF_OLD_TOWN_PAVES if bsp._is_old_town_xz(float(pc.x), float(pc.y)) else bsp.SURF_PLAZA_PAVES)
                        )

    return {
        "bldg_fps": bldg_fps,
        "water_excl_polys": water_excl_polys,
        "river_polys": bb_water_polys + stream_all_polys,
        "bb_water_polys": bb_water_polys,
        "stream_polys": stream_all_polys,
        "bus_stops": bus_stops,
        "stade_pitch": stade_pitch,
        "rail_lines": rail_lines,
        "urban_edges": urban_edges,
        "alley_lines": alley_lines,
        "stair_lines": stair_lines,
        "civic_plaza_polys": civic_plaza_polys,
    }


def _densify_ring_seam_aware(
    coords: np.ndarray,
    tx0: float,
    tx1: float,
    tz0: float,
    tz1: float,
    max_step: float,
    seam_step: float = SEAM_STEP_M,
) -> list[tuple[float, float]]:
    """
    Densify polygon ring. Segments lying directly on tile boundaries (x=tx0/tx1 or z=tz0/tz1)
    are split ONLY at shared world-space 4.0m grid ticks so adjacent tiles share exact edge vertices.
    """
    pts = np.asarray(coords, dtype=np.float64)
    if len(pts) < 2:
        return []
    eps = 1e-4
    out: list[tuple[float, float]] = [(float(pts[0, 0]), float(pts[0, 1]))]
    for i in range(len(pts) - 1):
        ax, az = float(pts[i, 0]), float(pts[i, 1])
        bx, bz = float(pts[i + 1, 0]), float(pts[i + 1, 1])
        d = math.hypot(bx - ax, bz - az)
        if d < 1e-5:
            continue

        on_x_seam = (abs(ax - tx0) < eps and abs(bx - tx0) < eps) or (abs(ax - tx1) < eps and abs(bx - tx1) < eps)
        on_z_seam = (abs(az - tz0) < eps and abs(bz - tz0) < eps) or (abs(az - tz1) < eps and abs(bz - tz1) < eps)

        if on_x_seam:
            lo, hi = min(az, bz), max(az, bz)
            k0 = int(math.floor((lo + HALF_EXTENT_M) / seam_step)) + 1
            k1 = int(math.ceil((hi + HALF_EXTENT_M) / seam_step)) - 1
            ticks = [-HALF_EXTENT_M + k * seam_step for k in range(k0, k1 + 1)]
            if az > bz:
                ticks.reverse()
            x_lock = tx0 if abs(ax - tx0) < eps else tx1
            for tz_v in ticks:
                if lo + 1e-4 < tz_v < hi - 1e-4:
                    out.append((x_lock, tz_v))
        elif on_z_seam:
            lo, hi = min(ax, bx), max(ax, bx)
            k0 = int(math.floor((lo + HALF_EXTENT_M) / seam_step)) + 1
            k1 = int(math.ceil((hi + HALF_EXTENT_M) / seam_step)) - 1
            ticks = [-HALF_EXTENT_M + k * seam_step for k in range(k0, k1 + 1)]
            if ax > bx:
                ticks.reverse()
            z_lock = tz0 if abs(az - tz0) < eps else tz1
            for tx_v in ticks:
                if lo + 1e-4 < tx_v < hi - 1e-4:
                    out.append((tx_v, z_lock))
        elif d > max_step:
            n = int(math.ceil(d / max_step))
            for k in range(1, n):
                t = k / n
                out.append((ax + (bx - ax) * t, az + (bz - az) * t))

        out.append((bx, bz))
    return out


def _triangulate_ground_poly(
    poly: Polygon,
    tx0: float,
    tx1: float,
    tz0: float,
    tz1: float,
    max_edge: float,
    steiner_step: float,
) -> list[tuple[np.ndarray, np.ndarray, np.ndarray]]:
    """Adaptive CDT via Shapely/GEOS 3.14 with world-aligned Steiner slicing & seam-locked boundaries."""
    if poly.is_empty or poly.area < 0.02:
        return []

    tris: list[tuple[np.ndarray, np.ndarray, np.ndarray]] = []
    sub_polys: list[Polygon] = [poly]
    if steiner_step > 0.5:
        x0, z0, x1, z1 = poly.bounds
        # Snap grid to multiples of 2.0m (for fine stream trenches) or 4.0m (for tile seams)
        if steiner_step <= 2.5:
            cell = 2.0
        else:
            cell = max(4.0, round(steiner_step / 4.0) * 4.0)
            nx = max(1, int(math.ceil((x1 - x0) / cell)))
            nz = max(1, int(math.ceil((z1 - z0) / cell)))
            if nx * nz > 400:
                scale = math.sqrt((nx * nz) / 400.0)
                cell = max(4.0, round((cell * scale) / 4.0) * 4.0)
        if (x1 - x0) > cell or (z1 - z0) > cell:
            p_prep = prep(poly)
            sliced: list[Polygon] = []
            gx = math.floor(x0 / cell) * cell
            while gx < x1 - 1e-5:
                gz = math.floor(z0 / cell) * cell
                while gz < z1 - 1e-5:
                    gx1 = gx + cell
                    gz1 = gz + cell
                    cbox = shp_box(gx, gz, gx1, gz1)
                    if p_prep.intersects(cbox):
                        on_seam_edge = (
                            abs(gx - tx0) < 1e-4 or abs(gx1 - tx1) < 1e-4
                            or abs(gz - tz0) < 1e-4 or abs(gz1 - tz1) < 1e-4
                        )
                        if not on_seam_edge and p_prep.contains(cbox):
                            # Fast-path for interior full grid cells (no GEOS intersection/CDT overhead)
                            p00 = np.array([gx, gz], dtype=np.float64)
                            p10 = np.array([gx1, gz], dtype=np.float64)
                            p11 = np.array([gx1, gz1], dtype=np.float64)
                            p01 = np.array([gx, gz1], dtype=np.float64)
                            tris.append((p00, p01, p11))
                            tris.append((p00, p11, p10))
                        else:
                            inter = poly.intersection(cbox)
                            for sp in bsp._iter_polys(inter):
                                if sp.area >= 0.01:
                                    sliced.append(sp)
                    gz = gz1
                gx = gx1
            sub_polys = sliced

    for sp in sub_polys:
        ext = _densify_ring_seam_aware(np.asarray(sp.exterior.coords), tx0, tx1, tz0, tz1, max_edge)
        if len(ext) < 4:
            continue
        holes = []
        for ring in sp.interiors:
            hr = _densify_ring_seam_aware(np.asarray(ring.coords), tx0, tx1, tz0, tz1, max_edge)
            if len(hr) >= 4:
                holes.append(hr)
        try:
            dp = Polygon(ext, holes)
            if not dp.is_valid:
                dp = dp.buffer(0)
            if dp.is_empty or dp.area < 0.005:
                continue
            cdt = constrained_delaunay_triangles(dp)
        except Exception:
            continue
        for g in bsp._iter_polys(cdt):
            c = list(g.exterior.coords)
            if len(c) < 4:
                continue
            a = np.array([float(c[0][0]), float(c[0][1])], dtype=np.float64)
            b = np.array([float(c[1][0]), float(c[1][1])], dtype=np.float64)
            d = np.array([float(c[2][0]), float(c[2][1])], dtype=np.float64)
            tris.append((a, b, d))
    return tris


def _copy_planar_street_decks(
    tiles: dict[tuple[int, int], TileGroundCollector],
    street_tiles: dict[tuple[int, int], bsp.TileStreetBuilder],
) -> tuple[int, int]:
    """Copy raw float64 TileStreetBuilder triangles, filtering out legacy double-sided/rail skirts."""
    copied_r = 0
    copied_c = 0
    for (tx, tz), stb in street_tiles.items():
        gtb = tiles[(tx, tz)]
        for i, tri in enumerate(stb.r_tris):
            surf = int(stb.r_surf[i])
            feat = int(stb.r_feat[i])
            hw_dm = int(stb.r_hw_dm[i])
            # Exclude legacy double-sided nonrail outer skirts (hw_dm==20, surf in (2,3))
            # and legacy rail ballast shoulder skirts (surf==5, FEAT_OUTER_SKIRT).
            if (feat & bsp.FEAT_OUTER_SKIRT) != 0 and (
                (hw_dm == 20 and surf in (SURF_SIDEWALK_GRANITE, SURF_GRANITE_CURB))
                or surf == SURF_RAIL_BALLAST
            ):
                continue

            tri_f = np.asarray(tri, dtype=np.float64)
            cr = np.cross(tri_f[1] - tri_f[0], tri_f[2] - tri_f[0])
            nlen = float(np.linalg.norm(cr))
            if nlen <= 1e-8:
                continue
            ny = float(cr[1] / nlen)
            if (feat & bsp.FEAT_OUTER_SKIRT) == 0 and surf != SURF_GRANITE_CURB:
                if ny <= 0.015:
                    continue
            u_dm = stb.r_u_dm[i].astype(np.float64) * 0.1
            v_cm = stb.r_v_cm[i].astype(np.float64) * 0.01
            uv = np.column_stack([u_dm, v_cm])
            gtb.add_render_tri(tri_f, uv, surf, feat, stb.r_ao[i].copy(), hw_dm)
            copied_r += 1
            if surf == SURF_STADIUM_PITCH_MARKINGS:
                gtb.add_col_tri(tri_f)
                copied_c += 1

        for ctri in stb.c_tris:
            ct_f = np.asarray(ctri, dtype=np.float64)
            cr = np.cross(ct_f[1] - ct_f[0], ct_f[2] - ct_f[0])
            nlen = float(np.linalg.norm(cr))
            if nlen <= 1e-6:
                continue
            if cr[1] < 0.0:
                ct_f = ct_f[[0, 2, 1]]
                cr = -cr
            if cr[1] / nlen <= 0.015:
                continue
            gtb.add_col_tri(ct_f)
            copied_c += 1
    return copied_r, copied_c


def _build_deck_boundary_y_oracle(
    street_tiles: dict[tuple[int, int], bsp.TileStreetBuilder],
    bridge_u=None,
):
    """Build spatial lookup of ground-level constructed deck elevations (excluding elevated bridges)."""
    bridge_prep = prep(bridge_u.buffer(1.0)) if (bridge_u is not None and not bridge_u.is_empty) else None
    pts_list: list[np.ndarray] = []
    ys_list: list[float] = []
    for stb in street_tiles.values():
        for i, tri in enumerate(stb.r_tris):
            feat = int(stb.r_feat[i])
            surf = int(stb.r_surf[i])
            if (feat & bsp.FEAT_OUTER_SKIRT) != 0:
                continue
            if surf in (SURF_ASPHALT, SURF_OLD_TOWN_PAVES, SURF_SIDEWALK_GRANITE, SURF_PLAZA_PAVES,
                        SURF_RAIL_BALLAST, SURF_STEEL_RAIL_TIMBER, SURF_STADIUM_PITCH_MARKINGS,
                        SURF_ROUNDABOUT_ISLAND, SURF_GRANITE_CURB):
                if bridge_prep is not None:
                    mx = float(tri[:, 0].mean())
                    mz = float(tri[:, 2].mean())
                    if bridge_prep.contains(Point(mx, mz)):
                        continue
                for v in tri:
                    pts_list.append(v[[0, 2]])
                    ys_list.append(float(v[1]))
    if not pts_list:
        return None, None
    from scipy.spatial import cKDTree  # noqa: PLC0415
    pts_arr = np.array(pts_list, dtype=np.float64)
    ys_arr = np.array(ys_list, dtype=np.float64)
    return cKDTree(pts_arr), ys_arr


class ConstructedUrbanSurfaceOracle:
    """
    Fast cached smooth constructed urban ground elevation solver for SetbackGravel / urban aprons.
    On flat/moderate urban ground (slope < 0.22), interpolates smoothly via IDW from surrounding
    ground-level constructed road/sidewalk/plaza deck elevations within 10..24m, blending cleanly
    into the pit-filled urban ground surface (NEVER flattening steep castle hills like Valere).
    """

    def __init__(self, hc2_grid: np.ndarray, deck_kdtree, deck_ys: np.ndarray | None) -> None:
        from scipy.ndimage import gaussian_filter  # noqa: PLC0415
        g64 = hc2_grid.astype(np.float64, copy=False)
        self.base = g64
        self.macro = gaussian_filter(g64, sigma=6.0, mode="nearest")
        self.res = int(g64.shape[0])
        self.step = ARENA_SIZE_M / max(1, self.res - 1)
        # Precompute local slope magnitude so steep hills (Valere/Tourbillon) keep exact topography
        gy, gx = np.gradient(self.macro, self.step)
        self.slope = np.hypot(gx, gy).astype(np.float32)
        self.deck_kdtree = deck_kdtree
        self.deck_ys = deck_ys
        self.k_query = min(6, len(deck_ys)) if deck_ys is not None and len(deck_ys) > 0 else 0
        self._cache: dict[tuple[int, int], float] = {}

    def _sample_grid(self, arr: np.ndarray, wx: float, wz: float) -> float:
        fx = min(float(self.res - 1), max(0.0, (wx + HALF_EXTENT_M) / self.step))
        fz = min(float(self.res - 1), max(0.0, (wz + HALF_EXTENT_M) / self.step))
        x0 = min(self.res - 2, int(math.floor(fx)))
        z0 = min(self.res - 2, int(math.floor(fz)))
        tx = fx - x0
        tz = fz - z0
        r0 = arr[z0]
        r1 = arr[z0 + 1]
        a = float(r0[x0]) * (1.0 - tx) + float(r0[x0 + 1]) * tx
        b = float(r1[x0]) * (1.0 - tx) + float(r1[x0 + 1]) * tx
        return a * (1.0 - tz) + b * tz

    def sample_scalar(self, wx: float, wz: float) -> float:
        key = (int(round(wx * 100.0)), int(round(wz * 100.0)))
        cached = self._cache.get(key)
        if cached is not None:
            return cached

        y_base = self._sample_grid(self.base, wx, wz)
        sl = self._sample_grid(self.slope, wx, wz)
        # Preserve exact natural topography on hills/castle slopes (Valere 128m, Tourbillon 172m, etc.)
        if y_base >= 45.0 or sl >= 0.24:
            self._cache[key] = y_base
            return y_base

        y_macro = self._sample_grid(self.macro, wx, wz)
        # Smooth continuous transition from smoothed valley floor to natural slope (zero cliff jumps!)
        t_sl = max(0.0, min(1.0, (sl - 0.08) / 0.14))
        hill_keep = t_sl * t_sl * (3.0 - 2.0 * t_sl)
        y_ref = y_macro * (1.0 - hill_keep) + y_base * hill_keep

        if self.deck_kdtree is None or self.deck_ys is None or self.k_query <= 0 or hill_keep >= 0.99:
            self._cache[key] = y_ref
            return y_ref

        ds, idxs = self.deck_kdtree.query([wx, wz], k=self.k_query)
        ds = np.atleast_1d(ds)
        idxs = np.atleast_1d(idxs)
        valid = ds <= 20.0
        if not np.any(valid):
            self._cache[key] = y_ref
            return y_ref

        ds_v = ds[valid]
        ys_v = self.deck_ys[idxs[valid]]
        d_min = float(ds_v[0])
        w = 1.0 / (ds_v * ds_v + 0.25)
        y_urban = float(np.dot(w, ys_v) / np.sum(w))

        # Never pull low park lawns up onto raised highway/bridge embankments (|y_urban - y_ref| > 1.8m)
        dy_diff = abs(y_urban - y_ref)
        if dy_diff >= 1.8:
            self._cache[key] = y_ref
            return y_ref
        t_dy = max(0.0, min(1.0, (dy_diff - 0.6) / 1.2))
        diff_keep = 1.0 - t_dy * t_dy * (3.0 - 2.0 * t_dy)

        if d_min <= 8.0:
            dist_w = 1.0
        elif d_min >= 20.0:
            dist_w = 0.0
        else:
            dist_w = 0.5 * (1.0 + math.cos(math.pi * (d_min - 8.0) / 12.0))
        blend = dist_w * diff_keep * (1.0 - hill_keep)
        res = y_ref * (1.0 - blend) + y_urban * blend
        self._cache[key] = res
        return res


# Gare de Sion Bus Terminal & Forecourt corridor (x, z_north, z_south) sorted by x.
# Eliminates the 3-6m sunken underground-garage LiDAR excavation pit between Avenue de la Gare
# and the SBB/CFF rail yard by grading smoothly from the real northern road/sidewalk deck
# down to the real southern rail ballast deck.
_GARE_CORRIDOR_PROFILE = (
    (-256.0, 412.0, 452.0),
    (-240.0, 404.0, 464.0),
    (-210.0, 392.0, 476.0),
    (-180.0, 384.0, 470.0),
    (-150.0, 376.0, 462.0),
    (-120.0, 368.0, 454.0),
    (-90.0,  360.0, 446.0),
    (-60.0,  350.0, 438.0),
    (-30.0,  340.0, 420.0),
    (-12.0,  348.0, 414.0),
    (4.0,    366.0, 410.0),
)

# Inner CarPostal bus terminal tarmac apron (aligned to station axis -13.375 deg, covers
# all 9 CarPostal buses, 12 glass bay canopies, 6 taxi stands, and 5 departure gantries).
_GARE_BUS_APRON_POLY_COORDS = (
    (-222.0, 403.0),
    (-212.0, 456.0),
    (-64.0,  421.0),
    (-76.0,  368.0),
)


def _build_gare_forecourt_polys() -> tuple[Polygon, Polygon]:
    north_pts = [(x, zn) for x, zn, _ in _GARE_CORRIDOR_PROFILE]
    south_pts = [(x, zs) for x, _, zs in reversed(_GARE_CORRIDOR_PROFILE)]
    corridor = Polygon(north_pts + south_pts).buffer(0)
    bus_apron = Polygon(_GARE_BUS_APRON_POLY_COORDS).buffer(0)
    return corridor, bus_apron


class GareForecourtGradeOracle:
    """Constructed paved bus-terminal grade interpolating smoothly from Avenue de la Gare to SBB rails."""

    def __init__(self, tiles_raw: dict, base_oracle: ConstructedUrbanSurfaceOracle, corridor_poly: Polygon) -> None:
        from scipy.spatial import cKDTree  # noqa: PLC0415

        self.base_oracle = base_oracle
        self.corridor_poly = corridor_poly
        self.corridor_prep = prep(corridor_poly)
        self.bx0, self.bz0, self.bx1, self.bz1 = corridor_poly.bounds
        self._xs = np.array([p[0] for p in _GARE_CORRIDOR_PROFILE], dtype=np.float64)
        self._zns = np.array([p[1] for p in _GARE_CORRIDOR_PROFILE], dtype=np.float64)
        self._zss = np.array([p[2] for p in _GARE_CORRIDOR_PROFILE], dtype=np.float64)

        n_pts: list[tuple[float, float]] = []
        n_ys: list[float] = []
        s_pts: list[tuple[float, float]] = []
        s_ys: list[float] = []
        for tb in tiles_raw.values():
            for tri, surf, feat in zip(tb.r_tris, tb.r_surf, tb.r_feat):
                if (feat & bsp.FEAT_OUTER_SKIRT) != 0:
                    continue
                if surf not in (SURF_ASPHALT, SURF_SIDEWALK_GRANITE, SURF_PLAZA_PAVES, SURF_RAIL_BALLAST, SURF_STEEL_RAIL_TIMBER):
                    continue
                cx = float(tri[:, 0].mean())
                cz = float(tri[:, 2].mean())
                if cx < self.bx0 - 18.0 or cx > self.bx1 + 18.0 or cz < self.bz0 - 18.0 or cz > self.bz1 + 18.0:
                    continue
                zn_x = float(np.interp(cx, self._xs, self._zns))
                zs_x = float(np.interp(cx, self._xs, self._zss))
                cy = float(tri[:, 1].mean())
                if surf in (SURF_ASPHALT, SURF_SIDEWALK_GRANITE, SURF_PLAZA_PAVES) and cz <= zn_x + 4.0 and cy >= 7.0:
                    n_pts.append((cx, cz))
                    n_ys.append(cy)
                elif surf in (SURF_RAIL_BALLAST, SURF_STEEL_RAIL_TIMBER) and cz >= zs_x - 8.0 and cy >= 5.5:
                    s_pts.append((cx, cz))
                    s_ys.append(cy)

        self.north_tree = cKDTree(np.asarray(n_pts, dtype=np.float64)) if n_pts else None
        self.north_ys = np.asarray(n_ys, dtype=np.float64) if n_ys else None
        self.south_tree = cKDTree(np.asarray(s_pts, dtype=np.float64)) if s_pts else None
        self.south_ys = np.asarray(s_ys, dtype=np.float64) if s_ys else None
        self._cache: dict[tuple[int, int], float] = {}

    def _idw_edge_y(self, tree, ys, x: float, z: float, fallback_y: float) -> float:
        if tree is None or ys is None or len(ys) == 0:
            return fallback_y
        k = min(6, len(ys))
        ds, idxs = tree.query([x, z], k=k)
        ds = np.atleast_1d(ds)
        idxs = np.atleast_1d(idxs)
        w = 1.0 / (ds * ds + 1.0)
        return float(np.dot(w, ys[idxs]) / np.sum(w))

    def contains(self, wx: float, wz: float) -> bool:
        if wx < self.bx0 - 1.5 or wx > self.bx1 + 1.5 or wz < self.bz0 - 1.5 or wz > self.bz1 + 1.5:
            return False
        return bool(self.corridor_prep.contains(Point(wx, wz)))

    def sample_forecourt_y(self, wx: float, wz: float) -> float:
        key = (int(round(wx * 100.0)), int(round(wz * 100.0)))
        cached = self._cache.get(key)
        if cached is not None:
            return cached
        zn = float(np.interp(wx, self._xs, self._zns))
        zs = float(np.interp(wx, self._xs, self._zss))
        y_n = self._idw_edge_y(self.north_tree, self.north_ys, wx, zn, self.base_oracle.sample_scalar(wx, zn))
        y_s = self._idw_edge_y(self.south_tree, self.south_ys, wx, zs, self.base_oracle.sample_scalar(wx, zs))
        t = max(0.0, min(1.0, (wz - zn) / max(1.0, zs - zn)))
        res = y_n * (1.0 - t) + y_s * t
        self._cache[key] = res
        return res

    def sample_scalar(self, wx: float, wz: float) -> float:
        if self.contains(wx, wz):
            return self.sample_forecourt_y(wx, wz)
        return self.base_oracle.sample_scalar(wx, wz)


def _emit_vector_walls(
    tiles: dict[tuple[int, int], TileGroundCollector],
    lidar: bsp.LidarGroundField,
    outer_oracle: OuterRimOracle,
    water_u,
    paved_u,
    bldg_u,
    bridge_u,
    deck_kdtree,
    deck_ys: np.ndarray | None,
    urban_oracle: ConstructedUrbanSurfaceOracle | None = None,
    settle_u=None,
) -> tuple[int, int, object, object]:
    """
    Extrude single-sided battered CanalWall (14) along water_u boundary and GraniteCurb (3)
    retaining walls along paved_u boundary where |dy| >= 0.45m (excluding buildings/bridges).
    Returns (n_canal_tris, n_retaining_tris, canal_wall_tree_data, deck_wall_tree_data).
    """
    n_canal = 0
    n_retain = 0
    canal_wall_segs: list[tuple[np.ndarray, np.ndarray, float, float]] = []
    settle_prep = prep(settle_u) if (settle_u is not None and not settle_u.is_empty) else None

    def _y_ground(x: float, z: float, use_raw: bool = False) -> float:
        return outer_oracle.blend_rim_scalar(x, z, lidar.sample_scalar(x, z, use_raw=use_raw))

    def _y_outside_paved(x: float, z: float) -> float:
        if urban_oracle is not None and settle_prep is not None and settle_prep.contains(Point(x, z)):
            return outer_oracle.blend_rim_scalar(x, z, urban_oracle.sample_scalar(x, z))
        return _y_ground(x, z)

    def _y_deck_near(x: float, z: float) -> float:
        if deck_kdtree is not None and deck_ys is not None:
            d, idx = deck_kdtree.query([x, z])
            if d <= 1.2:
                return float(deck_ys[idx])
        return _y_ground(x, z)

    # 1. CanalWall (14) along open water_u boundary (e.g. La Sionne open trench + riverbanks)
    if not water_u.is_empty:
        water_prep = prep(water_u)
        paved_prep = prep(paved_u) if not paved_u.is_empty else None
        b_lines = bsp._iter_lines(linemerge(bsp._iter_lines(water_u.boundary)))
        for ls in b_lines:
            if ls.length < 0.4:
                continue
            pts = bsp._densify_ring(np.asarray(ls.coords, dtype=np.float64), max_step=3.0)
            if len(pts) < 2:
                continue
            s_acc = 0.0
            for k in range(len(pts) - 1):
                ax, az = pts[k]
                bx, bz = pts[k + 1]
                L = math.hypot(bx - ax, bz - az)
                if L < 0.15:
                    continue
                mx, mz = 0.5 * (ax + bx), 0.5 * (az + bz)
                if abs(mx) >= HALF_EXTENT_M - 0.15 or abs(mz) >= HALF_EXTENT_M - 0.15:
                    s_acc += L
                    continue
                tx_v, tz_v = (bx - ax) / L, (bz - az) / L
                nx, nz = -tz_v, tx_v
                # Ensure n_in points INTO water_u
                if not water_prep.contains(Point(mx + nx * 0.25, mz + nz * 0.25)):
                    nx, nz = -nx, -nz
                tb_x = max(0, min(TILE_GRID - 1, int(math.floor((mx + HALF_EXTENT_M) / TILE_SIZE_M))))
                tb_z = max(0, min(TILE_GRID - 1, int(math.floor((mz + HALF_EXTENT_M) / TILE_SIZE_M))))
                tb = tiles[(tb_x, tb_z)]

                ya_bed = min(_y_ground(ax, az, use_raw=True), _y_ground(ax + nx * 1.0, az + nz * 1.0, use_raw=True))
                yb_bed = min(_y_ground(bx, bz, use_raw=True), _y_ground(bx + nx * 1.0, bz + nz * 1.0, use_raw=True))
                if paved_prep is not None and paved_prep.contains(Point(ax - nx * 0.6, az - nz * 0.6)):
                    ya_bank = _y_deck_near(ax - nx * 0.2, az - nz * 0.2)
                else:
                    ya_bank = max(_y_ground(ax, az), _y_ground(ax - nx * 1.1, az - nz * 1.1))
                if paved_prep is not None and paved_prep.contains(Point(bx - nx * 0.6, bz - nz * 0.6)):
                    yb_bank = _y_deck_near(bx - nx * 0.2, bz - nz * 0.2)
                else:
                    yb_bank = max(_y_ground(bx, bz), _y_ground(bx - nx * 1.1, bz - nz * 1.1))

                dy_a = ya_bank - (ya_bed - 0.03)
                dy_b = yb_bank - (yb_bed - 0.03)
                dy_m = 0.5 * (dy_a + dy_b)
                if dy_a > 0.02 and dy_b > 0.02 and dy_m >= WALL_DY_THRESHOLD_M:
                    top_a = np.array([ax, ya_bank, az], dtype=np.float64)
                    top_b = np.array([bx, yb_bank, bz], dtype=np.float64)
                    bot_a = np.array([ax + nx * WALL_BATTER_M, ya_bed - 0.03, az + nz * WALL_BATTER_M], dtype=np.float64)
                    bot_b = np.array([bx + nx * WALL_BATTER_M, yb_bed - 0.03, bz + nz * WALL_BATTER_M], dtype=np.float64)
                    want = np.array([nx, 0.08, nz], dtype=np.float64)
                    tb.add_quad_oriented(
                        bot_a, bot_b, top_b, top_a,
                        s_acc % 300.0, (s_acc + L) % 300.0, 0.0, dy_m,
                        want, SURF_CANAL_WALL, 0, 254, ao0=170, ao1=225, add_collision=True, is_wall=True,
                    )
                    n_canal += 2
                    canal_wall_segs.append((np.array([ax, az]), np.array([bx, bz]), ya_bank, yb_bank))
                s_acc += L

    # 2. GraniteCurb (3) retaining walls along exposed paved_u boundaries where |dy| >= 0.45m
    retain_wall_segs: list[tuple[np.ndarray, np.ndarray, float, float]] = []
    if not paved_u.is_empty:
        paved_prep = prep(paved_u)
        exposed = paved_u.boundary
        if not bldg_u.is_empty:
            exposed = exposed.difference(bldg_u.buffer(0.25))
        if not water_u.is_empty:
            exposed = exposed.difference(water_u.buffer(0.35))
        if not bridge_u.is_empty:
            exposed = exposed.difference(bridge_u.buffer(0.35))

        for ls in bsp._iter_lines(linemerge(bsp._iter_lines(exposed))):
            if ls.length < 0.5:
                continue
            pts = bsp._densify_ring(np.asarray(ls.coords, dtype=np.float64), max_step=3.0)
            if len(pts) < 2:
                continue
            s_acc = 0.0
            for k in range(len(pts) - 1):
                ax, az = pts[k]
                bx, bz = pts[k + 1]
                L = math.hypot(bx - ax, bz - az)
                if L < 0.2:
                    continue
                mx, mz = 0.5 * (ax + bx), 0.5 * (az + bz)
                if abs(mx) >= HALF_EXTENT_M - 0.15 or abs(mz) >= HALF_EXTENT_M - 0.15:
                    s_acc += L
                    continue
                tx_v, tz_v = (bx - ax) / L, (bz - az) / L
                nx, nz = -tz_v, tx_v
                # Point n_out OUT of paved_u into ground parcel
                if paved_prep.contains(Point(mx + nx * 0.20, mz + nz * 0.20)):
                    nx, nz = -nx, -nz
                tb_x = max(0, min(TILE_GRID - 1, int(math.floor((mx + HALF_EXTENT_M) / TILE_SIZE_M))))
                tb_z = max(0, min(TILE_GRID - 1, int(math.floor((mz + HALF_EXTENT_M) / TILE_SIZE_M))))
                tb = tiles[(tb_x, tb_z)]

                ya_dk = _y_deck_near(ax, az)
                yb_dk = _y_deck_near(bx, bz)
                ya_out = _y_outside_paved(ax + nx * 1.1, az + nz * 1.1)
                yb_out = _y_outside_paved(bx + nx * 1.1, bz + nz * 1.1)
                dy_a = ya_dk - ya_out
                dy_b = yb_dk - yb_out
                dy_m = 0.5 * (dy_a + dy_b)
                emit_retain = False
                if dy_m >= WALL_DY_THRESHOLD_M and (ya_dk > ya_out - 0.03 + 0.02) and (yb_dk > yb_out - 0.03 + 0.02):
                    top_a = np.array([ax, ya_dk, az], dtype=np.float64)
                    top_b = np.array([bx, yb_dk, bz], dtype=np.float64)
                    bot_a = np.array([ax + nx * WALL_BATTER_M, ya_out - 0.03, az + nz * WALL_BATTER_M], dtype=np.float64)
                    bot_b = np.array([bx + nx * WALL_BATTER_M, yb_out - 0.03, bz + nz * WALL_BATTER_M], dtype=np.float64)
                    want = np.array([nx, 0.08, nz], dtype=np.float64)
                    retain_wall_segs.append((np.array([ax, az]), np.array([bx, bz]), ya_out, yb_out))
                    emit_retain = True
                elif dy_m <= -WALL_DY_THRESHOLD_M and (ya_out > ya_dk - 0.03 + 0.02) and (yb_out > yb_dk - 0.03 + 0.02):
                    top_a = np.array([ax, ya_out, az], dtype=np.float64)
                    top_b = np.array([bx, yb_out, bz], dtype=np.float64)
                    bot_a = np.array([ax - nx * WALL_BATTER_M, ya_dk - 0.03, az - nz * WALL_BATTER_M], dtype=np.float64)
                    bot_b = np.array([bx - nx * WALL_BATTER_M, yb_dk - 0.03, bz - nz * WALL_BATTER_M], dtype=np.float64)
                    want = np.array([-nx, 0.08, -nz], dtype=np.float64)
                    retain_wall_segs.append((np.array([ax, az]), np.array([bx, bz]), ya_out, yb_out))
                    emit_retain = True
                if emit_retain:
                    tb.add_quad_oriented(
                        bot_a, bot_b, top_b, top_a,
                        s_acc % 300.0, (s_acc + L) % 300.0, 0.0, abs(dy_m),
                        want, SURF_GRANITE_CURB, 0, 254, ao0=175, ao1=225, add_collision=True, is_wall=True,
                    )
                    n_retain += 2
                s_acc += L

    return n_canal, n_retain, canal_wall_segs, retain_wall_segs


def _enforce_interior_seam_conformity(tiles: dict[tuple[int, int], TileGroundCollector]) -> int:
    """
    Guarantee zero T-junctions / cracks across all 15 interior 192m X and Z seams by:
      1. Clustering seam vertex heights into distinct elevation layers (within 1.80m)
         so overpass bridges (>=2.5m clearance) never pull lower underpasses upward,
         while steep hillside road/ground chord sags (0.4-1.3m) still conform cleanly.
      2. Including horizontal GraniteCurb top bevels (ny > 0.30) alongside decks/ground.
      3. Snapping existing seam vertices on both tiles to the shared canonical layer height
         and splitting any seam-touching edge that skips a neighbor's same-layer seam vertex.
    """
    eps = 1e-4
    layer_tol = 1.80
    n_splits = 0

    def _is_seam_conformable(surf: int, feat: int, tri: np.ndarray) -> bool:
        if (feat & bsp.FEAT_OUTER_SKIRT) != 0 or surf == SURF_CANAL_WALL:
            return False
        if surf == SURF_GRANITE_CURB:
            cr = np.cross(tri[1] - tri[0], tri[2] - tri[0])
            ln = float(np.linalg.norm(cr))
            return ln > 1e-8 and (cr[1] / ln) > 0.30
        return True

    def _cluster_layers(raw_pts: dict[float, list[float]]) -> dict[float, list[float]]:
        out: dict[float, list[float]] = {}
        for k, ys in raw_pts.items():
            ys_s = sorted(ys)
            clusters: list[float] = []
            cur_max = ys_s[0]
            for y in ys_s[1:]:
                if y - cur_max <= layer_tol:
                    cur_max = y
                else:
                    clusters.append(cur_max)
                    cur_max = y
            clusters.append(cur_max)
            out[k] = clusters
        return out

    def _match_layer(layers: list[float] | None, y_ref: float) -> float | None:
        if not layers:
            return None
        best = min(layers, key=lambda cy: abs(cy - y_ref))
        return best if abs(best - y_ref) <= layer_tol else None

    def _collect_seam_coords_x(x_seam: float, tz: int) -> dict[float, list[float]]:
        pts: dict[float, list[float]] = defaultdict(list)
        for tx_side in (int(round((x_seam + HALF_EXTENT_M) / TILE_SIZE_M)) - 1, int(round((x_seam + HALF_EXTENT_M) / TILE_SIZE_M))):
            if not (0 <= tx_side < TILE_GRID):
                continue
            tb = tiles[(tx_side, tz)]
            for i, tri in enumerate(tb.r_tris):
                if not _is_seam_conformable(tb.r_surf[i], tb.r_feat[i], tri):
                    continue
                for v in tri:
                    if abs(v[0] - x_seam) < eps:
                        pts[round(float(v[2]), 4)].append(float(v[1]))
        return _cluster_layers(pts)

    def _collect_seam_coords_z(z_seam: float, tx: int) -> dict[float, list[float]]:
        pts: dict[float, list[float]] = defaultdict(list)
        for tz_side in (int(round((z_seam + HALF_EXTENT_M) / TILE_SIZE_M)) - 1, int(round((z_seam + HALF_EXTENT_M) / TILE_SIZE_M))):
            if not (0 <= tz_side < TILE_GRID):
                continue
            tb = tiles[(tx, tz_side)]
            for i, tri in enumerate(tb.r_tris):
                if not _is_seam_conformable(tb.r_surf[i], tb.r_feat[i], tri):
                    continue
                for v in tri:
                    if abs(v[2] - z_seam) < eps:
                        pts[round(float(v[0]), 4)].append(float(v[1]))
        return _cluster_layers(pts)

    def _split_tile_tris_on_axis(
        tb: TileGroundCollector,
        axis: int,
        seam_val: float,
        seam_pts: dict[float, list[float]],
    ) -> int:
        if len(seam_pts) < 1:
            return 0
        other = 2 if axis == 0 else 0
        sorted_k = sorted(seam_pts.keys())
        splits_done = 0

        def _snap_seam_vertex(v: np.ndarray) -> np.ndarray:
            if abs(v[axis] - seam_val) < eps:
                k = round(float(v[other]), 4)
                ym = _match_layer(seam_pts.get(k), float(v[1]))
                if ym is not None:
                    vc_out = v.copy()
                    vc_out[axis] = seam_val
                    vc_out[1] = ym
                    return vc_out
            return v

        new_r_tris, new_r_uv, new_r_surf, new_r_feat, new_r_ao, new_r_hw = [], [], [], [], [], []
        for i, tri in enumerate(tb.r_tris):
            feat = tb.r_feat[i]
            surf = tb.r_surf[i]
            if not _is_seam_conformable(surf, feat, tri):
                new_r_tris.append(tri); new_r_uv.append(tb.r_uv[i]); new_r_surf.append(surf)
                new_r_feat.append(feat); new_r_ao.append(tb.r_ao[i]); new_r_hw.append(tb.r_hw_dm[i])
                continue

            tri_s = np.stack([_snap_seam_vertex(tri[0]), _snap_seam_vertex(tri[1]), _snap_seam_vertex(tri[2])], axis=0)
            on_seam = [abs(tri_s[v, axis] - seam_val) < eps for v in range(3)]
            if sum(on_seam) != 2:
                new_r_tris.append(tri_s); new_r_uv.append(tb.r_uv[i]); new_r_surf.append(surf)
                new_r_feat.append(feat); new_r_ao.append(tb.r_ao[i]); new_r_hw.append(tb.r_hw_dm[i])
                continue

            idx_on = [v for v in range(3) if on_seam[v]]
            idx_opp = [v for v in range(3) if not on_seam[v]][0]
            a_i, b_i = idx_on[0], idx_on[1]
            if (a_i + 1) % 3 != b_i:
                a_i, b_i = b_i, a_i
            va, vb, vc = tri_s[a_i], tri_s[b_i], tri_s[idx_opp]
            ca, cb = float(va[other]), float(vb[other])
            lo, hi = min(ca, cb), max(ca, cb)
            span = cb - ca

            mids_y: list[tuple[float, float]] = []
            for mk in sorted_k:
                if lo + 1e-3 < mk < hi - 1e-3:
                    t = (mk - ca) / span if abs(span) > 1e-8 else 0.5
                    y_lin = float(va[1]) * (1.0 - t) + float(vb[1]) * t
                    ym = _match_layer(seam_pts[mk], y_lin)
                    if ym is not None:
                        mids_y.append((mk, ym))
            if not mids_y:
                new_r_tris.append(tri_s); new_r_uv.append(tb.r_uv[i]); new_r_surf.append(surf)
                new_r_feat.append(feat); new_r_ao.append(tb.r_ao[i]); new_r_hw.append(tb.r_hw_dm[i])
                continue

            if ca > cb:
                mids_y.reverse()
            uva, uvb, uvc = tb.r_uv[i][a_i], tb.r_uv[i][b_i], tb.r_uv[i][idx_opp]
            aoa, aob, aoc = tb.r_ao[i][a_i], tb.r_ao[i][b_i], tb.r_ao[i][idx_opp]

            chain_pts = [va]
            chain_uv = [uva]
            chain_ao = [aoa]
            for mk, ym in mids_y:
                t = (mk - ca) / span if abs(span) > 1e-8 else 0.5
                p_m = va.copy()
                p_m[axis] = seam_val
                p_m[other] = mk
                p_m[1] = ym
                chain_pts.append(p_m)
                chain_uv.append(uva * (1.0 - t) + uvb * t)
                chain_ao.append(int(round(aoa * (1.0 - t) + aob * t)))
            chain_pts.append(vb)
            chain_uv.append(uvb)
            chain_ao.append(aob)

            for s in range(len(chain_pts) - 1):
                st = np.stack([chain_pts[s], chain_pts[s + 1], vc], axis=0)
                suv = np.stack([chain_uv[s], chain_uv[s + 1], uvc], axis=0)
                sao = np.array([chain_ao[s], chain_ao[s + 1], aoc], dtype=np.uint8)
                new_r_tris.append(st); new_r_uv.append(suv); new_r_surf.append(surf)
                new_r_feat.append(feat); new_r_ao.append(sao); new_r_hw.append(tb.r_hw_dm[i])
            splits_done += len(mids_y)

        tb.r_tris, tb.r_uv, tb.r_surf, tb.r_feat, tb.r_ao, tb.r_hw_dm = (
            new_r_tris, new_r_uv, new_r_surf, new_r_feat, new_r_ao, new_r_hw
        )

        # Apply matching snap + split to col_tris (only walkable / non-vertical triangles)
        new_c_tris = []
        new_c_is_wall = []
        for ci_idx, tri in enumerate(tb.c_tris):
            is_w = tb.c_is_wall[ci_idx] if ci_idx < len(tb.c_is_wall) else False
            ccr = np.cross(tri[1] - tri[0], tri[2] - tri[0])
            cln = float(np.linalg.norm(ccr))
            if is_w or (cln > 1e-8 and (ccr[1] / cln) <= 0.05):
                new_c_tris.append(tri)
                new_c_is_wall.append(is_w)
                continue
            tri_s = np.stack([_snap_seam_vertex(tri[0]), _snap_seam_vertex(tri[1]), _snap_seam_vertex(tri[2])], axis=0)
            on_seam = [abs(tri_s[v, axis] - seam_val) < eps for v in range(3)]
            if sum(on_seam) != 2:
                new_c_tris.append(tri_s)
                new_c_is_wall.append(is_w)
                continue
            idx_on = [v for v in range(3) if on_seam[v]]
            idx_opp = [v for v in range(3) if not on_seam[v]][0]
            a_i, b_i = idx_on[0], idx_on[1]
            if (a_i + 1) % 3 != b_i:
                a_i, b_i = b_i, a_i
            va, vb, vc = tri_s[a_i], tri_s[b_i], tri_s[idx_opp]
            ca, cb = float(va[other]), float(vb[other])
            lo, hi = min(ca, cb), max(ca, cb)
            span = cb - ca
            mids_y: list[tuple[float, float]] = []
            for mk in sorted_k:
                if lo + 1e-3 < mk < hi - 1e-3:
                    t = (mk - ca) / span if abs(span) > 1e-8 else 0.5
                    y_lin = float(va[1]) * (1.0 - t) + float(vb[1]) * t
                    ym = _match_layer(seam_pts[mk], y_lin)
                    if ym is not None:
                        mids_y.append((mk, ym))
            if not mids_y:
                new_c_tris.append(tri_s)
                new_c_is_wall.append(is_w)
                continue
            if ca > cb:
                mids_y.reverse()
            chain_pts = [va]
            for mk, ym in mids_y:
                p_m = va.copy()
                p_m[axis] = seam_val
                p_m[other] = mk
                p_m[1] = ym
                chain_pts.append(p_m)
            chain_pts.append(vb)
            for s in range(len(chain_pts) - 1):
                new_c_tris.append(np.stack([chain_pts[s], chain_pts[s + 1], vc], axis=0))
                new_c_is_wall.append(is_w)

        tb.c_tris = new_c_tris
        tb.c_is_wall = new_c_is_wall
        return splits_done

    for tx in range(1, TILE_GRID):
        x_seam = -HALF_EXTENT_M + tx * TILE_SIZE_M
        for tz in range(TILE_GRID):
            s_pts = _collect_seam_coords_x(x_seam, tz)
            n_splits += _split_tile_tris_on_axis(tiles[(tx - 1, tz)], 0, x_seam, s_pts)
            n_splits += _split_tile_tris_on_axis(tiles[(tx, tz)], 0, x_seam, s_pts)

    for tz in range(1, TILE_GRID):
        z_seam = -HALF_EXTENT_M + tz * TILE_SIZE_M
        for tx in range(TILE_GRID):
            s_pts = _collect_seam_coords_z(z_seam, tx)
            n_splits += _split_tile_tris_on_axis(tiles[(tx, tz - 1)], 2, z_seam, s_pts)
            n_splits += _split_tile_tris_on_axis(tiles[(tx, tz)], 2, z_seam, s_pts)

    return n_splits


def _clip_poly_to_tile_box(
    poly: list[np.ndarray],
    ox0: float,
    ox1: float,
    oz0: float,
    oz1: float,
) -> list[np.ndarray]:
    """Sutherland-Hodgman clip of a 3D(+attr) polygon in XZ against [ox0, ox1] x [oz0, oz1]."""
    for axis, bound, keep_ge in ((0, ox0, True), (0, ox1, False), (2, oz0, True), (2, oz1, False)):
        if len(poly) < 3:
            return []
        nxt: list[np.ndarray] = []
        prev = poly[-1]
        prev_d = (float(prev[axis]) - bound) if keep_ge else (bound - float(prev[axis]))
        for cur in poly:
            cur_d = (float(cur[axis]) - bound) if keep_ge else (bound - float(cur[axis]))
            if cur_d >= 0.0:
                if prev_d < 0.0:
                    denom = prev_d - cur_d
                    t = prev_d / denom if abs(denom) > 1e-12 else 0.5
                    inter = prev + t * (cur - prev)
                    inter[axis] = bound
                    nxt.append(inter)
                nxt.append(cur)
            elif prev_d >= 0.0:
                denom = prev_d - cur_d
                t = prev_d / denom if abs(denom) > 1e-12 else 0.5
                inter = prev + t * (cur - prev)
                inter[axis] = bound
                nxt.append(inter)
            prev = cur
            prev_d = cur_d
        dedup: list[np.ndarray] = []
        for v in nxt:
            if not dedup or float(np.linalg.norm(v[:3] - dedup[-1][:3])) > 1e-7:
                dedup.append(v)
        if len(dedup) >= 2 and float(np.linalg.norm(dedup[-1][:3] - dedup[0][:3])) <= 1e-7:
            dedup.pop()
        poly = dedup
    return poly if len(poly) >= 3 else []


def _clip_and_redistribute_seam_crossing_tris(tiles: dict[tuple[int, int], TileGroundCollector]) -> tuple[int, int]:
    """
    Clip any render or collision triangle whose XZ AABB crosses a 192m tile boundary
    into every overlapped tile so 0 curb/bridge overhangs leave empty strips or seam steps.
    """
    clipped_r = 0
    clipped_c = 0
    eps = 1e-6
    extra_r: dict[tuple[int, int], list[tuple[np.ndarray, np.ndarray, int, int, np.ndarray, int]]] = defaultdict(list)
    extra_c: dict[tuple[int, int], list[tuple[np.ndarray, bool]]] = defaultdict(list)

    for (tx, tz), tb in tiles.items():
        tx0 = -HALF_EXTENT_M + tx * TILE_SIZE_M
        tz0 = -HALF_EXTENT_M + tz * TILE_SIZE_M
        tx1, tz1 = tx0 + TILE_SIZE_M, tz0 + TILE_SIZE_M

        keep_r_tris, keep_r_uv, keep_r_surf, keep_r_feat, keep_r_ao, keep_r_hw = [], [], [], [], [], []
        for i, tri in enumerate(tb.r_tris):
            min_x = float(tri[:, 0].min())
            max_x = float(tri[:, 0].max())
            min_z = float(tri[:, 2].min())
            max_z = float(tri[:, 2].max())
            if min_x >= tx0 - eps and max_x <= tx1 + eps and min_z >= tz0 - eps and max_z <= tz1 + eps:
                keep_r_tris.append(tri); keep_r_uv.append(tb.r_uv[i]); keep_r_surf.append(tb.r_surf[i])
                keep_r_feat.append(tb.r_feat[i]); keep_r_ao.append(tb.r_ao[i]); keep_r_hw.append(tb.r_hw_dm[i])
                continue

            clipped_r += 1
            ov_tx0 = max(0, min(TILE_GRID - 1, int(math.floor((min_x + HALF_EXTENT_M + eps) / TILE_SIZE_M))))
            ov_tx1 = max(0, min(TILE_GRID - 1, int(math.floor((max_x + HALF_EXTENT_M - eps) / TILE_SIZE_M))))
            ov_tz0 = max(0, min(TILE_GRID - 1, int(math.floor((min_z + HALF_EXTENT_M + eps) / TILE_SIZE_M))))
            ov_tz1 = max(0, min(TILE_GRID - 1, int(math.floor((max_z + HALF_EXTENT_M - eps) / TILE_SIZE_M))))
            if ov_tx1 < ov_tx0:
                ov_tx1 = ov_tx0
            if ov_tz1 < ov_tz0:
                ov_tz1 = ov_tz0

            uv = tb.r_uv[i]
            ao = tb.r_ao[i].astype(np.float64)
            poly_v = [
                np.array([tri[v, 0], tri[v, 1], tri[v, 2], uv[v, 0], uv[v, 1], ao[v]], dtype=np.float64)
                for v in range(3)
            ]
            surf = tb.r_surf[i]
            feat = tb.r_feat[i]
            hw_dm = tb.r_hw_dm[i]
            for otz in range(ov_tz0, ov_tz1 + 1):
                oz0 = -HALF_EXTENT_M + otz * TILE_SIZE_M
                oz1 = oz0 + TILE_SIZE_M
                for otx in range(ov_tx0, ov_tx1 + 1):
                    ox0 = -HALF_EXTENT_M + otx * TILE_SIZE_M
                    ox1 = ox0 + TILE_SIZE_M
                    cpoly = _clip_poly_to_tile_box(poly_v, ox0, ox1, oz0, oz1)
                    if not cpoly:
                        continue
                    for k in range(1, len(cpoly) - 1):
                        va, vb, vc = cpoly[0], cpoly[k], cpoly[k + 1]
                        st = np.stack([va[:3], vb[:3], vc[:3]], axis=0)
                        cr = np.cross(st[1] - st[0], st[2] - st[0])
                        if float(np.linalg.norm(cr)) <= 1e-8:
                            continue
                        suv = np.array([[va[3], va[4]], [vb[3], vb[4]], [vc[3], vc[4]]], dtype=np.float64)
                        sao = np.clip(np.rint([va[5], vb[5], vc[5]]), 0, 255).astype(np.uint8)
                        if otx == tx and otz == tz:
                            keep_r_tris.append(st); keep_r_uv.append(suv); keep_r_surf.append(surf)
                            keep_r_feat.append(feat); keep_r_ao.append(sao); keep_r_hw.append(hw_dm)
                        else:
                            extra_r[(otx, otz)].append((st, suv, surf, feat, sao, hw_dm))

        tb.r_tris, tb.r_uv, tb.r_surf, tb.r_feat, tb.r_ao, tb.r_hw_dm = (
            keep_r_tris, keep_r_uv, keep_r_surf, keep_r_feat, keep_r_ao, keep_r_hw
        )

        keep_c_tris, keep_c_wall = [], []
        for i, tri in enumerate(tb.c_tris):
            is_w = tb.c_is_wall[i] if i < len(tb.c_is_wall) else False
            min_x = float(tri[:, 0].min())
            max_x = float(tri[:, 0].max())
            min_z = float(tri[:, 2].min())
            max_z = float(tri[:, 2].max())
            if min_x >= tx0 - eps and max_x <= tx1 + eps and min_z >= tz0 - eps and max_z <= tz1 + eps:
                keep_c_tris.append(tri); keep_c_wall.append(is_w)
                continue

            clipped_c += 1
            ov_tx0 = max(0, min(TILE_GRID - 1, int(math.floor((min_x + HALF_EXTENT_M + eps) / TILE_SIZE_M))))
            ov_tx1 = max(0, min(TILE_GRID - 1, int(math.floor((max_x + HALF_EXTENT_M - eps) / TILE_SIZE_M))))
            ov_tz0 = max(0, min(TILE_GRID - 1, int(math.floor((min_z + HALF_EXTENT_M + eps) / TILE_SIZE_M))))
            ov_tz1 = max(0, min(TILE_GRID - 1, int(math.floor((max_z + HALF_EXTENT_M - eps) / TILE_SIZE_M))))
            if ov_tx1 < ov_tx0:
                ov_tx1 = ov_tx0
            if ov_tz1 < ov_tz0:
                ov_tz1 = ov_tz0

            poly_c = [tri[0].copy(), tri[1].copy(), tri[2].copy()]
            for otz in range(ov_tz0, ov_tz1 + 1):
                oz0 = -HALF_EXTENT_M + otz * TILE_SIZE_M
                oz1 = oz0 + TILE_SIZE_M
                for otx in range(ov_tx0, ov_tx1 + 1):
                    ox0 = -HALF_EXTENT_M + otx * TILE_SIZE_M
                    ox1 = ox0 + TILE_SIZE_M
                    cpoly = _clip_poly_to_tile_box(poly_c, ox0, ox1, oz0, oz1)
                    if not cpoly:
                        continue
                    for k in range(1, len(cpoly) - 1):
                        st = np.stack([cpoly[0], cpoly[k], cpoly[k + 1]], axis=0)
                        cr = np.cross(st[1] - st[0], st[2] - st[0])
                        if float(np.linalg.norm(cr)) <= 1e-8:
                            continue
                        if otx == tx and otz == tz:
                            keep_c_tris.append(st); keep_c_wall.append(is_w)
                        else:
                            extra_c[(otx, otz)].append((st, is_w))

        tb.c_tris = keep_c_tris
        tb.c_is_wall = keep_c_wall

    for key, items in extra_r.items():
        tb = tiles[key]
        for st, suv, surf, feat, sao, hw_dm in items:
            tb.add_render_tri(st, suv, surf, feat, sao, hw_dm)
    for key, items in extra_c.items():
        tb = tiles[key]
        for st, is_w in items:
            tb.add_col_tri(st, is_wall=is_w)

    return clipped_r, clipped_c


def _subdivide_tris_in_cliff_mask(
    tiles: dict[tuple[int, int], TileGroundCollector],
    cliff_tuck: HeroCliffTuckOracle | None,
) -> tuple[int, int]:
    """
    Clamp cliff-mask triangle vertices to min(y, rclf_min_y - 0.35) and adaptively
    1-to-4 subdivide ONLY triangles whose interior still approaches/exceeds RCLF.
    """
    if cliff_tuck is None:
        return 0, 0
    sub_r = 0
    sub_c = 0
    min_edge_sq = 0.25 * 0.25
    sample_barys = (
        (0.5, 0.5, 0.0), (0.0, 0.5, 0.5), (0.5, 0.0, 0.5),
        (1.0 / 3.0, 1.0 / 3.0, 1.0 / 3.0),
        (0.6, 0.2, 0.2), (0.2, 0.6, 0.2), (0.2, 0.2, 0.6),
    )

    def _clamp_tri_verts(tri: np.ndarray) -> np.ndarray:
        out = tri.copy()
        for k in range(3):
            out[k, 1] = cliff_tuck.clamp_scalar_y(float(out[k, 0]), float(out[k, 1]), float(out[k, 2]), 0.35)
        return out

    def _needs_sub(tri: np.ndarray) -> bool:
        d01 = (tri[1, 0] - tri[0, 0]) ** 2 + (tri[1, 2] - tri[0, 2]) ** 2
        d12 = (tri[2, 0] - tri[1, 0]) ** 2 + (tri[2, 2] - tri[1, 2]) ** 2
        d20 = (tri[0, 0] - tri[2, 0]) ** 2 + (tri[0, 2] - tri[2, 2]) ** 2
        max_sq = max(d01, d12, d20)
        if max_sq <= min_edge_sq:
            return False
        if max_sq > 1.5 * 1.5:
            return cliff_tuck.bbox_overlaps_mask(
                float(tri[:, 0].min()), float(tri[:, 2].min()), float(tri[:, 0].max()), float(tri[:, 2].max())
            )
        for w0, w1, w2 in sample_barys:
            qx = float(w0 * tri[0, 0] + w1 * tri[1, 0] + w2 * tri[2, 0])
            qz = float(w0 * tri[0, 2] + w1 * tri[1, 2] + w2 * tri[2, 2])
            if not (cliff_tuck.rx0 <= qx <= cliff_tuck.rx1 and cliff_tuck.rz0 <= qz <= cliff_tuck.rz1):
                continue
            fx = int(np.clip(round((qx - cliff_tuck.bx0) / cliff_tuck.bw * (cliff_tuck.w - 1)), 0, cliff_tuck.w - 1))
            fz = int(np.clip(round((qz - cliff_tuck.bz0) / cliff_tuck.bh * (cliff_tuck.h - 1)), 0, cliff_tuck.h - 1))
            if cliff_tuck.mask_u8[fz, fx] == 0:
                continue
            ry = cliff_tuck.query_rclf_min_y_scalar(qx, qz)
            if ry is not None:
                qy = float(w0 * tri[0, 1] + w1 * tri[1, 1] + w2 * tri[2, 1])
                if qy > ry - 0.10:
                    return True
        return False

    def _sub_r_rec(tri: np.ndarray, uv: np.ndarray, ao_f: np.ndarray, depth: int) -> list[tuple[np.ndarray, np.ndarray, np.ndarray]]:
        if depth >= 5 or not _needs_sub(tri):
            return [(tri, uv, ao_f)]
        m01 = 0.5 * (tri[0] + tri[1]); m01[1] = cliff_tuck.clamp_scalar_y(float(m01[0]), float(m01[1]), float(m01[2]), 0.35)
        m12 = 0.5 * (tri[1] + tri[2]); m12[1] = cliff_tuck.clamp_scalar_y(float(m12[0]), float(m12[1]), float(m12[2]), 0.35)
        m20 = 0.5 * (tri[2] + tri[0]); m20[1] = cliff_tuck.clamp_scalar_y(float(m20[0]), float(m20[1]), float(m20[2]), 0.35)
        u01 = 0.5 * (uv[0] + uv[1]); u12 = 0.5 * (uv[1] + uv[2]); u20 = 0.5 * (uv[2] + uv[0])
        a01 = 0.5 * (ao_f[0] + ao_f[1]); a12 = 0.5 * (ao_f[1] + ao_f[2]); a20 = 0.5 * (ao_f[2] + ao_f[0])
        out: list[tuple[np.ndarray, np.ndarray, np.ndarray]] = []
        for ct, cu, ca in (
            (np.stack([tri[0], m01, m20]), np.stack([uv[0], u01, u20]), np.array([ao_f[0], a01, a20])),
            (np.stack([m01, tri[1], m12]), np.stack([u01, uv[1], u12]), np.array([a01, ao_f[1], a12])),
            (np.stack([m20, m12, tri[2]]), np.stack([u20, u12, uv[2]]), np.array([a20, a12, ao_f[2]])),
            (np.stack([m01, m12, m20]), np.stack([u01, u12, u20]), np.array([a01, a12, a20])),
        ):
            out.extend(_sub_r_rec(ct, cu, ca, depth + 1))
        return out

    def _sub_c_rec(tri: np.ndarray, depth: int) -> list[np.ndarray]:
        if depth >= 5 or not _needs_sub(tri):
            return [tri]
        m01 = 0.5 * (tri[0] + tri[1]); m01[1] = cliff_tuck.clamp_scalar_y(float(m01[0]), float(m01[1]), float(m01[2]), 0.35)
        m12 = 0.5 * (tri[1] + tri[2]); m12[1] = cliff_tuck.clamp_scalar_y(float(m12[0]), float(m12[1]), float(m12[2]), 0.35)
        m20 = 0.5 * (tri[2] + tri[0]); m20[1] = cliff_tuck.clamp_scalar_y(float(m20[0]), float(m20[1]), float(m20[2]), 0.35)
        out: list[np.ndarray] = []
        for ct in (
            np.stack([tri[0], m01, m20]),
            np.stack([m01, tri[1], m12]),
            np.stack([m20, m12, tri[2]]),
            np.stack([m01, m12, m20]),
        ):
            out.extend(_sub_c_rec(ct, depth + 1))
        return out

    for (tx, tz), tb in tiles.items():
        tx0 = -HALF_EXTENT_M + tx * TILE_SIZE_M
        tz0 = -HALF_EXTENT_M + tz * TILE_SIZE_M
        if not cliff_tuck.bbox_overlaps_mask(tx0, tz0, tx0 + TILE_SIZE_M, tz0 + TILE_SIZE_M):
            continue
        nr_t, nr_u, nr_s, nr_f, nr_a, nr_h = [], [], [], [], [], []
        for i, tri in enumerate(tb.r_tris):
            if cliff_tuck.bbox_overlaps_mask(
                float(tri[:, 0].min()), float(tri[:, 2].min()), float(tri[:, 0].max()), float(tri[:, 2].max())
            ):
                ctri = _clamp_tri_verts(tri)
                subs = _sub_r_rec(ctri, tb.r_uv[i], tb.r_ao[i].astype(np.float64), 0)
                sub_r += len(subs) - 1
                for st, su, sa in subs:
                    nr_t.append(st); nr_u.append(su); nr_s.append(tb.r_surf[i])
                    nr_f.append(tb.r_feat[i]); nr_a.append(np.clip(np.rint(sa), 0, 255).astype(np.uint8))
                    nr_h.append(tb.r_hw_dm[i])
            else:
                nr_t.append(tri); nr_u.append(tb.r_uv[i]); nr_s.append(tb.r_surf[i])
                nr_f.append(tb.r_feat[i]); nr_a.append(tb.r_ao[i]); nr_h.append(tb.r_hw_dm[i])
        tb.r_tris, tb.r_uv, tb.r_surf, tb.r_feat, tb.r_ao, tb.r_hw_dm = nr_t, nr_u, nr_s, nr_f, nr_a, nr_h

        nc_t, nc_w = [], []
        for i, tri in enumerate(tb.c_tris):
            is_w = tb.c_is_wall[i] if i < len(tb.c_is_wall) else False
            if (not is_w) and cliff_tuck.bbox_overlaps_mask(
                float(tri[:, 0].min()), float(tri[:, 2].min()), float(tri[:, 0].max()), float(tri[:, 2].max())
            ):
                ctri = _clamp_tri_verts(tri)
                subs = _sub_c_rec(ctri, 0)
                sub_c += len(subs) - 1
                for st in subs:
                    nc_t.append(st); nc_w.append(is_w)
            else:
                nc_t.append(tri); nc_w.append(is_w)
        tb.c_tris = nc_t
        tb.c_is_wall = nc_w

    return sub_r, sub_c


def _stitch_interior_vertical_steps(
    tiles: dict[tuple[int, int], TileGroundCollector],
    bridge_u,
    dy_thresh_a: float = 0.10,
    dy_thresh_b: float = 0.15,
) -> tuple[int, int]:
    """
    Post-triangulation watertight 3D step stitcher across all 256 tiles.
    Closes BOTH:
      1. Shared interior XZ edges (a_xz, b_xz) between opposite-side non-wall triangles with dy > dy_thresh
      2. Unmatched interior T-junction edges (len==1) where adjacent parcels use different edge densities
         (e.g. SetbackGravel 5m vs StreamBed 2m along La Sionne, or VineyardSoil 8m vs MeadowTurf 12m),
         probing the tile's non-wall triangle grid just across the edge (+0.15m along n_out).
    Excludes intentional multi-level bridge deck overpasses inside bridge_u.
    Emits battered outward-facing retaining/curb/bank skirt quads with ny >= 0.01 (0 inverted tris).
    """
    bridge_prep = prep(bridge_u.buffer(0.6)) if (bridge_u is not None and not bridge_u.is_empty) else None
    bridge_deck_surfs = frozenset({
        SURF_ASPHALT,
        SURF_OLD_TOWN_PAVES,
        SURF_SIDEWALK_GRANITE,
        SURF_RAIL_BALLAST,
        SURF_STEEL_RAIL_TIMBER,
    })
    urban_surfs = frozenset({
        SURF_ASPHALT,
        SURF_OLD_TOWN_PAVES,
        SURF_SIDEWALK_GRANITE,
        SURF_GRANITE_CURB,
        SURF_PLAZA_PAVES,
        SURF_RAIL_BALLAST,
        SURF_STEEL_RAIL_TIMBER,
        SURF_STADIUM_PITCH_MARKINGS,
        SURF_ROUNDABOUT_ISLAND,
    })
    eps_seam = 1e-3
    grid_cell = 4.0
    grid_n = int(math.ceil(TILE_SIZE_M / grid_cell))
    n_edges = 0
    n_tris = 0

    def _emit_skirt_segment(
        tb: TileGroundCollector,
        tx0: float,
        tx1: float,
        tz0: float,
        tz1: float,
        x0: float,
        z0: float,
        x1: float,
        z1: float,
        yh0: float,
        yh1: float,
        yl0: float,
        yl1: float,
        nx: float,
        nz: float,
        s_hi_surf: int,
        s_lo_surf: int,
        dy_thresh: float,
    ) -> int:
        dy0 = yh0 - yl0
        dy1 = yh1 - yl1
        if max(dy0, dy1) <= dy_thresh:
            return 0
        seg_l = math.hypot(x1 - x0, z1 - z0)
        if seg_l < 1e-4:
            return 0

        if SURF_RIVER_SHINGLE in (s_hi_surf, s_lo_surf):
            skirt_surf = SURF_CANAL_WALL
        elif (s_hi_surf in urban_surfs) or (s_lo_surf in urban_surfs):
            skirt_surf = SURF_GRANITE_CURB
        elif SURF_ALPINE_ROCK in (s_hi_surf, s_lo_surf):
            skirt_surf = SURF_ALPINE_ROCK
        else:
            skirt_surf = SURF_MEADOW_TURF

        bat0 = max(0.012, 0.013 * dy0) if dy0 > 1e-3 else 0.0
        bat1 = max(0.012, 0.013 * dy1) if dy1 > 1e-3 else 0.0
        tuck0 = 0.02 if dy0 > 1e-3 else 0.0
        tuck1 = 0.02 if dy1 > 1e-3 else 0.0

        top0 = np.array([x0, yh0, z0], dtype=np.float64)
        top1 = np.array([x1, yh1, z1], dtype=np.float64)
        bot0 = np.array([
            min(tx1, max(tx0, x0 + nx * bat0)),
            yl0 - tuck0,
            min(tz1, max(tz0, z0 + nz * bat0)),
        ], dtype=np.float64)
        bot1 = np.array([
            min(tx1, max(tx0, x1 + nx * bat1)),
            yl1 - tuck1,
            min(tz1, max(tz0, z1 + nz * bat1)),
        ], dtype=np.float64)

        want = np.array([nx, 0.08, nz], dtype=np.float64)
        # Tile-local world-aligned UV & height-based V so adjacent skirt quads share identical vertices
        u0 = round((x0 - tx0) + (z0 - tz0), 3) % 300.0
        u1 = round((x1 - tx0) + (z1 - tz0), 3) % 300.0
        vt0 = round(max(0.0, dy0), 3)
        vt1 = round(max(0.0, dy1), 3)

        if dy0 <= 1e-3:
            cand_tris = [
                (top0, bot1, top1, (u0, vt0), (u1, 0.0), (u1, vt1), (225, 175, 225)),
            ]
        elif dy1 <= 1e-3:
            cand_tris = [
                (bot0, top1, top0, (u0, 0.0), (u1, vt1), (u0, vt0), (175, 225, 225)),
            ]
        else:
            cand_tris = [
                (bot0, bot1, top1, (u0, 0.0), (u1, 0.0), (u1, vt1), (175, 175, 225)),
                (bot0, top1, top0, (u0, 0.0), (u1, vt1), (u0, vt0), (175, 225, 225)),
            ]

        ox32 = np.float32(tx0)
        oz32 = np.float32(tz0)
        emitted = 0
        for pa_t, pb_t, pc_t, uva, uvb, uvc, tao in cand_tris:
            cr_t = np.cross(pb_t - pa_t, pc_t - pa_t)
            ln_t = float(np.linalg.norm(cr_t))
            if ln_t <= 1e-8:
                continue
            if float(np.dot(cr_t, want)) < 0.0:
                pb_t, pc_t = pc_t, pb_t
                uvb, uvc = uvc, uvb
                tao = (tao[0], tao[2], tao[1])
                cr_t = -cr_t
            ny_t = float(cr_t[1] / ln_t)
            if ny_t < 0.01:
                if cr_t[1] < 0.0:
                    pb_t, pc_t = pc_t, pb_t
                    uvb, uvc = uvc, uvb
                    tao = (tao[0], tao[2], tao[1])
                    cr_t = -cr_t
                    ny_t = float(cr_t[1] / ln_t)
                if ny_t < 0.01:
                    continue
            # Post-float32 guard matching SionGroundCatalog.DecodeTile & verify_rsgd_python
            fp0 = np.array([ox32 + np.float32(pa_t[0] - tx0), np.float32(pa_t[1]), oz32 + np.float32(pa_t[2] - tz0)], dtype=np.float64)
            fp1 = np.array([ox32 + np.float32(pb_t[0] - tx0), np.float32(pb_t[1]), oz32 + np.float32(pb_t[2] - tz0)], dtype=np.float64)
            fp2 = np.array([ox32 + np.float32(pc_t[0] - tx0), np.float32(pc_t[1]), oz32 + np.float32(pc_t[2] - tz0)], dtype=np.float64)
            fcr = np.cross(fp1 - fp0, fp2 - fp0)
            fln = float(np.linalg.norm(fcr))
            if fln <= 1e-6 or float(fcr[1] / fln) <= 1e-4:
                continue
            tri_arr = np.stack([pa_t, pb_t, pc_t], axis=0)
            uv_arr = np.array([uva, uvb, uvc], dtype=np.float64)
            ao_arr = np.array(tao, dtype=np.uint8)
            tb.add_render_tri(tri_arr, uv_arr, skirt_surf, 0, ao_arr, 254)
            emitted += 1
        return emitted

    for (tx, tz), tb in tiles.items():
        tx0 = tb.origin_x
        tz0 = tb.origin_z
        tx1 = tx0 + TILE_SIZE_M
        tz1 = tz0 + TILE_SIZE_M

        edges: dict[tuple[tuple[int, int], tuple[int, int]], list[tuple[float, float, int, float, float]]] = defaultdict(list)
        # Spatial hash grid of non-wall triangles & unique lowest-Y vertices for fast T-junction probing
        cells: list[list[int]] = [[] for _ in range(grid_n * grid_n)]
        v_cells: list[list[tuple[float, float, float, int]]] = [[] for _ in range(grid_n * grid_n)]
        v_min_y: dict[tuple[int, int], tuple[float, float, float, int]] = {}
        nw_tris: list[np.ndarray] = []
        nw_surfs: list[int] = []

        orig_count = len(tb.r_tris)
        for ti in range(orig_count):
            surf = tb.r_surf[ti]
            feat = tb.r_feat[ti]
            if (feat & bsp.FEAT_OUTER_SKIRT) != 0 or surf == SURF_CANAL_WALL:
                continue
            tri = tb.r_tris[ti]
            cr = np.cross(tri[1] - tri[0], tri[2] - tri[0])
            ln = float(np.linalg.norm(cr))
            if ln <= 1e-8:
                continue
            ny = float(cr[1] / ln)
            if ny <= (0.30 if surf == SURF_GRANITE_CURB else 0.20):
                continue

            nwi = len(nw_tris)
            nw_tris.append(tri)
            nw_surfs.append(surf)
            for vi in range(3):
                vx, vy, vz = float(tri[vi, 0]), float(tri[vi, 1]), float(tri[vi, 2])
                vk = (int(round(vx * 1000.0)), int(round(vz * 1000.0)))
                prev = v_min_y.get(vk)
                if prev is None or vy < prev[1]:
                    v_min_y[vk] = (vx, vy, vz, surf)
            ix0 = max(0, min(grid_n - 1, int(math.floor((float(tri[:, 0].min()) - tx0) / grid_cell))))
            ix1 = max(0, min(grid_n - 1, int(math.floor((float(tri[:, 0].max()) - tx0) / grid_cell))))
            iz0 = max(0, min(grid_n - 1, int(math.floor((float(tri[:, 2].min()) - tz0) / grid_cell))))
            iz1 = max(0, min(grid_n - 1, int(math.floor((float(tri[:, 2].max()) - tz0) / grid_cell))))
            for cz in range(iz0, iz1 + 1):
                row = cz * grid_n
                for cx in range(ix0, ix1 + 1):
                    cells[row + cx].append(nwi)

            for a_i, b_i, c_i in ((0, 1, 2), (1, 2, 0), (2, 0, 1)):
                pa, pb, pc = tri[a_i], tri[b_i], tri[c_i]
                ka = (int(round(float(pa[0]) * 1000.0)), int(round(float(pa[2]) * 1000.0)))
                kb = (int(round(float(pb[0]) * 1000.0)), int(round(float(pb[2]) * 1000.0)))
                if ka == kb:
                    continue
                if ka < kb:
                    edges[(ka, kb)].append((float(pa[1]), float(pb[1]), surf, float(pc[0]), float(pc[2])))
                else:
                    edges[(kb, ka)].append((float(pb[1]), float(pa[1]), surf, float(pc[0]), float(pc[2])))

        for v_rec in v_min_y.values():
            vcx = max(0, min(grid_n - 1, int(math.floor((v_rec[0] - tx0) / grid_cell))))
            vcz = max(0, min(grid_n - 1, int(math.floor((v_rec[2] - tz0) / grid_cell))))
            v_cells[vcz * grid_n + vcx].append(v_rec)

        def _probe_lowest_tri_y(px: float, pz: float, max_y_cap: float) -> tuple[float | None, int]:
            if not (tx0 <= px <= tx1 and tz0 <= pz <= tz1):
                return None, SURF_MEADOW_TURF
            cx = max(0, min(grid_n - 1, int(math.floor((px - tx0) / grid_cell))))
            cz = max(0, min(grid_n - 1, int(math.floor((pz - tz0) / grid_cell))))
            best_y: float | None = None
            best_s = SURF_MEADOW_TURF
            for nwi in cells[cz * grid_n + cx]:
                t3 = nw_tris[nwi]
                x0, z0 = float(t3[0, 0]), float(t3[0, 2])
                x1, z1 = float(t3[1, 0]), float(t3[1, 2])
                x2, z2 = float(t3[2, 0]), float(t3[2, 2])
                det = (z1 - z2) * (x0 - x2) + (x2 - x1) * (z0 - z2)
                if abs(det) < 1e-9:
                    continue
                w0 = ((z1 - z2) * (px - x2) + (x2 - x1) * (pz - z2)) / det
                w1 = ((z2 - z0) * (px - x2) + (x0 - x2) * (pz - z2)) / det
                w2 = 1.0 - w0 - w1
                if w0 < -1e-4 or w1 < -1e-4 or w2 < -1e-4:
                    continue
                y = w0 * float(t3[0, 1]) + w1 * float(t3[1, 1]) + w2 * float(t3[2, 1])
                if y <= max_y_cap + 0.05 and (best_y is None or y < best_y):
                    best_y = y
                    best_s = nw_surfs[nwi]
            return best_y, best_s

        for (ka, kb), lst in edges.items():
            ax, az = ka[0] * 0.001, ka[1] * 0.001
            bx, bz = kb[0] * 0.001, kb[1] * 0.001
            # Skip edges lying strictly on a 192m tile boundary (already seam-conformed across tiles)
            if (
                (abs(ax - tx0) < eps_seam and abs(bx - tx0) < eps_seam)
                or (abs(ax - tx1) < eps_seam and abs(bx - tx1) < eps_seam)
                or (abs(az - tz0) < eps_seam and abs(bz - tz0) < eps_seam)
                or (abs(az - tz1) < eps_seam and abs(bz - tz1) < eps_seam)
            ):
                continue

            ex, ez = bx - ax, bz - az
            L = math.hypot(ex, ez)
            if L < 1e-4:
                continue
            mx, mz = 0.5 * (ax + bx), 0.5 * (az + bz)

            if len(lst) == 1:
                # Pass B: Unmatched interior T-junction edge —
                #   (1) Find exact interior T-junction vertices lying within 3cm of segment A-B (0.001 < t < 0.999)
                #       to seal long-edge diamond/wedge holes whose endpoints match in height.
                #   (2) Also probe 3cm across n_out at endpoints for genuine >0.15m steps.
                e_hi = lst[0]
                nx, nz = -ez / L, ex / L
                if nx * (e_hi[3] - mx) + nz * (e_hi[4] - mz) > 0.0:
                    nx, nz = -nx, -nz
                if (
                    bridge_prep is not None
                    and e_hi[2] in bridge_deck_surfs
                    and bridge_prep.contains(Point(mx, mz))
                ):
                    continue

                L2 = L * L
                vix0 = max(0, min(grid_n - 1, int(math.floor((min(ax, bx) - 0.04 - tx0) / grid_cell))))
                vix1 = max(0, min(grid_n - 1, int(math.floor((max(ax, bx) + 0.04 - tx0) / grid_cell))))
                viz0 = max(0, min(grid_n - 1, int(math.floor((min(az, bz) - 0.04 - tz0) / grid_cell))))
                viz1 = max(0, min(grid_n - 1, int(math.floor((max(az, bz) + 0.04 - tz0) / grid_cell))))
                tj_raw: list[tuple[float, float, int]] = []
                for cz in range(viz0, viz1 + 1):
                    row = cz * grid_n
                    for cx in range(vix0, vix1 + 1):
                        for vx, vy, vz, vs in v_cells[row + cx]:
                            tp = ((vx - ax) * ex + (vz - az) * ez) / L2
                            if tp <= 0.001 or tp >= 0.999:
                                continue
                            px = ax + tp * ex
                            pz = az + tp * ez
                            if (vx - px) * (vx - px) + (vz - pz) * (vz - pz) > 0.0009:
                                continue
                            tj_raw.append((tp, vy, vs))

                if tj_raw:
                    tj_raw.sort(key=lambda r: r[0])
                    # Merge vertices within 0.002 along edge, keeping lowest Y
                    tj_pts: list[tuple[float, float, int]] = []
                    for tp, vy, vs in tj_raw:
                        if tj_pts and abs(tp - tj_pts[-1][0]) < 0.002:
                            if vy < tj_pts[-1][1]:
                                tj_pts[-1] = (tp, vy, vs)
                        else:
                            tj_pts.append((tp, vy, vs))
                    has_tj_gap = any((e_hi[0] + tp * (e_hi[1] - e_hi[0])) - vy > dy_thresh_b for tp, vy, _ in tj_pts)
                else:
                    tj_pts = []
                    has_tj_gap = False

                yl_a, sl_a = _probe_lowest_tri_y(ax + nx * 0.03, az + nz * 0.03, e_hi[0])
                yl_b, sl_b = _probe_lowest_tri_y(bx + nx * 0.03, bz + nz * 0.03, e_hi[1])

                if has_tj_gap:
                    # Endpoint fallback to exact edge height when no drop exists at endpoint
                    ea_lo = min(e_hi[0], yl_a) if (yl_a is not None and (e_hi[0] - yl_a) > 0.02) else e_hi[0]
                    eb_lo = min(e_hi[1], yl_b) if (yl_b is not None and (e_hi[1] - yl_b) > 0.02) else e_hi[1]
                    stations: list[tuple[float, float, int]] = [(0.0, ea_lo, sl_a)]
                    for tp, vy, vs in tj_pts:
                        yh_t = e_hi[0] + tp * (e_hi[1] - e_hi[0])
                        stations.append((tp, min(yh_t, vy), vs))
                    stations.append((1.0, eb_lo, sl_b))

                    emitted_tj = False
                    for si in range(len(stations) - 1):
                        t0, lo0, s0 = stations[si]
                        t1, lo1, s1 = stations[si + 1]
                        hi0 = e_hi[0] + t0 * (e_hi[1] - e_hi[0])
                        hi1 = e_hi[0] + t1 * (e_hi[1] - e_hi[0])
                        if max(hi0 - lo0, hi1 - lo1) <= dy_thresh_b:
                            continue
                        lo_surf = SURF_RIVER_SHINGLE if (s0 == SURF_RIVER_SHINGLE or s1 == SURF_RIVER_SHINGLE) else s0
                        em = _emit_skirt_segment(
                            tb, tx0, tx1, tz0, tz1,
                            ax + t0 * ex, az + t0 * ez,
                            ax + t1 * ex, az + t1 * ez,
                            hi0, hi1, lo0, lo1,
                            nx, nz, e_hi[2], lo_surf,
                            dy_thresh_b,
                        )
                        if em > 0:
                            n_tris += em
                            emitted_tj = True
                    if emitted_tj:
                        n_edges += 1
                    continue

                if yl_a is None or yl_b is None:
                    yl_m, sl_m = _probe_lowest_tri_y(mx + nx * 0.03, mz + nz * 0.03, max(e_hi[0], e_hi[1]))
                    if yl_m is None:
                        continue
                    if yl_a is None:
                        yl_a, sl_a = yl_m, sl_m
                    if yl_b is None:
                        yl_b, sl_b = yl_m, sl_m
                dy_a = e_hi[0] - yl_a
                dy_b = e_hi[1] - yl_b
                if max(dy_a, dy_b) <= 0.15 or (dy_a < -0.05 and dy_b < -0.05):
                    continue
                lo_surf = SURF_RIVER_SHINGLE if (sl_a == SURF_RIVER_SHINGLE or sl_b == SURF_RIVER_SHINGLE) else sl_a
                em = _emit_skirt_segment(
                    tb, tx0, tx1, tz0, tz1,
                    ax, az, bx, bz,
                    e_hi[0], e_hi[1], min(e_hi[0], yl_a), min(e_hi[1], yl_b),
                    nx, nz, e_hi[2], lo_surf,
                    dy_thresh_b,
                )
                if em > 0:
                    n_tris += em
                    n_edges += 1
                continue

            # Pass A: Shared interior edge (len >= 2)
            ys_a = [e[0] for e in lst]
            ys_b = [e[1] for e in lst]
            max_dy = max(max(ys_a) - min(ys_a), max(ys_b) - min(ys_b))
            if max_dy <= dy_thresh_a:
                continue

            hi = max(lst, key=lambda e: 0.5 * (e[0] + e[1]))
            lo = min(lst, key=lambda e: 0.5 * (e[0] + e[1]))
            s_hi = ex * (hi[4] - az) - ez * (hi[3] - ax)
            s_lo = ex * (lo[4] - az) - ez * (lo[3] - ax)
            if s_hi * s_lo >= 0.0:
                continue

            if (
                bridge_prep is not None
                and max_dy >= 1.0
                and hi[2] in bridge_deck_surfs
                and bridge_prep.contains(Point(mx, mz))
            ):
                continue

            # Split crossing edges so every emitted sub-segment has consistent hi >= lo
            sub_segs: list[tuple[float, float, float, float, float, float, float, float, tuple, tuple]] = []
            d0 = hi[0] - lo[0]
            d1 = hi[1] - lo[1]
            if d0 >= -1e-4 and d1 >= -1e-4:
                sub_segs.append((ax, az, bx, bz, max(hi[0], lo[0]), max(hi[1], lo[1]), min(hi[0], lo[0]), min(hi[1], lo[1]), hi, lo))
            elif d0 <= 1e-4 and d1 <= 1e-4:
                sub_segs.append((ax, az, bx, bz, max(hi[0], lo[0]), max(hi[1], lo[1]), min(hi[0], lo[0]), min(hi[1], lo[1]), lo, hi))
            else:
                t = d0 / (d0 - d1)
                cx = ax + t * ex
                cz = az + t * ez
                cy = hi[0] + t * (hi[1] - hi[0])
                if d0 > 0.0:
                    sub_segs.append((ax, az, cx, cz, hi[0], cy, lo[0], cy, hi, lo))
                    sub_segs.append((cx, cz, bx, bz, cy, lo[1], cy, hi[1], lo, hi))
                else:
                    sub_segs.append((ax, az, cx, cz, lo[0], cy, hi[0], cy, lo, hi))
                    sub_segs.append((cx, cz, bx, bz, cy, hi[1], cy, lo[1], hi, lo))

            emitted_any = False
            for x0, z0, x1, z1, yh0, yh1, yl0, yl1, e_hi, e_lo in sub_segs:
                seg_ex, seg_ez = x1 - x0, z1 - z0
                seg_l = math.hypot(seg_ex, seg_ez)
                if seg_l < 1e-4:
                    continue
                nx, nz = -seg_ez / seg_l, seg_ex / seg_l
                smx, smz = 0.5 * (x0 + x1), 0.5 * (z0 + z1)
                if nx * (e_hi[3] - smx) + nz * (e_hi[4] - smz) > 0.0:
                    nx, nz = -nx, -nz
                em = _emit_skirt_segment(
                    tb, tx0, tx1, tz0, tz1,
                    x0, z0, x1, z1, yh0, yh1, yl0, yl1,
                    nx, nz, e_hi[2], e_lo[2],
                    dy_thresh_a,
                )
                if em > 0:
                    n_tris += em
                    emitted_any = True

            if emitted_any:
                n_edges += 1

    return n_edges, n_tris


def _pack_tile_rsgd_v1(
    tb: TileGroundCollector,
    outer_oracle: OuterRimOracle,
    cliff_tuck: HeroCliffTuckOracle | None,
) -> tuple[bytes, int, int, int, int, dict[int, int]]:
    """
    Pack TileGroundCollector into RSGD v1 uncompressed tile payload:
      - renderVerts (26 B, <fffbbffBBBB)
      - renderIndices (u32 outward-CCW)
      - colVerts (12 B, <fff)
      - colIndices (u32 outward-CCW)
    """
    surf_tri_counts: dict[int, int] = defaultdict(int)
    if not tb.r_tris:
        return b"", 0, 0, 0, 0, surf_tri_counts

    r_tris = np.stack(tb.r_tris, axis=0).astype(np.float64)
    r_uv = np.stack(tb.r_uv, axis=0).astype(np.float64)
    r_surf = np.asarray(tb.r_surf, dtype=np.uint8)
    r_feat = np.asarray(tb.r_feat, dtype=np.uint8)
    r_ao = np.stack(tb.r_ao, axis=0).astype(np.uint8)
    r_hw = np.asarray(tb.r_hw_dm, dtype=np.uint8)

    # Rim lock on render vertices
    flat_r = r_tris.reshape(-1, 3)
    flat_r[:, 1] = outer_oracle.blend_rim_vec(flat_r[:, 0], flat_r[:, 2], flat_r[:, 1])

    # Clamp all TIN render vertices inside cliff mask to min(y, rclf_min_y - 0.35)
    if cliff_tuck is not None:
        flat_r[:, 1] = cliff_tuck.clamp_positions_vec(flat_r, tuck_m=0.35)

    r_tris = flat_r.reshape(-1, 3, 3)

    # Compute face normals and filter degenerates
    cross = np.cross(r_tris[:, 1] - r_tris[:, 0], r_tris[:, 2] - r_tris[:, 0])
    nlen = np.linalg.norm(cross, axis=1)
    keep = nlen > 1e-8
    if not np.all(keep):
        r_tris = r_tris[keep]
        r_uv = r_uv[keep]
        r_surf = r_surf[keep]
        r_feat = r_feat[keep]
        r_ao = r_ao[keep]
        r_hw = r_hw[keep]
        cross = cross[keep]
        nlen = nlen[keep]

    # Local float32 coordinates snapped to exact IEEE-754 power-of-2 grid (1/1024m = 0.98mm, max err 0.49mm)
    # for better zlib deflate density while preserving seam conformity and <2mm rim tolerance.
    lx = (np.round((r_tris[:, :, 0] - tb.origin_x) * 1024.0) / 1024.0).astype(np.float32)
    ly = (np.round(r_tris[:, :, 1] * 1024.0) / 1024.0).astype(np.float32)
    lz = (np.round((r_tris[:, :, 2] - tb.origin_z) * 1024.0) / 1024.0).astype(np.float32)
    ox32, oz32 = np.float32(tb.origin_x), np.float32(tb.origin_z)
    w_pts = np.stack([ox32 + lx, ly, oz32 + lz], axis=-1)
    f_cross = np.cross(w_pts[:, 1] - w_pts[:, 0], w_pts[:, 2] - w_pts[:, 0]).astype(np.float64)
    f_nlen = np.linalg.norm(f_cross, axis=1)
    f_ny = f_cross[:, 1] / np.maximum(1e-12, f_nlen)
    is_wall_or_skirt = ((r_feat & bsp.FEAT_OUTER_SKIRT) != 0) | np.isin(r_surf, [SURF_GRANITE_CURB, SURF_CANAL_WALL])
    is_horiz_deck = np.isin(r_surf, list(HORIZ_DECK_SURFS))
    f_keep = (f_nlen > 1e-6) & np.where(r_surf == SURF_CANAL_WALL, f_ny > 0.0, is_wall_or_skirt | np.where(is_horiz_deck, f_ny > 0.015, f_ny > 0.0))
    if not np.all(f_keep):
        r_tris = r_tris[f_keep]
        r_uv = r_uv[f_keep]
        r_surf = r_surf[f_keep]
        r_feat = r_feat[f_keep]
        r_ao = r_ao[f_keep]
        r_hw = r_hw[f_keep]
        cross = cross[f_keep]
        nlen = nlen[f_keep]
        lx, ly, lz = lx[f_keep], ly[f_keep], lz[f_keep]

    for s_val in r_surf:
        surf_tri_counts[int(s_val)] += 1

    # Smooth vertex normals for continuous natural ground surfaces, crisp face normals for urban decks/walls
    face_norms = cross / np.maximum(1e-9, nlen[:, None])
    v_norms = np.repeat(face_norms[:, None, :], 3, axis=1)

    smooth_mask = np.isin(r_surf, list(SMOOTH_GROUND_SURFS))
    if np.any(smooth_mask):
        sm_tris = r_tris[smooth_mask]
        sm_cr = cross[smooth_mask]  # magnitude = 2 * area
        qxyz = np.round(sm_tris.reshape(-1, 3) * 1000.0).astype(np.int64)
        _, sm_inv = np.unique(qxyz.view(np.dtype((np.void, 24))), return_inverse=True)
        sm_inv = sm_inv.reshape(-1)
        acc = np.zeros((int(sm_inv.max()) + 1, 3), dtype=np.float64)
        rep_cr = np.repeat(sm_cr, 3, axis=0)
        np.add.at(acc, sm_inv, rep_cr)
        acc_len = np.maximum(1e-9, np.linalg.norm(acc, axis=1, keepdims=True))
        acc_unit = acc / acc_len
        v_norms[smooth_mask] = acc_unit[sm_inv].reshape(-1, 3, 3)

    qnorm = cga_builder.encode_oct_normal(v_norms.reshape(-1, 3))

    vert_dtype = np.dtype([
        ("lx", "<f4"), ("ly", "<f4"), ("lz", "<f4"),
        ("nx", "i1"), ("ny", "i1"),
        ("u", "<f4"), ("v", "<f4"),
        ("c0", "u1"), ("c1", "u1"), ("c2", "u1"), ("c3", "u1"),
    ])
    assert vert_dtype.itemsize == RSGD_RENDER_VERTEX_BYTES

    t_cnt = len(r_tris)
    recs = np.empty(t_cnt * 3, dtype=vert_dtype)
    recs["lx"] = lx.reshape(-1)
    recs["ly"] = ly.reshape(-1)
    recs["lz"] = lz.reshape(-1)
    recs["nx"] = qnorm[:, 0]
    recs["ny"] = qnorm[:, 1]
    recs["u"] = (np.round(r_uv[:, :, 0].reshape(-1) * 64.0) / 64.0).astype(np.float32)
    recs["v"] = (np.round(r_uv[:, :, 1].reshape(-1) * 64.0) / 64.0).astype(np.float32)
    recs["c0"] = np.repeat(r_surf, 3)
    recs["c1"] = np.repeat(r_feat, 3)
    recs["c2"] = r_ao.reshape(-1)
    recs["c3"] = np.repeat(r_hw, 3)

    raw_view = recs.view(np.dtype((np.void, RSGD_RENDER_VERTEX_BYTES)))
    _, first_idx, inv = np.unique(raw_view, return_index=True, return_inverse=True)
    order = np.argsort(first_idx)
    remap = np.empty_like(order)
    remap[order] = np.arange(len(order))
    unique_recs = recs[first_idx[order]]
    # Snap any CanalWall/GraniteCurb vertex that landed 1 quantization tick (1/1024m) off a matching
    # non-wall vertex at the same quantized Y back onto the exact non-wall XZ tick.
    is_wall_u = (unique_recs["c0"] == SURF_CANAL_WALL) | (unique_recs["c0"] == SURF_GRANITE_CURB)
    if np.any(is_wall_u) and np.any(~is_wall_u):
        nw_keys: dict[tuple[int, int, int], tuple[np.float32, np.float32]] = {}
        for vi in np.where(~is_wall_u)[0]:
            nw_keys[(
                int(round(float(unique_recs["lx"][vi]) * 1024.0)),
                int(round(float(unique_recs["ly"][vi]) * 1024.0)),
                int(round(float(unique_recs["lz"][vi]) * 1024.0)),
            )] = (unique_recs["lx"][vi], unique_recs["lz"][vi])
        for vi in np.where(is_wall_u)[0]:
            kx = int(round(float(unique_recs["lx"][vi]) * 1024.0))
            ky = int(round(float(unique_recs["ly"][vi]) * 1024.0))
            kz = int(round(float(unique_recs["lz"][vi]) * 1024.0))
            if (kx, ky, kz) in nw_keys:
                continue
            for dx in (-1, 0, 1):
                for dz in (-1, 0, 1):
                    if dx == 0 and dz == 0:
                        continue
                    hit = nw_keys.get((kx + dx, ky, kz + dz))
                    if hit is not None:
                        unique_recs["lx"][vi], unique_recs["lz"][vi] = hit
                        break
                else:
                    continue
                break
    r_indices = remap[inv].astype("<u4")
    rv_cnt, ri_cnt = len(unique_recs), len(r_indices)

    # Collision mesh (12 B/vert float32 + uint32 outward-CCW indices)
    cv_cnt = ci_cnt = 0
    c_bytes = b""
    if tb.c_tris:
        c_tris = np.stack(tb.c_tris, axis=0).astype(np.float64)
        c_is_wall = np.asarray(tb.c_is_wall if len(tb.c_is_wall) == len(tb.c_tris) else [False] * len(tb.c_tris), dtype=bool)
        flat_c = c_tris.reshape(-1, 3)
        flat_c[:, 1] = outer_oracle.blend_rim_vec(flat_c[:, 0], flat_c[:, 2], flat_c[:, 1])
        if cliff_tuck is not None:
            flat_c[:, 1] = cliff_tuck.clamp_positions_vec(flat_c, tuck_m=0.35)
        c_tris = flat_c.reshape(-1, 3, 3)

        clx = (np.round((c_tris[:, :, 0] - tb.origin_x) * 1024.0) / 1024.0).astype(np.float32)
        cly = (np.round(c_tris[:, :, 1] * 1024.0) / 1024.0).astype(np.float32)
        clz = (np.round((c_tris[:, :, 2] - tb.origin_z) * 1024.0) / 1024.0).astype(np.float32)
        c_pos_f32 = np.stack([clx, cly, clz], axis=-1)

        cw_pts = np.stack([ox32 + clx, cly, oz32 + clz], axis=-1)
        ccross = np.cross(cw_pts[:, 1] - cw_pts[:, 0], cw_pts[:, 2] - cw_pts[:, 0]).astype(np.float64)
        cnlen = np.linalg.norm(ccross, axis=1)
        cvalid = (cnlen > 1e-6) & (ccross[:, 1] > 1e-6) & (c_is_wall | ((ccross[:, 1] / np.maximum(1e-6, cnlen)) > 0.015))
        c_pos_f32 = c_pos_f32[cvalid]
        if len(c_pos_f32) > 0:
            c_dtype = np.dtype([("lx", "<f4"), ("ly", "<f4"), ("lz", "<f4")])
            assert c_dtype.itemsize == RSGD_COL_VERTEX_BYTES
            crecs = np.empty(len(c_pos_f32) * 3, dtype=c_dtype)
            flat_cf = c_pos_f32.reshape(-1, 3)
            crecs["lx"], crecs["ly"], crecs["lz"] = flat_cf[:, 0], flat_cf[:, 1], flat_cf[:, 2]
            c_view = crecs.view(np.dtype((np.void, RSGD_COL_VERTEX_BYTES)))
            _, c_first, c_inv = np.unique(c_view, return_index=True, return_inverse=True)
            c_order = np.argsort(c_first)
            c_remap = np.empty_like(c_order)
            c_remap[c_order] = np.arange(len(c_order))
            unique_crecs = crecs[c_first[c_order]]
            c_indices = c_remap[c_inv].astype("<u4")
            cv_cnt, ci_cnt = len(unique_crecs), len(c_indices)
            c_bytes = unique_crecs.tobytes() + c_indices.tobytes()

    payload = unique_recs.tobytes() + r_indices.tobytes() + c_bytes
    return payload, rv_cnt, ri_cnt, cv_cnt, ci_cnt, surf_tri_counts


def write_rsgd_v1(
    rsgd_path: Path,
    tiles: dict[tuple[int, int], TileGroundCollector],
    outer_oracle: OuterRimOracle,
    cliff_tuck: HeroCliffTuckOracle | None,
) -> dict:
    dir_entries: list[tuple[int, int, int, int, int, int, int]] = []
    payload_blobs = bytearray()
    base_offset = RSGD_HEADER_BYTES + TILE_GRID * TILE_GRID * RSGD_DIR_ENTRY_BYTES
    populated_tiles = total_rv = total_ri = total_ct = 0
    max_rv = 0
    surf_totals: dict[int, int] = defaultdict(int)

    for tz in range(TILE_GRID):
        for tx in range(TILE_GRID):
            tb = tiles[(tx, tz)]
            uncomp, rv, ri, cv, ci, st_counts = _pack_tile_rsgd_v1(tb, outer_oracle, cliff_tuck)
            for k, v in st_counts.items():
                surf_totals[k] += v
            if rv == 0 or ri == 0:
                dir_entries.append((0, 0, 0, 0, 0, 0, 0))
                continue
            max_rv = max(max_rv, rv)
            comp = zlib.compress(uncomp, level=9)
            offset = base_offset + len(payload_blobs)
            payload_blobs.extend(comp)
            dir_entries.append((offset, len(comp), len(uncomp), rv, ri, cv, ci))
            populated_tiles += 1
            total_rv += rv
            total_ri += ri
            total_ct += ci // 3

    hdr = struct.pack(
        "<4sIIIIIII8s",
        RSGD_MAGIC, RSGD_VERSION, TILE_GRID, 0,
        populated_tiles, total_rv, total_ri, total_ct, b"\x00" * 8,
    )
    dir_bytes = b"".join(struct.pack("<7I", *e) for e in dir_entries)
    rsgd_path.write_bytes(hdr + dir_bytes + bytes(payload_blobs))
    size_bytes = rsgd_path.stat().st_size
    print(
        f"[RSGD] {rsgd_path.name}: {size_bytes / 1048576:.2f} MiB | "
        f"tiles={populated_tiles}/256 | verts={total_rv:,} (max/tile={max_rv:,}) | "
        f"tris={total_ri // 3:,} | colTris={total_ct:,}",
        flush=True,
    )
    return {
        "size_bytes": size_bytes,
        "populated_tiles": populated_tiles,
        "total_rv": total_rv,
        "total_ri": total_ri,
        "total_ct": total_ct,
        "max_rv": max_rv,
        "surf_totals": dict(surf_totals),
    }


def verify_rsgd_python(
    rsgd_path: Path,
    outer_oracle: OuterRimOracle,
    cliff_tuck: HeroCliffTuckOracle | None = None,
) -> None:
    raw = rsgd_path.read_bytes()
    assert len(raw) <= RSGD_MAX_BYTES, f"ground_sion.rsgd size {len(raw)} exceeds 110 MiB limit"
    magic, ver, grid, flags, pop, tot_rv, tot_ri, tot_ct, res = struct.unpack_from("<4sIIIIIII8s", raw, 0)
    assert magic == RSGD_MAGIC and ver == RSGD_VERSION and grid == TILE_GRID and flags == 0
    assert res == b"\x00" * 8
    assert pop == 256, f"Expected 256/256 populated tiles, got {pop}"

    # Verify packed binary render & collision triangles (exact post-float32 values on disk)
    vdtype = np.dtype([
        ("lx", "<f4"), ("ly", "<f4"), ("lz", "<f4"), ("nx", "i1"), ("ny", "i1"),
        ("u", "<f4"), ("v", "<f4"), ("c0", "u1"), ("c1", "u1"), ("c2", "u1"), ("c3", "u1"),
    ])
    bad_horiz = 0
    bad_ground = 0
    bad_col = 0
    bad_canal = 0
    max_rim_err = 0.0
    tile_r_cache: dict[tuple[int, int], tuple[np.ndarray, np.ndarray]] = {}
    dir_off = RSGD_HEADER_BYTES
    for tz in range(TILE_GRID):
        for tx in range(TILE_GRID):
            po, cl, ul, rv, ri, cv, ci = struct.unpack_from("<7I", raw, dir_off)
            dir_off += RSGD_DIR_ENTRY_BYTES
            assert cl > 0 and rv > 0 and ri > 0 and ci > 0, f"Empty tile ({tx},{tz})"
            tile_bytes = zlib.decompress(raw[po:po + cl])
            assert len(tile_bytes) == ul
            ox32 = np.float32(-HALF_EXTENT_M + tx * TILE_SIZE_M)
            oz32 = np.float32(-HALF_EXTENT_M + tz * TILE_SIZE_M)
            arr = np.frombuffer(tile_bytes[:rv * RSGD_RENDER_VERTEX_BYTES], dtype=vdtype)
            idx = np.frombuffer(tile_bytes[rv * RSGD_RENDER_VERTEX_BYTES:rv * RSGD_RENDER_VERTEX_BYTES + ri * 4], dtype="<u4").reshape(-1, 3)
            xyz = np.column_stack([ox32 + arr["lx"], arr["ly"], oz32 + arr["lz"]])
            tile_r_cache[(tx, tz)] = (xyz, idx)
            v0, v1, v2 = xyz[idx[:, 0]], xyz[idx[:, 1]], xyz[idx[:, 2]]
            cr = np.cross(v1 - v0, v2 - v0).astype(np.float64)
            ln = np.linalg.norm(cr, axis=1)
            ny = np.where(ln > 1e-6, cr[:, 1] / np.maximum(ln, 1e-6), 1.0)
            sf = arr["c0"][idx[:, 0]]
            ft = arr["c1"][idx[:, 0]]
            m = (ln > 1e-6) & (sf != SURF_GRANITE_CURB) & (sf != SURF_CANAL_WALL) & ((ft & bsp.FEAT_OUTER_SKIRT) == 0)
            bad_horiz += int(np.sum(m & np.isin(sf, list(HORIZ_DECK_SURFS)) & (ny <= 0.015)))
            bad_ground += int(np.sum(m & (~np.isin(sf, list(HORIZ_DECK_SURFS))) & (ny <= 0.0)))
            bad_canal += int(np.sum((ln > 1e-6) & (sf == SURF_CANAL_WALL) & (ny <= 0.0)))
            if tx in (0, TILE_GRID - 1) or tz in (0, TILE_GRID - 1):
                for v in xyz:
                    if abs(abs(float(v[0])) - HALF_EXTENT_M) < 1e-3 or abs(abs(float(v[2])) - HALF_EXTENT_M) < 1e-3:
                        max_rim_err = max(max_rim_err, abs(float(v[1]) - outer_oracle.sample_scalar(float(v[0]), float(v[2]))))
            coff = rv * RSGD_RENDER_VERTEX_BYTES + ri * 4
            cloc = np.frombuffer(tile_bytes[coff:coff + cv * RSGD_COL_VERTEX_BYTES], dtype="<f4").reshape(-1, 3)
            cxyz = np.column_stack([ox32 + cloc[:, 0], cloc[:, 1], oz32 + cloc[:, 2]])
            cidx = np.frombuffer(tile_bytes[coff + cv * RSGD_COL_VERTEX_BYTES:coff + cv * RSGD_COL_VERTEX_BYTES + ci * 4], dtype="<u4").reshape(-1, 3)
            ccr = np.cross(cxyz[cidx[:, 1]] - cxyz[cidx[:, 0]], cxyz[cidx[:, 2]] - cxyz[cidx[:, 0]]).astype(np.float64)
            cln = np.linalg.norm(ccr, axis=1)
            bad_col += int(np.sum((cln > 1e-6) & (ccr[:, 1] / np.maximum(cln, 1e-6) <= 0.0)))

    bad_rclf = 0
    if cliff_tuck is not None:
        xs = np.arange(3.0, 780.0, 6.0)
        zs = np.arange(-747.0, -100.0, 6.0)
        for pz in zs:
            fz_i = int(np.clip(round((pz - cliff_tuck.bz0) / cliff_tuck.bh * (cliff_tuck.h - 1)), 0, cliff_tuck.h - 1))
            tz = max(0, min(TILE_GRID - 1, int(math.floor((pz + HALF_EXTENT_M) / TILE_SIZE_M))))
            for px in xs:
                fx_i = int(np.clip(round((px - cliff_tuck.bx0) / cliff_tuck.bw * (cliff_tuck.w - 1)), 0, cliff_tuck.w - 1))
                if cliff_tuck.mask_u8[fz_i, fx_i] < 200:
                    continue
                ry = cliff_tuck.query_rclf_min_y_scalar(float(px), float(pz))
                if ry is None:
                    continue
                tx = max(0, min(TILE_GRID - 1, int(math.floor((px + HALF_EXTENT_M) / TILE_SIZE_M))))
                xyz, idx = tile_r_cache[(tx, tz)]
                v0, v1, v2 = xyz[idx[:, 0]], xyz[idx[:, 1]], xyz[idx[:, 2]]
                d0 = (px - v1[:, 0]) * (v0[:, 2] - v1[:, 2]) - (v0[:, 0] - v1[:, 0]) * (pz - v1[:, 2])
                d1 = (px - v2[:, 0]) * (v1[:, 2] - v2[:, 2]) - (v1[:, 0] - v2[:, 0]) * (pz - v2[:, 2])
                d2 = (px - v0[:, 0]) * (v2[:, 2] - v0[:, 2]) - (v2[:, 0] - v0[:, 0]) * (pz - v0[:, 2])
                hit = ~(((d0 < -1e-5) | (d1 < -1e-5) | (d2 < -1e-5)) & ((d0 > 1e-5) | (d1 > 1e-5) | (d2 > 1e-5)))
                for ti in np.where(hit)[0]:
                    p0, p1, p2 = v0[ti], v1[ti], v2[ti]
                    det = (p1[2] - p2[2]) * (p0[0] - p2[0]) + (p2[0] - p1[0]) * (p0[2] - p2[2])
                    if abs(float(det)) < 1e-9:
                        continue
                    w0 = ((p1[2] - p2[2]) * (px - p2[0]) + (p2[0] - p1[0]) * (pz - p2[2])) / det
                    w1 = ((p2[2] - p0[2]) * (px - p2[0]) + (p0[0] - p2[0]) * (pz - p2[2])) / det
                    w2 = 1.0 - w0 - w1
                    ty = float(w0 * p0[1] + w1 * p1[1] + w2 * p2[1])
                    if ty > ry + 0.05:
                        bad_rclf += 1
                        break

    assert bad_horiz == 0, f"Found {bad_horiz} inverted/steep horizontal deck triangles"
    assert bad_ground == 0, f"Found {bad_ground} inverted ground triangles"
    assert bad_canal == 0, f"Found {bad_canal} inverted CanalWall triangles"
    assert bad_col == 0, f"Found {bad_col} inverted collision triangles"
    assert bad_rclf == 0, f"Found {bad_rclf} cmask>=200 points with TIN > RCLF + 0.05m"
    assert max_rim_err <= 2e-3, f"Rim mismatch {max_rim_err:.6f}m > 2e-3m"
    print(
        f"[Verify] PASS: tiles=256/256 | bad_horiz=0 | bad_ground=0 | bad_canal=0 | "
        f"bad_col=0 | bad_rclf=0 | rim_err={max_rim_err:.6f}m",
        flush=True,
    )


def main() -> None:
    parser = argparse.ArgumentParser(description="Bake unified +/-1536m 16x16 Sion ground TIN (RSGD v1).")
    parser.add_argument("--repo-root", default=str(Path(__file__).resolve().parents[3]))
    parser.add_argument("--cache-dir", default=os.path.join(os.environ.get("TEMP", "/tmp"), "sion-cache"))
    parser.add_argument("--indexed-dir", default=None)
    parser.add_argument("--verify", action="store_true", help="Strictly read-only verification of existing ground_sion.rsgd")
    args = parser.parse_args()

    t_start = time.perf_counter()
    repo_root = Path(args.repo_root).resolve()
    sion_dir = repo_root / "assets" / "maps" / "sion"
    cache_dir = Path(args.cache_dir)
    indexed_dir = Path(args.indexed_dir) if args.indexed_dir else (cache_dir / "swisssurface3d" / "indexed_pts_v1")

    meta = json.loads((sion_dir / "metadata.json").read_text(encoding="utf-8"))
    cE, cN, base_elev = float(meta["centerE"]), float(meta["centerN"]), float(meta["baseElevationM"])
    bbox = (cE - HALF_EXTENT_M, cN - HALF_EXTENT_M, cE + HALF_EXTENT_M, cN + HALF_EXTENT_M)
    arena_box = shp_box(-HALF_EXTENT_M, -HALF_EXTENT_M, HALF_EXTENT_M, HALF_EXTENT_M)

    hm_outer = bake_sion.load_heightmap_u16z(sion_dir / meta.get("outerHeightmapFile", "heightmap_outer.u16z"))
    outer_oracle = OuterRimOracle(hm_outer, float(meta["outerSizeMeters"]), int(meta["outerGridRes"]))

    cliff_tuck: HeroCliffTuckOracle | None = None
    rclf_path = sion_dir / "valere_tourbillon_cliffs.rclf"
    cmask_path = sion_dir / "valere_tourbillon_cliff_mask.png"
    if rclf_path.exists() and cmask_path.exists():
        cmask_u8 = imagecodecs.png_decode(cmask_path.read_bytes())
        if cmask_u8.ndim == 3:
            cmask_u8 = cmask_u8[..., 0]
        cliff_tuck = HeroCliffTuckOracle(cmask_u8, rclf_path)

    rsgd_path = sion_dir / "ground_sion.rsgd"
    if args.verify:
        verify_rsgd_python(rsgd_path, outer_oracle, cliff_tuck)
        print(f"[Verify] Done (read-only) in {time.perf_counter() - t_start:.2f}s", flush=True)
        return

    h_c2_cache = cache_dir / "swisssurface3d" / "h_c2_05m_cache.npz"
    lidar = bsp.LidarGroundField.build_from_indexed(indexed_dir, fallback_hm=None, cache_path=h_c2_cache)
    hc2_grid = lidar.smooth.copy()

    tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
    if not tlm_gdb.exists():
        raise FileNotFoundError(f"Missing swissTLM3D GDB at {tlm_gdb}")

    print("[TIN] Loading swissTLM3D urban & parcel layers...", flush=True)
    urban_in = _load_urban_inputs(tlm_gdb, bbox, arena_box, cE, cN, base_elev, lidar)

    # Parcel layers (strictly vector)
    forest_polys = _load_tlm_polys(tlm_gdb, "TLM_BODENBEDECKUNG", bbox, cE, cN, arena_box, {6, 12, 14})
    rock_polys = _load_tlm_polys(tlm_gdb, "TLM_BODENBEDECKUNG", bbox, cE, cN, arena_box, {1, 2})
    vineyard_polys = _load_tlm_polys(tlm_gdb, "TLM_NUTZUNGSAREAL", bbox, cE, cN, arena_box, {17})
    settle_polys = (
        _load_tlm_polys(tlm_gdb, "TLM_SIEDLUNGSNAME", bbox, cE, cN, arena_box, None)
        + _load_tlm_polys(tlm_gdb, "TLM_NUTZUNGSAREAL", bbox, cE, cN, arena_box, {0, 4, 5, 9, 10, 14, 19, 21, 23, 25})
    )

    water_u = _union_strided(urban_in["river_polys"])
    bb_water_u = _union_strided(urban_in["bb_water_polys"])
    stream_all_u = _union_strided(urban_in["stream_polys"])
    stream_only_u = stream_all_u.difference(bb_water_u).buffer(0) if not stream_all_u.is_empty else Polygon()
    forest_u = _union_strided(forest_polys)
    rock_u = _union_strided(rock_polys)
    vineyard_u = _union_strided(vineyard_polys)
    settle_u = _union_strided(settle_polys)
    water_mask_2048 = bsp._rasterize_polys_mask(bsp._iter_polys(water_u), res=2048) if not water_u.is_empty else None

    # Part 1: Build urban decks via bake_sion_streets_planar with 0.0 tile seam overlap
    print("[TIN] Running build_planar_streets (raw float64 decks, 0mm seam overlap)...", flush=True)
    orig_overlap = bsp.TILE_SEAM_OVERLAP_M
    try:
        bsp.TILE_SEAM_OVERLAP_M = 0.0
        res = bsp.build_planar_streets(
            lidar_field=lidar,
            urban_edges=urban_in["urban_edges"],
            alley_lines=urban_in["alley_lines"],
            stair_lines=urban_in["stair_lines"],
            civic_plaza_polys=urban_in["civic_plaza_polys"],
            bldg_fps=urban_in["bldg_fps"],
            water_excl_polys=urban_in["water_excl_polys"],
            bus_stops=urban_in["bus_stops"],
            rail_lines=urban_in["rail_lines"],
            stade_pitch=urban_in["stade_pitch"],
            water_mask_2048=water_mask_2048,
            emit_collision=True,
            hm_05m=hc2_grid,
        )
    finally:
        bsp.TILE_SEAM_OVERLAP_M = orig_overlap

    tiles: dict[tuple[int, int], TileGroundCollector] = {
        (tx, tz): TileGroundCollector(tx, tz) for tz in range(TILE_GRID) for tx in range(TILE_GRID)
    }
    copied_r, copied_c = _copy_planar_street_decks(tiles, res["tiles"])
    print(f"[TIN] Copied urban decks: r_tris={copied_r:,}, c_tris={copied_c:,}", flush=True)

    paved_u = res["paved_union"].buffer(0) if not res["paved_union"].is_empty else Polygon()
    bldg_u = res["bldg_union"].buffer(0) if not res["bldg_union"].is_empty else Polygon()
    bridge_parts = [g for g in (res["poly_road_bridge"], res["poly_rail_bridge"]) if not g.is_empty]
    bridge_u = unary_union(bridge_parts).buffer(0) if bridge_parts else Polygon()

    rail_parts = [g for g in (res["poly_rail_ballast"], res["poly_rail_timber"]) if not g.is_empty]
    rail_ground_u = unary_union(rail_parts).buffer(0) if rail_parts else Polygon()
    rail_embank_u = Polygon()
    if not rail_ground_u.is_empty:
        rail_embank_u = rail_ground_u.buffer(RAIL_EMBANK_W_M, join_style=1, quad_segs=3).difference(rail_ground_u)
        if not paved_u.is_empty:
            rail_embank_u = rail_embank_u.difference(paved_u)
        if not water_u.is_empty:
            rail_embank_u = rail_embank_u.difference(water_u)
        rail_embank_u = rail_embank_u.buffer(0)

    deck_kdtree, deck_ys = _build_deck_boundary_y_oracle(res["tiles"], bridge_u=bridge_u)
    base_urban_oracle = ConstructedUrbanSurfaceOracle(hc2_grid, deck_kdtree, deck_ys)
    gare_corridor_poly, gare_bus_apron_poly = _build_gare_forecourt_polys()
    urban_oracle = GareForecourtGradeOracle(res["tiles"], base_urban_oracle, gare_corridor_poly)

    gare_forecourt_u = gare_corridor_poly
    if not paved_u.is_empty:
        gare_forecourt_u = gare_forecourt_u.difference(paved_u)
    if not rail_embank_u.is_empty:
        gare_forecourt_u = gare_forecourt_u.difference(rail_embank_u)
    if not water_u.is_empty:
        gare_forecourt_u = gare_forecourt_u.difference(water_u)
    # Note: intentionally do NOT subtract bldg_u here — swissTLM3D includes the underground
    # Gare de Sion parking garage footprint inside this corridor (0 standing buildings).
    gare_forecourt_u = gare_forecourt_u.buffer(0)
    gare_bus_apron_u = gare_forecourt_u.intersection(gare_bus_apron_poly).buffer(0)
    gare_plaza_u = gare_forecourt_u.difference(gare_bus_apron_u).buffer(0)
    print(
        f"[TIN] Gare forecourt constructed zone: bus_apron={gare_bus_apron_u.area:.1f} m^2, "
        f"plaza={gare_plaza_u.area:.1f} m^2 "
        f"(north_pts={0 if urban_oracle.north_ys is None else len(urban_oracle.north_ys)}, "
        f"south_pts={0 if urban_oracle.south_ys is None else len(urban_oracle.south_ys)})",
        flush=True,
    )

    # Part 2a: Vector retaining walls & canal walls (|dy| >= 0.45m)
    print("[TIN] Extruding vector CanalWall & GraniteCurb retaining walls...", flush=True)
    n_canal, n_retain, canal_segs, retain_segs = _emit_vector_walls(
        tiles, lidar, outer_oracle, water_u, paved_u, bldg_u, bridge_u, deck_kdtree, deck_ys,
        urban_oracle=urban_oracle, settle_u=settle_u,
    )
    print(f"[TIN] Extruded walls: CanalWall={n_canal:,} tris, RetainingCurb={n_retain:,} tris", flush=True)

    # Spatial index for canal walls & retaining walls so adjacent parcels snap cleanly to wall top/toe
    canal_mid_tree = None
    if canal_segs:
        canal_mid_tree = STRtree([Point(0.5 * (a[0] + b[0]), 0.5 * (a[1] + b[1])) for a, b, _, _ in canal_segs])
    retain_mid_tree = None
    if retain_segs:
        retain_mid_tree = STRtree([Point(0.5 * (a[0] + b[0]), 0.5 * (a[1] + b[1])) for a, b, _, _ in retain_segs])

    water_prep = prep(water_u) if not water_u.is_empty else None

    def _ground_y_for_parcel(x: float, z: float, surf_id: int) -> float:
        # Constructed urban SetbackGravel and Gare de Sion Bus Forecourt use smooth constructed elevation
        # anchored to road/sidewalk/rail decks (NEVER raw LiDAR underground-garage pits).
        if surf_id in (SURF_SETBACK_GRAVEL, SURF_ASPHALT, SURF_SIDEWALK_GRANITE):
            y_base = outer_oracle.blend_rim_scalar(x, z, urban_oracle.sample_scalar(x, z))
        else:
            # Natural terrain classes sample LiDAR topography (raw H_c2 inside river/stream channels so smooth_grid never fills narrow canals)
            use_raw = (surf_id == SURF_RIVER_SHINGLE)
            y_base = outer_oracle.blend_rim_scalar(x, z, lidar.sample_scalar(x, z, use_raw=use_raw))
        # Snap retaining-wall-adjacent ground vertices to outer ground wall height (before flush deck snap)
        near_retain = False
        if retain_mid_tree is not None and surf_id != SURF_RIVER_SHINGLE:
            rhits = retain_mid_tree.query(shp_box(x - 1.6, z - 1.6, x + 1.6, z + 1.6))
            for hi in rhits:
                a, b, yoa, yob = retain_segs[int(hi)]
                if math.hypot(x - 0.5 * (a[0] + b[0]), z - 0.5 * (a[1] + b[1])) <= 1.55:
                    near_retain = True
                    y_base = 0.5 * (yoa + yob)
                    break
        # Snap flush boundaries of paved decks cleanly to deck elevation to avoid micro-slits
        if not near_retain and deck_kdtree is not None and deck_ys is not None and surf_id != SURF_RIVER_SHINGLE:
            d, idx = deck_kdtree.query([x, z])
            if d <= 0.12:
                y_dk = float(deck_ys[idx])
                if abs(y_dk - y_base) < WALL_DY_THRESHOLD_M:
                    return outer_oracle.blend_rim_scalar(x, z, y_dk)
        if surf_id == SURF_RIVER_SHINGLE and canal_mid_tree is not None and water_prep is not None:
            hits = canal_mid_tree.query(shp_box(x - 2.0, z - 2.0, x + 2.0, z + 2.0))
            if len(hits) > 0:
                # Sample slightly deeper inside channel near canal walls so bed never climbs wall slope
                for hi in hits:
                    a, b, _, _ = canal_segs[int(hi)]
                    if math.hypot(x - 0.5 * (a[0] + b[0]), z - 0.5 * (a[1] + b[1])) <= 1.8:
                        d_seg = b - a
                        L = max(1e-6, float(np.hypot(d_seg[0], d_seg[1])))
                        nx, nz = -d_seg[1] / L, d_seg[0] / L
                        if not water_prep.contains(Point(x + nx * 0.5, z + nz * 0.5)):
                            nx, nz = -nx, -nz
                        y_in = outer_oracle.blend_rim_scalar(
                            x + nx * 0.9, z + nz * 0.9, lidar.sample_scalar(x + nx * 0.9, z + nz * 0.9, use_raw=True)
                        )
                        return min(y_base, y_in)
        elif surf_id != SURF_RIVER_SHINGLE and canal_mid_tree is not None and water_prep is not None:
            hits = canal_mid_tree.query(shp_box(x - 1.8, z - 1.8, x + 1.8, z + 1.8))
            if len(hits) > 0:
                for hi in hits:
                    a, b, yba, ybb = canal_segs[int(hi)]
                    mx_s, mz_s = 0.5 * (a[0] + b[0]), 0.5 * (a[1] + b[1])
                    if math.hypot(x - mx_s, z - mz_s) <= 1.6:
                        return max(y_base, 0.5 * (yba + ybb))
        return y_base

    # Part 2b: Partition & triangulate every 192m tile into strictly disjoint polygons
    print("[TIN] Partitioning & triangulating disjoint basin parcels across 256 tiles...", flush=True)
    parcel_specs = [
        ("RailEmbankment", rail_embank_u, SURF_RAIL_BALLAST, bsp.FEAT_OUTER_SKIRT, 4.0, 0.0, 205, 24),
        ("StreamBed", stream_only_u, SURF_RIVER_SHINGLE, 0, 2.0, 2.0, 225, 30),
        ("RiverShingle", water_u, SURF_RIVER_SHINGLE, 0, 4.5, 5.0, 225, 30),
        ("GareBusApron", gare_bus_apron_u, SURF_ASPHALT, bsp.FEAT_OUTER_SKIRT, 8.0, 8.0, 235, 40),
        ("GareForecourtPlaza", gare_plaza_u, SURF_SIDEWALK_GRANITE, 0, 8.0, 8.0, 232, 20),
        ("ForestFloor", forest_u, SURF_FOREST_FLOOR, 0, 10.0, 11.0, 220, 40),
        ("AlpineRock", rock_u, SURF_ALPINE_ROCK, 0, 6.0, 6.5, 225, 40),
        ("VineyardSoil", vineyard_u, SURF_VINEYARD_SOIL, 0, 8.0, 8.5, 230, 40),
        ("SetbackGravel", settle_u, SURF_SETBACK_GRAVEL, 0, 5.0, 5.5, 228, 30),
    ]

    parcel_counts: dict[str, int] = defaultdict(int)
    for tz in range(TILE_GRID):
        for tx in range(TILE_GRID):
            tx0 = -HALF_EXTENT_M + tx * TILE_SIZE_M
            tz0 = -HALF_EXTENT_M + tz * TILE_SIZE_M
            tx1, tz1 = tx0 + TILE_SIZE_M, tz0 + TILE_SIZE_M
            tbox = shp_box(tx0, tz0, tx1, tz1)
            tb = tiles[(tx, tz)]

            avail = tbox.difference(paved_u.intersection(tbox)).buffer(0) if not paved_u.is_empty else tbox
            for pname, pgeom, surf_id, feat_flag, max_edge, st_step, ao_v, hw_v in parcel_specs:
                if avail.is_empty or avail.area < 0.05:
                    break
                if pgeom.is_empty:
                    continue
                layer_tile = avail.intersection(pgeom).buffer(0)
                if layer_tile.is_empty or layer_tile.area < 0.02:
                    continue
                avail = avail.difference(layer_tile).buffer(0)
                for p in bsp._iter_polys(layer_tile):
                    for a2, b2, c2 in _triangulate_ground_poly(p, tx0, tx1, tz0, tz1, max_edge, st_step):
                        ya = _ground_y_for_parcel(a2[0], a2[1], surf_id)
                        yb = _ground_y_for_parcel(b2[0], b2[1], surf_id)
                        yc = _ground_y_for_parcel(c2[0], c2[1], surf_id)
                        tb.add_tri_up(
                            np.array([a2[0], ya, a2[1]], dtype=np.float64),
                            np.array([b2[0], yb, b2[1]], dtype=np.float64),
                            np.array([c2[0], yc, c2[1]], dtype=np.float64),
                            a2[0] - tx0, b2[0] - tx0, c2[0] - tx0,
                            a2[1] - tz0, b2[1] - tz0, c2[1] - tz0,
                            surf_id, feat_flag, hw_v, (ao_v, ao_v, ao_v), add_collision=True,
                        )
                        parcel_counts[pname] += 1

            # Remaining complement -> MeadowTurf (9) covering 100% of tile
            if not avail.is_empty and avail.area >= 0.02:
                for p in bsp._iter_polys(avail):
                    for a2, b2, c2 in _triangulate_ground_poly(p, tx0, tx1, tz0, tz1, 12.0, 12.0):
                        ya = _ground_y_for_parcel(a2[0], a2[1], SURF_MEADOW_TURF)
                        yb = _ground_y_for_parcel(b2[0], b2[1], SURF_MEADOW_TURF)
                        yc = _ground_y_for_parcel(c2[0], c2[1], SURF_MEADOW_TURF)
                        tb.add_tri_up(
                            np.array([a2[0], ya, a2[1]], dtype=np.float64),
                            np.array([b2[0], yb, b2[1]], dtype=np.float64),
                            np.array([c2[0], yc, c2[1]], dtype=np.float64),
                            a2[0] - tx0, b2[0] - tx0, c2[0] - tx0,
                            a2[1] - tz0, b2[1] - tz0, c2[1] - tz0,
                            SURF_MEADOW_TURF, 0, 40, (232, 232, 232), add_collision=True,
                        )
                        parcel_counts["MeadowTurf"] += 1

    print(f"[TIN] Partition triangles: {dict(parcel_counts)}", flush=True)

    # Clip any seam-crossing curbs/bridges/walls cleanly into every overlapped 192m tile
    clip_r, clip_c = _clip_and_redistribute_seam_crossing_tris(tiles)
    print(f"[TIN] Clipped seam-crossing tris: r_tris={clip_r:,}, c_tris={clip_c:,}", flush=True)

    # Subdivide coarse cliff-mask triangles before seam conformity so concave RCLF cliffs never punch through
    sub_r, sub_c = _subdivide_tris_in_cliff_mask(tiles, cliff_tuck)
    print(f"[TIN] Cliff-mask subdivisions: +r_tris={sub_r:,}, +c_tris={sub_c:,}", flush=True)

    # Enforce interior 192m X/Z tile-seam conformity
    n_splits = _enforce_interior_seam_conformity(tiles)
    print(f"[TIN] Seam conformity edge splits across 30 interior seams: {n_splits:,}", flush=True)

    # Watertight post-triangulation interior vertical-step stitcher (non-bridge)
    n_step_edges, n_step_tris = _stitch_interior_vertical_steps(tiles, bridge_u, dy_thresh_a=0.10, dy_thresh_b=0.15)
    print(f"[TIN] Watertight vertical-step skirts: edges={n_step_edges:,}, tris={n_step_tris:,}", flush=True)

    stats = write_rsgd_v1(rsgd_path, tiles, outer_oracle, cliff_tuck)
    print(f"[TIN] Surface tri breakdown: {stats['surf_totals']}", flush=True)

    print(f"[TIN] Done in {time.perf_counter() - t_start:.2f}s", flush=True)


if __name__ == "__main__":
    main()
