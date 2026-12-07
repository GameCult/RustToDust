#!/usr/bin/env python3
"""Bake the destructible Imperial Corner Floodlight Tower GLB and audit all 20 Sion placements.

Outputs (outside assets/maps/sion — 0 B added to assets/maps/sion):
  - assets/props/imperial_floodlight_tower.glb  (BasePedestal + hinged UpperTrussHead + LampGlass)
  - assets/props/sion_floodlights.json          (20 verified Sion placements with DEM/street grounding & clearances)

Coordinate convention (glTF / Godot right-handed Y-up):
  +Y = up, +Z = beam aim forward, +X = right
  - BasePedestal origin:   (0.0, 0.0, 0.0), spans y in [-0.60, 2.40] m
  - UpperTrussHead origin: (0.0, 2.4, 0.0) hinge pivot, spans local y in [0.0, 15.6] m (world 2.4..18.0 m)
  - LampGlass child node:  child of UpperTrussHead at (0.0, 0.0, 0.0), 6 reflector glass panes pitched -34 deg
"""
from __future__ import annotations

import json
import math
import struct
import sys
import zlib
from pathlib import Path
from typing import Any

import numpy as np

REPO_ROOT = Path(__file__).resolve().parents[2]
SION_DIR = REPO_ROOT / "assets" / "maps" / "sion"
OUT_DIR = REPO_ROOT / "assets" / "props"
OUT_GLB = OUT_DIR / "imperial_floodlight_tower.glb"
OUT_JSON = OUT_DIR / "sion_floodlights.json"

MAX_GLB_BYTES = 250 * 1024
HINGE_Y = 2.40
FOOTING_DEPTH_M = 1.35
TOWER_TOTAL_HEIGHT_M = 18.00
HOOD_PITCH_RAD = math.radians(34.0)  # pitched 34 deg downward toward +Z

# 20 verified Sion Imperial Corner & Plaza Floodlight Towers (Cut 19b-2 spec, audited clear of RCGB buildings & RSTR road decks)
SPEC_PLACEMENTS: list[dict[str, Any]] = [
    {"id": 0,  "name": "Place de la Planta NW",           "x": -362.28, "z": -145.77, "aimYaw":  1.213},
    {"id": 1,  "name": "Place de la Planta SE",           "x": -346.69, "z": -101.65, "aimYaw":  1.680},
    {"id": 2,  "name": "Gare SBB Plaza West",             "x": -273.65, "z":  462.34, "aimYaw":  2.364},
    {"id": 3,  "name": "Gare SBB Plaza East",             "x": -258.48, "z":  452.39, "aimYaw":  2.353},
    {"id": 4,  "name": "Place du Midi West",              "x":  -69.00, "z":   12.00, "aimYaw":  1.980},
    {"id": 5,  "name": "OldTown Grand-Pont Portal",       "x":   80.07, "z":  -93.81, "aimYaw": -2.150},
    {"id": 6,  "name": "OldTown NW Corner",               "x": -208.48, "z": -114.45, "aimYaw":  1.401},
    {"id": 7,  "name": "OldTown Central Cross",           "x":   15.00, "z":  -63.00, "aimYaw": -1.750},
    {"id": 8,  "name": "OldTown NE Approach",             "x":  194.30, "z":  -59.10, "aimYaw": -1.937},
    {"id": 9,  "name": "OldTown South Quay",              "x":   78.60, "z":  163.75, "aimYaw": -2.676},
    {"id": 10, "name": "Valere West Approach Terrace",    "x":   39.00, "z": -210.00, "aimYaw":  1.350},
    {"id": 11, "name": "Valere-Tourbillon Saddle",        "x":  215.00, "z": -340.00, "aimYaw":  0.550},
    {"id": 12, "name": "Tourbillon North Ridge Approach", "x":  193.09, "z": -768.84, "aimYaw":  0.450},
    {"id": 13, "name": "Pont de Chandoline North Abutment","x":  295.00, "z":  720.00, "aimYaw":  2.800},
    {"id": 14, "name": "Pont de Chandoline South Abutment","x":   80.00, "z":  913.00, "aimYaw": -2.100},
    {"id": 15, "name": "Stade de Tourbillon NW Plaza",    "x":  905.00, "z": -245.00, "aimYaw":  0.780},
    {"id": 16, "name": "Stade de Tourbillon SE Approach", "x": 1110.49, "z":  -34.15, "aimYaw": -2.333},
    {"id": 17, "name": "Ronquoz Av. de l'Industrie West", "x": -648.22, "z":  627.41, "aimYaw":  1.625},
    {"id": 18, "name": "Ronquoz Central Crossroads",      "x": -180.31, "z":  584.15, "aimYaw":  0.946},
    {"id": 19, "name": "Vissigen North Approach",         "x":  397.80, "z":  -82.75, "aimYaw": -1.541},
]


# ---------------------------------------------------------------------------
# Pure-Python Mesh Builder + glTF 2.0 Binary (.glb) Writer
# ---------------------------------------------------------------------------

def srgb_hex_to_linear(hex_str: str) -> list[float]:
    h = hex_str.lstrip("#")
    vals = [int(h[i : i + 2], 16) / 255.0 for i in (0, 2, 4)]

    def to_lin(c: float) -> float:
        return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4

    return [round(to_lin(v), 5) for v in vals]


