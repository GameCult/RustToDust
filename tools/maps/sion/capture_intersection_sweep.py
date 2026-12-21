#!/usr/bin/env python3
"""Deterministic stratified-random Sion intersection & street-corridor sweep capture.

Samples outdoor street/plaza/bridge/rail/hillside viewpoints from real Sion map
data (`streets_sion.rstr`, `buildings_cga.bin`, `tiles/city_*.rcga`,
`terrain_surface_mask.png`, `heightmap_05m.u16z`, `metadata.json`), writes
`<out-dir>/manifest.json`, invokes Godot 4.9-dev ONCE via `--map-tour`, and
verifies all rendered PNG captures.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import pathlib
import random
import re
import struct
import subprocess
import sys
import time
import zlib
from dataclasses import dataclass

import imagecodecs
import numpy as np

REPO_ROOT = pathlib.Path(__file__).resolve().parents[3]
SION_DIR = REPO_ROOT / "assets" / "maps" / "sion"
TILES_DIR = SION_DIR / "tiles"
CLIENT_DIR = REPO_ROOT / "client"

DEFAULT_GODOT_EXE = pathlib.Path(r"F:\Projects\godot\bin\godot.windows.editor.x86_64.mono.console.exe")

TILE_GRID = 16
TILE_SIZE = 192.0
ARENA_HALF = 1536.0
ARENA_SAFE_BOUND = 1360.0

# RSTR surface classes (matching SionStreetSurfaceClass in C#)
SURF_ASPHALT = 0
SURF_OLD_TOWN = 1
SURF_SIDEWALK = 2
SURF_CURB = 3
SURF_PLAZA = 4
SURF_RAIL_BALLAST = 5
SURF_RAIL_TIMBER = 6
SURF_STADIUM = 7
SURF_ROUNDABOUT = 8

FEAT_OUTER_SKIRT = 1 << 6
FEAT_ROUNDABOUT_MARKING = 1 << 7

MICROZONE_NAMES = {
    0: "OldTown",
    1: "Clavau",
    2: "Vissigen",
    3: "Ronquoz",
    4: "Suburban",
    5: "Fortress",
    6: "Civic",
    7: "ModernCommercial",
}

DISTRICT_SPECS: list[tuple[str, str, int]] = [
    ("oldtown", "Old Town & Plazas", 8),
    ("gare", "Gare / Rail Yard / Rail Crossings", 6),
    ("bridges", "South-of-River / Rhone Bridges / Roundabouts", 6),
    ("ronquoz", "Ronquoz Industrial & Commercial", 6),
    ("vissigen", "Vissigen / Clavau / Castle Hillsides", 6),
]

DISTRICT_ALIASES = {
    "oldtown": "oldtown",
    "old_town": "oldtown",
    "plazas": "oldtown",
    "gare": "gare",
    "rail": "gare",
    "bridges": "bridges",
    "rhone": "bridges",
    "south": "bridges",
    "roundabouts": "bridges",
    "ronquoz": "ronquoz",
    "industrial": "ronquoz",
    "commercial": "ronquoz",
    "vissigen": "vissigen",
    "clavau": "vissigen",
    "castle": "vissigen",
    "hillsides": "vissigen",
}


@dataclass(frozen=True)
class BuildingRecord:
    bid: int
    tx: int
    tz: int
    micro_zone: int
    arch_style: int
    min_x: float
    max_x: float
    min_z: float
    max_z: float
    ground_y: float
    roof_y: float
    name: str


def arena_to_tile(x: float, z: float) -> tuple[int, int]:
    tx = max(0, min(TILE_GRID - 1, int(math.floor((x + ARENA_HALF) / TILE_SIZE))))
    tz = max(0, min(TILE_GRID - 1, int(math.floor((z + ARENA_HALF) / TILE_SIZE))))
    return tx, tz


def arena_to_lv95(x: float, z: float, center_e: float, center_n: float) -> tuple[float, float]:
    return center_e + x, center_n - z


def point_to_aabb_xz_dist(x: float, z: float, b: BuildingRecord) -> float:
    dx = max(b.min_x - x, 0.0, x - b.max_x)
    dz = max(b.min_z - z, 0.0, z - b.max_z)
    if dx == 0.0 and dz == 0.0:
        return -min(x - b.min_x, b.max_x - x, z - b.min_z, b.max_z - z)
    return math.hypot(dx, dz)


def dir_to_yaw_deg(dx: float, dz: float) -> float:
    """Arena XZ direction to compass yawDeg (0=North/-Z, 90=East/+X)."""
    return (math.degrees(math.atan2(dx, -dz)) + 360.0) % 360.0


def load_rdhm_v2(path: pathlib.Path) -> tuple[np.ndarray, float, float]:
    raw = path.read_bytes()
    magic, ver, grid_res, min_y, scale, _raw_len = struct.unpack_from("<4sIIffI", raw, 0)
    if magic != b"RDHM" or ver != 2:
        raise RuntimeError(f"Unsupported heightmap format in {path}: {magic!r} v{ver}")
    payload = zlib.decompress(raw[24:])
    zz = np.frombuffer(payload, dtype="<u2").reshape(grid_res, grid_res)
    diff = ((zz.astype(np.int32) >> 1) ^ -(zz.astype(np.int32) & 1)).astype(np.int64)
    col0 = np.cumsum(diff[:, 0]) & 0xFFFF
    q = np.empty((grid_res, grid_res), dtype=np.int64)
    q[:, 0] = col0
    q[:, 1:] = (col0[:, None] + np.cumsum(diff[:, 1:], axis=1)) & 0xFFFF
    heights = (min_y + q.astype(np.float32) * scale).astype(np.float32)
    return heights, float(grid_res), ARENA_HALF * 2.0


def sample_heightmap(heights: np.ndarray, x: float, z: float) -> float:
    res = heights.shape[0]
    u = max(0.0, min(res - 1.001, (x + ARENA_HALF) / (2.0 * ARENA_HALF) * (res - 1)))
    v = max(0.0, min(res - 1.001, (z + ARENA_HALF) / (2.0 * ARENA_HALF) * (res - 1)))
    x0 = int(u)
    z0 = int(v)
    tx = u - x0
    tz = v - z0
    h00 = float(heights[z0, x0])
    h10 = float(heights[z0, x0 + 1])
    h01 = float(heights[z0 + 1, x0])
    h11 = float(heights[z0 + 1, x0 + 1])
    return (h00 * (1.0 - tx) + h10 * tx) * (1.0 - tz) + (h01 * (1.0 - tx) + h11 * tx) * tz


def load_rcgb_buildings(cga_bin_path: pathlib.Path) -> tuple[list[BuildingRecord], dict[tuple[int, int], list[BuildingRecord]]]:
    raw = cga_bin_path.read_bytes()
    magic, ver, bc, zc, _tg, _tsz, _sha, flags, uncomp_len = struct.unpack_from("<4sIIIIf32sII", raw, 0)
    if magic != b"RCGB" or ver not in (1, 2):
        raise RuntimeError(f"Unsupported RCGB header in {cga_bin_path}: {magic!r} v{ver}")
    body = zlib.decompress(raw[64:]) if (flags & 1) else raw[64:]
    if len(body) != uncomp_len:
        raise RuntimeError(f"RCGB uncompressed length mismatch: {len(body)} != {uncomp_len}")

    z_off = bc * 64
    str_len = struct.unpack_from("<I", body, z_off + zc * 44)[0]
    str_base = z_off + zc * 44 + 4
    str_tab = body[str_base : str_base + str_len]

    records: list[BuildingRecord] = []
    by_tile: dict[tuple[int, int], list[BuildingRecord]] = {}
    for i in range(bc):
        (
            bid, tx, tz, _lslot, mz, astyle, _zcnt, _fz, _egid,
            min_x, _min_y, min_z, max_x, _max_y, max_z, gy, ry, _gmask, noff, nlen, _pad,
        ) = struct.unpack_from("<HBBBBBBII3f3fffQIHH", body, i * 64)
        name = ""
        if nlen > 0 and noff != 0xFFFFFFFF:
            name = str_tab[noff : noff + nlen].decode("utf-8", errors="replace")
        rec = BuildingRecord(
            bid=bid,
            tx=tx,
            tz=tz,
            micro_zone=mz,
            arch_style=astyle,
            min_x=min_x,
            max_x=max_x,
            min_z=min_z,
            max_z=max_z,
            ground_y=gy,
            roof_y=ry,
            name=name,
        )
        records.append(rec)
        # Register across all tiles touched by the AABB so edge queries never miss
        tx0, tz0 = arena_to_tile(min_x, min_z)
        tx1, tz1 = arena_to_tile(max_x, max_z)
        for ttx in range(tx0, tx1 + 1):
            for ttz in range(tz0, tz1 + 1):
                by_tile.setdefault((ttx, ttz), []).append(rec)
    return records, by_tile


def nearest_buildings(
    x: float,
    z: float,
    by_tile: dict[tuple[int, int], list[BuildingRecord]],
    all_records: list[BuildingRecord],
    limit: int = 5,
) -> list[dict]:
    tx, tz = arena_to_tile(x, z)
    candidates: dict[int, BuildingRecord] = {}
    for ring in (1, 2, 4):
        for dtz in range(-ring, ring + 1):
            for dtx in range(-ring, ring + 1):
                for b in by_tile.get((tx + dtx, tz + dtz), ()):
                    candidates[b.bid] = b
        if len(candidates) >= limit * 3:
            break
    pool = candidates.values() if len(candidates) >= limit else all_records
    scored = sorted(
        ((point_to_aabb_xz_dist(x, z, b), b) for b in pool),
        key=lambda item: (item[0], item[1].bid),
    )[:limit]
    return [
        {
            "bid": int(b.bid),
            "name": b.name,
            "microZone": MICROZONE_NAMES.get(b.micro_zone, str(b.micro_zone)),
            "distM": round(float(d), 2),
        }
        for d, b in scored
    ]


class RcgaFootprintChecker:
    """Lazy exact RCGA triangle footprint checker (matches Sion city_tx_tz.rcga)."""

    def __init__(self, tiles_dir: pathlib.Path) -> None:
        self.tiles_dir = tiles_dir
        self._cache: dict[tuple[int, int], list[tuple[float, float, float, float, tuple, tuple, tuple]]] = {}

    def load_tile(self, tx: int, tz: int):
        key = (tx, tz)
        if key in self._cache:
            return self._cache[key]
        fp = self.tiles_dir / f"city_{tx}_{tz}.rcga"
        if not (0 <= tx < TILE_GRID and 0 <= tz < TILE_GRID) or not fp.exists():
            self._cache[key] = []
            return []
        raw = fp.read_bytes()
        _magic, _ver, _tx, _tz, bcnt, _flags = struct.unpack_from("<4sIIIII", raw, 0)
        p = zlib.decompress(raw[24:])
        off = 0
        bldgs = []
        total_slices = 0
        for _ in range(bcnt):
            _bid, zcnt, _lslot = struct.unpack_from("<HBB", p, off)
            ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", p, off + 4)
            fs = struct.unpack_from("<I", p, off + 28)[0]
            bldgs.append((zcnt, (ox, oy, oz), (sx, sy, sz), fs))
            total_slices += zcnt
            off += 36
        slices = [struct.unpack_from("<IIII", p, off + i * 16) for i in range(total_slices)]
        off += total_slices * 16
        tris = []
        for zcnt, (ox, oy, oz), (sx, sy, sz), fs in bldgs:
            for s in range(fs, fs + zcnt):
                rvc, ric, cvc, cic = slices[s]
                verts = []
                for vi in range(rvc):
                    qx, qy, qz = struct.unpack_from("<hhh", p, off + vi * 16)
                    verts.append((ox + qx * sx, oy + qy * sy, oz + qz * sz))
                off += rvc * 16
                if ric >= 3:
                    idxs = struct.unpack_from(f"<{ric}H", p, off)
                    for k in range(0, ric, 3):
                        a, b, c = verts[idxs[k]], verts[idxs[k + 1]], verts[idxs[k + 2]]
                        tris.append((
                            min(a[0], b[0], c[0]),
                            max(a[0], b[0], c[0]),
                            min(a[2], b[2], c[2]),
                            max(a[2], b[2], c[2]),
                            a,
                            b,
                            c,
                        ))
                off += ric * 2 + cvc * 16 + cic * 2
        self._cache[key] = tris
        return tris

    def is_blocked_xz(self, x: float, z: float, radius: float = 2.6, ground_y: float | None = None) -> bool:
        """True if (x, z) falls inside or within `radius` of any above-ground RCGA building triangle."""
        tx0, tz0 = arena_to_tile(x - radius - 2.0, z - radius - 2.0)
        tx1, tz1 = arena_to_tile(x + radius + 2.0, z + radius + 2.0)
        probes = (
            (x, z),
            (x + radius * 0.72, z),
            (x - radius * 0.72, z),
            (x, z + radius * 0.72),
            (x, z - radius * 0.72),
            (x + radius * 0.50, z + radius * 0.50),
            (x - radius * 0.50, z - radius * 0.50),
            (x + radius * 0.50, z - radius * 0.50),
            (x - radius * 0.50, z + radius * 0.50),
        )
        r_sq = radius * radius
        for tz in range(tz0, tz1 + 1):
            for tx in range(tx0, tx1 + 1):
                for minx, maxx, minz, maxz, a, b, c in self.load_tile(tx, tz):
                    if x + radius < minx or x - radius > maxx or z + radius < minz or z - radius > maxz:
                        continue
                    if ground_y is not None and max(a[1], b[1], c[1]) < ground_y - 0.5:
                        continue
                    # 1) Vertex proximity check catches vertical wall triangles directly
                    for vx, _vy, vz in (a, b, c):
                        if (vx - x) ** 2 + (vz - z) ** 2 <= r_sq:
                            return True
                    # 2) Barycentric check catches large roof / slab triangles
                    v0x, v0z = b[0] - a[0], b[2] - a[2]
                    v1x, v1z = c[0] - a[0], c[2] - a[2]
                    den = v0x * v1z - v0z * v1x
                    if abs(den) <= 1e-4:
                        continue
                    for px, pz in probes:
                        dx, dz = px - a[0], pz - a[2]
                        u = (dx * v1z - dz * v1x) / den
                        v = (v0x * dz - v0z * dx) / den
                        if u >= -0.02 and v >= -0.02 and u + v <= 1.02:
                            return True
        return False


class StreetIndex:
    """Fast spatial index over `streets_sion.rstr` decks."""

    def __init__(self, rstr_path: pathlib.Path) -> None:
        raw = rstr_path.read_bytes()
        magic, ver, tile_grid, _pop = struct.unpack_from("<4sIII", raw, 0)
        if magic != b"RSTR" or ver != 1 or tile_grid != TILE_GRID:
            raise RuntimeError(f"Unsupported RSTR header in {rstr_path}: {magic!r} v{ver}")
        entries = [struct.unpack_from("<IIIIIII", raw, 40 + i * 28) for i in range(TILE_GRID * TILE_GRID)]

        # 16x16 tiles, each partitioned into 16x16=256 sub-bins (12 m each) for O(1) deck queries
        self.bins: dict[tuple[int, int], list[tuple]] = {}
        self.cell_samples: list[tuple[float, float, float, int, int]] = []
        self.rail_pts: list[tuple[float, float]] = []
        self.roundabout_pts: list[tuple[float, float]] = []
        cell_best: dict[tuple[int, int, int], tuple[float, float, float, int, int, float]] = {}

        for idx, (off, clen, _ulen, rv, ri, _cv, _ci) in enumerate(entries):
            if ri < 3 or clen == 0:
                continue
            p = zlib.decompress(raw[off : off + clen])
            ox, oy, oz, sx, sy, sz = struct.unpack_from("<6f", p, 0)
            verts = []
            for i in range(rv):
                qx, qy, qz, _nx, _ny, _qu, _qv, surf, feat, _ao, _hw = struct.unpack_from(
                    "<hhhbbhhBBBB", p, 24 + i * 16
                )
                verts.append((ox + qx * sx, oy + qy * sy, oz + qz * sz, surf, feat))
            idxs = struct.unpack_from(f"<{ri}H", p, 24 + rv * 16)
            for k in range(0, ri, 3):
                v0, v1, v2 = verts[idxs[k]], verts[idxs[k + 1]], verts[idxs[k + 2]]
                surf = v0[3]
                feat = v0[4]
                if (feat & FEAT_OUTER_SKIRT) or surf == SURF_CURB:
                    continue
                minx = min(v0[0], v1[0], v2[0])
                maxx = max(v0[0], v1[0], v2[0])
                minz = min(v0[2], v1[2], v2[2])
                maxz = max(v0[2], v1[2], v2[2])
                cx = (v0[0] + v1[0] + v2[0]) / 3.0
                cy = (v0[1] + v1[1] + v2[1]) / 3.0
                cz = (v0[2] + v1[2] + v2[2]) / 3.0

                if surf in (SURF_RAIL_BALLAST, SURF_RAIL_TIMBER):
                    self.rail_pts.append((cx, cz))
                if surf == SURF_ROUNDABOUT or (feat & FEAT_ROUNDABOUT_MARKING):
                    self.roundabout_pts.append((cx, cz))

                tri = (minx, maxx, minz, maxz, v0, v1, v2)
                bx0 = int(math.floor((minx + ARENA_HALF) / 12.0))
                bx1 = int(math.floor((maxx + ARENA_HALF) / 12.0))
                bz0 = int(math.floor((minz + ARENA_HALF) / 12.0))
                bz1 = int(math.floor((maxz + ARENA_HALF) / 12.0))
                for bz in range(bz0, bz1 + 1):
                    for bx in range(bx0, bx1 + 1):
                        self.bins.setdefault((bx, bz), []).append(tri)

                if surf in (SURF_ASPHALT, SURF_OLD_TOWN, SURF_PLAZA, SURF_SIDEWALK):
                    # Area in XZ to reject tiny sliver triangles from candidate seeding
                    area2 = abs((v1[0] - v0[0]) * (v2[2] - v0[2]) - (v2[0] - v0[0]) * (v1[2] - v0[2]))
                    if area2 >= 1.2 and abs(cx) <= ARENA_SAFE_BOUND and abs(cz) <= ARENA_SAFE_BOUND:
                        ckey = (int(math.floor(cx / 8.0)), int(math.floor(cz / 8.0)), surf)
                        prev = cell_best.get(ckey)
                        if prev is None or area2 > prev[5]:
                            cell_best[ckey] = (cx, cy, cz, surf, feat, area2)

        self.cell_samples = [(v[0], v[1], v[2], v[3], v[4]) for v in cell_best.values()]

    def sample(self, x: float, z: float) -> tuple[float, int, int] | None:
        bx = int(math.floor((x + ARENA_HALF) / 12.0))
        bz = int(math.floor((z + ARENA_HALF) / 12.0))
        tris = self.bins.get((bx, bz))
        if not tris:
            return None
        best = None
        for minx, maxx, minz, maxz, v0, v1, v2 in tris:
            if x < minx - 0.02 or x > maxx + 0.02 or z < minz - 0.02 or z > maxz + 0.02:
                continue
            v0x, v0z = v1[0] - v0[0], v1[2] - v0[2]
            v1x, v1z = v2[0] - v0[0], v2[2] - v0[2]
            den = v0x * v1z - v0z * v1x
            if abs(den) < 1e-6:
                continue
            dx, dz = x - v0[0], z - v0[2]
            u = (dx * v1z - dz * v1x) / den
            v = (v0x * dz - v0z * dx) / den
            if u >= -0.01 and v >= -0.01 and u + v <= 1.01:
                y = v0[1] + u * (v1[1] - v0[1]) + v * (v2[1] - v0[1])
                if best is None or y > best[0]:
                    best = (y, v0[3], v0[4])
        return best


def build_water_checker(mask_path: pathlib.Path):
    arr = imagecodecs.png_decode(mask_path.read_bytes())
    water = arr[:, :, 3] >= 96
    res = water.shape[0]

    def is_water(x: float, z: float) -> bool:
        ix = int(round((x + ARENA_HALF) / (2.0 * ARENA_HALF) * (res - 1)))
        iz = int(round((z + ARENA_HALF) / (2.0 * ARENA_HALF) * (res - 1)))
        return 0 <= ix < res and 0 <= iz < res and bool(water[iz, ix])

    def near_water(x: float, z: float, radius_m: float = 18.0) -> bool:
        if is_water(x, z):
            return True
        for ang_idx in range(8):
            ang = ang_idx * (math.pi * 0.25)
            for r in (radius_m * 0.45, radius_m):
                if is_water(x + math.cos(ang) * r, z + math.sin(ang) * r):
                    return True
        return False

    return is_water, near_water


def build_grid_lookup(points: list[tuple[float, float]], cell_m: float = 24.0) -> dict[tuple[int, int], list[tuple[float, float]]]:
    grid: dict[tuple[int, int], list[tuple[float, float]]] = {}
    for x, z in points:
        gx = int(math.floor((x + ARENA_HALF) / cell_m))
        gz = int(math.floor((z + ARENA_HALF) / cell_m))
        grid.setdefault((gx, gz), []).append((x, z))
    return grid


def min_dist_grid(x: float, z: float, grid: dict[tuple[int, int], list[tuple[float, float]]], max_dist: float, cell_m: float = 24.0) -> float:
    gx = int(math.floor((x + ARENA_HALF) / cell_m))
    gz = int(math.floor((z + ARENA_HALF) / cell_m))
    rad = int(math.ceil(max_dist / cell_m))
    best_sq = max_dist * max_dist
    found = False
    for dz in range(-rad, rad + 1):
        for dx in range(-rad, rad + 1):
            for px, pz in grid.get((gx + dx, gz + dz), ()):
                d2 = (px - x) ** 2 + (pz - z) ** 2
                if d2 <= best_sq:
                    best_sq = d2
                    found = True
    return math.sqrt(best_sq) if found else float("inf")


def allocate_quotas(total_count: int, selected_districts: list[str]) -> list[tuple[str, str, int]]:
    active = [d for d in DISTRICT_SPECS if d[0] in selected_districts]
    if not active:
        raise ValueError("No valid districts selected.")
    weight_sum = sum(w for _, _, w in active)
    raw = [(slug, label, total_count * w / weight_sum) for slug, label, w in active]
    floors = [(slug, label, int(math.floor(val)), val - math.floor(val)) for slug, label, val in raw]
    assigned = sum(q for _, _, q, _ in floors)
    rem = total_count - assigned
    order = sorted(range(len(floors)), key=lambda i: (-floors[i][3], i))
    counts = [q for _, _, q, _ in floors]
    for i in range(rem):
        counts[order[i % len(counts)]] += 1
    return [(floors[i][0], floors[i][1], counts[i]) for i in range(len(floors)) if counts[i] > 0]


def evaluate_corridor_view(
    x: float,
    z: float,
    ground_y: float,
    height_m: float,
    streets: StreetIndex,
    rcga: RcgaFootprintChecker,
    heights: np.ndarray,
    rng: random.Random,
    prefer_water_cross: bool = False,
    is_water_fn=None,
) -> tuple[float, float, int] | None:
    """Inspect 16 azimuths around (x, z) to ensure intersection openness & clean street sightline.

    Returns (chosen_yaw_deg, pitch_deg, open_corridor_count) or None if enclosed/cliff-blocked.
    """
    cam_y = ground_y + height_m
    if rcga.is_blocked_xz(x, z, radius=2.6, ground_y=ground_y):
        return None

    corridors: list[tuple[float, float, float]] = []  # (score, yaw_deg, clear_m)
    open_dirs = 0
    for step_idx in range(16):
        yaw_deg = step_idx * 22.5
        rad = math.radians(yaw_deg)
        dx = math.sin(rad)
        dz = -math.cos(rad)

        clear_m = 0.0
        street_hits = 0
        water_hits = 0
        cliff_blocked = False
        for dist in range(4, 58, 3):
            px = x + dx * dist
            pz = z + dz * dist
            if abs(px) > ARENA_HALF - 40.0 or abs(pz) > ARENA_HALF - 40.0:
                break
            if rcga.is_blocked_xz(px, pz, radius=1.8, ground_y=ground_y):
                break
            terr_y = sample_heightmap(heights, px, pz)
            st = streets.sample(px, pz)
            deck_y = max(terr_y, st[0]) if st is not None else terr_y
            # Reject rays pointing straight into an immediate uphill retaining wall / cliff
            if dist <= 18 and deck_y > cam_y - 0.35:
                cliff_blocked = True
                break
            clear_m = float(dist)
            if st is not None and st[1] in (SURF_ASPHALT, SURF_OLD_TOWN, SURF_PLAZA, SURF_SIDEWALK, SURF_RAIL_BALLAST, SURF_RAIL_TIMBER):
                street_hits += 1
            if prefer_water_cross and is_water_fn is not None and is_water_fn(px, pz):
                water_hits += 1

        if cliff_blocked or clear_m < 18.0:
            continue
        if clear_m >= 24.0:
            open_dirs += 1

        # Prefer looking down real paved/rail corridors (and across water for bridges)
        score = clear_m + street_hits * 3.5 + water_hits * 12.0 + rng.uniform(-2.0, 2.0)
        corridors.append((score, yaw_deg, clear_m))

    if not corridors or open_dirs < 2:
        return None

    corridors.sort(key=lambda c: c[0], reverse=True)
    # Pick randomly among top 3 open street corridors for natural angle variety
    top_k = corridors[: min(3, len(corridors))]
    chosen = rng.choice(top_k)
    yaw_deg = (chosen[1] + rng.uniform(-6.0, 6.0) + 360.0) % 360.0

    # Adaptive pitch: gentle street-level look, steeper downward tilt for 14m overviews
    if height_m >= 10.0:
        pitch_deg = round(rng.uniform(-16.5, -12.0), 1)
    else:
        # Check horizon elevation 35m ahead to keep hillside shots framed well
        rad = math.radians(yaw_deg)
        ahead_x = x + math.sin(rad) * 35.0
        ahead_z = z - math.cos(rad) * 35.0
        ahead_y = sample_heightmap(heights, ahead_x, ahead_z)
        slope_deg = math.degrees(math.atan2(ahead_y - cam_y + 1.8, 35.0))
        pitch_deg = round(max(-9.0, min(4.0, slope_deg + rng.uniform(-2.5, 1.5))), 1)

    return round(yaw_deg, 1), pitch_deg, open_dirs


def select_district_viewpoints(
    slug: str,
    quota: int,
    rng: random.Random,
    streets: StreetIndex,
    rcga: RcgaFootprintChecker,
    buildings: list[BuildingRecord],
    bldg_by_tile: dict[tuple[int, int], list[BuildingRecord]],
    heights: np.ndarray,
    is_water_fn,
    near_water_fn,
    rail_grid,
    roundabout_grid,
    already_selected: list[tuple[float, float]],
) -> list[dict]:
    """Deterministically sample `quota` verified street/intersection viewpoints in `slug`."""
    candidates: list[tuple[float, float, float, int, float, str]] = []
    shuffled = list(streets.cell_samples)
    rng.shuffle(shuffled)

    for cx, cy, cz, surf, feat in shuffled:
        if slug == "oldtown":
            if not (-480.0 <= cx <= 240.0 and -520.0 <= cz <= 150.0 and cy <= 78.0):
                continue
            if surf not in (SURF_OLD_TOWN, SURF_PLAZA, SURF_ASPHALT):
                continue
            tag = "plaza" if surf == SURF_PLAZA else ("oldtown" if surf == SURF_OLD_TOWN else "oldtown_street")
            prio = 2.0 if surf in (SURF_OLD_TOWN, SURF_PLAZA) else 1.0
            candidates.append((cx, cy, cz, surf, prio, tag))

        elif slug == "gare":
            in_gare_corridor = (-760.0 <= cx <= 420.0 and 160.0 <= cz <= 580.0 and cy <= 25.0)
            if not in_gare_corridor and cy > 25.0:
                continue
            if surf not in (SURF_ASPHALT, SURF_PLAZA, SURF_SIDEWALK):
                continue
            rail_d = min_dist_grid(cx, cz, rail_grid, 55.0)
            if rail_d > 52.0 and not in_gare_corridor:
                continue
            tag = "rail_crossing" if rail_d <= 22.0 else ("rail_yard" if rail_d <= 48.0 else "gare_avenue")
            prio = 2.8 if rail_d <= 24.0 else (2.4 if in_gare_corridor else 1.2)
            candidates.append((cx, cy, cz, surf, prio, tag))

        elif slug == "bridges":
            on_bridge = (surf in (SURF_ASPHALT, SURF_OLD_TOWN, SURF_PLAZA, SURF_SIDEWALK)) and cy <= 35.0 and near_water_fn(cx, cz, 16.0)
            near_rbt = cy <= 40.0 and min_dist_grid(cx, cz, roundabout_grid, 26.0) <= 26.0
            south_of_river = (cz >= 580.0 and cy <= 22.0 and surf in (SURF_ASPHALT, SURF_PLAZA))
            if not (on_bridge or near_rbt or south_of_river):
                continue
            if on_bridge:
                tag = "bridge"
                prio = 3.0
            elif near_rbt:
                tag = "roundabout"
                prio = 2.8
            else:
                tag = "south_rhone"
                prio = 1.6
            candidates.append((cx, cy, cz, surf, prio, tag))

        elif slug == "ronquoz":
            if not (surf in (SURF_ASPHALT, SURF_PLAZA) and cy <= 30.0):
                continue
            in_ronquoz_plain = (-1180.0 <= cx <= 820.0 and 460.0 <= cz <= 1220.0)
            if not in_ronquoz_plain and cz < 120.0:
                continue
            nb = nearest_buildings(cx, cz, bldg_by_tile, buildings, limit=3)
            if not nb or nb[0]["distM"] > 65.0:
                continue
            mzs = {b["microZone"] for b in nb}
            if not (in_ronquoz_plain or ("Ronquoz" in mzs and cz >= 120.0) or ("ModernCommercial" in mzs and cz >= 150.0)):
                continue
            tag = "ronquoz_industrial" if "Ronquoz" in mzs else "commercial"
            prio = 2.0 if "Ronquoz" in mzs else 1.5
            candidates.append((cx, cy, cz, surf, prio, tag))

        elif slug == "vissigen":
            if surf not in (SURF_ASPHALT, SURF_OLD_TOWN, SURF_PLAZA, SURF_SIDEWALK):
                continue
            if cy < 10.0 and cx < 300.0:
                continue
            nb = nearest_buildings(cx, cz, bldg_by_tile, buildings, limit=3)
            if not nb or nb[0]["distM"] > 85.0:
                continue
            mzs = {b["microZone"] for b in nb}
            is_hill_or_east = cy >= 28.0 or ("Clavau" in mzs) or ("Vissigen" in mzs) or ("Fortress" in mzs)
            if not is_hill_or_east:
                continue
            if "Fortress" in mzs or (0.0 <= cx <= 420.0 and -600.0 <= cz <= -120.0 and cy >= 45.0):
                tag = "castle_hillside"
                prio = 2.4
            elif "Clavau" in mzs or cy >= 45.0:
                tag = "clavau_hillside"
                prio = 2.2
            else:
                tag = "vissigen"
                prio = 2.0
            candidates.append((cx, cy, cz, surf, prio, tag))

    # Balance sub-tags within each district by interleaving groups sorted by priority + jitter
    by_tag: dict[str, list[tuple[float, float, float, int, float, str]]] = {}
    for c in candidates:
        by_tag.setdefault(c[5], []).append(c)
    for lst in by_tag.values():
        lst.sort(key=lambda c: c[4] + rng.uniform(0.0, 1.4), reverse=True)
    tag_order = sorted(by_tag.keys())
    rng.shuffle(tag_order)
    interleaved: list[tuple[float, float, float, int, float, str]] = []
    max_len = max((len(v) for v in by_tag.values()), default=0)
    for k in range(max_len):
        for t in tag_order:
            lst = by_tag[t]
            if k < len(lst):
                interleaved.append(lst[k])

    # Enforce ~70% street-level (3.8m) and ~30% elevated overview (14.0m)
    heights_plan = [14.0 if (i % 3 == 2) else 3.8 for i in range(quota)]
    rng.shuffle(heights_plan)

    picked: list[dict] = []
    for min_sep in (85.0, 48.0, 22.0):
        for cx, cy, cz, surf, _prio, tag in interleaved:
            if len(picked) >= quota:
                break
            if any(math.hypot(cx - ox, cz - oz) < min_sep for ox, oz in already_selected):
                continue
            nb5 = nearest_buildings(cx, cz, bldg_by_tile, buildings, limit=5)
            # Require at least one building within 110m so the frame isn't empty countryside
            if not nb5 or nb5[0]["distM"] > 110.0:
                continue

            height_m = heights_plan[len(picked)]
            view = evaluate_corridor_view(
                cx, cz, cy, height_m, streets, rcga, heights, rng,
                prefer_water_cross=(tag == "bridge"),
                is_water_fn=is_water_fn,
            )
            if view is None:
                continue
            yaw_deg, pitch_deg, open_dirs = view
            tx, tz = arena_to_tile(cx, cz)
            picked.append({
                "district": slug,
                "subtag": tag,
                "x": round(cx, 2),
                "groundY": round(cy, 2),
                "heightM": round(height_m, 2),
                "y": round(cy + height_m, 2),
                "z": round(cz, 2),
                "yawDeg": yaw_deg,
                "pitchDeg": pitch_deg,
                "fovDeg": 62.0,
                "tx": tx,
                "tz": tz,
                "openCorridors": open_dirs,
                "nearestBids": nb5,
            })
            already_selected.append((cx, cz))
        if len(picked) >= quota:
            break

    if len(picked) < quota:
        raise RuntimeError(
            f"District '{slug}' only yielded {len(picked)}/{quota} valid outdoor viewpoints "
            f"(evaluated {len(candidates)} street cells)."
        )
    return picked


def resolve_godot_exe(explicit: str | None) -> pathlib.Path:
    candidates: list[pathlib.Path] = []
    if explicit:
        candidates.append(pathlib.Path(explicit))
    env_exe = os.environ.get("GODOT_CONSOLE_EXE")
    if env_exe:
        candidates.append(pathlib.Path(env_exe))
    candidates.append(DEFAULT_GODOT_EXE)
    for c in candidates:
        if c.is_file():
            return c
    raise FileNotFoundError(
        "Could not locate Godot 4.9-dev console binary. Pass --godot-exe or set GODOT_CONSOLE_EXE."
    )


def ensure_build_env() -> dict[str, str]:
    env = os.environ.copy()
    defaults = {
        "YMIR_ROOT": r"F:\Projects\Ymir",
        "CULTLIB_ROOT": r"F:\Projects\CultLib",
        "THING_ROOT": r"F:\Projects\Thing",
    }
    for k, v in defaults.items():
        if not env.get(k) and pathlib.Path(v).exists():
            env[k] = v
    return env


def parse_districts(raw: str) -> list[str]:
    if raw.strip().lower() == "all":
        return [slug for slug, _, _ in DISTRICT_SPECS]
    out: list[str] = []
    for tok in raw.split(","):
        key = tok.strip().lower()
        if not key:
            continue
        mapped = DISTRICT_ALIASES.get(key)
        if mapped is None:
            valid = ", ".join(s for s, _, _ in DISTRICT_SPECS)
            raise ValueError(f"Unknown district '{tok}'. Expected 'all' or subset of: {valid}")
        if mapped not in out:
            out.append(mapped)
    if not out:
        raise ValueError("No districts specified.")
    return out


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Single-boot stratified-random Sion intersection & street-corridor PNG sweep."
    )
    parser.add_argument("--count", type=int, default=32, help="Total viewpoints to sample & render (default: 32).")
    parser.add_argument("--seed", type=int, default=42, help="Deterministic RNG seed (default: 42).")
    parser.add_argument("--out-dir", type=pathlib.Path, required=True, help="Output directory for PNGs and manifest.json.")
    parser.add_argument("--godot-exe", type=str, default=None, help="Path to Godot 4.9-dev console executable.")
    parser.add_argument(
        "--districts",
        type=str,
        default="all",
        help="Comma-separated district filter or 'all' (oldtown,gare,bridges,ronquoz,vissigen).",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Sample viewpoints and write manifest.json without launching Godot.",
    )
    args = parser.parse_args()

    if args.count <= 0:
        raise ValueError("--count must be positive.")

    selected_districts = parse_districts(args.districts)
    quotas = allocate_quotas(args.count, selected_districts)

    out_dir = args.out_dir.resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    t0 = time.perf_counter()
    meta = json.loads((SION_DIR / "metadata.json").read_text(encoding="utf-8"))
    center_e = float(meta["centerE"])
    center_n = float(meta["centerN"])

    print(f"[sweep] Loading Sion map data from {SION_DIR} ...")
    buildings, bldg_by_tile = load_rcgb_buildings(SION_DIR / "buildings_cga.bin")
    streets = StreetIndex(SION_DIR / "streets_sion.rstr")
    heights, _, _ = load_rdhm_v2(SION_DIR / "heightmap_05m.u16z")
    is_water_fn, near_water_fn = build_water_checker(SION_DIR / "terrain_surface_mask.png")
    rcga = RcgaFootprintChecker(TILES_DIR)
    rail_grid = build_grid_lookup(streets.rail_pts)
    roundabout_grid = build_grid_lookup(streets.roundabout_pts)

    rng = random.Random(args.seed)
    already_selected: list[tuple[float, float]] = []
    viewpoints: list[dict] = []

    idx = 0
    for slug, label, quota in quotas:
        picked = select_district_viewpoints(
            slug=slug,
            quota=quota,
            rng=rng,
            streets=streets,
            rcga=rcga,
            buildings=buildings,
            bldg_by_tile=bldg_by_tile,
            heights=heights,
            is_water_fn=is_water_fn,
            near_water_fn=near_water_fn,
            rail_grid=rail_grid,
            roundabout_grid=roundabout_grid,
            already_selected=already_selected,
        )
        for vp in picked:
            idx += 1
            vp_id = f"{idx:02d}_{vp['subtag']}_t{vp['tx']:02d}_{vp['tz']:02d}"
            lv95_e, lv95_n = arena_to_lv95(vp["x"], vp["z"], center_e, center_n)
            out_png = str((out_dir / f"{vp_id}.png").resolve())
            bid_summary = ", ".join(str(b["bid"]) for b in vp["nearestBids"])
            entry = {
                "id": vp_id,
                "district": vp["district"],
                "districtLabel": label,
                "subtag": vp["subtag"],
                "x": vp["x"],
                "y": vp["y"],
                "z": vp["z"],
                "groundY": vp["groundY"],
                "heightM": vp["heightM"],
                "lv95E": round(lv95_e, 2),
                "lv95N": round(lv95_n, 2),
                "yawDeg": vp["yawDeg"],
                "pitchDeg": vp["pitchDeg"],
                "fovDeg": vp["fovDeg"],
                "tx": vp["tx"],
                "tz": vp["tz"],
                "openCorridors": vp["openCorridors"],
                "nearestBids": vp["nearestBids"],
                "outPng": out_png,
                "source": f"sion-intersection-sweep:seed={args.seed}",
                "note": f"{label} ({vp['subtag']}) tile=({vp['tx']},{vp['tz']}) nearestBids=[{bid_summary}]",
            }
            viewpoints.append(entry)

    manifest_path = (out_dir / "manifest.json").resolve()
    manifest_path.write_text(json.dumps(viewpoints, indent=2) + "\n", encoding="utf-8")
    dt_sample = time.perf_counter() - t0
    print(f"[sweep] Sampled {len(viewpoints)} viewpoints in {dt_sample:.2f}s -> {manifest_path}")
    for slug, label, quota in quotas:
        print(f"  - {slug:10s}: {quota:2d} ({label})")

    if args.dry_run:
        print("[sweep] --dry-run set; skipping Godot render.")
        return 0

    godot_exe = resolve_godot_exe(args.godot_exe)
    env = ensure_build_env()
    cmd = [
        str(godot_exe),
        "--path",
        str(CLIENT_DIR.resolve()),
        "--",
        "--map-tour",
        str(manifest_path),
        "--tour-out",
        str(out_dir),
    ]
    print(f"[sweep] Booting Godot ONCE for {len(viewpoints)} captures: {' '.join(cmd)}")
    t_godot = time.perf_counter()
    proc = subprocess.run(cmd, env=env, capture_output=True, text=True, encoding="utf-8", errors="replace")
    dt_godot = time.perf_counter() - t_godot

    log_path = out_dir / "godot_sweep.log"
    combined_log = proc.stdout + ("\n--- STDERR ---\n" + proc.stderr if proc.stderr else "")
    log_path.write_text(combined_log, encoding="utf-8")

    error_lines = [
        ln for ln in combined_log.splitlines()
        if re.search(r"\b(SCRIPT ERROR|SHADER ERROR|TOUR ERROR|VISUAL_PROBE FAIL)\b|^ERROR:", ln)
    ]
    if proc.returncode != 0 or error_lines:
        print(f"[sweep] ERROR: Godot exited with code {proc.returncode}, error_lines={len(error_lines)}")
        for ln in error_lines[:20]:
            print("  ", ln)
        print(f"[sweep] Full log: {log_path}")
        return proc.returncode if proc.returncode != 0 else 1

    captures_path = out_dir / "captures.json"
    if captures_path.exists():
        captures = json.loads(captures_path.read_text(encoding="utf-8"))
        by_id = {c["id"]: c for c in captures if isinstance(c, dict) and "id" in c}
        for vp in viewpoints:
            cap = by_id.get(vp["id"])
            if cap is not None:
                vp["renderedArenaY"] = round(float(cap.get("arenaY", vp["y"])), 3)
                vp["outPng"] = str((out_dir / cap["image"]).resolve())
        manifest_path.write_text(json.dumps(viewpoints, indent=2) + "\n", encoding="utf-8")

    missing = [vp["outPng"] for vp in viewpoints if not pathlib.Path(vp["outPng"]).is_file()]
    if missing:
        print(f"[sweep] ERROR: {len(missing)} expected PNGs missing: {missing[:5]}")
        return 1

    print(
        f"[sweep] COMPLETE: {len(viewpoints)} PNGs rendered in {dt_godot:.1f}s "
        f"(single Godot boot, exit=0, 0 errors) -> {out_dir}"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