class SurfaceBuilder:
    """Collects flat-shaded triangles with positions, normals, and UVs for a single material primitive."""

    def __init__(self, material_name: str) -> None:
        self.material_name = material_name
        self.positions: list[tuple[float, float, float]] = []
        self.normals: list[tuple[float, float, float]] = []
        self.uvs: list[tuple[float, float]] = []
        self.indices: list[int] = []

    def add_quad(
        self,
        p0: np.ndarray,
        p1: np.ndarray,
        p2: np.ndarray,
        p3: np.ndarray,
        u_scale: float = 1.0,
        v_scale: float = 1.0,
    ) -> None:
        """Add CCW quad (p0, p1, p2, p3) with outward face normal."""
        e1 = p1 - p0
        e2 = p3 - p0
        n = np.cross(e1, e2)
        ln = float(np.linalg.norm(n))
        if ln < 1e-8:
            return
        n = n / ln
        nt = (float(n[0]), float(n[1]), float(n[2]))
        base = len(self.positions)
        for p, uv in (
            (p0, (0.0, 0.0)),
            (p1, (u_scale, 0.0)),
            (p2, (u_scale, v_scale)),
            (p3, (0.0, v_scale)),
        ):
            self.positions.append((float(p[0]), float(p[1]), float(p[2])))
            self.normals.append(nt)
            self.uvs.append(uv)
        self.indices.extend((base, base + 1, base + 2, base, base + 2, base + 3))

    def add_tri(self, p0: np.ndarray, p1: np.ndarray, p2: np.ndarray) -> None:
        n = np.cross(p1 - p0, p2 - p0)
        ln = float(np.linalg.norm(n))
        if ln < 1e-8:
            return
        n = n / ln
        nt = (float(n[0]), float(n[1]), float(n[2]))
        base = len(self.positions)
        for p, uv in ((p0, (0.0, 0.0)), (p1, (1.0, 0.0)), (p2, (0.5, 1.0))):
            self.positions.append((float(p[0]), float(p[1]), float(p[2])))
            self.normals.append(nt)
            self.uvs.append(uv)
        self.indices.extend((base, base + 1, base + 2))

    def add_oriented_box(
        self,
        center: np.ndarray,
        half_extents: np.ndarray,
        rot: np.ndarray | None = None,
    ) -> None:
        hx, hy, hz = float(half_extents[0]), float(half_extents[1]), float(half_extents[2])
        corners = np.array(
            [
                [-hx, -hy, -hz],  # 0
                [+hx, -hy, -hz],  # 1
                [+hx, +hy, -hz],  # 2
                [-hx, +hy, -hz],  # 3
                [-hx, -hy, +hz],  # 4
                [+hx, -hy, +hz],  # 5
                [+hx, +hy, +hz],  # 6
                [-hx, +hy, +hz],  # 7
            ],
            dtype=np.float64,
        )
        if rot is not None:
            corners = corners @ rot.T
        corners = corners + center

        # 6 faces in CCW outward winding
        faces = (
            (4, 5, 6, 7),  # +Z
            (1, 0, 3, 2),  # -Z
            (5, 1, 2, 6),  # +X
            (0, 4, 7, 3),  # -X
            (3, 7, 6, 2),  # +Y
            (0, 1, 5, 4),  # -Y
        )
        for a, b, c, d in faces:
            self.add_quad(corners[a], corners[b], corners[c], corners[d])

    def add_box(self, center: tuple[float, float, float], size: tuple[float, float, float]) -> None:
        self.add_oriented_box(
            np.array(center, dtype=np.float64),
            np.array(size, dtype=np.float64) * 0.5,
            None,
        )

    def add_strut(
        self,
        p_a: np.ndarray,
        p_b: np.ndarray,
        thickness: float,
        thickness_b: float | None = None,
    ) -> None:
        """Add a rectangular steel bar / chord connecting p_a to p_b."""
        axis = p_b - p_a
        length = float(np.linalg.norm(axis))
        if length < 1e-5:
            return
        d = axis / length
        ref = np.array([0.0, 1.0, 0.0]) if abs(d[1]) < 0.92 else np.array([1.0, 0.0, 0.0])
        u = np.cross(ref, d)
        u /= float(np.linalg.norm(u))
        v = np.cross(d, u)
        rot = np.column_stack((u, v, d))
        tb = thickness if thickness_b is None else thickness_b
        self.add_oriented_box(
            0.5 * (p_a + p_b),
            np.array([thickness * 0.5, tb * 0.5, length * 0.5], dtype=np.float64),
            rot,
        )

    def add_chamfered_prism(
        self,
        y0: float,
        y1: float,
        half_w0: float,
        half_w1: float,
        chamfer0: float,
        chamfer1: float,
    ) -> None:
        """Octagonal chamfered square concrete plinth tapering from y0 to y1."""
        def oct_ring(y: float, hw: float, ch: float) -> list[np.ndarray]:
            a = hw
            b = max(0.02, hw - ch)
            pts = [
                (-b, y, +a),
                (+b, y, +a),
                (+a, y, +b),
                (+a, y, -b),
                (+b, y, -a),
                (-b, y, -a),
                (-a, y, -b),
                (-a, y, +b),
            ]
            return [np.array(p, dtype=np.float64) for p in pts]

        r0 = oct_ring(y0, half_w0, chamfer0)
        r1 = oct_ring(y1, half_w1, chamfer1)
        n = len(r0)
        for i in range(n):
            j = (i + 1) % n
            self.add_quad(r0[i], r0[j], r1[j], r1[i])
        # Top cap (+Y) and bottom cap (-Y)
        c_top = np.array([0.0, y1, 0.0], dtype=np.float64)
        c_bot = np.array([0.0, y0, 0.0], dtype=np.float64)
        for i in range(n):
            j = (i + 1) % n
            self.add_tri(c_top, r1[i], r1[j])
            self.add_tri(c_bot, r0[j], r0[i])


def rot_x(rad: float) -> np.ndarray:
    c, s = math.cos(rad), math.sin(rad)
    return np.array([[1.0, 0.0, 0.0], [0.0, c, -s], [0.0, s, c]], dtype=np.float64)


def rot_y(rad: float) -> np.ndarray:
    c, s = math.cos(rad), math.sin(rad)
    return np.array([[c, 0.0, s], [0.0, 1.0, 0.0], [-s, 0.0, c]], dtype=np.float64)


def build_base_pedestal_surfaces() -> dict[str, SurfaceBuilder]:
    concrete = SurfaceBuilder("ConcretePlinth")
    charcoal = SurfaceBuilder("SteelCharcoal")
    steel = SurfaceBuilder("SteelGalvanized")
    gilt = SurfaceBuilder("ImperialGilt")

    # 1. Deep buried footing skirt (y = -1.35..0.05m) prevents floating corners on steep Sion terraces
    concrete.add_chamfered_prism(-FOOTING_DEPTH_M, 0.05, 1.15, 1.12, 0.14, 0.14)
    # 2. Main brutalist chamfered precast concrete plinth (y = 0.05..2.12m, 2.2x2.2m tapering slightly)
    concrete.add_chamfered_prism(0.05, 2.12, 1.10, 0.96, 0.16, 0.14)
    # 3. Concrete beveled cap collar (y = 2.12..2.32m)
    concrete.add_chamfered_prism(2.12, 2.32, 1.02, 0.78, 0.14, 0.12)

    # 4. Heavy steel anchor baseplate & 4 corner anchor bolts at hinge elevation (y = 2.32..2.40m)
    charcoal.add_box((0.0, 2.36, 0.0), (1.28, 0.08, 1.28))
    for sx in (-1.0, 1.0):
        for sz in (-1.0, 1.0):
            steel.add_box((sx * 0.50, 2.41, sz * 0.50), (0.09, 0.10, 0.09))
            # Lower plinth corner bumper ribs
            charcoal.add_box((sx * 0.92, 0.50, sz * 0.92), (0.14, 0.85, 0.14))

    # 5. Imperial bolted transformer cabinet on rear (-Z) face + cooling fins + conduit busbar
    charcoal.add_box((0.0, 1.02, -1.16), (1.16, 1.48, 0.42))
    # Transformer top rain hood
    charcoal.add_box((0.0, 1.79, -1.18), (1.24, 0.08, 0.48))
    # Cooling fins along side of transformer
    for iy in range(5):
        fy = 0.55 + iy * 0.22
        steel.add_box((-0.60, fy, -1.16), (0.06, 0.05, 0.34))
        steel.add_box((+0.60, fy, -1.16), (0.06, 0.05, 0.34))
    # Dual vertical steel conduits rising from transformer top up into hinge junction box
    for cx in (-0.22, +0.22):
        steel.add_box((cx, 2.08, -0.96), (0.07, 0.58, 0.07))
    charcoal.add_box((0.0, 2.24, -0.78), (0.64, 0.28, 0.38))

    # 6. Muted brass/gilt Imperial winged crest emblems on front (+Z) and side (+/-X) faces
    for face_yaw in (0.0, math.pi * 0.5, -math.pi * 0.5):
        ry = rot_y(face_yaw)
        # Central shield & horizontal wing tiers slightly proud of plinth face (z ~ +1.03m)
        parts = [
            ((0.0, 1.38, 1.035), (0.28, 0.38, 0.06)),
            ((0.0, 1.44, 1.050), (0.68, 0.10, 0.05)),
            ((0.0, 1.32, 1.048), (0.54, 0.08, 0.05)),
            ((0.0, 1.21, 1.045), (0.38, 0.07, 0.05)),
            ((0.0, 1.60, 1.048), (0.16, 0.12, 0.05)),
        ]
        for pos, sz in parts:
            c = ry @ np.array(pos, dtype=np.float64)
            gilt.add_oriented_box(c, np.array(sz, dtype=np.float64) * 0.5, ry)

    return {
        "ConcretePlinth": concrete,
        "SteelCharcoal": charcoal,
        "SteelGalvanized": steel,
        "ImperialGilt": gilt,
    }


def build_upper_truss_head_surfaces() -> tuple[dict[str, SurfaceBuilder], dict[str, SurfaceBuilder]]:
    """Builds UpperTrussHead (local y = 0..15.6m above hinge y=2.4m) and child LampGlass surface."""
    charcoal = SurfaceBuilder("SteelCharcoal")
    steel = SurfaceBuilder("SteelGalvanized")
    gilt = SurfaceBuilder("ImperialGilt")
    lamp_glass = SurfaceBuilder("LampGlass")

    # 1. Welded hinge clevis & lower collar (local y = 0.0..0.34m)
    charcoal.add_box((0.0, 0.08, 0.0), (1.02, 0.16, 1.02))
    charcoal.add_box((0.0, 0.24, 0.0), (0.86, 0.18, 0.86))

    # 2. Open 4-chord tapered steel lattice truss (local y = 0.16..14.0m)
    y_bot = 0.16
    y_top = 14.00
    hw_bot = 0.375  # 0.75m base width
    hw_top = 0.210  # 0.42m neck width
    num_bays = 8

    def chord_pt(t: float, sx: float, sz: float) -> np.ndarray:
        y = y_bot + t * (y_top - y_bot)
        hw = hw_bot + t * (hw_top - hw_bot)
        return np.array([sx * hw, y, sz * hw], dtype=np.float64)

    # 4 corner main chords
    corners_sign = ((-1.0, -1.0), (+1.0, -1.0), (+1.0, +1.0), (-1.0, +1.0))
    for sx, sz in corners_sign:
        steel.add_strut(chord_pt(0.0, sx, sz), chord_pt(1.0, sx, sz), 0.082)

    # Horizontal girts + alternating diagonal cross-bracing per bay
    for bay in range(num_bays):
        t0 = bay / num_bays
        t1 = (bay + 1) / num_bays
        r0 = [chord_pt(t0, sx, sz) for sx, sz in corners_sign]
        r1 = [chord_pt(t1, sx, sz) for sx, sz in corners_sign]
        for face in range(4):
            nxt = (face + 1) % 4
            # Upper horizontal girt ring
            steel.add_strut(r1[face], r1[nxt], 0.052)
            # X cross-bracing struts
            if bay % 2 == 0:
                steel.add_strut(r0[face], r1[nxt], 0.044)
                steel.add_strut(r0[nxt], r1[face], 0.044)
            else:
                steel.add_strut(r0[nxt], r1[face], 0.044)
                steel.add_strut(r0[face], r1[nxt], 0.044)

    # 3. Rear (-Z) maintenance ladder climbing to the service platform
    lad_y0 = 0.40
    lad_y1 = 13.55
    for lx in (-0.17, +0.17):
        p0 = np.array([lx, lad_y0, -(hw_bot + 0.14)], dtype=np.float64)
        p1 = np.array([lx, lad_y1, -(hw_top + 0.14)], dtype=np.float64)
        charcoal.add_strut(p0, p1, 0.036)
    rung_count = 32
    for ir in range(rung_count):
        t = (ir + 0.5) / rung_count
        y = lad_y0 + t * (lad_y1 - lad_y0)
        z = -((hw_bot + t * (hw_top - hw_bot)) + 0.14)
        steel.add_box((0.0, y, z), (0.34, 0.026, 0.026))

    # 4. Maintenance walkway grating + 3-sided safety railing at local y = 13.45m (world ~15.85m)
    plat_y = 13.48
    charcoal.add_box((0.0, plat_y, -0.08), (1.76, 0.10, 1.38))
    # Under-platform cantilever gusset struts
    for sx in (-0.75, +0.75):
        steel.add_strut(
            np.array([sx * 0.30, 12.60, 0.0], dtype=np.float64),
            np.array([sx, plat_y - 0.04, 0.0], dtype=np.float64),
            0.055,
        )
    # Perimeter safety railing posts & horizontal bars (top + mid rail)
    rail_posts = [
        (-0.84, -0.72), (-0.84, +0.56), (+0.84, +0.56), (+0.84, -0.72),
        (-0.84, -0.08), (+0.84, -0.08), (0.0, +0.56),
    ]
    for px, pz in rail_posts:
        steel.add_box((px, plat_y + 0.54, pz), (0.042, 1.02, 0.042))
    for ry_off in (0.52, 1.02):
        # Left, right, front (+Z) rails (rear -Z left open for ladder entry)
        steel.add_box((-0.84, plat_y + ry_off, -0.08), (0.036, 0.036, 1.32))
        steel.add_box((+0.84, plat_y + ry_off, -0.08), (0.036, 0.036, 1.32))
        steel.add_box((0.0, plat_y + ry_off, +0.56), (1.72, 0.036, 0.036))

    # 5. Mast neck crown + twin cantilevered yoke arms holding the floodlight cowl
    charcoal.add_box((0.0, 14.12, 0.0), (0.64, 0.34, 0.64))
    for sx in (-0.98, +0.98):
        steel.add_strut(
            np.array([sx * 0.25, 14.16, 0.0], dtype=np.float64),
            np.array([sx, 14.90, 0.42], dtype=np.float64),
            0.095,
        )

    # 6. Cantilevered heavy hooded floodlight cowl pitched -34 deg toward +Z
    # Positive rotation around +X maps local +Z = (0, 0, 1) to (0, -sin(34°), cos(34°)) (pitched downward!)
    cowl_rot = rot_x(HOOD_PITCH_RAD)
    cowl_pivot = np.array([0.0, 14.92, 0.48], dtype=np.float64)

    def cowl_box(builder: SurfaceBuilder, local_pos: tuple[float, float, float], size: tuple[float, float, float]) -> None:
        wpos = cowl_pivot + cowl_rot @ np.array(local_pos, dtype=np.float64)
        builder.add_oriented_box(wpos, np.array(size, dtype=np.float64) * 0.5, cowl_rot)

    # Heavy rear ballast body & chassis backplate (width 1.96m, height 1.06m, depth 0.52m)
    cowl_box(charcoal, (0.0, 0.0, -0.26), (1.96, 1.06, 0.46))
    # Rear cooling fin array
    for fi in range(-3, 4):
        cowl_box(steel, (fi * 0.24, 0.0, -0.54), (0.045, 0.88, 0.14))

    # Overhanging brutalist top visor & bottom lip + angled cheek shields
    cowl_box(charcoal, (0.0, +0.55, +0.18), (2.06, 0.08, 0.72))  # top hood overhang
    cowl_box(charcoal, (0.0, -0.53, +0.06), (2.02, 0.07, 0.48))  # bottom lip
    cowl_box(charcoal, (-1.00, 0.02, +0.12), (0.08, 1.12, 0.62))  # left cheek
    cowl_box(charcoal, (+1.00, 0.02, +0.12), (0.08, 1.12, 0.62))  # right cheek

    # Twin Imperial gilt flank brackets + top crest fin (#B88B32)
    cowl_box(gilt, (-1.06, 0.00, -0.02), (0.07, 0.56, 0.46))
    cowl_box(gilt, (+1.06, 0.00, -0.02), (0.07, 0.56, 0.46))
    cowl_box(gilt, (0.0, +0.62, +0.26), (0.64, 0.08, 0.24))

    # Internal reflector grid dividers (2 rows x 3 columns -> 6 recessed bays)
    cowl_box(steel, (0.0, 0.0, +0.04), (1.92, 0.055, 0.26))       # center horizontal bar
    cowl_box(steel, (-0.32, 0.0, +0.04), (0.055, 1.00, 0.26))     # vertical divider 1
    cowl_box(steel, (+0.32, 0.0, +0.04), (0.055, 1.00, 0.26))     # vertical divider 2

    # 7. Six recessed LampGlass lens panes (separate child node/material for instant blackout swap)
    bay_xs = (-0.64, 0.0, +0.64)
    bay_ys = (-0.25, +0.25)
    for bx in bay_xs:
        for by in bay_ys:
            cowl_box(lamp_glass, (bx, by, +0.06), (0.56, 0.42, 0.05))

    return (
        {
            "SteelCharcoal": charcoal,
            "SteelGalvanized": steel,
            "ImperialGilt": gilt,
        },
        {
            "LampGlass": lamp_glass,
        },
    )


def write_glb(out_path: Path) -> dict[str, Any]:
    """Assemble and write a valid self-contained glTF 2.0 binary (.glb)."""
    materials_spec = [
        ("ConcretePlinth",  "#3b3d40", 0.04, 0.88, None),
        ("SteelCharcoal",   "#232629", 0.72, 0.46, None),
        ("SteelGalvanized", "#5c6268", 0.78, 0.42, None),
        ("ImperialGilt",    "#b88b32", 0.88, 0.30, None),
        ("LampGlass",       "#d4e8ff", 0.08, 0.14, "#d4e8ff"),
    ]
    mat_index = {name: i for i, (name, *_rest) in enumerate(materials_spec)}

    gltf_materials: list[dict[str, Any]] = []
    for name, hex_col, metallic, roughness, emissive_hex in materials_spec:
        mat: dict[str, Any] = {
            "name": name,
            "pbrMetallicRoughness": {
                "baseColorFactor": [*srgb_hex_to_linear(hex_col), 1.0],
                "metallicFactor": metallic,
                "roughnessFactor": roughness,
            },
        }
        if emissive_hex is not None:
            mat["emissiveFactor"] = srgb_hex_to_linear(emissive_hex)
        gltf_materials.append(mat)

    base_surfs = build_base_pedestal_surfaces()
    head_surfs, glass_surfs = build_upper_truss_head_surfaces()

    bin_chunks: list[bytes] = []
    buffer_views: list[dict[str, Any]] = []
    accessors: list[dict[str, Any]] = []
    byte_offset = 0

    def append_buffer(data: bytes, target: int) -> int:
        nonlocal byte_offset
        pad = (4 - (len(data) % 4)) % 4
        padded = data + (b"\x00" * pad)
        bv_idx = len(buffer_views)
        buffer_views.append(
            {
                "buffer": 0,
                "byteOffset": byte_offset,
                "byteLength": len(data),
                "target": target,
            }
        )
        bin_chunks.append(padded)
        byte_offset += len(padded)
        return bv_idx

    def pack_mesh(name: str, surfaces: dict[str, SurfaceBuilder]) -> tuple[dict[str, Any], int, list[float], list[float]]:
        primitives: list[dict[str, Any]] = []
        tri_count = 0
        min_v = np.array([1e9, 1e9, 1e9], dtype=np.float64)
        max_v = np.array([-1e9, -1e9, -1e9], dtype=np.float64)

        for mat_name, sb in surfaces.items():
            if not sb.indices:
                continue
            pos_arr = np.asarray(sb.positions, dtype=np.float32)
            nrm_arr = np.asarray(sb.normals, dtype=np.float32)
            uv_arr = np.asarray(sb.uvs, dtype=np.float32)
            max_idx = max(sb.indices)
            if max_idx < 65536:
                idx_arr = np.asarray(sb.indices, dtype=np.uint16)
                idx_comp = 5123  # UNSIGNED_SHORT
            else:
                idx_arr = np.asarray(sb.indices, dtype=np.uint32)
                idx_comp = 5125  # UNSIGNED_INT

            pmin = pos_arr.min(axis=0).tolist()
            pmax = pos_arr.max(axis=0).tolist()
            min_v = np.minimum(min_v, pmin)
            max_v = np.maximum(max_v, pmax)
            tri_count += len(sb.indices) // 3

            bv_pos = append_buffer(pos_arr.tobytes(), 34962)
            bv_nrm = append_buffer(nrm_arr.tobytes(), 34962)
            bv_uv = append_buffer(uv_arr.tobytes(), 34962)
            bv_idx = append_buffer(idx_arr.tobytes(), 34963)

            acc_pos = len(accessors)
            accessors.append(
                {
                    "bufferView": bv_pos,
                    "componentType": 5126,
                    "count": len(pos_arr),
                    "type": "VEC3",
                    "min": [round(float(x), 5) for x in pmin],
                    "max": [round(float(x), 5) for x in pmax],
                }
            )
            acc_nrm = len(accessors)
            accessors.append(
                {
                    "bufferView": bv_nrm,
                    "componentType": 5126,
                    "count": len(nrm_arr),
                    "type": "VEC3",
                }
            )
            acc_uv = len(accessors)
            accessors.append(
                {
                    "bufferView": bv_uv,
                    "componentType": 5126,
                    "count": len(uv_arr),
                    "type": "VEC2",
                }
            )
            acc_idx = len(accessors)
            accessors.append(
                {
                    "bufferView": bv_idx,
                    "componentType": idx_comp,
                    "count": len(idx_arr),
                    "type": "SCALAR",
                }
            )

            primitives.append(
                {
                    "attributes": {
                        "POSITION": acc_pos,
                        "NORMAL": acc_nrm,
                        "TEXCOORD_0": acc_uv,
                    },
                    "indices": acc_idx,
                    "material": mat_index[mat_name],
                }
            )

        return (
            {"name": name, "primitives": primitives},
            tri_count,
            [round(float(x), 4) for x in min_v],
            [round(float(x), 4) for x in max_v],
        )

    mesh_base, tri_base, base_min, base_max = pack_mesh("BasePedestal", base_surfs)
    mesh_head, tri_head, head_min, head_max = pack_mesh("UpperTrussHead", head_surfs)
    mesh_glass, tri_glass, glass_min, glass_max = pack_mesh("LampGlass", glass_surfs)

    bin_body = b"".join(bin_chunks)
    gltf: dict[str, Any] = {
        "asset": {
            "version": "2.0",
            "generator": "RustToDust bake_imperial_floodlight.py (Cut 19b-2)",
        },
        "scene": 0,
        "scenes": [{"name": "ImperialFloodlightTower", "nodes": [0]}],
        "nodes": [
            {"name": "ImperialFloodlightRoot", "children": [1, 2]},
            {"name": "BasePedestal", "mesh": 0},
            {
                "name": "UpperTrussHead",
                "mesh": 1,
                "translation": [0.0, HINGE_Y, 0.0],
                "children": [3],
            },
            {"name": "LampGlass", "mesh": 2},
        ],
        "meshes": [mesh_base, mesh_head, mesh_glass],
        "materials": gltf_materials,
        "buffers": [{"byteLength": len(bin_body)}],
        "bufferViews": buffer_views,
        "accessors": accessors,
    }

    json_bytes = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
    json_pad = (4 - (len(json_bytes) % 4)) % 4
    json_chunk = json_bytes + (b" " * json_pad)

    bin_pad = (4 - (len(bin_body) % 4)) % 4
    bin_chunk = bin_body + (b"\x00" * bin_pad)

    total_len = 12 + 8 + len(json_chunk) + 8 + len(bin_chunk)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    with out_path.open("wb") as f:
        f.write(struct.pack("<III", 0x46546C67, 2, total_len))
        f.write(struct.pack("<II", len(json_chunk), 0x4E4F534A))
        f.write(json_chunk)
        f.write(struct.pack("<II", len(bin_chunk), 0x004E4942))
        f.write(bin_chunk)

    return {
        "bytes": total_len,
        "triangles": {"BasePedestal": tri_base, "UpperTrussHead": tri_head, "LampGlass": tri_glass},
        "bounds": {
            "BasePedestal": {"min": base_min, "max": base_max},
            "UpperTrussHead_local": {"min": head_min, "max": head_max},
            "UpperTrussHead_world_max_y": round(HINGE_Y + head_max[1], 4),
            "LampGlass_local": {"min": glass_min, "max": glass_max},
        },
    }


# ---------------------------------------------------------------------------
# Sion Heightmap, Buildings (RCGB v2), and Streets (RSTR v1) Placement Audit
# ---------------------------------------------------------------------------

def load_sion_heightmap() -> tuple[np.ndarray, float, float, float, int]:
    meta = json.loads((SION_DIR / "metadata.json").read_text(encoding="utf-8"))
    grid_res = int(meta["gridRes"])
    size_m = float(meta["sizeMeters"])
    raw = (SION_DIR / meta.get("heightmapFile", "heightmap_05m.u16z")).read_bytes()
    magic, ver, h_grid, min_y, scale, raw_bytes = struct.unpack_from("<4sIIffI", raw, 0)
    assert magic == b"RDHM" and ver == 2 and h_grid == grid_res, f"Bad RDHM header: {magic} v{ver} res={h_grid}"
    uncomp = zlib.decompress(raw[24:])
    assert len(uncomp) == raw_bytes == grid_res * grid_res * 2
    zz = np.frombuffer(uncomp, dtype="<u2").reshape((grid_res, grid_res)).astype(np.int32)
    deltas = (zz >> 1) ^ -(zz & 1)
    # Match SionMapLoader.cs: pred = r > 0 ? heights[(r-1)*gridRes] : 0; then row cumsum mod 65536
    # Column 0 starts from previous row col 0 + deltas[r, 0], then across row cumsum
    col0 = np.cumsum(deltas[:, 0], dtype=np.int64) & 0xFFFF
    row_rest = np.cumsum(deltas[:, 1:], axis=1, dtype=np.int64)
    heights_u16 = np.empty((grid_res, grid_res), dtype=np.uint16)
    heights_u16[:, 0] = col0.astype(np.uint16)
    heights_u16[:, 1:] = ((col0[:, None] + row_rest) & 0xFFFF).astype(np.uint16)
    return heights_u16, float(min_y), float(scale), size_m, grid_res


def sample_heightmap(heights_u16: np.ndarray, min_y: float, scale: float, size_m: float, grid_res: int, x: float, z: float) -> float:
    half = size_m * 0.5
    step = size_m / (grid_res - 1)
    fx = max(0.0, min(grid_res - 1.0001, (x + half) / step))
    fz = max(0.0, min(grid_res - 1.0001, (z + half) / step))
    x0 = int(math.floor(fx))
    z0 = int(math.floor(fz))
    x1 = min(x0 + 1, grid_res - 1)
    z1 = min(z0 + 1, grid_res - 1)
    tx = fx - x0
    tz = fz - z0
    h00 = min_y + float(heights_u16[z0, x0]) * scale
    h10 = min_y + float(heights_u16[z0, x1]) * scale
    h01 = min_y + float(heights_u16[z1, x0]) * scale
    h11 = min_y + float(heights_u16[z1, x1]) * scale
    return (h00 * (1.0 - tx) + h10 * tx) * (1.0 - tz) + (h01 * (1.0 - tx) + h11 * tx) * tz


def load_rcgb_building_aabbs() -> list[tuple[int, float, float, float, float]]:
    """Returns (bid, minX, maxX, minZ, maxZ) for all 3,168 buildings in buildings_cga.bin."""
    raw = (SION_DIR / "buildings_cga.bin").read_bytes()
    magic, ver, bldg_cnt, zone_cnt, tile_grid = struct.unpack_from("<4sIIII", raw, 0)
    assert magic == b"RCGB" and ver == 2, f"Unexpected RCGB header {magic} v{ver}"
    flags, uncomp_len = struct.unpack_from("<II", raw, 56)
    body = zlib.decompress(raw[64:]) if (flags & 1) else raw[64:]
    assert len(body) == uncomp_len
    out: list[tuple[int, float, float, float, float]] = []
    for i in range(bldg_cnt):
        off = i * 64
        bid = struct.unpack_from("<H", body, off)[0]
        bx0, _by0, bz0, bx1, _by1, bz1 = struct.unpack_from("<6f", body, off + 16)
        out.append((bid, bx0, bx1, bz0, bz1))
    return out


def point_to_aabb_xz_dist(x: float, z: float, min_x: float, max_x: float, min_z: float, max_z: float) -> float:
    dx = max(min_x - x, 0.0, x - max_x)
    dz = max(min_z - z, 0.0, z - max_z)
    if dx == 0.0 and dz == 0.0:
        # Inside AABB: return negative penetration depth
        return -min(x - min_x, max_x - x, z - min_z, max_z - z)
    return math.hypot(dx, dz)


def point_in_tri_2d(px: float, pz: float, ax: float, az: float, bx: float, bz: float, cx: float, cz: float) -> bool:
    v0x, v0z = cx - ax, cz - az
    v1x, v1z = bx - ax, bz - az
    v2x, v2z = px - ax, pz - az
    dot00 = v0x * v0x + v0z * v0z
    dot01 = v0x * v1x + v0z * v1z
    dot02 = v0x * v2x + v0z * v2z
    dot11 = v1x * v1x + v1z * v1z
    dot12 = v1x * v2x + v1z * v2z
    denom = dot00 * dot11 - dot01 * dot01
    if abs(denom) < 1e-10:
        return False
    inv = 1.0 / denom
    u = (dot11 * dot02 - dot01 * dot12) * inv
    v = (dot00 * dot12 - dot01 * dot02) * inv
    return u >= -1e-4 and v >= -1e-4 and (u + v) <= 1.0001


def load_rstr_street_auditor():
    raw = (SION_DIR / "streets_sion.rstr").read_bytes()
    magic, ver, tile_grid, pop_cnt = struct.unpack_from("<4sIII", raw, 0)
    assert magic == b"RSTR" and ver == 1 and tile_grid == 16
    dir_entries = []
    off = 40
    for _ in range(256):
        dir_entries.append(struct.unpack_from("<7I", raw, off))
        off += 28
    cache: dict[int, tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = {}

    def get_tile(tx: int, tz: int):
        idx = tz * 16 + tx
        if idx in cache:
            return cache[idx]
        doff, clen, ulen, rv, ri, cv, ci = dir_entries[idx]
        if clen == 0:
            return None
        payload = zlib.decompress(raw[doff : doff + clen])
        assert len(payload) == ulen
        ox, oy, oz, sx, sy, sz = struct.unpack_from("<6f", payload, 0)
        p = 24
        # Render verts: 16 bytes each (3x int16 pos, 2x int8 nrm, 2x int16 uv, 4x uint8 surf/feat/ao/hw)
        r_pos = np.empty((rv, 3), dtype=np.float32)
        r_surf = np.empty(rv, dtype=np.uint8)
        for i in range(rv):
            qx, qy, qz = struct.unpack_from("<hhh", payload, p)
            r_pos[i, 0] = ox + qx * sx
            r_pos[i, 1] = oy + qy * sy
            r_pos[i, 2] = oz + qz * sz
            r_surf[i] = payload[p + 12]
            p += 16
        r_idx = np.frombuffer(payload, dtype="<u2", count=ri, offset=p).reshape((-1, 3))
        p += ri * 2
        c_pos = np.empty((cv, 3), dtype=np.float32)
        for i in range(cv):
            qx, qy, qz = struct.unpack_from("<hhh", payload, p)
            c_pos[i, 0] = ox + qx * sx
            c_pos[i, 1] = oy + qy * sy
            c_pos[i, 2] = oz + qz * sz
            p += 6
        c_idx = np.frombuffer(payload, dtype="<u2", count=ci, offset=p).reshape((-1, 3))
        val = (r_pos, r_surf, r_idx, c_pos, c_idx)
        cache[idx] = val
        return val

    def query_street(x: float, z: float, pad_half: float = 1.15) -> tuple[float, bool, str]:
        """Returns (street_max_y, overlaps_asphalt_road_deck, surface_label)."""
        tx = max(0, min(15, int(math.floor((x + 1536.0) / 192.0))))
        tz = max(0, min(15, int(math.floor((z + 1536.0) / 192.0))))
        tile = get_tile(tx, tz)
        if tile is None:
            return float("-inf"), False, "terrain"
        r_pos, r_surf, r_idx, c_pos, c_idx = tile
        # Check footprint sample points (center + 4 plinth corners)
        samples = [
            (x, z),
            (x - pad_half, z - pad_half),
            (x + pad_half, z - pad_half),
            (x + pad_half, z + pad_half),
            (x - pad_half, z + pad_half),
        ]
        max_col_y = float("-inf")
        for tri in c_idx:
            p0, p1, p2 = c_pos[tri[0]], c_pos[tri[1]], c_pos[tri[2]]
            minx = min(p0[0], p1[0], p2[0])
            maxx = max(p0[0], p1[0], p2[0])
            minz = min(p0[2], p1[2], p2[2])
            maxz = max(p0[2], p1[2], p2[2])
            if maxx < x - 2.0 or minx > x + 2.0 or maxz < z - 2.0 or minz > z + 2.0:
                continue
            if point_in_tri_2d(x, z, p0[0], p0[2], p1[0], p1[2], p2[0], p2[2]):
                max_col_y = max(max_col_y, float(max(p0[1], p1[1], p2[1])))

        surf_names = {
            0: "Asphalt",
            1: "OldTownPaves",
            2: "SidewalkGranite",
            3: "GraniteCurb",
            4: "PlazaPaves",
            5: "RailBallast",
            6: "SteelRailTimber",
            7: "StadiumPitchMarkings",
        }
        overlaps_asphalt = False
        center_surf = "terrain"
        for tri in r_idx:
            p0, p1, p2 = r_pos[tri[0]], r_pos[tri[1]], r_pos[tri[2]]
            minx = min(p0[0], p1[0], p2[0])
            maxx = max(p0[0], p1[0], p2[0])
            minz = min(p0[2], p1[2], p2[2])
            maxz = max(p0[2], p1[2], p2[2])
            if maxx < x - pad_half or minx > x + pad_half or maxz < z - pad_half or minz > z + pad_half:
                continue
            s_id = int(r_surf[tri[0]])
            for si, (sx, sz) in enumerate(samples):
                if point_in_tri_2d(sx, sz, p0[0], p0[2], p1[0], p1[2], p2[0], p2[2]):
                    if si == 0:
                        center_surf = surf_names.get(s_id, f"surf_{s_id}")
                    if s_id in (0, 5, 6):  # Asphalt carriageway or rail tracks
                        overlaps_asphalt = True
        return max_col_y, overlaps_asphalt, center_surf

    return query_street


def audit_and_emit_placements() -> dict[str, Any]:
    heights_u16, min_y, scale, size_m, grid_res = load_sion_heightmap()
    rcgb_aabbs = load_rcgb_building_aabbs()
    query_street = load_rstr_street_auditor()

    records: list[dict[str, Any]] = []
    min_bldg_clear_all = 1e9
    min_skirt_burial_all = 1e9
    road_overlaps: list[int] = []
    bldg_overlaps: list[int] = []
    floating_footings: list[int] = []

    for spec in SPEC_PLACEMENTS:
        tid = int(spec["id"])
        x = float(spec["x"])
        z = float(spec["z"])
        yaw = float(spec["aimYaw"])

        dem_y = sample_heightmap(heights_u16, min_y, scale, size_m, grid_res, x, z)
        street_y, overlaps_road, surf_name = query_street(x, z)
        ground_y = max(dem_y, street_y) if math.isfinite(street_y) else dem_y

        # 9x9 plinth-footprint grounding audit across full +/-1.15m concrete footing
        min_corner_terrain_y = 1e9
        for gx in range(9):
            ox = -1.15 + (2.30 * gx / 8.0)
            for gz in range(9):
                oz = -1.15 + (2.30 * gz / 8.0)
                cy = sample_heightmap(heights_u16, min_y, scale, size_m, grid_res, x + ox, z + oz)
                if cy < min_corner_terrain_y:
                    min_corner_terrain_y = cy
        skirt_bottom_y = ground_y - FOOTING_DEPTH_M
        skirt_burial_m = min_corner_terrain_y - skirt_bottom_y
        min_skirt_burial_all = min(min_skirt_burial_all, skirt_burial_m)
        if skirt_burial_m < 0.0:
            floating_footings.append(tid)

        nearest_bldg_dist = 1e9
        nearest_bid = -1
        for bid, bx0, bx1, bz0, bz1 in rcgb_aabbs:
            d = point_to_aabb_xz_dist(x, z, bx0, bx1, bz0, bz1)
            if d < nearest_bldg_dist:
                nearest_bldg_dist = d
                nearest_bid = bid

        min_bldg_clear_all = min(min_bldg_clear_all, nearest_bldg_dist)
        if nearest_bldg_dist < 1.5:
            bldg_overlaps.append(tid)
        if overlaps_road:
            road_overlaps.append(tid)

        tx = max(0, min(15, int(math.floor((x + 1536.0) / 192.0))))
        tz = max(0, min(15, int(math.floor((z + 1536.0) / 192.0))))

        records.append(
            {
                "towerId": tid,
                "name": spec["name"],
                "tx": tx,
                "tz": tz,
                "x": round(x, 3),
                "groundY": round(ground_y, 3),
                "demY": round(dem_y, 3),
                "minCornerTerrainY": round(min_corner_terrain_y, 3),
                "skirtBurialM": round(skirt_burial_m, 3),
                "z": round(z, 3),
                "aimYaw": round(yaw, 4),
                "heightM": TOWER_TOTAL_HEIGHT_M,
                "hingeY": HINGE_Y,
                "buildingClearanceM": round(nearest_bldg_dist, 3),
                "nearestBuildingId": nearest_bid,
                "surfaceClass": surf_name,
                "overlapsAsphaltOrRail": overlaps_road,
            }
        )

    payload = {
        "schemaVersion": 1,
        "map": "sion",
        "glb": "assets/props/imperial_floodlight_tower.glb",
        "count": len(records),
        "towers": records,
    }
    OUT_JSON.parent.mkdir(parents=True, exist_ok=True)
    OUT_JSON.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")

    return {
        "count": len(records),
        "minBuildingClearanceM": round(min_bldg_clear_all, 3),
        "minSkirtBurialM": round(min_skirt_burial_all, 3),
        "buildingOverlaps": bldg_overlaps,
        "roadOverlaps": road_overlaps,
        "floatingFootings": floating_footings,
        "records": records,
    }


def main() -> int:
    glb_info = write_glb(OUT_GLB)
    print(f"[GLB] Wrote {OUT_GLB} ({glb_info['bytes']:,} bytes, limit {MAX_GLB_BYTES:,})")
    print(f"[GLB] Triangles: {glb_info['triangles']}")
    print(f"[GLB] Bounds: {glb_info['bounds']}")
    if glb_info["bytes"] > MAX_GLB_BYTES:
        print(f"ERROR: GLB exceeds {MAX_GLB_BYTES} bytes!", file=sys.stderr)
        return 1

    audit = audit_and_emit_placements()
    print(f"[AUDIT] Audited {audit['count']} towers -> {OUT_JSON}")
    print(f"[AUDIT] Min building clearance: {audit['minBuildingClearanceM']:.3f} m | Min 9x9 skirt burial: {audit['minSkirtBurialM']:.3f} m")
    for r in audit["records"]:
        flag = " [ROAD_OVERLAP]" if r["overlapsAsphaltOrRail"] else ""
        bflag = " [BLDG_CLOSE]" if r["buildingClearanceM"] < 2.0 else ""
        fflag = " [FLOATING_SKIRT]" if r["skirtBurialM"] < 0.0 else ""
        print(
            f"  #{r['towerId']:02d} {r['name']:<34s} ({r['x']:8.2f}, {r['groundY']:6.2f}, {r['z']:8.2f}) "
            f"bldgClear={r['buildingClearanceM']:5.2f}m burial={r['skirtBurialM']:+5.2f}m surf={r['surfaceClass']:<16s}{flag}{bflag}{fflag}"
        )

    if audit["buildingOverlaps"]:
        print(f"ERROR: Building overlaps on towers: {audit['buildingOverlaps']}", file=sys.stderr)
        return 2
    if audit["roadOverlaps"]:
        print(f"WARNING/ERROR: Asphalt/rail overlaps on towers: {audit['roadOverlaps']}", file=sys.stderr)
        return 3
    if audit["floatingFootings"]:
        print(f"ERROR: Floating plinth footing corners on towers: {audit['floatingFootings']}", file=sys.stderr)
        return 4
    print("[OK] All 20 towers clear buildings and road decks with 0 floating plinth corners on heightmap_05m.u16z.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
